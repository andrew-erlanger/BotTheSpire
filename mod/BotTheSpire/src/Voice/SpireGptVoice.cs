using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.PureCs;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Voice;

/// <summary>
/// Local Pure-C# <see cref="ISpireVoice"/> implementation backed by <see cref="SpireGptRunner"/>.
/// Auto-discovers <c>models/spiregpt-135m-q4_0.sgpt</c> (or any <c>models/*.sgpt</c>) alongside
/// <c>BotTheSpire.dll</c>, loads once off-thread (skipped when Low-Spec mode is enabled),
/// formats compact prompts aligned with <c>companion SpireGPT schema</c>, decodes off-thread
/// with timeout protection, parses <c>[SILENT]</c>, <c>[DOODLE:...]</c>, and <c>[CMD:...]</c>
/// control tokens, and falls back gracefully on timeout, error, or missing model file.
/// Zero P/Invokes, zero unsafe blocks, 100% Steam Workshop clean.
/// </summary>
public sealed class SpireGptVoice : ISpireVoice
{
    public const string PreferredModelFileName = "spiregpt-135m-q4_0.sgpt";
    public const int DefaultTimeoutMs = 1800;

    private readonly string? _modelPath;
    private readonly int _threads;
    private readonly bool _lowSpecMode;
    private readonly Func<SpireVoiceRequest, SpireVoiceReply>? _fallbackProvider;
    private readonly Action<string>? _logger;
    private readonly object _stateLock = new object();

    private SpireGptRunner? _runner;
    private bool _loading;
    private bool _disposed;
    private bool _useChatTemplate;
    private int[] _silentLeadTokenIds = Array.Empty<int>();
    private int[] _niceLeadTokenIds = Array.Empty<int>();
    private int[] _eosAndSpaceLeadTokenIds = Array.Empty<int>();
    private string? _lastError;

    private static long _sampleNonce;

    public SpireGptVoice(
        string? modDir = null,
        bool lowSpecMode = false,
        int threads = 4,
        Func<SpireVoiceRequest, SpireVoiceReply>? fallbackProvider = null,
        Action<string>? logger = null)
    {
        _lowSpecMode = lowSpecMode;
        _threads = Math.Clamp(threads, 1, 8);
        _fallbackProvider = fallbackProvider;
        _logger = logger ?? Log.Info;
        _modelPath = DiscoverModelPath(modDir);

        if (!_lowSpecMode && !string.IsNullOrEmpty(_modelPath))
        {
            StartLoadAsync(_modelPath);
        }
        else if (_lowSpecMode)
        {
            BotSreTelemetry.RecordModelLoad("spiregpt", "fallback", 0.0, "low_spec_mode_enabled");
        }
        else
        {
            BotSreTelemetry.RecordModelLoad("spiregpt", "missing", 0.0, "no_sgpt_in_models_dir");
        }
    }

    public string? DiscoveredModelPath => _modelPath;

    /// <summary>
    /// Optional human-dynamics controller supplying per-seat <see cref="SocialHawkesProcess"/>
    /// step-0 <c>[SILENT]</c> logit modulation and compact <c>MOOD=...</c> prompt tags.
    /// Defaults to <see cref="BotHumanDynamics.Shared"/>.
    /// </summary>
    public BotHumanDynamics? Dynamics { get; set; } = BotHumanDynamics.Shared;

    public bool IsNeuralLoaded
    {
        get
        {
            lock (_stateLock)
                return !_disposed && _runner != null;
        }
    }

    public string StatusLabel
    {
        get
        {
            lock (_stateLock)
            {
                if (_lowSpecMode) return "Fallback (Low-Spec mode)";
                if (string.IsNullOrEmpty(_modelPath)) return "Fallback (no .sgpt)";
                string fileName = Path.GetFileName(_modelPath);
                if (_runner != null)
                {
                    var st = _runner.GetStats();
                    return st.AverageTokensPerSecond > 0.1
                        ? $"Loaded: {fileName} ({st.AverageTokensPerSecond:0.0} tok/s)"
                        : $"Loaded: {fileName}";
                }
                if (_loading) return $"Loading: {fileName}...";
                return string.IsNullOrEmpty(_lastError) ? "Fallback (offline)" : "Fallback (load error)";
            }
        }
    }

    /// <summary>
    /// Searches <c>models/spiregpt-135m-q4_0.sgpt</c>, then any <c>models/spiregpt*.sgpt</c>,
    /// then any <c>models/*.sgpt</c> relative to <paramref name="modDir"/> (or alongside <c>BotTheSpire.dll</c>).
    /// </summary>
    public static string? DiscoverModelPath(string? modDir = null)
    {
        string? baseDir = modDir;
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            try
            {
                string loc = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrWhiteSpace(loc))
                    baseDir = Path.GetDirectoryName(loc);
            }
            catch { }
        }
        if (string.IsNullOrWhiteSpace(baseDir))
            return null;

        string modelsDir = Path.Combine(baseDir, "models");
        if (!Directory.Exists(modelsDir))
            return null;

        string preferred = Path.Combine(modelsDir, PreferredModelFileName);
        if (File.Exists(preferred))
            return preferred;

        try
        {
            string? spireMatch = Directory.GetFiles(modelsDir, "spiregpt*.sgpt")
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(spireMatch))
                return spireMatch;

            return Directory.GetFiles(modelsDir, "*.sgpt")
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private void StartLoadAsync(string modelPath)
    {
        lock (_stateLock)
        {
            if (_loading || _runner != null || _disposed) return;
            _loading = true;
            _lastError = null;
        }

        Task.Run(() =>
        {
            try
            {
                SpireGptRunner runner = SpireGptRunner.Load(modelPath, _threads);
                bool hasChatTemplate = runner.Tokenizer.HasToken("<|im_start|>")
                    && runner.Tokenizer.HasToken("<|im_end|>");
                int[] silentLeadIds = ResolveSilentLeadTokenIds(runner.Tokenizer);
                int[] niceLeadIds = ResolveNiceLeadTokenIds(runner.Tokenizer);
                int[] eosAndSpaceLeadIds = ResolveEosAndSpaceLeadTokenIds(runner.Tokenizer);

                lock (_stateLock)
                {
                    if (_disposed)
                    {
                        runner.Dispose();
                        return;
                    }
                    _runner = runner;
                    _useChatTemplate = hasChatTemplate;
                    _silentLeadTokenIds = silentLeadIds;
                    _niceLeadTokenIds = niceLeadIds;
                    _eosAndSpaceLeadTokenIds = eosAndSpaceLeadIds;
                    _loading = false;
                }

                _logger?.Invoke(
                    $"[SpireVoice] Loaded {runner.ModelName} ({Path.GetFileName(modelPath)}) in {runner.LoadMs:0.0} ms " +
                    $"(layers={runner.Header.NumLayers}, hidden={runner.Header.HiddenSize}, heads={runner.Header.NumHeads}/{runner.Header.NumKvHeads}, vocab={runner.Header.VocabSize}, threads={runner.Threads}, silentIds=[{string.Join(",", silentLeadIds)}], niceIds=[{string.Join(",", niceLeadIds)}]).");
                BotSreTelemetry.RecordModelLoad(
                    "spiregpt",
                    "ok",
                    runner.LoadMs,
                    $"{Path.GetFileName(modelPath)} layers={runner.Header.NumLayers} vocab={runner.Header.VocabSize} threads={runner.Threads}");
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _lastError = ex.Message;
                    _loading = false;
                }
                _logger?.Invoke($"[SpireVoice] Failed to load {modelPath}: {ex.Message} — staying on fallback.");
                BotSreTelemetry.RecordModelLoad("spiregpt", "corrupt", 0.0, $"{Path.GetFileName(modelPath)}: {ex.Message}");
            }
        });
    }

    public SpireVoiceReply Generate(SpireVoiceRequest req, CancellationToken ct = default)
    {
        if (req == null) return SpireVoiceReply.SilentFallback;

        string normMode = NormalizeMode(req.Mode);
        bool tutorEnabled = BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled;

        SpireGptRunner? runner;
        bool useChatTemplate;
        int[] silentLeadIds;
        int[] niceLeadIds;
        int[] eosAndSpaceLeadIds;
        lock (_stateLock)
        {
            if (_disposed || _lowSpecMode || _runner == null)
            {
                SpireVoiceReply fb = BuildFallback(req);
                BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, 0.0, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
                return fb;
            }
            runner = _runner;
            useChatTemplate = _useChatTemplate;
            silentLeadIds = _silentLeadTokenIds;
            niceLeadIds = _niceLeadTokenIds;
            eosAndSpaceLeadIds = _eosAndSpaceLeadTokenIds;
        }

        int timeoutMs = req.TimeoutMs > 0 ? req.TimeoutMs : DefaultTimeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            BotHumanDynamics? dynamics = Dynamics;
            string flatPrompt = FormatPrompt(req, dynamics);
            string modelInput = useChatTemplate ? WrapChatTemplate(req.Mode, flatPrompt) : flatPrompt;

            SgptGenerateOptions opts = BuildGenerateOptions(req, silentLeadIds, niceLeadIds, eosAndSpaceLeadIds, dynamics, out IReadOnlyDictionary<int, float>? step0Biases);

            // Run decode off the caller thread (safe for Godot main thread if invoked synchronously with timeout)
            Task<SgptGenerateResult> task = runner.GenerateAsync(modelInput, opts, timeoutCts.Token, step0Biases);
            if (!task.Wait(timeoutMs + 50, timeoutCts.Token))
            {
                sw.Stop();
                SpireVoiceReply fb = BuildFallback(req);
                BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
                return fb;
            }

            SgptGenerateResult res = task.Result;
            sw.Stop();
            if (!res.Ok || res.TimedOutOrCancelled)
            {
                SpireVoiceReply fb = BuildFallback(req);
                BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
                return fb;
            }

            SpireVoiceReply? parsed = ParseReply(res.Text, req.Mode, sw.Elapsed.TotalMilliseconds, source: "spiregpt", tutorModeEnabled: tutorEnabled, out int sanitizedTags, out bool jargonScrubbed, prompt: flatPrompt);
            if (parsed != null)
            {
                if (!parsed.IsSilent && (normMode == "BANTER" || normMode == "CANVAS_CHAT" || normMode == "FREE_CHAT"))
                {
                    dynamics?.OnSpeechEmitted(req.SpeakerSeat, salience: 1.0f);
                }
                else if (parsed.IsSilent)
                {
                    RecordVoiceSilence(req, normMode, "spiregpt", "neural_silent", flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
                }
                BotSreTelemetry.RecordVoiceGen("spiregpt", normMode, sw.Elapsed.TotalMilliseconds, parsed.IsSilent, isFallback: false, sanitizedTags: sanitizedTags, jargonScrubbed: jargonScrubbed);
                return parsed;
            }

            RecordVoiceSilence(req, normMode, "spiregpt", "sanitizer_rejected", flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
            SpireVoiceReply fallback = BuildFallback(req, flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fallback.IsSilent, isFallback: true, sanitizedTags: sanitizedTags, jargonScrubbed: jargonScrubbed);
            return fallback;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            SpireVoiceReply fb = BuildFallback(req);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
            return fb;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.Invoke($"[SpireVoice] Generate error: {ex.Message}");
            BotSreTelemetry.RecordError("spiregpt", ex.GetType().Name, ex.Message);
            SpireVoiceReply fb = BuildFallback(req);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
            return fb;
        }
    }

    public async Task<SpireVoiceReply> GenerateAsync(SpireVoiceRequest req, CancellationToken ct = default)
    {
        if (req == null) return SpireVoiceReply.SilentFallback;

        string normMode = NormalizeMode(req.Mode);
        bool tutorEnabled = BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled;

        SpireGptRunner? runner;
        bool useChatTemplate;
        int[] silentLeadIds;
        int[] niceLeadIds;
        int[] eosAndSpaceLeadIds;
        lock (_stateLock)
        {
            if (_disposed || _lowSpecMode || _runner == null)
            {
                SpireVoiceReply fb = BuildFallback(req);
                BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, 0.0, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
                return fb;
            }
            runner = _runner;
            useChatTemplate = _useChatTemplate;
            silentLeadIds = _silentLeadTokenIds;
            niceLeadIds = _niceLeadTokenIds;
            eosAndSpaceLeadIds = _eosAndSpaceLeadTokenIds;
        }

        int timeoutMs = req.TimeoutMs > 0 ? req.TimeoutMs : DefaultTimeoutMs;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var sw = Stopwatch.StartNew();
        try
        {
            BotHumanDynamics? dynamics = Dynamics;
            string flatPrompt = FormatPrompt(req, dynamics);
            string modelInput = useChatTemplate ? WrapChatTemplate(req.Mode, flatPrompt) : flatPrompt;

            SgptGenerateOptions opts = BuildGenerateOptions(req, silentLeadIds, niceLeadIds, eosAndSpaceLeadIds, dynamics, out IReadOnlyDictionary<int, float>? step0Biases);

            SgptGenerateResult res = await runner.GenerateAsync(modelInput, opts, timeoutCts.Token, step0Biases).ConfigureAwait(false);
            sw.Stop();
            if (!res.Ok || res.TimedOutOrCancelled)
            {
                SpireVoiceReply fb = BuildFallback(req);
                BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
                return fb;
            }

            SpireVoiceReply? parsed = ParseReply(res.Text, req.Mode, sw.Elapsed.TotalMilliseconds, source: "spiregpt", tutorModeEnabled: tutorEnabled, out int sanitizedTags, out bool jargonScrubbed, prompt: flatPrompt);
            if (parsed != null)
            {
                if (!parsed.IsSilent && (normMode == "BANTER" || normMode == "CANVAS_CHAT" || normMode == "FREE_CHAT"))
                {
                    dynamics?.OnSpeechEmitted(req.SpeakerSeat, salience: 1.0f);
                }
                else if (parsed.IsSilent)
                {
                    RecordVoiceSilence(req, normMode, "spiregpt", "neural_silent", flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
                }
                BotSreTelemetry.RecordVoiceGen("spiregpt", normMode, sw.Elapsed.TotalMilliseconds, parsed.IsSilent, isFallback: false, sanitizedTags: sanitizedTags, jargonScrubbed: jargonScrubbed);
                return parsed;
            }

            RecordVoiceSilence(req, normMode, "spiregpt", "sanitizer_rejected", flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
            SpireVoiceReply fallback = BuildFallback(req, flatPrompt, res.Text, sw.Elapsed.TotalMilliseconds);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fallback.IsSilent, isFallback: true, sanitizedTags: sanitizedTags, jargonScrubbed: jargonScrubbed);
            return fallback;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            SpireVoiceReply fb = BuildFallback(req);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
            return fb;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger?.Invoke($"[SpireVoice] GenerateAsync error: {ex.Message}");
            BotSreTelemetry.RecordError("spiregpt", ex.GetType().Name, ex.Message);
            SpireVoiceReply fb = BuildFallback(req);
            BotSreTelemetry.RecordVoiceGen("banter_fallback", normMode, sw.Elapsed.TotalMilliseconds, fb.IsSilent, isFallback: true, sanitizedTags: 0, jargonScrubbed: false);
            return fb;
        }
    }

    /// <summary>
    /// Computes per-mode sampling parameters and step-0 token logit biases scaled by
    /// <see cref="Config.BotInsanityLevel"/> and <see cref="SocialHawkesProcess"/> for social modes
    /// (<c>BANTER</c> / <c>CANVAS_CHAT</c>), conversational free-form chat (<c>FREE_CHAT</c>),
    /// while keeping <c>TUTOR</c> and <c>DIRECTIVE</c> unbiased and crisp/low-temperature.
    /// </summary>
    private static SgptGenerateOptions BuildGenerateOptions(
        SpireVoiceRequest req,
        int[] silentLeadIds,
        int[] niceLeadIds,
        int[] eosAndSpaceLeadIds,
        BotHumanDynamics? dynamics,
        out IReadOnlyDictionary<int, float>? step0Biases)
    {
        string normMode = NormalizeMode(req.Mode);
        bool isSocialMode = normMode == "BANTER" || normMode == "CANVAS_CHAT";
        bool isFreeChat = normMode == "FREE_CHAT";
        int defaultMaxTokens = isFreeChat ? FreeChatRouting.FreeChatMaxTokens : 48;
        int maxNew = Math.Clamp(req.MaxTokens > 0 ? req.MaxTokens : defaultMaxTokens, 8, 96);

        if (isFreeChat)
        {
            // Direct player free-chat: NEVER emit [SILENT], leading '[' tags, or empty EOS on step 0.
            var biases = new Dictionary<int, float>(silentLeadIds.Length + niceLeadIds.Length + eosAndSpaceLeadIds.Length);
            for (int i = 0; i < silentLeadIds.Length; i++)
                biases[silentLeadIds[i]] = -1e9f;
            for (int i = 0; i < eosAndSpaceLeadIds.Length; i++)
                biases[eosAndSpaceLeadIds[i]] = -1e9f;

            const float niceOpenerBias = -1.6f;
            for (int i = 0; i < niceLeadIds.Length; i++)
            {
                if (!biases.ContainsKey(niceLeadIds[i]))
                    biases[niceLeadIds[i]] = niceOpenerBias;
            }
            step0Biases = biases.Count > 0 ? biases : null;

            int insanity = Config.NormalizeBotInsanityLevel(Entry.Config?.BotInsanityLevel ?? Config.BotInsanityDefault);
            float freeTemp = (req.TemperatureOverride.HasValue && float.IsFinite(req.TemperatureOverride.Value))
                ? req.TemperatureOverride.Value
                : (req.Temperature > 0f && float.IsFinite(req.Temperature)
                    ? req.Temperature
                    : FreeChatRouting.GetFreeChatTemperature(insanity));
            freeTemp = Math.Clamp(freeTemp, 0.50f, 1.05f);

            return new SgptGenerateOptions
            {
                MaxNewTokens = maxNew,
                Temperature = freeTemp,
                TopP = 0.90f,
                RepetitionPenalty = 1.16f,
                Seed = NextNonZeroSeed(),
                StopStrings = new[] { "<|im_end|>", "\n<|mode:", "\nCTX:", "\nSTATE:", "\nUSER:" },
                Step0LogitBiases = step0Biases,
            };
        }

        if (isSocialMode)
        {
            int insanity = Config.NormalizeBotInsanityLevel(Entry.Config?.BotInsanityLevel ?? Config.BotInsanityDefault);
            float baseSilentBias = insanity switch
            {
                1 => +1.5f,   // Quiet: encourage restraint / [SILENT]
                2 => +0.3f,   // Chill: slight restraint
                3 => -1.8f,   // Lively: mostly talks!
                4 => -4.5f,   // Rowdy: rarely silent!
                _ => -1e9f,   // Level 5 Full Insanity: ban [SILENT] completely so all 3 bots talk!
            };

            float silentBias;
            if (normMode == "FREE_CHAT" || insanity >= 5)
            {
                // FREE_CHAT is direct human conversation -> NEVER emit [SILENT]
                silentBias = -1e9f;
            }
            else if (req.HawkesSilentLogitOffset.HasValue && float.IsFinite(req.HawkesSilentLogitOffset.Value))
            {
                silentBias = Math.Clamp(req.HawkesSilentLogitOffset.Value, -6.0f, +4.5f);
            }
            else if (dynamics != null)
            {
                // Blend Hawkes social burst/refractory offset with the user's Insanity dial
                float hawkesOffset = dynamics.ComputeSilentLogitOffset(req.SpeakerSeat, insanity);
                silentBias = Math.Clamp((0.55f * hawkesOffset) + (0.45f * baseSilentBias), -6.0f, +4.5f);
            }
            else
            {
                silentBias = baseSilentBias;
            }

            var biases = new Dictionary<int, float>(silentLeadIds.Length + niceLeadIds.Length + eosAndSpaceLeadIds.Length);
            for (int i = 0; i < silentLeadIds.Length; i++)
                biases[silentLeadIds[i]] = silentBias;

            // At L4/L5 (strong speak pressure), also ban EOS & leading whitespace on step 0 so
            // the model cannot dodge step-0 '[' suppression by emitting empty EOS or "\n[SILENT]".
            if (insanity >= 4 || silentBias <= -4.2f)
            {
                for (int i = 0; i < eosAndSpaceLeadIds.Length; i++)
                    biases[eosAndSpaceLeadIds[i]] = -1e9f;
            }

            // Gentle anti-repetition nudge against Qwen2.5-14B's frequent "Nice ..." opener
            const float niceOpenerBias = -1.6f;
            for (int i = 0; i < niceLeadIds.Length; i++)
            {
                if (!biases.ContainsKey(niceLeadIds[i]))
                    biases[niceLeadIds[i]] = niceOpenerBias;
            }

            step0Biases = biases.Count > 0 ? biases : null;

            float baseTemp = (req.TemperatureOverride.HasValue && float.IsFinite(req.TemperatureOverride.Value))
                ? req.TemperatureOverride.Value
                : insanity switch
                {
                    1 => 0.56f,
                    2 => 0.64f,
                    3 => 0.72f,
                    4 => 0.88f, // 2AM Mode: +0.16 hotter
                    _ => 0.96f, // Full 2AM Mode: +0.24 hotter
                };
            float arousal = dynamics != null ? dynamics.GetMood(req.SpeakerSeat).Arousal : 0f;
            bool isClown = string.Equals(req.Personality?.Trim(), "Clown", StringComparison.OrdinalIgnoreCase);
            float temp = Math.Clamp(baseTemp + (0.06f * arousal) + (isClown ? 0.05f : 0f), 0.48f, 1.05f);

            return new SgptGenerateOptions
            {
                MaxNewTokens = maxNew,
                Temperature = temp,
                TopP = 0.90f,
                RepetitionPenalty = 1.16f,
                Seed = NextNonZeroSeed(),
                StopStrings = new[] { "<|im_end|>", "\n<|mode:", "\nCTX:" },
                Step0LogitBiases = step0Biases,
            };
        }

        // TUTOR and DIRECTIVE: NEVER bias step-0 '[' (DIRECTIVE MUST start with [CMD:...]) and keep crisp/low-temp!
        step0Biases = null;
        float crispTemp = normMode == "TUTOR"
            ? 0.0f
            : Math.Clamp(req.Temperature > 0f ? Math.Min(req.Temperature, FreeChatRouting.DirectiveTemperature) : 0.15f, 0.0f, FreeChatRouting.DirectiveTemperature);

        return new SgptGenerateOptions
        {
            MaxNewTokens = maxNew,
            Temperature = crispTemp,
            TopP = 0.90f,
            RepetitionPenalty = 1.08f,
            Seed = crispTemp > 0f ? NextNonZeroSeed() : 0,
            StopStrings = new[] { "<|im_end|>", "\n<|mode:", "\nCTX:" },
        };
    }

    private static int NextNonZeroSeed()
    {
        long n = Interlocked.Increment(ref _sampleNonce);
        long mixed = Environment.TickCount64 ^ (n * unchecked((long)0x9E3779B97F4A7C15UL));
        int seed = (int)(mixed ^ (mixed >> 32)) & 0x7FFFFFFF;
        return seed == 0 ? 1 : seed;
    }

    private static int[] ResolveSilentLeadTokenIds(SgptTokenizer tokenizer)
    {
        var ids = new HashSet<int>();
        AddFirstEncodedToken(tokenizer, "[SILENT]", ids);
        AddFirstEncodedToken(tokenizer, " [SILENT]", ids);
        AddDirectPieceIfPresent(tokenizer, "[", ids);
        AddDirectPieceIfPresent(tokenizer, "\u0120[", ids);
        AddDirectPieceIfPresent(tokenizer, "[S", ids);
        AddDirectPieceIfPresent(tokenizer, "[SI", ids);
        AddDirectPieceIfPresent(tokenizer, "[SIL", ids);
        AddDirectPieceIfPresent(tokenizer, "[SILENT]", ids);
        return ids.ToArray();
    }

    private static int[] ResolveNiceLeadTokenIds(SgptTokenizer tokenizer)
    {
        var ids = new HashSet<int>();
        AddFirstEncodedToken(tokenizer, "Nice", ids);
        AddFirstEncodedToken(tokenizer, " Nice", ids);
        AddFirstEncodedToken(tokenizer, "nice", ids);
        AddDirectPieceIfPresent(tokenizer, "Nice", ids);
        AddDirectPieceIfPresent(tokenizer, "\u0120Nice", ids);
        AddDirectPieceIfPresent(tokenizer, "nice", ids);
        AddDirectPieceIfPresent(tokenizer, "\u0120nice", ids);
        return ids.ToArray();
    }

    private static int[] ResolveEosAndSpaceLeadTokenIds(SgptTokenizer tokenizer)
    {
        var ids = new HashSet<int>();
        foreach (int sid in tokenizer.StopTokenIds)
        {
            if (sid >= 0) ids.Add(sid);
        }
        AddFirstEncodedToken(tokenizer, "\n", ids);
        AddFirstEncodedToken(tokenizer, " ", ids);
        AddFirstEncodedToken(tokenizer, "\t", ids);
        AddDirectPieceIfPresent(tokenizer, "\u010A", ids); // GPT-2 ByteLevel '\n'
        AddDirectPieceIfPresent(tokenizer, "\u0120", ids); // GPT-2 ByteLevel ' '
        AddDirectPieceIfPresent(tokenizer, "\n", ids);
        AddDirectPieceIfPresent(tokenizer, " ", ids);
        return ids.ToArray();
    }

    private static void AddFirstEncodedToken(SgptTokenizer tokenizer, string text, HashSet<int> dst)
    {
        try
        {
            int[] enc = tokenizer.Encode(text, addBos: false);
            if (enc.Length > 0 && enc[0] >= 0)
                dst.Add(enc[0]);
        }
        catch { }
    }

    private static void AddDirectPieceIfPresent(SgptTokenizer tokenizer, string piece, HashSet<int> dst)
    {
        if (tokenizer.TryGetTokenId(piece, out int id) && id >= 0)
            dst.Add(id);
    }

    /// <summary>
    /// Formats a compact, deterministic prompt matching <c>companion SpireGPT schema</c> (&lt;=160 tok budget).
    /// </summary>
    public static string FormatPrompt(SpireVoiceRequest req) =>
        FormatPrompt(req, BotHumanDynamics.Shared);

    public static string FormatPrompt(SpireVoiceRequest req, BotHumanDynamics? dynamics)
    {
        string mode = NormalizeMode(req.Mode);
        if (mode == "FREE_CHAT")
        {
            string? liveMood = string.IsNullOrWhiteSpace(req.MoodTag) && dynamics != null
                ? dynamics.FormatPromptMoodTag(req.SpeakerSeat)
                : null;
            return FreeChatRouting.FormatFreeChatPrompt(req, moodTagOverride: liveMood);
        }

        string screen = string.IsNullOrWhiteSpace(req.Screen) ? "COMBAT" : req.Screen.Trim().ToUpperInvariant();
        string personality = string.IsNullOrWhiteSpace(req.Personality)
            ? (mode == "TUTOR" ? "Grandmaster" : "Balanced")
            : req.Personality.Trim();
        string relation = string.IsNullOrWhiteSpace(req.RelationDynamic) ? "Neutral" : req.RelationDynamic.Trim();
        string character = string.IsNullOrWhiteSpace(req.Character) ? "Ironclad" : req.Character.Trim();

        var lines = new List<string>(8)
        {
            $"<|mode:{mode}|>"
        };

        // CTX line matching schema.py _format_state_line
        var ctxParts = new List<string>(5);
        string rnd = (screen == "COMBAT" && req.RoundNumber > 0) ? $" R{req.RoundNumber}" : "";
        ctxParts.Add($"A{Math.Max(1, req.Act)} F{Math.Max(1, req.Floor)} {screen}{rnd}");
        ctxParts.Add($"S{req.SpeakerSeat} {character}");

        if (!string.IsNullOrWhiteSpace(req.StateSummary))
            ctxParts.Add(CompactStr(req.StateSummary, 140));

        var personaBits = new StringBuilder();
        personaBits.Append("P:").Append(personality);
        if (mode == "BANTER" || mode == "DIRECTIVE" || mode == "CANVAS_CHAT" || mode == "FREE_CHAT")
            personaBits.Append(',').Append(relation);
        ctxParts.Add(personaBits.ToString());

        lines.Add("CTX: " + string.Join(" | ", ctxParts));

        // Dedicated PERS: header matching companion SpireGPT schema _format_personality_line + live MOOD tag
        var persBits = new List<string>(3);
        string oceanTag = !string.IsNullOrWhiteSpace(req.OceanTag)
            ? req.OceanTag
            : (string.Equals(personality, "Clown", StringComparison.OrdinalIgnoreCase)
                ? BotTheSpire.Brain.BotSoul.CanonicalOceanForPersonality("Clown")
                : "");
        if (!string.IsNullOrWhiteSpace(oceanTag))
            persBits.Add(CompactStr(oceanTag, 40));
        if (!string.IsNullOrWhiteSpace(req.Quirk))
            persBits.Add("Q:" + CompactStr(req.Quirk, 48));
        string moodTag = !string.IsNullOrWhiteSpace(req.MoodTag)
            ? CompactStr(req.MoodTag, 24)
            : ((mode == "BANTER" || mode == "CANVAS_CHAT" || mode == "FREE_CHAT") && dynamics != null
                ? dynamics.FormatPromptMoodTag(req.SpeakerSeat)
                : "");
        if (!string.IsNullOrWhiteSpace(moodTag))
            persBits.Add(moodTag);
        if (persBits.Count > 0)
            lines.Add("PERS: " + string.Join(" | ", persBits));

        string? recentLine = FormatRecentSquadChatLine(req.RecentSquadChat, maxMsgs: mode == "DIRECTIVE" ? 2 : 3, maxChars: mode == "DIRECTIVE" ? 48 : 54);

        if (mode == "TUTOR")
        {
            if (!string.IsNullOrWhiteSpace(req.NetLine))
            {
                lines.Add("NET: " + CompactStr(req.NetLine, 140));
            }
            else if (req.PwinPct.HasValue)
            {
                string pw = string.Format(CultureInfo.InvariantCulture, "pwin={0:0.0}%", req.PwinPct.Value);
                if (req.DeltaPwinPp.HasValue)
                    pw += string.Format(CultureInfo.InvariantCulture, "({0:+0.0;-0.0;+0.0}pp)", req.DeltaPwinPp.Value);
                lines.Add("NET: " + pw);
            }
            if (!string.IsNullOrWhiteSpace(req.GlossaryLine))
                lines.Add("GLOSS: " + CompactStr(req.GlossaryLine, 96));
            if (req.EmergentTags != null && req.EmergentTags.Length > 0)
                lines.Add("TAG: " + string.Join(", ", req.EmergentTags.Take(3)));
            string q = string.IsNullOrWhiteSpace(req.RecentChat) ? "Why #1 move?" : CompactStr(req.RecentChat, 72);
            lines.Add("Q: " + q);
        }
        else if (mode == "DIRECTIVE")
        {
            var optBits = new List<string>(3);
            if (req.ValidArchetypes != null && req.ValidArchetypes.Length > 0)
            {
                var tilts = req.ValidArchetypes.Where(a => !string.Equals(a, "Auto", StringComparison.OrdinalIgnoreCase)).Take(5);
                string tJoined = string.Join(",", tilts);
                if (!string.IsNullOrEmpty(tJoined)) optBits.Add("TILTS:" + tJoined);
            }
            if (req.ValidEnemies != null && req.ValidEnemies.Length > 0)
                optBits.Add("FOES:" + string.Join(",", req.ValidEnemies.Take(3)));
            if (req.EmergentTags != null && req.EmergentTags.Length > 0)
                optBits.Add("TAG:" + string.Join(",", req.EmergentTags.Take(2)));
            if (optBits.Count > 0)
                lines.Add("OPT: " + string.Join(" | ", optBits));
            if (!string.IsNullOrWhiteSpace(req.CanvasEvent))
                lines.Add("CANVAS: " + CompactStr(req.CanvasEvent, 84));
            if (!string.IsNullOrEmpty(recentLine))
                lines.Add(recentLine);
            lines.Add("CHAT: " + CompactStr(req.RecentChat, 120));
        }
        else if (mode == "CANVAS_CHAT")
        {
            if (!string.IsNullOrWhiteSpace(req.CanvasEvent))
                lines.Add("CANVAS: " + CompactStr(req.CanvasEvent, 96));
            if (req.PwinPct.HasValue || (req.EmergentTags != null && req.EmergentTags.Length > 0))
            {
                var metaBits = new List<string>(2);
                if (req.PwinPct.HasValue)
                {
                    string pw = string.Format(CultureInfo.InvariantCulture, "pwin={0:0}%", req.PwinPct.Value);
                    if (req.DeltaPwinPp.HasValue)
                        pw += string.Format(CultureInfo.InvariantCulture, "({0:+0.0;-0.0;+0.0}pp)", req.DeltaPwinPp.Value);
                    metaBits.Add(pw);
                }
                if (req.EmergentTags != null && req.EmergentTags.Length > 0)
                    metaBits.Add("TAG:" + string.Join(",", req.EmergentTags.Take(2)));
                if (metaBits.Count > 0)
                    lines.Add(string.Join(" ", metaBits));
            }
            if (!string.IsNullOrWhiteSpace(req.EventDetail))
                lines.Add("FACT: " + CompactStr(req.EventDetail, 110));
            if (!string.IsNullOrEmpty(recentLine))
                lines.Add(recentLine);
            else if (!string.IsNullOrWhiteSpace(req.RecentChat))
                lines.Add("RECENT: " + CompactStr(req.RecentChat, 100));
        }
        else // BANTER
        {
            string ev = !string.IsNullOrWhiteSpace(req.EventType)
                ? req.EventType.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(req.CanvasEvent) ? "CANVAS" : "BLUNDER");
            var evBits = new List<string>(3) { $"EV:{ev}" };
            if (req.PwinPct.HasValue)
            {
                string pw = string.Format(CultureInfo.InvariantCulture, "pwin={0:0}%", req.PwinPct.Value);
                if (req.DeltaPwinPp.HasValue)
                    pw += string.Format(CultureInfo.InvariantCulture, "({0:+0.0;-0.0;+0.0}pp)", req.DeltaPwinPp.Value);
                evBits.Add(pw);
            }
            if (req.EmergentTags != null && req.EmergentTags.Length > 0)
                evBits.Add("TAG:" + string.Join(",", req.EmergentTags.Take(2)));
            lines.Add(string.Join(" ", evBits));

            if (!string.IsNullOrWhiteSpace(req.CanvasEvent))
                lines.Add("CANVAS: " + CompactStr(req.CanvasEvent, 96));
            if (!string.IsNullOrWhiteSpace(req.EventDetail))
                lines.Add("FACT: " + CompactStr(req.EventDetail, 130));
            if (!string.IsNullOrEmpty(recentLine))
                lines.Add(recentLine);
            else if (!string.IsNullOrWhiteSpace(req.RecentChat))
                lines.Add("RECENT: " + CompactStr(req.RecentChat, 100));
            if (!string.IsNullOrWhiteSpace(req.GlossaryLine))
                lines.Add("GLOSS: " + CompactStr(req.GlossaryLine, 64));
        }

        return string.Join("\n", lines);
    }

    private static string? FormatRecentSquadChatLine(string[]? recentSquadChat, int maxMsgs, int maxChars)
    {
        if (recentSquadChat == null || recentSquadChat.Length == 0) return null;
        var tail = new List<string>(maxMsgs);
        int start = Math.Max(0, recentSquadChat.Length - maxMsgs);
        for (int i = start; i < recentSquadChat.Length; i++)
        {
            string clean = CompactStr(recentSquadChat[i], maxChars);
            if (!string.IsNullOrEmpty(clean))
                tail.Add(clean);
        }
        return tail.Count > 0 ? "RECENT: " + string.Join(" // ", tail) : null;
    }

    /// <summary>
    /// Parses raw SpireGPT output into clean spoken text + structured control tokens:
    /// <c>[SILENT]</c>, <c>[DOODLE:...]</c>, and <c>[CMD:...]</c> (case-insensitive, whitelisted doodles,
    /// truncated trailing tag stripping, and optional non-Tutor pwin jargon scrubbing).
    /// Returns null if output is invalid or leaks prompt headers (signaling fallback).
    /// </summary>
    public static SpireVoiceReply? ParseReply(string rawText, string mode, double latencyMs = 0.0, string source = "spiregpt")
    {
        return ParseReply(rawText, mode, latencyMs, source, tutorModeEnabled: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled, out _, out _);
    }

    public static SpireVoiceReply? ParseReply(
        string rawText,
        string mode,
        double latencyMs,
        string source,
        bool tutorModeEnabled,
        out int sanitizedTags,
        out bool jargonScrubbed,
        string? prompt = null)
    {
        var parsed = SpireGptTextSanitizer.ParseAndSanitizeReply(rawText, mode, tutorModeEnabled);
        sanitizedTags = parsed.SanitizedTags;
        jargonScrubbed = parsed.JargonScrubbed;
        if (!parsed.IsValid)
            return null;

        return new SpireVoiceReply
        {
            Text = parsed.Text,
            IsSilent = parsed.IsSilent,
            DoodleCommand = parsed.DoodleCommand,
            DirectiveCommands = parsed.DirectiveCommands,
            Source = source,
            LatencyMs = latencyMs,
            Prompt = BanterFlightRecorder.Truncate(prompt, BanterFlightRecorder.MaxPromptChars),
            RawOutput = BanterFlightRecorder.Truncate(rawText, BanterFlightRecorder.MaxRawOutputChars),
        };
    }

    public static string BuildSystemPrompt(string mode)
    {
        string normMode = NormalizeMode(mode);
        return normMode switch
        {
            "TUTOR" => "You are SpireGPT in TUTOR mode. Translate SpireNet logits, Δpwin, ablations, and glossary into 1-2 crisp, plain-English sentences. Never invent cards, relics, or stats.",
            "DIRECTIVE" => "You are SpireGPT in DIRECTIVE mode. Emit valid [CMD:...] control tokens first, then a terse in-character confirmation (1 short sentence). Never invent unsupported commands.",
            "CANVAS_CHAT" => "You are SpireGPT in CANVAS_CHAT mode. React to shared map sketches (Sketch-CNN), route vetoes, and recent squad chat in 1-2 crisp sentences, or emit [SILENT] when restraint fits. Match your OCEAN traits and quirk. Optionally append one valid [DOODLE:<kind>].",
            "FREE_CHAT" => "You are SpireGPT in FREE_CHAT mode. Reply directly to what the human player typed in squad chat like a witty, sharp Discord co-op friend (1-2 short sentences max). Ground your banter in real HP, floor, enemies, or deck context and match your personality, OCEAN traits, and quirk. Never reply with robotic 'Copy that!' / 'Got it!' acks, [CMD:...], or [SILENT]; optional trailing [DOODLE:<kind>].",
            _ => "You are SpireGPT in BANTER mode. Reply like a dry, sharp Discord friend watching a Slay the Spire 2 co-op run. 1-2 short sentences max, or [SILENT] if nothing needs to be said. Match your OCEAN traits and quirk. Optional trailing [DOODLE:<kind>]. Zero cringe.",
        };
    }

    private static string WrapChatTemplate(string mode, string userPrompt)
    {
        string sys = BuildSystemPrompt(mode);
        return $"<|im_start|>system\n{sys}<|im_end|>\n<|im_start|>user\n{userPrompt}<|im_end|>\n<|im_start|>assistant\n";
    }

    private SpireVoiceReply BuildFallback(SpireVoiceRequest req, string? prompt = null, string? rawOutput = null, double latencyMs = 0.0)
    {
        if (_fallbackProvider != null)
        {
            try
            {
                SpireVoiceReply fb = _fallbackProvider(req);
                if (fb != null) return fb;
            }
            catch { }
        }
        if (string.IsNullOrEmpty(prompt) && string.IsNullOrEmpty(rawOutput) && latencyMs <= 0.0)
        {
            return SpireVoiceReply.SilentFallback;
        }
        return new SpireVoiceReply
        {
            Text = "",
            IsSilent = true,
            DoodleCommand = null,
            DirectiveCommands = Array.Empty<string>(),
            Source = "fallback",
            LatencyMs = latencyMs,
            Prompt = BanterFlightRecorder.Truncate(prompt, BanterFlightRecorder.MaxPromptChars),
            RawOutput = BanterFlightRecorder.Truncate(rawOutput, BanterFlightRecorder.MaxRawOutputChars),
        };
    }

    internal static void RecordVoiceSilence(
        SpireVoiceRequest req,
        string normMode,
        string source,
        string reason,
        string? prompt,
        string? rawOutput,
        double latencyMs)
    {
        try
        {
            string trigger = !string.IsNullOrWhiteSpace(req.EventType) ? req.EventType : normMode;
            var ctx = new BanterFlightContext
            {
                RunSeed = "",
                Act = req.Act,
                Floor = req.Floor,
                Room = req.Screen ?? "",
                Round = req.RoundNumber,
                Screen = req.Screen ?? "",
                Seat = req.SpeakerSeat,
                Speaker = $"S{req.SpeakerSeat}/{req.Character}",
                Character = req.Character ?? "",
                Personality = req.Personality ?? "",
                InsanityLevel = Config.NormalizeBotInsanityLevel(Entry.Config?.BotInsanityLevel ?? Config.BotInsanityDefault),
                HawkesIntensity = req.SpeakerSeat >= 0 && req.SpeakerSeat < BotHumanDynamics.MaxSeats
                    ? BotHumanDynamics.Shared.Hawkes.GetIntensity(req.SpeakerSeat)
                    : 0.0,
                ParetoTier = req.SpeakerSeat >= 0 && req.SpeakerSeat < BotHumanDynamics.MaxSeats
                    ? BotHumanDynamics.Shared.GetSeat(req.SpeakerSeat).LastImpulse.Tier.ToString()
                    : "Calm",
            };
            BanterFlightRecorder.RecordSilence(
                in ctx,
                trigger: trigger,
                source: source,
                reason: reason,
                prompt: prompt,
                rawOutput: rawOutput,
                latencyMs: latencyMs);
        }
        catch { }
    }

    private static string NormalizeMode(string? mode)
    {
        string m = (mode ?? "BANTER").Trim().ToUpperInvariant();
        return m switch
        {
            "TUTOR" => "TUTOR",
            "DIRECTIVE" => "DIRECTIVE",
            "CANVAS" or "CANVAS_CHAT" => "CANVAS_CHAT",
            "FREE_CHAT" or "FREECHAT" or "CHAT" => "FREE_CHAT",
            _ => "BANTER",
        };
    }

    private static string CompactStr(string? s, int maxChars)
    {
        string clean = CollapseWhitespace(s);
        if (clean.Length <= maxChars) return clean;
        return clean.Substring(0, Math.Max(1, maxChars - 1)).TrimEnd(' ', ',', ';', ':') + "…";
    }

    private static string CollapseWhitespace(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        bool prevSpace = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        SpireGptRunner? toDispose = null;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = _runner;
            _runner = null;
        }
        try { toDispose?.Dispose(); } catch { }
    }
}
