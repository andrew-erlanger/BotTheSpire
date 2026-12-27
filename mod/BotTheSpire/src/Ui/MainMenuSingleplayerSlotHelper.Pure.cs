using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Resolved single-slot Singleplayer mode on STS2's native <c>NMainMenu</c> (#128).
/// Mirrors vanilla STS2's exact workflow: one save slot shared between pure vanilla Singleplayer
/// and Solo+Bots (<c>saved_ai_run.json</c>), while <c>BTS Dojo</c> keeps its separate
/// <c>saved_dojo_run.json</c> training slot.
/// </summary>
public enum MainMenuSingleplayerSlotMode
{
    /// <summary>Neither vanilla nor AI Squad save exists: vanilla <c>Singleplayer</c> button is shown.</summary>
    SingleplayerNew = 0,

    /// <summary>A vanilla Singleplayer save exists: vanilla takes full precedence (zero interference, zero data loss).</summary>
    VanillaContinue = 1,

    /// <summary>No vanilla save exists, and <c>saved_ai_run.json</c> exists: native <c>Continue</c> + <c>Abandon Run</c> drive the AI Squad save.</summary>
    AiSquadContinue = 2,
}

/// <summary>Immutable resolved Main Menu single-slot presentation and interception plan.</summary>
public readonly struct MainMenuSingleplayerSlotState
{
    public MainMenuSingleplayerSlotState(
        MainMenuSingleplayerSlotMode mode,
        bool showSingleplayerButton,
        bool showContinueButton,
        bool showAbandonButton,
        bool interceptContinueAndAbandon,
        string continueTooltip,
        string abandonTooltip,
        string abandonModalTitle,
        string abandonModalBody,
        string hoverHeaderTag)
    {
        Mode = mode;
        ShowSingleplayerButton = showSingleplayerButton;
        ShowContinueButton = showContinueButton;
        ShowAbandonButton = showAbandonButton;
        InterceptContinueAndAbandon = interceptContinueAndAbandon;
        ContinueTooltip = continueTooltip;
        AbandonTooltip = abandonTooltip;
        AbandonModalTitle = abandonModalTitle;
        AbandonModalBody = abandonModalBody;
        HoverHeaderTag = hoverHeaderTag;
    }

    public MainMenuSingleplayerSlotMode Mode { get; }
    public bool ShowSingleplayerButton { get; }
    public bool ShowContinueButton { get; }
    public bool ShowAbandonButton { get; }
    public bool InterceptContinueAndAbandon { get; }
    public string ContinueTooltip { get; }
    public string AbandonTooltip { get; }
    public string AbandonModalTitle { get; }
    public string AbandonModalBody { get; }
    public string HoverHeaderTag { get; }
}

/// <summary>
/// Pure-C# state machine for the unified Main Menu single-slot Singleplayer <c>Continue</c> /
/// <c>Abandon Run</c> workflow (#128). Zero Godot or MegaCrit dependencies — linked directly into
/// <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class MainMenuSingleplayerSlotHelper
{
    /// <summary>Crisp 1-line hint shown in the compact Singleplayer <c>SoloDrawer</c> when 0 bots are staged.</summary>
    public const string SoloDrawerSaveHintText = "Add 1–3 AI teammates to play with a bot squad.";

    /// <summary>Title displayed in the AI Squad Abandon confirmation modal.</summary>
    public const string AbandonModalTitleText = "Abandon AI Squad Run?";

    /// <summary>Tooltip displayed on <c>Abandon Run</c> when an AI Squad save occupies the single slot.</summary>
    public const string AiAbandonTooltipText = "Abandon saved AI Squad run";

    /// <summary>
    /// Formats crisp, native-feeling confirmation copy for the AI Squad Abandon modal.
    /// Falls back to <c>"End your AI Squad run? This cannot be undone."</c> when act or floor is unknown.
    /// </summary>
    public static string FormatAbandonModalBody(int partySize, int act, int floor)
    {
        if (act > 0 && floor > 0)
        {
            int clampedParty = Math.Clamp(partySize, 2, UnifiedMenuFlowHelper.MaxPartySize);
            return $"End your {clampedParty}P AI Squad run (Act {act} · Floor {floor})? This cannot be undone.";
        }
        return "End your AI Squad run? This cannot be undone.";
    }

    /// <summary>
    /// Resolves which single-slot state <c>NMainMenu</c> should display.
    /// Rule:
    /// <list type="number">
    ///   <item><c>hasVanillaSave == true</c> → <see cref="MainMenuSingleplayerSlotMode.VanillaContinue"/> (vanilla always wins).</item>
    ///   <item><c>hasVanillaSave == false &amp;&amp; hasAiPartySave == true</c> → <see cref="MainMenuSingleplayerSlotMode.AiSquadContinue"/>.</item>
    ///   <item>Otherwise → <see cref="MainMenuSingleplayerSlotMode.SingleplayerNew"/>.</item>
    /// </list>
    /// </summary>
    public static MainMenuSingleplayerSlotState ResolveSlot(
        bool hasVanillaSave,
        bool hasAiPartySave,
        int aiAct,
        int aiFloor,
        int aiPartySize,
        int aiAscension = 0,
        bool aiIsDread = false,
        string? aiLineup = null)
    {
        if (hasVanillaSave)
        {
            return new MainMenuSingleplayerSlotState(
                mode: MainMenuSingleplayerSlotMode.VanillaContinue,
                showSingleplayerButton: false,
                showContinueButton: true,
                showAbandonButton: true,
                interceptContinueAndAbandon: false,
                continueTooltip: "",
                abandonTooltip: "",
                abandonModalTitle: "",
                abandonModalBody: "",
                hoverHeaderTag: "");
        }

        if (hasAiPartySave)
        {
            int partySize = Math.Clamp(aiPartySize, 2, UnifiedMenuFlowHelper.MaxPartySize);
            int act = Math.Max(1, aiAct);
            int floor = Math.Max(1, aiFloor);
            string ascPart = aiIsDread
                ? $" · Dread A{Math.Max(10, aiAscension)}"
                : (aiAscension > 0 ? $" · A{aiAscension}" : "");
            string summary = $"{partySize}P{ascPart} · Act {act} · Floor {floor}";
            string continueTooltip = string.IsNullOrWhiteSpace(aiLineup)
                ? $"Continue AI Squad ({summary})"
                : $"Continue AI Squad ({summary})\n{aiLineup.Trim()}";
            string modalBody = FormatAbandonModalBody(partySize, act, floor);

            return new MainMenuSingleplayerSlotState(
                mode: MainMenuSingleplayerSlotMode.AiSquadContinue,
                showSingleplayerButton: false,
                showContinueButton: true,
                showAbandonButton: true,
                interceptContinueAndAbandon: true,
                continueTooltip: continueTooltip,
                abandonTooltip: AiAbandonTooltipText,
                abandonModalTitle: AbandonModalTitleText,
                abandonModalBody: modalBody,
                hoverHeaderTag: $"AI Squad ({partySize}P)");
        }

        return new MainMenuSingleplayerSlotState(
            mode: MainMenuSingleplayerSlotMode.SingleplayerNew,
            showSingleplayerButton: true,
            showContinueButton: false,
            showAbandonButton: false,
            interceptContinueAndAbandon: false,
            continueTooltip: "",
            abandonTooltip: "",
            abandonModalTitle: "",
            abandonModalBody: "",
            hoverHeaderTag: "");
    }

    /// <summary>
    /// Formats the hover preview header tag prepended to <c>NContinueRunInfo._dateLabel</c> when
    /// hovering native <c>Continue</c> for an AI Squad save so players distinguish it immediately.
    /// </summary>
    public static string FormatContinueRunInfoDateText(string? existingDateText, string hoverHeaderTag)
    {
        if (string.IsNullOrWhiteSpace(hoverHeaderTag))
        {
            return existingDateText ?? "";
        }
        string cleanTag = hoverHeaderTag.Trim();
        string cleanExisting = (existingDateText ?? "").Trim();
        if (cleanExisting.Length == 0)
        {
            return cleanTag;
        }
        if (cleanExisting.StartsWith(cleanTag, StringComparison.Ordinal))
        {
            return cleanExisting;
        }
        return $"{cleanTag} · {cleanExisting}";
    }

    /// <summary>
    /// Computes the next slot state after confirming Abandon on an AI Squad save.
    /// Vanilla and Dojo saves are never modified; if a vanilla save exists, vanilla takes over.
    /// </summary>
    public static MainMenuSingleplayerSlotState ResolveAfterAiAbandon(bool hasVanillaSave) =>
        ResolveSlot(
            hasVanillaSave: hasVanillaSave,
            hasAiPartySave: false,
            aiAct: 1,
            aiFloor: 1,
            aiPartySize: 2);
}
