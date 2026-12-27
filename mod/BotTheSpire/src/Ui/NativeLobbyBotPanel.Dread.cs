using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using BotTheSpire.Net;
#if !STS2_V0111
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
#endif

namespace BotTheSpire.Ui;

/// <summary>
/// Dread Mode (<c>NDreadScreen</c>, sts2 v0.114.0+) bindings for the AI Squad panel.
/// <c>_dreadScreen</c> is typed as <see cref="Control"/> so v0.111.1 (no Dread Mode) compiles; every NDreadScreen access
/// is behind <c>#if !STS2_V0111</c>.
/// </summary>
public sealed partial class NativeLobbyBotPanel
{
    // Squad carried across a Solo Standard ⇄ Dread switch (names / quirks / personalities survive the screen swap).
    private List<SoloStagedBot>? _carriedSoloBots;

    // ---- Bound-screen accessors shared by Character Select and Dread ----

    /// <summary>The live start-run screen (Character Select, Dread, or Custom) this panel is bound to, or null.</summary>
    private Control? BoundStartScreen()
    {
        if (_startScreen != null && GodotObject.IsInstanceValid(_startScreen)) return _startScreen;
        if (_dreadScreen != null && GodotObject.IsInstanceValid(_dreadScreen)) return _dreadScreen;
        if (_customScreen != null && GodotObject.IsInstanceValid(_customScreen)) return _customScreen;
        return null;
    }

    /// <summary>The bound screen's current <see cref="StartRunLobby"/> (re-read every tick to detect lobby swaps).</summary>
    private StartRunLobby? BoundScreenLobby()
    {
        if (_startScreen != null && GodotObject.IsInstanceValid(_startScreen)) return _startScreen._lobby;
#if !STS2_V0111
        if (_dreadScreen is NDreadScreen ds && GodotObject.IsInstanceValid(ds)) return ds._lobby;
#endif
        if (_customScreen != null && GodotObject.IsInstanceValid(_customScreen)) return _customScreen._lobby;
        return null;
    }

    private bool IsDreadBound() =>
        _dreadScreen != null && GodotObject.IsInstanceValid(_dreadScreen);

    private string? DreadSelectedCharacterEntry()
    {
#if !STS2_V0111
        if (_dreadScreen is NDreadScreen ds && GodotObject.IsInstanceValid(ds))
        {
            return ds._selectedButton?.Character?.Id.Entry;
        }
#endif
        return null;
    }

    /// <summary>Human seat character for the panel (seat colors, signatures, default bot picks). Never null.</summary>
    private string BoundHumanCharacterEntry()
    {
        if (IsDreadBound())
        {
            return DreadModeLobbyHelper.ResolveHumanCharacterEntry(
                _startLobby?.LocalPlayer.character?.Id.Entry,
                DreadSelectedCharacterEntry(),
                _cfg.HumanCharacter);
        }
        if (IsCustomBound())
        {
            return DreadModeLobbyHelper.ResolveHumanCharacterEntry(
                _startLobby?.LocalPlayer.character?.Id.Entry,
                _customScreen?._selectedButton?.Character?.Id.Entry,
                _cfg.HumanCharacter);
        }
        return _startScreen?._selectedButton?.Character?.Id.Entry
            ?? _startLobby?.LocalPlayer.character?.Id.Entry
            ?? _cfg.HumanCharacter;
    }

    private string? BoundHumanCharacterEntryOrNull()
    {
        if (IsDreadBound())
        {
            string? lobbyEntry = _startLobby?.LocalPlayer.character?.Id.Entry;
            if (DreadModeLobbyHelper.IsConcreteCharacterEntry(lobbyEntry)) return lobbyEntry;
            string? sel = DreadSelectedCharacterEntry();
            return DreadModeLobbyHelper.IsConcreteCharacterEntry(sel) ? sel : null;
        }
        if (IsCustomBound())
        {
            string? lobbyEntry = _startLobby?.LocalPlayer.character?.Id.Entry;
            if (DreadModeLobbyHelper.IsConcreteCharacterEntry(lobbyEntry)) return lobbyEntry;
            string? sel = _customScreen?._selectedButton?.Character?.Id.Entry;
            return DreadModeLobbyHelper.IsConcreteCharacterEntry(sel) ? sel : null;
        }
        return _startScreen?._selectedButton?.Character?.Id.Entry
            ?? _startLobby?.LocalPlayer.character?.Id.Entry;
    }

    // ---- Binding entry points (called from HybridHostBridge.Dread.cs) ----

    internal void BindDreadStartLobby(Control dreadScreen, StartRunLobby lobby, NetHostGameService host)
    {
        BindStartLobbyCore(null, dreadScreen, null, lobby, host);
    }

    internal void BindDreadSoloLobby(Control dreadScreen, StartRunLobby lobby, bool preserveExistingBots = false)
    {
        BindSoloLobbyCore(null, dreadScreen, null, lobby, preserveExistingBots);
    }

    // ---- Dread overlays (first-open disclaimer / win-streak chain animation) ----

    /// <summary>Hides the panel (keeping the binding) while Dread's own modal or chain animation owns the screen.</summary>
    private bool HideForDreadOverlay()
    {
        if (!IsDreadBound()) return false;
        bool disclaimerOpen = false;
        bool chainAnimating = false;
#if !STS2_V0111
        try
        {
            if (_dreadScreen is NDreadScreen ds)
            {
                chainAnimating = ds._doingChainAnimation;
                foreach (Node child in ds.GetChildren())
                {
                    if (child is NDreadInfoDisclaimer && GodotObject.IsInstanceValid(child))
                    {
                        disclaimerOpen = true;
                        break;
                    }
                }
            }
        }
        catch { }
#endif
        if (!DreadModeLobbyHelper.ShouldHidePanelForDreadOverlay(disclaimerOpen, chainAnimating)) return false;

        if (GodotObject.IsInstanceValid(_panel) && _panel.Visible)
        {
            _panel.Visible = false;
            CloseAllPopovers();
        }
        if (GodotObject.IsInstanceValid(_dojoBadge)) _dojoBadge.Visible = false;
        _lastStateSig = "";
        return true;
    }

    // ---- Obstacle-aware placement on NDreadScreen ----

    private float ResolveDreadPanelTopY(Vector2 pos, Vector2 size, Vector2 vp, float margin, float bottomReserve)
    {
        List<LobbyUiRect> obstacles = new List<LobbyUiRect>(12);
#if !STS2_V0111
        try
        {
            if (_dreadScreen is NDreadScreen ds && GodotObject.IsInstanceValid(ds))
            {
                AddObstacle(obstacles, ds._dreadInfoButton);
                AddObstacle(obstacles, ds._chainVisualization);
                AddObstacle(obstacles, ds._scoreContainer);
                AddObstacle(obstacles, ds._nameText);
                AddObstacle(obstacles, ds._startRotationTickbox);
                AddObstacle(obstacles, ds._startRotationLabel);
                AddObstacle(obstacles, ds._remotePlayerContainer);
                AddObstacle(obstacles, ds._readyAndWaitingContainer);
                AddObstacle(obstacles, ds._underConstruction);
                AddObstacle(obstacles, ds._charButtonContainer);
                AddObstacle(obstacles, ds._embarkButton);
                AddObstacle(obstacles, ds._backButton);
                AddObstacle(obstacles, ds._unreadyButton);
            }
        }
        catch { }
#endif
        float gap = Math.Max(6f, (float)Math.Round(10f * _uiScale));
        return DreadModeLobbyHelper.ResolvePanelTopY(
            new LobbyUiRect(pos.X, pos.Y, size.X, size.Y),
            obstacles,
            vp.X,
            vp.Y,
            margin,
            gap,
            bottomReserve);
    }

    // Takes Node (not Control) so it stays shape-agnostic across sts2 builds; non-Control nodes are ignored.
    private static void AddObstacle(List<LobbyUiRect> into, Node? n)
    {
        if (n is not Control c || !GodotObject.IsInstanceValid(c) || !c.IsVisibleInTree()) return;
        Rect2 r = Sts2Theme.GetScreenRect(c);
        into.Add(new LobbyUiRect(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y));
    }

    // ---- Solo + AI Squad: Standard ⇄ Dread switch ----

    private bool ShouldOfferSoloModeSwitch() =>
        _mode == LobbyMode.SoloStaging
        && !IsCustomBound()
        && DreadModeLobbyHelper.ShouldOfferSoloDreadSwitch(
            HybridHostBridge.BuildSupportsDread,
            IsDreadBound() || HybridHostBridge.IsDreadEpochRevealed(),
            ActiveEntryMode,
            _launchingSoloRun);

    private bool TryRestoreCarriedSoloBots()
    {
        List<SoloStagedBot>? carried = _carriedSoloBots;
        _carriedSoloBots = null;
        if (carried == null) return false;
        _soloBots.Clear();
        _soloBots.AddRange(carried.Take(3));
        return true; // an intentionally empty carried squad stays empty (no config re-population)
    }

    private void OnSoloModeSwitchPressed()
    {
        if (_mode != LobbyMode.SoloStaging || _launchingSoloRun) return;
        if (!ShouldOfferSoloModeSwitch()) return;

        CommitPopoverNameIfFocused();
        bool toDread = !IsDreadBound();
        string human = Config.NormalizeChar(BoundHumanCharacterEntry());

        List<SoloStagedBot> carry = _soloBots.Select(b => new SoloStagedBot
        {
            CharacterEntry = b.CharacterEntry,
            DisplayName = b.DisplayName,
            CustomName = b.CustomName,
            Archetype = b.Archetype,
            Personality = b.Personality,
            Quirk = b.Quirk,
        }).ToList();

        try
        {
            if (carry.Count > 0)
            {
                // Never touches the Standard ascension preference (dread: true skips it).
                PersistSoloSquadToConfig(human, _cfg.Ascension, dread: true, stagedDisplayNames: null);
            }
            else
            {
                _cfg.HumanCharacter = human;
                _cfg.Save(_configPath);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeLobbyBotPanel] Persisting squad before mode switch failed: {e.Message}");
        }

        CloseAllPopovers();
        _carriedSoloBots = carry;
        bool ok = toDread
            ? HybridHostBridge.OpenSoloDreadWithBotsLobby()
            : HybridHostBridge.OpenSoloWithBotsLobby();
        if (!ok)
        {
            _carriedSoloBots = null;
            Log.Warn($"[NativeLobbyBotPanel] Solo mode switch to {(toDread ? "Dread" : "Standard")} failed; staying put.");
            RefreshNow();
            return;
        }
        Log.Info($"[NativeLobbyBotPanel] Switched Solo + AI Squad to {(toDread ? "DREAD (A10)" : "Standard")} with {carry.Count} staged bot(s).");
    }

    // ---- Solo + AI Squad Dread embark ----

    /// <summary>
    /// Launches the staged Solo + AI Squad as a <c>GameMode.Dread</c> A10 <see cref="AiPartyRun"/>. The human seat uses the
    /// lobby's concrete local character (Dread's rotating button resolves to the next rotation character).
    /// </summary>
    internal void LaunchStagedDreadSoloRun(Control dreadScreen)
    {
#if STS2_V0111
        Log.Warn("[NativeLobbyBotPanel] LaunchStagedDreadSoloRun ignored on v0.111.1 (no Dread Mode).");
#else
        if (dreadScreen is not NDreadScreen screen || !GodotObject.IsInstanceValid(screen)) return;
        if (_launchingSoloRun || _soloBots.Count == 0) return;

        CharacterModel? humanModel = screen._lobby?.LocalPlayer.character;
        if (humanModel == null || !DreadModeLobbyHelper.IsConcreteCharacterEntry(humanModel.Id.Entry))
        {
            humanModel = screen._selectedButton?.Character;
        }
        if (humanModel == null || !DreadModeLobbyHelper.IsConcreteCharacterEntry(humanModel.Id.Entry))
        {
            string want = Config.NormalizeChar(_cfg.HumanCharacter);
            humanModel = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals(want, StringComparison.OrdinalIgnoreCase))
                ?? ModelDb.AllCharacters.FirstOrDefault();
        }

        LaunchStagedSoloRunCore(
            screen,
            humanModel,
            DreadModeLobbyHelper.DreadAscension,
            dread: true,
            setScreenButtonsEnabled: enabled =>
            {
                if (enabled)
                {
                    screen._embarkButton?.Enable();
                    screen._backButton?.Enable();
                }
                else
                {
                    screen._embarkButton?.Disable();
                    screen._backButton?.Disable();
                }
            },
            lobbyOf: () => screen._lobby,
            cleanUpLobby: () => screen.CleanUpLobby(disconnectSession: true),
            rebind: lobby => BindDreadSoloLobby(screen, lobby, preserveExistingBots: true));
#endif
    }
}
