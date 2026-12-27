using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Custom Mode (<see cref="NCustomRunScreen"/>) bindings for <see cref="NativeLobbyBotPanel"/>
/// across STS2 v0.111.1, v0.114.0, and v0.115.0.
/// </summary>
public sealed partial class NativeLobbyBotPanel
{
    private NCustomRunScreen? _customScreen;

    private bool IsCustomBound() =>
        _customScreen != null && GodotObject.IsInstanceValid(_customScreen);

    internal void BindCustomStartLobby(NCustomRunScreen customScreen, StartRunLobby lobby, NetHostGameService host)
    {
        BindStartLobbyCore(null, null, customScreen, lobby, host);
    }

    internal void BindCustomSoloLobby(NCustomRunScreen customScreen, StartRunLobby lobby, bool preserveExistingBots = false)
    {
        BindSoloLobbyCore(null, null, customScreen, lobby, preserveExistingBots);
    }

    private int BoundCustomModifierCount()
    {
        if (!IsCustomBound()) return 0;
        try
        {
            if (_customScreen!._modifiersList != null && GodotObject.IsInstanceValid(_customScreen._modifiersList))
            {
                return _customScreen._modifiersList.GetModifiersTickedOn().Count;
            }
        }
        catch { }
        try
        {
            return _startLobby?.Modifiers?.Count ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private string BoundCustomGameModeName()
    {
#if STS2_V0111
        return "Custom";
#else
        try
        {
            if (IsCustomBound() && _customScreen!._gameModeDropdown != null && GodotObject.IsInstanceValid(_customScreen._gameModeDropdown))
            {
                return _customScreen._gameModeDropdown.SelectedGameMode.ToString();
            }
            if (_startLobby != null)
            {
                return _startLobby.GameMode.ToString();
            }
        }
        catch { }
        return "Standard";
#endif
    }

    private (float X, float Y) ResolveCustomPanelPosition(Vector2 size, Vector2 vp, float margin, float bottomReserve)
    {
        List<LobbyUiRect> obstacles = new List<LobbyUiRect>(16);
        try
        {
            if (_customScreen != null && GodotObject.IsInstanceValid(_customScreen))
            {
                AddObstacle(obstacles, _customScreen._modifiersList);
                AddObstacle(obstacles, _customScreen._modifiersHotkeyIcon);
#if !STS2_V0111
                AddObstacle(obstacles, _customScreen._gameModeDropdownPositioner);
                AddObstacle(obstacles, _customScreen._gameModeDropdown);
#endif
                AddObstacle(obstacles, _customScreen._seedInput);
                AddObstacle(obstacles, _customScreen._ascensionPanel);
                AddObstacle(obstacles, _customScreen._remotePlayerContainer);
                AddObstacle(obstacles, _customScreen._readyAndWaitingContainer);
                AddObstacle(obstacles, _customScreen._charButtonContainer);
                AddObstacle(obstacles, _customScreen._confirmButton);
                AddObstacle(obstacles, _customScreen._backButton);
                AddObstacle(obstacles, _customScreen._unreadyButton);
                AddObstacle(obstacles, _customScreen._randomizeButton);
            }
        }
        catch { }
        float gap = Math.Max(6f, (float)Math.Round(10f * _uiScale));
        return UnifiedMenuFlowHelper.ResolvePanelPositionAvoidingObstacles(
            size.X,
            size.Y,
            obstacles,
            vp.X,
            vp.Y,
            margin,
            gap,
            bottomReserve);
    }

    /// <summary>
    /// Launches a staged Solo + AI Squad Custom run preserving human character, ascension, seed,
    /// ticked modifiers, and (on v0.114.0+) selected custom <see cref="GameMode"/>.
    /// </summary>
    internal void LaunchStagedCustomSoloRun(NCustomRunScreen screen)
    {
        if (!GodotObject.IsInstanceValid(screen) || _launchingSoloRun || _soloBots.Count == 0) return;

        CharacterModel? humanModel = null;
        if (screen._selectedButton != null && !screen._selectedButton.IsLocked)
        {
            if (screen._selectedButton.IsRandom)
            {
                List<CharacterModel> allChars = ModelDb.AllCharacters
                    .Where(c => c != null && DreadModeLobbyHelper.IsConcreteCharacterEntry(c.Id.Entry))
                    .ToList();
                if (allChars.Count > 0)
                {
                    humanModel = allChars[new Random().Next(allChars.Count)];
                }
            }
            else
            {
                humanModel = screen._selectedButton.Character;
            }
        }
        humanModel ??= screen._lobby?.LocalPlayer.character;
        if (humanModel == null || !DreadModeLobbyHelper.IsConcreteCharacterEntry(humanModel.Id.Entry))
        {
            string want = Config.NormalizeChar(_cfg.HumanCharacter);
            humanModel = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals(want, StringComparison.OrdinalIgnoreCase))
                ?? ModelDb.AllCharacters.FirstOrDefault(c => DreadModeLobbyHelper.IsConcreteCharacterEntry(c.Id.Entry));
        }

        int asc = 0;
        try
        {
            asc = screen._ascensionPanel != null
                ? screen._ascensionPanel.Ascension
                : (screen._lobby?.Ascension ?? _cfg.Ascension);
        }
        catch
        {
            asc = screen._lobby?.Ascension ?? _cfg.Ascension;
        }

        string effectiveSeed = UnifiedMenuFlowHelper.ResolveEffectiveSeed(
            screen._seedInput != null && GodotObject.IsInstanceValid(screen._seedInput) ? screen._seedInput.Text : null,
            screen._lobby?.Seed);

        List<ModifierModel> modifiers = new List<ModifierModel>();
        try
        {
            IReadOnlyList<ModifierModel>? ticked = screen._modifiersList != null && GodotObject.IsInstanceValid(screen._modifiersList)
                ? screen._modifiersList.GetModifiersTickedOn()
                : screen._lobby?.Modifiers;
            if (ticked != null)
            {
                foreach (ModifierModel mod in ticked)
                {
                    if (mod != null)
                    {
                        modifiers.Add(ModifierModel.FromSerializable(mod.ToSerializable()));
                    }
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeLobbyBotPanel] Failed to clone custom modifiers: {e.Message}");
        }

        bool dread = false;
        GameMode? gameModeOverride = null;
#if !STS2_V0111
        try
        {
            GameMode gm = screen._gameModeDropdown != null && GodotObject.IsInstanceValid(screen._gameModeDropdown)
                ? screen._gameModeDropdown.SelectedGameMode
                : (screen._lobby?.GameMode ?? GameMode.Standard);
            if (gm == GameMode.None) gm = GameMode.Standard;
            gameModeOverride = gm;
            dread = gm == GameMode.Dread;
        }
        catch
        {
            gameModeOverride = GameMode.Standard;
        }
#else
        gameModeOverride = GameMode.Custom;
#endif
        int effAsc = DreadModeLobbyHelper.EffectiveAscension(dread, asc);

        LaunchStagedSoloRunCore(
            screen,
            humanModel,
            effAsc,
            dread: dread,
            setScreenButtonsEnabled: enabled =>
            {
                if (enabled)
                {
                    screen._confirmButton?.Enable();
                    screen._backButton?.Enable();
                }
                else
                {
                    screen._confirmButton?.Disable();
                    screen._backButton?.Disable();
                }
            },
            lobbyOf: () => screen._lobby,
            cleanUpLobby: () => screen.CleanUpLobby(disconnectSession: true),
            rebind: lobby => BindCustomSoloLobby(screen, lobby, preserveExistingBots: true),
            seedOverride: string.IsNullOrEmpty(effectiveSeed) ? null : effectiveSeed,
            modifiersOverride: modifiers,
            isCustom: true,
            gameModeOverride: gameModeOverride);
    }
}
