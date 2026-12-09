using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using CallRecorder.Models;

namespace CallRecorder.Services;

public sealed record WhisperUploadResult(
    bool IsSuccess,
    HttpStatusCode? StatusCode,
    string ResponseBody,
    TimeSpan Elapsed,
    Exception? Exception)
{
    public bool IsRetryable =>
        !IsSuccess &&
        (Exception is HttpRequestException
         || Exception is OperationCanceledException
         || (StatusCode.HasValue && ((int)StatusCode.Value >= 500 || StatusCode.Value == HttpStatusCode.TooManyRequests)));
}

/// <summary>
/// Whisper 互換 /v1/audio/transcriptions API への送信を行う共通クライアント
/// （本番配信と設定画面の接続テストの両方から利用する）
/// </summary>
public sealed class WhisperApiClient
{
    private const string EmbeddedTestAudioResourceName = "CallRecorder.Resources.test_ja.wav";
    private readonly IHttpClientFactory _httpClientFactory;

    public WhisperApiClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public static Stream OpenEmbeddedJapaneseTestAudio()
    {
        var assembly = typeof(WhisperApiClient).Assembly;
        return assembly.GetManifestResourceStream(EmbeddedTestAudioResourceName)
            ?? throw new InvalidOperationException(
                $"埋め込みリソース '{EmbeddedTestAudioResourceName}' が見つかりません。");
    }

    public async Task<WhisperUploadResult> TranscribeAsync(
        Stream audioStream,
        string fileName,
        WhisperConfig config,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        using var client = _httpClientFactory.CreateClient("WhisperClient");
        client.Timeout = Timeout.InfiniteTimeSpan;

        var timeout = TimeSpan.FromSeconds(Math.Max(10, config.TimeoutSeconds));
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptCts.CancelAfter(timeout);

        try
        {
            using var form = new MultipartFormDataContent();
            using var fileContent = new StreamContent(audioStream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(fileContent, "file", fileName);

            var model = string.IsNullOrWhiteSpace(config.Model) ? "whisper-1" : config.Model.Trim();
            form.Add(new StringContent(model), "model");

            if (!string.IsNullOrWhiteSpace(config.Language))
            {
                form.Add(new StringContent(config.Language.Trim()), "language");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, config.EndpointUrl.Trim())
            {
                Content = form
            };

            if (!string.IsNullOrWhiteSpace(config.ApiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey.Trim());
            }

            using var response = await client.SendAsync(request, attemptCts.Token).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);
            sw.Stop();

            return new WhisperUploadResult(
                response.IsSuccessStatusCode,
                response.StatusCode,
                responseBody,
                sw.Elapsed,
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is UriFormatException || ex is InvalidOperationException)
        {
            sw.Stop();
            return new WhisperUploadResult(
                false,
                null,
                string.Empty,
                sw.Elapsed,
                ex);
        }
    }
}
