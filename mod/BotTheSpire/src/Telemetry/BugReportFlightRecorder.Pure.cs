using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BotTheSpire.Telemetry;

/// <summary>Canonical structured event names recorded in the SRE flight-recorder ring buffer.</summary>
public static class BugReportEventKinds
{
    public const string RoomEntered = "room_entered";
    public const string ActionExecuted = "action_executed";
    public const string ChoicePrompt = "choice_prompt";
    public const string TutorEval = "tutor_eval";
    public const string AfkToggle = "afk_toggle";
    public const string Exception = "exception";
    public const string DeadlockWarning = "deadlock_warning";
    public const string PerfSpike = "perf_spike";
}

/// <summary>One bounded, structured flight-recorder event stored inside the 256-slot ring buffer.</summary>
public readonly struct BugReportEvent
{
    public long Seq { get; init; }
    public string TimestampUtc { get; init; }
    public long UptimeMs { get; init; }
    public string Kind { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public string Room { get; init; }
    public int Seat { get; init; }
    public string Summary { get; init; }
    public string Detail { get; init; }
}

/// <summary>Captured exception entry retained in a dedicated ring so noisy events never evict stack traces.</summary>
public readonly struct BugReportExceptionEntry
{
    public long Seq { get; init; }
    public string TimestampUtc { get; init; }
    public string Subsystem { get; init; }
    public string ExceptionType { get; init; }
    public string Site { get; init; }
    public string Message { get; init; }
    public string StackTrace { get; init; }
}

/// <summary>Captured deadlock/freeze watchdog alert retained alongside the main flight-recorder ring.</summary>
public readonly struct BugReportDeadlockAlert
{
    public long Seq { get; init; }
    public string TimestampUtc { get; init; }
    public long StalledMs { get; init; }
    public string Reason { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public string Room { get; init; }
    public int Round { get; init; }
    public string Phase { get; init; }
    public string Screen { get; init; }
    public string ProgressSignature { get; init; }
    public string DiagnosticSnapshot { get; init; }
}

/// <summary>
/// Bounded, thread-safe, pure-C# circular buffer for SRE flight-recorder telemetry.
/// Zero Godot/STS2/network/P-Invoke dependencies; pre-allocated fixed arrays prevent unbounded GC growth.
/// </summary>
public sealed class FlightRecorderBuffer
{
    public const int DefaultCapacity = 256;
    public const int DefaultExceptionCapacity = 16;
    public const int DefaultDeadlockCapacity = 8;
    public const int MaxSummaryChars = 280;
    public const int MaxDetailChars = 1200;
    public const int MaxStackChars = 2000;

    private readonly object _gate = new object();
    private readonly BugReportEvent[] _events;
    private readonly BugReportExceptionEntry[] _exceptions;
    private readonly BugReportDeadlockAlert[] _deadlocks;

    private int _evWriteIdx;
    private int _evCount;
    private long _evNextSeq = 1;

    private int _exWriteIdx;
    private int _exCount;
    private long _exNextSeq = 1;

    private int _dlWriteIdx;
    private int _dlCount;
    private long _dlNextSeq = 1;

    public int Capacity => _events.Length;

    public FlightRecorderBuffer(
        int capacity = DefaultCapacity,
        int exceptionCapacity = DefaultExceptionCapacity,
        int deadlockCapacity = DefaultDeadlockCapacity)
    {
        _events = new BugReportEvent[Math.Max(1, capacity)];
        _exceptions = new BugReportExceptionEntry[Math.Max(1, exceptionCapacity)];
        _deadlocks = new BugReportDeadlockAlert[Math.Max(1, deadlockCapacity)];
    }

    public int EventCount
    {
        get { lock (_gate) return _evCount; }
    }

    public int ExceptionCount
    {
        get { lock (_gate) return _exCount; }
    }

    public int DeadlockCount
    {
        get { lock (_gate) return _dlCount; }
    }

    public BugReportEvent Record(
        string kind,
        string summary,
        int act = 0,
        int floor = 0,
        string? room = null,
        int seat = -1,
        string? detail = null,
        DateTime? timestampUtc = null,
        long uptimeMs = 0)
    {
        string ts = FormatUtc(timestampUtc ?? DateTime.UtcNow);
        string cleanKind = Truncate(string.IsNullOrWhiteSpace(kind) ? "event" : kind.Trim(), 48);
        string cleanRoom = Truncate(string.IsNullOrWhiteSpace(room) ? "None" : room.Trim(), 64);
        string cleanSummary = Truncate(summary, MaxSummaryChars);
        string cleanDetail = Truncate(detail, MaxDetailChars);

        lock (_gate)
        {
            BugReportEvent ev = new BugReportEvent
            {
                Seq = _evNextSeq++,
                TimestampUtc = ts,
                UptimeMs = Math.Max(0L, uptimeMs),
                Kind = cleanKind,
                Act = act,
                Floor = floor,
                Room = cleanRoom,
                Seat = seat,
                Summary = cleanSummary,
                Detail = cleanDetail,
            };
            _events[_evWriteIdx] = ev;
            _evWriteIdx = (_evWriteIdx + 1) % _events.Length;
            if (_evCount < _events.Length) _evCount++;
            return ev;
        }
    }

    public BugReportExceptionEntry RecordException(
        string subsystem,
        string exceptionType,
        string message,
        string? site = null,
        string? stackTrace = null,
        int act = 0,
        int floor = 0,
        string? room = null,
        DateTime? timestampUtc = null,
        long uptimeMs = 0)
    {
        DateTime utc = timestampUtc ?? DateTime.UtcNow;
        string ts = FormatUtc(utc);
        string cleanSub = Truncate(string.IsNullOrWhiteSpace(subsystem) ? "unknown" : subsystem.Trim(), 48);
        string cleanType = Truncate(string.IsNullOrWhiteSpace(exceptionType) ? "Exception" : exceptionType.Trim(), 96);
        string cleanSite = Truncate(site, 128);
        string cleanMsg = Truncate(message, MaxSummaryChars);
        string cleanStack = Truncate(stackTrace, MaxStackChars);

        BugReportExceptionEntry entry;
        lock (_gate)
        {
            entry = new BugReportExceptionEntry
            {
                Seq = _exNextSeq++,
                TimestampUtc = ts,
                Subsystem = cleanSub,
                ExceptionType = cleanType,
                Site = cleanSite,
                Message = cleanMsg,
                StackTrace = cleanStack,
            };
            _exceptions[_exWriteIdx] = entry;
            _exWriteIdx = (_exWriteIdx + 1) % _exceptions.Length;
            if (_exCount < _exceptions.Length) _exCount++;
        }

        string summary = string.IsNullOrEmpty(cleanSite)
            ? $"[{cleanSub}] {cleanType}: {cleanMsg}"
            : $"[{cleanSub}] {cleanType} at {cleanSite}: {cleanMsg}";
        Record(
            BugReportEventKinds.Exception,
            summary,
            act: act,
            floor: floor,
            room: room,
            seat: -1,
            detail: cleanStack,
            timestampUtc: utc,
            uptimeMs: uptimeMs);
        return entry;
    }

    public BugReportDeadlockAlert RecordDeadlockAlert(
        BugReportDeadlockAlert alert,
        long uptimeMs = 0)
    {
        string ts = string.IsNullOrEmpty(alert.TimestampUtc) ? FormatUtc(DateTime.UtcNow) : alert.TimestampUtc;
        BugReportDeadlockAlert stored;
        lock (_gate)
        {
            stored = new BugReportDeadlockAlert
            {
                Seq = _dlNextSeq++,
                TimestampUtc = ts,
                StalledMs = Math.Max(0L, alert.StalledMs),
                Reason = Truncate(string.IsNullOrWhiteSpace(alert.Reason) ? "unknown_stall" : alert.Reason, 80),
                Act = alert.Act,
                Floor = alert.Floor,
                Room = Truncate(string.IsNullOrWhiteSpace(alert.Room) ? "None" : alert.Room, 64),
                Round = alert.Round,
                Phase = Truncate(alert.Phase, 64),
                Screen = Truncate(alert.Screen, 64),
                ProgressSignature = Truncate(alert.ProgressSignature, 160),
                DiagnosticSnapshot = Truncate(alert.DiagnosticSnapshot, MaxDetailChars),
            };
            _deadlocks[_dlWriteIdx] = stored;
            _dlWriteIdx = (_dlWriteIdx + 1) % _deadlocks.Length;
            if (_dlCount < _deadlocks.Length) _dlCount++;
        }

        Record(
            BugReportEventKinds.DeadlockWarning,
            $"[SRE/DeadlockWatchdog] {stored.Reason} stalled={stored.StalledMs}ms screen={stored.Screen} phase={stored.Phase}",
            act: stored.Act,
            floor: stored.Floor,
            room: stored.Room,
            seat: -1,
            detail: stored.DiagnosticSnapshot,
            timestampUtc: DateTime.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime dt) ? dt : DateTime.UtcNow,
            uptimeMs: uptimeMs);
        return stored;
    }

    /// <summary>Returns buffered events strictly ordered oldest-to-newest.</summary>
    public BugReportEvent[] GetEventsSnapshot()
    {
        lock (_gate)
        {
            BugReportEvent[] result = new BugReportEvent[_evCount];
            if (_evCount == 0) return result;
            int start = (_evWriteIdx - _evCount + _events.Length) % _events.Length;
            for (int i = 0; i < _evCount; i++)
            {
                result[i] = _events[(start + i) % _events.Length];
            }
            return result;
        }
    }

    /// <summary>Returns retained exceptions strictly ordered oldest-to-newest.</summary>
    public BugReportExceptionEntry[] GetExceptionsSnapshot()
    {
        lock (_gate)
        {
            BugReportExceptionEntry[] result = new BugReportExceptionEntry[_exCount];
            if (_exCount == 0) return result;
            int start = (_exWriteIdx - _exCount + _exceptions.Length) % _exceptions.Length;
            for (int i = 0; i < _exCount; i++)
            {
                result[i] = _exceptions[(start + i) % _exceptions.Length];
            }
            return result;
        }
    }

    /// <summary>Returns retained deadlock alerts strictly ordered oldest-to-newest.</summary>
    public BugReportDeadlockAlert[] GetDeadlocksSnapshot()
    {
        lock (_gate)
        {
            BugReportDeadlockAlert[] result = new BugReportDeadlockAlert[_dlCount];
            if (_dlCount == 0) return result;
            int start = (_dlWriteIdx - _dlCount + _deadlocks.Length) % _deadlocks.Length;
            for (int i = 0; i < _dlCount; i++)
            {
                result[i] = _deadlocks[(start + i) % _deadlocks.Length];
            }
            return result;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_events, 0, _events.Length);
            Array.Clear(_exceptions, 0, _exceptions.Length);
            Array.Clear(_deadlocks, 0, _deadlocks.Length);
            _evWriteIdx = 0;
            _evCount = 0;
            _evNextSeq = 1;
            _exWriteIdx = 0;
            _exCount = 0;
            _exNextSeq = 1;
            _dlWriteIdx = 0;
            _dlCount = 0;
            _dlNextSeq = 1;
        }
    }

    public string BuildJson(Func<string, string>? scrubber = null)
    {
        BugReportEvent[] events = GetEventsSnapshot();
        BugReportExceptionEntry[] exceptions = GetExceptionsSnapshot();
        BugReportDeadlockAlert[] deadlocks = GetDeadlocksSnapshot();

        static string Scrub(string? s, Func<string, string>? fn)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return fn != null ? fn(s) : s;
        }

        using var ms = new System.IO.MemoryStream(8192);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("schema_version", 1);
            w.WriteString("generated_utc", FormatUtc(DateTime.UtcNow));
            w.WriteNumber("ring_capacity", _events.Length);
            w.WriteNumber("event_count", events.Length);
            w.WriteNumber("exception_count", exceptions.Length);
            w.WriteNumber("deadlock_alert_count", deadlocks.Length);

            w.WriteStartArray("deadlock_alerts");
            for (int i = 0; i < deadlocks.Length; i++)
            {
                BugReportDeadlockAlert d = deadlocks[i];
                w.WriteStartObject();
                w.WriteNumber("seq", d.Seq);
                w.WriteString("ts_utc", d.TimestampUtc ?? "");
                w.WriteNumber("stalled_ms", d.StalledMs);
                w.WriteString("reason", d.Reason ?? "");
                w.WriteNumber("act", d.Act);
                w.WriteNumber("floor", d.Floor);
                w.WriteString("room", d.Room ?? "None");
                w.WriteNumber("round", d.Round);
                w.WriteString("phase", d.Phase ?? "");
                w.WriteString("screen", d.Screen ?? "");
                w.WriteString("progress_signature", Scrub(d.ProgressSignature, scrubber));
                w.WriteString("diagnostic_snapshot", Scrub(d.DiagnosticSnapshot, scrubber));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("exceptions");
            for (int i = 0; i < exceptions.Length; i++)
            {
                BugReportExceptionEntry ex = exceptions[i];
                w.WriteStartObject();
                w.WriteNumber("seq", ex.Seq);
                w.WriteString("ts_utc", ex.TimestampUtc ?? "");
                w.WriteString("subsystem", ex.Subsystem ?? "");
                w.WriteString("exception_type", ex.ExceptionType ?? "");
                w.WriteString("site", ex.Site ?? "");
                w.WriteString("message", Scrub(ex.Message, scrubber));
                w.WriteString("stack_trace", Scrub(ex.StackTrace, scrubber));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("events");
            for (int i = 0; i < events.Length; i++)
            {
                BugReportEvent ev = events[i];
                w.WriteStartObject();
                w.WriteNumber("seq", ev.Seq);
                w.WriteString("ts_utc", ev.TimestampUtc ?? "");
                w.WriteNumber("uptime_ms", ev.UptimeMs);
                w.WriteString("kind", ev.Kind ?? "");
                w.WriteNumber("act", ev.Act);
                w.WriteNumber("floor", ev.Floor);
                w.WriteString("room", ev.Room ?? "None");
                w.WriteNumber("seat", ev.Seat);
                w.WriteString("summary", Scrub(ev.Summary, scrubber));
                if (!string.IsNullOrEmpty(ev.Detail))
                {
                    w.WriteString("detail", Scrub(ev.Detail, scrubber));
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static string FormatUtc(DateTime utc)
    {
        DateTime norm = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        return norm.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    internal static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= maxLen) return s;
        return s.Substring(0, maxLen);
    }
}

/// <summary>Snapshot of STS2 state passed into <see cref="BugReportDeadlockWatchdog.Observe"/>.</summary>
public readonly struct DeadlockProbeState
{
    public long NowMs { get; init; }
    public bool InActiveRun { get; init; }
    public bool InCombat { get; init; }
    public bool AllPlayersReadyOrEndTurnPressed { get; init; }
    public bool HasPendingPlayerChoice { get; init; }
    public bool ActionExecutorRunning { get; init; }
    public bool ActionQueueNonEmpty { get; init; }
    public int Act { get; init; }
    public int Floor { get; init; }
    public string Room { get; init; }
    public int Round { get; init; }
    public string Phase { get; init; }
    public string Screen { get; init; }
    public string ProgressSignature { get; init; }
    public string DiagnosticSnapshot { get; init; }
}

/// <summary>
/// Pure-C# deadlock / end-turn freeze watchdog.
/// Alerts ONLY when a suspect waiting condition (all players ready / End Turn pressed, pending
/// <c>PlayerChoice</c>, or stuck <c>ActionQueue</c>/<c>ActionExecutor</c>) persists beyond
/// <see cref="StallThresholdMs"/> (default 15s) with ZERO change in <see cref="DeadlockProbeState.ProgressSignature"/>.
/// Normal player thinking on their turn never triggers an alert.
/// </summary>
public sealed class BugReportDeadlockWatchdog
{
    public const long DefaultStallThresholdMs = 15_000L;
    public const long DefaultRepeatCooldownMs = 30_000L;

    private readonly object _gate = new object();
    private readonly long _stallThresholdMs;
    private readonly long _repeatCooldownMs;

    private bool _trackingSuspect;
    private long _suspectStartMs;
    private long _lastAlertMs;
    private bool _alertedForCurrentStall;
    private string _lastProgressSig = "";
    private string _lastReason = "";
    private long _lastStalledMs;
    private string _lastAlertUtc = "";

    public BugReportDeadlockWatchdog(
        long stallThresholdMs = DefaultStallThresholdMs,
        long repeatCooldownMs = DefaultRepeatCooldownMs)
    {
        _stallThresholdMs = Math.Max(1_000L, stallThresholdMs);
        _repeatCooldownMs = Math.Max(1_000L, repeatCooldownMs);
    }

    public bool IsSuspectStalled
    {
        get { lock (_gate) return _trackingSuspect && _lastStalledMs >= _stallThresholdMs; }
    }

    public long CurrentStalledMs
    {
        get { lock (_gate) return _lastStalledMs; }
    }

    public string LastReason
    {
        get { lock (_gate) return _lastReason; }
    }

    public string LastAlertUtc
    {
        get { lock (_gate) return _lastAlertUtc; }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _trackingSuspect = false;
            _suspectStartMs = 0L;
            _lastAlertMs = 0L;
            _alertedForCurrentStall = false;
            _lastProgressSig = "";
            _lastReason = "";
            _lastStalledMs = 0L;
        }
    }

    /// <summary>
    /// Advances the watchdog state machine. Returns a populated <see cref="BugReportDeadlockAlert"/>
    /// when a freeze threshold is crossed (and repeat cooldown allows), otherwise <c>null</c>.
    /// </summary>
    public BugReportDeadlockAlert? Observe(in DeadlockProbeState state, DateTime? timestampUtc = null)
    {
        string? reason = ClassifySuspectReason(in state);
        lock (_gate)
        {
            if (!state.InActiveRun || reason == null)
            {
                _trackingSuspect = false;
                _suspectStartMs = 0L;
                _alertedForCurrentStall = false;
                _lastProgressSig = "";
                _lastStalledMs = 0L;
                _lastReason = "";
                return null;
            }

            string sig = state.ProgressSignature ?? "";
            if (!_trackingSuspect
                || !string.Equals(_lastProgressSig, sig, StringComparison.Ordinal)
                || !string.Equals(_lastReason, reason, StringComparison.Ordinal)
                || state.NowMs < _suspectStartMs)
            {
                _trackingSuspect = true;
                _suspectStartMs = state.NowMs;
                _lastProgressSig = sig;
                _lastReason = reason;
                _alertedForCurrentStall = false;
                _lastStalledMs = 0L;
                return null;
            }

            long stalledMs = state.NowMs - _suspectStartMs;
            _lastStalledMs = stalledMs;
            if (stalledMs < _stallThresholdMs)
            {
                return null;
            }

            bool cooldownElapsed = !_alertedForCurrentStall
                || state.NowMs < _lastAlertMs
                || (state.NowMs - _lastAlertMs) >= _repeatCooldownMs;
            if (!cooldownElapsed)
            {
                return null;
            }

            _alertedForCurrentStall = true;
            _lastAlertMs = state.NowMs;
            _lastAlertUtc = FlightRecorderBuffer.FormatUtc(timestampUtc ?? DateTime.UtcNow);
            return new BugReportDeadlockAlert
            {
                TimestampUtc = _lastAlertUtc,
                StalledMs = stalledMs,
                Reason = reason,
                Act = state.Act,
                Floor = state.Floor,
                Room = state.Room ?? "None",
                Round = state.Round,
                Phase = state.Phase ?? "",
                Screen = state.Screen ?? "",
                ProgressSignature = sig,
                DiagnosticSnapshot = state.DiagnosticSnapshot ?? "",
            };
        }
    }

    private static string? ClassifySuspectReason(in DeadlockProbeState state)
    {
        if (!state.InActiveRun) return null;
        if (state.HasPendingPlayerChoice) return "pending_player_choice_stalled";
        if (state.InCombat && state.AllPlayersReadyOrEndTurnPressed) return "all_players_ready_stuck";
        if (state.ActionExecutorRunning) return "action_executor_stalled";
        if (state.ActionQueueNonEmpty) return "action_queue_stalled";
        return null;
    }
}

/// <summary>Global in-memory flight recorder singleton shared across Entry, Exporter, and tests.</summary>
public static class BugReportFlightRecorder
{
    public const int RingCapacity = FlightRecorderBuffer.DefaultCapacity;

    public static FlightRecorderBuffer Buffer { get; } = new FlightRecorderBuffer(RingCapacity);
    public static BugReportDeadlockWatchdog Watchdog { get; } = new BugReportDeadlockWatchdog();

    public static BugReportEvent Record(
        string kind,
        string summary,
        int act = 0,
        int floor = 0,
        string? room = null,
        int seat = -1,
        string? detail = null,
        long uptimeMs = 0) =>
        Buffer.Record(kind, summary, act, floor, room, seat, detail, DateTime.UtcNow, uptimeMs);

    public static BugReportExceptionEntry RecordException(
        string subsystem,
        Exception ex,
        int act = 0,
        int floor = 0,
        string? room = null,
        long uptimeMs = 0)
    {
        string site = ex.TargetSite != null
            ? $"{ex.TargetSite.DeclaringType?.Name}.{ex.TargetSite.Name}"
            : "";
        return Buffer.RecordException(
            subsystem,
            ex.GetType().Name,
            ex.Message,
            site: site,
            stackTrace: ex.StackTrace,
            act: act,
            floor: floor,
            room: room,
            timestampUtc: DateTime.UtcNow,
            uptimeMs: uptimeMs);
    }

    public static BugReportEvent RecordPerfSpike(
        double tickMs,
        int act = 0,
        int floor = 0,
        string? room = null,
        string? detail = null,
        long uptimeMs = 0)
    {
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "tick={0:F2}ms",
            double.IsFinite(tickMs) ? tickMs : 0.0);
        return Buffer.Record(
            BugReportEventKinds.PerfSpike,
            summary,
            act: act,
            floor: floor,
            room: room,
            seat: -1,
            detail: detail,
            timestampUtc: DateTime.UtcNow,
            uptimeMs: uptimeMs);
    }

    public static BugReportEvent RecordTutorEval(
        string surface,
        string verdict,
        double evalMs,
        int act = 0,
        int floor = 0,
        string? room = null,
        long uptimeMs = 0)
    {
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "surface={0} verdict={1} eval={2:F1}ms",
            surface ?? "Unknown",
            verdict ?? "ok",
            double.IsFinite(evalMs) ? evalMs : 0.0);
        return Buffer.Record(
            BugReportEventKinds.TutorEval,
            summary,
            act: act,
            floor: floor,
            room: room,
            seat: -1,
            uptimeMs: uptimeMs);
    }

    public static void ResetForTest()
    {
        Buffer.Clear();
        Watchdog.Reset();
    }
}
