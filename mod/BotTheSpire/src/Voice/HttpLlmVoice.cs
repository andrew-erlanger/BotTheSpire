#if !WORKSHOP_BUILD
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Voice;

/// <summary>
/// Optional lightweight OpenAI-compatible HTTP <see cref="ISpireVoice"/> client for non-Workshop builds
/// (e.g. local Ollama <c>http://127.0.0.1:11434/v1/chat/completions</c>, LM Studio, or vLLM).
/// Strictly excluded from Steam Workshop builds via <c>#if !WORKSHOP_BUILD</c> and <c>BotTheSpire.csproj</c>.
/// Uses a strict 1.8s timeout and silent backoff fallback to local <see cref="SpireGptVoice"/> / built-in lines.
/// </summary>
public sealed class HttpLlmVoice : ISpireVoice
{
    public const int DefaultTimeoutMs = 1800;

    private readonly string _endpointUrl;
    private readonly string _modelName;
    private readonly string _hostLabel;
    private readonly SpireGptVoice? _localFallback;
    private readonly Action<string>? _logger;
    private readonly HttpClient _http;
    private long _backoffUntilUtcTicks;
    private bool _disposed;

    public HttpLlmVoice(
        string endpointUrl,
        string? modelName = null,
        SpireGptVoice? localFallback = null,
        Action<string>? logger = null)
    {
        _endpointUrl = (endpointUrl ?? "").Trim();
        _modelName = string.IsNullOrWhiteSpace(modelName) ? "llama3.2:3b" : modelName.Trim();
        _localFallback = localFallback;
        _logger = logger ?? Log.Info;
        _hostLabel = ExtractHostLabel(_endpointUrl);
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(5000),
        };
    }

    public bool IsEndpointValid =>
        !_disposed
        && Uri.TryCreate(_endpointUrl, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public bool IsNeuralLoaded =>
        IsEndpointValid || (_localFallback?.IsNeuralLoaded == true);

    public string StatusLabel
    {
        get
        {
            if (!IsEndpointValid)
            {
                return _localFallback?.StatusLabel ?? "Fallback (invalid Custom URL)";
            }
            bool backedOff = DateTime.UtcNow.Ticks < Interlocked.Read(ref _backoffUntilUtcTicks);
            if (backedOff)
            {
                return _localFallback?.IsNeuralLoaded == true
                    ? $"Custom LLM URL ({_hostLabel} offline -> {_localFallback.StatusLabel})"
                    : $"Custom LLM URL ({_hostLabel} offline -> fallback)";
            }
            return $"Custom LLM URL ({_hostLabel}, {_modelName})";
        }
    }

    public SpireVoiceReply Generate(SpireVoiceRequest req, CancellationToken ct = default)
    {
        try
        {
            return GenerateAsync(req, ct).GetAwaiter().GetResult();
        }
        catch
        {
            return _localFallback?.Generate(req, ct) ?? SpireVoiceReply.SilentFallback;
        }
    }

    public async Task<SpireVoiceReply> GenerateAsync(SpireVoiceRequest req, CancellationToken ct = default)
    {
        if (req == null) return SpireVoiceReply.SilentFallback;

        if (!IsEndpointValid || DateTime.UtcNow.Ticks < Interlocked.Read(ref _backoffUntilUtcTicks))
        {
            return _localFallback != null
                ? await _localFallback.GenerateAsync(req, ct).ConfigureAwait(false)
                : SpireVoiceReply.SilentFallback;
        }

        int timeoutMs = req.TimeoutMs > 0 ? Math.Clamp(req.TimeoutMs, 250, 5000) : DefaultTimeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            string sysPrompt = SpireGptVoice.BuildSystemPrompt(req.Mode);
            string userPrompt = SpireGptVoice.FormatPrompt(req);

            var payload = new
            {
                model = _modelName,
                messages = new[]
                {
                    new { role = "system", content = sysPrompt },
                    new { role = "user", content = userPrompt },
                },
                max_tokens = Math.Clamp(req.MaxTokens > 0 ? req.MaxTokens : 48, 8, 96),
                temperature = Math.Clamp(req.Temperature, 0.0f, 1.5f),
                stream = false,
            };

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using HttpResponseMessage resp = await _http.PostAsync(_endpointUrl, content, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Backoff(15);
                return await FallbackAsync(req, ct).ConfigureAwait(false);
            }

            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            string? rawText = ExtractAssistantContent(body);
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return await FallbackAsync(req, ct).ConfigureAwait(false);
            }

            bool tutorEnabled = BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled;
            SpireVoiceReply? parsed = SpireGptVoice.ParseReply(
                rawText, req.Mode, sw.Elapsed.TotalMilliseconds, source: "custom_llm",
                tutorModeEnabled: tutorEnabled, out int sanitizedTags, out bool jargonScrubbed, prompt: userPrompt);
            if (parsed != null)
            {
                if (parsed.IsSilent)
                {
                    SpireGptVoice.RecordVoiceSilence(req, req.Mode ?? "BANTER", "http_llm", "neural_silent", userPrompt, rawText, sw.Elapsed.TotalMilliseconds);
                }
                BotSreTelemetry.RecordVoiceGen(
                    "http_llm", req.Mode ?? "BANTER", sw.Elapsed.TotalMilliseconds,
                    parsed.IsSilent, isFallback: false, sanitizedTags: sanitizedTags, jargonScrubbed: jargonScrubbed);
                return parsed;
            }
            SpireGptVoice.RecordVoiceSilence(req, req.Mode ?? "BANTER", "http_llm", "sanitizer_rejected", userPrompt, rawText, sw.Elapsed.TotalMilliseconds);
            return await FallbackAsync(req, ct).ConfigureAwait(false);
        }
        catch
        {
            // Stay silent & back off 15s on connection refused / timeout so gameplay never stutters
            Backoff(15);
            return await FallbackAsync(req, ct).ConfigureAwait(false);
        }
    }

    private Task<SpireVoiceReply> FallbackAsync(SpireVoiceRequest req, CancellationToken ct)
    {
        if (_localFallback != null && _localFallback.IsNeuralLoaded)
        {
            return _localFallback.GenerateAsync(req, ct);
        }
        BotSreTelemetry.RecordVoiceGen("banter_fallback", req.Mode ?? "BANTER", 0.0, isSilent: true, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
        return Task.FromResult(SpireVoiceReply.SilentFallback);
    }

    private void Backoff(int seconds)
    {
        long until = DateTime.UtcNow.AddSeconds(seconds).Ticks;
        Interlocked.Exchange(ref _backoffUntilUtcTicks, until);
    }

    private static string? ExtractAssistantContent(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;

            // OpenAI /v1/chat/completions format: choices[0].message.content
            if (root.TryGetProperty("choices", out JsonElement choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0)
            {
                JsonElement first = choices[0];
                if (first.TryGetProperty("message", out JsonElement msg)
                    && msg.TryGetProperty("content", out JsonElement contentEl)
                    && contentEl.ValueKind == JsonValueKind.String)
                {
                    return contentEl.GetString();
                }
                if (first.TryGetProperty("text", out JsonElement textEl)
                    && textEl.ValueKind == JsonValueKind.String)
                {
                    return textEl.GetString();
                }
            }

            // Native Ollama /api/chat format: message.content
            if (root.TryGetProperty("message", out JsonElement ollamaMsg)
                && ollamaMsg.TryGetProperty("content", out JsonElement ollamaContent)
                && ollamaContent.ValueKind == JsonValueKind.String)
            {
                return ollamaContent.GetString();
            }

            // Native Ollama /api/generate format: response
            if (root.TryGetProperty("response", out JsonElement ollamaResp)
                && ollamaResp.ValueKind == JsonValueKind.String)
            {
                return ollamaResp.GetString();
            }
        }
        catch { }
        return null;
    }

    private static string ExtractHostLabel(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        }
        return url.Length > 28 ? url.Substring(0, 28) + "…" : url;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _http.Dispose(); } catch { }
        try { _localFallback?.Dispose(); } catch { }
    }
}
#endif
