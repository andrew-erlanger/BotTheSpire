namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies) visibility and labeling rules for the
/// top-right 1P Solo / Spire Dojo Command Center bar.
///
/// During any active 1P solo run (<c>inRun == true</c>, <c>statusPillVisible == false</c>),
/// the slim collapsed Command Center bar stays visible unconditionally — even when Live Tutor
/// and Shinigami Eyes are OFF — so players can never lose access to the Tutor toggle, Options,
/// or Bug Report button. Main Menu / Game Over (<c>inRun == false</c>) and Co-op
/// (<c>statusPillVisible == true</c>) keep the solo bar hidden.
/// </summary>
public static class TutorBarVisibility
{
    /// <summary>
    /// Returns <c>true</c> when the 1P Solo Command Center bar should be visible in the HUD.
    /// </summary>
    public static bool ShouldShowSoloTutorPill(
        bool inRun,
        bool statusPillVisible,
        bool tutorEffectivelyEnabled,
        bool tutorWasActiveThisRun)
    {
        _ = tutorEffectivelyEnabled;
        _ = tutorWasActiveThisRun;
        return inRun && !statusPillVisible;
    }

    /// <summary>
    /// Clear, unmistakable ON/OFF toggle label for <c>_soloTutorToggleBtn</c>.
    /// </summary>
    public static string FormatSoloTutorToggleLabel(bool tutorEffectivelyEnabled) =>
        tutorEffectivelyEnabled ? "🎓 Tutor: ON" : "🎓 Tutor: OFF";
}
