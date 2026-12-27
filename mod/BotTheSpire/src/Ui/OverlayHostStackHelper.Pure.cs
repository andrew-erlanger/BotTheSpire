using System;
using System.Collections.Generic;

namespace BotTheSpire.Ui;

/// <summary>
/// Lifetime &amp; layering scope required at compile time for every overlay hosted by <see cref="OverlayHostStack"/>.
/// </summary>
public enum OverlayScope
{
    /// <summary>
    /// Mounted inside <c>NRun.Instance.GlobalUi</c> immediately BEFORE <c>NOverlayStack.Instance</c>
    /// (so vanilla modals AND their bottom-left red Back button draw cleanly on top).
    /// Parked hidden under <c>BotTheSpireOverlayRoot</c> whenever no <c>NRun</c> is active.
    /// </summary>
    InRunUnderOverlay,

    /// <summary>
    /// Mounted inside <c>NRun.Instance.GlobalUi</c> immediately BEFORE <c>NCapstoneContainer.Instance</c>
    /// (after both <c>NOverlayStack</c> and <c>NMapScreen</c> so Tutor pills / Command Center render over
    /// modals and the map, while Pause / Settings / Deck View natively dim and cover them).
    /// Parked hidden under <c>BotTheSpireOverlayRoot</c> whenever no <c>NRun</c> is active.
    /// </summary>
    InRunUnderCapstone,

    /// <summary>
    /// Mounted under <c>BotTheSpireGlobalOverlays</c> inside <c>BotTheSpireOverlayRoot</c> under
    /// <c>NGame.Instance</c> immediately before <c>NGame.Instance.Transition</c>.
    /// Always visible across Main Menu and active runs (mod modals, lobby panel, toasts, recovery banners).
    /// </summary>
    Global,
}

/// <summary>Action chosen by <see cref="OverlayHostStackHelper.ResolveHostPlacement"/>.</summary>
public enum OverlayHostPlacementAction
{
    None,
    AttachToNGame,
    PromoteFallbackToNGame,
    AttachFallbackToRoot,
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) ordering and anchoring logic for
/// <see cref="OverlayHostStack"/>. Tested offline in <c>BotTheSpire.Tests</c>.
/// </summary>
public static class OverlayHostStackHelper
{
    public const string OverlayRootName = "BotTheSpireOverlayRoot";
    public const string InRunUnderOverlayRootName = "BotTheSpireInRunUnderOverlay";
    public const string InRunUnderCapstoneRootName = "BotTheSpireInRunUnderCapstone";
    public const string GlobalOverlaysRootName = "BotTheSpireGlobalOverlays";
    public const string FallbackCanvasLayerName = "BotTheSpireOverlayRootFallback";
    public const int FallbackCanvasLayerIndex = 105;

    /// <summary>Returns the container name for <paramref name="scope"/>.</summary>
    public static string ResolveScopeRootName(OverlayScope scope) => scope switch
    {
        OverlayScope.InRunUnderOverlay => InRunUnderOverlayRootName,
        OverlayScope.InRunUnderCapstone => InRunUnderCapstoneRootName,
        OverlayScope.Global => GlobalOverlaysRootName,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown OverlayScope"),
    };

    /// <summary>
    /// Returns the fixed parked sibling index for <paramref name="scope"/> inside
    /// <c>BotTheSpireOverlayRoot</c> when no <c>NRun</c> is active:
    /// <c>InRunUnderOverlay</c> (0) &lt; <c>InRunUnderCapstone</c> (1) &lt; <c>Global</c> (2).
    /// </summary>
    public static int ResolveScopeRootIndex(OverlayScope scope) => scope switch
    {
        OverlayScope.InRunUnderOverlay => 0,
        OverlayScope.InRunUnderCapstone => 1,
        OverlayScope.Global => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown OverlayScope"),
    };

    /// <summary>
    /// Returns <c>true</c> only when an <c>NRun</c> scene instance is valid and mounted in the scene tree
    /// with a valid <c>GlobalUi</c> container.
    /// </summary>
    public static bool ShouldShowInRunRoot(bool hasValidNRun) => hasValidNRun;

    /// <summary>
    /// Returns <c>true</c> when the three parked containers under <c>BotTheSpireOverlayRoot</c>
    /// are out of order (<c>UnderOverlay</c> = 0, <c>UnderCapstone</c> = 1, <c>Global</c> = 2).
    /// </summary>
    public static bool ShouldReorderParkedScopeRoots(int underOverlayIndex, int underCapstoneIndex, int globalIndex) =>
        underOverlayIndex >= 0
        && underCapstoneIndex >= 0
        && globalIndex >= 0
        && (underOverlayIndex != 0 || underCapstoneIndex != 1 || globalIndex != 2);

    /// <summary>
    /// Computes the Godot <c>MoveChild(node, targetIndex)</c> index needed to place a sibling
    /// immediately BEFORE <paramref name="anchorIndex"/>
    /// (or at the end of the parent if no valid anchor exists).
    /// Returns <c>-1</c> when no move is required or inputs are invalid.
    /// </summary>
    public static int ComputeAnchorMoveIndex(int currentIndex, int childCount, int anchorIndex)
    {
        if (childCount <= 0 || currentIndex < 0 || currentIndex >= childCount)
        {
            return -1;
        }

        int desired;
        if (anchorIndex < 0 || anchorIndex >= childCount)
        {
            desired = childCount - 1;
        }
        else if (anchorIndex == currentIndex)
        {
            return -1;
        }
        else if (currentIndex > anchorIndex)
        {
            // Moving an element from after the anchor to the anchor's index shifts the anchor +1 right.
            desired = anchorIndex;
        }
        else
        {
            // Moving an element from before the anchor to (anchor - 1) leaves it immediately before the anchor.
            desired = anchorIndex - 1;
        }

        return currentIndex == desired ? -1 : desired;
    }

    /// <summary>
    /// Computes the Godot <c>MoveChild(node, targetIndex)</c> index needed to place a sibling
    /// immediately AFTER <paramref name="anchorIndex"/>
    /// (or at the end of the parent if no valid anchor exists).
    /// Returns <c>-1</c> when no move is required or inputs are invalid.
    /// </summary>
    public static int ComputeAfterAnchorMoveIndex(int currentIndex, int childCount, int anchorIndex)
    {
        if (childCount <= 0 || currentIndex < 0 || currentIndex >= childCount)
        {
            return -1;
        }

        int desired;
        if (anchorIndex < 0 || anchorIndex >= childCount)
        {
            desired = childCount - 1;
        }
        else if (anchorIndex == currentIndex)
        {
            return -1;
        }
        else if (currentIndex > anchorIndex)
        {
            desired = anchorIndex + 1;
        }
        else
        {
            // Removing an element before the anchor shifts the anchor -1 left, so desired == anchorIndex.
            desired = anchorIndex;
        }

        return currentIndex == desired ? -1 : desired;
    }

    /// <summary>
    /// Validates that <c>BotTheSpireInRunUnderOverlay</c> sits strictly before <c>OverlayScreensContainer</c>
    /// (or <c>CapstoneScreenContainer</c> if overlays are absent).
    /// </summary>
    public static bool IsUnderOverlayOrderValid(int underOverlayIndex, int overlayAnchorIndex, int capstoneAnchorIndex)
    {
        if (underOverlayIndex < 0) return false;
        if (overlayAnchorIndex >= 0) return underOverlayIndex < overlayAnchorIndex;
        if (capstoneAnchorIndex >= 0) return underOverlayIndex < capstoneAnchorIndex;
        return underOverlayIndex == 0;
    }

    /// <summary>
    /// Validates that <c>BotTheSpireInRunUnderCapstone</c> sits strictly after <c>OverlayScreensContainer</c>
    /// (when present) and strictly before <c>CapstoneScreenContainer</c>.
    /// </summary>
    public static bool IsUnderCapstoneOrderValid(int underCapstoneIndex, int overlayAnchorIndex, int capstoneAnchorIndex)
    {
        if (underCapstoneIndex < 0) return false;
        if (overlayAnchorIndex >= 0 && underCapstoneIndex <= overlayAnchorIndex) return false;
        if (capstoneAnchorIndex >= 0) return underCapstoneIndex < capstoneAnchorIndex;
        return false;
    }

    /// <summary>
    /// Computes the stable ascending insertion index for a new layer host with
    /// <paramref name="newLayerOrder"/> given existing sibling orders.
    /// Equal layer orders are appended after existing siblings of the same order
    /// (preserving creation-order z-stacking and hit-test priority).
    /// </summary>
    public static int ComputeLayerInsertIndex(IReadOnlyList<int> existingLayerOrders, int newLayerOrder)
    {
        if (existingLayerOrders == null || existingLayerOrders.Count == 0)
        {
            return 0;
        }

        int idx = 0;
        for (int i = 0; i < existingLayerOrders.Count; i++)
        {
            if (existingLayerOrders[i] <= newLayerOrder)
            {
                idx = i + 1;
            }
            else
            {
                break;
            }
        }
        return idx;
    }

    /// <summary>
    /// Computes the Godot <c>MoveChild(host, targetIndex)</c> index needed to keep the sibling at
    /// <paramref name="currentIndex"/> in stable ascending <c>layerOrder</c> position.
    /// Returns <c>-1</c> when already correctly ordered.
    /// </summary>
    public static int ComputeLayerMoveIndex(IReadOnlyList<int> existingLayerOrders, int currentIndex)
    {
        if (existingLayerOrders == null || currentIndex < 0 || currentIndex >= existingLayerOrders.Count)
        {
            return -1;
        }

        int targetOrder = existingLayerOrders[currentIndex];
        int desired = 0;
        for (int i = 0; i < existingLayerOrders.Count; i++)
        {
            if (i == currentIndex) continue;
            int order = existingLayerOrders[i];
            if (i < currentIndex ? order <= targetOrder : order < targetOrder)
            {
                desired++;
            }
        }

        return desired == currentIndex ? -1 : desired;
    }

    /// <summary>
    /// Decides whether <c>BotTheSpireOverlayRoot</c> should attach to <c>NGame.Instance</c>,
    /// promote out of its early-boot <c>CanvasLayer</c> fallback into <c>NGame.Instance</c>,
    /// or temporarily attach to a <c>CanvasLayer</c> fallback on <c>tree.Root</c>.
    /// </summary>
    public static OverlayHostPlacementAction ResolveHostPlacement(
        bool hasValidNGame,
        bool hasValidFallback,
        bool rootIsUnderNGame)
    {
        if (hasValidNGame)
        {
            if (rootIsUnderNGame) return OverlayHostPlacementAction.None;
            return hasValidFallback
                ? OverlayHostPlacementAction.PromoteFallbackToNGame
                : OverlayHostPlacementAction.AttachToNGame;
        }

        return hasValidFallback
            ? OverlayHostPlacementAction.None
            : OverlayHostPlacementAction.AttachFallbackToRoot;
    }

    /// <summary>
    /// Returns <c>true</c> only when <c>BotTheSpireOverlayRoot</c> should be counted separately
    /// by <c>Entry.CountBotCanvasNodes()</c> (avoiding double-counting when temporarily under
    /// the <c>BotTheSpireOverlayRootFallback</c> <c>CanvasLayer</c> on <c>tree.Root</c>).
    /// </summary>
    public static bool ShouldCountOverlayRootSeparately(bool rootValid, bool rootParentIsFallbackCanvasLayer) =>
        rootValid && !rootParentIsFallbackCanvasLayer;

    /// <summary>
    /// Returns <c>true</c> only when an in-run scope container should be counted separately
    /// by <c>Entry.CountBotCanvasNodes()</c> (i.e. when mounted inside <c>NRun.GlobalUi</c>,
    /// not already counted as a child of <c>BotTheSpireOverlayRoot</c>).
    /// </summary>
    public static bool ShouldCountScopeRootSeparately(
        bool rootValid,
        bool isChildOfOverlayRoot,
        bool parentIsFallbackCanvasLayer) =>
        rootValid && !isChildOfOverlayRoot && !parentIsFallbackCanvasLayer;
}
