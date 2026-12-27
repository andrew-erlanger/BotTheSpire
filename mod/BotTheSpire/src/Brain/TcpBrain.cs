using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
#if !WORKSHOP_BUILD
using System.Net.Sockets;
#endif
using System.Text;
using System.Text.Json;
using BotTheSpire.PureCs;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using SpireHost.Driver;

namespace BotTheSpire.Brain;

/// <summary>
/// Full SpireNet neural brain orchestrator.
/// Supports both:
///   - In-process Pure-C# SIMD engine (`BrainMode == "purecs"`, 6 lazy Solo Specialists + Co-op model)
///   - Optional remote 6-character specialist TCP server (`BrainMode == "tcp"`, port 47801)
/// Encodes exact SpireHost binary OBS frames per AI seat and gracefully falls back to <see cref="HeuristicBrain"/>
/// if the neural backend is warming up or unreachable.
/// </summary>
public sealed class TcpBrain : IBotBrain, IDisposable
{
    private readonly Config _cfg;
    private readonly PureCsNeuralBackend? _pureCs;
#if !WORKSHOP_BUILD
    private readonly string _host;
    private readonly int _port;
#endif
    private readonly HeuristicBrain _fallback = new HeuristicBrain();
    private readonly SeatFrameEncoder? _encoder;
    private readonly object _ioLock = new object();
    private readonly object _projRngLock = new object();
    private readonly Random _projRng = new Random();
    private readonly HashSet<string> _serverCharacters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyDictionary<string, string> _serverModelNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly string _modDir;
    // Party size + class of the most recent query (drives the route-aware model / Platt summaries).
    private volatile int _lastPartySize;
    private volatile string _lastCharacter = "IRONCLAD";

    /// <summary>
    /// Optional human-dynamics controller used to sample heavy-tailed impulses and format mood tags
    /// for <see cref="SafeRegretProjector"/> gating and SRE diagnostics.
    /// </summary>
    public BotHumanDynamics Dynamics { get; set; } = BotHumanDynamics.Shared;

#if !WORKSHOP_BUILD
    private TcpClient? _client;
    private NetworkStream? _stream;
    private bool _connected;
    private DateTime _nextReconnectUtc = DateTime.MinValue;
    private string _engineLabel = "";
#endif
    private string _lastModel = "";
    private volatile float _lastPwin = -1f;
    private volatile float _lastValue = 0f;

    public float LastPwin => _lastPwin;
    public float LastValue => _lastValue;

    public string ActiveModelSummary
    {
        get
        {
            if (_pureCs != null)
            {
                if (_pureCs.IsReady)
                {
                    ModelRouteInfo route = _pureCs.ResolveRoute(_lastCharacter, _lastPartySize);
                    string name = route.Ok ? route.ModelName : _pureCs.PrimaryModelName;
                    if (string.IsNullOrWhiteSpace(name)) return "Pure C# .btsm";
                    string party = route.PartySize == 1 ? " (1P Solo)" : route.PartySize >= 2 ? $" ({route.PartySize}P Co-op)" : "";
                    return $"{name}.btsm{party}";
                }
                return _pureCs.IsLoading ? "Loading .btsm..." : "No .btsm loaded";
            }
            if (!string.IsNullOrWhiteSpace(_lastModel)) return _lastModel;
#if !WORKSHOP_BUILD
            return _connected ? $"Remote ({_host}:{_port})" : "Standby (fallback)";
#else
            return "Heuristic";
#endif
        }
    }

    public string PlattCalibrationSummary
    {
        get
        {
            if (_pureCs != null)
            {
                if (_pureCs.IsReady)
                {
                    // Platt of the model that actually served the last request (SOLO-UNIVERSAL vs COOP), not the primary.
                    ModelRouteInfo route = _pureCs.ResolveRoute(_lastCharacter, _lastPartySize);
                    PwinPlattConfig p = route.Ok ? route.Platt : _pureCs.PrimaryPlatt;
                    return p.Enabled
                        ? $"Calibrated (a={p.A:F3}, c={p.C:F3}, b={p.B:F3})"
                        : "Uncalibrated (raw logit)";
                }
                return _pureCs.IsLoading ? "Loading..." : "Offline";
            }
            return _lastPwin >= 0f ? $"Active (last pwin={_lastPwin * 100f:0.0}%)" : "Standby (no combat frame yet)";
        }
    }

    /// <summary>
    /// Returns a live, truthful snapshot of the 1P Solo specialists / universal / fallback model
    /// currently loaded (or cataloged for lazy 1P loading) for the Dojo <c>[?]</c> explainer footer.
    /// </summary>
    public DojoExplainerModelSnapshot GetDojoModelSnapshot()
    {
        if (_pureCs != null)
        {
            if (_pureCs.IsReady)
            {
                int specCount = _pureCs.Inventory?.SoloSpecialistCharacters.Count ?? _pureCs.CatalogedSoloSpecialistCount;
                string activeSolo = _pureCs.ActiveLazySoloModelName;
                string soloUni = _pureCs.SoloUniversalModelName;
                string fallback = !string.IsNullOrWhiteSpace(_pureCs.CoopModelName)
                    ? _pureCs.CoopModelName
                    : _pureCs.PrimaryModelName;
                bool isFallbackEmpty = specCount == 0
                    && string.IsNullOrWhiteSpace(soloUni)
                    && string.IsNullOrWhiteSpace(fallback);
                return new DojoExplainerModelSnapshot(
                    SoloSpecialistCount: specCount,
                    ActiveSoloSpecialistModel: activeSolo,
                    SoloUniversalModel: soloUni,
                    FallbackModel: fallback,
                    EngineLabel: Name,
                    IsLoading: false,
                    IsHeuristicFallback: isFallbackEmpty);
            }

            return new DojoExplainerModelSnapshot(
                SoloSpecialistCount: 0,
                ActiveSoloSpecialistModel: null,
                SoloUniversalModel: null,
                FallbackModel: null,
                EngineLabel: Name,
                IsLoading: _pureCs.IsLoading,
                IsHeuristicFallback: !_pureCs.IsLoading);
        }

#if !WORKSHOP_BUILD
        IReadOnlyDictionary<string, string> serverModels = _serverModelNames;
        if (_connected || serverModels.Count > 0)
        {
            var soloChars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string soloUni = "";
            string fallback = _lastModel;

            foreach (var kv in serverModels)
            {
                string stem = DojoExplainerModelFooterHelper.CleanModelLabel(kv.Value);
                if (string.IsNullOrEmpty(stem)) continue;
                ModelFileClass cls = ModelRoutingSelector.Classify(stem);
                if (cls.Role == ModelFileRole.SoloSpecialist && cls.Character != null)
                {
                    soloChars.Add(cls.Character);
                }
                else if (cls.Role == ModelFileRole.SoloUniversal && string.IsNullOrEmpty(soloUni))
                {
                    soloUni = stem;
                }
            }

            if (string.IsNullOrWhiteSpace(soloUni)
                && serverModels.TryGetValue(ModelRoutingSelector.SoloUniversalPrefix, out string? uniVal))
            {
                soloUni = uniVal;
            }

            return new DojoExplainerModelSnapshot(
                SoloSpecialistCount: soloChars.Count,
                ActiveSoloSpecialistModel: null,
                SoloUniversalModel: soloUni,
                FallbackModel: fallback,
                EngineLabel: Name,
                IsLoading: false,
                IsHeuristicFallback: soloChars.Count == 0 && string.IsNullOrWhiteSpace(soloUni) && string.IsNullOrWhiteSpace(fallback),
                IsRemoteServer: true);
        }
#endif

        return new DojoExplainerModelSnapshot(
            SoloSpecialistCount: 0,
            ActiveSoloSpecialistModel: null,
            SoloUniversalModel: null,
            FallbackModel: null,
            EngineLabel: Name,
            IsLoading: false,
            IsHeuristicFallback: true);
    }

    public TcpBrain(Config cfg, string modDir, PureCsNeuralBackend pureCs)
    {
        _cfg = cfg;
        _pureCs = pureCs;
        _modDir = modDir;
#if !WORKSHOP_BUILD
        _host = "";
        _port = 0;
#endif
        ArchetypeTilt.EnsureCatalogLoaded(modDir);
        _encoder = SeatFrameEncoder.TryCreate(modDir);
    }

#if !WORKSHOP_BUILD
    public TcpBrain(Config cfg, string modDir)
    {
        _cfg = cfg;
        _modDir = modDir;
        _host = cfg.ServerHost;
        _port = cfg.ServerPort;
        ArchetypeTilt.EnsureCatalogLoaded(modDir);
        _encoder = SeatFrameEncoder.TryCreate(modDir);
        TryConnect();
    }
#endif

    public bool IsLocalManaged => _pureCs != null;

    public string Name
    {
        get
        {
            if (_pureCs != null)
            {
                return _encoder != null ? _pureCs.Label : "Pure C# SIMD (missing vocab)";
            }
#if !WORKSHOP_BUILD
            return _connected && _encoder != null
                ? $"Remote Server ({_host}:{_port})"
                : $"Heuristic (Server {_host}:{_port} offline)";
#else
            return "Heuristic (Fallback)";
#endif
        }
    }

    public bool IsReady => true;

    private bool EnsureConnected()
    {
        if (_encoder == null) return false;
        if (_pureCs != null) return _pureCs.IsReady;
#if !WORKSHOP_BUILD
        if (_connected && _client != null && _client.Connected && _stream != null) return true;
        if (DateTime.UtcNow < _nextReconnectUtc) return false;
        return TryConnect();
#else
        return false;
#endif
    }

#if !WORKSHOP_BUILD
    private bool TryConnect()
    {
        CloseSocket();
        try
        {
            TcpClient? tc = TcpConnectHelper.TryConnectWithTimeout(_host, _port, 250, out Exception? connectErr);
            if (tc == null)
            {
                if (connectErr != null)
                {
                    Log.Warn($"TcpBrain connect failed ({_host}:{_port}): {connectErr.Message}");
                }
                _nextReconnectUtc = DateTime.UtcNow.AddSeconds(4.0);
                return false;
            }
            tc.ReceiveTimeout = 4000;
            tc.SendTimeout = 1000;
            _client = tc;
            _stream = tc.GetStream();
            _connected = true;
            ProbeServerCapabilities();
            Log.Info($"TcpBrain connected to Remote SpireNet ({_serverCharacters.Count} model(s)) at {_host}:{_port} [{_engineLabel}]");
            return true;
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain connect failed ({_host}:{_port}): {e.Message}");
            _nextReconnectUtc = DateTime.UtcNow.AddSeconds(4.0);
            CloseSocket();
            return false;
        }
    }

    private void ProbeServerCapabilities()
    {
        _serverCharacters.Clear();
        _engineLabel = "";
        if (_stream == null) return;
        try
        {
            byte[] hdr = Encoding.UTF8.GetBytes("{\"op\":\"ping\"}");
            _stream.Write(BitConverter.GetBytes((uint)hdr.Length), 0, 4);
            _stream.Write(hdr, 0, hdr.Length);
            _stream.Write(BitConverter.GetBytes((uint)0), 0, 4);
            _stream.Flush();

            byte[] respLenB = ReadExact(_stream, 4);
            uint respLen = BitConverter.ToUInt32(respLenB, 0);
            if (respLen == 0 || respLen > 256_000) return;
            byte[] respRaw = ReadExact(_stream, (int)respLen);

            using JsonDocument doc = JsonDocument.Parse(respRaw);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("engine", out JsonElement engEl))
            {
                _engineLabel = engEl.GetString() ?? "";
            }
            if (root.TryGetProperty("models", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.Object)
            {
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonProperty prop in mEl.EnumerateObject())
                {
                    _serverCharacters.Add(prop.Name);
                    string val = prop.Value.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(val)) names[prop.Name] = val;
                    if (string.IsNullOrEmpty(_lastModel)) _lastModel = val;
                }
                _serverModelNames = names;
            }
            else
            {
                _serverModelNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain ping probe failed: {e.Message}");
        }
    }
#endif

    /// <summary>
    /// True when re-querying a seat with its own class would reach a different model than the joint IRONCLAD query.
    /// Never true for a 2P–4P co-op seat routed to a 1P model (SOLO-UNIVERSAL or a solo specialist).
    /// </summary>
    private bool HasSpecialistFor(string character, int partySize) =>
        _pureCs != null
            ? _pureCs.HasDistinctSeatModel(character, partySize)
            : ModelRoutingSelector.ServerHasSoloSpecialist(partySize, character, _serverCharacters);

#if !WORKSHOP_BUILD
    private void CloseSocket()
    {
        _connected = false;
        try { _stream?.Dispose(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null;
        _client = null;
    }
#endif

    public void Dispose()
    {
        lock (_ioLock)
        {
#if !WORKSHOP_BUILD
            CloseSocket();
#endif
            _pureCs?.Dispose();
        }
    }

    public readonly struct MapTopCandidates
    {
        public MapPoint? Top1 { get; init; }
        public MapPoint? Top2 { get; init; }
        public float Top1Logit { get; init; }
        public float Top2Logit { get; init; }
        public float Top1Prob { get; init; }
        public float Top2Prob { get; init; }
        public bool HasLogits { get; init; }

        /// <summary>
        /// True when SpireNet considers the #2 next-floor option genuinely competitive with #1
        /// (logit gap &lt;= 0.85, or top-1 probability &lt; 0.72 with top-2 &gt;= 0.18).
        /// </summary>
        public bool AreTopTwoClose
        {
            get
            {
                if (Top1 == null || Top2 == null || Top1.coord.Equals(Top2.coord)) return false;
                if (HasLogits && float.IsFinite(Top1Logit) && float.IsFinite(Top2Logit))
                {
                    return (Top1Logit - Top2Logit) <= 0.85f;
                }
                return Top1Prob < 0.72f && (Top2Prob <= 0f || Top2Prob >= 0.18f);
            }
        }
    }

    public readonly struct ActionEvalResult
    {
        public int TopActionRow { get; init; }
        public float TopActionProb { get; init; }
        public float TopActionLogit { get; init; }
        public float[]? ActionLogits { get; init; }
        public float[]? ActionProbs { get; init; }
        public float CalibratedPwin { get; init; }
        public float Value { get; init; }
        public string Model { get; init; }
    }

    private readonly struct ServerReply
    {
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
        public bool HasLogits { get; init; }
        public float[]? ActionLogits { get; init; }
        public float[]? ActionProbs { get; init; }
        public float Pwin { get; init; }
        public float Value { get; init; }
        public string Model { get; init; }
    }

    private ServerReply? QueryServerDetailed(
        byte[] frameBytes,
        string character,
        int seat,
        List<int>? bannedRows = null,
        IReadOnlyCollection<int>? aiSeats = null,
        float[]? actionBiases = null,
        float? temperatureOverride = null,
        bool returnLogits = false,
        int partySize = ModelRoutingSelector.UnknownPartySize)
    {
        // Explicit run.Players.Count when the caller has it, else the frame's own n_seats (written from it on the main thread).
        int party = ModelRoutingSelector.ResolvePartySize(partySize, frameBytes);
        _lastPartySize = party;
        _lastCharacter = string.IsNullOrEmpty(character) ? "IRONCLAD" : character;
        if (_pureCs != null)
        {
            return QueryInProcess(_pureCs, frameBytes, character, seat, party, bannedRows, aiSeats, actionBiases, temperatureOverride);
        }
#if !WORKSHOP_BUILD
        return QueryRemoteTcp(frameBytes, character, seat, party, bannedRows, aiSeats, actionBiases, temperatureOverride, returnLogits);
#else
        return null;
#endif
    }

    private ServerReply? QueryInProcess(
        PureCsNeuralBackend backend,
        byte[] frameBytes,
        string character,
        int seat,
        int party,
        List<int>? bannedRows,
        IReadOnlyCollection<int>? aiSeats,
        float[]? actionBiases,
        float? temperatureOverride)
    {
        float defaultTemp = _cfg.EffectivePersonalityChaos <= BotSoul.ChaosOff ? 0.0f : _cfg.BotTemperature;
        float temp = Math.Clamp(temperatureOverride ?? defaultTemp, 0.0f, 1.5f);
        PureCsReply? r = backend.Infer(frameBytes, character, seat, temp, bannedRows, aiSeats, actionBiases, party);
        if (!r.HasValue) return null;
        var rep = r.Value;
        _lastModel = rep.Model;
        _lastPwin = rep.Pwin;
        _lastValue = rep.Value;
        return new ServerReply
        {
            ActionRow = rep.ActionRow,
            ActionSeat = rep.ActionSeat,
            BestAiRow = rep.BestAiRow,
            BestAiSeat = rep.BestAiSeat,
            ActionLogit = rep.ActionLogit,
            BestAiLogit = rep.BestAiLogit,
            Prob = rep.Prob,
            Top1Row = rep.Top1Row,
            Top2Row = rep.Top2Row,
            Top1Logit = rep.Top1Logit,
            Top2Logit = rep.Top2Logit,
            Top1Prob = rep.Top1Prob,
            Top2Prob = rep.Top2Prob,
            HasLogits = rep.Top1Row >= 0,
            ActionLogits = rep.ActionLogits,
            ActionProbs = rep.ActionProbs,
            Pwin = rep.Pwin,
            Value = rep.Value,
            Model = rep.Model,
        };
    }

#if !WORKSHOP_BUILD
    private ServerReply? QueryRemoteTcp(
        byte[] frameBytes,
        string character,
        int seat,
        int party,
        List<int>? bannedRows,
        IReadOnlyCollection<int>? aiSeats,
        float[]? actionBiases,
        float? temperatureOverride,
        bool returnLogits)
    {
        // 👁 Shinigami Eyes: remote TCP exposes no Transformer internals, so while capture is ON we ask for the
        // policy on the wire (probs only reach callers that asked for them), publish an instant policy-only read and
        // mirror the frame into the glass-box shadow .btsm engine. OFF = the exact request/response path as before.
        bool shinigami = ShinigamiTelemetryHub.CaptureEnabled;
        lock (_ioLock)
        {
            if (!EnsureConnected() || _stream == null) return null;
            try
            {
                long t0 = shinigami ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
                float defaultTemp = _cfg.EffectivePersonalityChaos <= BotSoul.ChaosOff ? 0.0f : _cfg.BotTemperature;
                float temp = Math.Clamp(temperatureOverride ?? defaultTemp, 0.0f, 1.5f);
                var reqObj = new
                {
                    op = "infer",
                    character = character,
                    seat = seat,
                    temperature = temp,
                    banned_rows = bannedRows,
                    ai_seats = aiSeats,
                    action_biases = actionBiases,
                    return_logits = returnLogits || shinigami,
                    party_size = party, // sidecar: 1 → SOLO-UNIVERSAL if loaded, 2..4 → COOP only (older sidecars ignore it)
                };
                byte[] hdr = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reqObj));
                byte[] lenH = BitConverter.GetBytes((uint)hdr.Length);
                byte[] lenF = BitConverter.GetBytes((uint)frameBytes.Length);
                _stream.Write(lenH, 0, 4);
                _stream.Write(hdr, 0, hdr.Length);
                _stream.Write(lenF, 0, 4);
                _stream.Write(frameBytes, 0, frameBytes.Length);
                _stream.Flush();

                byte[] respLenB = ReadExact(_stream, 4);
                uint respLen = BitConverter.ToUInt32(respLenB, 0);
                if (respLen == 0 || respLen > 1_000_000) throw new IOException("Invalid response length");
                byte[] respRaw = ReadExact(_stream, (int)respLen);

                using JsonDocument doc = JsonDocument.Parse(respRaw);
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("ok", out JsonElement okEl) || !okEl.GetBoolean())
                {
                    string err = root.TryGetProperty("error", out JsonElement errEl) ? errEl.GetString() ?? "" : "unknown";
                    Log.Warn($"TcpBrain server error ({character} S{seat}): {err}");
                    return null;
                }
                string modelName = "";
                if (root.TryGetProperty("model", out JsonElement mEl))
                {
                    modelName = mEl.GetString() ?? "";
                    _lastModel = modelName;
                }
                float pwin = root.TryGetProperty("pwin", out JsonElement pwEl) && pwEl.ValueKind == JsonValueKind.Number
                    ? (float)pwEl.GetDouble()
                    : -1f;
                float val = root.TryGetProperty("value", out JsonElement valEl) && valEl.ValueKind == JsonValueKind.Number
                    ? (float)valEl.GetDouble()
                    : 0f;
                _lastPwin = pwin;
                _lastValue = val;
                int actRow = root.GetProperty("action_row").GetInt32();
                float actProb = root.TryGetProperty("prob", out JsonElement pEl) ? (float)pEl.GetDouble() : 0f;
                int top2Row = root.TryGetProperty("top2_row", out JsonElement t2El) && t2El.ValueKind == JsonValueKind.Number
                    ? t2El.GetInt32()
                    : -1;
                float top2Prob = root.TryGetProperty("top2_prob", out JsonElement t2pEl) && t2pEl.ValueKind == JsonValueKind.Number
                    ? (float)t2pEl.GetDouble()
                    : 0f;
                float actionLogit = root.TryGetProperty("action_logit", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.Number
                    ? (float)alEl.GetDouble()
                    : float.NaN;
                float bestAiLogit = root.TryGetProperty("best_ai_logit", out JsonElement balEl) && balEl.ValueKind == JsonValueKind.Number
                    ? (float)balEl.GetDouble()
                    : float.NaN;
                float[]? wireLogits = TryParseFloatArray(root, "logits");
                float[]? wireProbs = TryParseFloatArray(root, "probs");
                int actionSeat = root.TryGetProperty("action_seat", out JsonElement sEl) ? sEl.GetInt32() : seat;
                if (shinigami)
                {
                    double inferMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    PublishShinigamiPolicyRead(wireProbs, actRow, actProb, modelName, character, actionSeat, val, pwin, inferMs);
                    ShinigamiShadowTap.Submit(frameBytes, character, seat, aiSeats, bannedRows, actionBiases, party);
                }
                // Callers that did not ask for logits see exactly the pre-Shinigami reply shape.
                float[]? logitsArr = returnLogits ? wireLogits : null;
                float[]? probsArr = returnLogits ? wireProbs : null;
                float top1Logit = (logitsArr != null && actRow >= 0 && actRow < logitsArr.Length) ? logitsArr[actRow] : float.NaN;
                float top2Logit = (logitsArr != null && top2Row >= 0 && top2Row < logitsArr.Length) ? logitsArr[top2Row] : float.NaN;
                return new ServerReply
                {
                    ActionRow = actRow,
                    ActionSeat = actionSeat,
                    BestAiRow = root.TryGetProperty("best_ai_row", out JsonElement barEl) ? barEl.GetInt32() : -1,
                    BestAiSeat = root.TryGetProperty("best_ai_seat", out JsonElement basEl) ? basEl.GetInt32() : -1,
                    ActionLogit = actionLogit,
                    BestAiLogit = bestAiLogit,
                    Prob = actProb,
                    Top1Row = actRow,
                    Top2Row = top2Row,
                    Top1Logit = top1Logit,
                    Top2Logit = top2Logit,
                    Top1Prob = actProb,
                    Top2Prob = top2Prob,
                    HasLogits = logitsArr != null,
                    ActionLogits = logitsArr,
                    ActionProbs = probsArr,
                    Pwin = pwin,
                    Value = val,
                    Model = modelName,
                };
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain I/O error: {e.Message}");
                CloseSocket();
                _nextReconnectUtc = DateTime.UtcNow.AddSeconds(3);
                return null;
            }
        }
    }

    /// <summary>Instant policy-only Shinigami read of a Local ONNX / TCP reply. Telemetry can never fail a decision.</summary>
    private static void PublishShinigamiPolicyRead(
        float[]? probs,
        int actionRow,
        float chosenProb,
        string model,
        string character,
        int actionSeat,
        float value,
        float pwin,
        double inferMs)
    {
        try
        {
            ShinigamiTelemetryHub.Publish(BotTheSpire.PureCs.Telemetry.NeuralTelemetrySnapshot.BuildFromPolicy(
                probs, actionRow, chosenProb, model, character, actionSeat, value, pwin, inferMs));
        }
        catch { }
    }

    private static float[]? TryParseFloatArray(JsonElement root, string propName)
    {
        if (!root.TryGetProperty(propName, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
            return null;
        int len = el.GetArrayLength();
        if (len <= 0) return null;
        float[] arr = new float[len];
        int i = 0;
        foreach (JsonElement item in el.EnumerateArray())
        {
            arr[i++] = item.ValueKind == JsonValueKind.Number ? (float)item.GetDouble() : float.NaN;
        }
        return arr;
    }
#endif

    /// <summary>
    /// Encodes a single-seat combat frame on the Godot main thread for off-thread Grandmaster What-If evaluation.
    /// </summary>
    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCombatOnMainThread(RunState run, CombatState combat, Player player, int seat)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeCombat(run, combat, player, seat);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain combat encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    /// <summary>
    /// Pure Grandmaster (Temp=0, zero tilt) off-thread evaluation of all legal actions for a seat,
    /// returning per-action logits/probabilities and Floor-Aware Platt calibrated pwin for live What-If Tutor Mode.
    /// </summary>
    public ActionEvalResult? EvaluateSeatActionsOffThread(byte[] frame, string character, int seat)
    {
        try
        {
            ServerReply? repOpt = QueryServerDetailed(
                frame,
                character,
                seat,
                temperatureOverride: 0.0f,
                returnLogits: true);
            if (!repOpt.HasValue) return null;
            ServerReply r = repOpt.Value;
            return new ActionEvalResult
            {
                TopActionRow = r.Top1Row >= 0 ? r.Top1Row : r.ActionRow,
                TopActionProb = r.Top1Prob > 0f ? r.Top1Prob : r.Prob,
                TopActionLogit = r.Top1Logit,
                ActionLogits = r.ActionLogits,
                ActionProbs = r.ActionProbs,
                CalibratedPwin = r.Pwin,
                Value = r.Value,
                Model = r.Model ?? "",
            };
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain Tutor evaluation failed ({character} S{seat}): {e.Message}");
            return null;
        }
    }

    private int? QueryServer(
        byte[] frameBytes,
        string character,
        int seat,
        List<int>? bannedRows = null,
        float[]? actionBiases = null,
        float? temperatureOverride = null,
        int partySize = ModelRoutingSelector.UnknownPartySize)
    {
        ServerReply? r = QueryServerDetailed(frameBytes, character, seat, bannedRows, actionBiases: actionBiases, temperatureOverride: temperatureOverride, partySize: partySize);
        return r.HasValue && r.Value.ActionRow >= 0 ? r.Value.ActionRow : null;
    }

#if !WORKSHOP_BUILD
    private static byte[] ReadExact(NetworkStream s, int n)
    {
        byte[] buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int got = s.Read(buf, off, n - off);
            if (got <= 0) throw new EndOfStreamException("Connection closed");
            off += got;
        }
        return buf;
    }
#endif

    private static CombatMove? ActionToCombatMove(LegalAction a, Player player)
    {
        if (a.Verb == Verb.PlayCard && a.Source.Object is CardModel card)
        {
            Creature? tgt = a.Target.Object as Creature;
            string tgtTxt = tgt != null ? $" -> {tgt.Name}" : "";
            return new CombatMove
            {
                Kind = CombatMoveKind.PlayCard,
                Card = card,
                Target = tgt,
                Description = $"[AI] {card.Title}{tgtTxt}",
            };
        }
        if (a.Verb == Verb.UsePotion)
        {
            PotionModel? pot = a.Source.Object as PotionModel
                ?? (a.Source.Index >= 0 && a.Source.Index < player.PotionSlots.Count ? player.PotionSlots[a.Source.Index] : null);
            if (pot != null)
            {
                Creature? tgt = a.Target.Object as Creature;
                string tgtTxt = tgt != null ? $" -> {tgt.Name}" : "";
                return new CombatMove
                {
                    Kind = CombatMoveKind.UsePotion,
                    Potion = pot,
                    Target = tgt,
                    Description = $"[AI] Use {pot.Title.GetFormattedText()}{tgtTxt}",
                };
            }
        }
        if (a.Verb == Verb.EndTurn)
        {
            return new CombatMove { Kind = CombatMoveKind.EndTurn, Description = "[AI] End Turn" };
        }
        return null;
    }

    private static (int SpeakerSeat, string Speech) BuildTeammateRequest(
        RunState run,
        LegalAction humanAction,
        CombatMove? humanMove,
        int bestAiSeat,
        IReadOnlySet<int>? aiSeats = null)
    {
        bool IsAi(int s) => aiSeats != null ? aiSeats.Contains(s) : s >= 1;

        int fallbackSpeaker = -1;
        if (bestAiSeat >= 0 && bestAiSeat < run.Players.Count && IsAi(bestAiSeat) && run.Players[bestAiSeat].Creature.IsAlive)
        {
            fallbackSpeaker = bestAiSeat;
        }
        if (fallbackSpeaker < 0)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                if (IsAi(s) && run.Players[s].Creature.IsAlive) { fallbackSpeaker = s; break; }
            }
        }
        if (fallbackSpeaker < 0)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                if (IsAi(s)) { fallbackSpeaker = s; break; }
            }
        }
        if (fallbackSpeaker < 0) fallbackSpeaker = run.Players.Count > 1 ? 1 : 0;

        Creature? tgt = humanAction.Target.Object as Creature;
        // Case 1: Human move directly targets a player (either an AI teammate or another human teammate)
        if (tgt != null && tgt.IsPlayer)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                if (!ReferenceEquals(run.Players[s].Creature, tgt)) continue;

                if (IsAi(s))
                {
                    if (humanAction.Verb == Verb.UsePotion && humanMove?.Potion != null)
                    {
                        string potName = humanMove.Value.Potion.Title.GetFormattedText();
                        return (s, $"Could you hit me with {potName}?");
                    }
                    if (humanMove?.Card != null)
                    {
                        return (s, $"Hey! Can you play {humanMove.Value.Card.Title} on me?");
                    }
                }
                else if (s != humanAction.Seat)
                {
                    string otherHuman = Config.FormatCharTitle(run.Players[s].Character.Id.Entry);
                    if (humanAction.Verb == Verb.UsePotion && humanMove?.Potion != null)
                    {
                        string potName = humanMove.Value.Potion.Title.GetFormattedText();
                        return (fallbackSpeaker, $"Nice combo — hit {otherHuman} with {potName} first!");
                    }
                    if (humanMove?.Card != null)
                    {
                        return (fallbackSpeaker, $"Nice combo — hit {otherHuman} with {humanMove.Value.Card.Title} first!");
                    }
                }
                break;
            }
        }

        // Case 2: Enemy-targeted debuff / setup or priority card/potion
        if (humanAction.Verb == Verb.UsePotion && humanMove?.Potion != null)
        {
            string potName = humanMove.Value.Potion.Title.GetFormattedText();
            string tgtName = tgt != null ? $" on {tgt.Name}" : "";
            return (fallbackSpeaker, $"Holding! Drop {potName}{tgtName} first?");
        }

        if (humanMove?.Card != null)
        {
            CardModel card = humanMove.Value.Card;
            bool isSetup = TacticalSanityOverrides.IsTrueAttackSetupCard(
                BuildAttackSetupFacts(card, tgt, descriptionLower: ""),
                out _);
            if (isSetup && tgt != null)
            {
                return (fallbackSpeaker, $"Wait — hit {tgt.Name} with {card.Title} first so I can follow up!");
            }
            if (tgt != null && !tgt.IsPlayer)
            {
                return (fallbackSpeaker, $"Go ahead with {card.Title} on {tgt.Name} — I'm holding!");
            }
            return (fallbackSpeaker, $"Go ahead with {card.Title} first — I'll follow up!");
        }

        return (fallbackSpeaker, "Go ahead with your setup move — I'm holding!");
    }

    // Smart Human Yield Filter (delegated to centralized TacticalSanityOverrides.Pure.cs):
    // Yield ONLY when the human's move genuinely changes shared state for teammates:
    //   1. Potions (ally/combat/debuff/burst potions)
    //   2. Ally-targeted or team-affecting cards (all players / allies / teammates)
    //   3. Killing blows (prevents teammates from wasting attacks on an enemy Seat 0 is about to finish)
    //   4. True damage-amplifying enemy setups (Vulnerable, Mark, Lock-On, Block-strip, Talk to the Hand /
    //      Choke / Strangle, Artifact-strip before Vulnerable, or party Strength/Vigor/damage auras).
    // Weak-only / Frail / Poison / Strength-loss / self-only cards NEVER freeze teammates!

    private static bool ShouldYieldForHumanAction(RunState run, LegalAction ha, CombatMove? hmv, ServerReply r) =>
        ShouldYieldForHumanAction(run, ha, hmv, r, bestAiIsEndTurn: false, smartYield: true, out _);

#if !WORKSHOP_BUILD
    internal static bool ShouldYieldForHumanActionForQa(
        RunState run,
        LegalAction ha,
        CombatMove? hmv,
        out string reason)
    {
        return ShouldYieldForHumanAction(run, ha, hmv, default, bestAiIsEndTurn: false, smartYield: true, out reason);
    }
#endif

    private static bool ShouldYieldForHumanAction(
        RunState run,
        LegalAction ha,
        CombatMove? hmv,
        ServerReply r,
        bool bestAiIsEndTurn,
        bool smartYield,
        out string reason)
    {
        _ = r;
        _ = bestAiIsEndTurn;
        if (!smartYield)
        {
            reason = "smart_yield_off";
            return true;
        }

        // 1. Potions always yield (ally/combat/debuff/burst potions).
        if (ha.Verb == Verb.UsePotion)
        {
            reason = "potion";
            return true;
        }

        Player? actor = ha.Seat >= 0 && ha.Seat < run.Players.Count ? run.Players[ha.Seat] : null;
        CardModel? card = (ha.Source.Object as CardModel) ?? hmv?.Card;
        if (card == null)
        {
            reason = "no_card";
            return false;
        }

        // 2. Ally-targeted or team-affecting cards always yield.
        if (card.TargetType == TargetType.AnyAlly || card.TargetType == TargetType.AllAllies)
        {
            reason = "ally_target";
            return true;
        }
        Creature? tgt = ha.Target.Object as Creature;
        if (tgt != null && tgt.IsPlayer && (actor == null || !ReferenceEquals(tgt, actor.Creature)))
        {
            reason = "ally_creature";
            return true;
        }

        bool hasMeta = ArchetypeTilt.TryGetCardMetadata(
            card,
            out string textLower,
            out string _,
            out string _,
            out bool _,
            out bool _);

        if (hasMeta && TacticalSanityOverrides.HasTeamEffectText(textLower))
        {
            reason = "team_effect";
            return true;
        }

        // 3. Killing blow (single-target or AoE lethal attack) always yields so bots don't waste hits or misorder death triggers.
        if (actor != null && IsLethalHumanPlay(actor, card, tgt, textLower))
        {
            reason = "killing_blow";
            return true;
        }

        // 4. Centralized TacticalSanityOverrides filter: Weak-only cards (Neutralize, Clothesline, Sucker Punch,
        //    Crippling Cloud, Intimidate, etc.) NEVER yield AI attacks unless stripping Artifact!
        if (TacticalSanityOverrides.IsTrueAttackSetupCard(
            BuildAttackSetupFacts(card, tgt, textLower),
            out reason))
        {
            return true;
        }

        return false;
    }

    private static AttackSetupCardFacts BuildAttackSetupFacts(
        CardModel card,
        Creature? singleTarget,
        string descriptionLower)
    {
        IEnumerable<string>? varKeys = null;
        try
        {
            if (card.DynamicVars != null && card.DynamicVars.Count > 0)
            {
                varKeys = card.DynamicVars.Keys;
            }
        }
        catch { }

        return new AttackSetupCardFacts
        {
            CardId = card.Id.Entry ?? "",
            TargetType = card.TargetType.ToString(),
            DynamicVarKeys = varKeys,
            DescriptionLower = descriptionLower ?? "",
            EnemyHasArtifact = TargetOrAnyEnemyHasArtifact(card, singleTarget),
            TargetsAllyOrTeam = card.TargetType == TargetType.AnyAlly
                || card.TargetType == TargetType.AllAllies
                || (singleTarget != null && singleTarget.IsPlayer),
        };
    }

    private static bool TargetOrAnyEnemyHasArtifact(CardModel card, Creature? singleTarget)
    {
        try
        {
            if (singleTarget != null && !singleTarget.IsPlayer && singleTarget.IsAlive)
            {
                return CreatureHasPower(singleTarget, "ARTIFACT_POWER");
            }
            if (card.TargetType == TargetType.AllEnemies || card.TargetType == TargetType.RandomEnemy)
            {
                CombatState? cs = CombatManager.Instance?.DebugOnlyGetState();
                if (cs != null)
                {
                    IReadOnlyList<Creature> enemies = cs.Enemies;
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        Creature e = enemies[i];
                        if (e != null && e.IsAlive && CreatureHasPower(e, "ARTIFACT_POWER"))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool CreatureHasPower(Creature c, string powerIdEntry)
    {
        IReadOnlyList<PowerModel>? powers = c.Powers;
        if (powers == null) return false;
        for (int i = 0; i < powers.Count; i++)
        {
            PowerModel? pw = powers[i];
            if (pw != null && pw.Amount > 0 && string.Equals(pw.Id?.Entry, powerIdEntry, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsLethalHumanPlay(Player actor, CardModel card, Creature? singleTarget, string textLower)
    {
        if (!string.IsNullOrEmpty(textLower) && textLower.Contains("set their hp to 0", StringComparison.Ordinal))
        {
            return true;
        }

        DynamicVarSet? vars = card.DynamicVars;
        bool hasDamageVar = vars != null
            && (vars.ContainsKey("Damage") || vars.ContainsKey("CalculatedDamage") || vars.ContainsKey("OstyDamage"));
        if (card.Type != CardType.Attack && !hasDamageVar)
        {
            return false;
        }

        if (singleTarget != null && !singleTarget.IsPlayer && singleTarget.IsAlive)
        {
            int dmg = EstimateCardDamage(actor, card, singleTarget);
            return dmg > 0 && dmg >= singleTarget.CurrentHp + singleTarget.Block;
        }

        if (card.TargetType == TargetType.AllEnemies || card.TargetType == TargetType.RandomEnemy)
        {
            CombatState? cs = CombatManager.Instance?.DebugOnlyGetState();
            if (cs != null)
            {
                IReadOnlyList<Creature> enemies = cs.Enemies;
                for (int i = 0; i < enemies.Count; i++)
                {
                    Creature e = enemies[i];
                    if (e == null || !e.IsAlive) continue;
                    int dmg = EstimateCardDamage(actor, card, e);
                    if (dmg > 0 && dmg >= e.CurrentHp + e.Block)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int EstimateCardDamage(Player actor, CardModel card, Creature target)
    {
        try
        {
            DynamicVarSet? vars = card.DynamicVars;
            decimal baseDmg = 0m;
            bool isOsty = false;
            if (vars != null && vars.Count > 0)
            {
                if (vars.TryGetValue("Damage", out DynamicVar? dv) && dv != null)
                {
                    baseDmg = dv.BaseValue;
                }
                else if (vars.TryGetValue("CalculatedDamage", out DynamicVar? cdv) && cdv != null)
                {
                    baseDmg = cdv.BaseValue > 0m ? cdv.BaseValue : cdv.PreviewValue;
                }
                else if (vars.TryGetValue("OstyDamage", out DynamicVar? odv) && odv != null)
                {
                    baseDmg = odv.BaseValue;
                    isOsty = true;
                }
            }

            string id = card.Id.Entry.ToUpperInvariant();
            if (baseDmg <= 0m && id.Contains("BODY_SLAM", StringComparison.Ordinal))
            {
                baseDmg = actor.Creature.Block;
            }
            if (baseDmg <= 0m) return 0;

            int strength = 0;
            int vigor = 0;
            bool attackerWeak = false;
            IReadOnlyList<PowerModel>? aPowers = actor.Creature.Powers;
            if (aPowers != null && !isOsty)
            {
                for (int i = 0; i < aPowers.Count; i++)
                {
                    PowerModel? pw = aPowers[i];
                    string? pid = pw?.Id?.Entry;
                    if (pw == null || string.IsNullOrEmpty(pid)) continue;
                    if (pid.Equals("STRENGTH_POWER", StringComparison.OrdinalIgnoreCase))
                        strength += pw.Amount;
                    else if (pid.Equals("VIGOR_POWER", StringComparison.OrdinalIgnoreCase))
                        vigor += pw.Amount;
                    else if (pid.Equals("WEAK_POWER", StringComparison.OrdinalIgnoreCase) && pw.Amount > 0)
                        attackerWeak = true;
                }
            }

            int strMult = 1;
            if (id.Contains("HEAVY_BLADE", StringComparison.Ordinal) && vars != null
                && vars.TryGetValue("Strength", out DynamicVar? smVar) && smVar != null && smVar.BaseValue > 1m)
            {
                strMult = (int)smVar.BaseValue;
            }

            decimal dmg = baseDmg + (strength * strMult) + vigor;
            if (dmg <= 0m) return 0;
            if (attackerWeak) dmg *= 0.75m;

            bool targetVuln = false;
            bool targetIntangible = false;
            IReadOnlyList<PowerModel>? tPowers = target.Powers;
            if (tPowers != null)
            {
                for (int i = 0; i < tPowers.Count; i++)
                {
                    PowerModel? pw = tPowers[i];
                    string? pid = pw?.Id?.Entry;
                    if (pw == null || string.IsNullOrEmpty(pid) || pw.Amount <= 0) continue;
                    if (pid.Equals("VULNERABLE_POWER", StringComparison.OrdinalIgnoreCase))
                        targetVuln = true;
                    else if (pid.Equals("INTANGIBLE_POWER", StringComparison.OrdinalIgnoreCase))
                        targetIntangible = true;
                }
            }

            if (targetVuln) dmg *= 1.5m;
            int perHit = Math.Max(0, (int)Math.Floor(dmg));
            if (targetIntangible && perHit > 1) perHit = 1;

            int hits = 1;
            if (vars != null)
            {
                if (vars.TryGetValue("HitCount", out DynamicVar? hc) && hc != null && hc.BaseValue > 1m)
                    hits = (int)hc.BaseValue;
                else if (vars.TryGetValue("CalculatedHitCount", out DynamicVar? chc) && chc != null && chc.BaseValue > 1m)
                    hits = (int)chc.BaseValue;
                else if (card.Type == CardType.Attack && vars.TryGetValue("Repeat", out DynamicVar? rp) && rp != null && rp.BaseValue > 1m)
                    hits = (int)rp.BaseValue;
            }
            if (card.EnergyCost.CostsX && actor.PlayerCombatState != null)
            {
                hits = Math.Max(hits, Math.Max(1, actor.PlayerCombatState.Energy));
            }

            return perHit * hits;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Non-blocking joint combat inference for the Godot main thread:
    /// encodes the frame synchronously (~0.6ms, thread-safe on main thread) and runs TCP I/O on a background thread.
    /// </summary>
    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeJointCombatOnMainThread(RunState run, CombatState combat)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeJointCombat(run, combat);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain joint combat encode failed: {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    /// <summary>
    /// Gates candidate personality logit tilts through <see cref="SafeRegretProjector"/> over raw SpireNet
    /// logits, guaranteeing Delta-pwin &lt;= 1.5pp in Safe/Subtle mode while permitting heavy-tail spikes in
    /// Chaos Engine mode and emitting <see cref="BotSreTelemetry.RecordDynamicsProjection"/> diagnostics.
    /// </summary>
    private bool TryApplySafeRegretProjection(
        float[]? rawLogits,
        IReadOnlyList<LegalAction> actions,
        int seat,
        bool filterBySeat,
        float statePwin,
        float[]? personalityBiases,
        float seatTemp,
        out int chosenGlobalRow,
        out float[]? projectedProbs)
    {
        chosenGlobalRow = -1;
        projectedProbs = null;
        if (rawLogits == null || rawLogits.Length == 0 || actions.Count == 0)
        {
            return false;
        }

        int chaos = _cfg.EffectivePersonalityChaos;
        if (chaos <= BotSoul.ChaosOff)
        {
            return false;
        }

        int n = Math.Min(rawLogits.Length, actions.Count);
        int seatCount = 0;
        for (int i = 0; i < n; i++)
        {
            if (!filterBySeat || actions[i].Seat == seat) seatCount++;
        }
        if (seatCount <= 0) return false;

        ImpulseSample impulse = Dynamics.SampleSeatImpulse(seat, chaos);
        float impulseGain = impulse.Tier switch
        {
            ImpulseTier.TailSpike => 1.0f + MathF.Min(2.0f, impulse.Magnitude),
            ImpulseTier.Flavor => 1.0f + (0.45f * impulse.Magnitude),
            _ => 0.65f,
        };

        int[] rowMap = new int[seatCount];
        float[] seatLogits = new float[seatCount];
        float[] seatTilt = new float[seatCount];
        bool anyTilt = false;
        int k = 0;
        for (int i = 0; i < n; i++)
        {
            if (filterBySeat && actions[i].Seat != seat) continue;
            rowMap[k] = i;
            seatLogits[k] = rawLogits[i];
            float pb = (personalityBiases != null && i < personalityBiases.Length) ? personalityBiases[i] : 0f;
            float scaledTilt = pb * impulseGain;
            seatTilt[k] = scaledTilt;
            if (MathF.Abs(scaledTilt) > 1e-5f) anyTilt = true;
            k++;
        }
        if (!BotPersonalityDisplay.ShouldUseSafeRegretProjection(chaos, seatTemp, anyTilt))
        {
            return false;
        }

        float[] localProbs = new float[seatCount];
        ProjectionResult res;
        lock (_projRngLock)
        {
            res = SafeRegretProjector.ProjectFromLogits(
                seatLogits,
                statePwin,
                seatTilt,
                chaos,
                seatTemp,
                impulse.Tier,
                _projRng,
                localProbs);
        }

        if (res.ChosenIndex < 0 || res.ChosenIndex >= seatCount) return false;
        chosenGlobalRow = rowMap[res.ChosenIndex];

        float[] fullProbs = new float[actions.Count];
        for (int i = 0; i < seatCount; i++)
        {
            fullProbs[rowMap[i]] = localProbs[i];
        }
        projectedProbs = fullProbs;

        BotSreTelemetry.RecordDynamicsProjection(
            seat: seat,
            chaosLevel: chaos,
            estimatedRegret: res.EstimatedRegret,
            budgetEpsilon: res.BudgetEpsilon,
            wasClamped: res.WasClamped,
            deviatedFromOptimal: res.DeviatedFromOptimal,
            moodTag: Dynamics.FormatPromptMoodTag(seat),
            impulseTier: impulse.Tier.ToString());
        return true;
    }

    public JointCombatChoice? ResolveJointCombatOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        RunState run,
        bool allowYieldToHuman,
        IReadOnlyCollection<int>? aiSeats = null,
        float[]? actionBiases = null,
        IReadOnlyDictionary<int, string>? seatPersonalities = null,
        bool captureProbs = false)
    {
        try
        {
            HashSet<int> aiSeatSet = new HashSet<int>();
            if (aiSeats != null)
            {
                foreach (int s in aiSeats) aiSeatSet.Add(s);
            }
            else
            {
                for (int s = 1; s < run.Players.Count; s++) aiSeatSet.Add(s);
            }
            if (aiSeatSet.Count == 0) return null;
            int partySize = run.Players.Count;

            int effectiveChaos = _cfg.EffectivePersonalityChaos;
            float[]? persBiases = BotPersonality.BuildCombatBiases(actions, seatPersonalities, effectiveChaos);
            bool anyNonZeroSeatTemp = false;
            if (effectiveChaos > BotSoul.ChaosOff)
            {
                foreach (int s in aiSeatSet)
                {
                    string sp = (seatPersonalities != null && seatPersonalities.TryGetValue(s, out string? pVal))
                        ? pVal
                        : BotPersonality.Balanced;
                    if (BotPersonality.EffectiveTemperature(_cfg.BotTemperature, sp, effectiveChaos) > BotPersonalityDisplay.PureGmTempEpsilon)
                    {
                        anyNonZeroSeatTemp = true;
                        break;
                    }
                }
            }
            bool useSafeProjection = BotPersonalityDisplay.ShouldRequestRawLogitsForSafeProjection(
                _cfg.BotTemperature,
                effectiveChaos,
                hasAnyPersonalityBias: persBiases != null,
                hasAnyNonZeroSeatTemp: anyNonZeroSeatTemp);
            float[]? combinedBiases = BotPersonality.MergeBiases(actionBiases, persBiases);

            // When SafeRegretProjector applies (ε > 0% with any role bias or non-zero seat temperature), query raw logits
            // (directive biases only) so SafeRegretProjector mathematically bounds ΔP(win) ≤ ε for EVERY personality.
            // When ε == 0%, enforce temperatureOverride = 0.0f unconditionally so T has zero effect (pure argmax).
            ServerReply? coord = QueryServerDetailed(
                frame,
                "IRONCLAD",
                seat: -1,
                aiSeats: aiSeatSet,
                actionBiases: useSafeProjection ? actionBiases : combinedBiases,
                temperatureOverride: (useSafeProjection || effectiveChaos <= BotSoul.ChaosOff) ? 0.0f : null,
                returnLogits: captureProbs || useSafeProjection,
                partySize: partySize);
            if (!coord.HasValue) return null;
            ServerReply r = coord.Value;

            bool actionIsHuman = r.ActionSeat >= 0 && r.ActionSeat < run.Players.Count && !aiSeatSet.Contains(r.ActionSeat);
            if (allowYieldToHuman && actionIsHuman && r.ActionRow >= 0 && r.ActionRow < actions.Count)
            {
                LegalAction ha = actions[r.ActionRow];
                if (ha.Verb != Verb.EndTurn)
                {
                    CombatMove? hmv = ActionToCombatMove(ha, run.Players[r.ActionSeat]);
                    bool bestAiIsEndTurn = r.BestAiRow >= 0 && r.BestAiRow < actions.Count && actions[r.BestAiRow].Verb == Verb.EndTurn;
                    if (ShouldYieldForHumanAction(run, ha, hmv, r, bestAiIsEndTurn, _cfg.SmartHumanYield, out string yieldReason))
                    {
                        string hint = hmv.HasValue ? hmv.Value.Description.Replace("[AI] ", "") : "your setup move";
                        var (speakerSeat, speech) = BuildTeammateRequest(run, ha, hmv, r.BestAiSeat, aiSeatSet);
                        return new JointCombatChoice
                        {
                            YieldToHuman = true,
                            YieldHint = hint,
                            RequestSpeakerSeat = speakerSeat,
                            RequestSpeech = speech,
                            ActingSeat = r.ActionSeat,
                            Pwin = r.Pwin >= 0f ? r.Pwin : null,
                        };
                    }
                    else
                    {
                        string moveLabel = hmv?.Card?.Title
                            ?? (hmv.HasValue ? hmv.Value.Description.Replace("[AI] ", "") : ha.Verb.ToString());
                        string gapTxt = (float.IsFinite(r.ActionLogit) && float.IsFinite(r.BestAiLogit))
                            ? $"reason={yieldReason}, gap={r.ActionLogit - r.BestAiLogit:F2}"
                            : $"reason={yieldReason}";
                        string aiTxt = r.BestAiSeat >= 0 ? $"Seat {r.BestAiSeat}" : "AI";
                        Log.Info($"[Yield] Skipping non-shared yield for Seat {r.ActionSeat} {moveLabel} ({gapTxt}) -> {aiTxt} acting");
                    }
                }
            }

            int aiSeat = r.BestAiSeat;
            int chosenRow = r.BestAiRow;

            // Bulletproof fallback if talking to an older server that filtered `seat >= 1` and returned a human seat
            if (!aiSeatSet.Contains(aiSeat))
            {
                List<int> humanRows = new List<int>();
                for (int i = 0; i < actions.Count; i++)
                {
                    if (!aiSeatSet.Contains(actions[i].Seat)) humanRows.Add(i);
                }
                if (humanRows.Count < actions.Count)
                {
                    ServerReply? fb = QueryServerDetailed(
                        frame,
                        "IRONCLAD",
                        seat: -1,
                        bannedRows: humanRows,
                        aiSeats: aiSeatSet,
                        actionBiases: combinedBiases,
                        temperatureOverride: effectiveChaos <= BotSoul.ChaosOff ? 0.0f : null,
                        partySize: partySize);
                    if (fb.HasValue && fb.Value.ActionRow >= 0 && fb.Value.ActionRow < actions.Count && aiSeatSet.Contains(actions[fb.Value.ActionRow].Seat))
                    {
                        chosenRow = fb.Value.ActionRow;
                        aiSeat = actions[chosenRow].Seat;
                    }
                }
            }

            if (aiSeat >= 0 && aiSeat < run.Players.Count && aiSeatSet.Contains(aiSeat))
            {
                Player aiPlayer = run.Players[aiSeat];
                string ch = aiPlayer.Character.Id.Entry;
                string seatPers = (seatPersonalities != null && seatPersonalities.TryGetValue(aiSeat, out string? sp))
                    ? sp
                    : BotPersonality.Balanced;
                float effectiveBaseTemp = effectiveChaos <= BotSoul.ChaosOff ? 0.0f : _cfg.BotTemperature;
                float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, seatPers, effectiveChaos);
                bool needSpecialistOrTemp = (!string.Equals(ch, "IRONCLAD", StringComparison.OrdinalIgnoreCase) && HasSpecialistFor(ch, partySize))
                    || MathF.Abs(seatTemp - effectiveBaseTemp) > 0.001f;
                float[]? capturedProbs = captureProbs ? r.ActionProbs : null;
                int? capturedProbsSeat = null;
                float[]? rawSeatLogits = r.ActionLogits;
                float seatPwin = r.Pwin >= 0f ? r.Pwin : 0.50f;
                if (needSpecialistOrTemp)
                {
                    string queryChar = HasSpecialistFor(ch, partySize) ? ch : "IRONCLAD";
                    if (captureProbs || useSafeProjection)
                    {
                        ServerReply? specRep = QueryServerDetailed(
                            frame,
                            queryChar,
                            seat: aiSeat,
                            actionBiases: useSafeProjection ? actionBiases : combinedBiases,
                            temperatureOverride: useSafeProjection ? 0.0f : seatTemp,
                            returnLogits: true,
                            partySize: partySize);
                        if (specRep.HasValue && specRep.Value.ActionRow >= 0 && specRep.Value.ActionRow < actions.Count && actions[specRep.Value.ActionRow].Seat == aiSeat)
                        {
                            chosenRow = specRep.Value.ActionRow;
                            if (specRep.Value.ActionLogits != null)
                            {
                                rawSeatLogits = specRep.Value.ActionLogits;
                            }
                            if (specRep.Value.Pwin >= 0f) seatPwin = specRep.Value.Pwin;
                            if (specRep.Value.ActionProbs != null)
                            {
                                capturedProbs = specRep.Value.ActionProbs;
                                capturedProbsSeat = aiSeat;
                            }
                        }
                    }
                    else
                    {
                        int? specRow = QueryServer(frame, queryChar, seat: aiSeat, actionBiases: combinedBiases, temperatureOverride: seatTemp, partySize: partySize);
                        if (specRow.HasValue && specRow.Value >= 0 && specRow.Value < actions.Count && actions[specRow.Value].Seat == aiSeat)
                        {
                            chosenRow = specRow.Value;
                        }
                    }
                }
                if (useSafeProjection && TryApplySafeRegretProjection(
                    rawSeatLogits,
                    actions,
                    aiSeat,
                    filterBySeat: true,
                    seatPwin,
                    persBiases,
                    seatTemp,
                    out int projectedRow,
                    out float[]? projectedProbs))
                {
                    chosenRow = projectedRow;
                    if (captureProbs && projectedProbs != null)
                    {
                        capturedProbs = projectedProbs;
                        capturedProbsSeat = aiSeat;
                    }
                }
                if (chosenRow >= 0 && chosenRow < actions.Count && actions[chosenRow].Seat == aiSeat)
                {
                    CombatMove? mv = ActionToCombatMove(actions[chosenRow], aiPlayer);
                    if (mv.HasValue)
                    {
                        return new JointCombatChoice
                        {
                            YieldToHuman = false,
                            ActingSeat = aiSeat,
                            Move = mv.Value,
                            Pwin = r.Pwin >= 0f ? r.Pwin : null,
                            Actions = captureProbs ? actions : null,
                            ActionProbs = capturedProbs,
                            ProbsSeat = capturedProbsSeat,
                        };
                    }
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async joint combat failed: {e.Message}");
        }
        return null;
    }

    public JointCombatChoice? ChooseJointCombatMove(RunState run, CombatState combat, bool allowYieldToHuman) =>
        ChooseJointCombatMove(run, combat, allowYieldToHuman, actionBiases: null);

    public JointCombatChoice? ChooseJointCombatMove(RunState run, CombatState combat, bool allowYieldToHuman, float[]? actionBiases)
    {
        if (_encoder != null && EnsureConnected())
        {
            try
            {
                var (frame, actions) = _encoder.EncodeJointCombat(run, combat);
                if (frame != null && actions.Count > 0)
                {
                    Dictionary<int, string>? persMap = null;
                    if (AiPartyRun.Current is AiPartyRun curParty)
                    {
                        persMap = new Dictionary<int, string>(curParty.AiSeats.Count);
                        foreach (int s in curParty.AiSeats)
                        {
                            persMap[s] = curParty.GetSeatPersonality(s);
                        }
                    }
                    JointCombatChoice? choice = ResolveJointCombatOffThread(
                        frame,
                        actions,
                        run,
                        allowYieldToHuman,
                        AiPartyRun.Current?.AiSeats,
                        actionBiases,
                        persMap);
                    if (choice.HasValue) return choice;
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain joint combat encode failed: {e.Message}");
            }
        }
        return _fallback.ChooseJointCombatMove(run, combat, allowYieldToHuman);
    }

    public CombatMove ChooseCombatMove(RunState run, CombatState combat, Player player, int seat) =>
        ChooseCombatMove(run, combat, player, seat, actionBiases: null, personality: AiPartyRun.Current?.GetSeatPersonality(seat));

    public CombatMove ChooseCombatMove(RunState run, CombatState combat, Player player, int seat, float[]? actionBiases, string? personality = null)
    {
        if (_encoder != null && EnsureConnected())
        {
            try
            {
                var (frame, actions) = _encoder.EncodeCombat(run, combat, player, seat);
                if (frame != null && actions.Count > 0)
                {
                    string pers = BotPersonality.Normalize(personality ?? AiPartyRun.Current?.GetSeatPersonality(seat));
                    int effectiveChaos = _cfg.EffectivePersonalityChaos;
                    float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, pers, effectiveChaos);
                    float[]? persBiases = BotPersonality.BuildSingleSeatCombatBiases(actions, seat, pers, effectiveChaos);
                    if (BotPersonalityDisplay.ShouldUseSafeRegretProjection(effectiveChaos, seatTemp, persBiases != null))
                    {
                        ServerReply? rep = QueryServerDetailed(
                            frame,
                            player.Character.Id.Entry,
                            seat,
                            actionBiases: actionBiases,
                            temperatureOverride: 0.0f,
                            returnLogits: true,
                            partySize: run.Players.Count);
                        if (rep.HasValue)
                        {
                            int chosen = rep.Value.ActionRow;
                            if (TryApplySafeRegretProjection(
                                rep.Value.ActionLogits,
                                actions,
                                seat,
                                filterBySeat: false,
                                rep.Value.Pwin >= 0f ? rep.Value.Pwin : 0.50f,
                                persBiases,
                                seatTemp,
                                out int projectedRow,
                                out _))
                            {
                                chosen = projectedRow;
                            }
                            if (chosen >= 0 && chosen < actions.Count)
                            {
                                CombatMove? mv = ActionToCombatMove(actions[chosen], player);
                                if (mv.HasValue) return mv.Value;
                            }
                        }
                    }
                    else
                    {
                        int? row = QueryServer(frame, player.Character.Id.Entry, seat, actionBiases: actionBiases, temperatureOverride: seatTemp, partySize: run.Players.Count);
                        if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
                        {
                            CombatMove? mv = ActionToCombatMove(actions[row.Value], player);
                            if (mv.HasValue) return mv.Value;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain combat encode failed (Seat {seat}): {e.Message}");
            }
        }
        return _fallback.ChooseCombatMove(run, combat, player, seat);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeRestOnMainThread(
        RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeRest(run, player, seat, options);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain rest encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public RestMove? ResolveRestOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        RunState run,
        string character,
        int seat,
        IReadOnlyList<RestSiteOption> options,
        float[]? actionBiases = null,
        string? personality = null) =>
        ResolveRestWithProbsOffThread(frame, actions, run, character, seat, options, actionBiases, personality, captureProbs: false).Move;

    public (RestMove? Move, float[]? ActionProbs) ResolveRestWithProbsOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        RunState run,
        string character,
        int seat,
        IReadOnlyList<RestSiteOption> options,
        float[]? actionBiases = null,
        string? personality = null,
        bool captureProbs = true)
    {
        try
        {
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            float[]? combined = BotPersonality.MergeBiases(actionBiases, BotPersonality.BuildRestBiases(actions, options, personality, _cfg.EffectivePersonalityChaos));
            ServerReply? rep = QueryServerDetailed(frame, character, seat, actionBiases: combined, temperatureOverride: seatTemp, returnLogits: captureProbs, partySize: run.Players.Count);
            if (rep.HasValue && rep.Value.ActionRow >= 0 && rep.Value.ActionRow < actions.Count)
            {
                LegalAction a = actions[rep.Value.ActionRow];
                float[]? probs = captureProbs ? rep.Value.ActionProbs : null;
                if (a.Verb == Verb.ChooseOption && a.Source.Index >= 0 && a.Source.Index < options.Count)
                {
                    RestSiteOption opt = options[a.Source.Index];
                    if (opt is MendRestSiteOption && a.Aux >= 0 && a.Aux < run.Players.Count)
                    {
                        Player target = run.Players[a.Aux];
                        return (new RestMove
                        {
                            OptionIndex = a.Source.Index,
                            MendTarget = target,
                            Description = $"[AI] Mend -> Seat {a.Aux} ({target.Character.Id.Entry})",
                        }, probs);
                    }
                    return (new RestMove
                    {
                        OptionIndex = a.Source.Index,
                        Description = $"[AI] {opt.OptionId}",
                    }, probs);
                }
                return (new RestMove { OptionIndex = -1, Description = "[AI] Proceed" }, probs);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async rest failed (Seat {seat}): {e.Message}");
        }
        return (null, null);
    }

    public RestMove ChooseRestMove(RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options) =>
        ChooseRestMove(run, player, seat, options, actionBiases: null, personality: AiPartyRun.Current?.GetSeatPersonality(seat));

    public RestMove ChooseRestMove(RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options, float[]? actionBiases, string? personality = null)
    {
        if (_encoder != null && EnsureConnected())
        {
            try
            {
                var (frame, actions) = _encoder.EncodeRest(run, player, seat, options);
                if (frame != null && actions.Count > 0)
                {
                    string pers = BotPersonality.Normalize(personality ?? AiPartyRun.Current?.GetSeatPersonality(seat));
                    float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, pers, _cfg.EffectivePersonalityChaos);
                    float[]? combined = BotPersonality.MergeBiases(actionBiases, BotPersonality.BuildRestBiases(actions, options, pers, _cfg.EffectivePersonalityChaos));
                    int? row = QueryServer(frame, player.Character.Id.Entry, seat, actionBiases: combined, temperatureOverride: seatTemp, partySize: run.Players.Count);
                    if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
                    {
                        LegalAction a = actions[row.Value];
                        if (a.Verb == Verb.ChooseOption && a.Source.Index >= 0 && a.Source.Index < options.Count)
                        {
                            RestSiteOption opt = options[a.Source.Index];
                            if (opt is MendRestSiteOption && a.Aux >= 0 && a.Aux < run.Players.Count)
                            {
                                Player target = run.Players[a.Aux];
                                return new RestMove
                                {
                                    OptionIndex = a.Source.Index,
                                    MendTarget = target,
                                    Description = $"[AI] Mend -> Seat {a.Aux} ({target.Character.Id.Entry})",
                                };
                            }
                            return new RestMove
                            {
                                OptionIndex = a.Source.Index,
                                Description = $"[AI] {opt.OptionId}",
                            };
                        }
                        return new RestMove { OptionIndex = -1, Description = "[AI] Proceed" };
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain rest encode failed (Seat {seat}): {e.Message}");
            }
        }
        return _fallback.ChooseRestMove(run, player, seat, options);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeTreasureRelicOnMainThread(
        RunState run,
        TreasureRoom? troom,
        int seat,
        IReadOnlyList<RelicModel> relics,
        IReadOnlyList<int>? seatVotes = null)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeTreasureRelics(run, troom, seat, relics, seatVotes);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain treasure encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public int? ResolveTreasureRelicOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        IReadOnlyList<int> humanTakenIndices,
        string? personality = null)
    {
        try
        {
            List<int> banned = new List<int>(humanTakenIndices);
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            int? row = QueryServer(frame, character, seat, banned, temperatureOverride: seatTemp);
            if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
            {
                int idx = actions[row.Value].Source.Index;
                if (!humanTakenIndices.Contains(idx)) return idx;
                Log.Warn($"TcpBrain async treasure ignored banned relic idx={idx} (Seat {seat})");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async treasure failed (Seat {seat}): {e.Message}");
        }
        return null;
    }

    public int ChooseTreasureRelic(RunState run, Player player, int seat, IReadOnlyList<RelicModel> relics, IReadOnlyList<int> humanTakenIndices)
    {
        if (_encoder != null && EnsureConnected() && run.CurrentRoom is TreasureRoom troom)
        {
            try
            {
                var (frame, actions) = _encoder.EncodeTreasureRelics(run, troom, seat, relics);
                if (frame != null && actions.Count > 0)
                {
                    List<int> banned = new List<int>(humanTakenIndices);
                    float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, AiPartyRun.Current?.GetSeatPersonality(seat), _cfg.EffectivePersonalityChaos);
                    int? row = QueryServer(frame, player.Character.Id.Entry, seat, banned, temperatureOverride: seatTemp, partySize: run.Players.Count);
                    if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
                    {
                        int idx = actions[row.Value].Source.Index;
                        if (!humanTakenIndices.Contains(idx)) return idx;
                        Log.Warn($"TcpBrain treasure ignored banned relic idx={idx} (Seat {seat})");
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain treasure encode failed (Seat {seat}): {e.Message}");
            }
        }
        return _fallback.ChooseTreasureRelic(run, player, seat, relics, humanTakenIndices);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeEventOnMainThread(
        RunState run,
        Player player,
        int seat,
        EventModel ev,
        EventSynchronizer? esync = null)
    {
        if (_encoder == null || ev == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeEvent(run, player, seat, ev, esync);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain event encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public (int? OptionIndex, float[]? ActionProbs) ResolveEventWithProbsOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? personality = null,
        bool captureProbs = true)
    {
        try
        {
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            ServerReply? rep = QueryServerDetailed(frame, character, seat, temperatureOverride: seatTemp, returnLogits: captureProbs);
            if (rep.HasValue && rep.Value.ActionRow >= 0 && rep.Value.ActionRow < actions.Count)
            {
                LegalAction a = actions[rep.Value.ActionRow];
                float[]? probs = captureProbs ? rep.Value.ActionProbs : null;
                if (a.Verb == Verb.ChooseOption && a.Source.Index >= 0)
                {
                    return (a.Source.Index, probs);
                }
                return (null, probs);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async event failed (Seat {seat}): {e.Message}");
        }
        return (null, null);
    }

    public int ChooseEventOption(RunState run, Player player, int seat, IReadOnlyList<EventOption> options) =>
        _fallback.ChooseEventOption(run, player, seat, options);

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions, List<RewardItemKind> ItemKinds) EncodeRewardsOnMainThread(
        RunState run,
        Player player,
        int seat,
        RewardsSet? set,
        bool isTerminal,
        bool proceedEnabled)
    {
        if (_encoder == null)
        {
            return BuildOfflineRewardsActions(player, seat, set, proceedEnabled);
        }
        try
        {
            return _encoder.EncodeRewards(run, player, seat, set, isTerminal, proceedEnabled);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain rewards encode failed (Seat {seat}): {e.Message}");
            return BuildOfflineRewardsActions(player, seat, set, proceedEnabled);
        }
    }

    private static (byte[]? Frame, IReadOnlyList<LegalAction> Actions, List<RewardItemKind> ItemKinds) BuildOfflineRewardsActions(
        Player player,
        int seat,
        RewardsSet? set,
        bool proceedEnabled)
    {
        var actions = new List<LegalAction>(8);
        var kinds = new List<RewardItemKind>(8);
        if (set != null)
        {
            List<Reward> rewards = set.Rewards;
            for (int i = 0; i < rewards.Count; i++)
            {
                Reward rw = rewards[i];
                if (rw == null || rw.SuccessfullySelected) continue;
                if (rw is LinkedRewardSet || rw.ParentRewardSet != null) continue;
                if (rw is PotionReward pr && (pr.Potion == null || !player.HasOpenPotionSlots)) continue;
#if !STS2_V0111
                if (rw is CardUpgradeReward && !player.Deck.Cards.Any(c => c.IsUpgradable)) continue;
#endif
                if (rw is CardRemovalReward && !player.Deck.Cards.Any(c => c.IsRemovable)) continue;
                RewardItemKind kind = rw switch
                {
                    RelicReward => RewardItemKind.Relic,
                    GoldReward => RewardItemKind.Gold,
                    PotionReward => RewardItemKind.Potion,
                    CardReward => RewardItemKind.CardReward,
                    SpecialCardReward => RewardItemKind.SpecialCard,
#if !STS2_V0111
                    CardUpgradeReward => RewardItemKind.Upgrade,
#endif
                    CardRemovalReward => RewardItemKind.Removal,
                    _ => RewardItemKind.Other,
                };
                actions.Add(new LegalAction(Verb.ChooseOption, seat, GameRef.OfReward(rw, i), GameRef.None, 0));
                kinds.Add(kind);
            }
        }
        if (proceedEnabled)
        {
            actions.Add(new LegalAction(Verb.Proceed, seat, GameRef.None, GameRef.None, 0));
            kinds.Add(RewardItemKind.Proceed);
        }
        return (null, actions, kinds);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCardRewardOnMainThread(
        RunState run,
        CardReward reward,
        int seat,
        IReadOnlyList<CardRewardAlternative> alternatives)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeCardReward(run, reward, seat, alternatives);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain card reward encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public (int ChoiceIndex, string Description)? ResolveCardRewardOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        CardReward reward,
        IReadOnlyList<CardRewardAlternative> alternatives,
        string? archetype = null,
        string? personality = null) =>
        ResolveCardRewardWithProbsOffThread(frame, actions, character, seat, reward, alternatives, archetype, personality, captureProbs: false).Choice;

    public ((int ChoiceIndex, string Description)? Choice, float[]? ActionProbs) ResolveCardRewardWithProbsOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        CardReward reward,
        IReadOnlyList<CardRewardAlternative> alternatives,
        string? archetype = null,
        string? personality = null,
        bool captureProbs = true)
    {
        try
        {
            float[]? biases = ArchetypeTilt.BuildCardRewardBiases(actions, reward, archetype);
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            ServerReply? rep = QueryServerDetailed(frame, character, seat, actionBiases: biases, temperatureOverride: seatTemp, returnLogits: captureProbs);
            if (rep.HasValue && rep.Value.ActionRow >= 0 && rep.Value.ActionRow < actions.Count)
            {
                int rowVal = rep.Value.ActionRow;
                LegalAction a = actions[rowVal];
                float[]? probs = captureProbs ? rep.Value.ActionProbs : null;
                if (a.Verb == Verb.PickOfferCard && a.Source.Index >= 0 && a.Source.Index < reward._cards.Count)
                {
                    CardModel picked = reward._cards[a.Source.Index].Card;
                    string tag = (biases != null && rowVal < biases.Length && biases[rowVal] > 0f && ArchetypeTilt.IsActive(archetype))
                        ? $" ({archetype})"
                        : "";
                    return ((a.Source.Index, $"[AI] Draft {picked.Title}{tag}"), probs);
                }
                if (a.Verb == Verb.ChooseOption)
                {
                    int altIdx = Math.Clamp(a.Source.Index, 0, Math.Max(0, alternatives.Count - 1));
                    string altName = altIdx < alternatives.Count ? alternatives[altIdx].OptionId : "Skip";
                    return ((reward._cards.Count + altIdx, $"[AI] Card: {altName}"), probs);
                }
                return (null, probs);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async card reward failed (Seat {seat}): {e.Message}");
        }
        return (null, null);
    }

    public (int ChoiceIndex, string Description) ChooseCardReward(
        RunState run,
        Player player,
        int seat,
        CardReward reward,
        IReadOnlyList<CardRewardAlternative> alternatives) =>
        ChooseCardReward(run, player, seat, reward, alternatives, AiPartyRun.Current?.GetSeatArchetype(seat));

    public (int ChoiceIndex, string Description) ChooseCardReward(
        RunState run,
        Player player,
        int seat,
        CardReward reward,
        IReadOnlyList<CardRewardAlternative> alternatives,
        string? archetype)
    {
        if (_encoder != null && EnsureConnected())
        {
            try
            {
                var (frame, actions) = _encoder.EncodeCardReward(run, reward, seat, alternatives);
                if (frame != null && actions.Count > 0)
                {
                    float[]? biases = ArchetypeTilt.BuildCardRewardBiases(actions, reward, archetype);
                    float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, AiPartyRun.Current?.GetSeatPersonality(seat), _cfg.EffectivePersonalityChaos);
                    int? row = QueryServer(frame, player.Character.Id.Entry, seat, actionBiases: biases, temperatureOverride: seatTemp, partySize: run.Players.Count);
                    if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
                    {
                        LegalAction a = actions[row.Value];
                        if (a.Verb == Verb.PickOfferCard && a.Source.Index >= 0 && a.Source.Index < reward._cards.Count)
                        {
                            CardModel picked = reward._cards[a.Source.Index].Card;
                            string tag = (biases != null && row.Value < biases.Length && biases[row.Value] > 0f && ArchetypeTilt.IsActive(archetype))
                                ? $" ({archetype})"
                                : "";
                            return (a.Source.Index, $"[AI] Draft {picked.Title}{tag}");
                        }
                        if (a.Verb == Verb.ChooseOption)
                        {
                            int altIdx = Math.Clamp(a.Source.Index, 0, Math.Max(0, alternatives.Count - 1));
                            string altName = altIdx < alternatives.Count ? alternatives[altIdx].OptionId : "Skip";
                            return (reward._cards.Count + altIdx, $"[AI] Card: {altName}");
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain card reward encode failed (Seat {seat}): {e.Message}");
            }
        }
        return _fallback.ChooseCardReward(run, player, seat, reward, alternatives);
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeShopOnMainThread(
        RunState run,
        Player player,
        int seat,
        MerchantInventory inventory)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeShop(run, player, seat, inventory);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain shop encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public (MerchantEntry? Entry, string Description) ResolveShopOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? archetype = null,
        string? personality = null)
    {
        var (entry, desc, _) = ResolveShopWithProbsOffThread(frame, actions, character, seat, archetype, personality, captureProbs: false);
        return (entry, desc);
    }

    public (MerchantEntry? Entry, string Description, float[]? ActionProbs) ResolveShopWithProbsOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? archetype = null,
        string? personality = null,
        bool captureProbs = true)
    {
        try
        {
            float[]? biases = ArchetypeTilt.BuildShopBiases(actions, archetype);
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            ServerReply? rep = QueryServerDetailed(frame, character, seat, actionBiases: biases, temperatureOverride: seatTemp, returnLogits: captureProbs);
            if (rep.HasValue && rep.Value.ActionRow >= 0 && rep.Value.ActionRow < actions.Count)
            {
                int rowVal = rep.Value.ActionRow;
                LegalAction a = actions[rowVal];
                float[]? probs = captureProbs ? rep.Value.ActionProbs : null;
                if (a.Verb == Verb.ChooseOption && a.Source.Object is MerchantEntry entry)
                {
                    string tag = (biases != null && rowVal < biases.Length && biases[rowVal] > 0f && ArchetypeTilt.IsActive(archetype))
                        ? $" ({archetype})"
                        : "";
                    return (entry, DescribeShopEntry(entry) + tag, probs);
                }
                return (null, "[AI] Leave Shop", probs);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async shop failed (Seat {seat}): {e.Message}");
        }
        return (null, "[AI] Leave Shop", null);
    }

    public static string DescribeShopEntry(MerchantEntry e)
    {
        string what = e switch
        {
            MerchantCardEntry ce when ce.CreationResult != null => ce.CreationResult.Card.Title,
            MerchantRelicEntry re when re.Model != null => re.Model.Title.GetFormattedText(),
            MerchantPotionEntry pe when pe.Model != null => pe.Model.Title.GetFormattedText(),
            MerchantCardRemovalEntry => "Card Removal",
            _ => e.GetType().Name,
        };
        return $"{what} ({e.Cost}g)";
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeCardSelectOnMainThread(
        RunState run,
        BotSelectionPrompt prompt,
        int seat,
        IReadOnlyList<CardModel> raw,
        IReadOnlyList<CardModel> pickedSoFar,
        out List<CardModel> options,
        out List<List<CardModel>>? members,
        out BotSelectionRules rules)
    {
        options = new List<CardModel>(raw);
        members = null;
        rules = BotSelectionCapture.ComputeRules(prompt, raw.Count);
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeCardSelect(run, prompt, seat, raw, pickedSoFar, out options, out members, out rules);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain card select encode failed (Seat {seat}, {prompt}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeBundleOnMainThread(
        RunState run,
        Player player,
        int seat,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles,
        bool canSkip)
    {
        if (_encoder == null || !EnsureConnected()) return (null, Array.Empty<LegalAction>());
        try
        {
            return _encoder.EncodeBundle(run, player, seat, bundles, canSkip);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain bundle encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public LegalAction? ResolveCardSelectOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? promptKind = null,
        string? archetype = null,
        string? personality = null)
    {
        try
        {
            float[]? biases = ArchetypeTilt.BuildCardSelectBiases(actions, promptKind, archetype);
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            int? row = QueryServer(frame, character, seat, actionBiases: biases, temperatureOverride: seatTemp);
            if (row.HasValue && row.Value >= 0 && row.Value < actions.Count)
            {
                return actions[row.Value];
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async card select failed (Seat {seat}): {e.Message}");
        }
        return null;
    }

    public (byte[]? Frame, IReadOnlyList<LegalAction> Actions) EncodeMapOnMainThread(
        RunState run,
        int seat,
        IReadOnlyList<MapPoint> travelable)
    {
        if (_encoder == null || travelable.Count == 0 || !EnsureConnected())
        {
            return (null, Array.Empty<LegalAction>());
        }
        try
        {
            return _encoder.EncodeMap(run, seat, travelable);
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain map encode failed (Seat {seat}): {e.Message}");
            return (null, Array.Empty<LegalAction>());
        }
    }

    public MapPoint? ResolveMapOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? personality = null)
    {
        MapTopCandidates cands = ResolveMapTopCandidatesOffThread(frame, actions, character, seat, personality);
        return cands.Top1;
    }

    public (MapPoint? Pick, float[]? ActionProbs) ResolveMapWithProbsOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? personality = null)
    {
        try
        {
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            float[]? mapBiases = BotPersonality.BuildMapBiases(actions, personality, _cfg.EffectivePersonalityChaos);
            ServerReply? rep = QueryServerDetailed(frame, character, seat, actionBiases: mapBiases, temperatureOverride: seatTemp, returnLogits: true);
            if (rep.HasValue && rep.Value.ActionRow >= 0 && rep.Value.ActionRow < actions.Count)
            {
                MapPoint? p = actions[rep.Value.ActionRow].Source.Object as MapPoint;
                return (p, rep.Value.ActionProbs);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async map with probs failed (Seat {seat}): {e.Message}");
        }
        return (null, null);
    }

    /// <summary>
    /// Queries SpireNet off-thread and returns both the #1 and #2 map node candidates along with
    /// their logits/probabilities so full-Act route planning can anchor competing personalities to
    /// genuinely strong SpireNet branches when top-2 are close.
    /// </summary>
    public MapTopCandidates ResolveMapTopCandidatesOffThread(
        byte[] frame,
        IReadOnlyList<LegalAction> actions,
        string character,
        int seat,
        string? personality = null)
    {
        try
        {
            float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, personality, _cfg.EffectivePersonalityChaos);
            float[]? mapBiases = BotPersonality.BuildMapBiases(actions, personality, _cfg.EffectivePersonalityChaos);
            ServerReply? repOpt = QueryServerDetailed(frame, character, seat, actionBiases: mapBiases, temperatureOverride: seatTemp);
            if (!repOpt.HasValue) return default;

            ServerReply rep = repOpt.Value;
            int r1 = rep.ActionRow;
            MapPoint? p1 = (r1 >= 0 && r1 < actions.Count && actions[r1].Source.Object is MapPoint mp1) ? mp1 : null;
            if (p1 == null) return default;

            int r2 = rep.Top2Row;
            if (r2 == r1) r2 = rep.Top1Row != r1 ? rep.Top1Row : -1;
            float top1Logit = rep.Top1Logit;
            float top2Logit = rep.Top2Logit;
            float top1Prob = rep.Top1Prob > 0f ? rep.Top1Prob : rep.Prob;
            float top2Prob = rep.Top2Prob;
            bool hasLogits = rep.HasLogits;

            // For TCP/local ONNX sidecars that only return action_row + prob, if top-1 isn't overwhelmingly
            // confident (< 0.72) and >= 2 options exist, query once more with r1 masked to obtain true SpireNet #2.
            if (r2 < 0 && actions.Count >= 2 && top1Prob < 0.72f)
            {
                ServerReply? rep2Opt = QueryServerDetailed(
                    frame,
                    character,
                    seat,
                    bannedRows: new List<int>(1) { r1 },
                    actionBiases: mapBiases,
                    temperatureOverride: 0f);
                if (rep2Opt.HasValue)
                {
                    int altRow = rep2Opt.Value.ActionRow;
                    if (altRow >= 0 && altRow < actions.Count && altRow != r1)
                    {
                        r2 = altRow;
                        top2Prob = MathF.Max(0f, (1f - top1Prob) * Math.Clamp(rep2Opt.Value.Prob, 0.25f, 1f));
                    }
                }
            }

            MapPoint? p2 = (r2 >= 0 && r2 < actions.Count && actions[r2].Source.Object is MapPoint mp2) ? mp2 : null;
            return new MapTopCandidates
            {
                Top1 = p1,
                Top2 = p2,
                Top1Logit = top1Logit,
                Top2Logit = top2Logit,
                Top1Prob = top1Prob,
                Top2Prob = top2Prob,
                HasLogits = hasLogits,
            };
        }
        catch (Exception e)
        {
            Log.Warn($"TcpBrain async map top-2 failed (Seat {seat}): {e.Message}");
        }
        return default;
    }

    public MapPoint? ChooseMapNode(RunState run, Player player, int seat, IReadOnlyList<MapPoint> travelable, MapPoint? humanVote)
    {
        if (humanVote != null && _cfg.FollowHumanMapVote)
        {
            return _fallback.ChooseMapNode(run, player, seat, travelable, humanVote);
        }
        if (_encoder != null && EnsureConnected() && travelable.Count > 0)
        {
            try
            {
                var (frame, actions) = _encoder.EncodeMap(run, seat, travelable);
                if (frame != null && actions.Count > 0)
                {
                    string pers = BotPersonality.Normalize(AiPartyRun.Current?.GetSeatPersonality(seat));
                    float seatTemp = BotPersonality.EffectiveTemperature(_cfg.BotTemperature, pers, _cfg.EffectivePersonalityChaos);
                    float[]? mapBiases = BotPersonality.BuildMapBiases(actions, pers, _cfg.EffectivePersonalityChaos);
                    int? row = QueryServer(frame, player.Character.Id.Entry, seat, actionBiases: mapBiases, temperatureOverride: seatTemp, partySize: run.Players.Count);
                    if (row.HasValue && row.Value >= 0 && row.Value < actions.Count && actions[row.Value].Source.Object is MapPoint mp)
                    {
                        return mp;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn($"TcpBrain map encode failed (Seat {seat}): {e.Message}");
            }
        }
        return _fallback.ChooseMapNode(run, player, seat, travelable, humanVote);
    }
}
