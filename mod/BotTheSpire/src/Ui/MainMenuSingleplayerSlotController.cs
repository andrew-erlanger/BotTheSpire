using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using Godot;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Saves;

namespace BotTheSpire.Ui;

/// <summary>
/// Godot/STS2 bridge for the unified single-slot Singleplayer <c>Continue</c> + <c>Abandon Run</c>
/// workflow on <c>NMainMenu</c> (#128). Driven by <see cref="MainMenuSingleplayerSlotHelper"/>.
///
/// Precedence invariant: whenever <c>SaveManager.Instance.HasRunSave</c> is <c>true</c>, vanilla
/// owns <c>Continue</c> / <c>Abandon Run</c> untouched (zero interference, zero data loss).
/// When no vanilla save exists and <c>saved_ai_run.json</c> exists, Mega Crit's native
/// <c>Continue</c> and <c>Abandon Run</c> buttons seamlessly resume or confirm-abandon the AI Squad save.
/// </summary>
public static class MainMenuSingleplayerSlotController
{
    private static readonly Color AiGoldDefault = new Color(0.957f, 0.871f, 0.604f, 1.0f); // #F4DE9A
    private static readonly Color AiGoldHover = new Color(1.0f, 0.969f, 0.816f, 1.0f);    // #FFF7D0
    private static readonly Color AiGoldDown = new Color(0.847f, 0.698f, 0.384f, 0.75f);

    private static NMainMenu? _capturedMenu;
    private static bool _hasCapturedContinueStyle;
    private static Color _origDefaultColor;
    private static Color _origHoverColor;
    private static Color _origDownColor;
    private static Color _origLabelSelfModulate;
    private static string _origContinueTooltip = "";
    private static string _origAbandonTooltip = "";

    private static string _cachedFileKey = "";
    private static bool _cachedHasVanillaSave;
    private static ReadSaveResult<SerializableRun>? _cachedRunResult;
    private static AiSavedRunSummary? _cachedSummary;
    private static MainMenuSingleplayerSlotState _activeState =
        MainMenuSingleplayerSlotHelper.ResolveSlot(hasVanillaSave: false, hasAiPartySave: false, 1, 1, 2);
    private static bool _continuingAiRun;

    public static MainMenuSingleplayerSlotMode ActiveSlotMode => _activeState.Mode;
    public static MainMenuSingleplayerSlotState ActiveSlotState => _activeState;

    /// <summary>
    /// Refreshes the Main Menu single-slot Singleplayer buttons to reflect live vanilla and
    /// <c>saved_ai_run.json</c> state. Safe to invoke from <c>NMainMenu._Ready</c>,
    /// <c>RefreshButtons</c>, <c>OnSubmenuStackChanged</c>, and after confirming Abandon.
    /// </summary>
    public static void ApplySlot(NMainMenu? mainMenu, bool forceRefresh = false)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu))
        {
            return;
        }

        try
        {
            NMainMenuTextButton? sp = mainMenu._singleplayerButton;
            NMainMenuTextButton? cont = mainMenu._continueButton;
            NMainMenuTextButton? abandon = mainMenu._abandonRunButton;
            if (sp == null || cont == null || abandon == null
                || !GodotObject.IsInstanceValid(sp)
                || !GodotObject.IsInstanceValid(cont)
                || !GodotObject.IsInstanceValid(abandon))
            {
                return;
            }

            CaptureVanillaStylesOnce(mainMenu, cont, abandon);

            bool hasVanilla = SaveManager.Instance?.HasRunSave == true;
            if (hasVanilla)
            {
                _cachedHasVanillaSave = true;
                _activeState = MainMenuSingleplayerSlotHelper.ResolveSlot(
                    hasVanillaSave: true,
                    hasAiPartySave: false,
                    aiAct: 1,
                    aiFloor: 1,
                    aiPartySize: 2);
                RestoreContinueAndAbandonStyle(cont, abandon);
                return;
            }

            RefreshAiSaveCacheIfNeeded(forceRefresh);
            _cachedHasVanillaSave = false;

            AiSavedRunSummary? sum = _cachedSummary;
            _activeState = MainMenuSingleplayerSlotHelper.ResolveSlot(
                hasVanillaSave: false,
                hasAiPartySave: sum != null,
                aiAct: sum?.Act ?? 1,
                aiFloor: sum?.Floor ?? 1,
                aiPartySize: sum?.SeatCount ?? 2,
                aiAscension: sum?.Ascension ?? 0,
                aiIsDread: sum?.IsDread ?? false,
                aiLineup: sum?.LineupSummary);

            if (_activeState.Mode == MainMenuSingleplayerSlotMode.AiSquadContinue)
            {
                sp.Visible = false;
                sp.Disable();

                cont.Visible = true;
                if (!_continuingAiRun)
                {
                    cont.Enable();
                }
                cont._defaultColor = AiGoldDefault;
                cont._hoveredColor = AiGoldHover;
                cont._downColor = AiGoldDown;
                cont.TooltipText = _activeState.ContinueTooltip;
                if (cont.label != null && GodotObject.IsInstanceValid(cont.label) && !cont.HasFocus())
                {
                    cont.label.SelfModulate = AiGoldDefault;
                }

                abandon.Visible = true;
                abandon.Enable();
                abandon.TooltipText = _activeState.AbandonTooltip;

                WireVisibleVerticalNeighbors(sp.GetParent());
            }
            else
            {
                RestoreContinueAndAbandonStyle(cont, abandon);
                cont.Visible = false;
                cont.Disable();
                abandon.Visible = false;
                abandon.Disable();
                sp.Visible = true;
                sp.Enable();

                if (mainMenu._runInfo != null && GodotObject.IsInstanceValid(mainMenu._runInfo))
                {
                    try { mainMenu._runInfo.AnimHide(); } catch { }
                }

                WireVisibleVerticalNeighbors(sp.GetParent());
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[MainMenuSlot] ApplySlot failed: {e.Message}");
        }
    }

    /// <summary>
    /// Cheap polling check called from <c>NativeMainMenuButton.VerifyTopOrder</c>: only re-reads
    /// <c>saved_ai_run.json</c> when vanilla save state or file mtime/length actually changes.
    /// </summary>
    public static void RefreshIfFileChanged(NMainMenu? mainMenu)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu)) return;
        bool hasVanilla = SaveManager.Instance?.HasRunSave == true;
        if (hasVanilla != _cachedHasVanillaSave)
        {
            ApplySlot(mainMenu, forceRefresh: true);
            return;
        }
        if (hasVanilla)
        {
            return;
        }
        string key = ReadAiSaveFileKey();
        if (!string.Equals(key, _cachedFileKey, StringComparison.Ordinal))
        {
            ApplySlot(mainMenu, forceRefresh: true);
        }
    }

    /// <summary>
    /// Harmony prefix hook for <c>NMainMenu.OnContinueButtonPressed</c>.
    /// Returns <c>true</c> to skip vanilla ONLY when <c>AiSquadContinue</c> is active and no vanilla save exists.
    /// </summary>
    public static bool TryInterceptContinue(NMainMenu? mainMenu)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu)) return false;
        ApplySlot(mainMenu, forceRefresh: true);
        if (!_activeState.InterceptContinueAndAbandon)
        {
            return false;
        }
        if (_continuingAiRun)
        {
            return true;
        }

        _continuingAiRun = true;
        try
        {
            if (mainMenu._continueButton != null && GodotObject.IsInstanceValid(mainMenu._continueButton))
            {
                mainMenu._continueButton.Disable();
            }
        }
        catch { }

        _ = ContinueAiRunAsync(mainMenu);
        return true;
    }

    /// <summary>
    /// Harmony prefix hook for <c>NMainMenu.OnAbandonRunButtonPressed</c>.
    /// Returns <c>true</c> to skip vanilla ONLY when <c>AiSquadContinue</c> is active and no vanilla save exists.
    /// </summary>
    public static bool TryInterceptAbandon(NMainMenu? mainMenu)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu)) return false;
        ApplySlot(mainMenu, forceRefresh: true);
        if (!_activeState.InterceptContinueAndAbandon)
        {
            return false;
        }

        if (Entry.AiAbandonConfirmModal != null)
        {
            Entry.AiAbandonConfirmModal.Open(mainMenu, _activeState, () => ConfirmAbandonAiRun(mainMenu));
            return true;
        }

        Log.Warn("[MainMenuSlot] AiSquadAbandonConfirmModal unavailable; refusing destructive unconfirmed delete.");
        return true;
    }

    /// <summary>
    /// Harmony postfix hook for <c>NMainMenu.MainMenuButtonFocused</c>: populates native
    /// <c>NContinueRunInfo</c> with the AI Squad save preview when hovering <c>Continue</c>.
    /// </summary>
    public static void RefreshAiRunInfoOnFocus(NMainMenu? mainMenu, NMainMenuTextButton? button)
    {
        if (mainMenu == null || button == null
            || !GodotObject.IsInstanceValid(mainMenu)
            || !GodotObject.IsInstanceValid(button))
        {
            return;
        }
        if (_activeState.Mode != MainMenuSingleplayerSlotMode.AiSquadContinue
            || !ReferenceEquals(button, mainMenu._continueButton))
        {
            return;
        }
        if (_cachedRunResult == null || mainMenu._runInfo == null || !GodotObject.IsInstanceValid(mainMenu._runInfo))
        {
            return;
        }

        try
        {
            mainMenu._runInfo.SetResult(_cachedRunResult);
            if (mainMenu._runInfo._dateLabel != null && GodotObject.IsInstanceValid(mainMenu._runInfo._dateLabel))
            {
                string existing = mainMenu._runInfo._dateLabel.Text ?? "";
                mainMenu._runInfo._dateLabel.Text =
                    MainMenuSingleplayerSlotHelper.FormatContinueRunInfoDateText(existing, _activeState.HoverHeaderTag);
            }
            mainMenu._runInfo.AnimShow();
        }
        catch (Exception e)
        {
            Log.Warn($"[MainMenuSlot] RefreshAiRunInfoOnFocus skipped: {e.Message}");
        }
    }

    private static async Task ContinueAiRunAsync(NMainMenu mainMenu)
    {
        try
        {
            string? err = await AiPartyRun.ContinueSavedRunAsync();
            if (!string.IsNullOrEmpty(err))
            {
                Log.Warn($"[MainMenuSlot] Continue AI Squad failed: {err}");
                FilmRoomTracker.Instance.ShowSubtleToast($"Cannot continue AI Squad: {err}", durationMs: 3_200UL);
            }
        }
        catch (Exception e)
        {
            Log.Error($"[MainMenuSlot] ContinueAiRunAsync error: {e}");
            FilmRoomTracker.Instance.ShowSubtleToast($"Cannot continue AI Squad: {e.Message}", durationMs: 3_200UL);
        }
        finally
        {
            _continuingAiRun = false;
            if (GodotObject.IsInstanceValid(mainMenu) && mainMenu.IsVisibleInTree())
            {
                ApplySlot(mainMenu, forceRefresh: true);
            }
        }
    }

    private static void ConfirmAbandonAiRun(NMainMenu mainMenu)
    {
        try
        {
            AiPartyRun.DeleteSavedRun();
            _cachedFileKey = "";
            _cachedRunResult = null;
            _cachedSummary = null;

            NativeMainMenuButton.UpdateSavedRunLabel(null);

            if (GodotObject.IsInstanceValid(mainMenu))
            {
                mainMenu.RefreshButtons();
                ApplySlot(mainMenu, forceRefresh: true);
            }

            FilmRoomTracker.Instance.ShowSubtleToast(
                "AI Squad run abandoned",
                durationMs: 2_600UL);
            Log.Info("[MainMenuSlot] Abandoned saved_ai_run.json via native Main Menu Abandon Run modal.");
        }
        catch (Exception e)
        {
            Log.Warn($"[MainMenuSlot] ConfirmAbandonAiRun failed: {e.Message}");
        }
    }

    private static void CaptureVanillaStylesOnce(
        NMainMenu mainMenu,
        NMainMenuTextButton cont,
        NMainMenuTextButton abandon)
    {
        if (ReferenceEquals(_capturedMenu, mainMenu) && _hasCapturedContinueStyle)
        {
            return;
        }
        _capturedMenu = mainMenu;
        _hasCapturedContinueStyle = true;
        _origDefaultColor = cont._defaultColor;
        _origHoverColor = cont._hoveredColor;
        _origDownColor = cont._downColor;
        _origLabelSelfModulate = cont.label != null && GodotObject.IsInstanceValid(cont.label)
            ? cont.label.SelfModulate
            : Colors.White;
        _origContinueTooltip = cont.TooltipText ?? "";
        _origAbandonTooltip = abandon.TooltipText ?? "";
    }

    private static void RestoreContinueAndAbandonStyle(
        NMainMenuTextButton cont,
        NMainMenuTextButton abandon)
    {
        if (!_hasCapturedContinueStyle) return;
        cont._defaultColor = _origDefaultColor;
        cont._hoveredColor = _origHoverColor;
        cont._downColor = _origDownColor;
        if (cont.label != null && GodotObject.IsInstanceValid(cont.label) && !cont.HasFocus())
        {
            cont.label.SelfModulate = _origLabelSelfModulate;
        }
        cont.TooltipText = _origContinueTooltip;
        abandon.TooltipText = _origAbandonTooltip;
    }

    private static void RefreshAiSaveCacheIfNeeded(bool forceRefresh)
    {
        string fileKey = ReadAiSaveFileKey();
        if (!forceRefresh && string.Equals(fileKey, _cachedFileKey, StringComparison.Ordinal))
        {
            return;
        }
        _cachedFileKey = fileKey;
        if (fileKey == "MISSING")
        {
            _cachedRunResult = null;
            _cachedSummary = null;
            return;
        }

        ReadSaveResult<SerializableRun>? res = AiPartyRun.TryReadSavedRunResult();
        _cachedRunResult = res;
        if (res?.SaveData == null)
        {
            _cachedSummary = null;
            return;
        }

        SerializableRun sr = res.SaveData;
        int floor = AiPartyRun.DisplayFloorOf(sr);
        string lineup = string.Join(" · ", sr.Players.Select(p => Config.FormatCharTitle(p.CharacterId?.Entry)));
        _cachedSummary = new AiSavedRunSummary
        {
            Act = sr.CurrentActIndex + 1,
            Floor = Math.Max(1, floor),
            Ascension = sr.Ascension,
            SeatCount = sr.Players.Count,
            LineupSummary = lineup,
#if !STS2_V0111
            IsDread = DreadModeLobbyHelper.IsDreadGameMode(sr.GameMode.ToString()),
#endif
        };
    }

    private static string ReadAiSaveFileKey()
    {
        try
        {
            string path = AiPartyRun.SavedRunPath;
            if (!File.Exists(path)) return "MISSING";
            var info = new FileInfo(path);
            return $"{info.LastWriteTimeUtc.Ticks}:{info.Length}";
        }
        catch
        {
            return "MISSING";
        }
    }

    private static void WireVisibleVerticalNeighbors(Node? parent)
    {
        if (parent == null || !GodotObject.IsInstanceValid(parent)) return;
        try
        {
            List<Control> visibleItems = new List<Control>(10);
            int count = parent.GetChildCount();
            for (int i = 0; i < count; i++)
            {
                if (parent.GetChild(i) is not Control ctrl || !GodotObject.IsInstanceValid(ctrl)) continue;
                if (!ctrl.Visible || ctrl.FocusMode == Control.FocusModeEnum.None) continue;
                if (ctrl is NClickableControl clickable && !clickable.IsEnabled && !clickable.AllowFocusWhileDisabled) continue;
                visibleItems.Add(ctrl);
            }

            for (int i = 0; i < visibleItems.Count; i++)
            {
                Control cur = visibleItems[i];
                cur.FocusNeighborTop = i > 0 ? cur.GetPathTo(visibleItems[i - 1]) : new NodePath("");
                cur.FocusNeighborBottom = i + 1 < visibleItems.Count ? cur.GetPathTo(visibleItems[i + 1]) : new NodePath("");
            }
        }
        catch { }
    }
}
