using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CallRecorder.Models;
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

        await UploadTrackIfValidAsync(job.RemoteAudioPath, "remote", whisperConfig, recorderConfig, stoppingToken)
            .ConfigureAwait(false);
    }

    private async Task UploadTrackIfValidAsync(
        string filePath,
        string trackLabel,
        WhisperConfig whisperConfig,
        RecorderConfig recorderConfig,
        CancellationToken stoppingToken)
    {
        if (!File.Exists(filePath))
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
            return;
        }

        var succeeded = await UploadWithRetryAsync(filePath, trackLabel, whisperConfig, stoppingToken)
            .ConfigureAwait(false);

        if (succeeded && recorderConfig.DeleteAfterUpload)
        {
            try
            {
                File.Delete(filePath);
                _logger.LogInformation("送信完了後にローカルWAVを削除しました: {FilePath}", filePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ローカルWAVの削除に失敗しました: {FilePath}", filePath);
            }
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

        var dir = Path.GetDirectoryName(wavFilePath) ?? AppContext.BaseDirectory;
        var baseName = Path.GetFileNameWithoutExtension(wavFilePath);
        var transcriptPath = Path.Combine(dir, $"{baseName}_transcript.txt");

        await File.WriteAllTextAsync(
            transcriptPath,
            responseBody,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            stoppingToken).ConfigureAwait(false);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...";
}
