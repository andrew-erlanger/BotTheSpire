using System.Collections.Generic;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Offline xUnit coverage for the "Live Tutor box stays glued around the Shopkeeper after opening the shop" fix
/// (<see cref="ShopTutorSyncHelper"/>). Shop badge anchors depend on the Merchant view (Shopkeeper vs open
/// <c>NMerchantInventory</c>), but the eval sig does not; the view must therefore be part of the painted-snapshot
/// identity so a view flip re-anchors the cached ranking, while a game-state change (purchase) still re-evaluates.
/// </summary>
public sealed class ShopTutorSyncTests
{
    private const ulong ShopSig = 0xC0FFEE_1234_5678UL;
    private const ulong ShopSigAfterPurchase = 0xC0FFEE_8765_4321UL;

    private static ShopTutorTickAction Tick(
        ulong liveSig,
        MerchantView liveView,
        ulong overlaySig,
        ulong? cachedSig = null,
        ulong? inflightSig = null)
    {
        return ShopTutorSyncHelper.DecideTick(
            hasCachedShopEval: cachedSig.HasValue,
            cachedEvalSig: cachedSig ?? 0UL,
            hasInflightShopEval: inflightSig.HasValue,
            inflightEvalSig: inflightSig ?? 0UL,
            liveEvalSig: liveSig,
            overlaySnapshotSig: overlaySig,
            liveView: liveView);
    }

    // ---------------------------------------------------------------------
    //  View classification
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(false, false, MerchantView.None)]
    [InlineData(false, true, MerchantView.None)]
    [InlineData(true, false, MerchantView.Room)]
    [InlineData(true, true, MerchantView.Inventory)]
    public void ClassifyView_MapsNodeAndIsOpen(bool hasNode, bool isOpen, MerchantView expected)
    {
        Assert.Equal(expected, ShopTutorSyncHelper.ClassifyView(hasNode, isOpen));
    }

    // ---------------------------------------------------------------------
    //  Snapshot identity
    // ---------------------------------------------------------------------

    [Fact]
    public void ComposeSig_ClosedVsOpenShop_ProduceDistinctKeys()
    {
        ulong closed = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Room);
        ulong open = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory);
        ulong none = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.None);
        Assert.NotEqual(closed, open);
        Assert.NotEqual(closed, none);
        Assert.NotEqual(open, none);
    }

    [Fact]
    public void ComposeSig_IsDeterministic_AndNeverZeroSentinel()
    {
        Assert.Equal(
            ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory),
            ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory));

        var seen = new HashSet<ulong>();
        ulong[] sigs = { 0UL, 1UL, ShopSig, ShopSigAfterPurchase, ulong.MaxValue };
        foreach (ulong s in sigs)
        {
            foreach (MerchantView v in new[] { MerchantView.None, MerchantView.Room, MerchantView.Inventory })
            {
                ulong c = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(s, v);
                Assert.NotEqual(0UL, c);
                Assert.True(seen.Add(c), $"collision for sig={s:X} view={v}");
            }
        }
    }

    [Fact]
    public void ComposeSig_PurchaseChangesKey_InSameView()
    {
        Assert.NotEqual(
            ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory),
            ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSigAfterPurchase, MerchantView.Inventory));
    }

    // ---------------------------------------------------------------------
    //  Per-frame overlay guard
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData(MerchantView.Room, MerchantView.Room, false)]
    [InlineData(MerchantView.Inventory, MerchantView.Inventory, false)]
    [InlineData(MerchantView.Room, MerchantView.Inventory, true)]   // Shopkeeper box while inventory open
    [InlineData(MerchantView.Inventory, MerchantView.Room, true)]   // slot boxes after closing inventory
    [InlineData(MerchantView.Room, MerchantView.None, true)]
    [InlineData(MerchantView.Inventory, MerchantView.None, true)]
    public void IsPaintedViewStale_OnlyWhenViewsDiffer(MerchantView painted, MerchantView live, bool expected)
    {
        Assert.Equal(expected, ShopTutorSyncHelper.IsPaintedViewStale(painted, live));
    }

    // ---------------------------------------------------------------------
    //  Controller tick: the reported bug
    // ---------------------------------------------------------------------

    [Fact]
    public void ReportedBug_ClosedShopPaint_ThenOpenInventory_ForcesRepaintWithoutReinference()
    {
        // Entered the shop: eval cached, boxes painted around the Shopkeeper (Room view).
        ulong closedPaint = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Room);
        Assert.Equal(ShopTutorTickAction.None,
            Tick(ShopSig, MerchantView.Room, overlaySig: closedPaint, cachedSig: ShopSig));

        // Clicked the Shopkeeper: IsOpen flips true, game-state sig unchanged. Old code saw "already showing
        // this sig" and left the Shopkeeper box forever; now the composed key mismatches -> re-anchor from cache.
        Assert.Equal(ShopTutorTickAction.RepaintFromCache,
            Tick(ShopSig, MerchantView.Inventory, overlaySig: closedPaint, cachedSig: ShopSig));

        // Overlay's per-frame guard already cleared the stale boxes (sig 0): still a repaint, never a new eval.
        Assert.Equal(ShopTutorTickAction.RepaintFromCache,
            Tick(ShopSig, MerchantView.Inventory, overlaySig: 0UL, cachedSig: ShopSig));

        // After re-anchoring onto the item slots, the open-view snapshot is stable.
        ulong openPaint = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory);
        Assert.Equal(ShopTutorTickAction.None,
            Tick(ShopSig, MerchantView.Inventory, overlaySig: openPaint, cachedSig: ShopSig));
    }

    [Fact]
    public void OpenToClosed_ClearsSlotBoxes_AndReanchorsOntoShopkeeper()
    {
        ulong openPaint = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory);
        Assert.True(ShopTutorSyncHelper.IsPaintedViewStale(MerchantView.Inventory, MerchantView.Room));
        Assert.Equal(ShopTutorTickAction.RepaintFromCache,
            Tick(ShopSig, MerchantView.Room, overlaySig: openPaint, cachedSig: ShopSig));

        ulong closedPaint = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Room);
        Assert.Equal(ShopTutorTickAction.None,
            Tick(ShopSig, MerchantView.Room, overlaySig: closedPaint, cachedSig: ShopSig));
    }

    [Fact]
    public void BuyingItem_WhileInventoryOpen_StartsFreshEval()
    {
        ulong openPaint = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory);
        // Gold dropped / entry unstocked -> game-state sig changed -> cache invalid, re-evaluate.
        Assert.Equal(ShopTutorTickAction.StartEval,
            Tick(ShopSigAfterPurchase, MerchantView.Inventory, overlaySig: openPaint, cachedSig: ShopSig));
        // While that eval is in flight, do not spam new ones.
        Assert.Equal(ShopTutorTickAction.AwaitInflight,
            Tick(ShopSigAfterPurchase, MerchantView.Inventory, overlaySig: 0UL, cachedSig: ShopSig, inflightSig: ShopSigAfterPurchase));
    }

    [Fact]
    public void InflightForStaleState_DoesNotBlockFreshEval()
    {
        Assert.Equal(ShopTutorTickAction.StartEval,
            Tick(ShopSigAfterPurchase, MerchantView.Inventory, overlaySig: 0UL, cachedSig: null, inflightSig: ShopSig));
    }

    [Fact]
    public void ViewFlip_WhileEvalInflight_KeepsWaiting_NoDuplicateEval()
    {
        // Entered the shop and clicked the Shopkeeper before the first eval returned.
        Assert.Equal(ShopTutorTickAction.AwaitInflight,
            Tick(ShopSig, MerchantView.Inventory, overlaySig: 0UL, cachedSig: null, inflightSig: ShopSig));
    }

    [Fact]
    public void NoMerchantNode_WithFreshCache_DoesNothing()
    {
        Assert.Equal(ShopTutorTickAction.None,
            Tick(ShopSig, MerchantView.None, overlaySig: 0UL, cachedSig: ShopSig));
    }

    // ---------------------------------------------------------------------
    //  Async completion race
    // ---------------------------------------------------------------------

    [Fact]
    public void LateCompletion_ClosedRequest_OpenLive_PaintsOnlyAgainstLiveView()
    {
        // The closed-shop request finished after IsOpen flipped true. Game state unchanged -> it may paint, but
        // the anchors/stamp are the LIVE (Inventory) view, so the result can never land on the Shopkeeper.
        Assert.True(ShopTutorSyncHelper.ShouldPaintCompletion(ShopSig, ShopSig, MerchantView.Inventory));
        ulong stamped = ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Inventory);
        Assert.NotEqual(ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Room), stamped);
        Assert.False(ShopTutorSyncHelper.IsPaintedViewStale(MerchantView.Inventory, MerchantView.Inventory));

        // A Room-view snapshot sitting under an open inventory is always rejected by the per-frame guard
        // and never satisfies the controller's "already showing" check.
        Assert.True(ShopTutorSyncHelper.IsPaintedViewStale(MerchantView.Room, MerchantView.Inventory));
        Assert.Equal(ShopTutorTickAction.RepaintFromCache,
            Tick(ShopSig, MerchantView.Inventory,
                overlaySig: ShopTutorSyncHelper.ComposeBadgeSnapshotSig(ShopSig, MerchantView.Room),
                cachedSig: ShopSig));
    }

    [Fact]
    public void LateCompletion_AfterPurchase_IsRejected()
    {
        Assert.False(ShopTutorSyncHelper.ShouldPaintCompletion(ShopSig, ShopSigAfterPurchase, MerchantView.Inventory));
        Assert.False(ShopTutorSyncHelper.ShouldPaintCompletion(ShopSig, ShopSigAfterPurchase, MerchantView.Room));
    }

    [Fact]
    public void LateCompletion_AfterLeavingShop_IsRejected()
    {
        // Live sig 0 / no merchant node (left the room, map opened over it, run ended).
        Assert.False(ShopTutorSyncHelper.ShouldPaintCompletion(ShopSig, 0UL, MerchantView.None));
        Assert.False(ShopTutorSyncHelper.ShouldPaintCompletion(ShopSig, ShopSig, MerchantView.None));
    }

    [Fact]
    public void BuildCanonicalShopGroupKey_CollapsesEntriesWhenRugClosedOnly()
    {
        // Closed rug: every buy entry sums onto SHOP:OPEN_RUG while Proceed stays SHOP:PROCEED.
        Assert.Equal("SHOP:PROCEED", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: true, isRugClosed: true, sourceIndex: 0, aux: 0, verb: "Proceed"));
        Assert.Equal("SHOP:OPEN_RUG", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: false, isRugClosed: true, sourceIndex: 9, aux: 0, verb: "ChooseOption"));
        Assert.Equal("SHOP:OPEN_RUG", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: false, isRugClosed: true, sourceIndex: 2, aux: 0, verb: "ChooseOption"));

        // Open rug: every buy entry keeps its distinct key.
        Assert.Equal("SHOP:PROCEED", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: true, isRugClosed: false, sourceIndex: 0, aux: 0, verb: "Proceed"));
        Assert.Equal("SHOP:CHOOSEOPTION:9:0", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: false, isRugClosed: false, sourceIndex: 9, aux: 0, verb: "ChooseOption").ToUpperInvariant());
        Assert.Equal("SHOP:ChooseOption:2:0", ShopTutorSyncHelper.BuildCanonicalShopGroupKey(isProceed: false, isRugClosed: false, sourceIndex: 2, aux: 0, verb: "ChooseOption"));
    }
}
