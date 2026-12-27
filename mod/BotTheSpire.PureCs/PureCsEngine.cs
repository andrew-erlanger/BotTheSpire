using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotTheSpire.PureCs.Runtime;
using BotTheSpire.PureCs.Telemetry;
using BotTheSpire.PureCs.Tokenizer;

namespace BotTheSpire.PureCs;

public readonly struct PwinPlattConfig
{
    public const float DefaultFloorScale = 48f;

    public float A { get; init; }
    public float B { get; init; }
    public float C { get; init; }
    public float FloorScale { get; init; }
    public bool Enabled { get; init; }

    public static PwinPlattConfig TryParse(string? metaJson)
    {
        if (string.IsNullOrWhiteSpace(metaJson))
            return default;
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return default;
            if (!TryGetFiniteFloat(root, "pwin_platt_a", out float a))
                return default;
            float b = TryGetFiniteFloat(root, "pwin_platt_b", out float bv) ? bv : 0f;
            float c = TryGetFiniteFloat(root, "pwin_platt_c", out float cv) ? cv : 0f;
            float fs = TryGetFiniteFloat(root, "pwin_platt_floor_scale", out float fsv) && fsv > 0f
                ? fsv
                : DefaultFloorScale;
            return new PwinPlattConfig
            {
                A = a,
                B = b,
                C = c,
                FloorScale = fs,
                Enabled = true,
            };
        }
        catch
        {
            return default;
        }
    }

    public float Calibrate(float pwinLogit, int floor)
    {
        float raw = float.IsFinite(pwinLogit) ? pwinLogit : 0f;
        float z;
        if (Enabled)
        {
            int f = floor <= 0 ? 1 : Math.Clamp(floor, 0, 60);
            float scale = FloorScale > 0f && float.IsFinite(FloorScale) ? FloorScale : DefaultFloorScale;
            z = A * raw + C * (f / scale) + B;
        }
        else
        {
            z = raw;
        }
        z = Math.Clamp(z, -30f, 30f);
        return 1f / (1f + MathF.Exp(-z));
    }

    private static bool TryGetFiniteFloat(JsonElement root, string name, out float value)
    {
        value = 0f;
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number)
            return false;
        if (!el.TryGetDouble(out double d) || !double.IsFinite(d))
            return false;
        value = (float)d;
        return float.IsFinite(value);
    }
}

public readonly struct PureCsReply
{
    public bool Ok { get; init; }
    public bool NoValidAction { get; init; }
    public string Error { get; init; }
    public int ActionRow { get; init; }
    public int ActionSeat { get; init; }
    public int BestAiRow { get; init; }
    public int BestAiSeat { get; init; }
    public float ActionLogit { get; init; }
    public float BestAiLogit { get; init; }
    public float Prob { get; init; }
    public int Top1Row { get; init; }
    public int Top2Row { get; init; }
    public float Top1Logit { get; init; }
    public float Top2Logit { get; init; }
    public float Top1Prob { get; init; }
    public float Top2Prob { get; init; }
    public float[]? ActionLogits { get; init; }
    public float[]? ActionProbs { get; init; }
    public float Value { get; init; }
    public float Pwin { get; init; }
    public float PwinLogit { get; init; }
    public bool PwinCalibrated { get; init; }
    public string Model { get; init; }
    public double InferMs { get; init; }
    /// <summary>Shinigami Eyes neural glass-box read of this decision; null unless <see cref="PureCsEngine.CaptureTelemetry"/> was ON.</summary>
    public NeuralTelemetrySnapshot? Telemetry { get; init; }
}

public readonly struct ActionMaskSelection
{
    public bool HasValidAction { get; init; }
    public int ChosenRow { get; init; }
    public int Top1Row { get; init; }
    public int Top2Row { get; init; }
    public float Top1Logit { get; init; }
    public float Top2Logit { get; init; }
    public float Top1Prob { get; init; }
    public float Top2Prob { get; init; }
    public float[] Probs { get; init; }
    public string Reason { get; init; }
}

/// <summary>
/// Self-contained pure-C# .NET 9 SIMD SpireNet inference engine.
/// Zero native libraries, zero Python, zero subprocesses, zero sockets.
/// Loads compiled .btsm models + vocab.json and runs single-frame tokenization +
/// SIMD graph execution completely in-process.
/// </summary>
/// <summary>The model a (character, partySize) request resolves to, with the Platt calibration that will be applied.</summary>
public readonly struct ModelRouteInfo
{
    public bool Ok { get; init; }
    public ModelRouteSlot Slot { get; init; }
    public string ModelName { get; init; }
    public PwinPlattConfig Platt { get; init; }
    public int PartySize { get; init; }
}

public sealed class PureCsEngine : IDisposable
{
    private sealed class Specialist
    {
        public string Name { get; init; } = "";
        public ModelFileClass Class { get; init; }
        public BtsmModel Model { get; init; } = null!;
        public SpireTokenizer Tokenizer { get; init; } = null!;
        public MiniOnnxRunner Runner { get; init; } = null!;
        public PwinPlattConfig Platt { get; init; }
        public object Lock { get; } = new();
        // Shinigami Eyes: built lazily on the first telemetry-ON call (guarded by Lock); never touched when OFF.
        public NeuralTelemetryTap? Tap;
    }

    /// <summary>Lazy-cataloged <c>SOLO-&lt;CHAR&gt;-*.btsm</c> metadata (0 MB weights until first 1P request for that class).</summary>
    private sealed class LazySoloEntry
    {
        public string Name { get; init; } = "";
        public string Path { get; init; } = "";
        public ModelFileClass Class { get; init; }
        public PwinPlattConfig Platt { get; init; }
        public bool Failed;
    }

    /// <summary>Role-separated slots: a COOP stem never registers as a 1P specialist and SOLO-UNIVERSAL never as co-op.</summary>
    private sealed class Slots
    {
        public Specialist? SoloUniversal;
        public Specialist? CoopPrimary;
        public Specialist? Generic;
        public readonly Dictionary<string, Specialist> SoloByChar = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, Specialist> CoopByChar = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, LazySoloEntry> LazySoloByChar = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<Specialist> All = new();
        // At most 1 lazily-loaded solo specialist stays resident in RAM (evicted on character switch).
        public string? ActiveLazySoloChar;
        public Specialist? ActiveLazySolo;
    }

    public const string ExtraModelDirsEnvVar = "BOT_THE_SPIRE_EXTRA_MODEL_DIRS";

    private readonly Slots _slots;
    private readonly VocabIndex _vocab;
    private readonly Action<string>? _log;
    private readonly object _lazyLoadLock = new();
    private volatile ModelInventory _inventory;
    private readonly string _fallbackName;
    private readonly PwinPlattConfig _fallbackPlatt;
    private readonly Random _rng = new();
    private readonly object _statsLock = new();

    private long _totalCalls;
    private double _totalMs;
    private double _lastMs;
    private double _maxMs;

    /// <summary>
    /// Opt-in Shinigami Eyes capture (default OFF). When OFF, <see cref="Infer"/> runs the exact untapped
    /// tokenizer + graph path with zero extra allocations. When ON, each reply carries a
    /// <see cref="NeuralTelemetrySnapshot"/>; logits/value/pwin are bit-for-bit unchanged.
    /// </summary>
    public volatile bool CaptureTelemetry;

    /// <summary>
    /// <see cref="NeuralTelemetrySnapshot.Source"/> stamped on captured snapshots: <see cref="NeuralTelemetrySnapshot.SourcePureCs"/>
    /// for the live brain, <see cref="NeuralTelemetrySnapshot.SourceShadow"/> for the Shinigami shadow engine.
    /// </summary>
    public string TelemetrySource { get; set; } = NeuralTelemetrySnapshot.SourcePureCs;

    public double LoadMs { get; }
    public int Threads { get; }
    public int SkippedCorruptCount { get; }
    /// <summary>Primary (co-op / legacy) model: co-op → generic → SOLO-UNIVERSAL → first loaded/cataloged.</summary>
    public string PrimaryModelName => _fallbackName;
    public PwinPlattConfig PrimaryPlatt => _fallbackPlatt;
    /// <summary>Stems of every currently resident model (eager models plus at most one active lazy solo specialist).</summary>
    public IReadOnlyCollection<string> LoadedCharacters
    {
        get
        {
            lock (_lazyLoadLock)
            {
                if (_slots.ActiveLazySolo == null)
                    return _slots.All.Select(s => s.Name).ToArray();
                var list = new List<string>(_slots.All.Count + 1);
                foreach (var s in _slots.All) list.Add(s.Name);
                list.Add(_slots.ActiveLazySolo.Name);
                return list;
            }
        }
    }
    /// <summary>Stems of all lazily-cataloged <c>SOLO-&lt;CHAR&gt;-*</c> specialists (0 MB weights until first 1P use).</summary>
    public IReadOnlyCollection<string> CatalogedSoloSpecialists
    {
        get
        {
            lock (_lazyLoadLock)
            {
                return _slots.LazySoloByChar.Values
                    .Where(e => !e.Failed)
                    .Select(e => e.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }
    }
    /// <summary>Stem of the currently resident lazily-loaded solo specialist, or "" when none is loaded.</summary>
    public string ActiveLazySoloModelName
    {
        get
        {
            lock (_lazyLoadLock) { return _slots.ActiveLazySolo?.Name ?? ""; }
        }
    }
    public ModelInventory Inventory => _inventory;
    /// <summary>Stem of the dedicated 1P SOLO-UNIVERSAL model, or "" when none is loaded.</summary>
    public string SoloUniversalModelName => _slots.SoloUniversal?.Name ?? "";
    public bool HasSoloUniversal => _slots.SoloUniversal != null;
    /// <summary>Stem of the primary co-op model (COOP token), or "" when none is loaded.</summary>
    public string CoopModelName => _slots.CoopPrimary?.Name ?? "";

    public (long Calls, double AvgMs, double LastMs, double MaxMs) GetStats()
    {
        lock (_statsLock)
        {
            return (_totalCalls, _totalCalls > 0 ? _totalMs / _totalCalls : 0.0, _lastMs, _maxMs);
        }
    }

    private PureCsEngine(
        Slots slots,
        VocabIndex vocab,
        Action<string>? log,
        string fallbackName,
        PwinPlattConfig fallbackPlatt,
        double loadMs,
        int threads,
        int skippedCorruptCount)
    {
        _slots = slots;
        _vocab = vocab;
        _log = log;
        _fallbackName = fallbackName;
        _fallbackPlatt = fallbackPlatt;
        _inventory = BuildInventory(slots);
        LoadMs = loadMs;
        Threads = threads;
        SkippedCorruptCount = skippedCorruptCount;
    }

    private static ModelInventory BuildInventory(Slots slots) => new()
    {
        HasSoloUniversal = slots.SoloUniversal != null,
        HasCoopPrimary = slots.CoopPrimary != null,
        HasGeneric = slots.Generic != null,
        SoloSpecialistCharacters = slots.SoloByChar.Keys
            .Concat(slots.LazySoloByChar.Where(kv => !kv.Value.Failed).Select(kv => kv.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray(),
        CoopCharacters = slots.CoopByChar.Keys.ToArray(),
    };

    /// <summary>
    /// Lists all model directories discovered for <paramref name="modDir"/> in priority order:
    /// primary <c>&lt;modDir&gt;/models</c>, sibling <c>&lt;modsParent&gt;/BotTheSpire*/models</c>
    /// (companion Workshop packs), and <c>BOT_THE_SPIRE_EXTRA_MODEL_DIRS</c>.
    /// </summary>
    public static IReadOnlyList<string> DiscoverModelDirs(string modDir) =>
        DiscoverModelDirs(modDir, extraDirsEnv: null);

    public static IReadOnlyList<string> DiscoverModelDirs(string modDir, string? extraDirsEnv) =>
        DiscoverModelDirsWithMode(modDir, extraDirsEnv).Select(d => d.Dir).ToArray();

    private static List<(string Dir, bool SoloOnly)> DiscoverModelDirsWithMode(string modDir, string? extraDirsEnv)
    {
        var dirs = new List<(string Dir, bool SoloOnly)>();
        if (string.IsNullOrEmpty(modDir)) return dirs;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAdd(string candidate, bool soloOnly)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate)) return;
            string norm;
            try
            {
                norm = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return;
            }
            if (!seen.Add(norm)) return;
            dirs.Add((norm, soloOnly));
        }

        TryAdd(Path.Combine(modDir, "models"), soloOnly: false);

        try
        {
            string fullModDir = Path.GetFullPath(modDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? modsParent = Directory.GetParent(fullModDir)?.FullName;
            if (!string.IsNullOrEmpty(modsParent) && Directory.Exists(modsParent))
            {
                foreach (string sib in Directory.GetDirectories(modsParent).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(sib);
                    if (!name.StartsWith("BotTheSpire", StringComparison.OrdinalIgnoreCase)) continue;
                    string normSib = Path.GetFullPath(sib).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(normSib, fullModDir, StringComparison.OrdinalIgnoreCase)) continue;
                    TryAdd(Path.Combine(normSib, "models"), soloOnly: true);
                }
            }
        }
        catch
        {
            // Never fail primary mod load if the parent directory cannot be enumerated.
        }

        string? rawExtra = extraDirsEnv ?? Environment.GetEnvironmentVariable(ExtraModelDirsEnvVar);
        if (!string.IsNullOrWhiteSpace(rawExtra))
        {
            foreach (string part in rawExtra.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string cleaned = part.Trim().Trim('"', '\'');
                if (!string.IsNullOrEmpty(cleaned))
                    TryAdd(cleaned, soloOnly: true);
            }
        }

        return dirs;
    }

    public static bool HasAssets(string modDir) => HasAssets(modDir, includeStem: null);

    /// <summary>True when the mod dir has vocab + at least one matching .btsm in primary, sibling <c>BotTheSpire*/models</c>, or extra model dirs.</summary>
    public static bool HasAssets(string modDir, Func<string, bool>? includeStem)
    {
        if (string.IsNullOrEmpty(modDir)) return false;
        string vocabPath = Path.Combine(modDir, "vocab", "vocab.json");
        if (!File.Exists(vocabPath)) return false;
        foreach (var (dir, soloOnly) in DiscoverModelDirsWithMode(modDir, extraDirsEnv: null))
        {
            if (Directory.GetFiles(dir, "*.btsm").Any(f =>
                {
                    string stem = Path.GetFileNameWithoutExtension(f);
                    return (!soloOnly || ModelRoutingSelector.IsSoloPackStem(stem))
                        && (includeStem == null || includeStem(stem));
                }))
                return true;
        }
        return false;
    }

    /// <summary>True when <c>models/SOLO-UNIVERSAL*.btsm</c> (plus vocab) is installed.</summary>
    public static bool HasSoloUniversalAssets(string modDir) => HasAssets(modDir, ModelRoutingSelector.IsSoloUniversalStem);

    /// <summary>True when any 1P solo model (<c>SOLO-&lt;CHAR&gt;-*.btsm</c>, legacy <c>&lt;CHAR&gt;-*.btsm</c>, or <c>SOLO-UNIVERSAL*.btsm</c>) plus vocab is installed.</summary>
    public static bool HasSoloAssets(string modDir) => HasAssets(modDir, ModelRoutingSelector.IsSoloStem);

    /// <summary>
    /// Fast, zero-weight directory catalog of installed 1P solo <c>.btsm</c> assets under <paramref name="modDir"/>
    /// (primary <c>models/</c>, sibling <c>BotTheSpire*/models</c>, and <c>BOT_THE_SPIRE_EXTRA_MODEL_DIRS</c>),
    /// using the same deduplication and role-classification rules as <see cref="LoadFromModDir"/>.
    /// </summary>
    public static (int SpecialistCount, string SoloUniversalModelName, string[] SpecialistStems) ScanSoloCatalog(string modDir)
    {
        if (string.IsNullOrEmpty(modDir))
            return (0, "", Array.Empty<string>());
        string vocabPath = Path.Combine(modDir, "vocab", "vocab.json");
        if (!File.Exists(vocabPath))
            return (0, "", Array.Empty<string>());

        var lazyByChar = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var eagerByChar = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string soloUniversal = "";

        foreach (var (dir, soloOnly) in DiscoverModelDirsWithMode(modDir, extraDirsEnv: null))
        {
            string[] files = Directory.GetFiles(dir, "*.btsm")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (string path in files)
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                if (soloOnly && !ModelRoutingSelector.IsSoloPackStem(stem)) continue;
                if (!ModelRoutingSelector.IsSoloStem(stem)) continue;

                ModelFileClass cls = ModelRoutingSelector.Classify(stem);
                if (cls.Role == ModelFileRole.SoloUniversal)
                {
                    if (string.IsNullOrEmpty(soloUniversal))
                        soloUniversal = stem;
                }
                else if (cls.Role == ModelFileRole.SoloSpecialist && cls.Character != null)
                {
                    if (ModelRoutingSelector.IsLazySoloSpecialistStem(stem))
                    {
                        if (!lazyByChar.ContainsKey(cls.Character) && !eagerByChar.ContainsKey(cls.Character))
                            lazyByChar[cls.Character] = stem;
                    }
                    else if (!lazyByChar.ContainsKey(cls.Character) && !eagerByChar.ContainsKey(cls.Character))
                    {
                        eagerByChar[cls.Character] = stem;
                    }
                }
            }
        }

        string[] stems = lazyByChar.Values
            .Concat(eagerByChar.Values)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (stems.Length, soloUniversal, stems);
    }

    public static PureCsEngine LoadFromModDir(string modDir, int threads = 4, Action<string>? log = null, Func<string, bool>? includeStem = null)
    {
        List<(string Dir, bool SoloOnly)> dirs = DiscoverModelDirsWithMode(modDir, extraDirsEnv: null);
        if (dirs.Count == 0)
            throw new DirectoryNotFoundException($"No models directory found for {modDir}");
        string vocabPath = Path.Combine(modDir, "vocab", "vocab.json");
        return LoadCore(dirs, vocabPath, threads, log, includeStem);
    }

    public static PureCsEngine Load(string modelsDir, string vocabPath, int threads = 4, Action<string>? log = null, Func<string, bool>? includeStem = null) =>
        LoadCore(new[] { (modelsDir, SoloOnly: false) }, vocabPath, threads, log, includeStem);

    public static PureCsEngine Load(IReadOnlyList<string> modelsDirs, string vocabPath, int threads = 4, Action<string>? log = null, Func<string, bool>? includeStem = null) =>
        LoadCore(modelsDirs.Select(d => (d, SoloOnly: false)).ToArray(), vocabPath, threads, log, includeStem);

    private static PureCsEngine LoadCore(
        IReadOnlyList<(string Dir, bool SoloOnly)> modelDirs,
        string vocabPath,
        int threads,
        Action<string>? log,
        Func<string, bool>? includeStem)
    {
        var sw = Stopwatch.StartNew();
        threads = Math.Clamp(threads, 1, 8);
        var vocab = VocabIndex.Load(vocabPath);
        if (modelDirs.Count == 0)
            throw new DirectoryNotFoundException("No model directories supplied");

        var btsmFiles = new List<(string Path, string Stem)>();
        foreach (var (dir, soloOnly) in modelDirs)
        {
            string[] files = Directory.GetFiles(dir, "*.btsm")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (string path in files)
            {
                string stem = Path.GetFileNameWithoutExtension(path);
                if (soloOnly && !ModelRoutingSelector.IsSoloPackStem(stem)) continue;
                if (includeStem != null && !includeStem(stem)) continue;
                btsmFiles.Add((path, stem));
            }
        }
        if (btsmFiles.Count == 0)
            throw new FileNotFoundException($"No .btsm model files found in {string.Join(", ", modelDirs.Select(d => d.Dir))}");

        var slots = new Slots();
        int skippedCorrupt = 0;
        Exception? lastLoadError = null;

        foreach (var (path, stem) in btsmFiles)
        {
            ModelFileClass cls = ModelRoutingSelector.Classify(stem);
            if (ModelRoutingSelector.IsLazySoloSpecialistStem(stem) && cls.Character != null)
            {
                if (slots.LazySoloByChar.ContainsKey(cls.Character) || slots.SoloByChar.ContainsKey(cls.Character))
                {
                    log?.Invoke($"[PureCs] INFO: Duplicate solo specialist '{stem}' for {cls.Character}; keeping first discovered model");
                    continue;
                }
                try
                {
                    string embeddedMeta = BtsmModel.PeekMetaJson(path);
                    PwinPlattConfig platt = LoadPlattForModel(path, embeddedMeta);
                    slots.LazySoloByChar[cls.Character] = new LazySoloEntry
                    {
                        Name = stem,
                        Path = path,
                        Class = cls,
                        Platt = platt,
                    };
                    log?.Invoke(platt.Enabled
                        ? $"[PureCs] {stem} ({cls.Role} {cls.Character}, lazy): cataloged (0 MB until first 1P use); floor-aware Platt pwin a={platt.A:F5}, c={platt.C:F5}, b={platt.B:F5} (floor_scale={platt.FloorScale:F1})"
                        : $"[PureCs] {stem} ({cls.Role} {cls.Character}, lazy): cataloged (0 MB until first 1P use); no Platt calibration (raw pwin sigmoid)");
                }
                catch (Exception ex)
                {
                    skippedCorrupt++;
                    lastLoadError = ex;
                    log?.Invoke($"[PureCs] WARN: Skipping corrupt/unreadable .btsm specialist '{Path.GetFileName(path)}': {ex.GetType().Name}: {ex.Message}");
                }
                continue;
            }

            if (cls.Role == ModelFileRole.SoloSpecialist && cls.Character != null && slots.LazySoloByChar.ContainsKey(cls.Character))
                continue;

            try
            {
                Specialist spec = LoadSpecialist(path, stem, cls, vocab, threads);
                Register(slots, spec, log);
                PwinPlattConfig platt = spec.Platt;
                log?.Invoke(platt.Enabled
                    ? $"[PureCs] {stem} ({cls.Role}{(cls.Character != null ? " " + cls.Character : "")}): floor-aware Platt pwin a={platt.A:F5}, c={platt.C:F5}, b={platt.B:F5} (floor_scale={platt.FloorScale:F1})"
                    : $"[PureCs] {stem} ({cls.Role}{(cls.Character != null ? " " + cls.Character : "")}): no Platt calibration (raw pwin sigmoid)");
            }
            catch (Exception ex)
            {
                skippedCorrupt++;
                lastLoadError = ex;
                log?.Invoke($"[PureCs] WARN: Skipping corrupt/unreadable .btsm specialist '{Path.GetFileName(path)}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (slots.All.Count == 0 && slots.LazySoloByChar.Count == 0)
        {
            throw new InvalidDataException(
                $"All {btsmFiles.Count} .btsm model file(s) in {string.Join(", ", modelDirs.Select(d => d.Dir))} failed to load (last error: {lastLoadError?.Message ?? "unknown"})",
                lastLoadError);
        }

        string fallbackName;
        PwinPlattConfig fallbackPlatt;
        Specialist? fallback = slots.CoopPrimary ?? slots.Generic ?? slots.SoloUniversal ?? (slots.All.Count > 0 ? slots.All[0] : null);
        if (fallback != null)
        {
            fallbackName = fallback.Name;
            fallbackPlatt = fallback.Platt;
        }
        else
        {
            LazySoloEntry firstLazy = slots.LazySoloByChar.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).First();
            fallbackName = firstLazy.Name;
            fallbackPlatt = firstLazy.Platt;
        }

        string soloDesc = slots.LazySoloByChar.Count > 0
            ? $"{slots.LazySoloByChar.Count} lazy specialist(s)" + (slots.SoloUniversal != null ? $" + {slots.SoloUniversal.Name} fallback" : "")
            : (slots.SoloUniversal?.Name ?? (slots.SoloByChar.Count > 0 ? "per-class solo specialists" : "co-op fallback"));
        log?.Invoke(
            $"[PureCs] Party routing: 1P={soloDesc}, " +
            $"co-op(2P-4P)={(slots.CoopPrimary?.Name ?? slots.Generic?.Name ?? "NONE (heuristic fallback)")}");
        // Background JIT pre-compilation of MiniOnnxRunner hot SIMD kernels so Call #1 avoids cold 180ms JIT spike
        try
        {
            const System.Reflection.BindingFlags jflags =
                System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.DeclaredOnly;
            foreach (Type jt in new[] { typeof(OpKernels), typeof(MiniOnnxRunner), typeof(SpireTokenizer) })
            {
                foreach (var m in jt.GetMethods(jflags))
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.IsGenericMethodDefinition) continue;
                    try { System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch { }
                }
            }
        }
        catch { }
        sw.Stop();
        return new PureCsEngine(slots, vocab, log, fallbackName, fallbackPlatt, sw.Elapsed.TotalMilliseconds, threads, skippedCorrupt);
    }

    private static Specialist LoadSpecialist(string path, string stem, ModelFileClass cls, VocabIndex vocab, int threads)
    {
        var model = BtsmModel.Load(path);
        var tokCfg = TokenizerConfig.FromMetaJson(model.MetaJson);
        var tok = new SpireTokenizer(vocab, tokCfg);
        var runner = new MiniOnnxRunner(model, threads);
        PwinPlattConfig platt = LoadPlattForModel(path, model.MetaJson);
        return new Specialist
        {
            Name = stem,
            Class = cls,
            Model = model,
            Tokenizer = tok,
            Runner = runner,
            Platt = platt,
        };
    }

    /// <summary>Files are visited in ordinal-ignore-case order, so the first file of each role/class wins deterministically.</summary>
    private static void Register(Slots slots, Specialist spec, Action<string>? log)
    {
        slots.All.Add(spec);
        ModelFileClass cls = spec.Class;
        switch (cls.Role)
        {
            case ModelFileRole.SoloUniversal:
                if (slots.SoloUniversal == null) slots.SoloUniversal = spec;
                else log?.Invoke($"[PureCs] WARN: multiple SOLO-UNIVERSAL models; keeping '{slots.SoloUniversal.Name}', ignoring '{spec.Name}' for routing");
                break;
            case ModelFileRole.SoloSpecialist:
                if (cls.Character != null && !slots.SoloByChar.ContainsKey(cls.Character)) slots.SoloByChar[cls.Character] = spec;
                break;
            case ModelFileRole.Coop:
                if (cls.Character != null && !slots.CoopByChar.ContainsKey(cls.Character)) slots.CoopByChar[cls.Character] = spec;
                // Primary co-op: a class-agnostic COOP model beats IRONCLAD-COOP beats any other class's COOP model.
                if (slots.CoopPrimary == null
                    || (slots.CoopPrimary.Class.Character != null && cls.Character == null)
                    || (slots.CoopPrimary.Class.Character is not null and not "IRONCLAD" && cls.Character == "IRONCLAD"))
                    slots.CoopPrimary = spec;
                break;
            default:
                slots.Generic ??= spec;
                break;
        }
    }

    private Specialist? LoadOrGetLazySolo(string ch, out bool loadFailed)
    {
        loadFailed = false;
        lock (_lazyLoadLock)
        {
            if (!_slots.LazySoloByChar.TryGetValue(ch, out LazySoloEntry? entry) || entry.Failed)
            {
                loadFailed = true;
                return null;
            }
            if (_slots.ActiveLazySolo != null
                && string.Equals(_slots.ActiveLazySoloChar, ch, StringComparison.OrdinalIgnoreCase))
            {
                return _slots.ActiveLazySolo;
            }

            // Evict any previously loaded other character's solo specialist before loading the new one
            // so at most 1 active solo specialist (~130 MB widened fp32) stays resident in RAM.
            string? evictedName = _slots.ActiveLazySolo?.Name;
            _slots.ActiveLazySolo = null;
            _slots.ActiveLazySoloChar = null;

            try
            {
                var sw = Stopwatch.StartNew();
                Specialist spec = LoadSpecialist(entry.Path, entry.Name, entry.Class, _vocab, Threads);
                sw.Stop();
                _slots.ActiveLazySolo = spec;
                _slots.ActiveLazySoloChar = ch;
                _log?.Invoke(
                    $"[PureCs] Lazy-loaded solo specialist '{spec.Name}' for 1P {ch} in {sw.Elapsed.TotalMilliseconds:0.0} ms " +
                    $"(active solo slots=1{(evictedName != null ? $", evicted '{evictedName}'" : "")})");
                return spec;
            }
            catch (Exception ex)
            {
                entry.Failed = true;
                _inventory = BuildInventory(_slots);
                loadFailed = true;
                _log?.Invoke(
                    $"[PureCs] WARN: Failed to lazy-load solo specialist '{entry.Name}': {ex.GetType().Name}: {ex.Message} — falling back");
                return null;
            }
        }
    }

    private Specialist? SelectSpecialist(string? character, int partySize, out ModelRouteSlot slot)
    {
        string ch = ModelRoutingSelector.NormalizeCharacter(character);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            slot = ModelRoutingSelector.Select(partySize, character, _inventory);
            switch (slot)
            {
                case ModelRouteSlot.SoloUniversal:
                    return _slots.SoloUniversal;
                case ModelRouteSlot.SoloSpecialist:
                    if (_slots.SoloByChar.TryGetValue(ch, out var eager))
                        return eager;
                    Specialist? lazy = LoadOrGetLazySolo(ch, out bool loadFailed);
                    if (lazy != null || !loadFailed)
                        return lazy;
                    continue; // Entry failed to load; retry against refreshed inventory (falls back to SOLO-UNIVERSAL / COOP)
                case ModelRouteSlot.CoopCharacter:
                    return _slots.CoopByChar.TryGetValue(ch, out var c) ? c : null;
                case ModelRouteSlot.CoopPrimary:
                    return _slots.CoopPrimary;
                case ModelRouteSlot.Generic:
                    return _slots.Generic;
                default:
                    return null;
            }
        }
        slot = ModelRouteSlot.None;
        return null;
    }

    /// <summary>
    /// Which model + Platt calibration serves (<paramref name="character"/>, <paramref name="partySize"/>),
    /// without inferring or triggering lazy weight loads.
    /// <paramref name="partySize"/> &lt;= 0 means unknown (legacy co-op-first ordering).
    /// </summary>
    public ModelRouteInfo ResolveRoute(string? character, int partySize)
    {
        int p = ModelRoutingSelector.NormalizePartySize(partySize);
        string ch = ModelRoutingSelector.NormalizeCharacter(character);
        ModelRouteSlot slot = ModelRoutingSelector.Select(p, character, _inventory);
        switch (slot)
        {
            case ModelRouteSlot.SoloUniversal when _slots.SoloUniversal != null:
                return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = _slots.SoloUniversal.Name, Platt = _slots.SoloUniversal.Platt, PartySize = p };
            case ModelRouteSlot.SoloSpecialist:
                if (_slots.SoloByChar.TryGetValue(ch, out var eager))
                    return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = eager.Name, Platt = eager.Platt, PartySize = p };
                lock (_lazyLoadLock)
                {
                    if (_slots.LazySoloByChar.TryGetValue(ch, out var lazy) && !lazy.Failed)
                        return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = lazy.Name, Platt = lazy.Platt, PartySize = p };
                }
                return new ModelRouteInfo { Ok = false, Slot = ModelRouteSlot.None, ModelName = "", PartySize = p };
            case ModelRouteSlot.CoopCharacter when _slots.CoopByChar.TryGetValue(ch, out var c):
                return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = c.Name, Platt = c.Platt, PartySize = p };
            case ModelRouteSlot.CoopPrimary when _slots.CoopPrimary != null:
                return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = _slots.CoopPrimary.Name, Platt = _slots.CoopPrimary.Platt, PartySize = p };
            case ModelRouteSlot.Generic when _slots.Generic != null:
                return new ModelRouteInfo { Ok = true, Slot = slot, ModelName = _slots.Generic.Name, Platt = _slots.Generic.Platt, PartySize = p };
            default:
                return new ModelRouteInfo { Ok = false, Slot = ModelRouteSlot.None, ModelName = "", PartySize = p };
        }
    }

    /// <summary>Party size the engine will route a frame with: explicit when &gt; 0, else the frame's <c>n_seats</c>.</summary>
    public static int ExtractPartySize(byte[]? frameBytes) => ModelRoutingSelector.ReadPartySizeFromFrame(frameBytes);

    private static PwinPlattConfig LoadPlattForModel(string btsmPath, string embeddedMetaJson)
    {
        string sidecarPath = Path.ChangeExtension(btsmPath, ".meta.json");
        if (File.Exists(sidecarPath))
        {
            try
            {
                var fromSidecar = PwinPlattConfig.TryParse(File.ReadAllText(sidecarPath));
                if (fromSidecar.Enabled)
                    return fromSidecar;
            }
            catch
            {
                // Fall back to embedded MetaJson if sidecar is unreadable
            }
        }
        return PwinPlattConfig.TryParse(embeddedMetaJson);
    }

    public static int ExtractTotalFloor(byte[]? frameBytes)
    {
        const int floorByteOffset = (Schema.GlobalWord0 + Schema.GTotalFloor) * Schema.Word;
        if (frameBytes == null || frameBytes.Length < floorByteOffset + Schema.Word)
            return 1;
        int fl = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.AsSpan(floorByteOffset, Schema.Word));
        return fl <= 0 ? 1 : Math.Clamp(fl, 0, 60);
    }

    /// <summary>
    /// True when a per-seat re-query for <paramref name="character"/> hits a different model than the joint IRONCLAD
    /// coordinator query. Always false for co-op seats unless a class-specific COOP model is installed.
    /// </summary>
    public bool HasDistinctSeatModel(string character, int partySize) =>
        ModelRoutingSelector.HasDistinctSeatModel(partySize, character, _inventory);

    /// <param name="partySize">Players in the run (1 = Solo, 2–4 = Co-op). &lt;= 0 reads the frame's own <c>n_seats</c>.</param>
    public PureCsReply Infer(
        byte[] frameBytes,
        string character = "IRONCLAD",
        int seat = -1,
        float temperature = 0f,
        IReadOnlyList<int>? bannedRows = null,
        IReadOnlyCollection<int>? aiSeats = null,
        float[]? actionBiases = null,
        int floor = -1,
        int partySize = ModelRoutingSelector.UnknownPartySize)
    {
        var swTok = Stopwatch.StartNew();
        int party = ModelRoutingSelector.ResolvePartySize(partySize, frameBytes);
        Specialist? routed = SelectSpecialist(character, party, out _);
        if (routed == null)
        {
            string[] knownNames = _slots.All.Select(s => s.Name)
                .Concat(CatalogedSoloSpecialists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string err = party >= 2
                ? $"no co-op-capable .btsm loaded for a {party}P party (1P-only models: {string.Join(", ", knownNames)})"
                : $"no .btsm model available for {character} in a {party}P party (available: {string.Join(", ", knownNames)})";
            return new PureCsReply
            {
                Ok = false,
                Error = err,
            };
        }
        Specialist spec = routed;

        bool capture = CaptureTelemetry;
        Dictionary<string, Tensor> inputs;
        int nActions;
        int[] acts;
        TokenSlotLayout? layout = null;
        try
        {
            if (capture)
            {
                layout = new TokenSlotLayout();
                inputs = spec.Tokenizer.Tokenize(frameBytes, out nActions, out acts, layout);
            }
            else
            {
                inputs = spec.Tokenizer.Tokenize(frameBytes, out nActions, out acts);
            }
        }
        catch (Exception ex)
        {
            return new PureCsReply { Ok = false, Error = $"tokenize: {ex.Message}" };
        }
        swTok.Stop();

        if (nActions <= 0)
            return new PureCsReply { Ok = false, Error = "frame has 0 legal actions" };

        Dictionary<string, Tensor> outs;
        Stopwatch sw;
        NeuralTapResult? tapResult = null;
        lock (spec.Lock)
        {
            // Measure actual inference execution time (excluding cross-thread lock-wait queueing)
            sw = Stopwatch.StartNew();
            if (capture)
            {
                NeuralTelemetryTap tap = spec.Tap ??= new NeuralTelemetryTap(NeuralTapPlan.Build(spec.Model));
                outs = spec.Runner.Run(inputs, profile: null, tap);
                tapResult = tap.Harvest();
            }
            else
            {
                outs = spec.Runner.Run(inputs);
            }
        }

        float[] rawLogits = outs["logits"].F!;
        var logits = new float[nActions];
        Array.Copy(rawLogits, 0, logits, 0, nActions);

        if (actionBiases != null)
        {
            int nb = Math.Min(actionBiases.Length, nActions);
            for (int i = 0; i < nb; i++)
                logits[i] += actionBiases[i];
        }

        float val = outs["value"].F![0];
        float pwinLogit = Math.Clamp(outs["pwin_logit"].F![0], -30f, 30f);
        int effectiveFloor = floor > 0 ? Math.Clamp(floor, 0, 60) : ExtractTotalFloor(frameBytes);
        float pwin = spec.Platt.Calibrate(pwinLogit, effectiveFloor);

        int actRows = acts.Length / 7;
        bool hasActs = actRows == nActions;

        // Seat + finite + ban mask: NEVER silently restore wrong-seat actions or explicitly banned rows.
        Func<double>? nextDouble = null;
        if (temperature > 1e-3f)
        {
            nextDouble = () =>
            {
                lock (_rng) { return _rng.NextDouble(); }
            };
        }
        ActionMaskSelection sel = SelectMaskedAction(logits, nActions, acts, hasActs, seat, bannedRows, temperature, nextDouble);
        int chosen = sel.ChosenRow;

        int actionSeat = sel.HasValidAction && hasActs && (uint)chosen < (uint)actRows ? acts[chosen * 7 + Schema.ActSeat] : seat;
        int bestAiRow = -1;
        int bestAiSeat = -1;
        float bestAiLogit = float.NegativeInfinity;
        if (hasActs)
        {
            HashSet<int>? aiSet = aiSeats != null && aiSeats.Count > 0 ? new HashSet<int>(aiSeats) : null;
            HashSet<int>? banSet = bannedRows != null && bannedRows.Count > 0 ? new HashSet<int>(bannedRows) : null;
            for (int i = 0; i < nActions; i++)
            {
                if (!float.IsFinite(logits[i])) continue;
                if (banSet != null && banSet.Contains(i)) continue;
                int s = acts[i * 7 + Schema.ActSeat];
                bool isAi = aiSet != null ? aiSet.Contains(s) : s >= 1;
                if (isAi && logits[i] > bestAiLogit)
                {
                    bestAiLogit = logits[i];
                    bestAiRow = i;
                    bestAiSeat = s;
                }
            }
        }
        float actionLogit = sel.HasValidAction && (uint)chosen < (uint)logits.Length && float.IsFinite(logits[chosen])
            ? logits[chosen]
            : float.NaN;
        float bestAiLogitOut = bestAiRow >= 0 && float.IsFinite(bestAiLogit)
            ? bestAiLogit
            : float.NaN;

        sw.Stop();
        double ms = swTok.Elapsed.TotalMilliseconds + sw.Elapsed.TotalMilliseconds;
        lock (_statsLock)
        {
            _totalCalls++;
            _totalMs += ms;
            _lastMs = ms;
            if (ms > _maxMs) _maxMs = ms;
        }

        if (!sel.HasValidAction)
        {
            return new PureCsReply
            {
                Ok = false,
                NoValidAction = true,
                Error = sel.Reason,
                ActionRow = -1,
                ActionSeat = seat,
                BestAiRow = bestAiRow,
                BestAiSeat = bestAiSeat,
                ActionLogit = float.NaN,
                BestAiLogit = bestAiLogitOut,
                Prob = 0f,
                Top1Row = -1,
                Top2Row = -1,
                Top1Logit = 0f,
                Top2Logit = float.NegativeInfinity,
                Top1Prob = 0f,
                Top2Prob = 0f,
                ActionLogits = logits,
                ActionProbs = sel.Probs,
                Value = val,
                Pwin = pwin,
                PwinLogit = pwinLogit,
                PwinCalibrated = spec.Platt.Enabled,
                Model = spec.Name,
                InferMs = ms,
                Telemetry = null,
            };
        }

        float[] probs = sel.Probs;
        NeuralTelemetrySnapshot? telemetry = null;
        if (capture)
        {
            try
            {
                telemetry = NeuralTelemetrySnapshot.Build(
                    tapResult,
                    layout,
                    probs,
                    acts,
                    chosen,
                    spec.Name,
                    character ?? "",
                    actionSeat,
                    val,
                    pwin,
                    spec.Platt.Enabled,
                    TryReadScalarOutput(outs, "aux_floors", "floors_left", "floors"),
                    TryReadScalarOutput(outs, "aux_hp", "hp_frac"),
                    ms,
                    TelemetrySource);
            }
            catch
            {
                telemetry = null; // telemetry can never fail a decision
            }
        }

        return new PureCsReply
        {
            Ok = true,
            NoValidAction = false,
            Error = "",
            ActionRow = chosen,
            ActionSeat = actionSeat,
            BestAiRow = bestAiRow,
            BestAiSeat = bestAiSeat,
            ActionLogit = actionLogit,
            BestAiLogit = bestAiLogitOut,
            Prob = probs[chosen],
            Top1Row = sel.Top1Row,
            Top2Row = sel.Top2Row,
            Top1Logit = sel.Top1Logit,
            Top2Logit = sel.Top2Logit,
            Top1Prob = sel.Top1Prob,
            Top2Prob = sel.Top2Prob,
            ActionLogits = logits,
            ActionProbs = probs,
            Value = val,
            Pwin = pwin,
            PwinLogit = pwinLogit,
            PwinCalibrated = spec.Platt.Enabled,
            Model = spec.Name,
            InferMs = ms,
            Telemetry = telemetry,
        };
    }

    /// <summary>
    /// Applies strict finite, seat, and banned-row masking to action logits.
    /// Never falls back to another seat's actions or re-enables explicitly banned rows;
    /// returns <see cref="ActionMaskSelection.HasValidAction"/> = false with <c>ChosenRow = -1</c> instead.
    /// </summary>
    public static ActionMaskSelection SelectMaskedAction(
        float[] logits,
        int nActions,
        int[] acts,
        bool hasActs,
        int seat,
        IReadOnlyList<int>? bannedRows,
        float temperature = 0f,
        Func<double>? nextDouble = null)
    {
        var probs = new float[Math.Max(0, nActions)];
        if (nActions <= 0 || logits == null || logits.Length < nActions)
        {
            return new ActionMaskSelection
            {
                HasValidAction = false,
                ChosenRow = -1,
                Top1Row = -1,
                Top2Row = -1,
                Top1Logit = 0f,
                Top2Logit = float.NegativeInfinity,
                Top1Prob = 0f,
                Top2Prob = 0f,
                Probs = probs,
                Reason = "no actions available",
            };
        }

        var mask = new bool[nActions];
        bool anyFinite = false;
        for (int i = 0; i < nActions; i++)
        {
            if (float.IsFinite(logits[i]))
            {
                mask[i] = true;
                anyFinite = true;
            }
        }
        if (!anyFinite)
        {
            return new ActionMaskSelection
            {
                HasValidAction = false,
                ChosenRow = -1,
                Top1Row = -1,
                Top2Row = -1,
                Top1Logit = 0f,
                Top2Logit = float.NegativeInfinity,
                Top1Prob = 0f,
                Top2Prob = 0f,
                Probs = probs,
                Reason = "no finite logits",
            };
        }

        if (seat >= 0 && hasActs)
        {
            bool anySeat = false;
            for (int i = 0; i < nActions; i++)
            {
                if (acts[i * 7 + Schema.ActSeat] != seat)
                {
                    mask[i] = false;
                }
                else if (mask[i])
                {
                    anySeat = true;
                }
            }
            if (!anySeat)
            {
                return new ActionMaskSelection
                {
                    HasValidAction = false,
                    ChosenRow = -1,
                    Top1Row = -1,
                    Top2Row = -1,
                    Top1Logit = 0f,
                    Top2Logit = float.NegativeInfinity,
                    Top1Prob = 0f,
                    Top2Prob = 0f,
                    Probs = probs,
                    Reason = $"no valid actions for seat {seat}",
                };
            }
        }

        if (bannedRows != null && bannedRows.Count > 0)
        {
            for (int k = 0; k < bannedRows.Count; k++)
            {
                int r = bannedRows[k];
                if ((uint)r < (uint)nActions) mask[r] = false;
            }
            bool anyLeft = false;
            for (int i = 0; i < nActions; i++)
            {
                if (mask[i]) { anyLeft = true; break; }
            }
            if (!anyLeft)
            {
                return new ActionMaskSelection
                {
                    HasValidAction = false,
                    ChosenRow = -1,
                    Top1Row = -1,
                    Top2Row = -1,
                    Top1Logit = 0f,
                    Top2Logit = float.NegativeInfinity,
                    Top1Prob = 0f,
                    Top2Prob = 0f,
                    Probs = probs,
                    Reason = seat >= 0
                        ? $"all actions for seat {seat} are banned"
                        : "all finite actions are banned",
                };
            }
        }

        float mx = float.NegativeInfinity;
        int argMax = -1;
        float secondMx = float.NegativeInfinity;
        int secondArgMax = -1;
        for (int i = 0; i < nActions; i++)
        {
            if (!mask[i]) continue;
            float lg = logits[i];
            if (lg > mx)
            {
                if (float.IsFinite(mx))
                {
                    secondMx = mx;
                    secondArgMax = argMax;
                }
                mx = lg;
                argMax = i;
            }
            else if (lg > secondMx)
            {
                secondMx = lg;
                secondArgMax = i;
            }
        }

        float sumExp = 0f;
        for (int i = 0; i < nActions; i++)
        {
            if (mask[i])
            {
                float e = MathF.Exp(Math.Clamp(logits[i] - mx, -60f, 0f));
                probs[i] = e;
                sumExp += e;
            }
        }
        float invSum = 1f / MathF.Max(1e-12f, sumExp);
        for (int i = 0; i < nActions; i++) probs[i] *= invSum;

        int chosen = argMax;
        if (temperature > 1e-3f && nextDouble != null)
        {
            var pt = new float[nActions];
            float sumT = 0f;
            for (int i = 0; i < nActions; i++)
            {
                if (mask[i])
                {
                    float e = MathF.Exp(Math.Clamp((logits[i] - mx) / temperature, -60f, 0f));
                    pt[i] = e;
                    sumT += e;
                }
            }
            if (sumT > 0f && float.IsFinite(sumT))
            {
                double u = nextDouble() * sumT;
                double acc = 0;
                for (int i = 0; i < nActions; i++)
                {
                    if (!mask[i]) continue;
                    acc += pt[i];
                    if (u <= acc) { chosen = i; break; }
                }
            }
        }

        return new ActionMaskSelection
        {
            HasValidAction = true,
            ChosenRow = chosen,
            Top1Row = argMax,
            Top2Row = secondArgMax,
            Top1Logit = float.IsFinite(mx) ? mx : 0f,
            Top2Logit = secondArgMax >= 0 && float.IsFinite(secondMx) ? secondMx : float.NegativeInfinity,
            Top1Prob = (uint)argMax < (uint)probs.Length ? probs[argMax] : 0f,
            Top2Prob = secondArgMax >= 0 && (uint)secondArgMax < (uint)probs.Length ? probs[secondArgMax] : 0f,
            Probs = probs,
            Reason = "",
        };
    }

    /// <summary>
    /// Reads an optional scalar auxiliary head (e.g. <c>aux_floors</c>) if the compiled graph exports it.
    /// Shipped SpireNet .btsm graphs only export logits/value/pwin_logit (compile_btsm.py dead-code-eliminates
    /// aux heads), so this returns NaN for them.
    /// </summary>
    private static float TryReadScalarOutput(Dictionary<string, Tensor> outs, params string[] names)
    {
        foreach (string n in names)
        {
            if (outs.TryGetValue(n, out var t) && t.F != null && t.Length > 0 && float.IsFinite(t.F[0]))
                return t.F[0];
        }
        return float.NaN;
    }

    public void Dispose()
    {
        // Pure managed memory — GC reclaims cleanly when unreferenced
        lock (_lazyLoadLock)
        {
            _slots.SoloByChar.Clear();
            _slots.CoopByChar.Clear();
            _slots.LazySoloByChar.Clear();
            _slots.ActiveLazySolo = null;
            _slots.ActiveLazySoloChar = null;
        }
    }
}
