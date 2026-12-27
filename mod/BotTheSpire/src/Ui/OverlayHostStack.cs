using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace BotTheSpire.Ui;

/// <summary>
/// Layered overlay host stack guaranteeing true native STS2 depth ordering:
/// <list type="bullet">
///   <item><see cref="OverlayScope.InRunUnderOverlay"/> — mounted inside <c>NRun.Instance.GlobalUi</c>
///   immediately BEFORE <c>OverlayScreensContainer</c> (<c>NOverlayStack</c>) so vanilla modals AND their
///   bottom-left red Back button always draw on top of Squad Comms, focus reticles, and speech bubbles.</item>
///   <item><see cref="OverlayScope.InRunUnderCapstone"/> — mounted inside <c>NRun.Instance.GlobalUi</c>
///   immediately BEFORE <c>CapstoneScreenContainer</c> (<c>NCapstoneContainer</c>), after both
///   <c>NOverlayStack</c> and <c>NMapScreen</c>, so Tutor pills / Command Center / Map Route Guide sit
///   cleanly over their target screens while Pause / Settings / Deck View natively dim and cover them.</item>
///   <item><see cref="OverlayScope.Global"/> — mounted inside <c>BotTheSpireOverlayRoot</c> under
///   <see cref="NGame.Instance"/> immediately before <c>NGame.Instance.Transition</c> so mod modals,
///   lobby panels, and toasts always stay above in-run UI while still fading with STS2 transitions.</item>
/// </list>
/// Uses ONLY plain Godot <see cref="Control"/> nodes (zero custom Godot subclasses, zero P/Invokes —
/// 100% Steam Workshop safe across v0.111.1, v0.114.0, and v0.115.0).
/// </summary>
public static class OverlayHostStack
{
    private const string LayerOrderMetaKey = "bts_layer_order";

    private static Control? _overlayRoot;
    private static Control? _inRunUnderOverlayRoot;
    private static Control? _inRunUnderCapstoneRoot;
    private static Control? _globalRoot;
    private static CanvasLayer? _fallbackCanvasLayer;
    private static NRun? _hookedRun;
    private static ulong _hookedRunInstanceId;
    private static readonly Action OnRunTreeExitingAction = ParkInRunRoots;
    private static readonly List<int> _orderScratch = new List<int>(24);

    /// <summary>
    /// Returns the full-rect, click-through <see cref="Control"/> host for <paramref name="hostName"/>
    /// sorted strictly ascending by <paramref name="layerOrder"/> inside the required
    /// <paramref name="scope"/> container.
    /// </summary>
    public static Control GetLayerHost(SceneTree? tree, int layerOrder, string hostName, OverlayScope scope) =>
        GetLayerHost(tree?.Root, layerOrder, hostName, scope);

    /// <summary>
    /// Returns the full-rect, click-through <see cref="Control"/> host for <paramref name="hostName"/>
    /// sorted strictly ascending by <paramref name="layerOrder"/> inside the required
    /// <paramref name="scope"/> container.
    /// </summary>
    public static Control GetLayerHost(Node? fallbackRoot, int layerOrder, string hostName, OverlayScope scope)
    {
        Control overlayRoot = EnsureRoot(fallbackRoot);
        Control scopeRoot = EnsureScopeRootsAndGet(overlayRoot, scope);
        Control? existing = FindExistingChild(scopeRoot, hostName);
        if (existing != null)
        {
            existing.SetMeta(LayerOrderMetaKey, layerOrder);
            EnsureHostSorted(scopeRoot, existing);
            return existing;
        }

        Control host = CreateFullRectIgnoreControl(hostName);
        host.SetMeta(LayerOrderMetaKey, layerOrder);
        _orderScratch.Clear();
        int childCount = scopeRoot.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            _orderScratch.Add(ReadLayerOrder(scopeRoot.GetChild(i)));
        }
        int insertIdx = OverlayHostStackHelper.ComputeLayerInsertIndex(_orderScratch, layerOrder);
        scopeRoot.AddChild(host);
        if (insertIdx >= 0 && insertIdx < scopeRoot.GetChildCount() - 1)
        {
            scopeRoot.MoveChild(host, insertIdx);
        }
        return host;
    }

    /// <summary>
    /// Lightweight idempotent per-frame check that promotes any early-boot fallback into
    /// <see cref="NGame.Instance"/>, keeps <c>BotTheSpireOverlayRoot</c> immediately before
    /// <c>NGame.Instance.Transition</c>, and mounts/parks the two in-run containers inside
    /// <c>NRun.Instance.GlobalUi</c> strictly matching the live run lifecycle.
    /// </summary>
    public static void EnsureBeforeTransition()
    {
        if (_overlayRoot == null || !GodotObject.IsInstanceValid(_overlayRoot))
        {
            return;
        }

        NGame? game = NGame.Instance;
        bool hasValidGame = game != null && GodotObject.IsInstanceValid(game);
        bool hasValidFallback = _fallbackCanvasLayer != null && GodotObject.IsInstanceValid(_fallbackCanvasLayer);
        bool rootIsUnderGame = hasValidGame && _overlayRoot.GetParent() == game;

        OverlayHostPlacementAction action = OverlayHostStackHelper.ResolveHostPlacement(
            hasValidGame, hasValidFallback, rootIsUnderGame);

        if (action == OverlayHostPlacementAction.PromoteFallbackToNGame
            || (hasValidGame && !rootIsUnderGame))
        {
            ReparentRootToNGame(game!);
        }
        else if (hasValidGame && rootIsUnderGame)
        {
            AnchorBeforeTransition(game!, _overlayRoot);
        }

        EnsureScopeRoots(_overlayRoot);
    }

    /// <summary>
    /// Safely removes both in-run containers from <c>NRun.Instance.GlobalUi</c> and parks them
    /// hidden back under <c>BotTheSpireOverlayRoot</c> BEFORE <c>NRun</c> is freed.
    /// </summary>
    public static void DetachFromRun()
    {
        ParkInRunRoots();
    }

#if !WORKSHOP_BUILD
    /// <summary>
    /// Read-only diagnostics for the DevApi <c>/v1/debug/ui-snapshot</c> CI layering &amp; transition guard.
    /// Compiled strictly out of Steam Workshop builds.
    /// </summary>
    public static void GetDevDiagnostics(
        out bool overlayRootUnderNGame,
        out bool overlayRootBeforeTransition,
        out bool inRunRootVisible,
        out bool inRunUnderGlobalUi,
        out bool inRunBeforeCapstone,
        out int maxOverlayZIndex,
        out string? offendingOverlayZNode)
    {
        overlayRootUnderNGame = false;
        overlayRootBeforeTransition = false;
        inRunUnderGlobalUi = false;
        inRunBeforeCapstone = false;
        maxOverlayZIndex = 0;
        offendingOverlayZNode = null;

        bool underOverlayValid = _inRunUnderOverlayRoot != null && GodotObject.IsInstanceValid(_inRunUnderOverlayRoot);
        bool underCapstoneValid = _inRunUnderCapstoneRoot != null && GodotObject.IsInstanceValid(_inRunUnderCapstoneRoot);
        bool underOverlayVis = underOverlayValid && _inRunUnderOverlayRoot!.Visible;
        bool underCapstoneVis = underCapstoneValid && _inRunUnderCapstoneRoot!.Visible;
        inRunRootVisible = underOverlayVis || underCapstoneVis;

        if (_overlayRoot != null && GodotObject.IsInstanceValid(_overlayRoot))
        {
            ScanVisibleMaxZIndex(_overlayRoot, parentEffectiveZ: 0, ref maxOverlayZIndex, ref offendingOverlayZNode);

            if (underOverlayValid && _inRunUnderOverlayRoot!.GetParent() != _overlayRoot)
            {
                ScanVisibleMaxZIndex(_inRunUnderOverlayRoot, parentEffectiveZ: 0, ref maxOverlayZIndex, ref offendingOverlayZNode);
            }
            if (underCapstoneValid && _inRunUnderCapstoneRoot!.GetParent() != _overlayRoot)
            {
                ScanVisibleMaxZIndex(_inRunUnderCapstoneRoot, parentEffectiveZ: 0, ref maxOverlayZIndex, ref offendingOverlayZNode);
            }
        }

        if (TryGetValidRunAndGlobalUi(out _, out NGlobalUi? globalUi) && globalUi != null
            && underOverlayValid && underCapstoneValid)
        {
            bool bothInGlobalUi = _inRunUnderOverlayRoot!.GetParent() == globalUi
                && _inRunUnderCapstoneRoot!.GetParent() == globalUi;
            inRunUnderGlobalUi = bothInGlobalUi && underOverlayVis && underCapstoneVis;
            if (bothInGlobalUi)
            {
                int overlayIdx = FindDirectChildIndex(globalUi, TryGetOverlaysNode(globalUi));
                int capstoneIdx = FindDirectChildIndex(globalUi, TryGetCapstoneNode(globalUi));
                bool underOverlayOk = OverlayHostStackHelper.IsUnderOverlayOrderValid(
                    _inRunUnderOverlayRoot.GetIndex(), overlayIdx, capstoneIdx);
                bool underCapstoneOk = OverlayHostStackHelper.IsUnderCapstoneOrderValid(
                    _inRunUnderCapstoneRoot!.GetIndex(), overlayIdx, capstoneIdx);
                inRunBeforeCapstone = underOverlayOk && underCapstoneOk;
            }
        }

        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game)
            || _overlayRoot == null || !GodotObject.IsInstanceValid(_overlayRoot))
        {
            return;
        }

        overlayRootUnderNGame = _overlayRoot.GetParent() == game;
        if (!overlayRootUnderNGame)
        {
            return;
        }

        int anchorIdx = FindTransitionAnchorIndex(game, _overlayRoot);
        overlayRootBeforeTransition = anchorIdx >= 0 && _overlayRoot.GetIndex() < anchorIdx;
    }

    private static void ScanVisibleMaxZIndex(
        Node node,
        int parentEffectiveZ,
        ref int maxZ,
        ref string? offendingNode)
    {
        if (node == null || !GodotObject.IsInstanceValid(node))
        {
            return;
        }

        int effectiveZ = parentEffectiveZ;
        if (node is CanvasItem ci)
        {
            if (!ci.Visible)
            {
                return;
            }
            effectiveZ = ci.ZAsRelative ? parentEffectiveZ + ci.ZIndex : ci.ZIndex;
            int candidateZ = Math.Max(effectiveZ, ci.ZIndex);
            if (candidateZ > maxZ)
            {
                maxZ = candidateZ;
            }
            if (candidateZ > 0 && offendingNode == null)
            {
                offendingNode = ci.IsInsideTree() ? ci.GetPath().ToString() : ci.Name.ToString();
            }
        }

        int count = node.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            ScanVisibleMaxZIndex(node.GetChild(i), effectiveZ, ref maxZ, ref offendingNode);
        }
    }
#endif

    /// <summary>
    /// Returns the total subtree node count across <c>BotTheSpireOverlayRoot</c> and any in-run
    /// containers currently mounted inside <c>NRun.Instance.GlobalUi</c>, without double-counting.
    /// </summary>
    public static int CountOverlayNodes()
    {
        bool rootValid = _overlayRoot != null && GodotObject.IsInstanceValid(_overlayRoot);
        bool parentIsFallback = rootValid
            && _fallbackCanvasLayer != null
            && GodotObject.IsInstanceValid(_fallbackCanvasLayer)
            && _overlayRoot!.GetParent() == _fallbackCanvasLayer;
        int total = 0;
        if (OverlayHostStackHelper.ShouldCountOverlayRootSeparately(rootValid, parentIsFallback))
        {
            total += CountSubtree(_overlayRoot!);
        }

        total += CountScopeIfSeparate(_inRunUnderOverlayRoot, rootValid);
        total += CountScopeIfSeparate(_inRunUnderCapstoneRoot, rootValid);
        return total;
    }

    private static int CountScopeIfSeparate(Control? scopeRoot, bool overlayRootValid)
    {
        bool valid = scopeRoot != null && GodotObject.IsInstanceValid(scopeRoot);
        if (!valid) return 0;
        Node? parent = scopeRoot!.GetParent();
        bool isChildOfOverlay = overlayRootValid && parent == _overlayRoot;
        bool parentIsFallback = _fallbackCanvasLayer != null
            && GodotObject.IsInstanceValid(_fallbackCanvasLayer)
            && parent == _fallbackCanvasLayer;
        return OverlayHostStackHelper.ShouldCountScopeRootSeparately(valid, isChildOfOverlay, parentIsFallback)
            ? CountSubtree(scopeRoot)
            : 0;
    }

    private static Control EnsureRoot(Node? fallbackRoot)
    {
        NGame? game = NGame.Instance;
        bool hasValidGame = game != null && GodotObject.IsInstanceValid(game);
        bool hasValidFallback = _fallbackCanvasLayer != null && GodotObject.IsInstanceValid(_fallbackCanvasLayer);

        if (_overlayRoot == null || !GodotObject.IsInstanceValid(_overlayRoot))
        {
            _overlayRoot = CreateFullRectIgnoreControl(OverlayHostStackHelper.OverlayRootName);
        }

        bool rootIsUnderGame = hasValidGame && _overlayRoot.GetParent() == game;
        OverlayHostPlacementAction action = OverlayHostStackHelper.ResolveHostPlacement(
            hasValidGame, hasValidFallback, rootIsUnderGame);

        switch (action)
        {
            case OverlayHostPlacementAction.PromoteFallbackToNGame:
            case OverlayHostPlacementAction.AttachToNGame:
                ReparentRootToNGame(game!);
                break;

            case OverlayHostPlacementAction.AttachFallbackToRoot:
                Node? targetRoot = fallbackRoot;
                if (targetRoot == null || !GodotObject.IsInstanceValid(targetRoot))
                {
                    targetRoot = (Engine.GetMainLoop() as SceneTree)?.Root;
                }
                if (targetRoot != null && GodotObject.IsInstanceValid(targetRoot))
                {
                    _fallbackCanvasLayer = new CanvasLayer
                    {
                        Name = OverlayHostStackHelper.FallbackCanvasLayerName,
                        Layer = OverlayHostStackHelper.FallbackCanvasLayerIndex,
                    };
                    targetRoot.AddChild(_fallbackCanvasLayer);
                    _overlayRoot.GetParent()?.RemoveChild(_overlayRoot);
                    _fallbackCanvasLayer.AddChild(_overlayRoot);
                    _overlayRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                }
                break;

            case OverlayHostPlacementAction.None:
                if (hasValidGame && rootIsUnderGame)
                {
                    AnchorBeforeTransition(game!, _overlayRoot);
                }
                else if (hasValidFallback && _overlayRoot.GetParent() != _fallbackCanvasLayer)
                {
                    _overlayRoot.GetParent()?.RemoveChild(_overlayRoot);
                    _fallbackCanvasLayer!.AddChild(_overlayRoot);
                    _overlayRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                }
                break;
        }

        EnsureScopeRoots(_overlayRoot);
        return _overlayRoot;
    }

    private static Control EnsureScopeRootsAndGet(Control overlayRoot, OverlayScope scope)
    {
        EnsureScopeRoots(overlayRoot);
        return scope switch
        {
            OverlayScope.InRunUnderOverlay => _inRunUnderOverlayRoot!,
            OverlayScope.InRunUnderCapstone => _inRunUnderCapstoneRoot!,
            OverlayScope.Global => _globalRoot!,
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown OverlayScope"),
        };
    }

    private static void EnsureScopeRoots(Control overlayRoot)
    {
        if (_inRunUnderOverlayRoot == null || !GodotObject.IsInstanceValid(_inRunUnderOverlayRoot))
        {
            _inRunUnderOverlayRoot = FindExistingChild(overlayRoot, OverlayHostStackHelper.InRunUnderOverlayRootName)
                ?? CreateFullRectIgnoreControl(OverlayHostStackHelper.InRunUnderOverlayRootName);
        }
        if (_inRunUnderCapstoneRoot == null || !GodotObject.IsInstanceValid(_inRunUnderCapstoneRoot))
        {
            _inRunUnderCapstoneRoot = FindExistingChild(overlayRoot, OverlayHostStackHelper.InRunUnderCapstoneRootName)
                ?? CreateFullRectIgnoreControl(OverlayHostStackHelper.InRunUnderCapstoneRootName);
        }
        if (_globalRoot == null || !GodotObject.IsInstanceValid(_globalRoot))
        {
            _globalRoot = FindExistingChild(overlayRoot, OverlayHostStackHelper.GlobalOverlaysRootName)
                ?? CreateFullRectIgnoreControl(OverlayHostStackHelper.GlobalOverlaysRootName);
        }

        if (_globalRoot.GetParent() != overlayRoot)
        {
            _globalRoot.GetParent()?.RemoveChild(_globalRoot);
            overlayRoot.AddChild(_globalRoot);
            _globalRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }
        if (!_globalRoot.Visible)
        {
            _globalRoot.Visible = true;
        }

        if (TryGetValidRunAndGlobalUi(out NRun? run, out NGlobalUi? globalUi) && run != null && globalUi != null)
        {
            MountInRunRootsIntoGlobalUi(run, globalUi);
        }
        else
        {
            ParkInRunRoots();
        }
    }

    private static void MountInRunRootsIntoGlobalUi(NRun run, NGlobalUi globalUi)
    {
        if (_inRunUnderOverlayRoot == null || !GodotObject.IsInstanceValid(_inRunUnderOverlayRoot)
            || _inRunUnderCapstoneRoot == null || !GodotObject.IsInstanceValid(_inRunUnderCapstoneRoot))
        {
            return;
        }

        ulong runId = run.GetInstanceId();
        if (_hookedRunInstanceId != runId)
        {
            DisconnectRunTreeExiting();
            try
            {
                run.TreeExiting += OnRunTreeExitingAction;
                _hookedRun = run;
                _hookedRunInstanceId = runId;
            }
            catch { }
        }

        // 1. Reparent both into NRun.GlobalUi (if not already there)
        EnsureChildOfParent(_inRunUnderOverlayRoot, globalUi);
        EnsureChildOfParent(_inRunUnderCapstoneRoot, globalUi);

        // 2. Anchor InRunUnderOverlay immediately BEFORE NOverlayStack (fallback: before Capstone, fallback: index 0)
        int overlayIdx = FindDirectChildIndex(globalUi, TryGetOverlaysNode(globalUi));
        int capstoneIdx = FindDirectChildIndex(globalUi, TryGetCapstoneNode(globalUi));
        int underOverlayMove;
        if (overlayIdx >= 0)
        {
            underOverlayMove = OverlayHostStackHelper.ComputeAnchorMoveIndex(
                _inRunUnderOverlayRoot.GetIndex(), globalUi.GetChildCount(), overlayIdx);
        }
        else if (capstoneIdx >= 0)
        {
            underOverlayMove = OverlayHostStackHelper.ComputeAnchorMoveIndex(
                _inRunUnderOverlayRoot.GetIndex(), globalUi.GetChildCount(), capstoneIdx);
        }
        else
        {
            underOverlayMove = _inRunUnderOverlayRoot.GetIndex() == 0 ? -1 : 0;
        }
        if (underOverlayMove >= 0)
        {
            globalUi.MoveChild(_inRunUnderOverlayRoot, underOverlayMove);
        }

        // 3. Re-read indices after step 2, then anchor InRunUnderCapstone immediately BEFORE CapstoneContainer
        //    (fallback: immediately AFTER OverlayScreensContainer, fallback: end of GlobalUi).
        overlayIdx = FindDirectChildIndex(globalUi, TryGetOverlaysNode(globalUi));
        capstoneIdx = FindDirectChildIndex(globalUi, TryGetCapstoneNode(globalUi));
        int underCapstoneMove;
        if (capstoneIdx >= 0)
        {
            underCapstoneMove = OverlayHostStackHelper.ComputeAnchorMoveIndex(
                _inRunUnderCapstoneRoot.GetIndex(), globalUi.GetChildCount(), capstoneIdx);
        }
        else if (overlayIdx >= 0)
        {
            underCapstoneMove = OverlayHostStackHelper.ComputeAfterAnchorMoveIndex(
                _inRunUnderCapstoneRoot.GetIndex(), globalUi.GetChildCount(), overlayIdx);
        }
        else
        {
            underCapstoneMove = OverlayHostStackHelper.ComputeAnchorMoveIndex(
                _inRunUnderCapstoneRoot.GetIndex(), globalUi.GetChildCount(), -1);
        }
        if (underCapstoneMove >= 0)
        {
            globalUi.MoveChild(_inRunUnderCapstoneRoot, underCapstoneMove);
        }

        if (!_inRunUnderOverlayRoot.Visible) _inRunUnderOverlayRoot.Visible = true;
        if (!_inRunUnderCapstoneRoot.Visible) _inRunUnderCapstoneRoot.Visible = true;
    }

    private static void ParkInRunRoots()
    {
        DisconnectRunTreeExiting();

        bool canAttachToOverlayRoot = _overlayRoot != null
            && GodotObject.IsInstanceValid(_overlayRoot)
            && !_overlayRoot.IsQueuedForDeletion();

        ParkSingleRoot(_inRunUnderOverlayRoot, canAttachToOverlayRoot);
        ParkSingleRoot(_inRunUnderCapstoneRoot, canAttachToOverlayRoot);

        if (canAttachToOverlayRoot
            && _inRunUnderOverlayRoot != null && GodotObject.IsInstanceValid(_inRunUnderOverlayRoot)
            && _inRunUnderCapstoneRoot != null && GodotObject.IsInstanceValid(_inRunUnderCapstoneRoot)
            && _globalRoot != null && GodotObject.IsInstanceValid(_globalRoot)
            && _inRunUnderOverlayRoot.GetParent() == _overlayRoot
            && _inRunUnderCapstoneRoot.GetParent() == _overlayRoot
            && _globalRoot.GetParent() == _overlayRoot)
        {
            if (OverlayHostStackHelper.ShouldReorderParkedScopeRoots(
                _inRunUnderOverlayRoot.GetIndex(),
                _inRunUnderCapstoneRoot.GetIndex(),
                _globalRoot.GetIndex()))
            {
                _overlayRoot!.MoveChild(_inRunUnderOverlayRoot, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.InRunUnderOverlay));
                _overlayRoot.MoveChild(_inRunUnderCapstoneRoot, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.InRunUnderCapstone));
                _overlayRoot.MoveChild(_globalRoot, OverlayHostStackHelper.ResolveScopeRootIndex(OverlayScope.Global));
            }
        }
    }

    private static void ParkSingleRoot(Control? ctrl, bool canAttachToOverlayRoot)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl))
        {
            return;
        }
        try
        {
            if (ctrl.Visible) ctrl.Visible = false;
            Node? parent = ctrl.GetParent();
            if (canAttachToOverlayRoot && parent != _overlayRoot)
            {
                parent?.RemoveChild(ctrl);
                _overlayRoot!.AddChild(ctrl);
                ctrl.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            }
        }
        catch { }
    }

    private static void DisconnectRunTreeExiting()
    {
        NRun? prev = _hookedRun;
        _hookedRun = null;
        _hookedRunInstanceId = 0UL;
        if (prev != null && GodotObject.IsInstanceValid(prev))
        {
            try { prev.TreeExiting -= OnRunTreeExitingAction; } catch { }
        }
    }

    private static void EnsureChildOfParent(Control child, Node targetParent)
    {
        Node? prev = child.GetParent();
        if (prev == targetParent)
        {
            return;
        }
        prev?.RemoveChild(child);
        targetParent.AddChild(child);
        child.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
    }

    private static bool TryGetValidRunAndGlobalUi(out NRun? run, out NGlobalUi? globalUi)
    {
        run = null;
        globalUi = null;
        try
        {
            NRun? r = NRun.Instance;
            if (r == null || !GodotObject.IsInstanceValid(r) || !r.IsInsideTree() || r.IsQueuedForDeletion())
            {
                return false;
            }
            NGlobalUi? ui = r.GlobalUi;
            if (ui == null || !GodotObject.IsInstanceValid(ui) || !ui.IsInsideTree() || ui.IsQueuedForDeletion())
            {
                return false;
            }
            run = r;
            globalUi = ui;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Node? TryGetOverlaysNode(NGlobalUi globalUi)
    {
        try { return globalUi.Overlays; } catch { return null; }
    }

    private static Node? TryGetCapstoneNode(NGlobalUi globalUi)
    {
        try { return globalUi.CapstoneContainer; } catch { return null; }
    }

    private static int FindDirectChildIndex(Node parent, Node? anchor)
    {
        while (anchor != null && GodotObject.IsInstanceValid(anchor) && anchor.GetParent() != parent)
        {
            anchor = anchor.GetParent();
        }
        return anchor != null && GodotObject.IsInstanceValid(anchor) && anchor.GetParent() == parent
            ? anchor.GetIndex()
            : -1;
    }

    private static void ReparentRootToNGame(NGame game)
    {
        if (_overlayRoot == null || !GodotObject.IsInstanceValid(_overlayRoot))
        {
            return;
        }

        Node? prevParent = _overlayRoot.GetParent();
        if (prevParent != game)
        {
            prevParent?.RemoveChild(_overlayRoot);
            game.AddChild(_overlayRoot);
            _overlayRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        }

        AnchorBeforeTransition(game, _overlayRoot);

        if (_fallbackCanvasLayer != null && GodotObject.IsInstanceValid(_fallbackCanvasLayer)
            && _fallbackCanvasLayer.GetChildCount() == 0)
        {
            try
            {
                _fallbackCanvasLayer.GetParent()?.RemoveChild(_fallbackCanvasLayer);
                _fallbackCanvasLayer.QueueFree();
            }
            catch { }
            _fallbackCanvasLayer = null;
        }
    }

    private static void AnchorBeforeTransition(NGame game, Control root)
    {
        int anchorIdx = FindTransitionAnchorIndex(game, root);
        int moveIdx = OverlayHostStackHelper.ComputeAnchorMoveIndex(
            root.GetIndex(), game.GetChildCount(), anchorIdx);
        if (moveIdx >= 0)
        {
            game.MoveChild(root, moveIdx);
        }
    }

    private static int FindTransitionAnchorIndex(NGame game, Control root)
    {
        Node? anchor = null;
        try { anchor = game.Transition; } catch { }
        while (anchor != null && GodotObject.IsInstanceValid(anchor) && anchor.GetParent() != game)
        {
            anchor = anchor.GetParent();
        }

        return anchor != null && GodotObject.IsInstanceValid(anchor)
            && anchor.GetParent() == game
            && anchor != root
            ? anchor.GetIndex()
            : -1;
    }

    private static void EnsureHostSorted(Control root, Control host)
    {
        _orderScratch.Clear();
        int count = root.GetChildCount();
        for (int i = 0; i < count; i++)
        {
            _orderScratch.Add(ReadLayerOrder(root.GetChild(i)));
        }
        int moveIdx = OverlayHostStackHelper.ComputeLayerMoveIndex(_orderScratch, host.GetIndex());
        if (moveIdx >= 0)
        {
            root.MoveChild(host, moveIdx);
        }
    }

    private static Control? FindExistingChild(Control root, string hostName)
    {
        Node? existing = root.GetNodeOrNull(hostName);
        return existing is Control ctrl && GodotObject.IsInstanceValid(ctrl) ? ctrl : null;
    }

    private static int ReadLayerOrder(Node node)
    {
        if (node != null && GodotObject.IsInstanceValid(node) && node.HasMeta(LayerOrderMetaKey))
        {
            try { return node.GetMeta(LayerOrderMetaKey).AsInt32(); } catch { }
        }
        return int.MaxValue;
    }

    private static Control CreateFullRectIgnoreControl(string name)
    {
        var ctrl = new Control
        {
            Name = name,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            FocusMode = Control.FocusModeEnum.None,
            ClipContents = false,
        };
        ctrl.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        return ctrl;
    }

    private static int CountSubtree(Node node)
    {
        int count = 1;
        int n = node.GetChildCount();
        for (int i = 0; i < n; i++)
        {
            Node c = node.GetChild(i);
            if (c != null && GodotObject.IsInstanceValid(c))
            {
                count += CountSubtree(c);
            }
        }
        return count;
    }
}
