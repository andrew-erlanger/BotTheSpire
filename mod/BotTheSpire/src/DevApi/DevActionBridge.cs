#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.Tutor;
using SpireHost.Driver;

namespace BotTheSpire.DevApi;

public sealed class DevActionCandidate
{
    public DevLegalActionDto Dto { get; init; } = null!;
    public Action<bool> Apply { get; init; } = _ => { };
}

public sealed class DevActionsSnapshot
{
    public ulong FrameSeq { get; init; }
    public string Scene { get; init; } = "None";
    public string Room { get; init; } = "None";
    public string ShapeHash { get; init; } = "";
    public int? GmTopActionIndex { get; init; }
    public float? CalibratedPwin { get; init; }
    public List<DevActionCandidate> Candidates { get; init; } = new List<DevActionCandidate>();
}

public sealed class DevExecuteActionResponse
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public ulong FrameSeq { get; init; }
    public DevLegalActionDto? ExecutedAction { get; init; }
}

/// <summary>
/// Live legal action enumerator and execution bridge across ALL STS2 screens (Combat, CardReward, Reward,
/// Map, Shop, RestSite, Event, CardSelect, Bundle, Treasure, ChooseRelic, CrystalSphere, FTUE).
/// Runs strictly on Godot's main thread and respects Tutor bypass/intercept settings cleanly.
/// </summary>
public static class DevActionBridge
{
    private static readonly string[] CombatOnlyVerbs = { "PlayCard", "EndTurn", "UndoEndTurn" };
    private static readonly string[] ShopOnlyVerbs = { "ShopOpen", "ShopClose" };
    private static EventModel? _architectEmptyEvent;
    private static long _architectEmptySinceMs;
    private static EventModel? _architectProceedClickedEvent;
    private static string _lastEmptyScreenDiagKey = "";

    private static void LogEmptyScreenDiagOnce(string scene, RunState run, RunManager rm, Player lp, bool busy)
    {
        try
        {
            bool mapTravel = NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance) && NMapScreen.Instance.IsTravelEnabled;
            bool mapHasVote = false;
            try { mapHasVote = rm.MapSelectionSynchronizer?.GetVote(lp).HasValue == true; } catch { }
            int mapPts = 0;
            try { mapPts = DevGameStateReader.GetTravelablePoints(run).Count; } catch { }
            bool restChosen = false;
            int restOpts = 0;
            bool restProc = false;
            try
            {
                restChosen = rm.RestSiteSynchronizer?.GetChosenOptionIndex(lp.NetId).HasValue == true;
                restOpts = rm.RestSiteSynchronizer?.GetLocalOptions()?.Count ?? 0;
                restProc = NRestSiteRoom.Instance?.ProceedButton != null && GodotObject.IsInstanceValid(NRestSiteRoom.Instance.ProceedButton) && NRestSiteRoom.Instance.ProceedButton.IsEnabled;
            }
            catch { }
            string key = $"{scene}|f={run.TotalFloor}|busy={busy}|mt={mapTravel}|mv={mapHasVote}|mp={mapPts}|rc={restChosen}|ro={restOpts}|rp={restProc}|cur={run.CurrentMapPoint?.coord}";
            if (string.Equals(key, _lastEmptyScreenDiagKey, StringComparison.Ordinal)) return;
            _lastEmptyScreenDiagKey = key;
            Log.Info($"[DevActionBridge] empty_actions {key} execRunning={rm.ActionExecutor?.IsRunning} qEmpty={rm.ActionQueueSet?.IsEmpty} room={run.CurrentRoom?.GetType().Name} act={run.CurrentActIndex}");
        }
        catch { }
    }

    public static DevActionsSnapshot BuildActionsSnapshot(ulong frameSeq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        string scene = DevGameStateReader.ResolveSceneName(run, rm, isGameOver);
        string room = run?.CurrentRoom?.GetType().Name ?? "None";
        var raw = new List<DevActionCandidate>();

        if (isGameOver)
        {
            NGameOverScreen? go = TryGetGameOverScreen();
            if (go != null)
            {
                int goSeat = 0;
                if (run != null) DevGameStateReader.ResolveLocalPlayer(run, out goSeat);
                EnumerateGameOverActions(go, goSeat, raw);
            }
            var goIndexed = IndexCandidates(raw);
            return new DevActionsSnapshot
            {
                FrameSeq = frameSeq,
                Scene = scene,
                Room = room,
                ShapeHash = ComputeShapeHash(scene, room, goIndexed),
                Candidates = goIndexed,
            };
        }

        if (!inRun || run == null || rm == null)
        {
            return new DevActionsSnapshot
            {
                FrameSeq = frameSeq,
                Scene = scene,
                Room = room,
                ShapeHash = ComputeShapeHash(scene, room, raw),
                Candidates = raw,
            };
        }

        Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out int localSeat);
        if (lp == null)
        {
            return new DevActionsSnapshot
            {
                FrameSeq = frameSeq,
                Scene = scene,
                Room = room,
                ShapeHash = ComputeShapeHash(scene, room, raw),
                Candidates = raw,
            };
        }

        bool busy = (rm.ActionExecutor?.IsRunning ?? false) || (rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty);
        EnumerateScreenActions(run, rm, lp, localSeat, scene, busy, raw);
        if (raw.Count == 0 && (string.Equals(scene, "Map", StringComparison.OrdinalIgnoreCase) || string.Equals(scene, "RestSite", StringComparison.OrdinalIgnoreCase)))
        {
            LogEmptyScreenDiagOnce(scene, run, rm, lp, busy);
        }

        // Sort deterministically & assign stable 0-based indices
        var indexed = IndexCandidates(raw);

        EnrichWithCachedTutorEval(run, localSeat, indexed, out int? gmTopIdx, out float? calPwin);
        string? stateDisc = scene switch
        {
            var s when string.Equals(s, "Event", StringComparison.OrdinalIgnoreCase) =>
                BuildEventShapeDiscriminatorForLiveState(rm, run, indexed),
            var s when string.Equals(s, "CrystalSphere", StringComparison.OrdinalIgnoreCase) =>
                BuildCrystalSphereShapeDiscriminatorForLiveState(),
            var s when string.Equals(s, "Combat", StringComparison.OrdinalIgnoreCase) =>
                BuildCombatShapeDiscriminatorForLiveState(lp),
            _ => null,
        };

        return new DevActionsSnapshot
        {
            FrameSeq = frameSeq,
            Scene = scene,
            Room = room,
            ShapeHash = ComputeShapeHash(scene, room, indexed, stateDisc),
            GmTopActionIndex = gmTopIdx,
            CalibratedPwin = calPwin,
            Candidates = indexed,
        };
    }

    private static List<DevActionCandidate> IndexCandidates(List<DevActionCandidate> raw)
    {
        var indexed = new List<DevActionCandidate>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            DevLegalActionDto old = raw[i].Dto;
            indexed.Add(new DevActionCandidate
            {
                Dto = new DevLegalActionDto
                {
                    Index = i,
                    Verb = old.Verb,
                    Seat = old.Seat,
                    Label = old.Label,
                    Source = old.Source,
                    Target = old.Target,
                    Aux = old.Aux,
                },
                Apply = raw[i].Apply,
            });
        }
        return indexed;
    }

    public static Dictionary<string, object?> BuildActionsPayload(ulong frameSeq)
    {
        DevActionsSnapshot snap = BuildActionsSnapshot(frameSeq);
        return new Dictionary<string, object?>
        {
            ["frame_seq"] = snap.FrameSeq,
            ["scene"] = snap.Scene,
            ["room"] = snap.Room,
            ["shape_hash"] = snap.ShapeHash,
            ["count"] = snap.Candidates.Count,
            ["gm_top_action_index"] = snap.GmTopActionIndex,
            ["calibrated_pwin"] = snap.CalibratedPwin.HasValue && float.IsFinite(snap.CalibratedPwin.Value)
                ? MathF.Round(snap.CalibratedPwin.Value, 4)
                : (float?)null,
            ["actions"] = snap.Candidates.Select(c => c.Dto).ToList(),
        };
    }

    public static DevExecuteActionResponse Execute(
        DevExecuteActionRequest req,
        ulong frameSeq,
        string? ifMatchHeader = null)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        bool onGameOverScreen = isGameOver && TryGetGameOverScreen() != null;
        if (!onGameOverScreen && (!inRun || run == null || rm == null))
        {
            return Err(409, DevApiErrorCodes.NotInRun, "No active non-finished run.", frameSeq);
        }

        bool changingRooms = !onGameOverScreen && rm != null && DevGameStateReader.IsRunChangingRooms(rm);
        bool execBusy = !onGameOverScreen
            && rm != null
            && ((rm.ActionExecutor?.IsRunning ?? false) || (rm.ActionQueueSet != null && !rm.ActionQueueSet.IsEmpty) || changingRooms);
        if (execBusy && !DevLifecycleAndTelemetryHelper.ShouldAllowActionWhileExecutorBusy(HasActiveChoicePrompt(), changingRooms))
        {
            return Err(409, DevApiErrorCodes.AnimationBusy, "Game action queue or room transition is currently busy.", frameSeq);
        }

        DevActionsSnapshot snap = BuildActionsSnapshot(frameSeq);
        string etag = $"\"{snap.ShapeHash}\"";
        if (!DevApiRouter.IfMatchSatisfied(ifMatchHeader, etag))
        {
            return Err(412, DevApiErrorCodes.StaleFrame, $"If-Match '{ifMatchHeader}' does not match current action shape '{snap.ShapeHash}'.", frameSeq);
        }

        var dtos = snap.Candidates.Select(c => c.Dto).ToList();
        DevActionMatchResult match = DevActionSelector.Match(req, dtos, frameSeq, snap.ShapeHash);
        if (!match.Ok)
        {
            string code = match.ErrorCode ?? DevApiErrorCodes.ActionNotLegal;
            string verb = (req.Verb ?? "").Trim();
            if (code == DevApiErrorCodes.ActionNotLegal && !string.IsNullOrEmpty(verb))
            {
                if (CombatOnlyVerbs.Contains(verb, StringComparer.OrdinalIgnoreCase) && !string.Equals(snap.Scene, "Combat", StringComparison.OrdinalIgnoreCase))
                {
                    code = DevApiErrorCodes.WrongRoom;
                }
                else if (ShopOnlyVerbs.Contains(verb, StringComparer.OrdinalIgnoreCase) && !string.Equals(snap.Scene, "Shop", StringComparison.OrdinalIgnoreCase))
                {
                    code = DevApiErrorCodes.WrongRoom;
                }
                else if (string.Equals(verb, "Travel", StringComparison.OrdinalIgnoreCase) && !string.Equals(snap.Scene, "Map", StringComparison.OrdinalIgnoreCase))
                {
                    code = DevApiErrorCodes.WrongRoom;
                }
            }
            int status = code == DevApiErrorCodes.InvalidArgument ? 400 : 409;
            return Err(status, code, match.ErrorMessage ?? "Action could not be matched.", frameSeq);
        }

        DevActionCandidate chosen = snap.Candidates[match.MatchedIndex];
        try
        {
            if (req.BypassTutor)
            {
                TutorWhatIfController.ExecuteBypassedForDevApi(() => chosen.Apply(true));
            }
            else
            {
                chosen.Apply(false);
            }
        }
        catch (Exception ex)
        {
            return Err(409, DevApiErrorCodes.ActionNotLegal, $"Execution failed: {ex.GetType().Name}: {ex.Message}", frameSeq);
        }

        return new DevExecuteActionResponse
        {
            Ok = true,
            HttpStatus = 200,
            FrameSeq = frameSeq,
            ExecutedAction = chosen.Dto,
        };
    }

    private static bool HasActiveChoicePrompt()
    {
        try
        {
            if (NModalContainer.Instance != null
                && GodotObject.IsInstanceValid(NModalContainer.Instance)
                && NModalContainer.Instance.OpenModal is NFtue ftue
                && GodotObject.IsInstanceValid(ftue)
                && !ftue.IsQueuedForDeletion())
            {
                return true;
            }

            IOverlayScreen? top = (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.ScreenCount > 0)
                ? NOverlayStack.Instance.Peek()
                : null;
            if (top is NChooseARelicSelection rs && GodotObject.IsInstanceValid(rs)
                && rs._completionSource != null && !rs._completionSource.Task.IsCompleted) return true;
            if (top is NCardRewardSelectionScreen crs && GodotObject.IsInstanceValid(crs)
                && crs._completionSource != null && !crs._completionSource.Task.IsCompleted) return true;
            if (top is NChooseABundleSelectionScreen bs && GodotObject.IsInstanceValid(bs)
                && bs._completionSource != null && !bs._completionSource.Task.IsCompleted) return true;
            if (top is NChooseACardSelectionScreen ccs && GodotObject.IsInstanceValid(ccs)
                && ccs._completionSource != null && !ccs._completionSource.Task.IsCompleted) return true;
            if (top is NCardGridSelectionScreen gs && GodotObject.IsInstanceValid(gs)
                && gs._completionSource != null && !gs._completionSource.Task.IsCompleted) return true;

            if (NPlayerHand.Instance != null && GodotObject.IsInstanceValid(NPlayerHand.Instance) && NPlayerHand.Instance.IsInCardSelection)
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void EnumerateScreenActions(
        RunState run,
        RunManager rm,
        Player lp,
        int localSeat,
        string scene,
        bool busy,
        List<DevActionCandidate> outList)
    {
        // Interactive choice overlays/modals (sections 0–4) run INSIDE ActionExecutor.IsRunning == true
        // (e.g. teammate's Colorless Potion awaiting NChooseACardSelectionScreen). Enumerate them even
        // when `busy` is true, and defer the `busy` gate until after section 4 to avoid deadlocks.

        // 0. Blocking FTUE modal (if active)
        if (NModalContainer.Instance != null
            && GodotObject.IsInstanceValid(NModalContainer.Instance)
            && NModalContainer.Instance.OpenModal is NFtue ftue
            && GodotObject.IsInstanceValid(ftue)
            && !ftue.IsQueuedForDeletion())
        {
            NFtue ftueCap = ftue;
            AddSimple(outList, "Proceed", localSeat, $"Dismiss FTUE ({ftue.GetType().Name})", RefKind.None, 0,
                _ => ftueCap.CloseFtue());
            return;
        }

        IOverlayScreen? topOverlay = null;
        try
        {
            if (NOverlayStack.Instance != null && GodotObject.IsInstanceValid(NOverlayStack.Instance) && NOverlayStack.Instance.ScreenCount > 0)
            {
                topOverlay = NOverlayStack.Instance.Peek();
            }
        }
        catch { }

        // 1. Choose-A-Relic overlay
        if (topOverlay is NChooseARelicSelection relicScreen && GodotObject.IsInstanceValid(relicScreen)
            && relicScreen._completionSource != null && !relicScreen._completionSource.Task.IsCompleted)
        {
            IReadOnlyList<RelicModel> relics = relicScreen._relics ?? Array.Empty<RelicModel>();
            for (int i = 0; i < relics.Count; i++)
            {
                RelicModel rel = relics[i];
                string title = DevGameStateReader.SafeLoc(() => rel.Title.GetFormattedText(), rel.Id.Entry);
                int idxCap = i;
                NChooseARelicSelection scrCap = relicScreen;
                RelicModel relCap = rel;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "ChooseOption",
                        Seat = localSeat,
                        Label = $"Pick Relic: {title}",
                        Source = new DevActionRefDto { Kind = "Relic", Index = idxCap, Id = rel.Id.Entry, Title = title },
                    },
                    Apply = _ =>
                    {
                        NRelicBasicHolder? h = FindRelicHolder(scrCap, relCap);
                        if (h != null && GodotObject.IsInstanceValid(scrCap) && GodotObject.IsInstanceValid(h))
                        {
                            scrCap.SelectHolder(h);
                        }
                    },
                });
            }
            if (relicScreen._skipButton != null && GodotObject.IsInstanceValid(relicScreen._skipButton) && relicScreen._skipButton.IsVisibleInTree() && relicScreen._skipButton.IsEnabled)
            {
                NChooseARelicSelection scrCap = relicScreen;
                AddSimple(outList, "Skip", localSeat, "Skip Relic Choice", RefKind.None, 0, _ => scrCap.OnSkipButtonReleased(null!));
            }
            return;
        }

        // 2. CardReward screen
        if (topOverlay is NCardRewardSelectionScreen crScreen && GodotObject.IsInstanceValid(crScreen)
            && crScreen._completionSource != null && !crScreen._completionSource.Task.IsCompleted)
        {
            IReadOnlyList<CardCreationResult> opts = crScreen._options ?? Array.Empty<CardCreationResult>();
            IReadOnlyList<CardRewardAlternative> alts = crScreen._extraOptions ?? Array.Empty<CardRewardAlternative>();
            for (int i = 0; i < opts.Count; i++)
            {
                CardModel card = opts[i].Card;
                if (card == null) continue;
                NCardRewardSelectionScreen scrCap = crScreen;
                CardModel cardCap = card;
                int idxCap = i;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "PickOfferCard",
                        Seat = localSeat,
                        Label = $"Pick {card.Title}",
                        Source = new DevActionRefDto { Kind = "Card", Index = idxCap, Id = card.Id.Entry, Title = card.Title },
                    },
                    Apply = _ =>
                    {
                        NCardHolder? h = scrCap.GetCardHolder(cardCap);
                        if (h != null && GodotObject.IsInstanceValid(h)) scrCap.SelectCard(h);
                    },
                });
            }
            for (int a = 0; a < alts.Count; a++)
            {
                CardRewardAlternative alt = alts[a];
                NCardRewardSelectionScreen scrCap = crScreen;
                int altCap = a;
                string altTitle = DevGameStateReader.SafeLoc(() => alt.Title.GetFormattedText(), alt.OptionId);
                string verb = alt.OptionId.Contains("SKIP", StringComparison.OrdinalIgnoreCase) ? "Skip" : "ChooseOption";
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = verb,
                        Seat = localSeat,
                        Label = altTitle,
                        Source = new DevActionRefDto { Kind = "CardRewardAlt", Index = altCap, Id = alt.OptionId, Title = altTitle },
                    },
                    Apply = _ => scrCap.OnAlternateRewardSelected(altCap),
                });
            }
            return;
        }

        // 3. Bundle screen
        if (topOverlay is NChooseABundleSelectionScreen bundleScreen && GodotObject.IsInstanceValid(bundleScreen)
            && bundleScreen._completionSource != null && !bundleScreen._completionSource.Task.IsCompleted)
        {
            NChooseABundleSelectionScreen bScr = bundleScreen;
            if (bScr._bundlePreviewContainer != null && GodotObject.IsInstanceValid(bScr._bundlePreviewContainer) && bScr._bundlePreviewContainer.Visible)
            {
                if (bScr._previewConfirmButton != null && GodotObject.IsInstanceValid(bScr._previewConfirmButton) && bScr._previewConfirmButton.IsEnabled)
                {
                    AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Bundle", RefKind.None, 0, _ => bScr.ConfirmSelection(bScr._previewConfirmButton));
                }
                if (bScr._previewCancelButton != null && GodotObject.IsInstanceValid(bScr._previewCancelButton) && bScr._previewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Back to Bundles", RefKind.None, 0, _ => bScr.CancelSelection(bScr._previewCancelButton));
                }
                return;
            }
            IReadOnlyList<IReadOnlyList<CardModel>> bundles = bScr._bundles ?? Array.Empty<IReadOnlyList<CardModel>>();
            for (int i = 0; i < bundles.Count; i++)
            {
                IReadOnlyList<CardModel> b = bundles[i];
                string lbl = $"Bundle #{i + 1}: {string.Join(", ", b.Select(c => c.Title))}";
                int idxCap = i;
                IReadOnlyList<CardModel> bundleCap = b;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "ChooseOption",
                        Seat = localSeat,
                        Label = lbl,
                        Source = new DevActionRefDto { Kind = "Bundle", Index = idxCap, Title = lbl },
                    },
                    Apply = _ => ClickBundleHolder(bScr, bundleCap, idxCap),
                });
            }
#if !STS2_V0111
            if (bScr._canSkip)
            {
                AddSimple(outList, "Skip", localSeat, "Skip Bundles", RefKind.None, 0, _ => bScr.OnSkipButtonReleased(null!));
            }
#endif
            return;
        }

        // 4. Card Selection (ChooseACard / Grid screens / Hand card selection)
        BotSelectionPrompt? prompt = BotSelectionCapture.PeekActiveLocalPrompt(lp);
        if (topOverlay is NChooseACardSelectionScreen chooseCard && GodotObject.IsInstanceValid(chooseCard)
            && chooseCard._completionSource != null && !chooseCard._completionSource.Task.IsCompleted)
        {
            NChooseACardSelectionScreen scrCap = chooseCard;
            IReadOnlyList<CardModel> cards = chooseCard._cards ?? Array.Empty<CardModel>();
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                int idxCap = i;
                CardModel cCap = c;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "SelectCard",
                        Seat = localSeat,
                        Label = $"Select {c.Title}",
                        Source = new DevActionRefDto { Kind = "Card", Index = idxCap, Id = c.Id.Entry, Title = c.Title },
                    },
                    Apply = _ =>
                    {
                        NCardHolder? h = FindCardHolderInChooseScreen(scrCap, cCap);
                        if (h != null && GodotObject.IsInstanceValid(h)) scrCap.SelectHolder(h);
                    },
                });
            }
            if (chooseCard._canSkip)
            {
                AddSimple(outList, "Skip", localSeat, "Skip Card Selection", RefKind.None, 0, _ => scrCap.OnSkipButtonReleased(null!));
            }
            return;
        }
        if (topOverlay is NCardGridSelectionScreen gridScreen && GodotObject.IsInstanceValid(gridScreen)
            && gridScreen._completionSource != null && !gridScreen._completionSource.Task.IsCompleted)
        {
            EnumerateGridCardSelectionActions(gridScreen, prompt, localSeat, outList);
            return;
        }
        if (NPlayerHand.Instance != null && GodotObject.IsInstanceValid(NPlayerHand.Instance) && NPlayerHand.Instance.IsInCardSelection)
        {
            EnumerateHandSelectionActions(NPlayerHand.Instance, localSeat, outList);
            return;
        }

        // Non-choice actions (Crystal Sphere, Rewards, Map Travel, Combat plays, Shop, RestSite, Event)
        // must still wait until ActionExecutor and ActionQueueSet are idle.
        if (busy) return;

        // 5. Crystal Sphere Minigame
        if (topOverlay is NCrystalSphereScreen crystal && GodotObject.IsInstanceValid(crystal))
        {
            EnumerateCrystalSphereActions(crystal, localSeat, outList);
            return;
        }

        // 6. Rewards screen (when open and not already proceeded behind map)
        if (topOverlay is NRewardsScreen rs && GodotObject.IsInstanceValid(rs) && !(rs._isTerminal && DevGameStateReader.IsMapOpenNow()))
        {
            EnumerateRewardsScreenActions(rm, rs, lp, localSeat, outList);
            return;
        }

        // 7. Open Map Screen -> Travel
        if (DevGameStateReader.IsMapOpenNow())
        {
            List<MapPoint> pts = DevGameStateReader.GetTravelablePoints(run);
            if (NMapScreen.Instance != null && GodotObject.IsInstanceValid(NMapScreen.Instance)
                && (NMapScreen.Instance.IsTravelEnabled || !rm.MapSelectionSynchronizer.GetVote(lp).HasValue))
            {
                foreach (MapPoint pt in pts)
                {
                    MapCoord tc = pt.coord;
                    int ord = tc.row * 64 + tc.col;
                    string ptType = pt.PointType.ToString();
                    outList.Add(new DevActionCandidate
                    {
                        Dto = new DevLegalActionDto
                        {
                            Verb = "Travel",
                            Seat = localSeat,
                            Label = $"Travel ({tc.row},{tc.col}) {ptType}",
                            Source = new DevActionRefDto
                            {
                                Kind = "MapPoint",
                                Index = ord,
                                Id = ptType,
                                Row = tc.row,
                                Col = tc.col,
                            },
                        },
                        Apply = _ => CastLocalMapVote(rm, run, lp, tc),
                    });
                }
            }
            if (outList.Count > 0) return;
        }

        // 8. Combat
        CombatManager? cm = CombatManager.Instance;
        if (cm != null && cm.IsInProgress)
        {
            CombatState? cs = cm.DebugOnlyGetState();
            if (cs != null && cs.CurrentSide == CombatSide.Player && lp.Creature.IsAlive)
            {
                EnumerateCombatActions(rm, cm, cs, lp, localSeat, outList);
            }
            return;
        }

        // 9. Act Boss -> Next Act Proceed (strictly gated so Map / Rewards / Victory / already-triggered act transitions never loop)
        if (run.CurrentRoom is CombatRoom { RoomType: RoomType.Boss } && rm.ActChangeSynchronizer is { } actSync)
        {
            bool localReady = actSync._readyPlayers != null
                && localSeat >= 0
                && localSeat < actSync._readyPlayers.Count
                && actSync._readyPlayers[localSeat];
            bool hasRewardsOverlay = topOverlay is NRewardsScreen;
            if (DevLifecycleAndTelemetryHelper.ShouldExposeBossActChangeProceed(
                isBossCombatRoom: true,
                isVictoryRoom: run.CurrentRoom.IsVictoryRoom,
                isMapOpen: DevGameStateReader.IsMapOpenNow(),
                isCombatInProgress: cm != null && cm.IsInProgress,
                hasRewardsOverlay: hasRewardsOverlay,
                currentActIndex: run.CurrentActIndex,
                lastTransitioningActIndex: actSync._lastTransitioningActIndex,
                localPlayerReady: localReady))
            {
                AddSimple(outList, "Proceed", localSeat, "Proceed to Next Act", RefKind.None, 0, bypass => actSync.SetLocalPlayerReady());
                return;
            }
        }

        // 10. Shop (MerchantRoom)
        if (run.CurrentRoom is MerchantRoom)
        {
            EnumerateShopActions(rm, lp, localSeat, outList);
            return;
        }

        // 11. Rest Site
        if (run.CurrentRoom is RestSiteRoom)
        {
            EnumerateRestSiteActions(rm, run, lp, localSeat, outList);
            return;
        }

        // 12. Event Room
        if (run.CurrentRoom is EventRoom)
        {
            EnumerateEventActions(rm, run, lp, localSeat, outList);
            return;
        }

        // 13. Treasure Room
        if (run.CurrentRoom is TreasureRoom)
        {
            EnumerateTreasureActions(rm, lp, localSeat, outList);
            return;
        }
    }

    private static void EnumerateCombatActions(
        RunManager rm,
        CombatManager cm,
        CombatState cs,
        Player lp,
        int localSeat,
        List<DevActionCandidate> outList)
    {
        if (cm.IsPlayerReadyToEndTurn(lp))
        {
            int roundCap = cs.RoundNumber;
            AddSimple(outList, "UndoEndTurn", localSeat, "Undo End Turn", RefKind.None, 0,
                _ => rm.ActionQueueSynchronizer.RequestEnqueue(new UndoEndPlayerTurnAction(lp, roundCap)));
            return;
        }

        if (rm.ActionQueueSynchronizer?.CombatState != ActionSynchronizerCombatState.PlayPhase) return;

        PlayerCombatState? pcs = lp.PlayerCombatState;
        var creatures = cs.Creatures;
        var enemyOrdinalToSlot = new Dictionary<int, int>();
        int slotCounter = 0;
        for (int cIdx = 0; cIdx < creatures.Count; cIdx++)
        {
            Creature c = creatures[cIdx];
            if (DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(c.IsPlayer, c.IsPet, c.IsEnemy))
                enemyOrdinalToSlot[cIdx] = slotCounter++;
        }

        if (pcs?.Hand?.Cards != null)
        {
            var hand = pcs.Hand.Cards;
            for (int hIdx = 0; hIdx < hand.Count; hIdx++)
            {
                CardModel card = hand[hIdx];
                if (card == null) continue;
                bool needsCreatureTarget = card.TargetType == TargetType.AnyEnemy || card.TargetType == TargetType.AnyAlly;
                if (needsCreatureTarget)
                {
                    for (int cIdx = 0; cIdx < creatures.Count; cIdx++)
                    {
                        Creature tgt = creatures[cIdx];
                        if (!tgt.IsAlive) continue;
                        if (card.TargetType == TargetType.AnyEnemy && !DevLifecycleAndTelemetryHelper.ShouldIncludeCombatEnemy(tgt.IsPlayer, tgt.IsPet, tgt.IsEnemy)) continue;
                        if (card.TargetType == TargetType.AnyAlly && !tgt.IsPlayer) continue;
                        if (!card.CanPlayTargeting(tgt)) continue;

                        int cardIdxCap = hIdx;
                        CardModel cardCap = card;
                        Creature tgtCap = tgt;
                        string tgtName = string.IsNullOrEmpty(tgt.Name) ? (tgt.Monster?.Id.Entry ?? "Target") : tgt.Name;
                        int? enemySlot = enemyOrdinalToSlot.TryGetValue(cIdx, out int es) ? es : null;
                        outList.Add(new DevActionCandidate
                        {
                            Dto = new DevLegalActionDto
                            {
                                Verb = "PlayCard",
                                Seat = localSeat,
                                Label = $"Play {card.Title} -> {tgtName}",
                                Source = new DevActionRefDto { Kind = "Card", Index = cardIdxCap, Id = card.Id.Entry, Title = card.Title },
                                Target = new DevActionRefDto
                                {
                                    Kind = "Creature",
                                    Index = cIdx,
                                    Slot = enemySlot,
                                    CombatId = tgt.CombatId,
                                    Name = tgtName,
                                },
                            },
                            Apply = _ => cardCap.TryManualPlay(tgtCap),
                        });
                    }
                }
                else if (card.CanPlayTargeting(null))
                {
                    int cardIdxCap = hIdx;
                    CardModel cardCap = card;
                    outList.Add(new DevActionCandidate
                    {
                        Dto = new DevLegalActionDto
                        {
                            Verb = "PlayCard",
                            Seat = localSeat,
                            Label = $"Play {card.Title}",
                            Source = new DevActionRefDto { Kind = "Card", Index = cardIdxCap, Id = card.Id.Entry, Title = card.Title },
                        },
                        Apply = _ => cardCap.TryManualPlay(null),
                    });
                }
            }
        }

        bool potionLocked = false;
#if !STS2_V0111
        potionLocked = rm.IsPotionUseLocked;
#endif
        if (!potionLocked && lp.CanUseOrRemovePotions)
        {
            for (int pSlot = 0; pSlot < lp.PotionSlots.Count; pSlot++)
            {
                PotionModel? pot = lp.PotionSlots[pSlot];
                if (pot == null || pot.IsQueued || !pot.PassesCustomUsabilityCheck) continue;
                string potTitle = DevGameStateReader.SafeLoc(() => pot.Title.GetFormattedText(), pot.Id.Entry);
                bool canCombat = pot.Usage == PotionUsage.CombatOnly || pot.Usage == PotionUsage.AnyTime;
                if (canCombat)
                {
                    bool targeted = pot.TargetType == TargetType.AnyEnemy || pot.TargetType == TargetType.AnyPlayer || pot.TargetType == TargetType.AnyAlly;
                    if (targeted)
                    {
                        for (int cIdx = 0; cIdx < creatures.Count; cIdx++)
                        {
                            Creature tgt = creatures[cIdx];
                            if (!tgt.IsAlive || !pot.IsValidTarget(tgt)) continue;
                            int slotCap = pSlot;
                            PotionModel potCap = pot;
                            Creature tgtCap = tgt;
                            string tgtName = string.IsNullOrEmpty(tgt.Name) ? (tgt.Monster?.Id.Entry ?? "Target") : tgt.Name;
                            int? enemySlot = enemyOrdinalToSlot.TryGetValue(cIdx, out int es) ? es : null;
                            outList.Add(new DevActionCandidate
                            {
                                Dto = new DevLegalActionDto
                                {
                                    Verb = "UsePotion",
                                    Seat = localSeat,
                                    Label = $"Use {potTitle} -> {tgtName}",
                                    Source = new DevActionRefDto { Kind = "PotionSlot", Index = slotCap, Slot = slotCap, Id = pot.Id.Entry, Title = potTitle },
                                    Target = new DevActionRefDto { Kind = "Creature", Index = cIdx, Slot = enemySlot, CombatId = tgt.CombatId, Name = tgtName },
                                },
                                Apply = _ => rm.ActionQueueSynchronizer.RequestEnqueue(new UsePotionAction(potCap, tgtCap, isCombatInProgress: true)),
                            });
                        }
                    }
                    else
                    {
                        int slotCap = pSlot;
                        PotionModel potCap = pot;
                        Creature? selfTgt = pot.IsValidTarget(lp.Creature) ? lp.Creature : null;
                        outList.Add(new DevActionCandidate
                        {
                            Dto = new DevLegalActionDto
                            {
                                Verb = "UsePotion",
                                Seat = localSeat,
                                Label = $"Use {potTitle}",
                                Source = new DevActionRefDto { Kind = "PotionSlot", Index = slotCap, Slot = slotCap, Id = pot.Id.Entry, Title = potTitle },
                            },
                            Apply = _ => rm.ActionQueueSynchronizer.RequestEnqueue(new UsePotionAction(potCap, selfTgt, isCombatInProgress: true)),
                        });
                    }
                }

                int dSlotCap = pSlot;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "DiscardPotion",
                        Seat = localSeat,
                        Label = $"Discard {potTitle}",
                        Source = new DevActionRefDto { Kind = "PotionSlot", Index = dSlotCap, Slot = dSlotCap, Id = pot.Id.Entry, Title = potTitle },
                    },
                    Apply = _ => rm.ActionQueueSynchronizer.RequestEnqueue(new DiscardPotionGameAction(lp, (uint)dSlotCap, isCombatInProgress: true)),
                });
            }
        }

        int roundNumber = cs.RoundNumber;
        AddSimple(outList, "EndTurn", localSeat, "End Turn", RefKind.None, 0, _ =>
        {
            NEndTurnButton? btn = NCombatRoom.Instance?.Ui?.EndTurnButton;
            if (btn != null && GodotObject.IsInstanceValid(btn))
            {
                btn.CallReleaseLogic();
            }
            else
            {
                rm.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(lp, roundNumber));
            }
        });
    }

    private static void EnumerateGridCardSelectionActions(
        NCardGridSelectionScreen grid,
        BotSelectionPrompt? prompt,
        int localSeat,
        List<DevActionCandidate> outList)
    {
        if (grid is NDeckUpgradeSelectScreen upg)
        {
            if (upg._upgradeSinglePreviewContainer != null && upg._upgradeSinglePreviewContainer.Visible
                && upg._singlePreviewConfirmButton != null && upg._singlePreviewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Upgrade", RefKind.None, 0, _ => upg._singlePreviewConfirmButton.ForceClick());
                if (upg._singlePreviewCancelButton != null && upg._singlePreviewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Cancel Upgrade Preview", RefKind.None, 0, _ => upg._singlePreviewCancelButton.ForceClick());
                }
                return;
            }
            if (upg._upgradeMultiPreviewContainer != null && upg._upgradeMultiPreviewContainer.Visible
                && upg._multiPreviewConfirmButton != null && upg._multiPreviewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Upgrades", RefKind.None, 0, _ => upg._multiPreviewConfirmButton.ForceClick());
                if (upg._multiPreviewCancelButton != null && upg._multiPreviewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Cancel Upgrades Preview", RefKind.None, 0, _ => upg._multiPreviewCancelButton.ForceClick());
                }
                return;
            }
        }
        else if (grid is NDeckTransformSelectScreen tr)
        {
            if (tr._previewContainer != null && tr._previewContainer.Visible
                && tr._previewConfirmButton != null && tr._previewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Transform", RefKind.None, 0, _ => tr._previewConfirmButton.ForceClick());
                if (tr._previewCancelButton != null && tr._previewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Cancel Transform Preview", RefKind.None, 0, _ => tr._previewCancelButton.ForceClick());
                }
                return;
            }
            if (tr._confirmButton != null && tr._confirmButton.Visible && tr._confirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Preview/Confirm Selection", RefKind.None, 0, _ => tr._confirmButton.ForceClick());
            }
        }
        else if (grid is NDeckCardSelectScreen dcs)
        {
            if (dcs._previewContainer != null && dcs._previewContainer.Visible
                && dcs._previewConfirmButton != null && dcs._previewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Card Selection", RefKind.None, 0, _ => dcs._previewConfirmButton.ForceClick());
                if (dcs._previewCancelButton != null && dcs._previewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Cancel Selection Preview", RefKind.None, 0, _ => dcs._previewCancelButton.ForceClick());
                }
                return;
            }
            if (dcs._confirmButton != null && dcs._confirmButton.Visible && dcs._confirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Card Selection", RefKind.None, 0, _ => dcs._confirmButton.ForceClick());
            }
        }
        else if (grid is NDeckEnchantSelectScreen es)
        {
            if (es._enchantSinglePreviewContainer != null && es._enchantSinglePreviewContainer.Visible
                && es._singlePreviewConfirmButton != null && es._singlePreviewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Enchant", RefKind.None, 0, _ => es._singlePreviewConfirmButton.ForceClick());
                if (es._singlePreviewCancelButton != null && es._singlePreviewCancelButton.IsEnabled)
                {
                    AddSimple(outList, "Cancel", localSeat, "Cancel Enchant Preview", RefKind.None, 0, _ => es._singlePreviewCancelButton.ForceClick());
                }
                return;
            }
            if (es._enchantMultiPreviewContainer != null && es._enchantMultiPreviewContainer.Visible
                && es._multiPreviewConfirmButton != null && es._multiPreviewConfirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Enchants", RefKind.None, 0, _ => es._multiPreviewConfirmButton.ForceClick());
                return;
            }
            if (es._confirmButton != null && es._confirmButton.Visible && es._confirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Enchant Selection", RefKind.None, 0, _ => es._confirmButton.ForceClick());
            }
        }
        else if (grid is NSimpleCardSelectScreen simple)
        {
            if (simple._confirmButton != null && simple._confirmButton.Visible && simple._confirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Card Selection", RefKind.None, 0, _ => simple._confirmButton.ForceClick());
            }
        }
        else if (grid is NCombatPileCardSelectScreen cps)
        {
            if (cps._confirmButton != null && cps._confirmButton.Visible && cps._confirmButton.IsEnabled)
            {
                AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Pile Selection", RefKind.None, 0, _ => cps._confirmButton.ForceClick());
            }
        }

        HashSet<CardModel>? selectedCards = grid switch
        {
            NDeckUpgradeSelectScreen u => u._selectedCards,
            NDeckTransformSelectScreen t => t._selectedCards,
            NDeckCardSelectScreen d => d._selectedCards,
            NDeckEnchantSelectScreen e => e._selectedCards,
            NSimpleCardSelectScreen s => s._selectedCards,
            NCombatPileCardSelectScreen cp => cp._selectedCards,
            _ => null,
        };
        int maxSelect = grid switch
        {
            NDeckUpgradeSelectScreen u => u._prefs.MaxSelect,
            NDeckTransformSelectScreen t => t._prefs.MaxSelect,
            NDeckCardSelectScreen d => d._prefs.MaxSelect,
            NDeckEnchantSelectScreen e => e._prefs.MaxSelect,
            NSimpleCardSelectScreen s => s._prefs.MaxSelect,
            NCombatPileCardSelectScreen cp => cp._prefs.MaxSelect,
            _ => 0,
        };
        int selectedCount = selectedCards?.Count ?? 0;

        IReadOnlyList<CardModel> cards = grid._cards ?? Array.Empty<CardModel>();
        if (cards.Count == 0 && grid is NCombatPileCardSelectScreen pileScreen)
        {
            var pileCards = pileScreen._pile?.Cards;
            if (pileCards != null && pileCards.Count > 0)
            {
                var filter = pileScreen._filter;
                cards = filter != null ? pileCards.Where(filter).ToList() : pileCards.ToList();
            }
        }
        if (cards.Count == 0 && prompt != null)
        {
            cards = BotSelectionCapture.RebuildCandidates(prompt);
        }
        for (int i = 0; i < cards.Count; i++)
        {
            CardModel c = cards[i];
            if (c == null) continue;
            bool alreadySelected = selectedCards != null && selectedCards.Contains(c);
            if (!DevLifecycleAndTelemetryHelper.ShouldIncludeGridSelectCard(alreadySelected, selectedCount, maxSelect))
            {
                continue;
            }
            int idxCap = i;
            CardModel cCap = c;
            NCardGridSelectionScreen gridCap = grid;
            outList.Add(new DevActionCandidate
            {
                Dto = new DevLegalActionDto
                {
                    Verb = "SelectCard",
                    Seat = localSeat,
                    Label = $"Click {c.Title}",
                    Source = new DevActionRefDto { Kind = "Card", Index = idxCap, Id = c.Id.Entry, Title = c.Title },
                },
                Apply = _ => gridCap.OnCardClicked(cCap),
            });
        }

        NBackButton? closeBtn = grid switch
        {
            NDeckUpgradeSelectScreen u => u._closeButton,
            NDeckTransformSelectScreen t => t._closeButton,
            NDeckCardSelectScreen d => d._closeButton,
            NDeckEnchantSelectScreen e => e._closeButton,
            _ => null,
        };
        if (closeBtn != null && GodotObject.IsInstanceValid(closeBtn) && closeBtn.Visible && closeBtn.IsEnabled)
        {
            NBackButton closeCap = closeBtn;
            AddSimple(outList, "Cancel", localSeat, "Cancel Selection", RefKind.None, 0, _ => closeCap.ForceClick());
        }
    }

    private static void EnumerateHandSelectionActions(NPlayerHand hand, int localSeat, List<DevActionCandidate> outList)
    {
        if (hand._selectModeConfirmButton != null && GodotObject.IsInstanceValid(hand._selectModeConfirmButton)
            && hand._selectModeConfirmButton.Visible && hand._selectModeConfirmButton.IsEnabled)
        {
            AddSimple(outList, "ConfirmSelection", localSeat, "Confirm Hand Selection", RefKind.None, 0,
                _ => hand.OnSelectModeConfirmButtonPressed(hand._selectModeConfirmButton));
        }

        IReadOnlyList<NHandCardHolder> holders = hand.ActiveHolders ?? Array.Empty<NHandCardHolder>();
        var filter = hand._currentSelectionFilter;
        for (int i = 0; i < holders.Count; i++)
        {
            NHandCardHolder holder = holders[i];
            CardModel? card = holder?.CardModel;
            if (holder == null || card == null) continue;
            if (filter != null && !filter(card)) continue;
            int idxCap = i;
            NHandCardHolder holderCap = holder;
            outList.Add(new DevActionCandidate
            {
                Dto = new DevLegalActionDto
                {
                    Verb = "SelectCard",
                    Seat = localSeat,
                    Label = $"Select Hand {card.Title}",
                    Source = new DevActionRefDto { Kind = "Card", Index = idxCap, Id = card.Id.Entry, Title = card.Title },
                },
                Apply = _ => hand.OnHolderPressed(holderCap),
            });
        }
    }

    private static void EnumerateCrystalSphereActions(NCrystalSphereScreen crystal, int localSeat, List<DevActionCandidate> outList)
    {
        if (crystal._proceedButton != null && GodotObject.IsInstanceValid(crystal._proceedButton) && crystal._proceedButton.IsEnabled)
        {
            AddSimple(outList, "Proceed", localSeat, "Proceed (Crystal Sphere)", RefKind.None, 0, _ => crystal._proceedButton.ForceClick());
            return;
        }
        CrystalSphereMinigame? game = crystal._entity;
        if (game == null || game.IsFinished || game.DivinationCount <= 0) return;

        if (crystal._cellContainer != null && GodotObject.IsInstanceValid(crystal._cellContainer))
        {
            foreach (Node child in crystal._cellContainer.GetChildren())
            {
                if (child is NCrystalSphereCell cellNode && GodotObject.IsInstanceValid(cellNode) && cellNode.Entity != null && cellNode.Entity.IsHidden)
                {
                    CrystalSphereCell cell = cellNode.Entity;
                    int ord = cell.Y * game.GridSize.X + cell.X;
                    NCrystalSphereCell nodeCap = cellNode;
                    NCrystalSphereScreen scrCap = crystal;
                    outList.Add(new DevActionCandidate
                    {
                        Dto = new DevLegalActionDto
                        {
                            Verb = "CrystalClick",
                            Seat = localSeat,
                            Label = $"Divinate ({cell.X},{cell.Y})",
                            Aux = (int)game.CrystalSphereTool,
                            Source = new DevActionRefDto { Kind = "CrystalCell", Index = ord, Col = cell.X, Row = cell.Y },
                        },
                        Apply = _ => scrCap.OnCellReleased(nodeCap),
                    });
                }
            }
        }
        if (crystal._bigDivinationButton != null && GodotObject.IsInstanceValid(crystal._bigDivinationButton) && crystal._bigDivinationButton.IsEnabled)
        {
            AddSimple(outList, "ChooseOption", localSeat, "Tool: Big Divination", RefKind.None, 0, _ => crystal.SetBigDivination(crystal._bigDivinationButton));
        }
        if (crystal._smallDivinationButton != null && GodotObject.IsInstanceValid(crystal._smallDivinationButton) && crystal._smallDivinationButton.IsEnabled)
        {
            AddSimple(outList, "ChooseOption", localSeat, "Tool: Small Divination", RefKind.None, 1, _ => crystal.SetSmallDivination(crystal._smallDivinationButton));
        }
    }

    private static void EnumerateRewardsScreenActions(
        RunManager rm,
        NRewardsScreen rs,
        Player lp,
        int localSeat,
        List<DevActionCandidate> outList)
    {
        RewardsSetSynchronizer? rss = rm.RewardsSetSynchronizer;
        RewardsSet? set = DevGameStateReader.GetActiveRewardsSet(rss, localSeat);
        if (set != null && rss != null)
        {
            for (int i = 0; i < set.Rewards.Count; i++)
            {
                Reward r = set.Rewards[i];
                if (r.SuccessfullySelected) continue;
                if (r is LinkedRewardSet || r.ParentRewardSet != null) continue;
                string title = DevGameStateReader.DescribeRewardSafe(r);
                int idxCap = i;
                Reward rCap = r;
                NRewardsScreen rsCap = rs;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "ChooseOption",
                        Seat = localSeat,
                        Label = $"Claim {title}",
                        Source = new DevActionRefDto { Kind = "Reward", Index = idxCap, Id = r.GetType().Name, Title = title },
                    },
                    Apply = bypass =>
                    {
                        NRewardButton? match = null;
                        if (rsCap._rewardButtons != null)
                        {
                            foreach (Control ctrl in rsCap._rewardButtons)
                            {
                                if (ctrl is NRewardButton nb && GodotObject.IsInstanceValid(nb) && ReferenceEquals(nb.Reward, rCap))
                                {
                                    match = nb;
                                    break;
                                }
                            }
                        }
                        if (match != null && match.IsEnabled) match.ForceClick();
                        else _ = rss.SelectLocalReward(rCap);
                    },
                });
            }
        }

        if (rs._proceedButton != null && GodotObject.IsInstanceValid(rs._proceedButton))
        {
            if (!rs._proceedButton.IsEnabled && (rs.IsComplete || set == null))
            {
                try { rs.TryEnableProceedButton(); } catch { }
            }
            if (rs._proceedButton.IsEnabled)
            {
                NRewardsScreen rsCap = rs;
                AddSimple(outList, "Proceed", localSeat, "Proceed (Rewards)", RefKind.None, 0, _ => rsCap._proceedButton.ForceClick());
            }
        }
    }

    private static void EnumerateShopActions(RunManager rm, Player lp, int localSeat, List<DevActionCandidate> outList)
    {
        NMerchantRoom? mr = NRun.Instance?.MerchantRoom;
        bool hasRoom = mr != null && GodotObject.IsInstanceValid(mr);
        bool invOpen = hasRoom && mr!.Inventory != null && GodotObject.IsInstanceValid(mr.Inventory) && mr.Inventory.IsOpen;
        MerchantInventory? inv = DevGameStateReader.GetLocalShopInventory(rm, lp, mr);

        if (!invOpen && hasRoom)
        {
            NMerchantRoom mrCap = mr!;
            AddSimple(outList, "ShopOpen", localSeat, "Open Merchant Inventory", RefKind.None, 0, _ => mrCap.OpenInventory());
        }

        if (invOpen && inv != null)
        {
            int i = 0;
            foreach (MerchantEntry e in inv.AllEntries)
            {
                int idxCap = i++;
                if (!e.IsStocked || !e.EnoughGold) continue;
                MerchantEntry entryCap = e;
                string title = DescribeShopEntryTitle(e, idxCap);
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "ChooseOption",
                        Seat = localSeat,
                        Label = $"Buy {title} ({e.Cost}g)",
                        Source = new DevActionRefDto { Kind = "ShopEntry", Index = idxCap, Title = title },
                    },
                    Apply = _ => InvokeShopPurchase(rm, inv, entryCap),
                });
            }

            if (hasRoom && mr!.Inventory?._backButton != null && GodotObject.IsInstanceValid(mr.Inventory._backButton) && mr.Inventory._backButton.IsEnabled)
            {
                NBackButton backCap = mr.Inventory._backButton;
                AddSimple(outList, "ShopClose", localSeat, "Close Shop Rug", RefKind.None, 0, _ => backCap.ForceClick());
            }
        }

        if (!invOpen && hasRoom && mr!.ProceedButton != null && GodotObject.IsInstanceValid(mr.ProceedButton) && mr.ProceedButton.IsEnabled)
        {
            NProceedButton procCap = mr.ProceedButton;
            AddSimple(outList, "Proceed", localSeat, "Proceed (Leave Shop)", RefKind.None, 0, _ => procCap.ForceClick());
        }
    }

    private static void EnumerateRestSiteActions(RunManager rm, RunState run, Player lp, int localSeat, List<DevActionCandidate> outList)
    {
        NRestSiteRoom? room = NRestSiteRoom.Instance;
        NTargetManager? tm = NTargetManager.Instance;
        if (tm != null && GodotObject.IsInstanceValid(tm) && tm.IsInSelection
            && room != null && GodotObject.IsInstanceValid(room))
        {
            // Co-op Mend targeting mode is active: enumerate living allies instead of re-emitting Rest/Smith/Mend (#LAW1).
            for (int i = 0; i < run.Players.Count; i++)
            {
                Player ally = run.Players[i];
                if (ally == null || ReferenceEquals(ally, lp) || !ally.Creature.IsAlive) continue;
                NRestSiteCharacter? targetNode = null;
                try { targetNode = room.GetCharacterForPlayer(ally); } catch { }
                if (targetNode == null || !GodotObject.IsInstanceValid(targetNode)) continue;
                int seatCap = i;
                NRestSiteCharacter nodeCap = targetNode;
                NTargetManager tmCap = tm;
                string allyName = ally.Character?.Id.Entry ?? $"Seat {i}";
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = "ChooseOption",
                        Seat = localSeat,
                        Aux = seatCap,
                        Label = $"Mend {allyName} ({ally.Creature.CurrentHp}/{ally.Creature.MaxHp})",
                        Source = new DevActionRefDto { Kind = "RestAlly", Index = seatCap, Id = allyName, Title = allyName },
                    },
                    Apply = _ =>
                    {
                        if (GodotObject.IsInstanceValid(tmCap) && tmCap.IsInSelection && GodotObject.IsInstanceValid(nodeCap))
                        {
                            tmCap.OnNodeHovered(nodeCap);
                            tmCap.FinishTargeting(cancel: false);
                        }
                    },
                });
            }
            NTargetManager cancelTm = tm;
            AddSimple(outList, "Cancel", localSeat, "Cancel Mend Targeting", RefKind.None, 0, _ =>
            {
                if (GodotObject.IsInstanceValid(cancelTm) && cancelTm.IsInSelection)
                {
                    cancelTm.CancelTargeting();
                }
            });
            return;
        }

        bool proceedEnabled = room != null
            && GodotObject.IsInstanceValid(room)
            && room.ProceedButton != null
            && GodotObject.IsInstanceValid(room.ProceedButton)
            && room.ProceedButton.IsEnabled;

        RestSiteSynchronizer? rsync = rm.RestSiteSynchronizer;
        if (rsync != null)
        {
            IReadOnlyList<RestSiteOption> opts = rsync.GetLocalOptions() ?? Array.Empty<RestSiteOption>();
            bool alreadyChosen = rsync.GetChosenOptionIndex(lp.NetId).HasValue;
            int historyChoicesCount = 0;
            try
            {
                historyChoicesCount = run.CurrentMapPointHistoryEntry?.GetEntry(lp.NetId)?.RestSiteChoices?.Count ?? 0;
            }
            catch { }
            if (DevLifecycleAndTelemetryHelper.ShouldEnumerateRestSiteOptions(
                localOptionCount: opts.Count,
                proceedButtonEnabled: proceedEnabled,
                hasChosenOptionInSync: alreadyChosen,
                historyChoicesCount: historyChoicesCount))
            {
                for (int i = 0; i < opts.Count; i++)
                {
                    RestSiteOption opt = opts[i];
                    if (opt == null || !opt.IsEnabled) continue;
                    if (room != null && GodotObject.IsInstanceValid(room))
                    {
                        NRestSiteButton? btn = null;
                        try { btn = room.GetButtonForOption(opt); } catch { }
                        if (btn != null && GodotObject.IsInstanceValid(btn) && !btn.IsEnabled) continue;
                    }
                    string title = DevGameStateReader.SafeLoc(() => opt.Title.GetFormattedText(), opt.OptionId);
                    int idxCap = i;
                    RestSiteOption optCap = opt;
                    outList.Add(new DevActionCandidate
                    {
                        Dto = new DevLegalActionDto
                        {
                            Verb = "ChooseOption",
                            Seat = localSeat,
                            Label = title,
                            Source = new DevActionRefDto { Kind = "RestOption", Index = idxCap, Id = opt.OptionId, Title = title },
                        },
                        Apply = _ => InvokeRestOption(rsync, optCap, idxCap),
                    });
                }
            }
        }

        if (proceedEnabled && room?.ProceedButton is { } procCap)
        {
            AddSimple(outList, "Proceed", localSeat, "Proceed (Leave Campfire)", RefKind.None, 0, _ => procCap.ForceClick());
        }
    }

    private static bool IsAncientDialogueActive(NEventRoom? evRoom, out NAncientEventLayout? ancLayout)
    {
        ancLayout = null;
        if (evRoom != null && GodotObject.IsInstanceValid(evRoom)
            && evRoom.Layout is NAncientEventLayout anc
            && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is NClickableControl hit
            && GodotObject.IsInstanceValid(hit)
            && hit.Visible && hit.IsEnabled)
        {
            ancLayout = anc;
            return true;
        }
        return false;
    }

    private static EventModel? ResolveCurrentEvent(RunManager rm, RunState run, out bool isVictoryOrArchitect)
    {
        EventSynchronizer? esync = rm.EventSynchronizer;
        EventRoom? curEventRoom = run.CurrentRoom as EventRoom;
        bool isVictoryRoom = curEventRoom?.IsVictoryRoom == true;
        EventModel? ev = null;
        try { ev = esync?.GetLocalEvent(); } catch { }
        if (curEventRoom != null && (ev == null || (isVictoryRoom && !string.Equals(ev.Id.Entry, "THE_ARCHITECT", StringComparison.OrdinalIgnoreCase))))
        {
            try { ev = curEventRoom.LocalMutableEvent ?? curEventRoom.CanonicalEvent ?? ev; } catch { }
        }
        isVictoryOrArchitect = isVictoryRoom
            || ev is TheArchitect
            || (ev != null && string.Equals(ev.Id.Entry, "THE_ARCHITECT", StringComparison.OrdinalIgnoreCase));
        return ev;
    }

    private static string BuildEventShapeDiscriminatorForLiveState(RunManager rm, RunState run, IReadOnlyList<DevActionCandidate> actions)
    {
        NEventRoom? evRoom = NRun.Instance?.EventRoom;
        bool ancientDlg = IsAncientDialogueActive(evRoom, out NAncientEventLayout? anc);
        EventModel? ev = ResolveCurrentEvent(rm, run, out _);
        int lineIdx = -1;
        string bodyText = "";
        if (ancientDlg && anc != null)
        {
            lineIdx = anc._currentDialogueLine;
            if (anc._dialogue != null && lineIdx >= 0 && lineIdx < anc._dialogue.Count)
            {
                bodyText = DevGameStateReader.SafeLoc(() => anc._dialogue[lineIdx]?.LineText?.GetFormattedText(), "");
            }
        }
        else if (ev is TheArchitect arch)
        {
            lineIdx = arch.CurrentLineIndex;
            if (arch.Dialogue?.Lines != null && lineIdx >= 0 && lineIdx < arch.Dialogue.Lines.Count)
            {
                bodyText = DevGameStateReader.SafeLoc(() => arch.Dialogue.Lines[lineIdx]?.LineText?.GetFormattedText(), "");
            }
        }
        else if (ev != null)
        {
            bodyText = DevGameStateReader.SafeLoc(() => ev.Description?.GetFormattedText(), "");
        }

        if (string.IsNullOrEmpty(bodyText)
            && evRoom != null && GodotObject.IsInstanceValid(evRoom)
            && evRoom.Layout is NEventLayout nel
            && nel._description != null && GodotObject.IsInstanceValid(nel._description))
        {
            bodyText = nel._description.Text ?? "";
        }

        var optSigs = new List<string>(actions.Count);
        for (int i = 0; i < actions.Count; i++)
        {
            DevLegalActionDto dto = actions[i].Dto;
            optSigs.Add($"{dto.Source.Id ?? ""}|{dto.Label ?? ""}");
        }

        return DevLifecycleAndTelemetryHelper.BuildEventShapeDiscriminator(
            ev?.Id.Entry,
            ev?.IsFinished == true,
            ancientDlg,
            lineIdx,
            bodyText,
            optSigs);
    }

    private static string BuildCrystalSphereShapeDiscriminatorForLiveState()
    {
        try
        {
            if (NOverlayStack.Instance?.Peek() is NCrystalSphereScreen cs && GodotObject.IsInstanceValid(cs) && cs._entity != null)
            {
                CrystalSphereMinigame game = cs._entity;
                var hiddenCoords = new List<string>();
                for (int y = 0; y < game.GridSize.Y; y++)
                {
                    for (int x = 0; x < game.GridSize.X; x++)
                    {
                        CrystalSphereCell cell = game.cells[x, y];
                        if (cell != null && cell.IsHidden)
                        {
                            hiddenCoords.Add($"{x},{y}");
                        }
                    }
                }
                bool procEnabled = cs._proceedButton != null && GodotObject.IsInstanceValid(cs._proceedButton) && cs._proceedButton.IsEnabled;
                return DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(
                    divinationsLeft: game.DivinationCount,
                    isFinished: game.IsFinished,
                    tool: game.CrystalSphereTool.ToString(),
                    width: game.GridSize.X,
                    height: game.GridSize.Y,
                    proceedEnabled: procEnabled,
                    hiddenCoords: hiddenCoords);
            }
        }
        catch { }
        return DevLifecycleAndTelemetryHelper.BuildCrystalSphereShapeDiscriminator(0, false, "", 0, 0, false, null);
    }

    private static string BuildCombatShapeDiscriminatorForLiveState(Player lp)
    {
        PlayerCombatState? pcs = lp.PlayerCombatState;
        return DevLifecycleAndTelemetryHelper.BuildCombatShapeDiscriminator(
            energy: pcs?.Energy ?? 0,
            handCount: pcs?.Hand?.Cards?.Count ?? 0,
            drawPileCount: pcs?.DrawPile?.Cards?.Count ?? 0,
            discardPileCount: pcs?.DiscardPile?.Cards?.Count ?? 0,
            exhaustPileCount: pcs?.ExhaustPile?.Cards?.Count ?? 0);
    }

    private static void EnumerateEventActions(RunManager rm, RunState run, Player lp, int localSeat, List<DevActionCandidate> outList)
    {
        NEventRoom? evRoom = NRun.Instance?.EventRoom;
        if (evRoom != null && GodotObject.IsInstanceValid(evRoom))
        {
            if (IsAncientDialogueActive(evRoom, out NAncientEventLayout? anc)
                && anc?._dialogueHitbox is NClickableControl hit)
            {
                NClickableControl hitCap = hit;
                AddSimple(outList, "AdvanceDialogue", localSeat, "Advance Ancient Dialogue", RefKind.None, 0,
                    _ => hitCap.EmitSignal(NClickableControl.SignalName.Released, hitCap));
                return;
            }

            if (evRoom.CustomEventNode is NFakeMerchant fake && GodotObject.IsInstanceValid(fake))
            {
                NMerchantInventory? fInv = fake.Inventory;
                if (fInv != null && GodotObject.IsInstanceValid(fInv) && fInv.IsOpen
                    && fInv._backButton != null && GodotObject.IsInstanceValid(fInv._backButton) && fInv._backButton.IsEnabled)
                {
                    AddSimple(outList, "ShopClose", localSeat, "Close Fake Merchant Inventory", RefKind.None, 0, _ => fInv._backButton.ForceClick());
                    return;
                }
                if (fake._proceedButton != null && GodotObject.IsInstanceValid(fake._proceedButton) && fake._proceedButton.IsEnabled)
                {
                    AddSimple(outList, "Proceed", localSeat, "Proceed (Fake Merchant)", RefKind.None, 0, _ => fake._proceedButton.ForceClick());
                    return;
                }
            }
        }

        EventSynchronizer? esync = rm.EventSynchronizer;
        EventModel? ev = ResolveCurrentEvent(rm, run, out bool isVictoryOrArchitect);
        if (!ReferenceEquals(_architectProceedClickedEvent, ev))
        {
            _architectProceedClickedEvent = null;
        }

        if (ev != null && !ev.IsFinished)
        {
            bool localAlreadyVotedShared = false;
            if (ev.IsShared && esync != null)
            {
                try { localAlreadyVotedShared = esync.GetPlayerVote(lp).HasValue; } catch { }
            }
            if (DevLifecycleAndTelemetryHelper.ShouldWaitForSharedEventVotes(
                isShared: ev.IsShared,
                isFinished: ev.IsFinished,
                localPlayerAlreadyVoted: localAlreadyVotedShared))
            {
                return;
            }

            // When NEventRoom.Layout is mounted, require a live visible & enabled NEventOptionButton
            // so cleared/animating buttons (e.g. THE_ARCHITECT's 159-dmg WinRun cutscene right after
            // Layout.ClearOptions()) are never exposed as clickable a second time.
            List<NEventOptionButton>? liveButtons = null;
            if (evRoom != null && GodotObject.IsInstanceValid(evRoom)
                && evRoom.Layout != null && GodotObject.IsInstanceValid(evRoom.Layout)
                && evRoom.Layout.OptionButtons != null)
            {
                liveButtons = new List<NEventOptionButton>();
                foreach (NEventOptionButton b in evRoom.Layout.OptionButtons)
                {
                    if (b != null && GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion())
                    {
                        liveButtons.Add(b);
                    }
                }
            }

            IReadOnlyList<EventOption> opts = ev.CurrentOptions ?? Array.Empty<EventOption>();
            int unlockedAdded = 0;
            for (int i = 0; i < opts.Count; i++)
            {
                EventOption opt = opts[i];
                if (opt == null || opt.IsLocked) continue;
                if (liveButtons != null)
                {
                    bool hasClickableButton = false;
                    for (int j = 0; j < liveButtons.Count; j++)
                    {
                        NEventOptionButton btn = liveButtons[j];
                        if ((ReferenceEquals(btn.Option, opt) || (btn.Option == null && btn.Index == i))
                            && btn.IsVisibleInTree()
                            && btn.IsEnabled)
                        {
                            hasClickableButton = true;
                            break;
                        }
                    }
                    if (!hasClickableButton) continue;
                }
                string title = DevGameStateReader.SafeLoc(() => opt.Title.GetFormattedText(), $"Event Option #{i + 1}");
                int idxCap = i;
                EventOption optCap = opt;
                EventModel evCap = ev;
                bool isVicCap = isVictoryOrArchitect;
                outList.Add(new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Verb = opt.IsProceed ? "Proceed" : "ChooseOption",
                        Seat = localSeat,
                        Label = title,
                        Source = new DevActionRefDto { Kind = "EventOption", Index = idxCap, Id = opt.TextKey ?? "", Title = title },
                    },
                    Apply = _ =>
                    {
                        if (isVicCap && optCap.IsProceed)
                        {
                            _architectProceedClickedEvent = evCap;
                        }
                        if (NEventRoom.Instance != null && GodotObject.IsInstanceValid(NEventRoom.Instance))
                        {
                            NEventRoom.Instance.OptionButtonClicked(optCap, idxCap);
                        }
                        else
                        {
                            esync?.ChooseLocalOption(idxCap);
                        }
                    },
                });
                unlockedAdded++;
            }

            if (unlockedAdded > 0)
            {
                _architectEmptyEvent = null;
                _architectEmptySinceMs = 0L;
                return;
            }

            if (isVictoryOrArchitect)
            {
                long nowMs = System.Environment.TickCount64;
                if (!ReferenceEquals(_architectEmptyEvent, ev))
                {
                    _architectEmptyEvent = ev;
                    _architectEmptySinceMs = nowMs;
                }
#if STS2_V0111
                bool ended = rm.IsGameOver;
#else
                bool ended = rm.HasRunEnded || rm.IsGameOver;
#endif
                long graceMs = DevLifecycleAndTelemetryHelper.ResolveArchitectEmptyGraceMs(
                    ReferenceEquals(_architectProceedClickedEvent, ev));
                if (DevLifecycleAndTelemetryHelper.ShouldExposeArchitectFallbackProceed(
                    isVictoryOrArchitectEvent: true,
                    unlockedOptionCount: 0,
                    hasRunEnded: ended,
                    elapsedEmptyMs: Math.Max(0L, nowMs - _architectEmptySinceMs),
                    graceMs: graceMs))
                {
                    AddSimple(outList, "Proceed", localSeat, "Proceed (Finish Architect Victory)", RefKind.None, 0, bypass =>
                    {
#if STS2_V0111
                        if (!rm.IsGameOver) _ = rm.WinRun();
#else
                        if (!rm.HasRunEnded && !rm.IsGameOver) _ = rm.WinRun();
#endif
                    });
                }
            }
            return;
        }

        _architectEmptyEvent = null;
        _architectEmptySinceMs = 0L;

        if (isVictoryOrArchitect)
        {
            AddSimple(outList, "Proceed", localSeat, "Proceed (Finish Run)", RefKind.None, 0, bypass =>
            {
#if STS2_V0111
                if (!rm.IsGameOver) _ = rm.WinRun();
#else
                if (!rm.HasRunEnded && !rm.IsGameOver) _ = rm.WinRun();
#endif
            });
            return;
        }

        if (ev == null || ev.IsFinished)
        {
            AddSimple(outList, "Proceed", localSeat, "Proceed (Leave Event)", RefKind.None, 0, bypass =>
            {
                if (NEventRoom.Instance != null && GodotObject.IsInstanceValid(NEventRoom.Instance))
                {
                    _ = NEventRoom.Proceed();
                }
                else
                {
                    ProceedLocalRoom(rm);
                }
            });
        }
    }

    private static NGameOverScreen? TryGetGameOverScreen()
    {
        try
        {
            return NOverlayStack.Instance?.Peek() is NGameOverScreen go && GodotObject.IsInstanceValid(go) ? go : null;
        }
        catch
        {
            return null;
        }
    }

    private static void EnumerateGameOverActions(NGameOverScreen go, int localSeat, List<DevActionCandidate> outList)
    {
        if (go._continueButton != null
            && GodotObject.IsInstanceValid(go._continueButton)
            && go._continueButton.IsVisibleInTree()
            && go._continueButton.IsEnabled)
        {
            NGameOverScreen goCap = go;
            AddSimple(outList, "Proceed", localSeat, "Continue (Game Over)", RefKind.None, 0,
                _ => goCap._continueButton.ForceClick());
        }
        if (go._mainMenuButton != null
            && GodotObject.IsInstanceValid(go._mainMenuButton)
            && go._mainMenuButton.IsVisibleInTree()
            && go._mainMenuButton.IsEnabled)
        {
            NGameOverScreen goCap = go;
            AddSimple(outList, "Proceed", localSeat, "Main Menu", RefKind.None, 1,
                _ => goCap._mainMenuButton.ForceClick());
        }
    }

    private static void EnumerateTreasureActions(RunManager rm, Player lp, int localSeat, List<DevActionCandidate> outList)
    {
        TreasureRoomRelicSynchronizer? tsync = rm.TreasureRoomRelicSynchronizer;
        IReadOnlyList<RelicModel>? relics = tsync?.CurrentRelics;
        NTreasureRoom? ntr = NRun.Instance?.TreasureRoom;
        bool validNtr = ntr != null && GodotObject.IsInstanceValid(ntr);
        bool isRelicOpen = validNtr && ntr!._isRelicCollectionOpen;
        bool hasEnabledChest = validNtr
            && ntr!._chestButton != null
            && GodotObject.IsInstanceValid(ntr._chestButton)
            && ntr._chestButton.IsEnabled;
        NTreasureRoomRelicCollection? coll = validNtr ? ntr!._relicCollection : null;
        bool validColl = coll != null && GodotObject.IsInstanceValid(coll);
        bool hasEnabledProceed = validNtr
            && ntr!.ProceedButton != null
            && GodotObject.IsInstanceValid(ntr.ProceedButton)
            && ntr.ProceedButton.IsEnabled;
        bool alreadyVoted = false;
        if (tsync != null && relics != null && relics.Count > 0)
        {
            try { alreadyVoted = tsync.GetPlayerVote(lp).voteReceived; } catch { }
        }

        DevTreasureUiPhase phase = DevLifecycleAndTelemetryHelper.ResolveTreasureUiPhase(
            hasRoomNode: validNtr,
            isRelicCollectionOpen: isRelicOpen,
            hasEnabledChestButton: hasEnabledChest,
            hasRelicSync: tsync != null,
            hasRelicCollection: validColl,
            currentRelicCount: relics?.Count ?? 0,
            holderCount: validColl ? coll!._holdersInUse.Count : 0,
            hasEnabledProceedButton: hasEnabledProceed,
            localPlayerAlreadyVoted: alreadyVoted);

        switch (phase)
        {
            case DevTreasureUiPhase.OpenChest:
            {
                NTreasureRoom ntrCap = ntr!;
                AddSimple(outList, "OpenChest", localSeat, "Open Treasure Chest", RefKind.None, 0, _ =>
                {
                    if (GodotObject.IsInstanceValid(ntrCap)
                        && ntrCap._chestButton != null
                        && GodotObject.IsInstanceValid(ntrCap._chestButton)
                        && ntrCap._chestButton.IsEnabled
                        && !ntrCap._isRelicCollectionOpen)
                    {
                        // OnChestButtonReleased disables _chestButton immediately and runs OpenChest() safely.
                        ntrCap.OnChestButtonReleased(ntrCap._chestButton);
                    }
                });
                return;
            }

            case DevTreasureUiPhase.WaitForRelicUi:
                // OpenChest() populates CurrentRelics inside DoExtraRewardsIfNeeded() BEFORE calling
                // _relicCollection.InitializeRelics(). Wait for holders so AnimateRelicAwards never throws (#75).
                return;

            case DevTreasureUiPhase.VoteRelic:
            {
                TreasureRoomRelicSynchronizer tsyncCap = tsync!;
                IReadOnlyList<RelicModel> relicsCap = relics!;
                NTreasureRoom ntrCap = ntr!;
                NTreasureRoomRelicCollection collCap = coll!;
                for (int i = 0; i < relicsCap.Count; i++)
                {
                    RelicModel rel = relicsCap[i];
                    string title = DevGameStateReader.SafeLoc(() => rel.Title.GetFormattedText(), rel.Id.Entry);
                    int idxCap = i;
                    outList.Add(new DevActionCandidate
                    {
                        Dto = new DevLegalActionDto
                        {
                            Verb = "ChooseOption",
                            Seat = localSeat,
                            Label = $"Vote Treasure Relic: {title}",
                            Source = new DevActionRefDto { Kind = "TreasureRelic", Index = idxCap, Id = rel.Id.Entry, Title = title },
                        },
                        Apply = _ =>
                        {
                            IReadOnlyList<RelicModel>? liveRelics = tsyncCap.CurrentRelics;
                            if (GodotObject.IsInstanceValid(ntrCap)
                                && GodotObject.IsInstanceValid(collCap)
                                && liveRelics != null
                                && DevLifecycleAndTelemetryHelper.IsTreasureRelicUiReady(
                                    hasRoomNode: true,
                                    isRelicCollectionOpen: ntrCap._isRelicCollectionOpen,
                                    hasRelicCollection: true,
                                    currentRelicCount: liveRelics.Count,
                                    holderCount: collCap._holdersInUse.Count)
                                && idxCap >= 0
                                && idxCap < liveRelics.Count
                                && idxCap < collCap._holdersInUse.Count)
                            {
                                tsyncCap.PickRelicLocally(idxCap);
                            }
                        },
                    });
                }
                return;
            }

            case DevTreasureUiPhase.Proceed:
            {
                NProceedButton procCap = ntr!.ProceedButton!;
                AddSimple(outList, "Proceed", localSeat, "Proceed (Leave Treasure)", RefKind.None, 0, _ => procCap.ForceClick());
                return;
            }

            case DevTreasureUiPhase.HeadlessOpenChest:
                AddSimple(outList, "OpenChest", localSeat, "Open Treasure Chest", RefKind.None, 0,
                    bypass => { _ = rm.OneOffSynchronizer.DoLocalTreasureRoomRewards(); });
                return;

            default:
                return;
        }
    }

    private static void EnrichWithCachedTutorEval(
        RunState run,
        int localSeat,
        List<DevActionCandidate> candidates,
        out int? gmTopIndex,
        out float? calPwin)
    {
        gmTopIndex = null;
        calPwin = null;
        if (candidates.Count == 0 || Entry.TutorController == null) return;
        if (!Entry.TutorController.TryGetCachedEvalForDevApi(
            out string surface, out _, out int seat, out int floor, out _,
            out IReadOnlyList<LegalAction> tutorActions, out float[]? probs, out _, out int topRow, out _,
            out float pwin, out _))
        {
            return;
        }

        if (seat != localSeat || floor != run.TotalFloor || probs == null || probs.Length == 0) return;
        if (float.IsFinite(pwin) && pwin >= 0f) calPwin = pwin;

        for (int i = 0; i < candidates.Count; i++)
        {
            DevLegalActionDto dto = candidates[i].Dto;
            int matchedTutorRow = FindMatchingTutorRow(dto, surface, tutorActions, topRow);
            if (matchedTutorRow >= 0 && matchedTutorRow < probs.Length && float.IsFinite(probs[matchedTutorRow]))
            {
                bool isTop = matchedTutorRow == topRow;
                if (isTop && !gmTopIndex.HasValue) gmTopIndex = i;
                candidates[i] = new DevActionCandidate
                {
                    Dto = new DevLegalActionDto
                    {
                        Index = dto.Index,
                        Verb = dto.Verb,
                        Seat = dto.Seat,
                        Label = dto.Label,
                        Source = dto.Source,
                        Target = dto.Target,
                        Aux = dto.Aux,
                        Prob = MathF.Round(probs[matchedTutorRow], 4),
                        IsGmTop = isTop,
                    },
                    Apply = candidates[i].Apply,
                };
            }
        }
    }

    private static int FindMatchingTutorRow(DevLegalActionDto dto, string surface, IReadOnlyList<LegalAction> tutorActions, int topRow)
    {
        if (string.Equals(dto.Verb, "ShopOpen", StringComparison.OrdinalIgnoreCase)
            && string.Equals(surface, "Shop", StringComparison.OrdinalIgnoreCase)
            && topRow >= 0 && topRow < tutorActions.Count
            && tutorActions[topRow].Verb == Verb.ChooseOption)
        {
            return topRow;
        }
        for (int r = 0; r < tutorActions.Count; r++)
        {
            LegalAction la = tutorActions[r];
            string laVerb = la.Verb.ToString();
            if (string.Equals(dto.Verb, "EndTurn", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.EndTurn) return r;
            if (string.Equals(dto.Verb, "PlayCard", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.PlayCard)
            {
                if (la.Source.Index != dto.Source.Index) continue;
                int laTgt = la.Target.IsNone ? -1 : la.Target.Index;
                int dtoTgt = dto.Target == null ? -1 : dto.Target.Index;
                if (laTgt == dtoTgt) return r;
            }
            if (string.Equals(dto.Verb, "UsePotion", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.UsePotion)
            {
                if (la.Source.Index != dto.Source.Index) continue;
                if (dto.Target == null || la.Target.IsNone || la.Target.Index == dto.Target.Index) return r;
            }
            if (string.Equals(dto.Verb, "Travel", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.Travel)
            {
                if (la.Source.Index == dto.Source.Index) return r;
            }
            if (string.Equals(dto.Verb, "PickOfferCard", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.PickOfferCard)
            {
                if (la.Source.Index == dto.Source.Index) return r;
            }
            if (string.Equals(dto.Verb, "Skip", StringComparison.OrdinalIgnoreCase)
                && (la.Verb == Verb.Skip || (la.Verb == Verb.ChooseOption && dto.Source.Kind == "CardRewardAlt")))
            {
                if (la.Verb == Verb.Skip) return r;
            }
            if (string.Equals(dto.Verb, "SelectCard", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.SelectCard)
            {
                if (la.Source.Object is CardModel cm && string.Equals(cm.Id.Entry, dto.Source.Id, StringComparison.OrdinalIgnoreCase))
                    return r;
            }
            if (string.Equals(dto.Verb, "Proceed", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.Proceed) return r;
            if (string.Equals(dto.Verb, "ChooseOption", StringComparison.OrdinalIgnoreCase) && la.Verb == Verb.ChooseOption)
            {
                if (string.Equals(dto.Source.Kind, "RestAlly", StringComparison.OrdinalIgnoreCase))
                {
                    if (la.Aux == dto.Aux) return r;
                    continue;
                }
                if (la.Source.Index == dto.Source.Index) return r;
            }
        }
        return -1;
    }

    private static void AddSimple(
        List<DevActionCandidate> list,
        string verb,
        int seat,
        string label,
        RefKind kind,
        int idx,
        Action<bool> apply)
    {
        list.Add(new DevActionCandidate
        {
            Dto = new DevLegalActionDto
            {
                Verb = verb,
                Seat = seat,
                Label = label,
                Source = new DevActionRefDto { Kind = kind.ToString(), Index = idx },
            },
            Apply = apply,
        });
    }

    private static void CastLocalMapVote(RunManager rm, RunState run, Player localPlayer, MapCoord targetCoord)
    {
#if STS2_V0111
        MapLocation source = new MapLocation(run.CurrentMapCoord, run.CurrentActIndex);
        MapVote vote = new MapVote
        {
            coord = targetCoord,
            mapGenerationCount = rm.MapSelectionSynchronizer.MapGenerationCount,
        };
        rm.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(localPlayer, source, vote));
#else
        rm.MapSelectionSynchronizer.OnLocalPlayerVotedFor(targetCoord);
#endif
    }

    private static void InvokeShopPurchase(RunManager rm, MerchantInventory inv, MerchantEntry entry)
    {
#if STS2_V0111
        _ = entry.OnTryPurchaseWrapper(inv, ignoreCost: false);
#else
        rm.MerchantSynchronizer?.PurchaseLocalEntry(entry);
#endif
    }

    private static void InvokeRestOption(RestSiteSynchronizer sync, RestSiteOption opt, int optIdx)
    {
        NRestSiteRoom? room = NRestSiteRoom.Instance;
        if (room != null && GodotObject.IsInstanceValid(room))
        {
            NRestSiteButton? btn = room.GetButtonForOption(opt);
            if (btn != null && GodotObject.IsInstanceValid(btn))
            {
                _ = btn.SelectOption(opt);
                return;
            }
        }
        _ = sync.ChooseLocalOption(optIdx);
    }

    private static void ProceedLocalRoom(RunManager rm)
    {
#if STS2_V0111
        rm.ProceedFromTerminalRewardsScreen();
#else
        rm.Proceed();
#endif
    }

    private static NRelicBasicHolder? FindRelicHolder(NChooseARelicSelection screen, RelicModel relic)
    {
        if (screen._relicRow == null || !GodotObject.IsInstanceValid(screen._relicRow)) return null;
        foreach (Node ch in screen._relicRow.GetChildren())
        {
            if (ch is NRelicBasicHolder h && GodotObject.IsInstanceValid(h) && ReferenceEquals(h.Relic?.Model, relic))
                return h;
        }
        return null;
    }

    private static NCardHolder? FindCardHolderInChooseScreen(NChooseACardSelectionScreen screen, CardModel card)
    {
        if (screen._cardRow == null || !GodotObject.IsInstanceValid(screen._cardRow)) return null;
        foreach (Node ch in screen._cardRow.GetChildren())
        {
            if (ch is NCardHolder h && GodotObject.IsInstanceValid(h) && ReferenceEquals(h.CardModel, card))
                return h;
        }
        return null;
    }

    private static void ClickBundleHolder(NChooseABundleSelectionScreen screen, IReadOnlyList<CardModel> bundle, int idx)
    {
        if (screen._bundleRow == null || !GodotObject.IsInstanceValid(screen._bundleRow)) return;
        int cur = 0;
        foreach (Node ch in screen._bundleRow.GetChildren())
        {
            if (ch is NCardBundle nb && GodotObject.IsInstanceValid(nb))
            {
                if (ReferenceEquals(nb.Bundle, bundle) || cur == idx)
                {
                    screen.OnBundleClicked(nb);
                    return;
                }
                cur++;
            }
        }
    }

    private static string DescribeShopEntryTitle(MerchantEntry e, int idx)
    {
        if (e is MerchantCardEntry ce && ce.CreationResult?.Card != null) return ce.CreationResult.Card.Title;
        if (e is MerchantRelicEntry re && re.Model != null) return DevGameStateReader.SafeLoc(() => re.Model.Title.GetFormattedText(), re.Model.Id.Entry);
        if (e is MerchantPotionEntry pe && pe.Model != null) return DevGameStateReader.SafeLoc(() => pe.Model.Title.GetFormattedText(), pe.Model.Id.Entry);
        if (e is MerchantCardRemovalEntry) return "Card Removal";
#if !STS2_V0111
        if (e is BlitzMerchantEntry be) return DevGameStateReader.SafeLoc(() => be.Title.GetFormattedText(), be.MerchantEntryType.ToString());
#endif
        return $"Shop Item #{idx + 1}";
    }

    private static string ComputeShapeHash(
        string scene,
        string room,
        IReadOnlyList<DevActionCandidate> actions,
        string? stateDiscriminator = null)
    {
        var sb = new StringBuilder(128);
        sb.Append(scene).Append('|').Append(room).Append('|').Append(actions.Count);
        for (int i = 0; i < actions.Count; i++)
        {
            DevLegalActionDto a = actions[i].Dto;
            sb.Append(';').Append(a.Verb).Append(':').Append(a.Seat)
              .Append(':').Append(a.Source.Kind).Append('#').Append(a.Source.Index)
              .Append(':').Append(a.Target?.Index ?? -1);
        }
        if (!string.IsNullOrEmpty(stateDiscriminator))
        {
            sb.Append("|state=").Append(stateDiscriminator);
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    private static DevExecuteActionResponse Err(int status, string code, string msg, ulong frameSeq) =>
        new DevExecuteActionResponse
        {
            Ok = false,
            HttpStatus = status,
            ErrorCode = code,
            ErrorMessage = msg,
            FrameSeq = frameSeq,
        };
}
#endif
