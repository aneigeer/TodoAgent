using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using TodoAgent.Domain.Speech;

namespace TodoAgent.Agent.Speech;

public sealed record OpenAiSpeechOptions(
    string BaseUrl,
    string Model,
    string ApiKey,
    int TimeoutSeconds = 90);

/// <summary>
/// OpenAI-compatible <c>POST /audio/transcriptions</c> client supporting OpenAI Whisper,
/// gpt-4o-mini-transcribe, Groq Whisper, SiliconFlow SenseVoice, and self-hosted Faster-Whisper servers.
/// </summary>
public sealed class OpenAiCompatibleSpeechToTextService : ISpeechToTextService
{
    private readonly HttpClient _httpClient;
    private readonly OpenAiSpeechOptions _options;

    public OpenAiCompatibleSpeechToTextService(HttpClient httpClient, OpenAiSpeechOptions options)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);

        _httpClient = httpClient;
        _options = options;
    }

    public string EngineName => $"API ASR ({_options.Model})";

    public async Task<TranscriptionResult> TranscribeAsync(
        string wavFilePath,
        string? languageHint = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath) || !File.Exists(wavFilePath))
        {
            throw new FileNotFoundException("找不到待转写的音频文件。", wavFilePath);
        }

        var sw = Stopwatch.StartNew();
        var endpoint = BuildEndpoint(_options.BaseUrl);

        await using var fileStream = File.OpenRead(wavFilePath);
        using var form = new MultipartFormDataContent();
        using var streamContent = new StreamContent(fileStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        form.Add(streamContent, "file", Path.GetFileName(wavFilePath));
        form.Add(new StringContent(_options.Model), "model");
        form.Add(new StringContent("json"), "response_format");

        if (!string.IsNullOrWhiteSpace(languageHint)
            && !string.Equals(languageHint, "auto", StringComparison.OrdinalIgnoreCase))
        {
            form.Add(new StringContent(languageHint.Trim()), "language");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = form,
        };

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey.Trim());
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 10, 300)));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"语音转写请求超时（>{_options.TimeoutSeconds}s）。");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var snippet = body.Length > 300 ? body[..300] + "..." : body;
                throw new HttpRequestException(
                    $"语音转写接口返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {snippet}",
                    inner: null,
                    statusCode: response.StatusCode);
            }

            var (text, detectedLang) = ParseTranscriptionBody(body);
            sw.Stop();

            return new TranscriptionResult(
                Transcript: text,
                EngineName: EngineName,
                AudioDuration: TimeSpan.Zero,
                TranscriptionDurationMs: sw.ElapsedMilliseconds,
                DetectedLanguage: detectedLang);
        }
    }

    private static Uri BuildEndpoint(string baseUrl)
    {
        var trimmed = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com/v1"
            : baseUrl.Trim().TrimEnd('/');

        var fullUrl = trimmed.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"{trimmed}/audio/transcriptions";

        return new Uri(fullUrl, UriKind.Absolute);
    }

    private static (string Text, string? Language) ParseTranscriptionBody(string body)
    {
        var trimmed = body.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return (trimmed, null);
        }

        using var doc = JsonDocument.Parse(trimmed);
        var root = doc.RootElement;
        var text = root.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
            ? textEl.GetString()?.Trim() ?? string.Empty
            : string.Empty;

        var language = root.TryGetProperty("language", out var langEl) && langEl.ValueKind == JsonValueKind.String
            ? langEl.GetString()
            : null;

        return (text, language);
    }
}
