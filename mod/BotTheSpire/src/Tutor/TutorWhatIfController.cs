using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Entities.Rewards;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.FilmRoom;
using BotTheSpire.Net;
using BotTheSpire.Telemetry;
using BotTheSpire.Ui;
using SpireHost.Driver;

namespace BotTheSpire.Tutor;

/// <summary>
/// J4.1a Live "What-If" Tutor Mode controller across all 7 SpireNet decision surfaces.
/// Pre-evaluates the local human's active decision surface off-thread via <see cref="TcpBrain"/>
/// (PureCs SIMD or Local ONNX / TCP, using Floor-Aware Platt calibrated pwin) so blunder checks
/// at click time take &lt; 0.1 ms with zero frame stutter.
/// Intercepts ONLY local Seat 0 human actions across:
///   1. Combat card plays (<see cref="CardModel.TryManualPlay"/>) &amp; End Turn (<see cref="NEndTurnButton.CallReleaseLogic"/>)
///   2. Card reward drafts &amp; skips (<see cref="NCardRewardSelectionScreen.SelectCard"/> / <see cref="NCardRewardSelectionScreen.OnAlternateRewardSelected"/>)
///   3. Campfire Rest vs. Smith vs. Mend (<see cref="RestSiteSynchronizer.ChooseLocalOption"/>)
///   4. Neow &amp; Events (<see cref="NEventRoom.OptionButtonClicked"/> / <see cref="EventSynchronizer.ChooseLocalOption"/>)
///   5. Map Pathing (<see cref="MapSelectionSynchronizer.OnLocalPlayerVotedFor"/> / <see cref="VoteForMapCoordAction"/>) &amp; Drawn-Route Coach
///   6. Merchant Shop (<see cref="MerchantSynchronizer.PurchaseLocalEntry"/> / <see cref="MerchantEntry.OnTryPurchaseWrapper"/>)
/// Never touches AI seats, remote humans, smoke tests, or AFK Autopilot.
/// </summary>
public sealed class TutorWhatIfController
{
    public static TutorWhatIfController? Instance { get; private set; }

    private static readonly TutorScopeState _scope = new TutorScopeState();

    /// <summary>
    /// Run-scoped override for Live Tutor (<c>null</c> = inherit global <see cref="Config.TutorWhatIfMode"/>).
    /// </summary>
    public static bool? RunTutorOverride => _scope.RunTutorOverride;

    /// <summary>
    /// True when Spire Dojo (<c>New Dojo Run</c> / <c>Continue Dojo</c>) staged a run-scoped shadow for the next embarked run.
    /// </summary>
    public static bool PendingDojoTutor => _scope.PendingDojoTutor;

    /// <summary>
    /// Effective Live Tutor enabled state for all gameplay/in-run systems:
    /// <c>RunTutorOverride ?? Config.TutorWhatIfMode</c>.
    /// </summary>
    public static bool IsTutorEffectivelyEnabled =>
        _scope.IsEffectivelyEnabled(Instance?._cfg?.TutorWhatIfMode ?? Entry.Config?.TutorWhatIfMode ?? false);

    public static bool WasTutorActiveInCurrentRun => _scope.WasTutorActiveInCurrentRun;

    public static void MarkTutorActiveInCurrentRun() => _scope.MarkTutorActiveInCurrentRun();

    public static TutorPlayMode EffectivePlayMode =>
        TutorGolfGrader.NormalizePlayMode(Instance?._cfg?.TutorPlayMode ?? Entry.Config?.TutorPlayMode ?? TutorPlayMode.Live);

    public static bool IsGolfModeActive =>
        IsTutorEffectivelyEnabled && EffectivePlayMode == TutorPlayMode.Golf;

    public static bool IsGolfMulliganEnabled =>
        Instance?._cfg?.GolfMulliganOnBlunder ?? Entry.Config?.GolfMulliganOnBlunder ?? false;

    public static int EnabledSurfacesMask =>
        (Instance?._cfg ?? Entry.Config)?.TutorEnabledSurfacesMask ?? TutorSurfacePreferences.AllMask;

    public static bool IsSurfaceEnabled(TutorSurfaceKind surface) =>
        TutorSurfacePreferences.IsEnabled(EnabledSurfacesMask, surface);

    public static bool IsEvalSurfaceEnabled(EvalSurface surface)
    {
        TutorSurfaceKind? kind = TutorSurfacePreferences.FromEvalSurface(surface);
        return kind.HasValue && IsSurfaceEnabled(kind.Value);
    }

    public static void SetRunTutorOverride(bool? value)
    {
        bool prev = IsTutorEffectivelyEnabled;
        _scope.SetRunTutorOverride(value);
        bool next = IsTutorEffectivelyEnabled;
        if (next != prev)
        {
            Instance?.OnToggleChanged(next);
        }
        else if (next)
        {
            Instance?.ForceImmediateRefresh();
            Instance?._coord.EnsureBrainAwakeForTutor();
        }
        Log.Info($"[Tutor] RunTutorOverride -> {(value.HasValue ? (value.Value ? "ON" : "OFF") : "INHERIT")} (effective={(next ? "ON" : "OFF")}, global={(Entry.Config?.TutorWhatIfMode == true ? "ON" : "OFF")})");
    }

    public static void StagePendingDojoTutor()
    {
        _scope.StagePendingDojoTutor();
        Log.Info($"[Tutor] Staged Spire Dojo run-scoped Live Tutor shadow (global={(Entry.Config?.TutorWhatIfMode == true ? "ON" : "OFF")} unchanged).");
    }

    public static void ClearPendingDojoTutor()
    {
        if (!_scope.PendingDojoTutor) return;
        _scope.ClearPendingDojoTutor();
        Log.Info("[Tutor] Cleared unconsumed Spire Dojo pending Live Tutor flag.");
    }

    private static string DojoSeedFilePath => DojoSavePolicy.GetDojoSeedPath(Entry.DataDir);
    private static string LegacyFightClubSeedFilePath => DojoSavePolicy.GetLegacyFightClubSeedPath(Entry.DataDir);

    private static string? TryReadPersistedDojoSeed()
    {
        return DojoSavePolicy.ReadPersistedDojoSeedWithLegacyFallback(Entry.DataDir);
    }

    private static void TryWritePersistedDojoSeed(string? seed)
    {
        string? norm = TutorScopeState.NormalizeSeed(seed);
        if (norm == null) return;
        try
        {
            string p = DojoSeedFilePath;
            if (string.IsNullOrEmpty(p)) return;
            string? dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(p, norm);
            Log.Info($"[Tutor] Persisted Spire Dojo seed -> {norm}");
            // Clean up legacy fight_club_seed.txt once migrated to dojo_seed.txt
            string legacy = LegacyFightClubSeedFilePath;
            if (!string.IsNullOrEmpty(legacy) && File.Exists(legacy))
            {
                try { File.Delete(legacy); } catch { }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Tutor] Could not persist dojo_seed.txt: {ex.Message}");
        }
    }

    public static void DeletePersistedDojoSeed()
    {
        try
        {
            string p = DojoSeedFilePath;
            if (!string.IsNullOrEmpty(p) && File.Exists(p))
            {
                File.Delete(p);
                Log.Info("[Tutor] Deleted dojo_seed.txt.");
            }
            string legacy = LegacyFightClubSeedFilePath;
            if (!string.IsNullOrEmpty(legacy) && File.Exists(legacy))
            {
                File.Delete(legacy);
                Log.Info("[Tutor] Deleted legacy fight_club_seed.txt.");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Tutor] Could not delete Dojo seed file: {ex.Message}");
        }
    }

    public static void OnRunStarted(RunState? run = null, bool isSoloRun = true)
    {
        bool prev = IsTutorEffectivelyEnabled;
        bool wasPendingDojo = _scope.PendingDojoTutor || SpireDojoRun.IsActive;
        if (SpireDojoRun.IsActive && !_scope.PendingDojoTutor)
        {
            _scope.StagePendingDojoTutor();
        }
        string? runSeed = FilmRoomTracker.TryExtractSeedString(run);
        string? persistedSeed = TryReadPersistedDojoSeed();

        bool isDojoRun = _scope.OnRunStarted(runSeed, persistedSeed, isSoloRun);
        if (isDojoRun)
        {
            if (wasPendingDojo && !string.IsNullOrWhiteSpace(runSeed))
            {
                TryWritePersistedDojoSeed(runSeed);
            }
        }
        else if (isSoloRun && !SpireDojoRun.HasSavedDojoRun() && !string.IsNullOrWhiteSpace(persistedSeed))
        {
            // Clean up stale legacy seed memory when no saved Dojo run exists
            DeletePersistedDojoSeed();
        }

        Instance?.ResetGolfSession();

        bool next = IsTutorEffectivelyEnabled;
        if (next)
        {
            _scope.MarkTutorActiveInCurrentRun();
        }
        // Always wake brain & refresh HUD when Live Tutor is active at run start — including Vanilla Singleplayer
        // when Global Settings -> Live Tutor: ON (even if prev was already true on Main Menu)!
        if (isDojoRun || next || next != prev)
        {
            Instance?.OnToggleChanged(next);
            Entry.Overlay?.RefreshFromExternalConfig();
            string reason = wasPendingDojo
                ? "spireDojo"
                : (isDojoRun ? $"spireDojoContinue(seed={runSeed})" : (next ? "globalOn" : "normal"));
            Log.Info($"[Tutor] Run started ({reason}): effective={(next ? "ON" : "OFF")}, global={(Entry.Config?.TutorWhatIfMode == true ? "ON" : "OFF")}");
        }
    }

    public static void OnRunEndedOrAbandoned()
    {
        bool prev = IsTutorEffectivelyEnabled;
        _scope.OnRunEnded();
        if (!SpireDojoRun.HasSavedDojoRun())
        {
            DeletePersistedDojoSeed();
        }
        Instance?.ResetGolfSession();
        Instance?.InvalidateCache();
        Instance?._overlay.Hide();
        bool next = IsTutorEffectivelyEnabled;
        if (next != prev)
        {
            Instance?.OnToggleChanged(next);
            Entry.Overlay?.RefreshFromExternalConfig();
        }
    }

    public static void OnReturnedToMainMenu()
    {
        bool hadState = _scope.RunTutorOverride.HasValue || _scope.PendingDojoTutor || _scope.WasTutorActiveInCurrentRun;
        bool prev = IsTutorEffectivelyEnabled;
        _scope.OnReturnedToMainMenu();
        bool next = IsTutorEffectivelyEnabled;
        if (hadState)
        {
            if (next != prev)
            {
                Instance?.OnToggleChanged(next);
            }
            Entry.Overlay?.RefreshFromExternalConfig();
            Log.Info($"[Tutor] Returned to Main Menu -> cleared run override, sticky latch & pending Spire Dojo flag (effective={(next ? "ON" : "OFF")}, global={(Entry.Config?.TutorWhatIfMode == true ? "ON" : "OFF")})");
        }
    }

    public static void OnGlobalTutorSettingChanged()
    {
        _scope.OnGlobalSettingChanged();
        if (!SpireDojoRun.HasSavedDojoRun())
        {
            DeletePersistedDojoSeed();
        }
        bool next = IsTutorEffectivelyEnabled;
        if (next && RunManager.Instance != null && RunManager.Instance.IsInProgress && RunManager.Instance.State?.IsGameOver != true)
        {
            _scope.MarkTutorActiveInCurrentRun();
        }
        Instance?.OnToggleChanged(next);
        Entry.Overlay?.RefreshFromExternalConfig();
    }

    /// <summary>Toggles Live Tutor ON/OFF from the configurable hotkey (default T) (#113, #145).</summary>
    public static bool ToggleTutorFromHotkey() =>
        ApplyTutorModeHotkey(TutorPlayMode.Live).NextEnabled;

    /// <summary>
    /// Applies the Live (<c>T</c>) or Golf (<c>G</c>) mode hotkey transition (#145):
    /// OFF → ON in <paramref name="targetMode"/>; ON in the other mode → switch mode; ON in
    /// <paramref name="targetMode"/> → OFF. Persists mode change cleanly and refreshes badges/deck.
    /// </summary>
    public static (bool NextEnabled, TutorPlayMode NextMode) ApplyTutorModeHotkey(TutorPlayMode targetMode)
    {
        bool curEnabled = IsTutorEffectivelyEnabled;
        TutorPlayMode curMode = Entry.Config?.TutorPlayMode ?? TutorPlayMode.Live;
        (bool nextEnabled, TutorPlayMode nextMode) = HotkeyPolicy.ResolveTutorModeHotkey(curEnabled, curMode, targetMode);
        bool modeChanged = nextMode != curMode;

        if (Entry.Config != null && modeChanged)
        {
            Entry.Config.TutorPlayMode = nextMode;
            Entry.Config.Save(Entry.ConfigPath);
        }

        bool inRun = RunManager.Instance != null && RunManager.Instance.IsInProgress && RunManager.Instance.State?.IsGameOver != true;
        if (inRun)
        {
            _scope.SetRunTutorOverride(nextEnabled);
            if (nextEnabled) _scope.MarkTutorActiveInCurrentRun();
        }
        else if (Entry.Config != null)
        {
            Entry.Config.TutorWhatIfMode = nextEnabled;
            Entry.Config.Save(Entry.ConfigPath);
            _scope.OnGlobalSettingChanged();
        }

        if (modeChanged)
        {
            Instance?.OnPlayModeChanged();
        }
        Instance?.OnToggleChanged(nextEnabled);
        Entry.Overlay?.RefreshFromExternalConfig();
        return (nextEnabled, nextMode);
    }

    private static readonly Regex BbCodeRegex = new Regex(@"\[[^\]]+\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Lockstep mapping from compiled <see cref="SpireHost.Driver.CardSelectKind"/> to pure-C#
    /// <see cref="BotTheSpire.Protocol.CardSelectKind"/>.
    /// </summary>
    internal static BotTheSpire.Protocol.CardSelectKind ToProtocolCardSelectKind(CardSelectKind kind) => kind switch
    {
        CardSelectKind.Unknown => BotTheSpire.Protocol.CardSelectKind.Unknown,
        CardSelectKind.SimpleGrid => BotTheSpire.Protocol.CardSelectKind.SimpleGrid,
        CardSelectKind.SimpleGridRewards => BotTheSpire.Protocol.CardSelectKind.SimpleGridRewards,
        CardSelectKind.CombatPile => BotTheSpire.Protocol.CardSelectKind.CombatPile,
        CardSelectKind.Hand => BotTheSpire.Protocol.CardSelectKind.Hand,
        CardSelectKind.HandDiscard => BotTheSpire.Protocol.CardSelectKind.HandDiscard,
        CardSelectKind.HandUpgrade => BotTheSpire.Protocol.CardSelectKind.HandUpgrade,
        CardSelectKind.DeckUpgrade => BotTheSpire.Protocol.CardSelectKind.DeckUpgrade,
        CardSelectKind.DeckTransform => BotTheSpire.Protocol.CardSelectKind.DeckTransform,
        CardSelectKind.DeckEnchant => BotTheSpire.Protocol.CardSelectKind.DeckEnchant,
        CardSelectKind.DeckRemoval => BotTheSpire.Protocol.CardSelectKind.DeckRemoval,
        CardSelectKind.DeckGeneric => BotTheSpire.Protocol.CardSelectKind.DeckGeneric,
        CardSelectKind.ChooseACard => BotTheSpire.Protocol.CardSelectKind.ChooseACard,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unmapped SpireHost.Driver.CardSelectKind"),
    };

    private sealed class CachedEval
    {
        public EvalSurface Surface { get; init; }
        public ulong BoardSig { get; init; }
        public int Seat { get; init; }
        public int Floor { get; init; }
        public int Round { get; init; }
        public IReadOnlyList<LegalAction> Actions { get; init; } = Array.Empty<LegalAction>();
        public TcpBrain.ActionEvalResult Eval { get; init; }
        public IReadOnlyList<CardCreationResult>? CardRewardOptions { get; init; }
        public IReadOnlyList<CardRewardAlternative>? CardRewardAlts { get; init; }
        public IReadOnlyList<RestSiteOption>? RestOptions { get; init; }
        public EventModel? EventRef { get; init; }
        public IReadOnlyList<EventOption>? EventOptions { get; init; }
        public IReadOnlyList<MapPoint>? MapCandidates { get; init; }
        public MerchantInventory? ShopInventory { get; init; }
        public IReadOnlyList<RelicModel>? RelicOptions { get; init; }
        public bool IsChooseRelicOverlay { get; init; }
        public BotSelectionPrompt? CardSelectPrompt { get; init; }
        public IReadOnlyList<CardModel>? CardSelectOptions { get; init; }
        public List<List<CardModel>>? CardSelectMembers { get; init; }
        public BotSelectionRules CardSelectRules { get; init; }
        public int CardSelectPickedCount { get; init; }
        public IReadOnlyList<IReadOnlyList<CardModel>>? BundleOptions { get; init; }
        public bool BundleCanSkip { get; init; }
    }

    private static bool _bypassNextIntercept;
    private static int _bypassRestOptionIndex = -1;
    private static int _bypassEventOptionIndex = -1;
    private static MerchantEntry? _bypassShopEntry;

    private readonly Config _cfg;
    private readonly AiSeatCoordinator _coord;
    private readonly TutorWhatIfOverlay _overlay;
    private ITutorExplainer _explainer;

    private CachedEval? _cached;
    private CachedEval? _lastPreConfirmCardSelect;
    private bool _lastBundlePreviewOpen;
    private int _lastBundlePreviewIndex = -1;
    private ulong _inflightSig;
    private EvalSurface _inflightSurface;
    private long _latestCardSelectRequestId;
    private int _evalGeneration;
    private ulong _lastPollMs;
    private bool _forceImmediateRefresh;
    private bool _wasPeekOccluded;
    private ulong _rewardsCachedSig;
    private ulong _rewardsInflightSig;
    private IReadOnlyList<LegalAction> _rewardsActions = Array.Empty<LegalAction>();
    private float[]? _rewardsProbs;
    private int _rewardsSeat = -1;
    private int _rewardsFloor;
    private RewardsSet? _skippedForRewardsSet;
    private readonly HashSet<Reward> _skippedRewards = new HashSet<Reward>(ReferenceEqualityComparer.Instance);
    private bool _hintKeyWasDown;
    private bool _hintRequestInFlight;
    private bool _loggedReadyForRun;

    // "Skip Tutor This Turn" / "Mute This Screen" / "Mute Map Coach" state
    private int _mutedCombatFloor = -1;
    private int _mutedCombatRound = -1;
    private ulong _mutedScreenSig;
    private int _mutedMapCoachFloor = -1;
    private ulong _lastCoachedRouteSig;
    private ulong _lastFilmRoomEvalSig;
    private EvalSurface _lastFilmRoomEvalSurface;
    private float _lastFilmRoomPwinPct = -1f;
    private int _lastFilmRoomPwinFloor = -1;

    // Golf / Retroactive Mode session scorecard & double-grade guard
    private readonly TutorGolfSessionStats _golfStats = new TutorGolfSessionStats();
    private ulong _lastGolfGradedSig;
    private EvalSurface _lastGolfGradedSurface;

    private CancellationTokenSource? _upgradeCts;

    public TutorGolfSessionStats GolfStats => _golfStats;

    public ITutorExplainer Explainer
    {
        get => _explainer;
        set => _explainer = value ?? new LocalTacticalExplainer();
    }

    public TutorWhatIfController(Config cfg, AiSeatCoordinator coord, TutorWhatIfOverlay overlay, ITutorExplainer? explainer = null)
    {
        _cfg = cfg;
        _coord = coord;
        _overlay = overlay;
        _explainer = explainer ?? new LocalTacticalExplainer();
        Instance = this;
    }

    public static void Install(Harmony h)
    {
        // Surfaces 1-4: Combat (PlayCard & EndTurn), Card Reward, Rest Site
        PatchPrefix(h, typeof(CardModel), nameof(CardModel.TryManualPlay), nameof(TryManualPlayPrefix));
        PatchPrefix(h, typeof(NEndTurnButton), "CallReleaseLogic", nameof(EndTurnCallReleaseLogicPrefix));
        PatchPrefix(h, typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.SelectCard), nameof(CardRewardSelectCardPrefix));
        PatchPrefix(h, typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OnAlternateRewardSelected), nameof(CardRewardAltPrefix));
        PatchPostfix(h, typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OnAlternateRewardSelected), nameof(CardRewardAltPostfix));
        PatchPrefix(h, typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption), nameof(RestChooseLocalOptionPrefix));

        // Surface 5: Neow & Events (UI click before ClearOptions + synchronizer direct call)
        PatchPrefix(h, typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked), nameof(EventOptionButtonClickedPrefix));
        PatchPrefix(h, typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption), nameof(EventChooseLocalOptionPrefix));

        // Surface 6: Map Pathing (cross-version v0.114+/v0.115 vs v0.111)
#if STS2_V0111
        PatchPrefix(h, typeof(NMapScreen), nameof(NMapScreen.OnMapPointSelectedLocally), nameof(MapPointSelectedLocallyPrefix));
        PatchPrefix(h, typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue), nameof(MapVoteRequestEnqueuePrefix));
#else
        PatchPrefix(h, typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor), nameof(MapOnLocalPlayerVotedForPrefix));
#endif
        PatchPostfix(h, typeof(NMapScreen), nameof(NMapScreen.SetTravelEnabled), nameof(MapSetTravelEnabledPostfix));
        PatchPostfix(h, typeof(NMapScreen), "set_IsTravelEnabled", nameof(MapSetTravelEnabledPostfix));
        PatchPostfix(h, typeof(NMapScreen), "set_IsOpen", nameof(MapSetOpenPostfix));
        PatchPostfix(h, typeof(NMapScreen), nameof(NMapScreen.Open), nameof(MapOpenedPostfix));

        // Surface 6: Merchant Shop (cross-version v0.114+/v0.115 vs v0.111)
#if STS2_V0111
        PatchPrefix(h, typeof(MerchantEntry), nameof(MerchantEntry.OnTryPurchaseWrapper), nameof(ShopOnTryPurchaseWrapperPrefix));
#else
        PatchPrefix(h, typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry), nameof(ShopPurchaseLocalEntryPrefix));
#endif

        // Surface 7: Boss & Treasure Chest Relics
        PatchPrefix(h, typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally), nameof(TreasurePickRelicLocallyPrefix));
        PatchPrefix(h, typeof(NChooseARelicSelection), nameof(NChooseARelicSelection.SelectHolder), nameof(ChooseRelicSelectHolderPrefix));

        // Surface 8: Card Selections (ChooseACard pick + skip, plus single-card Deck Upgrade/Transform/Enchant/Removal commit)
        PatchPrefix(h, typeof(NChooseACardSelectionScreen), nameof(NChooseACardSelectionScreen.SelectHolder), nameof(ChooseACardSelectHolderPrefix));
        PatchPrefix(h, typeof(NChooseACardSelectionScreen), nameof(NChooseACardSelectionScreen.OnSkipButtonReleased), nameof(ChooseACardSkipPrefix));
        PatchPrefix(h, typeof(NDeckUpgradeSelectScreen), nameof(NDeckUpgradeSelectScreen.ConfirmSelection), nameof(DeckUpgradeConfirmPrefix));
        PatchPrefix(h, typeof(NDeckCardSelectScreen), nameof(NDeckCardSelectScreen.ConfirmSelection), nameof(DeckCardConfirmPrefix));
        PatchPrefix(h, typeof(NDeckEnchantSelectScreen), nameof(NDeckEnchantSelectScreen.ConfirmSelection), nameof(DeckEnchantConfirmPrefix));
        PatchPrefix(h, typeof(NDeckTransformSelectScreen), nameof(NDeckTransformSelectScreen.CompleteSelection), nameof(DeckTransformCompletePrefix));

        // Surface 9: Neow / Event Card Bundle / Pack Selection (NChooseABundleSelectionScreen)
        PatchPrefix(h, typeof(NChooseABundleSelectionScreen), nameof(NChooseABundleSelectionScreen.ConfirmSelection), nameof(ChooseBundleConfirmPrefix));
#if !STS2_V0111
        PatchPrefix(h, typeof(NChooseABundleSelectionScreen), nameof(NChooseABundleSelectionScreen.OnSkipButtonReleased), nameof(ChooseBundleSkipPrefix));
#endif
    }

    private static void PatchPrefix(Harmony h, Type targetType, string methodName, string prefixName)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"[Tutor] Could not find {targetType.Name}.{methodName}");
                return;
            }
            MethodInfo? pre = typeof(TutorWhatIfController).GetMethod(prefixName, BindingFlags.NonPublic | BindingFlags.Static);
            if (pre == null) return;
            h.Patch(m, prefix: new HarmonyMethod(pre));
            Log.Info($"[Tutor] Patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] Failed to patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }

    private static void PatchPostfix(Harmony h, Type targetType, string methodName, string postfixName)
    {
        try
        {
            MethodInfo? m = AccessTools.Method(targetType, methodName);
            if (m == null)
            {
                Log.Warn($"[Tutor] Could not find {targetType.Name}.{methodName}");
                return;
            }
            MethodInfo? post = typeof(TutorWhatIfController).GetMethod(postfixName, BindingFlags.NonPublic | BindingFlags.Static);
            if (post == null) return;
            h.Patch(m, postfix: new HarmonyMethod(post));
            Log.Info($"[Tutor] Postfix-patched {targetType.Name}.{methodName}");
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] Failed to postfix-patch {targetType.Name}.{methodName}: {e.Message}");
        }
    }

    private static void MapSetTravelEnabledPostfix(bool __0)
    {
        if (!__0)
        {
            Entry.AutopilotProbOverlay?.ClearIfOccludedNow();
        }
    }

    private static void MapSetOpenPostfix(bool __0)
    {
        if (__0)
        {
            Entry.AutopilotProbOverlay?.ClearIfOccludedNow();
        }
    }

    private static void MapOpenedPostfix()
    {
        Entry.AutopilotProbOverlay?.ClearIfOccludedNow();
    }

    private void ForceImmediateRefresh()
    {
        _lastPollMs = 0UL;
        _forceImmediateRefresh = true;
        _mutedCombatFloor = -1;
        _mutedCombatRound = -1;
        _mutedScreenSig = 0;
        _mutedMapCoachFloor = -1;
        _lastCoachedRouteSig = 0;
    }

    public void OnToggleChanged(bool enabled)
    {
        InvalidateCache();
        if (!enabled)
        {
            _forceImmediateRefresh = false;
            _lastPollMs = 0UL;
            CancelUpgradeCts();
            _overlay.Hide();
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            Entry.TutorGolfOverlay?.HideImmediate();
            _mutedCombatFloor = -1;
            _mutedCombatRound = -1;
            _mutedScreenSig = 0;
            _mutedMapCoachFloor = -1;
            _lastCoachedRouteSig = 0;
        }
        else
        {
            ForceImmediateRefresh();
            _coord.EnsureBrainAwakeForTutor();
        }
        Log.Info($"[Tutor] Live Tutor {(enabled ? "ENABLED" : "DISABLED")} (mode={EffectivePlayMode}, mulligan={IsGolfMulliganEnabled}, threshold={_cfg.TutorBlunderThresholdPct:0.#}%)");
    }

#if !WORKSHOP_BUILD
    internal void InvalidateCacheForDevApi() => InvalidateCache();
#endif

    public void OnPlayModeChanged()
    {
        if (_overlay.IsGolfMulliganMode
            && GolfMulliganFlowHelper.ShouldDismissOpenMulligan(IsTutorEffectivelyEnabled, IsGolfModeActive, IsGolfMulliganEnabled, contextStillValid: true))
        {
            _overlay.Hide();
        }
        if (IsGolfModeActive)
        {
            _forceImmediateRefresh = false;
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            Entry.TutorWhisper?.HideImmediate();
        }
        else
        {
            Entry.TutorGolfOverlay?.HideImmediate();
            if (IsTutorEffectivelyEnabled)
            {
                ForceImmediateRefresh();
                if (_rewardsCachedSig != 0UL && _rewardsProbs != null && _rewardsActions.Count > 0)
                {
                    SyncRewardsBadges();
                }
                else
                {
                    SyncTutorMoveBadges();
                }
            }
        }
        Entry.Overlay?.RefreshFromExternalConfig();
        Log.Info($"[Tutor] PlayMode -> {EffectivePlayMode} (mulligan={IsGolfMulliganEnabled})");
    }

    public void OnSurfacePreferencesChanged()
    {
        int mask = EnabledSurfacesMask;
        bool mapDisabled = !TutorSurfacePreferences.IsEnabled(mask, TutorSurfaceKind.Map);
        if (mapDisabled)
        {
            Entry.TutorMapPathOverlay?.HideImmediate();
            _mutedMapCoachFloor = -1;
            _lastCoachedRouteSig = 0;
        }

        bool activeCachedDisabled = _cached != null && !IsEvalSurfaceEnabled(_cached.Surface);
        bool activeRewardsDisabled = _rewardsCachedSig != 0UL && !TutorSurfacePreferences.IsEnabled(mask, TutorSurfaceKind.Loot);
        bool lastGolfDisabled = _lastGolfGradedSurface != EvalSurface.None && !IsEvalSurfaceEnabled(_lastGolfGradedSurface);
        if (mask == 0 || activeCachedDisabled || activeRewardsDisabled)
        {
            InvalidateCache();
            CancelUpgradeCts();
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            Entry.TutorWhisper?.HideImmediate();
            if (_overlay.IsBlockingModalVisible && (mask == 0 || activeCachedDisabled))
            {
                _overlay.Hide();
            }
        }
        if (mask == 0 || lastGolfDisabled)
        {
            Entry.TutorGolfOverlay?.HideImmediate();
        }

        if (IsTutorEffectivelyEnabled && mask != 0)
        {
            ForceImmediateRefresh();
            _coord.EnsureBrainAwakeForTutor();
            if (_rewardsCachedSig != 0UL && _rewardsProbs != null && _rewardsActions.Count > 0 && TutorSurfacePreferences.IsEnabled(mask, TutorSurfaceKind.Loot))
            {
                SyncRewardsBadges();
            }
            else if (_cached != null && IsEvalSurfaceEnabled(_cached.Surface))
            {
                SyncTutorMoveBadges();
            }
        }
        else if (mask == 0)
        {
            _forceImmediateRefresh = false;
            _lastPollMs = 0UL;
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        }

        Entry.Overlay?.RefreshTutorUiExternal();
        Entry.OptionsOverlay?.RefreshIfVisible();
        Log.Info($"[Tutor] Surfaces -> {TutorSurfacePreferences.FormatSummaryLabel(mask)} ({string.Join(",", TutorSurfacePreferences.MaskToKeys(mask))})");
    }

    private void ClearForDisabledSurface(EvalSurface surface, bool clearRewards = false)
    {
        if (clearRewards)
        {
            ClearRewardsCacheIfStale();
        }
        if (surface != EvalSurface.None)
        {
            if (_cached != null && _cached.Surface == surface)
            {
                _cached = null;
                _evalGeneration++;
                _lastWhisperBoardSig = 0;
                _lastWhisperRow = -1;
                _lastWhisperVerdict = default;
            }
            if (_inflightSurface == surface)
            {
                _inflightSurface = EvalSurface.None;
                _inflightSig = 0;
            }
        }
        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        Entry.TutorWhisper?.HideImmediate();
    }

    public void ResetGolfSession()
    {
        _golfStats.Reset();
        _lastGolfGradedSig = 0;
        _lastGolfGradedSurface = EvalSurface.None;
        Entry.TutorGolfOverlay?.HideImmediate();
        Entry.Overlay?.RefreshTutorGolfStats();
    }

    public void OpenLastGolfReview()
    {
        if (!IsTutorEffectivelyEnabled || Entry.IsSmokeTest) return;
        TutorGolfVerdict? verdict = _golfStats.LastVerdict;
        if (verdict != null)
        {
            OpenGolfReview(verdict);
            return;
        }
        _overlay.ShowInfoHint(
            "⛳ Golf Mode · 0 Moves",
            "Play blind with zero pre-move spoilers — every non-forced move you commit is graded automatically (★ Best, ✓ Good, ?! Inaccuracy, ?? Blunder) and tracked in your Run Accuracy % here.");
    }

    public void OpenGolfReview(TutorGolfVerdict verdict)
    {
        if (verdict == null || !IsTutorEffectivelyEnabled || Entry.IsSmokeTest) return;
        Entry.TutorGolfOverlay?.HideImmediate();
        _overlay.ShowGolfReview(verdict, _golfStats);
    }

    public void OnShowMoveBadgesChanged()
    {
        if (!IsTutorEffectivelyEnabled || IsGolfModeActive || !_cfg.ShowTutorMoveBadges || Entry.IsSmokeTest)
        {
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            return;
        }
        ForceImmediateRefresh();
        if (_rewardsCachedSig != 0UL && _rewardsProbs != null && _rewardsActions.Count > 0)
        {
            SyncRewardsBadges();
        }
        else
        {
            SyncTutorMoveBadges();
        }
    }

    private static AutopilotDecisionSurface MapEvalSurface(EvalSurface s) => s switch
    {
        EvalSurface.Combat => AutopilotDecisionSurface.Combat,
        EvalSurface.CardReward => AutopilotDecisionSurface.CardReward,
        EvalSurface.RestSite => AutopilotDecisionSurface.Campfire,
        EvalSurface.Event => AutopilotDecisionSurface.Event,
        EvalSurface.Map => AutopilotDecisionSurface.Map,
        EvalSurface.Shop => AutopilotDecisionSurface.Shop,
        EvalSurface.Relic => AutopilotDecisionSurface.Relic,
        EvalSurface.CardSelect => AutopilotDecisionSurface.CardSelect,
        EvalSurface.Bundle => AutopilotDecisionSurface.Bundle,
        _ => AutopilotDecisionSurface.None,
    };

    private void EnsureTutorBadgesSyncedForCached(RunState run)
    {
        if (IsGolfModeActive || !_cfg.ShowTutorMoveBadges || Entry.IsSmokeTest || _cached == null) return;
        AutopilotProbOverlay? overlay = Entry.AutopilotProbOverlay;
        if (overlay == null) return;
        if (!IsEvalSurfaceEnabled(_cached.Surface))
        {
            overlay.ClearIfFromTutor();
            return;
        }
        AutopilotDecisionSurface surf = MapEvalSurface(_cached.Surface);
        if (surf == AutopilotDecisionSurface.None) return;
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(
                AutopilotProbOverlay.ToOcclusionSurfaceKind(surf),
                AutopilotProbOverlay.CaptureOcclusionSnapshot()))
        {
            overlay.ClearIfFromTutor();
            return;
        }
        if (!overlay.IsShowingTutorSnapshot(surf, BadgeSnapshotSigFor(_cached)))
        {
            SyncTutorMoveBadges(run);
        }
    }

    /// <summary>
    /// Identity of the painted badge snapshot for <paramref name="ce"/>. Equals the eval sig everywhere except Shop,
    /// where the live Merchant view (Shopkeeper vs open inventory) is mixed in because the anchors depend on it.
    /// </summary>
    private static ulong BadgeSnapshotSigFor(CachedEval ce)
    {
        return ce.Surface == EvalSurface.Shop
            ? ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ce.BoardSig, AutopilotProbOverlay.ReadLiveMerchantView())
            : ce.BoardSig;
    }

    private void SyncTutorMoveBadges(RunState? run = null)
    {
        FeedFilmRoomPwinFromCached(run);

        AutopilotProbOverlay? overlay = Entry.AutopilotProbOverlay;
        if (overlay == null) return;

        bool isAfk = AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;
        if (isAfk) return;

        if (IsGolfModeActive
            || !MoveBadgeVisibility.ShouldFeedFromTutor(isAfk, IsTutorEffectivelyEnabled, _cfg.ShowTutorMoveBadges)
            || Entry.IsSmokeTest)
        {
            overlay.ClearIfFromTutor();
            return;
        }

        CachedEval? ce = _cached;
        if (ce == null || ce.Actions == null || ce.Actions.Count == 0 || ce.Eval.ActionProbs == null || ce.Eval.ActionProbs.Length == 0)
        {
            overlay.ClearIfFromTutor();
            return;
        }
        if (!IsEvalSurfaceEnabled(ce.Surface))
        {
            overlay.ClearIfFromTutor();
            return;
        }

        RunState? activeRun = run ?? (RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null);
        if (activeRun == null || activeRun.IsGameOver)
        {
            overlay.ClearIfFromTutor();
            return;
        }

        AutopilotDecisionSurface surface = MapEvalSurface(ce.Surface);
        if (surface == AutopilotDecisionSurface.None)
        {
            overlay.ClearIfFromTutor();
            return;
        }
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(
                AutopilotProbOverlay.ToOcclusionSurfaceKind(surface),
                AutopilotProbOverlay.CaptureOcclusionSnapshot()))
        {
            overlay.ClearIfFromTutor();
            return;
        }

        overlay.UpdateLiveProbabilitiesFromTutor(
            surface,
            activeRun,
            ce.Actions,
            ce.Eval.ActionProbs,
            boardSig: BadgeSnapshotSigFor(ce),
            seatFilter: ce.Surface == EvalSurface.Combat ? ce.Seat : -1,
            restOptions: ce.RestOptions,
            eventOptions: ce.EventOptions,
            relicOptions: ce.RelicOptions,
            cardSelectMembers: ce.CardSelectMembers,
            actionLogits: ce.Eval.ActionLogits);
    }

    public void Shutdown()
    {
        InvalidateCache();
        ClearSkippedRewards();
        CancelUpgradeCts();
        _overlay.Hide();
        if (ReferenceEquals(Instance, this)) Instance = null;
    }

    private void InvalidateCache()
    {
        _evalGeneration++;
        _cached = null;
        _lastPreConfirmCardSelect = null;
        _lastBundlePreviewOpen = false;
        _lastBundlePreviewIndex = -1;
        _inflightSig = 0;
        _inflightSurface = EvalSurface.None;
        _latestCardSelectRequestId = 0;
        TutorSurfaceRegistry.ResetGapCache();
        _rewardsCachedSig = 0UL;
        _rewardsInflightSig = 0UL;
        _rewardsActions = Array.Empty<LegalAction>();
        _rewardsProbs = null;
        _rewardsSeat = -1;
        _rewardsFloor = 0;
        _hintRequestInFlight = false;
        _bypassRestOptionIndex = -1;
        _bypassEventOptionIndex = -1;
        _bypassShopEntry = null;
        _lastWhisperBoardSig = 0;
        _lastWhisperRow = -1;
        _lastWhisperVerdict = default;
        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
    }

    private void ClearStaleForNoChoiceSurface(EvalSurface surface)
    {
        if (_cached != null && _cached.Surface == surface)
        {
            _cached = null;
            _evalGeneration++;
            _lastWhisperBoardSig = 0;
            _lastWhisperRow = -1;
            _lastWhisperVerdict = default;
        }
        if (_inflightSurface == surface)
        {
            _inflightSurface = EvalSurface.None;
            _inflightSig = 0;
        }
        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
    }

    public void OnRunCleanup()
    {
        _scope.OnRunEnded();
        InvalidateCache();
        CancelUpgradeCts();
        _overlay.Hide();
        _mutedCombatFloor = -1;
        _mutedCombatRound = -1;
        _mutedScreenSig = 0;
        _mutedMapCoachFloor = -1;
        _wasPeekOccluded = false;
        _lastCoachedRouteSig = 0;
        _lastFilmRoomEvalSig = 0;
        _lastFilmRoomEvalSurface = EvalSurface.None;
        _lastFilmRoomPwinPct = -1f;
        _lastFilmRoomPwinFloor = -1;
        _loggedReadyForRun = false;
        ResetGolfSession();
    }

    private void FeedFilmRoomPwinFromCached(RunState? run)
    {
        CachedEval? ce = _cached;
        if (ce == null || Entry.IsSmokeTest) return;
        if (ce.BoardSig == _lastFilmRoomEvalSig && ce.Surface == _lastFilmRoomEvalSurface) return;
        float cal = ce.Eval.CalibratedPwin;
        if (!float.IsFinite(cal) || cal < 0f) return;

        RunState? activeRun = run ?? (RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null);
        if (activeRun == null || activeRun.IsGameOver) return;

        _lastFilmRoomEvalSig = ce.BoardSig;
        _lastFilmRoomEvalSurface = ce.Surface;

        float pwinPct = Math.Clamp(cal * 100f, 0f, 100f);
        float prevPct = _lastFilmRoomPwinPct;
        int prevFloor = _lastFilmRoomPwinFloor;
        float deltaPp = prevPct >= 0f ? (pwinPct - prevPct) : 0f;
        _lastFilmRoomPwinPct = pwinPct;
        _lastFilmRoomPwinFloor = ce.Floor;

        FilmRoomTracker.Instance.RecordPwinSample(activeRun, ce.Seat, pwinPct, ce.Surface.ToString(), deltaPp);

        // In 1P Solo (where AiSeatCoordinator is inactive), detect major human clutches (+15pp on same floor)
        if (AiPartyRun.Current == null && prevPct >= 0f && prevFloor == ce.Floor && deltaPp >= FilmRoomAccumulator.ClutchThresholdPp)
        {
            Player? localPlayer = (ce.Seat >= 0 && ce.Seat < activeRun.Players.Count) ? activeRun.Players[ce.Seat] : null;
            string ch = Config.NormalizeChar(localPlayer?.Character?.Id.Entry);
            FilmRoomTracker.Instance.RecordDecisionOutcome(
                seatIndex: ce.Seat,
                isBot: false,
                countTowardGmAgreement: false,
                agreedWithGm: true,
                pwinBeforePct: prevPct,
                pwinAfterPct: pwinPct,
                deltaPp: deltaPp,
                act: Math.Max(1, activeRun.CurrentActIndex + 1),
                floor: Math.Max(1, activeRun.TotalFloor),
                roomName: ce.Surface.ToString(),
                character: ch,
                actorName: "You",
                playedLabel: $"{ce.Surface} Clutch",
                whyText: $"Win probability surged {deltaPp:+0.0}pp on Floor {Math.Max(1, activeRun.TotalFloor)}!",
                captureScreenshotOnMoment: true,
                recordSparklinePoint: false);
        }
    }

    private static void RecordFilmRoomHumanAgreed(RunState run, Player localPlayer, int localSeat, CachedEval ce)
    {
        if (Entry.IsSmokeTest) return;
        float pwinPct = (float.IsFinite(ce.Eval.CalibratedPwin) && ce.Eval.CalibratedPwin >= 0f)
            ? Math.Clamp(ce.Eval.CalibratedPwin * 100f, 0f, 100f)
            : FilmRoomTracker.Instance.LastKnownPwinPct;
        FilmRoomTracker.Instance.RecordHumanTutorDecision(
            run: run,
            localPlayer: localPlayer,
            seatIndex: localSeat,
            agreedWithGm: true,
            pwinBeforePct: pwinPct,
            pwinAfterPct: pwinPct,
            deltaPp: 0f,
            playedLabel: "",
            gmPickLabel: "",
            gmProbPct: ce.Eval.TopActionProb * 100f);
    }

    private void CancelUpgradeCts()
    {
        CancellationTokenSource? old = _upgradeCts;
        _upgradeCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private static void ExecuteBypassed(Action action)
    {
        _bypassNextIntercept = true;
        try
        {
            action();
        }
        finally
        {
            _bypassNextIntercept = false;
        }
    }

    // =========================================================================
    //  Main-Thread Background Evaluation Pre-Warmer (Zero Frame-Stutter!)
    // =========================================================================

    public void Tick()
    {
        // Frame-accurate Hotkey 'H' edge detection (BEFORE the 160ms background-poll throttle!)
        bool hDown = Input.IsPhysicalKeyPressed(Key.H);
        bool hEdge = hDown && !_hintKeyWasDown;
        _hintKeyWasDown = hDown;

        if (!IsTutorEffectivelyEnabled || Entry.IsSmokeTest)
        {
            if (_cached != null) InvalidateCache();
            else Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            if (!Entry.IsSmokeTest) TickShinigamiSeatProbe();
            return;
        }

        if (hEdge && !IsHotkeySuppressed())
        {
            if (_overlay.IsHintMode)
            {
                _overlay.Hide();
                return;
            }
            if (!_overlay.IsBlockingModalVisible)
            {
                if (IsGolfModeActive
                    && Entry.TutorGolfOverlay?.IsMistakeCardVisible == true
                    && _golfStats.LastVerdict != null)
                {
                    OpenGolfReview(_golfStats.LastVerdict);
                    return;
                }
                RequestActiveHint(fromHotkey: true);
                return;
            }
        }

        if (_overlay.IsBlockingModalVisible) return;

        TutorOverlayOcclusionSnapshot occ = AutopilotProbOverlay.CaptureOcclusionSnapshot();
        bool nowPeekOccluded = TutorOverlayOcclusionHelper.IsPeekOccluded(occ);
        if (TutorOverlayOcclusionHelper.ShouldForceRefreshOnPeekClose(_wasPeekOccluded, nowPeekOccluded))
        {
            // Restore cached pills on the exact frame a Map / Deck / Pile / Pause / Inspect peek closes.
            _forceImmediateRefresh = true;
        }
        _wasPeekOccluded = nowPeekOccluded;

        ulong now = Time.GetTicksMsec();
        if (!TutorScreenRefreshHelper.ShouldAllowPoll(_lastPollMs, now, TutorScreenRefreshHelper.DefaultPollIntervalMs, _forceImmediateRefresh))
        {
            return;
        }
        _forceImmediateRefresh = false;
        _lastPollMs = now;

        if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
        {
            if (_cached != null || _rewardsCachedSig != 0UL || _loggedReadyForRun || _skippedRewards.Count > 0 || _skippedForRewardsSet != null)
            {
                InvalidateCache();
                ClearSkippedRewards();
                _mutedCombatFloor = -1;
                _mutedCombatRound = -1;
                _mutedScreenSig = 0;
                _mutedMapCoachFloor = -1;
                _lastCoachedRouteSig = 0;
                _loggedReadyForRun = false;
            }
            return;
        }

        TcpBrain? tcp = _coord.EnsureBrainAwakeForTutor();
        if (tcp == null)
        {
            return;
        }

        TryPrecomputeActiveSurface(tcp, rm, run, localPlayer, localSeat);
    }

    // ---- 👁 Shinigami Eyes local-seat probe -------------------------------------------------------------
    // Live Tutor ON already evaluates the local seat on every board change (and those evaluations feed the
    // telemetry hub). With Tutor OFF nothing ever infers the human's own seat, so the player's card / enemy
    // attention web would stay empty. While Shinigami capture is ON (and only then) this re-uses the Tutor's
    // single-seat combat encode + Temp=0 evaluation once per board change, off-thread, at most one in flight.
    private const ulong ShinigamiProbeIntervalMs = 300UL;
    private ulong _shinigamiProbeMs;
    private ulong _shinigamiProbeSig;
    private int _shinigamiProbeInflight;

    private void TickShinigamiSeatProbe()
    {
        if (!ShinigamiTelemetryHub.CaptureEnabled)
        {
            _shinigamiProbeSig = 0;
            return;
        }
        ulong now = Time.GetTicksMsec();
        if (now - _shinigamiProbeMs < ShinigamiProbeIntervalMs) return;
        _shinigamiProbeMs = now;
        if (Volatile.Read(ref _shinigamiProbeInflight) != 0) return;
        if (_coord.Brain is not TcpBrain tcp) return; // never wakes or swaps a brain just for the HUD

        try
        {
            if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat)) return;
            CombatManager? cm = CombatManager.Instance;
            if (cm == null || !cm.IsInProgress) return;
            CombatState? cs = cm.DebugOnlyGetState();
            if (cs == null
                || cs.CurrentSide != CombatSide.Player
                || !localPlayer.Creature.IsAlive
                || cm.IsPlayerReadyToEndTurn(localPlayer)
                || rm.ActionExecutor.IsRunning
                || HasBlockingOverlay())
            {
                return;
            }

            ulong sig = ComputeCombatSig(run, cs, localPlayer);
            if (sig == _shinigamiProbeSig) return;
            var (frame, actions) = tcp.EncodeCombatOnMainThread(run, cs, localPlayer, localSeat);
            if (frame == null || actions.Count == 0) return;
            _shinigamiProbeSig = sig;
            string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
            Interlocked.Exchange(ref _shinigamiProbeInflight, 1);
            _ = Task.Run(() =>
            {
                try { tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat); }
                catch { }
                finally { Interlocked.Exchange(ref _shinigamiProbeInflight, 0); }
            });
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _shinigamiProbeInflight, 0);
            Log.Warn($"[Shinigami] local-seat probe failed: {ex.Message}");
        }
    }

    private void TryPrecomputeActiveSurface(TcpBrain tcp, RunManager rm, RunState run, Player localPlayer, int localSeat)
    {
        TutorOverlayOcclusionSnapshot occ = AutopilotProbOverlay.CaptureOcclusionSnapshot();
        TutorSurfaceRegistry.ObserveTopOverlay(run);
        if (TutorOverlayOcclusionHelper.ShouldSuppressForPassiveMapOrModal(occ))
        {
            // Keep _cached warm across passive Map peeks (e.g., Map opened during Combat) and
            // Capstone/Inspect views (Deck, Piles, Pause, Settings, InspectCard/Relic) so pills
            // stay cleanly hidden with zero ping-pong and reappear instantly once closed.
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            return;
        }

        // 1. Choose-A-Relic overlay (Boss / Ancient / Event relic selection) on top of overlay stack?
        if (TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Relic, occ)
            && TryGetActiveChooseRelicScreen(out NChooseARelicSelection? relicScreen, out IReadOnlyList<RelicModel>? chooseRelics)
            && relicScreen != null && chooseRelics != null && chooseRelics.Count >= 2)
        {
            ClearRewardsCacheIfStale();
            if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics))
            {
                ClearForDisabledSurface(EvalSurface.Relic);
                return;
            }
            TryPrecomputeRelics(tcp, run, localPlayer, localSeat, chooseRelics, isChooseRelicOverlay: true, seatVotes: null);
            return;
        }

        // 2. Card Reward screen open on top of overlay stack?
        if (TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.CardReward, occ)
            && TryGetActiveCardRewardScreen(out NCardRewardSelectionScreen? crScreen) && crScreen != null)
        {
            ClearRewardsCacheIfStale();
            if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
            {
                ClearForDisabledSurface(EvalSurface.CardReward);
                return;
            }
            TryPrecomputeCardReward(tcp, rm, run, localPlayer, localSeat, crScreen);
            return;
        }

        // 2b. Choose-A-Bundle screen (Neow / Event "Choose 1 of N Card Packs") on top of overlay stack?
        if (TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Bundle, occ)
            && TryGetActiveBundleScreen(out NChooseABundleSelectionScreen? bundleScreen, out IReadOnlyList<IReadOnlyList<CardModel>>? bundles, out bool bundleCanSkip)
            && bundleScreen != null && bundles != null && bundles.Count > 0)
        {
            ClearRewardsCacheIfStale();
            if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
            {
                ClearForDisabledSurface(EvalSurface.Bundle);
                return;
            }
            TryPrecomputeBundle(tcp, run, localPlayer, localSeat, bundleScreen, bundles, bundleCanSkip);
            return;
        }
        else if (!occ.IsMapOpen
            && ((_cached != null && _cached.Surface == EvalSurface.Bundle) || _inflightSurface == EvalSurface.Bundle))
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Bundle);
            _lastBundlePreviewOpen = false;
            _lastBundlePreviewIndex = -1;
        }

        // 3. Card Selection screen (Smith Upgrade, Shop/Event Removal, HandDiscard, CombatPile, ChooseACard, Enchant, Transform)?
        if (TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.CardSelect, occ))
        {
            if (TryGetActiveCardSelect(localPlayer, out BotSelectionPrompt? csPrompt, out List<CardModel> csRaw, out List<CardModel> csPicked)
                && csPrompt != null && csRaw.Count > 0)
            {
                ClearRewardsCacheIfStale();
                if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
                {
                    ClearForDisabledSurface(EvalSurface.CardSelect);
                    return;
                }
                TryPrecomputeCardSelect(tcp, run, localPlayer, localSeat, csPrompt, csRaw, csPicked);
                return;
            }
            if (occ.IsCardSelectTop)
            {
                // Fail-loud visibility: a CardSelect screen is visibly open on NOverlayStack without a captured prompt (#108/#109).
                TutorSurfaceRegistry.ObserveTopOverlay(run);
            }
        }

        // 4. Map Screen open (can overlay Rest / Event / Shop / Post-Combat!)
        if (TryGetActiveMapScreen(run, occ, out _, out List<MapPoint> mapCandidates))
        {
            ClearRewardsCacheIfStale();
            if (!IsSurfaceEnabled(TutorSurfaceKind.Map))
            {
                ClearForDisabledSurface(EvalSurface.Map);
                return;
            }
            TryPrecomputeMap(tcp, run, localPlayer, localSeat, mapCandidates);
            return;
        }

        // 4b. Post-Combat Loot / Rewards Screen (NRewardsScreen: Gold, Potions, Relics, Card Rewards, Proceed!)
        if (TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Reward, occ)
            && TryGetActiveRewardsScreen(out NRewardsScreen? rewardsScreen) && rewardsScreen != null)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.Loot))
            {
                ClearForDisabledSurface(EvalSurface.None, clearRewards: true);
                return;
            }
            TryPrecomputeRewards(tcp, rm, run, localPlayer, localSeat, rewardsScreen);
            return;
        }
        ClearRewardsCacheIfStale();

        // 5. Active Combat — local human's turn, no blocking overlay, Map peek, or action running
        CombatManager? cm = CombatManager.Instance;
        if (cm != null && cm.IsInProgress)
        {
            CombatState? cs = cm.DebugOnlyGetState();
            if (cs != null
                && cs.CurrentSide == CombatSide.Player
                && localPlayer.Creature.IsAlive
                && !cm.IsPlayerReadyToEndTurn(localPlayer)
                && !rm.ActionExecutor.IsRunning
                && TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Combat, occ))
            {
                if (!IsSurfaceEnabled(TutorSurfaceKind.Combat))
                {
                    ClearForDisabledSurface(EvalSurface.Combat);
                    return;
                }
                TryPrecomputeCombat(tcp, run, cs, localPlayer, localSeat);
            }
            else if (TutorOverlayOcclusionHelper.IsNonOverlaySurfaceOccluded(occ))
            {
                Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            }
            return;
        }

        if (TutorOverlayOcclusionHelper.IsNonOverlaySurfaceOccluded(occ))
        {
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            return;
        }

        // 6. Treasure Room chest relic picking (when >= 2 relics are offered!)
        if (TryGetActiveTreasureRelics(rm, run, out IReadOnlyList<RelicModel>? tRelics, out List<int>? seatVotes)
            && tRelics != null && tRelics.Count >= 2)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics))
            {
                ClearForDisabledSurface(EvalSurface.Relic);
                return;
            }
            TryPrecomputeRelics(tcp, run, localPlayer, localSeat, tRelics, isChooseRelicOverlay: false, seatVotes: seatVotes);
            return;
        }

        // 7. Rest Site room
        if (run.CurrentRoom is RestSiteRoom && rm.RestSiteSynchronizer != null)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.RestSite))
            {
                ClearForDisabledSurface(EvalSurface.RestSite);
                return;
            }
            TryPrecomputeRestSite(tcp, run, localPlayer, localSeat, rm.RestSiteSynchronizer);
            return;
        }

        // 8. Neow & Events room
        if (run.CurrentRoom is EventRoom && rm.EventSynchronizer != null)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.Events))
            {
                ClearForDisabledSurface(EvalSurface.Event);
                return;
            }
            TryPrecomputeEvent(tcp, run, localPlayer, localSeat, rm.EventSynchronizer);
            return;
        }

        // 9. Merchant Shop room
        if (run.CurrentRoom is MerchantRoom)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.Shop))
            {
                ClearForDisabledSurface(EvalSurface.Shop);
                return;
            }
            MerchantInventory? inv = GetLocalShopInventory(rm, localPlayer);
            if (inv != null)
            {
                TryPrecomputeShop(tcp, run, localPlayer, localSeat, inv);
            }
        }
    }

    private static bool IsHotkeySuppressed()
    {
        bool modifierHeld = Input.IsKeyPressed(Key.Ctrl)
            || Input.IsKeyPressed(Key.Meta)
            || Input.IsKeyPressed(Key.Alt)
            || Input.IsKeyPressed(Key.Shift);
        bool inRun = RunManager.Instance?.IsInProgress == true && RunManager.Instance.State?.IsGameOver != true;
        bool modalOpen = Entry.BugReportModal?.IsVisible == true
            || Entry.OptionsOverlay?.IsVisible == true
            || Entry.TutorSurfacesModal?.IsVisible == true
            || Entry.BotHub?.IsVisible == true
            || Entry.AiAbandonConfirmModal?.IsVisible == true
            || HasOpenCapstoneScreen();
        return !HotkeyPolicy.CanFireSingleLetterHotkey(
            inActiveRun: inRun,
            isSmokeTest: Entry.IsSmokeTest,
            anyTextInputFocused: IsTextInputFocused(),
            modifierHeld: modifierHeld,
            chatActive: Entry.Comms?.IsChatActive == true,
            blockingModalOpen: modalOpen);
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

    private static bool IsTextInputFocused()
    {
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            Control? focused = tree?.Root?.GetViewport()?.GuiGetFocusOwner();
            return focused is LineEdit or TextEdit
                || AiCommsInputGate.IsTextInputControlTypeName(focused?.GetType().Name);
        }
        catch
        {
            return false;
        }
    }

    private void TryPrecomputeCombat(TcpBrain tcp, RunState run, CombatState combat, Player localPlayer, int localSeat)
    {
        ulong sig = ComputeCombatSig(run, combat, localPlayer);
        if (_cached != null && _cached.Surface == EvalSurface.Combat && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.Combat && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeCombatOnMainThread(run, combat, localPlayer, localSeat);
        if (frame == null || actions.Count <= 1)
        {
            // Forced End Turn (0 playable cards & 0 usable potions): clear stale pre-play cache & badges immediately!
            ClearStaleForNoChoiceSurface(EvalSurface.Combat);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Combat;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        int round = combat.RoundNumber;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Combat && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    // Guard against mid-flight combat mutations (e.g., player played their last card while
                    // inference was running) so stale pre-play pills can NEVER resurrect after the play.
                    CombatManager? liveCm = CombatManager.Instance;
                    CombatState? liveCs = (liveCm != null && liveCm.IsInProgress) ? liveCm.DebugOnlyGetState() : null;
                    if (liveCs == null
                        || liveCs.CurrentSide != CombatSide.Player
                        || liveCm!.IsPlayerReadyToEndTurn(localPlayer)
                        || ComputeCombatSig(run, liveCs, localPlayer) != sig)
                    {
                        return;
                    }

                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Combat,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = round,
                        Actions = actions,
                        Eval = res.Value,
                    };
                    SyncTutorMoveBadges(run);
                    if (!_loggedReadyForRun)
                    {
                        _loggedReadyForRun = true;
                        string modeTag = AiPartyRun.Current == null ? "1P-Solo" : $"{run.Players.Count}P-Coop";
                        string topLbl = FormatCombatLegalAction(actions[res.Value.TopActionRow], localPlayer);
                        float aggProb = SumEquivalentProb(EvalSurface.Combat, actions, res.Value, res.Value.TopActionRow);
                        Log.Info($"[Tutor] Live Tutor pre-warmed ({modeTag}, Floor {floor} R{round}, {actions.Count} actions, #1={topLbl} {aggProb:P0}, brain={tcp.Name})");
                    }
                }
            }).CallDeferred();
        });
    }

    private void ClearRewardsCacheIfStale()
    {
        if (_rewardsCachedSig != 0UL || _rewardsInflightSig != 0UL || _rewardsActions.Count > 0 || _rewardsProbs != null)
        {
            _rewardsCachedSig = 0UL;
            _rewardsInflightSig = 0UL;
            _rewardsActions = Array.Empty<LegalAction>();
            _rewardsProbs = null;
            _rewardsSeat = -1;
            _rewardsFloor = 0;
        }
    }

    private void ClearStaleStandardCacheForRewards()
    {
        if (_cached != null || _inflightSig != 0 || _inflightSurface != EvalSurface.None)
        {
            // Cancel any stale non-Reward in-flight callback only when no Reward lookahead is in flight.
            if (_rewardsInflightSig == 0UL)
            {
                _evalGeneration++;
            }
            _cached = null;
            _inflightSig = 0;
            _inflightSurface = EvalSurface.None;
            _lastWhisperBoardSig = 0;
            _lastWhisperRow = -1;
            _lastWhisperVerdict = default;
        }
    }

    private static bool TryGetActiveRewardsScreen(out NRewardsScreen? screen)
    {
        screen = null;
        TutorOverlayOcclusionSnapshot occ = AutopilotProbOverlay.CaptureOcclusionSnapshot();
        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(TutorOverlaySurfaceKind.Reward, occ))
            return false;
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack == null || !GodotObject.IsInstanceValid(stack)) return false;
        if (stack.Peek() is NRewardsScreen rs && GodotObject.IsInstanceValid(rs))
        {
            screen = rs;
            return true;
        }
        return false;
    }

    private static RewardsSet? GetActiveRewardsSet(RunManager rm, int localSeat)
    {
        RewardsSetSynchronizer? rss = rm.RewardsSetSynchronizer;
        if (rss == null || rss._rewardStates == null || localSeat < 0 || localSeat >= rss._rewardStates.Count)
            return null;
        var stack = rss._rewardStates[localSeat].rewardsStack;
        if (stack == null || stack.Count == 0) return null;
        RewardsSet set = stack[stack.Count - 1].set;
        return rss.IsRewardsSetCompleted(set) ? null : set;
    }

    private readonly struct PendingCardRewardLookahead
    {
        public int ActionIndex { get; init; }
        public byte[] Frame { get; init; }
        public bool[] IsSkipAlt { get; init; }
    }

    private void ClearSkippedRewards()
    {
        _skippedRewards.Clear();
        _skippedForRewardsSet = null;
    }

    private void MarkRewardSkipped(RewardsSet set, Reward reward)
    {
        if (!ReferenceEquals(_skippedForRewardsSet, set))
        {
            _skippedRewards.Clear();
            _skippedForRewardsSet = set;
        }
        if (_skippedRewards.Add(reward))
        {
            _rewardsCachedSig = 0UL;
            _rewardsInflightSig = 0UL;
            _forceImmediateRefresh = true;
        }
    }

    private bool IsRewardSkipped(NRewardsScreen screen, Reward? rw)
    {
        if (rw == null) return false;
        if (_skippedRewards.Contains(rw)) return true;
        List<Control>? skippedBtns = screen._skippedRewardButtons;
        if (skippedBtns != null)
        {
            for (int i = 0; i < skippedBtns.Count; i++)
            {
                if (skippedBtns[i] is NRewardButton nb && ReferenceEquals(nb.Reward, rw))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSkipCardRewardAlternative(IReadOnlyList<CardRewardAlternative>? alts, int altIndex)
    {
        if (alts == null || altIndex < 0 || altIndex >= alts.Count) return false;
        CardRewardAlternative? alt = alts[altIndex];
        if (alt == null) return false;
        return alt.AfterSelected == PostAlternateCardRewardAction.EndSelectionAndDoNotCompleteReward
            || string.Equals(alt.OptionId, "Skip", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<CardRewardAlternative>? SafeGenerateCardRewardAlts(CardReward cr)
    {
        try
        {
            return CardRewardAlternative.Generate(cr) ?? Array.Empty<CardRewardAlternative>();
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] CardRewardAlternative.Generate failed during rewards lookahead: {e.Message}");
            return null;
        }
    }

    private static bool HasLiveEnabledRewardButton(NRewardsScreen screen, Reward? rw)
    {
        if (rw == null || screen._rewardButtons == null) return false;
        foreach (Control ctrl in screen._rewardButtons)
        {
            if (ctrl is NRewardButton nb
                && GodotObject.IsInstanceValid(nb)
                && !nb.IsQueuedForDeletion()
                && nb.IsEnabled
                && ReferenceEquals(nb.Reward, rw))
            {
                return true;
            }
        }
        foreach (Control ctrl in screen._rewardButtons)
        {
            if (ctrl is NRewardButton nb
                && GodotObject.IsInstanceValid(nb)
                && !nb.IsQueuedForDeletion()
                && nb.IsEnabled
                && nb.Reward != null
                && !nb.Reward.SuccessfullySelected
                && nb.Reward.GetType() == rw.GetType()
                && (screen._skippedRewardButtons == null || !screen._skippedRewardButtons.Contains(nb)))
            {
                return true;
            }
        }
        return false;
    }

    private ulong ComputeRewardsSig(RunState run, Player localPlayer, NRewardsScreen screen, RewardsSet? set, bool proceedEnabled)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0x2E7AUL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Gold);
        h = HashMix(h, localPlayer.HasOpenPotionSlots ? 1UL : 0UL);
        h = HashMix(h, screen._isTerminal ? 1UL : 0UL);
        h = HashMix(h, proceedEnabled ? 1UL : 0UL);
        if (set != null)
        {
            h = HashMix(h, (ulong)set.Id);
            h = HashMix(h, (ulong)set.Rewards.Count);
            for (int i = 0; i < set.Rewards.Count; i++)
            {
                Reward rw = set.Rewards[i];
                if (rw == null) { h = HashMix(h, 0UL); continue; }
                h = HashStr(h, rw.GetType().Name);
                h = HashMix(h, rw.SuccessfullySelected ? 1UL : 0UL);
                h = HashMix(h, IsRewardSkipped(screen, rw) ? 1UL : 0UL);
                h = HashMix(h, HasLiveEnabledRewardButton(screen, rw) ? 1UL : 0UL);
                if (rw is GoldReward gr) h = HashMix(h, (ulong)gr.Amount);
                else if (rw is RelicReward rr) h = HashStr(h, rr.Relic?.Id?.Entry);
                else if (rw is PotionReward pr) h = HashStr(h, pr.Potion?.Id?.Entry);
                else if (rw is CardReward cr)
                {
                    h = HashMix(h, cr.CanSkip ? 1UL : 0UL);
                    h = HashMix(h, cr.CanReroll ? 1UL : 0UL);
                    List<CardCreationResult>? cards = cr._cards;
                    int cc = cards?.Count ?? 0;
                    h = HashMix(h, (ulong)cc);
                    for (int j = 0; j < cc; j++)
                    {
                        CardModel? c = cards![j]?.Card;
                        h = HashStr(h, c?.Id?.Entry);
                        h = HashMix(h, (ulong)(c?.CurrentUpgradeLevel ?? 0));
                    }
                }
            }
        }
        return h == 0UL ? 1UL : h;
    }

    private void SyncRewardsBadges(RunState? run = null)
    {
        AutopilotProbOverlay? overlay = Entry.AutopilotProbOverlay;
        if (overlay == null) return;

        bool isAfk = AiPartyRun.Current?.IsLocalSeatAfkAutopilot == true;
        if (isAfk) return;

        if (IsGolfModeActive
            || !IsSurfaceEnabled(TutorSurfaceKind.Loot)
            || !MoveBadgeVisibility.ShouldFeedFromTutor(isAfk, IsTutorEffectivelyEnabled, _cfg.ShowTutorMoveBadges)
            || Entry.IsSmokeTest)
        {
            overlay.ClearIfFromTutor();
            return;
        }

        if (_rewardsCachedSig == 0UL || _rewardsActions.Count == 0 || _rewardsProbs == null || _rewardsProbs.Length == 0)
        {
            overlay.ClearIfFromTutor();
            return;
        }

        RunState? activeRun = run ?? (RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null);
        if (activeRun == null || activeRun.IsGameOver)
        {
            overlay.ClearIfFromTutor();
            return;
        }

        if (!TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(
                TutorOverlaySurfaceKind.Reward,
                AutopilotProbOverlay.CaptureOcclusionSnapshot()))
        {
            overlay.ClearIfFromTutor();
            return;
        }

        overlay.UpdateLiveProbabilitiesFromTutor(
            AutopilotDecisionSurface.Reward,
            activeRun,
            _rewardsActions,
            _rewardsProbs,
            boardSig: _rewardsCachedSig);
    }

    private void TryPrecomputeRewards(
        TcpBrain tcp,
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        NRewardsScreen screen)
    {
        ClearStaleStandardCacheForRewards();
        RewardsSet? set = GetActiveRewardsSet(rm, localSeat);
        if (!ReferenceEquals(_skippedForRewardsSet, set))
        {
            _skippedRewards.Clear();
            _skippedForRewardsSet = set;
        }

        bool proceedEnabled = screen._proceedButton != null
            && GodotObject.IsInstanceValid(screen._proceedButton)
            && screen._proceedButton.IsEnabled;

        ulong sig = ComputeRewardsSig(run, localPlayer, screen, set, proceedEnabled);
        if (_rewardsCachedSig == sig && _rewardsActions.Count > 0 && _rewardsProbs != null)
        {
            AutopilotProbOverlay? ov = Entry.AutopilotProbOverlay;
            if (ov != null && !ov.IsShowingTutorSnapshot(AutopilotDecisionSurface.Reward, sig))
            {
                SyncRewardsBadges(run);
            }
            return;
        }
        if (_rewardsInflightSig == sig) return;

        var (frame, actions, itemKinds) = tcp.EncodeRewardsOnMainThread(
            run, localPlayer, localSeat, set, screen._isTerminal, proceedEnabled);
        if (actions.Count == 0)
        {
            ClearRewardsCacheIfStale();
            Entry.AutopilotProbOverlay?.ClearIfFromTutor();
            return;
        }

        // Layer 2 (anti-loop skipped memory + missing/claimed live button parity) + Layer 1 (CardReward lookahead).
        bool anyLiveRewardBtn = false;
        if (screen._rewardButtons != null)
        {
            foreach (Control ctrl in screen._rewardButtons)
            {
                if (ctrl is NRewardButton nb && GodotObject.IsInstanceValid(nb) && !nb.IsQueuedForDeletion() && nb.IsEnabled)
                {
                    anyLiveRewardBtn = true;
                    break;
                }
            }
        }
        var hints = new RewardItemHints[actions.Count];
        List<PendingCardRewardLookahead>? cardLookaheads = null;
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction act = actions[i];
            if (act.Verb != Verb.ChooseOption || act.Source.Object is not Reward rw) continue;

            if (IsRewardSkipped(screen, rw) || (anyLiveRewardBtn && !HasLiveEnabledRewardButton(screen, rw)))
            {
                hints[i] = new RewardItemHints { IsSkipped = true };
                continue;
            }

            if (itemKinds[i] == RewardItemKind.CardReward
                && rw is CardReward cr
                && cr._cards != null
                && cr._cards.Count > 0)
            {
                IReadOnlyList<CardRewardAlternative>? alts = SafeGenerateCardRewardAlts(cr);
                if (alts == null) continue;
                var (crFrame, crActions) = tcp.EncodeCardRewardOnMainThread(run, cr, localSeat, alts);
                if (crActions.Count == 0) continue;

                var isSkipAlt = new bool[crActions.Count];
                bool anySkip = false;
                for (int r = 0; r < crActions.Count; r++)
                {
                    if (crActions[r].Verb == Verb.ChooseOption
                        && IsSkipCardRewardAlternative(alts, crActions[r].Source.Index))
                    {
                        isSkipAlt[r] = true;
                        anySkip = true;
                    }
                }

                if (!anySkip)
                {
                    // Mandatory draft (CanSkip == false): guaranteed TakePreferred without an extra RPC.
                    hints[i] = new RewardItemHints
                    {
                        IsSkipped = false,
                        Lookahead = CardRewardLookaheadState.TakePreferred,
                        SkipProb = 0f,
                        TakeProb = 1f,
                    };
                    continue;
                }

                if (crFrame != null)
                {
                    cardLookaheads ??= new List<PendingCardRewardLookahead>(2);
                    cardLookaheads.Add(new PendingCardRewardLookahead
                    {
                        ActionIndex = i,
                        Frame = crFrame,
                        IsSkipAlt = isSkipAlt,
                    });
                }
            }
        }

        bool needsCardLookahead = cardLookaheads != null && cardLookaheads.Count > 0;
        bool needsRewardModel = frame != null && RewardTutorHelper.NeedsRewardModelProbs(itemKinds, hints);

        // If no off-thread evaluation is needed (trivial Proceed, all remaining rewards skipped, or offline fallback),
        // normalize deterministically right now on the main thread with zero round-trip latency.
        if (actions.Count <= 1 || (!needsCardLookahead && !needsRewardModel))
        {
            float[] syncProbs = new float[actions.Count];
            TacticalSanityOverrides.NormalizeRewardProbs(itemKinds, null, hints, syncProbs);
            _rewardsInflightSig = 0UL;
            _rewardsCachedSig = sig;
            _rewardsActions = actions;
            _rewardsProbs = syncProbs;
            _rewardsSeat = localSeat;
            _rewardsFloor = run.TotalFloor;
            SyncRewardsBadges(run);
            return;
        }

        _rewardsInflightSig = sig;
        int gen = _evalGeneration;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            if (cardLookaheads != null)
            {
                for (int k = 0; k < cardLookaheads.Count; k++)
                {
                    PendingCardRewardLookahead lk = cardLookaheads[k];
                    TcpBrain.ActionEvalResult? crRes = tcp.EvaluateSeatActionsOffThread(lk.Frame, charEntry, localSeat);
                    hints[lk.ActionIndex] = RewardTutorHelper.SummarizeCardRewardLookahead(
                        crRes?.ActionProbs,
                        crRes?.TopActionRow ?? -1,
                        lk.IsSkipAlt);
                }
            }

            TcpBrain.ActionEvalResult? res = (frame != null && RewardTutorHelper.NeedsRewardModelProbs(itemKinds, hints))
                ? tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat)
                : null;
            float[] normProbs = new float[actions.Count];
            TacticalSanityOverrides.NormalizeRewardProbs(itemKinds, res?.ActionProbs, hints, normProbs);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_rewardsInflightSig != sig) return;
                _rewardsInflightSig = 0UL;
                if (!TryGetActiveRewardsScreen(out _)) return;
                RunManager? liveRm = RunManager.Instance;
                if (liveRm == null || !ReferenceEquals(GetActiveRewardsSet(liveRm, localSeat), set)) return;
                ClearStaleStandardCacheForRewards();
                _rewardsCachedSig = sig;
                _rewardsActions = actions;
                _rewardsProbs = normProbs;
                _rewardsSeat = localSeat;
                _rewardsFloor = run.TotalFloor;
                SyncRewardsBadges(run);
            }).CallDeferred();
        });
    }

    private void TryPrecomputeCardReward(
        TcpBrain tcp,
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        NCardRewardSelectionScreen screen)
    {
        IReadOnlyList<CardCreationResult> options = screen._options ?? Array.Empty<CardCreationResult>();
        IReadOnlyList<CardRewardAlternative> alts = screen._extraOptions ?? Array.Empty<CardRewardAlternative>();
        if (options.Count == 0) return;

        ulong sig = ComputeCardRewardSig(run, options, alts);
        if (_cached != null && _cached.Surface == EvalSurface.CardReward && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.CardReward && _inflightSig == sig) return;

        CardReward? backing = FindBackingCardReward(rm, localSeat, screen);
        if (backing == null) return;

        var (frame, actions) = tcp.EncodeCardRewardOnMainThread(run, backing, localSeat, alts);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.CardReward);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.CardReward;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.CardReward && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.CardReward,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        CardRewardOptions = options,
                        CardRewardAlts = alts,
                    };
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    private void TryPrecomputeRestSite(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        RestSiteSynchronizer sync)
    {
        IReadOnlyList<RestSiteOption> opts = sync.GetLocalOptions();
        if (opts == null || opts.Count < 2)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.RestSite);
            return;
        }
        int enabledCount = 0;
        for (int i = 0; i < opts.Count; i++)
        {
            if (opts[i].IsEnabled) enabledCount++;
        }
        if (enabledCount < 2)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.RestSite);
            return;
        }

        ulong sig = ComputeRestSiteSig(run, localPlayer, opts);
        if (_cached != null && _cached.Surface == EvalSurface.RestSite && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.RestSite && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeRestOnMainThread(run, localPlayer, localSeat, opts);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.RestSite);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.RestSite;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.RestSite && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.RestSite,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        RestOptions = opts,
                    };
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    private static EventModel? TryGetLocalEventSafe(EventSynchronizer? esync)
    {
        if (esync == null) return null;
        try
        {
            return esync.GetLocalEvent();
        }
        catch
        {
            // STS2's EventSynchronizer._events can still be empty on frame 0 when entering Floor 1 EventRoom
            return null;
        }
    }

    private void TryPrecomputeEvent(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        EventSynchronizer esync)
    {
        EventModel? ev = TryGetLocalEventSafe(esync);
        if (ev == null || ev.IsFinished)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Event);
            return;
        }
        IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
        int unlockedCount = 0;
        for (int i = 0; i < opts.Count; i++)
        {
            if (opts[i] != null && !opts[i].IsLocked && !opts[i].IsProceed) unlockedCount++;
        }
        if (unlockedCount < 2)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Event);
            return;
        }

        ulong sig = ComputeEventSig(run, localPlayer, ev, esync);
        if (_cached != null && _cached.Surface == EvalSurface.Event && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.Event && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeEventOnMainThread(run, localPlayer, localSeat, ev, esync);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Event);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Event;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Event && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Event,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        EventRef = ev,
                        EventOptions = opts,
                    };
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    private void TryPrecomputeMap(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        List<MapPoint> candidates)
    {
        if (candidates == null || candidates.Count < 2)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Map);
            return;
        }

        ulong sig = ComputeMapSig(run, localPlayer, candidates);
        if (_cached != null && _cached.Surface == EvalSurface.Map && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.Map && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeMapOnMainThread(run, localSeat, candidates);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Map);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Map;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        List<MapPoint> candCopy = new List<MapPoint>(candidates);

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Map && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Map,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        MapCandidates = candCopy,
                    };
                    SyncTutorMoveBadges(run);
                    Entry.TutorMapPathOverlay?.OnMapSpireNetEvalReady();
                }
            }).CallDeferred();
        });
    }

    /// <summary>
    /// Exposes the currently cached SpireNet Map entry probabilities and raw logits (if warm for
    /// the open Map Screen) so <see cref="TutorMapPathOverlay"/> can anchor full-Act DAG pathing
    /// directly to SpireNet's policy with zero extra inference overhead.
    /// </summary>
    public bool TryGetCachedMapSpireNetScores(
        out Dictionary<MapCoord, float> probs,
        out Dictionary<MapCoord, float> logits)
    {
        probs = new Dictionary<MapCoord, float>();
        logits = new Dictionary<MapCoord, float>();
        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Map || ce.Actions == null || ce.Actions.Count == 0)
        {
            return false;
        }

        float[]? pArr = ce.Eval.ActionProbs;
        float[]? lArr = ce.Eval.ActionLogits;
        bool any = false;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Source.Object is not MapPoint mp) continue;
            if (pArr != null && i < pArr.Length && float.IsFinite(pArr[i]))
            {
                probs[mp.coord] = pArr[i];
                any = true;
            }
            if (lArr != null && i < lArr.Length && float.IsFinite(lArr[i]))
            {
                logits[mp.coord] = lArr[i];
                any = true;
            }
        }
        return any;
    }

    private void TryPrecomputeShop(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        MerchantInventory inv)
    {
        if (inv == null) return;
        ulong sig = ComputeShopSig(run, localPlayer, inv);
        // The eval cache key is game-state only (the ranking does not depend on whether NMerchantInventory is open);
        // the Merchant view is mixed into the painted-badge identity so opening / closing the inventory re-anchors
        // the cached ranking (Shopkeeper box <-> item-slot boxes) with zero inference.
        ShopTutorTickAction next = ShopTutorSyncHelper.DecideTick(
            hasCachedShopEval: _cached != null && _cached.Surface == EvalSurface.Shop,
            cachedEvalSig: _cached?.BoardSig ?? 0UL,
            hasInflightShopEval: _inflightSurface == EvalSurface.Shop,
            inflightEvalSig: _inflightSig,
            liveEvalSig: sig,
            overlaySnapshotSig: Entry.AutopilotProbOverlay?.ActiveTutorSnapshotSig(AutopilotDecisionSurface.Shop) ?? 0UL,
            liveView: AutopilotProbOverlay.ReadLiveMerchantView());
        if (next == ShopTutorTickAction.None) return;
        if (next == ShopTutorTickAction.RepaintFromCache)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (next == ShopTutorTickAction.AwaitInflight) return;

        var (frame, actions) = tcp.EncodeShopOnMainThread(run, localPlayer, localSeat, inv);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Shop);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Shop;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Shop && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Shop,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        ShopInventory = inv,
                    };
                    // Staleness guard: only paint if the scored game state is still live (a purchase / gold change
                    // while in flight leaves it cached-but-unpainted; the next poll starts a fresh eval). The view at
                    // request time is irrelevant: SyncTutorMoveBadges anchors against, and stamps, the LIVE view, so a
                    // closed-shop request finishing after the inventory opened lands on the item slots, never the Shopkeeper.
                    if (ShopTutorSyncHelper.ShouldPaintCompletion(sig, LiveShopEvalSigOrZero(localPlayer), AutopilotProbOverlay.ReadLiveMerchantView()))
                    {
                        SyncTutorMoveBadges(run);
                    }
                }
            }).CallDeferred();
        });
    }

    /// <summary>Live game-state Shop sig for <paramref name="localPlayer"/>, or 0 when no live local merchant inventory.</summary>
    private static ulong LiveShopEvalSigOrZero(Player localPlayer)
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            RunState? run = rm != null && rm.IsInProgress ? rm.State : null;
            if (rm == null || run == null || run.IsGameOver || run.CurrentRoom is not MerchantRoom) return 0UL;
            MerchantInventory? inv = GetLocalShopInventory(rm, localPlayer);
            return inv != null ? ComputeShopSig(run, localPlayer, inv) : 0UL;
        }
        catch
        {
            return 0UL;
        }
    }

    /// <summary>
    /// Called by <see cref="AutopilotProbOverlay"/> the frame it drops Shop boxes painted for a different Merchant view
    /// (inventory opened / closed). Re-anchors the cached ranking onto the live view immediately when it still matches
    /// the live game state; otherwise the next poll starts a fresh eval.
    /// </summary>
    public void OnMerchantViewChanged()
    {
        try
        {
            CachedEval? ce = _cached;
            if (ce == null || ce.Surface != EvalSurface.Shop || !IsTutorEffectivelyEnabled) return;
            if (!TryGetLocalHumanContext(out RunManager _, out RunState run, out Player localPlayer, out int localSeat)) return;
            if (ce.Seat != localSeat || LiveShopEvalSigOrZero(localPlayer) != ce.BoardSig) return;
            SyncTutorMoveBadges(run);
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] OnMerchantViewChanged re-anchor failed: {e.Message}");
        }
    }

    private void TryPrecomputeRelics(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        IReadOnlyList<RelicModel> relics,
        bool isChooseRelicOverlay,
        IReadOnlyList<int>? seatVotes)
    {
        if (relics == null || relics.Count < 2)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Relic);
            return;
        }
        ulong sig = ComputeRelicSig(run, localPlayer, relics, isChooseRelicOverlay, seatVotes);
        if (_cached != null && _cached.Surface == EvalSurface.Relic && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.Relic && _inflightSig == sig) return;

        TreasureRoom? troom = run.CurrentRoom as TreasureRoom;
        var (frame, actions) = tcp.EncodeTreasureRelicOnMainThread(run, troom, localSeat, relics, seatVotes);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Relic);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Relic;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        List<RelicModel> relicsCopy = new List<RelicModel>(relics);

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Relic && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Relic,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        RelicOptions = relicsCopy,
                        IsChooseRelicOverlay = isChooseRelicOverlay,
                    };
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    private void TryPrecomputeCardSelect(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        BotSelectionPrompt prompt,
        List<CardModel> raw,
        List<CardModel> pickedSoFar)
    {
        if (prompt == null || raw == null || raw.Count == 0) return;
        ulong sig = ComputeCardSelectSig(run, prompt, raw, pickedSoFar);
        if (_cached != null && _cached.Surface == EvalSurface.CardSelect && _cached.BoardSig == sig)
        {
            EnsureTutorBadgesSyncedForCached(run);
            return;
        }
        if (_inflightSurface == EvalSurface.CardSelect && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeCardSelectOnMainThread(
            run, prompt, localSeat, raw, pickedSoFar,
            out List<CardModel> options,
            out List<List<CardModel>>? members,
            out BotSelectionRules rules);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.CardSelect);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.CardSelect;
        _inflightSig = sig;
        int gen = _evalGeneration;
        TutorEvalRequestToken evalToken = TutorSurfaceRegistry.AllocateEvalToken(gen, sig);
        _latestCardSelectRequestId = evalToken.RequestId;
        int floor = run.TotalFloor;
        int pickedCount = pickedSoFar.Count;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                bool isCurrent = TutorSurfaceRegistry.IsCurrentEvalToken(
                    evalToken,
                    _evalGeneration,
                    _latestCardSelectRequestId,
                    _inflightSig,
                    inflightActive: _inflightSurface == EvalSurface.CardSelect);
                if (!isCurrent) return;
                if (_inflightSurface == EvalSurface.CardSelect && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.CardSelect,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        CardSelectPrompt = prompt,
                        CardSelectOptions = options,
                        CardSelectMembers = members,
                        CardSelectRules = rules,
                        CardSelectPickedCount = pickedCount,
                    };
                    if (pickedCount == 0)
                    {
                        _lastPreConfirmCardSelect = _cached;
                    }
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    private void TryPrecomputeBundle(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        NChooseABundleSelectionScreen screen,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles,
        bool canSkip)
    {
        if (bundles == null || bundles.Count == 0 || (bundles.Count == 1 && !canSkip))
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Bundle);
            return;
        }

        ulong sig = ComputeBundleSig(run, localPlayer, bundles, canSkip);
        bool previewOpen = IsBundlePreviewOpen(screen, out int previewIdx);

        if (_cached != null && _cached.Surface == EvalSurface.Bundle && _cached.BoardSig == sig)
        {
            if (previewOpen != _lastBundlePreviewOpen || previewIdx != _lastBundlePreviewIndex)
            {
                _lastBundlePreviewOpen = previewOpen;
                _lastBundlePreviewIndex = previewIdx;
                SyncTutorMoveBadges(run);
            }
            else
            {
                EnsureTutorBadgesSyncedForCached(run);
            }
            return;
        }
        if (_inflightSurface == EvalSurface.Bundle && _inflightSig == sig) return;

        var (frame, actions) = tcp.EncodeBundleOnMainThread(run, localPlayer, localSeat, bundles, canSkip);
        if (frame == null || actions.Count <= 1)
        {
            ClearStaleForNoChoiceSurface(EvalSurface.Bundle);
            return;
        }

        Entry.AutopilotProbOverlay?.ClearIfFromTutor();
        _inflightSurface = EvalSurface.Bundle;
        _inflightSig = sig;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        var bundlesCopy = CopyBundlesList(bundles);
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                if (_evalGeneration != gen) return;
                if (_inflightSurface == EvalSurface.Bundle && _inflightSig == sig)
                {
                    _inflightSig = 0;
                    _inflightSurface = EvalSurface.None;
                }
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Bundle,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        BundleOptions = bundlesCopy,
                        BundleCanSkip = canSkip,
                    };
                    _lastBundlePreviewOpen = IsBundlePreviewOpen(screen, out _lastBundlePreviewIndex);
                    SyncTutorMoveBadges(run);
                }
            }).CallDeferred();
        });
    }

    // =========================================================================
    //  Harmony Interception Hooks (Non-Destructive, Re-Entrancy Guarded!)
    // =========================================================================

    private static bool TryManualPlayPrefix(CardModel __instance, Creature? target, ref bool __result)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (__instance == null || !ReferenceEquals(__instance.Owner, localPlayer))
                return true;

            // Let illegal card plays fall through to STS2's own feedback/FTUE cleanly
            if (!__instance.CanPlayTargeting(target))
                return true;

            CombatManager? cm = CombatManager.Instance;
            CombatState? combat = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
            if (combat == null || combat.CurrentSide != CombatSide.Player)
                return true;

            if (ctrl.IsCombatTurnMuted(run.TotalFloor, combat.RoundNumber))
            {
                ctrl.InvalidateCacheForPostAction();
                return true;
            }

            if (ctrl.TryInterceptCombatPlayCard(rm, run, combat, localPlayer, localSeat, __instance, target))
            {
                // Returning false with __result = false causes NCardPlay.TryPlayCard to call
                // CancelPlayCard() and cleanly snap the card back into the player's hand!
                __result = false;
                return false;
            }

            // Legal card play is executing now: immediately clear stale pre-play combat badges & cache
            // so old End Turn % pills never linger while the card resolves or if 0 playable moves remain.
            ctrl.InvalidateCacheForPostAction();
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] TryManualPlayPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool EndTurnCallReleaseLogicPrefix(NEndTurnButton __instance)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            CombatManager? cm = CombatManager.Instance;
            CombatState? combat = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
            if (combat == null || combat.CurrentSide != CombatSide.Player)
                return true;

            // Never intercept UNDO End Turn!
            if (cm!.IsPlayerReadyToEndTurn(localPlayer))
                return true;

            if (ctrl.IsCombatTurnMuted(run.TotalFloor, combat.RoundNumber))
                return true;

            if (ctrl.TryInterceptCombatEndTurn(rm, run, combat, localPlayer, localSeat, __instance))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] EndTurnCallReleaseLogicPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool CardRewardSelectCardPrefix(NCardRewardSelectionScreen __instance, NCardHolder cardHolder)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null || cardHolder == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptCardReward(__instance, run, localPlayer, localSeat, pickedHolder: cardHolder, altIndex: -1))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] CardRewardSelectCardPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool CardRewardAltPrefix(NCardRewardSelectionScreen __instance, int index)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptCardReward(__instance, run, localPlayer, localSeat, pickedHolder: null, altIndex: index))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] CardRewardAltPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static void CardRewardAltPostfix(NCardRewardSelectionScreen __instance, int index, bool __runOriginal)
    {
        if (!__runOriginal) return;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return;

        try
        {
            IReadOnlyList<CardRewardAlternative>? alts = __instance._extraOptions;
            if (!IsSkipCardRewardAlternative(alts, index)) return;
            if (!TryGetLocalHumanContext(out RunManager rm, out _, out _, out int localSeat)) return;
            RewardsSet? set = GetActiveRewardsSet(rm, localSeat);
            if (set == null) return;
            CardReward? backing = FindBackingCardReward(rm, localSeat, __instance);
            if (backing != null)
            {
                ctrl.MarkRewardSkipped(set, backing);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] CardRewardAltPostfix error: {e.Message}");
        }
    }

    private static bool RestChooseLocalOptionPrefix(RestSiteSynchronizer __instance, int index, ref Task<bool> __result)
    {
        if (_bypassNextIntercept) return true;
        if (_bypassRestOptionIndex == index)
        {
            _bypassRestOptionIndex = -1;
            return true;
        }
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptRestSite(__instance, run, localPlayer, localSeat, index))
            {
                // Returning Task.FromResult(false) lets NRestSiteButton cleanly re-enable campfire buttons!
                __result = Task.FromResult(false);
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] RestChooseLocalOptionPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool EventOptionButtonClickedPrefix(NEventRoom __instance, EventOption option, int index)
    {
        if (_bypassNextIntercept) return true;
        if (_bypassEventOptionIndex == index)
        {
            _bypassEventOptionIndex = -1;
            return true;
        }
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || option == null || option.IsLocked || option.IsProceed) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;
            EventSynchronizer? esync = rm.EventSynchronizer;
            if (esync == null) return true;

            if (ctrl.TryInterceptEvent(esync, run, localPlayer, localSeat, index, viaUiClick: true))
            {
                // Returning false BEFORE NEventRoom.Layout.ClearOptions() keeps all event buttons live!
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] EventOptionButtonClickedPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool EventChooseLocalOptionPrefix(EventSynchronizer __instance, int index)
    {
        if (_bypassNextIntercept) return true;
        if (_bypassEventOptionIndex == index)
        {
            _bypassEventOptionIndex = -1;
            return true;
        }
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptEvent(__instance, run, localPlayer, localSeat, index, viaUiClick: false))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] EventChooseLocalOptionPrefix error (failing open): {e.Message}");
        }
        return true;
    }

#if STS2_V0111
    private static bool MapPointSelectedLocallyPrefix(NMapScreen __instance, NMapPoint point)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || point == null || point.Point == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptMapVote(rm, run, localPlayer, localSeat, point.Point.coord))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] MapPointSelectedLocallyPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool MapVoteRequestEnqueuePrefix(GameAction action)
    {
        if (_bypassNextIntercept) return true;
        if (action is not VoteForMapCoordAction voteAction) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;
            if (!ReferenceEquals(voteAction._player, localPlayer) || !voteAction._destination.HasValue)
                return true;

            if (ctrl.TryInterceptMapVote(rm, run, localPlayer, localSeat, voteAction._destination.Value.coord))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] MapVoteRequestEnqueuePrefix error (failing open): {e.Message}");
        }
        return true;
    }
#else
    private static bool MapOnLocalPlayerVotedForPrefix(MapSelectionSynchronizer __instance, MapCoord coord)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptMapVote(rm, run, localPlayer, localSeat, coord))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] MapOnLocalPlayerVotedForPrefix error (failing open): {e.Message}");
        }
        return true;
    }
#endif

#if STS2_V0111
    private static bool ShopOnTryPurchaseWrapperPrefix(MerchantEntry __instance, MerchantInventory inventory, bool ignoreCost, ref Task<bool> __result)
    {
        if (_bypassNextIntercept || ignoreCost) return true;
        if (ReferenceEquals(_bypassShopEntry, __instance))
        {
            _bypassShopEntry = null;
            return true;
        }
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null || inventory == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;
            if (!ReferenceEquals(inventory.Player, localPlayer))
                return true;

            if (ctrl.TryInterceptShopPurchase(rm, run, localPlayer, localSeat, inventory, __instance))
            {
                __result = Task.FromResult(false);
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ShopOnTryPurchaseWrapperPrefix error (failing open): {e.Message}");
        }
        return true;
    }
#else
    private static bool ShopPurchaseLocalEntryPrefix(MerchantSynchronizer __instance, MerchantEntry entry, ref Task<bool> __result)
    {
        if (_bypassNextIntercept) return true;
        if (ReferenceEquals(_bypassShopEntry, entry))
        {
            _bypassShopEntry = null;
            return true;
        }
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null || entry == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            MerchantInventory? inv = GetLocalShopInventory(rm, localPlayer);
            if (inv == null) return true;

            if (ctrl.TryInterceptShopPurchase(rm, run, localPlayer, localSeat, inv, entry))
            {
                __result = Task.FromResult(false);
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ShopPurchaseLocalEntryPrefix error (failing open): {e.Message}");
        }
        return true;
    }
#endif

    private static bool TreasurePickRelicLocallyPrefix(TreasureRoomRelicSynchronizer __instance, int? index)
    {
        if (_bypassNextIntercept || !index.HasValue) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptTreasureRelic(__instance, rm, run, localPlayer, localSeat, index.Value))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] TreasurePickRelicLocallyPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool ChooseRelicSelectHolderPrefix(NChooseARelicSelection __instance, NRelicBasicHolder relicHolder)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null || relicHolder == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptChooseRelic(__instance, run, localPlayer, localSeat, relicHolder))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ChooseRelicSelectHolderPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool ChooseACardSelectHolderPrefix(NChooseACardSelectionScreen __instance, NCardHolder cardHolder)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null || cardHolder == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptChooseACardSelect(__instance, run, localPlayer, localSeat, cardHolder))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ChooseACardSelectHolderPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool ChooseACardSkipPrefix(NChooseACardSelectionScreen __instance, object[] __args)
    {
        _ = __args;
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            if (ctrl.TryInterceptChooseACardSkip(__instance, run, localPlayer, localSeat))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ChooseACardSkipPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool DeckUpgradeConfirmPrefix(NDeckUpgradeSelectScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptSingleDeckCardCommit(
                __instance, __instance._selectedCards, run, localPlayer, localSeat,
                onCommitOriginal: () => __instance.ConfirmSelection(button!),
                onCancelPreview: () => __instance.CancelSelection(null!)))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] DeckUpgradeConfirmPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool DeckCardConfirmPrefix(NDeckCardSelectScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptSingleDeckCardCommit(
                __instance, __instance._selectedCards, run, localPlayer, localSeat,
                onCommitOriginal: () => __instance.ConfirmSelection(button!),
                onCancelPreview: () => __instance.CancelSelection(null!)))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] DeckCardConfirmPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool DeckEnchantConfirmPrefix(NDeckEnchantSelectScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptSingleDeckCardCommit(
                __instance, __instance._selectedCards, run, localPlayer, localSeat,
                onCommitOriginal: () => __instance.ConfirmSelection(button!),
                onCancelPreview: () => __instance.CancelSelection(null!)))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] DeckEnchantConfirmPrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool DeckTransformCompletePrefix(NDeckTransformSelectScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptSingleDeckCardCommit(
                __instance, __instance._selectedCards, run, localPlayer, localSeat,
                onCommitOriginal: () => __instance.CompleteSelection(button!),
                onCancelPreview: () => __instance.CancelSelection(null!)))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] DeckTransformCompletePrefix error (failing open): {e.Message}");
        }
        return true;
    }

    private static bool ChooseBundleConfirmPrefix(NChooseABundleSelectionScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptChooseBundle(__instance, run, localPlayer, localSeat, isSkip: false, button!))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ChooseBundleConfirmPrefix error (failing open): {e.Message}");
        }
        return true;
    }

#if !STS2_V0111
    private static bool ChooseBundleSkipPrefix(NChooseABundleSelectionScreen __instance, object[] __args)
    {
        if (_bypassNextIntercept) return true;
        TutorWhatIfController? ctrl = Instance;
        if (ctrl == null || __instance == null) return true;

        try
        {
            if (!ctrl.CanInterceptBase(out _, out RunState run, out Player localPlayer, out int localSeat))
                return true;

            NButton? button = GolfMulliganFlowHelper.ExtractFirstArg<NButton>(__args);
            if (ctrl.TryInterceptChooseBundle(__instance, run, localPlayer, localSeat, isSkip: true, button!))
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ChooseBundleSkipPrefix error (failing open): {e.Message}");
        }
        return true;
    }
#endif

    // =========================================================================
    //  Golf / Retroactive Mode Grading & Optional Mid-Air Blunder Mulligan
    // =========================================================================

    private static int CountDistinctLegalChoices(CachedEval ce, Player? localPlayer)
    {
        if (ce == null || ce.Actions == null || ce.Actions.Count == 0) return 0;
        AutopilotDecisionSurface surf = MapEvalSurface(ce.Surface);
        int seatFilter = ce.Surface == EvalSurface.Combat ? ce.Seat : -1;
        bool isShopRugClosed = surf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (seatFilter >= 0 && a.Seat != seatFilter) continue;
            string key = AutopilotProbOverlay.BuildCanonicalActionGroupKey(surf, a, localPlayer, isShopRugClosed);
            if (!string.IsNullOrEmpty(key))
            {
                seen.Add(key);
            }
        }
        return seen.Count;
    }

    private static void ComputeGolfActionMetrics(
        CachedEval ce,
        Player? localPlayer,
        int humanRow,
        int gmRow,
        bool equivalentToGm,
        out float humanProb,
        out float gmProb,
        out float logitGap,
        out bool hasLogitGap,
        out float deltaPwinPp,
        out bool hasCalibratedPwin,
        bool forceGmRow = false)
    {
        TcpBrain.ActionEvalResult eval = ce.Eval;
        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        // forceGmRow: grade against an explicit reference move (e.g. best non-no-op move after skipping useless Defends).
        int effGmRow = forceGmRow ? gmRow : (ranked.Count > 0 ? ranked[0].RepresentativeRow : gmRow);
        if (effGmRow < 0 || effGmRow >= ce.Actions.Count) effGmRow = gmRow;

        gmProb = ResolveGroupedActionProb(ce, ranked, localPlayer, effGmRow);
        humanProb = equivalentToGm ? gmProb : ResolveGroupedActionProb(ce, ranked, localPlayer, humanRow);

        if (eval.ActionLogits != null
            && humanRow >= 0 && humanRow < eval.ActionLogits.Length
            && effGmRow >= 0 && effGmRow < eval.ActionLogits.Length
            && float.IsFinite(eval.ActionLogits[humanRow])
            && float.IsFinite(eval.ActionLogits[effGmRow]))
        {
            hasLogitGap = true;
            logitGap = equivalentToGm ? 0f : MathF.Max(0f, eval.ActionLogits[effGmRow] - eval.ActionLogits[humanRow]);
            if (equivalentToGm)
            {
                deltaPwinPp = 0f;
            }
            else if (ce.Surface == EvalSurface.Map)
            {
                // Map forks only carry policy logits (no calibrated V(s) delta); avoid fabricated -30pp drops (#111).
                deltaPwinPp = TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(humanProb, gmProb);
            }
            else
            {
                deltaPwinPp = TutorGolfGrader.EstimateDeltaPwinPp(logitGap, humanProb, gmProb, hasLogitGap: true);
            }
            hasCalibratedPwin = ce.Surface != EvalSurface.Map;
            return;
        }

        hasLogitGap = false;
        logitGap = 0f;
        if (gmProb <= 0f) gmProb = Math.Clamp(eval.TopActionProb, 0f, 1f);
        if (equivalentToGm)
        {
            humanProb = gmProb;
            deltaPwinPp = 0f;
        }
        else if (ce.Surface == EvalSurface.Map)
        {
            deltaPwinPp = TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(humanProb, gmProb);
        }
        else
        {
            deltaPwinPp = TutorGolfGrader.EstimateDeltaPwinPp(0f, humanProb, gmProb, hasLogitGap: false);
        }
        hasCalibratedPwin = false;
    }

    private void RecordCommittedGolfVerdict(
        RunState run,
        Player localPlayer,
        int localSeat,
        CachedEval ce,
        TutorGolfVerdict verdict)
    {
        if (verdict == null || !verdict.IsRated) return;

        _golfStats.Record(verdict);
        Entry.TutorGolfOverlay?.ShowVerdict(verdict, _golfStats);
        Entry.Overlay?.RefreshTutorGolfStats();

        if (!Entry.IsSmokeTest)
        {
            string surface = string.IsNullOrEmpty(verdict.SurfaceName) ? ce.Surface.ToString() : verdict.SurfaceName;
            string verdictTag = verdict.Grade switch
            {
                TutorMoveGrade.Best => "golf_best",
                TutorMoveGrade.Good => "golf_good",
                TutorMoveGrade.Inaccuracy => "golf_inaccuracy",
                TutorMoveGrade.Blunder => "golf_blunder",
                _ => "golf_unrated",
            };
            BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: verdictTag, action: "graded");

            float pwinBefore = (float.IsFinite(ce.Eval.CalibratedPwin) && ce.Eval.CalibratedPwin >= 0f)
                ? Math.Clamp(ce.Eval.CalibratedPwin * 100f, 0f, 100f)
                : FilmRoomTracker.Instance.LastKnownPwinPct;
            float recordedDelta = (AiPartyRun.Current != null && ce.Surface == EvalSurface.Combat)
                ? 0f
                : -MathF.Max(0f, verdict.DeltaPwinPp);
            FilmRoomTracker.Instance.RecordHumanTutorDecision(
                run: run,
                localPlayer: localPlayer,
                seatIndex: localSeat,
                agreedWithGm: verdict.Grade is TutorMoveGrade.Best or TutorMoveGrade.Good,
                pwinBeforePct: pwinBefore,
                pwinAfterPct: Math.Clamp(pwinBefore + recordedDelta, 0f, 100f),
                deltaPp: recordedDelta,
                playedLabel: verdict.ChosenLabel,
                gmPickLabel: verdict.GmLabel,
                gmProbPct: verdict.GmPct,
                whyText: verdict.IsMistake ? verdict.WhyExplanation : "");
        }

        Log.Info($"[Tutor/Golf] {verdict.SurfaceName}: {verdict.GradeSymbol} {verdict.GradeLabel} (-{verdict.DeltaPwinPp:0.0}pp) "
            + $"[{verdict.ChosenLabel} {verdict.ChosenPct}% vs GM {verdict.GmLabel} {verdict.GmPct}%] | Run Acc={_golfStats.AccuracyPct:0.0}% ({_golfStats.TotalGraded} moves)");
#if !WORKSHOP_BUILD
        try
        {
            TutorGradedForDevApi?.Invoke(
                "golf",
                verdict.SurfaceName ?? "",
                verdict.Grade.ToString(),
                verdict.ChosenPct / 100f,
                verdict.GmPct / 100f,
                verdict.DeltaPwinPp,
                verdict.ChosenLabel ?? "",
                verdict.GmLabel ?? "");
        }
        catch { }
#endif
    }

    /// <summary>
    /// Handles a committed move in Golf / Retroactive Mode:
    ///   - Forced single-choice moves (legalChoices &lt;= 1) are never graded or penalized.
    ///   - Pure Golf (<c>Mulligan = OFF</c>) or non-blunder moves execute immediately (returns <c>false</c>)
    ///     and show a non-blocking grade toast (<c>★ Best</c> / <c>✓ Good</c>) or Oops! Critique Card (<c>?!</c> / <c>??</c>).
    ///   - Golf + <c>Mulligan = ON</c> pauses ONLY on <c>?? Blunder</c> (returns <c>true</c>) to offer
    ///     <c>[↺ Take Back]</c> or <c>[→ Play Anyway]</c>.
    /// </summary>
    private bool HandleGolfMoveDecision(
        RunState run,
        Player localPlayer,
        int localSeat,
        CachedEval ce,
        int humanRow,
        int gmRow,
        bool equivalentToGm,
        string surfaceName,
        string chosenLabel,
        string gmLabel,
        Func<float, float, float, bool, float, TutorCritiqueContext> buildContext,
        Action onCommitOriginal,
        Func<bool> isContextStillValid,
        NoOpEndTurnDecision? noOpEndTurn = null,
        NoOpEndTurnBoard? noOpBoard = null,
        Action? onTakeBack = null,
        Func<bool>? canCommitOriginal = null)
    {
        // Guard against disabled surface & double-firing hooks on the same screen snapshot
        if (!IsEvalSurfaceEnabled(ce.Surface))
        {
            return false;
        }
        if (_lastGolfGradedSurface == ce.Surface && _lastGolfGradedSig == ce.BoardSig)
        {
            return false;
        }

        int distinctChoices = CountDistinctLegalChoices(ce, localPlayer);
        if (distinctChoices <= 1)
        {
            return false;
        }

        // Useless-Defend grace: when every move GM ranks above End Turn is a zero-effect pure-Block play,
        // End Turn is graded as GM-equivalent (★ Best, 0.0pp, 100% move accuracy) against End Turn's own mass.
        bool forgiveNoOp = noOpEndTurn != null && noOpEndTurn.IsForgiven;
        bool regradeNoOp = noOpEndTurn != null && noOpEndTurn.IsRegrade;

        ComputeGolfActionMetrics(
            ce, localPlayer, humanRow, gmRow, equivalentToGm || forgiveNoOp,
            out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap,
            out float deltaPwinPp, out bool hasCalibratedPwin,
            forceGmRow: regradeNoOp);

        if (forgiveNoOp)
        {
            float endTurnProb = Math.Clamp(noOpEndTurn!.EndTurnProb, 0f, 1f);
            humanProb = endTurnProb;
            gmProb = endTurnProb;
            logitGap = 0f;
            deltaPwinPp = 0f;
        }

        float blunderThresholdPp = Config.NormalizeTutorThresholdPct(_cfg.TutorBlunderThresholdPct);
        TutorCritiqueContext ctx = buildContext(humanProb, gmProb, logitGap, hasLogitGap, deltaPwinPp);
        TutorGolfGradeInput gradeInput = new TutorGolfGradeInput
        {
            LegalChoiceCount = distinctChoices,
            ChoseGmTop = equivalentToGm,
            ChosenProb = humanProb,
            BestProb = gmProb,
            DeltaPwinPp = deltaPwinPp,
            HasCalibratedPwin = hasCalibratedPwin,
            BlunderThresholdPp = blunderThresholdPp,
            ChosenLabel = string.IsNullOrWhiteSpace(chosenLabel) ? ctx.HumanActionLabel : chosenLabel,
            GmLabel = string.IsNullOrWhiteSpace(gmLabel) ? ctx.GmActionLabel : gmLabel,
            SurfaceName = surfaceName,
            Floor = Math.Max(1, run.TotalFloor),
            CritiqueContext = ctx,
        };
        TutorGolfVerdict verdict = TutorGolfGrader.GradeMove(TacticalSanityOverrides.ApplyEndTurnForgiveness(gradeInput, noOpEndTurn));

        if (!verdict.IsRated)
        {
            return false;
        }

        if (forgiveNoOp && verdict.Grade == TutorMoveGrade.Best)
        {
            verdict = WithWhyExplanation(verdict, TacticalSanityOverrides.BuildEndTurnForgiveExplanation(noOpEndTurn!, noOpBoard));
            Log.Info(TacticalSanityOverrides.FormatEndTurnForgiveLogLine(noOpEndTurn!, noOpBoard, "Golf"));
        }
        else if (regradeNoOp)
        {
            Log.Info($"[Tutor/Golf] End Turn regraded vs best non-no-op move {noOpEndTurn!.EffectiveBestLabel} ({noOpEndTurn.EffectiveBestProb:P0}) "
                + $"after skipping no-op pure-Block ({noOpEndTurn.FormatSkippedSummary()}): {verdict.GradeSymbol} {verdict.GradeLabel}");
        }

        MulliganActionKind mulliganKind = TutorGolfGrader.ResolveMulliganActionKind(surfaceName, ctx.HumanOptionId, chosenLabel);
        if (!forgiveNoOp
            && TutorGolfGrader.ShouldTriggerMulligan(
                EffectivePlayMode,
                IsGolfMulliganEnabled,
                verdict,
                mulliganKind,
                blunderThresholdPp,
                alreadyBypassed: _bypassNextIntercept))
        {
            CancelUpgradeCts();
            Entry.TutorGolfOverlay?.HideImmediate();
            BotSreTelemetry.RecordTutorEval(surfaceName, cacheHit: true, evalMs: 0.0, verdict: "golf_mulligan", action: "shown");

            ulong sigCap = ce.BoardSig;
            EvalSurface surfCap = ce.Surface;
            _overlay.ShowGolfMulligan(
                verdict,
                ctx,
                onTakeBack: () =>
                {
                    BotSreTelemetry.RecordTutorEval(surfaceName, cacheHit: true, evalMs: 0.0, verdict: "golf_mulligan", action: "take_back");
                    onTakeBack?.Invoke();
                },
                onPlayAnyway: () =>
                {
                    bool valid = isContextStillValid();
                    bool canCommit = valid && (canCommitOriginal?.Invoke() ?? true);
                    if (GolfMulliganFlowHelper.ResolvePlayAnywayOutcome(valid, canCommit) == GolfMulliganPlayAnywayOutcome.AbortStaleNoPenalty)
                    {
                        BotSreTelemetry.RecordTutorEval(surfaceName, cacheHit: true, evalMs: 0.0, verdict: "golf_mulligan", action: "stale_abort");
                        Log.Info($"[Tutor/Golf] Mulligan Play Anyway aborted (stale context, 0 penalty): {verdict.ChosenLabel}");
                        onTakeBack?.Invoke();
                        return;
                    }
                    BotSreTelemetry.RecordTutorEval(surfaceName, cacheHit: true, evalMs: 0.0, verdict: "golf_mulligan", action: "play_anyway");
                    _lastGolfGradedSurface = surfCap;
                    _lastGolfGradedSig = sigCap;
                    RecordCommittedGolfVerdict(run, localPlayer, localSeat, ce, verdict);
                    onCommitOriginal();
                },
                isContextStillValid: isContextStillValid);

            Log.Info($"[Tutor/Golf] Mid-air Mulligan paused ?? Blunder (-{verdict.DeltaPwinPp:0.0}pp): {verdict.ChosenLabel} ({verdict.ChosenPct}%) vs GM {verdict.GmLabel} ({verdict.GmPct}%)");
            return true;
        }

        _lastGolfGradedSurface = ce.Surface;
        _lastGolfGradedSig = ce.BoardSig;
        RecordCommittedGolfVerdict(run, localPlayer, localSeat, ce, verdict);
        return false;
    }

    private static TutorGolfVerdict WithWhyExplanation(TutorGolfVerdict v, string why) => new TutorGolfVerdict
    {
        IsRated = v.IsRated,
        Grade = v.Grade,
        GradeSymbol = v.GradeSymbol,
        GradeLabel = v.GradeLabel,
        ChosenLabel = v.ChosenLabel,
        ChosenPct = v.ChosenPct,
        GmLabel = v.GmLabel,
        GmPct = v.GmPct,
        DeltaPwinPp = v.DeltaPwinPp,
        MoveAccuracyPct = v.MoveAccuracyPct,
        SurfaceName = v.SurfaceName,
        Floor = v.Floor,
        ShortHeadline = v.ShortHeadline,
        WhyExplanation = string.IsNullOrWhiteSpace(why) ? v.WhyExplanation : why,
        CritiqueContext = v.CritiqueContext,
    };

    // =========================================================================
    //  Useless-Defend Grace: End Turn over a zero-effect pure-Block GM pick
    // =========================================================================

    /// <summary>
    /// Builds the game-free inputs for <see cref="GolfNoOpEndTurnHelper.Evaluate"/> from the cached ranked combat eval
    /// and the live board, and returns its decision. Fails closed (<see cref="NoOpEndTurnOutcome.NotApplicable"/>)
    /// on any read error.
    /// </summary>
    private static NoOpEndTurnDecision EvaluateNoOpBlockEndTurn(
        CachedEval ce,
        RunState run,
        CombatState combat,
        Player localPlayer,
        int localSeat,
        out NoOpEndTurnBoard? board)
    {
        board = null;
        try
        {
            List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
            if (ranked.Count == 0) return NoOpEndTurnDecision.NotApplicable("no_ranked_moves");

            var moves = new List<NoOpEndTurnMove>(ranked.Count);
            for (int i = 0; i < ranked.Count; i++)
            {
                int row = ranked[i].RepresentativeRow;
                if (row < 0 || row >= ce.Actions.Count) continue;
                moves.Add(BuildNoOpMove(ce.Actions[row], row, ranked[i].TotalProbability, localPlayer));
            }

            board = BuildNoOpBoard(run, combat, localPlayer, localSeat);
            return TacticalSanityOverrides.EvaluateNoOpEndTurn(moves, board);
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] No-op End Turn evaluation failed (grading normally): {e.Message}");
            return NoOpEndTurnDecision.NotApplicable("exception");
        }
    }

    private static NoOpEndTurnMove BuildNoOpMove(LegalAction act, int row, float prob, Player localPlayer)
    {
        string label = FormatCombatLegalAction(act, localPlayer);
        if (act.Verb == Verb.EndTurn)
        {
            return new NoOpEndTurnMove { Row = row, Probability = prob, Label = label, Kind = NoOpEndTurnMoveKind.EndTurn };
        }
        if (act.Verb != Verb.PlayCard || act.Source.Object is not CardModel card)
        {
            return new NoOpEndTurnMove { Row = row, Probability = prob, Label = label, Kind = NoOpEndTurnMoveKind.Other };
        }

        string cardId = card.Id.Entry ?? "";
        if (!TacticalSanityOverrides.IsWhitelistedPureBlockCardId(cardId))
        {
            // Cheap exit: non-whitelisted cards are never no-ops, no need to read live facts.
            return new NoOpEndTurnMove { Row = row, Probability = prob, Label = label, Kind = NoOpEndTurnMoveKind.PlayCard, CardId = cardId };
        }

        bool incomplete = false;
        string cardType = "";
        string targetType = "";
        bool hasEnchantment = true;
        bool hasAffliction = true;
        bool costsX = true;
        bool retains = true;
        bool turnEndInHand = true;
        var keywords = new List<string>();
        List<string>? varKeys = null;

        try { cardType = card.Type.ToString(); } catch { incomplete = true; }
        try { targetType = card.TargetType.ToString(); } catch { incomplete = true; }
        try { object? ench = card.Enchantment; hasEnchantment = ench != null; } catch { incomplete = true; }
        try { object? aff = card.Affliction; hasAffliction = aff != null; } catch { incomplete = true; }
        try { costsX = card.EnergyCost.CostsX; } catch { incomplete = true; }
        try { retains = card.ShouldRetainThisTurn; } catch { incomplete = true; }
        try { turnEndInHand = card.HasTurnEndInHandEffect; } catch { incomplete = true; }
        try { AppendKeywordNames(card.Keywords, keywords); } catch { incomplete = true; }
        try
        {
            var vars = card.DynamicVars;
            if (vars != null)
            {
                varKeys = new List<string>();
                foreach (string key in vars.Keys) varKeys.Add(key);
            }
        }
        catch { incomplete = true; }

        Creature? tgt = act.Target.Object as Creature;
        bool targetsOther = tgt != null && !ReferenceEquals(tgt, localPlayer.Creature);

        return new NoOpEndTurnMove
        {
            Row = row,
            Probability = prob,
            Label = label,
            Kind = NoOpEndTurnMoveKind.PlayCard,
            CardId = cardId,
            CardType = cardType,
            TargetType = targetType,
            TargetsOtherCreature = targetsOther,
            Keywords = keywords,
            DynamicVarKeys = varKeys,
            HasEnchantment = hasEnchantment,
            HasAffliction = hasAffliction,
            CostsX = costsX,
            RetainsThisTurn = retains,
            HasTurnEndInHandEffect = turnEndInHand,
            FactsIncomplete = incomplete,
        };
    }

    /// <summary>
    /// Version-agnostic keyword reader: handles both collection-shaped (<c>IEnumerable&lt;CardKeyword&gt;</c>) and
    /// flags-enum-shaped keyword properties without depending on the exact STS2 type.
    /// </summary>
    private static void AppendKeywordNames(object? raw, List<string> into)
    {
        if (raw == null) return;
        if (raw is string s)
        {
            AppendSplit(s, into);
            return;
        }
        if (raw is System.Collections.IEnumerable en)
        {
            foreach (object? k in en)
            {
                if (k != null) AppendSplit(k.ToString() ?? "", into);
            }
            return;
        }
        AppendSplit(raw.ToString() ?? "", into);
    }

    private static void AppendSplit(string s, List<string> into)
    {
        foreach (string part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            into.Add(part);
        }
    }

    private static NoOpEndTurnBoard BuildNoOpBoard(RunState run, CombatState combat, Player localPlayer, int localSeat)
    {
        bool incomplete = false;
        int incoming = 0;
        int block = 0;
        bool unknownIntent = false;
        var playerPowers = new List<string>();
        var relics = new List<string>();
        var enemyPowers = new List<string>();
        var hand = new List<string>();
        var piles = new List<string>();
        var allyHands = new List<string>();
        bool handTurnEnd = false;

        try
        {
            incoming = ComputeIncomingDamageToLocal(combat, localPlayer);
            block = localPlayer.Creature.Block;
        }
        catch { incomplete = true; }

        try
        {
            for (int i = 0; i < combat.Enemies.Count; i++)
            {
                Creature e = combat.Enemies[i];
                if (e == null || !e.IsAlive) continue;
                IReadOnlyList<AbstractIntent>? intents = e.Monster?.NextMove?.Intents;
                if (intents == null)
                {
                    unknownIntent = true;
                }
                else
                {
                    for (int k = 0; k < intents.Count; k++)
                    {
                        AbstractIntent? it = intents[k];
                        if (it == null) { unknownIntent = true; continue; }
                        if (it is AttackIntent) continue;
                        string tn = it.GetType().Name;
                        if (tn.Contains("Hidden", StringComparison.OrdinalIgnoreCase)
                            || tn.Contains("Unknown", StringComparison.OrdinalIgnoreCase)
                            || tn.Contains("DeathBlow", StringComparison.OrdinalIgnoreCase))
                        {
                            unknownIntent = true;
                        }
                    }
                }
                foreach (PowerModel p in e.Powers)
                {
                    if (p != null) enemyPowers.Add(p.Id.Entry ?? "");
                }
            }
        }
        catch { incomplete = true; }

        try
        {
            foreach (PowerModel p in localPlayer.Creature.Powers)
            {
                if (p != null) playerPowers.Add(p.Id.Entry ?? "");
            }
        }
        catch { incomplete = true; }

        try
        {
            if (localPlayer.Relics != null)
            {
                foreach (RelicModel rel in localPlayer.Relics)
                {
                    if (rel != null) relics.Add(rel.Id.Entry ?? "");
                }
            }
        }
        catch { incomplete = true; }

        try
        {
            PlayerCombatState? pcs = localPlayer.PlayerCombatState;
            if (pcs == null)
            {
                incomplete = true;
            }
            else
            {
                IReadOnlyList<CardModel> handCards = pcs.Hand.Cards;
                for (int i = 0; i < handCards.Count; i++)
                {
                    CardModel c = handCards[i];
                    if (c == null) continue;
                    string id = c.Id.Entry ?? "";
                    hand.Add(id);
                    piles.Add(id);
                    try { if (c.HasTurnEndInHandEffect) handTurnEnd = true; } catch { incomplete = true; }
                }
                AppendPileIds(pcs.DrawPile?.Cards, piles);
                AppendPileIds(pcs.DiscardPile?.Cards, piles);
            }
        }
        catch { incomplete = true; }

        try
        {
            if (run?.Players != null && run.Players.Count > 1)
            {
                for (int s = 0; s < run.Players.Count; s++)
                {
                    if (s == localSeat) continue;
                    Player ally = run.Players[s];
                    IReadOnlyList<CardModel>? allyHand = ally?.PlayerCombatState?.Hand?.Cards;
                    AppendPileIds(allyHand, allyHands);
                }
            }
        }
        catch { incomplete = true; }

        return new NoOpEndTurnBoard
        {
            IncomingAttackDamage = incoming,
            PlayerBlock = block,
            HasUnknownIntent = unknownIntent,
            PlayerPowerIds = playerPowers,
            PlayerRelicIds = relics,
            EnemyPowerIds = enemyPowers,
            HandCardIds = hand,
            HandHasTurnEndInHandEffect = handTurnEnd,
            CombatPileCardIds = piles,
            AllyHandCardIds = allyHands,
            FactsIncomplete = incomplete,
        };
    }

    private static void AppendPileIds(IReadOnlyList<CardModel>? cards, List<string> into)
    {
        if (cards == null) return;
        for (int i = 0; i < cards.Count; i++)
        {
            CardModel c = cards[i];
            if (c != null) into.Add(c.Id.Entry ?? "");
        }
    }

    // =========================================================================
    //  Instant (< 0.1 ms) Blunder Evaluation & Critique Dispatch
    // =========================================================================

    private bool TryInterceptCombatPlayCard(
        RunManager rm,
        RunState run,
        CombatState combat,
        Player localPlayer,
        int localSeat,
        CardModel humanCard,
        Creature? humanTarget)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.Combat)) return false;
        ulong liveSig = ComputeCombatSig(run, combat, localPlayer);
        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Combat || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = FindCombatCardActionRow(ce.Actions, humanCard, humanTarget);
        if (humanRow < 0) return false;
        bool equivToGm = humanRow == gmRow || AreEquivalentCombatActions(ce.Actions[humanRow], gmAct);

        if (IsGolfModeActive)
        {
            int gFloor = run.TotalFloor;
            int gRound = combat.RoundNumber;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "CombatPlayCard",
                chosenLabel: "",
                gmLabel: "",
                buildContext: (hp, gp, lg, hlg, dp) => BuildCombatContext(
                    TutorDecisionKind.CombatPlayCard,
                    run, combat, localPlayer, localSeat,
                    humanCard, humanTarget,
                    gmAct, humanRow, gmRow,
                    hp, gp, lg, hlg, dp, ce.Eval.CalibratedPwin),
                onCommitOriginal: () => ExecuteBypassed(() =>
                {
                    if (humanCard.CanPlayTargeting(humanTarget))
                    {
                        InvalidateCacheForPostAction();
                        humanCard.TryManualPlay(humanTarget);
                    }
                }),
                isContextStillValid: () => IsCombatStillOnSameTurn(gFloor, gRound, localPlayer),
                canCommitOriginal: () =>
                {
                    IReadOnlyList<CardModel>? hand = localPlayer.PlayerCombatState?.Hand?.Cards;
                    bool inHand = false;
                    if (hand != null)
                    {
                        for (int i = 0; i < hand.Count; i++)
                        {
                            if (ReferenceEquals(hand[i], humanCard)) { inHand = true; break; }
                        }
                    }
                    return inHand && humanCard.CanPlayTargeting(humanTarget);
                });
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = BuildCombatContext(
            TutorDecisionKind.CombatPlayCard,
            run, combat, localPlayer, localSeat,
            humanCard, humanTarget,
            gmAct, humanRow, gmRow,
            humanProb, gmProb, logitGap, hasLogitGap, estDropPct, ce.Eval.CalibratedPwin);

        int floorCap = run.TotalFloor;
        int roundCap = combat.RoundNumber;
        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => ExecuteCombatGmAction(rm, combat, localPlayer, gmAct),
            onPlayAnyway: () => ExecuteBypassed(() =>
            {
                if (humanCard.CanPlayTargeting(humanTarget))
                {
                    InvalidateCacheForPostAction();
                    humanCard.TryManualPlay(humanTarget);
                }
            }),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedCombatFloor = floorCap;
                _mutedCombatRound = roundCap;
                ExecuteBypassed(() =>
                {
                    if (humanCard.CanPlayTargeting(humanTarget))
                    {
                        InvalidateCacheForPostAction();
                        humanCard.TryManualPlay(humanTarget);
                    }
                });
            },
            isValid: () => IsCombatStillOnSameTurn(floorCap, roundCap, localPlayer));

        Log.Info($"[Tutor] Intercepted PlayCard ({ctx.HumanActionLabel}) -> GM prefers ({ctx.GmActionLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptCombatEndTurn(
        RunManager rm,
        RunState run,
        CombatState combat,
        Player localPlayer,
        int localSeat,
        NEndTurnButton endTurnBtn)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.Combat)) return false;
        ulong liveSig = ComputeCombatSig(run, combat, localPlayer);
        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Combat || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Verb == Verb.EndTurn)
            {
                humanRow = i;
                break;
            }
        }
        if (humanRow < 0) return false;
        bool equivToGm = gmAct.Verb == Verb.EndTurn || humanRow == gmRow;

        // Useless-Defend grace: if GM only prefers zero-effect pure-Block plays over End Turn, End Turn is optimal;
        // if a real move still beats End Turn after skipping them, grade/critique against that real move instead.
        NoOpEndTurnDecision noOp = NoOpEndTurnDecision.NotApplicable("gm_is_end_turn");
        NoOpEndTurnBoard? noOpBoard = null;
        if (!equivToGm)
        {
            noOp = EvaluateNoOpBlockEndTurn(ce, run, combat, localPlayer, localSeat, out noOpBoard);
            if (noOp.IsRegrade && noOp.EffectiveBestRow >= 0 && noOp.EffectiveBestRow < ce.Actions.Count)
            {
                gmRow = noOp.EffectiveBestRow;
                gmAct = ce.Actions[gmRow];
            }
            else if (noOp.IsRegrade)
            {
                noOp = NoOpEndTurnDecision.NotApplicable("regrade_row_invalid");
            }
        }

        if (IsGolfModeActive)
        {
            int gFloor = run.TotalFloor;
            int gRound = combat.RoundNumber;
            LegalAction ctxGmAct = gmAct;
            int ctxGmRow = gmRow;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "CombatEndTurn",
                chosenLabel: "End Turn",
                gmLabel: "",
                buildContext: (hp, gp, lg, hlg, dp) => BuildCombatContext(
                    TutorDecisionKind.CombatEndTurn,
                    run, combat, localPlayer, localSeat,
                    humanCard: null, humanTarget: null,
                    ctxGmAct, humanRow, ctxGmRow,
                    hp, gp, lg, hlg, dp, ce.Eval.CalibratedPwin),
                onCommitOriginal: () => ExecuteEndTurnBypassed(rm, combat, localPlayer, endTurnBtn),
                isContextStillValid: () => IsCombatStillOnSameTurn(gFloor, gRound, localPlayer),
                noOpEndTurn: noOp,
                noOpBoard: noOpBoard);
        }

        if (noOp.IsForgiven)
        {
            Log.Info(TacticalSanityOverrides.FormatEndTurnForgiveLogLine(noOp, noOpBoard, "Live"));
            BotSreTelemetry.RecordTutorEval("CombatEndTurn", cacheHit: true, evalMs: 0.0, verdict: "noop_block_forgiven", action: "skipped");
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = BuildCombatContext(
            TutorDecisionKind.CombatEndTurn,
            run, combat, localPlayer, localSeat,
            humanCard: null, humanTarget: null,
            gmAct, humanRow, gmRow,
            humanProb, gmProb, logitGap, hasLogitGap, estDropPct, ce.Eval.CalibratedPwin);

        int floorCap = run.TotalFloor;
        int roundCap = combat.RoundNumber;
        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => ExecuteCombatGmAction(rm, combat, localPlayer, gmAct),
            onPlayAnyway: () => ExecuteEndTurnBypassed(rm, combat, localPlayer, endTurnBtn),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedCombatFloor = floorCap;
                _mutedCombatRound = roundCap;
                ExecuteEndTurnBypassed(rm, combat, localPlayer, endTurnBtn);
            },
            isValid: () => IsCombatStillOnSameTurn(floorCap, roundCap, localPlayer));

        Log.Info($"[Tutor] Intercepted EndTurn -> GM prefers ({ctx.GmActionLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptCardReward(
        NCardRewardSelectionScreen screen,
        RunState run,
        Player localPlayer,
        int localSeat,
        NCardHolder? pickedHolder,
        int altIndex)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards)) return false;
        IReadOnlyList<CardCreationResult> options = screen._options ?? Array.Empty<CardCreationResult>();
        IReadOnlyList<CardRewardAlternative> alts = screen._extraOptions ?? Array.Empty<CardRewardAlternative>();
        if (options.Count == 0) return false;

        ulong liveSig = ComputeCardRewardSig(run, options, alts);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.CardReward || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = -1;
        bool humanIsSkip = false;
        CardModel? humanCard = pickedHolder?.CardModel;

        if (pickedHolder != null && humanCard != null)
        {
            for (int i = 0; i < ce.Actions.Count; i++)
            {
                LegalAction a = ce.Actions[i];
                if (a.Verb == Verb.PickOfferCard && ReferenceEquals(a.Source.Object, humanCard))
                {
                    humanRow = i;
                    break;
                }
            }
            if (humanRow < 0)
            {
                for (int i = 0; i < ce.Actions.Count; i++)
                {
                    LegalAction a = ce.Actions[i];
                    if (a.Verb == Verb.PickOfferCard && a.Source.Object is CardModel cm && cm.Id.Entry == humanCard.Id.Entry)
                    {
                        humanRow = i;
                        break;
                    }
                }
            }
        }
        else if (altIndex >= 0)
        {
            humanIsSkip = true;
            for (int i = 0; i < ce.Actions.Count; i++)
            {
                LegalAction a = ce.Actions[i];
                if (a.Verb == Verb.ChooseOption && a.Source.Index == altIndex)
                {
                    humanRow = i;
                    break;
                }
            }
        }

        if (humanRow < 0) return false;
        bool sameCopyAsGm = humanCard != null && gmAct.Verb == Verb.PickOfferCard && gmAct.Source.Object is CardModel gmSame
            && gmSame.Id.Entry == humanCard.Id.Entry && gmSame.CurrentUpgradeLevel == humanCard.CurrentUpgradeLevel;
        bool equivToGm = humanRow == gmRow || sameCopyAsGm;

        bool gmIsSkip = gmAct.Verb == Verb.ChooseOption;
        CardModel? gmCard = (gmAct.Verb == Verb.PickOfferCard && gmAct.Source.Index >= 0 && gmAct.Source.Index < options.Count)
            ? options[gmAct.Source.Index].Card
            : (gmAct.Source.Object as CardModel);

        string humanLabel = humanCard != null
            ? $"Draft {humanCard.Title}"
            : (altIndex >= 0 && altIndex < alts.Count ? FormatCardAltLabel(alts[altIndex]) : "Skip Cards");
        string gmLabel = gmCard != null
            ? $"Draft {gmCard.Title}"
            : (gmAct.Source.Index >= 0 && gmAct.Source.Index < alts.Count ? FormatCardAltLabel(alts[gmAct.Source.Index]) : "Skip Cards");

        if (IsGolfModeActive)
        {
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "CardReward",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.CardReward,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    RoundNumber = 0,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    HumanIsSkip = humanIsSkip,
                    GmIsSkip = gmIsSkip,
                    HumanCardTitle = humanCard?.Title ?? "",
                    HumanCardRarity = humanCard?.Rarity.ToString() ?? "",
                    GmCardTitle = gmCard?.Title ?? "",
                    GmCardRarity = gmCard?.Rarity.ToString() ?? "",
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                },
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(() =>
                    {
                        if (pickedHolder != null && GodotObject.IsInstanceValid(pickedHolder))
                        {
                            screen.SelectCard(pickedHolder);
                        }
                        else if (altIndex >= 0)
                        {
                            screen.OnAlternateRewardSelected(altIndex);
                        }
                    });
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(screen)
                    && screen._completionSource != null
                    && !screen._completionSource.Task.IsCompleted,
                canCommitOriginal: () => GodotObject.IsInstanceValid(screen)
                    && screen._completionSource != null
                    && !screen._completionSource.Task.IsCompleted
                    && (pickedHolder == null || GodotObject.IsInstanceValid(pickedHolder)));
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.CardReward,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = 0,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            HumanIsSkip = humanIsSkip,
            GmIsSkip = gmIsSkip,
            HumanCardTitle = humanCard?.Title ?? "",
            HumanCardRarity = humanCard?.Rarity.ToString() ?? "",
            GmCardTitle = gmCard?.Title ?? "",
            GmCardRarity = gmCard?.Rarity.ToString() ?? "",
            DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
        };

        void CommitHuman()
        {
            if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
            ExecuteBypassed(() =>
            {
                if (pickedHolder != null && GodotObject.IsInstanceValid(pickedHolder))
                {
                    screen.SelectCard(pickedHolder);
                }
                else if (altIndex >= 0)
                {
                    screen.OnAlternateRewardSelected(altIndex);
                }
            });
        }

        void CommitGm()
        {
            if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
            ExecuteBypassed(() =>
            {
                if (gmCard != null)
                {
                    NCardHolder? gmHolder = screen.GetCardHolder(gmCard);
                    if (gmHolder != null && GodotObject.IsInstanceValid(gmHolder))
                    {
                        screen.SelectCard(gmHolder);
                        return;
                    }
                }
                if (gmIsSkip && gmAct.Source.Index >= 0 && gmAct.Source.Index < alts.Count)
                {
                    screen.OnAlternateRewardSelected(gmAct.Source.Index);
                }
            });
        }

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: CommitGm,
            onPlayAnyway: CommitHuman,
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                CommitHuman();
            },
            isValid: () => GodotObject.IsInstanceValid(screen)
                && screen._completionSource != null
                && !screen._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted CardReward ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptRestSite(
        RestSiteSynchronizer sync,
        RunState run,
        Player localPlayer,
        int localSeat,
        int humanOptionIndex)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.RestSite)) return false;
        IReadOnlyList<RestSiteOption> opts = sync.GetLocalOptions();
        if (opts == null || humanOptionIndex < 0 || humanOptionIndex >= opts.Count) return false;

        ulong liveSig = ComputeRestSiteSig(run, localPlayer, opts);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.RestSite || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        int gmRow = ranked.Count > 0 ? ranked[0].RepresentativeRow : ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];
        if (gmAct.Verb != Verb.ChooseOption || gmAct.Source.Index < 0 || gmAct.Source.Index >= opts.Count)
            return false;

        int gmOptIdx = gmAct.Source.Index;
        // Find the BEST-scoring action row for humanOptionIndex (handles multi-target Mend fairly!)
        int humanRow = -1;
        float bestHumanScore = float.NegativeInfinity;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb != Verb.ChooseOption || a.Source.Index != humanOptionIndex) continue;
            float sc = (ce.Eval.ActionLogits != null && i < ce.Eval.ActionLogits.Length)
                ? ce.Eval.ActionLogits[i]
                : (ce.Eval.ActionProbs != null && i < ce.Eval.ActionProbs.Length ? ce.Eval.ActionProbs[i] : 0f);
            if (humanRow < 0 || sc > bestHumanScore)
            {
                bestHumanScore = sc;
                humanRow = i;
            }
        }
        if (humanRow < 0) return false;
        bool equivToGm = gmOptIdx == humanOptionIndex || humanRow == gmRow;

        RestSiteOption humanOpt = opts[humanOptionIndex];
        RestSiteOption gmOpt = opts[gmOptIdx];
        string humanLabel = FormatRestOptionLabel(humanOpt, run, auxSeat: -1);
        string gmLabel = FormatRestOptionLabel(gmOpt, run, auxSeat: gmAct.Aux);

        if (IsGolfModeActive)
        {
            string gLowestAlly = "";
            float gLowestPct = 100f;
            for (int s = 0; s < run.Players.Count; s++)
            {
                if (s == localSeat) continue;
                Player ally = run.Players[s];
                if (!ally.Creature.IsAlive) continue;
                float pct = ally.Creature.MaxHp > 0 ? (100f * ally.Creature.CurrentHp / ally.Creature.MaxHp) : 100f;
                if (pct < gLowestPct)
                {
                    gLowestPct = pct;
                    gLowestAlly = Config.FormatCharTitle(ally.Character?.Id.Entry);
                }
            }
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "RestSite",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.RestSite,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    RoundNumber = 0,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    HumanOptionId = humanOpt.OptionId ?? "",
                    GmOptionId = gmOpt.OptionId ?? "",
                    LowestAllyName = gLowestAlly,
                    LowestAllyHpPct = gLowestPct,
                },
                onCommitOriginal: () => InvokeRestOptionBypassed(sync, opts, humanOptionIndex),
                isContextStillValid: () => RunManager.Instance?.State?.CurrentRoom is RestSiteRoom,
                canCommitOriginal: () => RunManager.Instance?.State?.CurrentRoom is RestSiteRoom
                    && humanOptionIndex >= 0 && humanOptionIndex < opts.Count && opts[humanOptionIndex].IsEnabled);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        string lowestAllyName = "";
        float lowestAllyPct = 100f;
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (s == localSeat) continue;
            Player ally = run.Players[s];
            if (!ally.Creature.IsAlive) continue;
            float pct = ally.Creature.MaxHp > 0 ? (100f * ally.Creature.CurrentHp / ally.Creature.MaxHp) : 100f;
            if (pct < lowestAllyPct)
            {
                lowestAllyPct = pct;
                lowestAllyName = Config.FormatCharTitle(ally.Character?.Id.Entry);
            }
        }

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.RestSite,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = 0,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            HumanOptionId = humanOpt.OptionId ?? "",
            GmOptionId = gmOpt.OptionId ?? "",
            LowestAllyName = lowestAllyName,
            LowestAllyHpPct = lowestAllyPct,
        };

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => InvokeRestOptionBypassed(sync, opts, gmOptIdx),
            onPlayAnyway: () => InvokeRestOptionBypassed(sync, opts, humanOptionIndex),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                InvokeRestOptionBypassed(sync, opts, humanOptionIndex);
            },
            isValid: () => RunManager.Instance?.State?.CurrentRoom is RestSiteRoom);

        Log.Info($"[Tutor] Intercepted RestSite ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptEvent(
        EventSynchronizer esync,
        RunState run,
        Player localPlayer,
        int localSeat,
        int humanOptionIndex,
        bool viaUiClick)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.Events)) return false;
        EventModel? ev = TryGetLocalEventSafe(esync);
        if (ev == null || ev.IsFinished) return false;
        IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
        if (humanOptionIndex < 0 || humanOptionIndex >= opts.Count) return false;
        EventOption humanOpt = opts[humanOptionIndex];
        if (humanOpt == null || humanOpt.IsLocked || humanOpt.IsProceed) return false;

        ulong liveSig = ComputeEventSig(run, localPlayer, ev, esync);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Event || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        int gmRow = ranked.Count > 0 ? ranked[0].RepresentativeRow : ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];
        if (gmAct.Verb != Verb.ChooseOption || gmAct.Source.Index < 0 || gmAct.Source.Index >= opts.Count)
            return false;

        int gmOptIdx = gmAct.Source.Index;
        EventOption gmOpt = opts[gmOptIdx];
        if (gmOpt == null || gmOpt.IsLocked) return false;

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb == Verb.ChooseOption && a.Source.Index == humanOptionIndex)
            {
                humanRow = i;
                break;
            }
        }
        if (humanRow < 0) return false;
        bool equivToGm = gmOptIdx == humanOptionIndex || humanRow == gmRow;

        // Only treat Neow itself as Neow — Act 2/3 Ancient events (e.g. Tez) must keep their real title & Act number (#110).
        bool isNeow = ev.Id.Entry?.Contains("NEOW", StringComparison.OrdinalIgnoreCase) ?? false;
        string eventTitle = FormatEventTitle(ev, isNeow);
        string humanLabel = FormatEventOptionLabel(humanOpt, humanOptionIndex);
        string gmLabel = FormatEventOptionLabel(gmOpt, gmOptIdx);
        string humanDesc = FormatEventOptionDesc(humanOpt);
        string gmDesc = FormatEventOptionDesc(gmOpt);
        bool willKill = false;
        try { willKill = humanOpt.WillKillPlayer != null && humanOpt.WillKillPlayer(localPlayer); } catch { }

        if (IsGolfModeActive)
        {
            EventModel gEvCap = ev;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Event",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Event,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    RoundNumber = 0,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    EventTitle = eventTitle,
                    IsNeowEvent = isNeow,
                    HumanOptionId = humanOpt.TextKey ?? "",
                    GmOptionId = gmOpt.TextKey ?? "",
                    HumanOptionDesc = humanDesc,
                    GmOptionDesc = gmDesc,
                    HumanWillKillPlayer = willKill,
                },
                onCommitOriginal: () => InvokeEventOptionBypassed(esync, gEvCap, humanOptionIndex),
                isContextStillValid: () => RunManager.Instance?.State?.CurrentRoom is EventRoom
                    && ReferenceEquals(RunManager.Instance.EventSynchronizer?.GetLocalEvent(), gEvCap)
                    && !gEvCap.IsFinished,
                onTakeBack: () =>
                {
                    if (GolfMulliganFlowHelper.ShouldRestoreEventOptionsOnTakeBack(viaUiClick, gEvCap.IsShared, gEvCap.IsFinished))
                    {
                        try { NEventRoom.Instance?.SetOptions(gEvCap); } catch { }
                    }
                });
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Event,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = 0,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            EventTitle = eventTitle,
            IsNeowEvent = isNeow,
            HumanOptionId = humanOpt.TextKey ?? "",
            GmOptionId = gmOpt.TextKey ?? "",
            HumanOptionDesc = humanDesc,
            GmOptionDesc = gmDesc,
            HumanWillKillPlayer = willKill,
        };

        EventModel evCap = ev;
        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => InvokeEventOptionBypassed(esync, evCap, gmOptIdx),
            onPlayAnyway: () => InvokeEventOptionBypassed(esync, evCap, humanOptionIndex),
            onCancel: () =>
            {
                if (!viaUiClick && !evCap.IsShared && !evCap.IsFinished)
                {
                    try { NEventRoom.Instance?.SetOptions(evCap); } catch { }
                }
            },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                InvokeEventOptionBypassed(esync, evCap, humanOptionIndex);
            },
            isValid: () => RunManager.Instance?.State?.CurrentRoom is EventRoom
                && ReferenceEquals(RunManager.Instance.EventSynchronizer?.GetLocalEvent(), evCap)
                && !evCap.IsFinished);

        Log.Info($"[Tutor] Intercepted Event/{eventTitle} ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptMapVote(
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        MapCoord humanCoord)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.Map)) return false;
        List<MapPoint> candidates = GetTravelablePoints(run);
        if (candidates.Count < 2) return false;

        ulong liveSig = ComputeMapSig(run, localPlayer, candidates);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Map || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];
        if (gmAct.Source.Object is not MapPoint gmPoint) return false;

        int humanRow = -1;
        MapPoint? humanPoint = null;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Source.Object is MapPoint mp && mp.coord.Equals(humanCoord))
            {
                humanRow = i;
                humanPoint = mp;
                break;
            }
        }
        if (humanRow < 0 || humanPoint == null) return false;
        bool equivToGm = gmPoint.coord.Equals(humanCoord) || humanRow == gmRow;

        if (IsGolfModeActive)
        {
            string gCharEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
            PlannedActRoute? gGmPlan = MapRoutePlanner.PlanFullActRouteFromNode(
                run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", gCharEntry, gmPoint);
            string gGmRouteSummary = gGmPlan != null ? FormatRoutePreview(gGmPlan.Nodes, maxNodes: 3) : "";
            string gHumanLabel = FormatMapPointLabel(humanPoint);
            string gGmLabel = FormatMapPointLabel(gmPoint);
            float gSquadAvgHp = ComputeSquadAvgHpPct(run, localPlayer);
            MapCoord gHumanCoordCap = humanCoord;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Map",
                chosenLabel: gHumanLabel,
                gmLabel: gGmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Map,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    RoundNumber = 0,
                    Seat = localSeat,
                    CharacterEntry = gCharEntry,
                    HumanActionLabel = gHumanLabel,
                    GmActionLabel = gGmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    SquadAvgHpPct = gSquadAvgHp,
                    HumanMapRoomType = FormatMapRoomType(humanPoint),
                    GmMapRoomType = FormatMapRoomType(gmPoint),
                    GmRouteSummary = gGmRouteSummary,
                    GmRouteHasShop = gGmPlan != null && gGmPlan.TotalShops > 0,
                },
                onCommitOriginal: () => CastLocalMapVoteBypassed(rm, run, localPlayer, gHumanCoordCap),
                isContextStillValid: () => NMapScreen.Instance != null
                    && GodotObject.IsInstanceValid(NMapScreen.Instance)
                    && NMapScreen.Instance.IsOpen);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        PlannedActRoute? gmPlan = MapRoutePlanner.PlanFullActRouteFromNode(
            run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, gmPoint);
        string gmRouteSummary = gmPlan != null ? FormatRoutePreview(gmPlan.Nodes, maxNodes: 3) : "";

        string humanLabel = FormatMapPointLabel(humanPoint);
        string gmLabel = FormatMapPointLabel(gmPoint);
        float squadAvgHp = ComputeSquadAvgHpPct(run, localPlayer);

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Map,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = 0,
            Seat = localSeat,
            CharacterEntry = charEntry,
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            SquadAvgHpPct = squadAvgHp,
            HumanMapRoomType = FormatMapRoomType(humanPoint),
            GmMapRoomType = FormatMapRoomType(gmPoint),
            GmRouteSummary = gmRouteSummary,
            GmRouteHasShop = gmPlan != null && gmPlan.TotalShops > 0,
        };

        MapCoord gmCoordCap = gmPoint.coord;
        MapCoord humanCoordCap = humanCoord;
        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => CastLocalMapVoteBypassed(rm, run, localPlayer, gmCoordCap),
            onPlayAnyway: () => CastLocalMapVoteBypassed(rm, run, localPlayer, humanCoordCap),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                CastLocalMapVoteBypassed(rm, run, localPlayer, humanCoordCap);
            },
            isValid: () => NMapScreen.Instance != null
                && GodotObject.IsInstanceValid(NMapScreen.Instance)
                && NMapScreen.Instance.IsOpen);

        Log.Info($"[Tutor] Intercepted MapVote ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptShopPurchase(
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        MerchantInventory inv,
        MerchantEntry humanEntry)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.Shop)) return false;
        if (inv == null || humanEntry == null || !humanEntry.IsStocked || !humanEntry.EnoughGold) return false;

        ulong liveSig = ComputeShopSig(run, localPlayer, inv);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Shop || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb == Verb.ChooseOption && ReferenceEquals(a.Source.Object, humanEntry))
            {
                humanRow = i;
                break;
            }
        }
        if (humanRow < 0) return false;

        MerchantEntry? gmEntry = gmAct.Verb == Verb.ChooseOption ? gmAct.Source.Object as MerchantEntry : null;
        bool gmIsSaveGold = gmAct.Verb == Verb.Proceed || gmEntry == null;

        bool sameCardCopy = gmEntry is MerchantCardEntry gmCardEntry && humanEntry is MerchantCardEntry humanCardEntry
            && gmCardEntry.CreationResult?.Card != null && humanCardEntry.CreationResult?.Card != null
            && gmCardEntry.CreationResult.Card.Id.Entry == humanCardEntry.CreationResult.Card.Id.Entry
            && gmCardEntry.CreationResult.Card.CurrentUpgradeLevel == humanCardEntry.CreationResult.Card.CurrentUpgradeLevel
            && gmCardEntry.Cost == humanCardEntry.Cost;
        bool equivToGm = humanRow == gmRow || sameCardCopy;

        string humanLabel = $"Buy {TcpBrain.DescribeShopEntry(humanEntry)}";
        string gmLabel = gmIsSaveGold
            ? "Skip / Save Gold"
            : $"Buy {TcpBrain.DescribeShopEntry(gmEntry!)}";

        if (IsGolfModeActive)
        {
            MerchantEntry gHumanEntryCap = humanEntry;
            MerchantInventory gInvCap = inv;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Shop",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Shop,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    RoundNumber = 0,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    HumanItemCost = humanEntry.Cost,
                    GmItemCost = gmEntry?.Cost ?? 0,
                    HumanItemCategory = FormatShopEntryCategory(humanEntry),
                    GmItemCategory = gmIsSaveGold ? "Save Gold" : FormatShopEntryCategory(gmEntry!),
                    GmIsSaveGold = gmIsSaveGold,
                },
                onCommitOriginal: () => InvokeShopPurchaseBypassed(rm, gInvCap, gHumanEntryCap),
                isContextStillValid: () => RunManager.Instance?.State?.CurrentRoom is MerchantRoom,
                canCommitOriginal: () => RunManager.Instance?.State?.CurrentRoom is MerchantRoom
                    && gHumanEntryCap.IsStocked && gHumanEntryCap.EnoughGold);
        }

        if (equivToGm)
        {
            if (humanRow == gmRow) RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Shop,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = 0,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
            HumanItemCost = humanEntry.Cost,
            GmItemCost = gmEntry?.Cost ?? 0,
            HumanItemCategory = FormatShopEntryCategory(humanEntry),
            GmItemCategory = gmIsSaveGold ? "Save Gold" : FormatShopEntryCategory(gmEntry!),
            GmIsSaveGold = gmIsSaveGold,
        };

        MerchantEntry humanEntryCap = humanEntry;
        MerchantEntry? gmEntryCap = gmEntry;
        MerchantInventory invCap = inv;

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () =>
            {
                if (!gmIsSaveGold && gmEntryCap != null && gmEntryCap.IsStocked && gmEntryCap.EnoughGold)
                {
                    InvokeShopPurchaseBypassed(rm, invCap, gmEntryCap);
                }
                // If GM recommends Save Gold, closing the overlay without purchasing preserves gold cleanly!
            },
            onPlayAnyway: () => InvokeShopPurchaseBypassed(rm, invCap, humanEntryCap),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                InvokeShopPurchaseBypassed(rm, invCap, humanEntryCap);
            },
            isValid: () => RunManager.Instance?.State?.CurrentRoom is MerchantRoom);

        Log.Info($"[Tutor] Intercepted Shop ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptTreasureRelic(
        TreasureRoomRelicSynchronizer sync,
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        int humanRelicIdx)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics)) return false;
        if (!TryGetActiveTreasureRelics(rm, run, out IReadOnlyList<RelicModel>? relics, out List<int>? seatVotes)
            || relics == null || relics.Count < 2 || humanRelicIdx < 0 || humanRelicIdx >= relics.Count)
            return false;

        ulong liveSig = ComputeRelicSig(run, localPlayer, relics, isChooseRelicOverlay: false, seatVotes);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Relic || ce.IsChooseRelicOverlay || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];
        int gmIdx = gmAct.Source.Index;
        if (gmIdx < 0 || gmIdx >= relics.Count) return false;

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Source.Index == humanRelicIdx) { humanRow = i; break; }
        }
        if (humanRow < 0) return false;
        bool equivToGm = gmIdx == humanRelicIdx || humanRow == gmRow;

        RelicModel humanRelic = relics[humanRelicIdx];
        RelicModel gmRelic = relics[gmIdx];
        string humanLabel = FormatRelicLabel(humanRelic);
        string gmLabel = FormatRelicLabel(gmRelic);

        if (IsGolfModeActive)
        {
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Relic",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Relic,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    HumanRelicTitle = humanLabel,
                    GmRelicTitle = gmLabel,
                    GmRelicRarity = gmRelic.Rarity.ToString(),
                    IsBossOrChooseRelic = false,
                    RelicCount = localPlayer.Relics?.Count ?? 0,
                },
                onCommitOriginal: () => ExecuteBypassed(() => sync.PickRelicLocally(humanRelicIdx)),
                isContextStillValid: () => RunManager.Instance?.State?.CurrentRoom is TreasureRoom
                    && NRun.Instance?.TreasureRoom?._isRelicCollectionOpen == true);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Relic,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            HumanRelicTitle = humanLabel,
            GmRelicTitle = gmLabel,
            GmRelicRarity = gmRelic.Rarity.ToString(),
            IsBossOrChooseRelic = false,
            RelicCount = localPlayer.Relics?.Count ?? 0,
        };

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => ExecuteBypassed(() => sync.PickRelicLocally(gmIdx)),
            onPlayAnyway: () => ExecuteBypassed(() => sync.PickRelicLocally(humanRelicIdx)),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                ExecuteBypassed(() => sync.PickRelicLocally(humanRelicIdx));
            },
            isValid: () => RunManager.Instance?.State?.CurrentRoom is TreasureRoom
                && NRun.Instance?.TreasureRoom?._isRelicCollectionOpen == true);

        Log.Info($"[Tutor] Intercepted TreasureRelic ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptChooseRelic(
        NChooseARelicSelection screen,
        RunState run,
        Player localPlayer,
        int localSeat,
        NRelicBasicHolder pickedHolder)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics)) return false;
        IReadOnlyList<RelicModel>? relics = screen._relics;
        RelicModel? humanRelic = pickedHolder.Relic?.Model ?? pickedHolder._model;
        if (relics == null || relics.Count < 2 || humanRelic == null) return false;

        int humanIdx = -1;
        for (int i = 0; i < relics.Count; i++)
        {
            if (ReferenceEquals(relics[i], humanRelic) || relics[i].Id.Entry == humanRelic.Id.Entry)
            {
                humanIdx = i;
                break;
            }
        }
        if (humanIdx < 0) return false;

        ulong liveSig = ComputeRelicSig(run, localPlayer, relics, isChooseRelicOverlay: true, seatVotes: null);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Relic || !ce.IsChooseRelicOverlay || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        int gmIdx = ce.Actions[gmRow].Source.Index;
        if (gmIdx < 0 || gmIdx >= relics.Count) return false;

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Source.Index == humanIdx) { humanRow = i; break; }
        }
        if (humanRow < 0) return false;
        bool equivToGm = gmIdx == humanIdx || humanRow == gmRow;

        RelicModel gmRelic = relics[gmIdx];
        string humanLabel = FormatRelicLabel(humanRelic);
        string gmLabel = FormatRelicLabel(gmRelic);

        if (IsGolfModeActive)
        {
            NChooseARelicSelection gScreenCap = screen;
            NRelicBasicHolder gHolderCap = pickedHolder;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Relic",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Relic,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = humanLabel,
                    GmActionLabel = gmLabel,
                    HumanActionRow = humanRow,
                    GmActionRow = gmRow,
                    HumanProb = hp,
                    GmProb = gp,
                    LogitGap = lg,
                    HasLogitGap = hlg,
                    EstimatedPwinDropPct = dp,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    HumanRelicTitle = humanLabel,
                    GmRelicTitle = gmLabel,
                    GmRelicRarity = gmRelic.Rarity.ToString(),
                    IsBossOrChooseRelic = true,
                    RelicCount = localPlayer.Relics?.Count ?? 0,
                },
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(gScreenCap) || !GodotObject.IsInstanceValid(gHolderCap)) return;
                    if (gScreenCap._completionSource == null || gScreenCap._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(() => gScreenCap.SelectHolder(gHolderCap));
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(gScreenCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted,
                canCommitOriginal: () => GodotObject.IsInstanceValid(gScreenCap)
                    && GodotObject.IsInstanceValid(gHolderCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Relic,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            HumanRelicTitle = humanLabel,
            GmRelicTitle = gmLabel,
            GmRelicRarity = gmRelic.Rarity.ToString(),
            IsBossOrChooseRelic = true,
            RelicCount = localPlayer.Relics?.Count ?? 0,
        };

        NChooseARelicSelection screenCap = screen;
        NRelicBasicHolder humanHolderCap = pickedHolder;
        RelicModel gmRelicCap = gmRelic;

        void CommitChooseRelic(NRelicBasicHolder? holder)
        {
            if (holder == null || !GodotObject.IsInstanceValid(screenCap) || !GodotObject.IsInstanceValid(holder)) return;
            if (screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
            ExecuteBypassed(() => screenCap.SelectHolder(holder));
        }

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => CommitChooseRelic(FindRelicHolderInChooseScreen(screenCap, gmRelicCap)),
            onPlayAnyway: () => CommitChooseRelic(humanHolderCap),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                CommitChooseRelic(humanHolderCap);
            },
            isValid: () => GodotObject.IsInstanceValid(screenCap)
                && screenCap._completionSource != null
                && !screenCap._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted ChooseRelic ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptChooseACardSelect(
        NChooseACardSelectionScreen screen,
        RunState run,
        Player localPlayer,
        int localSeat,
        NCardHolder pickedHolder)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards)) return false;
        CardModel? humanCard = pickedHolder.CardModel;
        if (humanCard == null) return false;
        if (!TryGetActiveCardSelect(localPlayer, out BotSelectionPrompt? prompt, out List<CardModel> raw, out List<CardModel> pickedSoFar)
            || prompt == null || prompt.Kind != CardSelectKind.ChooseACard || raw.Count < 2)
            return false;

        ulong liveSig = ComputeCardSelectSig(run, prompt, raw, pickedSoFar);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.CardSelect || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = FindCardSelectActionRow(ce, humanCard);
        if (humanRow < 0) return false;
        bool equivToGm = humanRow == gmRow || AreEquivalentActions(EvalSurface.CardSelect, ce.Actions[humanRow], gmAct);

        string humanLabel = humanCard.Title;
        string gmLabel = FormatCardSelectActionLabel(gmAct, ce.CardSelectPrompt);

        if (IsGolfModeActive)
        {
            NChooseACardSelectionScreen gScreenCap = screen;
            NCardHolder gHolderCap = pickedHolder;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "CardSelect",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => BuildCardSelectContext(
                    isHint: false, run, localPlayer, localSeat, prompt, ce,
                    humanLabel, gmLabel, humanRow, gmRow, hp, gp, lg, hlg, dp, gmAct),
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(gScreenCap) || !GodotObject.IsInstanceValid(gHolderCap)) return;
                    if (gScreenCap._completionSource == null || gScreenCap._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(() => gScreenCap.SelectHolder(gHolderCap));
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(gScreenCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted,
                canCommitOriginal: () => GodotObject.IsInstanceValid(gScreenCap)
                    && GodotObject.IsInstanceValid(gHolderCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        CardModel? gmCard = gmAct.Verb == Verb.SelectCard ? gmAct.Source.Object as CardModel : null;

        TutorCritiqueContext ctx = BuildCardSelectContext(
            isHint: false, run, localPlayer, localSeat, prompt, ce,
            humanLabel, gmLabel, humanRow, gmRow, humanProb, gmProb, logitGap, hasLogitGap, estDropPct, gmAct);

        NChooseACardSelectionScreen screenCap = screen;
        NCardHolder humanHolderCap = pickedHolder;
        CardModel? gmCardCap = gmCard;
        bool gmIsSkip = gmAct.Verb == Verb.Skip;

        void CommitChooseCard(NCardHolder? holder, bool skip)
        {
            if (!GodotObject.IsInstanceValid(screenCap)) return;
            if (screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
            ExecuteBypassed(() =>
            {
                if (skip && screenCap._canSkip)
                {
                    screenCap.OnSkipButtonReleased(null!);
                }
                else if (holder != null && GodotObject.IsInstanceValid(holder))
                {
                    screenCap.SelectHolder(holder);
                }
            });
        }

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => CommitChooseCard(gmCardCap != null ? FindCardHolderInChooseScreen(screenCap, gmCardCap) : null, gmIsSkip),
            onPlayAnyway: () => CommitChooseCard(humanHolderCap, skip: false),
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                CommitChooseCard(humanHolderCap, skip: false);
            },
            isValid: () => GodotObject.IsInstanceValid(screenCap)
                && screenCap._completionSource != null
                && !screenCap._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted ChooseACard ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptChooseACardSkip(
        NChooseACardSelectionScreen screen,
        RunState run,
        Player localPlayer,
        int localSeat)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards)) return false;
        if (!TryGetActiveCardSelect(localPlayer, out BotSelectionPrompt? prompt, out List<CardModel> raw, out List<CardModel> pickedSoFar)
            || prompt == null || prompt.Kind != CardSelectKind.ChooseACard || raw.Count == 0)
            return false;

        ulong liveSig = ComputeCardSelectSig(run, prompt, raw, pickedSoFar);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.CardSelect || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = -1;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (ce.Actions[i].Verb == Verb.Skip) { humanRow = i; break; }
        }
        if (humanRow < 0) return false;

        bool equivToGm = humanRow == gmRow || gmAct.Verb == Verb.Skip;
        string humanLabel = "Skip";
        string gmLabel = FormatCardSelectActionLabel(gmAct, ce.CardSelectPrompt);

        if (IsGolfModeActive)
        {
            NChooseACardSelectionScreen gScreenCap = screen;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "CardSelect",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => BuildCardSelectContext(
                    isHint: false, run, localPlayer, localSeat, prompt, ce,
                    humanLabel, gmLabel, humanRow, gmRow, hp, gp, lg, hlg, dp, gmAct),
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(gScreenCap)) return;
                    if (gScreenCap._completionSource == null || gScreenCap._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(() => gScreenCap.OnSkipButtonReleased(null!));
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(gScreenCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        CardModel? gmCard = gmAct.Verb == Verb.SelectCard ? gmAct.Source.Object as CardModel : null;
        TutorCritiqueContext ctx = BuildCardSelectContext(
            isHint: false, run, localPlayer, localSeat, prompt, ce,
            humanLabel, gmLabel, humanRow, gmRow, humanProb, gmProb, logitGap, hasLogitGap, estDropPct, gmAct);

        NChooseACardSelectionScreen screenCap = screen;
        CardModel? gmCardCap = gmCard;
        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () =>
            {
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
                if (gmCardCap == null) return;
                NCardHolder? h = FindCardHolderInChooseScreen(screenCap, gmCardCap);
                if (h != null && GodotObject.IsInstanceValid(h))
                {
                    ExecuteBypassed(() => screenCap.SelectHolder(h));
                }
            },
            onPlayAnyway: () =>
            {
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
                ExecuteBypassed(() => screenCap.OnSkipButtonReleased(null!));
            },
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
                ExecuteBypassed(() => screenCap.OnSkipButtonReleased(null!));
            },
            isValid: () => GodotObject.IsInstanceValid(screenCap)
                && screenCap._completionSource != null
                && !screenCap._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted ChooseACard Skip -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptSingleDeckCardCommit(
        NCardGridSelectionScreen screen,
        HashSet<CardModel>? selectedCards,
        RunState run,
        Player localPlayer,
        int localSeat,
        Action onCommitOriginal,
        Action onCancelPreview)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards)) return false;
        if (selectedCards == null || selectedCards.Count != 1) return false;
        BotSelectionPrompt? prompt = BotSelectionCapture.PeekActiveLocalPrompt(localPlayer);
        if (prompt == null || !prompt.IsOpen) return false;

        CachedEval? ce = _lastPreConfirmCardSelect;
        if (ce == null || ce.Surface != EvalSurface.CardSelect || ce.Seat != localSeat
            || ce.CardSelectPrompt == null || ce.CardSelectPrompt.Serial != prompt.Serial
            || ce.CardSelectRules.EffMax != 1 || ce.Actions.Count < 2)
        {
            return false;
        }

        if (_mutedScreenSig == ce.BoardSig) return false;

        CardModel? humanCard = null;
        foreach (CardModel c in selectedCards) { humanCard = c; break; }
        if (humanCard == null) return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow = FindCardSelectActionRow(ce, humanCard);
        if (humanRow < 0) return false;
        bool equivToGm = humanRow == gmRow || AreEquivalentActions(EvalSurface.CardSelect, ce.Actions[humanRow], gmAct);

        string humanLabel = FormatCardSelectActionLabel(ce.Actions[humanRow], prompt);
        string gmLabel = FormatCardSelectActionLabel(gmAct, prompt);

        if (IsGolfModeActive)
        {
            NCardGridSelectionScreen gScreenCap = screen;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: FormatCardSelectKindName(prompt.Kind),
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => BuildCardSelectContext(
                    isHint: false, run, localPlayer, localSeat, prompt, ce,
                    humanLabel, gmLabel, humanRow, gmRow, hp, gp, lg, hlg, dp, gmAct),
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(gScreenCap)) return;
                    if (gScreenCap._completionSource == null || gScreenCap._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(onCommitOriginal);
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(gScreenCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        CardModel? gmCard = gmAct.Verb == Verb.SelectCard ? gmAct.Source.Object as CardModel : null;
        TutorCritiqueContext ctx = BuildCardSelectContext(
            isHint: false, run, localPlayer, localSeat, prompt, ce,
            humanLabel, gmLabel, humanRow, gmRow, humanProb, gmProb, logitGap, hasLogitGap, estDropPct, gmAct);

        NCardGridSelectionScreen screenCap = screen;
        CardModel? gmCardCap = gmCard;
        ulong mutedSigCap = ce.BoardSig;

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () =>
            {
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted)
                    return;
                if (gmCardCap == null) return;
                ExecuteBypassed(() =>
                {
                    onCancelPreview();
                    screenCap.OnCardClicked(gmCardCap);
                });
            },
            onPlayAnyway: () =>
            {
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted)
                    return;
                ExecuteBypassed(onCommitOriginal);
            },
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = mutedSigCap;
                if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted)
                    return;
                ExecuteBypassed(onCommitOriginal);
            },
            isValid: () => GodotObject.IsInstanceValid(screenCap)
                && screenCap._completionSource != null
                && !screenCap._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted {prompt.Kind} ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    private bool TryInterceptChooseBundle(
        NChooseABundleSelectionScreen screen,
        RunState run,
        Player localPlayer,
        int localSeat,
        bool isSkip,
        NButton button)
    {
        if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards)) return false;
        if (!TryGetActiveBundleScreen(out NChooseABundleSelectionScreen? activeScreen, out IReadOnlyList<IReadOnlyList<CardModel>>? bundles, out bool canSkip)
            || !ReferenceEquals(activeScreen, screen) || bundles == null || bundles.Count == 0)
        {
            return false;
        }

        ulong liveSig = ComputeBundleSig(run, localPlayer, bundles, canSkip);
        if (_mutedScreenSig == liveSig) return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Surface != EvalSurface.Bundle || ce.BoardSig != liveSig || ce.Seat != localSeat)
            return false;

        int gmRow = ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;
        LegalAction gmAct = ce.Actions[gmRow];

        int humanRow;
        if (isSkip)
        {
            humanRow = -1;
            for (int i = 0; i < ce.Actions.Count; i++)
            {
                if (ce.Actions[i].Verb == Verb.Skip) { humanRow = i; break; }
            }
        }
        else
        {
            IReadOnlyList<CardModel>? selectedBundle = screen._selectedBundle?.Bundle;
            if (selectedBundle == null) return false;
            humanRow = FindBundleActionRow(ce, selectedBundle);
        }
        if (humanRow < 0 || humanRow >= ce.Actions.Count) return false;

        LegalAction humanAct = ce.Actions[humanRow];
        bool equivToGm = humanRow == gmRow || AreEquivalentActions(EvalSurface.Bundle, humanAct, gmAct);
        string humanLabel = FormatBundleActionLabel(humanAct, ce.BundleOptions);
        string gmLabel = FormatBundleActionLabel(gmAct, ce.BundleOptions);

        if (IsGolfModeActive)
        {
            NChooseABundleSelectionScreen gScreenCap = screen;
            NButton gBtnCap = button;
            bool gSkipCap = isSkip;
            return HandleGolfMoveDecision(
                run, localPlayer, localSeat, ce,
                humanRow, gmRow, equivToGm,
                surfaceName: "Bundle",
                chosenLabel: humanLabel,
                gmLabel: gmLabel,
                buildContext: (hp, gp, lg, hlg, dp) => BuildBundleContext(
                    isHint: false, run, localPlayer, localSeat, ce,
                    humanAct, gmAct, humanRow, gmRow, hp, gp, lg, hlg, dp),
                onCommitOriginal: () =>
                {
                    if (!GodotObject.IsInstanceValid(gScreenCap)) return;
                    if (gScreenCap._completionSource == null || gScreenCap._completionSource.Task.IsCompleted) return;
                    ExecuteBypassed(() =>
                    {
#if !STS2_V0111
                        if (gSkipCap)
                        {
                            gScreenCap.OnSkipButtonReleased(gBtnCap);
                            return;
                        }
#endif
                        gScreenCap.ConfirmSelection(gBtnCap);
                    });
                },
                isContextStillValid: () => GodotObject.IsInstanceValid(gScreenCap)
                    && gScreenCap._completionSource != null
                    && !gScreenCap._completionSource.Task.IsCompleted);
        }

        if (equivToGm)
        {
            RecordFilmRoomHumanAgreed(run, localPlayer, localSeat, ce);
            return false;
        }

        if (!IsBlunder(ce, humanRow, gmRow, out float humanProb, out float gmProb, out float logitGap, out bool hasLogitGap, out float estDropPct))
            return false;

        TutorCritiqueContext ctx = BuildBundleContext(
            isHint: false, run, localPlayer, localSeat, ce,
            humanAct, gmAct, humanRow, gmRow, humanProb, gmProb, logitGap, hasLogitGap, estDropPct);

        NChooseABundleSelectionScreen screenCap = screen;
        NButton btnCap = button;
        bool humanSkipCap = isSkip;
        IReadOnlyList<CardModel>? gmBundleCap = gmAct.Verb == Verb.ChooseOption ? gmAct.Source.Object as IReadOnlyList<CardModel> : null;
        bool gmIsSkip = gmAct.Verb == Verb.Skip;

        void CommitOriginal()
        {
            if (!GodotObject.IsInstanceValid(screenCap)) return;
            if (screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
            ExecuteBypassed(() =>
            {
#if !STS2_V0111
                if (humanSkipCap)
                {
                    screenCap.OnSkipButtonReleased(btnCap);
                    return;
                }
#endif
                screenCap.ConfirmSelection(btnCap);
            });
        }

        ShowCritiqueWithAsyncUpgrade(
            ctx,
            onSwitchGm: () => CommitChooseBundle(screenCap, gmBundleCap, gmIsSkip),
            onPlayAnyway: CommitOriginal,
            onCancel: () => { },
            onSkipTurn: () =>
            {
                _mutedScreenSig = liveSig;
                CommitOriginal();
            },
            isValid: () => GodotObject.IsInstanceValid(screenCap)
                && screenCap._completionSource != null
                && !screenCap._completionSource.Task.IsCompleted);

        Log.Info($"[Tutor] Intercepted Bundle ({humanLabel}) -> GM prefers ({gmLabel}), gap={logitGap:F2}, gmProb={gmProb:P0}");
        return true;
    }

    // =========================================================================
    //  Drawn-Route Map Coach (Hooked from MapDoodleCoordinator RouteTrace)
    // =========================================================================

    /// <summary>
    /// Called by <see cref="MapDoodleCoordinator"/> whenever the local human draws a multi-floor
    /// <see cref="MapStrokeIntent.RouteTrace"/> on <see cref="NMapScreen"/>. Inspects the traced
    /// path's exact Elites, Burning Elites, Campfires, Shops, and Monsters against HP/gold and
    /// SpireNet's Grandmaster recommendation, popping either a Map Route Coach critique or a quick
    /// confirming nod when the drawn route matches Grandmaster.
    /// </summary>
    public void OnHumanMapRouteTraced(
        RunState run,
        ulong drawerPlayerId,
        IReadOnlyList<MapPoint> tracedPath,
        MapPoint? resolvedNextNode)
    {
        if (!IsTutorEffectivelyEnabled || !IsSurfaceEnabled(TutorSurfaceKind.Map) || Entry.IsSmokeTest) return;
        if (tracedPath == null || tracedPath.Count < 2) return;
        if (_overlay.IsBlockingModalVisible) return;

        try
        {
            if (!TryGetLocalHumanContext(out RunManager rm, out RunState liveRun, out Player localPlayer, out int localSeat))
                return;
            if (localPlayer.NetId != drawerPlayerId) return;
            if (_mutedMapCoachFloor == liveRun.TotalFloor) return;
            if (NMapScreen.Instance == null || !GodotObject.IsInstanceValid(NMapScreen.Instance) || !NMapScreen.Instance.IsOpen)
                return;

            List<MapPoint> candidates = GetTravelablePoints(liveRun);
            if (candidates.Count < 2) return;

            ulong routeSig = ComputeTracedRouteSig(liveRun, tracedPath);
            if (routeSig == _lastCoachedRouteSig) return;
            _lastCoachedRouteSig = routeSig;

            ulong mapSig = ComputeMapSig(liveRun, localPlayer, candidates);
            CachedEval? warm = (_cached != null && _cached.Surface == EvalSurface.Map && _cached.BoardSig == mapSig && _cached.Seat == localSeat)
                ? _cached
                : null;

            if (warm != null)
            {
                EvaluateAndPresentDrawnRouteCoach(rm, liveRun, localPlayer, localSeat, tracedPath, resolvedNextNode, candidates, warm);
                return;
            }

            TcpBrain? tcp = _coord.EnsureBrainAwakeForTutor();
            if (tcp != null)
            {
                var (frame, actions) = tcp.EncodeMapOnMainThread(liveRun, localSeat, candidates);
                if (frame != null && actions.Count > 1)
                {
                    int gen = _evalGeneration;
                    int floor = liveRun.TotalFloor;
                    string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
                    List<MapPoint> tracedCopy = new List<MapPoint>(tracedPath);
                    List<MapPoint> candCopy = new List<MapPoint>(candidates);

                    _ = Task.Run(() =>
                    {
                        TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
                        Callable.From(() =>
                        {
                            if (_evalGeneration != gen) return;
                            if (NMapScreen.Instance == null || !GodotObject.IsInstanceValid(NMapScreen.Instance) || !NMapScreen.Instance.IsOpen) return;
                            if (_overlay.IsBlockingModalVisible) return;
                            CachedEval? ce = null;
                            if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                            {
                                ce = new CachedEval
                                {
                                    Surface = EvalSurface.Map,
                                    BoardSig = mapSig,
                                    Seat = localSeat,
                                    Floor = floor,
                                    Round = 0,
                                    Actions = actions,
                                    Eval = res.Value,
                                    MapCandidates = candCopy,
                                };
                                _cached = ce;
                            }
                            EvaluateAndPresentDrawnRouteCoach(rm, liveRun, localPlayer, localSeat, tracedCopy, resolvedNextNode, candCopy, ce);
                        }).CallDeferred();
                    });
                    return;
                }
            }

            EvaluateAndPresentDrawnRouteCoach(rm, liveRun, localPlayer, localSeat, tracedPath, resolvedNextNode, candidates, null);
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] OnHumanMapRouteTraced error: {e.Message}");
        }
    }

    private void EvaluateAndPresentDrawnRouteCoach(
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        IReadOnlyList<MapPoint> tracedPath,
        MapPoint? resolvedNextNode,
        List<MapPoint> candidates,
        CachedEval? ce)
    {
        if (tracedPath.Count < 2 || candidates.Count < 2) return;

        int tracedElites = 0, tracedBurningElites = 0, tracedCampfires = 0, tracedShops = 0, tracedMonsters = 0;
        for (int i = 0; i < tracedPath.Count; i++)
        {
            MapPoint pt = tracedPath[i];
            switch (pt.PointType)
            {
                case MapPointType.Elite:
                    tracedElites++;
                    if (MapRoutePlanner.IsBurningOrQuestElite(pt)) tracedBurningElites++;
                    break;
                case MapPointType.RestSite:
                    tracedCampfires++;
                    break;
                case MapPointType.Shop:
                    tracedShops++;
                    break;
                case MapPointType.Monster:
                    tracedMonsters++;
                    break;
            }
        }

        int hp = localPlayer.Creature.CurrentHp;
        int maxHp = Math.Max(1, localPlayer.Creature.MaxHp);
        float hpPct = 100f * hp / maxHp;
        float squadAvgHpPct = ComputeSquadAvgHpPct(run, localPlayer);
        int gold = localPlayer.Gold;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        // Identify GM's recommended next-floor node (SpireNet top-1 when warm, else MapRoutePlanner)
        MapPoint? gmStartNode = null;
        int gmRow = -1;
        if (ce != null && ce.Eval.TopActionRow >= 0 && ce.Eval.TopActionRow < ce.Actions.Count)
        {
            gmRow = ce.Eval.TopActionRow;
            gmStartNode = ce.Actions[gmRow].Source.Object as MapPoint;
        }
        if (gmStartNode == null)
        {
            PlannedActRoute? fallbackPlan = MapRoutePlanner.PlanFullActRoute(
                run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, candidates, default);
            gmStartNode = fallbackPlan?.NextFloorNode ?? candidates[0];
        }

        // Resolve the travelable start node of the human's drawn line
        MapPoint? humanStartNode = null;
        if (resolvedNextNode != null && candidates.Any(c => c.coord.Equals(resolvedNextNode.coord)))
        {
            humanStartNode = resolvedNextNode;
        }
        else if (candidates.Any(c => c.coord.Equals(tracedPath[0].coord)))
        {
            humanStartNode = tracedPath[0];
        }
        else
        {
            humanStartNode = MapRoutePlanner.FindBestTravelableToReach(run, candidates, tracedPath[0].coord);
        }

        PlannedActRoute? gmPlan = MapRoutePlanner.PlanFullActRouteFromNode(
            run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, gmStartNode);
        string gmRouteSummary = gmPlan != null ? FormatRoutePreview(gmPlan.Nodes, maxNodes: 3) : "";
        bool gmRouteHasShop = gmPlan != null && gmPlan.FirstShop != null && gmPlan.Nodes.IndexOf(gmPlan.FirstShop) <= 4;

        // Also check if another candidate branch hits an early shop when player is rich (>= 220g)
        if (!gmRouteHasShop && gold >= 220 && gmPlan != null)
        {
            gmRouteHasShop = gmPlan.TotalShops > 0;
        }

        string tracedSummary = FormatRoutePreview(tracedPath, maxNodes: 4);

        // Compute SpireNet policy gap between human's traced start and GM's start
        int humanRow = -1;
        float humanProb = 0f, gmProb = 0.75f, logitGap = 0f, estDropPct = 0f;
        bool hasLogitGap = false;
        bool neuralBlunder = false;
        float calibratedPwin = ce?.Eval.CalibratedPwin ?? -1f;

        if (ce != null && gmRow >= 0)
        {
            gmProb = (ce.Eval.ActionProbs != null && gmRow < ce.Eval.ActionProbs.Length)
                ? ce.Eval.ActionProbs[gmRow]
                : ce.Eval.TopActionProb;

            if (humanStartNode != null)
            {
                for (int i = 0; i < ce.Actions.Count; i++)
                {
                    if (ce.Actions[i].Source.Object is MapPoint mp && mp.coord.Equals(humanStartNode.coord))
                    {
                        humanRow = i;
                        break;
                    }
                }
            }

            if (humanRow >= 0 && humanRow != gmRow)
            {
                neuralBlunder = IsBlunder(ce, humanRow, gmRow, out humanProb, out gmProb, out logitGap, out hasLogitGap, out estDropPct);
            }
        }

        bool dangerousEliteStreak = (tracedElites >= 2 && tracedCampfires == 0 && (hpPct < 65f || squadAvgHpPct < 65f))
            || (tracedBurningElites >= 1 && tracedCampfires == 0 && hpPct < 55f);
        bool skippedShopRich = tracedShops == 0 && gold >= 220 && gmRouteHasShop;
        bool divergesFromGm = humanStartNode != null && !humanStartNode.coord.Equals(gmStartNode.coord);
        bool meaningfulDivergence = divergesFromGm && (neuralBlunder || (ce != null && gmProb >= 0.55f && (!hasLogitGap || logitGap >= 0.85f)));

        if (dangerousEliteStreak || skippedShopRich || meaningfulDivergence)
        {
            // If danger triggered on the same start node as GM, check if there's a safer alternative route via MapRoutePlanner!
            MapPoint coachTargetNode = gmStartNode;
            if (!divergesFromGm && (dangerousEliteStreak || skippedShopRich))
            {
                PlannedActRoute? saferAlt = null;
                foreach (MapPoint cand in candidates)
                {
                    if (cand.coord.Equals(gmStartNode.coord)) continue;
                    PlannedActRoute? alt = MapRoutePlanner.PlanFullActRouteFromNode(
                        run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Stoic, "Grandmaster", charEntry, cand);
                    if (alt == null) continue;
                    bool fixesDanger = dangerousEliteStreak && alt.ElitesBeforeFirstCampfire < tracedElites;
                    bool fixesShop = skippedShopRich && alt.FirstShop != null && alt.Nodes.IndexOf(alt.FirstShop) <= 4;
                    if (fixesDanger || fixesShop)
                    {
                        if (saferAlt == null || alt.TotalScore > saferAlt.TotalScore)
                            saferAlt = alt;
                    }
                }
                if (saferAlt?.NextFloorNode != null)
                {
                    coachTargetNode = saferAlt.NextFloorNode;
                    gmPlan = saferAlt;
                    gmRouteSummary = FormatRoutePreview(saferAlt.Nodes, maxNodes: 3);
                    gmRouteHasShop = saferAlt.TotalShops > 0;
                }
            }

            string humanLabel = humanStartNode != null
                ? $"{FormatMapPointLabel(humanStartNode)} ({tracedSummary})"
                : tracedSummary;
            string gmLabel = FormatMapPointLabel(coachTargetNode);

            TutorCritiqueContext ctx = new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Map,
                Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                Floor = run.TotalFloor,
                RoundNumber = 0,
                Seat = localSeat,
                CharacterEntry = charEntry,
                HumanActionLabel = humanLabel,
                GmActionLabel = gmLabel,
                HumanActionRow = humanRow,
                GmActionRow = gmRow,
                HumanProb = humanProb,
                GmProb = Math.Clamp(gmProb, 0.55f, 0.99f),
                LogitGap = logitGap,
                HasLogitGap = hasLogitGap,
                EstimatedPwinDropPct = estDropPct > 0f ? estDropPct : (dangerousEliteStreak ? 8.0f : (skippedShopRich ? 5.0f : 4.0f)),
                CalibratedPwin = calibratedPwin,
                PlayerHp = hp,
                PlayerMaxHp = maxHp,
                PlayerGold = gold,
                SquadAvgHpPct = squadAvgHpPct,
                HumanMapRoomType = humanStartNode != null ? FormatMapRoomType(humanStartNode) : "",
                GmMapRoomType = FormatMapRoomType(coachTargetNode),
                IsDrawnRouteCoach = true,
                TracedElites = tracedElites,
                TracedBurningElites = tracedBurningElites,
                TracedCampfires = tracedCampfires,
                TracedShops = tracedShops,
                TracedRouteSummary = tracedSummary,
                GmRouteSummary = gmRouteSummary,
                GmRouteHasShop = gmRouteHasShop,
            };

            MapCoord targetCoordCap = coachTargetNode.coord;
            int floorCap = run.TotalFloor;
            ShowCritiqueWithAsyncUpgrade(
                ctx,
                onSwitchGm: () => CastLocalMapVoteBypassed(rm, run, localPlayer, targetCoordCap),
                onPlayAnyway: () => { },
                onCancel: () => { },
                onSkipTurn: () => { _mutedMapCoachFloor = floorCap; },
                isValid: () => NMapScreen.Instance != null
                    && GodotObject.IsInstanceValid(NMapScreen.Instance)
                    && NMapScreen.Instance.IsOpen);

            Log.Info($"[Tutor/MapCoach] Flagged drawn route ({tracedSummary}; elites={tracedElites}, fires={tracedCampfires}, shops={tracedShops}, hp={hp}/{maxHp}, gold={gold}g) -> GM prefers {gmLabel} ({gmRouteSummary})");
            return;
        }

        // Drawn route matches Grandmaster's pick with no dangerous streak -> quick confirming nod!
        if (humanStartNode != null && humanStartNode.coord.Equals(gmStartNode.coord))
        {
            string nodBody = !string.IsNullOrWhiteSpace(gmRouteSummary)
                ? $"Clean route — matches Grandmaster! ({FormatMapPointLabel(gmStartNode)} · {gmRouteSummary})"
                : $"Clean route — matches Grandmaster! ({FormatMapPointLabel(gmStartNode)})";
            _overlay.ShowCoachNod(
                header: "🧭 MAP ROUTE COACH",
                pillText: "✓ Matches GM",
                message: nodBody,
                calibratedPwin: calibratedPwin,
                isContextStillValid: () => NMapScreen.Instance != null
                    && GodotObject.IsInstanceValid(NMapScreen.Instance)
                    && NMapScreen.Instance.IsOpen,
                autoDismissMs: 4200UL);
            Log.Info($"[Tutor/MapCoach] Confirmed clean drawn route matching GM: {FormatMapPointLabel(gmStartNode)} ({tracedSummary})");
        }
    }

    // =========================================================================
    // =========================================================================
    //  Public Hint API Across ALL 7 SpireNet Surfaces (Used by [?] / H Hotkey)
    // =========================================================================

    /// <summary>
    /// Evaluates the local human's currently active screen (Combat, CardReward, RestSite,
    /// Neow/Event, Map Pathing, or Merchant Shop) using the pre-warmed SpireNet cache and
    /// returns a grounded Grandmaster hint snapshot (with instant summary, <see cref="TutorCritiqueContext"/>,
    /// one-click <c>ExecuteBestAction</c>, and screen validity guard). Works in 0-bot 1P Solo,
    /// Co-op AI, and Multiplayer. Triggers off-thread pre-warming if cache is cold.
    /// </summary>
    public TutorHintSnapshot? EvaluateCurrentScreenForHint(int? focusedHoverRow = null)
    {
        if (Entry.IsSmokeTest) return null;
        if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
            return null;

        TcpBrain? tcp = _coord.EnsureBrainAwakeForTutor();
        if (tcp != null)
        {
            TryPrecomputeActiveSurface(tcp, rm, run, localPlayer, localSeat);
        }

        CachedEval? ce = _cached;
        if (ce == null || ce.Seat != localSeat || ce.Actions.Count == 0)
            return null;

        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        int topRow = ranked.Count > 0 ? ranked[0].RepresentativeRow : ce.Eval.TopActionRow;
        if (topRow < 0 || topRow >= ce.Actions.Count) return null;
        LegalAction topAct = ce.Actions[topRow];
        AutopilotDecisionSurface mappedSurf = MapEvalSurface(ce.Surface);
        bool isShopRugClosed = mappedSurf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        string topGroupKey = ranked.Count > 0
            ? ranked[0].GroupKey
            : AutopilotProbOverlay.BuildCanonicalActionGroupKey(mappedSurf, topAct, localPlayer, isShopRugClosed);

        int defaultRunnerUp = ranked.Count > 1
            ? ranked[1].RepresentativeRow
            : FindRunnerUpActionRow(ce.Surface, ce, topRow);
        bool isHoverCmp = false;
        if (focusedHoverRow.HasValue && focusedHoverRow.Value >= 0 && focusedHoverRow.Value < ce.Actions.Count)
        {
            string focusedKey = AutopilotProbOverlay.BuildCanonicalActionGroupKey(mappedSurf, ce.Actions[focusedHoverRow.Value], localPlayer, isShopRugClosed);
            isHoverCmp = !string.Equals(focusedKey, topGroupKey, StringComparison.Ordinal)
                && focusedHoverRow.Value != topRow
                && !AreEquivalentActions(ce.Surface, ce.Actions[focusedHoverRow.Value], topAct);
        }
        int runnerUpRow = isHoverCmp ? focusedHoverRow!.Value : defaultRunnerUp;
        int thirdRow = !isHoverCmp && ranked.Count > 2
            ? ranked[2].RepresentativeRow
            : FindThirdActionRow(ce.Surface, ce, topRow, runnerUpRow);

        float topProb = ranked.Count > 0
            ? ranked[0].TotalProbability
            : SumEquivalentProb(ce.Surface, ce.Actions, ce.Eval, topRow);
        float runnerUpProb = runnerUpRow >= 0
            ? ResolveGroupedActionProb(ce, ranked, localPlayer, runnerUpRow)
            : 0f;
        float thirdProb = thirdRow >= 0
            ? ResolveGroupedActionProb(ce, ranked, localPlayer, thirdRow)
            : 0f;
        float logitGap = (runnerUpRow >= 0 && ce.Eval.ActionLogits != null
            && topRow < ce.Eval.ActionLogits.Length && runnerUpRow < ce.Eval.ActionLogits.Length
            && float.IsFinite(ce.Eval.ActionLogits[topRow]) && float.IsFinite(ce.Eval.ActionLogits[runnerUpRow]))
            ? ce.Eval.ActionLogits[topRow] - ce.Eval.ActionLogits[runnerUpRow]
            : 0f;
        bool hasLogitGap = runnerUpRow >= 0 && logitGap > 0f;
        float estDropPct = 0f;
        if (runnerUpRow >= 0)
        {
            IsBlunder(ce, runnerUpRow, topRow, out _, out _, out _, out _, out estDropPct, isHover: true);
        }

        switch (ce.Surface)
        {
            case EvalSurface.CardReward:
            {
                if (!TryGetActiveCardRewardScreen(out NCardRewardSelectionScreen? crScreen) || crScreen == null)
                    return null;
                IReadOnlyList<CardCreationResult> options = crScreen._options ?? Array.Empty<CardCreationResult>();
                IReadOnlyList<CardRewardAlternative> alts = crScreen._extraOptions ?? Array.Empty<CardRewardAlternative>();
                if (ComputeCardRewardSig(run, options, alts) != ce.BoardSig) return null;

                bool gmIsSkip = topAct.Verb == Verb.ChooseOption;
                string bestLbl = FormatCardRewardActionLabel(topAct, options, alts);
                string? ruLbl = runnerUpRow >= 0 ? FormatCardRewardActionLabel(ce.Actions[runnerUpRow], options, alts) : null;
                string thirdLbl = thirdRow >= 0 ? FormatCardRewardActionLabel(ce.Actions[thirdRow], options, alts) : "";
                CardModel? gmCard = (topAct.Verb == Verb.PickOfferCard && topAct.Source.Index >= 0 && topAct.Source.Index < options.Count)
                    ? options[topAct.Source.Index].Card
                    : (topAct.Source.Object as CardModel);
                bool ruIsSkip = runnerUpRow >= 0 && ce.Actions[runnerUpRow].Verb == Verb.ChooseOption;
                CardModel? ruCard = (runnerUpRow >= 0 && ce.Actions[runnerUpRow].Verb == Verb.PickOfferCard
                    && ce.Actions[runnerUpRow].Source.Index >= 0 && ce.Actions[runnerUpRow].Source.Index < options.Count)
                    ? options[ce.Actions[runnerUpRow].Source.Index].Card
                    : (runnerUpRow >= 0 ? ce.Actions[runnerUpRow].Source.Object as CardModel : null);

                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.CardReward,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    HumanIsSkip = ruIsSkip,
                    GmIsSkip = gmIsSkip,
                    HumanCardTitle = ruCard?.Title ?? "",
                    HumanCardRarity = ruCard?.Rarity.ToString() ?? "",
                    HumanCardType = ruCard?.Type.ToString() ?? "",
                    GmCardTitle = gmCard?.Title ?? "",
                    GmCardRarity = gmCard?.Rarity.ToString() ?? "",
                    GmCardType = gmCard?.Type.ToString() ?? "",
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                };

                NCardRewardSelectionScreen screenCap = crScreen;
                CardModel? gmCardCap = gmCard;
                int gmAltIdxCap = topAct.Source.Index;
                IReadOnlyList<CardRewardAlternative> altsCap = alts;

                void CommitGmCardReward()
                {
                    if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted)
                        return;
                    ExecuteBypassed(() =>
                    {
                        if (gmCardCap != null)
                        {
                            NCardHolder? gmHolder = screenCap.GetCardHolder(gmCardCap);
                            if (gmHolder != null && GodotObject.IsInstanceValid(gmHolder))
                            {
                                screenCap.SelectCard(gmHolder);
                                return;
                            }
                        }
                        if (gmIsSkip && gmAltIdxCap >= 0 && gmAltIdxCap < altsCap.Count)
                        {
                            screenCap.OnAlternateRewardSelected(gmAltIdxCap);
                        }
                    });
                }

                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.CardReward,
                    ScreenLabel = "Card Draft",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = CommitGmCardReward,
                    IsContextStillValid = () => GodotObject.IsInstanceValid(screenCap)
                        && screenCap._completionSource != null
                        && !screenCap._completionSource.Task.IsCompleted,
                };
            }

            case EvalSurface.Map:
            {
                if (!TryGetActiveMapScreen(run, out _, out List<MapPoint> cands)) return null;
                if (ComputeMapSig(run, localPlayer, cands) != ce.BoardSig) return null;
                if (topAct.Source.Object is not MapPoint gmPt) return null;

                string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
                PlannedActRoute? gmPlan = MapRoutePlanner.PlanFullActRouteFromNode(
                    run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, gmPt);
                string bestLbl = FormatMapPointLabel(gmPt);
                MapPoint? ruPt = runnerUpRow >= 0 ? ce.Actions[runnerUpRow].Source.Object as MapPoint : null;
                string? ruLbl = ruPt != null ? FormatMapPointLabel(ruPt) : null;
                MapPoint? thirdPt = thirdRow >= 0 ? ce.Actions[thirdRow].Source.Object as MapPoint : null;
                string thirdLbl = thirdPt != null ? FormatMapPointLabel(thirdPt) : "";
                PlannedActRoute? ruPlan = ruPt != null
                    ? MapRoutePlanner.PlanFullActRouteFromNode(run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, ruPt)
                    : null;
                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.Map,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    SquadAvgHpPct = ComputeSquadAvgHpPct(run, localPlayer),
                    HumanMapRoomType = ruPt != null ? FormatMapRoomType(ruPt) : "",
                    GmMapRoomType = FormatMapRoomType(gmPt),
                    HumanRouteSummary = ruPlan != null ? FormatRoutePreview(ruPlan.Nodes, 3) : "",
                    GmRouteSummary = gmPlan != null ? FormatRoutePreview(gmPlan.Nodes, 3) : "",
                    GmRouteHasShop = gmPlan != null && gmPlan.TotalShops > 0,
                };
                MapCoord gmCoordCap = gmPt.coord;
                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.Map,
                    ScreenLabel = "Map Path",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = () => CastLocalMapVoteBypassed(rm, run, localPlayer, gmCoordCap),
                    IsContextStillValid = () => NMapScreen.Instance != null
                        && GodotObject.IsInstanceValid(NMapScreen.Instance)
                        && NMapScreen.Instance.IsOpen,
                };
            }

            case EvalSurface.Combat:
            {
                CombatManager? cm = CombatManager.Instance;
                CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
                if (cs == null || cs.CurrentSide != CombatSide.Player) return null;
                if (ComputeCombatSig(run, cs, localPlayer) != ce.BoardSig) return null;

                string bestLbl = FormatCombatLegalAction(topAct, localPlayer);
                string? ruLbl = runnerUpRow >= 0 ? FormatCombatLegalAction(ce.Actions[runnerUpRow], localPlayer) : null;
                string thirdLbl = thirdRow >= 0 ? FormatCombatLegalAction(ce.Actions[thirdRow], localPlayer) : "";
                CardModel? ruCard = (runnerUpRow >= 0 && ce.Actions[runnerUpRow].Verb == Verb.PlayCard)
                    ? ce.Actions[runnerUpRow].Source.Object as CardModel
                    : null;
                Creature? ruTgt = runnerUpRow >= 0 ? ce.Actions[runnerUpRow].Target.Object as Creature : null;
                TutorCritiqueContext baseCtx = BuildCombatContext(
                    topAct.Verb == Verb.EndTurn ? TutorDecisionKind.CombatEndTurn : TutorDecisionKind.CombatPlayCard,
                    run, cs, localPlayer, localSeat, ruCard, ruTgt, topAct, runnerUpRow, topRow,
                    runnerUpProb, topProb, logitGap, hasLogitGap, estDropPct, ce.Eval.CalibratedPwin);
                TutorCritiqueContext ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = baseCtx.Kind,
                    Act = baseCtx.Act,
                    Floor = baseCtx.Floor,
                    RoundNumber = baseCtx.RoundNumber,
                    Seat = baseCtx.Seat,
                    CharacterEntry = baseCtx.CharacterEntry,
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = baseCtx.GmActionLabel,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = baseCtx.CalibratedPwin,
                    PlayerHp = baseCtx.PlayerHp,
                    PlayerMaxHp = baseCtx.PlayerMaxHp,
                    PlayerBlock = baseCtx.PlayerBlock,
                    PlayerEnergy = baseCtx.PlayerEnergy,
                    IncomingDamage = baseCtx.IncomingDamage,
                    UnblockedIncomingDamage = baseCtx.UnblockedIncomingDamage,
                    AliveEnemies = baseCtx.AliveEnemies,
                    HumanCardId = baseCtx.HumanCardId,
                    HumanCardTitle = baseCtx.HumanCardTitle,
                    HumanCardIsAttack = baseCtx.HumanCardIsAttack,
                    HumanCardGainsBlock = baseCtx.HumanCardGainsBlock,
                    HumanCardCost = baseCtx.HumanCardCost,
                    HumanTargetName = baseCtx.HumanTargetName,
                    HumanTargetHp = baseCtx.HumanTargetHp,
                    GmCardId = baseCtx.GmCardId,
                    GmCardTitle = baseCtx.GmCardTitle,
                    GmCardIsAttack = baseCtx.GmCardIsAttack,
                    GmCardIsSkill = baseCtx.GmCardIsSkill,
                    GmCardIsPower = baseCtx.GmCardIsPower,
                    GmCardGainsBlock = baseCtx.GmCardGainsBlock,
                    GmCardAppliesVulnerable = baseCtx.GmCardAppliesVulnerable,
                    GmCardAppliesWeak = baseCtx.GmCardAppliesWeak,
                    GmCardCost = baseCtx.GmCardCost,
                    GmIsEndTurn = baseCtx.GmIsEndTurn,
                    GmIsPotion = baseCtx.GmIsPotion,
                    GmTargetName = baseCtx.GmTargetName,
                    GmTargetHp = baseCtx.GmTargetHp,
                    GmTargetHasVulnerable = baseCtx.GmTargetHasVulnerable,
                };
                int floorCap = run.TotalFloor;
                int roundCap = cs.RoundNumber;
                return new TutorHintSnapshot
                {
                    Kind = ctx.Kind,
                    ScreenLabel = "Combat",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = () => ExecuteCombatGmAction(rm, cs, localPlayer, topAct),
                    IsContextStillValid = () => IsCombatStillOnSameTurn(floorCap, roundCap, localPlayer),
                };
            }

            case EvalSurface.RestSite:
            {
                if (run.CurrentRoom is not RestSiteRoom || rm.RestSiteSynchronizer == null) return null;
                IReadOnlyList<RestSiteOption> opts = rm.RestSiteSynchronizer.GetLocalOptions();
                if (ComputeRestSiteSig(run, localPlayer, opts) != ce.BoardSig) return null;
                if (topAct.Verb != Verb.ChooseOption || topAct.Source.Index < 0 || topAct.Source.Index >= opts.Count) return null;

                RestSiteOption gmOpt = opts[topAct.Source.Index];
                string bestLbl = FormatRestOptionLabel(gmOpt, run, topAct.Aux);
                string? ruLbl = null;
                string ruId = "";
                if (runnerUpRow >= 0 && ce.Actions[runnerUpRow].Verb == Verb.ChooseOption
                    && ce.Actions[runnerUpRow].Source.Index >= 0 && ce.Actions[runnerUpRow].Source.Index < opts.Count)
                {
                    ruLbl = FormatRestOptionLabel(opts[ce.Actions[runnerUpRow].Source.Index], run, ce.Actions[runnerUpRow].Aux);
                    ruId = opts[ce.Actions[runnerUpRow].Source.Index].OptionId ?? "";
                }
                string thirdLbl = (thirdRow >= 0 && ce.Actions[thirdRow].Verb == Verb.ChooseOption
                    && ce.Actions[thirdRow].Source.Index >= 0 && ce.Actions[thirdRow].Source.Index < opts.Count)
                    ? FormatRestOptionLabel(opts[ce.Actions[thirdRow].Source.Index], run, ce.Actions[thirdRow].Aux)
                    : "";

                string lowestAllyName = "";
                float lowestAllyPct = 100f;
                for (int s = 0; s < run.Players.Count; s++)
                {
                    if (s == localSeat) continue;
                    Player ally = run.Players[s];
                    if (!ally.Creature.IsAlive) continue;
                    float pct = ally.Creature.MaxHp > 0 ? (100f * ally.Creature.CurrentHp / ally.Creature.MaxHp) : 100f;
                    if (pct < lowestAllyPct)
                    {
                        lowestAllyPct = pct;
                        lowestAllyName = Config.FormatCharTitle(ally.Character?.Id.Entry);
                    }
                }

                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.RestSite,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    HumanOptionId = ruId,
                    GmOptionId = gmOpt.OptionId ?? "",
                    LowestAllyName = lowestAllyName,
                    LowestAllyHpPct = lowestAllyPct,
                };
                int gmOptIdxCap = topAct.Source.Index;
                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.RestSite,
                    ScreenLabel = "Campfire",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = () => InvokeRestOptionBypassed(rm.RestSiteSynchronizer, opts, gmOptIdxCap),
                    IsContextStillValid = () => RunManager.Instance?.State?.CurrentRoom is RestSiteRoom,
                };
            }

            case EvalSurface.Event:
            {
                if (run.CurrentRoom is not EventRoom || rm.EventSynchronizer == null) return null;
                EventModel? ev = TryGetLocalEventSafe(rm.EventSynchronizer);
                if (ev == null || ev.IsFinished) return null;
                if (ComputeEventSig(run, localPlayer, ev, rm.EventSynchronizer) != ce.BoardSig) return null;
                IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
                if (topAct.Verb != Verb.ChooseOption || topAct.Source.Index < 0 || topAct.Source.Index >= opts.Count) return null;

                EventOption gmOpt = opts[topAct.Source.Index];
                bool isNeow = ev.Id.Entry?.Contains("NEOW", StringComparison.OrdinalIgnoreCase) ?? false;
                string evTitle = FormatEventTitle(ev, isNeow);
                string bestLbl = FormatEventOptionLabel(gmOpt, topAct.Source.Index);
                EventOption? ruOpt = (runnerUpRow >= 0 && ce.Actions[runnerUpRow].Verb == Verb.ChooseOption
                    && ce.Actions[runnerUpRow].Source.Index >= 0 && ce.Actions[runnerUpRow].Source.Index < opts.Count)
                    ? opts[ce.Actions[runnerUpRow].Source.Index]
                    : null;
                string? ruLbl = ruOpt != null ? FormatEventOptionLabel(ruOpt, ce.Actions[runnerUpRow].Source.Index) : null;
                string thirdLbl = (thirdRow >= 0 && ce.Actions[thirdRow].Verb == Verb.ChooseOption
                    && ce.Actions[thirdRow].Source.Index >= 0 && ce.Actions[thirdRow].Source.Index < opts.Count)
                    ? FormatEventOptionLabel(opts[ce.Actions[thirdRow].Source.Index], ce.Actions[thirdRow].Source.Index)
                    : "";
                bool ruWillKill = false;
                try { ruWillKill = ruOpt?.WillKillPlayer != null && ruOpt.WillKillPlayer(localPlayer); } catch { }
                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.Event,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    EventTitle = evTitle,
                    IsNeowEvent = isNeow,
                    HumanOptionDesc = ruOpt != null ? FormatEventOptionDesc(ruOpt) : "",
                    GmOptionDesc = FormatEventOptionDesc(gmOpt),
                    HumanWillKillPlayer = ruWillKill,
                };
                int gmOptIdxCap = topAct.Source.Index;
                EventModel evCap = ev;
                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.Event,
                    ScreenLabel = isNeow ? "Neow" : "Event",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = () => InvokeEventOptionBypassed(rm.EventSynchronizer, evCap, gmOptIdxCap),
                    IsContextStillValid = () => RunManager.Instance?.State?.CurrentRoom is EventRoom
                        && ReferenceEquals(RunManager.Instance.EventSynchronizer?.GetLocalEvent(), evCap)
                        && !evCap.IsFinished,
                };
            }

            case EvalSurface.Shop:
            {
                if (run.CurrentRoom is not MerchantRoom) return null;
                MerchantInventory? inv = GetLocalShopInventory(rm, localPlayer);
                if (inv == null || ComputeShopSig(run, localPlayer, inv) != ce.BoardSig) return null;

                MerchantEntry? gmEntry = topAct.Verb == Verb.ChooseOption ? topAct.Source.Object as MerchantEntry : null;
                bool gmSaveGold = topAct.Verb == Verb.Proceed || gmEntry == null;
                string bestLbl = gmSaveGold ? "Skip / Save Gold" : $"Buy {TcpBrain.DescribeShopEntry(gmEntry!)}";
                string? ruLbl = null;
                MerchantEntry? ruEntry = null;
                if (runnerUpRow >= 0)
                {
                    LegalAction ruAct = ce.Actions[runnerUpRow];
                    ruEntry = ruAct.Verb == Verb.ChooseOption ? ruAct.Source.Object as MerchantEntry : null;
                    ruLbl = ruEntry != null
                        ? $"Buy {TcpBrain.DescribeShopEntry(ruEntry)}"
                        : "Skip / Save Gold";
                }
                string thirdLbl = "";
                if (thirdRow >= 0)
                {
                    LegalAction tAct = ce.Actions[thirdRow];
                    thirdLbl = tAct.Verb == Verb.ChooseOption && tAct.Source.Object is MerchantEntry tEntry
                        ? $"Buy {TcpBrain.DescribeShopEntry(tEntry)}"
                        : "Skip / Save Gold";
                }
                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.Shop,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    HumanItemCost = ruEntry?.Cost ?? 0,
                    HumanItemCategory = ruEntry != null ? FormatShopEntryCategory(ruEntry) : "Save Gold",
                    GmItemCost = gmEntry?.Cost ?? 0,
                    GmItemCategory = gmSaveGold ? "Save Gold" : FormatShopEntryCategory(gmEntry!),
                    GmIsSaveGold = gmSaveGold,
                };
                MerchantEntry? gmEntryCap = gmEntry;
                MerchantInventory invCap = inv;
                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.Shop,
                    ScreenLabel = "Shop",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = gmSaveGold || gmEntryCap == null
                        ? null
                        : () => InvokeShopPurchaseBypassed(rm, invCap, gmEntryCap),
                    IsContextStillValid = () => RunManager.Instance?.State?.CurrentRoom is MerchantRoom,
                };
            }

            case EvalSurface.Relic:
            {
                IReadOnlyList<RelicModel>? liveRelics = null;
                NChooseARelicSelection? chooseScreen = null;
                List<int>? seatVotes = null;
                if (ce.IsChooseRelicOverlay)
                {
                    if (!TryGetActiveChooseRelicScreen(out chooseScreen, out liveRelics) || chooseScreen == null || liveRelics == null || liveRelics.Count < 2)
                        return null;
                }
                else
                {
                    if (!TryGetActiveTreasureRelics(rm, run, out liveRelics, out seatVotes) || liveRelics == null || liveRelics.Count < 2)
                        return null;
                }
                if (ComputeRelicSig(run, localPlayer, liveRelics, ce.IsChooseRelicOverlay, seatVotes) != ce.BoardSig)
                    return null;

                int gmIdx = topAct.Source.Index;
                if (gmIdx < 0 || gmIdx >= liveRelics.Count) return null;
                RelicModel gmRelic = liveRelics[gmIdx];
                string bestLbl = FormatRelicLabel(gmRelic);
                RelicModel? ruRelic = (runnerUpRow >= 0 && ce.Actions[runnerUpRow].Source.Index >= 0 && ce.Actions[runnerUpRow].Source.Index < liveRelics.Count)
                    ? liveRelics[ce.Actions[runnerUpRow].Source.Index]
                    : null;
                string? ruLbl = ruRelic != null ? FormatRelicLabel(ruRelic) : null;
                string thirdLbl = (thirdRow >= 0 && ce.Actions[thirdRow].Source.Index >= 0 && ce.Actions[thirdRow].Source.Index < liveRelics.Count)
                    ? FormatRelicLabel(liveRelics[ce.Actions[thirdRow].Source.Index])
                    : "";

                var ctx = new TutorCritiqueContext
                {
                    IsActiveHint = true,
                    IsHoverComparison = isHoverCmp,
                    Kind = TutorDecisionKind.Relic,
                    Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
                    HumanActionLabel = ruLbl ?? "",
                    GmActionLabel = bestLbl,
                    ThirdActionLabel = thirdLbl,
                    HumanActionRow = runnerUpRow,
                    GmActionRow = topRow,
                    HumanProb = runnerUpProb,
                    GmProb = topProb,
                    ThirdProb = thirdProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    HumanRelicTitle = ruLbl ?? "",
                    HumanRelicRarity = ruRelic?.Rarity.ToString() ?? "",
                    HumanRelicDesc = ruRelic != null ? FormatRelicDesc(ruRelic) : "",
                    GmRelicTitle = bestLbl,
                    GmRelicRarity = gmRelic.Rarity.ToString(),
                    GmRelicDesc = FormatRelicDesc(gmRelic),
                    IsBossOrChooseRelic = ce.IsChooseRelicOverlay,
                    RelicCount = localPlayer.Relics?.Count ?? 0,
                };

                Action? execBest;
                Func<bool> isValid;
                if (ce.IsChooseRelicOverlay && chooseScreen != null)
                {
                    NChooseARelicSelection screenCap = chooseScreen;
                    RelicModel gmRelicCap = gmRelic;
                    execBest = () =>
                    {
                        NRelicBasicHolder? h = FindRelicHolderInChooseScreen(screenCap, gmRelicCap);
                        if (h != null && GodotObject.IsInstanceValid(screenCap) && GodotObject.IsInstanceValid(h)
                            && screenCap._completionSource != null && !screenCap._completionSource.Task.IsCompleted)
                        {
                            ExecuteBypassed(() => screenCap.SelectHolder(h));
                        }
                    };
                    isValid = () => GodotObject.IsInstanceValid(screenCap)
                        && screenCap._completionSource != null
                        && !screenCap._completionSource.Task.IsCompleted;
                }
                else
                {
                    TreasureRoomRelicSynchronizer? syncCap = rm.TreasureRoomRelicSynchronizer;
                    int gmIdxCap = gmIdx;
                    execBest = syncCap != null ? () => ExecuteBypassed(() => syncCap.PickRelicLocally(gmIdxCap)) : null;
                    isValid = () => RunManager.Instance?.State?.CurrentRoom is TreasureRoom
                        && NRun.Instance?.TreasureRoom?._isRelicCollectionOpen == true;
                }

                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.Relic,
                    ScreenLabel = ce.IsChooseRelicOverlay ? "Relic Choice" : "Treasure Relic",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = execBest,
                    IsContextStillValid = isValid,
                };
            }

            case EvalSurface.CardSelect:
            {
                if (!TryGetActiveCardSelect(localPlayer, out BotSelectionPrompt? prompt, out List<CardModel> raw, out List<CardModel> pickedSoFar)
                    || prompt == null || raw.Count == 0)
                    return null;
                if (ComputeCardSelectSig(run, prompt, raw, pickedSoFar) != ce.BoardSig) return null;

                string bestLbl = FormatCardSelectActionLabel(topAct, prompt);
                string? ruLbl = runnerUpRow >= 0 ? FormatCardSelectActionLabel(ce.Actions[runnerUpRow], prompt) : null;
                string thirdLbl = thirdRow >= 0 ? FormatCardSelectActionLabel(ce.Actions[thirdRow], prompt) : "";

                TutorCritiqueContext ctx = BuildCardSelectContext(
                    isHint: true, run, localPlayer, localSeat, prompt, ce,
                    ruLbl ?? "", bestLbl, runnerUpRow, topRow, runnerUpProb, topProb, logitGap, hasLogitGap, estDropPct, topAct,
                    isHoverComparison: isHoverCmp, thirdLabel: thirdLbl, thirdProb: thirdProb);

                Action? execBest = null;
                if (prompt.Kind == CardSelectKind.ChooseACard
                    && NOverlayStack.Instance?.Peek() is NChooseACardSelectionScreen chooseScreen
                    && GodotObject.IsInstanceValid(chooseScreen))
                {
                    NChooseACardSelectionScreen screenCap = chooseScreen;
                    CardModel? gmCardCap = topAct.Verb == Verb.SelectCard ? topAct.Source.Object as CardModel : null;
                    bool gmIsSkip = topAct.Verb == Verb.Skip;
                    execBest = () =>
                    {
                        if (!GodotObject.IsInstanceValid(screenCap) || screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted)
                            return;
                        ExecuteBypassed(() =>
                        {
                            if (gmIsSkip && screenCap._canSkip)
                            {
                                screenCap.OnSkipButtonReleased(null!);
                            }
                            else if (gmCardCap != null)
                            {
                                NCardHolder? h = FindCardHolderInChooseScreen(screenCap, gmCardCap);
                                if (h != null && GodotObject.IsInstanceValid(h)) screenCap.SelectHolder(h);
                            }
                        });
                    };
                }
                else if (topAct.Verb == Verb.SelectCard
                    && topAct.Source.Object is CardModel gridGmCard
                    && NOverlayStack.Instance?.Peek() is NCardGridSelectionScreen gridScreen
                    && GodotObject.IsInstanceValid(gridScreen))
                {
                    NCardGridSelectionScreen gridCap = gridScreen;
                    CardModel gmCardCap = gridGmCard;
                    execBest = () =>
                    {
                        if (!GodotObject.IsInstanceValid(gridCap) || gridCap._completionSource == null || gridCap._completionSource.Task.IsCompleted)
                            return;
                        ExecuteBypassed(() => gridCap.OnCardClicked(gmCardCap));
                    };
                }

                BotSelectionPrompt promptCap = prompt;
                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.CardSelect,
                    ScreenLabel = FormatCardSelectKindName(prompt.Kind),
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = execBest,
                    IsContextStillValid = () => promptCap.IsOpen,
                };
            }

            case EvalSurface.Bundle:
            {
                if (!TryGetActiveBundleScreen(out NChooseABundleSelectionScreen? bundleScreen, out IReadOnlyList<IReadOnlyList<CardModel>>? bundles, out bool canSkip)
                    || bundleScreen == null || bundles == null || bundles.Count == 0)
                {
                    return null;
                }
                if (ComputeBundleSig(run, localPlayer, bundles, canSkip) != ce.BoardSig) return null;

                LegalAction altAct = runnerUpRow >= 0 ? ce.Actions[runnerUpRow] : default;
                LegalAction? thirdAct = thirdRow >= 0 ? ce.Actions[thirdRow] : (LegalAction?)null;

                string bestLbl = FormatBundleActionLabel(topAct, ce.BundleOptions);
                string? ruLbl = runnerUpRow >= 0 ? FormatBundleActionLabel(altAct, ce.BundleOptions) : null;
                string thirdLbl = thirdAct.HasValue ? FormatBundleActionLabel(thirdAct.Value, ce.BundleOptions) : "";
                string thirdCards = thirdAct.HasValue ? FormatBundleCardsSummary(thirdAct.Value, ce.BundleOptions) : "";

                TutorCritiqueContext ctx = BuildBundleContext(
                    isHint: true, run, localPlayer, localSeat, ce,
                    altAct, topAct, runnerUpRow, topRow, runnerUpProb, topProb, logitGap, hasLogitGap, estDropPct,
                    isHoverComparison: isHoverCmp, thirdLabel: thirdLbl, thirdProb: thirdProb, thirdCardsSummary: thirdCards);

                NChooseABundleSelectionScreen screenCap = bundleScreen;
                IReadOnlyList<CardModel>? gmBundleCap = topAct.Verb == Verb.ChooseOption ? topAct.Source.Object as IReadOnlyList<CardModel> : null;
                bool gmIsSkip = topAct.Verb == Verb.Skip;

                return new TutorHintSnapshot
                {
                    Kind = TutorDecisionKind.Bundle,
                    ScreenLabel = "Card Bundle",
                    BestActionLabel = bestLbl,
                    RunnerUpActionLabel = ruLbl,
                    BestActionProb = topProb,
                    RunnerUpProb = runnerUpProb,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    InstantSummary = _explainer.ExplainInstant(ctx).Text,
                    CritiqueContext = ctx,
                    ExecuteBestAction = () => CommitChooseBundle(screenCap, gmBundleCap, gmIsSkip),
                    IsContextStillValid = () => GodotObject.IsInstanceValid(screenCap)
                        && screenCap._completionSource != null
                        && !screenCap._completionSource.Task.IsCompleted,
                };
            }

            default:
                return null;
        }
    }

    // =========================================================================
    //  Active Hint ("Ask Grandmaster" [?] Button & Hotkey H — All 7 Surfaces!)
    // =========================================================================

    /// <summary>
    /// On-demand Grandmaster hint triggered by clicking <c>[?]</c> or pressing <c>H</c>
    /// across ALL 7 SpireNet surfaces: Combat (Play Card &amp; End Turn), Card Rewards, Campfires,
    /// Neow &amp; Events, Map Pathing, and Merchant Shops (works in 0-bot 1P Solo, Co-op AI, and Multiplayer).
    /// Reads the pre-warmed off-thread SpireNet cache instantaneously via <see cref="EvaluateCurrentScreenForHint"/>,
    /// or evaluates off-thread on demand if the cache is cold.
    /// </summary>
    public void RequestActiveHint(bool fromHotkey = false)
    {
        if (Entry.IsSmokeTest) return;
        if (!IsTutorEffectivelyEnabled)
        {
            if (!fromHotkey)
            {
                _overlay.ShowInfoHint("Live Tutor OFF", "Turn Live Tutor ON in Bot Hub or Mod Options (F5) to ask the Grandmaster.");
            }
            return;
        }

        if (_overlay.IsHintMode)
        {
            _overlay.Hide();
            return;
        }
        if (_overlay.IsBlockingModalVisible)
        {
            return;
        }
        if (_overlay.IsVisible)
        {
            // Dismiss any non-blocking Coach Nod toast before presenting the requested hint
            _overlay.Hide();
        }

        if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
        {
            if (!fromHotkey)
            {
                _overlay.ShowInfoHint("Standing By", "Ask Grandmaster works in Combat, Card Rewards, Campfires, Neow/Events, Map, and Shops.");
            }
            return;
        }

        TcpBrain? tcp = _coord.EnsureBrainAwakeForTutor();
        if (tcp == null)
        {
            if (!fromHotkey)
            {
                _overlay.ShowInfoHint("Neural Brain Offline", "Switch Brain Mode away from Heuristic in Mod Options (F5) to enable SpireNet Grandmaster hints.");
            }
            return;
        }

        // Fast path: warm cache hit across ALL 8 SpireNet surfaces via EvaluateCurrentScreenForHint()!
        // If the player presses H while hovering an option, evaluate THAT hovered choice directly against GM #1!
        int? hoveredAltRow = null;
        if (_cached != null && !IsEvalSurfaceEnabled(_cached.Surface))
        {
            ShowDisabledSurfaceHint(TutorSurfacePreferences.FromEvalSurface(_cached.Surface), fromHotkey);
            return;
        }
        if (_cached != null && _cached.Seat == localSeat && _cached.Actions.Count >= 2)
        {
            int hr = ResolveHoveredActionRow(_cached, rm, run, localPlayer, out _, out _);
            if (hr >= 0 && hr < _cached.Actions.Count)
            {
                hoveredAltRow = hr;
            }
        }
        TutorHintSnapshot? warmSnap = EvaluateCurrentScreenForHint(hoveredAltRow);
        if (warmSnap != null)
        {
            PresentHintSnapshot(warmSnap);
            return;
        }

        // Cold cache fallback: evaluate the active surface off-thread on demand (zero frame stutter)!
        // 1. Choose-A-Relic overlay active?
        if (TryGetActiveChooseRelicScreen(out NChooseARelicSelection? chooseRelicScreen, out IReadOnlyList<RelicModel>? chooseRelics)
            && chooseRelicScreen != null && chooseRelics != null && chooseRelics.Count >= 2)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.BossRelics, fromHotkey);
                return;
            }
            ulong sig = ComputeRelicSig(run, localPlayer, chooseRelics, isChooseRelicOverlay: true, seatVotes: null);
            EvaluateAndPresentRelicHintAsync(tcp, run, localPlayer, localSeat, chooseRelics, isChooseRelicOverlay: true, seatVotes: null, sig, fromHotkey);
            return;
        }

        // 2. Card Reward screen active?
        if (TryGetActiveCardRewardScreen(out NCardRewardSelectionScreen? crScreen) && crScreen != null)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.CardRewards, fromHotkey);
                return;
            }
            IReadOnlyList<CardCreationResult> options = crScreen._options ?? Array.Empty<CardCreationResult>();
            IReadOnlyList<CardRewardAlternative> alts = crScreen._extraOptions ?? Array.Empty<CardRewardAlternative>();
            if (options.Count == 0)
            {
                if (!fromHotkey) _overlay.ShowInfoHint("Card Reward", "No card options available to evaluate.");
                return;
            }
            ulong sig = ComputeCardRewardSig(run, options, alts);
            EvaluateAndPresentCardRewardHintAsync(tcp, rm, run, localPlayer, localSeat, crScreen, options, alts, sig, fromHotkey);
            return;
        }

        // 2b. Choose-A-Bundle screen active (Neow / Event card packs)?
        if (TryGetActiveBundleScreen(out NChooseABundleSelectionScreen? bundleScreen, out IReadOnlyList<IReadOnlyList<CardModel>>? bundles, out bool bundleCanSkip)
            && bundleScreen != null && bundles != null && bundles.Count > 0)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.CardRewards, fromHotkey);
                return;
            }
            ulong sig = ComputeBundleSig(run, localPlayer, bundles, bundleCanSkip);
            EvaluateAndPresentBundleHintAsync(tcp, run, localPlayer, localSeat, bundleScreen, bundles, bundleCanSkip, sig, fromHotkey);
            return;
        }

        // 3. Card Selection screen active (Smith Upgrade, Removal, Discard, CombatPile, ChooseACard, Enchant)?
        if (TryGetActiveCardSelect(localPlayer, out BotSelectionPrompt? csPrompt, out List<CardModel> csRaw, out List<CardModel> csPicked)
            && csPrompt != null && csRaw.Count > 0)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.CardRewards))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.CardRewards, fromHotkey);
                return;
            }
            ulong sig = ComputeCardSelectSig(run, csPrompt, csRaw, csPicked);
            EvaluateAndPresentCardSelectHintAsync(tcp, run, localPlayer, localSeat, csPrompt, csRaw, csPicked, sig, fromHotkey);
            return;
        }

        // 4. Map Screen open (can overlay Rest / Event / Shop / Post-Combat)?
        if (TryGetActiveMapScreen(run, out _, out List<MapPoint> mapCandidates))
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.Map))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.Map, fromHotkey);
                return;
            }
            if (mapCandidates.Count == 0)
            {
                if (!fromHotkey) _overlay.ShowInfoHint("Map Path", "No travelable map nodes available right now.");
                return;
            }
            ulong sig = ComputeMapSig(run, localPlayer, mapCandidates);
            EvaluateAndPresentMapHintAsync(tcp, run, localPlayer, localSeat, mapCandidates, sig, fromHotkey);
            return;
        }

        // 5. Active Combat — local human's turn?
        CombatManager? cm = CombatManager.Instance;
        if (cm != null && cm.IsInProgress)
        {
            if (!IsSurfaceEnabled(TutorSurfaceKind.Combat))
            {
                ShowDisabledSurfaceHint(TutorSurfaceKind.Combat, fromHotkey);
                return;
            }
            CombatState? cs = cm.DebugOnlyGetState();
            if (cs != null
                && cs.CurrentSide == CombatSide.Player
                && localPlayer.Creature.IsAlive
                && !cm.IsPlayerReadyToEndTurn(localPlayer)
                && !rm.ActionExecutor.IsRunning
                && !HasBlockingOverlay())
            {
                ulong sig = ComputeCombatSig(run, cs, localPlayer);
                EvaluateAndPresentCombatHintAsync(tcp, rm, run, cs, localPlayer, localSeat, sig, fromHotkey);
                return;
            }
            if (!fromHotkey)
            {
                _overlay.ShowInfoHint("Wait For Your Turn", "Ask Grandmaster is ready once it is your turn in Combat (with no blocking overlay open).");
            }
            return;
        }

        if (!HasBlockingOverlay())
        {
            // 6. Treasure Room chest relic picking?
            if (TryGetActiveTreasureRelics(rm, run, out IReadOnlyList<RelicModel>? tRelics, out List<int>? seatVotes)
                && tRelics != null && tRelics.Count >= 2)
            {
                if (!IsSurfaceEnabled(TutorSurfaceKind.BossRelics))
                {
                    ShowDisabledSurfaceHint(TutorSurfaceKind.BossRelics, fromHotkey);
                    return;
                }
                ulong sig = ComputeRelicSig(run, localPlayer, tRelics, isChooseRelicOverlay: false, seatVotes);
                EvaluateAndPresentRelicHintAsync(tcp, run, localPlayer, localSeat, tRelics, isChooseRelicOverlay: false, seatVotes, sig, fromHotkey);
                return;
            }

            // 7. Rest Site room?
            if (run.CurrentRoom is RestSiteRoom && rm.RestSiteSynchronizer != null)
            {
                if (!IsSurfaceEnabled(TutorSurfaceKind.RestSite))
                {
                    ShowDisabledSurfaceHint(TutorSurfaceKind.RestSite, fromHotkey);
                    return;
                }
                RestSiteSynchronizer sync = rm.RestSiteSynchronizer;
                IReadOnlyList<RestSiteOption> opts = sync.GetLocalOptions();
                if (opts == null || opts.Count == 0)
                {
                    if (!fromHotkey) _overlay.ShowInfoHint("Campfire", "No campfire options available right now.");
                    return;
                }
                ulong sig = ComputeRestSiteSig(run, localPlayer, opts);
                EvaluateAndPresentRestSiteHintAsync(tcp, run, localPlayer, localSeat, sync, opts, sig, fromHotkey);
                return;
            }

            // 8. Neow & Events room?
            if (run.CurrentRoom is EventRoom && rm.EventSynchronizer != null)
            {
                if (!IsSurfaceEnabled(TutorSurfaceKind.Events))
                {
                    ShowDisabledSurfaceHint(TutorSurfaceKind.Events, fromHotkey);
                    return;
                }
                EventSynchronizer esync = rm.EventSynchronizer;
                EventModel? ev = TryGetLocalEventSafe(esync);
                if (ev != null && !ev.IsFinished)
                {
                    IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
                    int unlockedCount = 0;
                    for (int i = 0; i < opts.Count; i++)
                    {
                        if (opts[i] != null && !opts[i].IsLocked && !opts[i].IsProceed) unlockedCount++;
                    }
                    if (unlockedCount >= 1)
                    {
                        ulong sig = ComputeEventSig(run, localPlayer, ev, esync);
                        EvaluateAndPresentEventHintAsync(tcp, run, localPlayer, localSeat, esync, ev, opts, sig, fromHotkey);
                        return;
                    }
                }
            }

            // 9. Merchant Shop room?
            if (run.CurrentRoom is MerchantRoom)
            {
                if (!IsSurfaceEnabled(TutorSurfaceKind.Shop))
                {
                    ShowDisabledSurfaceHint(TutorSurfaceKind.Shop, fromHotkey);
                    return;
                }
                MerchantInventory? inv = GetLocalShopInventory(rm, localPlayer);
                if (inv != null)
                {
                    ulong sig = ComputeShopSig(run, localPlayer, inv);
                    EvaluateAndPresentShopHintAsync(tcp, run, localPlayer, localSeat, inv, sig, fromHotkey);
                    return;
                }
            }
        }

        if (!fromHotkey)
        {
            _overlay.ShowInfoHint("Standing By", "Ask Grandmaster works across all 8 surfaces: Combat, Card Rewards, Events, Map, Shop, Campfire, Relics, and Card Selections.");
        }
    }

    private void ShowDisabledSurfaceHint(TutorSurfaceKind? kind, bool fromHotkey)
    {
        if (fromHotkey || !kind.HasValue) return;
        TutorSurfaceInfo info = TutorSurfacePreferences.GetInfo(kind.Value);
        _overlay.ShowInfoHint(
            $"{info.Icon} {info.Title} Paused",
            $"You turned off Tutor coaching for {info.Title}. Re-enable it anytime in 🎛 Surfaces (Deck › Tutor or F5 › 🎓 Tutor).");
    }

    private void PresentHintSnapshot(TutorHintSnapshot snap)
    {
        ShowHintWithAsyncUpgrade(
            snap.CritiqueContext,
            onDoGmPick: snap.ExecuteBestAction,
            onGotIt: () => { },
            isValid: snap.IsContextStillValid ?? (() => true));

        Log.Info($"[Tutor] Active Hint ({snap.ScreenLabel} F{snap.CritiqueContext.Floor}): #1={snap.BestActionLabel} ({snap.BestActionProb:P0}), #2={snap.RunnerUpActionLabel ?? "none"} ({snap.RunnerUpProb:P0})");
    }

    private void EvaluateAndPresentCombatHintAsync(
        TcpBrain tcp,
        RunManager rm,
        RunState run,
        CombatState combat,
        Player localPlayer,
        int localSeat,
        ulong sig,
        bool fromHotkey,
        int retryDepth = 0)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeCombatOnMainThread(run, combat, localPlayer, localSeat);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey)
            {
                _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try pressing H or clicking Explain again in a second.");
            }
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        int round = combat.RoundNumber;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (!IsCombatStillOnSameTurn(floor, round, localPlayer)) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Combat,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = round,
                        Actions = actions,
                        Eval = res.Value,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null)
                    {
                        PresentHintSnapshot(snap);
                    }
                    else if (retryDepth < 2 && CombatManager.Instance?.DebugOnlyGetState() is CombatState liveCs
                        && liveCs.CurrentSide == CombatSide.Player)
                    {
                        // Opening-hand card draw can advance BoardSig mid-eval (~110ms) — re-evaluate once
                        // against the settled hand so the user's [?] Hint click is never silently dropped!
                        ulong liveSig = ComputeCombatSig(run, liveCs, localPlayer);
                        EvaluateAndPresentCombatHintAsync(tcp, rm, run, liveCs, localPlayer, localSeat, liveSig, fromHotkey, retryDepth + 1);
                    }
                }
                else if (!fromHotkey)
                {
                    _overlay.ShowInfoHint("Warming Up", "SpireNet did not return a score yet — try [?] again in a moment.");
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentCardRewardHintAsync(
        TcpBrain tcp,
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        NCardRewardSelectionScreen screen,
        IReadOnlyList<CardCreationResult> options,
        IReadOnlyList<CardRewardAlternative> alts,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        CardReward? backing = FindBackingCardReward(rm, localSeat, screen);
        if (backing == null)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Card Reward", "Could not inspect this card reward right now.");
            return;
        }
        var (frame, actions) = tcp.EncodeCardRewardOnMainThread(run, backing, localSeat, alts);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.CardReward,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        CardRewardOptions = options,
                        CardRewardAlts = alts,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentRestSiteHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        RestSiteSynchronizer sync,
        IReadOnlyList<RestSiteOption> opts,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeRestOnMainThread(run, localPlayer, localSeat, opts);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (RunManager.Instance?.State?.CurrentRoom is not RestSiteRoom) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.RestSite,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        RestOptions = opts,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentEventHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        EventSynchronizer esync,
        EventModel ev,
        IReadOnlyList<EventOption> opts,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeEventOnMainThread(run, localPlayer, localSeat, ev, esync);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (RunManager.Instance?.State?.CurrentRoom is not EventRoom || ev.IsFinished) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Event,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        EventRef = ev,
                        EventOptions = opts,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentMapHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        List<MapPoint> candidates,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeMapOnMainThread(run, localSeat, candidates);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        List<MapPoint> candCopy = new List<MapPoint>(candidates);

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (NMapScreen.Instance == null || !GodotObject.IsInstanceValid(NMapScreen.Instance) || !NMapScreen.Instance.IsOpen) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Map,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        MapCandidates = candCopy,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentShopHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        MerchantInventory inv,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeShopOnMainThread(run, localPlayer, localSeat, inv);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (RunManager.Instance?.State?.CurrentRoom is not MerchantRoom) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Shop,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        ShopInventory = inv,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentRelicHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        IReadOnlyList<RelicModel> relics,
        bool isChooseRelicOverlay,
        IReadOnlyList<int>? seatVotes,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        TreasureRoom? troom = run.CurrentRoom as TreasureRoom;
        var (frame, actions) = tcp.EncodeTreasureRelicOnMainThread(run, troom, localSeat, relics, seatVotes);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey) _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        List<RelicModel> relicsCopy = new List<RelicModel>(relics);

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Relic,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        RelicOptions = relicsCopy,
                        IsChooseRelicOverlay = isChooseRelicOverlay,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentCardSelectHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        BotSelectionPrompt prompt,
        List<CardModel> raw,
        List<CardModel> pickedSoFar,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeCardSelectOnMainThread(
            run, prompt, localSeat, raw, pickedSoFar,
            out List<CardModel> options,
            out List<List<CardModel>>? members,
            out BotSelectionRules rules);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey)
            {
                if (actions.Count == 1)
                {
                    _overlay.ShowInfoHint(FormatCardSelectKindName(prompt.Kind), $"Only one option available: {FormatCardSelectActionLabel(actions[0], prompt)}.");
                }
                else
                {
                    _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
                }
            }
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        TutorEvalRequestToken evalToken = TutorSurfaceRegistry.AllocateEvalToken(gen, sig);
        _latestCardSelectRequestId = evalToken.RequestId;
        int floor = run.TotalFloor;
        int pickedCount = pickedSoFar.Count;
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (!TutorSurfaceRegistry.IsCurrentEvalToken(evalToken, _evalGeneration, _latestCardSelectRequestId, _inflightSig, inflightActive: false)
                    || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible || !prompt.IsOpen) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.CardSelect,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        CardSelectPrompt = prompt,
                        CardSelectOptions = options,
                        CardSelectMembers = members,
                        CardSelectRules = rules,
                        CardSelectPickedCount = pickedCount,
                    };
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void EvaluateAndPresentBundleHintAsync(
        TcpBrain tcp,
        RunState run,
        Player localPlayer,
        int localSeat,
        NChooseABundleSelectionScreen screen,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles,
        bool canSkip,
        ulong sig,
        bool fromHotkey)
    {
        if (_hintRequestInFlight) return;
        var (frame, actions) = tcp.EncodeBundleOnMainThread(run, localPlayer, localSeat, bundles, canSkip);
        if (frame == null || actions.Count == 0)
        {
            if (!fromHotkey)
            {
                if (actions.Count == 1)
                {
                    _overlay.ShowInfoHint("Card Bundle", $"Only one option available: {FormatBundleActionLabel(actions[0], bundles)}.");
                }
                else
                {
                    _overlay.ShowInfoHint("Warming Up", "SpireNet is still loading — try clicking [?] again in a second.");
                }
            }
            return;
        }

        _hintRequestInFlight = true;
        int gen = _evalGeneration;
        int floor = run.TotalFloor;
        var bundlesCopy = CopyBundlesList(bundles);
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";

        _ = Task.Run(() =>
        {
            TcpBrain.ActionEvalResult? res = tcp.EvaluateSeatActionsOffThread(frame, charEntry, localSeat);
            Callable.From(() =>
            {
                _hintRequestInFlight = false;
                if (_evalGeneration != gen || !IsTutorEffectivelyEnabled || _overlay.IsBlockingModalVisible) return;
                if (!GodotObject.IsInstanceValid(screen) || screen._completionSource == null || screen._completionSource.Task.IsCompleted) return;
                if (res.HasValue && res.Value.TopActionRow >= 0 && res.Value.TopActionRow < actions.Count)
                {
                    _cached = new CachedEval
                    {
                        Surface = EvalSurface.Bundle,
                        BoardSig = sig,
                        Seat = localSeat,
                        Floor = floor,
                        Round = 0,
                        Actions = actions,
                        Eval = res.Value,
                        BundleOptions = bundlesCopy,
                        BundleCanSkip = canSkip,
                    };
                    _lastBundlePreviewOpen = IsBundlePreviewOpen(screen, out _lastBundlePreviewIndex);
                    TutorHintSnapshot? snap = EvaluateCurrentScreenForHint();
                    if (snap != null) PresentHintSnapshot(snap);
                }
            }).CallDeferred();
        });
    }

    private void ShowHintWithAsyncUpgrade(
        TutorCritiqueContext ctx,
        Action? onDoGmPick,
        Action onGotIt,
        Func<bool> isValid)
    {
        CancelUpgradeCts();
        string surface = ctx.Kind.ToString();
        BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "hint", action: "hint_shown");

        Action? wrappedGmPick = onDoGmPick == null
            ? null
            : () =>
            {
                BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "hint", action: "switch_gm");
                onDoGmPick();
            };

        TutorExplanation instant = _explainer.ExplainInstant(ctx);
        int token = _overlay.ShowHint(
            ctx,
            instant,
            onDoGmPick: wrappedGmPick,
            onGotIt: onGotIt,
            isContextStillValid: isValid);

        StartAsyncExplanationUpgrade(ctx, token);
#if !WORKSHOP_BUILD
        try
        {
            TutorGradedForDevApi?.Invoke(
                "hint",
                surface,
                "Hint",
                ctx.HumanProb,
                ctx.GmProb,
                ctx.EstimatedPwinDropPct,
                ctx.HumanActionLabel ?? "",
                ctx.GmActionLabel ?? "");
        }
        catch { }
#endif
    }

    /// <summary>
    /// Shared off-thread upgrade for EVERY Tutor explanation card (Golf / Live <c>[H]</c> Active Hint,
    /// Blunder Critique, Map Route Coach). Never starts while <see cref="LocalTacticalExplainer.AreTutorAsyncUpgradesAllowed"/>
    /// is <c>false</c> (local 135M SpireGPT disabled + no Custom LLM URL), so the grounded
    /// <see cref="LocalTacticalExplainer.ExplainDeepParagraph"/> / <see cref="LocalTacticalExplainer.ExplainCritiqueText"/>
    /// text stays exactly as shown. When allowed, the overlay only APPENDS a coach note beneath it.
    /// </summary>
    private void StartAsyncExplanationUpgrade(TutorCritiqueContext ctx, int token)
    {
        if (!LocalTacticalExplainer.AreTutorAsyncUpgradesAllowed()) return;

        CancellationTokenSource cts = new CancellationTokenSource();
        _upgradeCts = cts;
        ITutorExplainer explainerCap = _explainer;

        _ = Task.Run(async () =>
        {
            try
            {
                TutorExplanation? upgraded = await explainerCap.TryUpgradeAsync(ctx, cts.Token).ConfigureAwait(false);
                if (upgraded.HasValue && !cts.IsCancellationRequested)
                {
                    TutorExplanation val = upgraded.Value;
                    Callable.From(() =>
                    {
                        _overlay.UpdateExplanationIfTokenMatches(token, val);
                    }).CallDeferred();
                }
            }
            catch
            {
                // Non-blocking upgrade is strictly optional — keep instant explanation intact!
            }
        });
    }

    private static int FindRunnerUpActionRow(EvalSurface surface, CachedEval ce, int gmRow)
    {
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return -1;
        LegalAction gmAct = ce.Actions[gmRow];
        int bestRow = -1;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (i == gmRow) continue;
            if (AreEquivalentActions(surface, ce.Actions[i], gmAct)) continue;

            float score = float.NegativeInfinity;
            if (ce.Eval.ActionLogits != null && i < ce.Eval.ActionLogits.Length && float.IsFinite(ce.Eval.ActionLogits[i]))
            {
                score = ce.Eval.ActionLogits[i];
            }
            else if (ce.Eval.ActionProbs != null && i < ce.Eval.ActionProbs.Length && float.IsFinite(ce.Eval.ActionProbs[i]))
            {
                score = ce.Eval.ActionProbs[i];
            }
            else
            {
                continue;
            }

            if (bestRow < 0 || score > bestScore)
            {
                bestScore = score;
                bestRow = i;
            }
        }
        return bestRow;
    }

    private static int FindThirdActionRow(EvalSurface surface, CachedEval ce, int gmRow, int secondRow)
    {
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return -1;
        LegalAction gmAct = ce.Actions[gmRow];
        LegalAction? secondAct = (secondRow >= 0 && secondRow < ce.Actions.Count) ? ce.Actions[secondRow] : null;
        int bestRow = -1;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < ce.Actions.Count; i++)
        {
            if (i == gmRow || i == secondRow) continue;
            if (AreEquivalentActions(surface, ce.Actions[i], gmAct)) continue;
            if (secondAct.HasValue && AreEquivalentActions(surface, ce.Actions[i], secondAct.Value)) continue;

            float score = ScoreActionRow(ce, i);
            if (bestRow < 0 || score > bestScore)
            {
                bestScore = score;
                bestRow = i;
            }
        }
        return bestRow;
    }

    private static float SumEquivalentProb(
        EvalSurface surface,
        IReadOnlyList<LegalAction> actions,
        TcpBrain.ActionEvalResult eval,
        int row)
    {
        if (row < 0 || row >= actions.Count) return 0f;
        if (eval.ActionProbs == null || row >= eval.ActionProbs.Length)
        {
            return row == eval.TopActionRow ? eval.TopActionProb : 0f;
        }
        LegalAction target = actions[row];
        if (surface == EvalSurface.RestSite)
        {
            float maxProb = 0f;
            int restLimit = Math.Min(actions.Count, eval.ActionProbs.Length);
            for (int i = 0; i < restLimit; i++)
            {
                bool sameOption = target.Verb == Verb.Proceed
                    ? actions[i].Verb == Verb.Proceed
                    : (actions[i].Verb == target.Verb && actions[i].Source.Index == target.Source.Index);
                if (!sameOption) continue;
                float p = eval.ActionProbs[i];
                if (float.IsFinite(p) && p > maxProb) maxProb = p;
            }
            return Math.Clamp(maxProb, 0f, 1f);
        }
        float sum = 0f;
        int limit = Math.Min(actions.Count, eval.ActionProbs.Length);
        for (int i = 0; i < limit; i++)
        {
            if (i == row || AreEquivalentActions(surface, actions[i], target))
            {
                float p = eval.ActionProbs[i];
                if (float.IsFinite(p) && p > 0f) sum += p;
            }
        }
        return Math.Clamp(sum, 0f, 1f);
    }

    private static bool AreEquivalentActions(EvalSurface surface, LegalAction a, LegalAction b)
    {
        if (surface == EvalSurface.Combat)
        {
            return AreEquivalentCombatActions(a, b);
        }
        if (surface == EvalSurface.CardReward)
        {
            if (a.Verb != b.Verb) return false;
            if (a.Verb == Verb.PickOfferCard && a.Source.Object is CardModel ca && b.Source.Object is CardModel cb)
            {
                return ca.Id.Entry == cb.Id.Entry && ca.CurrentUpgradeLevel == cb.CurrentUpgradeLevel;
            }
            return a.Source.Index == b.Source.Index;
        }
        if (surface == EvalSurface.RestSite || surface == EvalSurface.Event)
        {
            return a.Verb == b.Verb && a.Source.Index == b.Source.Index && a.Aux == b.Aux;
        }
        if (surface == EvalSurface.Map)
        {
            if (a.Source.Object is MapPoint ma && b.Source.Object is MapPoint mb)
            {
                return ma.coord.Equals(mb.coord);
            }
            return false;
        }
        if (surface == EvalSurface.Shop)
        {
            if (a.Verb != b.Verb) return false;
            if (a.Verb == Verb.Proceed) return true;
            if (a.Source.Object is MerchantEntry ea && b.Source.Object is MerchantEntry eb)
            {
                if (ReferenceEquals(ea, eb)) return true;
                if (ea is MerchantCardEntry ca && eb is MerchantCardEntry cb
                    && ca.CreationResult?.Card != null && cb.CreationResult?.Card != null)
                {
                    return ca.CreationResult.Card.Id.Entry == cb.CreationResult.Card.Id.Entry
                        && ca.CreationResult.Card.CurrentUpgradeLevel == cb.CreationResult.Card.CurrentUpgradeLevel
                        && ca.Cost == cb.Cost;
                }
            }
            return false;
        }
        if (surface == EvalSurface.Relic)
        {
            return a.Verb == b.Verb && a.Source.Index == b.Source.Index;
        }
        if (surface == EvalSurface.CardSelect)
        {
            if (a.Verb != b.Verb) return false;
            if (a.Verb == Verb.SelectCard && a.Source.Object is CardModel ca && b.Source.Object is CardModel cb)
            {
                return ca.Id.Entry == cb.Id.Entry
                    && ca.CurrentUpgradeLevel == cb.CurrentUpgradeLevel
                    && ca.Enchantment?.Id.Entry == cb.Enchantment?.Id.Entry;
            }
            return a.Source.Index == b.Source.Index;
        }
        if (surface == EvalSurface.Bundle)
        {
            return a.Verb == b.Verb && a.Source.Index == b.Source.Index;
        }
        return false;
    }

    // =========================================================================
    //  Blunder Threshold Math (Never Nags on 50/50 Choices, Handles Duplicate Cards!)
    // =========================================================================

    private bool IsBlunder(
        CachedEval ce,
        int humanRow,
        int gmRow,
        out float humanProb,
        out float gmProb,
        out float logitGap,
        out bool hasLogitGap,
        out float estDropPct,
        bool isHover = false)
    {
        bool result = IsBlunderCore(ce, humanRow, gmRow, out humanProb, out gmProb, out logitGap, out hasLogitGap, out estDropPct);
        if (!isHover && !result)
        {
            string surface = ce.Surface == EvalSurface.Combat
                ? (humanRow >= 0 && humanRow < ce.Actions.Count && ce.Actions[humanRow].Verb == Verb.EndTurn ? "CombatEndTurn" : "CombatPlayCard")
                : ce.Surface.ToString();
            BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "ok", action: "shown");

            if (!Entry.IsSmokeTest)
            {
                RunState? activeRun = RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null;
                Player? localPlayer = (activeRun != null && ce.Seat >= 0 && ce.Seat < activeRun.Players.Count)
                    ? activeRun.Players[ce.Seat]
                    : null;
                if (activeRun != null && localPlayer != null)
                {
                    float pwinPct = (float.IsFinite(ce.Eval.CalibratedPwin) && ce.Eval.CalibratedPwin >= 0f)
                        ? Math.Clamp(ce.Eval.CalibratedPwin * 100f, 0f, 100f)
                        : FilmRoomTracker.Instance.LastKnownPwinPct;
                    bool closeEnoughToGm = estDropPct < 3.0f;
                    // Avoid double-counting Co-op combat WPA (AiSeatCoordinator tracks live combat delta)
                    float recordedDelta = (AiPartyRun.Current != null && ce.Surface == EvalSurface.Combat) ? 0f : -MathF.Max(0f, estDropPct);
                    FilmRoomTracker.Instance.RecordHumanTutorDecision(
                        run: activeRun,
                        localPlayer: localPlayer,
                        seatIndex: ce.Seat,
                        agreedWithGm: closeEnoughToGm,
                        pwinBeforePct: pwinPct,
                        pwinAfterPct: Math.Clamp(pwinPct + recordedDelta, 0f, 100f),
                        deltaPp: recordedDelta,
                        playedLabel: "",
                        gmPickLabel: "",
                        gmProbPct: gmProb * 100f);
                }
            }
        }
        return result;
    }

    private bool IsBlunderCore(
        CachedEval ce,
        int humanRow,
        int gmRow,
        out float humanProb,
        out float gmProb,
        out float logitGap,
        out bool hasLogitGap,
        out float estDropPct)
    {
        TcpBrain.ActionEvalResult eval = ce.Eval;
        float threshPct = Config.NormalizeTutorThresholdPct(_cfg.TutorBlunderThresholdPct);

        if (eval.ActionLogits != null
            && eval.ActionProbs != null
            && humanRow >= 0 && humanRow < eval.ActionLogits.Length
            && gmRow >= 0 && gmRow < eval.ActionLogits.Length
            && float.IsFinite(eval.ActionLogits[humanRow])
            && float.IsFinite(eval.ActionLogits[gmRow]))
        {
            logitGap = eval.ActionLogits[gmRow] - eval.ActionLogits[humanRow];
            // Aggregate softmax probability across identical card copies (e.g. 2 Defends / 3 Strikes in hand!)
            gmProb = SumEquivalentProb(ce.Surface, ce.Actions, eval, gmRow);
            humanProb = SumEquivalentProb(ce.Surface, ce.Actions, eval, humanRow);
            hasLogitGap = true;

            if (logitGap <= 0f)
            {
                estDropPct = 0f;
                return false;
            }

            // Smooth conservative proxy for Δpwin % from policy advantage gap + probability mass gap.
            // Map forks only expose policy logits (no calibrated V(s) delta) — avoid multiplying
            // logitGap * 2.8 to fabricate -30.5pp crashes on Act 1 forks (#111 / BTS-4UHPE5).
            float probGap = MathF.Max(0f, gmProb - humanProb);
            estDropPct = ce.Surface == EvalSurface.Map
                ? TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(humanProb, gmProb)
                : Math.Clamp(logitGap * 2.8f + MathF.Max(0f, probGap - 0.35f) * 8.0f, 1.0f, 35.0f);

            // Threshold mapping (3% Strict / 5% Balanced / 8% Relaxed, interpolated smoothly)
            float t = Math.Clamp((threshPct - 3.0f) / 5.0f, 0.0f, 1.5f);
            float reqLogitGap = 1.25f + t * 1.05f;         // 3% -> 1.25, 5% -> 1.67, 8% -> 2.30
            float reqGmProb = Math.Clamp(0.58f + t * 0.20f, 0.52f, 0.88f);   // 3% -> 0.58, 5% -> 0.66, 8% -> 0.78
            float maxHumanProb = Math.Clamp(0.22f - t * 0.12f, 0.05f, 0.28f); // 3% -> 0.22, 5% -> 0.17, 8% -> 0.10

            // Also catch unambiguous blunders when policy mass is split across 2+ strong alternatives
            // (e.g. clicking End Turn with 3E unspent when Falling Star=47% + Strike=35% + Defend=18%, humanProb<=5%).
            bool singleBestClear = gmProb >= reqGmProb;
            bool splitMassClear = humanProb <= 0.05f
                && logitGap >= reqLogitGap + 0.5f
                && (1f - humanProb) >= MathF.Max(reqGmProb, 0.85f);

            return logitGap >= reqLogitGap
                && (singleBestClear || splitMassClear)
                && humanProb <= maxHumanProb
                && estDropPct >= threshPct;
        }

        // Legacy TCP server fallback (without full per-action logits)
        hasLogitGap = false;
        logitGap = 0f;
        gmProb = eval.TopActionProb;
        humanProb = MathF.Max(0f, 1f - gmProb);
        estDropPct = ce.Surface == EvalSurface.Map
            ? TutorSemanticsPolicy.EstimatePolicyOnlyMapDropPct(humanProb, gmProb)
            : Math.Clamp((gmProb - 0.55f) * 28f, 0f, 25f);
        float reqProbFallback = Math.Clamp(0.66f + (threshPct - 3.0f) * 0.03f, 0.66f, 0.90f);
        return gmProb >= reqProbFallback && estDropPct >= threshPct;
    }

    // =========================================================================
    //  Overlay Presentation & Optional Async War Room / SpireGPT Upgrade
    // =========================================================================

    private void ShowCritiqueWithAsyncUpgrade(
        TutorCritiqueContext ctx,
        Action onSwitchGm,
        Action onPlayAnyway,
        Action onCancel,
        Action onSkipTurn,
        Func<bool> isValid)
    {
        CancelUpgradeCts();
        string surface = ctx.Kind.ToString();
        BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "blunder", action: "shown");

        TutorExplanation instant = _explainer.ExplainInstant(ctx);
        string instantWhy = instant.Text ?? "";
        float pwinBefore = (float.IsFinite(ctx.CalibratedPwin) && ctx.CalibratedPwin >= 0f)
            ? Math.Clamp(ctx.CalibratedPwin * 100f, 0f, 100f)
            : FilmRoomTracker.Instance.LastKnownPwinPct;

        void RecordTutorOutcomeForFilmRoom(bool switchedToGm)
        {
            if (Entry.IsSmokeTest) return;
            RunState? activeRun = RunManager.Instance != null && RunManager.Instance.IsInProgress ? RunManager.Instance.State : null;
            Player? localPlayer = (activeRun != null && ctx.Seat >= 0 && ctx.Seat < activeRun.Players.Count)
                ? activeRun.Players[ctx.Seat]
                : null;
            if (activeRun == null || localPlayer == null) return;

            float deltaPp = switchedToGm ? 0f : -MathF.Max(0f, ctx.EstimatedPwinDropPct);
            FilmRoomTracker.Instance.RecordHumanTutorDecision(
                run: activeRun,
                localPlayer: localPlayer,
                seatIndex: ctx.Seat,
                agreedWithGm: switchedToGm,
                pwinBeforePct: pwinBefore,
                pwinAfterPct: Math.Clamp(pwinBefore + deltaPp, 0f, 100f),
                deltaPp: deltaPp,
                playedLabel: ctx.HumanActionLabel,
                gmPickLabel: ctx.GmActionLabel,
                gmProbPct: ctx.GmProb * 100f,
                whyText: instantWhy);
        }

        Action wrappedSwitch = () =>
        {
            BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "blunder", action: "switch_gm");
            RecordTutorOutcomeForFilmRoom(switchedToGm: true);
            onSwitchGm();
        };
        Action wrappedPlayAnyway = () =>
        {
            BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "blunder", action: "play_anyway");
            RecordTutorOutcomeForFilmRoom(switchedToGm: false);
            onPlayAnyway();
        };
        Action wrappedMute = () =>
        {
            BotSreTelemetry.RecordTutorEval(surface, cacheHit: true, evalMs: 0.0, verdict: "blunder", action: "mute");
            RecordTutorOutcomeForFilmRoom(switchedToGm: false);
            onSkipTurn();
        };

        int token = _overlay.ShowCritique(
            ctx,
            instant,
            onSwitchGm: wrappedSwitch,
            onPlayAnyway: wrappedPlayAnyway,
            onCancel: onCancel,
            onSkipTurn: wrappedMute,
            isContextStillValid: isValid);

        StartAsyncExplanationUpgrade(ctx, token);
#if !WORKSHOP_BUILD
        try
        {
            TutorGradedForDevApi?.Invoke(
                "critique",
                surface,
                "Blunder",
                ctx.HumanProb,
                ctx.GmProb,
                ctx.EstimatedPwinDropPct,
                ctx.HumanActionLabel ?? "",
                ctx.GmActionLabel ?? "");
        }
        catch { }
#endif
    }

    // =========================================================================
    //  Safe Bypassed Action Execution Helpers
    // =========================================================================

    private void InvalidateCacheForPostAction()
    {
        InvalidateCache();
        _lastPollMs = 0UL;
    }

    private static void ExecuteCombatGmAction(RunManager rm, CombatState combat, Player localPlayer, LegalAction gmAct)
    {
        try
        {
            if (gmAct.Verb == Verb.PlayCard && gmAct.Source.Object is CardModel gmCard)
            {
                Creature? gmTarget = gmAct.Target.Object as Creature;
                bool stillInHand = localPlayer.PlayerCombatState?.Hand.Cards.Contains(gmCard) == true;
                if (stillInHand && gmCard.CanPlayTargeting(gmTarget))
                {
                    Instance?.InvalidateCacheForPostAction();
                    ExecuteBypassed(() => gmCard.TryManualPlay(gmTarget));
                    return;
                }
                // Fallback if card state shifted: return cleanly to hand and highlight playable cards
                try
                {
                    NPlayerHand.Instance?.CancelAllCardPlay();
                    NPlayerHand.Instance?.FlashPlayableHolders();
                }
                catch { }
                return;
            }

            if (gmAct.Verb == Verb.UsePotion)
            {
                PotionModel? pot = gmAct.Source.Object as PotionModel
                    ?? (gmAct.Source.Index >= 0 && gmAct.Source.Index < localPlayer.PotionSlots.Count
                        ? localPlayer.PotionSlots[gmAct.Source.Index]
                        : null);
                if (pot != null && !pot.IsQueued)
                {
                    Creature? target = gmAct.Target.Object as Creature;
                    if (target == null && pot.IsValidTarget(localPlayer.Creature))
                    {
                        target = localPlayer.Creature;
                    }
                    Instance?.InvalidateCacheForPostAction();
                    ExecuteBypassed(() =>
                        rm.ActionQueueSynchronizer.RequestEnqueue(new UsePotionAction(pot, target, isCombatInProgress: true)));
                }
                return;
            }

            if (gmAct.Verb == Verb.EndTurn)
            {
                Instance?.InvalidateCacheForPostAction();
                NEndTurnButton? btn = NCombatRoom.Instance?.Ui?.EndTurnButton;
                ExecuteEndTurnBypassed(rm, combat, localPlayer, btn);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] ExecuteCombatGmAction error: {e.Message}");
        }
    }

    private static void ExecuteEndTurnBypassed(RunManager rm, CombatState combat, Player localPlayer, NEndTurnButton? endTurnBtn)
    {
        ExecuteBypassed(() =>
        {
            if (endTurnBtn != null && GodotObject.IsInstanceValid(endTurnBtn))
            {
                endTurnBtn.CallReleaseLogic();
            }
            else
            {
                rm.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(localPlayer, combat.RoundNumber));
            }
        });
    }

    private static void InvokeRestOptionBypassed(RestSiteSynchronizer sync, IReadOnlyList<RestSiteOption> opts, int optIdx)
    {
        if (optIdx < 0 || optIdx >= opts.Count) return;
        RestSiteOption opt = opts[optIdx];
        _bypassRestOptionIndex = optIdx;
        ExecuteBypassed(() =>
        {
            try
            {
                NRestSiteRoom? room = NRestSiteRoom.Instance;
                if (room != null && GodotObject.IsInstanceValid(room))
                {
                    NRestSiteButton? btn = room.GetButtonForOption(opt);
                    if (btn != null && GodotObject.IsInstanceValid(btn))
                    {
                        _ = ObserveRestSelectAsync(btn, opt, optIdx);
                        return;
                    }
                }
            }
            catch { }
            try
            {
                _ = sync.ChooseLocalOption(optIdx);
            }
            finally
            {
                if (GolfMulliganFlowHelper.ShouldClearRestBypassAfterDispatch(dispatchedViaAsyncButton: false)
                    && _bypassRestOptionIndex == optIdx)
                {
                    _bypassRestOptionIndex = -1;
                }
            }
        });
    }

    private static async Task ObserveRestSelectAsync(NRestSiteButton btn, RestSiteOption opt, int optIdx)
    {
        try
        {
            await btn.SelectOption(opt);
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] RestSite button replay error: {e.Message}");
        }
        finally
        {
            if (_bypassRestOptionIndex == optIdx) _bypassRestOptionIndex = -1;
        }
    }

    private static void InvokeEventOptionBypassed(EventSynchronizer esync, EventModel ev, int optIdx)
    {
        if (esync == null || ev == null || ev.IsFinished) return;
        IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
        if (optIdx < 0 || optIdx >= opts.Count) return;

        _bypassEventOptionIndex = optIdx;
        ExecuteBypassed(() =>
        {
            try
            {
                NEventRoom? room = NEventRoom.Instance;
                if (room != null && GodotObject.IsInstanceValid(room))
                {
                    room.OptionButtonClicked(opts[optIdx], optIdx);
                    return;
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[Tutor] Event UI replay fallback to synchronizer: {e.Message}");
            }
            esync.ChooseLocalOption(optIdx);
        });
        if (_bypassEventOptionIndex == optIdx) _bypassEventOptionIndex = -1;
    }

    private static void CastLocalMapVoteBypassed(RunManager rm, RunState run, Player localPlayer, MapCoord targetCoord)
    {
        ExecuteBypassed(() =>
        {
            try
            {
#if STS2_V0111
                NMapScreen? ms = NMapScreen.Instance;
                if (ms != null && GodotObject.IsInstanceValid(ms))
                {
                    MapLocation source = new MapLocation(run.CurrentMapCoord, run.CurrentActIndex);
                    MapVote vote = new MapVote
                    {
                        coord = targetCoord,
                        mapGenerationCount = rm.MapSelectionSynchronizer.MapGenerationCount,
                    };
                    rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(localPlayer, source, vote));
                    return;
                }
                MapLocation fallbackSource = new MapLocation(run.CurrentMapCoord, run.CurrentActIndex);
                MapVote fallbackVote = new MapVote
                {
                    coord = targetCoord,
                    mapGenerationCount = rm.MapSelectionSynchronizer.MapGenerationCount,
                };
                rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(localPlayer, fallbackSource, fallbackVote));
#else
                rm.MapSelectionSynchronizer.OnLocalPlayerVotedFor(targetCoord);
#endif
            }
            catch (Exception e)
            {
                Log.Warn($"[Tutor] CastLocalMapVoteBypassed error: {e.Message}");
            }
        });
    }

    private static void InvokeShopPurchaseBypassed(RunManager rm, MerchantInventory inv, MerchantEntry entry)
    {
        if (entry == null || !entry.IsStocked || !entry.EnoughGold) return;
        _bypassShopEntry = entry;
        ExecuteBypassed(() =>
        {
            try
            {
#if STS2_V0111
                Task<bool> t = entry.OnTryPurchaseWrapper(inv, ignoreCost: false);
                _ = ObserveShopPurchaseAsync(t, entry);
#else
                MerchantSynchronizer? msync = rm.MerchantSynchronizer;
                if (msync != null)
                {
                    Task<bool> t = msync.PurchaseLocalEntry(entry);
                    _ = ObserveShopPurchaseAsync(t, entry);
                }
                else if (GolfMulliganFlowHelper.ShouldClearShopBypassAfterDispatch(hasActiveSynchronizerTask: false)
                    && ReferenceEquals(_bypassShopEntry, entry))
                {
                    _bypassShopEntry = null;
                }
#endif
            }
            catch (Exception e)
            {
                if (ReferenceEquals(_bypassShopEntry, entry)) _bypassShopEntry = null;
                Log.Warn($"[Tutor] InvokeShopPurchaseBypassed error: {e.Message}");
            }
        });
    }

    private static async Task ObserveShopPurchaseAsync(Task<bool> task, MerchantEntry entry)
    {
        try
        {
            await task;
        }
        catch (Exception e)
        {
            Log.Warn($"[Tutor] Shop purchase replay error: {e.Message}");
        }
        finally
        {
            if (ReferenceEquals(_bypassShopEntry, entry)) _bypassShopEntry = null;
        }
    }

    // =========================================================================
    //  Grounded Context Extraction & Action Matching Helpers
    // =========================================================================

    private static TutorCritiqueContext BuildCombatContext(
        TutorDecisionKind kind,
        RunState run,
        CombatState combat,
        Player localPlayer,
        int localSeat,
        CardModel? humanCard,
        Creature? humanTarget,
        LegalAction gmAct,
        int humanRow,
        int gmRow,
        float humanProb,
        float gmProb,
        float logitGap,
        bool hasLogitGap,
        float estDropPct,
        float calibratedPwin)
    {
        int incoming = ComputeIncomingDamageToLocal(combat, localPlayer);
        int block = localPlayer.Creature.Block;
        int unblocked = Math.Max(0, incoming - block);
        int aliveEnemies = 0;
        for (int i = 0; i < combat.Enemies.Count; i++)
        {
            if (combat.Enemies[i].IsAlive) aliveEnemies++;
        }

        CardModel? gmCard = gmAct.Verb == Verb.PlayCard ? gmAct.Source.Object as CardModel : null;
        Creature? gmTarget = gmAct.Target.Object as Creature;
        string gmCardId = gmCard?.Id.Entry ?? "";

        string humanLabel = kind == TutorDecisionKind.CombatEndTurn
            ? "End Turn"
            : FormatCardPlayLabel(humanCard, humanTarget);
        string gmLabel = FormatCombatLegalAction(gmAct, localPlayer);
        ComputeCoopCombatSynergy(run, localSeat, out int coopAllies, out int coopAlliesWithAttacks, out bool coopAlliesHaveDebuffs);

        return new TutorCritiqueContext
        {
            Kind = kind,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            RoundNumber = combat.RoundNumber,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = calibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerBlock = block,
            PlayerEnergy = localPlayer.PlayerCombatState?.Energy ?? 0,
            IncomingDamage = incoming,
            UnblockedIncomingDamage = unblocked,
            AliveEnemies = aliveEnemies,
            HumanCardId = humanCard?.Id.Entry ?? "",
            HumanCardTitle = humanCard?.Title ?? "",
            HumanCardIsAttack = humanCard?.Type == CardType.Attack,
            HumanCardGainsBlock = humanCard?.GainsBlock ?? false,
            HumanCardCost = humanCard != null ? SafeEnergyCost(humanCard) : 0,
            HumanTargetName = humanTarget?.Name ?? "",
            HumanTargetHp = humanTarget?.CurrentHp ?? 0,
            GmCardId = gmCardId,
            GmCardTitle = gmCard?.Title ?? "",
            GmCardIsAttack = gmCard?.Type == CardType.Attack,
            GmCardIsSkill = gmCard?.Type == CardType.Skill,
            GmCardIsPower = gmCard?.Type == CardType.Power,
            GmCardGainsBlock = gmCard?.GainsBlock ?? false,
            GmCardAppliesVulnerable = IsVulnerableApplier(gmCardId),
            GmCardAppliesWeak = IsWeakApplier(gmCardId),
            GmCardCost = gmCard != null ? SafeEnergyCost(gmCard) : 0,
            GmIsEndTurn = gmAct.Verb == Verb.EndTurn,
            GmIsPotion = gmAct.Verb == Verb.UsePotion,
            GmTargetName = gmTarget?.Name ?? "",
            GmTargetHp = gmTarget?.CurrentHp ?? 0,
            GmTargetHasVulnerable = gmTarget != null && HasPowerNamed(gmTarget, "VULNERABLE"),
            CoopAllyCount = coopAllies,
            CoopAlliesWithAttacks = coopAlliesWithAttacks,
            CoopAlliesHaveDebuffs = coopAlliesHaveDebuffs,
        };
    }

    private static void ComputeCoopCombatSynergy(RunState run, int localSeat, out int aliveAllies, out int alliesWithAttacks, out bool alliesHaveDebuffs)
    {
        aliveAllies = 0;
        alliesWithAttacks = 0;
        alliesHaveDebuffs = false;
        if (run?.Players == null || run.Players.Count <= 1) return;
        CombatManager? cm = CombatManager.Instance;
        for (int s = 0; s < run.Players.Count; s++)
        {
            if (s == localSeat) continue;
            Player ally = run.Players[s];
            if (ally?.Creature == null || !ally.Creature.IsAlive) continue;
            aliveAllies++;
            if (cm != null && cm.IsPlayerReadyToEndTurn(ally)) continue;
            PlayerCombatState? pcs = ally.PlayerCombatState;
            if (pcs == null || pcs.Energy <= 0) continue;
            bool hasAtk = false;
            IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
            for (int i = 0; i < hand.Count; i++)
            {
                CardModel c = hand[i];
                if (!c.CanPlay()) continue;
                if (c.Type == CardType.Attack) hasAtk = true;
                string cid = c.Id.Entry ?? "";
                if (IsVulnerableApplier(cid) || IsWeakApplier(cid)) alliesHaveDebuffs = true;
            }
            if (hasAtk) alliesWithAttacks++;
        }
    }

    private static int ComputeIncomingDamageToLocal(CombatState combat, Player localPlayer)
    {
        int total = 0;
        Creature[] singleTarget = new[] { localPlayer.Creature };
        for (int i = 0; i < combat.Enemies.Count; i++)
        {
            Creature e = combat.Enemies[i];
            if (!e.IsAlive || e.Monster?.NextMove?.Intents == null) continue;
            IReadOnlyList<AbstractIntent> intents = e.Monster.NextMove.Intents;
            for (int k = 0; k < intents.Count; k++)
            {
                if (intents[k] is AttackIntent atk)
                {
                    try
                    {
                        int dmg = atk.GetTotalDamage(singleTarget, e);
                        if (dmg > 0) total += dmg;
                    }
                    catch { }
                }
            }
        }
        return total;
    }

    private static bool HasPowerNamed(Creature c, string token)
    {
        try
        {
            foreach (PowerModel p in c.Powers)
            {
                if (p.Id.Entry.Contains(token, StringComparison.OrdinalIgnoreCase) && p.Amount > 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool IsVulnerableApplier(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        return id.Contains("BASH", StringComparison.OrdinalIgnoreCase)
            || id.Contains("SHOCKWAVE", StringComparison.OrdinalIgnoreCase)
            || id.Contains("UPPERCUT", StringComparison.OrdinalIgnoreCase)
            || id.Contains("TERROR", StringComparison.OrdinalIgnoreCase)
            || id.Contains("THUNDERCLAP", StringComparison.OrdinalIgnoreCase)
            || id.Contains("TRIP", StringComparison.OrdinalIgnoreCase)
            || id.Contains("BEAM_CELL", StringComparison.OrdinalIgnoreCase)
            || id.Contains("CRUSH_JOINTS", StringComparison.OrdinalIgnoreCase)
            || id.Contains("MOLTEN_FIST", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWeakApplier(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        return id.Contains("NEUTRALIZE", StringComparison.OrdinalIgnoreCase)
            || id.Contains("CLOTHESLINE", StringComparison.OrdinalIgnoreCase)
            || id.Contains("UPPERCUT", StringComparison.OrdinalIgnoreCase)
            || id.Contains("SHOCKWAVE", StringComparison.OrdinalIgnoreCase)
            || id.Contains("SUCKER_PUNCH", StringComparison.OrdinalIgnoreCase)
            || id.Contains("LEG_SWEEP", StringComparison.OrdinalIgnoreCase)
            || id.Contains("CRIPPLING", StringComparison.OrdinalIgnoreCase)
            || id.Contains("GO_FOR_THE_EYES", StringComparison.OrdinalIgnoreCase)
            || id.Contains("BLIND", StringComparison.OrdinalIgnoreCase)
            || id.Contains("INTIMIDATE", StringComparison.OrdinalIgnoreCase);
    }

    private static int SafeEnergyCost(CardModel card)
    {
        try { return card.EnergyCost.GetResolved(); }
        catch { return 0; }
    }

    private static string FormatCardPlayLabel(CardModel? card, Creature? target)
    {
        if (card == null) return "Play Card";
        return target != null ? $"{card.Title} → {target.Name}" : card.Title;
    }

    private static string FormatCombatLegalAction(LegalAction a, Player player)
    {
        if (a.Verb == Verb.PlayCard && a.Source.Object is CardModel card)
        {
            return FormatCardPlayLabel(card, a.Target.Object as Creature);
        }
        if (a.Verb == Verb.UsePotion)
        {
            PotionModel? pot = a.Source.Object as PotionModel
                ?? (a.Source.Index >= 0 && a.Source.Index < player.PotionSlots.Count ? player.PotionSlots[a.Source.Index] : null);
            string pName = pot != null ? pot.Title.GetFormattedText() : "Potion";
            Creature? tgt = a.Target.Object as Creature;
            return tgt != null ? $"Use {pName} → {tgt.Name}" : $"Use {pName}";
        }
        if (a.Verb == Verb.EndTurn) return "End Turn";
        return a.Verb.ToString();
    }

    private static string FormatCardAltLabel(CardRewardAlternative alt)
    {
        try
        {
            string title = alt.Title?.GetFormattedText() ?? "";
            if (!string.IsNullOrWhiteSpace(title)) return title;
        }
        catch { }
        return string.IsNullOrWhiteSpace(alt.OptionId) ? "Skip Cards" : alt.OptionId;
    }

    private static string FormatRestOptionLabel(RestSiteOption opt, RunState run, int auxSeat)
    {
        string baseTitle = "";
        try { baseTitle = opt.Title?.GetFormattedText() ?? ""; } catch { }
        if (string.IsNullOrWhiteSpace(baseTitle))
        {
            baseTitle = opt.OptionId ?? "Campfire Option";
        }
        if (opt is MendRestSiteOption && auxSeat >= 0 && auxSeat < run.Players.Count)
        {
            string allyName = Config.FormatCharTitle(run.Players[auxSeat].Character?.Id.Entry);
            return $"{baseTitle} → {allyName}";
        }
        return baseTitle;
    }

    private static string FormatCardRewardActionLabel(
        LegalAction act,
        IReadOnlyList<CardCreationResult> options,
        IReadOnlyList<CardRewardAlternative> alts)
    {
        if (act.Verb == Verb.PickOfferCard)
        {
            CardModel? card = (act.Source.Index >= 0 && act.Source.Index < options.Count)
                ? options[act.Source.Index].Card
                : (act.Source.Object as CardModel);
            return card != null ? $"Draft {card.Title}" : "Draft Card";
        }
        if (act.Verb == Verb.ChooseOption && act.Source.Index >= 0 && act.Source.Index < alts.Count)
        {
            return FormatCardAltLabel(alts[act.Source.Index]);
        }
        return "Skip Cards";
    }

    private static string FormatEventTitle(EventModel ev, bool isNeow)
    {
        if (isNeow) return "Neow";
        try
        {
            string raw = ev.Title?.GetFormattedText() ?? "";
            string clean = StripBbCode(raw);
            if (!string.IsNullOrWhiteSpace(clean)) return clean;
        }
        catch { }
        string id = ev.Id.Entry ?? "Event";
        return id.Replace('_', ' ');
    }

    private static string FormatEventOptionLabel(EventOption opt, int index)
    {
        try
        {
            string raw = opt.Title?.GetFormattedText() ?? "";
            string clean = StripBbCode(raw);
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return clean.Length > 52 ? clean.Substring(0, 49).TrimEnd() + "…" : clean;
            }
        }
        catch { }
        try
        {
            string rel = opt.Relic?.Title?.GetFormattedText() ?? "";
            string cleanRel = StripBbCode(rel);
            if (!string.IsNullOrWhiteSpace(cleanRel)) return cleanRel;
        }
        catch { }
        return string.IsNullOrWhiteSpace(opt.TextKey) ? $"Option #{index + 1}" : opt.TextKey;
    }

    private static string FormatEventOptionDesc(EventOption opt)
    {
        try
        {
            string raw = opt.Description?.GetFormattedText() ?? "";
            string clean = StripBbCode(raw);
            if (string.IsNullOrWhiteSpace(clean)) return "";
            return clean.Length > 140 ? clean.Substring(0, 137).TrimEnd() + "…" : clean;
        }
        catch
        {
            return "";
        }
    }

    private static string StripBbCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string stripped = BbCodeRegex.Replace(raw, "");
        return stripped.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string FormatMapRoomType(MapPoint pt)
    {
        if (pt == null) return "Room";
        if (pt.PointType == MapPointType.Elite && MapRoutePlanner.IsBurningOrQuestElite(pt))
            return "Burning Elite";
        return pt.PointType switch
        {
            MapPointType.Elite => "Elite",
            MapPointType.Shop => "Shop",
            MapPointType.RestSite => "Campfire",
            MapPointType.Unknown => "Event",
            MapPointType.Monster => "Monster",
            MapPointType.Treasure => "Treasure",
            MapPointType.Boss => "Boss",
            MapPointType.Ancient => "Ancient",
            _ => pt.PointType.ToString(),
        };
    }

    private static string FormatMapPointLabel(MapPoint pt)
    {
        if (pt == null) return "Map Node";
        return $"Row {pt.coord.row + 1} {FormatMapRoomType(pt)} (col {pt.coord.col + 1})";
    }

    private static string FormatRoutePreview(IReadOnlyList<MapPoint> nodes, int maxNodes)
    {
        if (nodes == null || nodes.Count == 0) return "";
        int take = Math.Min(nodes.Count, Math.Max(1, maxNodes));
        string[] parts = new string[take];
        for (int i = 0; i < take; i++)
        {
            parts[i] = FormatMapRoomType(nodes[i]);
        }
        return string.Join(" → ", parts);
    }

    private static string FormatShopEntryCategory(MerchantEntry entry) => entry switch
    {
        MerchantCardEntry => "Card",
        MerchantRelicEntry => "Relic",
        MerchantPotionEntry => "Potion",
        MerchantCardRemovalEntry => "Card Removal",
        _ => "Item",
    };

    private static float ComputeSquadAvgHpPct(RunState run, Player fallbackPlayer)
    {
        float sum = 0f;
        int alive = 0;
        if (run?.Players != null)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player p = run.Players[i];
                if (p?.Creature != null && p.Creature.IsAlive && p.Creature.MaxHp > 0)
                {
                    sum += 100f * p.Creature.CurrentHp / p.Creature.MaxHp;
                    alive++;
                }
            }
        }
        if (alive > 0) return sum / alive;
        return fallbackPlayer.Creature.MaxHp > 0
            ? 100f * fallbackPlayer.Creature.CurrentHp / fallbackPlayer.Creature.MaxHp
            : 100f;
    }

    private static int FindCombatCardActionRow(IReadOnlyList<LegalAction> actions, CardModel card, Creature? target)
    {
        // Pass 1: exact CardModel reference + target match
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != Verb.PlayCard) continue;
            if (!ReferenceEquals(a.Source.Object, card)) continue;
            if (TargetsMatch(a.Target.Object as Creature, target)) return i;
        }
        // Pass 2: identical card ID + upgrade + target match
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != Verb.PlayCard || a.Source.Object is not CardModel c) continue;
            if (c.Id.Entry == card.Id.Entry && c.CurrentUpgradeLevel == card.CurrentUpgradeLevel
                && TargetsMatch(a.Target.Object as Creature, target))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool AreEquivalentCombatActions(LegalAction a, LegalAction b)
    {
        if (a.Verb != b.Verb) return false;
        if (a.Verb == Verb.EndTurn) return true;
        if (a.Verb == Verb.PlayCard && a.Source.Object is CardModel ca && b.Source.Object is CardModel cb)
        {
            return ca.Id.Entry == cb.Id.Entry
                && ca.CurrentUpgradeLevel == cb.CurrentUpgradeLevel
                && SafeEnergyCost(ca) == SafeEnergyCost(cb)
                && TargetsMatch(a.Target.Object as Creature, b.Target.Object as Creature);
        }
        return false;
    }

    private static bool TargetsMatch(Creature? a, Creature? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return ReferenceEquals(a, b);
    }

    // =========================================================================
    //  State Guards & Fast Lightweight Board Signatures
    // =========================================================================

    private bool CanInterceptBase(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat)
    {
        rm = null!;
        run = null!;
        localPlayer = null!;
        localSeat = -1;

        if (!IsTutorEffectivelyEnabled || Entry.IsSmokeTest) return false;
        if (_overlay.IsBlockingModalVisible) return false;
        return TryGetLocalHumanContext(out rm, out run, out localPlayer, out localSeat);
    }

    private static bool TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat)
    {
        rm = null!;
        run = null!;
        localPlayer = null!;
        localSeat = -1;

        RunManager? rmi = RunManager.Instance;
        if (rmi == null || !rmi.IsInProgress) return false;
        RunState? rs = rmi.State;
        if (rs == null || rs.IsGameOver) return false;

        // Never intercept while local Seat 0 is under AFK Autopilot!
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && party.IsLocalSeatAfkAutopilot) return false;

        Player? me = null;
        try { me = LocalContext.GetMe(rs); } catch { }
        if (me == null)
        {
            ulong myNetId = rmi.NetService?.NetId ?? 0UL;
            if (myNetId != 0UL)
            {
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    if (rs.Players[i].NetId == myNetId)
                    {
                        me = rs.Players[i];
                        break;
                    }
                }
            }
        }
        // Pure 1P Solo fallback: always resolves Seat 0 even when LocalContext.NetId is unset
        if (me == null && rs.Players.Count == 1)
        {
            me = rs.Players[0];
        }
        else if (me == null && party == null && rs.Players.Count > 0)
        {
            me = rs.Players[0];
        }
        if (me == null) return false;

        int seat = -1;
        for (int i = 0; i < rs.Players.Count; i++)
        {
            if (ReferenceEquals(rs.Players[i], me))
            {
                seat = i;
                break;
            }
        }
        if (seat < 0) return false;
        if (party != null && party.IsAiSeat(seat)) return false;

        rm = rmi;
        run = rs;
        localPlayer = me;
        localSeat = seat;
        return true;
    }

    private bool IsCombatTurnMuted(int floor, int round) =>
        _mutedCombatFloor == floor && _mutedCombatRound == round;

    private static bool IsCombatStillOnSameTurn(int floor, int round, Player localPlayer)
    {
        RunManager? rm = RunManager.Instance;
        CombatManager? cm = CombatManager.Instance;
        if (rm == null || !rm.IsInProgress || rm.State == null || rm.State.TotalFloor != floor) return false;
        if (cm == null || !cm.IsInProgress) return false;
        CombatState? cs = cm.DebugOnlyGetState();
        return cs != null
            && cs.RoundNumber == round
            && cs.CurrentSide == CombatSide.Player
            && !cm.IsPlayerReadyToEndTurn(localPlayer);
    }

    private static bool HasBlockingOverlay()
    {
        NOverlayStack? stack = NOverlayStack.Instance;
        return stack != null && GodotObject.IsInstanceValid(stack) && stack.Peek() != null;
    }

    private static bool TryGetActiveCardRewardScreen(out NCardRewardSelectionScreen? screen)
    {
        screen = null;
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack == null || !GodotObject.IsInstanceValid(stack)) return false;
        if (stack.Peek() is NCardRewardSelectionScreen cr
            && GodotObject.IsInstanceValid(cr)
            && cr._completionSource != null
            && !cr._completionSource.Task.IsCompleted)
        {
            screen = cr;
            return true;
        }
        return false;
    }

    private static List<MapPoint> GetTravelablePoints(RunState run)
    {
        List<MapPoint> pts = new List<MapPoint>(6);
        if (run?.Map == null) return pts;
        MapPoint? cur = run.CurrentMapPoint;
        if (cur == null)
        {
            foreach (MapPoint p in run.Map.GetAllMapPoints())
            {
                if (p.coord.row == 0) pts.Add(p);
            }
        }
        else if (cur.Children != null)
        {
            foreach (MapPoint c in cur.Children) pts.Add(c);
        }
        return pts;
    }

    private static bool TryGetActiveMapScreen(RunState run, out NMapScreen? screen, out List<MapPoint> candidates)
    {
        return TryGetActiveMapScreen(run, AutopilotProbOverlay.CaptureOcclusionSnapshot(), out screen, out candidates);
    }

    private static bool TryGetActiveMapScreen(RunState run, in TutorOverlayOcclusionSnapshot occ, out NMapScreen? screen, out List<MapPoint> candidates)
    {
        screen = null;
        candidates = new List<MapPoint>(0);
        if (!TutorOverlayOcclusionHelper.IsMapActiveForNavigation(occ))
            return false;
        NMapScreen? ms = NMapScreen.Instance;
        if (ms == null || !GodotObject.IsInstanceValid(ms))
            return false;
        candidates = GetTravelablePoints(run);
        if (candidates.Count < 2) return false;
        screen = ms;
        return true;
    }

    private static MerchantInventory? GetLocalShopInventory(RunManager rm, Player localPlayer)
    {
        MerchantInventory? inv = null;
#if !STS2_V0111
        try { inv = rm.MerchantSynchronizer?.GetLocalInventory(); } catch { }
#endif
        if (inv == null)
        {
            try
            {
                NMerchantRoom? nRoom = NMerchantRoom.Instance;
                if (nRoom != null && GodotObject.IsInstanceValid(nRoom)
                    && nRoom.Inventory != null && GodotObject.IsInstanceValid(nRoom.Inventory))
                {
                    inv = nRoom.Inventory.Inventory;
                }
            }
            catch { }
        }
        if (inv == null) return null;
        if (!ReferenceEquals(inv.Player, localPlayer)) return null;
#if !STS2_V0111
        if (inv._purchaseInFlight) return null;
#endif
        return inv;
    }

    private static CardReward? FindBackingCardReward(RunManager rm, int localSeat, NCardRewardSelectionScreen screen)
    {
        AiPartyRun? party = AiPartyRun.Current;
        if (party != null && party.ActiveCardReward.TryGetValue(localSeat, out CardReward? activeCr) && !activeCr.SuccessfullySelected)
        {
            return activeCr;
        }

        RewardsSetSynchronizer? rss = rm.RewardsSetSynchronizer;
        if (rss != null && rss._rewardStates != null && localSeat >= 0 && localSeat < rss._rewardStates.Count)
        {
            var stack = rss._rewardStates[localSeat].rewardsStack;
            if (stack != null && stack.Count > 0)
            {
                RewardsSet set = stack[stack.Count - 1].set;
                // Pass 1: exact screen reference match (disambiguates Prayer Wheel 2x CardReward screens).
                for (int i = 0; i < set.Rewards.Count; i++)
                {
                    if (set.Rewards[i] is CardReward cr && ReferenceEquals(cr._currentlyShownScreen, screen))
                    {
                        return cr;
                    }
                }
                // Pass 2: match offered card sequence when _currentlyShownScreen wasn't matched.
                IReadOnlyList<CardCreationResult>? opts = screen._options;
                if (opts != null && opts.Count > 0)
                {
                    for (int i = 0; i < set.Rewards.Count; i++)
                    {
                        if (set.Rewards[i] is not CardReward cr || cr.SuccessfullySelected || cr._cards == null || cr._cards.Count != opts.Count)
                            continue;
                        bool allMatch = true;
                        for (int j = 0; j < opts.Count; j++)
                        {
                            if (!ReferenceEquals(cr._cards[j]?.Card, opts[j]?.Card))
                            {
                                allMatch = false;
                                break;
                            }
                        }
                        if (allMatch) return cr;
                    }
                }
                // Pass 3: legacy fallback to first unselected CardReward.
                for (int i = 0; i < set.Rewards.Count; i++)
                {
                    if (set.Rewards[i] is CardReward cr && !cr.SuccessfullySelected)
                    {
                        return cr;
                    }
                }
            }
        }
        return null;
    }

    private static ulong HashMix(ulong h, ulong v)
    {
        h ^= v;
        h *= 1099511628211UL;
        return h;
    }

    private static ulong HashStr(ulong h, string? s)
    {
        if (string.IsNullOrEmpty(s)) return HashMix(h, 0UL);
        for (int i = 0; i < s.Length; i++)
        {
            h = HashMix(h, s[i]);
        }
        return h;
    }

    private static ulong ComputeCombatSig(RunState run, CombatState combat, Player localPlayer)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xC0B4UL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)combat.RoundNumber);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, (ulong)localPlayer.Creature.Block);

        PlayerCombatState? pcs = localPlayer.PlayerCombatState;
        if (pcs != null)
        {
            h = HashMix(h, (ulong)pcs.Energy);
            IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
            h = HashMix(h, (ulong)hand.Count);
            for (int i = 0; i < hand.Count; i++)
            {
                CardModel c = hand[i];
                h = HashStr(h, c.Id.Entry);
                h = HashMix(h, (ulong)c.CurrentUpgradeLevel);
                h = HashMix(h, (ulong)SafeEnergyCost(c));
                h = HashMix(h, c.CanPlay() ? 1UL : 0UL);
            }
        }

        IReadOnlyList<PotionModel?> pots = localPlayer.PotionSlots;
        for (int i = 0; i < pots.Count; i++)
        {
            h = HashStr(h, pots[i]?.Id.Entry);
        }

        for (int i = 0; i < combat.Enemies.Count; i++)
        {
            Creature e = combat.Enemies[i];
            h = HashMix(h, e.IsAlive ? 1UL : 0UL);
            h = HashMix(h, (ulong)e.CurrentHp);
            h = HashMix(h, (ulong)e.Block);
            h = HashMix(h, (ulong)(e.Powers?.Count ?? 0));
        }
        return h;
    }

    private static ulong ComputeCardRewardSig(RunState run, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alts)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xCA4DUL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)options.Count);
        for (int i = 0; i < options.Count; i++)
        {
            CardModel c = options[i].Card;
            h = HashStr(h, c.Id.Entry);
            h = HashMix(h, (ulong)c.CurrentUpgradeLevel);
        }
        h = HashMix(h, (ulong)alts.Count);
        for (int i = 0; i < alts.Count; i++)
        {
            h = HashStr(h, alts[i].OptionId);
        }
        return h;
    }

    private static ulong ComputeRestSiteSig(RunState run, Player localPlayer, IReadOnlyList<RestSiteOption> opts)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xFE57UL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, (ulong)opts.Count);
        for (int i = 0; i < opts.Count; i++)
        {
            h = HashStr(h, opts[i].OptionId);
            h = HashMix(h, opts[i].IsEnabled ? 1UL : 0UL);
        }
        for (int s = 0; s < run.Players.Count; s++)
        {
            h = HashMix(h, (ulong)run.Players[s].Creature.CurrentHp);
        }
        return h;
    }

    private static ulong ComputeEventSig(RunState run, Player localPlayer, EventModel ev, EventSynchronizer esync)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xE7E0UL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, (ulong)localPlayer.Gold);
        h = HashStr(h, ev.Id.Entry);
        h = HashStr(h, ev.Description?.LocEntryKey);
        h = HashMix(h, ev.IsFinished ? 1UL : 0UL);
        IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
        h = HashMix(h, (ulong)opts.Count);
        for (int i = 0; i < opts.Count; i++)
        {
            EventOption? o = opts[i];
            if (o == null) continue;
            h = HashStr(h, o.TextKey);
            h = HashMix(h, o.IsLocked ? 1UL : 0UL);
            h = HashMix(h, o.WasChosen ? 1UL : 0UL);
            h = HashStr(h, o.Relic?.Id.Entry);
        }
        if (ev.IsShared && esync != null)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                uint? v = esync.GetPlayerVote(run.Players[s]);
                h = HashMix(h, v.HasValue ? v.Value + 1UL : 0UL);
            }
        }
        return h;
    }

    private static ulong ComputeMapSig(RunState run, Player localPlayer, IReadOnlyList<MapPoint> candidates)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xA4A9UL);
        h = HashMix(h, (ulong)run.CurrentActIndex);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, (ulong)localPlayer.Gold);
        MapPoint? cur = run.CurrentMapPoint;
        if (cur != null)
        {
            h = HashMix(h, (ulong)(cur.coord.row + 10));
            h = HashMix(h, (ulong)(cur.coord.col + 10));
        }
        h = HashMix(h, (ulong)candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            MapPoint pt = candidates[i];
            h = HashMix(h, (ulong)(pt.coord.row + 10));
            h = HashMix(h, (ulong)(pt.coord.col + 10));
            h = HashMix(h, (ulong)(int)pt.PointType);
        }
        return h;
    }

    private static ulong ComputeTracedRouteSig(RunState run, IReadOnlyList<MapPoint> tracedPath)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0x74ACUL);
        h = HashMix(h, (ulong)run.CurrentActIndex);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)tracedPath.Count);
        for (int i = 0; i < tracedPath.Count; i++)
        {
            h = HashMix(h, (ulong)(tracedPath[i].coord.row + 10));
            h = HashMix(h, (ulong)(tracedPath[i].coord.col + 10));
        }
        return h;
    }

    private static ulong ComputeShopSig(RunState run, Player localPlayer, MerchantInventory inv)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0x5409UL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Gold);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, localPlayer.HasOpenPotionSlots ? 1UL : 0UL);
        h = HashMix(h, (ulong)(localPlayer.Deck?.Cards?.Count ?? 0));
        foreach (MerchantEntry e in inv.AllEntries)
        {
            h = HashMix(h, e.IsStocked ? 1UL : 0UL);
            h = HashMix(h, (ulong)e.Cost);
            string tag = e switch
            {
                MerchantCardEntry ce => ce.CreationResult?.Card?.Id.Entry ?? "card",
                MerchantRelicEntry re => re.Model?.Id.Entry ?? "relic",
                MerchantPotionEntry pe => pe.Model?.Id.Entry ?? "potion",
                MerchantCardRemovalEntry => "remove",
                _ => e.GetType().Name,
            };
            h = HashStr(h, tag);
        }
        return h;
    }

    // =========================================================================
    //  Surface 7 (Relics) & Surface 8 (CardSelect) Detection, Formatting & Sigs
    // =========================================================================

    private static bool TryGetActiveChooseRelicScreen(
        out NChooseARelicSelection? screen,
        out IReadOnlyList<RelicModel>? relics)
    {
        screen = null;
        relics = null;
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack == null || !GodotObject.IsInstanceValid(stack)) return false;
        if (stack.Peek() is NChooseARelicSelection crs
            && GodotObject.IsInstanceValid(crs)
            && crs._completionSource != null
            && !crs._completionSource.Task.IsCompleted
            && crs._relics != null
            && crs._relics.Count >= 2)
        {
            screen = crs;
            relics = crs._relics;
            return true;
        }
        return false;
    }

    private static bool TryGetActiveTreasureRelics(
        RunManager rm,
        RunState run,
        out IReadOnlyList<RelicModel>? relics,
        out List<int>? seatVotes)
    {
        relics = null;
        seatVotes = null;
        if (run.CurrentRoom is not TreasureRoom) return false;
        NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
        if (ntr == null || !GodotObject.IsInstanceValid(ntr) || !ntr._isRelicCollectionOpen) return false;
        TreasureRoomRelicSynchronizer? sync = rm.TreasureRoomRelicSynchronizer;
        if (sync == null) return false;
        IReadOnlyList<RelicModel>? cur = sync.CurrentRelics;
        if (cur == null || cur.Count < 2) return false;
        NTreasureRoomRelicCollection? coll = ntr._relicCollection;
        if (coll == null || !GodotObject.IsInstanceValid(coll) || coll._holdersInUse.Count < cur.Count) return false;

        relics = cur;
        if (run.Players.Count > 1)
        {
            seatVotes = new List<int>(run.Players.Count);
            for (int s = 0; s < run.Players.Count; s++)
            {
                int idx = -1;
                try
                {
                    var v = sync.GetPlayerVote(run.Players[s]);
                    if (v.voteReceived && v.index.HasValue) idx = v.index.Value;
                }
                catch { }
                seatVotes.Add(idx);
            }
        }
        return true;
    }

    private static bool TryGetActiveCardSelect(
        Player localPlayer,
        out BotSelectionPrompt? prompt,
        out List<CardModel> raw,
        out List<CardModel> pickedSoFar)
    {
        prompt = BotSelectionCapture.PeekActiveLocalPrompt(localPlayer);
        raw = new List<CardModel>(0);
        pickedSoFar = new List<CardModel>(0);
        if (prompt == null || !prompt.IsOpen) return false;

        IOverlayScreen? top = null;
        try
        {
            NOverlayStack? stack = NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack)) top = stack.Peek();
        }
        catch { }

        IReadOnlyCollection<CardModel>? openSel = GetOpenCardSelectPicked(prompt.Kind, top);
        if (openSel == null) return false;

        raw = BotSelectionCapture.RebuildCandidates(prompt);
        if (raw.Count == 0) return false;
        if (openSel.Count > 0)
        {
            pickedSoFar = new List<CardModel>(openSel);
        }
        return true;
    }

    private static IReadOnlyCollection<CardModel>? GetOpenCardSelectPicked(CardSelectKind kind, IOverlayScreen? top)
    {
        switch (kind)
        {
            case CardSelectKind.Hand:
            case CardSelectKind.HandDiscard:
            case CardSelectKind.HandUpgrade:
            {
                NPlayerHand? hand = NPlayerHand.Instance;
                return (hand != null && GodotObject.IsInstanceValid(hand) && hand.IsInCardSelection)
                    ? hand._selectedCards
                    : null;
            }
            case CardSelectKind.ChooseACard:
                return top is NChooseACardSelectionScreen ccs
                    && GodotObject.IsInstanceValid(ccs)
                    && ccs._completionSource != null
                    && !ccs._completionSource.Task.IsCompleted
                    ? Array.Empty<CardModel>()
                    : null;
            default:
                return top switch
                {
                    NSimpleCardSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    NCombatPileCardSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    NDeckUpgradeSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    NDeckTransformSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    NDeckEnchantSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    NDeckCardSelectScreen s when GodotObject.IsInstanceValid(s) => s._selectedCards,
                    _ => null,
                };
        }
    }

    private static NRelicBasicHolder? FindRelicHolderInChooseScreen(NChooseARelicSelection screen, RelicModel target)
    {
        if (!GodotObject.IsInstanceValid(screen) || screen._relicRow == null || !GodotObject.IsInstanceValid(screen._relicRow))
            return null;
        int cnt = screen._relicRow.GetChildCount();
        for (int i = 0; i < cnt; i++)
        {
            if (screen._relicRow.GetChild(i) is NRelicBasicHolder h && GodotObject.IsInstanceValid(h))
            {
                RelicModel? m = h.Relic?.Model ?? h._model;
                if (ReferenceEquals(m, target) || (m != null && m.Id.Entry == target.Id.Entry))
                    return h;
            }
        }
        return null;
    }

    private static NCardHolder? FindCardHolderInChooseScreen(NChooseACardSelectionScreen screen, CardModel target)
    {
        if (!GodotObject.IsInstanceValid(screen) || screen._cardRow == null || !GodotObject.IsInstanceValid(screen._cardRow))
            return null;
        int cnt = screen._cardRow.GetChildCount();
        for (int i = 0; i < cnt; i++)
        {
            if (screen._cardRow.GetChild(i) is NCardHolder h && GodotObject.IsInstanceValid(h) && h.CardModel != null)
            {
                if (ReferenceEquals(h.CardModel, target)
                    || (h.CardModel.Id.Entry == target.Id.Entry && h.CardModel.CurrentUpgradeLevel == target.CurrentUpgradeLevel))
                    return h;
            }
        }
        return null;
    }

    private static int FindCardSelectActionRow(CachedEval ce, CardModel card)
    {
        // Pass 1: exact CardModel reference or member class match
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb != Verb.SelectCard) continue;
            if (ReferenceEquals(a.Source.Object, card)) return i;
            if (ce.CardSelectMembers != null && a.Source.Index >= 0 && a.Source.Index < ce.CardSelectMembers.Count)
            {
                List<CardModel> group = ce.CardSelectMembers[a.Source.Index];
                for (int m = 0; m < group.Count; m++)
                {
                    if (ReferenceEquals(group[m], card)) return i;
                }
            }
        }
        // Pass 2: identical card ID + upgrade + enchantment match
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb != Verb.SelectCard || a.Source.Object is not CardModel c) continue;
            if (c.Id.Entry == card.Id.Entry
                && c.CurrentUpgradeLevel == card.CurrentUpgradeLevel
                && c.Enchantment?.Id.Entry == card.Enchantment?.Id.Entry)
            {
                return i;
            }
        }
        return -1;
    }

    private static TutorCritiqueContext BuildCardSelectContext(
        bool isHint,
        RunState run,
        Player localPlayer,
        int localSeat,
        BotSelectionPrompt prompt,
        CachedEval ce,
        string humanLabel,
        string gmLabel,
        int humanRow,
        int gmRow,
        float humanProb,
        float gmProb,
        float logitGap,
        bool hasLogitGap,
        float estDropPct,
        LegalAction gmAct,
        bool isHoverComparison = false,
        string thirdLabel = "",
        float thirdProb = 0f)
    {
        return new TutorCritiqueContext
        {
            IsActiveHint = isHint,
            IsHoverComparison = isHoverComparison,
            Kind = TutorDecisionKind.CardSelect,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            ThirdActionLabel = thirdLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            ThirdProb = thirdProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
            GmIsSkip = gmAct.Verb == Verb.Skip,
            CardSelectKindName = FormatCardSelectKindName(prompt.Kind),
            CardSelectIsUpgrade = prompt.Kind is CardSelectKind.DeckUpgrade or CardSelectKind.HandUpgrade,
            CardSelectIsRemoval = prompt.Kind == CardSelectKind.DeckRemoval,
            CardSelectIsDiscard = prompt.Kind == CardSelectKind.HandDiscard,
            CardSelectIsEnchant = prompt.Kind == CardSelectKind.DeckEnchant,
            CardSelectIsChooseACard = prompt.Kind == CardSelectKind.ChooseACard,
            SelectedSoFarCount = ce.CardSelectPickedCount,
            RequiredSelectCount = ce.CardSelectRules.EffMax,
        };
    }

    private static string FormatRelicLabel(RelicModel relic)
    {
        if (relic == null) return "Relic";
        try
        {
            string raw = relic.Title?.GetFormattedText() ?? "";
            string clean = StripBbCode(raw);
            if (!string.IsNullOrWhiteSpace(clean)) return clean;
        }
        catch { }
        return (relic.Id.Entry ?? "Relic").Replace('_', ' ');
    }

    private static readonly PropertyInfo? RelicDynDescProp =
        typeof(RelicModel).GetProperty("DynamicDescription", BindingFlags.Public | BindingFlags.Instance)
        ?? typeof(RelicModel).GetProperty("Description", BindingFlags.Public | BindingFlags.Instance);

    private static string FormatRelicDesc(RelicModel? relic)
    {
        if (relic == null || RelicDynDescProp == null) return "";
        try
        {
            object? loc = RelicDynDescProp.GetValue(relic);
            if (loc == null) return "";
            MethodInfo? fmt = loc.GetType().GetMethod("GetFormattedText", Type.EmptyTypes);
            string raw = fmt?.Invoke(loc, null) as string ?? loc.ToString() ?? "";
            string clean = StripBbCode(raw);
            if (string.IsNullOrWhiteSpace(clean)) return "";
            return clean.Length > 108 ? clean.Substring(0, 105).TrimEnd() + "…" : clean;
        }
        catch
        {
            return "";
        }
    }

    private static string FormatCardSelectKindName(CardSelectKind kind) =>
        TutorDecisionCoverage.FormatCardSelectKindName(ToProtocolCardSelectKind(kind));

    private static string FormatCardSelectActionLabel(LegalAction act, BotSelectionPrompt? prompt)
    {
        if (act.Verb == Verb.SelectCard && act.Source.Object is CardModel c)
        {
            string prefix = prompt?.Kind switch
            {
                CardSelectKind.DeckUpgrade or CardSelectKind.HandUpgrade => "Upgrade ",
                CardSelectKind.DeckRemoval => "Remove ",
                CardSelectKind.HandDiscard => "Discard ",
                CardSelectKind.DeckTransform => "Transform ",
                CardSelectKind.DeckEnchant => "Enchant ",
                _ => "",
            };
            return prefix + c.Title;
        }
        if (act.Verb == Verb.Skip) return "Skip";
        if (act.Verb == Verb.ConfirmSelection) return "Confirm Selection";
        if (act.Verb == Verb.Cancel) return "Cancel";
        return act.Verb.ToString();
    }

    private static ulong ComputeRelicSig(
        RunState run,
        Player localPlayer,
        IReadOnlyList<RelicModel> relics,
        bool isChooseRelicOverlay,
        IReadOnlyList<int>? seatVotes)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, isChooseRelicOverlay ? 0xB055UL : 0x7BEAUL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, (ulong)relics.Count);
        for (int i = 0; i < relics.Count; i++)
        {
            h = HashStr(h, relics[i]?.Id.Entry);
        }
        if (seatVotes != null)
        {
            for (int i = 0; i < seatVotes.Count; i++)
            {
                h = HashMix(h, (ulong)(seatVotes[i] + 2));
            }
        }
        return h;
    }

    private static ulong ComputeCardSelectSig(
        RunState run,
        BotSelectionPrompt prompt,
        IReadOnlyList<CardModel> raw,
        IReadOnlyList<CardModel> pickedSoFar)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xC5E1UL);
        h = HashMix(h, (ulong)prompt.Serial);
        h = HashMix(h, (ulong)(int)prompt.Kind);
        h = HashMix(h, (ulong)Math.Max(0, prompt.ExpectMax));
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            CardModel c = raw[i];
            h = HashStr(h, c.Id.Entry);
            h = HashMix(h, (ulong)c.CurrentUpgradeLevel);
            h = HashStr(h, c.Enchantment?.Id.Entry ?? "");
        }
        // Include full picked-so-far identity + raw index so multi-pick screens (e.g. Kufida 3-card Enchant)
        // reliably advance signature & re-rank on picks 1 -> 2 -> 3 even with duplicate card IDs (#108).
        h = HashMix(h, (ulong)pickedSoFar.Count);
        for (int i = 0; i < pickedSoFar.Count; i++)
        {
            CardModel p = pickedSoFar[i];
            h = HashStr(h, p.Id.Entry);
            h = HashMix(h, (ulong)p.CurrentUpgradeLevel);
            h = HashStr(h, p.Enchantment?.Id.Entry ?? "");
            int rawIdx = -1;
            for (int r = 0; r < raw.Count; r++)
            {
                if (ReferenceEquals(raw[r], p)) { rawIdx = r; break; }
            }
            h = HashMix(h, (ulong)(rawIdx + 1));
        }
        return h;
    }

    // =========================================================================
    //  Surface 9 (Card Bundle / Pack Selection) Detection, Formatting & Sigs
    // =========================================================================

    private static bool TryGetActiveBundleScreen(
        out NChooseABundleSelectionScreen? screen,
        out IReadOnlyList<IReadOnlyList<CardModel>>? bundles,
        out bool canSkip)
    {
        screen = null;
        bundles = null;
        canSkip = false;
        NOverlayStack? stack = NOverlayStack.Instance;
        if (stack == null || !GodotObject.IsInstanceValid(stack)) return false;
        if (stack.Peek() is NChooseABundleSelectionScreen bs
            && GodotObject.IsInstanceValid(bs)
            && bs._completionSource != null
            && !bs._completionSource.Task.IsCompleted
            && bs._bundles != null
            && bs._bundles.Count > 0)
        {
            screen = bs;
            bundles = bs._bundles;
#if STS2_V0111
            canSkip = false;
#else
            canSkip = bs._canSkip;
#endif
            return true;
        }
        return false;
    }

    private static bool IsBundlePreviewOpen(NChooseABundleSelectionScreen screen, out int selectedBundleIdx)
    {
        selectedBundleIdx = -1;
        if (!GodotObject.IsInstanceValid(screen)) return false;
        bool open = screen._bundlePreviewContainer != null
            && GodotObject.IsInstanceValid(screen._bundlePreviewContainer)
            && screen._bundlePreviewContainer.Visible;
        if (open && screen._selectedBundle != null && GodotObject.IsInstanceValid(screen._selectedBundle) && screen._bundles != null)
        {
            IReadOnlyList<CardModel>? sel = screen._selectedBundle.Bundle;
            for (int i = 0; i < screen._bundles.Count; i++)
            {
                if (BundlesMatch(screen._bundles[i], sel))
                {
                    selectedBundleIdx = i;
                    break;
                }
            }
        }
        return open;
    }

    private static List<IReadOnlyList<CardModel>> CopyBundlesList(IReadOnlyList<IReadOnlyList<CardModel>> bundles)
    {
        var copy = new List<IReadOnlyList<CardModel>>(bundles.Count);
        for (int i = 0; i < bundles.Count; i++)
        {
            copy.Add(bundles[i]);
        }
        return copy;
    }

    private static bool BundlesMatch(IReadOnlyList<CardModel>? a, IReadOnlyList<CardModel>? b)
    {
        if (ReferenceEquals(a, b)) return a != null;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (ReferenceEquals(a[i], b[i])) continue;
            if (a[i] == null || b[i] == null) return false;
            if (a[i].Id.Entry != b[i].Id.Entry || a[i].CurrentUpgradeLevel != b[i].CurrentUpgradeLevel)
                return false;
        }
        return true;
    }

    private static NCardBundle? FindCardBundleNodeInScreen(
        NChooseABundleSelectionScreen screen,
        IReadOnlyList<CardModel>? targetBundle)
    {
        if (!GodotObject.IsInstanceValid(screen) || targetBundle == null) return null;
        Node root = (screen._bundleRow != null && GodotObject.IsInstanceValid(screen._bundleRow))
            ? (Node)screen._bundleRow
            : screen;
        NCardBundle? fallbackContent = null;
        void Search(Node n, ref NCardBundle? exact, ref NCardBundle? content)
        {
            if (exact != null) return;
            int cnt = n.GetChildCount();
            for (int i = 0; i < cnt; i++)
            {
                Node ch = n.GetChild(i);
                if (ch is NCardBundle nb && GodotObject.IsInstanceValid(nb) && !nb.IsQueuedForDeletion())
                {
                    if (ReferenceEquals(nb.Bundle, targetBundle))
                    {
                        exact = nb;
                        return;
                    }
                    if (content == null && BundlesMatch(nb.Bundle, targetBundle))
                    {
                        content = nb;
                    }
                }
                if (ch.GetChildCount() > 0)
                {
                    Search(ch, ref exact, ref content);
                }
            }
        }
        NCardBundle? exactMatch = null;
        Search(root, ref exactMatch, ref fallbackContent);
        return exactMatch ?? fallbackContent;
    }

    private static int FindBundleActionRow(CachedEval ce, IReadOnlyList<CardModel> bundle)
    {
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb == Verb.ChooseOption && ReferenceEquals(a.Source.Object, bundle))
                return i;
        }
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb == Verb.ChooseOption && BundlesMatch(a.Source.Object as IReadOnlyList<CardModel>, bundle))
                return i;
        }
        return -1;
    }

    private static void CommitChooseBundle(
        NChooseABundleSelectionScreen screenCap,
        IReadOnlyList<CardModel>? targetBundle,
        bool isSkip)
    {
        if (!GodotObject.IsInstanceValid(screenCap)) return;
        if (screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;

        bool previewOpen = screenCap._bundlePreviewContainer != null
            && GodotObject.IsInstanceValid(screenCap._bundlePreviewContainer)
            && screenCap._bundlePreviewContainer.Visible;

        if (isSkip)
        {
#if !STS2_V0111
            ExecuteBypassed(() =>
            {
                if (previewOpen) screenCap.CancelSelection(null!);
                if (screenCap._canSkip) screenCap.OnSkipButtonReleased(null!);
            });
#endif
            return;
        }

        if (targetBundle == null) return;

        if (previewOpen
            && screenCap._selectedBundle != null
            && GodotObject.IsInstanceValid(screenCap._selectedBundle)
            && BundlesMatch(screenCap._selectedBundle.Bundle, targetBundle))
        {
            ExecuteBypassed(() => screenCap.ConfirmSelection(null!));
            return;
        }

        NCardBundle? bundleNode = FindCardBundleNodeInScreen(screenCap, targetBundle);
        if (bundleNode == null || !GodotObject.IsInstanceValid(bundleNode)) return;

        ExecuteBypassed(() =>
        {
            if (previewOpen) screenCap.CancelSelection(null!);
            screenCap.OnBundleClicked(bundleNode);
        });

        NCardBundle nodeCap = bundleNode;
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(screenCap)) return;
            if (screenCap._completionSource == null || screenCap._completionSource.Task.IsCompleted) return;
            if (screenCap._selectedBundle != null
                && GodotObject.IsInstanceValid(screenCap._selectedBundle)
                && (ReferenceEquals(screenCap._selectedBundle, nodeCap) || BundlesMatch(screenCap._selectedBundle.Bundle, targetBundle)))
            {
                ExecuteBypassed(() => screenCap.ConfirmSelection(null!));
            }
        }).CallDeferred();
    }

    private static IReadOnlyList<CardModel>? ResolveBundleCards(LegalAction act, IReadOnlyList<IReadOnlyList<CardModel>>? bundleOptions)
    {
        if (act.Verb != Verb.ChooseOption) return null;
        if (act.Source.Object is IReadOnlyList<CardModel> list) return list;
        if (bundleOptions != null && act.Source.Index >= 0 && act.Source.Index < bundleOptions.Count)
            return bundleOptions[act.Source.Index];
        return null;
    }

    private static string FormatBundleCardsSummary(LegalAction act, IReadOnlyList<IReadOnlyList<CardModel>>? bundleOptions)
    {
        if (act.Verb == Verb.Skip) return "";
        IReadOnlyList<CardModel>? cards = ResolveBundleCards(act, bundleOptions);
        if (cards == null || cards.Count == 0) return "";
        var titles = new List<string>(cards.Count);
        for (int i = 0; i < cards.Count; i++)
        {
            if (cards[i] != null && !string.IsNullOrWhiteSpace(cards[i].Title))
                titles.Add(cards[i].Title);
        }
        return string.Join(", ", titles);
    }

    private static string FormatBundleActionLabel(LegalAction act, IReadOnlyList<IReadOnlyList<CardModel>>? bundleOptions)
    {
        if (act.Verb == Verb.Skip) return "Skip";
        IReadOnlyList<CardModel>? cards = ResolveBundleCards(act, bundleOptions);
        int packNum = Math.Max(1, act.Source.Index + 1);
        if (cards == null || cards.Count == 0) return $"Pack #{packNum}";
        var titles = new List<string>(cards.Count);
        for (int i = 0; i < cards.Count; i++)
        {
            if (cards[i] != null && !string.IsNullOrWhiteSpace(cards[i].Title))
                titles.Add(cards[i].Title);
        }
        return LocalTacticalExplainer.FormatBundlePackLabel(packNum, titles, maxCardsShown: 4);
    }

    private static void SummarizeBundleStats(
        IReadOnlyList<CardModel>? cards,
        out int cardCount,
        out int attacks,
        out int skills,
        out int powers,
        out float avgCost)
    {
        cardCount = cards?.Count ?? 0;
        attacks = 0;
        skills = 0;
        powers = 0;
        avgCost = 0f;
        if (cards == null || cards.Count == 0) return;

        int costSum = 0;
        int costSamples = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            CardModel? c = cards[i];
            if (c == null) continue;
            switch (c.Type)
            {
                case CardType.Attack: attacks++; break;
                case CardType.Skill: skills++; break;
                case CardType.Power: powers++; break;
            }
            try
            {
                if (c.EnergyCost != null)
                {
                    int cost = c.EnergyCost.GetWithModifiers(CostModifiers.All);
                    if (cost >= 0 && cost <= 10)
                    {
                        costSum += cost;
                        costSamples++;
                    }
                }
            }
            catch { }
        }
        avgCost = costSamples > 0 ? (float)costSum / costSamples : 0f;
    }

    private static TutorCritiqueContext BuildBundleContext(
        bool isHint,
        RunState run,
        Player localPlayer,
        int localSeat,
        CachedEval ce,
        LegalAction humanAct,
        LegalAction gmAct,
        int humanRow,
        int gmRow,
        float humanProb,
        float gmProb,
        float logitGap,
        bool hasLogitGap,
        float estDropPct,
        bool isHoverComparison = false,
        string thirdLabel = "",
        float thirdProb = 0f,
        string thirdCardsSummary = "")
    {
        IReadOnlyList<CardModel>? hCards = humanRow >= 0 ? ResolveBundleCards(humanAct, ce.BundleOptions) : null;
        IReadOnlyList<CardModel>? gCards = ResolveBundleCards(gmAct, ce.BundleOptions);

        SummarizeBundleStats(hCards, out int hCount, out int hAtk, out int hSkl, out int hPwr, out float hAvg);
        SummarizeBundleStats(gCards, out int gCount, out int gAtk, out int gSkl, out int gPwr, out float gAvg);

        string humanLabel = humanRow >= 0 ? FormatBundleActionLabel(humanAct, ce.BundleOptions) : "";
        string gmLabel = FormatBundleActionLabel(gmAct, ce.BundleOptions);

        return new TutorCritiqueContext
        {
            IsActiveHint = isHint,
            IsHoverComparison = isHoverComparison,
            Kind = TutorDecisionKind.Bundle,
            Act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex),
            Floor = run.TotalFloor,
            Seat = localSeat,
            CharacterEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD",
            HumanActionLabel = humanLabel,
            GmActionLabel = gmLabel,
            ThirdActionLabel = thirdLabel,
            HumanActionRow = humanRow,
            GmActionRow = gmRow,
            HumanProb = humanProb,
            GmProb = gmProb,
            ThirdProb = thirdProb,
            LogitGap = logitGap,
            HasLogitGap = hasLogitGap,
            EstimatedPwinDropPct = estDropPct,
            CalibratedPwin = ce.Eval.CalibratedPwin,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            PlayerGold = localPlayer.Gold,
            DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
            HumanIsSkip = humanRow >= 0 && humanAct.Verb == Verb.Skip,
            GmIsSkip = gmAct.Verb == Verb.Skip,
            HumanBundleCardsSummary = humanRow >= 0 ? FormatBundleCardsSummary(humanAct, ce.BundleOptions) : "",
            GmBundleCardsSummary = FormatBundleCardsSummary(gmAct, ce.BundleOptions),
            ThirdBundleCardsSummary = thirdCardsSummary,
            HumanBundleCardCount = hCount,
            GmBundleCardCount = gCount,
            HumanBundleAttacks = hAtk,
            HumanBundleSkills = hSkl,
            HumanBundlePowers = hPwr,
            HumanBundleAvgCost = hAvg,
            GmBundleAttacks = gAtk,
            GmBundleSkills = gSkl,
            GmBundlePowers = gPwr,
            GmBundleAvgCost = gAvg,
            BundleCanSkip = ce.BundleCanSkip,
        };
    }

    private static ulong ComputeBundleSig(
        RunState run,
        Player localPlayer,
        IReadOnlyList<IReadOnlyList<CardModel>> bundles,
        bool canSkip)
    {
        ulong h = 14695981039346656037UL;
        h = HashMix(h, 0xB0BD1EUL);
        h = HashMix(h, (ulong)run.TotalFloor);
        h = HashMix(h, (ulong)localPlayer.Creature.CurrentHp);
        h = HashMix(h, canSkip ? 1UL : 0UL);
        h = HashMix(h, (ulong)bundles.Count);
        for (int b = 0; b < bundles.Count; b++)
        {
            IReadOnlyList<CardModel>? pack = bundles[b];
            h = HashMix(h, (ulong)(pack?.Count ?? 0));
            if (pack == null) continue;
            for (int c = 0; c < pack.Count; c++)
            {
                CardModel? card = pack[c];
                if (card == null) continue;
                h = HashStr(h, card.Id.Entry);
                h = HashMix(h, (ulong)card.CurrentUpgradeLevel);
            }
        }
        return h;
    }

    // =========================================================================
    //  Over-the-Shoulder Hover Whisper (< 0.1 ms, Zero Tree Scans, All 8 Types!)
    // =========================================================================

    private ulong _lastWhisperBoardSig;
    private int _lastWhisperRow = -1;
    private bool _lastWhisperExactAim;
    private HoverWhisperVerdict _lastWhisperVerdict;

    private static List<RankedActionGroup> RankCachedActions(CachedEval ce, Player? localPlayer)
    {
        if (ce == null || ce.Actions == null || ce.Actions.Count == 0
            || ce.Eval.ActionProbs == null || ce.Eval.ActionProbs.Length == 0)
        {
            return new List<RankedActionGroup>();
        }

        if (ce.Surface == EvalSurface.RestSite)
        {
            int restLimit = Math.Min(ce.Actions.Count, ce.Eval.ActionProbs.Length);
            IReadOnlyList<RestSiteOption> opts = ce.RestOptions ?? Array.Empty<RestSiteOption>();
            RunState? restRun = RunManager.Instance?.State;
            var restInputs = new List<RestSiteOptionCandidate>(restLimit);
            for (int i = 0; i < restLimit; i++)
            {
                LegalAction a = ce.Actions[i];
                float p = ce.Eval.ActionProbs[i];
                if (!float.IsFinite(p) || p <= 0f) continue;
                bool isProc = a.Verb == Verb.Proceed;
                bool isMend = !isProc && a.Source.Index >= 0 && a.Source.Index < opts.Count && opts[a.Source.Index] is MendRestSiteOption;
                bool hasHp = false;
                int tHp = 0;
                int tMaxHp = 0;
                if (isMend && restRun != null && a.Aux >= 0 && a.Aux < restRun.Players.Count)
                {
                    Player target = restRun.Players[a.Aux];
                    hasHp = true;
                    tHp = target.Creature.CurrentHp;
                    tMaxHp = target.Creature.MaxHp;
                }
                restInputs.Add(new RestSiteOptionCandidate
                {
                    RowIndex = i,
                    OptionIndex = a.Source.Index,
                    AuxSeat = a.Aux,
                    IsProceed = isProc,
                    Probability = p,
                    RowScore = ScoreActionRow(ce, i),
                    IsMend = isMend,
                    HasTargetHp = hasHp,
                    TargetHp = tHp,
                    TargetMaxHp = tMaxHp,
                });
            }
            return TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: true, inputs: null, campfireCandidates: restInputs);
        }

        AutopilotDecisionSurface surf = MapEvalSurface(ce.Surface);
        bool isShopRugClosed = surf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        int limit = Math.Min(ce.Actions.Count, ce.Eval.ActionProbs.Length);
        int seatFilter = ce.Surface == EvalSurface.Combat ? ce.Seat : -1;
        var inputs = new List<ActionGroupInput>(limit);
        for (int i = 0; i < limit; i++)
        {
            LegalAction a = ce.Actions[i];
            if (seatFilter >= 0 && a.Seat != seatFilter) continue;
            float p = ce.Eval.ActionProbs[i];
            if (!float.IsFinite(p) || p <= 0f) continue;
            string key = AutopilotProbOverlay.BuildCanonicalActionGroupKey(surf, a, localPlayer, isShopRugClosed);
            inputs.Add(new ActionGroupInput
            {
                RowIndex = i,
                GroupKey = key,
                Probability = p,
                RowScore = ScoreActionRow(ce, i),
            });
        }
        return TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
    }

    private static float ResolveGroupedActionProb(
        CachedEval ce,
        IReadOnlyList<RankedActionGroup> ranked,
        Player? localPlayer,
        int row)
    {
        if (row < 0 || row >= ce.Actions.Count) return 0f;
        AutopilotDecisionSurface surf = MapEvalSurface(ce.Surface);
        bool isShopRugClosed = surf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        string key = AutopilotProbOverlay.BuildCanonicalActionGroupKey(surf, ce.Actions[row], localPlayer, isShopRugClosed);
        MoveBadgeVisibility.IsGroupGmPick(ranked, key, out RankedActionGroup grp);
        if (!string.IsNullOrEmpty(grp.GroupKey)) return grp.TotalProbability;
        return SumEquivalentProb(ce.Surface, ce.Actions, ce.Eval, row);
    }

    /// <summary>
    /// Instant (&lt; 0.1 ms, zero tree scans, zero steady-state allocations) hover verdict for
    /// <see cref="TutorWhisperOverlay"/> across all 8 STS2 decision surfaces.
    /// </summary>
    public bool TryEvaluateHoveredTarget(out HoverWhisperVerdict verdict)
    {
        verdict = default;
        if (!IsTutorEffectivelyEnabled || IsGolfModeActive || Entry.IsSmokeTest) return false;
#if !WORKSHOP_BUILD
        if (_overlay.IsBlockingModalVisible && !AllowWhisperAlongsideHintForAudit) return false;
#else
        if (_overlay.IsBlockingModalVisible) return false;
#endif
        if (Entry.OptionsOverlay?.IsVisible == true
            || Entry.TutorSurfacesModal?.IsVisible == true
            || Entry.BotHub?.IsVisible == true)
            return false;

        CachedEval? ce = _cached;
        if (ce == null || ce.Actions.Count < 2 || !IsEvalSurfaceEnabled(ce.Surface)) return false;
        AutopilotDecisionSurface surf = MapEvalSurface(ce.Surface);
        if (surf == AutopilotDecisionSurface.None
            || !TutorOverlayOcclusionHelper.IsSurfaceVisibleAndUnoccluded(
                AutopilotProbOverlay.ToOcclusionSurfaceKind(surf),
                AutopilotProbOverlay.CaptureOcclusionSnapshot()))
        {
            return false;
        }
        if (ce.Surface == EvalSurface.Bundle && !TryGetActiveBundleScreen(out _, out _, out _)) return false;

        if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
            return false;
        if (ce.Seat != localSeat) return false;

        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        int gmRow = ranked.Count > 0 ? ranked[0].RepresentativeRow : ce.Eval.TopActionRow;
        if (gmRow < 0 || gmRow >= ce.Actions.Count) return false;

        int hoveredRow = ResolveHoveredActionRow(ce, rm, run, localPlayer, out string? customTargetHint, out bool isExactEnemyAim);
        if (hoveredRow < 0 || hoveredRow >= ce.Actions.Count) return false;

        // Zero-allocation fast hit when hovering the exact same cached decision & action row!
        if (_lastWhisperBoardSig == ce.BoardSig
            && _lastWhisperRow == hoveredRow
            && _lastWhisperExactAim == isExactEnemyAim
            && _lastWhisperVerdict.Tier != HoverWhisperTier.None)
        {
            verdict = _lastWhisperVerdict;
            return true;
        }

        verdict = BuildHoverWhisperVerdict(ce, rm, run, localPlayer, localSeat, hoveredRow, gmRow, customTargetHint, ranked, isExactEnemyAim);
        _lastWhisperBoardSig = ce.BoardSig;
        _lastWhisperRow = hoveredRow;
        _lastWhisperExactAim = isExactEnemyAim;
        _lastWhisperVerdict = verdict;
        return verdict.Tier != HoverWhisperTier.None;
    }

    private int ResolveHoveredActionRow(
        CachedEval ce,
        RunManager rm,
        RunState run,
        Player localPlayer,
        out string? customTargetHint,
        out bool isExactEnemyAim)
    {
        customTargetHint = null;
        isExactEnemyAim = false;

#if !WORKSHOP_BUILD
        if (_qaForcedHoverActionRow.HasValue)
        {
            int forced = _qaForcedHoverActionRow.Value;
            return (forced >= 0 && forced < ce.Actions.Count) ? forced : -1;
        }
#endif

        // 1. Lightweight NPlayerHand drag / card-play / focused card check (zero tree scans!)
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && GodotObject.IsInstanceValid(hand))
        {
            if (ce.Surface == EvalSurface.Combat)
            {
                if (hand.InCardPlay && hand._currentCardPlay != null && GodotObject.IsInstanceValid(hand._currentCardPlay))
                {
                    CardModel? dragged = hand._currentCardPlay.Card;
                    if (dragged != null)
                    {
                        Creature? hoveredEnemy = null;
                        NTargetManager? tm = NTargetManager.Instance;
                        if (tm != null && GodotObject.IsInstanceValid(tm) && tm.HoveredNode is NCreature ncr && GodotObject.IsInstanceValid(ncr))
                        {
                            hoveredEnemy = ncr.Entity;
                        }
                        if (hoveredEnemy != null)
                        {
                            int exact = FindCombatCardActionRow(ce.Actions, dragged, hoveredEnemy);
                            if (exact >= 0)
                            {
                                isExactEnemyAim = true;
                                return exact;
                            }
                        }
                        return FindBestCombatCardActionRow(ce, dragged);
                    }
                }
                if (hand.FocusedHolder is NHandCardHolder focHolder && GodotObject.IsInstanceValid(focHolder) && focHolder.CardModel != null)
                {
                    return FindBestCombatCardActionRow(ce, focHolder.CardModel);
                }
            }
            else if (ce.Surface == EvalSurface.CardSelect && hand.IsInCardSelection)
            {
                if (hand.FocusedHolder is NHandCardHolder csFoc && GodotObject.IsInstanceValid(csFoc) && csFoc.CardModel != null)
                {
                    return FindCardSelectActionRow(ce, csFoc.CardModel);
                }
            }
        }

        // 2. Viewport.GuiGetHoveredControl() -> walk up at most 6 parent hops (O(1), zero allocations!)
        Control? hovered = null;
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            hovered = tree?.Root?.GetViewport()?.GuiGetHoveredControl();
        }
        catch { }

        if (hovered == null || !GodotObject.IsInstanceValid(hovered)) return -1;

        Node? cur = hovered;
        for (int depth = 0; depth < 7 && cur != null && GodotObject.IsInstanceValid(cur); depth++, cur = cur.GetParent())
        {
            switch (ce.Surface)
            {
                case EvalSurface.Combat:
                    if (cur is NCardHolder ch && ch.CardModel != null)
                    {
                        return FindBestCombatCardActionRow(ce, ch.CardModel);
                    }
                    if (cur is NPotionHolder ph && ph.HasPotion && ph.Potion?.Model is PotionModel pot)
                    {
                        return FindBestCombatPotionActionRow(ce, localPlayer, pot);
                    }
                    if (cur is NEndTurnButton)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.EndTurn) return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.CardReward:
                    if (cur is NCardHolder crh && crh.CardModel != null)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            LegalAction a = ce.Actions[i];
                            if (a.Verb == Verb.PickOfferCard && ReferenceEquals(a.Source.Object, crh.CardModel))
                                return i;
                        }
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            LegalAction a = ce.Actions[i];
                            if (a.Verb == Verb.PickOfferCard && a.Source.Object is CardModel cm && cm.Id.Entry == crh.CardModel.Id.Entry)
                                return i;
                        }
                        return -1;
                    }
                    if (cur is NCardRewardAlternativeButton altBtn)
                    {
                        string optName = altBtn._optionName ?? "";
                        if (ce.CardRewardAlts != null)
                        {
                            for (int i = 0; i < ce.Actions.Count; i++)
                            {
                                LegalAction a = ce.Actions[i];
                                if (a.Verb != Verb.ChooseOption) continue;
                                if (a.Source.Index >= 0 && a.Source.Index < ce.CardRewardAlts.Count)
                                {
                                    CardRewardAlternative alt = ce.CardRewardAlts[a.Source.Index];
                                    string altTitle = FormatCardAltLabel(alt);
                                    if (string.Equals(altTitle, optName, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(alt.OptionId, optName, StringComparison.OrdinalIgnoreCase))
                                        return i;
                                }
                            }
                        }
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.ChooseOption) return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.Event:
                    if (cur is NEventOptionButton evBtn && evBtn.Option != null && !evBtn.Option.IsLocked && !evBtn.Option.IsProceed)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.ChooseOption && ce.Actions[i].Source.Index == evBtn.Index)
                                return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.Map:
                    if (cur is NMapPoint mpBtn && mpBtn.IsTravelable && mpBtn.Point != null)
                    {
                        MapCoord c = mpBtn.Point.coord;
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Source.Object is MapPoint mp && mp.coord.Equals(c))
                                return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.Shop:
                    if (cur is NMerchantSlot slot && slot.Entry != null && slot.Entry.IsStocked)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.ChooseOption && ReferenceEquals(ce.Actions[i].Source.Object, slot.Entry))
                                return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.RestSite:
                    if (cur is NRestSiteButton rsBtn && rsBtn.Option != null && rsBtn.Option.IsEnabled && ce.RestOptions != null)
                    {
                        int optIdx = -1;
                        for (int k = 0; k < ce.RestOptions.Count; k++)
                        {
                            if (ReferenceEquals(ce.RestOptions[k], rsBtn.Option) || ce.RestOptions[k].OptionId == rsBtn.Option.OptionId)
                            {
                                optIdx = k;
                                break;
                            }
                        }
                        if (optIdx < 0) return -1;
                        int bestRow = -1;
                        float bestScore = float.NegativeInfinity;
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb != Verb.ChooseOption || ce.Actions[i].Source.Index != optIdx) continue;
                            float sc = ScoreActionRow(ce, i);
                            if (bestRow < 0 || sc > bestScore) { bestScore = sc; bestRow = i; }
                        }
                        return bestRow;
                    }
                    break;

                case EvalSurface.Relic:
                    if (cur is NTreasureRoomRelicHolder trHolder && !ce.IsChooseRelicOverlay)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Source.Index == trHolder.Index) return i;
                        }
                        return -1;
                    }
                    if (cur is NRelicBasicHolder rbHolder && ce.RelicOptions != null)
                    {
                        RelicModel? rModel = rbHolder.Relic?.Model ?? rbHolder._model;
                        if (rModel != null)
                        {
                            for (int i = 0; i < ce.Actions.Count; i++)
                            {
                                int idx = ce.Actions[i].Source.Index;
                                if (idx >= 0 && idx < ce.RelicOptions.Count
                                    && (ReferenceEquals(ce.RelicOptions[idx], rModel) || ce.RelicOptions[idx].Id.Entry == rModel.Id.Entry))
                                    return i;
                            }
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.CardSelect:
                    if (cur is NCardHolder csh && csh.CardModel != null)
                    {
                        return FindCardSelectActionRow(ce, csh.CardModel);
                    }
                    if (cur is NChoiceSelectionSkipButton)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.Skip) return i;
                        }
                        return -1;
                    }
                    break;

                case EvalSurface.Bundle:
                    if (cur is NCardBundle bundleNode && bundleNode.Bundle != null)
                    {
                        return FindBundleActionRow(ce, bundleNode.Bundle);
                    }
                    if (cur is NChoiceSelectionSkipButton)
                    {
                        for (int i = 0; i < ce.Actions.Count; i++)
                        {
                            if (ce.Actions[i].Verb == Verb.Skip) return i;
                        }
                        return -1;
                    }
                    if (cur is NConfirmButton confirmBtn
                        && NOverlayStack.Instance?.Peek() is NChooseABundleSelectionScreen bScreen
                        && GodotObject.IsInstanceValid(bScreen)
                        && ReferenceEquals(confirmBtn, bScreen._previewConfirmButton)
                        && bScreen._selectedBundle != null
                        && GodotObject.IsInstanceValid(bScreen._selectedBundle)
                        && bScreen._selectedBundle.Bundle != null)
                    {
                        return FindBundleActionRow(ce, bScreen._selectedBundle.Bundle);
                    }
                    break;
            }
        }

        return -1;
    }

    private static float ScoreActionRow(CachedEval ce, int row)
    {
        if (ce.Eval.ActionLogits != null && row >= 0 && row < ce.Eval.ActionLogits.Length && float.IsFinite(ce.Eval.ActionLogits[row]))
            return ce.Eval.ActionLogits[row];
        if (ce.Eval.ActionProbs != null && row >= 0 && row < ce.Eval.ActionProbs.Length && float.IsFinite(ce.Eval.ActionProbs[row]))
            return ce.Eval.ActionProbs[row];
        return row == ce.Eval.TopActionRow ? 1f : 0f;
    }

    private static int FindBestCombatCardActionRow(CachedEval ce, CardModel card)
    {
        int bestRow = -1;
        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb != Verb.PlayCard) continue;
            bool match = ReferenceEquals(a.Source.Object, card)
                || (a.Source.Object is CardModel cm && cm.Id.Entry == card.Id.Entry && cm.CurrentUpgradeLevel == card.CurrentUpgradeLevel);
            if (!match) continue;
            float sc = ScoreActionRow(ce, i);
            if (bestRow < 0 || sc > bestScore) { bestScore = sc; bestRow = i; }
        }
        return bestRow;
    }

    private static int FindBestCombatPotionActionRow(CachedEval ce, Player player, PotionModel pot)
    {
        int bestRow = -1;
        float bestScore = float.NegativeInfinity;
        for (int i = 0; i < ce.Actions.Count; i++)
        {
            LegalAction a = ce.Actions[i];
            if (a.Verb != Verb.UsePotion) continue;
            PotionModel? ap = a.Source.Object as PotionModel
                ?? (a.Source.Index >= 0 && a.Source.Index < player.PotionSlots.Count ? player.PotionSlots[a.Source.Index] : null);
            if (ap == null) continue;
            if (!ReferenceEquals(ap, pot) && ap.Id.Entry != pot.Id.Entry) continue;
            float sc = ScoreActionRow(ce, i);
            if (bestRow < 0 || sc > bestScore) { bestScore = sc; bestRow = i; }
        }
        return bestRow;
    }

    private HoverWhisperVerdict BuildHoverWhisperVerdict(
        CachedEval ce,
        RunManager rm,
        RunState run,
        Player localPlayer,
        int localSeat,
        int hoveredRow,
        int gmRow,
        string? customTargetHint,
        IReadOnlyList<RankedActionGroup> ranked,
        bool isExactEnemyAim)
    {
        _ = rm;
        _ = customTargetHint;
        LegalAction hoveredAct = ce.Actions[hoveredRow];
        LegalAction gmAct = ce.Actions[gmRow];

        AutopilotDecisionSurface mappedSurf = MapEvalSurface(ce.Surface);
        bool isShopRugClosed = mappedSurf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        string hoveredKey = AutopilotProbOverlay.BuildCanonicalActionGroupKey(mappedSurf, hoveredAct, localPlayer, isShopRugClosed);
        bool isGroupGm = MoveBadgeVisibility.IsGroupGmPick(ranked, hoveredKey, out RankedActionGroup hoveredGroup);
        bool hasRanked = ranked.Count > 0 && !string.IsNullOrEmpty(hoveredGroup.GroupKey);

        float gmProb = hasRanked
            ? ranked[0].TotalProbability
            : SumEquivalentProb(ce.Surface, ce.Actions, ce.Eval, gmRow);
        float hoveredProb = (!isExactEnemyAim && hasRanked)
            ? hoveredGroup.TotalProbability
            : SumEquivalentProb(ce.Surface, ce.Actions, ce.Eval, hoveredRow);

        bool isGm = isExactEnemyAim
            ? (isGroupGm && (hoveredRow == gmRow || AreEquivalentActions(ce.Surface, hoveredAct, gmAct)))
            : (hasRanked ? isGroupGm : (hoveredRow == gmRow || AreEquivalentActions(ce.Surface, hoveredAct, gmAct)));

        HoverWhisperTier tier;
        string header;
        float estDropPct = 0f;
        float logitGap = 0f;
        bool hasLogitGap = false;

        if (isGm)
        {
            tier = HoverWhisperTier.GmPick;
            int pct = (int)MathF.Round(Math.Clamp((isExactEnemyAim ? hoveredProb : gmProb) * 100f, 1f, 99f));
            header = $"★ GM Pick ({pct}%)";
        }
        else
        {
            bool isBlunder = IsBlunder(ce, hoveredRow, gmRow, out float hProb, out float gProb, out logitGap, out hasLogitGap, out estDropPct, isHover: true);
            if (isExactEnemyAim || !hasRanked)
            {
                hoveredProb = hProb;
                gmProb = gProb;
            }
            int hPct = (int)MathF.Round(Math.Clamp(hoveredProb * 100f, 0f, 99f));

            if (isBlunder && hoveredProb < 0.20f)
            {
                tier = HoverWhisperTier.Blunder;
                header = estDropPct >= 0.5f
                    ? string.Format(CultureInfo.InvariantCulture, "⚠ Blunder (-{0:0.0}% Win)", estDropPct)
                    : $"⚠ Blunder ({hPct}%)";
            }
            else if (hoveredProb >= 0.14f || (hasLogitGap && logitGap <= 1.35f) || (gmProb - hoveredProb) <= 0.28f)
            {
                tier = HoverWhisperTier.CloseAlternative;
                bool isRunnerUp = hasRanked
                    ? hoveredGroup.RankIndex == 1
                    : (FindRunnerUpActionRow(ce.Surface, ce, gmRow) is int ru && ru >= 0 && (hoveredRow == ru || AreEquivalentActions(ce.Surface, hoveredAct, ce.Actions[ru])));
                header = isRunnerUp ? $"≈ Close 2nd ({hPct}%)" : $"≈ Solid Alt ({hPct}%)";
            }
            else
            {
                tier = HoverWhisperTier.Blunder;
                float dropShown = MathF.Max(1.5f, estDropPct);
                header = string.Format(CultureInfo.InvariantCulture, "⚠ Weak Line (-{0:0.0}% Win)", dropShown);
            }
        }

        TutorCritiqueContext ctx = BuildWhisperContext(ce, run, localPlayer, localSeat, hoveredRow, gmRow, hoveredProb, gmProb, logitGap, hasLogitGap, estDropPct);
        string body = LocalTacticalExplainer.ExplainHover(ctx, tier);

        return new HoverWhisperVerdict
        {
            Tier = tier,
            SurfaceName = ce.Surface == EvalSurface.Combat
                ? (hoveredAct.Verb == Verb.EndTurn ? "CombatEndTurn" : "CombatPlayCard")
                : ce.Surface.ToString(),
            Header = header,
            Body = body,
            CacheKey = $"{(int)ce.Surface}:{ce.BoardSig}:{hoveredRow}:{(int)tier}",
            Context = ctx,
        };
    }

    /// <summary>
    /// Optional off-thread LLM upgrade for Hover Whisper invoked after a ~350 ms hover linger.
    /// Returns <c>null</c> (grounded whisper kept) unless a Custom LLM URL is explicitly configured.
    /// </summary>
    public Task<TutorExplanation?> TryUpgradeHoverAsync(
        TutorCritiqueContext ctx,
        HoverWhisperTier tier,
        CancellationToken ct)
    {
        if (!LocalTacticalExplainer.AreTutorAsyncUpgradesAllowed())
        {
            return Task.FromResult<TutorExplanation?>(null);
        }
        if (_explainer is LocalTacticalExplainer local)
        {
            return local.TryUpgradeHoverAsync(ctx, tier, ct);
        }
        return _explainer.TryUpgradeAsync(ctx, ct);
    }

    private TutorCritiqueContext BuildWhisperContext(
        CachedEval ce,
        RunState run,
        Player localPlayer,
        int localSeat,
        int hoveredRow,
        int gmRow,
        float hoveredProb,
        float gmProb,
        float logitGap,
        bool hasLogitGap,
        float estDropPct)
    {
        LegalAction hoveredAct = ce.Actions[hoveredRow];
        LegalAction gmAct = ce.Actions[gmRow];
        string charEntry = localPlayer.Character?.Id.Entry ?? "IRONCLAD";
        int act = TutorSemanticsPolicy.DisplayActNumber(run.CurrentActIndex);

        switch (ce.Surface)
        {
            case EvalSurface.Combat:
            {
                CombatState? cs = CombatManager.Instance?.DebugOnlyGetState();
                if (cs != null)
                {
                    CardModel? hCard = hoveredAct.Verb == Verb.PlayCard ? hoveredAct.Source.Object as CardModel : null;
                    Creature? hTgt = hoveredAct.Target.Object as Creature;
                    TutorDecisionKind k = hoveredAct.Verb == Verb.EndTurn ? TutorDecisionKind.CombatEndTurn : TutorDecisionKind.CombatPlayCard;
                    return BuildCombatContext(k, run, cs, localPlayer, localSeat, hCard, hTgt, gmAct, hoveredRow, gmRow,
                        hoveredProb, gmProb, logitGap, hasLogitGap, estDropPct, ce.Eval.CalibratedPwin);
                }
                break;
            }
            case EvalSurface.CardReward:
            {
                var opts = ce.CardRewardOptions ?? Array.Empty<CardCreationResult>();
                var alts = ce.CardRewardAlts ?? Array.Empty<CardRewardAlternative>();
                CardModel? hCard = hoveredAct.Verb == Verb.PickOfferCard
                    ? ((hoveredAct.Source.Index >= 0 && hoveredAct.Source.Index < opts.Count) ? opts[hoveredAct.Source.Index].Card : hoveredAct.Source.Object as CardModel)
                    : null;
                CardModel? gCard = gmAct.Verb == Verb.PickOfferCard
                    ? ((gmAct.Source.Index >= 0 && gmAct.Source.Index < opts.Count) ? opts[gmAct.Source.Index].Card : gmAct.Source.Object as CardModel)
                    : null;
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.CardReward,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    HumanActionLabel = FormatCardRewardActionLabel(hoveredAct, opts, alts),
                    GmActionLabel = FormatCardRewardActionLabel(gmAct, opts, alts),
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanCardTitle = hCard?.Title ?? "",
                    HumanCardRarity = hCard?.Rarity.ToString() ?? "",
                    HumanCardType = hCard?.Type.ToString() ?? "",
                    GmCardTitle = gCard?.Title ?? "",
                    GmCardRarity = gCard?.Rarity.ToString() ?? "",
                    GmCardType = gCard?.Type.ToString() ?? "",
                    HumanIsSkip = hoveredAct.Verb == Verb.ChooseOption,
                    GmIsSkip = gmAct.Verb == Verb.ChooseOption,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                };
            }
            case EvalSurface.RestSite:
            {
                var opts = ce.RestOptions ?? Array.Empty<RestSiteOption>();
                RestSiteOption? hOpt = hoveredAct.Source.Index >= 0 && hoveredAct.Source.Index < opts.Count ? opts[hoveredAct.Source.Index] : null;
                RestSiteOption? gOpt = gmAct.Source.Index >= 0 && gmAct.Source.Index < opts.Count ? opts[gmAct.Source.Index] : null;
                string lowestAlly = "";
                float lowestPct = 100f;
                for (int s = 0; s < run.Players.Count; s++)
                {
                    if (s == localSeat) continue;
                    Player a = run.Players[s];
                    if (!a.Creature.IsAlive || a.Creature.MaxHp <= 0) continue;
                    float pct = 100f * a.Creature.CurrentHp / a.Creature.MaxHp;
                    if (pct < lowestPct) { lowestPct = pct; lowestAlly = Config.FormatCharTitle(a.Character?.Id.Entry); }
                }
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.RestSite,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    SquadAvgHpPct = ComputeSquadAvgHpPct(run, localPlayer),
                    HumanActionLabel = hOpt != null ? FormatRestOptionLabel(hOpt, run, hoveredAct.Aux) : "Option",
                    GmActionLabel = gOpt != null ? FormatRestOptionLabel(gOpt, run, gmAct.Aux) : "Option",
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanOptionId = hOpt?.OptionId ?? "",
                    GmOptionId = gOpt?.OptionId ?? "",
                    LowestAllyName = lowestAlly,
                    LowestAllyHpPct = lowestPct,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                };
            }
            case EvalSurface.Event:
            {
                var opts = ce.EventOptions ?? Array.Empty<EventOption>();
                EventOption? hOpt = hoveredAct.Source.Index >= 0 && hoveredAct.Source.Index < opts.Count ? opts[hoveredAct.Source.Index] : null;
                EventOption? gOpt = gmAct.Source.Index >= 0 && gmAct.Source.Index < opts.Count ? opts[gmAct.Source.Index] : null;
                bool willKill = false;
                try { willKill = hOpt?.WillKillPlayer != null && hOpt.WillKillPlayer(localPlayer); } catch { }
                bool isNeow = ce.EventRef?.Id.Entry?.Contains("NEOW", StringComparison.OrdinalIgnoreCase) ?? false;
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Event,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    EventTitle = ce.EventRef != null ? FormatEventTitle(ce.EventRef, isNeow) : "Event",
                    IsNeowEvent = isNeow,
                    HumanActionLabel = hOpt != null ? FormatEventOptionLabel(hOpt, hoveredAct.Source.Index) : "Option",
                    GmActionLabel = gOpt != null ? FormatEventOptionLabel(gOpt, gmAct.Source.Index) : "Option",
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanOptionDesc = hOpt != null ? FormatEventOptionDesc(hOpt) : "",
                    GmOptionDesc = gOpt != null ? FormatEventOptionDesc(gOpt) : "",
                    HumanWillKillPlayer = willKill,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                };
            }
            case EvalSurface.Map:
            {
                MapPoint? hPt = hoveredAct.Source.Object as MapPoint;
                MapPoint? gPt = gmAct.Source.Object as MapPoint;
                PlannedActRoute? hPlan = hPt != null
                    ? MapRoutePlanner.PlanFullActRouteFromNode(run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, hPt)
                    : null;
                PlannedActRoute? gPlan = gPt != null
                    ? MapRoutePlanner.PlanFullActRouteFromNode(run, localSeat, localPlayer.NetId, localPlayer, BotPersonality.Balanced, "Grandmaster", charEntry, gPt)
                    : null;
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Map,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    SquadAvgHpPct = ComputeSquadAvgHpPct(run, localPlayer),
                    HumanActionLabel = hPt != null ? FormatMapPointLabel(hPt) : "Node",
                    GmActionLabel = gPt != null ? FormatMapPointLabel(gPt) : "Node",
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanMapRoomType = hPt != null ? FormatMapRoomType(hPt) : "",
                    GmMapRoomType = gPt != null ? FormatMapRoomType(gPt) : "",
                    HumanRouteSummary = hPlan != null ? FormatRoutePreview(hPlan.Nodes, 3) : "",
                    GmRouteSummary = gPlan != null ? FormatRoutePreview(gPlan.Nodes, 3) : "",
                    GmRouteHasShop = gPlan != null && gPlan.TotalShops > 0,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                };
            }
            case EvalSurface.Shop:
            {
                MerchantEntry? hEntry = hoveredAct.Verb == Verb.ChooseOption ? hoveredAct.Source.Object as MerchantEntry : null;
                MerchantEntry? gEntry = gmAct.Verb == Verb.ChooseOption ? gmAct.Source.Object as MerchantEntry : null;
                bool gmSave = gmAct.Verb == Verb.Proceed || gEntry == null;
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Shop,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    HumanActionLabel = hEntry != null ? TcpBrain.DescribeShopEntry(hEntry) : "Skip / Save Gold",
                    GmActionLabel = gmSave ? "Save Gold" : TcpBrain.DescribeShopEntry(gEntry!),
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanItemCost = hEntry?.Cost ?? 0,
                    GmItemCost = gEntry?.Cost ?? 0,
                    HumanItemCategory = hEntry != null ? FormatShopEntryCategory(hEntry) : "Save Gold",
                    GmItemCategory = gmSave ? "Save Gold" : FormatShopEntryCategory(gEntry!),
                    GmIsSaveGold = gmSave,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                };
            }
            case EvalSurface.Relic:
            {
                var rels = ce.RelicOptions ?? Array.Empty<RelicModel>();
                RelicModel? hRel = hoveredAct.Source.Index >= 0 && hoveredAct.Source.Index < rels.Count ? rels[hoveredAct.Source.Index] : null;
                RelicModel? gRel = gmAct.Source.Index >= 0 && gmAct.Source.Index < rels.Count ? rels[gmAct.Source.Index] : null;
                string hTitle = hRel != null ? FormatRelicLabel(hRel) : "Relic";
                string gTitle = gRel != null ? FormatRelicLabel(gRel) : "Relic";
                return new TutorCritiqueContext
                {
                    Kind = TutorDecisionKind.Relic,
                    Act = act,
                    Floor = run.TotalFloor,
                    Seat = localSeat,
                    CharacterEntry = charEntry,
                    PlayerHp = localPlayer.Creature.CurrentHp,
                    PlayerMaxHp = localPlayer.Creature.MaxHp,
                    PlayerGold = localPlayer.Gold,
                    DeckSize = localPlayer.Deck?.Cards?.Count ?? 0,
                    HumanActionLabel = hTitle,
                    GmActionLabel = gTitle,
                    HumanActionRow = hoveredRow,
                    GmActionRow = gmRow,
                    HumanRelicTitle = hTitle,
                    GmRelicTitle = gTitle,
                    HumanRelicRarity = hRel?.Rarity.ToString() ?? "",
                    GmRelicRarity = gRel?.Rarity.ToString() ?? "",
                    HumanRelicDesc = FormatRelicDesc(hRel),
                    GmRelicDesc = FormatRelicDesc(gRel),
                    IsBossOrChooseRelic = ce.IsChooseRelicOverlay,
                    RelicCount = localPlayer.Relics?.Count ?? 0,
                    HumanProb = hoveredProb,
                    GmProb = gmProb,
                    LogitGap = logitGap,
                    HasLogitGap = hasLogitGap,
                    EstimatedPwinDropPct = estDropPct,
                    CalibratedPwin = ce.Eval.CalibratedPwin,
                };
            }
            case EvalSurface.CardSelect:
            {
                if (ce.CardSelectPrompt != null)
                {
                    return BuildCardSelectContext(
                        isHint: false, run, localPlayer, localSeat, ce.CardSelectPrompt, ce,
                        FormatCardSelectActionLabel(hoveredAct, ce.CardSelectPrompt),
                        FormatCardSelectActionLabel(gmAct, ce.CardSelectPrompt),
                        hoveredRow, gmRow, hoveredProb, gmProb, logitGap, hasLogitGap, estDropPct, gmAct);
                }
                break;
            }
            case EvalSurface.Bundle:
            {
                return BuildBundleContext(
                    isHint: false, run, localPlayer, localSeat, ce,
                    hoveredAct, gmAct, hoveredRow, gmRow, hoveredProb, gmProb, logitGap, hasLogitGap, estDropPct);
            }
        }

        return new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.CombatPlayCard,
            Act = act,
            Floor = run.TotalFloor,
            PlayerHp = localPlayer.Creature.CurrentHp,
            PlayerMaxHp = localPlayer.Creature.MaxHp,
            HumanActionLabel = hoveredAct.Verb.ToString(),
            GmActionLabel = gmAct.Verb.ToString(),
            HumanProb = hoveredProb,
            GmProb = gmProb,
        };
    }

#if !WORKSHOP_BUILD
    internal static event Action<string, string, string, float, float, float, string, string>? TutorGradedForDevApi;

    internal static void ExecuteBypassedForDevApi(Action action) => ExecuteBypassed(action);

    internal static void RefreshBadgesNowForDevApi() => Instance?.SyncTutorMoveBadges();

    private static void ResolveCanonicalTopEval(CachedEval ce, Player? localPlayer, out int topRow, out float topProb)
    {
        List<RankedActionGroup> ranked = RankCachedActions(ce, localPlayer);
        TutorSingleTruthHelper.TrySelectCanonicalTopGroup(
            ranked,
            ce.Eval.TopActionRow,
            ce.Eval.TopActionProb,
            out topRow,
            out topProb);
    }

    private static void ResolveCanonicalRewardsTopEval(
        IReadOnlyList<LegalAction> actions,
        float[] probs,
        out int topRow,
        out float topProb)
    {
        int limit = Math.Min(actions.Count, probs.Length);
        var inputs = new List<ActionGroupInput>(limit);
        for (int i = 0; i < limit; i++)
        {
            float p = probs[i];
            if (!float.IsFinite(p) || p <= 0f) continue;
            string key = AutopilotProbOverlay.BuildCanonicalActionGroupKey(AutopilotDecisionSurface.Reward, actions[i], localPlayer: null);
            inputs.Add(new ActionGroupInput
            {
                RowIndex = i,
                GroupKey = key,
                Probability = p,
                RowScore = p,
            });
        }
        List<RankedActionGroup> ranked = TutorSingleTruthHelper.RankCanonicalActionGroups(isCampfire: false, inputs);
        TutorSingleTruthHelper.TrySelectCanonicalTopGroup(ranked, fallbackRow: -1, fallbackProb: 0f, out topRow, out topProb);
    }

    internal bool TryGetCachedEvalForDevApi(
        out string surfaceName,
        out ulong boardSig,
        out int seat,
        out int floor,
        out int round,
        out IReadOnlyList<LegalAction> actions,
        out float[]? actionProbs,
        out float[]? actionLogits,
        out int topActionRow,
        out float topActionProb,
        out float calibratedPwin,
        out float criticValue)
    {
        bool rewardsActive = TryGetActiveRewardsScreen(out _);
        bool hasValidRewards = _rewardsCachedSig != 0UL
            && _rewardsActions.Count > 0
            && _rewardsProbs != null
            && _rewardsProbs.Length > 0;
        CachedEval? ce = _cached;
        bool hasValidStandard = ce != null && ce.Surface != EvalSurface.None && ce.Actions.Count > 0;

        TutorActiveEvalSource src = TutorSingleTruthHelper.SelectActiveEvalSource(
            rewardsActive,
            hasValidRewards,
            hasValidStandard);

        if (src == TutorActiveEvalSource.Rewards)
        {
            ResolveCanonicalRewardsTopEval(_rewardsActions, _rewardsProbs!, out topActionRow, out topActionProb);
            surfaceName = "Reward";
            boardSig = _rewardsCachedSig;
            seat = _rewardsSeat;
            floor = _rewardsFloor;
            round = 0;
            actions = _rewardsActions;
            actionProbs = _rewardsProbs;
            actionLogits = null;
            calibratedPwin = -1f;
            criticValue = 0f;
            return true;
        }

        if (src == TutorActiveEvalSource.StandardCached && ce != null)
        {
            Player? localPlayer = TryGetLocalHumanContext(out _, out _, out Player lp, out _) ? lp : null;
            ResolveCanonicalTopEval(ce, localPlayer, out topActionRow, out topActionProb);
            surfaceName = ce.Surface.ToString();
            boardSig = ce.BoardSig;
            seat = ce.Seat;
            floor = ce.Floor;
            round = ce.Round;
            actions = ce.Actions;
            actionProbs = ce.Eval.ActionProbs;
            actionLogits = ce.Eval.ActionLogits;
            calibratedPwin = ce.Eval.CalibratedPwin;
            criticValue = ce.Eval.Value;
            return true;
        }
        surfaceName = "None";
        boardSig = 0;
        seat = -1;
        floor = 0;
        round = 0;
        actions = Array.Empty<LegalAction>();
        actionProbs = null;
        actionLogits = null;
        topActionRow = -1;
        topActionProb = 0f;
        calibratedPwin = -1f;
        criticValue = 0f;
        return false;
    }

    private int? _qaForcedHoverActionRow;

    internal bool AllowWhisperAlongsideHintForAudit { get; set; }

    internal void SetQaHoverActionRow(int? actionRow)
    {
        _qaForcedHoverActionRow = actionRow;
        _lastWhisperBoardSig = 0;
        _lastWhisperRow = -1;
        _lastWhisperVerdict = default;
    }

    internal bool HasCachedEvalForQa(out string surfaceName, out int gmActionRow, out int actionCount, out float gmProb, out IReadOnlyList<LegalAction> actions)
    {
        bool rewardsActive = TryGetActiveRewardsScreen(out _);
        bool hasValidRewards = _rewardsCachedSig != 0UL
            && _rewardsActions.Count > 0
            && _rewardsProbs != null
            && _rewardsProbs.Length > 0;
        CachedEval? ce = _cached;
        bool hasValidStandard = ce != null && ce.Surface != EvalSurface.None && ce.Actions.Count > 0;

        TutorActiveEvalSource src = TutorSingleTruthHelper.SelectActiveEvalSource(
            rewardsActive,
            hasValidRewards,
            hasValidStandard);

        if (src == TutorActiveEvalSource.Rewards)
        {
            ResolveCanonicalRewardsTopEval(_rewardsActions, _rewardsProbs!, out gmActionRow, out gmProb);
            surfaceName = "Reward";
            actionCount = _rewardsActions.Count;
            actions = _rewardsActions;
            return true;
        }

        if (src == TutorActiveEvalSource.StandardCached && ce != null)
        {
            Player? localPlayer = TryGetLocalHumanContext(out _, out _, out Player lp, out _) ? lp : null;
            ResolveCanonicalTopEval(ce, localPlayer, out gmActionRow, out gmProb);
            surfaceName = ce.Surface.ToString();
            actionCount = ce.Actions.Count;
            actions = ce.Actions;
            return true;
        }
        surfaceName = "None";
        gmActionRow = -1;
        actionCount = 0;
        gmProb = 0f;
        actions = Array.Empty<LegalAction>();
        return false;
    }

    internal bool TryForcePrecomputeForQa()
    {
        if (!IsTutorEffectivelyEnabled || Entry.IsSmokeTest) return false;
        if (!TryGetLocalHumanContext(out RunManager rm, out RunState run, out Player localPlayer, out int localSeat))
            return false;
        TcpBrain? tcp = _coord.EnsureBrainAwakeForTutor();
        if (tcp == null) return false;
        TryPrecomputeActiveSurface(tcp, rm, run, localPlayer, localSeat);
        return true;
    }

    internal bool HasCachedCombatEvalForQa(out int gmActionRow, out int actionCount, out float gmProb, out IReadOnlyList<LegalAction> actions)
    {
        CachedEval? ce = _cached;
        if (ce != null && ce.Surface == EvalSurface.Combat && ce.Actions.Count > 0)
        {
            // Verify the cached eval matches the CURRENT live board signature (never hand back stale pre-play evals!)
            bool sigMatches = true;
            Player? localPlayer = null;
            if (TryGetLocalHumanContext(out _, out RunState run, out Player lp, out int localSeat))
            {
                localPlayer = lp;
                CombatManager? cm = CombatManager.Instance;
                CombatState? combat = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
                if (combat != null)
                {
                    ulong liveSig = ComputeCombatSig(run, combat, lp);
                    sigMatches = ce.Seat == localSeat && ce.BoardSig == liveSig;
                }
            }
            if (sigMatches)
            {
                ResolveCanonicalTopEval(ce, localPlayer, out gmActionRow, out gmProb);
                actionCount = ce.Actions.Count;
                actions = ce.Actions;
                return true;
            }
        }
        gmActionRow = -1;
        actionCount = 0;
        gmProb = 0f;
        actions = Array.Empty<LegalAction>();
        return false;
    }
#endif
}
