#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using SpireHost.Driver;

namespace BotTheSpire.DevApi;

/// <summary>
/// Main-thread live Godot scene-tree introspection snapshot, safe timescale controller,
/// and failure-receipt PNG saver for the Zero-Token Tier-2 E2E SRE Auditor (#55).
/// Compiled strictly out of Steam Workshop artifacts (<c>#if !WORKSHOP_BUILD</c>).
/// </summary>
public static class DevUiSnapshotBuilder
{
    public static float[]? ToRectArray(Rect2? r)
    {
        if (!r.HasValue) return null;
        Rect2 v = r.Value;
        if (!float.IsFinite(v.Position.X) || !float.IsFinite(v.Position.Y)
            || !float.IsFinite(v.Size.X) || !float.IsFinite(v.Size.Y))
        {
            return null;
        }
        return new[]
        {
            MathF.Round(v.Position.X, 1),
            MathF.Round(v.Position.Y, 1),
            MathF.Round(v.Size.X, 1),
            MathF.Round(v.Size.Y, 1),
        };
    }

    public static float[] ToRectArrayNonNull(Rect2 v)
    {
        if (!float.IsFinite(v.Position.X) || !float.IsFinite(v.Position.Y)
            || !float.IsFinite(v.Size.X) || !float.IsFinite(v.Size.Y))
        {
            return new[] { 0f, 0f, 0f, 0f };
        }
        return new[]
        {
            MathF.Round(v.Position.X, 1),
            MathF.Round(v.Position.Y, 1),
            MathF.Round(v.Size.X, 1),
            MathF.Round(v.Size.Y, 1),
        };
    }

    public static Dictionary<string, object?> BuildUiSnapshotPayload(bool resetFlicker, ulong frameSeq)
    {
        RunState? run = DevGameStateReader.GetActiveRun(out RunManager? rm, out bool inRun, out bool isGameOver);
        string sceneKind = DevGameStateReader.ResolveSceneName(run, rm, isGameOver);
        string roomName = run?.CurrentRoom?.GetType().Name ?? "None";
        int floor = run?.TotalFloor ?? 0;
        int act = run != null ? run.CurrentActIndex + 1 : 0;

        CombatManager? cm = CombatManager.Instance;
        CombatState? cs = (cm != null && cm.IsInProgress) ? cm.DebugOnlyGetState() : null;
        bool inCombat = inRun && cs != null;
        int turn = cs?.RoundNumber ?? 0;

        Vector2 vp = DevWidgetRegistry.GetViewportSize();

        // 1. Rendered pills + 60 FPS in-engine flicker counters
        var pillDtos = new List<Dictionary<string, object?>>();
        if (Entry.AutopilotProbOverlay != null)
        {
            List<AutopilotProbOverlay.DevRenderedPillSnapshot> pills = Entry.AutopilotProbOverlay.GetRenderedPillsForDevApi();
            for (int i = 0; i < pills.Count; i++)
            {
                AutopilotProbOverlay.DevRenderedPillSnapshot p = pills[i];
                (Node? resolvedAnchor, string resolvedAnchorName) = ResolveMeaningfulAnchor(p.Anchor, p.AnchorName);
                pillDtos.Add(new Dictionary<string, object?>
                {
                    ["slot"] = p.Slot,
                    ["visible_in_tree"] = p.VisibleInTree,
                    ["text"] = p.Text,
                    ["is_star"] = p.IsStar,
                    ["surface"] = p.Surface,
                    ["rect"] = ToRectArrayNonNull(p.Rect),
                    ["anchor_valid"] = p.AnchorValid,
                    ["anchor_visible"] = p.AnchorVisible,
                    ["anchor_clickable"] = p.AnchorClickable,
                    ["anchor_name"] = resolvedAnchorName,
                    ["anchor_rect"] = ToRectArrayNonNull(p.AnchorRect),
                    ["action_key"] = DerivePillActionKey(resolvedAnchor, p.Surface, resolvedAnchorName, run, rm),
                });
            }
        }

        AutopilotProbOverlay.DevPillFlickerSnapshot fl = Entry.AutopilotProbOverlay != null
            ? Entry.AutopilotProbOverlay.GetFlickerSnapshotForDevApi(resetFlicker)
            : default;

        var flickerDto = new Dictionary<string, object?>
        {
            ["sampled_frames"] = fl.SampledFrames,
            ["visible_frames"] = fl.VisibleFrames,
            ["hidden_frames"] = fl.HiddenFrames,
            ["transitions"] = fl.Transitions,
            ["transitions_while_occluded"] = fl.TransitionsWhileOccluded,
            ["visible_frames_while_occluded"] = fl.VisibleFramesWhileOccluded,
        };

        // 2. Tutor controller ground-truth top recommendation & mulligan state
        var tutorDto = BuildTutorControllerSection(run, rm);

        // 3. Shinigami Eyes geometry (rendered box/tag rects + live relic & HP-bar ground truth)
        var shinigamiDto = BuildShinigamiSection();

        // 4. Occluders
        var occludersDto = BuildOccludersSection();

        // 5. Primary STS2 & BotTheSpire modals/buttons
        var primaryUiDto = BuildPrimaryUiSection();

        // 6. Perf & resource telemetry
        var perfDto = BuildPerfSection();

        // 7. Overlay root / NRun.GlobalUi / transition / scope visibility / ZIndex invariants (#138, #141)
        OverlayHostStack.GetDevDiagnostics(
            out bool overlayRootUnderNGame,
            out bool overlayRootBeforeTransition,
            out bool inRunRootVisible,
            out bool inRunUnderGlobalUi,
            out bool inRunBeforeCapstone,
            out int maxOverlayZIndex,
            out string? offendingOverlayZNode);

        return new Dictionary<string, object?>
        {
            ["frame_seq"] = frameSeq,
            ["screen"] = new Dictionary<string, object?>
            {
                ["kind"] = sceneKind,
                ["room"] = roomName,
                ["floor"] = floor,
                ["act"] = act,
                ["turn"] = turn,
                ["in_combat"] = inCombat,
                ["is_game_over"] = isGameOver,
                ["viewport_w"] = MathF.Round(vp.X, 1),
                ["viewport_h"] = MathF.Round(vp.Y, 1),
            },
            ["overlay_root_under_ngame"] = overlayRootUnderNGame,
            ["overlay_root_before_transition"] = overlayRootBeforeTransition,
            ["in_run_root_visible"] = inRunRootVisible,
            ["in_run_under_global_ui"] = inRunUnderGlobalUi,
            ["in_run_before_capstone"] = inRunBeforeCapstone,
            ["max_overlay_z_index"] = maxOverlayZIndex,
            ["offending_overlay_z_node"] = offendingOverlayZNode,
            ["rendered_pills"] = pillDtos,
            ["pill_flicker"] = flickerDto,
            ["tutor_controller"] = tutorDto,
            ["shinigami"] = shinigamiDto,
            ["occluders"] = occludersDto,
            ["primary_ui"] = primaryUiDto,
            ["perf"] = perfDto,
        };
    }

    private static Dictionary<string, object?> BuildTutorControllerSection(RunState? run, RunManager? rm)
    {
        TutorWhatIfController? ctrl = Entry.TutorController;
        bool enabled = TutorWhatIfController.IsTutorEffectivelyEnabled;
        string playMode = TutorWhatIfController.EffectivePlayMode.ToString();
        bool mulliganEnabled = TutorWhatIfController.IsGolfMulliganEnabled;
        bool mulliganOpen = Entry.TutorOverlay?.IsGolfMulliganModalOpenForDevApi ?? false;
        float[]? mulliganRect = mulliganOpen ? ToRectArray(Entry.TutorOverlay?.GetModalRectForDevApi()) : null;

        string surf = "None";
        string top1Label = "";
        float top1Prob = 0f;
        string top1Key = "";
        var ranked = new List<Dictionary<string, object?>>();

        if (ctrl != null && ctrl.TryGetCachedEvalForDevApi(
            out string surfaceName,
            out _,
            out _,
            out _,
            out _,
            out IReadOnlyList<LegalAction> actions,
            out float[]? actionProbs,
            out _,
            out int topActionRow,
            out float topActionProb,
            out _,
            out _))
        {
            surf = surfaceName;
            AutopilotDecisionSurface pillSurf = ParseDecisionSurface(surfaceName);
            IReadOnlyList<RestSiteOption>? restOpts = null;
            if (pillSurf == AutopilotDecisionSurface.Campfire && rm?.RestSiteSynchronizer != null)
            {
                try { restOpts = rm.RestSiteSynchronizer.GetLocalOptions(); } catch { }
            }
            Player? lp = DevGameStateReader.ResolveLocalPlayer(run, out _);

            if (topActionRow >= 0 && topActionRow < actions.Count)
            {
                LegalAction topAct = actions[topActionRow];
                top1Label = FormatActionLabel(topAct, restOpts);
                top1Prob = float.IsFinite(topActionProb) ? MathF.Round(topActionProb, 4) : 0f;
                top1Key = DeriveControllerActionKey(pillSurf, topAct, lp, restOpts);
            }

            if (actionProbs != null && actions.Count > 0)
            {
                int n = Math.Min(actions.Count, actionProbs.Length);
                foreach (int r in Enumerable.Range(0, n)
                    .OrderByDescending(i => float.IsFinite(actionProbs[i]) ? actionProbs[i] : -1f)
                    .Take(8))
                {
                    LegalAction a = actions[r];
                    float p = float.IsFinite(actionProbs[r]) ? MathF.Round(actionProbs[r], 4) : 0f;
                    ranked.Add(new Dictionary<string, object?>
                    {
                        ["label"] = FormatActionLabel(a, restOpts),
                        ["prob"] = p,
                        ["action_key"] = DeriveControllerActionKey(pillSurf, a, lp, restOpts),
                    });
                }
            }
        }

        return new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["play_mode"] = playMode,
            ["mulligan_enabled"] = mulliganEnabled,
            ["surface"] = surf,
            ["top1_label"] = top1Label,
            ["top1_prob"] = top1Prob,
            ["top1_action_key"] = top1Key,
            ["ranked"] = ranked,
            ["is_mulligan_modal_open"] = mulliganOpen,
            ["mulligan_modal_rect"] = mulliganRect,
        };
    }

    private static AutopilotDecisionSurface ParseDecisionSurface(string s) =>
        DevLifecycleAndTelemetryHelper.NormalizeDecisionSurfaceToken(s) switch
        {
            "Combat" => AutopilotDecisionSurface.Combat,
            "CardReward" => AutopilotDecisionSurface.CardReward,
            "Shop" => AutopilotDecisionSurface.Shop,
            "Campfire" => AutopilotDecisionSurface.Campfire,
            "Event" => AutopilotDecisionSurface.Event,
            "Map" => AutopilotDecisionSurface.Map,
            "Relic" => AutopilotDecisionSurface.Relic,
            "CardSelect" => AutopilotDecisionSurface.CardSelect,
            "Bundle" => AutopilotDecisionSurface.Bundle,
            "Reward" => AutopilotDecisionSurface.Reward,
            _ => AutopilotDecisionSurface.None,
        };

    private static string FormatActionLabel(LegalAction a, IReadOnlyList<RestSiteOption>? restOpts)
    {
        if (restOpts != null && a.Verb == Verb.ChooseOption && a.Source.Index >= 0 && a.Source.Index < restOpts.Count)
        {
            RestSiteOption opt = restOpts[a.Source.Index];
            string id = opt.OptionId ?? "";
            try
            {
                string title = opt.Title?.GetFormattedText() ?? "";
                if (!string.IsNullOrWhiteSpace(title)) return title;
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(id)) return id;
        }
        return a.ToString() ?? a.Verb.ToString();
    }

    private static string DeriveControllerActionKey(
        AutopilotDecisionSurface surf,
        LegalAction a,
        Player? localPlayer,
        IReadOnlyList<RestSiteOption>? restOpts)
    {
        if (surf == AutopilotDecisionSurface.Campfire && restOpts != null && a.Verb == Verb.ChooseOption
            && a.Source.Index >= 0 && a.Source.Index < restOpts.Count)
        {
            string optId = (restOpts[a.Source.Index].OptionId ?? "").Trim();
            if (optId.Length > 0) return $"REST:{optId.ToUpperInvariant()}";
        }
        bool isShopRugClosed = surf == AutopilotDecisionSurface.Shop
            && AutopilotProbOverlay.ReadLiveMerchantView() == MerchantView.Room;
        return AutopilotProbOverlay.BuildCanonicalActionGroupKey(surf, a, localPlayer, isShopRugClosed);
    }

    private static (Node? Anchor, string Name) ResolveMeaningfulAnchor(Control? anchor, string fallbackName)
    {
        if (anchor == null || !GodotObject.IsInstanceValid(anchor))
        {
            return (null, DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName(fallbackName) ? "" : fallbackName);
        }

        string initialRaw = anchor.Name.ToString();
        bool startedAtGeneric = DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName(initialRaw);
        var chain = new List<string?>(6);
        Node? cur = anchor;
        Node? firstNamedNode = null;
        string firstNamedName = "";

        for (int hop = 0; hop < 6 && cur != null && GodotObject.IsInstanceValid(cur); hop++)
        {
            string rawName = cur.Name.ToString();
            bool isGeneric = DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName(rawName);
            bool isAutoName = rawName.StartsWith('@');
            chain.Add(isAutoName ? cur.GetType().Name : rawName);

            if (firstNamedNode == null && !isGeneric)
            {
                firstNamedNode = cur;
                firstNamedName = isAutoName ? cur.GetType().Name : rawName;
            }

            if (cur is NEndTurnButton
                or NProceedButton
                or NBackButton
                or NConfirmButton
                or NRestSiteButton
                or NCardRewardAlternativeButton
                or NCardHolder
                or NMapPoint
                or NRewardButton
                or NPotionHolder
                or NCreature
                or NMerchantSlot
                or NMerchantButton
                or NTreasureRoomRelicHolder
                or NRelicBasicHolder)
            {
                string semanticName = (isGeneric || isAutoName) ? cur.GetType().Name : rawName;
                return (cur, semanticName);
            }

            if (!startedAtGeneric)
            {
                break;
            }

            cur = cur.GetParent();
        }

        if (firstNamedNode != null)
        {
            return (firstNamedNode, firstNamedName);
        }

        string fallback = DevLifecycleAndTelemetryHelper.SelectMeaningfulAnchorName(chain, fallbackName);
        if (DevLifecycleAndTelemetryHelper.IsGenericHitboxNodeName(fallback))
        {
            Node? parent = anchor.GetParent();
            if (parent != null && GodotObject.IsInstanceValid(parent))
            {
                return (parent, parent.GetType().Name);
            }
            return (anchor, anchor.GetType().Name);
        }
        return (anchor, fallback);
    }

    private static string DerivePillActionKey(Node? anchor, string surface, string anchorName, RunState? run = null, RunManager? rm = null)
    {
        if (anchor == null || !GodotObject.IsInstanceValid(anchor)) return anchorName;
        try
        {
            if (anchor is NEndTurnButton) return "END_TURN";
            if (anchor is NProceedButton)
            {
                return surface switch
                {
                    "Shop" => "SHOP:PROCEED",
                    "Reward" => "LOOT:PROCEED",
                    _ => "PROCEED",
                };
            }
            if (anchor is NBackButton && surface == "CardSelect") return "CSEL:CANCEL:-1";
            if (anchor is NConfirmButton && surface == "CardSelect") return "CSEL:CONFIRMSELECTION:-1";
            if (anchor is NBackButton && surface == "Shop") return "SHOP:PROCEED";
            if (anchor is NMerchantButton) return DevLifecycleAndTelemetryHelper.BuildShopOpenRugActionKey();
            if (anchor is NMerchantSlot ms && ms.Entry != null)
            {
                int entryIdx = ResolveShopEntryIndex(ms.Entry, run, rm);
                string shopKey = DevLifecycleAndTelemetryHelper.BuildShopSlotActionKey(entryIdx);
                if (shopKey.Length > 0) return shopKey;
            }
            if (anchor is NRestSiteButton rb && rb.Option != null)
            {
                string optId = (rb.Option.OptionId ?? "").Trim();
                if (optId.Length > 0) return $"REST:{optId.ToUpperInvariant()}";
            }
            if (anchor is NEventOptionButton eb)
            {
                int idx = eb.Index;
                EventOption? opt = eb.Option;
                IReadOnlyList<EventOption>? curOpts = eb.Event?.CurrentOptions;
                if (opt != null && curOpts != null)
                {
                    for (int i = 0; i < curOpts.Count; i++)
                    {
                        if (ReferenceEquals(curOpts[i], opt))
                        {
                            idx = i;
                            break;
                        }
                    }
                }
                return DevLifecycleAndTelemetryHelper.BuildEventOptionActionKey(idx, opt?.IsProceed == true);
            }
            if (anchor is NCardRewardAlternativeButton) return "REWARD:SKIP";
            if (anchor is NCardHolder ch && ch.CardModel != null)
            {
                string prefix = surface == "CardReward" ? "REWARD" : (surface == "CardSelect" ? "CSEL" : "CARD");
                return $"{prefix}:{ch.CardModel.Id.Entry}:{ch.CardModel.CurrentUpgradeLevel}";
            }
            if (anchor is NMapPoint mp && mp.Point != null)
            {
                return $"MAP:{mp.Point.coord.col},{mp.Point.coord.row}";
            }
            if (anchor is NRewardButton nb && nb.Reward != null)
            {
                return $"LOOT:{nb.Reward.GetType().Name}";
            }
            if (anchor is NTreasureRoomRelicHolder tr)
            {
                return DevLifecycleAndTelemetryHelper.BuildRelicChoiceActionKey(tr.Index);
            }
            if (anchor is NRelicBasicHolder rbh)
            {
                int relicIdx = ResolveChooseRelicIndex(rbh);
                if (relicIdx >= 0) return DevLifecycleAndTelemetryHelper.BuildRelicChoiceActionKey(relicIdx);
            }
            if (anchor is NPotionHolder ph)
            {
                int slotIdx = ResolvePotionSlotIndex(ph);
                string potKey = DevLifecycleAndTelemetryHelper.BuildPotionPillActionKey(ph.Potion?.Model?.Id.Entry, slotIdx);
                if (potKey.Length > 0) return potKey;
            }
            if (anchor is NCreature nc)
            {
                string cid = nc.Entity?.Monster?.Id.Entry ?? nc.Entity?.Name ?? "";
                return cid.Length > 0 ? $"CREATURE:{cid.ToUpperInvariant()}" : anchorName;
            }
        }
        catch { }
        return anchorName;
    }

    private static int ResolvePotionSlotIndex(NPotionHolder target)
    {
        try
        {
            NRun? nrun = NRun.Instance;
            NPotionContainer? potContainer = (nrun != null && GodotObject.IsInstanceValid(nrun))
                ? nrun.GlobalUi?.TopBar?.PotionContainer
                : null;
            if (potContainer == null || !GodotObject.IsInstanceValid(potContainer)) return -1;

#if STS2_V0111
            Node? container = potContainer._potionHolders;
            if (container == null || !GodotObject.IsInstanceValid(container)) return -1;
            var holders = new List<NPotionHolder>(8);
            CollectPotionHolders(container, holders);
#else
            IReadOnlyList<NPotionHolder>? holders = potContainer.Holders;
            if (holders == null) return -1;
#endif
            for (int i = 0; i < holders.Count; i++)
            {
                if (ReferenceEquals(holders[i], target)) return i;
            }
        }
        catch { }
        return -1;
    }

#if STS2_V0111
    private static void CollectPotionHolders(Node root, List<NPotionHolder> into)
    {
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            Node child = root.GetChild(i);
            if (child is NPotionHolder ph) into.Add(ph);
            if (child.GetChildCount() > 0) CollectPotionHolders(child, into);
        }
    }
#endif

    private static int ResolveChooseRelicIndex(NRelicBasicHolder target)
    {
        try
        {
            if (NOverlayStack.Instance?.Peek() is NChooseARelicSelection scr && GodotObject.IsInstanceValid(scr))
            {
                RelicModel? model = target.Relic?.Model ?? target._model;
                IReadOnlyList<RelicModel>? relics = scr._relics;
                if (model != null && relics != null)
                {
                    for (int i = 0; i < relics.Count; i++)
                    {
                        if (ReferenceEquals(relics[i], model)) return i;
                    }
                    for (int i = 0; i < relics.Count; i++)
                    {
                        if (relics[i] != null && string.Equals(relics[i].Id.Entry, model.Id.Entry, StringComparison.Ordinal)) return i;
                    }
                }
                if (scr._relicRow != null && GodotObject.IsInstanceValid(scr._relicRow))
                {
                    int idx = 0;
                    foreach (Node ch in scr._relicRow.GetChildren())
                    {
                        if (ch is NRelicBasicHolder h && GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion())
                        {
                            if (ReferenceEquals(h, target)) return idx;
                            idx++;
                        }
                    }
                }
            }
        }
        catch { }
        return -1;
    }

    private static int ResolveShopEntryIndex(MerchantEntry entry, RunState? run, RunManager? rm)
    {
        try
        {
            Player? lp = run != null ? DevGameStateReader.ResolveLocalPlayer(run, out _) : null;
            MerchantInventory? inv = (rm != null && lp != null)
                ? DevGameStateReader.GetLocalShopInventory(rm, lp, NRun.Instance?.MerchantRoom)
                : null;
            if (inv == null) return -1;
            int i = 0;
            foreach (MerchantEntry e in inv.AllEntries)
            {
                if (ReferenceEquals(e, entry)) return i;
                i++;
            }
        }
        catch { }
        return -1;
    }

    private static Dictionary<string, object?> BuildShinigamiSection()
    {
        if (Entry.Shinigami == null)
        {
            return new Dictionary<string, object?>
            {
                ["enabled"] = Entry.Config?.ShinigamiMode ?? false,
                ["strip_visible"] = false,
                ["strip_rect"] = null,
                ["reticles"] = Array.Empty<object>(),
                ["relic_rects"] = Array.Empty<object>(),
                ["hp_bar_rects"] = Array.Empty<object>(),
            };
        }

        ShinigamiOverlay.DevShinigamiSnapshot snap = Entry.Shinigami.GetDebugSnapshotForDevApi();
        var reticles = new List<Dictionary<string, object?>>(snap.Reticles.Count);
        for (int i = 0; i < snap.Reticles.Count; i++)
        {
            var r = snap.Reticles[i];
            reticles.Add(new Dictionary<string, object?>
            {
                ["kind"] = r.Kind,
                ["box_rect"] = ToRectArrayNonNull(r.BoxRect),
                ["tag_rect"] = r.HasTagRect ? ToRectArrayNonNull(r.TagRect) : null,
                ["tag_text"] = r.TagText,
                ["host_name"] = r.HostName,
            });
        }

        return new Dictionary<string, object?>
        {
            ["enabled"] = snap.Enabled,
            ["strip_visible"] = snap.StripVisible,
            ["strip_rect"] = ToRectArray(snap.StripRect),
            ["reticles"] = reticles,
            ["relic_rects"] = snap.RelicRects.Select(ToRectArrayNonNull).ToList(),
            ["hp_bar_rects"] = snap.HpBarRects.Select(ToRectArrayNonNull).ToList(),
        };
    }

    private static Dictionary<string, object?> BuildOccludersSection()
    {
        TutorOverlayOcclusionSnapshot occ = AutopilotProbOverlay.CaptureOcclusionSnapshot();
        string topName = "";
        int count = 0;
        try
        {
            NOverlayStack? stack = NOverlayStack.Instance;
            if (stack != null && GodotObject.IsInstanceValid(stack))
            {
                count = stack.ScreenCount;
                IOverlayScreen? top = stack.Peek();
                if (top != null) topName = top.GetType().Name;
            }
        }
        catch { }

        return new Dictionary<string, object?>
        {
            ["is_map_open"] = occ.IsMapOpen,
            ["is_map_travel_enabled"] = occ.IsMapTravelEnabled,
            ["is_capstone_open"] = occ.IsCapstoneOpen,
            ["is_inspect_open"] = occ.IsInspectOverlayOpen,
            ["overlay_stack_top"] = topName,
            ["overlay_stack_count"] = count,
        };
    }

    private static Dictionary<string, object?> BuildPrimaryUiSection()
    {
        var gameOverButtons = new List<Dictionary<string, object?>>();
        try
        {
            if (NOverlayStack.Instance?.Peek() is NGameOverScreen go && GodotObject.IsInstanceValid(go))
            {
                CollectGameOverButtons(go, gameOverButtons, depth: 0);
            }
        }
        catch { }

        Rect2? endTurnRect = null;
        try
        {
            NEndTurnButton? et = NCombatRoom.Instance?.Ui?.EndTurnButton;
            if (et != null && GodotObject.IsInstanceValid(et) && et.IsVisibleInTree())
            {
                Rect2 r = Sts2Theme.GetScreenRect(et);
                if (r.Size.X > 1f && r.Size.Y > 1f) endTurnRect = r;
            }
        }
        catch { }

        Rect2? proceedRect = FindVisibleProceedRect();

        var btsModals = new List<Dictionary<string, object?>>();
        Rect2? supRect = Entry.SuperlativesOverlay?.GetModalRectForDevApi();
        var supEntry = new Dictionary<string, object?>
        {
            ["name"] = "SquadSuperlativesOverlay",
            ["visible"] = supRect.HasValue,
            ["rect"] = ToRectArray(supRect),
        };
        if (supRect.HasValue && Entry.SuperlativesOverlay != null)
        {
            supEntry["active_tab"] = Entry.SuperlativesOverlay.GetActiveTabKeyForDevApi();
            Button? supTabBtn = Entry.SuperlativesOverlay.GetSuperlativesTabButtonForDevApi();
            Button? filmTabBtn = Entry.SuperlativesOverlay.GetFilmRoomTabButtonForDevApi();
            supEntry["superlatives_tab_rect"] = (supTabBtn != null && GodotObject.IsInstanceValid(supTabBtn) && supTabBtn.IsVisibleInTree())
                ? ToRectArray(Sts2Theme.GetScreenRect(supTabBtn))
                : null;
            supEntry["film_room_tab_rect"] = (filmTabBtn != null && GodotObject.IsInstanceValid(filmTabBtn) && filmTabBtn.IsVisibleInTree())
                ? ToRectArray(Sts2Theme.GetScreenRect(filmTabBtn))
                : null;
        }
        btsModals.Add(supEntry);
        Rect2? tutorRect = Entry.TutorOverlay?.GetModalRectForDevApi();
        btsModals.Add(new Dictionary<string, object?>
        {
            ["name"] = "TutorWhatIfOverlay",
            ["visible"] = tutorRect.HasValue,
            ["rect"] = ToRectArray(tutorRect),
        });
        Rect2? crashRecRect = BotTheSpire.Telemetry.CrashSessionTracker.GetRecoveryBannerRectForDevApi();
        btsModals.Add(new Dictionary<string, object?>
        {
            ["name"] = "CrashRecoveryBanner",
            ["visible"] = crashRecRect.HasValue,
            ["rect"] = ToRectArray(crashRecRect),
        });
        Rect2? safeModeRect = BotTheSpire.Telemetry.CrashSessionTracker.GetSafeModeBannerRectForDevApi();
        btsModals.Add(new Dictionary<string, object?>
        {
            ["name"] = "SafeModeBanner",
            ["visible"] = safeModeRect.HasValue,
            ["rect"] = ToRectArray(safeModeRect),
        });
        Rect2? bugModalRect = Entry.BugReportModal?.GetModalRectForDevApi();
        btsModals.Add(new Dictionary<string, object?>
        {
            ["name"] = "BugReportModal",
            ["visible"] = bugModalRect.HasValue,
            ["rect"] = ToRectArray(bugModalRect),
        });

        bool settingsBtsTabVis = NativeSettingsTabMount.IsTabVisibleForDevApi();
        bool settingsBtsTabSelected = NativeSettingsTabMount.IsBtsTabSelectedForDevApi();
        Rect2? settingsBtsTabRect = NativeSettingsTabMount.GetTabRectForDevApi();
        (List<(string Name, string Label, bool Selected, Rect2 Rect, Rect2 VisualRect)> settingsTabsRaw, double settingsTabsOverlapPx2) =
            NativeSettingsTabMount.GetSettingsTabsTelemetryForDevApi();
        List<Dictionary<string, object?>> settingsTabsRects = new List<Dictionary<string, object?>>(settingsTabsRaw.Count);
        for (int i = 0; i < settingsTabsRaw.Count; i++)
        {
            var entry = settingsTabsRaw[i];
            settingsTabsRects.Add(new Dictionary<string, object?>
            {
                ["name"] = entry.Name,
                ["label"] = entry.Label,
                ["selected"] = entry.Selected,
                ["rect"] = ToRectArray(entry.Rect),
                ["visual_rect"] = ToRectArray(entry.VisualRect),
            });
        }

        return new Dictionary<string, object?>
        {
            ["game_over_buttons"] = gameOverButtons,
            ["end_turn_rect"] = ToRectArray(endTurnRect),
            ["proceed_rect"] = ToRectArray(proceedRect),
            ["settings_bts_tab_visible"] = settingsBtsTabVis,
            ["settings_bts_tab_selected"] = settingsBtsTabSelected,
            ["settings_bts_tab_rect"] = ToRectArray(settingsBtsTabRect),
            ["settings_tabs_rects"] = settingsTabsRects,
            ["settings_tabs_overlap_px2"] = Math.Round(settingsTabsOverlapPx2, 2),
            ["bts_modals"] = btsModals,
        };
    }

    private static Rect2? FindVisibleProceedRect()
    {
        try
        {
            IOverlayScreen? top = NOverlayStack.Instance?.Peek();
            if (top is NRewardsScreen rs && GodotObject.IsInstanceValid(rs)
                && rs._proceedButton != null && GodotObject.IsInstanceValid(rs._proceedButton) && rs._proceedButton.IsVisibleInTree())
            {
                return Sts2Theme.GetScreenRect(rs._proceedButton);
            }
            if (top is NCrystalSphereScreen cs && GodotObject.IsInstanceValid(cs)
                && cs._proceedButton != null && GodotObject.IsInstanceValid(cs._proceedButton) && cs._proceedButton.IsVisibleInTree())
            {
                return Sts2Theme.GetScreenRect(cs._proceedButton);
            }
            NProceedButton? proc = NRun.Instance?.MerchantRoom?.ProceedButton
                ?? NRestSiteRoom.Instance?.ProceedButton
                ?? NRun.Instance?.TreasureRoom?.ProceedButton;
            if (proc != null && GodotObject.IsInstanceValid(proc) && proc.IsVisibleInTree())
            {
                return Sts2Theme.GetScreenRect(proc);
            }
        }
        catch { }
        return null;
    }

    private static void CollectGameOverButtons(Node node, List<Dictionary<string, object?>> into, int depth)
    {
        if (depth > 8 || into.Count >= 32 || node == null || !GodotObject.IsInstanceValid(node)) return;
        int cnt = node.GetChildCount();
        for (int i = 0; i < cnt && into.Count < 32; i++)
        {
            Node child = node.GetChild(i);
            if (child == null || !GodotObject.IsInstanceValid(child)) continue;
            if (child is BaseButton bb && bb.IsVisibleInTree())
            {
                Rect2 r = Sts2Theme.GetScreenRect(bb);
                if (r.Size.X >= 12f && r.Size.Y >= 12f)
                {
                    string txt = (bb is Button btn && !string.IsNullOrWhiteSpace(btn.Text)) ? btn.Text : ExtractFirstChildText(bb, 0);
                    into.Add(new Dictionary<string, object?>
                    {
                        ["name"] = bb.Name.ToString(),
                        ["text"] = txt,
                        ["rect"] = ToRectArrayNonNull(r),
                    });
                }
                continue;
            }
            if (child is NClickableControl nc && nc.IsVisibleInTree())
            {
                string name = nc.Name.ToString();
                string txt = ExtractFirstChildText(nc, 0);
                bool looksLikeBtn = name.Contains("Menu", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Continue", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Retry", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Button", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("Menu", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("Continue", StringComparison.OrdinalIgnoreCase);
                if (looksLikeBtn)
                {
                    Rect2 r = Sts2Theme.GetScreenRect(nc);
                    if (r.Size.X >= 12f && r.Size.Y >= 12f)
                    {
                        into.Add(new Dictionary<string, object?>
                        {
                            ["name"] = name,
                            ["text"] = txt,
                            ["rect"] = ToRectArrayNonNull(r),
                        });
                        continue;
                    }
                }
            }
            if (child.GetChildCount() > 0)
            {
                CollectGameOverButtons(child, into, depth + 1);
            }
        }
    }

    private static string ExtractFirstChildText(Node n, int depth)
    {
        if (depth > 4 || n == null || !GodotObject.IsInstanceValid(n)) return "";
        int cnt = n.GetChildCount();
        for (int i = 0; i < cnt; i++)
        {
            Node c = n.GetChild(i);
            if (c is Label lbl && !string.IsNullOrWhiteSpace(lbl.Text)) return lbl.Text.Trim();
            if (c is RichTextLabel rtl && !string.IsNullOrWhiteSpace(rtl.Text)) return rtl.Text.Trim();
            if (c.GetChildCount() > 0)
            {
                string nested = ExtractFirstChildText(c, depth + 1);
                if (nested.Length > 0) return nested;
            }
        }
        return "";
    }

    private static Dictionary<string, object?> BuildPerfSection()
    {
        var perf = Entry.GetDevPerfSnapshot();
        double frameMsLast = Entry.GetLastFrameMsForDevApi();
        int sceneNodeCount = 0;
        try
        {
            sceneNodeCount = (int)Math.Round(Performance.GetMonitor(Performance.Monitor.ObjectNodeCount));
        }
        catch
        {
            sceneNodeCount = Entry.CountBotCanvasNodes();
        }
        return new Dictionary<string, object?>
        {
            ["fps"] = Math.Round(perf.Fps, 1),
            ["frame_ms_last"] = Math.Round(frameMsLast, 2),
            ["frame_ms_p95"] = Math.Round(perf.P95FrameMs, 2),
            ["scene_node_count"] = sceneNodeCount,
            ["bot_canvas_nodes"] = Entry.CountBotCanvasNodes(),
            ["managed_mb"] = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1),
        };
    }

    public static DevApiCallResult HandleSetTimeScale(string bodyJson)
    {
        DevTimeScaleParseResult parsed = DevDebugControlSpec.ParseTimeScaleRequest(bodyJson);
        if (!parsed.Ok)
        {
            return new DevApiCallResult
            {
                Ok = false,
                HttpStatus = 400,
                ErrorCode = parsed.ErrorCode ?? DevApiErrorCodes.InvalidArgument,
                ErrorMessage = parsed.ErrorMessage ?? "Invalid timescale request.",
            };
        }

        Engine.TimeScale = parsed.ClampedScale;
        return new DevApiCallResult
        {
            Ok = true,
            HttpStatus = 200,
            Payload = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["scale"] = parsed.ClampedScale,
            },
        };
    }

    public static void ResetTimeScaleSafe()
    {
        try
        {
            Engine.TimeScale = 1.0;
        }
        catch { }
    }

    public static string ResolveAuditScreenshotDir()
    {
        string? envDir = System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_E2E_AUDIT_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir.Trim());
        }

        try
        {
            string start = !string.IsNullOrWhiteSpace(Entry.ModDir) ? Entry.ModDir : Directory.GetCurrentDirectory();
            DirectoryInfo? dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "scripts", "test.sh")))
                {
                    return Path.Combine(dir.FullName, "dist", "e2e-audit");
                }
            }
        }
        catch { }

        string dataRoot = DevApiSessionInfo.ResolveDataDir(
            Entry.DataDir,
            System.Environment.GetEnvironmentVariable("BOT_THE_SPIRE_DATA_DIR"),
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "BotTheSpire"));
        return Path.Combine(dataRoot, "e2e-audit");
    }

    public static async Task<DevApiCallResult> CaptureAndSaveScreenshotAsync(
        string bodyJson,
        Func<Func<(byte[] Rgba, int W, int H)?>, Task<(byte[] Rgba, int W, int H)?>> runOnMainThread,
        CancellationToken ct)
    {
        string baseDir = ResolveAuditScreenshotDir();
        DevScreenshotPathResult pathRes = DevDebugControlSpec.ParseScreenshotRequest(bodyJson, baseDir);
        if (!pathRes.Ok)
        {
            return new DevApiCallResult
            {
                Ok = false,
                HttpStatus = 400,
                ErrorCode = pathRes.ErrorCode ?? DevApiErrorCodes.ValidationFailed,
                ErrorMessage = pathRes.ErrorMessage ?? "Invalid screenshot path.",
            };
        }

        (byte[] Rgba, int W, int H)? frame = await runOnMainThread(() =>
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            Viewport? vp = tree?.Root?.GetViewport();
            if (vp == null) return null;
            using Image? raw = vp.GetTexture()?.GetImage();
            if (raw == null || raw.GetWidth() <= 0 || raw.GetHeight() <= 0) return null;
            if (raw.GetFormat() != Image.Format.Rgba8) raw.Convert(Image.Format.Rgba8);
            return (raw.GetData(), raw.GetWidth(), raw.GetHeight());
        }).ConfigureAwait(false);

        if (!frame.HasValue || frame.Value.Rgba.Length == 0)
        {
            return new DevApiCallResult
            {
                Ok = false,
                HttpStatus = 409,
                ErrorCode = DevApiErrorCodes.NotReady,
                ErrorMessage = "Viewport image is not available on this frame.",
            };
        }

        byte[] png = await Task.Run(() => DevPngEncoder.EncodeRgba(frame.Value.Rgba, frame.Value.W, frame.Value.H), ct).ConfigureAwait(false);
        string dest = pathRes.FullPath;
        string? parent = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string tmp = $"{dest}.{System.Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(tmp, png, ct).ConfigureAwait(false);
        File.Move(tmp, dest, overwrite: true);

        return new DevApiCallResult
        {
            Ok = true,
            HttpStatus = 200,
            Payload = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["path"] = dest,
                ["width"] = frame.Value.W,
                ["height"] = frame.Value.H,
                ["bytes"] = png.Length,
            },
        };
    }
}
#endif
