using System;
using System.Collections.Generic;
using BotTheSpire.Ui;

namespace BotTheSpire.Net;

/// <summary>Which native STS2 start-run screen a <c>StartRunLobby</c> belongs to.</summary>
public enum StartLobbyScreenKind
{
    /// <summary><c>NCharacterSelectScreen</c> (Standard runs; exists on v0.111.1 / v0.114.0 / v0.115.0).</summary>
    CharacterSelect = 0,

    /// <summary><c>NDreadScreen</c> (GameMode.Dread; exists on v0.114.0 / v0.115.0 only).</summary>
    Dread = 1,
}

/// <summary>Coarse net role of the start lobby, decoupled from <c>NetGameType</c> so it is testable offline.</summary>
public enum StartLobbyNetRole
{
    Singleplayer = 0,
    Host = 1,
    Client = 2,
}

/// <summary>What the AI Squad panel should bind to for a freshly initialized start lobby.</summary>
public enum StartLobbyPanelBinding
{
    /// <summary>Leave the screen 100% vanilla (no panel, no badge).</summary>
    None = 0,

    /// <summary>Host lobby: virtual AI peers 9001..9003 join the native <c>StartRunLobby</c>.</summary>
    MultiplayerHost = 1,

    /// <summary>Singleplayer lobby: bots are staged locally and launched through <c>AiPartyRun</c>.</summary>
    SoloStaging = 2,
}

/// <summary>Axis-aligned screen rectangle (pixels, top-left origin) with zero Godot dependencies.</summary>
public readonly struct LobbyUiRect
{
    public float X { get; }
    public float Y { get; }
    public float W { get; }
    public float H { get; }

    public LobbyUiRect(float x, float y, float w, float h)
    {
        X = x;
        Y = y;
        W = w;
        H = h;
    }

    public float Right => X + W;
    public float Bottom => Y + H;
    public float Area => Math.Max(0f, W) * Math.Max(0f, H);

    public bool IsEmpty => !(W > 0.5f) || !(H > 0.5f) || float.IsNaN(X) || float.IsNaN(Y);

    public float OverlapArea(LobbyUiRect o)
    {
        float ix = Math.Min(Right, o.Right) - Math.Max(X, o.X);
        float iy = Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y);
        return ix > 0f && iy > 0f ? ix * iy : 0f;
    }

    public bool OverlapsColumn(float x0, float x1) => Math.Min(Right, x1) - Math.Max(X, x0) > 0f;

    public LobbyUiRect WithY(float y) => new LobbyUiRect(X, y, W, H);
}

/// <summary>
/// Pure-C# routing / safety helpers for hosting (and solo-staging) AI bots inside STS2's Dread Mode.
///
/// Decompiled facts this encodes (sts2.dll v0.114.0 == v0.115.0 for every type below; absent on v0.111.1):
/// <list type="bullet">
/// <item><c>NMultiplayerHostSubmenu.StartHostAsync(GameMode.Dread)</c> → <c>NDreadScreen.InitializeMultiplayerAsHost(netService, 4)</c>
///   → <c>new StartRunLobby(GameMode.Dread, isCustom: false, …)</c> (a dedicated <c>NSubmenu</c>, NOT <c>NCharacterSelectScreen</c>).</item>
/// <item>Ascension is hard-locked to 10 (<c>NDreadScreen._ascension</c>); seed / modifiers / game mode are immutable in the lobby
///   (<c>SeedChanged</c> / <c>ModifiersChanged</c> / <c>GameModeChanged</c> throw <c>NotImplementedException</c>).</item>
/// <item><c>StartRunLobby.BeginRunLocally</c> THROWS if any player is still on <c>RandomCharacter</c> / <c>RotatingCharacter</c> in Dread,
///   so every bot seat must always carry a concrete character.</item>
/// <item>The host disconnects joiners lacking <c>DreadEpoch</c> (<c>NetError.DreadNotUnlocked</c>); virtual bots join with
///   <c>UnlockState.all</c> so they always pass.</item>
/// <item><c>RunState.CreateForNewRun(…, GameMode.Dread, …)</c> auto-attaches <c>DreadRunModel</c> (per-act boss Dominions +
///   Ascender's Bane after every act), so a bot-launched Dread run is rules-identical to a vanilla one.</item>
/// </list>
/// Zero Godot / MegaCrit dependencies — linked straight into <c>BotTheSpire.Tests</c>.
/// </summary>
public static class DreadModeLobbyHelper
{
    /// <summary>Dread Mode's fixed ascension (<c>NDreadScreen._ascension</c> = 10).</summary>
    public const int DreadAscension = 10;

    /// <summary>Max ascension for any non-Dread run started by BotTheSpire.</summary>
    public const int MaxStandardAscension = 10;

    /// <summary><c>GameMode.Dread.ToString()</c> — compared by name so v0.111.1 (no Dread member) compiles unchanged.</summary>
    public const string DreadGameModeName = "Dread";

    /// <summary>Lobby rich-presence / log tag used for Dread lobbies.</summary>
    public const string DreadLobbyTag = "DREAD";

    /// <summary>
    /// Decides how the AI Squad panel binds when a native start-run screen initializes its lobby.
    /// Vanilla entries (<see cref="LobbyEntryMode.None"/>) always stay untouched; Spire Dojo is Standard-only.
    /// </summary>
    public static StartLobbyPanelBinding ResolvePanelBinding(
        StartLobbyScreenKind screen,
        StartLobbyNetRole role,
        LobbyEntryMode entry)
    {
        switch (role)
        {
            case StartLobbyNetRole.Host:
                return entry == LobbyEntryMode.HostFriendsWithBots
                    && LobbyEntryPolicy.ShouldShowBotPanel(entry, isMpLoadWithBots: false)
                    ? StartLobbyPanelBinding.MultiplayerHost
                    : StartLobbyPanelBinding.None;

            case StartLobbyNetRole.Singleplayer:
                if (entry == LobbyEntryMode.SoloWithBots
                    && LobbyEntryPolicy.ShouldShowBotPanel(entry, isMpLoadWithBots: false))
                {
                    return StartLobbyPanelBinding.SoloStaging;
                }
                // Spire Dojo badge belongs to Standard Character Select only (Dojo runs are Standard 1P).
                return screen == StartLobbyScreenKind.CharacterSelect && LobbyEntryPolicy.ShouldShowDojoBadge(entry)
                    ? StartLobbyPanelBinding.SoloStaging
                    : StartLobbyPanelBinding.None;

            default:
                // Clients never own bots; they render host-synced bot names via BubbleSync + GetPlayerNameRaw.
                return StartLobbyPanelBinding.None;
        }
    }

    /// <summary>True when <paramref name="gameModeName"/> (a <c>GameMode.ToString()</c>) is Dread.</summary>
    public static bool IsDreadGameMode(string? gameModeName) =>
        string.Equals(gameModeName?.Trim(), DreadGameModeName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Ascension a BotTheSpire-launched run must use: Dread is always A10, otherwise clamp 0..10.</summary>
    public static int EffectiveAscension(bool dread, int requested) =>
        dread ? DreadAscension : Math.Clamp(requested, 0, MaxStandardAscension);

    /// <summary>
    /// True for real playable characters. Rejects empty ids and STS2's pseudo-characters
    /// (<c>RANDOM_CHARACTER</c>, <c>ROTATING_CHARACTER</c>) — the latter make Dread's <c>BeginRunLocally</c> throw.
    /// </summary>
    public static bool IsConcreteCharacterEntry(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false;
        string e = entry.Trim();
        if (e.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return false;
        return e.IndexOf("RANDOM", StringComparison.OrdinalIgnoreCase) < 0
            && e.IndexOf("ROTATING", StringComparison.OrdinalIgnoreCase) < 0;
    }

    /// <summary>
    /// Resolves the human seat's character for a solo-staged launch.
    /// Dread's rotating button stores the concrete next-rotation character on the lobby's local player, so the
    /// lobby entry wins; then the selected button; then the configured fallback (normalized upper-case).
    /// </summary>
    public static string ResolveHumanCharacterEntry(string? lobbyLocalEntry, string? selectedButtonEntry, string fallback)
    {
        if (IsConcreteCharacterEntry(lobbyLocalEntry)) return lobbyLocalEntry!.Trim().ToUpperInvariant();
        if (IsConcreteCharacterEntry(selectedButtonEntry)) return selectedButtonEntry!.Trim().ToUpperInvariant();
        return IsConcreteCharacterEntry(fallback) ? fallback.Trim().ToUpperInvariant() : "IRONCLAD";
    }

    /// <summary>
    /// Picks a concrete character for a new bot seat: first configured preference not already used, then the first
    /// unused concrete character, then any concrete character (duplicates are legal in STS2), else <c>null</c>.
    /// </summary>
    public static string? PickBotCharacter(
        IReadOnlyList<string> available,
        IEnumerable<string>? used,
        IEnumerable<string>? preferred)
    {
        if (available == null || available.Count == 0) return null;
        HashSet<string> usedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (used != null)
        {
            foreach (string u in used)
            {
                if (!string.IsNullOrWhiteSpace(u)) usedSet.Add(u.Trim());
            }
        }

        string? FindAvailable(string want)
        {
            for (int i = 0; i < available.Count; i++)
            {
                if (string.Equals(available[i], want?.Trim(), StringComparison.OrdinalIgnoreCase)) return available[i];
            }
            return null;
        }

        if (preferred != null)
        {
            foreach (string p in preferred)
            {
                if (!IsConcreteCharacterEntry(p) || usedSet.Contains(p.Trim())) continue;
                string? hit = FindAvailable(p);
                if (hit != null) return hit;
            }
        }

        string? firstConcrete = null;
        for (int i = 0; i < available.Count; i++)
        {
            string c = available[i];
            if (!IsConcreteCharacterEntry(c)) continue;
            firstConcrete ??= c;
            if (!usedSet.Contains(c)) return c;
        }
        return firstConcrete;
    }

    /// <summary>
    /// True when a solo Standard ⇄ Dread switch button should be offered on the Solo + AI Squad panel.
    /// Requires a Dread-capable sts2 build (v0.114.0+), the Dread epoch revealed, the Solo + AI Squad entry,
    /// and no launch in flight.
    /// </summary>
    public static bool ShouldOfferSoloDreadSwitch(
        bool buildSupportsDread,
        bool dreadEpochRevealed,
        LobbyEntryMode entry,
        bool launching) =>
        buildSupportsDread && dreadEpochRevealed && !launching && entry == LobbyEntryMode.SoloWithBots;

    /// <summary>Label of the Solo + AI Squad mode switch (shows the mode you'd switch TO).</summary>
    public static string SoloModeSwitchLabel(bool currentlyDread) =>
        currentlyDread ? "⚔ Standard" : "☠ Dread";

    /// <summary>Tooltip of the Solo + AI Squad mode switch.</summary>
    public static string SoloModeSwitchTooltip(bool currentlyDread) =>
        currentlyDread
            ? "Switch this Solo + AI Squad lobby back to a Standard run (keeps your staged bots)"
            : "Switch this Solo + AI Squad lobby to Dread Mode (A10 locked, act Dominions; keeps your staged bots)";

    /// <summary>Panel subtitle for a Dread host / solo lobby.</summary>
    public static string BuildDreadSubtitle(int humans, int bots)
    {
        int h = Math.Max(0, humans);
        int b = Math.Max(0, bots);
        return $"☠ DREAD · A{DreadAscension} · {h} Human · {b} AI Teammate{(b == 1 ? "" : "s")}";
    }

    /// <summary>
    /// The panel must step aside while Dread's own modal (first-open <c>NDreadInfoDisclaimer</c>) or win-streak chain
    /// animation owns the screen, so it never covers the disclaimer's Confirm button.
    /// </summary>
    public static bool ShouldHidePanelForDreadOverlay(bool disclaimerOpen, bool chainAnimating) =>
        disclaimerOpen || chainAnimating;

    /// <summary>
    /// Finds the top Y for the AI Squad panel (fixed X column) so it never overlaps Dread-screen controls
    /// (Info button, win-streak chain, score labels, rotation tickbox, remote-player list, Embark / Back / Unready).
    ///
    /// Obstacles that are empty, fully outside the viewport, or so large they are really full-screen containers
    /// (&gt; <paramref name="maxObstacleViewportFraction"/> of the viewport) are ignored. The first collision-free
    /// candidate (top margin, then just below each obstacle in the panel's column, ascending) whose bottom stays above
    /// <paramref name="bottomReserve"/> wins; otherwise the candidate with the least overlap (ties → higher on screen).
    /// </summary>
    public static float ResolvePanelTopY(
        LobbyUiRect panel,
        IReadOnlyList<LobbyUiRect>? obstacles,
        float viewportW,
        float viewportH,
        float margin,
        float gap,
        float bottomReserve,
        float maxObstacleViewportFraction = 0.40f)
    {
        float top = Math.Max(0f, margin);
        if (obstacles == null || obstacles.Count == 0 || panel.IsEmpty) return top;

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
        if (obs.Count == 0) return top;

        float maxBottom = Math.Max(top + panel.H, viewportH - Math.Max(0f, bottomReserve));
        List<float> candidates = new List<float>(obs.Count + 1) { top };
        for (int i = 0; i < obs.Count; i++)
        {
            if (obs[i].OverlapsColumn(panel.X, panel.Right))
            {
                candidates.Add(Math.Max(top, obs[i].Bottom + Math.Max(0f, gap)));
            }
        }
        candidates.Sort();

        float bestY = top;
        double bestOverlap = double.MaxValue;
        for (int c = 0; c < candidates.Count; c++)
        {
            float y = candidates[c];
            LobbyUiRect placed = panel.WithY(y);
            float overlap = 0f;
            for (int i = 0; i < obs.Count; i++) overlap += placed.OverlapArea(obs[i]);
            bool fits = placed.Bottom <= maxBottom + 0.5f;
            if (overlap <= 0f && fits) return y;

            // Any slot that keeps the panel above the Embark reserve beats every slot that spills past it
            // (spilling could push the panel off-screen or under Embark, which is worse than a partial overlap).
            double score = fits ? overlap : 1e12 + (double)(placed.Bottom - maxBottom);
            if (score < bestOverlap - 0.01f)
            {
                bestOverlap = score;
                bestY = y;
            }
        }
        return bestY;
    }
}
