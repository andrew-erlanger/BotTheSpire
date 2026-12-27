using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.PureCs.Telemetry;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Ui;

/// <summary>
/// 👁 Shinigami Eyes: a live neural glass-box HUD showing how SpireNet reads the current screen, drawn in a deliberately
/// alien neon-red cyber language (0 px corners, 1 px hairlines, <c>#FF003C</c> / <c>#FF1E56</c> / white-hot on translucent
/// obsidian) that can never be mistaken for STS2's parchment / gold UI or the Tutor's gold / teal <c>%</c> pills.
/// Toggled with <c>F7</c> or from Options / BotHub / the deck's 👁 tab, persisted as <see cref="Config.ShinigamiMode"/>.
/// <list type="number">
/// <item><b>Center-top neural flow strip</b> (combat only, click-through, ~540×108·s in the dead space under the top bar
/// and relic strip): an <c>IN → L0 … L7 → OUT</c> Transformer flow visualizer (per-layer residual L2 bar + per-head focus
/// micro-grid, with a white-hot forward-pass wave sweeping layer-by-layer on every new inference and a soft heartbeat
/// ripple in between), a compact 51-bin HL-Gauss value waveform, and an <c>ATTN TOP-3</c> / co-op <c>MIND</c> readout.</item>
/// <item><b>Scan reticles</b> on the top attended hand cards, enemies, relics and teammates: four tight L-shaped neon corner
/// brackets plus an in-box <b>upper-left</b> heat indicator (4-pip micro-bar on relics / narrow boxes &lt; 56 px, compact
/// <c>α.28</c> / <c>▮▮▮▯ α.28</c> tag on larger boxes — never a <c>%</c>, never hanging outside the box, never overlapping
/// HP bars or neighboring relics).</item>
/// <item><b>Compact 👁 tab card</b> docked inside the Tabbed Control Deck (<see cref="DockHudInto"/>): strip status,
/// model / latency / shadow-tap state and per-bot co-op mind-read bars (~80 px, keeps the deck short).</item>
/// </list>
/// The local seat's combat read is <b>pinned for the whole combat</b> (<see cref="ShinigamiTelemetryHub.SelectPinnedForSeat"/>),
/// every activation / bin / reticle value glides with frame-rate independent smoothing, and a backstop seat probe makes sure
/// each new local board gets a glass-box read even when Live Tutor had already pre-warmed it before the HUD was turned on.
/// Built from stock Godot controls only (no <see cref="Control"/> subclassing), every control <c>MouseFilter = Ignore</c>.
/// Attached directly on STS2's Layer 0 scene tree behind primary game UI (creature brackets inside <c>NCombatRoom</c> before
/// <c>NCombatUi</c> and trimmed against all HP bars / intents; hand-card brackets inside <c>NCombatUi</c> right after <c>Hand</c>;
/// relic brackets and flow strip inside <c>NGame</c> right before <c>HoverTipsContainer</c>), and suppressed whenever the map,
/// overlays, or inspect screens cover combat. When OFF, <see cref="Tick"/> only polls the hotkey.
/// </summary>
public sealed class ShinigamiOverlay
{
    // ---- Neon cyber palette: maximally opposite STS2's warm parchment / antique gold / sea-teal
    private static readonly Color NeonRed = new Color(1f, 0f, 0.235f, 1f);             // #FF003C
    private static readonly Color HotCrimson = new Color(1f, 0.118f, 0.337f, 1f);      // #FF1E56
    private static readonly Color LaserPink = new Color(1f, 0.302f, 0.475f, 1f);       // #FF4D79
    private static readonly Color PinkRed = new Color(1f, 0.322f, 0.467f, 1f);         // #FF5277
    private static readonly Color HotMagenta = new Color(1f, 0.169f, 0.839f, 1f);      // #FF2BD6
    private static readonly Color WhiteHot = new Color(1f, 0.941f, 0.953f, 1f);        // #FFF0F3
    private static readonly Color Obsidian = new Color(0.024f, 0.020f, 0.039f, 0.72f); // rgba(6, 5, 10, 0.72)
    private static readonly Color TagBg = new Color(0.024f, 0.020f, 0.039f, 0.851f);   // #06050AD9
    private static readonly Color InkOutline = new Color(0.012f, 0f, 0.02f, 0.95f);
    private static readonly Color CellOff = new Color(0.16f, 0f, 0.045f, 0.85f);
    private static readonly Color TrackOff = new Color(0.20f, 0f, 0.06f, 0.55f);

    private const int MaxReticles = 6;
    private const int RankDepth = 24;
    private const int MaxBins = 64;
    private const int MaxLayers = 16;
    private const int MaxHeads = 16;
    private const int DefaultLayers = 8;
    private const int DefaultHeads = 8;
    private const int MaxCoopBots = 3;
    private const long PreferLocalWindowMs = 6000;
    private const ulong CoopRefreshMs = 250;
    private const ulong ResolveRefreshMs = 66;
    private const long ProbeGraceMs = 450;
    private const long ProbeMinIntervalMs = 250;
    private const float SweepSec = 0.62f;
    private const float HeartbeatPeriodSec = 2.6f;
    private const float HeartbeatSweepSec = 0.9f;
    private const float HeartbeatAmp = 0.42f;

    private readonly Config _cfg;
    private readonly CanvasLayer _layer; // parking parent for _card until docked (stays hidden; gameplay visuals live on Layer 0)

    // Layer-0 scene-tree hosts (render behind STS2 primary HUD: HP bars, hand cards, tooltips, modals, and BotTheSpire CanvasLayers)
    private Control? _stripHost;
    private NGame? _attachedGame;
    private Control? _worldHost;
    private NCombatRoom? _attachedRoom;
    private Control? _cardHost;
    private NCombatUi? _attachedCombatUi;
    private int _tinyFontSize = 9;
    private const int MaxObstacles = 64;
    private readonly HudRect[] _obstacles = new HudRect[MaxObstacles];
    private int _obstacleCount;
    private readonly HudRect[] _hpBarHud = new HudRect[MaxObstacles];
    private int _hpBarHudCount;
    private readonly HudRect[] _candBoxes = new HudRect[MaxReticles];
    private readonly HudRect[] _candTags = new HudRect[MaxReticles];
    private readonly ShinigamiEntityKind[] _candKinds = new ShinigamiEntityKind[MaxReticles];
    private readonly HashSet<Creature> _seenObstacleCreatures = new HashSet<Creature>();
    private readonly List<Rect2> _hpBarScratch = new List<Rect2>(12);
    private readonly List<(Control? Nameplate, Control? Powers, Control? Intent)> _deferredObstacleNodes = new List<(Control?, Control?, Control?)>(12);
    private static ulong _lastHpBarWarnMs;

    // ---- Center-top strip
    private readonly Panel _strip;
    private readonly StyleBoxFlat _stripStyle;
    private readonly ColorRect _stripAccent;
    private readonly Label _hdrTitle;
    private readonly Label _hdrStatus;
    private readonly ColorRect _divA;
    private readonly ColorRect _divB;
    // LEFT: Transformer flow
    private readonly ColorRect _inNode;
    private readonly ColorRect _outNode;
    private readonly ColorRect[] _conduits = new ColorRect[MaxLayers + 1];
    private readonly ColorRect[] _resTracks = new ColorRect[MaxLayers];
    private readonly ColorRect[] _resBars = new ColorRect[MaxLayers];
    private readonly ColorRect[] _cells = new ColorRect[MaxLayers * MaxHeads];
    private readonly ColorRect _packet;
    private readonly Label _flowLbl;
    // CENTER: value waveform
    private readonly Label _vHdr;
    private readonly ColorRect _scopeBg;
    private readonly ColorRect[] _bars = new ColorRect[MaxBins];
    private readonly Line2D _curve;
    private readonly ColorRect _mean;
    private readonly Label _vFoot;
    // RIGHT: readout
    private readonly Label _readout;

    // ---- Compact 👁 tab card
    private readonly PanelContainer _card;
    private readonly StyleBoxFlat _cardStyle;
    private readonly Label _cardTitle;
    private readonly Label _cardStatus;
    private readonly CoopRow[] _coopRows = new CoopRow[MaxCoopBots];

    private sealed class CoopRow
    {
        public Control Root = null!;
        public Label Name = null!;
        public readonly ColorRect[] Bg = new ColorRect[4];
        public readonly ColorRect[] Fill = new ColorRect[4];
        public readonly Label[] Tag = new Label[4];
        public Label Stats = null!;
    }

    // ---- Scan reticles
    private sealed class Reticle
    {
        public Control Root = null!;
        public readonly ColorRect[] Seg = new ColorRect[8];
        public Label Tag = null!;
        public StyleBoxFlat TagStyle = null!;
        public Panel MicroBg = null!;
        public StyleBoxFlat MicroStyle = null!;
        public readonly ColorRect[] MicroPips = new ColorRect[ShinigamiBracketLayout.MicroPipCount];
        public Control? Anchor;
        public ShinigamiEntityKind Kind;
        public Rect2 Rect;
        public float Weight;  // smoothed intensity (0..1)
        public float Target;  // target intensity (0 = fading out)
        public float Alpha;   // displayed α (entity-renormalized attention weight)
        public float Lock;    // 0 → 1 lock-in animation
        public int Rank;
        public bool Shown;
        public string TagText = "";
        public string MeasureAlphaKey = "";
        public Vector2 FullTagSize;
        public Vector2 CompactTagSize;
    }
    private readonly Reticle[] _reticles = new Reticle[MaxReticles];

    private struct ReticleTarget
    {
        public Control Anchor;
        public ShinigamiEntityKind Kind;
        public float Rel;
        public float Alpha;
        public int Rank;
    }
    private readonly ReticleTarget[] _targets = new ReticleTarget[MaxReticles];

    // ---- State
    private bool _keyWasDown;
    private bool _visible;
    private bool _docked;
    private float _scale = -1f;
    private float _cardW = 272f;
    private float _coopRowH = 16f;
    private ShinigamiStripBounds _bounds;
    private float _layoutW = -1f, _layoutH = -1f;
    private int _layoutL = -1, _layoutH2 = -1, _layoutBins = -1;
    private float _stripFade;
    private ulong _lastUs;
    private float _clock;
    private ulong _lastCoopMs;
    private ulong _lastResolveMs;
    private ulong _lastErrLogMs;
    private ulong _lastProbeKeepoutMs;
    private bool _keepoutsProbed;
    private float _probeSafeTop = float.NaN;
    private float _probeRelicsBottom = float.NaN;
    private Rect2? _probeDeck;

    // Combat pin
    private long _combatSinceMs = -1;
    private NeuralTelemetrySnapshot? _snap;
    private long _shownSeq = -1;

    // Ranked entity cache (per attention snapshot)
    private long _rankSeq = -1;
    private AttendedEntity[] _ranked = Array.Empty<AttendedEntity>();
    private int _rankHandCount = -1;

    // Smoothed neural state
    private int _L = DefaultLayers, _H = DefaultHeads, _nBins;
    private readonly float[] _resTarget = new float[MaxLayers];
    private readonly float[] _resSmooth = new float[MaxLayers];
    private readonly float[] _headTarget = new float[MaxLayers * MaxHeads];
    private readonly float[] _headSmooth = new float[MaxLayers * MaxHeads];
    private readonly float[] _binTarget = new float[MaxBins];
    private readonly float[] _binSmooth = new float[MaxBins];
    private float _meanTarget = float.NaN, _meanSmooth = float.NaN;
    private float _waveT = 99f;
    private bool _hasGlass;

    // Flow layout cache (strip-local)
    private float _flowX0, _flowY0, _flowW, _flowGh, _nodeW, _colW, _resW, _cellW, _cellH, _conduitW, _gap1;
    private float _scopeX0, _scopeY0, _scopeW, _scopeH;

    // Glass-box seat probe (backstop)
    private ulong _boardSig;
    private long _boardChangedAtMs;
    private long _eligibleSinceMs;
    private ulong _probedSig;
    private int _probeInflight;
    private long _probeFires;
    private long _lastProbeFireMs;

    private string _mindLine = "";
    private readonly StringBuilder _sb = new StringBuilder(512);

    public bool IsVisible => _visible;

    /// <summary><c>true</c> once the compact status card lives inside the Tabbed Control Deck's 👁 tab.</summary>
    public bool IsDocked => _docked;

    /// <summary>
    /// Re-parents the compact 👁 status card (strip state, model / latency / shadow-tap status, per-bot co-op mind read)
    /// into <paramref name="host"/> — the deck's 👁 tab body. The neural flow strip and scan reticles always stay on this
    /// overlay's own full-screen layer (center-top dead space), so the deck stays short and usable.
    /// </summary>
    public void DockHudInto(Control host)
    {
        if (host == null || !GodotObject.IsInstanceValid(host) || !GodotObject.IsInstanceValid(_card)) return;
        _card.GetParent()?.RemoveChild(_card);
        host.AddChild(_card);
        _card.Position = Vector2.Zero;
        _card.Visible = _visible;
        _docked = true;
        _scale = -1f;
    }

    public ShinigamiOverlay(Node parent, Config cfg)
    {
        _cfg = cfg;
        _layer = new CanvasLayer { Name = "BotTheSpireShinigamiEyes", Layer = 107, Visible = false };
        parent.AddChild(_layer);

        for (int i = 0; i < MaxReticles; i++) _reticles[i] = CreateReticle(i);

        // ---- Strip
        _stripStyle = NeonBox(Obsidian, new Color(NeonRed, 0.85f), 1, 0, 0);
        _stripStyle.ShadowColor = new Color(NeonRed, 0.16f);
        _stripStyle.ShadowSize = 6;
        _strip = Ig(new Panel { Name = "ShinigamiNeuralStrip", Visible = false });
        _strip.AddThemeStyleboxOverride("panel", _stripStyle);
        _layer.AddChild(_strip);

        _stripAccent = Rect(new Color(WhiteHot, 0.55f));
        _hdrTitle = MakeLabel("👁 SHINIGAMI EYES // NEURAL FLOW");
        _hdrTitle.ClipText = true;
        _hdrStatus = MakeLabel("");
        _hdrStatus.ClipText = true;
        _hdrStatus.HorizontalAlignment = HorizontalAlignment.Right;
        _divA = Rect(new Color(NeonRed, 0.38f));
        _divB = Rect(new Color(NeonRed, 0.38f));
        _strip.AddChild(_stripAccent);
        _strip.AddChild(_hdrTitle);
        _strip.AddChild(_hdrStatus);
        _strip.AddChild(_divA);
        _strip.AddChild(_divB);

        for (int i = 0; i < _conduits.Length; i++) _strip.AddChild(_conduits[i] = Rect(new Color(NeonRed, 0.2f)));
        _inNode = Rect(new Color(NeonRed, 0.6f));
        _outNode = Rect(new Color(NeonRed, 0.6f));
        _strip.AddChild(_inNode);
        _strip.AddChild(_outNode);
        for (int l = 0; l < MaxLayers; l++)
        {
            _strip.AddChild(_resTracks[l] = Rect(TrackOff));
            _strip.AddChild(_resBars[l] = Rect(NeonRed));
        }
        for (int i = 0; i < _cells.Length; i++) _strip.AddChild(_cells[i] = Rect(CellOff));
        _packet = Rect(WhiteHot);
        _strip.AddChild(_packet);
        _flowLbl = MakeLabel("");
        _flowLbl.ClipText = true;
        _strip.AddChild(_flowLbl);

        _vHdr = MakeLabel("V-DIST");
        _vHdr.ClipText = true;
        _strip.AddChild(_vHdr);
        _scopeBg = Rect(new Color(0f, 0f, 0f, 0.35f));
        _strip.AddChild(_scopeBg);
        for (int i = 0; i < MaxBins; i++) _strip.AddChild(_bars[i] = Rect(NeonRed));
        _curve = new Line2D
        {
            Width = 1.4f,
            DefaultColor = new Color(WhiteHot, 0.8f),
            JointMode = Line2D.LineJointMode.Sharp,
            Antialiased = true,
            Visible = false,
        };
        _strip.AddChild(_curve);
        _mean = Rect(WhiteHot);
        _strip.AddChild(_mean);
        _vFoot = MakeLabel("");
        _vFoot.ClipText = true;
        _strip.AddChild(_vFoot);

        _readout = MakeLabel("");
        _readout.ClipText = true;
        _readout.VerticalAlignment = VerticalAlignment.Top;
        _strip.AddChild(_readout);

        // ---- Compact tab card (docked into the deck's 👁 tab; hidden until docked)
        _cardStyle = NeonBox(Obsidian, new Color(NeonRed, 0.8f), 1, 8, 5);
        _card = Ig(new PanelContainer { Name = "ShinigamiTabCard", Visible = false });
        _card.AddThemeStyleboxOverride("panel", _cardStyle);
        _layer.AddChild(_card);
        VBoxContainer cv = Ig(new VBoxContainer());
        cv.AddThemeConstantOverride("separation", 2);
        _card.AddChild(cv);
        _cardTitle = MakeLabel("👁 CYBER HUD: CENTER-TOP · STANDBY");
        _cardTitle.ClipText = true;
        cv.AddChild(_cardTitle);
        _cardStatus = MakeLabel("");
        _cardStatus.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        cv.AddChild(_cardStatus);
        for (int i = 0; i < MaxCoopBots; i++)
        {
            _coopRows[i] = CreateCoopRow();
            _coopRows[i].Root.Visible = false;
            cv.AddChild(_coopRows[i].Root);
        }

        Sts2Theme.UiScaleChanged += () => _scale = -1f;
    }

    // =====================================================================
    //  Construction helpers
    // =====================================================================

    private static T Ig<T>(T c) where T : Control
    {
        c.MouseFilter = Control.MouseFilterEnum.Ignore;
        c.FocusMode = Control.FocusModeEnum.None;
        return c;
    }

    private static ColorRect Rect(Color c) => Ig(new ColorRect { Color = c });

    private static Label MakeLabel(string text) => Ig(new Label { Text = text, VerticalAlignment = VerticalAlignment.Center });

    /// <summary>Razor-sharp neon box: 0 px corners, hairline border, no STS2 frame textures.</summary>
    private static StyleBoxFlat NeonBox(Color bg, Color border, int borderW, int padH, int padV)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            AntiAliasing = false,
        };
        sb.SetBorderWidthAll(borderW);
        sb.SetCornerRadiusAll(0);
        return sb;
    }

    /// <summary>STS2 fonts for legibility, but neon colors and an ink-black outline instead of the sea-slate one.</summary>
    private static void StyleNeon(Label l, int size, Color color, bool bold, int outline = 1)
    {
        Sts2Theme.StyleLabel(l, size, color, bold: bold, outlineSize: outline);
        if (outline > 0) l.AddThemeColorOverride("font_outline_color", InkOutline);
    }

    private Reticle CreateReticle(int i)
    {
        var r = new Reticle();
        r.Root = Ig(new Control { Name = $"ShinigamiReticleRoot_{i}", Visible = false });
        r.Root.Position = Vector2.Zero;
        r.Root.Size = Vector2.Zero;
        Node parent = (_stripHost != null && GodotObject.IsInstanceValid(_stripHost)) ? _stripHost : _layer;
        parent.AddChild(r.Root);
        for (int k = 0; k < 8; k++)
        {
            r.Seg[k] = Rect(NeonRed);
            r.Seg[k].Name = $"ShinigamiReticle_{i}_{k}";
            r.Seg[k].Visible = false;
            r.Root.AddChild(r.Seg[k]);
        }
        r.TagStyle = NeonBox(TagBg, new Color(NeonRed, 0.9f), 1, 2, 0);
        r.Tag = MakeLabel("");
        r.Tag.Name = $"ShinigamiReticleTag_{i}";
        r.Tag.ClipText = true;
        r.Tag.HorizontalAlignment = HorizontalAlignment.Left;
        r.Tag.Visible = false;
        r.Tag.AddThemeStyleboxOverride("normal", r.TagStyle);
        r.Root.AddChild(r.Tag);

        r.MicroStyle = NeonBox(TagBg, new Color(NeonRed, 0.9f), 1, 0, 0);
        r.MicroBg = Ig(new Panel { Name = $"ShinigamiReticleMicro_{i}", Visible = false });
        r.MicroBg.AddThemeStyleboxOverride("panel", r.MicroStyle);
        r.Root.AddChild(r.MicroBg);
        for (int k = 0; k < ShinigamiBracketLayout.MicroPipCount; k++)
        {
            r.MicroPips[k] = Rect(CellOff);
            r.MicroPips[k].Name = $"ShinigamiReticlePip_{i}_{k}";
            r.MicroBg.AddChild(r.MicroPips[k]);
        }

        if (_scale > 0f)
        {
            int tiny = Sts2Theme.ScaledFont(9, _scale, allowSubtleSmall: true);
            StyleNeon(r.Tag, tiny, HotCrimson, bold: true);
            int padH = Sts2Theme.ScaledInt(2, _scale, 1);
            r.TagStyle.ContentMarginLeft = padH;
            r.TagStyle.ContentMarginRight = padH;
        }
        return r;
    }

    private Reticle EnsureReticleAlive(int i)
    {
        Reticle r = _reticles[i];
        if (r == null || !GodotObject.IsInstanceValid(r.Root))
        {
            r = CreateReticle(i);
            _reticles[i] = r;
        }
        return r;
    }

    private static Control? CreateHost(Node parent, string name, int insertIndex)
    {
        if (!GodotObject.IsInstanceValid(parent)) return null;
        try
        {
            Node? existing = parent.GetNodeOrNull(name);
            if (existing != null && GodotObject.IsInstanceValid(existing))
            {
                existing.GetParent()?.RemoveChild(existing);
                existing.QueueFree();
            }
            Control host = Ig(new Control { Name = name, ZIndex = 0 });
            host.Position = Vector2.Zero;
            host.Size = Vector2.Zero;
            parent.AddChild(host);
            int clamped = Math.Clamp(insertIndex, 0, Math.Max(0, parent.GetChildCount() - 1));
            parent.MoveChild(host, clamped);
            return host;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Attaches Layer-0 scene-tree hosts so Shinigami renders genuinely BEHIND STS2's primary UI:
    /// strip + relic brackets inside <c>NGame</c> right before <c>HoverTipsContainer</c> (behind tooltips, inspect screens,
    /// and all BotTheSpire CanvasLayers); creature brackets inside <c>NCombatRoom</c> before <c>NCombatUi</c> (behind hand
    /// cards, top bar, relics, co-op HP bars, map &amp; overlays, and trimmed away from every creature HP bar / intent);
    /// hand-card brackets inside <c>NCombatUi</c> right after <c>Hand</c> (behind hovered/dragged cards, piles, energy orb,
    /// end-turn button, and all global UI).
    /// </summary>
    private void EnsureHosts(NCombatRoom? room, bool inCombat)
    {
        NGame? game = NGame.Instance;
        if (game != null && GodotObject.IsInstanceValid(game))
        {
            if (_attachedGame != game || _stripHost == null || !GodotObject.IsInstanceValid(_stripHost) || _stripHost.GetParent() != game)
            {
                ParkPersistentNodes();
                Node? hoverAnchor = game.HoverTipsContainer;
                while (hoverAnchor != null && GodotObject.IsInstanceValid(hoverAnchor) && hoverAnchor.GetParent() != game)
                    hoverAnchor = hoverAnchor.GetParent();
                int idx = hoverAnchor != null && GodotObject.IsInstanceValid(hoverAnchor)
                    && hoverAnchor != game.RootSceneContainer
                    && hoverAnchor.GetParent() == game
                    ? hoverAnchor.GetIndex()
                    : game.GetChildCount();
                _stripHost = CreateHost(game, "BotTheSpireShinigamiGlobal", idx);
                _attachedGame = _stripHost != null ? game : null;
                if (_stripHost != null && GodotObject.IsInstanceValid(_strip) && _strip.GetParent() != _stripHost)
                {
                    _strip.GetParent()?.RemoveChild(_strip);
                    _stripHost.AddChild(_strip);
                }
            }
        }
        else if (_stripHost != null)
        {
            DetachHost(ref _stripHost);
            _attachedGame = null;
        }

        if (!inCombat || room == null || !GodotObject.IsInstanceValid(room))
        {
            DetachCombatHosts();
            return;
        }

        NCombatUi? ui = room.Ui;
        if (_attachedRoom != room || _worldHost == null || !GodotObject.IsInstanceValid(_worldHost) || _worldHost.GetParent() != room)
        {
            ParkReticlesFromHost(_worldHost);
            DetachHost(ref _worldHost);
            int idx = ui != null && GodotObject.IsInstanceValid(ui) && ui.GetParent() == room
                ? ui.GetIndex()
                : room.GetChildCount();
            _worldHost = CreateHost(room, "BotTheSpireShinigamiWorld", idx);
            _attachedRoom = _worldHost != null ? room : null;
        }

        if (ui != null && GodotObject.IsInstanceValid(ui))
        {
            if (_attachedCombatUi != ui || _cardHost == null || !GodotObject.IsInstanceValid(_cardHost) || _cardHost.GetParent() != ui)
            {
                ParkReticlesFromHost(_cardHost);
                DetachHost(ref _cardHost);
                int idx = ui.Hand != null && GodotObject.IsInstanceValid(ui.Hand) && ui.Hand.GetParent() == ui
                    ? ui.Hand.GetIndex() + 1
                    : ui.GetChildCount();
                _cardHost = CreateHost(ui, "BotTheSpireShinigamiCards", idx);
                _attachedCombatUi = _cardHost != null ? ui : null;
            }
        }
        else
        {
            ParkReticlesFromHost(_cardHost);
            DetachHost(ref _cardHost);
            _attachedCombatUi = null;
        }
    }

    private Control? ResolveHostForKind(ShinigamiEntityKind kind) => kind switch
    {
        ShinigamiEntityKind.Creature => ValidHost(_worldHost) ?? ValidHost(_stripHost),
        ShinigamiEntityKind.Card => ValidHost(_cardHost) ?? ValidHost(_stripHost),
        _ => ValidHost(_stripHost),
    };

    private static Control? ValidHost(Control? host) =>
        host != null && GodotObject.IsInstanceValid(host) ? host : null;

    private static void MoveReticleToHost(Reticle r, Control host)
    {
        if (!GodotObject.IsInstanceValid(r.Root) || !GodotObject.IsInstanceValid(host)) return;
        if (r.Root.GetParent() == host) return;
        r.Root.GetParent()?.RemoveChild(r.Root);
        host.AddChild(r.Root);
        r.Root.Position = Vector2.Zero;
    }

    private void ParkReticlesFromHost(Control? host)
    {
        if (host == null) return;
        Node fallback = ValidHost(_stripHost) ?? (Node)_layer;
        for (int i = 0; i < MaxReticles; i++)
        {
            Reticle r = _reticles[i];
            if (r == null || !GodotObject.IsInstanceValid(r.Root)) continue;
            if (r.Root.GetParent() != host) continue;
            r.Root.Visible = false;
            r.Root.GetParent()?.RemoveChild(r.Root);
            if (GodotObject.IsInstanceValid(fallback)) fallback.AddChild(r.Root);
        }
    }

    private void ParkPersistentNodes()
    {
        if (GodotObject.IsInstanceValid(_strip) && _strip.GetParent() != _layer && GodotObject.IsInstanceValid(_layer))
        {
            _strip.Visible = false;
            _strip.GetParent()?.RemoveChild(_strip);
            _layer.AddChild(_strip);
        }
        ParkReticlesFromHost(_stripHost);
        DetachHost(ref _stripHost);
        _attachedGame = null;
    }

    private void DetachCombatHosts()
    {
        ParkReticlesFromHost(_worldHost);
        ParkReticlesFromHost(_cardHost);
        DetachHost(ref _worldHost);
        DetachHost(ref _cardHost);
        _attachedRoom = null;
        _attachedCombatUi = null;
    }

    private static void DetachHost(ref Control? host)
    {
        if (host != null)
        {
            try
            {
                if (GodotObject.IsInstanceValid(host))
                {
                    host.GetParent()?.RemoveChild(host);
                    host.QueueFree();
                }
            }
            catch { }
            host = null;
        }
    }

    private static Vector2 ScreenToLocal(Control host, Vector2 screenPos)
    {
        try
        {
            return host.GetGlobalTransformWithCanvas().AffineInverse() * screenPos;
        }
        catch
        {
            return screenPos;
        }
    }

    private static Rect2 ScreenRectToLocal(Control host, in HudRect r)
    {
        Vector2 p0 = ScreenToLocal(host, new Vector2(r.X, r.Y));
        Vector2 p1 = ScreenToLocal(host, new Vector2(r.Right, r.Bottom));
        Vector2 min = new Vector2(MathF.Min(p0.X, p1.X), MathF.Min(p0.Y, p1.Y));
        Vector2 max = new Vector2(MathF.Max(p0.X, p1.X), MathF.Max(p0.Y, p1.Y));
        return new Rect2(min, max - min);
    }

    private static HudRect ToHudRect(in Rect2 r) => new HudRect(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y);

    private static bool IsBoardObscured()
    {
        try
        {
            NMapScreen? map = NMapScreen.Instance;
            if (map != null && GodotObject.IsInstanceValid(map) && map.IsOpen) return true;
        }
        catch { }
        try
        {
            NOverlayStack? stack = NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0) return true;
        }
        catch { }
        try
        {
            NGame? game = NGame.Instance;
            if (game != null && GodotObject.IsInstanceValid(game))
            {
                if (game.InspectCardScreen is Control ic && GodotObject.IsInstanceValid(ic) && ic.IsVisibleInTree()) return true;
                if (game.InspectRelicScreen is Control ir && GodotObject.IsInstanceValid(ir) && ir.IsVisibleInTree()) return true;
                if (game.TimeoutOverlay is Control to && GodotObject.IsInstanceValid(to) && to.IsVisibleInTree()) return true;
            }
        }
        catch { }
        return false;
    }

    private CoopRow CreateCoopRow()
    {
        var row = new CoopRow { Root = Ig(new Control()) };
        row.Name = MakeLabel("");
        row.Name.ClipText = true;
        row.Root.AddChild(row.Name);
        string[] tags = { "T", "H", "F", "W" };
        for (int k = 0; k < 4; k++)
        {
            row.Bg[k] = Rect(TrackOff);
            row.Fill[k] = Rect(NeonRed);
            row.Tag[k] = MakeLabel(tags[k]);
            row.Root.AddChild(row.Bg[k]);
            row.Root.AddChild(row.Fill[k]);
            row.Root.AddChild(row.Tag[k]);
        }
        row.Stats = MakeLabel("");
        row.Stats.ClipText = true;
        row.Stats.HorizontalAlignment = HorizontalAlignment.Right;
        row.Root.AddChild(row.Stats);
        return row;
    }

    // =====================================================================
    //  Public API
    // =====================================================================

    /// <summary>Flips <see cref="Config.ShinigamiMode"/>, persists it and syncs the telemetry capture flag.</summary>
    public void Toggle(string source)
    {
        SetMode(!_cfg.ShinigamiMode, source);
    }

    public void SetMode(bool on, string source)
    {
        _cfg.ShinigamiMode = on;
        ShinigamiTelemetryHub.CaptureEnabled = on;
        try
        {
            if (!string.IsNullOrEmpty(Entry.ConfigPath)) _cfg.Save(Entry.ConfigPath);
        }
        catch (Exception ex)
        {
            Log.Warn($"[Shinigami] Config save failed: {ex.Message}");
        }
        if (!on) Hide();
        _shownSeq = -1;
        _probedSig = 0;
        Log.Info($"[Shinigami] 👁 Shinigami Eyes {(on ? "ON" : "OFF")} (via {source})");
        AiLobbyOverlay.Instance?.NotifyShinigamiModeChanged();
    }

    public void Tick()
    {
        try
        {
            PollHotkey();
            bool on = _cfg.ShinigamiMode;
            if (ShinigamiTelemetryHub.CaptureEnabled != on) ShinigamiTelemetryHub.CaptureEnabled = on;
            if (!on)
            {
                if (_visible) Hide();
                ShinigamiShadowTap.ReleaseIfIdle(); // two field reads when nothing is loaded
                return;
            }

            RunManager? rm = RunManager.Instance;
            RunState? run = (rm != null && rm.IsInProgress) ? rm.State : null;
            if (run == null || run.IsGameOver || !GodotObject.IsInstanceValid(_layer))
            {
                if (_visible) Hide();
                _combatSinceMs = -1;
                return;
            }

            ulong us = Time.GetTicksUsec();
            float dt = _lastUs == 0 ? 0.016f : MathF.Min(0.25f, (us - _lastUs) / 1_000_000f);
            _lastUs = us;
            _clock += dt;

            Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
            float s = Sts2Theme.GetUiScale(vp);
            if (MathF.Abs(s - _scale) > 0.001f) ApplyScale(s);

            int localSeat = AiPartyRun.Current?.LocalSeat ?? 0;
            ShinigamiShadowTap.PreferredSeat = localSeat;
            long nowMs = System.Environment.TickCount64;

            CombatManager? cm = CombatManager.Instance;
            CombatState? cs = cm != null && cm.IsInProgress ? cm.DebugOnlyGetState() : null;
            NCombatRoom? room = NCombatRoom.Instance;
            bool inCombat = cs != null && room != null && GodotObject.IsInstanceValid(room);

            // Pin lifecycle: one pin per combat, dropped only when the combat (or run) ends.
            if (inCombat && _combatSinceMs < 0)
            {
                _combatSinceMs = nowMs;
                _shownSeq = -1;
            }
            else if (!inCombat && _combatSinceMs >= 0)
            {
                _combatSinceMs = -1;
                _shownSeq = -1;
                _boardSig = 0;
                _probedSig = 0;
            }

            NeuralTelemetrySnapshot? snap = inCombat
                ? ShinigamiTelemetryHub.SelectPinnedForSeat(localSeat, _combatSinceMs)
                  ?? ShinigamiTelemetryHub.SelectForDisplay(localSeat, nowMs, PreferLocalWindowMs)
                : ShinigamiTelemetryHub.SelectForDisplay(localSeat, nowMs, PreferLocalWindowMs);
            if (snap != null && snap.Sequence != _shownSeq)
            {
                _snap = snap;
                _shownSeq = snap.Sequence;
                ApplySnapshot(snap);
            }
            else if (snap == null && _shownSeq != -2)
            {
                _snap = null;
                _shownSeq = -2;
                ApplyEmpty();
            }

            if (inCombat) TickSeatProbe(rm!, run, cm!, cs!, localSeat, nowMs);

            ulong tMs = Time.GetTicksMsec();
            if (tMs - _lastCoopMs >= CoopRefreshMs)
            {
                _lastCoopMs = tMs;
                RefreshCoop(run);
                RefreshCard(inCombat);
            }

            if (!_visible)
            {
                _visible = true;
                if (_docked && GodotObject.IsInstanceValid(_card)) _card.Visible = true;
            }
            if (GodotObject.IsInstanceValid(_layer) && _layer.Visible) _layer.Visible = false;

            EnsureHosts(room, inCombat);
            bool obscured = inCombat && IsBoardObscured();
            bool showCombatHud = inCombat && !obscured && ValidHost(_stripHost) != null;

            // Strip: fades in during unobstructed combat, hides immediately when obscured (map / modals / inspect screens).
            if (obscured)
            {
                _stripFade = 0f;
            }
            else
            {
                _stripFade += ((showCombatHud ? 1f : 0f) - _stripFade) * ShinigamiTelemetryMath.SmoothingAlpha(dt, 7f);
            }
            bool stripOn = showCombatHud && _stripFade > 0.01f && _strip.GetParent() == _stripHost;
            if (_strip.Visible != stripOn) _strip.Visible = stripOn;
            if (stripOn)
            {
                _strip.Modulate = new Color(1f, 1f, 1f, ShinigamiTelemetryMath.Clamp01(_stripFade));
                PositionStrip(vp, s);
                AnimateStrip(dt);
            }

            UpdateReticles(run, cs, room, showCombatHud, localSeat, vp, s, dt, nowMs);
        }
        catch (Exception ex)
        {
            // Never Hide() here: hiding on an error and re-showing on the next tick is exactly the on/off flicker
            // playtesters saw. Log (throttled) and keep the last good frame on screen.
            ulong now = Time.GetTicksMsec();
            if (now - _lastErrLogMs >= 5000UL)
            {
                _lastErrLogMs = now;
                Log.Warn($"[Shinigami] Tick error: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public void Hide()
    {
        _visible = false;
        if (GodotObject.IsInstanceValid(_layer)) _layer.Visible = false;
        if (_docked && GodotObject.IsInstanceValid(_card)) _card.Visible = false;
        if (GodotObject.IsInstanceValid(_strip)) _strip.Visible = false;
        _stripFade = 0f;
        for (int i = 0; i < MaxReticles; i++)
        {
            if (_reticles[i] != null) ResetReticle(_reticles[i]);
        }
        DetachCombatHosts();
    }

    private void PollHotkey()
    {
        string bound = HotkeyPolicy.NormalizeOptionalHotkey(_cfg.ShinigamiToggleHotkey);
        Key? key = Tutor.TutorSurfaceRegistry.TryParseGodotKey(bound);
        if (!key.HasValue)
        {
            _keyWasDown = false;
            return;
        }

        bool down = Input.IsPhysicalKeyPressed(key.Value);
        bool edge = down && !_keyWasDown;
        _keyWasDown = down;
        if (!edge) return;
        if (Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta) || Input.IsKeyPressed(Key.Alt) || Input.IsKeyPressed(Key.Shift))
            return;
        if (Entry.Comms?.IsChatActive == true || Entry.BugReportModal?.IsVisible == true) return;
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                if (focused is LineEdit or TextEdit || AiCommsInputGate.IsTextInputControlTypeName(focused?.GetType().Name)) return;
            }
        }
        catch { }

        Toggle(bound);
        FilmRoomTracker.Instance.ShowSubtleToast(
            _cfg.ShinigamiMode ? $"👁 Shinigami Eyes — ON ({bound})" : $"👁 Shinigami Eyes — OFF ({bound})",
            durationMs: 1_800UL);
    }

    // =====================================================================
    //  Scale & layout
    // =====================================================================

    private void ApplyScale(float s)
    {
        _scale = s;
        Sts2Theme.EnsureFontsLoaded();
        int tiny = Sts2Theme.ScaledFont(9, s, allowSubtleSmall: true);
        int small = Sts2Theme.ScaledFont(10, s, allowSubtleSmall: true);

        StyleNeon(_hdrTitle, small, WhiteHot, bold: true);
        StyleNeon(_hdrStatus, tiny, PinkRed, bold: false);
        StyleNeon(_flowLbl, tiny, new Color(PinkRed, 0.85f), bold: false);
        StyleNeon(_vHdr, tiny, HotCrimson, bold: true);
        StyleNeon(_vFoot, tiny, PinkRed, bold: false);
        StyleNeon(_readout, tiny, LaserPink, bold: false);
        _readout.AddThemeConstantOverride("line_spacing", -Sts2Theme.ScaledInt(3, s, 1));

        _cardW = MathF.Round(272f * s);
        _coopRowH = MathF.Round(16f * s);
        int pad = Sts2Theme.ScaledInt(8, s, 5);
        _cardStyle.ContentMarginLeft = pad;
        _cardStyle.ContentMarginRight = pad;
        _cardStyle.ContentMarginTop = Sts2Theme.ScaledInt(5, s, 3);
        _cardStyle.ContentMarginBottom = Sts2Theme.ScaledInt(5, s, 3);
        StyleNeon(_cardTitle, small, HotCrimson, bold: true);
        StyleNeon(_cardStatus, tiny, PinkRed, bold: false);
        _cardTitle.CustomMinimumSize = new Vector2(_cardW, 0f);
        _cardStatus.CustomMinimumSize = new Vector2(_cardW, 0f);
        for (int i = 0; i < MaxCoopBots; i++)
        {
            CoopRow r = _coopRows[i];
            StyleNeon(r.Name, tiny, WhiteHot, bold: true);
            StyleNeon(r.Stats, tiny, PinkRed, bold: false);
            for (int k = 0; k < 4; k++) StyleNeon(r.Tag[k], tiny, new Color(PinkRed, 0.8f), bold: true);
            LayoutCoopRow(r);
        }

        _tinyFontSize = tiny;
        int padH = Sts2Theme.ScaledInt(2, s, 1);
        for (int i = 0; i < MaxReticles; i++)
        {
            Reticle r = EnsureReticleAlive(i);
            StyleNeon(r.Tag, tiny, HotCrimson, bold: true);
            r.TagStyle.ContentMarginLeft = padH;
            r.TagStyle.ContentMarginRight = padH;
            r.MeasureAlphaKey = "";
        }

        _curve.Width = MathF.Max(1.1f, 1.4f * s);
        _layoutW = -1f;
        _keepoutsProbed = false;
        _shownSeq = -1; // force re-render at the new scale
    }

    private void LayoutCoopRow(CoopRow r)
    {
        float s = _scale;
        float w = _cardW;
        float h = _coopRowH;
        r.Root.CustomMinimumSize = new Vector2(w, h);
        float nameW = MathF.Round(w * 0.34f);
        float statW = MathF.Round(w * 0.22f);
        r.Name.Position = Vector2.Zero;
        r.Name.Size = new Vector2(nameW, h);
        r.Stats.Position = new Vector2(w - statW, 0f);
        r.Stats.Size = new Vector2(statW, h);
        float tagW = MathF.Round(9f * s);
        float gaugesW = w - nameW - statW - MathF.Round(8f * s);
        float gw = MathF.Max(6f, (gaugesW - 4 * tagW - 3 * MathF.Round(4f * s)) / 4f);
        float gh = MathF.Max(3f, MathF.Round(5f * s));
        float gx = nameW + MathF.Round(4f * s);
        float gy = MathF.Round((h - gh) * 0.5f);
        for (int k = 0; k < 4; k++)
        {
            r.Tag[k].Position = new Vector2(gx, 0f);
            r.Tag[k].Size = new Vector2(tagW, h);
            r.Bg[k].Position = new Vector2(gx + tagW, gy);
            r.Bg[k].Size = new Vector2(gw, gh);
            r.Fill[k].Position = new Vector2(gx + tagW + gw * 0.5f, gy);
            r.Fill[k].Size = new Vector2(0f, gh);
            gx += tagW + gw + MathF.Round(4f * s);
        }
    }

    /// <summary>
    /// Center-top placement (<see cref="ShinigamiTelemetryMath.ComputeCenterStripBounds"/>): below the top bar and relic
    /// strip, clear of the upper-right deck. Scene-tree keep-out probes are throttled to 1 Hz.
    /// </summary>
    private void PositionStrip(Vector2 vp, float s)
    {
        ulong now = Time.GetTicksMsec();
        if (!_keepoutsProbed || now - _lastProbeKeepoutMs >= 1000UL)
        {
            _lastProbeKeepoutMs = now;
            _keepoutsProbed = true;
            try { _probeSafeTop = Sts2Theme.GetSafeTopY(vp, 0f); } catch { _probeSafeTop = float.NaN; }
            try
            {
                float maxCheckX = vp.X * 0.5f + ShinigamiTelemetryMath.StripBaseWidth * 0.5f * s + 24f * s;
                float rb = MapColorLegendOverlay.MeasureTopLeftRelicsBottomY(vp, maxCheckX);
                _probeRelicsBottom = rb > 0f ? rb : float.NaN;
            }
            catch { _probeRelicsBottom = float.NaN; }
            try { _probeDeck = AiLobbyOverlay.Instance?.GetSquadCrestRect(); } catch { _probeDeck = null; }
        }

        Rect2? deck = _probeDeck;
        _bounds = ShinigamiTelemetryMath.ComputeCenterStripBounds(
            vp.X, vp.Y, s, _probeSafeTop, _probeRelicsBottom,
            deck.HasValue ? deck.Value.Position.X : float.NaN,
            deck.HasValue ? deck.Value.Position.Y : float.NaN,
            deck.HasValue ? deck.Value.End.Y : float.NaN);
        Control? stripHost = ValidHost(_stripHost);
        _strip.Position = stripHost != null
            ? ScreenToLocal(stripHost, new Vector2(_bounds.X, _bounds.Y))
            : new Vector2(_bounds.X, _bounds.Y);
        if (MathF.Abs(_bounds.W - _layoutW) > 0.5f || MathF.Abs(_bounds.H - _layoutH) > 0.5f)
        {
            _strip.Size = new Vector2(_bounds.W, _bounds.H);
            LayoutStrip(_bounds.W, _bounds.H);
        }
    }

    private void LayoutStrip(float w, float h)
    {
        float s = _scale;
        _layoutW = w;
        _layoutH = h;
        float pad = MathF.Round(6f * s);
        float hdrH = MathF.Round(14f * s);
        float lblH = MathF.Round(13f * s);
        float divGap = MathF.Round(8f * s);

        _stripAccent.Position = new Vector2(0f, 0f);
        _stripAccent.Size = new Vector2(MathF.Round(64f * s), MathF.Max(1f, MathF.Round(2f * s)));
        _hdrTitle.Position = new Vector2(pad, MathF.Round(2f * s));
        _hdrTitle.Size = new Vector2(w * 0.5f - pad, hdrH);
        _hdrStatus.Position = new Vector2(w * 0.42f, MathF.Round(2f * s));
        _hdrStatus.Size = new Vector2(w * 0.58f - pad, hdrH);

        float cy = MathF.Round(2f * s) + hdrH + MathF.Round(2f * s);
        float ch = h - cy - MathF.Round(4f * s);
        float avail = w - 2f * pad - 2f * divGap;
        float leftW = MathF.Round(avail * 0.42f);
        float centerW = MathF.Round(avail * 0.32f);
        float rightW = avail - leftW - centerW;

        float xDivA = pad + leftW + divGap * 0.5f;
        float xDivB = pad + leftW + divGap + centerW + divGap * 0.5f;
        _divA.Position = new Vector2(MathF.Round(xDivA), cy);
        _divA.Size = new Vector2(1f, ch);
        _divB.Position = new Vector2(MathF.Round(xDivB), cy);
        _divB.Size = new Vector2(1f, ch);

        // LEFT: flow area (columns re-laid out when L / H change)
        _flowX0 = pad;
        _flowY0 = cy;
        _flowW = leftW;
        _flowGh = ch - lblH - MathF.Round(1f * s);
        _flowLbl.Position = new Vector2(pad, cy + _flowGh);
        _flowLbl.Size = new Vector2(leftW, lblH);
        _layoutL = -1;

        // CENTER: value waveform
        float cx = pad + leftW + divGap;
        _vHdr.Position = new Vector2(cx, cy - MathF.Round(1f * s));
        _vHdr.Size = new Vector2(centerW, lblH);
        _scopeX0 = cx;
        _scopeY0 = cy + lblH;
        _scopeW = centerW;
        _scopeH = ch - 2f * lblH;
        _scopeBg.Position = new Vector2(_scopeX0, _scopeY0);
        _scopeBg.Size = new Vector2(_scopeW, _scopeH);
        _vFoot.Position = new Vector2(cx, _scopeY0 + _scopeH);
        _vFoot.Size = new Vector2(centerW, lblH);
        _layoutBins = -1;

        // RIGHT: readout
        float rx = cx + centerW + divGap;
        _readout.Position = new Vector2(rx, cy - MathF.Round(1f * s));
        _readout.Size = new Vector2(rightW, ch + MathF.Round(2f * s));
    }

    private void LayoutFlow(int L, int H)
    {
        float s = _scale;
        _layoutL = L;
        _layoutH2 = H;
        _gap1 = MathF.Max(1f, MathF.Round(1f * s));
        _nodeW = MathF.Round(6f * s);
        _resW = MathF.Max(2f, MathF.Round(3f * s));
        float minConduit = MathF.Round(4f * s);
        _cellW = Math.Clamp((_flowW - 2f * _nodeW - (L + 1) * minConduit) / L - _resW - _gap1, 2f, MathF.Round(12f * s));
        _colW = _resW + _gap1 + _cellW;
        _conduitW = MathF.Max(1f, (_flowW - 2f * _nodeW - L * _colW) / (L + 1));
        _cellH = MathF.Max(1f, (_flowGh - (H - 1) * _gap1) / H);

        float midY = _flowY0 + _flowGh * 0.5f;
        float nodeH = MathF.Round(_flowGh * 0.46f);
        _inNode.Position = new Vector2(_flowX0, MathF.Round(midY - nodeH * 0.5f));
        _inNode.Size = new Vector2(_nodeW, nodeH);
        _outNode.Position = new Vector2(_flowX0 + _flowW - _nodeW, MathF.Round(midY - nodeH * 0.5f));
        _outNode.Size = new Vector2(_nodeW, nodeH);

        for (int c = 0; c < _conduits.Length; c++)
        {
            bool vis = c <= L;
            _conduits[c].Visible = vis;
            if (!vis) continue;
            float x = _flowX0 + _nodeW + c * (_conduitW + _colW);
            _conduits[c].Position = new Vector2(MathF.Round(x), MathF.Round(midY));
            _conduits[c].Size = new Vector2(MathF.Max(1f, MathF.Round(_conduitW)), _gap1);
        }

        for (int l = 0; l < MaxLayers; l++)
        {
            bool vis = l < L;
            _resTracks[l].Visible = vis;
            _resBars[l].Visible = vis;
            float colX = ColumnX(l);
            if (vis)
            {
                _resTracks[l].Position = new Vector2(colX, _flowY0);
                _resTracks[l].Size = new Vector2(_resW, _flowGh);
            }
            for (int hh = 0; hh < MaxHeads; hh++)
            {
                ColorRect cell = _cells[l * MaxHeads + hh];
                bool cv = vis && hh < H;
                cell.Visible = cv;
                if (!cv) continue;
                cell.Position = new Vector2(colX + _resW + _gap1, _flowY0 + hh * (_cellH + _gap1));
                cell.Size = new Vector2(_cellW, _cellH);
            }
        }
        _packet.Size = new Vector2(MathF.Max(3f, MathF.Round(4f * s)), MathF.Max(3f, MathF.Round(4f * s)));
    }

    private float ColumnX(int l) => MathF.Round(_flowX0 + _nodeW + _conduitW + l * (_colW + _conduitW));

    /// <summary>Screen-local x of a fractional layer position (-1 = IN node, L = OUT node) along the conduit line.</summary>
    private float FlowX(float f, int L)
    {
        float Center(int i) => i < 0
            ? _flowX0 + _nodeW * 0.5f
            : i >= L ? _flowX0 + _flowW - _nodeW * 0.5f : ColumnX(i) + _colW * 0.5f;
        f = Math.Clamp(f, -1f, L);
        int i0 = (int)MathF.Floor(f);
        float t = f - i0;
        float a = Center(i0), b = Center(Math.Min(L, i0 + 1));
        return a + (b - a) * t;
    }

    // =====================================================================
    //  Snapshot → smoothed targets
    // =====================================================================

    private void ApplyEmpty()
    {
        _hasGlass = false;
        Array.Clear(_resTarget);
        Array.Clear(_headTarget);
        Array.Clear(_binTarget);
        _meanTarget = float.NaN;
        _hdrStatus.Text = ShinigamiShadowTap.IsUnavailable ? ShinigamiShadowTap.StatusLabel.ToUpperInvariant() : "AWAITING SPIRENET";
        _flowLbl.Text = $"L0..L{DefaultLayers - 1} RESIDUAL + HEAD FLOW · IDLE";
        _vHdr.Text = "V-DIST · NO SIGNAL";
        _vFoot.Text = "PWIN — · H —";
        _readout.Text = "ATTN TOP-3\n· awaiting read";
    }

    private static bool IsPolicyOnly(NeuralTelemetrySnapshot snap) =>
        string.Equals(snap.Source, NeuralTelemetrySnapshot.SourceOnnx, StringComparison.Ordinal);

    private static string SourceTag(NeuralTelemetrySnapshot snap) => snap.Source switch
    {
        NeuralTelemetrySnapshot.SourceShadow => "GLASS",
        NeuralTelemetrySnapshot.SourceOnnx => "ONNX",
        _ => "C#",
    };

    private void ApplySnapshot(NeuralTelemetrySnapshot snap)
    {
        var inv = CultureInfo.InvariantCulture;

        // Header status: EXP · seat · source latency · sequence
        _sb.Clear();
        _sb.Append(ExpTag(snap.Model));
        if (snap.ExpertSlot >= 0) _sb.Append(" · X").Append(snap.ExpertSlot.ToString(inv)).Append('/').Append(snap.ExpertCount.ToString(inv));
        if (snap.Seat >= 0) _sb.Append(" · S").Append(snap.Seat.ToString(inv));
        _sb.Append(" · ").Append(SourceTag(snap)).Append(' ').Append(snap.InferMs.ToString("0", inv)).Append("ms");
        _sb.Append(" · #").Append(snap.Sequence.ToString(inv));
        _hdrStatus.Text = _sb.ToString();

        // LEFT: layer / head targets. A policy-only read keeps the previous glass-box targets (never blank the flow).
        int L = Math.Min(snap.NumLayers, MaxLayers);
        int H = Math.Min(snap.NumHeads, MaxHeads);
        bool glass = L > 0 && H > 0;
        if (glass)
        {
            if (L != _L || H != _H)
            {
                _L = L;
                _H = H;
                Array.Clear(_resSmooth);
                Array.Clear(_headSmooth);
                _layoutL = -1;
            }
            float resMax = 0f;
            for (int l = 0; l < L && l < snap.LayerResidualNorms.Length; l++)
            {
                float r = snap.LayerResidualNorms[l];
                if (float.IsFinite(r)) resMax = MathF.Max(resMax, r);
            }
            for (int l = 0; l < MaxLayers; l++)
            {
                float rv = l < L && l < snap.LayerResidualNorms.Length ? snap.LayerResidualNorms[l] : float.NaN;
                _resTarget[l] = float.IsFinite(rv) && resMax > 0f ? ShinigamiTelemetryMath.Clamp01(rv / resMax) : 0f;
                for (int hh = 0; hh < MaxHeads; hh++)
                    _headTarget[l * MaxHeads + hh] = l < L && hh < H ? ShinigamiTelemetryMath.Clamp01(snap.GetHeadFocus(l, hh)) : 0f;
            }
            _hasGlass = true;
            _waveT = 0f; // fire the forward-pass sweep
        }
        _sb.Clear();
        _sb.Append("L0..L").Append((_L - 1).ToString(inv)).Append(" RESIDUAL + HEAD FLOW · ").Append(ExpTag(snap.Model));
        if (!glass) _sb.Append(IsPolicyOnly(snap) && !ShinigamiShadowTap.IsUnavailable ? " · TAP…" : " · NO TAP");
        _flowLbl.Text = _sb.ToString();

        // CENTER: value bins
        float[] p = snap.ValueProbs;
        int n = Math.Min(p.Length, MaxBins);
        HlGaussSummary sum = snap.ValueSummary;
        if (n > 0)
        {
            if (n != _nBins)
            {
                _nBins = n;
                Array.Clear(_binSmooth);
                _layoutBins = -1;
            }
            float maxP = 0f;
            for (int i = 0; i < n; i++) maxP = MathF.Max(maxP, ShinigamiTelemetryMath.SanitizeMass(p[i]));
            if (maxP <= 0f) maxP = 1f;
            for (int i = 0; i < MaxBins; i++) _binTarget[i] = i < n ? ShinigamiTelemetryMath.SanitizeMass(p[i]) / maxP : 0f;
            float[] c = snap.ValueCenters;
            float lo = c.Length > 0 ? c[0] : ShinigamiTelemetryMath.DefaultValueLow;
            float hi = c.Length > 0 ? c[^1] : ShinigamiTelemetryMath.DefaultValueHigh;
            _meanTarget = float.IsFinite(sum.Mean) ? ShinigamiTelemetryMath.Normalize(sum.Mean, lo, hi) : float.NaN;
            _vHdr.Text = "V-DIST · " + ShinigamiTelemetryMath.FormatRegime(sum.Regime);
            _vHdr.AddThemeColorOverride("font_color", sum.Regime == ValueRegime.KnifeEdge ? WhiteHot : HotCrimson);
        }
        else if (_nBins == 0)
        {
            _vHdr.Text = IsPolicyOnly(snap) ? "V-DIST · TAP PENDING" : "V-DIST · NO BINS";
        }

        _sb.Clear();
        _sb.Append("PWIN ").Append(float.IsFinite(snap.Pwin) ? (snap.Pwin * 100f).ToString("0", inv) + "%" : "—");
        if (n > 0) _sb.Append(" · H ").Append(sum.EntropyBits.ToString("0.00", inv)).Append('b');
        else _sb.Append(" · Hπ ").Append(snap.PolicyEntropyBits.ToString("0.00", inv)).Append('b');
        _vFoot.Text = _sb.ToString();
    }

    private void AnimateStrip(float dt)
    {
        int L = _L, H = _H;
        if (_layoutL != L || _layoutH2 != H) LayoutFlow(L, H);

        float aRes = ShinigamiTelemetryMath.SmoothingAlpha(dt, 7f);
        float aHead = ShinigamiTelemetryMath.SmoothingAlpha(dt, 9f);
        float aBin = ShinigamiTelemetryMath.SmoothingAlpha(dt, 8f);

        // Forward-pass wave: a full sweep on every new read, then a soft heartbeat ripple.
        _waveT += dt;
        float phase, amp;
        if (_waveT < SweepSec)
        {
            phase = _waveT / SweepSec;
            amp = _hasGlass ? 1f : 0.3f;
        }
        else
        {
            float hb = (_waveT - SweepSec) % HeartbeatPeriodSec;
            phase = hb < HeartbeatSweepSec ? hb / HeartbeatSweepSec : 2f;
            amp = hb < HeartbeatSweepSec ? HeartbeatAmp * (_hasGlass ? 1f : 0.5f) : 0f;
        }
        float front = phase <= 1f ? ShinigamiTelemetryMath.WaveFrontPosition(L, phase) : L + 3f;

        float inGlow = NodeGlow(-1f, front) * amp;
        float outGlow = NodeGlow(L, front) * amp;
        _inNode.Color = new Color(NeonRed.Lerp(WhiteHot, inGlow), 0.55f + 0.45f * inGlow);
        _outNode.Color = new Color(NeonRed.Lerp(WhiteHot, outGlow), 0.55f + 0.45f * outGlow);

        float prevWave = inGlow;
        for (int l = 0; l < L; l++)
        {
            _resSmooth[l] += (_resTarget[l] - _resSmooth[l]) * aRes;
            float norm = _resSmooth[l];
            float rest = ShinigamiTelemetryMath.LayerRestGlow(norm);
            float g = phase <= 1f ? ShinigamiTelemetryMath.ComputeLayerWaveGlow(l, L, phase, norm) : rest;
            g = rest + (g - rest) * amp;
            float waveBoost = rest < 1f ? ShinigamiTelemetryMath.Clamp01((g - rest) / (1f - rest)) : 0f;

            // Residual L2 bar grows from the bottom of its track
            float bh = MathF.Max(1f, _flowGh * (0.12f + 0.88f * norm));
            ColorRect bar = _resBars[l];
            bar.Position = new Vector2(ColumnX(l), _flowY0 + _flowGh - bh);
            bar.Size = new Vector2(_resW, bh);
            bar.Color = new Color(NeonRed.Lerp(WhiteHot, waveBoost * 0.85f), 0.5f + 0.5f * g);

            for (int hh = 0; hh < H; hh++)
            {
                int idx = l * MaxHeads + hh;
                _headSmooth[idx] += (_headTarget[idx] - _headSmooth[idx]) * aHead;
                float f = _headSmooth[idx];
                Color col = CellOff.Lerp(HotCrimson, ShinigamiTelemetryMath.Clamp01(f * 1.5f));
                if (f > 0.6f) col = col.Lerp(LaserPink, ShinigamiTelemetryMath.Clamp01((f - 0.6f) / 0.4f));
                col = col.Lerp(WhiteHot, waveBoost * 0.7f);
                col.A = 0.45f + 0.55f * g;
                _cells[idx].Color = col;
            }

            // Conduit feeding this layer
            float cg = MathF.Max(prevWave, waveBoost);
            ColorRect cd = _conduits[l];
            cd.Color = new Color(NeonRed.Lerp(WhiteHot, cg * 0.8f), 0.22f + 0.78f * cg);
            prevWave = waveBoost;
        }
        if (L < _conduits.Length)
        {
            float cg = MathF.Max(prevWave, outGlow);
            _conduits[L].Color = new Color(NeonRed.Lerp(WhiteHot, cg * 0.8f), 0.22f + 0.78f * cg);
        }

        // Signal packet riding the wavefront
        bool packetOn = amp > 0.05f && front >= -1f && front <= L;
        _packet.Visible = packetOn;
        if (packetOn)
        {
            float px = FlowX(front, L);
            Vector2 ps = _packet.Size;
            _packet.Position = new Vector2(MathF.Round(px - ps.X * 0.5f), MathF.Round(_flowY0 + _flowGh * 0.5f - ps.Y * 0.5f));
            _packet.Color = new Color(WhiteHot, 0.55f + 0.45f * amp);
        }

        AnimateScope(aBin);
    }

    private static float NodeGlow(float pos, float front)
    {
        float d = pos - front;
        return MathF.Exp(-(d * d) / (2f * ShinigamiTelemetryMath.WaveSigmaLayers * ShinigamiTelemetryMath.WaveSigmaLayers));
    }

    private void AnimateScope(float a)
    {
        int n = _nBins;
        if (n <= 0)
        {
            if (_layoutBins != 0)
            {
                _layoutBins = 0;
                for (int i = 0; i < MaxBins; i++) _bars[i].Visible = false;
                _curve.Visible = false;
                _mean.Visible = false;
            }
            return;
        }
        float w = _scopeW, h = _scopeH;
        float gap = n > 40 ? 1f : 2f;
        float barW = MathF.Max(1f, (w - gap * (n - 1)) / n);
        if (_layoutBins != n)
        {
            _layoutBins = n;
            _curve.Points = new Vector2[n];
            for (int i = 0; i < MaxBins; i++) _bars[i].Visible = i < n;
            _curve.Visible = true;
        }
        for (int i = 0; i < n; i++)
        {
            _binSmooth[i] += (_binTarget[i] - _binSmooth[i]) * a;
            float q = ShinigamiTelemetryMath.Clamp01(_binSmooth[i]);
            float bh = MathF.Max(1f, q * (h - 3f));
            float x = _scopeX0 + i * (barW + gap);
            ColorRect bar = _bars[i];
            bar.Position = new Vector2(x, _scopeY0 + h - bh);
            bar.Size = new Vector2(barW, bh);
            Color col = NeonRed.Lerp(HotMagenta, (float)i / Math.Max(1, n - 1));
            col.A = 0.3f + 0.7f * q;
            bar.Color = col;
            _curve.SetPointPosition(i, new Vector2(x + barW * 0.5f, _scopeY0 + h - bh));
        }
        if (float.IsFinite(_meanTarget))
        {
            _meanSmooth = float.IsFinite(_meanSmooth) ? _meanSmooth + (_meanTarget - _meanSmooth) * a : _meanTarget;
            float mw = MathF.Max(1.5f, MathF.Round(2f * _scale));
            _mean.Position = new Vector2(_scopeX0 + MathF.Max(0f, _meanSmooth * w - mw * 0.5f), _scopeY0);
            _mean.Size = new Vector2(mw, h);
            _mean.Color = new Color(WhiteHot, 0.8f + 0.2f * MathF.Sin(_clock * 4f));
            _mean.Visible = true;
        }
        else
        {
            _mean.Visible = false;
        }
    }

    // =====================================================================
    //  Scan reticles on attended entities
    // =====================================================================

    private static void WarnHpBarOncePerWindow(string where, Exception ex)
    {
        ulong now = Time.GetTicksMsec();
        if (_lastHpBarWarnMs != 0 && now - _lastHpBarWarnMs < 5000UL) return;
        _lastHpBarWarnMs = now;
        Log.Warn($"[Shinigami] {where} failed ({ex.GetType().Name}): {ex.Message}");
    }

    /// <summary>
    /// Computes the live root-viewport bounding rect of an STS2 <see cref="NHealthBar"/> across
    /// v0.111.1 / v0.114.0 / v0.115.0. Crucially, STS2 sizes <c>NHealthBar.HpBarContainer</c> (and its
    /// children) rather than <c>NHealthBar</c> itself, so checking only <c>sd._healthBar</c> returns 0×0!
    /// Checks <paramref name="hpBarHitbox"/> independently as well (never <c>else if</c>).
    /// </summary>
    private static void TryAppendHudControlRect(Control? c, Span<HudRect> parts, ref int count)
    {
        if (count >= parts.Length || c == null || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) return;
        Rect2 r = Sts2Theme.GetScreenRect(c);
        if (r.Size.X < 2f || r.Size.Y < 2f) return;
        parts[count++] = ToHudRect(r);
    }

    private static bool TryResolveHealthBarRect(NHealthBar? hb, Control? hpBarHitbox, out Rect2 merged)
    {
        Span<HudRect> parts = stackalloc HudRect[9];
        int count = 0;

        if (hb != null && GodotObject.IsInstanceValid(hb) && hb.IsVisibleInTree())
        {
            TryAppendHudControlRect(hb.HpBarContainer, parts, ref count);
            TryAppendHudControlRect(hb._hpForegroundContainer, parts, ref count);
            TryAppendHudControlRect(hb._hpMiddleground, parts, ref count);
            TryAppendHudControlRect(hb._hpForeground, parts, ref count);
            TryAppendHudControlRect(hb._hpLabel, parts, ref count);
            TryAppendHudControlRect(hb._blockContainer, parts, ref count);
            TryAppendHudControlRect(hb._blockOutline, parts, ref count);
            TryAppendHudControlRect(hb, parts, ref count);
        }
        TryAppendHudControlRect(hpBarHitbox, parts, ref count);

        if (ShinigamiBracketLayout.TryMergeNonEmptyRects(parts.Slice(0, count), 2f, 2f, 4f, 4f, out HudRect m))
        {
            merged = new Rect2(m.X, m.Y, m.W, m.H);
            return true;
        }
        merged = default;
        return false;
    }

    /// <summary>
    /// Shared combat HP-bar collector used identically by <see cref="CollectCombatObstacles"/> (live reticle
    /// trimming) and <c>GetDebugSnapshotForDevApi</c> (<c>LAW5_NON_BLOCKING_GEOMETRY</c>).
    /// </summary>
    private static void CollectCreatureHpBarRects(
        RunState? run,
        CombatState? cs,
        NCombatRoom? room,
        HashSet<Creature> seen,
        List<Rect2> outHpBars,
        Action<NCreature, NCreatureStateDisplay?>? onCreatureNode = null)
    {
        if (cs == null || room == null || !GodotObject.IsInstanceValid(room)) return;
        seen.Clear();

        void Visit(Creature? creature)
        {
            if (creature == null || !creature.IsAlive || !seen.Add(creature)) return;
            try
            {
                NCreature? node = room.GetCreatureNode(creature);
                if (node == null || !GodotObject.IsInstanceValid(node) || !node.IsVisibleInTree()) return;
                NCreatureStateDisplay? sd = node._stateDisplay;
                if (sd != null && GodotObject.IsInstanceValid(sd) && sd.IsVisibleInTree())
                {
                    if (TryResolveHealthBarRect(sd._healthBar, sd._hpBarHitbox, out Rect2 hpRect))
                        outHpBars.Add(hpRect);
                }
                onCreatureNode?.Invoke(node, sd);
            }
            catch (Exception ex)
            {
                WarnHpBarOncePerWindow("CollectCreatureHpBarRects", ex);
            }
        }

        for (int i = 0; i < cs.Allies.Count; i++) Visit(cs.Allies[i]);
        for (int i = 0; i < cs.Enemies.Count; i++) Visit(cs.Enemies[i]);
        if (run != null)
        {
            for (int i = 0; i < run.Players.Count; i++) Visit(run.Players[i]?.Creature);
        }
    }

    private void CollectCombatObstacles(RunState run, CombatState cs, NCombatRoom room)
    {
        _obstacleCount = 0;
        _hpBarHudCount = 0;
        _hpBarScratch.Clear();
        _deferredObstacleNodes.Clear();

        void AddHudRect(Rect2 cr)
        {
            if (_obstacleCount >= MaxObstacles || cr.Size.X < 2f || cr.Size.Y < 2f) return;
            _obstacles[_obstacleCount++] = ToHudRect(cr);
        }

        void AddHpBarRect(Rect2 cr)
        {
            if (cr.Size.X < 2f || cr.Size.Y < 2f) return;
            HudRect hr = ToHudRect(cr);
            if (_hpBarHudCount < MaxObstacles) _hpBarHud[_hpBarHudCount++] = hr;
            if (_obstacleCount < MaxObstacles) _obstacles[_obstacleCount++] = hr;
        }

        void AddControl(Control? c)
        {
            if (_obstacleCount >= MaxObstacles || c == null || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) return;
            AddHudRect(Sts2Theme.GetScreenRect(c));
        }

        // Collect ALL visible creature HP-bar rects for the frame first so every creature reticle trims
        // cleanly above both its own and neighboring ally/enemy HP bars before secondary HUD controls.
        CollectCreatureHpBarRects(
            run,
            cs,
            room,
            _seenObstacleCreatures,
            _hpBarScratch,
            onCreatureNode: (node, sd) =>
            {
                Control? nameplate = (sd != null && GodotObject.IsInstanceValid(sd) && sd.IsVisibleInTree())
                    ? sd._nameplateContainer
                    : null;
                Control? powers = (sd != null && GodotObject.IsInstanceValid(sd) && sd.IsVisibleInTree()
                    && sd._powerContainer != null && GodotObject.IsInstanceValid(sd._powerContainer)
                    && sd._powerContainer.IsVisibleInTree() && sd._powerContainer.GetChildCount() > 0)
                    ? sd._powerContainer
                    : null;
                Control? intent = (node.IntentContainer != null && GodotObject.IsInstanceValid(node.IntentContainer)
                    && node.IntentContainer.IsVisibleInTree() && node.IntentContainer.GetChildCount() > 0)
                    ? node.IntentContainer
                    : null;
                _deferredObstacleNodes.Add((nameplate, powers, intent));
            });

        for (int i = 0; i < _hpBarScratch.Count; i++)
            AddHpBarRect(_hpBarScratch[i]);

        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp != null && GodotObject.IsInstanceValid(mp) && mp.IsVisibleInTree())
            {
                int count = mp.GetChildCount();
                for (int i = 0; i < count; i++)
                {
                    if (mp.GetChild(i) is not Control child || !GodotObject.IsInstanceValid(child) || !child.IsVisibleInTree()) continue;
                    if (child is NMultiplayerPlayerState ps && TryResolveHealthBarRect(ps._healthBar, null, out Rect2 mpHp))
                        AddHpBarRect(mpHp);
                    AddControl(child);
                }
            }
        }
        catch (Exception ex)
        {
            WarnHpBarOncePerWindow("CollectCombatObstacles.MultiplayerSidebar", ex);
        }

        for (int i = 0; i < _deferredObstacleNodes.Count; i++)
        {
            var (nameplate, powers, intent) = _deferredObstacleNodes[i];
            AddControl(nameplate);
            AddControl(powers);
            AddControl(intent);
        }
    }

    private Vector2 MeasureTagSize(Reticle r, string txt)
    {
        int fontSize = Math.Max(6, _tinyFontSize);
        float padH = r.TagStyle.ContentMarginLeft + r.TagStyle.ContentMarginRight + r.TagStyle.BorderWidthLeft + r.TagStyle.BorderWidthRight;
        float padV = r.TagStyle.ContentMarginTop + r.TagStyle.ContentMarginBottom + r.TagStyle.BorderWidthTop + r.TagStyle.BorderWidthBottom;
        try
        {
            Font? font = r.Tag.GetThemeFont("font");
            if (font != null)
            {
                Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1f, fontSize);
                if (sz.X > 0f && sz.Y > 0f)
                    return new Vector2(MathF.Ceiling(sz.X + padH + 2f), MathF.Ceiling(sz.Y + padV));
            }
        }
        catch { }
        return new Vector2(MathF.Ceiling(txt.Length * fontSize * 0.65f + padH + 2f), MathF.Ceiling(fontSize + padV + 4f));
    }

    private void EnsureMeasuredTagSizes(Reticle r, float alpha)
    {
        string alphaKey = ShinigamiTelemetryMath.FormatAlpha(alpha);
        if (string.Equals(r.MeasureAlphaKey, alphaKey, StringComparison.Ordinal)) return;
        r.MeasureAlphaKey = alphaKey;
        string fullTxt = ShinigamiTelemetryMath.FormatCyberAttnTag(alpha);
        string compactTxt = "α" + alphaKey;
        r.FullTagSize = MeasureTagSize(r, fullTxt);
        r.CompactTagSize = MeasureTagSize(r, compactTxt);
    }

    private void UpdateReticles(RunState run, CombatState? cs, NCombatRoom? room, bool showCombatHud, int localSeat, Vector2 vp, float s, float dt, long nowMs)
    {
        if (!showCombatHud || cs == null || room == null || !GodotObject.IsInstanceValid(room))
        {
            for (int i = 0; i < MaxReticles; i++)
                if (_reticles[i] != null) ResetReticle(_reticles[i]);
            _obstacleCount = 0;
            return;
        }

        CollectCombatObstacles(run, cs, room);
        ReadOnlySpan<HudRect> obsSpan = _obstacles.AsSpan(0, _obstacleCount);
        ReadOnlySpan<HudRect> hpSpan = _hpBarHud.AsSpan(0, _hpBarHudCount);

        ulong tMs = Time.GetTicksMsec();
        if (tMs - _lastResolveMs >= ResolveRefreshMs)
        {
            _lastResolveMs = tMs;
            int nt = 0;
            NeuralTelemetrySnapshot? att = ShinigamiTelemetryHub.SelectPinnedAttention(localSeat, _combatSinceMs);
            if (att != null) nt = ResolveTargets(att, run, cs, room, localSeat, vp, s, obsSpan, hpSpan);
            AssignTargets(nt);
            RenderReadout(att, nt, localSeat);
        }

        float aW = ShinigamiTelemetryMath.SmoothingAlpha(dt, 6f);
        float aR = ShinigamiTelemetryMath.SmoothingAlpha(dt, 22f);
        for (int i = 0; i < MaxReticles; i++)
        {
            Reticle r = EnsureReticleAlive(i);
            if (r.Anchor == null && !r.Shown) continue;
            if (r.Anchor != null && GodotObject.IsInstanceValid(r.Anchor) && r.Anchor.IsVisibleInTree())
            {
                Rect2 m = Sts2Theme.GetScreenRect(r.Anchor);
                if (m.Size.X >= 4f && m.Size.Y >= 4f)
                    r.Rect = r.Shown ? new Rect2(r.Rect.Position.Lerp(m.Position, aR), r.Rect.Size.Lerp(m.Size, aR)) : m;
            }
            else if (r.Anchor != null)
            {
                r.Anchor = null; // card played / enemy died: fade out in place
                r.Target = 0f;
            }
            r.Weight += (r.Target - r.Weight) * aW;
            r.Lock = MathF.Min(1f, r.Lock + dt * 4.5f);
            if (r.Target <= 0f && r.Weight < 0.02f)
            {
                ResetReticle(r);
                continue;
            }
            DrawReticle(r, vp, s, obsSpan, hpSpan);
        }
    }

    private int ResolveTargets(NeuralTelemetrySnapshot att, RunState run, CombatState cs, NCombatRoom room, int localSeat, Vector2 vp, float s, ReadOnlySpan<HudRect> obsSpan, ReadOnlySpan<HudRect> hpSpan)
    {
        if (att.Sequence != _rankSeq)
        {
            _rankSeq = att.Sequence;
            // Rank deeper than the snapshot's own top-8: many top tokens are potions / orbs / other seats' cards with no
            // on-screen anchor, which is why only "a few" attentions used to light up.
            _ranked = att.FinalAttention.Length > 0 && att.Tokens.Length > 0
                ? NeuralTelemetrySnapshot.RankEntities(att.FinalAttention, att.Tokens, RankDepth)
                : att.TopEntities;
            _rankHandCount = -1;
            if (att.Tokens.Length > 0)
            {
                int hc = 0;
                foreach (TokenSlot t in att.Tokens)
                    if (t.Kind == EntityTokenKind.HandCard && t.Seat == localSeat) hc++;
                _rankHandCount = hc;
            }
        }

        // Hand positions are only trustworthy while the hand still has the size the model saw; after a play the
        // card reticles fade until the next read lands (enemies / relics / teammates stay locked).
        bool handOk = true;
        if (_rankHandCount >= 0 && (uint)localSeat < (uint)run.Players.Count)
        {
            int live = run.Players[localSeat].PlayerCombatState?.Hand.Cards.Count ?? -1;
            handOk = live == _rankHandCount;
        }

        Reticle probe = EnsureReticleAlive(0);
        int n = 0;
        int relicCount = 0;
        float top = 0f;
        for (int i = 0; i < _ranked.Length && n < MaxReticles; i++)
        {
            AttendedEntity e = _ranked[i];
            if (e.Slot.Kind == EntityTokenKind.HandCard && !handOk) continue;
            Control? anchor = ResolveEntityAnchor(e.Slot, run, cs, room, localSeat, out _, out ShinigamiEntityKind kind);
            if (anchor == null) continue;
            bool dup = false;
            for (int j = 0; j < n; j++) dup |= ReferenceEquals(_targets[j].Anchor, anchor); // Seat + creature tokens share a node
            if (dup) continue;
            Rect2 r = Sts2Theme.GetScreenRect(anchor);
            if (r.Size.X < 4f || r.Size.Y < 4f || r.End.X < 0f || r.End.Y < 0f || r.Position.X > vp.X || r.Position.Y > vp.Y)
                continue;

            float w = ShinigamiTelemetryMath.Clamp01(e.Weight);
            HudRect bracket = ShinigamiBracketLayout.ComputeBracketBox(ToHudRect(r), kind, s, vp.X, vp.Y, obsSpan, hpSpan);
            if (bracket.IsEmpty) continue;
            string alphaKey = ShinigamiTelemetryMath.FormatAlpha(w);
            Vector2 fullSz = MeasureTagSize(probe, ShinigamiTelemetryMath.FormatCyberAttnTag(w));
            Vector2 compactSz = MeasureTagSize(probe, "α" + alphaKey);
            ShinigamiTagLayout tagLayout = ShinigamiBracketLayout.ComputeInnerTagLayout(
                bracket, kind, fullSz.X, fullSz.Y, compactSz.X, compactSz.Y, w, s);
            if (!ShinigamiBracketLayout.CanAcceptCandidate(
                bracket, tagLayout.Rect, kind,
                _candBoxes, _candTags, _candKinds, n, relicCount,
                ShinigamiBracketLayout.DefaultMaxRelics,
                ShinigamiBracketLayout.DefaultMaxBodyOverlapFraction))
            {
                continue;
            }

            if (n == 0) top = MathF.Max(w, 1e-4f);
            _candBoxes[n] = bracket;
            _candTags[n] = tagLayout.Rect;
            _candKinds[n] = kind;
            _targets[n] = new ReticleTarget { Anchor = anchor, Kind = kind, Alpha = w, Rel = ShinigamiTelemetryMath.Clamp01(w / top), Rank = n };
            if (kind == ShinigamiEntityKind.Relic) relicCount++;
            n++;
        }
        for (int j = n; j < MaxReticles; j++) _targets[j] = default;
        return n;
    }

    private void AssignTargets(int nt)
    {
        Span<bool> matched = stackalloc bool[MaxReticles];
        Span<bool> placed = stackalloc bool[MaxReticles];
        for (int t = 0; t < nt; t++)
        {
            for (int i = 0; i < MaxReticles; i++)
            {
                Reticle ri = EnsureReticleAlive(i);
                if (matched[i] || !ReferenceEquals(ri.Anchor, _targets[t].Anchor)) continue;
                SetTarget(ri, _targets[t]);
                matched[i] = true;
                placed[t] = true;
                break;
            }
        }
        for (int t = 0; t < nt; t++)
        {
            if (placed[t]) continue;
            int free = -1;
            for (int i = 0; i < MaxReticles && free < 0; i++)
            {
                Reticle ri = EnsureReticleAlive(i);
                if (!matched[i] && ri.Anchor == null && !ri.Shown) free = i;
            }
            if (free < 0)
            {
                // Recycle the dimmest unclaimed slot, snapping immediately so brackets never glide over HP bars or relics.
                float best = float.MaxValue;
                for (int i = 0; i < MaxReticles; i++)
                {
                    Reticle ri = EnsureReticleAlive(i);
                    if (matched[i] || ri.Weight >= best) continue;
                    best = ri.Weight;
                    free = i;
                }
            }
            if (free < 0) continue;
            Reticle r = EnsureReticleAlive(free);
            r.Anchor = _targets[t].Anchor;
            r.Kind = _targets[t].Kind;
            r.Rect = Sts2Theme.GetScreenRect(r.Anchor);
            r.Weight = 0f;
            r.Lock = 0f;
            r.Shown = false;
            SetTarget(r, _targets[t]);
            matched[free] = true;
        }
        for (int i = 0; i < MaxReticles; i++)
            if (!matched[i] && _reticles[i] != null) _reticles[i].Target = 0f;
    }

    private static void SetTarget(Reticle r, in ReticleTarget t)
    {
        r.Kind = t.Kind;
        r.Target = 0.35f + 0.65f * MathF.Sqrt(t.Rel);
        r.Alpha = t.Alpha;
        r.Rank = t.Rank;
    }

    private void DrawReticle(Reticle r, Vector2 vp, float s, ReadOnlySpan<HudRect> obsSpan, ReadOnlySpan<HudRect> hpSpan)
    {
        Control? host = ResolveHostForKind(r.Kind);
        if (host == null || !GodotObject.IsInstanceValid(r.Root))
        {
            ResetReticle(r);
            return;
        }
        MoveReticleToHost(r, host);

        HudRect bracket = ShinigamiBracketLayout.ComputeBracketBox(ToHudRect(r.Rect), r.Kind, s, vp.X, vp.Y, obsSpan, hpSpan);
        if (bracket.IsEmpty)
        {
            r.Root.Visible = false;
            r.Shown = false;
            return;
        }

        float I = ShinigamiTelemetryMath.Clamp01(r.Weight);
        float lockEase = 1f - (1f - r.Lock) * (1f - r.Lock);
        ShinigamiBracketMetrics metrics = ShinigamiBracketLayout.ComputeBracketMetrics(
            bracket, r.Kind, isPrimary: r.Rank == 0, lockEase, s);
        float th = metrics.Thickness;
        float arm = metrics.ArmLength;

        float x0 = bracket.X, y0 = bracket.Y;
        float x1 = bracket.Right, y1 = bracket.Bottom;

        float pulse = 0.86f + 0.14f * MathF.Sin(_clock * 5.5f + r.Rank * 1.3f);
        Color c = r.Rank == 0 ? NeonRed.Lerp(WhiteHot, 0.35f + 0.2f * pulse) : NeonRed.Lerp(HotCrimson, 0.5f);
        c.A = (0.25f + 0.75f * I) * pulse;

        // ⌜ ⌝ ⌞ ⌟ — two razor segments per corner, strictly inside bracket bounds
        SetSeg(r.Seg[0], host, x0, y0, arm, th, c);
        SetSeg(r.Seg[1], host, x0, y0, th, arm, c);
        SetSeg(r.Seg[2], host, x1 - arm, y0, arm, th, c);
        SetSeg(r.Seg[3], host, x1 - th, y0, th, arm, c);
        SetSeg(r.Seg[4], host, x0, y1 - th, arm, th, c);
        SetSeg(r.Seg[5], host, x0, y1 - arm, th, arm, c);
        SetSeg(r.Seg[6], host, x1 - arm, y1 - th, arm, th, c);
        SetSeg(r.Seg[7], host, x1 - th, y1 - arm, th, arm, c);

        // Upper-left IN-BOX heat indicator (MicroBar on relics / narrow boxes < 56 px; compact / full α tag on larger boxes)
        EnsureMeasuredTagSizes(r, r.Alpha);
        ShinigamiTagLayout tagLayout = ShinigamiBracketLayout.ComputeInnerTagLayout(
            bracket, r.Kind,
            r.FullTagSize.X, r.FullTagSize.Y,
            r.CompactTagSize.X, r.CompactTagSize.Y,
            r.Alpha, s);

        if (tagLayout.Rect.IsEmpty)
        {
            r.Tag.Visible = false;
            r.MicroBg.Visible = false;
        }
        else if (tagLayout.Mode == ShinigamiTagMode.MicroBar)
        {
            r.Tag.Visible = false;
            Rect2 chipLocal = ScreenRectToLocal(host, tagLayout.Rect);
            r.MicroBg.Position = new Vector2(MathF.Round(chipLocal.Position.X), MathF.Round(chipLocal.Position.Y));
            r.MicroBg.Size = new Vector2(MathF.Max(2f, MathF.Round(chipLocal.Size.X)), MathF.Max(2f, MathF.Round(chipLocal.Size.Y)));
            r.MicroStyle.BorderColor = new Color(NeonRed, 0.45f + 0.55f * I);
            r.MicroBg.Modulate = new Color(1f, 1f, 1f, ShinigamiTelemetryMath.Clamp01(0.25f + 0.75f * I));

            HudRect localChip = new HudRect(0f, 0f, r.MicroBg.Size.X, r.MicroBg.Size.Y);
            Span<HudRect> pips = stackalloc HudRect[ShinigamiBracketLayout.MicroPipCount];
            int np = ShinigamiBracketLayout.ComputeMicroPips(localChip, s, pips);
            Color litCol = r.Rank == 0 ? NeonRed.Lerp(WhiteHot, 0.45f) : HotCrimson;
            for (int k = 0; k < ShinigamiBracketLayout.MicroPipCount; k++)
            {
                ColorRect pip = r.MicroPips[k];
                bool vis = k < np && !pips[k].IsEmpty;
                pip.Visible = vis;
                if (!vis) continue;
                pip.Position = new Vector2(pips[k].X, pips[k].Y);
                pip.Size = new Vector2(MathF.Max(1f, pips[k].W), MathF.Max(1f, pips[k].H));
                pip.Color = k < tagLayout.LitSegments ? litCol : CellOff;
            }
            if (!r.MicroBg.Visible) r.MicroBg.Visible = true;
        }
        else
        {
            r.MicroBg.Visible = false;
            if (!string.Equals(r.TagText, tagLayout.Text, StringComparison.Ordinal))
            {
                r.TagText = tagLayout.Text;
                r.Tag.Text = tagLayout.Text;
            }
            Rect2 tagLocal = ScreenRectToLocal(host, tagLayout.Rect);
            r.Tag.Position = new Vector2(MathF.Round(tagLocal.Position.X), MathF.Round(tagLocal.Position.Y));
            r.Tag.Size = new Vector2(MathF.Max(1f, MathF.Floor(tagLocal.Size.X)), MathF.Max(1f, MathF.Floor(tagLocal.Size.Y)));
            r.Tag.AddThemeColorOverride("font_color", r.Rank == 0 ? WhiteHot : HotCrimson);
            r.TagStyle.BorderColor = new Color(NeonRed, 0.45f + 0.55f * I);
            r.Tag.Modulate = new Color(1f, 1f, 1f, ShinigamiTelemetryMath.Clamp01(0.25f + 0.75f * I));
            if (!r.Tag.Visible) r.Tag.Visible = true;
        }

        if (!r.Root.Visible) r.Root.Visible = true;
        r.Shown = true;
    }

    private static void SetSeg(ColorRect seg, Control host, float x, float y, float w, float h, Color c)
    {
        Rect2 local = ScreenRectToLocal(host, new HudRect(x, y, w, h));
        seg.Position = new Vector2(MathF.Round(local.Position.X), MathF.Round(local.Position.Y));
        seg.Size = new Vector2(MathF.Max(1f, MathF.Round(local.Size.X)), MathF.Max(1f, MathF.Round(local.Size.Y)));
        seg.Color = c;
        if (!seg.Visible) seg.Visible = true;
    }

    private static void ResetReticle(Reticle r)
    {
        r.Anchor = null;
        r.Target = 0f;
        r.Weight = 0f;
        r.Lock = 0f;
        if (!r.Shown && (r.Root == null || !GodotObject.IsInstanceValid(r.Root) || !r.Root.Visible)) return;
        r.Shown = false;
        if (r.Root != null && GodotObject.IsInstanceValid(r.Root)) r.Root.Visible = false;
        for (int k = 0; k < 8; k++)
            if (r.Seg[k] != null && GodotObject.IsInstanceValid(r.Seg[k])) r.Seg[k].Visible = false;
        if (r.Tag != null && GodotObject.IsInstanceValid(r.Tag)) r.Tag.Visible = false;
        if (r.MicroBg != null && GodotObject.IsInstanceValid(r.MicroBg)) r.MicroBg.Visible = false;
    }

    private void RenderReadout(NeuralTelemetrySnapshot? att, int nt, int localSeat)
    {
        _sb.Clear();
        _sb.Append("ATTN TOP-3");
        if (att == null)
        {
            _sb.Append("\n· awaiting S").Append(localSeat.ToString(CultureInfo.InvariantCulture)).Append(" read");
        }
        else
        {
            int shown = 0;
            RunState? run = RunManager.Instance?.State;
            CombatManager? cm = CombatManager.Instance;
            CombatState? cs = cm != null && cm.IsInProgress ? cm.DebugOnlyGetState() : null;
            NCombatRoom? room = NCombatRoom.Instance;
            for (int i = 0; i < _ranked.Length && shown < 3; i++)
            {
                AttendedEntity e = _ranked[i];
                string name = "";
                if (run != null && cs != null && room != null) ResolveEntityAnchor(e.Slot, run, cs, room, localSeat, out name, out _);
                if (string.IsNullOrEmpty(name)) name = ShortSlot(e.Slot, localSeat);
                _sb.Append('\n').Append(Trunc(name, 10)).Append(' ').Append(ShinigamiTelemetryMath.FormatCyberAttnTag(e.Weight));
                shown++;
            }
            if (shown == 0) _sb.Append("\n· no screen entities");
        }
        if (_mindLine.Length > 0) _sb.Append('\n').Append(_mindLine);
        string txt = _sb.ToString();
        if (!string.Equals(_readout.Text, txt, StringComparison.Ordinal)) _readout.Text = txt;
    }

    private Control? ResolveEntityAnchor(in TokenSlot slot, RunState run, CombatState cs, NCombatRoom room, int localSeat, out string name, out ShinigamiEntityKind kind)
    {
        name = "";
        kind = ShinigamiEntityKind.Creature;
        try
        {
            switch (slot.Kind)
            {
                case EntityTokenKind.HandCard:
                {
                    kind = ShinigamiEntityKind.Card;
                    if (slot.Seat != localSeat || slot.Seat < 0 || slot.Seat >= run.Players.Count) return null;
                    Player p = run.Players[slot.Seat];
                    IReadOnlyList<CardModel>? hand = p.PlayerCombatState?.Hand.Cards;
                    if (hand == null || slot.Pos < 0 || slot.Pos >= hand.Count) return null;
                    CardModel card = hand[slot.Pos];
                    name = (card.Title ?? "").ToUpperInvariant();
                    NPlayerHand? nh = NPlayerHand.Instance;
                    if (nh == null || !GodotObject.IsInstanceValid(nh) || nh.ActiveHolders == null) return null;
                    for (int i = 0; i < nh.ActiveHolders.Count; i++)
                    {
                        NHandCardHolder h = nh.ActiveHolders[i];
                        if (h != null && GodotObject.IsInstanceValid(h) && h.CardNode != null && ReferenceEquals(h.CardNode.Model, card))
                            return h.Hitbox != null && GodotObject.IsInstanceValid(h.Hitbox) ? h.Hitbox : h;
                    }
                    return null;
                }
                case EntityTokenKind.Enemy:
                {
                    kind = ShinigamiEntityKind.Creature;
                    IReadOnlyList<Creature> enemies = cs.Enemies;
                    if (slot.Pos < 0 || slot.Pos >= enemies.Count) return null;
                    Creature e = enemies[slot.Pos];
                    if (e == null || !e.IsAlive) return null;
                    name = (e.Name ?? "").ToUpperInvariant();
                    return CreatureAnchor(room, e);
                }
                case EntityTokenKind.PlayerCreature:
                case EntityTokenKind.Seat:
                {
                    kind = ShinigamiEntityKind.Creature;
                    if (slot.Seat < 0 || slot.Seat >= run.Players.Count) return null;
                    name = slot.Seat == localSeat ? "SELF" : "S" + slot.Seat.ToString(CultureInfo.InvariantCulture) + " MATE";
                    return CreatureAnchor(room, run.Players[slot.Seat].Creature);
                }
                case EntityTokenKind.Relic:
                {
                    kind = ShinigamiEntityKind.Relic;
                    if (slot.Seat != localSeat || slot.Zone != 1) return null;
                    name = "RELIC#" + (slot.Pos + 1).ToString(CultureInfo.InvariantCulture);
                    NRelicInventory? inv = NRun.Instance?.GlobalUi?.RelicInventory;
                    if (inv == null || !GodotObject.IsInstanceValid(inv) || !inv.IsVisibleInTree()) return null;
                    int seen = 0;
                    int count = Math.Min(inv.GetChildCount(), 64);
                    for (int i = 0; i < count; i++)
                    {
                        if (inv.GetChild(i) is not Control c || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) continue;
                        if (seen == slot.Pos) return c;
                        seen++;
                    }
                    return null;
                }
                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static Control? CreatureAnchor(NCombatRoom room, Creature? creature)
    {
        if (creature == null) return null;
        NCreature? node = room.GetCreatureNode(creature);
        if (node == null || !GodotObject.IsInstanceValid(node) || !node.IsVisibleInTree()) return null;
        return node.Hitbox != null && GodotObject.IsInstanceValid(node.Hitbox) ? node.Hitbox : node;
    }

    private static string ShortSlot(in TokenSlot slot, int viewSeat)
    {
        var inv = CultureInfo.InvariantCulture;
        string n = (slot.Pos + 1).ToString(inv);
        return slot.Kind switch
        {
            EntityTokenKind.HandCard => "HAND#" + n,
            EntityTokenKind.Enemy => "ENEMY#" + n,
            EntityTokenKind.PlayerCreature or EntityTokenKind.Seat => slot.Seat == viewSeat ? "SELF" : "S" + slot.Seat.ToString(inv) + " MATE",
            EntityTokenKind.Pet => "PET",
            EntityTokenKind.Relic => "RELIC#" + n,
            EntityTokenKind.Potion => "POTION#" + n,
            EntityTokenKind.Orb => "ORB#" + n,
            _ => "TOKEN",
        };
    }

    // =====================================================================
    //  Glass-box seat probe (backstop for every new local combat board)
    // =====================================================================

    /// <summary>
    /// Makes sure every new local combat board gets a glass-box read while Shinigami is ON: Live Tutor's pre-warm and the
    /// Tutor-OFF probe normally publish within a few hundred ms; if nothing has published for the local seat since the board
    /// last changed (e.g. Tutor had already cached this board before the HUD was turned on), fire one Temp=0 evaluation
    /// off-thread. The sidecar path mirrors it into the shadow <c>.btsm</c> tap; the Pure C# path taps it directly.
    /// Never wakes or swaps a brain, at most one in flight, never on the enemy turn or during card animations.
    /// </summary>
    private void TickSeatProbe(RunManager rm, RunState run, CombatManager cm, CombatState cs, int localSeat, long nowMs)
    {
        if (Entry.IsSmokeTest || localSeat < 0 || localSeat >= run.Players.Count) return;
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && party.IsLocalSeatAfkAutopilot) return; // the bot's own decisions already feed this seat
        Player me = run.Players[localSeat];

        // Timestamp board changes as soon as they happen (even mid-animation), so a Tutor read that lands while a card
        // play is still resolving counts as "already read" and the probe does not double up on it.
        ulong sig = ComputeBoardSig(run, cs, me);
        if (sig != _boardSig)
        {
            _boardSig = sig;
            _boardChangedAtMs = nowMs;
            _eligibleSinceMs = 0;
        }
        if (cs.CurrentSide != CombatSide.Player || !me.Creature.IsAlive || cm.IsPlayerReadyToEndTurn(me) || rm.ActionExecutor.IsRunning)
        {
            _eligibleSinceMs = 0;
            return;
        }
        if (_eligibleSinceMs == 0) _eligibleSinceMs = nowMs; // grace runs from the moment the board settled
        if (sig == _probedSig || nowMs - _lastProbeFireMs < ProbeMinIntervalMs) return;
        bool inflight = Volatile.Read(ref _probeInflight) != 0;
        long lastRead = ShinigamiTelemetryHub.LatestCapturedAtForSeat(localSeat);
        if (lastRead >= _boardChangedAtMs) return; // Tutor / live decision / Tutor-OFF probe already read this board
        long graceAnchor = Math.Max(_boardChangedAtMs, _eligibleSinceMs);
        if (!ShinigamiTelemetryMath.ShouldFireSeatProbe(graceAnchor, nowMs, lastRead, ProbeGraceMs, inflight)) return;
        if (Entry.Coordinator?.Brain is not TcpBrain tcp) return;

        _probedSig = sig;
        _lastProbeFireMs = nowMs;
        var (frame, actions) = tcp.EncodeCombatOnMainThread(run, cs, me, localSeat);
        if (frame == null || actions.Count == 0) return;
        string ch = me.Character?.Id.Entry ?? "IRONCLAD";
        Interlocked.Exchange(ref _probeInflight, 1);
        long fires = Interlocked.Increment(ref _probeFires);
        if (fires == 1) Log.Info($"[Shinigami] glass-box seat probe armed (S{localSeat}, {actions.Count} actions) — no read had landed for this board");
        _ = Task.Run(() =>
        {
            try { tcp.EvaluateSeatActionsOffThread(frame, ch, localSeat); }
            catch { }
            finally { Interlocked.Exchange(ref _probeInflight, 0); }
        });
    }

    private static ulong Mix(ulong h, ulong v)
    {
        h ^= v;
        h *= 1099511628211UL;
        return h;
    }

    private static ulong ComputeBoardSig(RunState run, CombatState cs, Player me)
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)run.TotalFloor);
        h = Mix(h, (ulong)cs.RoundNumber);
        h = Mix(h, (ulong)me.Creature.CurrentHp);
        h = Mix(h, (ulong)me.Creature.Block);
        PlayerCombatState? pcs = me.PlayerCombatState;
        if (pcs != null)
        {
            h = Mix(h, (ulong)pcs.Energy);
            IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
            h = Mix(h, (ulong)hand.Count);
            for (int i = 0; i < hand.Count; i++)
            {
                h = Mix(h, (ulong)RuntimeHelpers.GetHashCode(hand[i]));
                h = Mix(h, (ulong)hand[i].CurrentUpgradeLevel);
            }
        }
        for (int i = 0; i < cs.Enemies.Count; i++)
        {
            Creature e = cs.Enemies[i];
            h = Mix(h, e.IsAlive ? 1UL : 0UL);
            h = Mix(h, (ulong)e.CurrentHp);
            h = Mix(h, (ulong)e.Block);
        }
        return h;
    }

    // =====================================================================
    //  Compact tab card + co-op mind read
    // =====================================================================

    private void RefreshCard(bool inCombat)
    {
        if (!_docked) return;
        var inv = CultureInfo.InvariantCulture;
        string state = !inCombat ? "STANDBY" : _snap != null && _snap.IsGlassBox ? "LIVE" : "ARMING";
        string title = "👁 CYBER HUD: CENTER-TOP · " + state;
        if (_cardTitle.Text != title) _cardTitle.Text = title;

        _sb.Clear();
        NeuralTelemetrySnapshot? s = _snap;
        if (s != null)
        {
            _sb.Append(ShortModel(s.Model)).Append(" · ").Append(SourceTag(s)).Append(' ').Append(s.InferMs.ToString("0", inv)).Append(" ms");
            if (s.IsGlassBox) _sb.Append(" · tap ").Append(s.CaptureMs.ToString("0.0", inv)).Append(" ms");
        }
        else
        {
            _sb.Append(Entry.Coordinator?.Brain is TcpBrain ? "awaiting SpireNet read" : "no neural brain (heuristic)");
        }
        _sb.Append('\n').Append(ShinigamiShadowTap.StatusLabel);
        if (Interlocked.Read(ref _probeFires) > 0) _sb.Append(" · probes ").Append(Interlocked.Read(ref _probeFires).ToString(inv));
        if (!inCombat) _sb.Append(" · strip returns in combat");
        string st = _sb.ToString();
        if (_cardStatus.Text != st) _cardStatus.Text = st;
    }

    private void RefreshCoop(RunState run)
    {
        var inv = CultureInfo.InvariantCulture;
        AiPartyRun? party = AiPartyRun.Current;
        IReadOnlyList<int>? aiSeats = party?.AiSeats;
        if (party == null || aiSeats == null || aiSeats.Count == 0)
        {
            for (int i = 0; i < MaxCoopBots; i++)
                if (_coopRows[i].Root.Visible) _coopRows[i].Root.Visible = false;
            _mindLine = "";
            return;
        }

        BotHumanDynamics dyn = BotHumanDynamics.Shared;
        int bestSeat = -1;
        float bestLambda = -1f;
        MoodState bestMood = default;
        bool bestSpike = false;
        for (int i = 0; i < MaxCoopBots; i++)
        {
            CoopRow row = _coopRows[i];
            bool has = i < aiSeats.Count;
            if (row.Root.Visible != (has && _docked)) row.Root.Visible = has && _docked;
            if (!has) continue;
            int seat = aiSeats[i];
            SeatHumanDynamics sd = dyn.GetSeat(seat);
            MoodState m = sd.Mood;
            float lambda = dyn.Hawkes.GetIntensity(seat);
            bool spike = sd.LastImpulse.Tier == ImpulseTier.TailSpike;
            if (lambda > bestLambda || (spike && !bestSpike))
            {
                bestLambda = lambda;
                bestSeat = seat;
                bestMood = m;
                bestSpike = spike;
            }
            if (!_docked) continue;

            string ch = seat >= 0 && seat < run.Players.Count ? Config.FormatCharTitle(run.Players[seat].Character?.Id.Entry) : "";
            row.Name.Text = $"S{seat.ToString(inv)} {Trunc(party.GetSeatDisplayName(seat), 8)} {Trunc(ch, 3).ToUpperInvariant()}";
            SetSignedGauge(row, 0, m.Tilt);
            SetSignedGauge(row, 1, m.Hubris);
            SetSignedGauge(row, 2, m.Focus);
            SetSignedGauge(row, 3, m.Warmth);
            row.Stats.Text = (spike ? "⚡λ" : "λ") + Dec(lambda);
        }

        if (bestSeat < 0)
        {
            _mindLine = "";
            return;
        }
        // Dominant mood axis of the most excited bot: "MIND S1 TLT+.42 λ.05"
        (string tag, float v) dom = ("TLT", bestMood.Tilt);
        if (MathF.Abs(bestMood.Hubris) > MathF.Abs(dom.v)) dom = ("HUB", bestMood.Hubris);
        if (MathF.Abs(bestMood.Focus) > MathF.Abs(dom.v)) dom = ("FOC", bestMood.Focus);
        if (MathF.Abs(bestMood.Warmth) > MathF.Abs(dom.v)) dom = ("WRM", bestMood.Warmth);
        _mindLine = bestSpike
            ? $"MIND S{bestSeat.ToString(inv)} λ SPIKE {Dec(bestLambda)}"
            : $"MIND S{bestSeat.ToString(inv)} {dom.tag}{SignedDec(dom.v)} λ{Dec(bestLambda)}";
    }

    private void SetSignedGauge(CoopRow row, int k, float v)
    {
        float x = float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
        Vector2 bgPos = row.Bg[k].Position;
        Vector2 bgSize = row.Bg[k].Size;
        float half = bgSize.X * 0.5f;
        float len = MathF.Abs(x) * half;
        float x0 = x >= 0f ? bgPos.X + half : bgPos.X + half - len;
        row.Fill[k].Position = new Vector2(x0, bgPos.Y);
        row.Fill[k].Size = new Vector2(MathF.Max(1f, len), bgSize.Y);
        row.Fill[k].Color = x >= 0f ? LaserPink : NeonRed;
    }

    // =====================================================================
    //  Formatting helpers
    // =====================================================================

    private static string Dec(float v)
    {
        if (!float.IsFinite(v)) return ".--";
        float a = MathF.Abs(v);
        string body = a >= 9.995f ? a.ToString("0", CultureInfo.InvariantCulture)
            : a >= 0.995f ? a.ToString("0.0", CultureInfo.InvariantCulture)
            : "." + ((int)MathF.Round(a * 100f)).ToString("00", CultureInfo.InvariantCulture);
        return v < 0f ? "-" + body : body;
    }

    private static string SignedDec(float v) => float.IsFinite(v) && v >= 0f ? "+" + Dec(v) : Dec(v);

    private static string Trunc(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s.Substring(0, max);
    }

    private static string ShortModel(string model)
    {
        if (string.IsNullOrEmpty(model)) return "SpireNet";
        return model.Length <= 26 ? model : model.Substring(0, 25) + "…";
    }

    /// <summary>Compact model tag for the strip: the <c>exp#</c> token if present (e.g. <c>EXP3</c>), else a short model name.</summary>
    private static string ExpTag(string model)
    {
        if (string.IsNullOrEmpty(model)) return "SPIRENET";
        int i = model.IndexOf("exp", StringComparison.OrdinalIgnoreCase);
        if (i >= 0)
        {
            int j = i + 3;
            while (j < model.Length && char.IsDigit(model[j])) j++;
            if (j > i + 3) return model.Substring(i, j - i).ToUpperInvariant();
        }
        return Trunc(model, 12).ToUpperInvariant();
    }

#if !WORKSHOP_BUILD
    internal readonly record struct DevShinigamiReticleSnapshot(
        string Kind,
        Rect2 BoxRect,
        Rect2 TagRect,
        bool HasTagRect,
        string TagText,
        string HostName);

    internal readonly record struct DevShinigamiSnapshot(
        bool Enabled,
        bool StripVisible,
        Rect2? StripRect,
        List<DevShinigamiReticleSnapshot> Reticles,
        List<Rect2> RelicRects,
        List<Rect2> HpBarRects);

    internal Rect2? GetStripRectForDevApi() =>
        _visible && GodotObject.IsInstanceValid(_strip) && _strip.Visible ? Sts2Theme.GetScreenRect(_strip) : null;

    internal Rect2? GetCardRectForDevApi() =>
        _visible && GodotObject.IsInstanceValid(_card) && _card.IsVisibleInTree() ? Sts2Theme.GetScreenRect(_card) : null;

    internal string GetCardStatusTextForDevApi() =>
        GodotObject.IsInstanceValid(_cardStatus) ? (_cardStatus.Text ?? "") : "";

    internal string GetMindLineForDevApi() => _mindLine ?? "";

    internal DevShinigamiSnapshot GetDebugSnapshotForDevApi()
    {
        bool enabled = Entry.Config?.ShinigamiMode ?? false;
        Rect2? stripRect = GetStripRectForDevApi();
        bool stripVis = stripRect.HasValue;

        var reticles = new List<DevShinigamiReticleSnapshot>();
        for (int i = 0; i < MaxReticles; i++)
        {
            Reticle? r = _reticles[i];
            if (r == null || !r.Shown || r.Root == null || !GodotObject.IsInstanceValid(r.Root) || !r.Root.IsVisibleInTree())
                continue;

            Rect2? boxUnion = null;
            for (int k = 0; k < 8; k++)
            {
                ColorRect seg = r.Seg[k];
                if (seg == null || !GodotObject.IsInstanceValid(seg) || !seg.IsVisibleInTree()) continue;
                Rect2 sr = Sts2Theme.GetScreenRect(seg);
                if (sr.Size.X <= 0f || sr.Size.Y <= 0f) continue;
                boxUnion = boxUnion.HasValue ? boxUnion.Value.Merge(sr) : sr;
            }
            if (!boxUnion.HasValue) continue;

            bool hasTag = false;
            Rect2 tagRect = default;
            string tagText = "";
            if (r.Tag != null && GodotObject.IsInstanceValid(r.Tag) && r.Tag.IsVisibleInTree())
            {
                tagRect = Sts2Theme.GetScreenRect(r.Tag);
                hasTag = tagRect.Size.X > 0f && tagRect.Size.Y > 0f;
                tagText = r.Tag.Text ?? r.TagText ?? "";
            }
            else if (r.MicroBg != null && GodotObject.IsInstanceValid(r.MicroBg) && r.MicroBg.IsVisibleInTree())
            {
                tagRect = Sts2Theme.GetScreenRect(r.MicroBg);
                hasTag = tagRect.Size.X > 0f && tagRect.Size.Y > 0f;
                tagText = "micro";
            }

            string hostName = "";
            try { hostName = r.Root.GetParent()?.Name.ToString() ?? ""; } catch { }
            reticles.Add(new DevShinigamiReticleSnapshot(
                r.Kind.ToString(),
                boxUnion.Value,
                tagRect,
                hasTag,
                tagText,
                hostName));
        }

        var relicRects = new List<Rect2>();
        try
        {
            NRelicInventory? inv = NRun.Instance?.GlobalUi?.RelicInventory;
            if (inv != null && GodotObject.IsInstanceValid(inv) && inv.IsVisibleInTree())
            {
                int count = Math.Min(inv.GetChildCount(), 64);
                for (int i = 0; i < count; i++)
                {
                    if (inv.GetChild(i) is not Control c || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) continue;
                    Rect2 rr = Sts2Theme.GetScreenRect(c);
                    if (rr.Size.X >= 4f && rr.Size.Y >= 4f) relicRects.Add(rr);
                }
            }
        }
        catch { }

        var hpRects = new List<Rect2>();
        try
        {
            RunState? run = RunManager.Instance?.State;
            CombatManager? cm = CombatManager.Instance;
            CombatState? cs = cm != null && cm.IsInProgress ? cm.DebugOnlyGetState() : null;
            NCombatRoom? room = NCombatRoom.Instance;
            CollectCreatureHpBarRects(run, cs, room, new HashSet<Creature>(), hpRects);
        }
        catch (Exception ex)
        {
            WarnHpBarOncePerWindow("GetDebugSnapshotForDevApi.HpBars", ex);
        }

        return new DevShinigamiSnapshot(enabled, stripVis, stripRect, reticles, relicRects, hpRects);
    }
#endif
}
