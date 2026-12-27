using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;

namespace BotTheSpire.FilmRoom;

/// <summary>
/// Categorizes a captured Film Room highlight moment (Solo or Co-op).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FilmRoomMomentKind
{
    SoloFumble,
    CoopHumanFumble,
    BotCrime,
    ClutchPlay,
    MapDefacement,
    ManualClip,
}

/// <summary>
/// A single calibrated win-probability sample along the full-run Film Room sparkline.
/// </summary>
public sealed class FilmRoomPwinPoint
{
    [JsonPropertyName("act")] public int Act { get; set; }
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("pwin_pct")] public float PwinPct { get; set; }
    [JsonPropertyName("pwin_before_pct")] public float PwinBeforePct { get; set; }
    [JsonPropertyName("room_kind")] public string RoomKind { get; set; } = "";
    [JsonPropertyName("delta_pp")] public float DeltaPp { get; set; }
    [JsonPropertyName("seat_index")] public int SeatIndex { get; set; }
    [JsonPropertyName("is_notable")] public bool IsNotable { get; set; }
    [JsonPropertyName("actor_name")] public string ActorName { get; set; } = "";
    [JsonPropertyName("played_label")] public string PlayedLabel { get; set; } = "";
    [JsonPropertyName("gm_pick_label")] public string GmPickLabel { get; set; } = "";
    [JsonPropertyName("why_text")] public string WhyText { get; set; } = "";
}

/// <summary>
/// Per-seat Win Probability Added (<c>Σ Δpwin</c>) and throw telemetry across a run.
/// </summary>
public sealed class SeatWpaEntry
{
    [JsonPropertyName("seat_index")] public int SeatIndex { get; set; }
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("character")] public string Character { get; set; } = "";
    [JsonPropertyName("is_human")] public bool IsHuman { get; set; }

    /// <summary>Signed cumulative win-probability delta in percentage points (<c>Σ Δpwin_pp</c>).</summary>
    [JsonPropertyName("cumulative_wpa_pp")] public float CumulativeWpaPp { get; set; }

    /// <summary>
    /// Non-negative cumulative magnitude (in percentage points, <c>&gt;= 0</c>) of negative
    /// win-probability swings (<c>Σ max(0, -Δpwin_pp)</c>) attributable to this seat.
    /// </summary>
    [JsonPropertyName("cumulative_throw_pp")] public float CumulativeThrowPp { get; set; }

    [JsonPropertyName("major_fumbles")] public int MajorFumbles { get; set; }
    [JsonPropertyName("clutch_plays")] public int ClutchPlays { get; set; }
    [JsonPropertyName("soul_summary")] public string SoulSummary { get; set; } = "";

    public SeatWpaEntry Clone() => new SeatWpaEntry
    {
        SeatIndex = SeatIndex,
        DisplayName = DisplayName,
        Character = Character,
        IsHuman = IsHuman,
        CumulativeWpaPp = CumulativeWpaPp,
        CumulativeThrowPp = CumulativeThrowPp,
        MajorFumbles = MajorFumbles,
        ClutchPlays = ClutchPlays,
        SoulSummary = SoulSummary,
    };
}

/// <summary>
/// Single chat or speech-bubble line captured as receipt context alongside a Film Room moment.
/// </summary>
public sealed class FilmRoomChatLine
{
    [JsonPropertyName("speaker")] public string Speaker { get; set; } = "";
    [JsonPropertyName("is_human")] public bool IsHuman { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    public FilmRoomChatLine Clone() => new FilmRoomChatLine
    {
        Speaker = Speaker,
        IsHuman = IsHuman,
        Text = Text,
    };
}

/// <summary>
/// A top highlight moment (fumble, bot crime, clutch play, map defacement, or F9 manual clip)
/// stored in RAM-only top-5 ring buffer during a run.
/// </summary>
public sealed class FilmRoomMoment
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("kind")] public FilmRoomMomentKind Kind { get; set; }
    [JsonPropertyName("act")] public int Act { get; set; }
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("room_name")] public string RoomName { get; set; } = "";
    [JsonPropertyName("character")] public string Character { get; set; } = "";
    [JsonPropertyName("seat_index")] public int SeatIndex { get; set; }
    [JsonPropertyName("actor_name")] public string ActorName { get; set; } = "";
    [JsonPropertyName("is_bot")] public bool IsBot { get; set; }
    [JsonPropertyName("pwin_before_pct")] public float PwinBeforePct { get; set; }
    [JsonPropertyName("pwin_after_pct")] public float PwinAfterPct { get; set; }
    [JsonPropertyName("delta_pp")] public float DeltaPp { get; set; }
    [JsonPropertyName("score_priority")] public float ScorePriority { get; set; }
    [JsonPropertyName("played_label")] public string PlayedLabel { get; set; } = "";
    [JsonPropertyName("gm_pick_label")] public string GmPickLabel { get; set; } = "";
    [JsonPropertyName("gm_prob_pct")] public float GmProbPct { get; set; }
    [JsonPropertyName("why_text")] public string WhyText { get; set; } = "";
    [JsonPropertyName("flavor_line")] public string FlavorLine { get; set; } = "";
    [JsonPropertyName("bot_soul_tag")] public string BotSoulTag { get; set; } = "";
    [JsonPropertyName("recent_chat")] public List<FilmRoomChatLine> RecentChat { get; set; } = new List<FilmRoomChatLine>();

    /// <summary>
    /// Optional lightweight downscaled PNG bytes (<c>&lt;= 800x450</c>) kept strictly in RAM
    /// inside the top-5 ring buffer (never written to disk mid-run).
    /// </summary>
    [JsonIgnore]
    public byte[]? ScreenshotPngBytes { get; set; }

    /// <summary>Monotonic capture sequence assigned by <see cref="FilmRoomRingBuffer"/>.</summary>
    [JsonIgnore]
    public long SequenceId { get; set; }

    public FilmRoomMoment Clone()
    {
        List<FilmRoomChatLine> chatCopy = new List<FilmRoomChatLine>(RecentChat.Count);
        for (int i = 0; i < RecentChat.Count; i++)
        {
            chatCopy.Add(RecentChat[i].Clone());
        }

        return new FilmRoomMoment
        {
            Id = Id,
            Kind = Kind,
            Act = Act,
            Floor = Floor,
            RoomName = RoomName,
            Character = Character,
            SeatIndex = SeatIndex,
            ActorName = ActorName,
            IsBot = IsBot,
            PwinBeforePct = PwinBeforePct,
            PwinAfterPct = PwinAfterPct,
            DeltaPp = DeltaPp,
            ScorePriority = ScorePriority,
            PlayedLabel = PlayedLabel,
            GmPickLabel = GmPickLabel,
            GmProbPct = GmProbPct,
            WhyText = WhyText,
            FlavorLine = FlavorLine,
            BotSoulTag = BotSoulTag,
            RecentChat = chatCopy,
            ScreenshotPngBytes = ScreenshotPngBytes,
            SequenceId = SequenceId,
        };
    }
}

/// <summary>
/// Complete end-of-run Film Room telemetry &amp; highlight payload powering Fumble Cards &amp; Bot Receipts.
/// </summary>
public sealed class FilmRoomRunSummary
{
    [JsonPropertyName("is_solo")] public bool IsSolo { get; set; }
    [JsonPropertyName("is_victory")] public bool IsVictory { get; set; }
    [JsonPropertyName("ascension")] public int Ascension { get; set; }
    [JsonPropertyName("final_act")] public int FinalAct { get; set; }
    [JsonPropertyName("final_floor")] public int FinalFloor { get; set; }
    [JsonPropertyName("seed_string")] public string SeedString { get; set; } = "";
    [JsonPropertyName("local_character")] public string LocalCharacter { get; set; } = "";
    [JsonPropertyName("local_player_name")] public string LocalPlayerName { get; set; } = "";
    [JsonPropertyName("gm_agreement_pct")] public float GmAgreementPct { get; set; }
    [JsonPropertyName("total_evaluated_decisions")] public int TotalEvaluatedDecisions { get; set; }
    [JsonPropertyName("major_fumble_count")] public int MajorFumbleCount { get; set; }

    /// <summary>
    /// Non-negative total percentage points thrown across all AI bot seats (<c>0</c> on 1P Solo runs).
    /// </summary>
    [JsonPropertyName("cumulative_bot_throw_pp")] public float CumulativeBotThrowPp { get; set; }

    [JsonPropertyName("sparkline")] public List<FilmRoomPwinPoint> Sparkline { get; set; } = new List<FilmRoomPwinPoint>();
    [JsonPropertyName("seat_wpa")] public List<SeatWpaEntry> SeatWpa { get; set; } = new List<SeatWpaEntry>();
    [JsonPropertyName("top_moments")] public List<FilmRoomMoment> TopMoments { get; set; } = new List<FilmRoomMoment>();
    [JsonPropertyName("biggest_human_fumble")] public FilmRoomMoment? BiggestHumanFumble { get; set; }
    [JsonPropertyName("biggest_bot_crime")] public FilmRoomMoment? BiggestBotCrime { get; set; }
    [JsonPropertyName("biggest_clutch")] public FilmRoomMoment? BiggestClutch { get; set; }
}

/// <summary>
/// RAM-only Top-N (default 5) priority ring buffer for <see cref="FilmRoomMoment"/> entries.
/// Deduplicates non-manual moments on <c>(Floor, SeatIndex, Kind)</c>, never deduplicates
/// <see cref="FilmRoomMomentKind.ManualClip"/> (so multiple <c>F9</c> presses on the same floor
/// all survive up to capacity, evicting the oldest manual clip only when full), and evicts lowest
/// <see cref="FilmRoomMoment.ScorePriority"/> while ALWAYS preserving:
///   1. The most recent <see cref="FilmRoomMomentKind.ManualClip"/>
///   2. The biggest <see cref="FilmRoomMomentKind.SoloFumble"/> (or <see cref="FilmRoomMomentKind.CoopHumanFumble"/>)
///   3. The biggest <see cref="FilmRoomMomentKind.BotCrime"/>
/// </summary>
public sealed class FilmRoomRingBuffer
{
    public const int DefaultCapacity = 5;

    private readonly int _capacity;
    private readonly List<FilmRoomMoment> _items;
    private long _nextSeq;

    public FilmRoomRingBuffer(int capacity = DefaultCapacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be positive.");
        _capacity = capacity;
        _items = new List<FilmRoomMoment>(capacity + 1);
    }

    public int Capacity => _capacity;
    public int Count => _items.Count;

    public int ManualClipCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Kind == FilmRoomMomentKind.ManualClip) count++;
            }
            return count;
        }
    }

    public void Clear()
    {
        _items.Clear();
        _nextSeq = 0;
    }

    /// <summary>
    /// Inserts or updates a moment, enforcing deduplication (except for <see cref="FilmRoomMomentKind.ManualClip"/>,
    /// which is never deduplicated) and capacity eviction with protected slots.
    /// Returns <c>true</c> if the moment is present in the buffer after the operation.
    /// </summary>
    public bool TryAdd(FilmRoomMoment moment)
    {
        if (moment == null) return false;

        moment.SequenceId = ++_nextSeq;
        if (string.IsNullOrWhiteSpace(moment.Id))
        {
            moment.Id = $"fr_{moment.Kind.ToString().ToLowerInvariant()}_f{moment.Floor}_s{moment.SeatIndex}_{moment.SequenceId}";
        }
        else if (moment.Kind == FilmRoomMomentKind.ManualClip)
        {
            // Ensure each manual clip keeps a unique Id even if a caller reuses an explicit Id
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Id, moment.Id, StringComparison.Ordinal))
                {
                    moment.Id = $"{moment.Id}_{moment.SequenceId}";
                    break;
                }
            }
        }

        // Deduplicate non-manual moments on (Floor, SeatIndex, Kind).
        // ManualClip (F9) is NEVER deduplicated against earlier ManualClips so repeated F9 presses
        // on the same floor keep every clip (up to capacity, evicting oldest only when > capacity).
        if (moment.Kind != FilmRoomMomentKind.ManualClip)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                FilmRoomMoment existing = _items[i];
                if (existing.Floor == moment.Floor
                    && existing.SeatIndex == moment.SeatIndex
                    && existing.Kind == moment.Kind)
                {
                    // CompareStrength never returns 0 here: `moment` was just stamped with
                    // SequenceId = ++_nextSeq, so it is strictly newer than every stored moment and
                    // wins any (ScorePriority, |DeltaPp|) tie — inheriting the existing screenshot below.
                    if (CompareStrength(moment, existing) > 0)
                    {
                        if (moment.ScreenshotPngBytes == null && existing.ScreenshotPngBytes != null)
                        {
                            moment.ScreenshotPngBytes = existing.ScreenshotPngBytes;
                        }
                        _items[i] = moment;
                        return true;
                    }

                    return false;
                }
            }
        }

        _items.Add(moment);
        if (_items.Count <= _capacity)
        {
            return true;
        }

        EvictOne();
        return _items.Contains(moment);
    }

    public List<FilmRoomMoment> GetOrderedMoments()
    {
        List<FilmRoomMoment> copy = new List<FilmRoomMoment>(_items.Count);
        for (int i = 0; i < _items.Count; i++)
        {
            copy.Add(_items[i].Clone());
        }
        copy.Sort(CompareDisplayOrder);
        return copy;
    }

    public FilmRoomMoment? GetBiggestHumanFumble()
    {
        FilmRoomMoment? best = null;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment m = _items[i];
            if (m.IsBot) continue;
            if (m.Kind != FilmRoomMomentKind.SoloFumble && m.Kind != FilmRoomMomentKind.CoopHumanFumble) continue;
            if (best == null || CompareSeverityDesc(m, best) < 0)
            {
                best = m;
            }
        }
        return best?.Clone();
    }

    public FilmRoomMoment? GetBiggestBotCrime()
    {
        FilmRoomMoment? best = null;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment m = _items[i];
            if (m.Kind != FilmRoomMomentKind.BotCrime) continue;
            if (best == null || CompareSeverityDesc(m, best) < 0)
            {
                best = m;
            }
        }
        return best?.Clone();
    }

    public FilmRoomMoment? GetBiggestClutch()
    {
        FilmRoomMoment? best = null;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment m = _items[i];
            if (m.Kind != FilmRoomMomentKind.ClutchPlay) continue;
            if (best == null || CompareClutchDesc(m, best) < 0)
            {
                best = m;
            }
        }
        return best?.Clone();
    }

    private void EvictOne()
    {
        HashSet<FilmRoomMoment> protectedSet = CollectProtectedMoments();

        int victimIdx = -1;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment cand = _items[i];
            if (protectedSet.Contains(cand)) continue;
            if (victimIdx < 0 || CompareEvictionPreference(cand, _items[victimIdx]) < 0)
            {
                victimIdx = i;
            }
        }

        // Defensive fallback if capacity < protected count (e.g., capacity == 1)
        if (victimIdx < 0)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (victimIdx < 0 || CompareEvictionPreference(_items[i], _items[victimIdx]) < 0)
                {
                    victimIdx = i;
                }
            }
        }

        if (victimIdx >= 0)
        {
            _items.RemoveAt(victimIdx);
        }
    }

    private HashSet<FilmRoomMoment> CollectProtectedMoments()
    {
        HashSet<FilmRoomMoment> protectedSet = new HashSet<FilmRoomMoment>();

        // 1. Always preserve the MOST RECENT ManualClip
        FilmRoomMoment? latestManual = null;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment m = _items[i];
            if (m.Kind == FilmRoomMomentKind.ManualClip)
            {
                if (latestManual == null || m.SequenceId > latestManual.SequenceId)
                {
                    latestManual = m;
                }
            }
        }
        if (latestManual != null && protectedSet.Count < _capacity)
        {
            protectedSet.Add(latestManual);
        }

        // 2. Always preserve the BIGGEST SoloFumble (or CoopHumanFumble if no SoloFumble exists)
        FilmRoomMoment? biggestSolo = FindStrongestOfKind(FilmRoomMomentKind.SoloFumble);
        FilmRoomMoment? biggestHuman = biggestSolo ?? FindStrongestOfKind(FilmRoomMomentKind.CoopHumanFumble);
        if (biggestHuman != null && protectedSet.Count < _capacity)
        {
            protectedSet.Add(biggestHuman);
        }

        // 3. Always preserve the BIGGEST BotCrime
        FilmRoomMoment? biggestBot = FindStrongestOfKind(FilmRoomMomentKind.BotCrime);
        if (biggestBot != null && protectedSet.Count < _capacity)
        {
            protectedSet.Add(biggestBot);
        }

        return protectedSet;
    }

    private FilmRoomMoment? FindStrongestOfKind(FilmRoomMomentKind kind)
    {
        FilmRoomMoment? best = null;
        for (int i = 0; i < _items.Count; i++)
        {
            FilmRoomMoment m = _items[i];
            if (m.Kind != kind) continue;
            if (best == null || CompareStrength(m, best) > 0)
            {
                best = m;
            }
        }
        return best;
    }

    /// <summary>Positive if <paramref name="a"/> is stronger than <paramref name="b"/>.</summary>
    private static int CompareStrength(FilmRoomMoment a, FilmRoomMoment b)
    {
        int p = a.ScorePriority.CompareTo(b.ScorePriority);
        if (p != 0) return p;
        int d = MathF.Abs(a.DeltaPp).CompareTo(MathF.Abs(b.DeltaPp));
        if (d != 0) return d;
        return a.SequenceId.CompareTo(b.SequenceId);
    }

    /// <summary>Negative if <paramref name="a"/> should be evicted BEFORE <paramref name="b"/>.</summary>
    private static int CompareEvictionPreference(FilmRoomMoment a, FilmRoomMoment b)
    {
        int p = a.ScorePriority.CompareTo(b.ScorePriority);
        if (p != 0) return p;
        int d = MathF.Abs(a.DeltaPp).CompareTo(MathF.Abs(b.DeltaPp));
        if (d != 0) return d;
        return a.SequenceId.CompareTo(b.SequenceId);
    }

    /// <summary>Descending display order: highest ScorePriority first.</summary>
    private static int CompareDisplayOrder(FilmRoomMoment a, FilmRoomMoment b)
    {
        int p = b.ScorePriority.CompareTo(a.ScorePriority);
        if (p != 0) return p;
        int d = MathF.Abs(b.DeltaPp).CompareTo(MathF.Abs(a.DeltaPp));
        if (d != 0) return d;
        return b.SequenceId.CompareTo(a.SequenceId);
    }

    /// <summary>Descending severity order for fumbles / bot crimes (most negative delta / highest priority first).</summary>
    private static int CompareSeverityDesc(FilmRoomMoment a, FilmRoomMoment b)
    {
        float dropA = MathF.Max(0f, -a.DeltaPp);
        float dropB = MathF.Max(0f, -b.DeltaPp);
        int d = dropB.CompareTo(dropA);
        if (d != 0) return d;
        int p = b.ScorePriority.CompareTo(a.ScorePriority);
        if (p != 0) return p;
        return b.SequenceId.CompareTo(a.SequenceId);
    }

    /// <summary>Descending clutch order (largest positive delta / highest priority first).</summary>
    private static int CompareClutchDesc(FilmRoomMoment a, FilmRoomMoment b)
    {
        int d = b.DeltaPp.CompareTo(a.DeltaPp);
        if (d != 0) return d;
        int p = b.ScorePriority.CompareTo(a.ScorePriority);
        if (p != 0) return p;
        return b.SequenceId.CompareTo(a.SequenceId);
    }
}

/// <summary>
/// Pure-C# zero-Godot run telemetry accumulator backing <see cref="FilmRoomTracker"/>.
/// Tracks full-run <c>pwin%</c> sparkline, per-seat WPA (<c>Σ Δpwin</c>), GM agreement %,
/// recent chat/speech-bubble context, and the Top-5 highlight <see cref="FilmRoomRingBuffer"/>.
/// </summary>
public sealed class FilmRoomAccumulator
{
    public const float HumanFumbleThresholdPp = -15f;
    public const float ClutchThresholdPp = 15f;
    public const float BotCrimeThresholdPp = -12f;
    public const int MaxSparklinePoints = 240;
    public const int RecentChatCapacity = 8;
    public const int MomentChatSnapshotLines = 4;

    private readonly object _lock = new object();
    private readonly List<FilmRoomPwinPoint> _sparkline = new List<FilmRoomPwinPoint>(64);
    private readonly Dictionary<int, SeatWpaEntry> _seats = new Dictionary<int, SeatWpaEntry>(4);
    private readonly List<FilmRoomChatLine> _recentChat = new List<FilmRoomChatLine>(RecentChatCapacity);
    private readonly FilmRoomRingBuffer _moments = new FilmRoomRingBuffer(FilmRoomRingBuffer.DefaultCapacity);

    private bool _isSolo = true;
    private int _ascension;
    private int _finalAct = 1;
    private int _finalFloor = 1;
    private string _seedString = "";
    private string _localCharacter = "";
    private string _localPlayerName = "You";
    private int _totalEvaluatedDecisions;
    private int _gmAgreedDecisions;
    private int _majorFumbleCount;
    private float _lastKnownPwinPct = 50f;
    private bool _hasPwinSample;

    public bool IsSolo
    {
        get { lock (_lock) return _isSolo; }
    }

    public float LastKnownPwinPct
    {
        get { lock (_lock) return _lastKnownPwinPct; }
    }

    public bool HasPwinSample
    {
        get { lock (_lock) return _hasPwinSample; }
    }

    public void ResetForNewRun(
        bool isSolo,
        int ascension,
        string seedString,
        string localCharacter,
        string localPlayerName,
        int initialAct = 1,
        int initialFloor = 1)
    {
        lock (_lock)
        {
            _sparkline.Clear();
            _seats.Clear();
            _recentChat.Clear();
            _moments.Clear();

            _isSolo = isSolo;
            _ascension = Math.Max(0, ascension);
            _finalAct = Math.Max(1, initialAct);
            _finalFloor = Math.Max(1, initialFloor);
            _seedString = (seedString ?? "").Trim();
            _localCharacter = (localCharacter ?? "").Trim();
            _localPlayerName = string.IsNullOrWhiteSpace(localPlayerName) ? "You" : localPlayerName.Trim();
            _totalEvaluatedDecisions = 0;
            _gmAgreedDecisions = 0;
            _majorFumbleCount = 0;
            _lastKnownPwinPct = 50f;
            _hasPwinSample = false;

            // Always register local Seat 0 so SeatWpa is populated cleanly from Floor 1
            _seats[0] = new SeatWpaEntry
            {
                SeatIndex = 0,
                DisplayName = _localPlayerName,
                Character = _localCharacter,
                IsHuman = true,
                SoulSummary = "Human",
            };
        }
    }

    public void UpdateRunMode(bool isSolo)
    {
        lock (_lock)
        {
            _isSolo = isSolo;
            if (isSolo)
            {
                // Enforce solo invariant: remove any non-human seat entries
                List<int> toRemove = new List<int>();
                foreach (var kv in _seats)
                {
                    if (!kv.Value.IsHuman) toRemove.Add(kv.Key);
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    _seats.Remove(toRemove[i]);
                }
            }
        }
    }

    public void RegisterSeat(
        int seatIndex,
        string displayName,
        string character,
        bool isHuman,
        string soulSummary = "")
    {
        if (seatIndex < 0) return;
        lock (_lock)
        {
            if (_isSolo && !isHuman) return;

            if (_seats.TryGetValue(seatIndex, out SeatWpaEntry? existing))
            {
                if (!string.IsNullOrWhiteSpace(displayName)) existing.DisplayName = displayName.Trim();
                if (!string.IsNullOrWhiteSpace(character)) existing.Character = character.Trim();
                existing.IsHuman = isHuman;
                if (!string.IsNullOrWhiteSpace(soulSummary)) existing.SoulSummary = soulSummary.Trim();
            }
            else
            {
                _seats[seatIndex] = new SeatWpaEntry
                {
                    SeatIndex = seatIndex,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? $"Seat {seatIndex}" : displayName.Trim(),
                    Character = (character ?? "").Trim(),
                    IsHuman = isHuman,
                    SoulSummary = string.IsNullOrWhiteSpace(soulSummary) ? (isHuman ? "Human" : "Bot") : soulSummary.Trim(),
                };
            }
        }
    }

    public void RecordPwinSample(
        int act,
        int floor,
        float pwinPct,
        string roomKind,
        float deltaPp,
        int seatIndex,
        bool isNotable = false)
    {
        if (!float.IsFinite(pwinPct)) return;
        float clampedPwin = Math.Clamp(pwinPct, 0f, 100f);
        float safeDelta = float.IsFinite(deltaPp) ? deltaPp : 0f;
        int safeAct = Math.Max(1, act);
        int safeFloor = Math.Max(1, floor);
        string safeRoom = (roomKind ?? "").Trim();

        lock (_lock)
        {
            if (safeAct > _finalAct) _finalAct = safeAct;
            if (safeFloor > _finalFloor) _finalFloor = safeFloor;
            _lastKnownPwinPct = clampedPwin;
            _hasPwinSample = true;

            bool effectiveNotable = isNotable
                || safeDelta <= BotCrimeThresholdPp
                || safeDelta >= ClutchThresholdPp;

            if (_sparkline.Count > 0 && !effectiveNotable)
            {
                FilmRoomPwinPoint last = _sparkline[_sparkline.Count - 1];
                if (last.Act == safeAct
                    && last.Floor == safeFloor
                    && string.Equals(last.RoomKind, safeRoom, StringComparison.Ordinal)
                    && last.SeatIndex == seatIndex
                    && MathF.Abs(last.PwinPct - clampedPwin) < 0.75f
                    && MathF.Abs(safeDelta) < 1.5f)
                {
                    return;
                }
            }

            if (_sparkline.Count >= MaxSparklinePoints)
            {
                // Drop the oldest non-notable sample (keeping Floor 1 start point when possible)
                int removeIdx = -1;
                for (int i = 1; i < _sparkline.Count; i++)
                {
                    if (!_sparkline[i].IsNotable)
                    {
                        removeIdx = i;
                        break;
                    }
                }
                _sparkline.RemoveAt(removeIdx >= 0 ? removeIdx : 0);
            }

            _sparkline.Add(new FilmRoomPwinPoint
            {
                Act = safeAct,
                Floor = safeFloor,
                PwinPct = clampedPwin,
                RoomKind = safeRoom,
                DeltaPp = safeDelta,
                SeatIndex = seatIndex,
                IsNotable = effectiveNotable,
            });
        }
    }

    public void RecordChatLine(string speaker, bool isHuman, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string cleanSpeaker = string.IsNullOrWhiteSpace(speaker) ? (isHuman ? "You" : "Bot") : speaker.Trim();
        string cleanText = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (cleanText.Length > 120) cleanText = cleanText.Substring(0, 117).TrimEnd() + "…";

        lock (_lock)
        {
            if (_recentChat.Count > 0)
            {
                FilmRoomChatLine last = _recentChat[_recentChat.Count - 1];
                if (last.IsHuman == isHuman
                    && string.Equals(last.Speaker, cleanSpeaker, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(last.Text, cleanText, StringComparison.Ordinal))
                {
                    return;
                }
            }

            if (_recentChat.Count >= RecentChatCapacity)
            {
                _recentChat.RemoveAt(0);
            }

            _recentChat.Add(new FilmRoomChatLine
            {
                Speaker = cleanSpeaker,
                IsHuman = isHuman,
                Text = cleanText,
            });
        }
    }

    public List<FilmRoomChatLine> SnapshotRecentChat(int maxLines = MomentChatSnapshotLines)
    {
        lock (_lock)
        {
            return SnapshotRecentChatUnlocked(maxLines);
        }
    }

    /// <summary>
    /// Records an evaluated decision or combat swing, updates per-seat WPA (<c>Σ Δpwin</c>)
    /// and GM agreement %, and triggers auto-capture moments when thresholds are crossed.
    /// Returns the captured <see cref="FilmRoomMoment"/> if an auto-capture fired, else <c>null</c>.
    /// </summary>
    public FilmRoomMoment? RecordDecisionOutcome(
        int seatIndex,
        bool isBot,
        bool countTowardGmAgreement,
        bool agreedWithGm,
        float pwinBeforePct,
        float pwinAfterPct,
        float deltaPp,
        int act,
        int floor,
        string roomName,
        string character,
        string actorName,
        string playedLabel = "",
        string gmPickLabel = "",
        float gmProbPct = 0f,
        string whyText = "",
        string flavorLine = "",
        string botSoulTag = "",
        byte[]? screenshotPngBytes = null,
        bool recordSparklinePoint = true)
    {
        float safeDelta = float.IsFinite(deltaPp) ? deltaPp : 0f;
        float safeBefore = float.IsFinite(pwinBeforePct) ? Math.Clamp(pwinBeforePct, 0f, 100f) : _lastKnownPwinPct;
        float safeAfter = float.IsFinite(pwinAfterPct) ? Math.Clamp(pwinAfterPct, 0f, 100f) : Math.Clamp(safeBefore + safeDelta, 0f, 100f);
        int safeAct = Math.Max(1, act);
        int safeFloor = Math.Max(1, floor);

        lock (_lock)
        {
            if (_isSolo && isBot)
            {
                return null;
            }

            if (safeAct > _finalAct) _finalAct = safeAct;
            if (safeFloor > _finalFloor) _finalFloor = safeFloor;
            _lastKnownPwinPct = safeAfter;
            _hasPwinSample = true;

            if (countTowardGmAgreement && !isBot)
            {
                _totalEvaluatedDecisions++;
                if (agreedWithGm) _gmAgreedDecisions++;
            }

            SeatWpaEntry seat = GetOrCreateSeatUnlocked(seatIndex, actorName, character, !isBot, botSoulTag);
            seat.CumulativeWpaPp += safeDelta;
            if (safeDelta < 0f)
            {
                seat.CumulativeThrowPp += -safeDelta;
            }

            bool isMajorHumanFumble = !isBot && safeDelta <= HumanFumbleThresholdPp;
            bool isBotCrime = isBot && safeDelta <= BotCrimeThresholdPp;
            bool isClutch = safeDelta >= ClutchThresholdPp;

            if (isMajorHumanFumble || isBotCrime)
            {
                seat.MajorFumbles++;
                if (isMajorHumanFumble)
                {
                    _majorFumbleCount++;
                }
            }
            else if (isClutch)
            {
                seat.ClutchPlays++;
            }

            if (recordSparklinePoint)
            {
                RecordPwinSampleUnlocked(
                    safeAct, safeFloor, safeAfter, roomName, safeDelta, seatIndex,
                    isNotable: isMajorHumanFumble || isBotCrime || isClutch,
                    pwinBeforePct: safeBefore,
                    actorName: !string.IsNullOrWhiteSpace(actorName) ? actorName.Trim() : seat.DisplayName,
                    playedLabel: (playedLabel ?? "").Trim(),
                    gmPickLabel: (gmPickLabel ?? "").Trim(),
                    whyText: (whyText ?? "").Trim());
            }

            FilmRoomMomentKind? autoKind = null;
            if (isBotCrime)
            {
                autoKind = FilmRoomMomentKind.BotCrime;
            }
            else if (isMajorHumanFumble)
            {
                autoKind = _isSolo ? FilmRoomMomentKind.SoloFumble : FilmRoomMomentKind.CoopHumanFumble;
            }
            else if (isClutch)
            {
                autoKind = FilmRoomMomentKind.ClutchPlay;
            }

            if (!autoKind.HasValue)
            {
                return null;
            }

            FilmRoomMoment moment = new FilmRoomMoment
            {
                Kind = autoKind.Value,
                Act = safeAct,
                Floor = safeFloor,
                RoomName = (roomName ?? "").Trim(),
                Character = !string.IsNullOrWhiteSpace(character) ? character.Trim() : seat.Character,
                SeatIndex = seatIndex,
                ActorName = !string.IsNullOrWhiteSpace(actorName) ? actorName.Trim() : seat.DisplayName,
                IsBot = isBot,
                PwinBeforePct = safeBefore,
                PwinAfterPct = safeAfter,
                DeltaPp = safeDelta,
                ScorePriority = ComputeDefaultPriority(autoKind.Value, safeDelta, safeAct),
                PlayedLabel = (playedLabel ?? "").Trim(),
                GmPickLabel = (gmPickLabel ?? "").Trim(),
                GmProbPct = float.IsFinite(gmProbPct) ? Math.Clamp(gmProbPct, 0f, 100f) : 0f,
                WhyText = (whyText ?? "").Trim(),
                FlavorLine = (flavorLine ?? "").Trim(),
                BotSoulTag = isBot ? (!string.IsNullOrWhiteSpace(botSoulTag) ? botSoulTag.Trim() : seat.SoulSummary) : "",
                RecentChat = SnapshotRecentChatUnlocked(MomentChatSnapshotLines),
                ScreenshotPngBytes = screenshotPngBytes,
            };

            return _moments.TryAdd(moment) ? moment.Clone() : null;
        }
    }

    /// <summary>
    /// Directly attempts to store a constructed <see cref="FilmRoomMoment"/> in the Top-5 ring buffer
    /// (enforcing 1P Solo invariants and attaching recent chat if empty).
    /// </summary>
    public bool TryCaptureMoment(FilmRoomMoment moment)
    {
        if (moment == null) return false;

        lock (_lock)
        {
            if (_isSolo && (moment.IsBot || moment.Kind == FilmRoomMomentKind.BotCrime))
            {
                return false;
            }

            if (moment.Act > _finalAct) _finalAct = moment.Act;
            if (moment.Floor > _finalFloor) _finalFloor = moment.Floor;

            if (moment.ScorePriority <= 0f)
            {
                moment.ScorePriority = ComputeDefaultPriority(moment.Kind, moment.DeltaPp, moment.Act);
            }

            if (moment.RecentChat == null || moment.RecentChat.Count == 0)
            {
                moment.RecentChat = SnapshotRecentChatUnlocked(MomentChatSnapshotLines);
            }

            return _moments.TryAdd(moment);
        }
    }

    public FilmRoomRunSummary BuildSummary(bool isVictory)
    {
        lock (_lock)
        {
            List<SeatWpaEntry> seatList = new List<SeatWpaEntry>(_seats.Count);
            float botThrowTotal = 0f;

            foreach (SeatWpaEntry entry in _seats.Values)
            {
                if (_isSolo && !entry.IsHuman) continue;
                seatList.Add(entry.Clone());
                if (!entry.IsHuman)
                {
                    botThrowTotal += entry.CumulativeThrowPp;
                }
            }
            seatList.Sort((a, b) => a.SeatIndex.CompareTo(b.SeatIndex));

            List<FilmRoomPwinPoint> sparkCopy = new List<FilmRoomPwinPoint>(_sparkline.Count);
            for (int i = 0; i < _sparkline.Count; i++)
            {
                FilmRoomPwinPoint p = _sparkline[i];
                sparkCopy.Add(new FilmRoomPwinPoint
                {
                    Act = p.Act,
                    Floor = p.Floor,
                    PwinPct = p.PwinPct,
                    PwinBeforePct = p.PwinBeforePct,
                    RoomKind = p.RoomKind,
                    DeltaPp = p.DeltaPp,
                    SeatIndex = p.SeatIndex,
                    IsNotable = p.IsNotable,
                    ActorName = p.ActorName,
                    PlayedLabel = p.PlayedLabel,
                    GmPickLabel = p.GmPickLabel,
                    WhyText = p.WhyText,
                });
            }

            List<FilmRoomMoment> topMoments = _moments.GetOrderedMoments();
            if (_isSolo)
            {
                topMoments.RemoveAll(m => m.IsBot || m.Kind == FilmRoomMomentKind.BotCrime);
            }

            float gmAgreementPct = _totalEvaluatedDecisions > 0
                ? Math.Clamp(100f * _gmAgreedDecisions / _totalEvaluatedDecisions, 0f, 100f)
                : 0f;

            return new FilmRoomRunSummary
            {
                IsSolo = _isSolo,
                IsVictory = isVictory,
                Ascension = _ascension,
                FinalAct = _finalAct,
                FinalFloor = _finalFloor,
                SeedString = _seedString,
                LocalCharacter = _localCharacter,
                LocalPlayerName = _localPlayerName,
                GmAgreementPct = gmAgreementPct,
                TotalEvaluatedDecisions = _totalEvaluatedDecisions,
                MajorFumbleCount = _majorFumbleCount,
                CumulativeBotThrowPp = _isSolo ? 0f : botThrowTotal,
                Sparkline = sparkCopy,
                SeatWpa = seatList,
                TopMoments = topMoments,
                BiggestHumanFumble = _moments.GetBiggestHumanFumble(),
                BiggestBotCrime = _isSolo ? null : _moments.GetBiggestBotCrime(),
                BiggestClutch = _moments.GetBiggestClutch(),
            };
        }
    }

    public static float ComputeDefaultPriority(FilmRoomMomentKind kind, float deltaPp, int act)
    {
        float absDelta = float.IsFinite(deltaPp) ? MathF.Abs(deltaPp) : 0f;
        float actBonus = Math.Max(0, act - 1) * 1.5f;
        return kind switch
        {
            FilmRoomMomentKind.BotCrime => absDelta * 1.35f + actBonus,
            FilmRoomMomentKind.SoloFumble => absDelta * 1.25f + actBonus,
            FilmRoomMomentKind.CoopHumanFumble => absDelta * 1.25f + actBonus,
            FilmRoomMomentKind.ClutchPlay => absDelta * 1.10f + actBonus,
            FilmRoomMomentKind.MapDefacement => MathF.Max(18f, absDelta + 20f),
            FilmRoomMomentKind.ManualClip => MathF.Max(22f, absDelta + 22f),
            _ => absDelta,
        };
    }

    private SeatWpaEntry GetOrCreateSeatUnlocked(
        int seatIndex,
        string displayName,
        string character,
        bool isHuman,
        string soulSummary)
    {
        if (!_seats.TryGetValue(seatIndex, out SeatWpaEntry? entry))
        {
            entry = new SeatWpaEntry
            {
                SeatIndex = seatIndex,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? $"Seat {seatIndex}" : displayName.Trim(),
                Character = (character ?? "").Trim(),
                IsHuman = isHuman,
                SoulSummary = string.IsNullOrWhiteSpace(soulSummary) ? (isHuman ? "Human" : "Bot") : soulSummary.Trim(),
            };
            _seats[seatIndex] = entry;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(displayName) && (string.IsNullOrWhiteSpace(entry.DisplayName) || entry.DisplayName.StartsWith("Seat ", StringComparison.Ordinal)))
            {
                entry.DisplayName = displayName.Trim();
            }
            if (!string.IsNullOrWhiteSpace(character) && string.IsNullOrWhiteSpace(entry.Character))
            {
                entry.Character = character.Trim();
            }
            if (!string.IsNullOrWhiteSpace(soulSummary) && (string.IsNullOrWhiteSpace(entry.SoulSummary) || entry.SoulSummary == "Bot"))
            {
                entry.SoulSummary = soulSummary.Trim();
            }
        }
        return entry;
    }

    private void RecordPwinSampleUnlocked(
        int act,
        int floor,
        float pwinPct,
        string roomKind,
        float deltaPp,
        int seatIndex,
        bool isNotable,
        float pwinBeforePct = 0f,
        string actorName = "",
        string playedLabel = "",
        string gmPickLabel = "",
        string whyText = "")
    {
        string safeRoom = (roomKind ?? "").Trim();
        if (_sparkline.Count > 0 && !isNotable)
        {
            FilmRoomPwinPoint last = _sparkline[_sparkline.Count - 1];
            if (last.Act == act
                && last.Floor == floor
                && string.Equals(last.RoomKind, safeRoom, StringComparison.Ordinal)
                && last.SeatIndex == seatIndex
                && MathF.Abs(last.PwinPct - pwinPct) < 0.75f
                && MathF.Abs(deltaPp) < 1.5f)
            {
                return;
            }
        }

        if (_sparkline.Count >= MaxSparklinePoints)
        {
            int removeIdx = -1;
            for (int i = 1; i < _sparkline.Count; i++)
            {
                if (!_sparkline[i].IsNotable)
                {
                    removeIdx = i;
                    break;
                }
            }
            _sparkline.RemoveAt(removeIdx >= 0 ? removeIdx : 0);
        }

        _sparkline.Add(new FilmRoomPwinPoint
        {
            Act = act,
            Floor = floor,
            PwinPct = pwinPct,
            PwinBeforePct = pwinBeforePct,
            RoomKind = safeRoom,
            DeltaPp = deltaPp,
            SeatIndex = seatIndex,
            IsNotable = isNotable,
            ActorName = actorName,
            PlayedLabel = playedLabel,
            GmPickLabel = gmPickLabel,
            WhyText = whyText,
        });
    }

    private List<FilmRoomChatLine> SnapshotRecentChatUnlocked(int maxLines)
    {
        int take = Math.Min(Math.Max(0, maxLines), _recentChat.Count);
        List<FilmRoomChatLine> result = new List<FilmRoomChatLine>(take);
        int start = _recentChat.Count - take;
        for (int i = start; i < _recentChat.Count; i++)
        {
            result.Add(_recentChat[i].Clone());
        }
        return result;
    }
}
