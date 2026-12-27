using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.FilmRoom;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class InteractiveWinGraphTests
{
    private static FumbleCardPayload BuildDenseRun(int floorCount, bool isSolo = true, bool isVictory = true)
    {
        var pts = new List<FumbleSparkPoint>(floorCount);
        for (int f = 1; f <= floorCount; f++)
        {
            int act = f <= 17 ? 1 : (f <= 34 ? 2 : 3);
            float p = f == 24
                ? 0.28f
                : (f == 14 ? 0.81f : Math.Clamp(0.50f + MathF.Sin(f * 0.25f) * 0.15f, 0.05f, 0.95f));
            float delta = f == 24 ? -0.38f : (f == 14 ? +0.26f : 0.02f);
            string tag = f == 24 ? (isSolo ? "fumble" : "bot_throw") : (f == 14 ? "clutch" : "");
            int seat = isSolo ? 0 : (f == 24 ? 1 : 0);
            pts.Add(new FumbleSparkPoint(f, act, p, delta, seat, tag, tag == "" ? "" : $"{tag} F{f}"));
        }

        var payload = new FumbleCardPayload
        {
            Seed = "TEST-51F",
            IsSolo = isSolo,
            IsVictory = isVictory,
            Act = floorCount <= 17 ? 1 : (floorCount <= 34 ? 2 : 3),
            FinalFloor = floorCount,
            SquadSize = isSolo ? 1 : 3,
            HostDisplayName = "You",
            HostCharacterId = "IRONCLAD",
            Trajectory = pts,
            Moments = new List<FumbleMomentCard>(),
            SeatWpas = isSolo
                ? new List<FumbleWpaBar>()
                : new List<FumbleWpaBar>
                {
                    new FumbleWpaBar { Seat = 0, DisplayName = "You", CharacterId = "IRONCLAD", IsAi = false, WpaDelta = +0.32f },
                    new FumbleWpaBar { Seat = 1, DisplayName = "Stargazer", CharacterId = "REGENT", IsAi = true, WpaDelta = -0.28f },
                    new FumbleWpaBar { Seat = 2, DisplayName = "Gus", CharacterId = "SILENT", IsAi = true, WpaDelta = +0.11f },
                },
        };

        if (floorCount >= 24)
        {
            payload.Moments.Add(new FumbleMomentCard
            {
                MomentKind = isSolo ? "Fumble" : "BotCrime",
                Act = 2,
                Floor = 24,
                Turn = 3,
                EncounterName = "Nibbit",
                WinProbBefore = 0.66f,
                WinProbAfter = 0.28f,
                PlayedSummary = "Strike",
                GmPickSummary = "Defend + Bash",
                GroundedWhy = "Missed lethal block.",
                OffendingBotName = isSolo ? null : "Stargazer",
            });
        }
        return payload;
    }

    // =========================================================================
    //  1. Cursor-Anchored Zoom Math & Safety Invariants
    // =========================================================================
    [Theory]
    [InlineData(0.25, 0.78)]
    [InlineData(0.50, 0.78)]
    [InlineData(0.73, 0.60)]
    [InlineData(0.40, 1.35)]
    public void ZoomAtNormalizedX_PreservesCursorDataX_WhenAwayFromBounds(double cursorInView, double factor)
    {
        var initial = new WinGraphViewport(0.20, 0.80);
        double beforeDataX = initial.Start + cursorInView * initial.Span;

        WinGraphViewport zoomed = InteractiveWinGraphMath.ZoomAtNormalizedX(initial, cursorInView, factor, minSpan: 0.05);
        double afterDataX = zoomed.Start + cursorInView * zoomed.Span;

        Assert.True(double.IsFinite(zoomed.Start) && double.IsFinite(zoomed.End));
        Assert.InRange(zoomed.Start, 0.0, 1.0);
        Assert.InRange(zoomed.End, zoomed.Start, 1.0);
        Assert.InRange(zoomed.Span, 0.05 - 1e-9, 1.0 + 1e-9);
        Assert.True(Math.Abs(afterDataX - beforeDataX) < 1e-6, $"Expected anchored dataX={beforeDataX}, got {afterDataX}");
    }

    [Fact]
    public void ZoomAtNormalizedX_ClampsToMinSpanAndFull_WithZeroNaN()
    {
        double minSpan = InteractiveWinGraphMath.ComputeMinSpan(51);
        var vp = WinGraphViewport.Full;
        for (int i = 0; i < 40; i++)
        {
            vp = InteractiveWinGraphMath.ZoomAtNormalizedX(vp, 0.62, 0.75, minSpan);
        }
        Assert.True(Math.Abs(vp.Span - minSpan) < 1e-6);
        Assert.InRange(vp.Start, 0.0, 1.0 - minSpan + 1e-9);
        Assert.InRange(vp.End, minSpan - 1e-9, 1.0);

        for (int i = 0; i < 40; i++)
        {
            vp = InteractiveWinGraphMath.ZoomAtNormalizedX(vp, 0.1, 1.35, minSpan);
        }
        Assert.True(vp.IsFull);

        // Non-finite inputs never produce NaN/Inf
        var safe = InteractiveWinGraphMath.ZoomAtNormalizedX(vp, double.NaN, double.PositiveInfinity, double.NaN);
        Assert.True(double.IsFinite(safe.Start) && double.IsFinite(safe.End) && safe.Span > 0.0);
    }

    [Fact]
    public void ZoomAtNormalizedX_TinySeries_StaysFull()
    {
        Assert.Equal(1.0, InteractiveWinGraphMath.ComputeMinSpan(0));
        Assert.Equal(1.0, InteractiveWinGraphMath.ComputeMinSpan(1));
        Assert.Equal(1.0, InteractiveWinGraphMath.ComputeMinSpan(3));
        Assert.True(InteractiveWinGraphMath.ComputeMinSpan(51) <= 0.06);

        var zoomed = InteractiveWinGraphMath.ZoomAtNormalizedX(WinGraphViewport.Full, 0.5, 0.5, InteractiveWinGraphMath.ComputeMinSpan(2));
        Assert.True(zoomed.IsFull);
    }

    // =========================================================================
    //  2. Horizontal Pan & Minimap Scrub Clamping
    // =========================================================================
    [Fact]
    public void PanByDeltaNormalized_PreservesSpan_AndClampsToDomainEdges()
    {
        var vp = new WinGraphViewport(0.30, 0.60);
        var right = InteractiveWinGraphMath.PanByDeltaNormalized(vp, +0.90);
        Assert.True(Math.Abs(right.Span - 0.30) < 1e-9);
        Assert.True(Math.Abs(right.End - 1.0) < 1e-9);
        Assert.True(Math.Abs(right.Start - 0.70) < 1e-9);

        var left = InteractiveWinGraphMath.PanByDeltaNormalized(vp, -0.90);
        Assert.True(Math.Abs(left.Span - 0.30) < 1e-9);
        Assert.True(Math.Abs(left.Start - 0.0) < 1e-9);
        Assert.True(Math.Abs(left.End - 0.30) < 1e-9);

        var unchanged = InteractiveWinGraphMath.PanByDeltaNormalized(vp, double.NaN);
        Assert.Equal(vp, unchanged);
    }

    [Fact]
    public void MinimapHitTest_DetectsHandlesMoveAndJump()
    {
        var vp = new WinGraphViewport(0.25, 0.55); // bar [10, 410], window [110, 230]
        Assert.Equal(WinGraphMinimapDragMode.ResizeLeft, InteractiveWinGraphMath.HitTestMinimapMode(110f, 10f, 400f, vp));
        Assert.Equal(WinGraphMinimapDragMode.ResizeRight, InteractiveWinGraphMath.HitTestMinimapMode(230f, 10f, 400f, vp));
        Assert.Equal(WinGraphMinimapDragMode.MoveWindow, InteractiveWinGraphMath.HitTestMinimapMode(170f, 10f, 400f, vp));
        Assert.Equal(WinGraphMinimapDragMode.JumpToClick, InteractiveWinGraphMath.HitTestMinimapMode(360f, 10f, 400f, vp));

        var resized = InteractiveWinGraphMath.SetViewportFromMinimapBounds(0.49, 0.51, minSpan: 0.12, anchorRight: true);
        Assert.True(Math.Abs(resized.Span - 0.12) < 1e-9);
        Assert.True(Math.Abs(resized.End - 0.51) < 1e-9);
    }

    // =========================================================================
    //  3. Presets Across 1-Floor, 15-Floor & 51-Floor Runs
    // =========================================================================
    [Fact]
    public void Presets_Handle1Floor_15Floor_And51FloorRuns()
    {
        // 1-floor early death
        var oneFloorPayload = new FumbleCardPayload
        {
            IsSolo = true,
            IsVictory = false,
            Act = 1,
            FinalFloor = 1,
            Trajectory = new List<FumbleSparkPoint> { new FumbleSparkPoint(1, 1, 0.0f, -0.5f, 0, "defeat", "DEFEAT") },
        };
        WinGraphDataset ds1 = InteractiveWinGraphMath.BuildDataset(oneFloorPayload);
        Assert.Single(ds1.Points);
        Assert.True(double.IsFinite(ds1.Points[0].DataNorm));
        Assert.True(InteractiveWinGraphMath.ComputePresetViewport(ds1, WinGraphPreset.Act1).IsFull);
        Assert.False(InteractiveWinGraphMath.PresetHasData(ds1, WinGraphPreset.Act2));
        Assert.False(InteractiveWinGraphMath.PresetHasData(ds1, WinGraphPreset.Act3));
        Assert.Equal("F1", InteractiveWinGraphMath.FormatZoomBadge(ds1, WinGraphViewport.Full));

        // 15-floor Act 1 run
        WinGraphDataset ds15 = InteractiveWinGraphMath.BuildDataset(BuildDenseRun(15, isSolo: true, isVictory: false));
        Assert.True(InteractiveWinGraphMath.PresetHasData(ds15, WinGraphPreset.Act1));
        Assert.False(InteractiveWinGraphMath.PresetHasData(ds15, WinGraphPreset.Act2));
        Assert.False(InteractiveWinGraphMath.PresetHasData(ds15, WinGraphPreset.Act3));
        Assert.True(InteractiveWinGraphMath.ComputePresetViewport(ds15, WinGraphPreset.Act2).IsFull);

        // 51-floor full run
        WinGraphDataset ds51 = InteractiveWinGraphMath.BuildDataset(BuildDenseRun(51, isSolo: false, isVictory: true));
        Assert.Equal(51, ds51.Points.Count);
        Assert.Equal(3, ds51.Seats.Count);
        Assert.True(InteractiveWinGraphMath.PresetHasData(ds51, WinGraphPreset.Act1));
        Assert.True(InteractiveWinGraphMath.PresetHasData(ds51, WinGraphPreset.Act2));
        Assert.True(InteractiveWinGraphMath.PresetHasData(ds51, WinGraphPreset.Act3));
        Assert.True(InteractiveWinGraphMath.PresetHasData(ds51, WinGraphPreset.WorstBlunder));

        WinGraphViewport act1 = InteractiveWinGraphMath.ComputePresetViewport(ds51, WinGraphPreset.Act1);
        WinGraphViewport act2 = InteractiveWinGraphMath.ComputePresetViewport(ds51, WinGraphPreset.Act2);
        WinGraphViewport act3 = InteractiveWinGraphMath.ComputePresetViewport(ds51, WinGraphPreset.Act3);
        Assert.True(act1.Start < 0.05 && act1.End < 0.45);
        Assert.True(act2.Start > 0.25 && act2.End < 0.78);
        Assert.True(act3.Start > 0.58 && act3.End > 0.95);

        WinGraphViewport blunder = InteractiveWinGraphMath.ComputePresetViewport(ds51, WinGraphPreset.WorstBlunder);
        double f24Norm = ds51.Points[ds51.WorstBlunderIndex].DataNorm;
        Assert.Equal(24, ds51.Points[ds51.WorstBlunderIndex].Floor);
        Assert.InRange(f24Norm, blunder.Start, blunder.End);
        Assert.True(blunder.Span < 0.45);

        WinGraphViewport reset = InteractiveWinGraphMath.ComputePresetViewport(ds51, WinGraphPreset.Reset);
        Assert.True(reset.IsFull);
    }

    [Fact]
    public void EmptyAndNullPayload_DegradeGracefullyWithZeroNaN()
    {
        WinGraphDataset empty = InteractiveWinGraphMath.BuildDataset(null);
        Assert.Empty(empty.Points);
        Assert.Equal("NO DATA", InteractiveWinGraphMath.FormatZoomBadge(empty, WinGraphViewport.Full));
        Assert.Equal(-1, InteractiveWinGraphMath.FindNearestPointIndex(empty, WinGraphViewport.Full, new WinGraphRect(0, 0, 500, 200), 200, 100));
        Assert.Equal(-1, InteractiveWinGraphMath.HitTestPinIndex(empty, WinGraphViewport.Full, new WinGraphRect(0, 0, 500, 200), 200, 100));
        Assert.Empty(InteractiveWinGraphMath.ComputeNiceXGridTicks(empty, WinGraphViewport.Full));
    }

    [Fact]
    public void SameFloorDecisions_SpreadMonotonicallyAndEnrichFromLiveSummary()
    {
        var summary = new FilmRoomRunSummary
        {
            IsSolo = true,
            IsVictory = false,
            SeedString = "LIVE-123",
            FinalAct = 1,
            FinalFloor = 4,
            Sparkline = new List<FilmRoomPwinPoint>
            {
                new FilmRoomPwinPoint { Act = 1, Floor = 2, PwinPct = 62f, PwinBeforePct = 55f, DeltaPp = +7f, RoomKind = "Combat", PlayedLabel = "Bash", GmPickLabel = "Bash" },
                new FilmRoomPwinPoint { Act = 1, Floor = 2, PwinPct = 35f, PwinBeforePct = 62f, DeltaPp = -27f, RoomKind = "Combat", PlayedLabel = "Strike", GmPickLabel = "Defend", WhyText = "Took unblocked damage", IsNotable = true },
                new FilmRoomPwinPoint { Act = 1, Floor = 2, PwinPct = 40f, PwinBeforePct = 35f, DeltaPp = +5f, RoomKind = "Combat", PlayedLabel = "Shrug", GmPickLabel = "Shrug" },
                new FilmRoomPwinPoint { Act = 1, Floor = 3, PwinPct = 48f, PwinBeforePct = 40f, DeltaPp = +8f, RoomKind = "Rest" },
            },
        };
        var payload = FilmRoomBridge.ToCardPayloadPure(summary);
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(payload, matchingSummary: summary);

        Assert.True(ds.Points.Count >= 4);
        Assert.True(ds.Points[0].DataNorm < ds.Points[1].DataNorm);
        Assert.True(ds.Points[1].DataNorm < ds.Points[2].DataNorm);
        Assert.Equal("Strike", ds.Points[1].PlayedSummary);
        Assert.Equal("Defend", ds.Points[1].GmPickSummary);
        Assert.Equal("Combat", ds.Points[1].RoomOrEncounter);
        Assert.Equal(WinGraphPointKind.Fumble, ds.Points[1].Kind);
    }

    // =========================================================================
    //  4. Crosshair Hit-Testing, Blunder Pin Selection & Seat Filter
    // =========================================================================
    [Fact]
    public void CrosshairHitTest_AndPinSelection_RespectSeatFilter()
    {
        var payload = BuildDenseRun(51, isSolo: false, isVictory: true);
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(payload);
        var plot = new WinGraphRect(50f, 20f, 700f, 260f);
        var vp = WinGraphViewport.Full;

        WinGraphPoint f24 = ds.Points.First(p => p.Floor == 24);
        (float px, float py) = InteractiveWinGraphMath.ProjectPoint(f24.DataNorm, f24.WinProbAfter, vp, plot);

        Assert.Equal(f24.Index, InteractiveWinGraphMath.FindNearestPointIndex(ds, vp, plot, px + 3f, py - 20f));
        Assert.Equal(f24.Index, InteractiveWinGraphMath.HitTestPinIndex(ds, vp, plot, px + 6f, py - 6f, hitRadiusPx: 15f, seatFilter: -1));
        Assert.Equal(f24.Index, InteractiveWinGraphMath.HitTestPinIndex(ds, vp, plot, px, py, hitRadiusPx: 15f, seatFilter: 1));
        Assert.Equal(-1, InteractiveWinGraphMath.HitTestPinIndex(ds, vp, plot, px, py, hitRadiusPx: 15f, seatFilter: 0));
        Assert.Equal(0, f24.LinkedMomentIndex);
    }

    [Fact]
    public void CoopSeatPalette_AssignsDistinctColorsPerSeat()
    {
        var payload = BuildDenseRun(40, isSolo: false, isVictory: false);
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(payload);
        Assert.Equal(3, ds.Seats.Count);
        Assert.Equal(3, ds.Seats.Select(s => s.ColorRgb.Hex).Distinct().Count());
    }

    // =========================================================================
    //  5. Tooltip Clamping & Game Over Bottom Clearance (>= 92px!)
    // =========================================================================
    [Fact]
    public void TooltipRect_IsAlwaysClampedInsidePlotBounds()
    {
        var bounds = new WinGraphRect(50f, 24f, 600f, 260f);

        // Right edge anchor flips cleanly inside left of right edge
        WinGraphRect rightEdge = InteractiveWinGraphMath.ComputeTooltipRect(bounds.Right - 2f, bounds.Y + 5f, 240f, 96f, bounds, pad: 8f);
        Assert.True(rightEdge.X >= bounds.X + 8f);
        Assert.True(rightEdge.Right <= bounds.Right - 8f);
        Assert.True(rightEdge.Y >= bounds.Y + 8f);
        Assert.True(rightEdge.Bottom <= bounds.Bottom - 8f);

        // Bottom-left edge anchor never clips below or left
        WinGraphRect bottomLeft = InteractiveWinGraphMath.ComputeTooltipRect(bounds.X + 2f, bounds.Bottom - 2f, 240f, 108f, bounds, pad: 8f);
        Assert.True(bottomLeft.X >= bounds.X + 8f);
        Assert.True(bottomLeft.Right <= bounds.Right - 8f);
        Assert.True(bottomLeft.Y >= bounds.Y + 8f);
        Assert.True(bottomLeft.Bottom <= bounds.Bottom - 8f);
    }

    [Theory]
    [InlineData(1280f, 720f, 0.85f)]
    [InlineData(1280f, 800f, 0.90f)]
    [InlineData(1920f, 1080f, 1.00f)]
    [InlineData(2560f, 1440f, 1.25f)]
    [InlineData(3840f, 2160f, 1.65f)]
    public void OverlayLayoutBudget_GuaranteesBottomClearanceAcrossResolutions(float vw, float vh, float scale)
    {
        foreach (bool expanded in new[] { false, true })
        {
            foreach (bool onSuperlatives in new[] { false, true })
            {
                OverlayGraphBudget budget = InteractiveWinGraphMath.ComputeOverlayLayoutBudget(vw, vh, scale, expanded, onSuperlatives);
                Assert.True(budget.BottomClearanceReserve >= 92f);
                Assert.True(budget.ModalWidth <= vw - 20f);
                Assert.True(budget.ChartHeight >= 150f);

                (float _, float y) = EndGameRecapReopenHelper.ComputeModalPosition(vw, vh, budget.ModalWidth, budget.ModalMaxHeight, scale);
                float bottomClearance = vh - (y + budget.ModalMaxHeight);
                Assert.True(bottomClearance >= 92f - 0.5f,
                    $"vw={vw} vh={vh} s={scale} expanded={expanded} sup={onSuperlatives}: bottomClearance={bottomClearance:0.0}px < 92px");
            }
        }
    }

    [Fact]
    public void NiceXGridTicks_AdaptTightlyWhenZoomed()
    {
        WinGraphDataset ds = InteractiveWinGraphMath.BuildDataset(BuildDenseRun(51));
        var fullTicks = InteractiveWinGraphMath.ComputeNiceXGridTicks(ds, WinGraphViewport.Full, maxTicks: 8);
        var zoomedVp = InteractiveWinGraphMath.ComputeFocusViewportForFloor(ds, 24, windowFloors: 6.0);
        var zoomedTicks = InteractiveWinGraphMath.ComputeNiceXGridTicks(ds, zoomedVp, maxTicks: 8);

        Assert.True(fullTicks.Count >= 3);
        Assert.True(zoomedTicks.Count >= 3);
        Assert.Contains(zoomedTicks, t => t.Floor == 24);
        Assert.True(zoomedTicks[1].Floor - zoomedTicks[0].Floor <= fullTicks[1].Floor - fullTicks[0].Floor);
    }
}
