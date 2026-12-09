using System.Text;
using CallRecorder.Models;
using CallRecorder.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CallRecorder.Services;

/// <summary>
/// RecordingQueue から録音ジョブを取り出し、Whisper API へ順次アップロードするバックグラウンドサービス
/// </summary>
public sealed class WhisperDispatcherService : BackgroundService
{
    private const long WavHeaderBytes = 44;
    private static readonly int[] RetryDelaysSeconds = [5, 15, 45];

    private readonly WhisperApiClient _apiClient;
    private readonly IOptionsMonitor<WhisperConfig> _whisperConfigMonitor;
    private readonly IOptionsMonitor<RecorderConfig> _recorderConfigMonitor;
    private readonly RecordingQueue _queue;
    private readonly AppStatusService _statusService;
    private readonly ILogger<WhisperDispatcherService> _logger;

    public WhisperDispatcherService(
        WhisperApiClient apiClient,
        IOptionsMonitor<WhisperConfig> whisperConfigMonitor,
        IOptionsMonitor<RecorderConfig> recorderConfigMonitor,
        RecordingQueue queue,
        AppStatusService statusService,
        ILogger<WhisperDispatcherService> logger)
    {
        _apiClient = apiClient;
        _whisperConfigMonitor = whisperConfigMonitor;
        _recorderConfigMonitor = recorderConfigMonitor;
        _queue = queue;
        _statusService = statusService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Whisper ディスパッチサービスを開始しました。");

        try
        {
            await EnqueuePendingLocalFilesAsync(stoppingToken).ConfigureAwait(false);

            await foreach (var job in _queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                _statusService.IncrementUploading();
                try
                {
                    await ProcessJobAsync(job, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "録音ジョブ ({SessionId}) の送信処理で予期しないエラーが発生しました。", job.SessionId);
                }
                finally
                {
                    _statusService.DecrementUploading();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常終了
        }

        _logger.LogInformation("Whisper ディスパッチサービスを停止しました。");
    }

    private async Task EnqueuePendingLocalFilesAsync(CancellationToken stoppingToken)
    {
        var outputDir = _recorderConfigMonitor.CurrentValue.ResolveOutputDirectory();
        if (!Directory.Exists(outputDir))
        {
            return;
        }

        var wavFiles = Directory
            .EnumerateFiles(outputDir, "*.wav", SearchOption.TopDirectoryOnly)
            .OrderBy(File.GetCreationTimeUtc)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (wavFiles.Count == 0)
        {
            return;
        }

        var grouped = new Dictionary<string, (string? MicPath, string? AppPath)>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in wavFiles)
        {
            stoppingToken.ThrowIfCancellationRequested();

            var transcriptPath = GetTranscriptPath(file);
            if (File.Exists(transcriptPath))
            {
                continue;
            }

            if (IsFileLocked(file))
            {
                continue;
            }

            var baseName = Path.GetFileNameWithoutExtension(file);
            if (baseName.EndsWith("_mic", StringComparison.OrdinalIgnoreCase))
            {
                var key = baseName[..^4];
                grouped.TryGetValue(key, out var pair);
                grouped[key] = (file, pair.AppPath);
            }
            else if (baseName.EndsWith("_app", StringComparison.OrdinalIgnoreCase))
            {
                var key = baseName[..^4];
                grouped.TryGetValue(key, out var pair);
                grouped[key] = (pair.MicPath, file);
            }
            else
            {
                grouped[file] = (file, null);
            }
        }

        var recoveredCount = 0;
        foreach (var (key, (micPath, appPath)) in grouped)
        {
            var samplePath = micPath ?? appPath!;
            var timestamp = File.GetLastWriteTimeUtc(samplePath);
            var sessionId = Path.GetFileNameWithoutExtension(key);

            var job = new RecordingJob(
                sessionId,
                "recovered",
                timestamp,
                timestamp,
                micPath ?? string.Empty,
                appPath ?? string.Empty);

            await _queue.EnqueueAsync(job, stoppingToken).ConfigureAwait(false);
            recoveredCount++;
        }

        if (recoveredCount > 0)
        {
            _logger.LogInformation("起動時スキャンにより未送信セッションを {Count} 件再キューイングしました。", recoveredCount);
        }
    }

    private async Task ProcessJobAsync(RecordingJob job, CancellationToken stoppingToken)
    {
        var whisperConfig = _whisperConfigMonitor.CurrentValue;
        var recorderConfig = _recorderConfigMonitor.CurrentValue;

        if (string.IsNullOrWhiteSpace(whisperConfig.EndpointUrl))
        {
            _logger.LogWarning(
                "Whisper.EndpointUrl が未設定のため、セッション {SessionId} の送信をスキップします。録音ファイルは保持されます。",
                job.SessionId);
            return;
        }

        await UploadTrackIfValidAsync(job.MicAudioPath, "mic", whisperConfig, recorderConfig, stoppingToken)
            .ConfigureAwait(false);

        await UploadTrackIfValidAsync(job.AppAudioPath, "app", whisperConfig, recorderConfig, stoppingToken)
            .ConfigureAwait(false);
    }

    private async Task UploadTrackIfValidAsync(
        string filePath,
        string trackLabel,
        WhisperConfig whisperConfig,
        RecorderConfig recorderConfig,
        CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _logger.LogDebug("録音ファイルが存在しないためスキップします: {FilePath}", filePath);
            return;
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length <= WavHeaderBytes)
        {
            _logger.LogInformation(
                "音声データが含まれていないため ({Length} bytes) アップロードをスキップします: {FilePath}",
                fileInfo.Length,
                filePath);
            DeleteFileIfConfigured(filePath, recorderConfig);
            return;
        }

        double maxWindowRms = 0d;
        if (recorderConfig.SilenceRmsThreshold > 0)
        {
            var isSilent = TryCheckSilence(filePath, recorderConfig.SilenceRmsThreshold, out maxWindowRms);
            if (isSilent)
            {
                _logger.LogInformation(
                    "無音ファイルと判定されたため (Size={Length} bytes, MaxRMS={MaxRms:F6} < {Threshold:F6}) アップロードをスキップします: {FilePath}",
                    fileInfo.Length,
                    maxWindowRms,
                    recorderConfig.SilenceRmsThreshold,
                    filePath);
                DeleteFileIfConfigured(filePath, recorderConfig);
                return;
            }
        }

        _logger.LogInformation(
            "Whisper 送信開始 ({Track}): {FileName} ({Length} bytes, MaxRMS={MaxRms:F6}) -> {Endpoint}",
            trackLabel,
            fileInfo.Name,
            fileInfo.Length,
            maxWindowRms,
            whisperConfig.EndpointUrl);

        var succeeded = await UploadWithRetryAsync(filePath, trackLabel, whisperConfig, stoppingToken)
            .ConfigureAwait(false);

        if (succeeded)
        {
            DeleteFileIfConfigured(filePath, recorderConfig);
        }
    }

    private bool TryCheckSilence(string filePath, double threshold, out double maxWindowRms)
    {
        try
        {
            return AudioSilenceDetector.IsSilentWav(filePath, threshold, out maxWindowRms);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WAV の無音チェック中にエラーが発生したため、送信処理を継続します: {FilePath}", filePath);
            maxWindowRms = 0d;
            return false;
        }
    }

    private void DeleteFileIfConfigured(string filePath, RecorderConfig recorderConfig)
    {
        if (!recorderConfig.DeleteAfterUpload)
        {
            return;
        }

        try
        {
            File.Delete(filePath);
            _logger.LogInformation("ローカルWAVを削除しました: {FilePath}", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ローカルWAVの削除に失敗しました: {FilePath}", filePath);
        }
    }

    private async Task<bool> UploadWithRetryAsync(
        string filePath,
        string trackLabel,
        WhisperConfig whisperConfig,
        CancellationToken stoppingToken)
    {
        var fileName = Path.GetFileName(filePath);
        var maxAttempts = RetryDelaysSeconds.Length + 1;

        for (var attempt = 0; attempt <= RetryDelaysSeconds.Length; attempt++)
        {
            stoppingToken.ThrowIfCancellationRequested();

            using var fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            var result = await _apiClient.TranscribeAsync(fileStream, fileName, whisperConfig, stoppingToken)
                .ConfigureAwait(false);

            if (result.IsSuccess)
            {
                await SaveTranscriptAsync(filePath, result.ResponseBody, stoppingToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Whisper 送信成功 ({Track}): {FileName} (Status={StatusCode}, {ElapsedMs:F0}ms, Response={Preview})",
                    trackLabel,
                    fileName,
                    (int)(result.StatusCode ?? 0),
                    result.Elapsed.TotalMilliseconds,
                    Truncate(result.ResponseBody, 200));
                return true;
            }

            if (!result.IsRetryable)
            {
                _logger.LogError(
                    result.Exception,
                    "Whisper 送信が回復不能エラーで失敗しました (Status={StatusCode}): {FileName}, Body={Body}",
                    result.StatusCode.HasValue ? (int)result.StatusCode.Value : -1,
                    fileName,
                    Truncate(result.ResponseBody, 500));
                return false;
            }

            _logger.LogWarning(
                result.Exception,
                "Whisper 送信で一時エラーが発生しました (試行 {Attempt}/{MaxAttempts}, Status={StatusCode}): {FileName}, Body={Body}",
                attempt + 1,
                maxAttempts,
                result.StatusCode.HasValue ? (int)result.StatusCode.Value : -1,
                fileName,
                Truncate(result.ResponseBody, 300));

            if (attempt < RetryDelaysSeconds.Length)
            {
                var delay = TimeSpan.FromSeconds(RetryDelaysSeconds[attempt]);
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
            }
        }

        _logger.LogError(
            "リトライ上限に達したため Whisper 送信を断念しました。ローカルファイルは保持されます: {FilePath}",
            filePath);
        return false;
    }

    private static async Task SaveTranscriptAsync(
        string wavFilePath,
        string responseBody,
        CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return;
        }

        var transcriptPath = GetTranscriptPath(wavFilePath);

        await File.WriteAllTextAsync(
            transcriptPath,
            responseBody,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            stoppingToken).ConfigureAwait(false);
    }

    private static string GetTranscriptPath(string wavFilePath)
    {
        var dir = Path.GetDirectoryName(wavFilePath) ?? AppContext.BaseDirectory;
        var baseName = Path.GetFileNameWithoutExtension(wavFilePath);
        return Path.Combine(dir, $"{baseName}_transcript.txt");
    }

    private static bool IsFileLocked(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...";
}
