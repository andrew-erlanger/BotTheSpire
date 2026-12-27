using System.Collections.Generic;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class OverlayHostStackTests
{
    [Fact]
    public void ComputeAnchorMoveIndex_PlacesNewlyAppendedRootImmediatelyBeforeTransition()
    {
        // [Scene, HoverTips, Transition, Cursor, Root] -> move Root (4) to 2 => [Scene, HoverTips, Root, Transition, Cursor]
        Assert.Equal(2, OverlayHostStackHelper.ComputeAnchorMoveIndex(
            currentIndex: 4, childCount: 5, anchorIndex: 2));
    }

    [Fact]
    public void ComputeAnchorMoveIndex_HandlesLazyInspectScreenInsertedBeforeTransition()
    {
        // [Scene, HoverTips, Root, InspectCard, Transition, Cursor] -> move Root (2) to 3 => right before Transition (4)
        Assert.Equal(3, OverlayHostStackHelper.ComputeAnchorMoveIndex(
            currentIndex: 2, childCount: 6, anchorIndex: 4));
    }

    [Fact]
    public void ComputeAnchorMoveIndex_ReturnsNegativeOneWhenAlreadyBeforeTransition()
    {
        // [Scene, HoverTips, InspectCard, Root, Transition, Cursor]
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(
            currentIndex: 3, childCount: 6, anchorIndex: 4));
    }

    [Fact]
    public void ComputeAnchorMoveIndex_MovesToEndWhenTransitionMissing()
    {
        Assert.Equal(3, OverlayHostStackHelper.ComputeAnchorMoveIndex(
            currentIndex: 1, childCount: 4, anchorIndex: -1));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(
            currentIndex: 3, childCount: 4, anchorIndex: -1));
    }

    [Fact]
    public void ComputeAnchorMoveIndex_RejectsInvalidIndices()
    {
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(-1, 4, 2));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(4, 4, 2));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(0, 0, 0));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAnchorMoveIndex(2, 4, 2));
    }

    [Fact]
    public void ComputeAfterAnchorMoveIndex_PlacesImmediatelyAfterAnchor()
    {
        // [Overlay(0), Map(1), Node(2)] -> move Node (2) after Overlay (0) => index 1
        Assert.Equal(1, OverlayHostStackHelper.ComputeAfterAnchorMoveIndex(2, 3, 0));
        // [Overlay(0), Node(1), Map(2)] -> already immediately after Overlay
        Assert.Equal(-1, OverlayHostStackHelper.ComputeAfterAnchorMoveIndex(1, 3, 0));
        // [Node(0), Map(1), Overlay(2)] -> removing Node shifts Overlay to 1, placing at 2 leaves Node right after Overlay
        Assert.Equal(2, OverlayHostStackHelper.ComputeAfterAnchorMoveIndex(0, 3, 2));
        // Missing anchor -> move to end
        Assert.Equal(2, OverlayHostStackHelper.ComputeAfterAnchorMoveIndex(0, 3, -1));
    }

    [Fact]
    public void GlobalUiLayerOrderValidators_EnforceExactNativeDepthStack()
    {
        // [UnderOverlay(0), Overlay(1), Map(2), UnderCapstone(3), Capstone(4)]
        Assert.True(OverlayHostStackHelper.IsUnderOverlayOrderValid(0, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.False(OverlayHostStackHelper.IsUnderOverlayOrderValid(2, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.True(OverlayHostStackHelper.IsUnderOverlayOrderValid(0, overlayAnchorIndex: -1, capstoneAnchorIndex: 2));
        Assert.False(OverlayHostStackHelper.IsUnderOverlayOrderValid(3, overlayAnchorIndex: -1, capstoneAnchorIndex: 2));

        Assert.True(OverlayHostStackHelper.IsUnderCapstoneOrderValid(3, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.False(OverlayHostStackHelper.IsUnderCapstoneOrderValid(0, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.False(OverlayHostStackHelper.IsUnderCapstoneOrderValid(1, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.False(OverlayHostStackHelper.IsUnderCapstoneOrderValid(5, overlayAnchorIndex: 1, capstoneAnchorIndex: 4));
        Assert.False(OverlayHostStackHelper.IsUnderCapstoneOrderValid(3, overlayAnchorIndex: 1, capstoneAnchorIndex: -1));
    }

    [Fact]
    public void ComputeLayerInsertIndex_MaintainsAscendingOrderAndStableTies()
    {
        var orders = new List<int> { 105, 108, 108, 110, 115 };

        Assert.Equal(0, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 104));
        Assert.Equal(1, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 105));
        Assert.Equal(1, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 106));
        Assert.Equal(3, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 108)); // after existing 108s
        Assert.Equal(4, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 112));
        Assert.Equal(5, OverlayHostStackHelper.ComputeLayerInsertIndex(orders, 124));
        Assert.Equal(0, OverlayHostStackHelper.ComputeLayerInsertIndex(new List<int>(), 105));
    }

    [Fact]
    public void ComputeLayerMoveIndex_ReordersOutOfPlaceHostAndPreservesStableTies()
    {
        Assert.Equal(-1, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 105, 108, 108, 110 }, 1));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 105, 108, 108, 110 }, 2));
        Assert.Equal(1, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 105, 110, 108 }, 2));
        Assert.Equal(2, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 110, 105, 108 }, 0));
        Assert.Equal(2, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 105, 108, 110, 108 }, 3));
        Assert.Equal(-1, OverlayHostStackHelper.ComputeLayerMoveIndex(new[] { 105 }, 0));
    }

    [Fact]
    public void ResolveHostPlacement_HandlesBootAndPromotionLifecycle()
    {
        // Early boot before NGame exists -> attach CanvasLayer fallback on tree.Root
        Assert.Equal(OverlayHostPlacementAction.AttachFallbackToRoot,
            OverlayHostStackHelper.ResolveHostPlacement(hasValidNGame: false, hasValidFallback: false, rootIsUnderNGame: false));
        // Still waiting for NGame -> keep existing fallback
        Assert.Equal(OverlayHostPlacementAction.None,
            OverlayHostStackHelper.ResolveHostPlacement(hasValidNGame: false, hasValidFallback: true, rootIsUnderNGame: false));
        // NGame comes online -> promote out of fallback into NGame
        Assert.Equal(OverlayHostPlacementAction.PromoteFallbackToNGame,
            OverlayHostStackHelper.ResolveHostPlacement(hasValidNGame: true, hasValidFallback: true, rootIsUnderNGame: false));
        // Normal boot when NGame is already valid -> attach directly to NGame
        Assert.Equal(OverlayHostPlacementAction.AttachToNGame,
            OverlayHostStackHelper.ResolveHostPlacement(hasValidNGame: true, hasValidFallback: false, rootIsUnderNGame: false));
        // Steady state under NGame -> no reparenting needed
        Assert.Equal(OverlayHostPlacementAction.None,
            OverlayHostStackHelper.ResolveHostPlacement(hasValidNGame: true, hasValidFallback: false, rootIsUnderNGame: true));
    }

    [Fact]
    public void ShouldCountOverlayAndScopeRootsSeparately_AvoidsDoubleCounting()
    {
        Assert.True(OverlayHostStackHelper.ShouldCountOverlayRootSeparately(rootValid: true, rootParentIsFallbackCanvasLayer: false));
        Assert.False(OverlayHostStackHelper.ShouldCountOverlayRootSeparately(rootValid: true, rootParentIsFallbackCanvasLayer: true));
        Assert.False(OverlayHostStackHelper.ShouldCountOverlayRootSeparately(rootValid: false, rootParentIsFallbackCanvasLayer: false));

        // Mounted under NRun.GlobalUi (not child of OverlayRoot, not fallback) -> count separately!
        Assert.True(OverlayHostStackHelper.ShouldCountScopeRootSeparately(rootValid: true, isChildOfOverlayRoot: false, parentIsFallbackCanvasLayer: false));
        // Parked under OverlayRoot -> already included in OverlayRoot subtree count!
        Assert.False(OverlayHostStackHelper.ShouldCountScopeRootSeparately(rootValid: true, isChildOfOverlayRoot: true, parentIsFallbackCanvasLayer: false));
        Assert.False(OverlayHostStackHelper.ShouldCountScopeRootSeparately(rootValid: true, isChildOfOverlayRoot: false, parentIsFallbackCanvasLayer: true));
        Assert.False(OverlayHostStackHelper.ShouldCountScopeRootSeparately(rootValid: false, isChildOfOverlayRoot: false, parentIsFallbackCanvasLayer: false));
    }

    [Fact]
    public void ResolveScopeRootNameAndIndex_RoutesThreeExplicitScopesDistinctly()
    {
        string underOverlay = OverlayHostStackHelper.ResolveScopeRootName(OverlayScope.InRunUnderOverlay);
        string underCapstone = OverlayHostStackHelper.ResolveScopeRootName(OverlayScope.InRunUnderCapstone);
        string global = OverlayHostStackHelper.ResolveScopeRootName(OverlayScope.Global);

        Assert.Equal("BotTheSpireInRunUnderOverlay", underOverlay);
        Assert.Equal("BotTheSpireInRunUnderCapstone", underCapstone);
        Assert.Equal("BotTheSpireGlobalOverlays", global);
        Assert.Equal(3, new HashSet<string> { underOverlay, underCapstone, global }.Count);

        Assert.Equal(0, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.InRunUnderOverlay));
        Assert.Equal(1, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.InRunUnderCapstone));
        Assert.Equal(2, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.Global));
    }

    [Fact]
    public void ShouldReorderParkedScopeRoots_EnforcesZeroOneTwoOrder()
    {
        Assert.False(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(0, 1, 2));
        Assert.True(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(1, 0, 2));
        Assert.True(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(0, 2, 1));
        Assert.True(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(2, 1, 0));
        Assert.False(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(-1, 1, 2));
        Assert.False(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(0, -1, 2));
        Assert.False(OverlayHostStackHelper.ShouldReorderParkedScopeRoots(0, 1, -1));
    }

    [Fact]
    public void ShouldShowInRunRoot_TracksValidMountedNRunOnly()
    {
        Assert.False(OverlayHostStackHelper.ShouldShowInRunRoot(hasValidNRun: false));
        Assert.True(OverlayHostStackHelper.ShouldShowInRunRoot(hasValidNRun: true));
    }
}
