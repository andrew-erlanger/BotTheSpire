#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json.Serialization;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;

namespace BotTheSpire.DevApi;

public sealed class DevWidgetInvokeResult
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? WidgetId { get; init; }
    public string? Action { get; init; }
}

/// <summary>
/// Semantic UI widget &amp; geometry inspector registry for the Dev Remote API.
/// Enumerates live BotTheSpire overlays + STS2 keepouts (and interactive room buttons), evaluates
/// WCAG contrast/font/clip/overlap checks via <see cref="DevLayoutAuditMath"/>, and invokes
/// semantic widget actions or hotkeys safely on Godot's main thread.
/// </summary>
public static class DevWidgetRegistry
{
    private static readonly string[] DefaultClickActions = { "click" };
    private static readonly string[] WindowActions = { "open", "close", "toggle" };
    private static readonly string[] FilmRoomModalActions = { "open", "close", "dismiss", "toggle" };
    private static readonly string[] TabActions = { "select", "click" };
    private static readonly string[] EmptyActions = Array.Empty<string>();
    private static readonly FieldInfo? SupDismissBtnField =
        typeof(SquadSuperlativesOverlay).GetField("_dismissBtn", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? SupReopenBtnField =
        typeof(SquadSuperlativesOverlay).GetField("_soloFilmBtn", BindingFlags.Instance | BindingFlags.NonPublic);

    public static Vector2 GetViewportSize()
    {
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree && tree.Root != null)
            {
                Vector2 sz = tree.Root.GetVisibleRect().Size;
                if (sz.X > 64f && sz.Y > 64f) return sz;
            }
        }
        catch { }
        return new Vector2(1920f, 1080f);
    }

    public static List<DevWidgetSnapshot> CaptureAll(
        string? prefixFilter = null,
        bool includeHidden = false,
        bool includeKeepouts = true,
        bool includeMetrics = true)
    {
        Vector2 vp = GetViewportSize();
        var list = new List<DevWidgetSnapshot>(48);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddEntry(
            string id,
            string type,
            string group,
            Control? ctrl,
            Rect2? explicitRect,
            bool visible,
            bool enabled,
            string? text,
            bool isKeepout,
            string[] actions)
        {
            if (!string.IsNullOrEmpty(prefixFilter)
                && !id.StartsWith(prefixFilter, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!includeHidden && !visible) return;
            if (!includeKeepouts && isKeepout) return;
            if (!seenIds.Add(id)) return;

            Rect2? rect = explicitRect;
            if (!rect.HasValue && ctrl != null && GodotObject.IsInstanceValid(ctrl) && visible)
            {
                rect = Sts2Theme.GetScreenRect(ctrl);
            }
            DevRect dRect = rect.HasValue
                ? new DevRect(
                    MathF.Round(rect.Value.Position.X, 1),
                    MathF.Round(rect.Value.Position.Y, 1),
                    MathF.Round(rect.Value.Size.X, 1),
                    MathF.Round(rect.Value.Size.Y, 1))
                : default;

            int? minFont = null;
            int clipViolations = 0;
            float? minContrast = null;
            if (includeMetrics && visible && !isKeepout && ctrl != null && GodotObject.IsInstanceValid(ctrl))
            {
                InspectControlMetrics(ctrl, out minFont, out clipViolations, out minContrast);
            }

            bool inside = !visible || !dRect.IsValidNonEmpty || dRect.IsInsideViewport(vp.X, vp.Y);
            list.Add(new DevWidgetSnapshot
            {
                Id = id,
                Type = type,
                Visible = visible,
                Enabled = enabled,
                Rect = dRect,
                Text = string.IsNullOrEmpty(text) ? null : text,
                MinFontPx = minFont,
                TextClipViolations = clipViolations,
                MinWcagContrast = minContrast,
                InsideViewport = inside,
                IsKeepout = isKeepout,
                Group = group,
                Actions = actions,
            });
        }

        // 1. Main menu Dojo button (keep menu.btn.bot_the_spire alias in Invoke for compatibility)
        Control? mmBtn = NativeMainMenuButton.GetMountedControlForDevApi();
        bool mmBtnVis = mmBtn != null && GodotObject.IsInstanceValid(mmBtn) && mmBtn.IsVisibleInTree();
        AddEntry("menu.btn.spire_dojo", "button", "menu", mmBtn, NativeMainMenuButton.GetMountedRectForAudit(),
            mmBtnVis, mmBtnVis, NativeMainMenuButton.PermanentLabel, false, DefaultClickActions);
        AddEntry("menu.btn.bot_the_spire", "button", "menu", mmBtn, NativeMainMenuButton.GetMountedRectForAudit(),
            mmBtnVis, mmBtnVis, NativeMainMenuButton.PermanentLabel, false, DefaultClickActions);

        // 1b. Main menu BotTheSpire crest + live version badge (opens F5 Mod Options)
        Control? badgeCtrl = NativeMainMenuButton.GetMountedBadgeControlForDevApi();
        bool badgeVis = badgeCtrl != null && GodotObject.IsInstanceValid(badgeCtrl) && badgeCtrl.IsVisibleInTree();
        AddEntry("menu.btn.bts_badge", "button", "menu", badgeCtrl, NativeMainMenuButton.GetMountedBadgeRectForAudit(),
            badgeVis, badgeVis, $"BotTheSpire {Entry.ModVersionDisplay}", false, DefaultClickActions);

        // 1c. Unified Main Menu single-slot Singleplayer / Continue / Abandon Run controls (#128)
        NMainMenu? mm = NGame.Instance?.MainMenu;
        if (mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree())
        {
            var contBtn = mm._continueButton;
            bool contVis = contBtn != null && GodotObject.IsInstanceValid(contBtn) && contBtn.IsVisibleInTree();
            bool contEn = contVis && contBtn!.IsEnabled;
            AddEntry("menu.btn.continue", "button", "menu", contBtn, contVis ? Sts2Theme.GetScreenRect(contBtn!) : null,
                contVis, contEn, $"Continue [{MainMenuSingleplayerSlotController.ActiveSlotMode}]", false, DefaultClickActions);

            var abBtn = mm._abandonRunButton;
            bool abVis = abBtn != null && GodotObject.IsInstanceValid(abBtn) && abBtn.IsVisibleInTree();
            bool abEn = abVis && abBtn!.IsEnabled;
            AddEntry("menu.btn.abandon", "button", "menu", abBtn, abVis ? Sts2Theme.GetScreenRect(abBtn!) : null,
                abVis, abEn, $"Abandon Run [{MainMenuSingleplayerSlotController.ActiveSlotMode}]", false, DefaultClickActions);

            var spBtn = mm._singleplayerButton;
            bool spVis = spBtn != null && GodotObject.IsInstanceValid(spBtn) && spBtn.IsVisibleInTree();
            bool spEn = spVis && spBtn!.IsEnabled;
            AddEntry("menu.btn.singleplayer", "button", "menu", spBtn, spVis ? Sts2Theme.GetScreenRect(spBtn!) : null,
                spVis, spEn, "Singleplayer", false, DefaultClickActions);
        }

        // 1d. AI Squad Abandon confirmation modal (#128)
        if (Entry.AiAbandonConfirmModal != null)
        {
            foreach (var w in Entry.AiAbandonConfirmModal.EnumerateControlsForDevApi())
            {
                string grp = w.Id == "menu.abandon_modal.window" ? "modal" : "menu";
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, DefaultClickActions);
            }
        }

        // 2. BotHub Command Center
        if (Entry.BotHub != null)
        {
            foreach (var w in Entry.BotHub.EnumerateControlsForDevApi())
            {
                string grp = w.Id == "hub.window" ? "modal" : "hub";
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, DefaultClickActions);
            }
        }

        // 3. ModOptionsOverlay
        if (Entry.OptionsOverlay != null)
        {
            foreach (var w in Entry.OptionsOverlay.EnumerateControlsForDevApi())
            {
                string grp = w.Id == "options.window" ? "modal" : "options";
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, DefaultClickActions);
            }
        }

        // 3b. Native STS2 NSettingsScreen "BotTheSpire" tab
        Control? settingsTabCtrl = NativeSettingsTabMount.GetTabControlForDevApi();
        bool settingsTabVis = settingsTabCtrl != null && GodotObject.IsInstanceValid(settingsTabCtrl) && settingsTabCtrl.IsVisibleInTree();
        AddEntry(NativeSettingsTabLayout.DevWidgetId, "tab", "settings", settingsTabCtrl, NativeSettingsTabMount.GetTabRectForDevApi(),
            settingsTabVis, settingsTabVis, NativeSettingsTabLayout.TabLabel, false, TabActions);

        // 3c. Branded BugReportModal
        if (Entry.BugReportModal != null)
        {
            foreach (var w in Entry.BugReportModal.EnumerateControlsForDevApi())
            {
                string grp = w.Id == "bug_report.modal" ? "modal" : "bug_report";
                string[] acts = w.Kind == "button" ? DefaultClickActions : (w.Kind == "modal" ? WindowActions : EmptyActions);
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, acts);
            }
        }

        // 4. Tabbed Control Deck & Overlay (including toasts)
        if (Entry.Overlay != null)
        {
            foreach (var w in Entry.Overlay.EnumerateOverlayControlsForDevApi())
            {
                string grp = w.Id.StartsWith("hud.toast.", StringComparison.Ordinal)
                    ? w.Id
                    : (w.Id == "deck.afk_banner" ? "afk_banner" : "deck");
                string[] acts = w.Kind == "tab" ? TabActions : (w.Kind == "button" ? DefaultClickActions : EmptyActions);
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, acts);
            }
        }

        // 5. Tutor Modal (Critique / Hint), Surfaces Modal, Whisper, Golf, Probability Badges
        if (Entry.TutorSurfacesModal != null)
        {
            foreach (var w in Entry.TutorSurfacesModal.EnumerateControlsForDevApi())
            {
                string grp = w.Id == "tutor.surfaces.modal" ? "modal" : "tutor_surfaces";
                string[] acts = w.Kind == "button" ? DefaultClickActions : (w.Kind == "modal" ? WindowActions : EmptyActions);
                AddEntry(w.Id, w.Kind, grp, w.Ctrl, null, w.Visible, w.Enabled, w.Text, false, acts);
            }
        }
        if (Entry.TutorOverlay != null)
        {
            bool tVis = Entry.TutorOverlay.IsVisible;
            Control? card = Entry.TutorOverlay.GetCardControlForAudit();
            AddEntry("tutor.modal", "modal", "modal", card, Entry.TutorOverlay.GetCardRectForAudit(),
                tVis, tVis, Entry.TutorOverlay.GetHeaderTextForQa(), false, WindowActions);

            bool mulVis = Entry.TutorOverlay.IsGolfMulliganMode;
            Rect2? cardRect = mulVis ? Entry.TutorOverlay.GetCardRectForAudit() : null;
            AddEntry("tutor.mulligan.take_back", "button", "tutor_mulligan", null, cardRect,
                mulVis, mulVis, "Take Back", false, DefaultClickActions);
            AddEntry("tutor.mulligan.play_anyway", "button", "tutor_mulligan", null, cardRect,
                mulVis, mulVis, "Play Anyway", false, DefaultClickActions);
        }
        if (Entry.TutorWhisper != null)
        {
            bool wVis = Entry.TutorWhisper.IsVisible;
            AddEntry("tutor.whisper", "tooltip", "whisper", Entry.TutorWhisper.GetPanelControlForAudit(),
                Entry.TutorWhisper.GetPanelRectForAudit(), wVis, false, Entry.TutorWhisper.HeaderTextForQa, false, EmptyActions);
        }
        if (Entry.TutorGolfOverlay != null)
        {
            bool gVis = Entry.TutorGolfOverlay.IsVisible;
            AddEntry("tutor.golf", "toast", "golf", null,
                Entry.TutorGolfOverlay.GetPanelRectForDevApi(), gVis, false, Entry.TutorGolfOverlay.ActiveHeadlineForDevApi, false, EmptyActions);
        }
        if (Entry.AutopilotProbOverlay != null)
        {
            foreach (var b in Entry.AutopilotProbOverlay.GetVisibleBadgesForDevApi())
            {
                AddEntry(b.Id, "badge", "prob_badges", null, b.Rect, true, false, b.Text, false, EmptyActions);
            }
        }

        // 6. Shinigami Eyes
        if (Entry.Shinigami != null)
        {
            bool sVis = Entry.Shinigami.IsVisible;
            Rect2? stripR = Entry.Shinigami.GetStripRectForDevApi();
            AddEntry("shinigami.strip", "hud", "shinigami_strip", null, stripR, sVis && stripR.HasValue, false, null, false, WindowActions);
            Rect2? cardR = Entry.Shinigami.GetCardRectForDevApi();
            AddEntry("shinigami.card", "hud", "deck", null, cardR, sVis && cardR.HasValue, false, Entry.Shinigami.GetCardStatusTextForDevApi(), false, EmptyActions);
        }

        // 7. Comms (Wheel & Chat & Dock & Sent Echo & Focus Reticle)
        if (Entry.Comms != null)
        {
            Rect2? wR = Entry.Comms.GetWheelRect();
            AddEntry("comms.wheel", "overlay", "comms_wheel", Entry.Comms.GetWheelControlForAudit(), wR, wR.HasValue, wR.HasValue, null, false, WindowActions);
            Rect2? cR = Entry.Comms.GetChatRect();
            AddEntry("comms.chat", "overlay", "comms_chat", Entry.Comms.GetChatControlForAudit(), cR, cR.HasValue, cR.HasValue, null, false, WindowActions);
            Rect2? dR = Entry.Comms.GetCommsDockRect();
            AddEntry("comms.dock", "hud", "comms_dock", Entry.Comms.GetCommsDockControlForAudit(), dR, dR.HasValue, dR.HasValue, null, false, EmptyActions);
            Rect2? rR = Entry.Comms.GetFocusReticleRect();
            AddEntry("comms.focus_reticle", "hud", "reticle", null, rR, rR.HasValue, false, null, false, EmptyActions);
        }

        // 8. Map Color Legend
        if (Entry.MapColorLegend != null)
        {
            Control? leg = Entry.MapColorLegend.GetCardControlForAudit();
            bool legVis = leg != null && GodotObject.IsInstanceValid(leg) && leg.IsVisibleInTree();
            AddEntry("map.legend", "hud", "map_legend", leg, null, legVis, false, "Map Legend", false, EmptyActions);
        }

        // 9. NativeLobbyBotPanel
        if (NativeLobbyBotPanel.Instance != null)
        {
            NativeLobbyBotPanel lp = NativeLobbyBotPanel.Instance;
            Rect2? pR = lp.GetPanelRectForAudit();
            AddEntry("lobby.panel", "panel", "lobby", lp.GetPanelControlForAudit(), pR, pR.HasValue, pR.HasValue, null, false, EmptyActions);
            Control? addBtn = lp.GetAddBotButtonControlForDevApi();
            bool addVis = addBtn != null && GodotObject.IsInstanceValid(addBtn) && addBtn.IsVisibleInTree();
            AddEntry("lobby.add_bot", "button", "lobby", addBtn, null, addVis, addVis && !(addBtn is Button ab && ab.Disabled), (addBtn as Button)?.Text, false, DefaultClickActions);
            Control? clrBtn = lp.GetClearButtonControlForDevApi();
            bool clrVis = clrBtn != null && GodotObject.IsInstanceValid(clrBtn) && clrBtn.IsVisibleInTree();
            AddEntry("lobby.clear", "button", "lobby", clrBtn, null, clrVis, clrVis && !(clrBtn is Button cb && cb.Disabled), (clrBtn as Button)?.Text, false, DefaultClickActions);
            Rect2? popR = lp.GetBotPopoverRectForAudit();
            AddEntry("lobby.bot_popover", "popover", "lobby", null, popR, popR.HasValue, popR.HasValue, null, false, EmptyActions);
            Rect2? dojoR = lp.GetDojoBadgeRectForAudit();
            AddEntry("lobby.dojo_badge", "badge", "lobby", null, dojoR, lp.IsDojoBadgeVisibleForQa && dojoR.HasValue, false, "Spire Dojo", false, EmptyActions);
        }

        // 10. Superlatives & Film Room (modal + Dismiss + persistent Reopen Recap button)
        if (Entry.SuperlativesOverlay != null)
        {
            Control? sup = Entry.SuperlativesOverlay.GetCardControlForDevApi();
            bool supVis = Entry.SuperlativesOverlay.IsShowing && sup != null && GodotObject.IsInstanceValid(sup) && sup.IsVisibleInTree();
            AddEntry("film_room.modal", "modal", "modal", sup, null, supVis, supVis, "Film Room / Superlatives", false, FilmRoomModalActions);

            Button? dismissBtn = GetSuperlativesButton(Entry.SuperlativesOverlay, SupDismissBtnField);
            bool dismissVis = supVis && dismissBtn != null && GodotObject.IsInstanceValid(dismissBtn) && dismissBtn.IsVisibleInTree();
            AddEntry("film_room.dismiss", "button", "film_room", dismissBtn, null, dismissVis, dismissVis && !dismissBtn!.Disabled,
                dismissBtn?.Text ?? "Dismiss", false, DefaultClickActions);

            Button? reopenBtn = GetSuperlativesButton(Entry.SuperlativesOverlay, SupReopenBtnField);
            bool reopenVis = reopenBtn != null && GodotObject.IsInstanceValid(reopenBtn) && reopenBtn.IsVisibleInTree();
            AddEntry("film_room.reopen", "button", "film_room", reopenBtn, null, reopenVis, reopenVis && !reopenBtn!.Disabled,
                reopenBtn?.Text ?? "Reopen Recap / Film Room", false, DefaultClickActions);

            Button? supTabBtn = Entry.SuperlativesOverlay.GetSuperlativesTabButtonForDevApi();
            bool supTabVis = supVis && supTabBtn != null && GodotObject.IsInstanceValid(supTabBtn) && supTabBtn.IsVisibleInTree();
            AddEntry("film_room.tab.superlatives", "tab", "film_room", supTabBtn, null, supTabVis, supTabVis && !supTabBtn!.Disabled,
                supTabBtn?.Text ?? "Superlatives", false, TabActions);

            Button? filmTabBtn = Entry.SuperlativesOverlay.GetFilmRoomTabButtonForDevApi();
            bool filmTabVis = supVis && filmTabBtn != null && GodotObject.IsInstanceValid(filmTabBtn) && filmTabBtn.IsVisibleInTree();
            AddEntry("film_room.tab.film_room", "tab", "film_room", filmTabBtn, null, filmTabVis, filmTabVis && !filmTabBtn!.Disabled,
                filmTabBtn?.Text ?? "Film Room & Fumble Cards", false, TabActions);
        }

        // 11. Speech Bubbles (live per-seat panels)
        if (Entry.SpeechBubbles != null)
        {
            var bubbles = Entry.SpeechBubbles.GetActiveBubbleRects();
            for (int i = 0; i < bubbles.Count; i++)
            {
                var b = bubbles[i];
                AddEntry($"hud.bubble.S{b.Seat}.{i}", "bubble", $"bubble_{i}", null, b.Rect, true, false, b.IsRoast ? "roast" : "banter", false, EmptyActions);
            }
        }

        // 12. Native STS2 Keepouts (for layout overlap auditing)
        if (includeKeepouts)
        {
            try
            {
                NTopBar? topBar = NRun.Instance?.GlobalUi?.TopBar;
                if (topBar != null && GodotObject.IsInstanceValid(topBar) && topBar.IsVisibleInTree())
                {
                    Rect2 tb = Sts2Theme.GetScreenRect(topBar);
                    if (tb.Size.X > 20f && tb.Size.Y > 12f && tb.End.Y <= vp.Y * 0.25f)
                    {
                        AddEntry("sts2.topbar", "keepout", "keepout", null, tb, true, false, null, true, EmptyActions);
                    }
                    if (topBar.PotionContainer != null && GodotObject.IsInstanceValid(topBar.PotionContainer) && topBar.PotionContainer.IsVisibleInTree())
                    {
                        AddEntry("sts2.topbar.potions", "keepout", "keepout", null, Sts2Theme.GetScreenRect(topBar.PotionContainer), true, false, null, true, EmptyActions);
                    }
                }
                if (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance))
                {
                    if (Sts2Theme.TryGetTopRightMetaBottomY(NRun.Instance, vp, out _, out Rect2 metaRect) && metaRect.Size.X > 8f)
                    {
                        AddEntry("sts2.topright.meta", "keepout", "keepout", null, metaRect, true, false, null, true, EmptyActions);
                    }
                    float leftX = Sts2Theme.GetLeftPortraitsRightX(vp);
                    if (leftX > 16f)
                    {
                        AddEntry("sts2.left_portraits", "keepout", "keepout", null, new Rect2(0f, 80f, leftX, MathF.Max(120f, vp.Y * 0.45f)), true, false, null, true, EmptyActions);
                    }
                    if (CombatManager.Instance?.IsInProgress == true)
                    {
                        Control? hand = NCombatRoom.Instance?.Ui?.Hand;
                        if (hand != null && GodotObject.IsInstanceValid(hand) && hand.IsVisibleInTree())
                        {
                            Rect2 hr = Sts2Theme.GetScreenRect(hand);
                            if (hr.Position.Y >= vp.Y * 0.5f && hr.Size.Y > 20f)
                            {
                                AddEntry("sts2.combat.hand", "keepout", "keepout", null, hr, true, false, null, true, EmptyActions);
                            }
                        }
                        var hps = AiSpeechBubbleOverlay.CollectCombatHealthBarRectsForAudit(vp);
                        for (int i = 0; i < hps.Count; i++)
                        {
                            AddEntry($"sts2.combat.hp.{i}", "keepout", "keepout", null, hps[i].Rect, true, false, hps[i].Label, true, EmptyActions);
                        }
                        var intents = AiSpeechBubbleOverlay.CollectCombatEnemyIntentRectsForAudit();
                        for (int i = 0; i < intents.Count; i++)
                        {
                            AddEntry($"sts2.combat.intent.{i}", "keepout", "keepout", null, intents[i].Rect, true, false, intents[i].Label, true, EmptyActions);
                        }
                    }
                }
            }
            catch { }
        }

        // 13. Dynamic STS2 Shop / Room controls (convenience visibility entries)
        if (RunManager.Instance?.State?.CurrentRoom is MerchantRoom)
        {
            NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
            if (mr != null && GodotObject.IsInstanceValid(mr))
            {
                bool invOpen = mr.Inventory != null && GodotObject.IsInstanceValid(mr.Inventory) && mr.Inventory.IsOpen;
                Control? merchCtrl = mr.MerchantButton as Control;
                AddEntry("sts2.shop.open", "button", "sts2_room", merchCtrl, null, !invOpen && merchCtrl != null && merchCtrl.IsVisibleInTree(), !invOpen, "Open Shop", false, DefaultClickActions);
                Control? backCtrl = mr.Inventory?._backButton;
                AddEntry("sts2.shop.close", "button", "sts2_room", backCtrl, null, invOpen && backCtrl != null && GodotObject.IsInstanceValid(backCtrl) && backCtrl.IsVisibleInTree(), invOpen && (mr.Inventory?._backButton?.IsEnabled ?? false), "Back", false, DefaultClickActions);
                Control? procCtrl = mr.ProceedButton;
                AddEntry("sts2.shop.proceed", "button", "sts2_room", procCtrl, null, procCtrl != null && GodotObject.IsInstanceValid(procCtrl) && procCtrl.IsVisibleInTree(), mr.ProceedButton?.IsEnabled ?? false, "Proceed", false, DefaultClickActions);
            }
        }

        return list;
    }

    public static object BuildWidgetsResponse(string? prefix, bool includeHidden, ulong frameSeq)
    {
        List<DevWidgetSnapshot> widgets = CaptureAll(prefix, includeHidden, includeKeepouts: true, includeMetrics: true);
        Vector2 vp = GetViewportSize();
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["viewport"] = new Dictionary<string, float>
            {
                ["width"] = MathF.Round(vp.X, 1),
                ["height"] = MathF.Round(vp.Y, 1),
            },
            ["count"] = widgets.Count,
            ["widgets"] = widgets,
        };
    }

    public static object BuildLayoutResponse(string? prefix, string? assertQuery, bool includeHidden, ulong frameSeq)
    {
        Vector2 vp = GetViewportSize();
        List<DevWidgetSnapshot> widgets = CaptureAll(prefix, includeHidden, includeKeepouts: true, includeMetrics: true);
        HashSet<string> rules = DevLayoutAuditMath.ParseAssertionNames(assertQuery);
        DevLayoutAssertionsReport? assertions = rules.Count > 0
            ? DevLayoutAuditMath.EvaluateAssertions(widgets, vp.X, vp.Y, rules)
            : null;

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["viewport"] = new Dictionary<string, float>
            {
                ["width"] = MathF.Round(vp.X, 1),
                ["height"] = MathF.Round(vp.Y, 1),
                ["ui_scale"] = Sts2Theme.GetEffectiveUiScale(vp, Entry.Config),
            },
            ["widget_count"] = widgets.Count,
            ["widgets"] = widgets,
            ["assertions"] = assertions,
        };
    }

    public static DevWidgetInvokeResult Invoke(string? id, string? action, string? arg)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, "Missing 'id'.");
        }
        string cleanId = id.Trim();
        string cleanAction = string.IsNullOrWhiteSpace(action) ? "click" : action.Trim().ToLowerInvariant();

        // Global window / overlay toggles
        switch (cleanId.ToLowerInvariant())
        {
            case "menu.btn.spire_dojo":
            case "menu.btn.bot_the_spire":
                if (Entry.BotHub == null) return NotFound(cleanId);
                Entry.BotHub.OpenDojo();
                return Ok(cleanId, cleanAction);

            case "menu.btn.bts_badge":
                if (Entry.OptionsOverlay == null) return NotFound(cleanId);
                Entry.OptionsOverlay.Toggle();
                return Ok(cleanId, cleanAction);

            case "menu.btn.continue":
                {
                    NMainMenu? mm = NGame.Instance?.MainMenu;
                    if (mm == null || !GodotObject.IsInstanceValid(mm) || !mm.IsVisibleInTree()) return NotVisible(cleanId);
                    if (mm._continueButton == null || !GodotObject.IsInstanceValid(mm._continueButton) || !mm._continueButton.IsVisibleInTree())
                        return NotVisible(cleanId);
                    if (!MainMenuSingleplayerSlotController.TryInterceptContinue(mm))
                    {
                        mm.OnContinueButtonPressed(mm._continueButton);
                    }
                    return Ok(cleanId, cleanAction);
                }

            case "menu.btn.abandon":
                {
                    NMainMenu? mm = NGame.Instance?.MainMenu;
                    if (mm == null || !GodotObject.IsInstanceValid(mm) || !mm.IsVisibleInTree()) return NotVisible(cleanId);
                    if (mm._abandonRunButton == null || !GodotObject.IsInstanceValid(mm._abandonRunButton) || !mm._abandonRunButton.IsVisibleInTree())
                        return NotVisible(cleanId);
                    if (!MainMenuSingleplayerSlotController.TryInterceptAbandon(mm))
                    {
                        mm.OnAbandonRunButtonPressed(mm._abandonRunButton);
                    }
                    return Ok(cleanId, cleanAction);
                }

            case "menu.abandon_modal.confirm":
                return Entry.AiAbandonConfirmModal?.ClickConfirmForDevApi() == true
                    ? Ok(cleanId, cleanAction)
                    : NotVisible(cleanId);

            case "menu.abandon_modal.cancel":
                return Entry.AiAbandonConfirmModal?.ClickCancelForDevApi() == true
                    ? Ok(cleanId, cleanAction)
                    : NotVisible(cleanId);

            case "settings.tab.botthespire":
                if (!NativeSettingsTabMount.IsTabVisibleForDevApi()) return NotVisible(cleanId);
                return NativeSettingsTabMount.SelectBtsTabForDevApi() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "hub.open":
                if (Entry.BotHub == null) return NotFound(cleanId);
                Entry.BotHub.Open();
                return Ok(cleanId, cleanAction);

            case "hub.close":
            case "hub.back":
                if (Entry.BotHub == null) return NotFound(cleanId);
                Entry.BotHub.Close();
                return Ok(cleanId, cleanAction);

            case "hub.toggle":
            case "hub.window":
                if (Entry.BotHub == null) return NotFound(cleanId);
                if (cleanAction == "open") Entry.BotHub.Open();
                else if (cleanAction == "close") Entry.BotHub.Close();
                else Entry.BotHub.Toggle();
                return Ok(cleanId, cleanAction);

            case "options.open":
                if (Entry.OptionsOverlay == null) return NotFound(cleanId);
                Entry.OptionsOverlay.Open();
                return Ok(cleanId, cleanAction);

            case "options.close":
                if (Entry.OptionsOverlay == null) return NotFound(cleanId);
                Entry.OptionsOverlay.Close();
                return Ok(cleanId, cleanAction);

            case "options.toggle":
            case "options.window":
                if (Entry.OptionsOverlay == null) return NotFound(cleanId);
                if (cleanAction == "open") Entry.OptionsOverlay.Open();
                else if (cleanAction == "close") Entry.OptionsOverlay.Close();
                else Entry.OptionsOverlay.Toggle();
                return Ok(cleanId, cleanAction);

            case "options.tab.bots_skill":
            case "options.tab.gameplay":
            case "options.tab.0":
                return SelectOptionsTab(cleanId, cleanAction, 0);
            case "options.tab.tutor":
            case "options.tab.dialog":
            case "options.tab.1":
                return SelectOptionsTab(cleanId, cleanAction, 1);
            case "options.tab.maphud":
            case "options.tab.2":
                return SelectOptionsTab(cleanId, cleanAction, 2);
            case "options.tab.brainperf":
            case "options.tab.3":
                return SelectOptionsTab(cleanId, cleanAction, 3);
            case "options.tab.hotkeys":
            case "options.tab.4":
                return SelectOptionsTab(cleanId, cleanAction, 4);

            case "shinigami.toggle":
                if (Entry.Shinigami == null) return NotFound(cleanId);
                Entry.Shinigami.Toggle("DevApi");
                return Ok(cleanId, cleanAction);

            case "film_room.open":
                Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false);
                return Ok(cleanId, cleanAction);

            case "film_room.close":
                if (Entry.SuperlativesOverlay == null) return NotFound(cleanId);
                Entry.SuperlativesOverlay.Hide();
                return Ok(cleanId, cleanAction);

            case "film_room.modal":
            {
                if (Entry.SuperlativesOverlay == null) return NotFound(cleanId);
                string? mode = DevLifecycleAndTelemetryHelper.ResolveFilmRoomModalInvokeAction(cleanAction, Entry.SuperlativesOverlay.IsShowing);
                if (mode == null)
                {
                    return Err(400, DevApiErrorCodes.InvalidArgument, $"Unsupported action '{cleanAction}' for '{cleanId}'. Use open, close, dismiss, toggle, or click.");
                }
                if (mode == "close")
                {
                    Entry.SuperlativesOverlay.Hide();
                }
                else if (!TryPressSuperlativesButton(Entry.SuperlativesOverlay, SupReopenBtnField, requireVisible: true))
                {
                    Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false);
                }
                return Ok(cleanId, cleanAction);
            }

            case "film_room.dismiss":
            case "film_room.modal.dismiss":
                if (Entry.SuperlativesOverlay == null) return NotFound(cleanId);
                if (!Entry.SuperlativesOverlay.IsShowing) return NotVisible(cleanId);
                if (!TryPressSuperlativesButton(Entry.SuperlativesOverlay, SupDismissBtnField, requireVisible: false))
                {
                    Entry.SuperlativesOverlay.Hide();
                }
                return Ok(cleanId, cleanAction);

            case "film_room.reopen":
            case "film_room.reopen_recap":
            {
                if (Entry.SuperlativesOverlay == null) return NotFound(cleanId);
                Button? rb = GetSuperlativesButton(Entry.SuperlativesOverlay, SupReopenBtnField);
                if (rb == null || !GodotObject.IsInstanceValid(rb) || !rb.IsVisibleInTree())
                {
                    return NotVisible(cleanId);
                }
                if (rb.Disabled) return Disabled(cleanId);
                rb.EmitSignal(BaseButton.SignalName.Pressed);
                return Ok(cleanId, cleanAction);
            }

            case "film_room.tab.superlatives":
                return InvokeFilmRoomTab(cleanId, cleanAction, "superlatives");

            case "film_room.tab.film_room":
                return InvokeFilmRoomTab(cleanId, cleanAction, "film_room");

            case "comms.wheel.open":
                if (Entry.Comms == null) return NotFound(cleanId);
                Entry.Comms.OpenWheelForAudit();
                return Ok(cleanId, cleanAction);

            case "comms.chat.open":
                if (Entry.Comms == null) return NotFound(cleanId);
                Entry.Comms.OpenChatForAudit();
                return Ok(cleanId, cleanAction);

            case "comms.close":
                if (Entry.Comms == null) return NotFound(cleanId);
                Entry.Comms.CloseAll();
                return Ok(cleanId, cleanAction);

            case "tutor.modal.switch_gm":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsVisible)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickSwitchToGmForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.modal.play_anyway":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsVisible)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickPlayAnywayForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.mulligan.take_back":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsGolfMulliganMode)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickTakeBackForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.mulligan.play_anyway":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsGolfMulliganMode)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickPlayAnywayForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.modal.skip":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsVisible)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickSkipTurnForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.modal.cancel":
                if (Entry.TutorOverlay == null || !Entry.TutorOverlay.IsVisible)
                    return NotVisible(cleanId);
                return Entry.TutorOverlay.ClickCancelForQa() ? Ok(cleanId, cleanAction) : Disabled(cleanId);

            case "tutor.surfaces.open":
                if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
                Entry.TutorSurfacesModal.Open();
                return Ok(cleanId, cleanAction);

            case "tutor.surfaces.close":
            case "tutor.surfaces.done":
                if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
                Entry.TutorSurfacesModal.Close();
                return Ok(cleanId, cleanAction);

            case "tutor.surfaces.modal":
                if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
                if (cleanAction == "open") Entry.TutorSurfacesModal.Open();
                else if (cleanAction == "close") Entry.TutorSurfacesModal.Close();
                else Entry.TutorSurfacesModal.Toggle();
                return Ok(cleanId, cleanAction);

            case "tutor.surfaces.all_on":
                if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
                Entry.TutorSurfacesModal.SetAllForDevApi(true);
                return Ok(cleanId, cleanAction);

            case "tutor.surfaces.all_off":
                if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
                Entry.TutorSurfacesModal.SetAllForDevApi(false);
                return Ok(cleanId, cleanAction);
        }

        if (cleanId.StartsWith("tutor.surfaces.toggle.", StringComparison.OrdinalIgnoreCase))
        {
            if (Entry.TutorSurfacesModal == null) return NotFound(cleanId);
            string rawKey = cleanId.Substring("tutor.surfaces.toggle.".Length);
            if (!TutorSurfacePreferences.TryParseKey(rawKey, out TutorSurfaceKind kind))
            {
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Unknown Tutor surface key '{rawKey}'. Valid: {string.Join(", ", TutorSurfacePreferences.AllKeys())}.");
            }
            Entry.TutorSurfacesModal.ToggleSurfaceForDevApi(kind);
            return Ok(cleanId, cleanAction);
        }

        // Hub child buttons
        if (cleanId.StartsWith("hub.", StringComparison.OrdinalIgnoreCase))
        {
            if (Entry.BotHub == null) return NotFound(cleanId);
            if (!Entry.BotHub.IsVisible) Entry.BotHub.Open();
            return Entry.BotHub.ClickControlForDevApi(cleanId.ToLowerInvariant())
                ? Ok(cleanId, cleanAction)
                : Err(409, DevApiErrorCodes.WidgetDisabled, $"Hub control '{cleanId}' could not be invoked in current state.");
        }

        // Tabbed Control Deck buttons/tabs
        if (cleanId.StartsWith("deck.", StringComparison.OrdinalIgnoreCase))
        {
            if (Entry.Overlay == null) return NotFound(cleanId);
            if (!Entry.Overlay.IsDeckVisibleForDevApi) return NotVisible(cleanId);
            AiLobbyOverlay deck = Entry.Overlay;
            AiSeatCoordinator? coord = Entry.Coordinator;

            switch (cleanId.ToLowerInvariant())
            {
                case "deck.tab.squad": return deck.SelectDeckTabForDevApi("squad") ? Ok(cleanId, cleanAction) : Disabled(cleanId);
                case "deck.tab.tutor": return deck.SelectDeckTabForDevApi("tutor") ? Ok(cleanId, cleanAction) : Disabled(cleanId);
                case "deck.tab.film": return deck.SelectDeckTabForDevApi("film") ? Ok(cleanId, cleanAction) : Disabled(cleanId);
                case "deck.tab.eyes": return deck.SelectDeckTabForDevApi("eyes") ? Ok(cleanId, cleanAction) : Disabled(cleanId);
                case "deck.btn.brb": deck.ClickBrbForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.btn.bug": BugReportModal.OpenGlobal(BotTheSpire.Telemetry.BugReportUploadHelper.ReportKindManual); return Ok(cleanId, cleanAction);
                case "deck.btn.options": Entry.OptionsOverlay?.Toggle(); return Ok(cleanId, cleanAction);
                case "deck.btn.collapse":
                case "deck.btn.fold": deck.ClickCollapseForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.btn.clip": deck.ClickClipForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.film.open": Entry.OpenFilmRoomQuickPreview(toggleIfShowing: false); return Ok(cleanId, cleanAction);
                case "deck.eyes.toggle": deck.ClickEyesToggleForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.tutor.toggle": deck.ClickTutorToggleForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.tutor.mode_live": deck.ClickTutorModeForDevApi(false); return Ok(cleanId, cleanAction);
                case "deck.tutor.mode_golf": deck.ClickTutorModeForDevApi(true); return Ok(cleanId, cleanAction);
                case "deck.tutor.mulligan": deck.ClickTutorMulliganForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.tutor.boxes": deck.ClickTutorMoveBadgesForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.tutor.hint": Entry.TutorController?.RequestActiveHint(); return Ok(cleanId, cleanAction);
                case "deck.tutor.surfaces": deck.ClickTutorSurfacesForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.tutor.acc": Entry.TutorController?.OpenLastGolfReview(); return Ok(cleanId, cleanAction);
                case "deck.squad.insanity": deck.ClickInsanityCycleForDevApi(); return Ok(cleanId, cleanAction);
                case "deck.squad.comms": Entry.Comms?.ToggleWheel(); return Ok(cleanId, cleanAction);
                case "deck.squad.directive.wait":
                    if (coord == null) return NotFound(cleanId);
                    coord.ApplyRemoteDirective("wait", 0);
                    deck.RefreshDirectiveChromeNow();
                    return Ok(cleanId, cleanAction);
                case "deck.squad.directive.focus":
                    if (coord == null) return NotFound(cleanId);
                    coord.ApplyFocusNextEnemy(0);
                    deck.RefreshDirectiveChromeNow();
                    return Ok(cleanId, cleanAction);
                case "deck.squad.directive.stance":
                    if (coord == null) return NotFound(cleanId);
                    coord.ApplyRemoteDirective("stance", 0);
                    deck.RefreshDirectiveChromeNow();
                    return Ok(cleanId, cleanAction);
                case "deck.squad.directive.potions":
                    if (coord == null) return NotFound(cleanId);
                    coord.ApplyRemoteDirective("potions", 0);
                    deck.RefreshDirectiveChromeNow();
                    return Ok(cleanId, cleanAction);
                case "deck.squad.directive.mend":
                    if (coord == null) return NotFound(cleanId);
                    coord.ApplyRemoteDirective("mend", 0);
                    deck.RefreshDirectiveChromeNow();
                    return Ok(cleanId, cleanAction);
                case "deck.afk_banner":
                    coord?.SetLocalSeatAfkAutopilot(false);
                    return Ok(cleanId, cleanAction);
            }
        }

        // Dynamic STS2 convenience IDs
        if (cleanId.Equals("sts2.shop.open", StringComparison.OrdinalIgnoreCase))
        {
            NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
            if (mr == null || !GodotObject.IsInstanceValid(mr)) return NotVisible(cleanId);
            mr.OpenInventory();
            return Ok(cleanId, cleanAction);
        }
        if (cleanId.Equals("sts2.shop.close", StringComparison.OrdinalIgnoreCase))
        {
            NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
            NMerchantInventory? inv = mr?.Inventory;
            if (inv == null || !GodotObject.IsInstanceValid(inv) || !inv.IsOpen) return NotVisible(cleanId);
            if (inv._backButton != null && GodotObject.IsInstanceValid(inv._backButton) && inv._backButton.IsEnabled)
            {
                inv._backButton.ForceClick();
                return Ok(cleanId, cleanAction);
            }
            return Disabled(cleanId);
        }

        // Lobby actions & presets
        if (cleanId.Equals("lobby.add_bot", StringComparison.OrdinalIgnoreCase))
        {
            if (NativeLobbyBotPanel.Instance == null) return NotFound(cleanId);
            return NativeLobbyBotPanel.Instance.AddBotForDevApi()
                ? Ok(cleanId, cleanAction)
                : Disabled(cleanId);
        }
        if (cleanId.Equals("lobby.clear", StringComparison.OrdinalIgnoreCase))
        {
            if (NativeLobbyBotPanel.Instance == null) return NotFound(cleanId);
            return NativeLobbyBotPanel.Instance.ClearSoloBotsForDevApi()
                ? Ok(cleanId, cleanAction)
                : Disabled(cleanId);
        }
        if (cleanId.StartsWith("lobby.preset.", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(cleanId.Substring("lobby.preset.".Length), out int presetIdx))
        {
            if (NativeLobbyBotPanel.Instance == null) return NotFound(cleanId);
            return NativeLobbyBotPanel.Instance.ApplyPresetForQa(presetIdx)
                ? Ok(cleanId, cleanAction)
                : Disabled(cleanId);
        }

        return NotFound(cleanId);
    }

    public static DevWidgetInvokeResult TriggerHotkey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, "Missing 'key'.");
        }
        string k = rawKey.Trim().ToUpperInvariant().Replace(" ", "", StringComparison.Ordinal);
        switch (k)
        {
            case "F5":
                if (Entry.OptionsOverlay == null) return NotFound("options.overlay");
                Entry.OptionsOverlay.Toggle();
                return Ok($"hotkey:{k}", "press");

            case "F7":
                if (Entry.Shinigami == null) return NotFound("shinigami");
                Entry.Shinigami.Toggle("Hotkey/DevApi");
                return Ok($"hotkey:{k}", "press");

            case "F8":
                if (Entry.DebugShot == null) return NotFound("debug_shot");
                if (Entry.DebugShot.IsOpen)
                {
                    // Simulate double-tap / Enter save? Just toggle via F8 or inform user
                    return Ok($"hotkey:{k}", "already_open");
                }
                return InvokeHotkeyOnDebugShot();

            case "F9":
                if (RunManager.Instance?.IsInProgress != true || RunManager.Instance.State?.IsGameOver == true)
                {
                    return Err(409, DevApiErrorCodes.NotInRun, "F9 manual clip requires an active non-finished run.");
                }
                BotTheSpire.FilmRoom.FilmRoomTracker.Instance.TriggerManualClip();
                return Ok($"hotkey:{k}", "press");

            case "SHIFT+F9":
                Entry.OpenFilmRoomQuickPreview(toggleIfShowing: true);
                return Ok($"hotkey:{k}", "press");

            case "H":
                if (Entry.TutorController == null) return NotFound("tutor_controller");
                Entry.TutorController.RequestActiveHint(fromHotkey: false);
                return Ok($"hotkey:{k}", "press");

            case "T":
                BotTheSpire.Tutor.TutorWhatIfController.ApplyTutorModeHotkey(BotTheSpire.Tutor.TutorPlayMode.Live);
                return Ok($"hotkey:{k}", "press");

            case "G":
                BotTheSpire.Tutor.TutorWhatIfController.ApplyTutorModeHotkey(BotTheSpire.Tutor.TutorPlayMode.Golf);
                return Ok($"hotkey:{k}", "press");

            case "C":
                if (Entry.Comms == null) return NotFound("comms");
                Entry.Comms.ToggleWheel();
                return Ok($"hotkey:{k}", "press");

            default:
                return Err(400, DevApiErrorCodes.InvalidArgument, $"Unsupported hotkey '{rawKey}'. Supported: F5, F7, F8, F9, Shift+F9, T, G, H, C.");
        }
    }

    private static DevWidgetInvokeResult InvokeHotkeyOnDebugShot()
    {
        // Trigger F8 debug screenshot overlay capture silently without external OS key synthesis
        try
        {
            var m = typeof(DebugScreenshotOverlay).GetMethod("Open", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            m?.Invoke(Entry.DebugShot, null);
            return Ok("hotkey:F8", "press");
        }
        catch (Exception e)
        {
            return Err(409, DevApiErrorCodes.ValidationFailed, $"DebugShot Open failed: {e.Message}");
        }
    }

    private static DevWidgetInvokeResult SelectOptionsTab(string id, string action, int tabIdx)
    {
        if (Entry.OptionsOverlay == null) return NotFound(id);
        if (!Entry.OptionsOverlay.IsVisible) Entry.OptionsOverlay.Open();
        return Entry.OptionsOverlay.SelectTabForAudit(tabIdx) ? Ok(id, action) : Disabled(id);
    }

    private static DevWidgetInvokeResult InvokeFilmRoomTab(string id, string action, string targetTabKey)
    {
        string? normAction = DevLifecycleAndTelemetryHelper.ResolveFilmRoomTabInvokeAction(action);
        if (normAction == null)
        {
            return Err(400, DevApiErrorCodes.InvalidArgument, $"Unsupported action '{action}' for '{id}'. Use select or click.");
        }
        if (Entry.SuperlativesOverlay == null) return NotFound(id);
        if (!Entry.SuperlativesOverlay.IsShowing) return NotVisible(id);
        Button? btn = targetTabKey == "superlatives"
            ? Entry.SuperlativesOverlay.GetSuperlativesTabButtonForDevApi()
            : Entry.SuperlativesOverlay.GetFilmRoomTabButtonForDevApi();
        if (btn == null || !GodotObject.IsInstanceValid(btn) || !btn.IsVisibleInTree())
        {
            return NotVisible(id);
        }
        if (btn.Disabled) return Disabled(id);
        btn.EmitSignal(BaseButton.SignalName.Pressed);
        return string.Equals(Entry.SuperlativesOverlay.GetActiveTabKeyForDevApi(), targetTabKey, StringComparison.Ordinal)
            ? Ok(id, normAction)
            : Disabled(id);
    }

    private static void InspectControlMetrics(
        Control root,
        out int? minFontPx,
        out int clipViolations,
        out float? minWcagContrast)
    {
        int foundMinFont = int.MaxValue;
        int clips = 0;
        float worstContrast = float.MaxValue;
        bool hasFont = false;
        bool hasContrast = false;

        var q = new Queue<Node>();
        q.Enqueue(root);
        int visited = 0;
        while (q.Count > 0 && visited < 240)
        {
            Node n = q.Dequeue();
            visited++;
            if (!GodotObject.IsInstanceValid(n)) continue;
            if (n is Control c && !c.IsVisibleInTree()) continue;

            if (n is Button btn && !string.IsNullOrWhiteSpace(btn.Text))
            {
                int fs = btn.GetThemeFontSize("font_size");
                if (fs > 0)
                {
                    hasFont = true;
                    if (fs < foundMinFont) foundMinFont = fs;
                }
                if (btn.HasMeta("bot_contrast_bg"))
                {
                    Variant bgVar = btn.GetMeta("bot_contrast_bg");
                    Color bg = bgVar.AsColor();
                    Color fg = btn.GetThemeColor("font_color");
                    float ratio = UiContrastMath.ContrastRatioOverOpaque(fg.R, fg.G, fg.B, fg.A, bg.R, bg.G, bg.B);
                    hasContrast = true;
                    if (ratio < worstContrast) worstContrast = ratio;
                }
                Vector2 need = btn.GetCombinedMinimumSize();
                if (btn.Size.X > 1f && btn.Size.Y > 1f && (btn.Size.X + 2f < need.X || btn.Size.Y + 2f < need.Y))
                {
                    clips++;
                }
            }
            else if (n is Label lbl && !string.IsNullOrWhiteSpace(lbl.Text))
            {
                int fs = lbl.GetThemeFontSize("font_size");
                if (fs > 0)
                {
                    hasFont = true;
                    if (fs < foundMinFont) foundMinFont = fs;
                }
                if (lbl.ClipText && lbl.AutowrapMode == TextServer.AutowrapMode.Off)
                {
                    Font? font = lbl.GetThemeFont("font") ?? Sts2Theme.BodyFont;
                    if (font != null && lbl.Size.X > 4f)
                    {
                        float textW = font.GetStringSize(lbl.Text, HorizontalAlignment.Left, -1, fs > 0 ? fs : 13).X;
                        if (textW > lbl.Size.X + 4f) clips++;
                    }
                }
            }

            int cnt = n.GetChildCount();
            for (int i = 0; i < cnt; i++)
            {
                q.Enqueue(n.GetChild(i));
            }
        }

        minFontPx = hasFont ? foundMinFont : null;
        clipViolations = clips;
        minWcagContrast = hasContrast ? MathF.Round(worstContrast, 2) : null;
    }

    private static Button? GetSuperlativesButton(SquadSuperlativesOverlay overlay, FieldInfo? field)
    {
        try
        {
            return field?.GetValue(overlay) as Button;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryPressSuperlativesButton(SquadSuperlativesOverlay overlay, FieldInfo? field, bool requireVisible)
    {
        Button? btn = GetSuperlativesButton(overlay, field);
        if (btn == null || !GodotObject.IsInstanceValid(btn) || btn.Disabled) return false;
        if (requireVisible && !btn.IsVisibleInTree()) return false;
        btn.EmitSignal(BaseButton.SignalName.Pressed);
        return true;
    }

    private static DevWidgetInvokeResult Ok(string id, string action) =>
        new DevWidgetInvokeResult { Ok = true, HttpStatus = 200, WidgetId = id, Action = action };

    private static DevWidgetInvokeResult NotFound(string id) =>
        new DevWidgetInvokeResult { Ok = false, HttpStatus = 409, ErrorCode = DevApiErrorCodes.WidgetNotFound, ErrorMessage = $"Widget '{id}' is unknown or not mounted.", WidgetId = id };

    private static DevWidgetInvokeResult NotVisible(string id) =>
        new DevWidgetInvokeResult { Ok = false, HttpStatus = 409, ErrorCode = DevApiErrorCodes.WidgetNotVisible, ErrorMessage = $"Widget '{id}' is not currently visible.", WidgetId = id };

    private static DevWidgetInvokeResult Disabled(string id) =>
        new DevWidgetInvokeResult { Ok = false, HttpStatus = 409, ErrorCode = DevApiErrorCodes.WidgetDisabled, ErrorMessage = $"Widget '{id}' is currently disabled.", WidgetId = id };

    private static DevWidgetInvokeResult Err(int status, string code, string msg) =>
        new DevWidgetInvokeResult { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = msg };
}
#endif
