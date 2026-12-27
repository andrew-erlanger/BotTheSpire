using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using BotTheSpire.Net;

namespace BotTheSpire.Ui;

/// <summary>
/// Mounts two clean, native Main Menu surfaces:
/// <list type="number">
/// <item>The permanent <c>"BTS Dojo"</c> text entry inside STS2's <c>MainMenuTextButtons</c> placed
/// directly between <c>Multiplayer</c> and <c>Timeline</c> (plain text, zero emoji, matching vanilla
/// STS2 typography). Clicking it opens the focused <see cref="BotHubOverlay.OpenDojo"/> modal
/// (Continue Dojo, New Dojo Run, Live/Golf Coach Mode).</item>
/// <item>An unobtrusive <c>BotTheSpire vX.Y.Z</c> Defect-crest icon + live version pill placed in an
/// unobstructed Main Menu corner via <see cref="MainMenuBadgeLayout"/>. Clicking it opens
/// <see cref="ModOptionsOverlay"/> (<c>F5</c>) directly.</item>
/// </list>
/// </summary>
public static class NativeMainMenuButton
{
    public const string NodeName = "BotTheSpireAiCoopButton";
    public const string BadgeNodeName = "BotTheSpireVersionBadge";
    public const string PermanentLabel = UnifiedMenuFlowHelper.MainMenuDojoLabel;
    private const string BadgeCharacter = "DEFECT";

    // Subtle warm gold-ivory shift from STS2's #FFF6E2 cream (brightens cleanly on hover)
    private static readonly Color SubtleGoldDefault = new Color(0.957f, 0.871f, 0.604f, 1.0f); // #F4DE9A
    private static readonly Color SubtleGoldHover = new Color(1.0f, 0.969f, 0.816f, 1.0f);    // #FFF7D0
    private static readonly Color SubtleGoldDown = new Color(0.847f, 0.698f, 0.384f, 0.75f);

    private static NMainMenu? _mountedMenu;
    private static Control? _mountedControl;
    private static NMainMenuTextButton? _mountedTextButton;
    private static Button? _mountedFallbackButton;
    private static string _lastText = "";

    // Separate BotTheSpire Defect-crest icon + live version badge (opens F5 Options)
    private static PanelContainer? _mountedBadge;
    private static PanelContainer? _badgeIconFrame;
    private static TextureRect? _badgeIcon;
    private static Label? _badgeIconFallback;
    private static Label? _badgeNameLbl;
    private static PanelContainer? _badgeVersionPill;
    private static Label? _badgeVersionLbl;
    private static StyleBox? _badgeNormalStyle;
    private static StyleBox? _badgeHoverStyle;
    private static bool _badgeHovered;
    private static bool _badgePositioned;
    private static Vector2 _lastBadgeViewport;
    private static float _lastBadgeScale = -1f;
    private static ulong _lastBadgeLayoutMs;

    public static bool IsMountedFor(NMainMenu? mainMenu)
    {
        return mainMenu != null
            && GodotObject.IsInstanceValid(mainMenu)
            && ReferenceEquals(_mountedMenu, mainMenu)
            && _mountedControl != null
            && GodotObject.IsInstanceValid(_mountedControl)
            && _mountedControl.IsInsideTree();
    }

#if !WORKSHOP_BUILD
    internal static Rect2? GetMountedRectForAudit()
    {
        return _mountedControl != null && GodotObject.IsInstanceValid(_mountedControl) && _mountedControl.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_mountedControl)
            : null;
    }

    internal static Control? GetMountedControlForDevApi() =>
        _mountedControl != null && GodotObject.IsInstanceValid(_mountedControl) ? _mountedControl : null;

    internal static bool ClickForDevApi()
    {
        if (_mountedControl == null || !GodotObject.IsInstanceValid(_mountedControl) || !_mountedControl.IsVisibleInTree())
        {
            return false;
        }
        if (Entry.BotHub != null)
        {
            Entry.BotHub.OpenDojo();
            return true;
        }
        return NativeLobbyBotPanel.OpenSoloDojoLobby();
    }

    internal static Rect2? GetMountedBadgeRectForAudit()
    {
        return _mountedBadge != null && GodotObject.IsInstanceValid(_mountedBadge) && _mountedBadge.IsVisibleInTree()
            ? Sts2Theme.GetScreenRect(_mountedBadge)
            : null;
    }

    internal static Control? GetMountedBadgeControlForDevApi() =>
        _mountedBadge != null && GodotObject.IsInstanceValid(_mountedBadge) ? _mountedBadge : null;

    internal static bool ClickBadgeForDevApi()
    {
        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge) || !_mountedBadge.IsVisibleInTree())
        {
            return false;
        }
        if (Entry.OptionsOverlay == null)
        {
            return false;
        }
        Entry.OptionsOverlay.Toggle();
        return true;
    }
#endif

    /// <summary>
    /// Ensures the native <c>"BTS Dojo"</c> button is mounted between <c>Multiplayer</c> and
    /// <c>Timeline</c> inside <c>MainMenuTextButtons</c> and the <c>BotTheSpire vX.Y.Z</c> crest
    /// badge is mounted in an unobstructed Main Menu corner.
    /// Safe to call repeatedly from <c>NMainMenu._Ready</c>, <c>NMainMenu.RefreshButtons</c>,
    /// and <see cref="AiLobbyOverlay"/>.
    /// </summary>
    public static bool EnsureMounted(NMainMenu? mainMenu)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu))
        {
            return false;
        }

        try
        {
            NMainMenuTextButton? sp = mainMenu._singleplayerButton;
            if (sp == null || !GodotObject.IsInstanceValid(sp))
            {
                return false;
            }

            Node? parent = sp.GetParent();
            if (parent == null || !GodotObject.IsInstanceValid(parent))
            {
                return false;
            }

            bool menuButtonOk = false;
            Node? existing = parent.GetNodeOrNull(NodeName);
            if (existing is Control existingCtrl && GodotObject.IsInstanceValid(existingCtrl))
            {
                _mountedMenu = mainMenu;
                _mountedControl = existingCtrl;
                _mountedTextButton = existingCtrl as NMainMenuTextButton;
                _mountedFallbackButton = existingCtrl as Button;

                EnsurePositionedBetweenMultiplayerAndTimeline(mainMenu, parent, existingCtrl);
                existingCtrl.Visible = true;
                if (_mountedTextButton != null)
                {
                    _mountedTextButton.Enable();
                }

                UpdateSavedRunLabel(AiPartyRun.TryPeekSavedRun());
                WireFocusNeighbors(parent, existingCtrl, sp);
                menuButtonOk = true;
            }
            else
            {
                Control? created = (Control?)TryCreateNativeTextButton(mainMenu, parent, sp)
                    ?? TryCreateFallbackFlatButton(mainMenu, parent, sp);
                if (created != null)
                {
                    _mountedMenu = mainMenu;
                    _mountedControl = created;
                    _mountedTextButton = created as NMainMenuTextButton;
                    _mountedFallbackButton = created as Button;
                    _lastText = "";

                    EnsurePositionedBetweenMultiplayerAndTimeline(mainMenu, parent, created);
                    UpdateSavedRunLabel(AiPartyRun.TryPeekSavedRun());
                    WireFocusNeighbors(parent, created, sp);

                    Log.Info($"[NativeMainMenuButton] Mounted native Main Menu '{PermanentLabel}' item ({created.GetType().Name}) between Multiplayer and Timeline.");
                    menuButtonOk = true;
                }
            }

            EnsureBadgeMounted(mainMenu);
            return menuButtonOk;
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeMainMenuButton] EnsureMounted failed (falling back to overlay CTA): {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Called after <c>NMainMenu.RefreshButtons</c> toggles Singleplayer/Continue/Abandon/Compendium/Timeline
    /// visibility so our item stays cleanly positioned between Multiplayer and Timeline with fresh D-pad
    /// focus links and the BotTheSpire crest badge avoids all visible Main Menu controls.
    /// </summary>
    public static void RefreshOnMainMenu(NMainMenu? mainMenu)
    {
        if (mainMenu == null || !GodotObject.IsInstanceValid(mainMenu))
        {
            return;
        }

        if (!EnsureMounted(mainMenu))
        {
            return;
        }

        // Defer one frame as well in case sibling visibility/layout settles at end of RefreshButtons
        Callable.From(() =>
        {
            if (!GodotObject.IsInstanceValid(mainMenu) || !IsMountedFor(mainMenu)) return;
            NMainMenuTextButton? sp = mainMenu._singleplayerButton;
            if (sp == null || !GodotObject.IsInstanceValid(sp)) return;
            Node? parent = sp.GetParent();
            if (parent == null || !GodotObject.IsInstanceValid(parent)) return;

            EnsurePositionedBetweenMultiplayerAndTimeline(mainMenu, parent, _mountedControl!);
            WireFocusNeighbors(parent, _mountedControl!, sp);
            UpdateBadgeVisibility(mainMenu);
            UpdateBadgeLayout(mainMenu, force: true);
        }).CallDeferred();
    }

    /// <summary>
    /// Lightweight periodic verification that <c>BTS Dojo</c> remains directly between
    /// <c>Multiplayer</c> and <c>Timeline</c> and keeps the <c>BotTheSpire vX.Y.Z</c> badge crisp,
    /// visible only at the root Main Menu, and clear of native controls.
    /// </summary>
    public static void VerifyTopOrder(NMainMenu? mainMenu)
    {
        if (!IsMountedFor(mainMenu) || _mountedControl == null || mainMenu == null) return;
        Node? parent = _mountedControl.GetParent();
        if (parent == null || !GodotObject.IsInstanceValid(parent)) return;
        if (EnsurePositionedBetweenMultiplayerAndTimeline(mainMenu, parent, _mountedControl))
        {
            NMainMenuTextButton? sp = mainMenu._singleplayerButton;
            if (sp != null && GodotObject.IsInstanceValid(sp))
            {
                WireFocusNeighbors(parent, _mountedControl, sp);
            }
        }
        MainMenuSingleplayerSlotController.RefreshIfFileChanged(mainMenu);

        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge) || !_mountedBadge.IsInsideTree())
        {
            EnsureBadgeMounted(mainMenu);
            return;
        }

        UpdateBadgeVisibility(mainMenu);
        if (!_mountedBadge.Visible)
        {
            return;
        }

        if (_badgeIcon != null && GodotObject.IsInstanceValid(_badgeIcon) && _badgeIcon.Texture == null)
        {
            RefreshBadgeIcon();
        }

        Vector2 vp = GetViewportSize(mainMenu);
        float scale = Sts2Theme.GetEffectiveUiScale(vp, Entry.Config);
        ulong now = Time.GetTicksMsec();
        if (!_badgePositioned
            || vp != _lastBadgeViewport
            || Math.Abs(scale - _lastBadgeScale) > 0.01f
            || (now >= _lastBadgeLayoutMs && now - _lastBadgeLayoutMs >= 1000UL))
        {
            UpdateBadgeLayout(mainMenu, force: false);
        }
    }

    public static void UpdateSavedRunLabel(AiSavedRunSummary? save)
    {
        if (_mountedControl == null || !GodotObject.IsInstanceValid(_mountedControl))
        {
            return;
        }

        string text = FormatMenuLabel(save);
        if (string.Equals(text, _lastText, StringComparison.Ordinal))
        {
            return;
        }
        _lastText = text;

        if (_mountedTextButton != null && GodotObject.IsInstanceValid(_mountedTextButton))
        {
            MegaLabel? lbl = _mountedTextButton.label;
            if (lbl != null && GodotObject.IsInstanceValid(lbl))
            {
                lbl.Text = text;
                SchedulePivotOffsetRefresh(_mountedTextButton);
            }
        }
        else if (_mountedFallbackButton != null && GodotObject.IsInstanceValid(_mountedFallbackButton))
        {
            _mountedFallbackButton.Text = text;
        }
    }

    public static string FormatMenuLabel(AiSavedRunSummary? save)
    {
        return PermanentLabel;
    }

    private static NMainMenuTextButton? TryCreateNativeTextButton(NMainMenu mainMenu, Node parent, NMainMenuTextButton sp)
    {
        NMainMenuTextButton? nativeBtn = null;
        try
        {
            // Omit DuplicateFlags.Signals so Singleplayer's Released handler is NOT copied
            Node dup = sp.Duplicate((int)(Node.DuplicateFlags.Groups | Node.DuplicateFlags.Scripts));
            if (dup is not NMainMenuTextButton btn)
            {
                dup.QueueFree();
                return null;
            }
            nativeBtn = btn;

            nativeBtn.Name = NodeName;
            nativeBtn.Visible = true;
            nativeBtn.FocusMode = Control.FocusModeEnum.All;
            nativeBtn._defaultColor = SubtleGoldDefault;
            nativeBtn._hoveredColor = SubtleGoldHover;
            nativeBtn._downColor = SubtleGoldDown;

            // Disable auto-shrink before AddChild so MegaLabel._Ready() keeps exact Singleplayer font size
            if (nativeBtn.GetChildCount() > 0 && nativeBtn.GetChild(0) is MegaLabel preLbl)
            {
                preLbl.AutoSizeEnabled = false;
            }

            parent.AddChild(nativeBtn);

            MegaLabel? lbl = nativeBtn.label;
            if (lbl == null || !GodotObject.IsInstanceValid(lbl))
            {
                parent.RemoveChild(nativeBtn);
                nativeBtn.QueueFree();
                return null;
            }

            // Preserve exact Singleplayer font size without auto-shrinking longer labels
            lbl.AutoSizeEnabled = false;
            if (sp.label != null && GodotObject.IsInstanceValid(sp.label) && sp.label.LabelSettings == null)
            {
                int spFontSize = sp.label.GetThemeFontSize("font_size");
                if (spFontSize > 0)
                {
                    lbl.AddThemeFontSizeOverride("font_size", spFontSize);
                }
            }
            lbl.SelfModulate = SubtleGoldDefault;
            lbl.Modulate = Colors.White;

            nativeBtn.Enable();

            // Wire native STS2 golden flanking reticle animations & click handler
            nativeBtn.Unfocused += _ =>
            {
                if (GodotObject.IsInstanceValid(mainMenu) && GodotObject.IsInstanceValid(nativeBtn))
                {
                    mainMenu.MainMenuButtonUnfocused(nativeBtn);
                }
            };
            nativeBtn.Focused += _ =>
            {
                Callable.From(() =>
                {
                    if (GodotObject.IsInstanceValid(mainMenu) && GodotObject.IsInstanceValid(nativeBtn))
                    {
                        mainMenu.MainMenuButtonFocused(nativeBtn);
                    }
                }).CallDeferred();
            };
            nativeBtn.Released += _ => OnMenuButtonActivated(mainMenu, nativeBtn);

            return nativeBtn;
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeMainMenuButton] NMainMenuTextButton duplication failed, will use flat fallback: {e.Message}");
            if (nativeBtn != null && GodotObject.IsInstanceValid(nativeBtn))
            {
                try
                {
                    nativeBtn.GetParent()?.RemoveChild(nativeBtn);
                    nativeBtn.QueueFree();
                }
                catch { }
            }
            return null;
        }
    }

    private static Button? TryCreateFallbackFlatButton(NMainMenu mainMenu, Node parent, NMainMenuTextButton sp)
    {
        try
        {
            Sts2Theme.EnsureFontsLoaded();
            MegaLabel? spLabel = sp.label != null && GodotObject.IsInstanceValid(sp.label) ? sp.label : null;

            LabelSettings? ls = spLabel?.LabelSettings;
            Font? font = ls?.Font ?? spLabel?.GetThemeFont("font") ?? Sts2Theme.BoldFont ?? Sts2Theme.BodyFont;
            int fontSize = ls != null && ls.FontSize > 0
                ? ls.FontSize
                : (spLabel != null ? spLabel.GetThemeFontSize("font_size") : 30);
            if (fontSize <= 0) fontSize = 30;
            int outlineSize = ls != null && ls.OutlineSize > 0
                ? ls.OutlineSize
                : (spLabel != null ? spLabel.GetThemeConstant("outline_size") : 3);
            Color outlineColor = ls != null && ls.OutlineSize > 0
                ? ls.OutlineColor
                : (spLabel != null ? spLabel.GetThemeColor("font_outline_color") : Sts2Theme.OutlineDark);
            HorizontalAlignment align = spLabel?.HorizontalAlignment ?? HorizontalAlignment.Left;

            float height = sp.CustomMinimumSize.Y > 4f
                ? sp.CustomMinimumSize.Y
                : (sp.Size.Y > 4f ? sp.Size.Y : 44f);

            Button btn = new Button
            {
                Name = NodeName,
                Text = PermanentLabel,
                Flat = true,
                Alignment = align,
                FocusMode = Control.FocusModeEnum.All,
                SizeFlagsHorizontal = sp.SizeFlagsHorizontal,
                SizeFlagsVertical = sp.SizeFlagsVertical,
                CustomMinimumSize = new Vector2(sp.CustomMinimumSize.X, height),
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };

            StyleBoxEmpty empty = new StyleBoxEmpty();
            btn.AddThemeStyleboxOverride("normal", empty);
            btn.AddThemeStyleboxOverride("hover", empty);
            btn.AddThemeStyleboxOverride("pressed", empty);
            btn.AddThemeStyleboxOverride("focus", empty);
            btn.AddThemeStyleboxOverride("disabled", empty);

            if (font != null) btn.AddThemeFontOverride("font", font);
            btn.AddThemeFontSizeOverride("font_size", fontSize);
            btn.AddThemeColorOverride("font_color", SubtleGoldDefault);
            btn.AddThemeColorOverride("font_hover_color", SubtleGoldHover);
            btn.AddThemeColorOverride("font_focus_color", SubtleGoldHover);
            btn.AddThemeColorOverride("font_pressed_color", Sts2Theme.GoldText);
            if (outlineSize > 0)
            {
                btn.AddThemeConstantOverride("outline_size", outlineSize);
                btn.AddThemeColorOverride("font_outline_color", outlineColor);
            }

            btn.Pressed += () => OnMenuButtonActivated(mainMenu, null);
            parent.AddChild(btn);
            return btn;
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeMainMenuButton] Flat fallback button creation failed: {e.Message}");
            return null;
        }
    }

    private static void OnMenuButtonActivated(NMainMenu mainMenu, NMainMenuTextButton? hitButton)
    {
        try
        {
            if (hitButton != null && GodotObject.IsInstanceValid(mainMenu) && GodotObject.IsInstanceValid(hitButton))
            {
                mainMenu._lastHitButton = hitButton;
            }
        }
        catch { }

        if (Entry.BotHub != null)
        {
            Entry.BotHub.OpenDojo();
        }
        else
        {
            NativeLobbyBotPanel.OpenSoloDojoLobby();
        }
    }

    private static void EnsureBadgeMounted(NMainMenu mainMenu)
    {
        try
        {
            Node? existing = mainMenu.GetNodeOrNull(BadgeNodeName);
            if (existing is PanelContainer existingBadge && GodotObject.IsInstanceValid(existingBadge))
            {
                if (!ReferenceEquals(_mountedBadge, existingBadge))
                {
                    _mountedBadge = existingBadge;
                    _badgeIconFrame = existingBadge.GetNodeOrNull<PanelContainer>("BadgeRow/IconFrame");
                    _badgeIcon = existingBadge.GetNodeOrNull<TextureRect>("BadgeRow/IconFrame/DefectIcon");
                    _badgeIconFallback = existingBadge.GetNodeOrNull<Label>("BadgeRow/IconFrame/FallbackGlyph");
                    _badgeNameLbl = existingBadge.GetNodeOrNull<Label>("BadgeRow/ModName");
                    _badgeVersionPill = existingBadge.GetNodeOrNull<PanelContainer>("BadgeRow/VersionPill");
                    _badgeVersionLbl = existingBadge.GetNodeOrNull<Label>("BadgeRow/VersionPill/VersionText");
                }

                UpdateBadgeVisibility(mainMenu);
                UpdateBadgeLayout(mainMenu, force: false);
                return;
            }

            Sts2Theme.EnsureFontsLoaded();

            PanelContainer badge = new PanelContainer
            {
                Name = BadgeNodeName,
                FocusMode = Control.FocusModeEnum.None,
                MouseFilter = Control.MouseFilterEnum.Stop,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
                TooltipText = $"BotTheSpire {Entry.ModVersionFullBadge} — Click for Bot & Tutor Settings (F5)",
                AnchorLeft = 0f,
                AnchorTop = 0f,
                AnchorRight = 0f,
                AnchorBottom = 0f,
            };

            HBoxContainer row = new HBoxContainer
            {
                Name = "BadgeRow",
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            badge.AddChild(row);

            PanelContainer iconFrame = new PanelContainer
            {
                Name = "IconFrame",
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            row.AddChild(iconFrame);

            TextureRect icon = Sts2Theme.MakePortrait(BadgeCharacter, 22);
            icon.Name = "DefectIcon";
            iconFrame.AddChild(icon);

            Label fallbackGlyph = new Label
            {
                Name = "FallbackGlyph",
                Text = "◈",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false,
            };
            iconFrame.AddChild(fallbackGlyph);

            Label nameLbl = new Label
            {
                Name = "ModName",
                Text = "BotTheSpire",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            row.AddChild(nameLbl);

            PanelContainer verPill = new PanelContainer
            {
                Name = "VersionPill",
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            row.AddChild(verPill);

            Label verLbl = new Label
            {
                Name = "VersionText",
                Text = Entry.ModVersionDisplay,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            verPill.AddChild(verLbl);

            badge.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                {
                    badge.AcceptEvent();
                    Entry.OptionsOverlay?.Toggle();
                }
            };
            badge.MouseEntered += () =>
            {
                _badgeHovered = true;
                ApplyBadgeHoverStyle();
            };
            badge.MouseExited += () =>
            {
                _badgeHovered = false;
                ApplyBadgeHoverStyle();
            };

            mainMenu.AddChild(badge);
            // Insert before SubmenuStack so native submenus (Character Select, Settings, etc.) render above it
            if (mainMenu.SubmenuStack is Node subStack
                && GodotObject.IsInstanceValid(subStack)
                && subStack.GetParent() == mainMenu)
            {
                mainMenu.MoveChild(badge, Math.Max(0, subStack.GetIndex()));
            }

            _mountedBadge = badge;
            _badgeIconFrame = iconFrame;
            _badgeIcon = icon;
            _badgeIconFallback = fallbackGlyph;
            _badgeNameLbl = nameLbl;
            _badgeVersionPill = verPill;
            _badgeVersionLbl = verLbl;
            _badgeHovered = false;
            _badgePositioned = false;
            _lastBadgeScale = -1f;

            RefreshBadgeIcon();
            UpdateBadgeVisibility(mainMenu);
            UpdateBadgeLayout(mainMenu, force: true);

            Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(mainMenu) && GodotObject.IsInstanceValid(badge))
                {
                    UpdateBadgeVisibility(mainMenu);
                    UpdateBadgeLayout(mainMenu, force: true);
                }
            }).CallDeferred();

            Log.Info($"[NativeMainMenuButton] Mounted BotTheSpire crest badge ({Entry.ModVersionFullBadge}) on Main Menu.");
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeMainMenuButton] EnsureBadgeMounted skipped: {e.Message}");
        }
    }

    private static void RefreshBadgeIcon()
    {
        if (_badgeIcon == null || !GodotObject.IsInstanceValid(_badgeIcon)) return;
        Texture2D? tex = null;
        try { tex = Sts2Theme.GetCharacterIcon(BadgeCharacter); } catch { tex = null; }
        bool hasTex = tex != null && GodotObject.IsInstanceValid(tex);
        _badgeIcon.Texture = hasTex ? tex : null;
        _badgeIcon.Visible = hasTex;
        if (_badgeIconFallback != null && GodotObject.IsInstanceValid(_badgeIconFallback))
        {
            _badgeIconFallback.Visible = !hasTex;
        }
    }

    private static void ApplyBadgeHoverStyle()
    {
        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge)) return;
        StyleBox? box = _badgeHovered ? _badgeHoverStyle : _badgeNormalStyle;
        if (box != null)
        {
            _mountedBadge.AddThemeStyleboxOverride("panel", box);
        }
    }

    private static void UpdateBadgeVisibility(NMainMenu mainMenu)
    {
        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge)) return;
        bool submenuOpen = false;
        try { submenuOpen = mainMenu.SubmenuStack?.Peek() != null; } catch { }
        _mountedBadge.Visible = !submenuOpen;
    }

    private static void UpdateBadgeLayout(NMainMenu mainMenu, bool force)
    {
        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge)) return;

        Vector2 vp = GetViewportSize(mainMenu);
        float s = Sts2Theme.GetEffectiveUiScale(vp, Entry.Config);
        bool scaleChanged = force || Math.Abs(s - _lastBadgeScale) > 0.01f;

        if (scaleChanged)
        {
            ApplyBadgeScale(s);
            _lastBadgeScale = s;
        }

        _lastBadgeViewport = vp;
        _lastBadgeLayoutMs = Time.GetTicksMsec();

        Vector2 minSz = _mountedBadge.GetCombinedMinimumSize();
        float badgeW = Math.Max(minSz.X, 120f * s);
        float badgeH = Math.Max(minSz.Y, 34f * s);
        _mountedBadge.Size = new Vector2(badgeW, badgeH);

        List<LobbyUiRect> obstacles = CollectMainMenuObstacles(mainMenu, vp);
        float margin = Math.Max(14f, MathF.Round(20f * s));
        float gap = Math.Max(8f, MathF.Round(12f * s));
        (float x, float y) = MainMenuBadgeLayout.ResolvePosition(
            badgeW,
            badgeH,
            obstacles,
            vp.X,
            vp.Y,
            margin: margin,
            gap: gap);

        _mountedBadge.GlobalPosition = new Vector2(MathF.Round(x), MathF.Round(y));
        _badgePositioned = true;
    }

    private static void ApplyBadgeScale(float s)
    {
        if (_mountedBadge == null || !GodotObject.IsInstanceValid(_mountedBadge)) return;

        int outerPadH = Sts2Theme.ScaledInt(10, s, 8);
        int outerPadV = Sts2Theme.ScaledInt(6, s, 4);
        _badgeNormalStyle = Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonDeep, padH: outerPadH, padV: outerPadV);
        _badgeHoverStyle = Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonTeal, padH: outerPadH, padV: outerPadV);
        ApplyBadgeHoverStyle();

        if (_mountedBadge.GetNodeOrNull<HBoxContainer>("BadgeRow") is HBoxContainer row)
        {
            row.AddThemeConstantOverride("separation", Sts2Theme.ScaledInt(7, s, 5));
        }

        int iconPx = Math.Max(20, Sts2Theme.ScaledInt(22, s, 18));
        if (_badgeIconFrame != null && GodotObject.IsInstanceValid(_badgeIconFrame))
        {
            _badgeIconFrame.AddThemeStyleboxOverride(
                "panel",
                Sts2Theme.MakeTinyOctagonBox(Sts2Theme.TinyOctagonTeal, padH: 2, padV: 2));
        }
        if (_badgeIcon != null && GodotObject.IsInstanceValid(_badgeIcon))
        {
            _badgeIcon.CustomMinimumSize = new Vector2(iconPx, iconPx);
        }
        if (_badgeIconFallback != null && GodotObject.IsInstanceValid(_badgeIconFallback))
        {
            _badgeIconFallback.CustomMinimumSize = new Vector2(iconPx, iconPx);
            Sts2Theme.StyleLabel(
                _badgeIconFallback,
                Sts2Theme.ScaledFont(14, s),
                Sts2Theme.GoldText,
                bold: true,
                outlineSize: 1);
        }
        if (_badgeNameLbl != null && GodotObject.IsInstanceValid(_badgeNameLbl))
        {
            Sts2Theme.StyleLabel(
                _badgeNameLbl,
                Sts2Theme.ScaledFont(14, s),
                Sts2Theme.ParchmentText,
                bold: true,
                outlineSize: 2);
        }
        if (_badgeVersionPill != null && GodotObject.IsInstanceValid(_badgeVersionPill))
        {
            _badgeVersionPill.AddThemeStyleboxOverride(
                "panel",
                Sts2Theme.MakeTinyOctagonBox(
                    Sts2Theme.TinyOctagonGold,
                    padH: Sts2Theme.ScaledInt(7, s, 5),
                    padV: Sts2Theme.ScaledInt(2, s, 1)));
        }
        if (_badgeVersionLbl != null && GodotObject.IsInstanceValid(_badgeVersionLbl))
        {
            _badgeVersionLbl.Text = Entry.ModVersionDisplay;
            Sts2Theme.StyleLabel(
                _badgeVersionLbl,
                Sts2Theme.ScaledFont(12, s, allowSubtleSmall: true),
                Sts2Theme.GoldText,
                bold: true,
                outlineSize: 1);
        }
        _mountedBadge.TooltipText = $"BotTheSpire {Entry.ModVersionFullBadge} — Click for Bot & Tutor Settings (F5)";
        _mountedBadge.ResetSize();
    }

    private static List<LobbyUiRect> CollectMainMenuObstacles(NMainMenu mainMenu, Vector2 vp)
    {
        List<LobbyUiRect> list = new List<LobbyUiRect>(16);

        void TryAdd(Node? node)
        {
            if (node is not Control ctrl || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree())
            {
                return;
            }
            if (ReferenceEquals(ctrl, _mountedBadge))
            {
                return;
            }
            Rect2 r = Sts2Theme.GetScreenRect(ctrl);
            LobbyUiRect lr = new LobbyUiRect(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y);
            if (MainMenuBadgeLayout.IsObstacleCandidate(lr, vp.X, vp.Y))
            {
                list.Add(lr);
            }
        }

        // Known NMainMenu chrome fields (identical across v0.111.1, v0.114.0, and v0.115.0)
        try { TryAdd(mainMenu._singleplayerButton?.GetParent()); } catch { }
        try { TryAdd(mainMenu._patchNotesButtonNode); } catch { }
        try { TryAdd(mainMenu._openProfileScreenButton); } catch { }
        try { TryAdd(mainMenu._runInfo); } catch { }

        Node? bgNode = null;
        Node? subStack = null;
        try { bgNode = mainMenu._bg; } catch { }
        try { subStack = mainMenu.SubmenuStack; } catch { }

        // Shallow defensive walk for any extra labels, buttons, logos, or mod-loader badges
        Queue<Node> queue = new Queue<Node>();
        int topCount = mainMenu.GetChildCount();
        for (int i = 0; i < topCount; i++)
        {
            queue.Enqueue(mainMenu.GetChild(i));
        }

        int visited = 0;
        while (queue.Count > 0 && visited < 180)
        {
            Node n = queue.Dequeue();
            visited++;
            if (!GodotObject.IsInstanceValid(n)) continue;
            if (ReferenceEquals(n, _mountedBadge)
                || ReferenceEquals(n, bgNode)
                || ReferenceEquals(n, subStack))
            {
                continue;
            }
            if (n is Control ctrl && !ctrl.Visible)
            {
                continue;
            }

            bool looksLikeObstacle = n is BaseButton or NClickableControl or Label or RichTextLabel;
            if (!looksLikeObstacle && n is Control)
            {
                string nm = n.Name.ToString();
                looksLikeObstacle = nm.Contains("Version", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Logo", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Patch", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Profile", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Discord", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Social", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Bug", StringComparison.OrdinalIgnoreCase)
                    || nm.Contains("Mod", StringComparison.OrdinalIgnoreCase);
            }

            if (looksLikeObstacle)
            {
                TryAdd(n);
                // Don't double-enqueue children of a matched button
                if (n is BaseButton or NClickableControl)
                {
                    continue;
                }
            }

            int cc = n.GetChildCount();
            for (int i = 0; i < cc; i++)
            {
                queue.Enqueue(n.GetChild(i));
            }
        }

        return list;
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

    private static bool EnsurePositionedBetweenMultiplayerAndTimeline(NMainMenu mainMenu, Node parent, Control button)
    {
        int curIdx = button.GetIndex();
        int mpIdx = GetSiblingIndex(parent, mainMenu._multiplayerButton);
        int tlIdx = GetSiblingIndex(parent, mainMenu._timelineButton);
        int spIdx = GetSiblingIndex(parent, mainMenu._singleplayerButton);
        int targetIdx = UnifiedMenuFlowHelper.ComputeDojoButtonTargetIndex(
            currentDojoIndex: curIdx,
            multiplayerIndex: mpIdx,
            timelineIndex: tlIdx,
            singleplayerIndex: spIdx,
            childCount: parent.GetChildCount());
        if (curIdx != targetIdx)
        {
            parent.MoveChild(button, targetIdx);
            return true;
        }
        return false;
    }

    private static int GetSiblingIndex(Node parent, Node? sibling)
    {
        if (sibling == null || !GodotObject.IsInstanceValid(sibling) || !ReferenceEquals(sibling.GetParent(), parent))
        {
            return -1;
        }
        return sibling.GetIndex();
    }

    private static void WireFocusNeighbors(Node parent, Control ourButton, NMainMenuTextButton sp)
    {
        try
        {
            // Inherit horizontal focus links (e.g. Profile / Patch Notes buttons on controller)
            ourButton.FocusNeighborLeft = sp.FocusNeighborLeft;
            ourButton.FocusNeighborRight = sp.FocusNeighborRight;

            List<Control> visibleItems = new List<Control>(10);
            int childCount = parent.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                if (parent.GetChild(i) is not Control ctrl || !GodotObject.IsInstanceValid(ctrl))
                {
                    continue;
                }
                if (!ctrl.Visible || ctrl.FocusMode == Control.FocusModeEnum.None)
                {
                    continue;
                }
                if (ctrl is NClickableControl clickable && !clickable.IsEnabled && !clickable.AllowFocusWhileDisabled)
                {
                    continue;
                }
                visibleItems.Add(ctrl);
            }

            int ourIdx = visibleItems.IndexOf(ourButton);
            if (ourIdx < 0)
            {
                return;
            }

            if (ourIdx > 0)
            {
                Control above = visibleItems[ourIdx - 1];
                ourButton.FocusNeighborTop = ourButton.GetPathTo(above);
                above.FocusNeighborBottom = above.GetPathTo(ourButton);
            }
            else
            {
                ourButton.FocusNeighborTop = new NodePath("");
            }

            if (ourIdx + 1 < visibleItems.Count)
            {
                Control below = visibleItems[ourIdx + 1];
                ourButton.FocusNeighborBottom = ourButton.GetPathTo(below);
                below.FocusNeighborTop = below.GetPathTo(ourButton);
            }
            else
            {
                ourButton.FocusNeighborBottom = new NodePath("");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[NativeMainMenuButton] WireFocusNeighbors skipped: {e.Message}");
        }
    }

    private static void SchedulePivotOffsetRefresh(NMainMenuTextButton btn)
    {
        Callable.From(() =>
        {
            Callable.From(() =>
            {
                if (!GodotObject.IsInstanceValid(btn)) return;
                MegaLabel? lbl = btn.label;
                if (lbl != null && GodotObject.IsInstanceValid(lbl))
                {
                    lbl.PivotOffset = lbl.Size * 0.5f;
                }
            }).CallDeferred();
        }).CallDeferred();
    }
}
