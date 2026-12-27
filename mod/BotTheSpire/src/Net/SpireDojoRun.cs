using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using BotTheSpire.Tutor;

namespace BotTheSpire.Net;

public sealed class DojoSavedRunSummary
{
    public int Act;
    public int Floor;
    public int Ascension;
    public string CharacterEntry = "";
    public string CharacterTitle = "";
}

/// <summary>
/// Manages isolated 1P <c>🥋 Spire Dojo</c> runs (<c>saved_dojo_run.json</c>) using the exact same
/// Workshop-safe save-isolation architecture as <see cref="AiPartyRun"/> (<c>saved_ai_run.json</c>).
///
/// Guarantees the 4-slot 1-to-1 save split:
///   1. Vanilla 1P Singleplayer — 100% sacred native STS2 save (NEVER overwritten or deleted by Spire Dojo!)
///   2. Vanilla / Friends Multiplayer — native STS2 Multiplayer save
///   3. Co-op AI Squad — isolated <c>saved_ai_run.json</c>
///   4. Spire Dojo 1P — isolated <c>saved_dojo_run.json</c> (with Continue Dojo / New Dojo Run in BotHub)
/// </summary>
public static class SpireDojoRun
{
    public static bool IsActive { get; private set; }
    public static RunState? ActiveRun { get; private set; }
    public static string SavedRunPath => DojoSavePolicy.GetSavedDojoRunPath(Entry.DataDir);

    private static bool _deletedForCurrentRun;

    /// <summary>
    /// Installs belt-and-suspenders Harmony prefixes on <see cref="SaveManager.SaveRun"/> and
    /// <see cref="SaveManager.DeleteCurrentRun"/>. The native save redirect is strictly gated on <see cref="IsActive"/>
    /// (complete no-op for Vanilla 1P / Vanilla MP); the same <c>SaveRun</c> prefix also feeds the Co-op AI Squad's
    /// isolated checkpoint (<see cref="AiPartyRun.OnNativeSaveCheckpoint"/>) without touching the native save.
    /// </summary>
    public static void Install(Harmony h)
    {
        try
        {
            MethodInfo? saveRun = AccessTools.Method(typeof(SaveManager), nameof(SaveManager.SaveRun));
            if (saveRun != null)
            {
                h.Patch(
                    saveRun,
                    prefix: new HarmonyMethod(typeof(SpireDojoRun).GetMethod(nameof(SaveRunPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                Log.Info("Patched SaveManager.SaveRun (Spire Dojo save isolation)");
            }

            MethodInfo? delRun = AccessTools.Method(typeof(SaveManager), nameof(SaveManager.DeleteCurrentRun));
            if (delRun != null)
            {
                h.Patch(
                    delRun,
                    prefix: new HarmonyMethod(typeof(SpireDojoRun).GetMethod(nameof(DeleteCurrentRunPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
                Log.Info("Patched SaveManager.DeleteCurrentRun (Spire Dojo save isolation)");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[SpireDojo] Failed to install SaveManager isolation patches: {e.Message}");
        }
    }

    private static bool SaveRunPrefix(AbstractRoom? preFinishedRoom, ref Task __result)
    {
        // SaveManager.SaveRun is only ever called at vanilla's checkpoints (pre-room roll in
        // RunManager.EnterMapPointInternal, post-combat-victory, finished ancient event) — never on resume
        // (LoadIntoLatestMapCoord passes saveGame:false) nor on Save & Quit. Snapshotting here, and ONLY here,
        // keeps Exit → Resume idempotent (same floor, same encounter).
        AiPartyRun.OnNativeSaveCheckpoint(preFinishedRoom);
        if (!DojoSavePolicy.ShouldRedirectNativeSingleplayerSaveToDojo(IsActive))
        {
            return true;
        }
        SaveCurrentRun(preFinishedRoom);
        __result = Task.CompletedTask;
        return false;
    }

    private static bool DeleteCurrentRunPrefix()
    {
        if (DojoSavePolicy.ShouldAllowNativeSingleplayerSaveDeletion(IsActive))
        {
            return true;
        }
        _deletedForCurrentRun = true;
        DeleteSavedRun();
        Log.Info("[SpireDojo] Intercepted DeleteCurrentRun -> deleted saved_dojo_run.json (Vanilla 1P save untouched!).");
        return false;
    }

    /// <summary>
    /// Launches a pure 1P Solo Spire Dojo run (0 bots, Live Tutor shadowed ON, isolated <c>saved_dojo_run.json</c>).
    /// Never modifies or overwrites STS2's native Singleplayer save!
    /// </summary>
    public static async Task<string?> LaunchNewRunAsync(CharacterModel charModel, int ascension, string? seedOverride = null)
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || NGame.Instance == null)
            {
                return "Game not ready yet.";
            }
            if (rm.IsInProgress)
            {
                return "Finish or exit your current run to the Main Menu first.";
            }
            if (AiPartyRun.Current != null)
            {
                AiPartyRun.Current.Detach();
            }
            if (charModel == null)
            {
                return "No character selected for Spire Dojo.";
            }

            string seed = !string.IsNullOrWhiteSpace(seedOverride)
                ? seedOverride.Trim()
                : SeedHelper.GetRandomSeed();
            UnlockState unlock = SaveManager.Instance != null
                ? new UnlockState(SaveManager.Instance.Progress)
                : UnlockState.all;
            UnlockState lobbyUnlock = new UnlockState(new[] { unlock });

            Rng actRng = new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection");
            List<ActModel> acts = ActModel.GetRandomList(actRng, lobbyUnlock, isMultiplayer: false).ToList();

            int asc = Math.Clamp(ascension, 0, 10);
            Player player = Player.CreateForNewRun(charModel, unlock, 1UL);
            Player[] players = { player };

#if STS2_V0111
            RunState run = RunState.CreateForNewRun(
                players,
                acts.Select(a => a.ToMutable()).ToList(),
                Array.Empty<ModifierModel>(),
                GameMode.Standard,
                asc,
                seed);
#else
            RunState run = RunState.CreateForNewRun(
                players,
                acts.Select(a => a.ToMutable()).ToList(),
                Array.Empty<ModifierModel>(),
                GameMode.Standard,
                false,
                asc,
                seed);
#endif

            // Isolated save: shouldSave=false keeps STS2's native 1P save 100% sacred!
            rm.SetUpNewSingleplayer(run, shouldSave: false, dailyTime: null);
            rm.GenerateRooms();

            IsActive = true;
            ActiveRun = run;
            _deletedForCurrentRun = false;

            TutorWhatIfController.StagePendingDojoTutor();
            Log.Info($"[SpireDojo] Launching isolated 1P Spire Dojo run ({charModel.Id.Entry}, A{asc}, seed={seed}) -> saved_dojo_run.json (Vanilla 1P save untouched!).");

            try
            {
                NGame.Instance.AudioManager?.StopMusic();
                NGame.Instance.AudioManager?.StopAllLoops();
            }
            catch { }

            await NGame.Instance.StartRun(run);
            return null;
        }
        catch (Exception e)
        {
            ClearActiveState();
            Log.Error($"[SpireDojo] LaunchNewRunAsync failed: {e}");
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>
    /// Resumes a previously auto-saved 1P Spire Dojo run from <c>saved_dojo_run.json</c> with
    /// <c>shouldSave: false</c> so STS2's native Singleplayer save stays 100% untouched!
    /// </summary>
    public static async Task<string?> ContinueSavedRunAsync()
    {
        bool fadedOut = false;
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || NGame.Instance == null)
            {
                return "Game not ready yet.";
            }
            if (rm.IsInProgress)
            {
                return "Exit your current run to the Main Menu first.";
            }
            if (AiPartyRun.Current != null)
            {
                AiPartyRun.Current.Detach();
            }
            if (!File.Exists(SavedRunPath))
            {
                return "No saved Spire Dojo run found.";
            }

            string json = File.ReadAllText(SavedRunPath);
            ReadSaveResult<SerializableRun> res = JsonSerializationUtility.FromJson<SerializableRun>(json);
            if (!res.Success || res.SaveData == null)
            {
                return $"Saved Spire Dojo file could not be read: {res.ErrorMessage}";
            }

            SerializableRun save = res.SaveData;
            AiPartyRun.RepairLegacyPostEntrySave(save, "SpireDojo");
            RunState run = RunState.FromSerializable(save);
            if (run.Players.Count != 1)
            {
                return "Saved Dojo run is not a 1P solo run.";
            }

            // NGame.LoadRun does NOT call Transition.FadeOut/FadeIn (verified in v0.111.1/v0.114.0/v0.115.0 IL).
            // Match vanilla NMainMenu.OnContinueButtonPressedAsync so modals & Main Menu fade cleanly out before run load.
            if (NGame.Instance.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                string? transitionPath = run.Players[0].Character?.CharacterSelectTransitionPath;
                if (!string.IsNullOrEmpty(transitionPath))
                    await NGame.Instance.Transition.FadeOut(0.8f, transitionPath);
                else
                    await NGame.Instance.Transition.FadeOut(0.8f);
                fadedOut = true;
            }

            NetSingleplayerGameService net = new NetSingleplayerGameService();
            rm.State = run;
            rm.InitializeShared(
                net,
                new MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput.PeerInputSynchronizer(net),
                shouldSave: false,
                dailyTime: save.DailyTime,
                startTime: save.StartTime,
                runTime: save.RunTime,
                winTime: save.WinTime,
                numReloads: save.NumReloads + 1);
            rm.InitializeSavedRun(save);

            IsActive = true;
            ActiveRun = run;
            _deletedForCurrentRun = false;

            TutorWhatIfController.StagePendingDojoTutor();
            Entry.NotifyRunResumed();
            Log.Info($"[SpireDojo] Resuming isolated 1P Spire Dojo run (Act {run.CurrentActIndex + 1} Floor {AiPartyRun.DisplayFloorOf(save)}, " +
                     $"{(save.PreFinishedRoom != null ? "pre-finished room" : "pre-room")} checkpoint, history={run.TotalFloor}, A{run.AscensionLevel}) from saved_dojo_run.json!");

            try
            {
                NGame.Instance.AudioManager?.StopMusic();
                NGame.Instance.AudioManager?.StopAllLoops();
            }
            catch { }

            await NGame.Instance.LoadRun(run, save.PreFinishedRoom);
            if (fadedOut && NGame.Instance.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                BotTheSpire.Ui.BotHubOverlay.Instance?.Close();
                await NGame.Instance.Transition.FadeIn(0.8f, "res://materials/transitions/fade_transition_mat.tres");
                fadedOut = false;
            }
            return null;
        }
        catch (Exception e)
        {
            if (fadedOut && NGame.Instance?.Transition != null && GodotObject.IsInstanceValid(NGame.Instance.Transition))
            {
                try { await NGame.Instance.Transition.FadeIn(0.3f, "res://materials/transitions/fade_transition_mat.tres"); } catch { }
            }
            ClearActiveState();
            Log.Error($"[SpireDojo] ContinueSavedRunAsync failed: {e}");
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    /// <summary>
    /// Called each frame during an active run; drops Dojo state if a different run replaced it.
    /// Deliberately does NOT save on room entry: by then <c>EnterMapPointInternal</c> has already appended
    /// <c>MapPointHistory</c> and pulled the encounter, so resuming that snapshot re-enters the coord a second time
    /// (+1 floor, next encounter). Saves come only from <see cref="SaveRunPrefix"/> at vanilla's checkpoints.
    /// </summary>
    public static void TickAutoSave(RunState? run)
    {
        if (!IsActive || run == null || run.IsGameOver || _deletedForCurrentRun) return;
        if (ActiveRun != null && !ReferenceEquals(ActiveRun, run))
        {
            ClearActiveState();
        }
    }

    private static void SaveCurrentRun(AbstractRoom? preFinishedRoom)
    {
        RunManager? rm = RunManager.Instance;
        RunState? run = ActiveRun ?? rm?.State;
        if (!IsActive || rm == null || !rm.IsInProgress || run == null || run.IsGameOver || _deletedForCurrentRun)
        {
            return;
        }
        try
        {
            SerializableRun snap = rm.ToSave(preFinishedRoom);
            long seq = AiPartyRun.NextSaveSeq();
            int act = run.CurrentActIndex + 1;
            int floor = AiPartyRun.DisplayFloorOf(snap);
            string kind = preFinishedRoom != null ? $"pre-finished {preFinishedRoom.GetType().Name}" : "pre-room";
            string path = SavedRunPath;
            if (string.IsNullOrWhiteSpace(path)) return;

            _ = Task.Run(() =>
            {
                try
                {
                    string json = JsonSerializationUtility.ToJson(snap);
                    if (string.IsNullOrWhiteSpace(json)) return;
                    if (AiPartyRun.CommitSaveFile(path, json, seq))
                    {
                        Log.Info($"[SpireDojo] Saved 1P Dojo run (Act {act} Floor {floor}, {kind} checkpoint) -> saved_dojo_run.json");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[SpireDojo] Save write failed: {ex.Message}");
                }
            });
        }
        catch (Exception e)
        {
            Log.Warn($"[SpireDojo] Failed to snapshot Dojo run: {e.Message}");
        }
    }

    public static void DeleteSavedRun()
    {
        try
        {
            string path = SavedRunPath;
            if (!string.IsNullOrEmpty(path) && AiPartyRun.DeleteSaveFile(path))
            {
                Log.Info("[SpireDojo] Cleared saved_dojo_run.json");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[SpireDojo] Failed to delete saved_dojo_run.json: {e.Message}");
        }
    }

    public static bool HasSavedDojoRun() => TryPeekSavedRun() != null;

    public static DojoSavedRunSummary? TryPeekSavedRun()
    {
        try
        {
            string path = SavedRunPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            ReadSaveResult<SerializableRun> res = JsonSerializationUtility.FromJson<SerializableRun>(json);
            if (!res.Success || res.SaveData == null || res.SaveData.Players == null || res.SaveData.Players.Count != 1)
            {
                return null;
            }
            SerializableRun sr = res.SaveData;
            int floor = AiPartyRun.DisplayFloorOf(sr);
            string chEntry = sr.Players[0].CharacterId?.Entry ?? "IRONCLAD";
            return new DojoSavedRunSummary
            {
                Act = sr.CurrentActIndex + 1,
                Floor = Math.Max(1, floor),
                Ascension = sr.Ascension,
                CharacterEntry = chEntry,
                CharacterTitle = Config.FormatCharTitle(chEntry),
            };
        }
        catch
        {
            return null;
        }
    }

    public static void OnRunEndedOrAbandoned()
    {
        if (!IsActive) return;
        _deletedForCurrentRun = true;
        DeleteSavedRun();
    }

    /// <summary>
    /// Save &amp; Quit: like vanilla <c>NPauseMenu.CloseToMenu</c>, do NOT snapshot here — the last vanilla checkpoint
    /// already holds the correct resume point, whereas a quit-time snapshot is post-room-entry and would make the
    /// next resume skip a floor and roll a new encounter.
    /// </summary>
    public static void OnRunCleanup()
    {
        if (!IsActive) return;
        ClearActiveState();
    }

    private static void ClearActiveState()
    {
        IsActive = false;
        ActiveRun = null;
        _deletedForCurrentRun = false;
    }
}
