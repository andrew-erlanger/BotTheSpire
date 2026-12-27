namespace BotTheSpire.Tutor;

/// <summary>
/// Which Merchant view the human is looking at right now. Shop badge anchors depend on it: with the inventory
/// closed, every <c>MerchantEntry</c> action anchors (aggregated) onto the Shopkeeper <c>MerchantButton</c> and
/// Proceed anchors on the room's Proceed button; with <c>NMerchantInventory.IsOpen</c> each entry anchors on its own
/// <c>NMerchantSlot</c> and Proceed anchors on the inventory's Back button.
/// </summary>
public enum MerchantView : byte
{
    /// <summary>No live merchant node (room not built yet / torn down).</summary>
    None = 0,
    /// <summary>In the Merchant room with the item inventory CLOSED (Shopkeeper / rug view).</summary>
    Room = 1,
    /// <summary><c>NMerchantInventory.IsOpen == true</c> (item-slot view).</summary>
    Inventory = 2,
}

/// <summary>What Live Tutor's Shop poll should do this tick.</summary>
public enum ShopTutorTickAction : byte
{
    /// <summary>Overlay already shows the cached eval anchored for the live view: nothing to do.</summary>
    None = 0,
    /// <summary>Cached eval still matches the game state but the painted anchors are for another view (or missing): re-anchor, no inference.</summary>
    RepaintFromCache = 1,
    /// <summary>An eval for exactly this game state is already in flight: wait for it.</summary>
    AwaitInflight = 2,
    /// <summary>Game state changed (purchase, gold, HP, deck, restock...): clear stale boxes and run a fresh eval.</summary>
    StartEval = 3,
}

/// <summary>
/// Pure (Godot-free) decision logic that keeps Live Tutor's Shop highlight boxes in sync with the Merchant view.
///
/// <para>Root cause it fixes: the Shop eval signature (<c>ComputeShopSig</c>: floor, gold, HP, potion slots, deck size,
/// stock/cost/id per entry) has no notion of whether <c>NMerchantInventory</c> is open, and the overlay freezes each box's
/// anchor Control at paint time. A closed-shop paint (box around the Shopkeeper) therefore kept satisfying
/// <c>IsShowingTutorSnapshot(Shop, sig)</c> after the inventory opened, and was never re-anchored onto the item slots.</para>
///
/// <para>The policy's action ranking does NOT depend on the view (same inventory, same encoder frame), so the view is
/// mixed only into the <em>badge snapshot</em> identity, never into the eval cache key. Re-anchoring on open/close costs
/// zero inference and leaves the purchase intercept (which matches the cache against the game-state sig) armed the instant
/// the inventory opens.</para>
/// </summary>
public static class ShopTutorSyncHelper
{
    private const ulong FnvPrime = 1099511628211UL;
    private const ulong ViewSalt = 0x5A0F_7E11_C0DE_0001UL;

    public static MerchantView ClassifyView(bool hasMerchantNode, bool inventoryOpen)
    {
        if (!hasMerchantNode) return MerchantView.None;
        return inventoryOpen ? MerchantView.Inventory : MerchantView.Room;
    }

    /// <summary>
    /// Identity of a painted Shop badge snapshot: the game-state eval sig salted with the view the anchors were
    /// resolved against. Distinct per view for the same eval sig; never returns 0 (the overlay's "no tutor snapshot" sentinel).
    /// </summary>
    public static ulong ComposeBadgeSnapshotSig(ulong shopEvalSig, MerchantView view)
    {
        ulong h = shopEvalSig ^ ViewSalt;
        h *= FnvPrime;
        h ^= (ulong)view + 1UL;
        h *= FnvPrime;
        return h == 0UL ? 1UL : h;
    }

    /// <summary>
    /// Per-frame overlay guard: badges painted for one Merchant view are logically invalid in any other view
    /// (a Shopkeeper box behind the open inventory, or invisible slot boxes after closing it).
    /// </summary>
    public static bool IsPaintedViewStale(MerchantView paintedView, MerchantView liveView) => paintedView != liveView;

    /// <summary>
    /// Whether a finished off-thread Shop eval may paint. Its ranking is cached regardless (keyed by its request sig);
    /// it only paints when the game state it scored is still the live one. The view at request time is irrelevant:
    /// anchors are always resolved against <paramref name="liveView"/> at paint time and stamped with it.
    /// </summary>
    public static bool ShouldPaintCompletion(ulong requestEvalSig, ulong liveEvalSig, MerchantView liveView)
    {
        return liveView != MerchantView.None && requestEvalSig == liveEvalSig;
    }

    /// <summary>Live Tutor Shop poll decision (cache reuse vs re-anchor vs await vs fresh eval).</summary>
    /// <param name="overlaySnapshotSig">Composed sig of the Live Tutor Shop snapshot currently painted, or 0 if none.</param>
    public static ShopTutorTickAction DecideTick(
        bool hasCachedShopEval,
        ulong cachedEvalSig,
        bool hasInflightShopEval,
        ulong inflightEvalSig,
        ulong liveEvalSig,
        ulong overlaySnapshotSig,
        MerchantView liveView)
    {
        if (hasCachedShopEval && cachedEvalSig == liveEvalSig)
        {
            if (liveView == MerchantView.None) return ShopTutorTickAction.None;
            return overlaySnapshotSig == ComposeBadgeSnapshotSig(liveEvalSig, liveView)
                ? ShopTutorTickAction.None
                : ShopTutorTickAction.RepaintFromCache;
        }
        if (hasInflightShopEval && inflightEvalSig == liveEvalSig) return ShopTutorTickAction.AwaitInflight;
        return ShopTutorTickAction.StartEval;
    }

    /// <summary>
    /// Builds the single canonical Shop action-group key shared identically by
    /// <c>AutopilotProbOverlay</c>, <c>TutorWhatIfController</c>, Whisper, and <c>DevUiSnapshotBuilder</c>.
    /// When the rug is closed (<paramref name="isRugClosed"/> == <c>true</c>), every buyable
    /// <c>MerchantEntry</c> action collapses onto the single physical Shopkeeper button
    /// (<c>"SHOP:OPEN_RUG"</c>) so its summed buy probability (e.g. 58% vs Proceed 42%) determines
    /// both the <c>★</c> pill and controller #1 ranking with zero LAW2 contradiction.
    /// When the rug is open, every individual entry keeps its distinct <c>SHOP:{Verb}:{idx}:{aux}</c> key.
    /// </summary>
    public static string BuildCanonicalShopGroupKey(
        bool isProceed,
        bool isRugClosed,
        int sourceIndex,
        int aux,
        string verb)
    {
        if (isProceed) return "SHOP:PROCEED";
        if (isRugClosed) return "SHOP:OPEN_RUG";
        return $"SHOP:{verb}:{sourceIndex}:{aux}";
    }
}
