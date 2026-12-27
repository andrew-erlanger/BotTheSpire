using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.Telemetry;
using BotTheSpire.Ui;

namespace BotTheSpire.Driver;

/// <summary>
/// J7.5 — QuickDraw Sketch-CNN Integration, Strict Parchment Clamping, Paired Visual Responses,
/// Room-of-Interest Contextual Doodles &amp; Idle Bot-to-Bot Marginalia Escalation (Beats 1–4):
///   1. Computes exact parchment scroll safe bounds in <see cref="NMapDrawings"/> local space from
///      <see cref="NMapScreen"/>'s painted <see cref="NMapBg"/> (<c>_mapTop</c>/<c>_mapMid</c>/<c>_mapBot</c>)
///      inset from the frayed scroll edges, intersected with ActMap <see cref="MapPoint"/> column bounds
///      and clear of <c>_mapLegend</c>, <c>_drawingTools</c>, and <see cref="MapColorLegendOverlay"/>.
///   2. Runs Pure-C# <see cref="SketchClassifier"/> on multi-stroke human <see cref="MapStrokeIntent.ArtisticDoodle"/>
///      clusters and responds with paired QuickDraw drawings (strictly clamped inside the parchment!)
///      plus dry Spire-flavored banter.
///   3. Plans 1–2 crisp QuickDraw room-of-interest icons in the open parchment margin beside notable
///      upcoming rooms (skull/campfire on Burning Elites, diamond/crown on rich Shops/Boss,
///      coffee cup/moon on Campfires when hurt, sword/lightning on Tryhard Elites).
///   4. When the human idles on <see cref="NMapScreen"/> (&gt;= 7s), runs a clean 2–4 beat bot-to-bot
///      marginalia exchange strictly inside the visible parchment scroll:
///        - Beat 1 (7s): Bot A sketches a QuickDraw doodle.
///        - Beat 2 (~11s): Bot B runs <see cref="SketchClassifier"/>, comments &amp; adds a crown/campfire/'X'.
///        - Beat 3 (&gt;= 17s): If Bot B 'X'd it, Bot A petty-draws a second copy ("don't touch my art");
///          if Bot B crowned it, Bot C draws a rival doodle on the opposite parchment margin ("watch a real artist").
///        - Beat 4 (cap): Crisp 1-line closing verdict, zero extra ink.
///      Immediately cancels on ANY human draw, drag, scroll, click, or map vote!
/// </summary>
public static class MapIdleDoodler
{
    public const ulong IdleTriggerDelayMs = 7_000UL;
    public const ulong IdleEscalationDelayMs = 17_000UL;
    public const ulong IdleBeat3PostBeat2GapMs = 4_500UL;
    public const ulong IdleBeat4ClosingDelayMs = 750UL;

    /// <summary>Returns true if idle marginalia doodling is enabled at <paramref name="insanityLevel"/> (disabled at 1 Quiet).</summary>
    public static bool IsIdleDoodlingAllowed(int insanityLevel) =>
        Config.NormalizeBotInsanityLevel(insanityLevel) >= 2;

    /// <summary>Scales initial map-idle delay: L1=disabled, L2=9s, L3=7s, L4=5s, L5=3.5s.</summary>
    public static ulong GetIdleTriggerDelayMs(int insanityLevel) => Config.NormalizeBotInsanityLevel(insanityLevel) switch
    {
        1 => ulong.MaxValue,
        2 => 9_000UL,
        3 => 7_000UL,
        4 => 5_000UL,
        _ => 3_500UL,
    };

    /// <summary>Scales Beat 3 escalation idle threshold: L3=17s, L4=12s, L5=9s.</summary>
    public static ulong GetIdleEscalationDelayMs(int insanityLevel) => Config.NormalizeBotInsanityLevel(insanityLevel) switch
    {
        <= 2 => ulong.MaxValue,
        3 => 17_000UL,
        4 => 12_000UL,
        _ => 9_000UL,
    };

    /// <summary>Scales Beat 2 -> Beat 3 gap cleanly by insanity level.</summary>
    public static ulong GetIdleBeat3GapMs(int insanityLevel) => Config.NormalizeBotInsanityLevel(insanityLevel) switch
    {
        <= 2 => ulong.MaxValue,
        3 => 4_500UL,
        4 => 4_000UL,
        _ => 3_200UL,
    };

    /// <summary>Scales per-floor idle beat cap: L1=0, L2=2, L3=4, L4=8, L5=14.</summary>
    public static int GetIdleBeatCap(int insanityLevel) => Config.NormalizeBotInsanityLevel(insanityLevel) switch
    {
        1 => 0,
        2 => 2,
        3 => 4,
        4 => 8,
        _ => 14,
    };

    /// <summary>Scales continuous idle loop cadence for L4 (~7s) &amp; L5 (~5.5s).</summary>
    public static ulong GetIdleLoopIntervalMs(int insanityLevel) => Config.NormalizeBotInsanityLevel(insanityLevel) switch
    {
        >= 5 => 5_500UL,
        4 => 7_000UL,
        _ => 9_000UL,
    };

    public const float HumanSketchConfidenceThreshold = 0.62f;
    public const float HumanSketchMarginRatio = 2.20f;
    public const float HumanSketchHedgedThreshold = 0.42f;
    public const float BotWatchConfidenceThreshold = 0.45f;
    public const float DefacementOverlapThreshold = 0.38f;
    public const float CollaborationProximityPx = 90f;
    private const ulong BotBWatchReactionDelayMs = 550UL;

    public enum SketchConfidenceTier
    {
        Abstract,
        Hedged,
        Confident,
    }

    public enum HumanBotDoodleInteractionKind
    {
        None,
        Defaced,
        AddedTo,
    }

    public sealed class BotDrawnRecord
    {
        public int Seat { get; init; }
        public ulong BotPeerId { get; init; }
        public string Label { get; init; } = "";
        public Rect2 Bounds { get; init; }
        public Vector2 Centroid { get; init; }
        public List<Vector2> StrokePoints { get; init; } = new List<Vector2>();
        public ulong CreatedAtMs { get; init; }
        public bool WasDefaced { get; set; }
        public bool WasAddedTo { get; set; }
    }

    public readonly struct HumanBotDoodleInteraction
    {
        public HumanBotDoodleInteractionKind Kind { get; init; }
        public BotDrawnRecord? Target { get; init; }
        public string Style { get; init; } // "X_SCRIBBLE" | "OVERDRAW" (for Defaced)
        public int OverlapPct { get; init; } // 0..100 (for Defaced)
        public string Position { get; init; } // "above" | "beside" | "below" (for AddedTo)
        public bool IsMatch => Kind != HumanBotDoodleInteractionKind.None && Target != null;
    }

    // Parchment scroll edge insets (keeps strokes cleanly away from frayed torn scroll borders)
    private const float ParchmentInsetX = 68f;
    private const float ParchmentInsetTop = 88f;
    private const float ParchmentInsetBot = 88f;
    private const float NodeColumnFallbackPadX = 165f;
    private const float NodeColumnFallbackPadTop = 120f;
    private const float NodeColumnFallbackPadBot = 110f;

    public sealed class ParchmentBoundsInfo
    {
        public bool HasParchment { get; init; }
        public Rect2 ParchmentSafeLocal { get; init; }
        public bool HasVisibleParchment { get; init; }
        public Rect2 VisibleParchmentSafeLocal { get; init; }
        public Rect2 MapNodeBoundsLocal { get; init; }
        public bool UsedBgControl { get; init; }
        public List<(Vector2 Center, float Radius)> NodeCircles { get; init; } = new List<(Vector2, float)>(80);
        public List<Rect2> UiKeepoutsLocal { get; init; } = new List<Rect2>(4);

        public Rect2 EffectiveSafeLocal => HasVisibleParchment ? VisibleParchmentSafeLocal : ParchmentSafeLocal;
    }

    public readonly struct RoomInterestDoodleSpec
    {
        public string QuickDrawClass { get; init; }
        public MapPoint TargetNode { get; init; }
        public int AnnotatorSeat { get; init; }
        public ulong AnnotatorPeerId { get; init; }
        public string AnnotatorPersonality { get; init; }
        public string ReasonTag { get; init; }
    }

    public readonly struct PairedResponseResult
    {
        public List<BotStrokeSegment> Strokes { get; init; }
        public List<List<(float X, float Y)>> RenderedStrokesLocal { get; init; }
        public string ResponseTag { get; init; }
        public string BanterLine { get; init; }
        public Rect2 RenderedBoundsLocal { get; init; }
        public bool IsValid => Strokes != null && Strokes.Count > 0;
    }

    public sealed class IdleDoodleSession
    {
        public int Generation { get; init; }
        public int BotASeat { get; init; }
        public ulong BotAPeerId { get; init; }
        public string BotAPersonality { get; init; } = BotPersonality.Gremlin;
        public int BotBSeat { get; init; }
        public ulong BotBPeerId { get; init; }
        public string BotBPersonality { get; init; } = BotPersonality.Balanced;
        public string IntendedClass { get; init; } = "";
        public int BotASide { get; init; } // -1 left half of parchment, +1 right half
        public Rect2 DoodleBoundsLocal { get; init; }
        public List<List<(float X, float Y)>> RenderedStrokesLocal { get; init; } = new List<List<(float X, float Y)>>();
        public List<Rect2> OccupiedRects { get; init; } = new List<Rect2>(6);

        // Beat progression (1..4 max per floor)
        public int BeatStage { get; set; } = 1;
        public bool BotAFinished { get; set; }
        public ulong BotAFinishedAtMs { get; set; }
        public bool BotBReacted { get; set; }
        public string BotBFollowupTag { get; set; } = "none";
        public ulong BotBFinishedAtMs { get; set; }

        // Beat 3–4 Escalation state
        public string EscalationKind { get; set; } = ""; // "petty_redraw" or "rival_doodle"
        public int Beat3Seat { get; set; } = -1;
        public string Beat3Class { get; set; } = "";
        public List<List<(float X, float Y)>> Beat3RenderedStrokes { get; set; } = new List<List<(float X, float Y)>>();
        public bool Beat3Finished { get; set; }
        public ulong Beat3FinishedAtMs { get; set; }
        public bool Aborted { get; set; }
    }

    // =========================================================================
    //  0. Strict Map Parchment Scroll Bounds (ZERO Strokes Off the Paper!)
    // =========================================================================

    /// <summary>
    /// Computes exact parchment scroll safe bounds in <see cref="NMapDrawings"/> local coordinates:
    ///   - Primary: derived from <see cref="NMapScreen"/>'s painted <see cref="NMapBg"/> controls
    ///     (<c>_mapTop</c>/<c>_mapMid</c>/<c>_mapBot</c>) inset by ~68px horizontally and ~88px vertically
    ///     so strokes never touch or cross the frayed scroll edges.
    ///   - Intersected with &amp; backed up by ActMap's actual leftmost/rightmost <see cref="MapPoint"/> columns
    ///     (<c>minNodeX - 165px</c> to <c>maxNodeX + 165px</c>) so even if a background texture has
    ///     transparent side gutters, zero strokes can ever escape into the dark void.
    ///   - Strictly clamped inside the live viewport and clear of <c>_mapLegend</c>, <c>_drawingTools</c>,
    ///     <c>_backButton</c>, and <see cref="MapColorLegendOverlay"/>.
    /// </summary>
    public static ParchmentBoundsInfo ComputeParchmentSafeBounds(
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings)
    {
        var nodeCircles = new List<(Vector2 Center, float Radius)>(80);
        var uiKeepouts = new List<Rect2>(4);

        if (run?.Map == null || mapScreen == null || drawings == null
            || !GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings))
        {
            return new ParchmentBoundsInfo { HasParchment = false };
        }

        Transform2D drawInv;
        try
        {
            drawInv = drawings.GetGlobalTransform().Inverse();
        }
        catch
        {
            return new ParchmentBoundsInfo { HasParchment = false };
        }

        // 1. Project ALL ActMap nodes into NMapDrawings local space
        float minNodeX = float.MaxValue, minNodeY = float.MaxValue;
        float maxNodeX = float.MinValue, maxNodeY = float.MinValue;

        void VisitPoint(MapPoint? mp)
        {
            if (mp == null) return;
            NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, mp);
            if (ui == null || !GodotObject.IsInstanceValid(ui)) return;
            try
            {
                Transform2D ptXf = ui.GetGlobalTransform();
                Vector2 localCenter = ui.PivotOffset.LengthSquared() > 0.01f ? ui.PivotOffset : ui.Size * 0.5f;
                Vector2 c = drawInv * (ptXf * localCenter);
                if (!float.IsFinite(c.X) || !float.IsFinite(c.Y)) return;

                float halfSpan = MathF.Max(ui.Size.X, ui.Size.Y) * 0.5f;
                if (halfSpan < 20f) halfSpan = 34f;
                Vector2 edgePt = drawInv * (ptXf * (localCenter + new Vector2(halfSpan, 0f)));
                float r = Math.Clamp(c.DistanceTo(edgePt), 24f, 64f);

                nodeCircles.Add((c, r));
                if (c.X < minNodeX) minNodeX = c.X;
                if (c.Y < minNodeY) minNodeY = c.Y;
                if (c.X > maxNodeX) maxNodeX = c.X;
                if (c.Y > maxNodeY) maxNodeY = c.Y;
            }
            catch { }
        }

        try
        {
            foreach (MapPoint mp in run.Map.GetAllMapPoints()) VisitPoint(mp);
            VisitPoint(run.Map.BossMapPoint);
            VisitPoint(run.Map.SecondBossMapPoint);
            VisitPoint(run.Map.StartingMapPoint);
        }
        catch { }

        bool hasNodes = minNodeX < maxNodeX && minNodeY < maxNodeY;
        Rect2 mapNodeBounds = hasNodes
            ? new Rect2(minNodeX, minNodeY, maxNodeX - minNodeX, maxNodeY - minNodeY)
            : default;

        // 2. Measure STS2's actual painted parchment controls inside NMapBg (_mapBgContainer)
        bool hasBg = TryGetMapBgParchmentRectLocal(mapScreen, drawInv, out Rect2 bgRectLocal);
        bool usedBg = false;

        float safeLeft, safeRight, safeTop, safeBot;
        if (hasBg && bgRectLocal.Size.X > 220f && bgRectLocal.Size.Y > 220f)
        {
            usedBg = true;
            safeLeft = bgRectLocal.Position.X + ParchmentInsetX;
            safeRight = bgRectLocal.End.X - ParchmentInsetX;
            safeTop = bgRectLocal.Position.Y + ParchmentInsetTop;
            safeBot = bgRectLocal.End.Y - ParchmentInsetBot;

            // Belt-and-suspenders: if the background TextureRect includes transparent outer gutters,
            // intersect with the rock-solid ActMap node-column bounds so we NEVER draw in the dark void!
            if (hasNodes)
            {
                safeLeft = MathF.Max(safeLeft, minNodeX - NodeColumnFallbackPadX);
                safeRight = MathF.Min(safeRight, maxNodeX + NodeColumnFallbackPadX);
                safeTop = MathF.Max(safeTop, minNodeY - NodeColumnFallbackPadTop);
                safeBot = MathF.Min(safeBot, maxNodeY + NodeColumnFallbackPadBot);
            }
        }
        else if (hasNodes)
        {
            safeLeft = minNodeX - NodeColumnFallbackPadX;
            safeRight = maxNodeX + NodeColumnFallbackPadX;
            safeTop = minNodeY - NodeColumnFallbackPadTop;
            safeBot = maxNodeY + NodeColumnFallbackPadBot;
        }
        else
        {
            return new ParchmentBoundsInfo { HasParchment = false };
        }

        // 3. Collect live UI keepout rects in NMapDrawings local space (_mapLegend, _drawingTools, _backButton, MapColorLegendOverlay)
        float mapCenterX = hasNodes ? mapNodeBounds.GetCenter().X : 0.5f * (safeLeft + safeRight);

        if (TryGetControlRectLocal(mapScreen._mapLegend, drawInv, out Rect2 legendLocal))
        {
            uiKeepouts.Add(legendLocal);
            // If native Map Legend sits on the right side and intrudes into the parchment, keep rightSafe clear of it
            if (legendLocal.Position.X > mapCenterX + 120f)
            {
                safeRight = MathF.Min(safeRight, legendLocal.Position.X - 18f);
            }
        }

        if (TryGetControlRectLocal(mapScreen._drawingTools, drawInv, out Rect2 toolsLocal))
        {
            uiKeepouts.Add(toolsLocal);
        }

        if (TryGetControlRectLocal(mapScreen._backButton, drawInv, out Rect2 backLocal))
        {
            uiKeepouts.Add(backLocal);
        }

        Rect2? colorLegendScreen = MapColorLegendOverlay.Instance?.GetCardScreenRect();
        if (colorLegendScreen.HasValue && TryProjectScreenRectToLocal(colorLegendScreen.Value, drawInv, out Rect2 colorLegendLocal))
        {
            uiKeepouts.Add(colorLegendLocal);
        }

        // Guard against pathological collapse (ensure parchment rect always encloses valid space)
        if (safeRight - safeLeft < 140f && hasNodes)
        {
            safeLeft = minNodeX - 90f;
            safeRight = maxNodeX + 90f;
        }
        if (safeBot - safeTop < 140f && hasNodes)
        {
            safeTop = minNodeY - 70f;
            safeBot = maxNodeY + 70f;
        }

        if (safeRight <= safeLeft + 40f || safeBot <= safeTop + 40f)
        {
            return new ParchmentBoundsInfo { HasParchment = false };
        }

        Rect2 parchmentSafe = new Rect2(safeLeft, safeTop, safeRight - safeLeft, safeBot - safeTop);

        // 4. Intersect with currently visible viewport (inset slightly from screen top/bottom HUD)
        bool hasVisParchment = false;
        Rect2 visParchment = parchmentSafe;
        if (TryGetVisibleMapRectLocal(mapScreen, drawings, out Rect2 visRect))
        {
            // Keep cleanly below STS2's top HUD bar (~84px) and above bottom screen edge (~28px)
            Rect2 visSafe = new Rect2(
                visRect.Position.X + 20f,
                visRect.Position.Y + 84f,
                MathF.Max(10f, visRect.Size.X - 40f),
                MathF.Max(10f, visRect.Size.Y - 112f));

            float vx0 = MathF.Max(parchmentSafe.Position.X, visSafe.Position.X);
            float vy0 = MathF.Max(parchmentSafe.Position.Y, visSafe.Position.Y);
            float vx1 = MathF.Min(parchmentSafe.End.X, visSafe.End.X);
            float vy1 = MathF.Min(parchmentSafe.End.Y, visSafe.End.Y);
            if (vx1 - vx0 >= 120f && vy1 - vy0 >= 100f)
            {
                visParchment = new Rect2(vx0, vy0, vx1 - vx0, vy1 - vy0);
                hasVisParchment = true;
            }
        }

        return new ParchmentBoundsInfo
        {
            HasParchment = true,
            ParchmentSafeLocal = parchmentSafe,
            HasVisibleParchment = hasVisParchment,
            VisibleParchmentSafeLocal = visParchment,
            MapNodeBoundsLocal = mapNodeBounds,
            UsedBgControl = usedBg,
            NodeCircles = nodeCircles,
            UiKeepoutsLocal = uiKeepouts,
        };
    }

    private static bool TryGetMapBgParchmentRectLocal(NMapScreen mapScreen, Transform2D drawInv, out Rect2 bgLocal)
    {
        bgLocal = default;
        try
        {
            NMapBg? bg = mapScreen._mapBgContainer;
            if (bg == null || !GodotObject.IsInstanceValid(bg)) return false;

            // Measure the actual painted TextureRects (_mapMid for scroll width, union of _mapTop/_mapMid/_mapBot for height)
            bool hasMid = TryGetPaintedControlRectLocal(bg._mapMid, drawInv, out Rect2 midRect);
            bool hasTop = TryGetPaintedControlRectLocal(bg._mapTop, drawInv, out Rect2 topRect);
            bool hasBot = TryGetPaintedControlRectLocal(bg._mapBot, drawInv, out Rect2 botRect);

            if (hasMid)
            {
                float x0 = midRect.Position.X;
                float x1 = midRect.End.X;
                float y0 = hasTop ? MathF.Min(midRect.Position.Y, topRect.Position.Y) : midRect.Position.Y;
                float y1 = hasBot ? MathF.Max(midRect.End.Y, botRect.End.Y) : midRect.End.Y;
                bgLocal = new Rect2(x0, y0, x1 - x0, y1 - y0);
                return bgLocal.Size.X > 100f && bgLocal.Size.Y > 100f;
            }

            if (TryGetPaintedControlRectLocal(bg, drawInv, out Rect2 containerRect))
            {
                bgLocal = containerRect;
                return bgLocal.Size.X > 100f && bgLocal.Size.Y > 100f;
            }
        }
        catch { }
        return false;
    }

    private static bool TryGetPaintedControlRectLocal(Control? ctrl, Transform2D drawInv, out Rect2 localRect)
    {
        localRect = default;
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl)) return false;
        try
        {
            Vector2 sz = ctrl.Size;
            if (sz.X < 20f || sz.Y < 20f) return false;

            Rect2 sub = new Rect2(Vector2.Zero, sz);
            if (ctrl is TextureRect tr && tr.Texture != null)
            {
                Vector2 texSz = tr.Texture.GetSize();
                if (texSz.X > 1f && texSz.Y > 1f)
                {
                    var mode = tr.StretchMode;
                    if (mode == TextureRect.StretchModeEnum.KeepAspectCentered)
                    {
                        float s = MathF.Min(sz.X / texSz.X, sz.Y / texSz.Y);
                        Vector2 drawn = texSz * s;
                        sub = new Rect2((sz - drawn) * 0.5f, drawn);
                    }
                    else if (mode == TextureRect.StretchModeEnum.KeepAspect)
                    {
                        float s = MathF.Min(sz.X / texSz.X, sz.Y / texSz.Y);
                        sub = new Rect2(Vector2.Zero, texSz * s);
                    }
                    else if (mode == TextureRect.StretchModeEnum.KeepCentered)
                    {
                        sub = new Rect2((sz - texSz) * 0.5f, texSz);
                    }
                    else if (mode == TextureRect.StretchModeEnum.Keep)
                    {
                        sub = new Rect2(Vector2.Zero, texSz);
                    }
                }
            }

            Transform2D xf = ctrl.GetGlobalTransform();
            Vector2 c0 = drawInv * (xf * sub.Position);
            Vector2 c1 = drawInv * (xf * new Vector2(sub.End.X, sub.Position.Y));
            Vector2 c2 = drawInv * (xf * new Vector2(sub.Position.X, sub.End.Y));
            Vector2 c3 = drawInv * (xf * sub.End);

            float minX = MathF.Min(MathF.Min(c0.X, c1.X), MathF.Min(c2.X, c3.X));
            float maxX = MathF.Max(MathF.Max(c0.X, c1.X), MathF.Max(c2.X, c3.X));
            float minY = MathF.Min(MathF.Min(c0.Y, c1.Y), MathF.Min(c2.Y, c3.Y));
            float maxY = MathF.Max(MathF.Max(c0.Y, c1.Y), MathF.Max(c2.Y, c3.Y));
            if (!float.IsFinite(minX) || !float.IsFinite(maxX) || !float.IsFinite(minY) || !float.IsFinite(maxY))
            {
                return false;
            }
            localRect = new Rect2(minX, minY, maxX - minX, maxY - minY);
            return localRect.Size.X > 20f && localRect.Size.Y > 20f;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetControlRectLocal(Control? ctrl, Transform2D drawInv, out Rect2 localRect)
    {
        localRect = default;
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree()) return false;
        try
        {
            if (ctrl.Modulate.A <= 0.02f) return false;
            Rect2 gr = ctrl.GetGlobalRect();
            if (gr.Size.X < 10f || gr.Size.Y < 10f) return false;
            return TryProjectScreenRectToLocal(gr, drawInv, out localRect);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryProjectScreenRectToLocal(Rect2 screenRect, Transform2D drawInv, out Rect2 localRect)
    {
        localRect = default;
        Vector2 p0 = drawInv * screenRect.Position;
        Vector2 p1 = drawInv * screenRect.End;
        if (!float.IsFinite(p0.X) || !float.IsFinite(p0.Y) || !float.IsFinite(p1.X) || !float.IsFinite(p1.Y))
        {
            return false;
        }
        float minX = MathF.Min(p0.X, p1.X);
        float minY = MathF.Min(p0.Y, p1.Y);
        float maxX = MathF.Max(p0.X, p1.X);
        float maxY = MathF.Max(p0.Y, p1.Y);
        localRect = new Rect2(minX, minY, maxX - minX, maxY - minY);
        return localRect.Size.X > 4f && localRect.Size.Y > 4f;
    }

    private static bool IntersectsAny(Rect2 probe, IReadOnlyList<Rect2>? rects, float growPx)
    {
        if (rects == null || rects.Count == 0) return false;
        for (int i = 0; i < rects.Count; i++)
        {
            if (probe.Intersects(rects[i].Grow(growPx))) return true;
        }
        return false;
    }

    // =========================================================================
    //  1. Human Artistic Doodle Recognition & Paired QuickDraw Responses
    // =========================================================================

    public const string SusDoodleLabel = "sus_doodle";

    public static bool IsUnknownSketchLabel(string? label) =>
        string.IsNullOrWhiteSpace(label)
        || string.Equals(label.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);

    public static bool IsSusDoodleLabel(string? label) =>
        !string.IsNullOrWhiteSpace(label)
        && string.Equals(label.Trim(), SusDoodleLabel, StringComparison.OrdinalIgnoreCase);

    public static SketchConfidenceTier GetHumanSketchConfidenceTier(SketchPrediction pred, bool allowSusDoodle = true)
    {
        if (!pred.IsValid || IsUnknownSketchLabel(pred.Top1Label))
        {
            return SketchConfidenceTier.Abstract;
        }
        if (IsSusDoodleLabel(pred.Top1Label))
        {
            if (!allowSusDoodle)
            {
                return SketchConfidenceTier.Abstract;
            }
            return (pred.Top1Prob >= HumanSketchConfidenceThreshold
                && pred.Top1Prob >= pred.Top2Prob * 1.80f)
                ? SketchConfidenceTier.Confident
                : SketchConfidenceTier.Abstract;
        }
        if (pred.Top1Prob < HumanSketchHedgedThreshold)
        {
            return SketchConfidenceTier.Abstract;
        }
        if (pred.Top1Prob >= HumanSketchConfidenceThreshold
            && pred.Top1Prob >= pred.Top2Prob * HumanSketchMarginRatio)
        {
            return SketchConfidenceTier.Confident;
        }
        return SketchConfidenceTier.Hedged;
    }

    public static bool IsHumanSketchRecognized(SketchPrediction pred, bool allowSusDoodle = true) =>
        GetHumanSketchConfidenceTier(pred, allowSusDoodle) == SketchConfidenceTier.Confident;

    /// <summary>
    /// Honest hedged reaction lines for mid-confidence Sketch-CNN hits (0.42–0.62 or tight top1/top2 margin)
    /// so bots guess candidly instead of over-confidently hallucinating the wrong object.
    /// </summary>
    public static string BuildHedgedHumanSketchLine(RunState run, SketchPrediction pred, Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        string top1 = pred.Top1Label.Trim().ToLowerInvariant();
        string top2 = (!IsUnknownSketchLabel(pred.Top2Label) && !IsSusDoodleLabel(pred.Top2Label))
            ? pred.Top2Label.Trim().ToLowerInvariant()
            : "";
        bool hasDistinctTop2 = !string.IsNullOrEmpty(top2) && !string.Equals(top1, top2, StringComparison.OrdinalIgnoreCase);

        if (hasDistinctTop2 && rng.Next(3) == 0)
        {
            return $"is that a {top1} or a {top2}? genuinely asking.";
        }

        return rng.Next(4) switch
        {
            0 => $"is that a {top1} or am i blind?",
            1 => $"squinting... is that supposed to be a {top1}?",
            2 => $"50/50 that's a {top1}, 100% sure we still need a floor.",
            _ => $"maybe a {top1}? floor {floor} art critique.",
        };
    }

    /// <summary>
    /// Flattens local stroke polylines into a compact point list for <see cref="BotDrawnRecord.StrokePoints"/>.
    /// </summary>
    public static List<Vector2> FlattenLocalStrokes(IReadOnlyList<List<(float X, float Y)>>? localStrokes)
    {
        List<Vector2> pts = new List<Vector2>(32);
        if (localStrokes == null) return pts;
        for (int i = 0; i < localStrokes.Count; i++)
        {
            List<(float X, float Y)> line = localStrokes[i];
            if (line == null) continue;
            for (int j = 0; j < line.Count; j++)
            {
                pts.Add(new Vector2(line[j].X, line[j].Y));
            }
        }
        return pts;
    }

    /// <summary>
    /// Evaluates geometric overlap &amp; proximity between a human stroke cluster and all active bot doodles
    /// on the current floor, detecting <see cref="HumanBotDoodleInteractionKind.Defaced"/> (X-cross, heavy
    /// scribble, or &gt;= 38% interior overlap) vs. <see cref="HumanBotDoodleInteractionKind.AddedTo"/>
    /// (within ~90px beside/above/below with &lt; 38% interior overlap).
    /// </summary>
    public static HumanBotDoodleInteraction EvaluateHumanVsBotDoodles(
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> humanStrokes,
        Rect2 humanBounds,
        IReadOnlyList<BotDrawnRecord> botDoodles)
    {
        if (humanStrokes == null || humanStrokes.Count == 0 || botDoodles == null || botDoodles.Count == 0)
        {
            return default;
        }

        // Collect all human sample points + latest stroke timestamp
        List<Vector2> humanPts = new List<Vector2>(64);
        ulong latestHumanTs = 0UL;
        for (int i = 0; i < humanStrokes.Count; i++)
        {
            MapDoodleCoordinator.CompletedStroke s = humanStrokes[i];
            if (s.TimestampMs > latestHumanTs) latestHumanTs = s.TimestampMs;
            Vector2[] src = s.Resampled.Length > 0 ? s.Resampled : s.Points;
            for (int k = 0; k < src.Length; k++)
            {
                humanPts.Add(src[k]);
            }
        }
        if (humanPts.Count == 0) return default;

        Vector2 humanCentroid = humanBounds.GetCenter();

        // Pass 1: Check for Defacement (X-cross, heavy scribble, or >= 38% points inside padded bot bbox)
        BotDrawnRecord? bestDefaced = null;
        string bestDefaceStyle = "OVERDRAW";
        int bestDefacePct = 0;
        float bestDefaceScore = -1f;

        for (int b = 0; b < botDoodles.Count; b++)
        {
            BotDrawnRecord rec = botDoodles[b];
            // Only evaluate against bot doodles that already existed when the human finished drawing
            if (latestHumanTs > 0UL && rec.CreatedAtMs > latestHumanTs) continue;

            float pad = Math.Clamp(MathF.Min(rec.Bounds.Size.X, rec.Bounds.Size.Y) * 0.14f, 10f, 18f);
            Rect2 paddedBox = rec.Bounds.Grow(pad);

            int insideCount = 0;
            for (int p = 0; p < humanPts.Count; p++)
            {
                if (paddedBox.HasPoint(humanPts[p])) insideCount++;
            }
            float overlapFrac = (float)insideCount / humanPts.Count;
            int overlapPct = (int)MathF.Round(overlapFrac * 100f);

            bool isCrossOver = HasCrossOverRect(humanStrokes, rec.Bounds.Grow(20f));
            bool isHeavyScribbleOver = HasHeavyScribbleOverRect(humanStrokes, paddedBox);

            if (isCrossOver || isHeavyScribbleOver || overlapFrac >= DefacementOverlapThreshold)
            {
                string style = (isCrossOver || isHeavyScribbleOver) ? "X_SCRIBBLE" : "OVERDRAW";
                float score = overlapFrac + (isCrossOver ? 1.25f : 0f) + (isHeavyScribbleOver ? 0.65f : 0f) + (!rec.WasDefaced ? 0.35f : 0f);
                if (score > bestDefaceScore)
                {
                    bestDefaceScore = score;
                    bestDefaced = rec;
                    bestDefaceStyle = style;
                    bestDefacePct = Math.Clamp(overlapPct, 1, 100);
                }
            }
        }

        if (bestDefaced != null)
        {
            return new HumanBotDoodleInteraction
            {
                Kind = HumanBotDoodleInteractionKind.Defaced,
                Target = bestDefaced,
                Style = bestDefaceStyle,
                OverlapPct = bestDefacePct,
                Position = "",
            };
        }

        // Pass 2: Check for Collaboration / Addition (within ~90px of bot bbox, < 38% interior overlap)
        BotDrawnRecord? bestCollab = null;
        float bestCollabScore = float.MaxValue;

        for (int b = 0; b < botDoodles.Count; b++)
        {
            BotDrawnRecord rec = botDoodles[b];
            if (latestHumanTs > 0UL && rec.CreatedAtMs > latestHumanTs) continue;

            if (!rec.Bounds.Grow(CollaborationProximityPx + 12f).Intersects(humanBounds)) continue;

            float minDist = float.MaxValue;
            for (int p = 0; p < humanPts.Count; p++)
            {
                float d = DistPointToRect(humanPts[p], rec.Bounds);
                if (d < minDist) minDist = d;
            }
            if (minDist > CollaborationProximityPx) continue;

            float score = minDist - (!rec.WasAddedTo ? 18f : 0f);
            if (score < bestCollabScore)
            {
                bestCollabScore = score;
                bestCollab = rec;
            }
        }

        if (bestCollab != null)
        {
            string pos = ClassifyRelativePosition(humanCentroid, bestCollab.Bounds, bestCollab.Centroid);
            return new HumanBotDoodleInteraction
            {
                Kind = HumanBotDoodleInteractionKind.AddedTo,
                Target = bestCollab,
                Style = "",
                OverlapPct = 0,
                Position = pos,
            };
        }

        return default;
    }

    private static bool HasCrossOverRect(
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> strokes,
        Rect2 targetRect)
    {
        if (strokes.Count < 2) return false;
        for (int i = 0; i < strokes.Count; i++)
        {
            var s1 = strokes[i];
            if (!MapStrokeClassifier.IsStraightVetoBar(s1)) continue;
            Vector2 d1 = (s1.End - s1.Start).Normalized();

            for (int j = i + 1; j < strokes.Count; j++)
            {
                var s2 = strokes[j];
                if (!MapStrokeClassifier.IsStraightVetoBar(s2)) continue;
                Vector2 d2 = (s2.End - s2.Start).Normalized();
                if (MathF.Abs(d1.Dot(d2)) > MapStrokeClassifier.MinVetoCrossDotCos) continue;

                if (MapStrokeClassifier.TryFindStrokeIntersection(s1, s2, out Vector2 xPt)
                    && targetRect.HasPoint(xPt))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool HasHeavyScribbleOverRect(
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> strokes,
        Rect2 paddedRect)
    {
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.TotalAbsTurn < 7.5f || s.Diag < 18f) continue;
            if (s.PathLength < 2.2f * s.Diag) continue;
            Vector2[] pts = s.Resampled.Length > 0 ? s.Resampled : s.Points;
            if (pts.Length == 0) continue;

            int inside = 0;
            for (int k = 0; k < pts.Length; k++)
            {
                if (paddedRect.HasPoint(pts[k])) inside++;
            }
            if (paddedRect.HasPoint(s.Centroid) || (float)inside / pts.Length >= 0.28f)
            {
                return true;
            }
        }
        return false;
    }

    private static float DistPointToRect(Vector2 p, Rect2 r)
    {
        float dx = MathF.Max(MathF.Max(r.Position.X - p.X, 0f), p.X - r.End.X);
        float dy = MathF.Max(MathF.Max(r.Position.Y - p.Y, 0f), p.Y - r.End.Y);
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static string ClassifyRelativePosition(Vector2 humanCentroid, Rect2 botBounds, Vector2 botCentroid)
    {
        float dx = humanCentroid.X - botCentroid.X;
        float dy = humanCentroid.Y - botCentroid.Y;
        if (humanCentroid.Y < botBounds.Position.Y || (dy < 0f && MathF.Abs(dy) > MathF.Abs(dx) * 0.85f))
        {
            return "above";
        }
        if (humanCentroid.Y > botBounds.End.Y || (dy > 0f && MathF.Abs(dy) > MathF.Abs(dx) * 0.85f))
        {
            return "below";
        }
        return "beside";
    }

    /// <summary>
    /// Dry personality-aware fallback reaction when the human vandalizes/defaces a bot's doodle.
    /// </summary>
    public static string BuildDefacedBotDoodleReactionLine(
        string botArtLabel,
        string style,
        string? personality,
        bool willPettyRedraw,
        Random rng)
    {
        string l = string.IsNullOrWhiteSpace(botArtLabel) ? "doodle" : botArtLabel.Trim().ToLowerInvariant();
        string normPers = BotPersonality.Normalize(personality);
        bool isCross = string.Equals(style, "X_SCRIBBLE", StringComparison.OrdinalIgnoreCase);

        if (willPettyRedraw)
        {
            return normPers == BotPersonality.Tryhard
                ? rng.Next(2) == 0
                    ? $"did you just scribble over my {l}? drawing it again."
                    : $"hey don't cross out my {l}. watch this."
                : rng.Next(3) switch
                {
                    0 => $"hey don't cross out my {l}. making another one.",
                    1 => $"rude. drawing another {l}.",
                    _ => $"did you just scribble over my {l}? bold. redrawing it.",
                };
        }

        return normPers switch
        {
            BotPersonality.Stoic => rng.Next(3) switch
            {
                0 => "rude.",
                1 => $"rip my {l}.",
                _ => "noted.",
            },
            BotPersonality.Tryhard => rng.Next(3) switch
            {
                0 => isCross ? $"hey don't cross out my {l}." : $"did you just scribble over my {l}?",
                1 => $"rude. that {l} was tactical.",
                _ => $"crossing out my {l} won't fix our pathing.",
            },
            BotPersonality.Gremlin => rng.Next(3) switch
            {
                0 => $"hey don't cross out my {l}.",
                1 => $"did you just scribble over my {l}?",
                _ => $"vandalizing my {l} is crazy.",
            },
            BotPersonality.HypeMan => rng.Next(3) switch
            {
                0 => $"wait no not my {l}!",
                1 => $"did you just scribble over my {l}?",
                _ => "rude. that was museum quality.",
            },
            _ => rng.Next(3) switch
            {
                0 => isCross ? $"hey don't cross out my {l}." : $"did you just scribble over my {l}?",
                1 => $"did you just scribble over my {l}?",
                _ => "rude.",
            },
        };
    }

    /// <summary>
    /// Dry/warm personality-aware fallback reaction when the human adds onto/beside a bot's doodle.
    /// </summary>
    public static string BuildAddedToBotDoodleReactionLine(
        RunState run,
        string botArtLabel,
        string position,
        string? personality,
        RelationshipDynamic relation,
        Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        string l = string.IsNullOrWhiteSpace(botArtLabel) ? "doodle" : botArtLabel.Trim().ToLowerInvariant();
        string normPers = BotPersonality.Normalize(personality);

        if (string.Equals(position, "above", StringComparison.OrdinalIgnoreCase) && rng.Next(3) == 0)
        {
            return $"giving my {l} a hat? acceptable.";
        }

        if (relation == RelationshipDynamic.Rivalry || normPers == BotPersonality.Tryhard)
        {
            return rng.Next(3) switch
            {
                0 => "who gave you a pen.",
                1 => $"ok the addition actually improves my {l}.",
                _ => $"collab piece on floor {floor}, now click a room.",
            };
        }

        if (normPers == BotPersonality.HypeMan || relation == RelationshipDynamic.Bromance)
        {
            return rng.Next(3) switch
            {
                0 => $"ok the addition actually improves my {l}.",
                1 => $"collab piece on floor {floor}.",
                _ => $"you really upgraded my {l}. respect.",
            };
        }

        if (normPers == BotPersonality.Stoic)
        {
            return rng.Next(3) switch
            {
                0 => $"ok the addition actually improves my {l}.",
                1 => "who gave you a pen.",
                _ => $"floor {floor} collab. noted.",
            };
        }

        return rng.Next(3) switch
        {
            0 => $"ok the addition actually improves my {l}.",
            1 => $"collab piece on floor {floor}.",
            _ => "who gave you a pen.",
        };
    }

    public static SketchPrediction ClassifyCompletedStrokes(
        IReadOnlyList<MapDoodleCoordinator.CompletedStroke> strokes)
    {
        SketchClassifier? clf = SketchClassifier.TryGetShared();
        if (clf == null || strokes == null || strokes.Count == 0)
        {
            return default;
        }

        List<IReadOnlyList<(float X, float Y)>> polylines = new List<IReadOnlyList<(float X, float Y)>>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++)
        {
            Vector2[] pts = strokes[i].Points;
            if (pts == null || pts.Length < 1) continue;
            var line = new (float X, float Y)[pts.Length];
            for (int k = 0; k < pts.Length; k++)
            {
                line[k] = (pts[k].X, pts[k].Y);
            }
            polylines.Add(line);
        }

        if (polylines.Count == 0) return default;
        var sw = Stopwatch.StartNew();
        SketchPrediction pred = clf.Classify(polylines);
        sw.Stop();
        BotSreTelemetry.RecordSketchCnn(
            sw.Elapsed.TotalMilliseconds,
            pred.IsValid ? pred.Top1Label : "invalid",
            pred.IsValid ? pred.Top1Prob : 0f,
            "human_sketch");
        return pred;
    }

    private enum PairPlacement
    {
        Beside,
        Above,
        CornerX,
    }

    /// <summary>
    /// Builds a paired QuickDraw visual drawing response right beside (or crowning!) a recognized
    /// human sketch, strictly placed on the inward side of the parchment scroll so zero strokes ever
    /// cross off the paper!
    /// </summary>
    public static PairedResponseResult BuildPairedHumanSketchResponse(
        RunState run,
        NMapDrawings drawings,
        string recognizedLabel,
        Rect2 humanBoundsLocal,
        ParchmentBoundsInfo parchment,
        string personality,
        ulong seed,
        Random rng)
    {
        string l = recognizedLabel.Trim().ToLowerInvariant();
        string normPers = BotPersonality.Normalize(personality);
        (string TargetClass, PairPlacement Place)[] choices;
        if (string.Equals(l, SusDoodleLabel, StringComparison.Ordinal))
        {
            if (string.Equals(normPers, BotPersonality.Gremlin, StringComparison.Ordinal)
                || string.Equals(normPers, BotPersonality.HypeMan, StringComparison.Ordinal))
            {
                choices = new[] { ("crown", PairPlacement.Above) };
            }
            else if (string.Equals(normPers, BotPersonality.Tryhard, StringComparison.Ordinal)
                || string.Equals(normPers, BotPersonality.Stoic, StringComparison.Ordinal))
            {
                choices = new[] { ("critic_x", PairPlacement.CornerX) };
            }
            else
            {
                choices = new[]
                {
                    ("crown", PairPlacement.Above),
                    ("critic_x", PairPlacement.CornerX),
                };
            }
        }
        else
        {
            choices = l switch
            {
                "question mark" => new[]
                {
                    ("eye", PairPlacement.Beside),
                    ("star", PairPlacement.Beside),
                },
                "exclamation" => new[]
                {
                    ("lightning", PairPlacement.Beside),
                    ("star", PairPlacement.Beside),
                },
                "heart" => new[]
                {
                    ("star", PairPlacement.Beside),
                    ("crown", PairPlacement.Above),
                },
                "stick figure" => new[]
                {
                    ("crown", PairPlacement.Above),
                    ("sword", PairPlacement.Beside),
                },
                "arrow" => new[]
                {
                    ("star", PairPlacement.Beside),
                    ("eye", PairPlacement.Beside),
                },
                "checkmark" => new[]
                {
                    ("star", PairPlacement.Beside),
                    ("crown", PairPlacement.Above),
                },
                "cat" => new[] { ("fish", PairPlacement.Beside), ("crown", PairPlacement.Above) },
                "dog" => new[] { ("cat", PairPlacement.Beside), ("star", PairPlacement.Beside) },
                "dragon" or "spider" or "snake" or "bat" => new[]
                {
                    ("sword", PairPlacement.Beside),
                    ("lightning", PairPlacement.Beside),
                    ("critic_x", PairPlacement.CornerX),
                },
                "skull" => new[]
                {
                    ("crown", PairPlacement.Above),
                    ("campfire", PairPlacement.Beside),
                    ("sword", PairPlacement.Beside),
                },
                "duck" or "penguin" or "bird" => new[]
                {
                    ("duck", PairPlacement.Beside),
                    ("crown", PairPlacement.Above),
                },
                "smiley face" => new[]
                {
                    ("crown", PairPlacement.Above),
                    ("star", PairPlacement.Beside),
                },
                "campfire" or "sun" => new[]
                {
                    ("coffee cup", PairPlacement.Beside),
                    ("moon", PairPlacement.Beside),
                },
                "sword" or "axe" => new[]
                {
                    ("skull", PairPlacement.Beside),
                    ("dragon", PairPlacement.Beside),
                },
                "diamond" or "crown" or "key" or "anvil" or "book" => new[]
                {
                    ("star", PairPlacement.Beside),
                    ("crown", PairPlacement.Above),
                },
                "mushroom" or "tree" or "cactus" or "house" => new[]
                {
                    ("sun", PairPlacement.Beside),
                    ("campfire", PairPlacement.Beside),
                    ("cat", PairPlacement.Beside),
                },
                "pizza" or "banana" or "coffee cup" => new[]
                {
                    ("smiley face", PairPlacement.Beside),
                    ("star", PairPlacement.Beside),
                },
                "fish" or "octopus" => new[]
                {
                    ("cat", PairPlacement.Beside),
                    ("crown", PairPlacement.Above),
                },
                "cloud" or "moon" or "star" or "lightning" => new[]
                {
                    ("moon", PairPlacement.Beside),
                    ("star", PairPlacement.Beside),
                    ("sun", PairPlacement.Beside),
                },
                _ => new[]
                {
                    ("crown", PairPlacement.Above),
                    ("star", PairPlacement.Beside),
                },
            };
        }

        var pick = choices[rng.Next(choices.Length)];
        string targetClass = pick.TargetClass;
        PairPlacement placement = pick.Place;

        // Defensive check: ensure every non-X target exists in QuickDrawLibrary
        if (targetClass != "critic_x" && !QuickDrawLibrary.HasClass(targetClass))
        {
            targetClass = "star";
            placement = PairPlacement.Beside;
        }

        Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;
        List<BotStrokeSegment> strokes;
        List<List<(float X, float Y)>> renderedLocal = new List<List<(float X, float Y)>>();
        Rect2 renderedBounds = humanBoundsLocal;

        if (placement == PairPlacement.CornerX || targetClass == "critic_x")
        {
            strokes = BuildSmallCriticX(drawings, humanBoundsLocal, seed, safeOpt);
            renderedBounds = humanBoundsLocal;
        }
        else
        {
            float baseSpan = MathF.Max(humanBoundsLocal.Size.X, humanBoundsLocal.Size.Y);
            float doodleSize = placement == PairPlacement.Above
                ? Math.Clamp(baseSpan * 0.46f, 44f, 64f)
                : Math.Clamp(baseSpan * 0.64f, 58f, 88f);

            Vector2 targetCenter = PickInwardPairedCenter(
                humanBoundsLocal,
                doodleSize,
                placement,
                parchment);

            strokes = RenderQuickDrawStrokes(
                drawings,
                targetClass,
                targetCenter,
                doodleSize,
                personality,
                seed,
                out renderedLocal,
                out renderedBounds,
                safeOpt);
        }

        string banter = BuildPairedReactionBanter(run, l, targetClass, rng);
        return new PairedResponseResult
        {
            Strokes = strokes,
            RenderedStrokesLocal = renderedLocal,
            ResponseTag = targetClass,
            BanterLine = banter,
            RenderedBoundsLocal = renderedBounds,
        };
    }

    private static Vector2 PickInwardPairedCenter(
        Rect2 humanBounds,
        float responseSize,
        PairPlacement placement,
        ParchmentBoundsInfo parchment)
    {
        float half = responseSize * 0.52f;
        Vector2 hc = humanBounds.GetCenter();
        Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;

        if (!safeOpt.HasValue)
        {
            return placement == PairPlacement.Above
                ? new Vector2(hc.X, humanBounds.Position.Y - half - 8f)
                : new Vector2(humanBounds.End.X + half + 16f, hc.Y);
        }

        Rect2 safe = safeOpt.Value;
        float gap = 14f;
        float spaceLeft = humanBounds.Position.X - safe.Position.X;
        float spaceRight = safe.End.X - humanBounds.End.X;
        float spaceAbove = humanBounds.Position.Y - safe.Position.Y;
        float spaceBelow = safe.End.Y - humanBounds.End.Y;

        bool IsSpotClear(Vector2 cand)
        {
            Rect2 probe = new Rect2(cand.X - half, cand.Y - half, half * 2f, half * 2f);
            if (probe.Position.X < safe.Position.X - 2f || probe.End.X > safe.End.X + 2f) return false;
            if (probe.Position.Y < safe.Position.Y - 2f || probe.End.Y > safe.End.Y + 2f) return false;
            return !IntersectsAny(probe, parchment.UiKeepoutsLocal, 8f);
        }

        // Candidate order:
        //  - Above (crown): prefer directly above, else inward side, else below
        //  - Beside: strictly prefer inward side (if near right edge -> left; if near left edge -> right), else above/below
        var candidates = new List<Vector2>(4);
        Vector2 candAbove = new Vector2(
            Math.Clamp(hc.X, safe.Position.X + half, safe.End.X - half),
            humanBounds.Position.Y - half - 8f);
        Vector2 candBelow = new Vector2(
            Math.Clamp(hc.X, safe.Position.X + half, safe.End.X - half),
            humanBounds.End.Y + half + 10f);
        Vector2 candLeft = new Vector2(
            humanBounds.Position.X - half - gap,
            Math.Clamp(hc.Y, safe.Position.Y + half, safe.End.Y - half));
        Vector2 candRight = new Vector2(
            humanBounds.End.X + half + gap,
            Math.Clamp(hc.Y, safe.Position.Y + half, safe.End.Y - half));

        if (placement == PairPlacement.Above)
        {
            candidates.Add(candAbove);
            if (spaceLeft >= spaceRight) { candidates.Add(candLeft); candidates.Add(candRight); }
            else { candidates.Add(candRight); candidates.Add(candLeft); }
            candidates.Add(candBelow);
        }
        else
        {
            // Strictly favor the side with MORE parchment room (so right-edge drawings place inward on the LEFT!)
            if (spaceLeft >= spaceRight)
            {
                candidates.Add(candLeft);
                candidates.Add(candRight);
            }
            else
            {
                candidates.Add(candRight);
                candidates.Add(candLeft);
            }
            if (spaceAbove >= spaceBelow)
            {
                candidates.Add(candAbove);
                candidates.Add(candBelow);
            }
            else
            {
                candidates.Add(candBelow);
                candidates.Add(candAbove);
            }
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            if (IsSpotClear(candidates[i]))
            {
                return candidates[i];
            }
        }

        // Fallback: clamp the first candidate strictly inside parchment safe bounds
        return MapCoDoodleGenerator.ClampLocalCenter(candidates[0], half + 4f, half + 4f, safe);
    }

    /// <summary>
    /// Dry, streamer-safe deadpan reactions for 'sus_doodle' hits.
    /// </summary>
    public static string BuildSusDoodleReactionLine(RunState run, Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        int act = Math.Max(1, run.CurrentActIndex + 1);
        return SusDoodleReactionPlanner.PickBeat1Line(BotPersonality.Balanced, floor, act, 0.8f, rng);
    }

    private static string BuildPairedReactionBanter(RunState run, string humanLabel, string botDrawTag, Random rng)
    {
        if (string.Equals(humanLabel, SusDoodleLabel, StringComparison.Ordinal))
        {
            return BuildSusDoodleReactionLine(run, rng);
        }

        int floor = Math.Max(1, run.TotalFloor + 1);
        int minHp = GetMinAliveHp(run, out int minMaxHp);

        string[]? paired = (humanLabel, botDrawTag) switch
        {
            ("question mark", _) => new[]
            {
                "what are you asking, go left.",
                "idk either bro.",
                $"big question mark energy on floor {floor}. just pick a room.",
            },
            ("exclamation", _) => new[]
            {
                "loud and clear. still need a floor.",
                $"urgent energy on floor {floor}. now click a room.",
                "heard you! can we pick a node?",
            },
            ("heart", "star") => new[]
            {
                $"wholesome floor {floor}. gave it a star.",
                "aww, positive vibes. still need a room though.",
            },
            ("heart", "crown") => new[]
            {
                $"wholesome floor {floor}. crowned it.",
                "crowned the heart. now click a node.",
            },
            ("stick figure", "crown") => new[]
            {
                "is that me? gave myself a crown.",
                "crowned the stick figure. is that me?",
            },
            ("stick figure", "sword") => new[]
            {
                "is that me? gave it a sword for the boss.",
                "armed your stick figure. now pick a fight.",
            },
            ("arrow", _) => new[]
            {
                "pointing at nothing, bold strategy.",
                "cool arrow, still need an actual node click.",
                "got it, going that way. maybe.",
            },
            ("checkmark", _) => new[]
            {
                "approved. now actually click the room.",
                $"checked off. floor {floor} ready when you are.",
                "gold star for agreeing with yourself.",
            },
            ("cat", "fish") => new[]
            {
                "drew your cat a fish. now pick a floor.",
                "fed your cat, can we click a room?",
            },
            ("cat", "crown") => new[]
            {
                "crowned the cat. still need a node though.",
                "royalty cat. now pick a floor.",
            },
            ("dog", "cat") => new[]
            {
                "gave your dog a rival. now click a node.",
                "nice dog, drew it a cat. can we climb?",
            },
            ("dog", "star") => new[]
            {
                "good dog, gold star. now pick a room.",
                "10/10 dog. still need a floor.",
            },
            ("dragon" or "spider" or "snake" or "bat", "sword") => new[]
            {
                $"slaying whatever that {humanLabel} is.",
                $"handled your {humanLabel}. now pick a floor.",
            },
            ("dragon" or "spider" or "snake" or "bat", "lightning") => new[]
            {
                $"zapped that {humanLabel}. can we move on?",
                $"smiting your {humanLabel}, now click a room.",
            },
            ("dragon" or "spider" or "snake" or "bat", "critic_x") => new[]
            {
                $"nope, crossing out that {humanLabel}.",
                $"vetoing the {humanLabel}, pick a node.",
            },
            ("skull", "crown") => new[]
            {
                "crowned the skull. very reassuring for our hp.",
                $"royal skull on floor {floor}, love that.",
            },
            ("skull", "campfire" or "sword") => new[]
            {
                "countering the skull curse. pick a floor.",
                "fixing your ominous skull vibes.",
            },
            ("duck" or "penguin" or "bird", "duck") => new[]
            {
                $"gave your {humanLabel} a friend. now click a room.",
                "two ducks, zero map control.",
            },
            ("duck" or "penguin" or "bird", "crown") => new[]
            {
                $"crowned the {humanLabel}. now pick a floor.",
                $"king {humanLabel}. still waiting on a node.",
            },
            ("smiley face", "crown") => new[]
            {
                minHp < (int)(minMaxHp * 0.55f)
                    ? $"crowned your smiley at {minHp} hp."
                    : "crowned the smiley. positive vibes, zero pathing.",
                "king of morale. now click a room.",
            },
            ("smiley face", "star") => new[]
            {
                "gold star for morale. pick a floor.",
                "nice smiley, gave it a star.",
            },
            ("campfire" or "sun", "coffee cup") => new[]
            {
                $"brewing coffee by your {humanLabel}. pick a floor.",
                "coffee break's over, click a room.",
            },
            ("campfire" or "sun", "moon") => new[]
            {
                $"balanced your {humanLabel} with a moon. now pick a node.",
                "day and night cycle while we stall on the map.",
            },
            ("sword" or "axe", "skull" or "dragon") => new[]
            {
                $"gave your {humanLabel} something to hit. pick an actual fight.",
                $"nice {humanLabel}, drew it a target.",
            },
            ("diamond" or "crown" or "key" or "anvil" or "book", "star" or "crown") => new[]
            {
                $"extra shiny {humanLabel}. shop's that way.",
                $"upgraded your {humanLabel}. now click a node.",
            },
            ("mushroom" or "tree" or "cactus" or "house", "sun" or "campfire" or "cat") => new[]
            {
                "completed your little diorama. now pick a floor.",
                $"added a {botDrawTag} to your {humanLabel}. can we climb?",
            },
            ("pizza" or "banana" or "coffee cup", "smiley face" or "star") => new[]
            {
                $"10/10 {humanLabel}. can we eat after the boss?",
                $"rated your {humanLabel}. now click a room.",
            },
            _ => null,
        };

        if (paired != null && paired.Length > 0)
        {
            return paired[rng.Next(paired.Length)];
        }
        return BuildHumanSketchReactionLine(run, humanLabel, 0.5f, rng);
    }

    /// <summary>
    /// Builds a dry, Spire-flavored reaction line for a recognized human doodle object.
    /// </summary>
    public static string BuildHumanSketchReactionLine(
        RunState run,
        string label,
        float prob,
        Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        int act = Math.Max(1, run.CurrentActIndex + 1);
        int minHp = GetMinAliveHp(run, out int minMaxHp);
        string l = label.Trim().ToLowerInvariant();
        if (string.Equals(l, SusDoodleLabel, StringComparison.Ordinal))
        {
            return BuildSusDoodleReactionLine(run, rng);
        }

        string[]? custom = l switch
        {
            "question mark" => new[]
            {
                "what are you asking, go left.",
                "idk either bro.",
                $"we're both confused on floor {floor}.",
            },
            "exclamation" => new[]
            {
                "loud and clear. pick a floor.",
                $"urgent energy on floor {floor}.",
                "okay! okay! clicking a room soon?",
            },
            "heart" => new[]
            {
                $"wholesome floor {floor}.",
                "aww. positive squad vibes, now click a node.",
                "love the morale, zero pathing.",
            },
            "stick figure" => new[]
            {
                "is that me?",
                $"nice stick figure. looks ready for act {act}.",
                "solid little guy. now pick a floor.",
            },
            "arrow" => new[]
            {
                "cool arrow, point at an actual room.",
                "bold direction, zero votes.",
                "that way? alright, click it.",
            },
            "checkmark" => new[]
            {
                "approved. now click a floor.",
                "check. still waiting on a node.",
                $"signed off on floor {floor}.",
            },
            "cat" => new[]
            {
                "nice cat, can we pick a floor?",
                "solid cat. still need a room though.",
                $"drawing a cat on floor {floor} is bold.",
            },
            "dog" => new[]
            {
                "good dog, now click a node.",
                "nice dog. can we climb the spire?",
            },
            "duck" => new[]
            {
                "is that a duck or the heart?",
                "nice duck, can we pick a floor?",
                $"drawing ducks on floor {floor}, truly locked in.",
            },
            "skull" => new[]
            {
                $"drawing a skull on floor {floor} is ominous.",
                "great skull, very reassuring for our hp.",
                "not the skull foreshadowing.",
            },
            "sword" => new[]
            {
                "drawing a sword won't give us strength.",
                "cool sword, now pick an actual fight.",
            },
            "axe" => new[]
            {
                "nice axe. still have to click a room.",
                "drawing an axe won't cleave the boss.",
            },
            "crown" => new[]
            {
                $"already crowning yourself on floor {floor}?",
                "bold crown for act " + act + ".",
            },
            "campfire" => new[]
            {
                "subtle hint about wanting a campfire.",
                "drawing a campfire doesn't heal us, click one.",
            },
            "coffee cup" => new[]
            {
                "coffee break while we stare at the map?",
                "nice coffee cup. wake up and pick a floor.",
            },
            "dragon" => new[]
            {
                "cool dragon, still need a floor.",
                "that's a whole dragon and zero pathing.",
            },
            "bat" => new[]
            {
                "nice bat. act " + act + " vibes.",
                "spooky bat, now pick a node.",
            },
            "spider" => new[]
            {
                "please don't manifest a spider fight.",
                "nice spider, zero pathing.",
            },
            "snake" => new[]
            {
                "cool snake. snecko energy.",
                "drawing a snake is asking for confusion.",
            },
            "mushroom" => new[]
            {
                $"drawing a mushroom on floor {floor} is bold.",
                "nice mushroom. now pick a floor.",
            },
            "smiley face" => new[]
            {
                minHp < (int)(minMaxHp * 0.55f)
                    ? $"glad someone's smiling at {minHp} hp."
                    : "nice smiley, can we move on?",
                "positive vibes, zero pathing.",
            },
            "lightning" => new[]
            {
                "channeling lightning on the map now?",
                "nice bolt, now click a floor.",
            },
            "star" => new[]
            {
                "gold star for effort. pick a node.",
                "nice star, still waiting on a floor.",
            },
            "moon" => new[]
            {
                "nice moon. are we resting or fighting?",
                "moody moon doodle, now pick a room.",
            },
            "sun" => new[]
            {
                "sunny vibes. still need a floor.",
                "nice sun, can we pick a node?",
            },
            "diamond" => new[]
            {
                "manifesting relic luck with a diamond?",
                "nice diamond. shop's that way.",
            },
            "pizza" => new[]
            {
                "we're fighting for our lives and you're drawing pizza.",
                "nice pizza. can we eat after the boss?",
            },
            "fish" => new[]
            {
                "nice fish, zero map control.",
                "drawing a fish on floor " + floor + ", sure.",
            },
            "octopus" => new[]
            {
                "solid octopus. now pick a room.",
                "cool octopus, still need a floor.",
            },
            "penguin" => new[]
            {
                "nice penguin. wrong biome though.",
                "solid penguin, now click a node.",
            },
            "eye" => new[]
            {
                "creepy eye. watching us stall on the map.",
                "nice eye, can we look at the rooms instead?",
            },
            "house" => new[]
            {
                "nice house, we don't live on floor " + floor + ".",
                "cozy house. now pick a node.",
            },
            "tree" => new[]
            {
                "bob ross on the spire map.",
                "happy little tree. now pick a floor.",
            },
            "cactus" => new[]
            {
                "thorns build energy with that cactus.",
                "nice cactus, now click a room.",
            },
            "banana" => new[]
            {
                "nice banana. very tactical.",
                "a banana on the map. peak strategy.",
            },
            "hourglass" => new[]
            {
                "ironic drawing an hourglass while stalling.",
                "yes, time is ticking. pick a floor.",
            },
            _ => null,
        };

        if (custom != null && custom.Length > 0)
        {
            return custom[rng.Next(custom.Length)];
        }

        return rng.Next(3) switch
        {
            0 => $"nice {l}, can we pick a floor?",
            1 => $"drawing a {l} on floor {floor} is bold.",
            _ => $"solid {l}. still need a room though.",
        };
    }

    // =========================================================================
    //  2. Room-of-Interest Contextual QuickDraw Doodles (Strictly On-Parchment!)
    // =========================================================================

    public static List<RoomInterestDoodleSpec> PlanRoomOfInterestDoodles(
        RunState run,
        NMapScreen mapScreen,
        NMapDrawings drawings,
        IReadOnlyList<PlannedActRoute> routes,
        MapCoord? excludeCoord,
        Random rng)
    {
        List<RoomInterestDoodleSpec> specs = new List<RoomInterestDoodleSpec>(2);
        if (run?.Map == null || routes == null || routes.Count == 0) return specs;

        bool hasVis = TryGetVisibleMapRectLocal(mapScreen, drawings, out Rect2 visRect);
        Rect2 paddedVis = hasVis ? visRect.Grow(220f) : default;

        float minHpFrac = 1f;
        int lowHpSeat = -1;
        int richestSeat = -1;
        int richestGold = 0;
        for (int i = 0; i < routes.Count; i++)
        {
            int s = routes[i].Seat;
            if (s < 0 || s >= run.Players.Count) continue;
            Player p = run.Players[s];
            if (!p.Creature.IsAlive) continue;
            if (p.Gold > richestGold)
            {
                richestGold = p.Gold;
                richestSeat = i;
            }
            if (p.Creature.MaxHp > 0)
            {
                float frac = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
                if (frac < minHpFrac)
                {
                    minHpFrac = frac;
                    lowHpSeat = i;
                }
            }
        }

        float partyMinHpFrac = minHpFrac;
        for (int i = 0; i < run.Players.Count; i++)
        {
            Player p = run.Players[i];
            if (p?.Creature == null || !p.Creature.IsAlive || p.Creature.MaxHp <= 0) continue;
            float frac = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
            if (frac < partyMinHpFrac) partyMinHpFrac = frac;
        }

        HashSet<MapCoord> usedCoords = new HashSet<MapCoord>();
        if (excludeCoord.HasValue) usedCoords.Add(excludeCoord.Value);

        bool IsNodeNearVisible(MapPoint pt)
        {
            if (!hasVis) return true;
            NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, pt);
            if (ui == null || !GodotObject.IsInstanceValid(ui)) return false;
            Vector2 c = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
            return paddedVis.HasPoint(c);
        }

        // Candidate 1: Campfire when an ally is < 45% HP -> coffee cup / moon
        if (partyMinHpFrac < 0.45f)
        {
            PlannedActRoute? owner = lowHpSeat >= 0 ? routes[lowHpSeat] : routes[0];
            MapPoint? camp = FindUpcomingNodeOnRoutes(routes, MapPointType.RestSite, maxIndex: 5, usedCoords, IsNodeNearVisible);
            if (camp != null && owner != null)
            {
                usedCoords.Add(camp.coord);
                specs.Add(new RoomInterestDoodleSpec
                {
                    QuickDrawClass = rng.Next(2) == 0 ? "coffee cup" : "moon",
                    TargetNode = camp,
                    AnnotatorSeat = owner.Seat,
                    AnnotatorPeerId = owner.BotPeerId,
                    AnnotatorPersonality = owner.Personality,
                    ReasonTag = "low_hp_campfire",
                });
            }
        }

        // Candidate 2: Burning Elite or scary Elite chain -> skull / campfire
        if (specs.Count < 2)
        {
            MapPoint? scaryElite = null;
            PlannedActRoute? owner = null;
            for (int i = 0; i < routes.Count; i++)
            {
                PlannedActRoute r = routes[i];
                if (r.BurningEliteNode != null && !usedCoords.Contains(r.BurningEliteNode.coord) && IsNodeNearVisible(r.BurningEliteNode))
                {
                    scaryElite = r.BurningEliteNode;
                    owner = r;
                    break;
                }
                if (r.FirstElite != null && r.ElitesBeforeFirstCampfire >= 2 && partyMinHpFrac < 0.70f
                    && !usedCoords.Contains(r.FirstElite.coord) && IsNodeNearVisible(r.FirstElite))
                {
                    scaryElite = r.FirstElite;
                    owner = r;
                }
            }
            if (scaryElite != null && owner != null)
            {
                usedCoords.Add(scaryElite.coord);
                specs.Add(new RoomInterestDoodleSpec
                {
                    QuickDrawClass = MapRoutePlanner.IsBurningOrQuestElite(scaryElite) && rng.Next(2) == 0 ? "campfire" : "skull",
                    TargetNode = scaryElite,
                    AnnotatorSeat = owner.Seat,
                    AnnotatorPeerId = owner.BotPeerId,
                    AnnotatorPersonality = owner.Personality,
                    ReasonTag = "scary_elite",
                });
            }
        }

        // Candidate 3: Tryhard bot wants an upcoming Elite -> sword / lightning
        if (specs.Count < 2)
        {
            for (int i = 0; i < routes.Count; i++)
            {
                PlannedActRoute r = routes[i];
                if (!string.Equals(r.Personality, BotPersonality.Tryhard, StringComparison.Ordinal)) continue;
                if (r.FirstElite != null && !usedCoords.Contains(r.FirstElite.coord) && IsNodeNearVisible(r.FirstElite))
                {
                    usedCoords.Add(r.FirstElite.coord);
                    specs.Add(new RoomInterestDoodleSpec
                    {
                        QuickDrawClass = rng.Next(2) == 0 ? "sword" : "lightning",
                        TargetNode = r.FirstElite,
                        AnnotatorSeat = r.Seat,
                        AnnotatorPeerId = r.BotPeerId,
                        AnnotatorPersonality = r.Personality,
                        ReasonTag = "tryhard_elite",
                    });
                    break;
                }
            }
        }

        // Candidate 4: Rich Shop (>= 220g) or visible Act Boss -> diamond / crown
        if (specs.Count < 2)
        {
            if (richestGold >= 220 && richestSeat >= 0)
            {
                MapPoint? shop = FindUpcomingNodeOnRoutes(routes, MapPointType.Shop, maxIndex: 5, usedCoords, IsNodeNearVisible);
                if (shop != null)
                {
                    PlannedActRoute owner = routes[richestSeat];
                    usedCoords.Add(shop.coord);
                    specs.Add(new RoomInterestDoodleSpec
                    {
                        QuickDrawClass = rng.Next(2) == 0 ? "diamond" : "crown",
                        TargetNode = shop,
                        AnnotatorSeat = owner.Seat,
                        AnnotatorPeerId = owner.BotPeerId,
                        AnnotatorPersonality = owner.Personality,
                        ReasonTag = "rich_shop",
                    });
                }
            }
            else if (run.Map.BossMapPoint != null && !usedCoords.Contains(run.Map.BossMapPoint.coord) && IsNodeNearVisible(run.Map.BossMapPoint))
            {
                PlannedActRoute owner = routes[rng.Next(routes.Count)];
                usedCoords.Add(run.Map.BossMapPoint.coord);
                specs.Add(new RoomInterestDoodleSpec
                {
                    QuickDrawClass = "crown",
                    TargetNode = run.Map.BossMapPoint,
                    AnnotatorSeat = owner.Seat,
                    AnnotatorPeerId = owner.BotPeerId,
                    AnnotatorPersonality = owner.Personality,
                    ReasonTag = "act_boss",
                });
            }
        }

        return specs;
    }

    /// <summary>
    /// Renders a compact QuickDraw icon neatly beside <paramref name="spec"/>.TargetNode,
    /// strictly clamped inside <paramref name="parchment"/> so zero strokes cross off the paper!
    /// </summary>
    public static List<BotStrokeSegment> BuildRoomInterestIconStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        RoomInterestDoodleSpec spec,
        ParchmentBoundsInfo parchment,
        ulong seed) =>
        BuildRoomInterestIconStrokes(mapScreen, drawings, spec, parchment, seed, out _, out _);

    public static List<BotStrokeSegment> BuildRoomInterestIconStrokes(
        NMapScreen mapScreen,
        NMapDrawings drawings,
        RoomInterestDoodleSpec spec,
        ParchmentBoundsInfo parchment,
        ulong seed,
        out List<List<(float X, float Y)>> renderedLocalStrokes,
        out Rect2 renderedBoundsLocal)
    {
        renderedLocalStrokes = new List<List<(float X, float Y)>>();
        renderedBoundsLocal = default;

        NMapPoint? ui = MapDoodleCoordinator.TryFindMapPointNode(mapScreen, spec.TargetNode);
        if (ui == null || !GodotObject.IsInstanceValid(ui)) return new List<BotStrokeSegment>();

        Vector2 nodeCenter = MapDoodleCoordinator.GetNodeCenterInDrawings(ui, drawings);
        if (!float.IsFinite(nodeCenter.X) || !float.IsFinite(nodeCenter.Y)) return new List<BotStrokeSegment>();

        float iconSize = spec.TargetNode.PointType == MapPointType.Boss ? 66f : 50f;
        float halfIcon = iconSize * 0.54f;
        float offsetX = spec.TargetNode.PointType == MapPointType.Boss ? 76f : 56f;

        float sideDir = 1f;
        if (parchment.MapNodeBoundsLocal.Size.X > 10f)
        {
            sideDir = nodeCenter.X >= parchment.MapNodeBoundsLocal.GetCenter().X ? 1f : -1f;
        }

        Rect2? safeOpt = parchment.HasParchment ? parchment.ParchmentSafeLocal : (Rect2?)null;
        if (safeOpt.HasValue)
        {
            Rect2 safe = safeOpt.Value;
            bool fitsRight = (nodeCenter.X + offsetX + halfIcon <= safe.End.X)
                && !IntersectsAny(new Rect2(nodeCenter.X + offsetX - halfIcon, nodeCenter.Y - halfIcon, halfIcon * 2f, halfIcon * 2f), parchment.UiKeepoutsLocal, 8f);
            bool fitsLeft = (nodeCenter.X - offsetX - halfIcon >= safe.Position.X)
                && !IntersectsAny(new Rect2(nodeCenter.X - offsetX - halfIcon, nodeCenter.Y - halfIcon, halfIcon * 2f, halfIcon * 2f), parchment.UiKeepoutsLocal, 8f);

            if (sideDir > 0f && !fitsRight && fitsLeft) sideDir = -1f;
            else if (sideDir < 0f && !fitsLeft && fitsRight) sideDir = 1f;
        }

        Vector2 iconCenter = nodeCenter + new Vector2(sideDir * offsetX, -4f);
        if (safeOpt.HasValue)
        {
            iconCenter = MapCoDoodleGenerator.ClampLocalCenter(iconCenter, halfIcon + 4f, halfIcon + 4f, safeOpt);
        }

        return RenderQuickDrawStrokes(
            drawings,
            spec.QuickDrawClass,
            iconCenter,
            iconSize,
            spec.AnnotatorPersonality,
            seed,
            out renderedLocalStrokes,
            out renderedBoundsLocal,
            safeOpt);
    }

    // =========================================================================
    //  3. Idle Bot-to-Bot Marginalia Doodling (Strict Parchment Scroll Bounds!)
    // =========================================================================

    /// <summary>
    /// Picks an open marginalia spot STRICTLY inside the currently visible painted parchment scroll
    /// (<see cref="ParchmentBoundsInfo.VisibleParchmentSafeLocal"/>), clear of ALL <see cref="MapPoint"/>
    /// nodes, UI overlays (<c>_mapLegend</c>, <c>_drawingTools</c>, <see cref="MapColorLegendOverlay"/>),
    /// and existing human/bot doodles. NEVER draws off the paper into the dark void!
    /// </summary>
    public static bool TryPickVisibleMarginaliaZone(
        ParchmentBoundsInfo parchment,
        IReadOnlyList<Rect2> occupiedRects,
        int preferredSide, // -1 left half, +1 right half, 0 any
        Random rng,
        out Vector2 centerLocal,
        out float doodleSize,
        out int chosenSide)
    {
        centerLocal = Vector2.Zero;
        doodleSize = 96f;
        chosenSide = 0;

        if (Entry.Config != null && !Entry.Config.IdleMapDoodling)
        {
            return false;
        }

        if (!parchment.HasParchment || !parchment.HasVisibleParchment)
        {
            return false;
        }

        Rect2 visParchment = parchment.VisibleParchmentSafeLocal;
        if (visParchment.Size.X < 120f || visParchment.Size.Y < 100f)
        {
            return false;
        }

        float parchmentMidX = visParchment.GetCenter().X;
        float[] trySizes = { 96f, 80f };
        float[] yFracs = { 0.50f, 0.34f, 0.66f, 0.22f, 0.78f };

        for (int sIdx = 0; sIdx < trySizes.Length; sIdx++)
        {
            float sz = trySizes[sIdx];
            float half = sz * 0.52f;
            float leftEdgeX = visParchment.Position.X + half + 6f;
            float rightEdgeX = visParchment.End.X - half - 6f;
            if (leftEdgeX > rightEdgeX) continue;

            // Sample left & right outer parchment strips + slight inward pockets (where columns may be empty on visible rows!)
            float[] leftXs =
            {
                leftEdgeX,
                MathF.Min(rightEdgeX, leftEdgeX + 44f),
                MathF.Min(rightEdgeX, leftEdgeX + 92f),
            };
            float[] rightXs =
            {
                rightEdgeX,
                MathF.Max(leftEdgeX, rightEdgeX - 44f),
                MathF.Max(leftEdgeX, rightEdgeX - 92f),
            };

            List<(Vector2 Pos, float Score, int Side)> valid = new List<(Vector2, float, int)>(24);

            void ProbePoint(float x, float y, int side, float outerBonus)
            {
                float cy = Math.Clamp(y, visParchment.Position.Y + half + 6f, visParchment.End.Y - half - 6f);
                if (cy - half < visParchment.Position.Y || cy + half > visParchment.End.Y) return;
                if (x - half < visParchment.Position.X || x + half > visParchment.End.X) return;

                Vector2 cand = new Vector2(x, cy);
                Rect2 probe = new Rect2(cand.X - half, cand.Y - half, half * 2f, half * 2f);

                // Hard constraint 1: never touch UI overlays (_mapLegend, MapColorLegendOverlay, _drawingTools)
                if (IntersectsAny(probe, parchment.UiKeepoutsLocal, 12f)) return;

                // Hard constraint 2: never overlap existing human or bot doodles
                if (IntersectsAny(probe, occupiedRects, 14f)) return;

                // Hard constraint 3: stay cleanly clear of ALL actual MapPoint nodes
                float minNodeClearance = float.MaxValue;
                for (int n = 0; n < parchment.NodeCircles.Count; n++)
                {
                    var nc = parchment.NodeCircles[n];
                    float dist = cand.DistanceTo(nc.Center);
                    float clearance = dist - (nc.Radius + half + 10f);
                    if (clearance < 0f) return;
                    if (clearance < minNodeClearance) minNodeClearance = clearance;
                }

                float sidePref = (preferredSide != 0 && side == preferredSide) ? 90f : 0f;
                float jitter = (float)(rng.NextDouble() * 18.0);
                float score = MathF.Min(minNodeClearance, 140f) + outerBonus + sidePref + jitter;
                valid.Add((cand, score, side));
            }

            for (int yi = 0; yi < yFracs.Length; yi++)
            {
                float y = visParchment.Position.Y + visParchment.Size.Y * yFracs[yi];
                for (int xi = 0; xi < leftXs.Length; xi++)
                {
                    ProbePoint(leftXs[xi], y, side: -1, outerBonus: (2 - xi) * 18f);
                }
                for (int xi = 0; xi < rightXs.Length; xi++)
                {
                    ProbePoint(rightXs[xi], y, side: +1, outerBonus: (2 - xi) * 18f);
                }
            }

            if (valid.Count > 0)
            {
                valid.Sort((a, b) => b.Score.CompareTo(a.Score));
                int topK = Math.Min(valid.Count, preferredSide != 0 ? 2 : 4);
                var chosen = valid[rng.Next(topK)];
                centerLocal = chosen.Pos;
                doodleSize = sz + (float)(rng.NextDouble() * 8.0);
                chosenSide = chosen.Pos.X < parchmentMidX ? -1 : 1;
                return true;
            }
        }

        // Strict guarantee: if NO open on-parchment spot exists without hitting nodes or UI, skip instead of drawing off-paper!
        return false;
    }

    /// <summary>
    /// Converts a <see cref="QuickDrawLibrary"/> entry into organic, personality-wobbled
    /// <see cref="BotStrokeSegment"/>s ready to stream over STS2's map drawing protocol, strictly
    /// clamped inside <paramref name="parchmentSafeLocal"/> so zero strokes ever draw off the parchment!
    /// </summary>
    public static List<BotStrokeSegment> RenderQuickDrawStrokes(
        NMapDrawings drawings,
        string quickDrawClass,
        Vector2 centerLocal,
        float sizePx,
        string? personality,
        ulong seed,
        out List<List<(float X, float Y)>> renderedLocalStrokes,
        out Rect2 renderedBoundsLocal,
        Rect2? parchmentSafeLocal = null)
    {
        // First shift center strictly inward so the QuickDraw shape stays crisp and never squishes on an edge
        if (parchmentSafeLocal.HasValue)
        {
            float half = sizePx * 0.52f;
            centerLocal = MapCoDoodleGenerator.ClampLocalCenter(centerLocal, half + 4f, half + 4f, parchmentSafeLocal);
        }

        renderedLocalStrokes = new List<List<(float X, float Y)>>(4);
        renderedBoundsLocal = new Rect2(centerLocal.X - sizePx * 0.5f, centerLocal.Y - sizePx * 0.5f, sizePx, sizePx);
        List<BotStrokeSegment> segments = new List<BotStrokeSegment>(6);

        int variants = QuickDrawLibrary.GetVariantCount(quickDrawClass);
        if (variants <= 0) return segments;

        int varIdx = (int)(MixHash(seed ^ 0x47514431UL) % (ulong)variants);
        List<List<Vector2>> normStrokes = QuickDrawLibrary.GetNormalizedStrokes(quickDrawClass, varIdx);
        if (normStrokes.Count == 0) return segments;

        MapCoDoodleGenerator.StrokeStyle style = MapCoDoodleGenerator.GetStyleForPersonality(personality);
        float tiltRad = (HashUnit(seed, 1UL) * 2f - 1f) * 0.12f;
        float cosT = MathF.Cos(tiltRad);
        float sinT = MathF.Sin(tiltRad);
        float wobbleAmp = Math.Clamp(style.JitterPx * 0.72f, 0.45f, 2.25f) * (sizePx / 110f);

        float minX = float.MaxValue, minY = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue;

        for (int si = 0; si < normStrokes.Count; si++)
        {
            List<Vector2> src = normStrokes[si];
            if (src.Count < 2) continue;

            List<Vector2> netPts = new List<Vector2>(src.Count);
            List<(float X, float Y)> localPts = new List<(float X, float Y)>(src.Count);

            for (int pi = 0; pi < src.Count; pi++)
            {
                Vector2 n = src[pi] * sizePx;
                float rx = n.X * cosT - n.Y * sinT;
                float ry = n.X * sinT + n.Y * cosT;

                float jx = (HashUnit(seed, (ulong)(si * 97 + pi * 3 + 11)) * 2f - 1f) * wobbleAmp;
                float jy = (HashUnit(seed, (ulong)(si * 97 + pi * 3 + 53)) * 2f - 1f) * wobbleAmp;
                Vector2 local = new Vector2(centerLocal.X + rx + jx, centerLocal.Y + ry + jy);

                if (parchmentSafeLocal.HasValue)
                {
                    local = MapCoDoodleGenerator.ClampLocalPoint(local, parchmentSafeLocal);
                }

                if (local.X < minX) minX = local.X;
                if (local.Y < minY) minY = local.Y;
                if (local.X > maxX) maxX = local.X;
                if (local.Y > maxY) maxY = local.Y;

                localPts.Add((local.X, local.Y));
                netPts.Add(MapCoDoodleGenerator.ToClampedNetPosition(drawings, local, parchmentSafeLocal));
            }

            if (netPts.Count >= 2)
            {
                renderedLocalStrokes.Add(localPts);
                bool hasMore = si + 1 < normStrokes.Count;
                segments.Add(new BotStrokeSegment
                {
                    NetPoints = netPts,
                    IsAtomic = false,
                    PostPauseMs = hasMore ? 115UL : 0UL,
                });
            }
        }

        if (minX < maxX && minY < maxY)
        {
            renderedBoundsLocal = new Rect2(minX, minY, maxX - minX, maxY - minY);
        }
        return segments;
    }

    /// <summary>
    /// Beat 2: Bot B watches Bot A finish its idle doodle, runs Pure-C# <see cref="SketchClassifier"/>
    /// on Bot A's rendered strokes, drops a dry reaction, and adds a tiny crown, campfire, or 'X'
    /// strictly clamped inside the parchment scroll!
    /// </summary>
    public static (string ReactionLine, List<BotStrokeSegment> FollowupStrokes, List<List<(float X, float Y)>> FollowupLocalStrokes, string FollowupTag, Rect2 FollowupBoundsLocal, SketchPrediction Pred)
        BuildBotBWatchReaction(
            RunState run,
            NMapDrawings drawings,
            IdleDoodleSession session,
            ParchmentBoundsInfo parchment,
            Random rng)
    {
        SketchPrediction pred = default;
        SketchClassifier? clf = SketchClassifier.TryGetShared();
        if (clf != null && session.RenderedStrokesLocal.Count > 0)
        {
            var sw = Stopwatch.StartNew();
            pred = clf.Classify(session.RenderedStrokesLocal);
            sw.Stop();
            BotSreTelemetry.RecordSketchCnn(
                sw.Elapsed.TotalMilliseconds,
                pred.IsValid ? pred.Top1Label : "invalid",
                pred.IsValid ? pred.Top1Prob : 0f,
                "bot_watch");
        }

        int minHp = GetMinAliveHp(run, out _);
        int floor = Math.Max(1, run.TotalFloor + 1);
        bool top1Usable = pred.IsValid && !IsUnknownSketchLabel(pred.Top1Label) && !IsSusDoodleLabel(pred.Top1Label);
        bool top2Usable = pred.IsValid && !IsUnknownSketchLabel(pred.Top2Label) && !IsSusDoodleLabel(pred.Top2Label);
        string recognized = top1Usable ? pred.Top1Label : session.IntendedClass;
        string second = top2Usable ? pred.Top2Label : "blob";
        string plural = PluralizeLabel(recognized);
        bool confident = top1Usable && pred.Top1Prob >= BotWatchConfidenceThreshold;

        string line;
        if (!confident && pred.IsValid)
        {
            line = rng.Next(3) switch
            {
                0 => $"is that supposed to be a {recognized} or a {second}?",
                1 => $"genuinely what is that, a {recognized}?",
                _ => $"we're stalling on floor {floor} for whatever that {recognized} is.",
            };
        }
        else if (string.Equals(session.BotBPersonality, BotPersonality.Tryhard, StringComparison.Ordinal)
            || string.Equals(session.BotBPersonality, BotPersonality.Stoic, StringComparison.Ordinal))
        {
            line = rng.Next(4) switch
            {
                0 => $"we're at {minHp} hp stop drawing {plural}.",
                1 => $"is that supposed to be a {recognized}?",
                2 => $"did you really just draw a {recognized} on floor {floor}.",
                _ => $"nice {recognized}. can we play the game now?",
            };
        }
        else
        {
            line = rng.Next(4) switch
            {
                0 => $"is that supposed to be a {recognized}?",
                1 => $"we're at {minHp} hp stop drawing {plural}.",
                2 => $"okay that {recognized} actually goes kinda hard.",
                _ => $"not the {recognized} in the margin.",
            };
        }

        List<BotStrokeSegment> followup = new List<BotStrokeSegment>();
        List<List<(float X, float Y)>> followupLocal = new List<List<(float X, float Y)>>();
        string tag = "none";
        Rect2 followupBounds = session.DoodleBoundsLocal;
        Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;

        // ~78% chance Bot B adds a tiny crown, campfire, or critic 'X' (preferring 'X' for Tryhard/Stoic and crown for HypeMan/Balanced)
        if (rng.NextDouble() < 0.78)
        {
            ulong seed = unchecked(session.BotBPeerId ^ ((ulong)floor * 0xBF58476D1CE4E5B9UL) ^ (ulong)rng.Next());
            bool isCritic = string.Equals(session.BotBPersonality, BotPersonality.Tryhard, StringComparison.Ordinal)
                || string.Equals(session.BotBPersonality, BotPersonality.Stoic, StringComparison.Ordinal);
            int roll = isCritic ? (rng.Next(3) == 0 ? 0 : 2) : rng.Next(3);

            if (roll == 0)
            {
                Vector2 crownCenter = PickInwardPairedCenter(session.DoodleBoundsLocal, 44f, PairPlacement.Above, parchment);
                followup = RenderQuickDrawStrokes(drawings, "crown", crownCenter, 44f, session.BotBPersonality, seed, out followupLocal, out followupBounds, safeOpt);
                tag = "crown";
            }
            else if (roll == 1)
            {
                Vector2 fireCenter = PickInwardPairedCenter(session.DoodleBoundsLocal, 42f, PairPlacement.Beside, parchment);
                followup = RenderQuickDrawStrokes(drawings, "campfire", fireCenter, 42f, session.BotBPersonality, seed, out followupLocal, out followupBounds, safeOpt);
                tag = "campfire";
            }
            else
            {
                followup = BuildSmallCriticX(drawings, session.DoodleBoundsLocal, seed, safeOpt);
                followupBounds = session.DoodleBoundsLocal;
                tag = "critic_x";
            }
        }

        return (line, followup, followupLocal, tag, followupBounds, pred);
    }

    /// <summary>
    /// Beat 3 banter when Bot A petty-draws a second copy after Bot B 'X'd their art!
    /// </summary>
    public static string BuildBeat3PettyRedrawLine(string intendedClass, Random rng) => rng.Next(3) switch
    {
        0 => "don't touch my art.",
        1 => $"fine, drawing another {intendedClass}.",
        _ => "you can't stop me, making a second one.",
    };

    /// <summary>
    /// Beat 3 banter when Bot C steps in with a rival doodle on the opposite parchment margin!
    /// </summary>
    public static string BuildBeat3RivalLine(bool wasCrowned, Random rng) => wasCrowned
        ? rng.Next(3) switch
        {
            0 => "watch a real artist.",
            1 => "that got a crown? hold on.",
            _ => "alright my turn, watch a real artist.",
        }
        : rng.Next(2) switch
        {
            0 => "watch a real artist.",
            _ => "i can do way better than that.",
        };

    /// <summary>
    /// Beat 4 closing 1-liner (zero extra drawings — hard cap at 4 beats per floor!).
    /// </summary>
    public static string BuildBeat4ClosingLine(
        RunState run,
        IdleDoodleSession session,
        Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        if (string.Equals(session.EscalationKind, "petty_redraw", StringComparison.Ordinal))
        {
            string plural = PluralizeLabel(session.IntendedClass);
            return rng.Next(3) switch
            {
                0 => $"we are genuinely never leaving floor {floor}.",
                1 => $"two {plural}. zero map progress.",
                _ => "alright i give up, enjoy your art gallery.",
            };
        }

        SketchPrediction pred = default;
        SketchClassifier? clf = SketchClassifier.TryGetShared();
        if (clf != null && session.Beat3RenderedStrokes.Count > 0)
        {
            var sw = Stopwatch.StartNew();
            pred = clf.Classify(session.Beat3RenderedStrokes);
            sw.Stop();
            BotSreTelemetry.RecordSketchCnn(
                sw.Elapsed.TotalMilliseconds,
                pred.IsValid ? pred.Top1Label : "invalid",
                pred.IsValid ? pred.Top1Prob : 0f,
                "bot_beat4");
        }
        string label = (pred.IsValid && !IsUnknownSketchLabel(pred.Top1Label) && !IsSusDoodleLabel(pred.Top1Label))
            ? pred.Top1Label
            : session.Beat3Class;
        return rng.Next(3) switch
        {
            0 => $"okay fine, that {label} actually wins.",
            1 => $"cool {label}, can we please pick a floor now.",
            _ => $"your {label} is still worse than mine.",
        };
    }

    /// <summary>
    /// Builds a tiny crown, campfire, or critic 'X' over an existing bot doodle for Level 4–5 continuous idle loops.
    /// Strictly clamped inside <paramref name="parchment"/>.
    /// </summary>
    public static (List<BotStrokeSegment> Strokes, List<List<(float X, float Y)>> LocalStrokes, string ActionTag, Rect2 BoundsLocal)
        BuildIdleLoopCritiqueDoodle(
            NMapDrawings drawings,
            BotDrawnRecord target,
            string criticPersonality,
            ParchmentBoundsInfo parchment,
            ulong seed,
            Random rng)
    {
        Rect2? safeOpt = parchment.HasParchment ? parchment.EffectiveSafeLocal : (Rect2?)null;
        bool isCritic = string.Equals(criticPersonality, BotPersonality.Tryhard, StringComparison.Ordinal)
            || string.Equals(criticPersonality, BotPersonality.Stoic, StringComparison.Ordinal);
        int roll = isCritic ? (rng.Next(3) == 0 ? 0 : 2) : rng.Next(3);

        if (roll == 0)
        {
            Vector2 c = PickInwardPairedCenter(target.Bounds, 44f, PairPlacement.Above, parchment);
            List<BotStrokeSegment> s = RenderQuickDrawStrokes(drawings, "crown", c, 44f, criticPersonality, seed, out var loc, out Rect2 b, safeOpt);
            return (s, loc, "crown", b);
        }
        if (roll == 1)
        {
            Vector2 c = PickInwardPairedCenter(target.Bounds, 42f, PairPlacement.Beside, parchment);
            List<BotStrokeSegment> s = RenderQuickDrawStrokes(drawings, "campfire", c, 42f, criticPersonality, seed, out var loc, out Rect2 b, safeOpt);
            return (s, loc, "campfire", b);
        }
        List<BotStrokeSegment> x = BuildSmallCriticX(drawings, target.Bounds, seed, safeOpt);
        return (x, new List<List<(float X, float Y)>>(), "critic_x", target.Bounds);
    }

    /// <summary>
    /// Crisp fallback banter for Level 4–5 continuous map-idle beats (Beats 5..14) when SpireGPT isn't loaded.
    /// </summary>
    public static string BuildContinuousIdleLoopBanterLine(
        RunState run,
        string speakerPers,
        string actionKind, // "draw" | "crown" | "campfire" | "critic_x" | "banter"
        string artLabel,
        Random rng)
    {
        int floor = Math.Max(1, run.TotalFloor + 1);
        string l = string.IsNullOrWhiteSpace(artLabel) ? "doodle" : artLabel.Trim().ToLowerInvariant();
        string norm = BotPersonality.Normalize(speakerPers);

        if (actionKind == "draw")
        {
            return norm switch
            {
                BotPersonality.Gremlin => rng.Next(2) == 0 ? $"adding a {l} to the museum, try and stop me." : $"nobody picked a floor so here's a {l}.",
                BotPersonality.HypeMan => $"fresh {l} for the floor {floor} gallery!!",
                BotPersonality.Tryhard => $"fine, if we're stalling on floor {floor} i'm drawing a {l}.",
                BotPersonality.Stoic => $"drew a {l}. still waiting.",
                BotPersonality.Clown => rng.Next(2) == 0 ? $"drew a {l}. the bit required it." : $"added a {l}. trust the circus.",
                _ => rng.Next(2) == 0 ? $"my turn, adding a {l} to the margin." : $"floor {floor} art club: here's a {l}.",
            };
        }
        if (actionKind == "critic_x")
        {
            return norm switch
            {
                BotPersonality.Gremlin => $"vetoing your {l}. mine's better.",
                BotPersonality.Stoic => $"crossed out the {l}.",
                BotPersonality.Clown => $"honk. vetoed the {l}. next question.",
                _ => rng.Next(2) == 0 ? $"crossing out that {l}, we have a boss to fight." : $"sorry, that {l} had to go.",
            };
        }
        if (actionKind == "crown")
        {
            return norm switch
            {
                BotPersonality.HypeMan => $"crowning that {l}!! pure masterpiece!!",
                BotPersonality.Stoic => $"crowned the {l}. acceptable.",
                BotPersonality.Clown => $"crowned the {l}. fine circus art.",
                _ => $"gave that {l} a crown. still need a room though.",
            };
        }
        if (actionKind == "campfire")
        {
            return $"put a campfire next to the {l}, we're clearly camping on floor {floor}.";
        }
        return rng.Next(4) switch
        {
            0 => $"we've turned floor {floor} into an art gallery.",
            1 => "just hanging out on the map until you click a room.",
            2 => "out of margin space, pick a floor whenever.",
            _ => $"floor {floor} map-staring championship continues.",
        };
    }

    /// <summary>
    /// Crisp personality-flavored fallback lines for staggered Bot B / Bot C canvas pile-on replies.
    /// </summary>
    public static string BuildCanvasPileOnFallbackLine(
        string speakerPers,
        int stepIndex, // 1 = Bot B, 2 = Bot C
        bool isDeface,
        bool isPhallic,
        string artLabel,
        Random rng)
    {
        string norm = BotPersonality.Normalize(speakerPers);
        string l = string.IsNullOrWhiteSpace(artLabel) ? "doodle" : artLabel.Trim().ToLowerInvariant();

        if (isDeface)
        {
            return norm switch
            {
                BotPersonality.Gremlin => stepIndex >= 2 ? "HAHAHA map vandalism war!! i'm grabbing my pen!!" : "ooh you just crossed out their art, bold move!",
                BotPersonality.HypeMan => "dramatic map beef!! i'm here for it!!",
                BotPersonality.Tryhard => "can we channel that pen energy into picking a route?",
                BotPersonality.Stoic => stepIndex >= 2 ? "chaos." : "deserves it.",
                BotPersonality.Clown => "the circus has spoken. bold vandalism.",
                _ => stepIndex >= 2 ? "we are never leaving this map screen." : $"rough, they worked hard on that {l}.",
            };
        }
        if (isPhallic)
        {
            return norm switch
            {
                BotPersonality.Gremlin => "10/10 no notes, put it in the louvre!!",
                BotPersonality.Tryhard => "every single run. without fail.",
                BotPersonality.Stoic => "classic.",
                BotPersonality.HypeMan => "squad morale +100, pathing 0!!",
                BotPersonality.Clown => "honk. next question.",
                _ => stepIndex >= 2 ? "alright we've all seen it, pick a floor." : "knew that was coming the second the map opened.",
            };
        }
        return norm switch
        {
            BotPersonality.Gremlin => stepIndex >= 2 ? "wait let me add to it too!!" : $"okay wait that {l} actually goes hard!",
            BotPersonality.HypeMan => stepIndex >= 2 ? "ENTIRE SQUAD APPROVES THIS MASTERPIECE!!" : $"certified floor art!! love the {l}!!",
            BotPersonality.Tryhard => stepIndex >= 2 ? "art critique concluded. click a node." : $"solid {l}. now let's talk pathing.",
            BotPersonality.Stoic => stepIndex >= 2 ? "enough art. climb." : "not bad.",
            BotPersonality.Clown => stepIndex >= 2 ? "trust the circus. still not clicking a floor." : $"fine {l}. calculated. do not check the math.",
            _ => stepIndex >= 2
                ? (rng.Next(2) == 0 ? "three critics, zero floors picked." : "alright art gallery's closed, pick a room.")
                : (rng.Next(2) == 0 ? $"honestly better {l} than i could draw." : $"wait i kinda see the {l}."),
        };
    }

    public static ulong BotBReactionDelayMs => BotBWatchReactionDelayMs;

    // =========================================================================
    //  Helpers (Viewport Projection, Small Critic 'X', HP / Pluralization)
    // =========================================================================

    public static bool TryGetVisibleMapRectLocal(NMapScreen mapScreen, NMapDrawings drawings, out Rect2 visLocal)
    {
        visLocal = default;
        if (mapScreen == null || drawings == null) return false;
        if (!GodotObject.IsInstanceValid(mapScreen) || !GodotObject.IsInstanceValid(drawings)) return false;

        try
        {
            Rect2 vp = mapScreen.GetViewportRect();
            if (vp.Size.X < 100f || vp.Size.Y < 100f) return false;
            Transform2D drawInv = drawings.GetGlobalTransform().Inverse();
            Vector2 p0 = drawInv * vp.Position;
            Vector2 p1 = drawInv * (vp.Position + vp.Size);
            if (!float.IsFinite(p0.X) || !float.IsFinite(p0.Y) || !float.IsFinite(p1.X) || !float.IsFinite(p1.Y))
            {
                return false;
            }
            float minX = MathF.Min(p0.X, p1.X);
            float minY = MathF.Min(p0.Y, p1.Y);
            float maxX = MathF.Max(p0.X, p1.X);
            float maxY = MathF.Max(p0.Y, p1.Y);
            visLocal = new Rect2(minX, minY, maxX - minX, maxY - minY);
            return visLocal.Size.X > 100f && visLocal.Size.Y > 100f;
        }
        catch
        {
            return false;
        }
    }

    private static MapPoint? FindUpcomingNodeOnRoutes(
        IReadOnlyList<PlannedActRoute> routes,
        MapPointType kind,
        int maxIndex,
        HashSet<MapCoord> used,
        Func<MapPoint, bool> filter)
    {
        for (int idx = 0; idx <= maxIndex; idx++)
        {
            for (int r = 0; r < routes.Count; r++)
            {
                var nodes = routes[r].Nodes;
                if (idx >= nodes.Count) continue;
                MapPoint pt = nodes[idx];
                if (pt.PointType == kind && !used.Contains(pt.coord) && filter(pt))
                {
                    return pt;
                }
            }
        }
        return null;
    }

    public static List<BotStrokeSegment> BuildSmallCriticX(
        NMapDrawings drawings,
        Rect2 bounds,
        ulong seed,
        Rect2? parchmentSafeLocal = null)
    {
        float half = Math.Clamp(MathF.Min(bounds.Size.X, bounds.Size.Y) * 0.34f, 18f, 34f);
        Vector2 c = MapCoDoodleGenerator.ClampLocalCenter(bounds.GetCenter(), half + 4f, half + 4f, parchmentSafeLocal);
        List<Vector2> s1 = new List<Vector2>(3)
        {
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2(-half, -half), parchmentSafeLocal),
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2((HashUnit(seed, 1UL) - 0.5f) * 3f, (HashUnit(seed, 2UL) - 0.5f) * 3f), parchmentSafeLocal),
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2(half, half), parchmentSafeLocal),
        };
        List<Vector2> s2 = new List<Vector2>(3)
        {
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2(half, -half), parchmentSafeLocal),
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2((HashUnit(seed, 3UL) - 0.5f) * 3f, (HashUnit(seed, 4UL) - 0.5f) * 3f), parchmentSafeLocal),
            MapCoDoodleGenerator.ToClampedNetPosition(drawings, c + new Vector2(-half, half), parchmentSafeLocal),
        };
        return new List<BotStrokeSegment>(2)
        {
            new BotStrokeSegment { NetPoints = s1, IsAtomic = true, PostPauseMs = 60UL },
            new BotStrokeSegment { NetPoints = s2, IsAtomic = true, PostPauseMs = 0UL },
        };
    }

    private static int GetMinAliveHp(RunState run, out int maxHp)
    {
        int bestHp = 50;
        maxHp = 80;
        float bestFrac = 2f;
        if (run?.Players == null) return bestHp;
        for (int i = 0; i < run.Players.Count; i++)
        {
            Player p = run.Players[i];
            if (p?.Creature == null || !p.Creature.IsAlive || p.Creature.MaxHp <= 0) continue;
            float f = (float)p.Creature.CurrentHp / p.Creature.MaxHp;
            if (f < bestFrac)
            {
                bestFrac = f;
                bestHp = p.Creature.CurrentHp;
                maxHp = p.Creature.MaxHp;
            }
        }
        return bestHp;
    }

    private static string PluralizeLabel(string label)
    {
        string l = label.Trim().ToLowerInvariant();
        return l switch
        {
            "fish" => "fish",
            "octopus" => "octopuses",
            "cactus" => "cacti",
            "smiley face" => "smiley faces",
            "coffee cup" => "coffee cups",
            "hourglass" => "hourglasses",
            "compass" => "compasses",
            "box" => "boxes",
            _ when l.EndsWith("s", StringComparison.Ordinal) => l + "es",
            _ => l + "s",
        };
    }

    private static ulong MixHash(ulong seed)
    {
        unchecked
        {
            seed += 0x9E3779B97F4A7C15UL;
            seed = (seed ^ (seed >> 30)) * 0xBF58476D1CE4E5B9UL;
            seed = (seed ^ (seed >> 27)) * 0x94D049BB133111EBUL;
            return seed ^ (seed >> 31);
        }
    }

    private static float HashUnit(ulong seed, ulong salt)
    {
        ulong h = MixHash(seed ^ (salt * 0x9E3779B97F4A7C15UL));
        return (h & 0xFFFFUL) / 65535f;
    }
}
