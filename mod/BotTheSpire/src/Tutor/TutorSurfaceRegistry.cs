using System;
using System.Collections.Generic;
using System.Threading;
using BotTheSpire.FilmRoom;
using BotTheSpire.Telemetry;
using BotTheSpire.Ui;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace BotTheSpire.Tutor;

/// <summary>
/// Monotonic request token guarding async Tutor evaluations so an out-of-order response
/// (e.g., rapid clicks during card rewards, multi-pick enchant, or shop browsing) can never
/// overwrite a newer evaluation.
/// </summary>
public readonly struct TutorEvalRequestToken : IEquatable<TutorEvalRequestToken>
{
    public long RequestId { get; init; }
    public int Generation { get; init; }
    public ulong Signature { get; init; }

    public bool Equals(TutorEvalRequestToken other) =>
        RequestId == other.RequestId
        && Generation == other.Generation
        && Signature == other.Signature;

    public override bool Equals(object? obj) => obj is TutorEvalRequestToken other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(RequestId, Generation, Signature);
}

/// <summary>
/// Thin Godot/STS2 bridge over the Lean-verified <see cref="TutorSemanticsPolicy"/> surface registry.
/// Maps active STS2 overlays / rooms to <see cref="DecisionSurface"/>, emits rate-limited fail-loud
/// <c>[TutorGap]</c> warnings + flight-recorder events for any unknown interactive overlay, and
/// issues monotonic <see cref="TutorEvalRequestToken"/>s for async Tutor evaluation safety.
/// </summary>
public static class TutorSurfaceRegistry
{
    private const int MaxReportedOverlayInstances = 128;

    private static readonly HashSet<string> BenignNonDecisionOverlays = new HashSet<string>(StringComparer.Ordinal)
    {
        "NPauseMenu",
        "NSettingsScreen",
        "NGameOverScreen",
        "NDeckViewScreen",
        "NCardPileScreen",
        "NDrawPileScreen",
        "NDiscardPileScreen",
        "NExhaustPileScreen",
        "NInspectCardScreen",
        "NInspectRelicScreen",
        "NCompendiumSubmenu",
        "NMultiplayerPlayerExpandedState",
        "NTimelineScreen",
        "NTutorialOverlay",
        "NCreditsScreen",
        "NMainMenu",
        "NRewardsScreenBackdrop",
        "NSubmenuStack",
        // Intentional non-policy event minigame overlay (divination grid; no SpireNet decision surface, #142)
        "NCrystalSphereScreen",
    };

    private static readonly object GapLock = new object();
    private static readonly HashSet<string> ReportedOverlayKeys = new HashSet<string>(StringComparer.Ordinal);
    private static long _nextEvalRequestId;
    private static bool _tutorToggleKeyWasDown;
    private static bool _golfToggleKeyWasDown;

    /// <summary>Maps a normalized key token (<c>A</c>–<c>Z</c> or <c>F1</c>–<c>F12</c>) to a Godot <see cref="Key"/>.</summary>
    public static Key? TryParseGodotKey(string? normalizedToken)
    {
        if (string.IsNullOrWhiteSpace(normalizedToken)) return null;
        string tok = normalizedToken.Trim().ToUpperInvariant();
        if (tok == "NONE") return null;
        if (tok.Length == 1 && tok[0] >= 'A' && tok[0] <= 'Z')
        {
            return (Key)((int)Key.A + (tok[0] - 'A'));
        }
        return tok switch
        {
            "F1" => Key.F1,
            "F2" => Key.F2,
            "F3" => Key.F3,
            "F4" => Key.F4,
            "F5" => Key.F5,
            "F6" => Key.F6,
            "F7" => Key.F7,
            "F8" => Key.F8,
            "F9" => Key.F9,
            "F10" => Key.F10,
            "F11" => Key.F11,
            "F12" => Key.F12,
            _ => null,
        };
    }

    /// <summary>Polls the configurable Live Tutor (<c>T</c>) and Golf Mode (<c>G</c>) hotkeys strictly in-run outside text inputs (#113, #145).</summary>
    public static void PollTutorToggleHotkey()
    {
        string tutorBound = Config.NormalizeTutorToggleHotkey(Entry.Config?.TutorToggleHotkey);
        string golfBound = Config.NormalizeGolfToggleHotkey(Entry.Config?.GolfToggleHotkey);
        Key? tutorKey = TryParseGodotKey(tutorBound);
        Key? golfKey = TryParseGodotKey(golfBound);

        bool tutorEdge = PollEdge(tutorKey, ref _tutorToggleKeyWasDown);
        bool golfEdge = PollEdge(golfKey, ref _golfToggleKeyWasDown);
        if (!tutorEdge && !golfEdge) return;

        bool inRun = RunManager.Instance?.IsInProgress == true && RunManager.Instance.State?.IsGameOver != true;
        bool modifierHeld = Input.IsKeyPressed(Key.Ctrl)
            || Input.IsKeyPressed(Key.Meta)
            || Input.IsKeyPressed(Key.Alt)
            || Input.IsKeyPressed(Key.Shift);
        bool textFocused = IsAnyTextInputFocused();
        bool modalOpen = Entry.BugReportModal?.IsVisible == true
            || Entry.OptionsOverlay?.IsVisible == true
            || Entry.BotHub?.IsVisible == true
            || Entry.TutorSurfacesModal?.IsVisible == true
            || Entry.AiAbandonConfirmModal?.IsVisible == true
            || Entry.TutorOverlay?.IsBlockingModalVisible == true
            || HasOpenCapstoneScreen();

        if (!HotkeyPolicy.CanFireSingleLetterHotkey(
                inActiveRun: inRun,
                isSmokeTest: Entry.IsSmokeTest,
                anyTextInputFocused: textFocused,
                modifierHeld: modifierHeld,
                chatActive: Entry.Comms?.IsChatActive == true,
                blockingModalOpen: modalOpen))
        {
            return;
        }

        if (tutorEdge)
        {
            (bool nowOn, _) = TutorWhatIfController.ApplyTutorModeHotkey(TutorPlayMode.Live);
            string toast = ShowTutorToggleToast(nowOn, tutorBound);
            Log.Info($"[Tutor] Hotkey {tutorBound} -> {toast}");
        }
        else if (golfEdge)
        {
            (bool nowOn, _) = TutorWhatIfController.ApplyTutorModeHotkey(TutorPlayMode.Golf);
            string toast = HotkeyPolicy.FormatGolfToggleToast(nowOn, golfBound);
            FilmRoomTracker.Instance.ShowSubtleToast(toast, durationMs: 1_800UL);
            Log.Info($"[Tutor] Hotkey {golfBound} -> {toast}");
        }
    }

    private static bool PollEdge(Key? key, ref bool wasDown)
    {
        if (!key.HasValue)
        {
            wasDown = false;
            return false;
        }
        bool down = Input.IsPhysicalKeyPressed(key.Value);
        bool edge = down && !wasDown;
        wasDown = down;
        return edge;
    }

    private static bool IsAnyTextInputFocused()
    {
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                return focused is LineEdit or TextEdit
                    || AiCommsInputGate.IsTextInputControlTypeName(focused?.GetType().Name);
            }
        }
        catch { }
        return false;
    }

    private static bool HasOpenCapstoneScreen()
    {
        try
        {
            var cap = MegaCrit.Sts2.Core.Nodes.Screens.Capstones.NCapstoneContainer.Instance;
            return cap != null && GodotObject.IsInstanceValid(cap) && cap.CurrentCapstoneScreen != null;
        }
        catch { return false; }
    }

    /// <summary>
    /// Shared Live Tutor ON/OFF toast helper used by the F6/F4 hotkey, the Control Deck
    /// <c>Tutor: ON / OFF</c> button, and F5/Settings toggles so all toggle paths emit identical feedback.
    /// </summary>
    public static string ShowTutorToggleToast(bool nowOn, string? sourceLabel = null)
    {
        string? label = sourceLabel;
        if (label == null)
        {
            string bound = Config.NormalizeTutorToggleHotkey(Entry.Config?.TutorToggleHotkey);
            label = string.Equals(bound, "NONE", StringComparison.OrdinalIgnoreCase) ? "" : bound;
        }
        int surfMask = Entry.Config?.TutorEnabledSurfacesMask ?? TutorSurfacePreferences.AllMask;
        string toast = TutorSurfacePreferences.FormatTutorToggleToast(nowOn, label, surfMask);
        ulong durationMs = TutorSurfacePreferences.ResolveTutorToggleToastDurationMs(nowOn, surfMask);
        FilmRoomTracker.Instance.ShowSubtleToast(toast, durationMs: durationMs);
        return toast;
    }

    /// <summary>Allocates a strictly monotonic request token for an async Tutor evaluation.</summary>
    public static TutorEvalRequestToken AllocateEvalToken(int generation, ulong signature) =>
        new TutorEvalRequestToken
        {
            RequestId = Interlocked.Increment(ref _nextEvalRequestId),
            Generation = generation,
            Signature = signature,
        };

    /// <summary>Returns <c>true</c> iff <paramref name="token"/> is still the latest active evaluation request.</summary>
    public static bool IsCurrentEvalToken(
        TutorEvalRequestToken token,
        int currentGeneration,
        long latestRequestId,
        ulong currentInflightSignature,
        bool inflightActive)
    {
        if (token.Generation != currentGeneration) return false;
        if (token.RequestId != latestRequestId) return false;
        if (inflightActive && token.Signature != currentInflightSignature) return false;
        return true;
    }

    /// <summary>
    /// Classifies the current top STS2 overlay via <see cref="TutorSemanticsPolicy.LookupDecisionSurface"/>.
    /// Unknown non-benign overlays log once per overlay instance with <c>[TutorGap]</c> and record
    /// a structured <c>tutor_gap</c> event in <see cref="BugReportFlightRecorder"/>.
    /// </summary>
    public static SurfaceLookupResult ObserveTopOverlay(RunState? run)
    {
        IOverlayScreen? top = null;
        try
        {
            NOverlayStack? stack = NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack) && stack.ScreenCount > 0)
            {
                top = stack.Peek();
            }
        }
        catch { }

        if (top == null)
        {
            return SurfaceLookupResult.UnhandledGap("");
        }

        string typeName = top.GetType().Name;
        SurfaceLookupResult res = TutorSemanticsPolicy.LookupDecisionSurface(typeName);
        if (res.IsHandled)
        {
            return res;
        }

        if (IsBenignNonDecisionOverlay(typeName))
        {
            return res;
        }

        ulong instanceId = 0UL;
        if (top is GodotObject go && GodotObject.IsInstanceValid(go))
        {
            instanceId = go.GetInstanceId();
        }
        int displayAct = run != null ? TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex) : 1;
        int floor = run != null ? Math.Max(0, run.TotalFloor) : 0;
        ReportGapOnce(typeName, instanceId, displayAct, floor);
        return res;
    }

    /// <summary>Clears rate-limiting cache between runs.</summary>
    public static void ResetGapCache()
    {
        lock (GapLock)
        {
            ReportedOverlayKeys.Clear();
        }
    }

    public static bool IsBenignNonDecisionOverlay(string? overlayTypeName)
    {
        if (string.IsNullOrWhiteSpace(overlayTypeName)) return true;
        if (BenignNonDecisionOverlays.Contains(overlayTypeName)) return true;
        if (overlayTypeName.StartsWith("BotTheSpire", StringComparison.Ordinal)) return true;
        return false;
    }

    private static void ReportGapOnce(string overlayTypeName, ulong instanceId, int displayAct, int floor)
    {
        string dedupeKey = $"{overlayTypeName}#{instanceId}";
        lock (GapLock)
        {
            if (ReportedOverlayKeys.Contains(dedupeKey))
            {
                return;
            }
            if (ReportedOverlayKeys.Count >= MaxReportedOverlayInstances)
            {
                ReportedOverlayKeys.Clear();
            }
            ReportedOverlayKeys.Add(dedupeKey);
        }

        string msg = $"[TutorGap] Unhandled overlay: {overlayTypeName} (A{displayAct}F{floor})";
        try { Log.Warn(msg); } catch { }
        try
        {
            BugReportFlightRecorder.Record(
                kind: "tutor_gap",
                summary: msg,
                act: displayAct,
                floor: floor,
                room: overlayTypeName,
                detail: $"instance_id={instanceId}");
        }
        catch { }
    }
}
