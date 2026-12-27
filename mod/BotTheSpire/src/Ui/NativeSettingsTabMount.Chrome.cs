using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Runs;

namespace BotTheSpire.Ui;

public static partial class NativeSettingsTabMount
{
#if !WORKSHOP_BUILD
    internal static bool IsTabVisibleForDevApi() => GetVisibleHost() != null;

    internal static bool IsBtsTabSelectedForDevApi()
    {
        MountedSettingsHost? h = GetVisibleHost();
        return h != null && h.IsBtsTabSelected;
    }

    internal static Control? GetTabControlForDevApi() => GetVisibleHost()?.Tab;

    internal static Rect2? GetTabRectForDevApi()
    {
        MountedSettingsHost? h = GetVisibleHost();
        return h != null && GodotObject.IsInstanceValid(h.Tab) && h.Tab.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(h.Tab)
            : null;
    }

    internal static (List<(string Name, string Label, bool Selected, Rect2 Rect, Rect2 VisualRect)> Tabs, double MaxOverlapPx2) GetSettingsTabsTelemetryForDevApi()
    {
        List<(string Name, string Label, bool Selected, Rect2 Rect, Rect2 VisualRect)> rows = new();
        MountedSettingsHost? h = GetVisibleHost();
        if (h == null || !h.IsValid) return (rows, 0.0);

        Node? tabParent = h.Tab.GetParent();
        if (tabParent == null || !GodotObject.IsInstanceValid(tabParent)) return (rows, 0.0);

        try
        {
            int childCount = tabParent.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                if (tabParent.GetChild(i) is NSettingsTab t && GodotObject.IsInstanceValid(t) && t.IsVisibleInTree())
                {
                    Rect2 ctrlRect = Sts2Theme.GetScreenRect(t);
                    Rect2 visualRect = ComputeVisualScreenRect(t, ctrlRect);
                    string label = t._label != null && GodotObject.IsInstanceValid(t._label) ? (t._label.Text ?? "") : "";
                    bool selected = ReferenceEquals(h.TabManager._currentTab, t);
                    rows.Add((t.Name.ToString(), label, selected, ctrlRect, visualRect));
                }
            }

            rows.Sort(static (a, b) => a.VisualRect.Position.X.CompareTo(b.VisualRect.Position.X));

            NativeSettingsTabRect[] ctrlArr = new NativeSettingsTabRect[rows.Count];
            NativeSettingsTabRect[] visualArr = new NativeSettingsTabRect[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                Rect2 cr = rows[i].Rect;
                Rect2 vr = rows[i].VisualRect;
                ctrlArr[i] = new NativeSettingsTabRect { X = cr.Position.X, Y = cr.Position.Y, Width = cr.Size.X, Height = cr.Size.Y };
                visualArr[i] = new NativeSettingsTabRect { X = vr.Position.X, Y = vr.Position.Y, Width = vr.Size.X, Height = vr.Size.Y };
            }

            double maxOverlap = Math.Max(
                NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(ctrlArr),
                NativeSettingsTabLayout.ComputeMaxPairwiseOverlapArea(visualArr));
            return (rows, maxOverlap);
        }
        catch
        {
            return (rows, 0.0);
        }
    }

    private static Rect2 ComputeVisualScreenRect(NSettingsTab tab, Rect2 baseRect)
    {
        Rect2 acc = baseRect;
        if (tab._image != null && GodotObject.IsInstanceValid(tab._image) && tab._image.IsVisibleInTree())
        {
            Rect2 ir = Sts2Theme.GetScreenRect(tab._image);
            if (ir.Size.X > 1f && ir.Size.Y > 1f) acc = acc.Merge(ir);
        }
        if (tab._outline != null && GodotObject.IsInstanceValid(tab._outline) && tab._outline.IsVisibleInTree())
        {
            Rect2 or = Sts2Theme.GetScreenRect(tab._outline);
            if (or.Size.X > 1f && or.Size.Y > 1f) acc = acc.Merge(or);
        }
        return acc;
    }

    internal static bool SelectBtsTabForDevApi(NSettingsScreen? explicitScreen = null)
    {
        PruneInvalid();
        MountedSettingsHost? host = explicitScreen != null ? FindHost(explicitScreen) : GetVisibleHost();
        if (host == null && Hosts.Count > 0)
        {
            host = Hosts[Hosts.Count - 1];
        }
        if (host == null || !host.IsValid)
        {
            return false;
        }

        Entry.OptionsOverlay?.Close();
        Entry.BotHub?.Close();
        Entry.Comms?.CloseAll();
        host.TabManager.SwitchTabTo(host.Tab);
        host.NeedsLayoutFrames = 4;
        ApplyTabBarLayout(host);
        ApplyHostChromeScale(host);
        RefreshHost(host);
        SchedulePanelSizeRefresh(host);
        return ReferenceEquals(host.TabManager._currentTab, host.Tab);
    }

    private static MountedSettingsHost? GetVisibleHost()
    {
        PruneInvalid();
        for (int i = Hosts.Count - 1; i >= 0; i--)
        {
            MountedSettingsHost h = Hosts[i];
            if (h.IsValid && h.Screen.IsVisibleInTree() && h.Tab.IsVisibleInTree())
            {
                return h;
            }
        }
        return null;
    }
#endif

    private static void EnsureScaleSubscription()
    {
        if (_scaleSubscribed) return;
        _scaleSubscribed = true;
        Sts2Theme.UiScaleChanged += OnUiScaleChanged;
    }

    private static void OnUiScaleChanged()
    {
        PruneInvalid();
        for (int i = 0; i < Hosts.Count; i++)
        {
            MountedSettingsHost host = Hosts[i];
            if (!host.IsValid) continue;
            ApplyHostChromeScale(host);
            if (host.IsBtsTabSelected)
            {
                RefreshHost(host);
                SchedulePanelSizeRefresh(host);
            }
        }
    }

    private static void OpenSquadFromSettings(MountedSettingsHost host)
    {
        if (RunManager.Instance?.IsInProgress != true) return;
        try
        {
            if (host.IsValid && host.Screen._stack != null && GodotObject.IsInstanceValid(host.Screen._stack))
            {
                if (ReferenceEquals(host.Screen._stack.Peek(), host.Screen))
                {
                    host.Screen._stack.Pop();
                }
            }
        }
        catch { }

        Entry.Overlay?.OpenSquadTab();
    }

    private static void RefreshHost(MountedSettingsHost host)
    {
        if (!host.IsValid) return;
        host.VersionLbl.Text = $"BotTheSpire {Entry.ModVersionFullBadge}";
        host.Content.RebuildTabContent();
        RefreshPanelSize(host);
    }

    private static void SchedulePanelSizeRefresh(MountedSettingsHost host)
    {
        RefreshPanelSize(host);
        Callable.From(() => RefreshPanelSize(host)).CallDeferred();
    }

    private static void RefreshPanelSize(MountedSettingsHost host)
    {
        if (!host.IsValid) return;
        try
        {
            float panelW = host.Panel.Size.X;
            if (panelW < 200f && host.TabManager._scrollContainer is Control sc && GodotObject.IsInstanceValid(sc))
            {
                panelW = sc.Size.X;
            }
            if (panelW < 200f)
            {
                panelW = Math.Max(640f, GetViewportSize(host.Screen).X - 180f);
            }
            float contentW = NativeSettingsTabLayout.ComputeContentWidth(panelW, horizontalPadding: 36f, minWidth: 520f, maxWidth: 920f);
            host.HostBox.CustomMinimumSize = new Vector2(contentW, 0f);
            host.Panel.RefreshSize();
        }
        catch { }
    }

    private static void ApplyHostChromeScale(MountedSettingsHost host)
    {
        if (!host.IsValid) return;
        try
        {
            Vector2 vp = GetViewportSize(host.Screen);
            host.LastViewportSize = vp;
            float s = Entry.Config != null ? Sts2Theme.GetEffectiveUiScale(vp, Entry.Config) : 1.0f;
            host.UiScale = s;

            int padV = Sts2Theme.ScaledInt(14, s, 10);
            int padH = Sts2Theme.ScaledInt(16, s, 12);
            host.PadMargin.AddThemeConstantOverride("margin_left", padH);
            host.PadMargin.AddThemeConstantOverride("margin_right", padH);
            host.PadMargin.AddThemeConstantOverride("margin_top", padV);
            host.PadMargin.AddThemeConstantOverride("margin_bottom", padV + Sts2Theme.ScaledInt(12, s, 8));
            host.HostBox.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(8, s, 6));
            host.HeadRow.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(20, s, 14));

            Sts2Theme.StyleLabel(host.VersionLbl, Sts2Theme.ScaledFont(16, s), Sts2Theme.GoldText, bold: true, outlineSize: 2);
            Sts2Theme.StyleLabel(host.StatusLbl, Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true), Sts2Theme.MutedParchment, bold: false, outlineSize: 1);

            int btnH = Sts2Theme.ScaledInt(34, s, 28);
            host.BugReportBtn.CustomMinimumSize = new Vector2(Sts2Theme.ScaledInt(156, s, 132), btnH);
            Sts2Theme.StyleButton(host.BugReportBtn, fontSize: Sts2Theme.ScaledFont(12, s), accentBorder: Sts2Theme.ArcaneTeal, textColor: Sts2Theme.GoldText, primary: false, allowFocus: false, padH: 10, padV: 4, radius: 7);

            host.Content.SetUiScale(s);
            RefreshPanelSize(host);
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeSettingsTabMount] ApplyHostChromeScale failed: {e.Message}");
        }
    }
}
