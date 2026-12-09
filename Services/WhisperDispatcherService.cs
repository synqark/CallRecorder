using System.Net;
using System.Net.Http.Headers;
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

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<WhisperConfig> _whisperConfigMonitor;
    private readonly IOptionsMonitor<RecorderConfig> _recorderConfigMonitor;
    private readonly RecordingQueue _queue;
    private readonly AppStatusService _statusService;
    private readonly ILogger<WhisperDispatcherService> _logger;

    public WhisperDispatcherService(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<WhisperConfig> whisperConfigMonitor,
        IOptionsMonitor<RecorderConfig> recorderConfigMonitor,
        RecordingQueue queue,
        AppStatusService statusService,
        ILogger<WhisperDispatcherService> logger)
    {
        _httpClientFactory = httpClientFactory;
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

        if (recorderConfig.SilenceRmsThreshold > 0
            && TryCheckSilence(filePath, recorderConfig.SilenceRmsThreshold, out var maxWindowRms))
        {
            _logger.LogInformation(
                "無音ファイルと判定されたため (MaxRMS={MaxRms:F6} < {Threshold:F6}) アップロードをスキップします: {FilePath}",
                maxWindowRms,
                recorderConfig.SilenceRmsThreshold,
                filePath);
            DeleteFileIfConfigured(filePath, recorderConfig);
            return;
        }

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
        using var client = _httpClientFactory.CreateClient("WhisperClient");
        client.Timeout = Timeout.InfiniteTimeSpan;

        var timeout = TimeSpan.FromSeconds(Math.Max(10, whisperConfig.TimeoutSeconds));
        var fileName = Path.GetFileName(filePath);

        for (var attempt = 0; attempt <= RetryDelaysSeconds.Length; attempt++)
        {
            stoppingToken.ThrowIfCancellationRequested();

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            attemptCts.CancelAfter(timeout);

            try
            {
                using var fileStream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);

                using var form = new MultipartFormDataContent();
                using var fileContent = new StreamContent(fileStream);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(fileContent, "file", fileName);

                var model = string.IsNullOrWhiteSpace(whisperConfig.Model) ? "whisper-1" : whisperConfig.Model;
                form.Add(new StringContent(model), "model");

                if (!string.IsNullOrWhiteSpace(whisperConfig.Language))
                {
                    form.Add(new StringContent(whisperConfig.Language), "language");
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, whisperConfig.EndpointUrl)
                {
                    Content = form
                };

                if (!string.IsNullOrWhiteSpace(whisperConfig.ApiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", whisperConfig.ApiKey);
                }

                using var response = await client.SendAsync(request, attemptCts.Token).ConfigureAwait(false);
                var responseBody = await response.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    await SaveTranscriptAsync(filePath, responseBody, stoppingToken).ConfigureAwait(false);
                    _logger.LogInformation(
                        "Whisper 送信成功 ({Track}): {FileName}",
                        trackLabel,
                        fileName);
                    return true;
                }

                var isRetryableStatus = (int)response.StatusCode >= 500
                    || response.StatusCode == HttpStatusCode.TooManyRequests;

                if (!isRetryableStatus)
                {
                    _logger.LogError(
                        "Whisper 送信がクライアントエラーで失敗しました ({StatusCode}): {FileName}, Body={Body}",
                        (int)response.StatusCode,
                        fileName,
                        Truncate(responseBody, 500));
                    return false;
                }

                _logger.LogWarning(
                    "Whisper 送信で一時エラー ({StatusCode}) が発生しました (試行 {Attempt}/{MaxAttempts}): {FileName}",
                    (int)response.StatusCode,
                    attempt + 1,
                    RetryDelaysSeconds.Length + 1,
                    fileName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Whisper 送信中に通信エラーまたはタイムアウトが発生しました (試行 {Attempt}/{MaxAttempts}): {FileName}",
                    attempt + 1,
                    RetryDelaysSeconds.Length + 1,
                    fileName);
            }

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
