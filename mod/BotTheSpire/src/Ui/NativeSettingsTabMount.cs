using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Runs;

namespace BotTheSpire.Ui;

/// <summary>
/// Injects a first-party native <c>"BotTheSpire"</c> tab directly into STS2's <c>NSettingsScreen</c>
/// / <c>NSettingsTabManager</c> (both Main Menu → Settings and in-run Esc → Settings).
/// Reuses <see cref="ModOptionsContentPanel"/> as the single source of truth so every control,
/// slider, preset, pill, formula readout, Tutor Surfaces launcher, and Bug Report export stays
/// 100% synchronized with <c>F5</c> <see cref="ModOptionsOverlay"/>.
/// 100% Steam Workshop-safe managed C#; ABI-verified identical across STS2 v0.111.1, v0.114.0, and v0.115.0.
/// </summary>
public static partial class NativeSettingsTabMount
{
    private sealed class TabOriginalMetrics
    {
        public Vector2 BaseSize;
        public Vector2 BaseCustomMinSize;
        public bool HasImage;
        public float ImageAnchorLeft;
        public float ImageAnchorRight;
        public float ImageOffsetLeft;
        public float ImageOffsetRight;
        public TextureRect.ExpandModeEnum ImageExpandMode;
        public TextureRect.StretchModeEnum ImageStretchMode;
        public bool HasOutline;
        public float OutlineAnchorLeft;
        public float OutlineAnchorRight;
        public float OutlineOffsetLeft;
        public float OutlineOffsetRight;
    }

    private sealed class MountedSettingsHost
    {
        public NSettingsScreen Screen = null!;
        public NSettingsTabManager TabManager = null!;
        public NSettingsTab Tab = null!;
        public NSettingsPanel Panel = null!;
        public MarginContainer PadMargin = null!;
        public VBoxContainer HostBox = null!;
        public HBoxContainer HeadRow = null!;
        public Label VersionLbl = null!;
        public Label StatusLbl = null!;
        public Button BugReportBtn = null!;
        public ModOptionsContentPanel Content = null!;
        public float UiScale = 1.0f;
        public Vector2 LastViewportSize;
        public bool FontsAppliedOnce;
        public float BaseTabWidth = 211f;
        public float BaseVisualWidth = 240f;
        public float OverhangLeft = 0f;
        public float OverhangRight = 0f;
        public float BaseTabHeight = 64f;
        public bool BaseMetricsCaptured;
        public int NeedsLayoutFrames = 4;
        public int LastLayoutTabCount;
        public Vector2 LastTabParentSize;
        public float LastTabParentGlobalX;
        public Vector2 LastTabManagerSize;
        public float ExtraFitScale = 1.0f;
        public readonly Dictionary<ulong, TabOriginalMetrics> TabMetrics = new();

        public bool IsValid =>
            GodotObject.IsInstanceValid(Screen)
            && GodotObject.IsInstanceValid(TabManager)
            && GodotObject.IsInstanceValid(Tab)
            && GodotObject.IsInstanceValid(Panel);

        public bool IsBtsTabSelected =>
            IsValid
            && Screen.IsVisibleInTree()
            && ReferenceEquals(TabManager._currentTab, Tab)
            && Panel.Visible;
    }

    private static readonly List<MountedSettingsHost> Hosts = new();
    private static bool _scaleSubscribed;

    public static void EnsureMounted(NSettingsScreen? screen)
    {
        if (screen == null || !GodotObject.IsInstanceValid(screen))
        {
            return;
        }

        PruneInvalid();
        EnsureScaleSubscription();

        MountedSettingsHost? existing = FindHost(screen);
        if (existing != null)
        {
            ApplyTabBarLayout(existing);
            ApplyHostChromeScale(existing);
            RefreshHost(existing);
            return;
        }

        if (Entry.Config == null || Entry.Coordinator == null)
        {
            return;
        }

        try
        {
            NSettingsTabManager? tm = screen._settingsTabManager;
            if (tm == null || !GodotObject.IsInstanceValid(tm) || tm._tabs == null || tm._tabs.Count == 0)
            {
                Log.Warn("[NativeSettingsTabMount] NSettingsTabManager or _tabs not ready; skipping native tab mount.");
                return;
            }

            // Pick the first existing native tab/panel pair (General) as the visual template.
            NSettingsTab? templateTab = null;
            NSettingsPanel? templatePanel = null;
            foreach (KeyValuePair<NSettingsTab, NSettingsPanel> kv in tm._tabs)
            {
                if (kv.Key != null && GodotObject.IsInstanceValid(kv.Key)
                    && kv.Value != null && GodotObject.IsInstanceValid(kv.Value))
                {
                    templateTab = kv.Key;
                    templatePanel = kv.Value;
                    break;
                }
            }
            if (templateTab == null || templatePanel == null)
            {
                return;
            }

            Node? tabParent = templateTab.GetParent();
            Node? panelParent = templatePanel.GetParent();
            if (tabParent == null || !GodotObject.IsInstanceValid(tabParent)
                || panelParent == null || !GodotObject.IsInstanceValid(panelParent))
            {
                return;
            }

            // Guard against re-adding if an earlier node still exists on this screen.
            if (tabParent.GetNodeOrNull(NativeSettingsTabLayout.TabNodeName) != null)
            {
                return;
            }

            Sts2Theme.EnsureFontsLoaded();

            // 1. Duplicate STS2's native NSettingsTab WITHOUT signals so General's Released handler isn't copied.
            Node dupNode = templateTab.Duplicate((int)(Node.DuplicateFlags.Groups | Node.DuplicateFlags.Scripts));
            if (dupNode is not NSettingsTab btsTab)
            {
                dupNode.QueueFree();
                return;
            }

            btsTab.Name = NativeSettingsTabLayout.TabNodeName;
            btsTab.Visible = true;
            btsTab.FocusMode = templateTab.FocusMode;

            tabParent.AddChild(btsTab);

            // Place right after the last native tab (before RightTabIcon if they share a parent).
            if (tm._rightTabIcon is Node rightIcon
                && GodotObject.IsInstanceValid(rightIcon)
                && ReferenceEquals(rightIcon.GetParent(), tabParent))
            {
                tabParent.MoveChild(btsTab, Math.Max(0, rightIcon.GetIndex()));
            }

            // Clone _image's ShaderMaterial so hovering BotTheSpire never mutates General's shader state.
            // Keep the duplicated native tab plate texture untouched (identical clean plate to General/Graphics/Sound/Input).
            if (btsTab._image != null && GodotObject.IsInstanceValid(btsTab._image))
            {
                if (btsTab._image.Material is Material mat)
                {
                    Material clonedMat = (Material)mat.Duplicate();
                    btsTab._image.Material = clonedMat;
                    if (clonedMat is ShaderMaterial shaderMat)
                    {
                        btsTab._hsv = shaderMat;
                    }
                }
            }

            btsTab.SetLabel(NativeSettingsTabLayout.TabLabel);
            if (btsTab._label != null && GodotObject.IsInstanceValid(btsTab._label))
            {
                btsTab._label.AutoSizeEnabled = true;
            }
            btsTab.Deselect();

            // 2. Construct a clean native NSettingsPanel matching STS2's scroll contract (requires child "VBoxContainer").
            NSettingsPanel btsPanel = new NSettingsPanel
            {
                Name = NativeSettingsTabLayout.PanelNodeName,
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                AnchorLeft = templatePanel.AnchorLeft,
                AnchorTop = templatePanel.AnchorTop,
                AnchorRight = templatePanel.AnchorRight,
                AnchorBottom = templatePanel.AnchorBottom,
                OffsetLeft = templatePanel.OffsetLeft,
                OffsetTop = templatePanel.OffsetTop,
                OffsetRight = templatePanel.OffsetRight,
                OffsetBottom = templatePanel.OffsetBottom,
                SizeFlagsHorizontal = templatePanel.SizeFlagsHorizontal,
                _minPadding = Math.Max(48f, templatePanel._minPadding),
            };

            VBoxContainer panelVbox = new VBoxContainer
            {
                Name = "VBoxContainer",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                AnchorLeft = 0f,
                AnchorTop = 0f,
                AnchorRight = 1f,
                AnchorBottom = 0f,
                OffsetLeft = 0f,
                OffsetTop = 0f,
                OffsetRight = 0f,
                OffsetBottom = 0f,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            panelVbox.AddThemeConstantOverride("separation", 0);
            btsPanel.AddChild(panelVbox);

            MarginContainer padMargin = new MarginContainer
            {
                Name = "BotTheSpireMargin",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            panelVbox.AddChild(padMargin);

            VBoxContainer hostBox = new VBoxContainer
            {
                Name = "BotTheSpireSettingsBody",
                SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            hostBox.AddThemeConstantOverride("separation", 8);
            padMargin.AddChild(hostBox);

            // Header bar: BotTheSpire vX.Y.Z (<sha>) + status + Bug Report
            HBoxContainer headRow = new HBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            headRow.AddThemeConstantOverride("separation", 20);
            hostBox.AddChild(headRow);

            VBoxContainer titleCol = new VBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            titleCol.AddThemeConstantOverride("separation", 1);
            headRow.AddChild(titleCol);

            Label versionLbl = new Label
            {
                Text = $"BotTheSpire {Entry.ModVersionFullBadge}",
                TooltipText = "Single source of truth — synced live with F5 BotTheSpire Options.",
                MouseFilter = Control.MouseFilterEnum.Pass,
            };
            titleCol.AddChild(versionLbl);

            Label statusLbl = new Label
            {
                Text = NativeSettingsTabLayout.DefaultStatusText,
                ClipText = true,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Sts2Theme.MarkSubtleHint(statusLbl);
            titleCol.AddChild(statusLbl);

            Button bugBtn = new Button
            {
                Text = "🐞 Report Bug (BotTheSpire)",
                TooltipText = "Open the BotTheSpire (community mod) bug-report popup to add a note and upload or save a redacted zip.",
                FocusMode = Control.FocusModeEnum.None,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            };
            headRow.AddChild(bugBtn);

            MountedSettingsHost host = new MountedSettingsHost
            {
                Screen = screen,
                TabManager = tm,
                Tab = btsTab,
                Panel = btsPanel,
                PadMargin = padMargin,
                HostBox = hostBox,
                HeadRow = headRow,
                VersionLbl = versionLbl,
                StatusLbl = statusLbl,
                BugReportBtn = bugBtn,
            };

            ModOptionsContentPanel content = new ModOptionsContentPanel(
                Entry.Config,
                Entry.ConfigPath,
                Entry.Coordinator,
                setStatus: text =>
                {
                    if (GodotObject.IsInstanceValid(host.StatusLbl))
                    {
                        host.StatusLbl.Text = text;
                    }
                },
                onOpenSquad: () => OpenSquadFromSettings(host),
                onLayoutChanged: () => SchedulePanelSizeRefresh(host),
                onChromeScaleChanged: () => ApplyHostChromeScale(host),
                onSelfMutated: () => Entry.OptionsOverlay?.RefreshIfVisible(),
                getViewportSize: () => GetViewportSize(host.Screen));
            host.Content = content;

            bugBtn.Pressed += content.ExportBugReport;

            hostBox.AddChild(content.TabBar);
            hostBox.AddChild(new ColorRect
            {
                Color = Sts2Theme.HairlineDivider,
                CustomMinimumSize = new Vector2(0, 1),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            });
            hostBox.AddChild(content.ContentBox);

            panelParent.AddChild(btsPanel);

            // 3. Register with NSettingsTabManager._tabs & connect Released -> SwitchTabTo.
            tm._tabs[btsTab] = btsPanel;
            btsTab.Released += _ =>
            {
                if (!host.IsValid) return;
                Entry.OptionsOverlay?.Close();
                Entry.BotHub?.Close();
                Entry.Comms?.CloseAll();
                host.TabManager.SwitchTabTo(host.Tab);
                host.NeedsLayoutFrames = 4;
                ApplyTabBarLayout(host);
                RefreshHost(host);
            };

            // Capture baseline tab sizing before applying spacing/width adjustments.
            CaptureBaseTabMetrics(host, tabParent);

            Hosts.Add(host);
            host.NeedsLayoutFrames = 4;
            ApplyHostChromeScale(host);
            RefreshHost(host);
            ApplyTabBarLayout(host);

            Callable.From(() =>
            {
                if (!host.IsValid) return;
                host.NeedsLayoutFrames = Math.Max(host.NeedsLayoutFrames, 3);
                CaptureBaseTabMetrics(host, tabParent);
                ApplyTabBarLayout(host);
                ApplyHostChromeScale(host);
                RefreshPanelSize(host);
            }).CallDeferred();

            Log.Info($"[NativeSettingsTabMount] Mounted native '{NativeSettingsTabLayout.TabLabel}' tab inside {screen.Name} (total tabs={tm._tabs.Count}).");
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] EnsureMounted failed: {e.Message}");
        }
    }

    public static void OnSettingsOpened(NSettingsScreen? screen)
    {
        if (screen == null || !GodotObject.IsInstanceValid(screen)) return;
        try
        {
            EnsureMounted(screen);
            MountedSettingsHost? host = FindHost(screen);
            if (host == null || !host.IsValid) return;
            host.NeedsLayoutFrames = 4;
            ApplyTabBarLayout(host);
            ApplyHostChromeScale(host);
            RefreshHost(host);

            Callable.From(() =>
            {
                if (!host.IsValid) return;
                host.NeedsLayoutFrames = Math.Max(host.NeedsLayoutFrames, 3);
                ApplyTabBarLayout(host);
                SyncTabPivots(host);
                RefreshPanelSize(host);
            }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] OnSettingsOpened failed: {e.Message}");
        }
    }

    public static void OnTabChanged(NSettingsScreen? screen)
    {
        if (screen == null || !GodotObject.IsInstanceValid(screen)) return;
        try
        {
            MountedSettingsHost? host = FindHost(screen);
            if (host == null || !host.IsValid) return;
            host.NeedsLayoutFrames = Math.Max(host.NeedsLayoutFrames, 3);
            ApplyTabBarLayout(host);
            SyncTabPivots(host);
            if (ReferenceEquals(host.TabManager._currentTab, host.Tab))
            {
                Entry.OptionsOverlay?.Close();
                ApplyHostChromeScale(host);
                RefreshHost(host);
                SchedulePanelSizeRefresh(host);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] OnTabChanged failed: {e.Message}");
        }
    }

    public static void OnSettingsClosed(NSettingsScreen? screen)
    {
        if (screen == null || !GodotObject.IsInstanceValid(screen)) return;
        try
        {
            MountedSettingsHost? host = FindHost(screen);
            host?.Content.ResetTransientState();
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] OnSettingsClosed failed: {e.Message}");
        }
    }

    public static void RefreshIfVisible()
    {
        PruneInvalid();
        for (int i = 0; i < Hosts.Count; i++)
        {
            MountedSettingsHost host = Hosts[i];
            if (!host.IsValid || host.Content.SuppressSelfRefresh) continue;
            if (host.IsBtsTabSelected)
            {
                RefreshHost(host);
                SchedulePanelSizeRefresh(host);
            }
        }
    }

    public static void Tick()
    {
        if (Hosts.Count == 0) return;
        PruneInvalid();
        for (int i = 0; i < Hosts.Count; i++)
        {
            MountedSettingsHost host = Hosts[i];
            if (!host.IsValid || !host.Screen.IsVisibleInTree()) continue;
            try
            {
                Vector2 vp = GetViewportSize(host.Screen);
                float desiredScale = Entry.Config != null ? Sts2Theme.GetEffectiveUiScale(vp, Entry.Config) : 1.0f;
                Node? tabParent = host.Tab.GetParent();
                Vector2 parentSize = tabParent is Control pc && GodotObject.IsInstanceValid(pc) ? pc.Size : Vector2.Zero;
                float parentGlobalX = tabParent is Control pcg && GodotObject.IsInstanceValid(pcg) ? GetGlobalOriginX(pcg) : 0f;
                Vector2 tmSize = host.TabManager.Size;
                bool layoutDrifted = parentSize != host.LastTabParentSize
                    || MathF.Abs(parentGlobalX - host.LastTabParentGlobalX) > 1.0f
                    || tmSize != host.LastTabManagerSize;

                if (!host.FontsAppliedOnce && Sts2Theme.BodyFont != null)
                {
                    host.FontsAppliedOnce = true;
                    host.NeedsLayoutFrames = Math.Max(host.NeedsLayoutFrames, 3);
                    ApplyTabBarLayout(host);
                    ApplyHostChromeScale(host);
                    if (host.IsBtsTabSelected)
                    {
                        RefreshHost(host);
                    }
                }
                else if (vp != host.LastViewportSize || Math.Abs(desiredScale - host.UiScale) > 0.01f)
                {
                    host.ExtraFitScale = 1.0f;
                    host.NeedsLayoutFrames = Math.Max(host.NeedsLayoutFrames, 3);
                    ApplyTabBarLayout(host);
                    ApplyHostChromeScale(host);
                    if (host.IsBtsTabSelected)
                    {
                        RefreshHost(host);
                    }
                }
                else if (host.NeedsLayoutFrames > 0 || layoutDrifted)
                {
                    ApplyTabBarLayout(host);
                    EnforceGlobalViewportBounds(host, tabParent, vp);
                    if (host.NeedsLayoutFrames > 0) host.NeedsLayoutFrames--;
                }
                else
                {
                    SyncTabPivots(host);
                    EnforceGlobalViewportBounds(host, tabParent, vp);
                }

                if (host.IsBtsTabSelected)
                {
                    host.Content.TickPeriodic();
                }
            }
            catch (Exception e)
            {
                Log.Warn($"[NativeSettingsTabMount] Tick error: {e.Message}");
            }
        }
    }

    public static void Shutdown()
    {
        if (_scaleSubscribed)
        {
            Sts2Theme.UiScaleChanged -= OnUiScaleChanged;
            _scaleSubscribed = false;
        }
        Hosts.Clear();
    }

    private static TabOriginalMetrics CaptureTabOriginalMetrics(MountedSettingsHost host, NSettingsTab tab)
    {
        ulong id = tab.GetInstanceId();
        if (host.TabMetrics.TryGetValue(id, out TabOriginalMetrics? existing))
        {
            // Backfill BaseSize once the tab completes its first layout pass (> 20px wide).
            if (existing.BaseSize.X <= 20f && tab.Size.X > 20f)
            {
                existing.BaseSize = tab.Size;
            }
            return existing;
        }

        TabOriginalMetrics m = new TabOriginalMetrics
        {
            BaseSize = tab.Size,
            BaseCustomMinSize = tab.CustomMinimumSize,
        };
        if (tab._image is TextureRect img && GodotObject.IsInstanceValid(img))
        {
            m.HasImage = true;
            m.ImageAnchorLeft = img.AnchorLeft;
            m.ImageAnchorRight = img.AnchorRight;
            m.ImageOffsetLeft = img.OffsetLeft;
            m.ImageOffsetRight = img.OffsetRight;
            m.ImageExpandMode = img.ExpandMode;
            m.ImageStretchMode = img.StretchMode;
        }
        if (tab._outline is Control outline && GodotObject.IsInstanceValid(outline))
        {
            m.HasOutline = true;
            m.OutlineAnchorLeft = outline.AnchorLeft;
            m.OutlineAnchorRight = outline.AnchorRight;
            m.OutlineOffsetLeft = outline.OffsetLeft;
            m.OutlineOffsetRight = outline.OffsetRight;
        }
        host.TabMetrics[id] = m;
        return m;
    }

    private static void GetUnscaledLocalXBounds(NSettingsTab tab, Control child, out float minX, out float maxX)
    {
        try
        {
            if (ReferenceEquals(child.GetParent(), tab))
            {
                minX = child.Position.X;
                maxX = child.Position.X + child.Size.X * MathF.Abs(child.Scale.X);
                return;
            }
            Transform2D tabXf = tab.GetGlobalTransformWithCanvas();
            if (MathF.Abs(tabXf.Determinant()) > 0.0001f)
            {
                Transform2D rel = tabXf.AffineInverse() * child.GetGlobalTransformWithCanvas();
                Vector2 p0 = rel * Vector2.Zero;
                Vector2 p1 = rel * child.Size;
                minX = Math.Min(p0.X, p1.X);
                maxX = Math.Max(p0.X, p1.X);
                return;
            }
        }
        catch { }
        minX = 0f;
        maxX = tab.Size.X;
    }

    private static void CaptureBaseTabMetrics(MountedSettingsHost host, Node tabParent)
    {
        if (host.BaseMetricsCaptured) return;

        float maxSlotW = 0f;
        float maxVisualW = 0f;
        float maxOverLeft = 0f;
        float maxOverRight = 0f;
        float maxH = 0f;

        int childCount = tabParent.GetChildCount();
        bool hasUnselected = false;
        for (int i = 0; i < childCount; i++)
        {
            if (tabParent.GetChild(i) is NSettingsTab cand && GodotObject.IsInstanceValid(cand) && cand.Visible
                && !ReferenceEquals(host.TabManager._currentTab, cand) && cand.Size.X > 40f)
            {
                hasUnselected = true;
                break;
            }
        }
        for (int i = 0; i < childCount; i++)
        {
            if (tabParent.GetChild(i) is not NSettingsTab t || !GodotObject.IsInstanceValid(t) || !t.Visible)
            {
                continue;
            }
            if (hasUnselected && ReferenceEquals(host.TabManager._currentTab, t))
            {
                continue;
            }
            TabOriginalMetrics orig = CaptureTabOriginalMetrics(host, t);
            float scaleNorm = (t.Scale.X > 0.5f && MathF.Abs(t.Scale.X - 1f) > 0.01f) ? t.Scale.X : 1f;
            float slotW = (orig.BaseSize.X > 40f ? orig.BaseSize.X : (t.Size.X > 40f ? t.Size.X : orig.BaseCustomMinSize.X)) / scaleNorm;
            float slotH = orig.BaseSize.Y > 16f ? orig.BaseSize.Y : (t.Size.Y > 16f ? t.Size.Y : orig.BaseCustomMinSize.Y);
            if (slotW <= 40f) continue;

            float minX = 0f;
            float maxX = slotW;
            if (t._image is Control img && GodotObject.IsInstanceValid(img) && img.Size.X > 20f)
            {
                GetUnscaledLocalXBounds(t, img, out float iMin, out float iMax);
                if (iMin < minX) minX = iMin;
                if (iMax > maxX) maxX = iMax;
            }
            if (t._outline is Control outline && GodotObject.IsInstanceValid(outline) && outline.Size.X > 20f)
            {
                GetUnscaledLocalXBounds(t, outline, out float oMin, out float oMax);
                if (oMin < minX) minX = oMin;
                if (oMax > maxX) maxX = oMax;
            }

            float oLeft = Math.Max(0f, -minX);
            float oRight = Math.Max(0f, maxX - slotW);
            float visW = slotW + oLeft + oRight;

            if (slotW > maxSlotW) maxSlotW = slotW;
            if (visW > maxVisualW) maxVisualW = visW;
            if (oLeft > maxOverLeft) maxOverLeft = oLeft;
            if (oRight > maxOverRight) maxOverRight = oRight;
            if (slotH > maxH) maxH = slotH;
        }

        if (maxSlotW > 40f)
        {
            host.BaseTabWidth = maxSlotW;
            host.OverhangLeft = maxOverLeft;
            host.OverhangRight = maxOverRight;
            host.BaseVisualWidth = Math.Max(maxSlotW + maxOverLeft + maxOverRight, maxVisualW);
            host.BaseTabHeight = Math.Max(36f, maxH);
            host.BaseMetricsCaptured = true;
        }
    }

    private static void ApplyTabVisualFit(NSettingsTab tab, TabOriginalMetrics orig, NativeSettingsTabBarPlan plan)
    {
        bool shrinking = plan.ScaleX < 0.99f;
        if (orig.HasImage && tab._image is TextureRect img && GodotObject.IsInstanceValid(img))
        {
            if (shrinking)
            {
                img.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;
                img.StretchMode = TextureRect.StretchModeEnum.Scale;
                if (orig.ImageOffsetLeft < -0.5f || orig.ImageOffsetRight > 0.5f)
                {
                    img.OffsetLeft = orig.ImageOffsetLeft * plan.ScaleX;
                    img.OffsetRight = orig.ImageOffsetRight * plan.ScaleX;
                }
            }
            else
            {
                img.ExpandMode = orig.ImageExpandMode;
                img.StretchMode = orig.ImageStretchMode;
                img.OffsetLeft = orig.ImageOffsetLeft;
                img.OffsetRight = orig.ImageOffsetRight;
            }
        }
        if (orig.HasOutline && tab._outline is Control outline && GodotObject.IsInstanceValid(outline))
        {
            if (shrinking && (orig.OutlineOffsetLeft < -0.5f || orig.OutlineOffsetRight > 0.5f))
            {
                outline.OffsetLeft = orig.OutlineOffsetLeft * plan.ScaleX;
                outline.OffsetRight = orig.OutlineOffsetRight * plan.ScaleX;
            }
            else
            {
                outline.OffsetLeft = orig.OutlineOffsetLeft;
                outline.OffsetRight = orig.OutlineOffsetRight;
            }
        }
    }

    private static void SyncTabPivots(MountedSettingsHost host)
    {
        if (!host.IsValid) return;
        Node? tabParent = host.Tab.GetParent();
        if (tabParent == null || !GodotObject.IsInstanceValid(tabParent)) return;
        int childCount = tabParent.GetChildCount();
        for (int i = 0; i < childCount; i++)
        {
            if (tabParent.GetChild(i) is NSettingsTab t && GodotObject.IsInstanceValid(t) && t.Visible && t.Size.X > 8f && t.Size.Y > 8f)
            {
                Vector2 center = t.Size * 0.5f;
                if (MathF.Abs(t.PivotOffset.X - center.X) > 0.5f || MathF.Abs(t.PivotOffset.Y - center.Y) > 0.5f)
                {
                    t.PivotOffset = center;
                }
            }
        }
    }

    private static float GetGlobalOriginX(Control c)
    {
        try
        {
            return (c.GetGlobalTransformWithCanvas() * Vector2.Zero).X;
        }
        catch
        {
            return c.GlobalPosition.X;
        }
    }

    private static float ToLocalX(Control target, float globalX)
    {
        try
        {
            Transform2D xf = target.GetGlobalTransformWithCanvas();
            if (MathF.Abs(xf.Determinant()) > 0.0001f)
            {
                float originY = (xf * Vector2.Zero).Y;
                return (xf.AffineInverse() * new Vector2(globalX, originY)).X;
            }
        }
        catch { }
        return globalX;
    }

    private static void EnforceGlobalViewportBounds(MountedSettingsHost host, Node? tabParent, Vector2 vp)
    {
        if (tabParent == null || !GodotObject.IsInstanceValid(tabParent) || vp.X < 200f) return;
        try
        {
            float minX = float.PositiveInfinity;
            float maxRight = float.NegativeInfinity;
            int visibleTabs = 0;
            int childCount = tabParent.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                if (tabParent.GetChild(i) is NSettingsTab t && GodotObject.IsInstanceValid(t) && t.IsVisibleInTree())
                {
                    Rect2 r = Sts2Theme.GetScreenRect(t);
                    if (r.Size.X <= 1f) continue;
                    if (r.Position.X < minX) minX = r.Position.X;
                    if (r.End.X > maxRight) maxRight = r.End.X;
                    visibleTabs++;
                }
            }
            if (visibleTabs == 0 || !float.IsFinite(minX) || !float.IsFinite(maxRight)) return;

            float margin = NativeSettingsTabLayout.DefaultViewportOuterMargin;
            float allowedSpan = Math.Max(120f, vp.X - 2f * margin);
            float actualSpan = maxRight - minX;
            if (actualSpan > allowedSpan + 1.0f && host.ExtraFitScale > 0.45f)
            {
                float ratio = Math.Clamp(allowedSpan / actualSpan, 0.45f, 0.98f);
                host.ExtraFitScale = Math.Max(0.45f, host.ExtraFitScale * ratio);
                ApplyTabBarLayout(host);
                return;
            }

            float actualCenter = (minX + maxRight) * 0.5f;
            float vpCenter = vp.X * 0.5f;
            float shiftGlobalX = vpCenter - actualCenter;

            // Clamp shift so even after centering, neither edge violates [margin, vp.X - margin].
            if (minX + shiftGlobalX < margin) shiftGlobalX = margin - minX;
            if (maxRight + shiftGlobalX > vp.X - margin) shiftGlobalX = (vp.X - margin) - maxRight;

            if (MathF.Abs(shiftGlobalX) > 2.0f && tabParent is BoxContainer box)
            {
                if (box.GetParent() is Control bp && GodotObject.IsInstanceValid(bp) && bp is not Container)
                {
                    float localDelta = ToLocalX(bp, vpCenter + shiftGlobalX) - ToLocalX(bp, vpCenter);
                    box.OffsetLeft += localDelta;
                    box.OffsetRight += localDelta;
                    box.QueueSort();
                }
            }
        }
        catch { }
    }

    private static void ApplyTabBarLayout(MountedSettingsHost host)
    {
        if (!host.IsValid) return;
        try
        {
            Node? tabParent = host.Tab.GetParent();
            if (tabParent == null || !GodotObject.IsInstanceValid(tabParent)) return;

            CaptureBaseTabMetrics(host, tabParent);

            List<NSettingsTab> tabs = new List<NSettingsTab>(8);
            int extraBoxItemCount = 0;
            float extraBoxItemWidth = 0f;
            int childCount = tabParent.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                Node child = tabParent.GetChild(i);
                if (child is NSettingsTab t && GodotObject.IsInstanceValid(t) && t.Visible)
                {
                    tabs.Add(t);
                    CaptureTabOriginalMetrics(host, t);
                }
                else if (tabParent is BoxContainer && child is Control extra && GodotObject.IsInstanceValid(extra) && extra.Visible)
                {
                    extraBoxItemCount++;
                    extraBoxItemWidth += extra.Size.X > 1f ? extra.Size.X : Math.Max(0f, extra.CustomMinimumSize.X);
                }
            }
            if (tabs.Count == 0) return;

            Vector2 vp = GetViewportSize(host.Screen);
            float vpCenterX = vp.X * 0.5f;

            Control? leftIcon = host.TabManager._leftTabIcon as Control;
            Control? rightIcon = host.TabManager._rightTabIcon as Control;
            bool hasLeftIcon = leftIcon != null && GodotObject.IsInstanceValid(leftIcon);
            bool hasRightIcon = rightIcon != null && GodotObject.IsInstanceValid(rightIcon);
            bool leftInParent = hasLeftIcon && ReferenceEquals(leftIcon!.GetParent(), tabParent);
            bool rightInParent = hasRightIcon && ReferenceEquals(rightIcon!.GetParent(), tabParent);

            float leftIconW = hasLeftIcon ? (leftIcon!.Size.X > 1f ? leftIcon.Size.X : 48f) : 0f;
            float rightIconW = hasRightIcon ? (rightIcon!.Size.X > 1f ? rightIcon.Size.X : 48f) : 0f;
            float leftReserve = hasLeftIcon ? leftIconW + 16f : 0f;
            float rightReserve = hasRightIcon ? rightIconW + 16f : 0f;

            float fitScale = Math.Clamp(host.ExtraFitScale, 0.45f, 1.0f);
            float effectiveSlotW = host.BaseTabWidth * fitScale;
            float effectiveVisW = host.BaseVisualWidth * fitScale;

            // Keep all 5 tabs centered symmetrically on vp.X / 2 inside [24, vp.X - 24],
            // explicitly budgeting any extra BoxContainer children (e.g. L/R icons) and hover scale.
            NativeSettingsCenteredBarPlan centered = NativeSettingsTabLayout.ComputeViewportCenteredTabBarPlan(
                viewportWidth: vp.X,
                totalTabCount: tabs.Count,
                slotWidth: effectiveSlotW,
                visualTabWidth: effectiveVisW,
                outerMargin: NativeSettingsTabLayout.DefaultViewportOuterMargin,
                leftReserve: leftReserve,
                rightReserve: rightReserve,
                extraBoxItemCount: tabParent is BoxContainer ? extraBoxItemCount : 0,
                extraBoxItemWidth: tabParent is BoxContainer ? extraBoxItemWidth : 0f,
                preferredClearGap: NativeSettingsTabLayout.DefaultPreferredClearGap,
                minClearGap: NativeSettingsTabLayout.DefaultMinClearGap,
                hoverScale: NativeSettingsTabLayout.DefaultHoverScaleHeadroom);
            NativeSettingsTabBarPlan plan = centered.Plan;

            float slotW = centered.SlotWidth;
            for (int i = 0; i < tabs.Count; i++)
            {
                NSettingsTab t = tabs[i];
                TabOriginalMetrics orig = CaptureTabOriginalMetrics(host, t);
                float baseH = orig.BaseCustomMinSize.Y > 8f ? orig.BaseCustomMinSize.Y : (orig.BaseSize.Y > 8f ? orig.BaseSize.Y : host.BaseTabHeight);
                t.CustomMinimumSize = new Vector2(slotW, baseH);
                t.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
                ApplyTabVisualFit(t, orig, plan);
                if (t._label != null && GodotObject.IsInstanceValid(t._label))
                {
                    t._label.AutoSizeEnabled = true;
                }
                float pivotH = t.Size.Y > 8f ? t.Size.Y : baseH;
                t.PivotOffset = new Vector2(slotW * 0.5f, pivotH * 0.5f);
            }

            if (tabParent is BoxContainer box)
            {
                box.Alignment = BoxContainer.AlignmentMode.Center;
                box.GrowHorizontal = Control.GrowDirection.Both;
                box.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
                box.AddThemeConstantOverride("separation", centered.SeparationPx);

                if (box.GetParent() is Control bp && GodotObject.IsInstanceValid(bp) && bp is not Container)
                {
                    // Anchor explicitly to viewport center converted into bp's local coordinate space
                    // so the 5-tab bar never shifts rightward regardless of bp's width or global offset.
                    float localCenterX = ToLocalX(bp, vpCenterX);
                    float localMinX = ToLocalX(bp, NativeSettingsTabLayout.DefaultViewportOuterMargin);
                    float localMaxX = ToLocalX(bp, vp.X - NativeSettingsTabLayout.DefaultViewportOuterMargin);
                    float half = centered.TotalBarWidth * 0.5f;
                    box.AnchorLeft = 0f;
                    box.AnchorRight = 0f;
                    box.OffsetLeft = localCenterX - half;
                    box.OffsetRight = localCenterX + half;

                    if (hasLeftIcon && !leftInParent && ReferenceEquals(leftIcon!.GetParent(), bp))
                    {
                        leftIcon.Position = new Vector2(Math.Max(localMinX, localCenterX - half - leftIconW - 12f), leftIcon.Position.Y);
                    }
                    if (hasRightIcon && !rightInParent && ReferenceEquals(rightIcon!.GetParent(), bp))
                    {
                        rightIcon.Position = new Vector2(Math.Min(localMaxX - rightIconW, localCenterX + half + 12f), rightIcon.Position.Y);
                    }
                }
                box.QueueSort();
            }
            else if (tabParent is Control pc)
            {
                float visualLeftGlobal = centered.TabsLeftX;
                float scaledOverLeft = host.OverhangLeft * fitScale * plan.ScaleX;
                for (int i = 0; i < tabs.Count; i++)
                {
                    NSettingsTab t = tabs[i];
                    float txGlobal = visualLeftGlobal + scaledOverLeft + i * (plan.VisualTabWidth + plan.VisualGap);
                    float txLocal = ToLocalX(pc, txGlobal);
                    float th = t.Size.Y > 8f ? t.Size.Y : host.BaseTabHeight;
                    t.Position = new Vector2(MathF.Round(txLocal), t.Position.Y);
                    t.Size = new Vector2(slotW, th);
                    t.PivotOffset = new Vector2(slotW * 0.5f, th * 0.5f);
                }
                float minGlobal = NativeSettingsTabLayout.DefaultViewportOuterMargin;
                float maxGlobal = vp.X - NativeSettingsTabLayout.DefaultViewportOuterMargin;
                if (hasLeftIcon && leftInParent)
                {
                    float lx = Math.Max(minGlobal, visualLeftGlobal - leftIconW - 12f);
                    leftIcon!.Position = new Vector2(ToLocalX(pc, lx), leftIcon.Position.Y);
                }
                if (hasRightIcon && rightInParent)
                {
                    float rx = Math.Min(maxGlobal - rightIconW, centered.TabsRightX + 12f);
                    rightIcon!.Position = new Vector2(ToLocalX(pc, rx), rightIcon.Position.Y);
                }
            }

            host.LastLayoutTabCount = tabs.Count;
            host.LastTabParentSize = tabParent is Control tp ? tp.Size : Vector2.Zero;
            host.LastTabParentGlobalX = tabParent is Control tpg ? GetGlobalOriginX(tpg) : 0f;
            host.LastTabManagerSize = host.TabManager.Size;
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] ApplyTabBarLayout failed: {e.Message}");
        }
    }

    private static MountedSettingsHost? FindHost(NSettingsScreen screen)
    {
        for (int i = 0; i < Hosts.Count; i++)
        {
            if (ReferenceEquals(Hosts[i].Screen, screen))
            {
                return Hosts[i];
            }
        }
        return null;
    }

    private static void PruneInvalid()
    {
        for (int i = Hosts.Count - 1; i >= 0; i--)
        {
            if (!Hosts[i].IsValid)
            {
                Hosts.RemoveAt(i);
            }
        }
    }

    private static Vector2 GetViewportSize(Node node)
    {
        try
        {
            Viewport? vp = node.GetViewport();
            if (vp != null)
            {
                Vector2 sz = vp.GetVisibleRect().Size;
                if (sz.X > 64f && sz.Y > 64f) return sz;
            }
        }
        catch { }
        return new Vector2(1920f, 1080f);
    }
}
