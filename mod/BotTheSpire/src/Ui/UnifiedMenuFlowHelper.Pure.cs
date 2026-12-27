using System;
using System.Collections.Generic;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>Native STS2 start-run screens supported by the unified BotTheSpire menu flow.</summary>
public enum UnifiedLobbyScreenKind
{
    /// <summary><c>NCharacterSelectScreen</c> (Standard runs; v0.111.1 / v0.114.0 / v0.115.0).</summary>
    CharacterSelect = 0,

    /// <summary><c>NDreadScreen</c> (<c>GameMode.Dread</c>; v0.114.0 / v0.115.0).</summary>
    Dread = 1,

    /// <summary><c>NCustomRunScreen</c> (Custom modifiers + seed; v0.111.1 / v0.114.0 / v0.115.0).</summary>
    Custom = 2,
}

/// <summary>Coarse net role of a start-run lobby for unified panel routing.</summary>
public enum UnifiedLobbyNetRole
{
    Singleplayer = 0,
    Host = 1,
    Client = 2,
}

/// <summary>How <see cref="NativeLobbyBotPanel"/> presents itself on a bound start-run screen.</summary>
public enum UnifiedPanelBinding
{
    /// <summary>Hidden (clients never own bots; Dread/Custom do not show Spire Dojo badge).</summary>
    None = 0,

    /// <summary>Multiplayer Host inline AI Squad panel (Standard, Dread, and Custom).</summary>
    MultiplayerHost = 1,

    /// <summary>Compact Singleplayer <c>AI Teammates (0/3)</c> drawer with <c>+ Add Bot</c> (0 bots = pure vanilla 1P).</summary>
    SoloDrawer = 2,

    /// <summary>Expanded Singleplayer AI Squad panel (1–3 staged bots, or opened via <c>SoloWithBots</c>).</summary>
    SoloExpanded = 3,

    /// <summary>Compact top-right Spire Dojo badge only (Standard 1P Character Select opened from Spire Dojo).</summary>
    DojoBadge = 4,
}

/// <summary>Where Embark routes a Singleplayer lobby across Standard, Dread, and Custom screens.</summary>
public enum SinglePlayerLaunchTarget
{
    /// <summary>0 staged bots and not Spire Dojo — untouched vanilla STS2 singleplayer launch.</summary>
    Vanilla = 0,

    /// <summary>1–3 staged AI teammates — launches <c>AiPartyRun</c> preserving character, ascension, seed, mode, and modifiers.</summary>
    AiParty = 1,

    /// <summary>Spire Dojo 1P coaching run — launches isolated <c>SpireDojoRun</c>.</summary>
    SpireDojo = 2,
}

/// <summary>
/// Pure-C# routing, slot-budget, label, and obstacle-aware placement helpers for the unified
/// Singleplayer / Multiplayer / Spire Dojo menu flow (#10).
/// Zero Godot or MegaCrit dependencies — linked directly into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class UnifiedMenuFlowHelper
{
    /// <summary>Clean Main Menu entry label matching vanilla STS2's button typography (plain ASCII, zero emoji).</summary>
    public const string MainMenuDojoLabel = "BTS Dojo";

    /// <summary>Concise secondary label for keyboard/options discoverability.</summary>
    public const string MainMenuOptionsLabel = "⚙ Bot Options";

    /// <summary>Maximum party size supported across STS2 co-op lobbies.</summary>
    public const int MaxPartySize = 4;

    /// <summary>Maximum virtual AI teammates allowed alongside human players.</summary>
    public const int MaxBots = 3;

    /// <summary>True when the Main Menu should display the dedicated Spire Dojo entry.</summary>
    public static bool ShouldShowMainMenuDojoButton() => true;

    /// <summary>
    /// Computes the Godot 4 <c>Node.MoveChild(dojoBtn, targetIndex)</c> destination index so
    /// <c>"BTS Dojo"</c> sits directly between <c>"Multiplayer"</c> and <c>"Timeline"</c>
    /// regardless of whether <c>Continue</c> / <c>Abandon Run</c> are present.
    /// Correctly accounts for sibling index shifting when <paramref name="currentDojoIndex"/> is
    /// before vs. after the anchor button.
    /// </summary>
    public static int ComputeDojoButtonTargetIndex(
        int currentDojoIndex,
        int multiplayerIndex,
        int timelineIndex,
        int singleplayerIndex,
        int childCount)
    {
        if (childCount <= 1)
        {
            return 0;
        }

        int maxIdx = childCount - 1;
        int rawTarget;
        if (multiplayerIndex >= 0)
        {
            // Place immediately after Multiplayer (which puts it directly before Timeline in vanilla order).
            rawTarget = currentDojoIndex >= 0 && currentDojoIndex < multiplayerIndex
                ? multiplayerIndex
                : multiplayerIndex + 1;
        }
        else if (timelineIndex >= 0)
        {
            // Fallback: place immediately before Timeline if Multiplayer is unavailable.
            rawTarget = currentDojoIndex >= 0 && currentDojoIndex < timelineIndex
                ? timelineIndex - 1
                : timelineIndex;
        }
        else if (singleplayerIndex >= 0)
        {
            // Fallback: place immediately after Singleplayer if neither anchor exists.
            rawTarget = currentDojoIndex >= 0 && currentDojoIndex < singleplayerIndex
                ? singleplayerIndex
                : singleplayerIndex + 1;
        }
        else
        {
            rawTarget = 0;
        }

        return Math.Clamp(rawTarget, 0, maxIdx);
    }

    /// <summary>
    /// False in the unified menu: vanilla Singleplayer and Multiplayer are the single homes for
    /// solo+bots and friends+bots runs, so the hub must never present duplicate competing launchers.
    /// </summary>
    public static bool ShouldShowDuplicateHubLaunchers() => false;

    /// <summary>
    /// True for every Multiplayer Host screen where inline AI bots are supported
    /// (Standard <c>NCharacterSelectScreen</c>, Dread <c>NDreadScreen</c>, and Custom <c>NCustomRunScreen</c>).
    /// </summary>
    public static bool IsMultiplayerHostModeSupported(UnifiedLobbyScreenKind screen) =>
        screen == UnifiedLobbyScreenKind.CharacterSelect
        || screen == UnifiedLobbyScreenKind.Dread
        || screen == UnifiedLobbyScreenKind.Custom;

    /// <summary>
    /// Maximum number of AI bots that can occupy a lobby given the current human count and lobby cap.
    /// Guarantees <c>humans + bots &lt;= min(maxPlayers, 4)</c> and <c>bots &lt;= 3</c>.
    /// </summary>
    public static int MaxBotsAllowed(int currentHumans, int maxPlayers = MaxPartySize)
    {
        int cap = Math.Clamp(maxPlayers, 1, MaxPartySize);
        int humans = Math.Max(0, currentHumans);
        return Math.Clamp(cap - humans, 0, MaxBots);
    }

    /// <summary>True when another AI bot slot may be added to the lobby right now.</summary>
    public static bool CanAddBotToLobby(int currentHumans, int currentBots, int maxPlayers = MaxPartySize, bool isLocked = false)
    {
        if (isLocked) return false;
        int cap = Math.Clamp(maxPlayers, 1, MaxPartySize);
        int humans = Math.Max(0, currentHumans);
        int bots = Math.Max(0, currentBots);
        return bots < MaxBots && bots < MaxBotsAllowed(humans, cap) && (humans + bots) < cap;
    }

    /// <summary>
    /// Decides how <see cref="NativeLobbyBotPanel"/> mounts on a start-run screen in the unified flow:
    /// <list type="bullet">
    /// <item>Clients never own or render the bot panel.</item>
    /// <item>Hosts always get <see cref="UnifiedPanelBinding.MultiplayerHost"/> on Standard, Dread, and Custom — even from vanilla Multiplayer.</item>
    /// <item>Singleplayer opened via Spire Dojo shows <see cref="UnifiedPanelBinding.DojoBadge"/> on Standard Character Select only.</item>
    /// <item>Singleplayer opened via vanilla Singleplayer starts as a compact <see cref="UnifiedPanelBinding.SoloDrawer"/> (0 bots = pure vanilla), expanding automatically once a bot is added.</item>
    /// <item>Singleplayer opened via <c>SoloWithBots</c> (QA / programmatic entry) starts expanded.</item>
    /// </list>
    /// </summary>
    public static UnifiedPanelBinding ResolveUnifiedPanelBinding(
        UnifiedLobbyScreenKind screen,
        UnifiedLobbyNetRole role,
        LobbyEntryMode entry,
        int stagedSoloBotCount = 0)
    {
        switch (role)
        {
            case UnifiedLobbyNetRole.Client:
                return UnifiedPanelBinding.None;

            case UnifiedLobbyNetRole.Host:
                return IsMultiplayerHostModeSupported(screen)
                    ? UnifiedPanelBinding.MultiplayerHost
                    : UnifiedPanelBinding.None;

            case UnifiedLobbyNetRole.Singleplayer:
                if (entry == LobbyEntryMode.SpireDojoSolo)
                {
                    return screen == UnifiedLobbyScreenKind.CharacterSelect
                        ? UnifiedPanelBinding.DojoBadge
                        : UnifiedPanelBinding.None;
                }
                if (entry == LobbyEntryMode.SoloWithBots || stagedSoloBotCount > 0)
                {
                    return UnifiedPanelBinding.SoloExpanded;
                }
                return UnifiedPanelBinding.SoloDrawer;

            default:
                return UnifiedPanelBinding.None;
        }
    }

    /// <summary>True when a Singleplayer screen should render the compact 1-row <c>AI Teammates (0/3)</c> drawer.</summary>
    public static bool ShouldRenderCompactSoloDrawer(LobbyEntryMode entry, int stagedSoloBotCount) =>
        entry != LobbyEntryMode.SpireDojoSolo
        && entry != LobbyEntryMode.SoloWithBots
        && stagedSoloBotCount <= 0;

    /// <summary>
    /// Routes Embark on a Singleplayer screen (Standard, Dread, or Custom).
    /// Any staged AI bot (&gt;= 1) launches <see cref="SinglePlayerLaunchTarget.AiParty"/>;
    /// 0 bots launches untouched <see cref="SinglePlayerLaunchTarget.Vanilla"/> (except Spire Dojo on Standard Character Select).
    /// </summary>
    public static SinglePlayerLaunchTarget ResolveSinglePlayerLaunch(
        LobbyEntryMode entry,
        UnifiedLobbyScreenKind screen,
        int stagedSoloBotCount)
    {
        if (stagedSoloBotCount > 0)
        {
            return SinglePlayerLaunchTarget.AiParty;
        }
        if (entry == LobbyEntryMode.SpireDojoSolo && screen == UnifiedLobbyScreenKind.CharacterSelect)
        {
            return SinglePlayerLaunchTarget.SpireDojo;
        }
        return SinglePlayerLaunchTarget.Vanilla;
    }

    /// <summary>
    /// Resolves the custom run seed from the visible text box or the underlying lobby seed.
    /// Returns an empty string when neither is set so <c>AiPartyRun</c> generates a fresh random seed.
    /// </summary>
    public static string ResolveEffectiveSeed(string? inputSeed, string? lobbySeed)
    {
        if (!string.IsNullOrWhiteSpace(inputSeed)) return inputSeed.Trim();
        if (!string.IsNullOrWhiteSpace(lobbySeed)) return lobbySeed.Trim();
        return "";
    }

    /// <summary>Builds the compact drawer header text for 0-bot Singleplayer staging.</summary>
    public static string BuildCompactDrawerLabel(int botCount)
    {
        int clamped = Math.Clamp(botCount, 0, MaxBots);
        return $"🤖 AI Teammates ({clamped}/{MaxBots})";
    }

    /// <summary>Builds a concise subtitle for Custom Mode lobbies (Solo or Multiplayer Host).</summary>
    public static string BuildCustomSubtitle(
        bool isMultiplayer,
        int humans,
        int bots,
        int modifierCount,
        string? gameModeName = null)
    {
        int h = Math.Max(0, humans);
        int b = Math.Max(0, bots);
        int m = Math.Max(0, modifierCount);
        string modPart = m == 1 ? "1 mod" : $"{m} mods";
        string modePrefix = DreadModeLobbyHelper.IsDreadGameMode(gameModeName)
            ? $"☠ Custom Dread · A{DreadModeLobbyHelper.DreadAscension}"
            : (!string.IsNullOrWhiteSpace(gameModeName)
                && !string.Equals(gameModeName.Trim(), "Standard", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(gameModeName.Trim(), "Custom", StringComparison.OrdinalIgnoreCase)
                ? $"⚙ Custom {gameModeName.Trim()}"
                : "⚙ Custom");
        string seats = $"{h} Human · {b} AI Teammate{(b == 1 ? "" : "s")}";
        _ = isMultiplayer; // reserved for future host/solo phrasing differentiation
        return $"{modePrefix} · {modPart} · {seats}";
    }

    /// <summary>
    /// Chooses an obstacle-free <c>(X, Y)</c> top-left position for the AI Squad panel on screens with
    /// right-hand sidebars such as <c>NCustomRunScreen</c>'s modifiers list.
    ///
    /// Search order:
    /// <list type="number">
    /// <item>Preferred top-right column (<c>viewportW - panelW - margin</c>), sliding downward past column obstacles via <see cref="DreadModeLobbyHelper.ResolvePanelTopY"/>.</item>
    /// <item>Shifted immediately left of any obstacle overlapping the right column (<c>obs.X - panelW - gap</c>).</item>
    /// <item>Top-left column (<c>margin</c>), sliding downward past left-column obstacles.</item>
    /// </list>
    /// Returns the first collision-free slot that stays inside the viewport and above <paramref name="bottomReserve"/>,
    /// otherwise the slot with minimal total overlap (ties favor earlier preference, then higher Y).
    /// </summary>
    public static (float X, float Y) ResolvePanelPositionAvoidingObstacles(
        float panelW,
        float panelH,
        IReadOnlyList<LobbyUiRect>? obstacles,
        float viewportW,
        float viewportH,
        float margin,
        float gap,
        float bottomReserve,
        float maxObstacleViewportFraction = 0.45f)
    {
        float safeMargin = Math.Max(0f, margin);
        float safeGap = Math.Max(0f, gap);
        float rightX = Math.Max(safeMargin, viewportW - Math.Max(1f, panelW) - safeMargin);
        float topY = safeMargin;

        if (obstacles == null || obstacles.Count == 0 || panelW <= 0.5f || panelH <= 0.5f)
        {
            return (rightX, topY);
        }

        float vpArea = Math.Max(1f, viewportW) * Math.Max(1f, viewportH);
        LobbyUiRect viewport = new LobbyUiRect(0f, 0f, Math.Max(1f, viewportW), Math.Max(1f, viewportH));
        List<LobbyUiRect> obs = new List<LobbyUiRect>(obstacles.Count);
        for (int i = 0; i < obstacles.Count; i++)
        {
            LobbyUiRect o = obstacles[i];
            if (o.IsEmpty) continue;
            if (o.Area > vpArea * maxObstacleViewportFraction) continue;
            if (o.OverlapArea(viewport) <= 0f) continue;
            obs.Add(o);
        }
        if (obs.Count == 0)
        {
            return (rightX, topY);
        }

        float maxX = Math.Max(safeMargin, viewportW - panelW - safeMargin);
        float maxBottom = Math.Max(topY + panelH, viewportH - Math.Max(0f, bottomReserve));

        List<float> candidateXs = new List<float>(obs.Count + 2) { rightX };
        List<float> leftShifts = new List<float>(obs.Count);
        for (int i = 0; i < obs.Count; i++)
        {
            if (obs[i].OverlapsColumn(rightX, rightX + panelW))
            {
                float shiftedX = obs[i].X - panelW - safeGap;
                if (shiftedX >= safeMargin && shiftedX <= maxX)
                {
                    leftShifts.Add(shiftedX);
                }
            }
        }
        // Prefer staying as far right as possible while still clearing the sidebar.
        leftShifts.Sort((a, b) => b.CompareTo(a));
        for (int i = 0; i < leftShifts.Count; i++)
        {
            AddUniqueX(candidateXs, leftShifts[i]);
        }
        AddUniqueX(candidateXs, safeMargin);

        (float X, float Y) best = (rightX, topY);
        double bestScore = double.MaxValue;

        for (int xi = 0; xi < candidateXs.Count; xi++)
        {
            float x = candidateXs[xi];
            float y = DreadModeLobbyHelper.ResolvePanelTopY(
                new LobbyUiRect(x, topY, panelW, panelH),
                obs,
                viewportW,
                viewportH,
                safeMargin,
                safeGap,
                bottomReserve,
                maxObstacleViewportFraction);
            LobbyUiRect placed = new LobbyUiRect(x, y, panelW, panelH);
            float overlap = 0f;
            for (int i = 0; i < obs.Count; i++)
            {
                overlap += placed.OverlapArea(obs[i]);
            }
            bool fits = placed.Bottom <= maxBottom + 0.5f && placed.Right <= viewportW - safeMargin + 0.5f && placed.X >= safeMargin - 0.5f;
            if (overlap <= 0f && fits)
            {
                return (x, y);
            }

            // Slightly penalize later columns so ties stay closer to the canonical top-right corner.
            double penalty = xi * 0.5;
            double score = fits ? (overlap + penalty) : (1e12 + (double)(placed.Bottom - maxBottom) + overlap + penalty);
            if (score < bestScore - 0.01)
            {
                bestScore = score;
                best = (x, y);
            }
        }

        return best;
    }

    private static void AddUniqueX(List<float> xs, float candidate)
    {
        for (int i = 0; i < xs.Count; i++)
        {
            if (Math.Abs(xs[i] - candidate) < 2f) return;
        }
        xs.Add(candidate);
    }
}
