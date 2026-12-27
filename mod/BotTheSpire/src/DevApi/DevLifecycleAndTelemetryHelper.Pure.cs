#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace BotTheSpire.DevApi;

public enum DevAbandonStrategy
{
    NotInRun = 0,
    ReturnToMainMenu = 1,
    DeleteSaveAndReturnToMainMenu = 2,
}

public enum DevTreasureUiPhase
{
    None = 0,
    OpenChest = 1,
    WaitForRelicUi = 2,
    VoteRelic = 3,
    Proceed = 4,
    HeadlessOpenChest = 5,
}

/// <summary>
/// Pure-C# lifecycle, Boss/Architect progression, widget-action normalization, and snapshot
/// telemetry helpers shared by <c>DevActionBridge</c>, <c>DevScenarioLoader</c>,
/// <c>DevSessionController</c>, <c>DevWidgetRegistry</c>, and <c>DevUiSnapshotBuilder</c>.
/// Zero Godot/MegaCrit runtime dependencies; linked into <c>BotTheSpire.Tests.csproj</c>.
/// </summary>
public static class DevLifecycleAndTelemetryHelper
{
    /// <summary>
    /// Normalizes a raw Tutor surface string (including <c>RestSite</c>, <c>RestSiteRoom</c>,
    /// and <c>Campfire</c>) onto a canonical <c>AutopilotDecisionSurface</c> token name.
    /// </summary>
    public static string NormalizeDecisionSurfaceToken(string? rawSurface)
    {
        if (string.IsNullOrWhiteSpace(rawSurface)) return "None";
        return rawSurface.Trim().ToLowerInvariant() switch
        {
            "combat" or "combatroom" => "Combat",
            "cardreward" or "cardrewardselection" => "CardReward",
            "shop" or "merchant" or "merchantroom" => "Shop",
            "campfire" or "restsite" or "restsiteroom" or "rest" => "Campfire",
            "event" or "eventroom" => "Event",
            "map" or "maproom" => "Map",
            "relic" or "chooserelic" => "Relic",
            "cardselect" => "CardSelect",
            "bundle" => "Bundle",
            "reward" or "rewards" => "Reward",
            _ => "None",
        };
    }

    /// <summary>
    /// True when a Godot control/node name is empty or a generic child hitbox wrapper
    /// (<c>HITBOX</c>, case-insensitive) that should be walked past to its meaningful parent.
    /// </summary>
    public static bool IsGenericHitboxNodeName(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || string.Equals(name.Trim(), "HITBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Walks an ordered <c>[self, parent, grandparent, ...]</c> list of node names and returns
    /// the first non-generic name, skipping <c>HITBOX</c> wrappers. Falls back to
    /// <paramref name="fallback"/> if every entry is empty or generic.
    /// </summary>
    public static string SelectMeaningfulAnchorName(IReadOnlyList<string?>? nodeChainNames, string fallback = "")
    {
        if (nodeChainNames != null)
        {
            for (int i = 0; i < nodeChainNames.Count; i++)
            {
                string? candidate = nodeChainNames[i];
                if (!IsGenericHitboxNodeName(candidate))
                {
                    return candidate!.Trim();
                }
            }
        }
        return string.IsNullOrWhiteSpace(fallback) ? "" : fallback.Trim();
    }

    /// <summary>
    /// Returns true strictly when Boss act-change Proceed is genuinely clickable and has not
    /// already been triggered or suppressed by Map / Rewards / Victory / Combat overlays.
    /// </summary>
    public static bool ShouldExposeBossActChangeProceed(
        bool isBossCombatRoom,
        bool isVictoryRoom,
        bool isMapOpen,
        bool isCombatInProgress,
        bool hasRewardsOverlay,
        int currentActIndex,
        int lastTransitioningActIndex,
        bool localPlayerReady)
    {
        if (!isBossCombatRoom) return false;
        if (isVictoryRoom) return false;
        if (isMapOpen) return false;
        if (isCombatInProgress) return false;
        if (hasRewardsOverlay) return false;
        if (localPlayerReady) return false;
        if (currentActIndex == lastTransitioningActIndex) return false;
        return true;
    }

    /// <summary>
    /// Selects a non-hanging exit strategy for <c>POST /v1/session/abandon</c>.
    /// Always uses <c>NGame.ReturnToMainMenu()</c> (never STS2's hanging <c>RunManager.Abandon()</c>)
    /// so abandoning from <c>NGameOverScreen</c>, <c>THE_ARCHITECT</c>, or any active room
    /// terminates cleanly back at Main Menu.
    /// </summary>
    public static DevAbandonStrategy ResolveAbandonStrategy(
        bool hasRunManager,
        bool rmIsInProgress,
        bool hasGameOverOverlay,
        bool deleteSave)
    {
        if (!hasRunManager || (!rmIsInProgress && !hasGameOverOverlay))
        {
            return DevAbandonStrategy.NotInRun;
        }
        return deleteSave
            ? DevAbandonStrategy.DeleteSaveAndReturnToMainMenu
            : DevAbandonStrategy.ReturnToMainMenu;
    }

    /// <summary>
    /// Returns true when <c>POST /v1/debug/load-scenario</c> must cleanly exit the current
    /// (ended, Game Over, or force-abandoned) run before launching the next scenario.
    /// </summary>
    public static bool ShouldResetRunBeforeLoadScenario(
        bool rmIsInProgress,
        bool isGameOver,
        bool hasRunEnded,
        bool hasGameOverOverlay,
        bool forceAbandon)
    {
        bool hasAttachedRun = rmIsInProgress || hasGameOverOverlay;
        if (!hasAttachedRun) return false;
        if (forceAbandon) return true;
        return isGameOver || hasRunEnded || hasGameOverOverlay;
    }

    /// <summary>
    /// Returns true when an empty <c>THE_ARCHITECT</c> / victory event room has exceeded its
    /// entrance animation grace window and should expose a fallback <c>Proceed</c> action
    /// to complete <c>RunManager.WinRun()</c>.
    /// </summary>
    public static bool ShouldExposeArchitectFallbackProceed(
        bool isVictoryOrArchitectEvent,
        int unlockedOptionCount,
        bool hasRunEnded,
        long elapsedEmptyMs,
        long graceMs = 2500L)
    {
        if (!isVictoryOrArchitectEvent) return false;
        if (hasRunEnded) return false;
        if (unlockedOptionCount > 0) return false;
        return elapsedEmptyMs >= Math.Max(0L, graceMs);
    }

    /// <summary>
    /// Returns the grace window before exposing an empty <c>THE_ARCHITECT</c> fallback <c>Proceed</c>
    /// action. Once <c>Proceed</c> has already been clicked, allow extra headroom for the attack
    /// animation (<c>AnimPlayerAttackIfNecessary</c> / <c>AnimArchitectAttackIfNecessary</c>) to finish.
    /// </summary>
    public static long ResolveArchitectEmptyGraceMs(bool proceedAlreadyClicked) =>
        proceedAlreadyClicked ? 8000L : 2500L;

    /// <summary>
    /// Builds the canonical Event option pill action key matching
    /// <c>AutopilotProbOverlay.BuildCanonicalActionGroupKey</c> for <c>AutopilotDecisionSurface.Event</c>.
    /// </summary>
    public static string BuildEventOptionActionKey(int optionIndex, bool isProceed)
    {
        int idx = Math.Max(0, optionIndex);
        return isProceed ? $"EVENT:PROCEED:{idx}:0" : $"EVENT:CHOOSEOPTION:{idx}:0";
    }

    /// <summary>
    /// Builds the canonical Combat potion pill action key matching
    /// <c>AutopilotProbOverlay.BuildCanonicalActionGroupKey</c> (<c>USEPOTION:POT:{id}</c> when the
    /// potion model is present, else <c>USEPOTION:IDX:{slotIdx}</c> fallback when a slot index is known).
    /// </summary>
    public static string BuildPotionPillActionKey(string? potionEntryId, int slotIndex)
    {
        string id = (potionEntryId ?? "").Trim();
        if (id.Length > 0)
        {
            return $"USEPOTION:POT:{id.ToUpperInvariant()}";
        }
        return slotIndex >= 0 ? $"USEPOTION:IDX:{slotIndex}" : "";
    }

    /// <summary>
    /// Builds the canonical Shop item-slot pill action key matching
    /// <c>AutopilotProbOverlay.BuildCanonicalActionGroupKey</c> (<c>SHOP:CHOOSEOPTION:{idx}:0</c>).
    /// </summary>
    public static string BuildShopSlotActionKey(int entryIndex) =>
        entryIndex >= 0 ? $"SHOP:CHOOSEOPTION:{entryIndex}:0" : "";

    /// <summary>
    /// Canonical key emitted when the Shop rug is closed and the Merchant button aggregates
    /// buy recommendations inside the shop inventory.
    /// </summary>
    public static string BuildShopOpenRugActionKey() => "SHOP:OPEN_RUG";

    /// <summary>
    /// True when an active, uncompleted interactive choice overlay/modal (such as Colorless Potion's
    /// <c>NChooseACardSelectionScreen</c>, card-grid/hand select, bundle/relic/card-reward select, or
    /// FTUE modal) is currently awaiting human input. Such overlays run <i>inside</i>
    /// <c>ActionExecutor.IsRunning == true</c>, so the Dev API must allow enumerating and executing
    /// them instead of deadlocking behind <c>ANIMATION_BUSY</c>.
    /// </summary>
    public static bool ShouldAllowActionWhileExecutorBusy(bool hasActiveChoicePrompt, bool isChangingRooms) =>
        !isChangingRooms && hasActiveChoicePrompt;

    /// <summary>
    /// Builds a deterministic per-step state discriminator for <c>Event</c> screens so multi-line
    /// Ancient dialogue (e.g. Neow lines 0 → 1 → 2) and <c>THE_ARCHITECT</c> (<c>Continue</c> → <c>Proceed</c>)
    /// receive distinct <c>shape_hash</c> values on each genuine progression step, while a frozen button
    /// that does not advance dialogue index, body text, or options repeats the identical hash and still
    /// trips <c>LAW1_ANTI_LOOP</c>.
    /// </summary>
    public static string BuildEventShapeDiscriminator(
        string? eventId,
        bool isFinished,
        bool isAncientDialogueActive,
        int dialogueLineIndex,
        string? bodyOrDialogueText,
        IReadOnlyList<string>? optionSignatures = null)
    {
        string id = (eventId ?? "").Trim().ToUpperInvariant();
        string textNorm = (bodyOrDialogueText ?? "").Trim();
        string textHash = "";
        if (textNorm.Length > 0)
        {
            byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes(textNorm));
            textHash = Convert.ToHexString(h, 0, 4).ToLowerInvariant();
        }
        var sb = new StringBuilder(96);
        sb.Append("ev=").Append(id)
          .Append("|fin=").Append(isFinished ? '1' : '0')
          .Append("|dlg=").Append(isAncientDialogueActive ? '1' : '0')
          .Append("|line=").Append(dialogueLineIndex)
          .Append("|txt=").Append(textHash);
        if (optionSignatures != null && optionSignatures.Count > 0)
        {
            sb.Append("|opts=");
            for (int i = 0; i < optionSignatures.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append((optionSignatures[i] ?? "").Trim());
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Builds a deterministic per-step state discriminator for <c>Combat</c> screens mixing
    /// energy and pile counts so playing identical copies (e.g. <c>Slimed</c>, <c>Shiv</c>, <c>Strike</c>)
    /// produces distinct <c>shape_hash</c> values, while a truly frozen combat state repeats the
    /// exact same hash and still trips <c>LAW1_ANTI_LOOP</c> (#73).
    /// </summary>
    public static string BuildCombatShapeDiscriminator(
        int energy,
        int handCount,
        int drawPileCount,
        int discardPileCount,
        int exhaustPileCount) =>
        $"e={energy}|h={handCount}|dr={drawPileCount}|di={discardPileCount}|ex={exhaustPileCount}";

    /// <summary>
    /// Builds a deterministic per-step state discriminator for <c>CrystalSphere</c> minigame overlays
    /// so every divination cell click, tool switch, or completion/proceed transition produces a distinct
    /// <c>shape_hash</c>, while a truly frozen minigame board repeats the identical hash and still trips
    /// <c>LAW1_ANTI_LOOP</c> (#142).
    /// </summary>
    public static string BuildCrystalSphereShapeDiscriminator(
        int divinationsLeft,
        bool isFinished,
        string? tool,
        int width,
        int height,
        bool proceedEnabled,
        IReadOnlyList<string>? hiddenCoords = null)
    {
        int hiddenCount = 0;
        string coordHash = "";
        if (hiddenCoords != null && hiddenCoords.Count > 0)
        {
            var sorted = new List<string>(hiddenCoords.Count);
            for (int i = 0; i < hiddenCoords.Count; i++)
            {
                string c = (hiddenCoords[i] ?? "").Trim();
                if (c.Length > 0) sorted.Add(c);
            }
            sorted.Sort(StringComparer.Ordinal);
            hiddenCount = sorted.Count;
            if (hiddenCount > 0)
            {
                byte[] h = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", sorted)));
                coordHash = Convert.ToHexString(h, 0, 4).ToLowerInvariant();
            }
        }
        string cleanTool = (tool ?? "").Trim().ToUpperInvariant();
        return $"cs|div={divinationsLeft}|fin={(isFinished ? '1' : '0')}|tool={cleanTool}|g={width}x{height}|proc={(proceedEnabled ? '1' : '0')}|hid={hiddenCount}|h={coordHash}";
    }

    /// <summary>
    /// Normalizes a <c>POST /v1/ui/invoke</c> action for <c>film_room.modal</c>.
    /// Returns one of <c>"close"</c>, <c>"open"</c>, <c>"toggle"</c>, or <c>null</c> if unsupported.
    /// </summary>
    public static string? ResolveFilmRoomModalInvokeAction(string? rawAction, bool isCurrentlyShowing)
    {
        string act = string.IsNullOrWhiteSpace(rawAction) ? "click" : rawAction.Trim().ToLowerInvariant();
        return act switch
        {
            "close" or "dismiss" or "hide" => "close",
            "open" or "show" => "open",
            "toggle" or "click" => isCurrentlyShowing ? "close" : "open",
            _ => null,
        };
    }

    /// <summary>
    /// True strictly when a Treasure Room relic collection UI is open and every entry in
    /// <c>TreasureRoomRelicSynchronizer.CurrentRelics</c> has an initialized UI holder in
    /// <c>NTreasureRoomRelicCollection._holdersInUse</c>. Calling <c>PickRelicLocally</c> before this
    /// holds causes <c>AnimateRelicAwards</c> to throw <c>ArgumentOutOfRangeException</c> (#75).
    /// </summary>
    public static bool IsTreasureRelicUiReady(
        bool hasRoomNode,
        bool isRelicCollectionOpen,
        bool hasRelicCollection,
        int currentRelicCount,
        int holderCount) =>
        hasRoomNode
        && isRelicCollectionOpen
        && hasRelicCollection
        && currentRelicCount > 0
        && holderCount >= currentRelicCount;

    /// <summary>
    /// Resolves the deterministic interactive phase of a TreasureRoom (#82, preserving #75).
    /// Because <c>TreasureRoom.EnterInternal</c> calls <c>BeginRelicPicking()</c> immediately on entry
    /// (populating <c>CurrentRelics</c> BEFORE the chest is opened), an unopened chest with an enabled
    /// chest button MUST take precedence over relic voting so <c>OpenChest</c> is emitted instead of
    /// stalling with <c>available_actions=[]</c>.
    /// </summary>
    public static DevTreasureUiPhase ResolveTreasureUiPhase(
        bool hasRoomNode,
        bool isRelicCollectionOpen,
        bool hasEnabledChestButton,
        bool hasRelicSync,
        bool hasRelicCollection,
        int currentRelicCount,
        int holderCount,
        bool hasEnabledProceedButton,
        bool localPlayerAlreadyVoted = false)
    {
        if (!hasRoomNode)
        {
            return DevTreasureUiPhase.HeadlessOpenChest;
        }

        // 1. Closed chest ready to open takes precedence even when CurrentRelics is already populated.
        if (!isRelicCollectionOpen && hasEnabledChestButton)
        {
            return DevTreasureUiPhase.OpenChest;
        }

        // 2. Relic voting (preserves #75 AnimateRelicAwards race guard while chest opens asynchronously,
        //    and avoids re-emitting VoteRelic once Seat 0 already voted while co-op bots finish voting).
        if (hasRelicSync && currentRelicCount > 0)
        {
            if (localPlayerAlreadyVoted)
            {
                return DevTreasureUiPhase.WaitForRelicUi;
            }
            return IsTreasureRelicUiReady(
                hasRoomNode: true,
                isRelicCollectionOpen: isRelicCollectionOpen,
                hasRelicCollection: hasRelicCollection,
                currentRelicCount: currentRelicCount,
                holderCount: holderCount)
                ? DevTreasureUiPhase.VoteRelic
                : DevTreasureUiPhase.WaitForRelicUi;
        }

        // 3. Proceed (Leave Treasure) once relic collection is closed and proceed is enabled.
        if (!isRelicCollectionOpen && hasEnabledProceedButton)
        {
            return DevTreasureUiPhase.Proceed;
        }

        return DevTreasureUiPhase.None;
    }

    /// <summary>
    /// True strictly when a combat creature belongs to the enemy side (excludes players and friendly
    /// player-owned pets such as Necrobinder's <c>OSTY</c>, matching <c>CombatState.Enemies</c>) (#76).
    /// </summary>
    public static bool ShouldIncludeCombatEnemy(bool isPlayer, bool isPet, bool isEnemy) =>
        !isPlayer && !isPet && isEnemy;

    /// <summary>
    /// Pops a submenu BEFORE calling <c>CleanUpLobby</c> directly so STS2's <c>OnSubmenuClosed()</c>
    /// still sees a live <c>_lobby</c> (calling <c>CleanUpLobby</c> first nulls <c>_lobby</c> and
    /// causes a <c>NullReferenceException</c> inside <c>OnSubmenuClosed()</c>). Falls back to
    /// <paramref name="cleanUpIfStillBound"/> only if <c>_lobby</c> remains non-null after pop or
    /// if <paramref name="pop"/> throws.
    /// </summary>
    public static Exception? PopThenCleanUpLobby(
        Action pop,
        Func<bool> hasLobbyAfterPop,
        Action cleanUpIfStillBound)
    {
        Exception? popError = null;
        try
        {
            pop();
        }
        catch (Exception ex)
        {
            popError = ex;
        }

        if (hasLobbyAfterPop())
        {
            try { cleanUpIfStillBound(); } catch { }
        }
        return popError;
    }

    /// <summary>
    /// Normalizes a <c>POST /v1/ui/invoke</c> action for <c>film_room.tab.*</c> buttons.
    /// Accepts <c>"click"</c>, <c>"select"</c>, or empty/null (defaults to click); returns <c>null</c> otherwise.
    /// </summary>
    public static string? ResolveFilmRoomTabInvokeAction(string? rawAction)
    {
        string act = string.IsNullOrWhiteSpace(rawAction) ? "click" : rawAction.Trim().ToLowerInvariant();
        return act is "click" or "select" ? act : null;
    }

    /// <summary>
    /// Builds the canonical Treasure / Choose-A-Relic pill action key matching
    /// <c>AutopilotProbOverlay.BuildCanonicalActionGroupKey</c> (<c>RELIC:CHOOSEOPTION:{index}:0</c>)
    /// so Dev API snapshots never fall back to raw 1-based Godot child names (<c>"2"</c>, <c>"3"</c>).
    /// </summary>
    public static string BuildRelicChoiceActionKey(int relicIndex) =>
        $"RELIC:CHOOSEOPTION:{Math.Max(0, relicIndex)}:0";

    /// <summary>
    /// Updates 60 FPS occlusion/flicker telemetry counters for one frame:
    ///   - Any occluded frame with <paramref name="visible"/> == <c>true</c> increments <paramref name="visibleFramesWhileOccluded"/>.
    ///   - <paramref name="transitionsWhileOccluded"/> increments ONLY on transitions that occur while
    ///     already occluded on the previous frame OR transitions into visibility while occluded —
    ///     never penalizing a clean <c>true -&gt; false</c> hide on the exact frame occlusion starts.
    /// </summary>
    public static void RecordFlickerFrame(
        bool visible,
        bool occluded,
        ref bool hasPrev,
        ref bool prevVisible,
        ref bool prevOccluded,
        ref long sampledFrames,
        ref long visibleFrames,
        ref long hiddenFrames,
        ref long transitions,
        ref long transitionsWhileOccluded,
        ref long visibleFramesWhileOccluded)
    {
        sampledFrames++;
        if (visible)
        {
            visibleFrames++;
            if (occluded) visibleFramesWhileOccluded++;
        }
        else
        {
            hiddenFrames++;
        }

        if (hasPrev && visible != prevVisible)
        {
            transitions++;
            if (occluded && (prevOccluded || visible))
            {
                transitionsWhileOccluded++;
            }
        }

        hasPrev = true;
        prevVisible = visible;
        prevOccluded = occluded;
    }

    /// <summary>
    /// True strictly when a grid card-selection entry may be emitted as a clickable <c>SelectCard</c>
    /// action without toggling off an already-selected card or exceeding <paramref name="maxSelect"/>.
    /// </summary>
    public static bool ShouldIncludeGridSelectCard(bool isAlreadySelected, int selectedCount, int maxSelect)
    {
        if (isAlreadySelected) return false;
        if (maxSelect > 0 && selectedCount >= maxSelect) return false;
        return true;
    }

    /// <summary>
    /// True strictly when a shared collaborative Event is still open and the local player has
    /// already cast their vote — callers must wait for teammates instead of re-emitting option
    /// actions and triggering a double-click <c>LAW1_ANTI_LOOP</c> (#LAW1 Run #1).
    /// </summary>
    public static bool ShouldWaitForSharedEventVotes(bool isShared, bool isFinished, bool localPlayerAlreadyVoted) =>
        isShared && !isFinished && localPlayerAlreadyVoted;

    /// <summary>
    /// True when map travelability should expose <c>ActMap.StartingMapPoint</c> directly (matching
    /// <c>NMapScreen.RecalculateTravelability()</c> when <c>VisitedMapCoords</c> is empty at the start
    /// of Act 2+, where <c>StartingMapPoint</c> is outside <c>ActMap.Grid</c> and <c>row == 0</c> is empty).
    /// </summary>
    public static bool ShouldUseStartingMapPoint(bool hasCurrentMapPoint, bool hasVisitedAnyCoord, bool hasStartingMapPoint) =>
        hasStartingMapPoint && (!hasCurrentMapPoint || !hasVisitedAnyCoord);

    /// <summary>
    /// True when <c>DevActionBridge.EnumerateRestSiteActions</c> should expose enabled campfire options.
    /// Vanilla STS2 writes <c>PlayerRestSite.lastChosenOptionIndex</c> even when <c>SmithRestSiteOption.OnSelect()</c>
    /// returns <c>false</c> on Cancel — leaving <c>options</c> populated, <c>Proceed</c> disabled, and
    /// <c>RestSiteChoices</c> empty (#LAW1 Run #6).
    /// </summary>
    public static bool ShouldEnumerateRestSiteOptions(
        int localOptionCount,
        bool proceedButtonEnabled,
        bool hasChosenOptionInSync,
        int historyChoicesCount)
    {
        if (localOptionCount <= 0) return false;
        if (proceedButtonEnabled) return false;
        if (hasChosenOptionInSync && historyChoicesCount > 0) return false;
        return true;
    }
}
#endif
