using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BotTheSpire.FilmRoom;

namespace BotTheSpire.Ui;

/// <summary>Semantic marker category for points plotted by <see cref="InteractiveWinGraphControl"/>.</summary>
public enum WinGraphPointKind
{
    Normal = 0,
    Fumble = 1,
    BotThrow = 2,
    Clutch = 3,
    ManualClip = 4,
    Victory = 5,
    Defeat = 6,
}

/// <summary>Quick zoom presets mirroring stock-trading timeframe buttons.</summary>
public enum WinGraphPreset
{
    All = 0,
    Act1 = 1,
    Act2 = 2,
    Act3 = 3,
    WorstBlunder = 4,
    Reset = 5,
}

/// <summary>Hit-test interaction modes for the bottom minimap scrub bar.</summary>
public enum WinGraphMinimapDragMode
{
    None = 0,
    MoveWindow = 1,
    ResizeLeft = 2,
    ResizeRight = 3,
    JumpToClick = 4,
}

/// <summary>Pure-C# rectangle (zero Godot dependency).</summary>
public readonly struct WinGraphRect
{
    public WinGraphRect(float x, float y, float width, float height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public float X { get; }
    public float Y { get; }
    public float Width { get; }
    public float Height { get; }
    public float Right => X + Width;
    public float Bottom => Y + Height;

    public bool Contains(float px, float py) =>
        px >= X && px <= Right && py >= Y && py <= Bottom;
}

/// <summary>Normalized horizontal viewport window <c>[Start, End] ⊆ [0, 1]</c>.</summary>
public readonly struct WinGraphViewport : IEquatable<WinGraphViewport>
{
    public WinGraphViewport(double start, double end)
    {
        double s = double.IsFinite(start) ? start : 0.0;
        double e = double.IsFinite(end) ? end : 1.0;
        if (e < s)
        {
            double tmp = s;
            s = e;
            e = tmp;
        }
        s = Math.Clamp(s, 0.0, 1.0);
        e = Math.Clamp(e, 0.0, 1.0);
        if (e - s < 1e-6)
        {
            s = 0.0;
            e = 1.0;
        }
        Start = s;
        End = e;
    }

    public static WinGraphViewport Full => new WinGraphViewport(0.0, 1.0);

    public double Start { get; }
    public double End { get; }
    public double Span => End - Start;
    public double ZoomFactor => Span > 1e-6 ? 1.0 / Span : 1.0;
    public bool IsFull => Start <= 0.0005 && End >= 0.9995;

    public bool Equals(WinGraphViewport other) =>
        Math.Abs(Start - other.Start) < 1e-9 && Math.Abs(End - other.End) < 1e-9;

    public override bool Equals(object? obj) => obj is WinGraphViewport o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(Math.Round(Start, 6), Math.Round(End, 6));
    public override string ToString() => $"[{Start:0.000}, {End:0.000}]";
}

/// <summary>Contiguous Act band along the normalized <c>[0, 1]</c> X-axis.</summary>
public readonly struct WinGraphActSpan
{
    public WinGraphActSpan(int act, double startNorm, double endNorm, string label, bool hasData)
    {
        Act = act;
        StartNorm = Math.Clamp(startNorm, 0.0, 1.0);
        EndNorm = Math.Clamp(Math.Max(StartNorm, endNorm), 0.0, 1.0);
        Label = label ?? $"ACT {act}";
        HasData = hasData;
    }

    public int Act { get; }
    public double StartNorm { get; }
    public double EndNorm { get; }
    public string Label { get; }
    public bool HasData { get; }
}

/// <summary>Single X-axis grid tick line in data and viewport coordinates.</summary>
public readonly struct WinGraphTick
{
    public WinGraphTick(double dataNorm, int floor, string label)
    {
        DataNorm = dataNorm;
        Floor = floor;
        Label = label ?? $"F{floor}";
    }

    public double DataNorm { get; }
    public int Floor { get; }
    public string Label { get; }
}

/// <summary>Per-seat legend / filter chip metadata using canonical <see cref="SeatColorPalette"/> colors.</summary>
public sealed class WinGraphSeatSeries
{
    public int Seat { get; init; }
    public string DisplayName { get; init; } = "";
    public string CharacterId { get; init; } = "";
    public bool IsAi { get; init; }
    public float WpaDelta { get; init; }
    public SeatRgb ColorRgb { get; init; }
    public int PinCount { get; init; }
}

/// <summary>Single decision or floor sample plotted on the interactive win-probability graph.</summary>
public sealed class WinGraphPoint
{
    public int Index { get; set; }
    public float FloorCoord { get; set; }
    public double DataNorm { get; set; }
    public int Floor { get; set; } = 1;
    public int Act { get; set; } = 1;
    public int Turn { get; set; }
    public float WinProbBefore { get; set; } = 0.5f;
    public float WinProbAfter { get; set; } = 0.5f;
    public float DeltaPwin { get; set; }
    public int ActorSeat { get; set; } = -1;
    public string ActorName { get; set; } = "";
    public string RoomOrEncounter { get; set; } = "";
    public string PlayedSummary { get; set; } = "";
    public string GmPickSummary { get; set; } = "";
    public string GroundedWhy { get; set; } = "";
    public string CalloutLabel { get; set; } = "";
    public WinGraphPointKind Kind { get; set; }
    public int LinkedMomentIndex { get; set; } = -1;
    public bool IsNotablePin { get; set; }
}

/// <summary>Self-contained normalized dataset driving <see cref="InteractiveWinGraphControl"/>.</summary>
public sealed class WinGraphDataset
{
    public IReadOnlyList<WinGraphPoint> Points { get; init; } = Array.Empty<WinGraphPoint>();
    public IReadOnlyList<WinGraphSeatSeries> Seats { get; init; } = Array.Empty<WinGraphSeatSeries>();
    public IReadOnlyList<WinGraphActSpan> ActSpans { get; init; } = Array.Empty<WinGraphActSpan>();
    public float DomainMinX { get; init; } = 1f;
    public float DomainMaxX { get; init; } = 2f;
    public int MinFloor { get; init; } = 1;
    public int MaxFloor { get; init; } = 1;
    public int WorstBlunderIndex { get; init; } = -1;
    public int BestClutchIndex { get; init; } = -1;
    public bool IsSolo { get; init; } = true;
    public bool IsVictory { get; init; }
}

/// <summary>Computed viewport-safe modal and chart sizing budget preserving STS2 Game Over bottom clearance.</summary>
public readonly struct OverlayGraphBudget
{
    public OverlayGraphBudget(
        float modalWidth,
        float modalMaxHeight,
        float bottomClearanceReserve,
        float chartHeight,
        float previewMaxWidth,
        float previewMaxHeight,
        float plaqueMinHeight)
    {
        ModalWidth = modalWidth;
        ModalMaxHeight = modalMaxHeight;
        BottomClearanceReserve = bottomClearanceReserve;
        ChartHeight = chartHeight;
        PreviewMaxWidth = previewMaxWidth;
        PreviewMaxHeight = previewMaxHeight;
        PlaqueMinHeight = plaqueMinHeight;
    }

    public float ModalWidth { get; }
    public float ModalMaxHeight { get; }
    public float BottomClearanceReserve { get; }
    public float ChartHeight { get; }
    public float PreviewMaxWidth { get; }
    public float PreviewMaxHeight { get; }
    public float PlaqueMinHeight { get; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) math, viewport zoom/pan, minimap scrubbing,
/// tooltip clamping, hit-testing, and layout clearance engine powering <see cref="InteractiveWinGraphControl"/>.
/// Linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class InteractiveWinGraphMath
{
    public const double DefaultZoomInFactor = 0.78;
    public const double DefaultZoomOutFactor = 1.28;
    public const float MinGameOverBottomClearancePx = EndGameRecapReopenHelper.MinBottomClearanceFloorPx;
    public const float SteepDropThreshold = -0.14f;
    public const float NotableSwingThreshold = 0.12f;

    /// <summary>
    /// Builds a clean normalized <see cref="WinGraphDataset"/> from a <see cref="FumbleCardPayload"/>,
    /// optionally enriched by a matching live <see cref="FilmRoomRunSummary"/> for per-turn hover tooltips.
    /// Safe against null, empty, 1-point, duplicate-floor, and non-finite inputs.
    /// </summary>
    public static WinGraphDataset BuildDataset(
        FumbleCardPayload? payload,
        FilmRoomRunSummary? matchingSummary = null,
        IReadOnlyList<string?>? partyOverride = null,
        IReadOnlyList<FumbleMomentCard>? activeMomentList = null)
    {
        if (payload == null)
        {
            return new WinGraphDataset();
        }

        bool isSolo = payload.IsSolo;
        IReadOnlyList<FumbleMomentCard> linkMoments = activeMomentList ?? payload.Moments;

        var raw = new List<RawSample>(
            (payload.Trajectory?.Count ?? 0)
            + (matchingSummary?.Sparkline?.Count ?? 0)
            + (payload.Moments?.Count ?? 0));

        // Prefer dense live FilmRoomRunSummary sparkline when provided and non-empty (has per-turn labels).
        if (matchingSummary?.Sparkline != null && matchingSummary.Sparkline.Count > 0)
        {
            for (int i = 0; i < matchingSummary.Sparkline.Count; i++)
            {
                FilmRoomPwinPoint sp = matchingSummary.Sparkline[i];
                if (sp == null || !float.IsFinite(sp.PwinPct)) continue;

                float after = Clamp01(sp.PwinPct / 100f);
                float delta = SafeFinite(sp.DeltaPp) / 100f;
                float before = sp.PwinBeforePct > 0.001f
                    ? Clamp01(sp.PwinBeforePct / 100f)
                    : Clamp01(after - delta);
                int seat = isSolo ? 0 : sp.SeatIndex;

                WinGraphPointKind kind = ClassifyKind(
                    tag: "",
                    deltaPwin: delta,
                    actorSeat: seat,
                    isSolo: isSolo,
                    isNotableFlag: sp.IsNotable);

                raw.Add(new RawSample
                {
                    Seq = i,
                    Floor = Math.Max(1, sp.Floor),
                    Act = sp.Act > 0 ? sp.Act : InferActFromFloor(sp.Floor),
                    Turn = 0,
                    WinProbBefore = before,
                    WinProbAfter = after,
                    DeltaPwin = delta,
                    ActorSeat = seat,
                    ActorName = (sp.ActorName ?? "").Trim(),
                    RoomOrEncounter = (sp.RoomKind ?? "").Trim(),
                    PlayedSummary = (sp.PlayedLabel ?? "").Trim(),
                    GmPickSummary = (sp.GmPickLabel ?? "").Trim(),
                    GroundedWhy = (sp.WhyText ?? "").Trim(),
                    CalloutLabel = "",
                    Kind = kind,
                    LinkedMomentIndex = -1,
                    IsNotableFlag = sp.IsNotable,
                });
            }
        }
        else if (payload.Trajectory != null)
        {
            float prevWinProb = 0.5f;
            bool hasPrev = false;
            for (int i = 0; i < payload.Trajectory.Count; i++)
            {
                FumbleSparkPoint pt = payload.Trajectory[i];
                if (pt == null || !float.IsFinite(pt.WinProb)) continue;

                float after = Clamp01(pt.WinProb);
                float delta = float.IsFinite(pt.DeltaPwin) && MathF.Abs(pt.DeltaPwin) > 1e-5f
                    ? pt.DeltaPwin
                    : (hasPrev ? after - prevWinProb : 0f);
                float before = hasPrev
                    ? (MathF.Abs(pt.DeltaPwin) > 1e-5f ? Clamp01(after - pt.DeltaPwin) : prevWinProb)
                    : Clamp01(after - delta);

                int seat = isSolo ? 0 : pt.ActorSeat;
                WinGraphPointKind kind = ClassifyKind(pt.Tag, delta, seat, isSolo, !string.IsNullOrWhiteSpace(pt.Tag));

                raw.Add(new RawSample
                {
                    Seq = i,
                    Floor = Math.Max(1, pt.Floor),
                    Act = pt.Act > 0 ? pt.Act : InferActFromFloor(pt.Floor),
                    Turn = 0,
                    WinProbBefore = before,
                    WinProbAfter = after,
                    DeltaPwin = delta,
                    ActorSeat = seat,
                    ActorName = "",
                    RoomOrEncounter = "",
                    PlayedSummary = "",
                    GmPickSummary = "",
                    GroundedWhy = "",
                    CalloutLabel = (pt.CalloutLabel ?? "").Trim(),
                    Kind = kind,
                    LinkedMomentIndex = -1,
                    IsNotableFlag = kind != WinGraphPointKind.Normal,
                });

                prevWinProb = after;
                hasPrev = true;
            }
        }

        // Guarantee terminal outcome point exists if we started from live sparkline that stopped slightly early.
        if (matchingSummary?.Sparkline != null && matchingSummary.Sparkline.Count > 0 && raw.Count > 0)
        {
            RawSample last = raw[raw.Count - 1];
            float targetEnd = payload.IsVictory ? 1.0f : 0.0f;
            int safeFinalFloor = Math.Max(last.Floor, Math.Max(1, payload.FinalFloor));
            if (MathF.Abs(last.WinProbAfter - targetEnd) > 0.02f)
            {
                raw.Add(new RawSample
                {
                    Seq = raw.Count + 1000,
                    Floor = safeFinalFloor,
                    Act = Math.Max(last.Act, payload.Act > 0 ? payload.Act : InferActFromFloor(safeFinalFloor)),
                    WinProbBefore = last.WinProbAfter,
                    WinProbAfter = targetEnd,
                    DeltaPwin = targetEnd - last.WinProbAfter,
                    ActorSeat = isSolo ? 0 : -1,
                    RoomOrEncounter = payload.IsVictory ? "Victory" : "Defeat",
                    CalloutLabel = payload.IsVictory ? "100% VICTORY" : "DEFEAT",
                    Kind = payload.IsVictory ? WinGraphPointKind.Victory : WinGraphPointKind.Defeat,
                    LinkedMomentIndex = -1,
                });
            }
        }

        // Reconcile & enrich samples with all FumbleMomentCard items (ensuring every clickable Fumble Card has a pin!).
        if (linkMoments != null && linkMoments.Count > 0)
        {
            for (int mIdx = 0; mIdx < linkMoments.Count; mIdx++)
            {
                FumbleMomentCard m = linkMoments[mIdx];
                if (m == null) continue;

                int mFloor = Math.Max(1, m.Floor);
                int mAct = m.Act > 0 ? m.Act : InferActFromFloor(mFloor);
                float mBefore = Clamp01(SafeFinite(m.WinProbBefore));
                float mAfter = Clamp01(SafeFinite(m.WinProbAfter));
                float mDelta = mAfter - mBefore;
                int mSeat = ResolveMomentSeat(m, payload);
                WinGraphPointKind mKind = ClassifyMomentKind(m, isSolo);

                int matchIdx = FindBestMatchingSampleForMoment(raw, mFloor, mAfter, mDelta);
                if (matchIdx >= 0)
                {
                    RawSample s = raw[matchIdx];
                    s.Act = mAct;
                    if (m.Turn > 0) s.Turn = m.Turn;
                    if (!string.IsNullOrWhiteSpace(m.EncounterName)) s.RoomOrEncounter = m.EncounterName.Trim();
                    if (!string.IsNullOrWhiteSpace(m.PlayedSummary)) s.PlayedSummary = m.PlayedSummary.Trim();
                    if (!string.IsNullOrWhiteSpace(m.GmPickSummary)) s.GmPickSummary = m.GmPickSummary.Trim();
                    if (!string.IsNullOrWhiteSpace(m.GroundedWhy)) s.GroundedWhy = m.GroundedWhy.Trim();
                    if (string.IsNullOrWhiteSpace(s.ActorName) && !string.IsNullOrWhiteSpace(m.OffendingBotName))
                        s.ActorName = m.OffendingBotName.Trim();
                    if (mSeat >= 0) s.ActorSeat = mSeat;
                    if (s.Kind == WinGraphPointKind.Normal || s.Kind == WinGraphPointKind.Victory || s.Kind == WinGraphPointKind.Defeat)
                        s.Kind = mKind;
                    if (m.IsManualClip) s.Kind = WinGraphPointKind.ManualClip;
                    s.WinProbBefore = mBefore;
                    s.WinProbAfter = mAfter;
                    s.DeltaPwin = mDelta;
                    if (string.IsNullOrWhiteSpace(s.CalloutLabel))
                        s.CalloutLabel = BuildShortCallout(mKind, mDelta, mFloor);
                    s.LinkedMomentIndex = mIdx;
                    s.IsNotableFlag = true;
                }
                else
                {
                    raw.Add(new RawSample
                    {
                        Seq = 10000 + mIdx,
                        Floor = mFloor,
                        Act = mAct,
                        Turn = Math.Max(0, m.Turn),
                        WinProbBefore = mBefore,
                        WinProbAfter = mAfter,
                        DeltaPwin = mDelta,
                        ActorSeat = mSeat,
                        ActorName = !string.IsNullOrWhiteSpace(m.OffendingBotName)
                            ? m.OffendingBotName.Trim()
                            : (mSeat == 0 ? payload.HostDisplayName : ""),
                        RoomOrEncounter = (m.EncounterName ?? "").Trim(),
                        PlayedSummary = (m.PlayedSummary ?? "").Trim(),
                        GmPickSummary = (m.GmPickSummary ?? "").Trim(),
                        GroundedWhy = (m.GroundedWhy ?? "").Trim(),
                        CalloutLabel = BuildShortCallout(mKind, mDelta, mFloor),
                        Kind = mKind,
                        LinkedMomentIndex = mIdx,
                        IsNotableFlag = true,
                    });
                }
            }
        }

        if (raw.Count == 0)
        {
            return new WinGraphDataset
            {
                IsSolo = isSolo,
                IsVictory = payload.IsVictory,
            };
        }

        // Stable sort by floor ascending, then capture sequence ascending.
        raw.Sort((a, b) =>
        {
            int fc = a.Floor.CompareTo(b.Floor);
            return fc != 0 ? fc : a.Seq.CompareTo(b.Seq);
        });

        // Assign monotonic sub-floor X coordinates so dense same-floor decisions spread cleanly when zoomed in!
        int iSample = 0;
        while (iSample < raw.Count)
        {
            int start = iSample;
            int floorVal = raw[start].Floor;
            while (iSample < raw.Count && raw[iSample].Floor == floorVal) iSample++;
            int countOnFloor = iSample - start;
            if (countOnFloor == 1)
            {
                raw[start].FloorCoord = floorVal;
            }
            else
            {
                float step = 0.80f / (countOnFloor - 1);
                for (int k = 0; k < countOnFloor; k++)
                {
                    raw[start + k].FloorCoord = floorVal + k * step;
                }
            }
        }

        // Build seat series using canonical SeatColorPalette
        List<WinGraphSeatSeries> seats = BuildSeatSeries(payload, partyOverride, raw);
        var seatNames = new Dictionary<int, string>();
        for (int i = 0; i < seats.Count; i++)
        {
            seatNames[seats[i].Seat] = seats[i].DisplayName;
        }

        int minFloor = raw[0].Floor;
        int maxFloor = raw[raw.Count - 1].Floor;
        float domainMin = raw[0].FloorCoord;
        float domainMax = raw[raw.Count - 1].FloorCoord;
        if (domainMax - domainMin < 0.001f)
        {
            domainMax = domainMin + 1f;
        }

        var points = new List<WinGraphPoint>(raw.Count);
        int worstIdx = -1;
        float worstDelta = 0f;
        int bestIdx = -1;
        float bestDelta = 0f;

        for (int i = 0; i < raw.Count; i++)
        {
            RawSample s = raw[i];
            double norm = raw.Count == 1
                ? 0.5
                : Math.Clamp((s.FloorCoord - domainMin) / (double)(domainMax - domainMin), 0.0, 1.0);

            bool isPin = s.IsNotableFlag
                || s.LinkedMomentIndex >= 0
                || s.Kind == WinGraphPointKind.Fumble
                || s.Kind == WinGraphPointKind.BotThrow
                || s.Kind == WinGraphPointKind.Clutch
                || s.Kind == WinGraphPointKind.ManualClip
                || MathF.Abs(s.DeltaPwin) >= NotableSwingThreshold;

            string actorName = s.ActorName;
            if (string.IsNullOrWhiteSpace(actorName))
            {
                if (s.ActorSeat >= 0 && seatNames.TryGetValue(s.ActorSeat, out string? mappedName))
                    actorName = mappedName;
                else if (isSolo || s.ActorSeat == 0)
                    actorName = string.IsNullOrWhiteSpace(payload.HostDisplayName) ? "You" : payload.HostDisplayName;
            }

            if (s.DeltaPwin < worstDelta || (worstIdx < 0 && s.DeltaPwin < -0.001f))
            {
                worstDelta = s.DeltaPwin;
                worstIdx = i;
            }
            if (s.DeltaPwin > bestDelta || (bestIdx < 0 && s.DeltaPwin > 0.001f))
            {
                bestDelta = s.DeltaPwin;
                bestIdx = i;
            }

            points.Add(new WinGraphPoint
            {
                Index = i,
                FloorCoord = s.FloorCoord,
                DataNorm = norm,
                Floor = s.Floor,
                Act = s.Act,
                Turn = s.Turn,
                WinProbBefore = Clamp01(s.WinProbBefore),
                WinProbAfter = Clamp01(s.WinProbAfter),
                DeltaPwin = SafeFinite(s.DeltaPwin),
                ActorSeat = s.ActorSeat,
                ActorName = actorName,
                RoomOrEncounter = s.RoomOrEncounter,
                PlayedSummary = s.PlayedSummary,
                GmPickSummary = s.GmPickSummary,
                GroundedWhy = s.GroundedWhy,
                CalloutLabel = s.CalloutLabel,
                Kind = s.Kind,
                LinkedMomentIndex = s.LinkedMomentIndex,
                IsNotablePin = isPin,
            });
        }

        // Update seat pin counts now that points are finalized
        if (!isSolo && seats.Count > 0)
        {
            var updatedSeats = new List<WinGraphSeatSeries>(seats.Count);
            foreach (WinGraphSeatSeries s in seats)
            {
                int pinCount = points.Count(p => p.IsNotablePin && p.ActorSeat == s.Seat);
                updatedSeats.Add(new WinGraphSeatSeries
                {
                    Seat = s.Seat,
                    DisplayName = s.DisplayName,
                    CharacterId = s.CharacterId,
                    IsAi = s.IsAi,
                    WpaDelta = s.WpaDelta,
                    ColorRgb = s.ColorRgb,
                    PinCount = pinCount,
                });
            }
            seats = updatedSeats;
        }

        WinGraphActSpan[] actSpans = ComputeActSpans(points, domainMin, domainMax);

        return new WinGraphDataset
        {
            Points = points,
            Seats = seats,
            ActSpans = actSpans,
            DomainMinX = domainMin,
            DomainMaxX = domainMax,
            MinFloor = minFloor,
            MaxFloor = maxFloor,
            WorstBlunderIndex = worstIdx,
            BestClutchIndex = bestIdx,
            IsSolo = isSolo,
            IsVictory = payload.IsVictory,
        };
    }

    /// <summary>Computes the tightest safe viewport span (allows zooming down to ~3 decisions, clamped to <c>[0.03, 1.0]</c>).</summary>
    public static double ComputeMinSpan(int pointCount)
    {
        if (pointCount <= 3) return 1.0;
        return Math.Clamp(2.2 / (pointCount - 1), 0.03, 0.50);
    }

    /// <summary>
    /// Zooms the viewport around normalized cursor position <paramref name="cursorNormInView"/>
    /// (<c>0 = left plot edge, 1 = right plot edge</c>).
    /// When not pinned against the <c>[0, 1]</c> boundary walls, the exact data X coordinate under the cursor remains anchored.
    /// </summary>
    public static WinGraphViewport ZoomAtNormalizedX(
        WinGraphViewport current,
        double cursorNormInView,
        double zoomFactor,
        double minSpan)
    {
        double safeMin = double.IsFinite(minSpan) ? Math.Clamp(minSpan, 0.01, 1.0) : 0.08;
        if (safeMin >= 0.9999)
        {
            return WinGraphViewport.Full;
        }

        double safeFactor = double.IsFinite(zoomFactor) && zoomFactor > 0.01 ? Math.Clamp(zoomFactor, 0.1, 10.0) : 1.0;
        double anchor = Clamp01Finite(cursorNormInView);
        double curSpan = Math.Clamp(current.Span, safeMin, 1.0);
        double cursorDataX = current.Start + anchor * curSpan;

        double targetSpan = Math.Clamp(curSpan * safeFactor, safeMin, 1.0);
        if (targetSpan >= 0.9995)
        {
            return WinGraphViewport.Full;
        }

        double newStart = cursorDataX - anchor * targetSpan;
        double newEnd = newStart + targetSpan;
        return ClampPreservingSpan(newStart, newEnd, targetSpan);
    }

    /// <summary>Pans the viewport horizontally by a normalized full-domain delta while preserving exact span.</summary>
    public static WinGraphViewport PanByDeltaNormalized(WinGraphViewport current, double deltaDataNorm)
    {
        if (!double.IsFinite(deltaDataNorm) || Math.Abs(deltaDataNorm) < 1e-12)
        {
            return current;
        }

        double span = Math.Clamp(current.Span, 0.01, 1.0);
        if (span >= 0.9995)
        {
            return WinGraphViewport.Full;
        }

        return ClampPreservingSpan(current.Start + deltaDataNorm, current.End + deltaDataNorm, span);
    }

    /// <summary>Centers the current viewport span on a target normalized domain coordinate.</summary>
    public static WinGraphViewport CenterOnNormalizedX(WinGraphViewport current, double targetCenterNorm)
    {
        double span = Math.Clamp(current.Span, 0.01, 1.0);
        if (span >= 0.9995)
        {
            return WinGraphViewport.Full;
        }

        double center = Clamp01Finite(targetCenterNorm);
        return ClampPreservingSpan(center - span * 0.5, center + span * 0.5, span);
    }

    /// <summary>Applies a direct minimap resize drag onto <c>[startNorm, endNorm]</c> respecting <paramref name="minSpan"/>.</summary>
    public static WinGraphViewport SetViewportFromMinimapBounds(
        double rawStart,
        double rawEnd,
        double minSpan,
        bool anchorRight)
    {
        double safeMin = double.IsFinite(minSpan) ? Math.Clamp(minSpan, 0.01, 1.0) : 0.08;
        if (safeMin >= 0.9999)
        {
            return WinGraphViewport.Full;
        }

        double s = Clamp01Finite(rawStart);
        double e = Clamp01Finite(rawEnd);
        if (e - s < safeMin)
        {
            if (anchorRight)
            {
                s = Math.Max(0.0, e - safeMin);
                e = Math.Min(1.0, s + safeMin);
            }
            else
            {
                e = Math.Min(1.0, s + safeMin);
                s = Math.Max(0.0, e - safeMin);
            }
        }
        return new WinGraphViewport(s, e);
    }

    /// <summary>Smooth exponential easing between current and target viewports (snaps when within 1e-4).</summary>
    public static WinGraphViewport LerpViewport(WinGraphViewport current, WinGraphViewport target, double dtSeconds, double speed = 13.0)
    {
        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0.0) return current;
        double diff = Math.Max(Math.Abs(current.Start - target.Start), Math.Abs(current.End - target.End));
        if (diff <= 0.0004) return target;
        double t = 1.0 - Math.Exp(-Math.Clamp(dtSeconds, 0.0, 0.1) * speed);
        return new WinGraphViewport(
            current.Start + (target.Start - current.Start) * t,
            current.End + (target.End - current.End) * t);
    }

    /// <summary>Computes the target viewport for quick zoom pills (<c>All</c>, <c>Act 1/2/3</c>, <c>Worst Blunder</c>, <c>Reset</c>).</summary>
    public static WinGraphViewport ComputePresetViewport(WinGraphDataset? dataset, WinGraphPreset preset)
    {
        if (dataset == null || dataset.Points.Count <= 3)
        {
            return WinGraphViewport.Full;
        }

        double minSpan = ComputeMinSpan(dataset.Points.Count);
        switch (preset)
        {
            case WinGraphPreset.All:
            case WinGraphPreset.Reset:
                return WinGraphViewport.Full;

            case WinGraphPreset.Act1:
            case WinGraphPreset.Act2:
            case WinGraphPreset.Act3:
            {
                int actNum = (int)preset;
                for (int i = 0; i < dataset.ActSpans.Count; i++)
                {
                    WinGraphActSpan span = dataset.ActSpans[i];
                    if (span.Act == actNum && span.HasData)
                    {
                        double pad = 0.025;
                        double s = Math.Max(0.0, span.StartNorm - pad);
                        double e = Math.Min(1.0, span.EndNorm + pad);
                        double w = Math.Clamp(e - s, minSpan, 1.0);
                        double mid = (s + e) * 0.5;
                        return ClampPreservingSpan(mid - w * 0.5, mid + w * 0.5, w);
                    }
                }
                return WinGraphViewport.Full;
            }

            case WinGraphPreset.WorstBlunder:
            {
                int idx = dataset.WorstBlunderIndex;
                if (idx < 0 || idx >= dataset.Points.Count)
                {
                    return WinGraphViewport.Full;
                }
                return ComputeFocusViewport(dataset, idx, preferredSpan: Math.Clamp(Math.Max(minSpan, 0.24), minSpan, 0.42));
            }

            default:
                return WinGraphViewport.Full;
        }
    }

    /// <summary>Returns whether a preset Act button has real points recorded in that Act.</summary>
    public static bool PresetHasData(WinGraphDataset? dataset, WinGraphPreset preset)
    {
        if (dataset == null || dataset.Points.Count == 0) return false;
        if (preset == WinGraphPreset.All || preset == WinGraphPreset.Reset) return true;
        if (preset == WinGraphPreset.WorstBlunder) return dataset.WorstBlunderIndex >= 0;

        int actNum = (int)preset;
        for (int i = 0; i < dataset.ActSpans.Count; i++)
        {
            if (dataset.ActSpans[i].Act == actNum && dataset.ActSpans[i].HasData)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Computes a focused zoom window centered smoothly on a specific point index.</summary>
    public static WinGraphViewport ComputeFocusViewport(WinGraphDataset? dataset, int pointIndex, double preferredSpan = 0.28)
    {
        if (dataset == null || dataset.Points.Count <= 3 || pointIndex < 0 || pointIndex >= dataset.Points.Count)
        {
            return WinGraphViewport.Full;
        }

        double minSpan = ComputeMinSpan(dataset.Points.Count);
        double span = Math.Clamp(double.IsFinite(preferredSpan) ? preferredSpan : 0.28, minSpan, 1.0);
        double center = dataset.Points[pointIndex].DataNorm;
        return ClampPreservingSpan(center - span * 0.5, center + span * 0.5, span);
    }

    /// <summary>Computes a focused zoom window for a floor (used when clicking a Fumble Card or Next/Prev moment).</summary>
    public static WinGraphViewport ComputeFocusViewportForFloor(WinGraphDataset? dataset, int floor, double windowFloors = 8.0)
    {
        if (dataset == null || dataset.Points.Count <= 3)
        {
            return WinGraphViewport.Full;
        }

        int bestIdx = -1;
        int bestDist = int.MaxValue;
        for (int i = 0; i < dataset.Points.Count; i++)
        {
            int d = Math.Abs(dataset.Points[i].Floor - floor);
            if (d < bestDist || (d == bestDist && dataset.Points[i].IsNotablePin))
            {
                bestDist = d;
                bestIdx = i;
            }
        }
        if (bestIdx < 0) return WinGraphViewport.Full;

        double domainFloors = Math.Max(1.0, dataset.DomainMaxX - dataset.DomainMinX);
        double minSpan = ComputeMinSpan(dataset.Points.Count);
        double span = Math.Clamp(windowFloors / domainFloors, minSpan, 0.55);
        double center = dataset.Points[bestIdx].DataNorm;
        return ClampPreservingSpan(center - span * 0.5, center + span * 0.5, span);
    }

    /// <summary>Maps normalized data coordinates <c>(dataNorm, winProb)</c> into plot pixel coordinates.</summary>
    public static (float X, float Y) ProjectPoint(
        double dataNorm,
        float winProb,
        WinGraphViewport viewport,
        WinGraphRect plotRect)
    {
        double span = Math.Max(1e-6, viewport.Span);
        double tx = (dataNorm - viewport.Start) / span;
        float ty = Clamp01(SafeFinite(winProb));
        return (
            plotRect.X + (float)tx * plotRect.Width,
            plotRect.Y + (1f - ty) * plotRect.Height);
    }

    /// <summary>Inverse-maps a pixel X coordinate back into normalized domain coordinate <c>[0, 1]</c>.</summary>
    public static double PixelXToDataNorm(float pixelX, WinGraphViewport viewport, WinGraphRect plotRect)
    {
        if (plotRect.Width <= 1f) return 0.5;
        double tx = (pixelX - plotRect.X) / plotRect.Width;
        return Math.Clamp(viewport.Start + tx * viewport.Span, 0.0, 1.0);
    }

    /// <summary>
    /// Snaps crosshair hover onto the nearest point inside (or slightly hugging) the active viewport.
    /// Returns <c>-1</c> if dataset is empty or cursor is far outside the plot horizontally.
    /// </summary>
    public static int FindNearestPointIndex(
        WinGraphDataset? dataset,
        WinGraphViewport viewport,
        WinGraphRect plotRect,
        float cursorX,
        float cursorY,
        float maxHorizontalSnapPx = 120f)
    {
        if (dataset == null || dataset.Points.Count == 0 || plotRect.Width <= 1f) return -1;

        int bestIdx = -1;
        float bestScore = float.MaxValue;
        float bestDx = float.MaxValue;

        for (int i = 0; i < dataset.Points.Count; i++)
        {
            WinGraphPoint pt = dataset.Points[i];
            if (pt.DataNorm < viewport.Start - 0.03 || pt.DataNorm > viewport.End + 0.03) continue;
            (float px, float py) = ProjectPoint(pt.DataNorm, pt.WinProbAfter, viewport, plotRect);
            float dx = MathF.Abs(px - cursorX);
            float dy = MathF.Abs(py - cursorY);
            // Primarily snap horizontally like a stock-chart crosshair; gentle vertical tie-break for same-floor spikes.
            float score = dx + dy * 0.14f;
            if (score < bestScore)
            {
                bestScore = score;
                bestDx = dx;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0 && bestDx <= Math.Max(24f, maxHorizontalSnapPx))
        {
            return bestIdx;
        }
        return -1;
    }

    /// <summary>
    /// Hit-tests clickable blunder/clutch pins within <paramref name="hitRadiusPx"/>.
    /// Respects <paramref name="seatFilter"/> (<c>-1</c> = all seats).
    /// </summary>
    public static int HitTestPinIndex(
        WinGraphDataset? dataset,
        WinGraphViewport viewport,
        WinGraphRect plotRect,
        float cursorX,
        float cursorY,
        float hitRadiusPx = 15f,
        int seatFilter = -1)
    {
        if (dataset == null || dataset.Points.Count == 0) return -1;
        float r2 = hitRadiusPx * hitRadiusPx;
        int bestIdx = -1;
        float bestD2 = r2;

        for (int i = 0; i < dataset.Points.Count; i++)
        {
            WinGraphPoint pt = dataset.Points[i];
            if (!pt.IsNotablePin) continue;
            if (!MatchesSeatFilter(pt, seatFilter)) continue;
            if (pt.DataNorm < viewport.Start - 0.015 || pt.DataNorm > viewport.End + 0.015) continue;

            (float px, float py) = ProjectPoint(pt.DataNorm, pt.WinProbAfter, viewport, plotRect);
            float dx = px - cursorX;
            float dy = py - cursorY;
            float d2 = dx * dx + dy * dy;
            if (d2 <= bestD2)
            {
                bestD2 = d2;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    /// <summary>True when a point's pin should be highlighted under the active Co-op seat filter.</summary>
    public static bool MatchesSeatFilter(WinGraphPoint pt, int seatFilter) =>
        seatFilter < 0 || pt.ActorSeat == seatFilter;

    /// <summary>
    /// Places a hover tooltip beside <c>(anchorX, anchorY)</c> while clamping strictly inside
    /// <paramref name="bounds"/> so tooltips never clip off the left, right, top, or bottom edges.
    /// </summary>
    public static WinGraphRect ComputeTooltipRect(
        float anchorX,
        float anchorY,
        float tooltipW,
        float tooltipH,
        WinGraphRect bounds,
        float pad = 10f)
    {
        float w = Math.Min(Math.Max(100f, tooltipW), Math.Max(100f, bounds.Width - pad * 2f));
        float h = Math.Min(Math.Max(48f, tooltipH), Math.Max(48f, bounds.Height - pad * 2f));

        // Prefer right of cursor; flip left if that would overflow right bound.
        float x = anchorX + 16f;
        if (x + w > bounds.Right - pad)
        {
            x = anchorX - 16f - w;
        }
        x = Math.Clamp(x, bounds.X + pad, Math.Max(bounds.X + pad, bounds.Right - pad - w));

        // Prefer slightly above anchor; clamp inside top/bottom bounds.
        float y = anchorY - h * 0.55f;
        y = Math.Clamp(y, bounds.Y + pad, Math.Max(bounds.Y + pad, bounds.Bottom - pad - h));

        return new WinGraphRect(x, y, w, h);
    }

    /// <summary>Determines whether a minimap click grabs a resize handle, drags the window, or jumps.</summary>
    public static WinGraphMinimapDragMode HitTestMinimapMode(
        float cursorX,
        float barX,
        float barW,
        WinGraphViewport viewport,
        float handleHalfWidthPx = 7f)
    {
        if (barW <= 4f) return WinGraphMinimapDragMode.None;
        float winLeft = barX + (float)viewport.Start * barW;
        float winRight = barX + (float)viewport.End * barW;

        if (!viewport.IsFull)
        {
            if (MathF.Abs(cursorX - winLeft) <= handleHalfWidthPx) return WinGraphMinimapDragMode.ResizeLeft;
            if (MathF.Abs(cursorX - winRight) <= handleHalfWidthPx) return WinGraphMinimapDragMode.ResizeRight;
            if (cursorX > winLeft && cursorX < winRight) return WinGraphMinimapDragMode.MoveWindow;
        }
        return WinGraphMinimapDragMode.JumpToClick;
    }

    /// <summary>Computes crisp integer floor ticks matching the current zoom level.</summary>
    public static List<WinGraphTick> ComputeNiceXGridTicks(
        WinGraphDataset? dataset,
        WinGraphViewport viewport,
        int maxTicks = 8)
    {
        var ticks = new List<WinGraphTick>();
        if (dataset == null || dataset.Points.Count == 0) return ticks;

        double domainSpan = Math.Max(0.5, dataset.DomainMaxX - dataset.DomainMinX);
        double visMinX = dataset.DomainMinX + viewport.Start * domainSpan;
        double visMaxX = dataset.DomainMinX + viewport.End * domainSpan;
        double visFloors = Math.Max(1.0, visMaxX - visMinX);

        int[] steps = { 1, 2, 5, 10, 15, 20, 25, 50 };
        int step = steps[steps.Length - 1];
        int cap = Math.Max(2, maxTicks);
        for (int i = 0; i < steps.Length; i++)
        {
            if (visFloors / steps[i] <= cap)
            {
                step = steps[i];
                break;
            }
        }

        int firstFloor = Math.Max(dataset.MinFloor, (int)Math.Ceiling(visMinX / step) * step);
        if (step > 1 && dataset.MinFloor < firstFloor && dataset.MinFloor >= visMinX - 0.01)
        {
            ticks.Add(new WinGraphTick(0.0, dataset.MinFloor, $"F{dataset.MinFloor}"));
        }

        for (int f = firstFloor; f <= dataset.MaxFloor; f += step)
        {
            double norm = Math.Clamp((f - dataset.DomainMinX) / domainSpan, 0.0, 1.0);
            if (norm < viewport.Start - 0.002 || norm > viewport.End + 0.002) continue;
            if (ticks.Count > 0 && ticks[ticks.Count - 1].Floor == f) continue;
            ticks.Add(new WinGraphTick(norm, f, $"F{f}"));
        }

        if (dataset.MaxFloor > 0 && dataset.MaxFloor <= visMaxX + 0.01 && (ticks.Count == 0 || ticks[ticks.Count - 1].Floor != dataset.MaxFloor))
        {
            double lastNorm = Math.Clamp((dataset.MaxFloor - dataset.DomainMinX) / domainSpan, 0.0, 1.0);
            if (lastNorm >= viewport.Start && lastNorm <= viewport.End)
            {
                if (ticks.Count == 0 || lastNorm - ticks[ticks.Count - 1].DataNorm > viewport.Span * 0.07)
                {
                    ticks.Add(new WinGraphTick(lastNorm, dataset.MaxFloor, $"F{dataset.MaxFloor}"));
                }
            }
        }

        return ticks;
    }

    /// <summary>Formats the live zoom range indicator chip (e.g. <c>ALL · F1–F48</c> or <c>3.4× · F17–F29</c>).</summary>
    public static string FormatZoomBadge(WinGraphDataset? dataset, WinGraphViewport viewport)
    {
        if (dataset == null || dataset.Points.Count == 0)
        {
            return "NO DATA";
        }
        if (dataset.Points.Count == 1)
        {
            return $"F{dataset.MinFloor}";
        }

        double domainSpan = Math.Max(0.5, dataset.DomainMaxX - dataset.DomainMinX);
        int startFloor = Math.Clamp((int)Math.Round(dataset.DomainMinX + viewport.Start * domainSpan), dataset.MinFloor, dataset.MaxFloor);
        int endFloor = Math.Clamp((int)Math.Round(dataset.DomainMinX + viewport.End * domainSpan), startFloor, dataset.MaxFloor);

        if (viewport.IsFull)
        {
            return $"ALL · F{dataset.MinFloor}–F{dataset.MaxFloor}";
        }
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:0.0}× · F{1}–F{2}",
            viewport.ZoomFactor,
            startFloor,
            endFloor);
    }

    /// <summary>
    /// Computes responsive modal &amp; chart sizing guaranteeing strict bottom clearance
    /// (<c>&gt;= max(112px, 112px × uiScale)</c>, or live <c>NGameOverScreen</c> button top minus <c>20px</c>)
    /// above <c>NGameOverScreen</c>'s <c>Main Menu</c> / <c>Continue</c> buttons.
    /// </summary>
    public static OverlayGraphBudget ComputeOverlayLayoutBudget(
        float viewportW,
        float viewportH,
        float uiScale,
        bool expanded,
        bool onSuperlativesTab,
        float? gameOverButtonsTopY = null)
    {
        float vw = float.IsFinite(viewportW) && viewportW > 320f ? viewportW : 1920f;
        float vh = float.IsFinite(viewportH) && viewportH > 240f ? viewportH : 1080f;
        float s = float.IsFinite(uiScale) && uiScale > 0f ? Math.Clamp(uiScale, 0.6f, 2.2f) : 1.0f;

        float bottomReserve = EndGameRecapReopenHelper.ComputeBottomReserve(vh, s, gameOverButtonsTopY);
        float topSafe = EndGameRecapReopenHelper.ModalTopSafePx;
        float modalMaxH = MathF.Floor(Math.Max(320f, vh - bottomReserve - topSafe));

        float targetW = expanded ? 1320f * Math.Min(s, 1.35f) : 1040f * Math.Min(s, 1.35f);
        float modalW = Math.Clamp(targetW, Math.Min(vw - 24f, 680f), Math.Max(680f, vw - 36f));

        // Realistic chrome overhead (outer modal padding + header + tab row + divider + footer row)
        float sharedChromeH = 186f * Math.Min(s, 1.18f);
        float availBodyH = Math.Max(220f, modalMaxH - sharedChromeH);

        float chartH;
        float previewMaxW;
        float previewMaxH;
        float plaqueMinH;

        if (expanded)
        {
            // Full-width Trading Terminal view: maximize chart canvas while honoring bottomReserve!
            float inspectorStripH = onSuperlativesTab ? 12f : 92f;
            float toolbarAndMinimapH = 138f * Math.Min(s, 1.15f);
            chartH = Math.Clamp(availBodyH - inspectorStripH - toolbarAndMinimapH, 150f, 500f);
            previewMaxW = 0f;
            previewMaxH = 0f;
            plaqueMinH = 80f;
        }
        else if (onSuperlativesTab)
        {
            // End-Game Recap: compact 2x2 plaques + spacious interactive Win-Rate graph underneath
            // sized so both rows + Co-op seat chips fit comfortably without clipping Continue / Main Menu!
            plaqueMinH = Math.Clamp(availBodyH * 0.132f, 74f, 94f);
            float plaquesSectionH = plaqueMinH * 2f + 8f + 56f; // lineup + divider + 2 rows + separations
            float toolbarAndMinimapH = 138f * Math.Min(s, 1.15f);
            chartH = Math.Clamp(availBodyH - plaquesSectionH - toolbarAndMinimapH, 150f, 250f);
            previewMaxW = 0f;
            previewMaxH = 0f;
        }
        else
        {
            // Film Room & Fumble Cards split: large interactive graph on left + live PNG card preview on right!
            plaqueMinH = 80f;
            float topRowsH = 84f; // template pills + moment switcher
            float actionRowH = 44f;
            float contentH = Math.Max(220f, availBodyH - topRowsH - actionRowH);
            float toolbarAndMinimapH = 138f * Math.Min(s, 1.15f);
            chartH = Math.Clamp(contentH - toolbarAndMinimapH, 150f, 380f);
            previewMaxH = Math.Clamp(contentH - 12f, 210f, 440f);
            previewMaxW = Math.Clamp(modalW * 0.34f, 230f, 360f);
        }

        return new OverlayGraphBudget(
            modalWidth: MathF.Round(modalW),
            modalMaxHeight: MathF.Round(modalMaxH),
            bottomClearanceReserve: MathF.Round(bottomReserve),
            chartHeight: MathF.Round(chartH),
            previewMaxWidth: MathF.Round(previewMaxW),
            previewMaxHeight: MathF.Round(previewMaxH),
            plaqueMinHeight: MathF.Round(plaqueMinH));
    }

    /// <summary>Helper returning exact Act span entries for background bands and preset pills.</summary>
    private static WinGraphActSpan[] ComputeActSpans(IReadOnlyList<WinGraphPoint> points, float domainMin, float domainMax)
    {
        double domainSpan = Math.Max(0.5, domainMax - domainMin);
        var spans = new List<WinGraphActSpan>(3);

        for (int act = 1; act <= 3; act++)
        {
            double? minN = null;
            double? maxN = null;
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i].Act != act) continue;
                double n = points[i].DataNorm;
                if (!minN.HasValue || n < minN.Value) minN = n;
                if (!maxN.HasValue || n > maxN.Value) maxN = n;
            }

            if (minN.HasValue && maxN.HasValue)
            {
                spans.Add(new WinGraphActSpan(act, minN.Value, maxN.Value, FormatRomanActShort(act), hasData: true));
            }
            else
            {
                int fStart = (act - 1) * 17 + 1;
                int fEnd = act * 17;
                double ns = Math.Clamp((fStart - domainMin) / domainSpan, 0.0, 1.0);
                double ne = Math.Clamp((fEnd - domainMin) / domainSpan, 0.0, 1.0);
                spans.Add(new WinGraphActSpan(act, ns, ne, FormatRomanActShort(act), hasData: false));
            }
        }

        // Expand adjacent bands seamlessly halfway between real Act endpoints for crisp vertical stripes.
        for (int i = 0; i < spans.Count - 1; i++)
        {
            if (spans[i].HasData && spans[i + 1].HasData)
            {
                double mid = (spans[i].EndNorm + spans[i + 1].StartNorm) * 0.5;
                spans[i] = new WinGraphActSpan(spans[i].Act, i == 0 ? 0.0 : spans[i].StartNorm, mid, spans[i].Label, true);
                spans[i + 1] = new WinGraphActSpan(spans[i + 1].Act, mid, i + 1 == spans.Count - 1 ? 1.0 : spans[i + 1].EndNorm, spans[i + 1].Label, true);
            }
        }

        return spans.ToArray();
    }

    private static List<WinGraphSeatSeries> BuildSeatSeries(
        FumbleCardPayload payload,
        IReadOnlyList<string?>? partyOverride,
        IReadOnlyList<RawSample> raw)
    {
        if (payload.IsSolo)
        {
            return new List<WinGraphSeatSeries>(0);
        }

        var wpas = payload.SeatWpas ?? new List<FumbleWpaBar>();
        int maxSeat = wpas.Count > 0 ? wpas.Max(w => w.Seat) : -1;
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].ActorSeat > maxSeat && raw[i].ActorSeat < 16) maxSeat = raw[i].ActorSeat;
        }
        int partyLen = Math.Max(maxSeat + 1, partyOverride?.Count ?? 0);
        if (partyLen <= 0) return new List<WinGraphSeatSeries>(0);

        string[] party = new string[partyLen];
        for (int i = 0; i < partyLen; i++) party[i] = "";
        if (partyOverride != null)
        {
            for (int i = 0; i < partyOverride.Count && i < partyLen; i++)
            {
                party[i] = partyOverride[i] ?? "";
            }
        }
        for (int i = 0; i < wpas.Count; i++)
        {
            int s = wpas[i].Seat;
            if (s >= 0 && s < partyLen && string.IsNullOrWhiteSpace(party[s]))
            {
                party[s] = wpas[i].CharacterId ?? "";
            }
        }

        SeatColor[] palette = SeatColorPalette.AssignAll(party);
        var result = new List<WinGraphSeatSeries>();

        if (wpas.Count > 0)
        {
            foreach (FumbleWpaBar w in wpas.OrderBy(x => x.Seat))
            {
                SeatRgb rgb = w.Seat >= 0 && w.Seat < palette.Length
                    ? palette[w.Seat].Ui
                    : SeatColorPalette.CanonicalFor(w.CharacterId).Ui;
                result.Add(new WinGraphSeatSeries
                {
                    Seat = w.Seat,
                    DisplayName = string.IsNullOrWhiteSpace(w.DisplayName) ? $"Seat {w.Seat + 1}" : w.DisplayName.Trim(),
                    CharacterId = w.CharacterId ?? "",
                    IsAi = w.IsAi,
                    WpaDelta = SafeFinite(w.WpaDelta),
                    ColorRgb = rgb,
                    PinCount = 0,
                });
            }
        }
        else
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < raw.Count; i++)
            {
                int s = raw[i].ActorSeat;
                if (s < 0 || !seen.Add(s)) continue;
                SeatRgb rgb = s < palette.Length ? palette[s].Ui : SeatColorPalette.CanonicalFor(party[s]).Ui;
                result.Add(new WinGraphSeatSeries
                {
                    Seat = s,
                    DisplayName = !string.IsNullOrWhiteSpace(raw[i].ActorName) ? raw[i].ActorName : $"Seat {s + 1}",
                    CharacterId = s < party.Length ? party[s] : "",
                    IsAi = s > 0,
                    WpaDelta = 0f,
                    ColorRgb = rgb,
                    PinCount = 0,
                });
            }
            result.Sort((a, b) => a.Seat.CompareTo(b.Seat));
        }

        return result;
    }

    private static int FindBestMatchingSampleForMoment(List<RawSample> raw, int mFloor, float mAfter, float mDelta)
    {
        int bestIdx = -1;
        float bestErr = float.MaxValue;
        for (int i = 0; i < raw.Count; i++)
        {
            if (raw[i].Floor != mFloor) continue;
            if (raw[i].LinkedMomentIndex >= 0) continue; // Don't overwrite an already-linked moment!
            float err = MathF.Abs(raw[i].WinProbAfter - mAfter) + MathF.Abs(raw[i].DeltaPwin - mDelta) * 0.6f;
            if (err < bestErr)
            {
                bestErr = err;
                bestIdx = i;
            }
        }
        return bestIdx >= 0 && bestErr <= 0.25f ? bestIdx : -1;
    }

    private static int ResolveMomentSeat(FumbleMomentCard m, FumbleCardPayload payload)
    {
        if (payload.IsSolo) return 0;
        if (m.IsBotReceiptMoment && !string.IsNullOrWhiteSpace(m.OffendingBotName) && payload.SeatWpas != null)
        {
            for (int i = 0; i < payload.SeatWpas.Count; i++)
            {
                FumbleWpaBar w = payload.SeatWpas[i];
                if (w.IsAi && w.DisplayName.Contains(m.OffendingBotName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return w.Seat;
                }
            }
            FumbleWpaBar? firstAi = payload.SeatWpas.FirstOrDefault(w => w.IsAi);
            if (firstAi != null) return firstAi.Seat;
        }
        return 0;
    }

    private static WinGraphPointKind ClassifyKind(string? tag, float deltaPwin, int actorSeat, bool isSolo, bool isNotableFlag)
    {
        string t = (tag ?? "").Trim().ToLowerInvariant();
        if (t == "victory") return WinGraphPointKind.Victory;
        if (t == "defeat") return WinGraphPointKind.Defeat;
        if (t == "manual_clip" || t == "manualclip") return WinGraphPointKind.ManualClip;
        if (t == "bot_throw") return isSolo ? WinGraphPointKind.Fumble : WinGraphPointKind.BotThrow;
        if (t == "fumble") return WinGraphPointKind.Fumble;
        if (t == "clutch") return WinGraphPointKind.Clutch;

        if (!isSolo && actorSeat > 0 && deltaPwin <= FilmRoomAccumulator.BotCrimeThresholdPp / 100f)
            return WinGraphPointKind.BotThrow;
        if (deltaPwin <= SteepDropThreshold)
            return WinGraphPointKind.Fumble;
        if (deltaPwin >= FilmRoomAccumulator.ClutchThresholdPp / 100f)
            return WinGraphPointKind.Clutch;
        if (isNotableFlag && deltaPwin < -0.08f)
            return !isSolo && actorSeat > 0 ? WinGraphPointKind.BotThrow : WinGraphPointKind.Fumble;
        return WinGraphPointKind.Normal;
    }

    private static WinGraphPointKind ClassifyMomentKind(FumbleMomentCard m, bool isSolo)
    {
        if (m.IsManualClip) return WinGraphPointKind.ManualClip;
        if (!isSolo && m.IsBotReceiptMoment) return WinGraphPointKind.BotThrow;
        if (string.Equals(m.MomentKind, "Clutch", StringComparison.OrdinalIgnoreCase) || m.DeltaPwin >= 0.08f)
            return WinGraphPointKind.Clutch;
        return WinGraphPointKind.Fumble;
    }

    private static string BuildShortCallout(WinGraphPointKind kind, float deltaPwin, int floor)
    {
        string d = FumbleCardFileHelper.FormatSignedPercent(deltaPwin, MathF.Abs(deltaPwin) < 0.1f ? 1 : 0);
        return kind switch
        {
            WinGraphPointKind.BotThrow => $"BOT {d} (F{floor})",
            WinGraphPointKind.Clutch => $"CLUTCH {d} (F{floor})",
            WinGraphPointKind.ManualClip => $"CLIP (F{floor})",
            WinGraphPointKind.Victory => "100% WIN",
            WinGraphPointKind.Defeat => "DEFEAT",
            _ => $"{d} (F{floor})",
        };
    }

    private static int InferActFromFloor(int floor) =>
        floor <= 17 ? 1 : (floor <= 34 ? 2 : 3);

    private static string FormatRomanActShort(int act) => act switch
    {
        1 => "ACT I",
        2 => "ACT II",
        3 => "ACT III",
        _ => $"ACT {Math.Max(1, act)}",
    };

    private static WinGraphViewport ClampPreservingSpan(double start, double end, double span)
    {
        double w = Math.Clamp(span, 0.01, 1.0);
        if (w >= 0.9995) return WinGraphViewport.Full;
        double s = start;
        double e = end;
        if (s < 0.0)
        {
            s = 0.0;
            e = w;
        }
        if (e > 1.0)
        {
            e = 1.0;
            s = Math.Max(0.0, 1.0 - w);
        }
        return new WinGraphViewport(s, e);
    }

    private static float SafeFinite(float v) => float.IsFinite(v) ? v : 0f;
    private static float Clamp01(float v) => !float.IsFinite(v) ? 0f : (v < 0f ? 0f : (v > 1f ? 1f : v));
    private static double Clamp01Finite(double v) => !double.IsFinite(v) ? 0.5 : Math.Clamp(v, 0.0, 1.0);

    private sealed class RawSample
    {
        public int Seq;
        public int Floor;
        public int Act;
        public int Turn;
        public float FloorCoord;
        public float WinProbBefore;
        public float WinProbAfter;
        public float DeltaPwin;
        public int ActorSeat;
        public string ActorName = "";
        public string RoomOrEncounter = "";
        public string PlayedSummary = "";
        public string GmPickSummary = "";
        public string GroundedWhy = "";
        public string CalloutLabel = "";
        public WinGraphPointKind Kind;
        public int LinkedMomentIndex;
        public bool IsNotableFlag;
    }
}
