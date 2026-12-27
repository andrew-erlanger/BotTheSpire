using System;
using System.IO;

namespace BotTheSpire.Tutor;

/// <summary>
/// Four-slot 1-to-1 save isolation architecture for Bot the Spire:
///   1. <see cref="VanillaSingleplayer"/> — 100% sacred native STS2 1P save (NEVER modified by Spire Dojo or Co-op AI).
///   2. <see cref="VanillaOrHybridMultiplayer"/> — native STS2 Multiplayer save.
///   3. <see cref="CoopAiSquad"/> — isolated <c>saved_ai_run.json</c> inside BotTheSpire's data directory.
///   4. <see cref="SpireDojo"/> — isolated <c>saved_dojo_run.json</c> inside BotTheSpire's data directory.
/// </summary>
public enum RunSaveSlot
{
    VanillaSingleplayer = 0,
    VanillaOrHybridMultiplayer = 1,
    CoopAiSquad = 2,
    SpireDojo = 3,
}

/// <summary>
/// Pure-C# (zero Godot/MegaCrit dependencies, directly unit-testable in <c>BotTheSpire.Tests</c>)
/// save-isolation policy for <c>🥋 Spire Dojo</c> (<c>saved_dojo_run.json</c>) and legacy
/// <c>fight_club_seed.txt</c> migration.
/// </summary>
public static class DojoSavePolicy
{
    public const string SavedDojoRunFileName = "saved_dojo_run.json";
    public const string SavedAiRunFileName = "saved_ai_run.json";
    public const string DojoSeedFileName = "dojo_seed.txt";
    public const string LegacyFightClubSeedFileName = "fight_club_seed.txt";

    /// <summary>Returns the isolated Spire Dojo save path (<c>&lt;dataDir&gt;/saved_dojo_run.json</c>).</summary>
    public static string GetSavedDojoRunPath(string? dataDir) =>
        string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, SavedDojoRunFileName);

    /// <summary>Returns the isolated Co-op AI Squad save path (<c>&lt;dataDir&gt;/saved_ai_run.json</c>).</summary>
    public static string GetSavedAiRunPath(string? dataDir) =>
        string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, SavedAiRunFileName);

    /// <summary>Returns the Spire Dojo seed memory file path (<c>&lt;dataDir&gt;/dojo_seed.txt</c>).</summary>
    public static string GetDojoSeedPath(string? dataDir) =>
        string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, DojoSeedFileName);

    /// <summary>Returns the legacy Fight Club seed memory path for graceful backwards-compatible migration.</summary>
    public static string GetLegacyFightClubSeedPath(string? dataDir) =>
        string.IsNullOrWhiteSpace(dataDir) ? "" : Path.Combine(dataDir, LegacyFightClubSeedFileName);

    /// <summary>Resolves which of the 4 isolated save slots owns the active run.</summary>
    public static RunSaveSlot ResolveActiveSaveSlot(bool isSpireDojoActive, bool isLocalCoopAiActive, bool isMultiplayer)
    {
        if (isSpireDojoActive) return RunSaveSlot.SpireDojo;
        if (isLocalCoopAiActive) return RunSaveSlot.CoopAiSquad;
        if (isMultiplayer) return RunSaveSlot.VanillaOrHybridMultiplayer;
        return RunSaveSlot.VanillaSingleplayer;
    }

    /// <summary>
    /// Returns <c>true</c> ONLY while a Spire Dojo run is active — instructing the Harmony save-isolation
    /// guard to redirect <c>SaveManager.SaveRun</c> to <c>saved_dojo_run.json</c> and NEVER touch the
    /// player's Vanilla 1P save.
    /// </summary>
    public static bool ShouldRedirectNativeSingleplayerSaveToDojo(bool isSpireDojoActive) => isSpireDojoActive;

    /// <summary>
    /// Returns <c>true</c> ONLY for non-Dojo runs — ensuring Victory, Defeat, or Abandon inside Spire Dojo
    /// deletes ONLY <c>saved_dojo_run.json</c> and NEVER deletes the player's Vanilla 1P save.
    /// </summary>
    public static bool ShouldAllowNativeSingleplayerSaveDeletion(bool isSpireDojoActive) => !isSpireDojoActive;

    /// <summary>
    /// Returns <c>true</c> when <paramref name="dojoSavePath"/> is strictly isolated from
    /// <paramref name="vanillaSavePath"/> and <paramref name="aiSquadSavePath"/>.
    /// </summary>
    public static bool IsDojoSaveIsolated(string? dojoSavePath, string? vanillaSavePath, string? aiSquadSavePath = null)
    {
        if (string.IsNullOrWhiteSpace(dojoSavePath)) return false;
        string normDojo = Path.GetFullPath(dojoSavePath);
        if (!string.Equals(Path.GetFileName(normDojo), SavedDojoRunFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(vanillaSavePath)
            && string.Equals(normDojo, Path.GetFullPath(vanillaSavePath), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(aiSquadSavePath)
            && string.Equals(normDojo, Path.GetFullPath(aiSquadSavePath), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Reads the persisted Dojo seed with graceful fallback to legacy <c>fight_club_seed.txt</c>.
    /// </summary>
    public static string? ReadPersistedDojoSeedWithLegacyFallback(string? dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return null;
        string primary = GetDojoSeedPath(dataDir);
        string? seed = TryReadSeedFile(primary);
        if (seed != null) return seed;

        string legacy = GetLegacyFightClubSeedPath(dataDir);
        return TryReadSeedFile(legacy);
    }

    private static string? TryReadSeedFile(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            return TutorScopeState.NormalizeSeed(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }
}
