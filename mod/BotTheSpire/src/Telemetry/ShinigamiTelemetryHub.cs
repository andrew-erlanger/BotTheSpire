using System;
using System.Globalization;
using BotTheSpire.PureCs.Telemetry;

namespace BotTheSpire.Telemetry;

/// <summary>
/// Thread-safe mailbox between background SpireNet inference threads (producers) and the
/// Godot-main-thread <c>ShinigamiOverlay</c> (consumer). Pure C#, zero Godot.
/// <para><see cref="CaptureEnabled"/> mirrors <c>Config.ShinigamiMode</c>; while it is false, no snapshot
/// is ever produced (the engine skips the tap entirely) and <see cref="Publish"/> is a no-op.</para>
/// <para>Producers: the in-process Pure C# brain (full glass-box), the Local ONNX / TCP brain (instant
/// policy-only read) and the Shinigami shadow <c>.btsm</c> engine that mirrors ONNX decisions with a full tap.
/// Per seat the hub keeps the newest snapshot of any kind AND the newest glass-box snapshot separately, so a
/// policy-only ONNX reply never blanks the oscilloscope / pulse grid / attention web while the shadow catches up,
/// and an AI teammate's turn never overwrites the local player's own card / enemy attention web.</para>
/// <para>In combat the neon strip and reticles read through <see cref="SelectPinnedForSeat"/> /
/// <see cref="SelectPinnedAttention"/>, which pin the local seat's read for the whole combat instead of expiring it
/// after a few seconds (the old 9 s attention TTL blanked the halos while the player was still thinking).</para>
/// </summary>
public static class ShinigamiTelemetryHub
{
    public const int MaxSeats = 4;

    /// <summary>
    /// A glass-box snapshot stays preferred over a newer policy-only one from the same seat while it is at most
    /// this much older (the shadow engine normally lands within tens of ms of the ONNX reply).
    /// </summary>
    public const long GlassBoxGraceMs = 2500;

    private static readonly object Lock = new object();
    private static readonly NeuralTelemetrySnapshot?[] BySeat = new NeuralTelemetrySnapshot?[MaxSeats];
    private static readonly NeuralTelemetrySnapshot?[] GlassBySeat = new NeuralTelemetrySnapshot?[MaxSeats];
    private static readonly NeuralTelemetrySnapshot?[] AttentionBySeat = new NeuralTelemetrySnapshot?[MaxSeats];
    private static NeuralTelemetrySnapshot? _latest;
    private static NeuralTelemetrySnapshot? _latestGlass;
    private static volatile bool _captureEnabled;
    private static long _published;
    private static bool _loggedFirst;
    private static bool _loggedFirstGlass;

    /// <summary>Optional sink for one-shot diagnostics (set to <c>Log.Info</c> by the mod; null in unit tests).</summary>
    public static Action<string>? DiagnosticLog { get; set; }

    /// <summary>Opt-in capture flag read by every producer before doing any telemetry work.</summary>
    public static bool CaptureEnabled
    {
        get => _captureEnabled;
        set
        {
            if (_captureEnabled == value) return;
            _captureEnabled = value;
            if (!value) Clear();
        }
    }

    public static long PublishedCount => System.Threading.Interlocked.Read(ref _published);

    public static void Publish(NeuralTelemetrySnapshot? snapshot)
    {
        if (snapshot == null || !_captureEnabled) return;
        string? diag = null;
        lock (Lock)
        {
            _latest = snapshot;
            bool glass = snapshot.IsGlassBox;
            if (glass) _latestGlass = snapshot;
            if ((uint)snapshot.Seat < MaxSeats)
            {
                BySeat[snapshot.Seat] = snapshot;
                if (glass) GlassBySeat[snapshot.Seat] = snapshot;
                if (snapshot.TopEntities.Length > 0) AttentionBySeat[snapshot.Seat] = snapshot;
            }
            if (!_loggedFirst)
            {
                _loggedFirst = true;
                diag = FormatFirstFrameLine(snapshot, glassBox: false);
            }
            if (glass && !_loggedFirstGlass)
            {
                _loggedFirstGlass = true;
                string g = FormatFirstFrameLine(snapshot, glassBox: true);
                diag = diag == null ? g : diag + "\n" + g;
            }
        }
        System.Threading.Interlocked.Increment(ref _published);
        if (diag != null)
        {
            Action<string>? sink = DiagnosticLog;
            if (sink != null)
            {
                foreach (string line in diag.Split('\n'))
                {
                    try { sink(line); } catch { }
                }
            }
        }
    }

    public static NeuralTelemetrySnapshot? Latest
    {
        get { lock (Lock) { return _latest; } }
    }

    public static NeuralTelemetrySnapshot? LatestGlassBox
    {
        get { lock (Lock) { return _latestGlass; } }
    }

    public static NeuralTelemetrySnapshot? LatestForSeat(int seat)
    {
        if ((uint)seat >= MaxSeats) return null;
        lock (Lock) { return BySeat[seat]; }
    }

    public static NeuralTelemetrySnapshot? LatestGlassBoxForSeat(int seat)
    {
        if ((uint)seat >= MaxSeats) return null;
        lock (Lock) { return GlassBySeat[seat]; }
    }

    /// <summary>
    /// Picks the snapshot the HUD should show, in priority order:
    /// <list type="number">
    /// <item>the <paramref name="preferredSeat"/>'s own fresh glass-box read (unless a policy-only read from that seat is
    /// more than <see cref="GlassBoxGraceMs"/> newer),</item>
    /// <item>the <paramref name="preferredSeat"/>'s own fresh read of any kind,</item>
    /// <item>the newest fresh glass-box read from any seat (same grace rule against the newest read),</item>
    /// <item>the newest read of any kind.</item>
    /// </list>
    /// "Fresh" = younger than <paramref name="preferWindowMs"/>.
    /// </summary>
    public static NeuralTelemetrySnapshot? SelectForDisplay(int preferredSeat, long nowMs, long preferWindowMs)
    {
        lock (Lock)
        {
            if ((uint)preferredSeat < MaxSeats)
            {
                NeuralTelemetrySnapshot? pick = PreferGlass(GlassBySeat[preferredSeat], BySeat[preferredSeat], nowMs, preferWindowMs);
                if (pick != null) return pick;
            }
            return PreferGlass(_latestGlass, _latest, nowMs, preferWindowMs) ?? _latest;
        }
    }

    /// <summary>
    /// Snapshot that drives the on-screen attention web (threads + halos): the <paramref name="localSeat"/>'s newest
    /// read that attended to screen entities if younger than <paramref name="staleMs"/> (so AI teammates taking their
    /// turns never wipe the player's card / enemy web), else <paramref name="displayed"/> when it is fresh and has entities.
    /// </summary>
    public static NeuralTelemetrySnapshot? SelectForAttention(int localSeat, NeuralTelemetrySnapshot? displayed, long nowMs, long staleMs)
    {
        lock (Lock)
        {
            NeuralTelemetrySnapshot? own = (uint)localSeat < MaxSeats ? AttentionBySeat[localSeat] : null;
            if (own != null && nowMs - own.CapturedAtMs <= staleMs) return own;
        }
        if (displayed != null && displayed.TopEntities.Length > 0 && nowMs - displayed.CapturedAtMs <= staleMs) return displayed;
        return null;
    }

    /// <summary>
    /// Combat-pinned read for the neon strip: the <paramref name="seat"/>'s newest glass-box snapshot captured at or after
    /// <paramref name="sinceMs"/> (the moment the current combat was first observed), else its newest read of any kind
    /// since then, else null. There is deliberately NO wall-clock expiry: once a local combat read exists it stays on
    /// screen for the whole combat while the player thinks; only a newer read for the same seat replaces it, and the
    /// overlay drops the pin when the combat (or run) ends.
    /// </summary>
    public static NeuralTelemetrySnapshot? SelectPinnedForSeat(int seat, long sinceMs)
    {
        if ((uint)seat >= MaxSeats) return null;
        lock (Lock)
        {
            NeuralTelemetrySnapshot? glass = GlassBySeat[seat];
            if (glass != null && glass.CapturedAtMs >= sinceMs) return glass;
            NeuralTelemetrySnapshot? any = BySeat[seat];
            return any != null && any.CapturedAtMs >= sinceMs ? any : null;
        }
    }

    /// <summary>
    /// Combat-pinned entity-attention read for the on-screen reticles: the <paramref name="seat"/>'s newest snapshot that
    /// attended to screen entities, captured at or after <paramref name="sinceMs"/>. No wall-clock expiry (see
    /// <see cref="SelectPinnedForSeat"/>); AI teammates' turns and policy-only replies never replace it.
    /// </summary>
    public static NeuralTelemetrySnapshot? SelectPinnedAttention(int seat, long sinceMs)
    {
        if ((uint)seat >= MaxSeats) return null;
        lock (Lock)
        {
            NeuralTelemetrySnapshot? s = AttentionBySeat[seat];
            return s != null && s.CapturedAtMs >= sinceMs ? s : null;
        }
    }

    /// <summary>Capture time of the <paramref name="seat"/>'s newest read of any kind, or <see cref="long.MinValue"/> if none.</summary>
    public static long LatestCapturedAtForSeat(int seat)
    {
        if ((uint)seat >= MaxSeats) return long.MinValue;
        lock (Lock) { return BySeat[seat]?.CapturedAtMs ?? long.MinValue; }
    }

    private static NeuralTelemetrySnapshot? PreferGlass(NeuralTelemetrySnapshot? glass, NeuralTelemetrySnapshot? any, long nowMs, long windowMs)
    {
        bool glassFresh = glass != null && nowMs - glass.CapturedAtMs <= windowMs;
        if (glassFresh && (any == null || any.CapturedAtMs - glass!.CapturedAtMs <= GlassBoxGraceMs)) return glass;
        if (any != null && nowMs - any.CapturedAtMs <= windowMs) return any;
        return null;
    }

    /// <summary>The one-shot <c>BotTheSpire.log</c> line proving live data flow. Pure; never throws.</summary>
    public static string FormatFirstFrameLine(NeuralTelemetrySnapshot s, bool glassBox)
    {
        var inv = CultureInfo.InvariantCulture;
        string pwin = float.IsFinite(s.Pwin) ? s.Pwin.ToString("0.000", inv) : "n/a";
        return (glassBox ? "[Shinigami] first glass-box telemetry frame captured: " : "[Shinigami] first telemetry frame captured: ")
            + $"model={(string.IsNullOrEmpty(s.Model) ? "?" : s.Model)} source={s.Source} seat={s.Seat.ToString(inv)} "
            + $"layers={s.NumLayers.ToString(inv)} heads={s.NumHeads.ToString(inv)} tokens={s.ValidTokens.ToString(inv)}/{s.NumTokens.ToString(inv)} "
            + $"bins={s.ValueProbs.Length.ToString(inv)} entities={s.TopEntities.Length.ToString(inv)} "
            + $"pwin={pwin} H={s.PolicyEntropyBits.ToString("0.00", inv)}b legal={s.LegalActions.ToString(inv)}";
    }

    public static void Clear()
    {
        lock (Lock)
        {
            _latest = null;
            _latestGlass = null;
            Array.Clear(BySeat);
            Array.Clear(GlassBySeat);
            Array.Clear(AttentionBySeat);
            _loggedFirst = false;
            _loggedFirstGlass = false;
        }
    }
}
