using BotTheSpire.Tutor;

namespace BotTheSpire;

/// <summary>
/// Pure-C# schema version migration logic for <see cref="Config"/> so older
/// <c>BotTheSpire.config.json</c> files seamlessly pick up new defaults while preserving
/// explicit user choices on already-migrated configs.
/// </summary>
public static class ConfigMigration
{
    public const int CurrentConfigVersion = 6;

    /// <summary>
    /// Applies schema migrations from <paramref name="existingVersion"/> up to
    /// <see cref="CurrentConfigVersion"/>. Returns <c>true</c> if any migration ran
    /// (caller should stamp <paramref name="newVersion"/> and persist the upgraded config).
    /// </summary>
    public static bool Apply(
        int existingVersion,
        ref bool showTutorMoveBadges,
        ref TutorPlayMode tutorPlayMode,
        ref bool golfMulliganOnBlunder,
        ref bool enableFreeChatBox,
        ref string brainMode,
        ref string tutorToggleHotkey,
        out int newVersion)
    {
        if (existingVersion >= CurrentConfigVersion)
        {
            newVersion = existingVersion;
            return false;
        }

        // v0 / v1 -> v2: enable GM % highlight boxes by default whenever Live Tutor is active
        if (existingVersion < 2)
        {
            showTutorMoveBadges = true;
        }

        // v0 / v1 / v2 -> v3: default existing users cleanly to Live mode + Mulligan OFF
        if (existingVersion < 3)
        {
            tutorPlayMode = TutorPlayMode.Live;
            golfMulliganOnBlunder = false;
        }

        // v0 / v1 / v2 / v3 -> v4: hide Experimental Free-Text Chat Box [Enter] by default
        // while preserving all prior user settings (Live/Golf mode, Mulligan, Move Badges, etc.)
        if (existingVersion < 4)
        {
            enableFreeChatBox = false;
        }

        // v0..v4 -> v5: unify default brain_mode to in-process Pure C# SIMD ("purecs"),
        // migrating legacy "local" once while preserving explicit "tcp" / "heuristic" choices.
        if (existingVersion < 5)
        {
            string norm = (brainMode ?? "").Trim().ToLowerInvariant();
            if (norm.Length == 0 || norm == "local")
            {
                brainMode = "purecs";
            }
        }

        // v0..v5 -> v6 (#145): move default Live Tutor hotkey from F6 -> T once while
        // preserving explicit custom bindings (e.g. F4, NONE).
        if (existingVersion < 6)
        {
            string hkNorm = (tutorToggleHotkey ?? "").Trim().ToUpperInvariant();
            if (hkNorm.Length == 0 || hkNorm == "F6")
            {
                tutorToggleHotkey = "T";
            }
        }

        newVersion = CurrentConfigVersion;
        return true;
    }

    /// <summary>Backward-compatible overload for callers/tests inspecting v5 fields.</summary>
    public static bool Apply(
        int existingVersion,
        ref bool showTutorMoveBadges,
        ref TutorPlayMode tutorPlayMode,
        ref bool golfMulliganOnBlunder,
        ref bool enableFreeChatBox,
        ref string brainMode,
        out int newVersion)
    {
        string tutorToggleHotkey = "T";
        return Apply(existingVersion, ref showTutorMoveBadges, ref tutorPlayMode, ref golfMulliganOnBlunder, ref enableFreeChatBox, ref brainMode, ref tutorToggleHotkey, out newVersion);
    }

    /// <summary>
    /// Backward-compatible overload for callers/tests inspecting v4 fields.
    /// </summary>
    public static bool Apply(
        int existingVersion,
        ref bool showTutorMoveBadges,
        ref TutorPlayMode tutorPlayMode,
        ref bool golfMulliganOnBlunder,
        ref bool enableFreeChatBox,
        out int newVersion)
    {
        string brainMode = "purecs";
        return Apply(existingVersion, ref showTutorMoveBadges, ref tutorPlayMode, ref golfMulliganOnBlunder, ref enableFreeChatBox, ref brainMode, out newVersion);
    }

    /// <summary>
    /// Backward-compatible overload for callers/tests inspecting v3 Tutor fields.
    /// </summary>
    public static bool Apply(
        int existingVersion,
        ref bool showTutorMoveBadges,
        ref TutorPlayMode tutorPlayMode,
        ref bool golfMulliganOnBlunder,
        out int newVersion)
    {
        bool enableFreeChatBox = false;
        return Apply(existingVersion, ref showTutorMoveBadges, ref tutorPlayMode, ref golfMulliganOnBlunder, ref enableFreeChatBox, out newVersion);
    }

    /// <summary>
    /// Backward-compatible overload for callers/tests inspecting <c>showTutorMoveBadges</c>.
    /// </summary>
    public static bool Apply(int existingVersion, ref bool showTutorMoveBadges, out int newVersion)
    {
        TutorPlayMode playMode = TutorPlayMode.Live;
        bool mulligan = false;
        bool enableFreeChatBox = false;
        return Apply(existingVersion, ref showTutorMoveBadges, ref playMode, ref mulligan, ref enableFreeChatBox, out newVersion);
    }

    /// <summary>
    /// Applies schema migrations from <paramref name="existingVersion"/> up to
    /// <see cref="CurrentConfigVersion"/>. Returns <c>true</c> if any migration ran.
    /// </summary>
    public static bool Apply(int existingVersion, ref bool showTutorMoveBadges) =>
        Apply(existingVersion, ref showTutorMoveBadges, out _);
}
