using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Voice;

namespace BotTheSpire.Ui;

/// <summary>
/// Native STS2 obsidian-and-brass 3D-anchored speech bubbles with real character portrait crests,
/// click-through passive callouts/roasts, smooth spring pop-ins, inter-bubble collision solving,
/// bottom-center map banter placement, and a Steam Deck Top-Center Hold Banner with a smooth ColorRect progress bar.
/// </summary>
public sealed class AiSpeechBubbleOverlay
{
    public const double DefaultRoastDurationSec = 14.0;
    public const ulong DefaultRoastDurationMs = 14000;

    private sealed class ActiveBubble
    {
        public int Seat;
        public string Character = "";
        public string DisplayLabel = "";
        public Creature? AnchorCreature;
        public PanelContainer Panel = null!;
        public StyleBox Style = null!;
        public TextureRect? Tail;
        public TextureRect Portrait = null!;
        public Label HeaderLabel = null!;
        public Label BodyLabel = null!;
        public HBoxContainer HoldFooter = null!;
        public Control ProgressTrack = null!;
        public ColorRect ProgressFill = null!;
        public Label TimerLabel = null!;
        public Button WaveOnBtn = null!;
        public ulong CreatedMs;
        public ulong ExpiresMs;
        public bool IsHoldRequest;
        public bool IsRoast;
        public bool IsTypingIndicator;
        public double HoldTotalMs;
        public ulong HoldStartMs;
        public int LastShownTenths = -1;
    }

    private struct CombatFormationBounds
    {
        public bool HasAllies;
        public float AlliesTopY;
        public float AlliesLeftX;
        public float AlliesRightX;
        public bool HasEnemies;
        public float EnemiesLeftX;
        public float MpSidebarRightX;
        public float SafeTopY;
        public float HandSafeTopY;
    }

    private readonly Config _cfg;
    private readonly Control _layer;
    private readonly Action _onWaveOn;
    private readonly Dictionary<int, ActiveBubble> _bubbles = new Dictionary<int, ActiveBubble>(4);

    // Preallocated zero-allocation Tick() scratch buffers
    private readonly List<int> _expiredScratch = new List<int>(4);
    private readonly List<ActiveBubble> _layoutScratch = new List<ActiveBubble>(4);
    private readonly Rect2[] _rectsScratch = new Rect2[8];
    private readonly bool[] _pinnedScratch = new bool[8];
    private readonly List<ActiveBubble> _combatBubblesScratch = new List<ActiveBubble>(8);
    private readonly Vector2[] _combatSizesScratch = new Vector2[8];
    private readonly float[] _combatAnchorYScratch = new float[8];
    private readonly List<int> _combatOrderScratch = new List<int>(8);
    private readonly List<Rect2> _hardKeepoutsScratch = new List<Rect2>(36);
    private readonly List<Rect2> _softKeepoutsScratch = new List<Rect2>(16);
    private readonly List<Rect2> _placedScratch = new List<Rect2>(8);
    private readonly List<Vector2> _candidatesScratch = new List<Vector2>(160);
    private readonly HashSet<Creature> _seenCreaturesScratch = new HashSet<Creature>(12);

    public AiSpeechBubbleOverlay(Node root, Config cfg, Action onWaveOn)
    {
        _cfg = cfg;
        _onWaveOn = onWaveOn;
        _layer = OverlayHostStack.GetLayerHost(root, 108, "BotTheSpireSpeechBubbles", OverlayScope.InRunUnderOverlay);
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private void OnUiScaleChanged()
    {
        if (!GodotObject.IsInstanceValid(_layer)) return;
        foreach (ActiveBubble b in _bubbles.Values)
        {
            if (GodotObject.IsInstanceValid(b.Panel))
            {
                ApplyVisualStyle(b, b.IsRoast, b.IsHoldRequest);
                b.Panel.ResetSize();
            }
        }
    }

    /// <summary>Show or update a teammate hold/request bubble (with smooth brass progress bar + "▶ Go" button).</summary>
    public void ShowRequest(Player speaker, int seat, string message, ulong holdStartMs, ulong holdMaxMs, bool recordInFlightRecorder = true)
    {
        if (!_cfg.SpeechBubbles) return;
        string safeMessage = SpireGptTextSanitizer.SanitizeBubbleText(
            message, allowPwinJargon: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled, out int sanitizedTags, out bool pwinScrubbed);
        BotSreTelemetry.RecordBubbleRender("hold_request", sanitizedTags, pwinScrubbed);
        if (string.IsNullOrWhiteSpace(safeMessage)) return;

        Sts2Theme.EnsureFontsLoaded();
        ulong now = Time.GetTicksMsec();
        string ch = speaker.Character?.Id.Entry ?? $"SEAT {seat}";
        ActiveBubble b = GetOrCreateBubble(seat, ch, speaker);
        bool resetAnim = b.IsRoast || !b.IsHoldRequest || b.HoldStartMs != holdStartMs;
        if (recordInFlightRecorder && resetAnim)
        {
            BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                seat: seat,
                speakerOverride: string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel,
                characterOverride: ch);
            BanterFlightRecorder.RecordUtterance(in ctx, trigger: "hold_request", source: "template", finalText: safeMessage);
        }
        FilmRoomTracker.Instance.RecordChatLine(string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel, isHuman: false, safeMessage);
        b.AnchorCreature = speaker.Creature;
        if (b.IsRoast || !b.IsHoldRequest)
        {
            ApplyVisualStyle(b, isRoast: false, isHold: true);
        }
        b.BodyLabel.Text = !_cfg.SeenYieldTip
            ? $"“{safeMessage}”\n(Tip: Squad waits for your setup — tap ▶ Go anytime)"
            : $"“{safeMessage}”";
        b.BodyLabel.Modulate = Colors.White;
        b.IsTypingIndicator = false;
        if (!_cfg.SeenYieldTip)
        {
            _cfg.SeenYieldTip = true;
            _cfg.Save(Entry.ConfigPath);
        }
        b.IsHoldRequest = true;
        b.HoldStartMs = holdStartMs;
        b.HoldTotalMs = holdMaxMs == 0UL ? 0.0 : Math.Max(500, holdMaxMs);
        b.LastShownTenths = -1;
        if (resetAnim) b.CreatedMs = now;
        b.ExpiresMs = holdMaxMs == 0UL ? ulong.MaxValue : holdStartMs + holdMaxMs + 250;
        b.WaveOnBtn.Visible = true;
        b.WaveOnBtn.MouseFilter = Control.MouseFilterEnum.Stop;
        b.HoldFooter.Visible = true;
        b.Panel.MouseFilter = Control.MouseFilterEnum.Ignore;
        b.Panel.Visible = true;
        UpdateTimerBar(b, now);
        b.Panel.ResetSize();
    }

    /// <summary>Show a high-visibility fiery molten amber-crimson roast bubble with punchy pop-in and longer duration.</summary>
    public void ShowRoast(Player speaker, int seat, string message, ulong durationMs = DefaultRoastDurationMs, bool recordInFlightRecorder = true)
    {
        ShowCallout(speaker, seat, message, durationMs, isRoast: true, recordInFlightRecorder: recordInFlightRecorder);
    }

    /// <summary>Show a short click-through speech bubble (Campfire Mend plea, tactical callout, map banter, or roast).</summary>
    public void ShowCallout(Player speaker, int seat, string message, ulong durationMs = 4500, bool isRoast = false, bool recordInFlightRecorder = true)
    {
        if (!_cfg.SpeechBubbles) return;
        string safeMessage = SpireGptTextSanitizer.SanitizeBubbleText(
            message, allowPwinJargon: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled, out int sanitizedTags, out bool pwinScrubbed);
        BotSreTelemetry.RecordBubbleRender(isRoast ? "roast" : "callout", sanitizedTags, pwinScrubbed);
        if (string.IsNullOrWhiteSpace(safeMessage)) return;

        Sts2Theme.EnsureFontsLoaded();
        ulong now = Time.GetTicksMsec();
        ulong effectiveDurationMs = isRoast
            ? Math.Clamp(durationMs, 2500UL, 32000UL)
            : _cfg.ScalePassiveDialogDurationMs(durationMs);
        string ch = speaker.Character?.Id.Entry ?? $"SEAT {seat}";
        ActiveBubble b = GetOrCreateBubble(seat, ch, speaker);
        if (recordInFlightRecorder)
        {
            BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                seat: seat,
                speakerOverride: string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel,
                characterOverride: ch);
            BanterFlightRecorder.RecordUtterance(in ctx, trigger: isRoast ? "roast" : "callout", source: "template", finalText: safeMessage);
        }
        FilmRoomTracker.Instance.RecordChatLine(string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel, isHuman: false, safeMessage);
        b.AnchorCreature = speaker.Creature;
        ApplyVisualStyle(b, isRoast, isHold: false);
        b.BodyLabel.Text = $"“{safeMessage}”";
        b.BodyLabel.Modulate = Colors.White;
        b.IsTypingIndicator = false;
        b.IsHoldRequest = false;
        b.CreatedMs = now;
        b.ExpiresMs = now + effectiveDurationMs;
        b.WaveOnBtn.Visible = false;
        b.WaveOnBtn.MouseFilter = Control.MouseFilterEnum.Ignore;
        b.HoldFooter.Visible = false;
        b.Panel.MouseFilter = Control.MouseFilterEnum.Ignore;
        b.Panel.Visible = true;
        float startScale = isRoast ? 0.85f : 0.90f;
        b.Panel.Scale = new Vector2(startScale, startScale);
        if (isRoast && b.Panel.GetParent() == _layer)
        {
            _layer.MoveChild(b.Panel, _layer.GetChildCount() - 1);
        }
        b.Panel.ResetSize();
    }

    /// <summary>
    /// Displays a subtle, short-lived <c>"..."</c> typing indicator above a responding bot while
    /// off-thread SpireGPT free-chat generation runs. Seamlessly replaced in-place by
    /// <see cref="ShowCallout"/> the instant the real reply arrives. Never pollutes FilmRoom or
    /// overwrites an active manual Hold Request banner.
    /// </summary>
    public void ShowTypingIndicator(Player speaker, int seat, ulong durationMs = 4750)
    {
        if (!_cfg.SpeechBubbles) return;
        if (_bubbles.TryGetValue(seat, out ActiveBubble? existing) && existing.IsHoldRequest)
            return;

        Sts2Theme.EnsureFontsLoaded();
        ulong now = Time.GetTicksMsec();
        string ch = speaker.Character?.Id.Entry ?? $"SEAT {seat}";
        ActiveBubble b = GetOrCreateBubble(seat, ch, speaker);
        b.AnchorCreature = speaker.Creature;
        ApplyVisualStyle(b, isRoast: false, isHold: false);
        b.BodyLabel.Text = "...";
        b.BodyLabel.Modulate = new Color(1f, 1f, 1f, 0.72f);
        b.IsHoldRequest = false;
        b.IsTypingIndicator = true;
        b.CreatedMs = now;
        b.ExpiresMs = now + Math.Clamp(durationMs, 800UL, 8000UL);
        b.WaveOnBtn.Visible = false;
        b.WaveOnBtn.MouseFilter = Control.MouseFilterEnum.Ignore;
        b.HoldFooter.Visible = false;
        b.Panel.MouseFilter = Control.MouseFilterEnum.Ignore;
        b.Panel.Visible = true;
        b.Panel.Scale = new Vector2(0.92f, 0.92f);
        b.Panel.ResetSize();
    }

    /// <summary>Clears an active <c>"..."</c> typing indicator bubble on <paramref name="seat"/> if still showing.</summary>
    public void ClearTypingIndicator(int seat)
    {
        if (_bubbles.TryGetValue(seat, out ActiveBubble? b) && b.IsTypingIndicator)
        {
            RemoveBubble(seat);
        }
    }

    /// <summary>
    /// Displays a speech bubble received from the Host over <see cref="BubbleSyncProtocol"/> on a modded
    /// client PC (where <see cref="AiPartyRun.Current"/> is null, but <see cref="RunManager.Instance"/> holds
    /// the live <see cref="RunState"/> and 3D creature nodes).
    /// </summary>
    public void ShowRemoteBubble(int seat, string character, string message, bool isHold, double durationSec, bool isRoast = false, bool recordInFlightRecorder = true)
    {
        if (!_cfg.SpeechBubbles || string.IsNullOrEmpty(message)) return;
        string safeMessage = SpireGptTextSanitizer.SanitizeBubbleText(
            message, allowPwinJargon: BotTheSpire.Tutor.TutorWhatIfController.IsTutorEffectivelyEnabled, out int sanitizedTags, out bool pwinScrubbed);
        bool effectiveRoast = !isHold && isRoast;
        string kind = isHold ? "remote_hold" : (effectiveRoast ? "remote_roast" : "remote_callout");
        BotSreTelemetry.RecordBubbleRender(kind, sanitizedTags, pwinScrubbed);
        if (string.IsNullOrWhiteSpace(safeMessage)) return;

        Sts2Theme.EnsureFontsLoaded();
        ulong now = Time.GetTicksMsec();
        ulong baseDurMs = (ulong)Math.Max(500, Math.Round(durationSec * 1000.0));
        ulong durMs = isHold
            ? baseDurMs
            : (effectiveRoast
                ? Math.Clamp(baseDurMs, 2500UL, 32000UL)
                : _cfg.ScalePassiveDialogDurationMs(baseDurMs));

        RunState? run = RunManager.Instance?.State;
        Player? speaker = (run != null && seat >= 0 && seat < run.Players.Count) ? run.Players[seat] : null;
        string ch = !string.IsNullOrWhiteSpace(character)
            ? character
            : (speaker?.Character?.Id.Entry ?? $"SEAT {seat}");

        ActiveBubble b = GetOrCreateBubble(seat, ch, speaker);
        if (recordInFlightRecorder)
        {
            BanterFlightContext ctx = BanterFlightContextBuilder.CaptureLive(
                seat: seat,
                run: run,
                speakerOverride: string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel,
                characterOverride: ch);
            BanterFlightRecorder.RecordUtterance(in ctx, trigger: kind, source: "template", finalText: safeMessage);
        }
        FilmRoomTracker.Instance.RecordChatLine(string.IsNullOrWhiteSpace(b.DisplayLabel) ? ch : b.DisplayLabel, isHuman: false, safeMessage);
        bool wasHold = b.IsHoldRequest && !b.IsRoast;
        if (speaker != null) b.AnchorCreature = speaker.Creature;
        ApplyVisualStyle(b, effectiveRoast, isHold: isHold);

        if (isHold)
        {
            bool indefiniteHold = durationSec <= 0.01;
            b.BodyLabel.Text = !_cfg.SeenYieldTip
                ? $"“{safeMessage}”\n(Tip: Squad waits for your setup — tap ▶ Go anytime)"
                : $"“{safeMessage}”";
            b.BodyLabel.Modulate = Colors.White;
            b.IsTypingIndicator = false;
            if (!_cfg.SeenYieldTip)
            {
                _cfg.SeenYieldTip = true;
                _cfg.Save(Entry.ConfigPath);
            }
            b.IsHoldRequest = true;
            b.HoldStartMs = now;
            b.HoldTotalMs = indefiniteHold ? 0.0 : durMs;
            b.LastShownTenths = -1;
            if (!wasHold) b.CreatedMs = now;
            b.ExpiresMs = indefiniteHold ? ulong.MaxValue : now + durMs + 250;
            b.WaveOnBtn.Visible = true;
            b.WaveOnBtn.MouseFilter = Control.MouseFilterEnum.Stop;
            b.HoldFooter.Visible = true;
            b.Panel.MouseFilter = Control.MouseFilterEnum.Ignore;
            b.Panel.Visible = true;
            UpdateTimerBar(b, now);
        }
        else
        {
            b.BodyLabel.Text = $"“{safeMessage}”";
            b.BodyLabel.Modulate = Colors.White;
            b.IsTypingIndicator = false;
            b.IsHoldRequest = false;
            b.CreatedMs = now;
            b.ExpiresMs = now + durMs;
            b.WaveOnBtn.Visible = false;
            b.WaveOnBtn.MouseFilter = Control.MouseFilterEnum.Ignore;
            b.HoldFooter.Visible = false;
            b.Panel.MouseFilter = Control.MouseFilterEnum.Ignore;
            b.Panel.Visible = true;
            float startScale = effectiveRoast ? 0.85f : 0.90f;
            b.Panel.Scale = new Vector2(startScale, startScale);
            if (effectiveRoast && b.Panel.GetParent() == _layer)
            {
                _layer.MoveChild(b.Panel, _layer.GetChildCount() - 1);
            }
        }
        b.Panel.ResetSize();
    }

    /// <summary>Clear any active hold/request bubbles (e.g. once the human plays the card or ends turn).</summary>
    public void ClearHoldRequests()
    {
        _expiredScratch.Clear();
        foreach (var kv in _bubbles)
        {
            if (kv.Value.IsHoldRequest) _expiredScratch.Add(kv.Key);
        }
        for (int i = 0; i < _expiredScratch.Count; i++)
        {
            RemoveBubble(_expiredScratch[i]);
        }
        _expiredScratch.Clear();
    }

    public void ClearAll()
    {
        _expiredScratch.Clear();
        foreach (var kv in _bubbles) _expiredScratch.Add(kv.Key);
        for (int i = 0; i < _expiredScratch.Count; i++)
        {
            RemoveBubble(_expiredScratch[i]);
        }
        _expiredScratch.Clear();
    }

#if !WORKSHOP_BUILD
    internal List<string> GetActiveBubbleTextsForQa()
    {
        List<string> texts = new List<string>(_bubbles.Count);
        foreach (var kv in _bubbles)
        {
            ActiveBubble b = kv.Value;
            if (GodotObject.IsInstanceValid(b.Panel) && b.Panel.Visible && GodotObject.IsInstanceValid(b.BodyLabel))
            {
                string t = b.BodyLabel.Text ?? "";
                if (!string.IsNullOrWhiteSpace(t))
                {
                    texts.Add(t);
                }
            }
        }
        return texts;
    }

    internal List<(int Seat, bool IsRoast, Rect2 Rect)> GetActiveBubbleRects()
    {
        List<(int, bool, Rect2)> res = new List<(int, bool, Rect2)>(_bubbles.Count);
        foreach (var kv in _bubbles)
        {
            ActiveBubble b = kv.Value;
            if (GodotObject.IsInstanceValid(b.Panel) && b.Panel.Visible)
            {
                res.Add((b.Seat, b.IsRoast, Sts2Theme.GetScreenRect(b.Panel)));
            }
        }
        return res;
    }

    /// <summary>
    /// Returns exact screen-space rects for every active ally &amp; enemy health bar (live <c>NHealthBar</c>,
    /// <c>_hpBarHitbox</c>, <c>_powerContainer</c>, generous 44px fallback feet/HP band, and co-op left-sidebar
    /// teammate <see cref="NMultiplayerPlayerState"/> HP bars) for strict 0.0 px² UI audit assertions.
    /// </summary>
    internal static List<(string Label, Rect2 Rect)> CollectCombatHealthBarRectsForAudit(Vector2 vpSize)
    {
        List<(string, Rect2)> result = new List<(string, Rect2)>(24);
        NCombatRoom? combat = NCombatRoom.Instance;
        if (combat == null || !GodotObject.IsInstanceValid(combat)) return result;

        HashSet<Creature> seen = new HashSet<Creature>(12);
        CombatState? cs = CombatManager.Instance != null && CombatManager.Instance.IsInProgress
            ? CombatManager.Instance.DebugOnlyGetState()
            : null;

        void AddCreatureHealthBars(Creature c, string prefix, int idx)
        {
            if (c == null || !c.IsAlive || !seen.Add(c)) return;
            try
            {
                NCreature? node = combat.GetCreatureNode(c);
                if (node == null || !GodotObject.IsInstanceValid(node)) return;

                string tag = SanitizeAuditTag(c.Player?.Character?.Id.Entry ?? c.Name ?? $"{prefix}{idx}");
                string baseLabel = $"{prefix}_{idx}_{tag}";

                NCreatureStateDisplay? sd = node._stateDisplay;
                if (sd != null && GodotObject.IsInstanceValid(sd) && sd.IsVisibleInTree())
                {
                    if (TryControlRect(sd._healthBar, out Rect2 hpRect))
                    {
                        result.Add(($"{baseLabel}_HpBar", hpRect));
                    }
                    if (TryControlRect(sd._hpBarHitbox, out Rect2 hpHitRect))
                    {
                        result.Add(($"{baseLabel}_HpBarHitbox", hpHitRect));
                    }
                    if (sd._powerContainer != null && GodotObject.IsInstanceValid(sd._powerContainer)
                        && sd._powerContainer.IsVisibleInTree() && sd._powerContainer.GetChildCount() > 0
                        && TryControlRect(sd._powerContainer, out Rect2 powRect))
                    {
                        result.Add(($"{baseLabel}_Powers", powRect));
                    }
                }

                if (TryControlRect(node.Hitbox, out Rect2 hb))
                {
                    Rect2 feetBand = new Rect2(hb.Position.X - 12f, hb.End.Y - 6f, hb.Size.X + 24f, 48f);
                    result.Add(($"{baseLabel}_FeetHpBand", feetBand));
                }
            }
            catch { /* safe against mid-transition disposed nodes */ }
        }

        if (cs != null)
        {
            for (int i = 0; i < cs.Allies.Count; i++) AddCreatureHealthBars(cs.Allies[i], "Ally", i);
            for (int i = 0; i < cs.Enemies.Count; i++) AddCreatureHealthBars(cs.Enemies[i], "Enemy", i);
        }

        RunState? run = RunManager.Instance?.State;
        if (run != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (run.Players[i]?.Creature is Creature pc)
                {
                    AddCreatureHealthBars(pc, "Player", i);
                }
            }
        }

        // Co-op left-sidebar teammate HP bars (NMultiplayerPlayerStateContainer)
        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp != null && GodotObject.IsInstanceValid(mp) && mp.IsVisibleInTree())
            {
                float maxX = vpSize.X * 0.42f;
                int childCount = mp.GetChildCount();
                for (int i = 0; i < childCount; i++)
                {
                    if (mp.GetChild(i) is not Control child || !GodotObject.IsInstanceValid(child) || !child.IsVisibleInTree())
                    {
                        continue;
                    }
                    if (child is NMultiplayerPlayerState ps && TryControlRect(ps._healthBar, out Rect2 mpHp))
                    {
                        result.Add(($"MpSidebar_{i}_HpBar", mpHp));
                    }
                    if (TryControlRect(child, out Rect2 rowRect) && rowRect.End.X <= maxX && rowRect.Size.Y <= 180f)
                    {
                        result.Add(($"MpSidebar_{i}_Row", rowRect));
                    }
                }
            }
        }
        catch { /* safe fallback */ }

        return result;
    }

    internal static List<(string Label, Rect2 Rect)> CollectCombatEnemyIntentRectsForAudit()
    {
        List<(string, Rect2)> result = new List<(string, Rect2)>(8);
        NCombatRoom? combat = NCombatRoom.Instance;
        CombatState? cs = CombatManager.Instance != null && CombatManager.Instance.IsInProgress
            ? CombatManager.Instance.DebugOnlyGetState()
            : null;
        if (combat == null || !GodotObject.IsInstanceValid(combat) || cs == null) return result;

        for (int i = 0; i < cs.Enemies.Count; i++)
        {
            Creature e = cs.Enemies[i];
            if (e == null || !e.IsAlive) continue;
            try
            {
                NCreature? node = combat.GetCreatureNode(e);
                if (node == null || !GodotObject.IsInstanceValid(node)) continue;
                if (!TryControlRect(node.Hitbox, out Rect2 hb)) continue;

                string tag = SanitizeAuditTag(e.Name ?? $"Enemy{i}");
                Rect2 synthetic = new Rect2(hb.Position.X - 12f, Math.Max(0f, hb.Position.Y - 72f), hb.Size.X + 24f, 70f);
                result.Add(($"Enemy_{i}_{tag}_IntentZone", synthetic));

                if (TryControlRect(node.IntentContainer, out Rect2 rawIntent))
                {
                    Rect2 clamped = ClampHorizontalRect(rawIntent, hb.Position.X - 56f, hb.End.X + 56f);
                    if (clamped.Size.X > 4f && clamped.Size.Y > 4f)
                    {
                        result.Add(($"Enemy_{i}_{tag}_IntentNode", clamped));
                    }
                }
            }
            catch { /* safe fallback */ }
        }
        return result;
    }

    private static string SanitizeAuditTag(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Unknown";
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 24)];
        int n = 0;
        for (int i = 0; i < raw.Length && n < buf.Length; i++)
        {
            char ch = raw[i];
            if (char.IsLetterOrDigit(ch)) buf[n++] = ch;
        }
        return n > 0 ? new string(buf.Slice(0, n)) : "Unknown";
    }
#endif

    public void Tick()
    {
        bool activeContext = AiPartyRun.Current != null
            || (BubbleSyncProtocol.IsClientDisplayMode && RunManager.Instance != null && RunManager.Instance.IsInProgress);
        if (!_cfg.SpeechBubbles || !activeContext)
        {
            if (_bubbles.Count > 0) ClearAll();
            return;
        }
        if (_bubbles.Count == 0) return;

        ulong now = Time.GetTicksMsec();
        _expiredScratch.Clear();
        _layoutScratch.Clear();
        _combatBubblesScratch.Clear();
        _combatOrderScratch.Clear();
        _placedScratch.Clear();

        NCombatRoom? combat = NCombatRoom.Instance;
        bool mapOpen = NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsOpen;
        bool combatValid = !mapOpen && combat != null && GodotObject.IsInstanceValid(combat);
        RunState? liveRun = RunManager.Instance?.State;
        Vector2 vpSize = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        bool compactScreen = vpSize.X <= 1366f;

        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 8f);
        int fallbackSlot = 0;
        int mapSlot = 0;
        int deckHoldSlot = 0;

        foreach (var kv in _bubbles)
        {
            ActiveBubble b = kv.Value;
            if (!GodotObject.IsInstanceValid(b.Panel) || now >= b.ExpiresMs)
            {
                _expiredScratch.Add(kv.Key);
                continue;
            }

            if (b.AnchorCreature == null && liveRun != null && b.Seat >= 0 && b.Seat < liveRun.Players.Count)
            {
                b.AnchorCreature = liveRun.Players[b.Seat].Creature;
            }

            if (b.IsHoldRequest)
            {
                UpdateTimerBar(b, now);
            }

            // Smooth fade-in (150ms) and fade-out (700ms for roasts, 350ms for normal callouts)
            ulong ageMs = now >= b.CreatedMs ? now - b.CreatedMs : 0;
            ulong remMs = b.ExpiresMs == ulong.MaxValue ? ulong.MaxValue : (b.ExpiresMs > now ? b.ExpiresMs - now : 0);
            ulong fadeOutMs = b.IsRoast ? 700UL : 350UL;
            float alpha = 1.0f;
            if (ageMs < 150)
            {
                alpha = Math.Clamp(ageMs / 150f, 0.1f, 1.0f);
            }
            else if (remMs < fadeOutMs)
            {
                alpha = Math.Clamp(remMs / (float)fadeOutMs, 0.0f, 1.0f);
            }
            b.Panel.Modulate = new Color(1f, 1f, 1f, alpha);

            Vector2 sz = b.Panel.Size;
            if (sz.X < 60) sz = b.IsRoast ? new Vector2(336, 94) : new Vector2(268, 76);

            // Spring pop-in: punchy 0.85 -> 1.06 -> 1.0 (220ms) for roasts, subtle 0.90 -> 1.03 -> 1.0 (180ms) for normal bubbles
            float scale = 1.0f;
            if (b.IsRoast)
            {
                if (ageMs < 130)
                {
                    float t = ageMs / 130f;
                    float ease = 1f - (1f - t) * (1f - t);
                    scale = 0.85f + 0.21f * ease;
                }
                else if (ageMs < 220)
                {
                    float t = (ageMs - 130f) / 90f;
                    scale = 1.06f - 0.06f * t;
                }
            }
            else if (ageMs < 180)
            {
                if (ageMs < 110)
                {
                    float t = ageMs / 110f;
                    float ease = 1f - (1f - t) * (1f - t);
                    scale = 0.90f + 0.13f * ease;
                }
                else
                {
                    float t = (ageMs - 110f) / 70f;
                    scale = 1.03f - 0.03f * t;
                }
            }
            b.Panel.PivotOffset = sz * 0.5f;
            b.Panel.Scale = new Vector2(scale, scale);

            if (b.IsHoldRequest && compactScreen)
            {
                // Steam Deck / <=1366w clean Top-Center Hold Banner strictly below TopBar
                Vector2 pos = new Vector2(
                    Math.Clamp((vpSize.X - sz.X) * 0.5f, 16f, Math.Max(16f, vpSize.X - sz.X - 16f)),
                    Math.Clamp(safeTopY + 4f + deckHoldSlot * (sz.Y + 8f), safeTopY, Math.Max(safeTopY, vpSize.Y - sz.Y - 20f)));
                deckHoldSlot++;
                int idx = _layoutScratch.Count;
                if (idx < _rectsScratch.Length)
                {
                    _layoutScratch.Add(b);
                    _rectsScratch[idx] = new Rect2(pos, sz);
                    _pinnedScratch[idx] = true;
                }
                else
                {
                    b.Panel.Position = pos;
                }
            }
            else if (mapOpen && !b.IsHoldRequest)
            {
                // Non-combat map banter sits cleanly at bottom-center so map nodes & drawn routes stay unobstructed
                Vector2 pos = new Vector2(
                    Math.Clamp((vpSize.X - sz.X) * 0.5f, 16f, Math.Max(16f, vpSize.X - sz.X - 16f)),
                    Math.Clamp(vpSize.Y - sz.Y - 28f - mapSlot * (sz.Y + 10f), safeTopY, Math.Max(safeTopY, vpSize.Y - sz.Y - 20f)));
                mapSlot++;
                int idx = _layoutScratch.Count;
                if (idx < _rectsScratch.Length)
                {
                    _layoutScratch.Add(b);
                    _rectsScratch[idx] = new Rect2(pos, sz);
                    _pinnedScratch[idx] = false;
                }
                else
                {
                    b.Panel.Position = pos;
                }
            }
            else if (combatValid)
            {
                int cIdx = _combatBubblesScratch.Count;
                if (cIdx < _combatSizesScratch.Length)
                {
                    _combatBubblesScratch.Add(b);
                    _combatSizesScratch[cIdx] = sz;
                    _combatAnchorYScratch[cIdx] = GetCreatureHeadY(combat!, b.AnchorCreature, vpSize.Y * 0.5f);
                    _combatOrderScratch.Add(cIdx);
                }
                else
                {
                    b.Panel.Position = new Vector2(Math.Clamp((vpSize.X - sz.X) * 0.5f, 16f, vpSize.X - sz.X - 16f), safeTopY + 6f);
                }
            }
            else
            {
                // Non-combat non-map room (e.g. Campfire Mend plea) -> crisp top-center stack
                float baseY = Math.Max(114f, safeTopY + 16f);
                Vector2 pos = new Vector2(
                    Math.Clamp((vpSize.X - sz.X) * 0.5f, 16f, Math.Max(16f, vpSize.X - sz.X - 16f)),
                    Math.Clamp(baseY + fallbackSlot * (sz.Y + 10f), safeTopY, Math.Max(safeTopY, vpSize.Y - sz.Y - 20f)));
                fallbackSlot++;
                int idx = _layoutScratch.Count;
                if (idx < _rectsScratch.Length)
                {
                    _layoutScratch.Add(b);
                    _rectsScratch[idx] = new Rect2(pos, sz);
                    _pinnedScratch[idx] = false;
                }
                else
                {
                    b.Panel.Position = pos;
                }
            }
        }

        // Non-combat / pinned banner vertical overlap resolution
        int nonCombatCount = _layoutScratch.Count;
        if (nonCombatCount > 1)
        {
            ResolveVerticalOverlaps(nonCombatCount, vpSize, safeTopY);
        }
        for (int i = 0; i < nonCombatCount; i++)
        {
            _layoutScratch[i].Panel.Position = _rectsScratch[i].Position;
            _placedScratch.Add(_rectsScratch[i]);
        }

        // Combat keepout-aware placement solver: 0.0 px² overlap with ALL ally/enemy HP bars,
        // left co-op teammate HP bars, TopBar/Potions, SquadCrest, Enemy Intents, Card Hand, and other bubbles!
        if (_combatBubblesScratch.Count > 0 && combatValid)
        {
            CollectCreatureKeepoutRects(combat!, vpSize, safeTopY, out CombatFormationBounds formation);

            // Deterministic priority order: Hold Requests first, then Roasts, then back-row allies (smaller head Y), then Seat
            SortCombatOrder();

            for (int k = 0; k < _combatOrderScratch.Count; k++)
            {
                int idx = _combatOrderScratch[k];
                ActiveBubble b = _combatBubblesScratch[idx];
                Vector2 sz = _combatSizesScratch[idx];
                Rect2 placed = SolveCombatBubblePlacement(b, sz, vpSize, combat!, in formation);
                b.Panel.Position = placed.Position;
                _placedScratch.Add(placed);
            }
        }

        for (int i = 0; i < _expiredScratch.Count; i++)
        {
            RemoveBubble(_expiredScratch[i]);
        }
        _expiredScratch.Clear();
    }

    private void SortCombatOrder()
    {
        // Insertion sort on <= 8 elements (zero allocations)
        for (int i = 1; i < _combatOrderScratch.Count; i++)
        {
            int cur = _combatOrderScratch[i];
            int j = i - 1;
            while (j >= 0 && CompareCombatPriority(cur, _combatOrderScratch[j]) < 0)
            {
                _combatOrderScratch[j + 1] = _combatOrderScratch[j];
                j--;
            }
            _combatOrderScratch[j + 1] = cur;
        }
    }

    private int CompareCombatPriority(int aIdx, int bIdx)
    {
        ActiveBubble a = _combatBubblesScratch[aIdx];
        ActiveBubble b = _combatBubblesScratch[bIdx];
        if (a.IsHoldRequest != b.IsHoldRequest) return a.IsHoldRequest ? -1 : 1;
        if (a.IsRoast != b.IsRoast) return a.IsRoast ? -1 : 1;
        float ay = _combatAnchorYScratch[aIdx];
        float by = _combatAnchorYScratch[bIdx];
        if (MathF.Abs(ay - by) > 4f) return ay < by ? -1 : 1;
        return a.Seat.CompareTo(b.Seat);
    }

    /// <summary>
    /// Safely gathers every combat keepout rect in root viewport coordinates while combat bubbles are active
    /// (all ally &amp; enemy health bars, generous feet/HP-bar fallback bands, enemy intent zones, co-op
    /// left-sidebar teammate HP rows, TopBar/Potions, Relics, SquadCrest, and active Comms surfaces).
    /// Zero heap allocations per tick; every Godot reference is guarded by <see cref="GodotObject.IsInstanceValid"/>.
    /// </summary>
    private void CollectCreatureKeepoutRects(NCombatRoom combat, Vector2 vpSize, float safeTopY, out CombatFormationBounds formation)
    {
        _hardKeepoutsScratch.Clear();
        _softKeepoutsScratch.Clear();
        _seenCreaturesScratch.Clear();

        formation = new CombatFormationBounds
        {
            HasAllies = false,
            AlliesTopY = vpSize.Y,
            AlliesLeftX = vpSize.X,
            AlliesRightX = 0f,
            HasEnemies = false,
            EnemiesLeftX = vpSize.X,
            MpSidebarRightX = 0f,
            SafeTopY = safeTopY,
            HandSafeTopY = Sts2Theme.GetCombatHandSafeTopY(vpSize),
        };

        // 1. TopBar & PotionContainer
        Sts2Theme.TryGetTopBarMetrics(vpSize, out float tbBottom, out Rect2? potionRect);
        _hardKeepoutsScratch.Add(new Rect2(0f, 0f, vpSize.X, tbBottom + 6f));
        if (potionRect.HasValue)
        {
            _hardKeepoutsScratch.Add(potionRect.Value.Grow(6f));
        }

        // 2. SquadCrest & active Comms surfaces (Chat Strip, Emoji Wheel, Focus Reticle)
        if (AiLobbyOverlay.Instance?.GetSquadCrestRect() is Rect2 crestRect)
        {
            _hardKeepoutsScratch.Add(crestRect.Grow(8f));
        }
        if (AiCommsOverlay.Instance is AiCommsOverlay comms)
        {
            if (comms.GetChatRect() is Rect2 chatR) _hardKeepoutsScratch.Add(chatR.Grow(8f));
            if (comms.GetCommsDockRect() is Rect2 dockR) _hardKeepoutsScratch.Add(dockR.Grow(8f));
            if (comms.GetSentEchoRect() is Rect2 echoR) _hardKeepoutsScratch.Add(echoR.Grow(6f));
            if (comms.GetWheelRect() is Rect2 wheelR) _hardKeepoutsScratch.Add(wheelR.Grow(8f));
            if (comms.GetFocusReticleRect() is Rect2 retR) _hardKeepoutsScratch.Add(retR.Grow(4f));
        }

        // 3. Co-op left-sidebar teammate portraits & HP bars (NMultiplayerPlayerStateContainer)
        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp != null && GodotObject.IsInstanceValid(mp) && mp.IsVisibleInTree())
            {
                float maxX = vpSize.X * 0.42f;
                bool addedAnyChild = false;
                int childCount = mp.GetChildCount();
                for (int i = 0; i < childCount; i++)
                {
                    if (mp.GetChild(i) is not Control child || !GodotObject.IsInstanceValid(child) || !child.IsVisibleInTree())
                    {
                        continue;
                    }
                    if (child is NMultiplayerPlayerState ps && TryControlRect(ps._healthBar, out Rect2 mpHp))
                    {
                        _hardKeepoutsScratch.Add(mpHp.Grow(8f));
                    }
                    if (TryControlRect(child, out Rect2 cr) && cr.End.X <= maxX && cr.Size.Y <= 180f)
                    {
                        _hardKeepoutsScratch.Add(cr.Grow(8f));
                        if (cr.End.X > formation.MpSidebarRightX) formation.MpSidebarRightX = cr.End.X;
                        addedAnyChild = true;
                    }
                }
                if (!addedAnyChild && TryControlRect(mp, out Rect2 mr) && mr.End.X <= maxX)
                {
                    Rect2 clamped = new Rect2(mr.Position, new Vector2(mr.Size.X, Math.Min(mr.Size.Y, 440f)));
                    _hardKeepoutsScratch.Add(clamped.Grow(8f));
                    if (clamped.End.X > formation.MpSidebarRightX) formation.MpSidebarRightX = clamped.End.X;
                }
            }
        }
        catch { /* safe fallback */ }

        // 4. Relic bar directly under TopBar on the top-left
        try
        {
            Control? relics = NRun.Instance?.GlobalUi?.RelicInventory;
            if (relics != null && GodotObject.IsInstanceValid(relics) && relics.IsVisibleInTree())
            {
                float maxRelicY = vpSize.Y * 0.24f;
                CollectCompactRelicKeepouts(relics, maxRelicY, depth: 0);
            }
        }
        catch { /* safe fallback */ }

        // 5. All living Allies & Enemies: exact health bars + generous feet/HP fallback bands + intents + body hitboxes
        CombatState? cs = CombatManager.Instance != null && CombatManager.Instance.IsInProgress
            ? CombatManager.Instance.DebugOnlyGetState()
            : null;
        if (cs != null)
        {
            for (int i = 0; i < cs.Allies.Count; i++)
            {
                AddCreatureKeepout(combat, cs.Allies[i], isAlly: true, ref formation);
            }
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                AddCreatureKeepout(combat, cs.Enemies[i], isAlly: false, ref formation);
            }
        }

        RunState? liveRun = RunManager.Instance?.State;
        if (liveRun != null)
        {
            for (int i = 0; i < liveRun.Players.Count; i++)
            {
                if (liveRun.Players[i]?.Creature is Creature pc)
                {
                    AddCreatureKeepout(combat, pc, isAlly: true, ref formation);
                }
            }
        }
    }

    private void CollectCompactRelicKeepouts(Node node, float maxRelicY, int depth)
    {
        if (depth > 2 || !GodotObject.IsInstanceValid(node)) return;
        int count = Math.Min(node.GetChildCount(), 32);
        for (int i = 0; i < count; i++)
        {
            Node ch = node.GetChild(i);
            if (!GodotObject.IsInstanceValid(ch)) continue;
            if (ch is Control ctrl && ctrl.IsVisibleInTree() && TryControlRect(ctrl, out Rect2 r))
            {
                if (r.Size.X >= 16f && r.Size.Y >= 16f && r.Size.X <= 110f && r.Size.Y <= 110f && r.End.Y <= maxRelicY)
                {
                    _hardKeepoutsScratch.Add(r.Grow(6f));
                    continue;
                }
            }
            CollectCompactRelicKeepouts(ch, maxRelicY, depth + 1);
        }
    }

    private void AddCreatureKeepout(NCombatRoom combat, Creature? creature, bool isAlly, ref CombatFormationBounds formation)
    {
        if (creature == null || !creature.IsAlive || !_seenCreaturesScratch.Add(creature)) return;
        try
        {
            NCreature? node = combat.GetCreatureNode(creature);
            if (node == null || !GodotObject.IsInstanceValid(node)) return;

            NCreatureStateDisplay? sd = node._stateDisplay;
            if (sd != null && GodotObject.IsInstanceValid(sd) && sd.IsVisibleInTree())
            {
                if (TryControlRect(sd._healthBar, out Rect2 hpRect))
                {
                    _hardKeepoutsScratch.Add(hpRect.Grow(8f));
                }
                if (TryControlRect(sd._hpBarHitbox, out Rect2 hpHitRect))
                {
                    _hardKeepoutsScratch.Add(hpHitRect.Grow(8f));
                }
                if (sd._powerContainer != null && GodotObject.IsInstanceValid(sd._powerContainer)
                    && sd._powerContainer.IsVisibleInTree() && sd._powerContainer.GetChildCount() > 0
                    && TryControlRect(sd._powerContainer, out Rect2 powRect))
                {
                    _hardKeepoutsScratch.Add(powRect.Grow(6f));
                }
                if (TryControlRect(sd._nameplateContainer, out Rect2 nameRect))
                {
                    _hardKeepoutsScratch.Add(nameRect.Grow(4f));
                }
            }

            if (TryControlRect(node.Hitbox, out Rect2 hb))
            {
                if (isAlly)
                {
                    formation.HasAllies = true;
                    if (hb.Position.Y < formation.AlliesTopY) formation.AlliesTopY = hb.Position.Y;
                    if (hb.Position.X < formation.AlliesLeftX) formation.AlliesLeftX = hb.Position.X;
                    if (hb.End.X > formation.AlliesRightX) formation.AlliesRightX = hb.End.X;
                }
                else
                {
                    formation.HasEnemies = true;
                    if (hb.Position.X < formation.EnemiesLeftX) formation.EnemiesLeftX = hb.Position.X;
                }

                // Generous fallback feet/HP-bar & powers band below every ally & enemy
                Rect2 feetHpBand = new Rect2(hb.Position.X - 18f, hb.End.Y - 10f, hb.Size.X + 36f, 58f);
                _hardKeepoutsScratch.Add(feetHpBand.Grow(4f));

                // Soft keepout for creature body/head sprite (strongly avoided when High Sky Band / flanks are clear)
                _softKeepoutsScratch.Add(hb.Grow(8f));

                // Enemy intent zone above every enemy's head
                if (!isAlly)
                {
                    Rect2 intentBand = new Rect2(hb.Position.X - 18f, Math.Max(0f, hb.Position.Y - 76f), hb.Size.X + 36f, 76f);
                    _hardKeepoutsScratch.Add(intentBand.Grow(4f));

                    if (TryControlRect(node.IntentContainer, out Rect2 rawIntent))
                    {
                        Rect2 clamped = ClampHorizontalRect(rawIntent, hb.Position.X - 64f, hb.End.X + 64f);
                        if (clamped.Size.X > 4f && clamped.Size.Y > 4f)
                        {
                            _hardKeepoutsScratch.Add(clamped.Grow(4f));
                        }
                    }
                }
            }
        }
        catch { /* safe against mid-animation disposed creature nodes */ }
    }

    private Rect2 SolveCombatBubblePlacement(
        ActiveBubble b,
        Vector2 sz,
        Vector2 vpSize,
        NCombatRoom combat,
        in CombatFormationBounds formation)
    {
        float minX = 16f;
        float maxX = Math.Max(16f, vpSize.X - sz.X - 16f);
        float minY = formation.SafeTopY;
        float maxY = Math.Max(minY, Math.Min(vpSize.Y - sz.Y - 20f, formation.HandSafeTopY - sz.Y - 8f));

        float anchorCx;
        float anchorHeadY;
        Control? hitbox = null;
        try
        {
            hitbox = b.AnchorCreature != null ? combat.GetCreatureNode(b.AnchorCreature)?.Hitbox : null;
        }
        catch { hitbox = null; }

        if (TryControlRect(hitbox, out Rect2 speakerRect))
        {
            anchorCx = speakerRect.Position.X + speakerRect.Size.X * 0.5f;
            anchorHeadY = speakerRect.Position.Y;
        }
        else
        {
            anchorCx = formation.HasAllies ? (formation.AlliesLeftX + formation.AlliesRightX) * 0.5f : vpSize.X * 0.35f;
            anchorHeadY = formation.HasAllies ? formation.AlliesTopY : vpSize.Y * 0.42f;
        }

        float idealX = Math.Clamp(anchorCx - sz.X * 0.5f, minX, maxX);
        float idealY = Math.Clamp(anchorHeadY - sz.Y - 22f, minY, maxY);
        float skyMinX = Math.Clamp(Math.Max(16f, formation.MpSidebarRightX + 14f), minX, maxX);
        float alliesSkyHugY = formation.HasAllies
            ? Math.Clamp(formation.AlliesTopY - sz.Y - 24f, minY, maxY)
            : minY;

        _candidatesScratch.Clear();
        void AddCand(float x, float y)
        {
            _candidatesScratch.Add(new Vector2(Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY)));
        }

        // Tier 1: Directly above speaker's head (cleanest when back-row & totally unobstructed)
        AddCand(idealX, idealY);
        AddCand(idealX, idealY - 18f);
        if (idealX < skyMinX)
        {
            AddCand(skyMinX, idealY);
            AddCand(skyMinX, idealY - 18f);
        }
        AddCand(idealX + 56f, idealY);
        AddCand(idealX - 56f, idealY);
        AddCand(idealX + 120f, idealY);
        AddCand(idealX - 120f, idealY);

        // Tier 2: High Sky Band right above the topmost ally (huge open negative space in STS2 combat!)
        float skyRow0 = Math.Clamp(minY + 4f, minY, maxY);
        float skyRow1 = Math.Clamp(skyRow0 + sz.Y + 14f, minY, maxY);
        float skyRow2 = Math.Clamp(skyRow1 + sz.Y + 14f, minY, maxY);
        float skyRowMid = (skyRow0 + alliesSkyHugY) * 0.5f;

        Span<float> skyRows = stackalloc float[5];
        skyRows[0] = alliesSkyHugY;
        skyRows[1] = skyRow0;
        skyRows[2] = skyRowMid;
        skyRows[3] = skyRow1;
        skyRows[4] = skyRow2;

        float alignedSkyX = Math.Clamp(idealX, skyMinX, maxX);
        for (int rIdx = 0; rIdx < skyRows.Length; rIdx++)
        {
            float ry = skyRows[rIdx];
            AddCand(alignedSkyX, ry);

            // Snug slots immediately adjacent to already-placed bubbles
            for (int p = 0; p < _placedScratch.Count; p++)
            {
                Rect2 pr = _placedScratch[p];
                AddCand(pr.End.X + 14f, ry);
                AddCand(pr.Position.X - sz.X - 14f, ry);
                AddCand(pr.End.X + 14f, pr.Position.Y);
                AddCand(pr.Position.X - sz.X - 14f, pr.Position.Y);
                AddCand(pr.Position.X, pr.End.Y + 14f);
                AddCand(pr.Position.X, pr.Position.Y - sz.Y - 14f);
            }

            // Horizontal sweep across the open High Sky Band
            for (float sx = skyMinX; sx <= maxX; sx += 96f)
            {
                AddCand(sx, ry);
            }
            AddCand(maxX, ry);
        }

        // Tier 3: Open Center Arena Flank between allies and enemies
        if (formation.HasAllies)
        {
            float flankStart = Math.Clamp(formation.AlliesRightX + 18f, skyMinX, maxX);
            float flankEnd = formation.HasEnemies
                ? Math.Clamp(formation.EnemiesLeftX - sz.X - 18f, flankStart, maxX)
                : maxX;
            float midY = Math.Clamp(anchorHeadY - sz.Y * 0.5f, minY, maxY);
            for (float fx = flankStart; fx <= flankEnd; fx += 96f)
            {
                AddCand(fx, skyRow0);
                AddCand(fx, skyRow1);
                AddCand(fx, alliesSkyHugY);
                AddCand(fx, midY);
            }
            AddCand(flankEnd, alliesSkyHugY);
            AddCand(flankEnd, midY);
        }

        // Evaluate candidates with strict lexicographic priority:
        //   1. hardOverlap == 0 (NEVER cover health bars, teammate sidebar HP, TopBar, Potions, Crest, Intents, Card Hand, or other bubbles)
        //   2. softOverlap == 0 (avoid creature bodies/heads whenever clear sky/flank exists)
        //   3. Minimum visual distance from speaker's ideal anchor
        bool hasAllies = formation.HasAllies;
        float alliesTopY = formation.AlliesTopY;
        Rect2 bestRect = new Rect2(alignedSkyX, skyRow0, sz.X, sz.Y);
        float bestHard = float.MaxValue;
        float bestSoft = float.MaxValue;
        float bestCost = float.MaxValue;

        void EvaluateAllCandidates()
        {
            for (int i = 0; i < _candidatesScratch.Count; i++)
            {
                Vector2 pt = _candidatesScratch[i];
                Rect2 cand = new Rect2(pt, sz);
                float hardOv = ComputeHardOverlap(cand);
                if (hardOv > bestHard + 0.01f) continue;

                float softOv = ComputeSoftOverlap(cand);
                if (MathF.Abs(hardOv - bestHard) <= 0.01f && softOv > bestSoft + 0.01f) continue;

                float dx = pt.X - idealX;
                float dy = pt.Y - idealY;
                float cost = MathF.Sqrt(dx * dx + dy * dy * 1.15f);
                // Prefer keeping ally bubbles on the ally/center half of the arena rather than drifting over enemies
                if (pt.X + sz.X * 0.5f > vpSize.X * 0.65f) cost += 72f;
                // Gentle preference for clean High Sky Band above all allies
                if (hasAllies && cand.End.Y <= alliesTopY - 14f) cost -= 16f;

                bool better = hardOv < bestHard - 0.01f
                    || (MathF.Abs(hardOv - bestHard) <= 0.01f && softOv < bestSoft - 0.01f)
                    || (MathF.Abs(hardOv - bestHard) <= 0.01f && MathF.Abs(softOv - bestSoft) <= 0.01f && cost < bestCost);
                if (better)
                {
                    bestHard = hardOv;
                    bestSoft = softOv;
                    bestCost = cost;
                    bestRect = cand;
                }
            }
        }

        EvaluateAllCandidates();

        // Tier 4: Emergency full-viewport fine grid ONLY if every Tier 1-3 slot still touched a hard keepout
        if (bestHard > 0.01f)
        {
            _candidatesScratch.Clear();
            float stepX = Math.Max(48f, (maxX - minX) / 14f);
            float stepY = Math.Max(36f, (maxY - minY) / 10f);
            for (float gy = minY; gy <= maxY; gy += stepY)
            {
                for (float gx = minX; gx <= maxX; gx += stepX)
                {
                    AddCand(gx, gy);
                }
                AddCand(maxX, gy);
            }
            EvaluateAllCandidates();
        }

        return bestRect;
    }

    private float ComputeHardOverlap(Rect2 cand)
    {
        float total = 0f;
        for (int i = 0; i < _hardKeepoutsScratch.Count; i++)
        {
            total += OverlapArea(cand, _hardKeepoutsScratch[i]);
        }
        for (int i = 0; i < _placedScratch.Count; i++)
        {
            total += OverlapArea(cand, _placedScratch[i].Grow(10f));
        }
        return total;
    }

    private float ComputeSoftOverlap(Rect2 cand)
    {
        float total = 0f;
        for (int i = 0; i < _softKeepoutsScratch.Count; i++)
        {
            total += OverlapArea(cand, _softKeepoutsScratch[i]);
        }
        return total;
    }

    private static float GetCreatureHeadY(NCombatRoom combat, Creature? creature, float fallbackY)
    {
        if (creature == null) return fallbackY;
        try
        {
            Control? hb = combat.GetCreatureNode(creature)?.Hitbox;
            if (TryControlRect(hb, out Rect2 r)) return r.Position.Y;
        }
        catch { }
        return fallbackY;
    }

    private static bool TryControlRect(Control? c, out Rect2 rect)
    {
        if (c == null || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree())
        {
            rect = default;
            return false;
        }
        rect = Sts2Theme.GetScreenRect(c);
        return rect.Size.X > 4f && rect.Size.Y > 2f;
    }

    private static Rect2 ClampHorizontalRect(Rect2 r, float minX, float maxX)
    {
        float x0 = Math.Max(r.Position.X, minX);
        float x1 = Math.Min(r.End.X, maxX);
        if (x1 <= x0) return default;
        return new Rect2(x0, r.Position.Y, x1 - x0, r.Size.Y);
    }

    private static float OverlapArea(Rect2 a, Rect2 b)
    {
        float x0 = Math.Max(a.Position.X, b.Position.X);
        float y0 = Math.Max(a.Position.Y, b.Position.Y);
        float x1 = Math.Min(a.End.X, b.End.X);
        float y1 = Math.Min(a.End.Y, b.End.Y);
        if (x1 <= x0 || y1 <= y0) return 0f;
        return (x1 - x0) * (y1 - y0);
    }

    private void ResolveVerticalOverlaps(int count, Vector2 vpSize, float minY)
    {
        const float padX = 6f;
        const float padY = 8f;

        for (int pass = 0; pass < 4; pass++)
        {
            bool anyMoved = false;
            for (int i = 0; i < count; i++)
            {
                for (int j = i + 1; j < count; j++)
                {
                    Rect2 a = _rectsScratch[i];
                    Rect2 b = _rectsScratch[j];

                    bool overlapX = a.Position.X < b.Position.X + b.Size.X + padX
                        && b.Position.X < a.Position.X + a.Size.X + padX;
                    if (!overlapX) continue;

                    float aTop = a.Position.Y;
                    float aBot = a.Position.Y + a.Size.Y;
                    float bTop = b.Position.Y;
                    float bBot = b.Position.Y + b.Size.Y;

                    if (aTop >= bBot + padY || bTop >= aBot + padY) continue;

                    // Decide which bubble sits above: prefer smaller center-Y (or pinned banner stays on top)
                    bool aAbove = _pinnedScratch[i]
                        ? true
                        : (_pinnedScratch[j]
                            ? false
                            : ((aTop + aBot) <= (bTop + bBot)));

                    int topIdx = aAbove ? i : j;
                    int botIdx = aAbove ? j : i;
                    Rect2 topR = _rectsScratch[topIdx];
                    Rect2 botR = _rectsScratch[botIdx];

                    float overlap = (topR.Position.Y + topR.Size.Y + padY) - botR.Position.Y;
                    if (overlap <= 0.5f) continue;

                    float topMaxY = Math.Max(minY, vpSize.Y - topR.Size.Y - 20f);
                    float botMaxY = Math.Max(minY, vpSize.Y - botR.Size.Y - 20f);

                    if (_pinnedScratch[topIdx])
                    {
                        botR.Position = new Vector2(botR.Position.X, Math.Clamp(botR.Position.Y + overlap, minY, botMaxY));
                    }
                    else if (_pinnedScratch[botIdx])
                    {
                        topR.Position = new Vector2(topR.Position.X, Math.Clamp(topR.Position.Y - overlap, minY, topMaxY));
                    }
                    else
                    {
                        float half = overlap * 0.5f;
                        float newTopY = topR.Position.Y - half;
                        float newBotY = botR.Position.Y + half;

                        if (newTopY < minY)
                        {
                            float deficit = minY - newTopY;
                            newTopY = minY;
                            newBotY += deficit;
                        }
                        if (newBotY > botMaxY)
                        {
                            float excess = newBotY - botMaxY;
                            newBotY = botMaxY;
                            newTopY = Math.Max(minY, newTopY - excess);
                        }
                        topR.Position = new Vector2(topR.Position.X, newTopY);
                        botR.Position = new Vector2(botR.Position.X, newBotY);
                    }

                    _rectsScratch[topIdx] = topR;
                    _rectsScratch[botIdx] = botR;
                    anyMoved = true;
                }
            }
            if (!anyMoved) break;
        }
    }

    private static string ResolveBubbleDisplayName(Player? speaker, int seat, string character)
    {
        Player? p = speaker;
        if (p == null)
        {
            RunState? run = RunManager.Instance?.State;
            if (run != null && seat >= 0 && seat < run.Players.Count)
            {
                p = run.Players[seat];
            }
        }

        string charTitle = Config.FormatCharTitle(character);
        if (AiPartyRun.Current is AiPartyRun activeParty
            && activeParty.IsLocalSeatAfkAutopilot
            && seat == activeParty.LocalSeat)
        {
            return $"🤖 AFK Autopilot ({charTitle})";
        }
        if (p != null)
        {
            if (HybridHostBridge.TryGetBotDisplayName(p.NetId, out string botName))
            {
                return $"{botName} ({charTitle})";
            }
            if (HybridHostBridge.IsBotPeer(p.NetId))
            {
                return $"{HybridHostBridge.GetBotDisplayName(p.NetId)} ({charTitle})";
            }
        }
        return $"{charTitle} (S{seat})";
    }

    private ActiveBubble GetOrCreateBubble(int seat, string character, Player? speaker)
    {
        string ch = string.IsNullOrWhiteSpace(character) ? $"SEAT {seat}" : character;
        string displayLabel = ResolveBubbleDisplayName(speaker, seat, ch);
        Creature? anchorCreature = speaker?.Creature;
        if (_bubbles.TryGetValue(seat, out ActiveBubble? existing) && GodotObject.IsInstanceValid(existing.Panel))
        {
            bool changed = false;
            if (!string.Equals(existing.Character, ch, StringComparison.OrdinalIgnoreCase))
            {
                existing.Character = ch;
                existing.Portrait.Texture = Sts2Theme.GetCharacterIcon(ch);
                existing.Portrait.Visible = existing.Portrait.Texture != null;
                changed = true;
            }
            if (existing.DisplayLabel != displayLabel)
            {
                existing.DisplayLabel = displayLabel;
                changed = true;
            }
            if (changed)
            {
                ApplyVisualStyle(existing, existing.IsRoast, existing.IsHoldRequest);
            }
            if (anchorCreature != null) existing.AnchorCreature = anchorCreature;
            return existing;
        }

        // CRITICAL: Panel.MouseFilter = Ignore so passive callouts & roasts NEVER block clicking enemies underneath!
        PanelContainer panel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(252, 0),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        StyleBox style = Sts2Theme.MakeDialogueBubbleBox(Sts2Theme.DialogueBubbleNormal, padH: 13, padV: 9);
        panel.AddThemeStyleboxOverride("panel", style);

        VBoxContainer vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        vbox.AddThemeConstantOverride("separation", 5);
        panel.AddChild(vbox);

        HBoxContainer head = new HBoxContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Alignment = BoxContainer.AlignmentMode.Begin,
        };
        head.AddThemeConstantOverride("separation", 7);
        vbox.AddChild(head);

        TextureRect portrait = Sts2Theme.MakePortrait(ch, 26);
        portrait.Visible = portrait.Texture != null;
        head.AddChild(portrait);

        Label header = new Label
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        head.AddChild(header);

        // Touch-friendly 44x36+ "▶ Go" button (FocusMode = None, MouseFilter = Stop ONLY while active Hold request)
        Button waveBtn = new Button
        {
            Text = "▶ Go",
            CustomMinimumSize = new Vector2(60, 36),
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Sts2Theme.StyleButton(waveBtn, fontSize: 13, accentBorder: Sts2Theme.BrassGold, primary: true, allowFocus: false, padH: 10, padV: 6, radius: 7);
        waveBtn.Pressed += () =>
        {
            ClearHoldRequests();
            if (BubbleSyncProtocol.IsClientDisplayMode)
            {
                BubbleSyncProtocol.SendSkipYieldToHost();
            }
            else
            {
                _onWaveOn();
            }
        };
        head.AddChild(waveBtn);

        Label body = new Label
        {
            CustomMinimumSize = new Vector2(236, 0),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        vbox.AddChild(body);

        // Smooth ColorRect progress bar + compact countdown label (shown ONLY for Hold requests)
        HBoxContainer holdFooter = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        holdFooter.AddThemeConstantOverride("separation", 8);
        vbox.AddChild(holdFooter);

        Control trackWrap = new Control
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            CustomMinimumSize = new Vector2(110, 7),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ColorRect trackBg = new ColorRect
        {
            Color = new Color(0.078f, 0.137f, 0.165f, 0.92f),
            AnchorLeft = 0f,
            AnchorTop = 0f,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        trackWrap.AddChild(trackBg);

        ColorRect fillBar = new ColorRect
        {
            Color = Sts2Theme.GoldText,
            AnchorLeft = 0f,
            AnchorTop = 0f,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        trackWrap.AddChild(fillBar);
        holdFooter.AddChild(trackWrap);

        Label timer = new Label
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(36, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Sts2Theme.StyleLabel(timer, fontSize: 11, color: Sts2Theme.GoldText, bold: true, outlineSize: 1);
        holdFooter.AddChild(timer);

        // Subtle compact dialogue tail tucked strictly inside the bubble's bottom padding (zero rect inflation / zero HP-bar overlap)
        TextureRect? tailRect = null;
        Texture2D? tailTex = Sts2Theme.GetDialogueTailTexture();
        if (tailTex != null)
        {
            Control tailAnchor = new Control
            {
                CustomMinimumSize = Vector2.Zero,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            tailRect = new TextureRect
            {
                Texture = tailTex,
                Position = new Vector2(10f, -2f),
                Size = new Vector2(14f, 9f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                Modulate = Sts2Theme.DialogueBubbleNormal,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            tailAnchor.AddChild(tailRect);
            vbox.AddChild(tailAnchor);
        }

        _layer.AddChild(panel);
        ActiveBubble b = new ActiveBubble
        {
            Seat = seat,
            Character = ch,
            DisplayLabel = displayLabel,
            AnchorCreature = anchorCreature,
            Panel = panel,
            Style = style,
            Tail = tailRect,
            Portrait = portrait,
            HeaderLabel = header,
            BodyLabel = body,
            HoldFooter = holdFooter,
            ProgressTrack = trackWrap,
            ProgressFill = fillBar,
            TimerLabel = timer,
            WaveOnBtn = waveBtn,
            CreatedMs = Time.GetTicksMsec(),
        };
        ApplyVisualStyle(b, isRoast: false, isHold: false);
        _bubbles[seat] = b;
        return b;
    }

    private void ApplyVisualStyle(ActiveBubble b, bool isRoast, bool isHold = false)
    {
        b.IsRoast = isRoast;
        string label = string.IsNullOrWhiteSpace(b.DisplayLabel) ? $"{b.Character} (S{b.Seat})" : b.DisplayLabel;
        Vector2 vp = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
        float uiScale = Sts2Theme.GetEffectiveUiScale(vp, _cfg);

        Texture2D? tex = Sts2Theme.GetCharacterIcon(b.Character);
        try
        {
            if (!ReferenceEquals(b.Portrait.Texture, tex))
            {
                b.Portrait.Texture = tex;
            }
        }
        catch (ObjectDisposedException)
        {
            b.Portrait.Texture = null;
            tex = null;
        }
        b.Portrait.Visible = tex != null;

        if (isRoast)
        {
            Color tint = Sts2Theme.DialogueBubbleRoast;
            b.Style = Sts2Theme.MakeDialogueBubbleBox(tint, padH: Sts2Theme.ScaledInt(15, uiScale, 11), padV: Sts2Theme.ScaledInt(11, uiScale, 8));
            b.Panel.AddThemeStyleboxOverride("panel", b.Style);
            if (b.Tail != null && GodotObject.IsInstanceValid(b.Tail))
            {
                b.Tail.Modulate = tint;
            }

            float minW = MathF.Min(Sts2Theme.ScaledPx(vp.X <= 1366f ? 296f : 328f, uiScale), vp.X * 0.42f);
            b.Panel.CustomMinimumSize = new Vector2(minW, 0);
            b.HeaderLabel.Text = $"🔥 {label} · ROAST";
            Sts2Theme.StyleLabel(b.HeaderLabel, Sts2Theme.ScaledFont(13, uiScale), Sts2Theme.RoastHeader, bold: true, outlineSize: 2);
            b.BodyLabel.CustomMinimumSize = new Vector2(minW - 22f, 0);
            Sts2Theme.StyleLabel(b.BodyLabel, Sts2Theme.ScaledFont(16, uiScale), Sts2Theme.RoastBody, bold: false, outlineSize: 1);
        }
        else
        {
            // Distinct per-seat speaker color (same hue family as the seat's map pen): tells 3× Necrobinder apart.
            Color charCol = SeatColors.RunSeatUi(b.Seat, b.Character);
            Color tint = isHold ? Sts2Theme.DialogueBubbleHold : Sts2Theme.DialogueBubbleNormal;
            b.Style = Sts2Theme.MakeDialogueBubbleBox(tint, padH: Sts2Theme.ScaledInt(13, uiScale, 10), padV: Sts2Theme.ScaledInt(9, uiScale, 7));
            b.Panel.AddThemeStyleboxOverride("panel", b.Style);
            if (b.Tail != null && GodotObject.IsInstanceValid(b.Tail))
            {
                b.Tail.Modulate = tint;
            }

            float minW = MathF.Min(Sts2Theme.ScaledPx(vp.X <= 1366f ? 244f : 264f, uiScale), vp.X * 0.36f);
            b.Panel.CustomMinimumSize = new Vector2(minW, 0);
            b.HeaderLabel.Text = label;
            Sts2Theme.StyleLabel(b.HeaderLabel, Sts2Theme.ScaledFont(13, uiScale), isHold ? Sts2Theme.GoldText : charCol, bold: true, outlineSize: 1);
            b.BodyLabel.CustomMinimumSize = new Vector2(minW - 18f, 0);
            Sts2Theme.StyleLabel(b.BodyLabel, Sts2Theme.ScaledFont(14, uiScale), Sts2Theme.ParchmentText, bold: false, outlineSize: 1);
        }
    }

    private void RemoveBubble(int seat)
    {
        if (_bubbles.TryGetValue(seat, out ActiveBubble? b))
        {
            if (GodotObject.IsInstanceValid(b.Panel)) b.Panel.QueueFree();
            _bubbles.Remove(seat);
        }
    }

    private static void UpdateTimerBar(ActiveBubble b, ulong now)
    {
        if (b.HoldTotalMs <= 0.0)
        {
            if (b.ProgressTrack.Visible) b.ProgressTrack.Visible = false;
            if (b.LastShownTenths != int.MinValue)
            {
                b.LastShownTenths = int.MinValue;
                b.TimerLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                b.TimerLabel.HorizontalAlignment = HorizontalAlignment.Left;
                b.TimerLabel.Text = "Waiting (click ▶ Go)";
            }
            return;
        }

        if (!b.ProgressTrack.Visible)
        {
            b.ProgressTrack.Visible = true;
            b.TimerLabel.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
            b.TimerLabel.HorizontalAlignment = HorizontalAlignment.Right;
        }

        double elapsed = now >= b.HoldStartMs ? now - b.HoldStartMs : 0.0;
        double rem = Math.Max(0.0, b.HoldTotalMs - elapsed);
        float frac = b.HoldTotalMs > 1 ? (float)Math.Clamp(rem / b.HoldTotalMs, 0.0, 1.0) : 0.0f;
        b.ProgressFill.AnchorRight = frac;
        b.ProgressFill.Color = frac < 0.25f ? Sts2Theme.RoastBorder : Sts2Theme.BrassGold;

        int tenths = (int)Math.Ceiling(rem / 100.0);
        if (tenths != b.LastShownTenths)
        {
            b.LastShownTenths = tenths;
            b.TimerLabel.Text = $"{tenths / 10.0:0.0}s";
        }
    }

    private static Rect2 ScreenRect(Control c)
    {
        Transform2D xf = c.GetGlobalTransformWithCanvas();
        Vector2 p0 = xf * Vector2.Zero;
        Vector2 p1 = xf * c.Size;
        Vector2 min = new Vector2(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y));
        Vector2 max = new Vector2(Math.Max(p0.X, p1.X), Math.Max(p0.Y, p1.Y));
        return new Rect2(min, max - min);
    }

#if !WORKSHOP_BUILD
    internal Node? GetLayerForAudit() => GodotObject.IsInstanceValid(_layer) ? _layer : null;
#endif
}
