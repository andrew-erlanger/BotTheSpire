using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace BotTheSpire.Ui;

/// <summary>
/// Shared native Slay the Spire 2 visual theme, painted 9-slice <see cref="StyleBoxTexture"/> factory,
/// official low-chroma <c>StsColors</c> palette, typography, character portrait cache,
/// tactile audio helper, and focus-safe Godot 4 Control builders.
/// Keeps all BotTheSpire UI surfaces (Lobby Party Slots, Squad Crest, Speech Bubbles,
/// Emoji Reaction Wheel, Mod Options, What-If Tutor, Map Legend, End-of-Run Superlatives, Toasts)
/// visually indistinguishable from Mega Crit's hand-painted UI from Steam Deck (1280x800) to 4K desktop.
/// </summary>
public static class Sts2Theme
{
    // ---- Verified Mega Crit res:// Painted UI Texture Paths ----
    public const string TexFrayedModal = "res://images/ui/fuzzy_nine_patch_char_select.png";
    public const string TexHoverTip = "res://images/ui/hover_tip.png";
    public const string TexTinyOctagon = "res://images/ui/tiny_nine_patch.png";
    public const string TexDialogueBubble = "res://images/ui/dialogue_nine_patch.png";
    public const string TexDialogueTail = "res://images/ui/dialogue_tail.png";
    public const string TexEventButton = "res://images/packed/common_ui/event_button.png";
    public const string TexSettingsTab = "res://images/packed/common_ui/settings_tab_selected.png";
    public const string TexPopupConfirm = "res://images/atlases/ui_atlas.sprites/popup_confirm_button.tres";
    public const string TexPopupCancel = "res://images/atlases/ui_atlas.sprites/popup_cancel_button.tres";
    public const string TexCheckboxTicked = "res://images/atlases/ui_atlas.sprites/checkbox_ticked.tres";
    public const string TexCheckboxUnticked = "res://images/atlases/ui_atlas.sprites/checkbox_unticked.tres";
    public const string TexMapLegend = "res://images/atlases/ui_atlas.sprites/map/map_legend.tres";
    public const string TexBackButton = "res://images/atlases/ui_atlas.sprites/back_button.tres";
    public const string TexBackButtonArrow = "res://images/atlases/compressed_atlas.sprites/back_button_arrow.tres";
    public const string TexBackButtonOutline = "res://images/atlases/compressed_atlas.sprites/back_button_outline.tres";
    public const string TexBackButtonX = "res://images/atlases/compressed_atlas.sprites/back_button_x.tres";

    // ---- Official Mega Crit Low-Chroma StsColors Palette (Zero TRON Neon) ----
    public static readonly Color ObsidianBg = new Color(0.102f, 0.161f, 0.188f, 0.941f);        // #1A2930F0 (weathered dark sea-slate)
    public static readonly Color ObsidianDeep = new Color(0.098f, 0.169f, 0.200f, 0.949f);      // #192B33F2 (deep weathered slate modal tint)
    public static readonly Color SlateCardBg = new Color(0.133f, 0.176f, 0.196f, 0.941f);       // #222D32F0 (STS2 weathered slate)
    public static readonly Color SlateCardHover = new Color(0.176f, 0.239f, 0.267f, 0.960f);    // #2D3D44F5 (lifted sea-slate)
    public static readonly Color DialogueTeal = new Color(0.157f, 0.271f, 0.310f, 0.949f);      // #28454FF2 (STS2 ancient_dialogue_line tint)
    public static readonly Color DialogueBubbleNormal = new Color(0.157f, 0.271f, 0.310f, 0.957f); // #28454FF4
    public static readonly Color DialogueBubbleRoast = new Color(0.298f, 0.129f, 0.122f, 0.965f);  // #4C211FF6 (dried crimson)
    public static readonly Color DialogueBubbleHold = new Color(0.243f, 0.196f, 0.106f, 0.957f);   // #3E321BF4 (warm aged gold)

    public static readonly Color TinyOctagonTeal = new Color(0.114f, 0.251f, 0.290f, 0.851f);   // #1D404AD9
    public static readonly Color TinyOctagonDeep = new Color(0.078f, 0.137f, 0.165f, 0.851f);   // #14232AD9
    public static readonly Color TinyOctagonGold = new Color(0.243f, 0.196f, 0.106f, 0.910f);   // #3E321BE8
    public static readonly Color TinyOctagonCrimson = new Color(0.294f, 0.125f, 0.118f, 0.910f);// #4B201EE8
    public static readonly Color TinyOctagonSage = new Color(0.133f, 0.239f, 0.196f, 0.920f);   // #223D32EB

    public static readonly Color BrassGold = new Color(0.722f, 0.604f, 0.353f, 0.920f);         // #B89A5AEB (muted antique brass)
    public static readonly Color BrassDim = new Color(0.569f, 0.478f, 0.294f, 0.580f);          // #917A4B94 (dim antique brass)
    public static readonly Color GoldText = new Color(0.937f, 0.784f, 0.318f, 1.000f);          // #EFC851 (StsColors.gold)
    public static readonly Color ParchmentText = new Color(1.000f, 0.965f, 0.886f, 1.000f);     // #FFF6E2 (StsColors.cream)
    public static readonly Color MutedParchment = new Color(1.000f, 0.965f, 0.886f, 0.620f);    // #FFF6E29E (warm muted cream)
    public static readonly Color OutlineDark = new Color(0.098f, 0.161f, 0.188f, 0.941f);       // #192930F0 (top_bar_*.tres sea-slate outline)
    public static readonly Color CrispBlackOutline = new Color(0.030f, 0.040f, 0.060f, 0.980f); // #080A0FFA (crisp dark/black outline for HUD pills & % badges)
    public static readonly Color HairlineDivider = new Color(0.910f, 0.863f, 0.745f, 0.251f);   // #E8DCBE40 (settings_screen.tscn hairline)

    // Semantic accents (low-chroma, weathered)
    public static readonly Color EmeraldOk = new Color(0.424f, 0.639f, 0.510f, 1.000f);         // #6CA382 (dusty sage)
    public static readonly Color ArcaneTeal = new Color(0.302f, 0.561f, 0.580f, 1.000f);        // #4D8F94 (muted sea-teal)
    public static readonly Color RoastBg = new Color(0.294f, 0.125f, 0.118f, 0.957f);           // #4B201EF4 (dried ember/crimson)
    public static readonly Color RoastBorder = new Color(0.659f, 0.282f, 0.235f, 0.950f);       // #A8483CF2 (weathered crimson)
    public static readonly Color RoastHeader = new Color(0.937f, 0.784f, 0.318f, 1.000f);       // #EFC851 (warm gold)
    public static readonly Color RoastBody = new Color(1.000f, 0.965f, 0.886f, 1.000f);         // #FFF6E2 (StsColors.cream)
    public static readonly Color DangerRed = new Color(0.722f, 0.267f, 0.251f, 1.000f);         // #B84440 (weathered crimson)

    // Map Legend frost-parchment scroll & dark ink
    public static readonly Color MapParchmentBg = new Color(0.722f, 0.824f, 0.863f, 0.960f);    // #B8D2DCF5 (frost-parchment fallback)
    public static readonly Color MapInkDark = new Color(0.169f, 0.192f, 0.322f, 1.000f);        // #2B3152 (native map legend dark ink)
    public static readonly Color MapInkMuted = new Color(0.220f, 0.251f, 0.392f, 0.880f);       // #384064E0
    public static readonly Color WarmOchreTint = new Color(1.060f, 0.930f, 0.680f, 0.970f);     // Warm aged ochre lift on hover_tip.png

    private static Font? _bodyFont;
    private static Font? _boldFont;
    private static bool _fontsSearched;
    private static readonly Dictionary<string, Texture2D?> _iconCache = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Color> _charColorCache = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Texture2D> _uiTexCache = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
    private static readonly Dictionary<string, Texture2D> _scaledTexCache = new Dictionary<string, Texture2D>(StringComparer.Ordinal);
    private static readonly HashSet<string> _uiTexMissing = new HashSet<string>(StringComparer.Ordinal);

    public static Font? BodyFont
    {
        get { EnsureFontsLoaded(); return _bodyFont; }
    }

    public static Font? BoldFont
    {
        get { EnsureFontsLoaded(); return _boldFont ?? _bodyFont; }
    }

    /// <summary>
    /// Safely loads and caches a verified <c>res://</c> UI texture. Always validates
    /// <see cref="GodotObject.IsInstanceValid"/> across scene transitions (evicting stale handles cleanly)
    /// and returns <c>null</c> gracefully if the asset does not exist on an older or future STS2 patch.
    /// </summary>
    public static Texture2D? LoadUiTexture(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (_uiTexCache.TryGetValue(path, out Texture2D? cached))
        {
            if (cached != null && GodotObject.IsInstanceValid(cached))
            {
                return cached;
            }
            _uiTexCache.Remove(path);
        }
        if (_uiTexMissing.Contains(path)) return null;

        try
        {
            if (!ResourceLoader.Exists(path))
            {
                _uiTexMissing.Add(path);
                return null;
            }
            Texture2D? loaded = ResourceLoader.Load<Texture2D>(path);
            if (loaded != null && GodotObject.IsInstanceValid(loaded))
            {
                _uiTexCache[path] = loaded;
                return loaded;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Sts2Theme] LoadUiTexture('{path}') fallback: {ex.Message}");
        }
        return null;
    }

    /// <summary>
    /// Returns a cached proportionally downscaled copy of a <c>res://</c> 9-slice texture so large
    /// hand-painted borders (e.g. <c>event_button.png</c> 40×30 or <c>settings_tab_selected.png</c> 36×28)
    /// fit compact 28–38px HUD buttons and tabs with zero 9-slice corner collision.
    /// Falls back cleanly to the unscaled texture if <c>GetImage()</c> is unavailable.
    /// </summary>
    private static Texture2D? LoadScaledUiTexture(string path, float scale, out bool wasScaled)
    {
        wasScaled = false;
        if (scale >= 0.98f || scale <= 0.10f)
        {
            return LoadUiTexture(path);
        }

        string key = $"{path}@{(int)MathF.Round(scale * 100f)}";
        if (_scaledTexCache.TryGetValue(key, out Texture2D? cached))
        {
            if (cached != null && GodotObject.IsInstanceValid(cached))
            {
                wasScaled = true;
                return cached;
            }
            _scaledTexCache.Remove(key);
        }

        Texture2D? raw = LoadUiTexture(path);
        if (raw == null) return null;

        try
        {
            Image? src = raw.GetImage();
            if (src != null && GodotObject.IsInstanceValid(src) && !src.IsEmpty())
            {
                Image img = (Image)src.Duplicate();
                if (img.IsCompressed())
                {
                    img.Decompress();
                }
                int nw = Math.Max(12, (int)MathF.Round(img.GetWidth() * scale));
                int nh = Math.Max(12, (int)MathF.Round(img.GetHeight() * scale));
                img.Resize(nw, nh, Image.Interpolation.Lanczos);
                ImageTexture? scaled = ImageTexture.CreateFromImage(img);
                if (scaled != null && GodotObject.IsInstanceValid(scaled))
                {
                    _scaledTexCache[key] = scaled;
                    wasScaled = true;
                    return scaled;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Sts2Theme] LoadScaledUiTexture('{path}', {scale:0.00}) fallback: {ex.Message}");
        }

        return raw;
    }

    /// <summary>Real hand-drawn Mega Crit gold checkmark / empty checkbox texture for Mod Options toggles.</summary>
    public static Texture2D? GetTickboxTexture(bool ticked) =>
        LoadUiTexture(ticked ? TexCheckboxTicked : TexCheckboxUnticked);

    /// <summary>Subtle hand-drawn Mega Crit speech bubble tail pointer texture.</summary>
    public static Texture2D? GetDialogueTailTexture() =>
        LoadUiTexture(TexDialogueTail);

    /// <summary>
    /// Lazily resolves STS2's own runtime Kreon serif (or localized substitute font via FontManager)
    /// once NGame is live. Safe to call repeatedly; no-ops once found.
    /// </summary>
    public static void EnsureFontsLoaded()
    {
        if (_fontsSearched && _bodyFont != null && GodotObject.IsInstanceValid(_bodyFont)) return;
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game)) return;
        _fontsSearched = true;
        if (_bodyFont != null && !GodotObject.IsInstanceValid(_bodyFont)) _bodyFont = null;
        if (_boldFont != null && !GodotObject.IsInstanceValid(_boldFont)) _boldFont = null;

        try
        {
            string lang = LocManager.Instance?.Language ?? "eng";
            if (FontManager.NeedsFontSubstitution(lang))
            {
                _bodyFont = FontManager.GetSubstituteFont(lang, FontType.Regular);
                _boldFont = FontManager.GetSubstituteFont(lang, FontType.Bold);
            }

            if (_bodyFont == null && ResourceLoader.Exists("res://themes/kreon_bold_glyph_space_one.tres"))
            {
                _boldFont = ResourceLoader.Load<Font>("res://themes/kreon_bold_glyph_space_one.tres");
            }
            if (_bodyFont == null && ResourceLoader.Exists("res://themes/kreon_regular_glyph_space_one.tres"))
            {
                _bodyFont = ResourceLoader.Load<Font>("res://themes/kreon_regular_glyph_space_one.tres");
            }

            // Fallback: borrow STS2's own live theme font from any mounted Label inside NGame
            if (_bodyFont == null)
            {
                _bodyFont = FindLiveGameFont(game);
            }
            if (_boldFont == null)
            {
                _boldFont = _bodyFont;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[Sts2Theme] Font resolution fallback: {ex.Message}");
        }
    }

    private static Font? FindLiveGameFont(Node root)
    {
        Queue<Node> q = new Queue<Node>();
        q.Enqueue(root);
        int visited = 0;
        while (q.Count > 0 && visited < 400)
        {
            Node n = q.Dequeue();
            visited++;
            if (n is Label lbl)
            {
                Font? f = lbl.GetThemeFont("font");
                if (f != null && !string.IsNullOrEmpty(f.ResourcePath))
                {
                    return f;
                }
            }
            int cnt = n.GetChildCount();
            for (int i = 0; i < cnt; i++)
            {
                q.Enqueue(n.GetChild(i));
            }
        }
        return null;
    }

    public static event Action? UiScaleChanged;
    public static int UiScaleVersion { get; private set; }

    /// <summary>
    /// Broadcasts a live UI scale update to every subscribed BotTheSpire overlay so fonts,
    /// panel widths/heights, paddings, and spacing rescale immediately without restarting.
    /// </summary>
    public static void NotifyUiScaleChanged()
    {
        UiScaleVersion++;
        Action? handlers = UiScaleChanged;
        if (handlers == null) return;
        foreach (Delegate d in handlers.GetInvocationList())
        {
            try
            {
                ((Action)d)();
            }
            catch (Exception ex)
            {
                Log.Warn($"[Sts2Theme] UiScaleChanged listener error: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Single source of truth for effective UI scale across all BotTheSpire overlays:
    /// honors <see cref="Config.UiScaleOverride"/> in <c>[0.85, 1.50]</c>, else auto-scales
    /// responsively from viewport height (<c>[0.85, 1.15]</c>).
    /// </summary>
    public static float GetEffectiveUiScale(Vector2 viewportSize, Config? cfg = null)
    {
        float overrideScale = (cfg ?? Entry.Config)?.UiScaleOverride ?? 0.0f;
        return UiScaleMath.ComputeEffectiveScale(viewportSize.Y, overrideScale);
    }

    /// <summary>Responsive UI scale helper forwarding to <see cref="GetEffectiveUiScale"/>.</summary>
    public static float GetUiScale(Vector2 viewportSize) =>
        GetEffectiveUiScale(viewportSize, Entry.Config);

    public static int ScaledFont(int basePx, float scale = 1.0f, bool allowSubtleSmall = false) =>
        UiScaleMath.ScaledFont(basePx, scale, allowSubtleSmall);

    public static float ScaledPx(float basePx, float scale = 1.0f) =>
        UiScaleMath.ScaledPx(basePx, scale);

    public static int ScaledInt(int basePx, float scale = 1.0f, int minPx = 1) =>
        UiScaleMath.ScaledInt(basePx, scale, minPx);

    /// <summary>Marks a caption/footer control as an intentional subtle hint (allows 11–12px at 100% scale).</summary>
    public static void MarkSubtleHint(Control? ctrl)
    {
        if (ctrl == null || !GodotObject.IsInstanceValid(ctrl)) return;
        ctrl.SetMeta("bot_subtle_hint", true);
    }

    /// <summary>Cached STS2 character crest/portrait texture directly from ModelDb.AllCharacters.</summary>
    public static Texture2D? GetCharacterIcon(string? charEntry)
    {
        if (string.IsNullOrWhiteSpace(charEntry)) return null;
        string key = charEntry.Trim().ToUpperInvariant();
        if (_iconCache.TryGetValue(key, out Texture2D? cached))
        {
            if (cached != null && GodotObject.IsInstanceValid(cached))
            {
                return cached;
            }
            _iconCache.Remove(key);
        }

        Texture2D? tex = null;
        try
        {
            CharacterModel? model = ModelDb.AllCharacters.FirstOrDefault(
                c => string.Equals(c.Id.Entry, key, StringComparison.OrdinalIgnoreCase));
            if (model != null)
            {
                Texture2D? icon = model.IconTexture;
                if (icon != null && GodotObject.IsInstanceValid(icon))
                {
                    tex = icon;
                }
                else
                {
                    Texture2D? sel = model.CharacterSelectIcon;
                    if (sel != null && GodotObject.IsInstanceValid(sel))
                    {
                        tex = sel;
                    }
                }
            }
        }
        catch { /* ignore early init or disposed texture during scene transitions */ }

        if (tex != null && GodotObject.IsInstanceValid(tex))
        {
            _iconCache[key] = tex;
        }
        return tex;
    }

    /// <summary>
    /// Official STS2 character accent color (CharacterModel.NameColor with low-chroma fallback).
    /// Character-keyed only (class pickers, character titles). For anything that identifies a PLAYER/SEAT use
    /// <see cref="SeatColors"/> instead, so duplicate characters (4× Necrobinder) stay distinct.
    /// </summary>
    public static Color GetCharacterColor(string? charEntry)
    {
        if (string.IsNullOrWhiteSpace(charEntry)) return GoldText;
        string key = charEntry.Trim().ToUpperInvariant();
        if (_charColorCache.TryGetValue(key, out Color cached)) return cached;

        try
        {
            CharacterModel? model = ModelDb.AllCharacters.FirstOrDefault(
                c => string.Equals(c.Id.Entry, key, StringComparison.OrdinalIgnoreCase));
            if (model != null)
            {
                Color c = model.NameColor;
                if (c.A > 0.1f && (c.R + c.G + c.B) > 0.35f)
                {
                    _charColorCache[key] = c;
                    return c;
                }
            }
        }
        catch { /* fallback below */ }

        return key switch
        {
            "IRONCLAD" => new Color(0.831f, 0.447f, 0.416f),    // #D4726A weathered crimson
            "SILENT" => EmeraldOk,                              // #6CA382 dusty sage
            "DEFECT" => new Color(0.420f, 0.639f, 0.769f),      // #6BA3C4 muted frost-cerulean
            "NECROBINDER" => new Color(0.651f, 0.518f, 0.729f), // #A684BA dusty plum
            "REGENT" => GoldText,                               // #EFC851 StsColors.gold
            "FOOL" => new Color(0.800f, 0.541f, 0.620f),        // #CC8A9E weathered rose
            _ => GoldText,
        };
    }

    /// <summary>Safe tactile character-select SFX on explicit user clicks (never spammed).</summary>
    public static void TryPlayCharacterSfx(CharacterModel? model)
    {
        if (model == null) return;
        try
        {
            string? sfx = model.CharacterSelectSfx;
            if (!string.IsNullOrWhiteSpace(sfx))
            {
                SfxCmd.Play(sfx);
            }
        }
        catch { /* silent fallback */ }
    }

    /// <summary>Creates a clean portrait TextureRect for any STS2 character entry.</summary>
    public static TextureRect MakePortrait(string? charEntry, int sizePx)
    {
        return new TextureRect
        {
            Texture = GetCharacterIcon(charEntry),
            CustomMinimumSize = new Vector2(sizePx, sizePx),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
    }

    // =========================================================================
    //  PAINTED MEGA CRIT 9-SLICE StyleBoxTexture BUILDERS
    // =========================================================================

    /// <summary>
    /// Jagged, frayed-edge Mega Crit modal backdrop (<c>fuzzy_nine_patch_char_select.png</c>, 42px 9-slice)
    /// modulated deep weathered slate <c>#192B33F2</c> by default.
    /// Enforces generous corner-safe inner padding so headers, buttons, and footers stay 100% inside
    /// the solid painted core with zero poke through the beveled octagon corners.
    /// </summary>
    public static StyleBox MakeFrayedModalBox(
        Color? tint = null,
        int padH = 28,
        int padV = 24,
        int? padTop = null,
        int? padBottom = null)
    {
        Color mod = tint ?? ObsidianDeep;
        int safeH = Math.Max(padH, 26);
        int safeTop = Math.Max(padTop ?? padV, 22);
        int safeBottom = Math.Max(padBottom ?? padV, 26);
        Texture2D? tex = LoadUiTexture(TexFrayedModal);
        if (tex != null)
        {
            return new StyleBoxTexture
            {
                Texture = tex,
                TextureMarginLeft = 42f,
                TextureMarginTop = 42f,
                TextureMarginRight = 42f,
                TextureMarginBottom = 42f,
                ContentMarginLeft = safeH,
                ContentMarginRight = safeH,
                ContentMarginTop = safeTop,
                ContentMarginBottom = safeBottom,
                ModulateColor = mod,
            };
        }
        StyleBoxFlat fb = MakePanelBox(mod, BrassDim, borderW: 2, radius: 10, padH: safeH, padV: safeTop, shadowSize: 10);
        fb.ContentMarginBottom = safeBottom;
        return fb;
    }

    /// <summary>
    /// Hand-beveled weathered slate &amp; muted cyan-steel rim panel (<c>hover_tip.png</c>) for
    /// Squad Crest, Bot Config Popover, Chat Strip, Activity Toasts, Map Pens Legend, and Superlatives award tiles.
    /// </summary>
    public static StyleBox MakeHoverTipBox(
        Color? tint = null,
        int padH = 14,
        int padV = 12,
        bool wide = false,
        bool compact = false,
        int? padTop = null,
        int? padBottom = null)
    {
        Color mod = tint ?? new Color(1.0f, 1.0f, 1.0f, 0.97f);
        int safeH = Math.Max(padH, compact ? 11 : 14);
        int safeTop = Math.Max(padTop ?? padV, compact ? 9 : 12);
        int safeBottom = Math.Max(padBottom ?? padV, compact ? 10 : 14);
        Texture2D? tex;
        float ml, mt, mr, mb;
        if (wide)
        {
            tex = LoadUiTexture(TexHoverTip);
            ml = 42f; mt = 32f; mr = 54f; mb = 28f;
        }
        else if (compact)
        {
            tex = LoadScaledUiTexture(TexHoverTip, 0.65f, out bool scaled);
            ml = scaled ? 16f : 15f;
            mt = scaled ? 15f : 14f;
            mr = scaled ? 16f : 15f;
            mb = scaled ? 15f : 14f;
        }
        else
        {
            tex = LoadUiTexture(TexHoverTip);
            ml = 24f; mt = 24f; mr = 24f; mb = 24f;
        }

        if (tex != null)
        {
            return new StyleBoxTexture
            {
                Texture = tex,
                TextureMarginLeft = ml,
                TextureMarginTop = mt,
                TextureMarginRight = mr,
                TextureMarginBottom = mb,
                ContentMarginLeft = safeH,
                ContentMarginRight = safeH,
                ContentMarginTop = safeTop,
                ContentMarginBottom = safeBottom,
                ModulateColor = mod,
            };
        }
        StyleBoxFlat fb = MakePanelBox(SlateCardBg, ArcaneTeal * new Color(1f, 1f, 1f, 0.55f), borderW: 1, radius: 8, padH: safeH, padV: safeTop, shadowSize: 6);
        fb.ContentMarginBottom = safeBottom;
        return fb;
    }

    /// <summary>
    /// Native Mega Crit frayed/beveled 9-slice bar container (<c>hover_tip.png</c> with rich dark
    /// slate modulation) for the top-right Solo Live Tutor bar and Squad Crest.
    /// Preserves authentic octagonal cut corners &amp; ragged edges with crisp dark framing.
    /// </summary>
    public static StyleBox MakePillBox(
        int padH = 14,
        int padTop = 10,
        int padBottom = 11,
        bool compact = true)
    {
        return MakeHoverTipBox(
            tint: new Color(0.88f, 0.94f, 0.96f, 0.98f),
            padH: padH,
            padTop: padTop,
            padBottom: padBottom,
            compact: compact);
    }

    // =========================================================================
    //  CRISP OCTAGONAL BUTTONS — the ONE button surface used by every BotTheSpire button
    //  (deck tabs' bodies, ⏸ Wait / ▶ Go!, directives, BRB / ⚙ / –, Tutor controls, modals,
    //  Mod Options tabs, Confirm / Cancel). Replaces the old ragged event_button.png /
    //  popup ribbon / frayed settings-tab textures.
    // =========================================================================

    /// <summary>Fill / border family for <see cref="MakeOctagonButtonBox"/>.</summary>
    public enum OctagonTone
    {
        /// <summary>Neutral dark slate + muted brass rim (default secondary buttons).</summary>
        Slate = 0,
        /// <summary>Warm aged gold + brass rim (active / primary / ON).</summary>
        Gold = 1,
        /// <summary>Sea-teal + teal rim (inactive HUD pills, Confirm).</summary>
        Teal = 2,
        /// <summary>Dried crimson + weathered crimson rim (danger / Cancel).</summary>
        Crimson = 3,
    }

    /// <summary>
    /// Crisp procedural octagon: a <see cref="StyleBoxFlat"/> whose corners use <c>CornerDetail = 1</c>, so each
    /// corner radius collapses into ONE straight 45° segment (uniform bevel, anti-aliased 1–2px border, no
    /// texture slicing artefacts at any size). Content margins come from
    /// <see cref="OctagonButtonMath.ContentMargins"/> — always strictly wider than the bevel so text, emoji and
    /// badges never touch an angled corner at any UI scale (0.8×–1.5×).
    /// </summary>
    public static StyleBoxFlat MakeOctagonBox(
        Color fill,
        Color border,
        int padH,
        int padV,
        float? uiScale = null,
        bool compact = false,
        bool drawCenter = true)
    {
        float s = OctagonButtonMath.SanitizeScale(uiScale ?? AmbientUiScale());
        int bevel = OctagonButtonMath.BevelPx(s, compact);
        int bw = OctagonButtonMath.BorderPx(s);
        OctagonMargins m = OctagonButtonMath.ContentMargins(padH, padV, s, compact);
        return new StyleBoxFlat
        {
            BgColor = fill,
            BorderColor = border,
            BorderWidthLeft = bw,
            BorderWidthTop = bw,
            BorderWidthRight = bw,
            BorderWidthBottom = bw,
            CornerRadiusTopLeft = bevel,
            CornerRadiusTopRight = bevel,
            CornerRadiusBottomLeft = bevel,
            CornerRadiusBottomRight = bevel,
            CornerDetail = 1,
            AntiAliasing = true,
            AntiAliasingSize = 0.6f,
            DrawCenter = drawCenter,
            ContentMarginLeft = m.Left,
            ContentMarginRight = m.Right,
            ContentMarginTop = m.Top,
            ContentMarginBottom = m.Bottom,
            ShadowSize = 0,
        };
    }

    /// <summary>
    /// Octagonal button surface for one Godot button state (<c>normal</c> / <c>hover</c> / <c>pressed</c> /
    /// <c>focus</c> / <c>disabled</c>). <c>focus</c> is a border-only gold ring (Godot draws it over the
    /// current state), so keyboard / D-pad focus never hides hover or pressed feedback.
    /// </summary>
    public static StyleBoxFlat MakeOctagonButtonBox(
        string state,
        OctagonTone tone,
        int padH = 10,
        int padV = 5,
        float? uiScale = null,
        bool compact = false)
    {
        string st = (state ?? "normal").Trim().ToLowerInvariant();
        if (st == "focus")
        {
            return MakeOctagonBox(new Color(0f, 0f, 0f, 0f), new Color(GoldText.R, GoldText.G, GoldText.B, 0.85f),
                padH, padV, uiScale, compact, drawCenter: false);
        }
        (Color fill, Color border) = OctagonStateColors(st, tone);
        return MakeOctagonBox(fill, border, padH, padV, uiScale, compact);
    }

    private static (Color Fill, Color Border) OctagonStateColors(string st, OctagonTone tone)
    {
        if (st == "disabled")
        {
            return (new Color(0.100f, 0.140f, 0.160f, 0.62f), new Color(0.420f, 0.470f, 0.480f, 0.45f));
        }
        bool pressed = st == "pressed";
        bool hover = st == "hover";
        switch (tone)
        {
            case OctagonTone.Gold:
                if (pressed) return (new Color(0.188f, 0.161f, 0.086f, 0.98f), GoldText);
                if (hover) return (new Color(0.320f, 0.278f, 0.152f, 0.99f), GoldText);
                return (new Color(UiContrastMath.PillActiveBgR, UiContrastMath.PillActiveBgG, UiContrastMath.PillActiveBgB, 0.98f), BrassGold);
            case OctagonTone.Crimson:
                if (pressed) return (new Color(0.220f, 0.090f, 0.086f, 0.98f), RoastBorder);
                if (hover) return (new Color(0.400f, 0.170f, 0.160f, 0.99f), new Color(0.863f, 0.518f, 0.494f, 1.00f));
                return (new Color(0.294f, 0.125f, 0.118f, 0.96f), RoastBorder);
            case OctagonTone.Teal:
                if (pressed) return (new Color(0.106f, 0.216f, 0.243f, 0.98f), BrassGold);
                if (hover) return (new Color(0.184f, 0.355f, 0.396f, 0.99f), new Color(0.600f, 0.800f, 0.800f, 0.95f));
                return (new Color(UiContrastMath.PillInactiveBgR, UiContrastMath.PillInactiveBgG, UiContrastMath.PillInactiveBgB, 0.97f),
                    new Color(ArcaneTeal.R, ArcaneTeal.G, ArcaneTeal.B, 0.90f));
            default:
                if (pressed) return (new Color(0.078f, 0.118f, 0.137f, 0.98f), BrassGold);
                if (hover) return (new Color(0.176f, 0.239f, 0.267f, 0.99f), new Color(BrassGold.R, BrassGold.G, BrassGold.B, 0.95f));
                return (new Color(0.118f, 0.169f, 0.188f, 0.97f), new Color(BrassDim.R, BrassDim.G, BrassDim.B, 0.85f));
        }
    }

    /// <summary>
    /// Recessed dark track for 2-segment toggles (<c>[⚡ Live][⛳ Golf]</c>): crisp octagon concentric with its
    /// compact-bevel segments (<see cref="OctagonButtonMath.TrackBevelPx"/>), thin inset padding so both segments
    /// sit tightly paired inside it.
    /// </summary>
    public static StyleBoxFlat MakeSegmentTrackBox(float? uiScale = null)
    {
        float s = OctagonButtonMath.SanitizeScale(uiScale ?? AmbientUiScale());
        int bevel = OctagonButtonMath.TrackBevelPx(s);
        int pad = OctagonButtonMath.TrackPaddingPx(s);
        return new StyleBoxFlat
        {
            BgColor = new Color(0.024f, 0.035f, 0.043f, 0.98f),
            BorderColor = new Color(0.000f, 0.000f, 0.000f, 0.85f),
            BorderWidthLeft = 1,
            BorderWidthTop = 1,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = bevel,
            CornerRadiusTopRight = bevel,
            CornerRadiusBottomLeft = bevel,
            CornerRadiusBottomRight = bevel,
            CornerDetail = 1,
            AntiAliasing = true,
            AntiAliasingSize = 0.6f,
            ContentMarginLeft = pad,
            ContentMarginRight = pad,
            ContentMarginTop = pad,
            ContentMarginBottom = pad,
            ShadowSize = 0,
        };
    }

    /// <summary>Effective UI scale of the live game viewport (1× before <c>NGame</c> exists).</summary>
    private static float AmbientUiScale()
    {
        try
        {
            NGame? game = NGame.Instance;
            if (game != null && GodotObject.IsInstanceValid(game))
            {
                Viewport? vp = game.GetViewport();
                if (vp != null) return GetEffectiveUiScale(vp.GetVisibleRect().Size);
            }
        }
        catch { /* early init: fall back to 1× */ }
        return 1.0f;
    }

    /// <summary>
    /// Top-right HUD / Control Deck pill button surface: crisp octagon in warm gold (<paramref name="active"/>)
    /// or sea-teal, with a slightly smaller bevel for compact titlebar / icon buttons.
    /// </summary>
    public static StyleBox MakePillButtonBox(
        string state,
        bool active,
        bool compactOctagon,
        int padH = 11,
        int padV = 5)
    {
        return MakeOctagonButtonBox(state, active ? OctagonTone.Gold : OctagonTone.Teal, padH, padV, compact: compactOctagon);
    }

    /// <summary>
    /// Compact chamfered octagon plaque (<c>tiny_nine_patch.png</c>, 12px 9-slice) for inset cards,
    /// bot rows, option rows, badges, LineEdits, and the enemy Focus Reticle.
    /// </summary>
    public static StyleBox MakeTinyOctagonBox(Color? tint = null, int padH = 8, int padV = 6)
    {
        Color mod = tint ?? TinyOctagonDeep;
        Texture2D? tex = LoadUiTexture(TexTinyOctagon);
        if (tex != null)
        {
            return new StyleBoxTexture
            {
                Texture = tex,
                TextureMarginLeft = 12f,
                TextureMarginTop = 12f,
                TextureMarginRight = 12f,
                TextureMarginBottom = 12f,
                ContentMarginLeft = padH,
                ContentMarginRight = padH,
                ContentMarginTop = padV,
                ContentMarginBottom = padV,
                ModulateColor = mod,
            };
        }
        return MakePanelBox(mod, BrassDim, borderW: 1, radius: 6, padH: padH, padV: padV, shadowSize: 0);
    }

    /// <summary>
    /// Organic hand-drawn rounded STS2 speech bubble (<c>dialogue_nine_patch.png</c>, 27/28px 9-slice)
    /// tinted for normal banter (<see cref="DialogueBubbleNormal"/>), dried-crimson Roasts
    /// (<see cref="DialogueBubbleRoast"/>), or warm aged-gold Hold Requests (<see cref="DialogueBubbleHold"/>).
    /// </summary>
    public static StyleBox MakeDialogueBubbleBox(Color tint, int padH = 14, int padV = 10)
    {
        Texture2D? tex = LoadUiTexture(TexDialogueBubble);
        if (tex != null)
        {
            return new StyleBoxTexture
            {
                Texture = tex,
                TextureMarginLeft = 27f,
                TextureMarginTop = 28f,
                TextureMarginRight = 27f,
                TextureMarginBottom = 28f,
                ContentMarginLeft = padH,
                ContentMarginRight = padH,
                ContentMarginTop = padV,
                ContentMarginBottom = padV,
                ModulateColor = tint,
            };
        }
        return MakePanelBox(tint, BrassDim, borderW: 1, radius: 10, padH: padH, padV: padV, shadowSize: 6);
    }

    /// <summary>
    /// General button surface (crisp octagon): crimson for <paramref name="danger"/>, warm gold for
    /// <paramref name="active"/> / primary, neutral dark slate otherwise; <paramref name="iconCompact"/> uses the
    /// smaller compact bevel for small square icon buttons. <paramref name="tall"/> is kept for call-site
    /// compatibility (the procedural octagon scales cleanly to any height).
    /// </summary>
    public static StyleBox MakePaintedButtonBox(
        string state,
        bool active = false,
        bool danger = false,
        int padH = 10,
        int padV = 5,
        bool tall = false,
        bool iconCompact = false)
    {
        _ = tall;
        OctagonTone tone = danger ? OctagonTone.Crimson : (active ? OctagonTone.Gold : OctagonTone.Slate);
        return MakeOctagonButtonBox(state, tone, padH, padV, compact: iconCompact);
    }

    /// <summary>Octagonal tab button for <see cref="ModOptionsOverlay"/> (selected = sea-teal + gold rim).</summary>
    public static StyleBox MakeSettingsTabBox(bool selected, bool hover, int padH = 10, int padV = 5)
    {
        Color fill = selected
            ? (hover ? new Color(0.200f, 0.330f, 0.370f, 0.99f) : new Color(DialogueTeal.R, DialogueTeal.G, DialogueTeal.B, 0.98f))
            : (hover ? new Color(0.133f, 0.200f, 0.224f, 0.95f) : new Color(TinyOctagonDeep.R, TinyOctagonDeep.G, TinyOctagonDeep.B, 0.88f));
        Color border = selected
            ? (hover ? GoldText : BrassGold)
            : (hover ? new Color(ArcaneTeal.R, ArcaneTeal.G, ArcaneTeal.B, 0.90f) : new Color(BrassDim.R, BrassDim.G, BrassDim.B, 0.70f));
        return MakeOctagonBox(fill, border, padH, padV);
    }

    /// <summary>Octagonal Confirm (sea-teal) / Cancel (crimson) CTA button surface.</summary>
    public static StyleBox MakeRibbonButtonBox(
        bool confirm,
        bool hover,
        bool pressed = false,
        bool disabled = false,
        int padH = 14,
        int padV = 6)
    {
        string state = disabled ? "disabled" : (pressed ? "pressed" : (hover ? "hover" : "normal"));
        return MakeOctagonButtonBox(state, confirm ? OctagonTone.Teal : OctagonTone.Crimson, padH, padV);
    }

    /// <summary>
    /// True 9-slice hover-tip panel for <see cref="MapColorLegendOverlay"/> (replaces the non-9-slice
    /// <c>map_legend.tres</c> AtlasTexture which warped when stretched horizontally).
    /// Pair with <see cref="GoldText"/> / <see cref="ParchmentText"/> labels.
    /// </summary>
    public static StyleBox MakeMapParchmentLegendBox(int padH = 14, int padV = 11)
    {
        return MakeHoverTipBox(
            tint: new Color(0.95f, 0.98f, 1.0f, 0.96f),
            padH: padH,
            padV: padV,
            compact: true);
    }

    /// <summary>Low-chroma fallback <see cref="StyleBoxFlat"/> used ONLY when a <c>res://</c> asset is unavailable.</summary>
    public static StyleBoxFlat MakePanelBox(
        Color bg,
        Color border,
        int borderW = 2,
        int radius = 10,
        int padH = 12,
        int padV = 10,
        int shadowSize = 8,
        Color? shadowColor = null)
    {
        return new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = borderW,
            BorderWidthTop = borderW,
            BorderWidthRight = borderW,
            BorderWidthBottom = borderW,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            ShadowColor = shadowColor ?? new Color(0.04f, 0.07f, 0.09f, 0.42f),
            ShadowSize = shadowSize,
            ShadowOffset = new Vector2(0, 3),
        };
    }

    public static void StyleLabel(
        Label lbl,
        int fontSize,
        Color color,
        bool bold = false,
        int outlineSize = 2)
    {
        Font? f = bold ? BoldFont : BodyFont;
        if (f != null) lbl.AddThemeFontOverride("font", f);
        lbl.AddThemeFontSizeOverride("font_size", fontSize);
        lbl.AddThemeColorOverride("font_color", color);
        if (outlineSize > 0)
        {
            lbl.AddThemeConstantOverride("outline_size", outlineSize);
            lbl.AddThemeColorOverride("font_outline_color", OutlineDark);
        }
        else
        {
            lbl.AddThemeConstantOverride("outline_size", 0);
        }
    }

    /// <summary>
    /// Applies the crisp octagonal button surface (<see cref="MakePaintedButtonBox"/>; compact bevel for tiny
    /// icon buttons) with complete normal/hover/pressed/focus/disabled states.
    /// Defaults to FocusModeEnum.None so clicking HUD buttons never steals STS2 controller/Space focus;
    /// pass allowFocus: true for lobby / popover / critique buttons wired into D-pad navigation.
    /// </summary>
    public static void StyleButton(
        Button btn,
        int fontSize = 13,
        Color? accentBorder = null,
        Color? textColor = null,
        bool primary = false,
        bool allowFocus = false,
        int padH = 10,
        int padV = 5,
        int radius = 8,
        bool danger = false,
        bool? iconCompact = null,
        bool? tall = null)
    {
        bool isDanger = danger || IsDangerColor(accentBorder);
        bool isCompactIcon = iconCompact ?? (
            (padH <= 6 && padV <= 3)
            || (btn.CustomMinimumSize.X > 0f && btn.CustomMinimumSize.X <= 46f && btn.CustomMinimumSize.Y <= 46f));
        bool isTall = tall ?? (btn.CustomMinimumSize.Y >= 52f);

        btn.FocusMode = allowFocus ? Control.FocusModeEnum.All : Control.FocusModeEnum.None;
        btn.AddThemeStyleboxOverride("normal", MakePaintedButtonBox("normal", active: primary, danger: isDanger, padH: padH, padV: padV, tall: isTall, iconCompact: isCompactIcon));
        btn.AddThemeStyleboxOverride("hover", MakePaintedButtonBox("hover", active: primary, danger: isDanger, padH: padH, padV: padV, tall: isTall, iconCompact: isCompactIcon));
        btn.AddThemeStyleboxOverride("pressed", MakePaintedButtonBox("pressed", active: primary, danger: isDanger, padH: padH, padV: padV, tall: isTall, iconCompact: isCompactIcon));
        btn.AddThemeStyleboxOverride("focus", MakePaintedButtonBox("focus", active: primary, danger: isDanger, padH: padH, padV: padV, tall: isTall, iconCompact: isCompactIcon));
        btn.AddThemeStyleboxOverride("disabled", MakePaintedButtonBox("disabled", active: false, danger: false, padH: padH, padV: padV, tall: isTall, iconCompact: isCompactIcon));

        Font? f = primary ? BoldFont : BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        Color fg = textColor ?? (primary ? GoldText : ParchmentText);
        btn.AddThemeColorOverride("font_color", fg);
        btn.AddThemeColorOverride("font_hover_color", ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", GoldText);
        btn.AddThemeColorOverride("font_focus_color", ParchmentText);
        btn.AddThemeColorOverride("font_disabled_color", new Color(0.68f, 0.67f, 0.63f, 0.62f));
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", OutlineDark);
    }

    /// <summary>Applies the octagonal sea-teal Confirm or crimson Cancel CTA button.</summary>
    public static void StyleRibbonButton(
        Button btn,
        bool confirm,
        int fontSize = 13,
        Color? textColor = null,
        bool allowFocus = false,
        int padH = 14,
        int padV = 6)
    {
        btn.FocusMode = allowFocus ? Control.FocusModeEnum.All : Control.FocusModeEnum.None;
        btn.AddThemeStyleboxOverride("normal", MakeRibbonButtonBox(confirm, hover: false, pressed: false, disabled: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("hover", MakeRibbonButtonBox(confirm, hover: true, pressed: false, disabled: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("pressed", MakeRibbonButtonBox(confirm, hover: false, pressed: true, disabled: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("focus", MakeRibbonButtonBox(confirm, hover: true, pressed: false, disabled: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("disabled", MakeRibbonButtonBox(confirm, hover: false, pressed: false, disabled: true, padH: padH, padV: padV));

        Font? f = BoldFont ?? BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeColorOverride("font_color", textColor ?? ParchmentText);
        btn.AddThemeColorOverride("font_hover_color", GoldText);
        btn.AddThemeColorOverride("font_pressed_color", GoldText);
        btn.AddThemeColorOverride("font_focus_color", GoldText);
        btn.AddThemeColorOverride("font_disabled_color", MutedParchment);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", OutlineDark);
    }

    /// <summary>Applies octagonal Mod Options tab styling (<see cref="MakeSettingsTabBox"/>).</summary>
    public static void StyleSettingsTabButton(
        Button btn,
        bool selected,
        int fontSize = 12,
        int padH = 8,
        int padV = 4)
    {
        btn.FocusMode = Control.FocusModeEnum.None;
        btn.AddThemeStyleboxOverride("normal", MakeSettingsTabBox(selected: selected, hover: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("hover", MakeSettingsTabBox(selected: selected, hover: true, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("pressed", MakeSettingsTabBox(selected: true, hover: false, padH: padH, padV: padV));
        btn.AddThemeStyleboxOverride("focus", MakeSettingsTabBox(selected: selected, hover: true, padH: padH, padV: padV));

        Font? f = selected ? BoldFont : BodyFont;
        if (f != null) btn.AddThemeFontOverride("font", f);
        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeColorOverride("font_color", selected ? GoldText : MutedParchment);
        btn.AddThemeColorOverride("font_hover_color", ParchmentText);
        btn.AddThemeColorOverride("font_pressed_color", GoldText);
        btn.AddThemeConstantOverride("outline_size", 2);
        btn.AddThemeColorOverride("font_outline_color", OutlineDark);
    }

    private static bool IsDangerColor(Color? c)
    {
        if (!c.HasValue) return false;
        Color v = c.Value;
        bool matchesDanger = MathF.Abs(v.R - DangerRed.R) < 0.04f
            && MathF.Abs(v.G - DangerRed.G) < 0.04f
            && MathF.Abs(v.B - DangerRed.B) < 0.04f;
        bool matchesRoast = MathF.Abs(v.R - RoastBorder.R) < 0.04f
            && MathF.Abs(v.G - RoastBorder.G) < 0.04f
            && MathF.Abs(v.B - RoastBorder.B) < 0.04f;
        return matchesDanger || matchesRoast;
    }

    public static void StyleLineEdit(LineEdit edit, int fontSize = 13, Color? accentBorder = null)
    {
        edit.AddThemeStyleboxOverride("normal", MakeTinyOctagonBox(TinyOctagonDeep, padH: 9, padV: 4));
        edit.AddThemeStyleboxOverride("focus", MakeTinyOctagonBox(TinyOctagonTeal, padH: 9, padV: 4));
        edit.AddThemeStyleboxOverride("read_only", MakeTinyOctagonBox(new Color(0.078f, 0.137f, 0.165f, 0.65f), padH: 9, padV: 4));
        Font? f = BodyFont;
        if (f != null) edit.AddThemeFontOverride("font", f);
        edit.AddThemeFontSizeOverride("font_size", fontSize);
        edit.AddThemeColorOverride("font_color", ParchmentText);
        edit.AddThemeColorOverride("font_placeholder_color", MutedParchment);
        edit.AddThemeColorOverride("caret_color", GoldText);
    }

    /// <summary>1-click Squad Preset definitions shared across Native Lobby &amp; Settings.</summary>
    public readonly struct SquadPreset
    {
        public readonly string Id;
        public readonly string ShortLabel;
        public readonly string FullLabel;
        public readonly string Tooltip;
        public readonly float Temperature;
        public readonly int TrashTalkLevel;
        public readonly string[] Personalities;

        public readonly int Chaos;

        public SquadPreset(string id, string shortLabel, string fullLabel, string tooltip, float temp, int chaos, int trashTalk, string[] personalities)
        {
            Id = id;
            ShortLabel = shortLabel;
            FullLabel = fullLabel;
            Tooltip = tooltip;
            Temperature = temp;
            Chaos = chaos;
            TrashTalkLevel = trashTalk;
            Personalities = personalities;
        }
    }

    public static readonly SquadPreset[] SquadPresets = new[]
    {
        new SquadPreset(
            "grandmaster",
            "🏆 GM",
            "🏆 Pure GM (90% A10)",
            "Resets T = 0.00, ε = 0% (argmax always, ΔP(win) ≤ 0%), Mild banter, Tryhard/Steady/Stoic squad.",
            0.00f, 0, 1,
            new[] { "Tryhard", "Balanced", "Stoic" }),
        new SquadPreset(
            "boys2am",
            "🤡 2AM",
            "🤡 Boys @ 2AM",
            "The clip-factory squad: Gremlin + Hype Man + Tryhard, Spicy roasts ON, T = 0.35, ε = 1.5%.",
            0.35f, 1, 2,
            new[] { "Gremlin", "HypeMan", "Tryhard" }),
        new SquadPreset(
            "chaos",
            "🔥 Chaos",
            "🔥 Chaos Squad",
            "Carry 3 wild goblins! Spicy roasts, T = 0.70, ε = 5%, Gremlin/Gremlin/Hype Man.",
            0.70f, 2, 2,
            new[] { "Gremlin", "Gremlin", "HypeMan" }),
    };

    // ---- Shared Screen-Space HUD Geometry Helpers (Cross-Version v0.111 / v0.114 / v0.115) ----

    /// <summary>Computes a Control's axis-aligned bounding box in root viewport coordinates.</summary>
    public static Rect2 GetScreenRect(Control c)
    {
        Transform2D xf = c.GetGlobalTransformWithCanvas();
        Vector2 p0 = xf * Vector2.Zero;
        Vector2 p1 = xf * c.Size;
        Vector2 min = new Vector2(Math.Min(p0.X, p1.X), Math.Min(p0.Y, p1.Y));
        Vector2 max = new Vector2(Math.Max(p0.X, p1.X), Math.Max(p0.Y, p1.Y));
        return new Rect2(min, max - min);
    }

    /// <summary>
    /// Dynamically measures STS2's live <see cref="NTopBar"/> bottom edge and <c>PotionContainer</c> bounds
    /// so BotTheSpire HUD elements never overlap top-bar potions, HP/gold, or right-side map/deck/pause icons.
    /// </summary>
    public static bool TryGetTopBarMetrics(Vector2 vpSize, out float bottomY, out Rect2? potionRect)
    {
        float bestBottomY = Math.Max(70f, vpSize.Y * 0.068f);
        Rect2? foundPotion = null;
        bool foundAny = false;

        try
        {
            NTopBar? topBar = NRun.Instance?.GlobalUi?.TopBar;
            if (topBar == null || !GodotObject.IsInstanceValid(topBar) || !topBar.IsVisibleInTree())
            {
                bottomY = bestBottomY;
                potionRect = null;
                return false;
            }

            float maxReasonableY = vpSize.Y * 0.24f;
            void ConsiderControl(Control? ctrl, bool isPotion = false)
            {
                if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree()) return;
                Rect2 r = GetScreenRect(ctrl);
                if (r.Size.X < 4f || r.Size.Y < 4f) return;
                if (r.End.Y > maxReasonableY) return;
                foundAny = true;
                if (r.End.Y > bestBottomY) bestBottomY = r.End.Y;
                if (isPotion) foundPotion = r;
            }

            // NTopBar root itself (only if it has a bar-shaped height rather than full-viewport anchors)
            Rect2 tbRect = GetScreenRect(topBar);
            if (tbRect.Size.Y >= 24f && tbRect.End.Y <= maxReasonableY)
            {
                foundAny = true;
                if (tbRect.End.Y > bestBottomY) bestBottomY = tbRect.End.Y;
            }

            ConsiderControl(topBar.PotionContainer, isPotion: true);
            ConsiderControl(topBar.Hp);
            ConsiderControl(topBar.Gold);
            ConsiderControl(topBar.FloorIcon);
            ConsiderControl(topBar.RoomIcon);
            ConsiderControl(topBar.Map);
            ConsiderControl(topBar.Deck);
            ConsiderControl(topBar.Pause);
        }
        catch { /* safe fallback */ }

        bottomY = bestBottomY;
        potionRect = foundPotion;
        return foundAny;
    }

    /// <summary>Returns a guaranteed Y coordinate cleanly below STS2's TopBar &amp; PotionContainer.</summary>
    public static float GetSafeTopY(Vector2 vpSize, float pad = 8f)
    {
        TryGetTopBarMetrics(vpSize, out float tbBottom, out _);
        return Math.Max(78f, tbBottom + pad);
    }

    /// <summary>
    /// Finds STS2's visible upper-right run metadata labels (<c>[v0.115.0] (...)</c>, <c>Seed</c>,
    /// and <c>MODDED (X)</c> hosted by <see cref="NGlobalUi.DebugInfo"/> / <see cref="NDebugInfoLabelManager"/>
    /// / <see cref="NRun._seedLabel"/> in the right 35% of the screen below <c>NTopBar</c> and above
    /// <c>y = 220px * scale</c>). Falls back gracefully to <c>topBarBottom + 56f * scale</c> when in a run
    /// if specific nodes aren't found or laid out yet.
    /// </summary>
    public static bool TryGetTopRightMetaBottomY(
        Node? root,
        Vector2 viewportSize,
        out float metaBottomY,
        out Rect2 metaBounds)
    {
        float scale = GetUiScale(viewportSize);
        TryGetTopBarMetrics(viewportSize, out float topBarBottom, out _);

        float minRightEdgeX = viewportSize.X * 0.65f;
        float minPosX = viewportSize.X * 0.50f;
        float minY = Math.Max(0f, topBarBottom - 14f * scale);
        float maxY = Math.Max(topBarBottom + 140f * scale, 220f * scale);

        bool hasAny = false;
        Rect2 accRect = default;

        void ConsiderMetaControl(Control? ctrl)
        {
            if (ctrl == null || !GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree()) return;
            if (ctrl is Label lbl && string.IsNullOrWhiteSpace(lbl.Text)) return;
            if (ctrl is RichTextLabel rtl && string.IsNullOrWhiteSpace(rtl.Text)) return;

            Rect2 r = GetScreenRect(ctrl);
            if (r.Size.X < 4f || r.Size.Y < 4f || r.Size.Y > 120f * scale) return;
            if (r.End.X < minRightEdgeX || r.Position.X < minPosX) return;
            if (r.Position.Y < minY || r.End.Y > maxY) return;

            accRect = hasAny ? accRect.Merge(r) : r;
            hasAny = true;
        }

        static bool IsBotTheSpireLayer(Node n)
        {
            string nm = n.Name.ToString();
            return nm.StartsWith("BotTheSpire", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("AiLobby", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("AiComms", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("AiSpeechBubble", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("MapColorLegend", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("TutorWhatIf", StringComparison.OrdinalIgnoreCase)
                || nm.StartsWith("SquadSuperlatives", StringComparison.OrdinalIgnoreCase);
        }

        static bool LooksLikeMetaLabel(Node n)
        {
            string nm = n.Name.ToString();
            if (nm.Contains("ReleaseInfo", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("ModdedWarning", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("DebugSeed", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("Version", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("Seed", StringComparison.OrdinalIgnoreCase)
                || nm.Contains("Modded", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (n is Label lbl && !string.IsNullOrWhiteSpace(lbl.Text))
            {
                string t = lbl.Text.Trim();
                if (t.Contains("MODDED", StringComparison.OrdinalIgnoreCase)
                    || t.StartsWith("[v", StringComparison.OrdinalIgnoreCase)
                    || t.Contains("(20", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        try
        {
            // 1. Direct exact STS2 run metadata sources (cross-version v0.111 / v0.114 / v0.115)
            NRun? runNode = NRun.Instance;
            if (runNode != null && GodotObject.IsInstanceValid(runNode))
            {
                ConsiderMetaControl(runNode._seedLabel);

                Control? debugInfo = runNode.GlobalUi?.DebugInfo;
                if (debugInfo != null && GodotObject.IsInstanceValid(debugInfo) && debugInfo.IsVisibleInTree())
                {
                    Queue<Node> dq = new Queue<Node>();
                    dq.Enqueue(debugInfo);
                    int visited = 0;
                    while (dq.Count > 0 && visited < 96)
                    {
                        Node n = dq.Dequeue();
                        visited++;
                        if (!GodotObject.IsInstanceValid(n)) continue;
                        string nm = n.Name.ToString();
                        // Skip the hover-only mod list popup container
                        if (nm.Contains("ModWarningContainer", StringComparison.OrdinalIgnoreCase)) continue;

                        if (n is NDebugInfoLabelManager mgr && !mgr.isMainMenu)
                        {
                            ConsiderMetaControl(mgr._releaseInfo);
                            ConsiderMetaControl(mgr._moddedWarning);
                            ConsiderMetaControl(mgr._seed);
                        }
                        else if (n is Label childLbl)
                        {
                            ConsiderMetaControl(childLbl);
                        }

                        int cnt = n.GetChildCount();
                        for (int i = 0; i < cnt; i++)
                        {
                            dq.Enqueue(n.GetChild(i));
                        }
                    }
                }
            }

            // 2. Fallback bounded BFS under provided root (or NRun/NGame) if direct lookup found nothing
            Node? scanRoot = (root != null && GodotObject.IsInstanceValid(root))
                ? root
                : ((Node?)runNode ?? NGame.Instance);
            if (!hasAny && scanRoot != null && GodotObject.IsInstanceValid(scanRoot))
            {
                Queue<Node> q = new Queue<Node>();
                q.Enqueue(scanRoot);
                int visited = 0;
                while (q.Count > 0 && visited < 450)
                {
                    Node n = q.Dequeue();
                    visited++;
                    if (!GodotObject.IsInstanceValid(n) || IsBotTheSpireLayer(n)) continue;
                    string nm = n.Name.ToString();
                    if (nm.Contains("ModWarningContainer", StringComparison.OrdinalIgnoreCase)) continue;

                    if (n is NDebugInfoLabelManager mgr && !mgr.isMainMenu)
                    {
                        ConsiderMetaControl(mgr._releaseInfo);
                        ConsiderMetaControl(mgr._moddedWarning);
                        ConsiderMetaControl(mgr._seed);
                    }
                    else if ((n is Label || n is RichTextLabel) && LooksLikeMetaLabel(n))
                    {
                        ConsiderMetaControl((Control)n);
                    }

                    int cnt = n.GetChildCount();
                    for (int i = 0; i < cnt; i++)
                    {
                        q.Enqueue(n.GetChild(i));
                    }
                }
            }
        }
        catch { /* safe fallback below */ }

        if (hasAny)
        {
            metaBounds = accRect;
            metaBottomY = Math.Max(topBarBottom, accRect.End.Y);
            return true;
        }

        // Graceful fallback when in an active run before metadata labels finish layout
        if (NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance))
        {
            float fallbackH = 56f * scale;
            float fallbackW = 240f * scale;
            metaBottomY = topBarBottom + fallbackH;
            metaBounds = new Rect2(
                Math.Max(0f, viewportSize.X - fallbackW - 12f * scale),
                topBarBottom,
                fallbackW,
                fallbackH);
            return false;
        }

        metaBottomY = topBarBottom;
        metaBounds = default;
        return false;
    }

    /// <summary>
    /// Dynamically measures the right edge of STS2's left-side co-op player portrait stack
    /// (<see cref="NMultiplayerPlayerStateContainer"/>) so overlays never cover teammate portraits.
    /// </summary>
    public static float GetLeftPortraitsRightX(Vector2 vpSize)
    {
        float rightX = 0f;
        try
        {
            NMultiplayerPlayerStateContainer? mp = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
            if (mp == null || !GodotObject.IsInstanceValid(mp) || !mp.IsVisibleInTree())
            {
                return 0f;
            }

            float maxReasonableX = vpSize.X * 0.32f;
            Rect2 mr = GetScreenRect(mp);
            if (mr.Size.X >= 20f && mr.End.X <= maxReasonableX)
            {
                rightX = Math.Max(rightX, mr.End.X);
            }

            int childCount = mp.GetChildCount();
            for (int i = 0; i < childCount; i++)
            {
                if (mp.GetChild(i) is Control c && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree())
                {
                    Rect2 cr = GetScreenRect(c);
                    if (cr.Size.X >= 16f && cr.Size.Y >= 16f && cr.End.X <= maxReasonableX)
                    {
                        rightX = Math.Max(rightX, cr.End.X);
                    }
                }
            }
        }
        catch { /* safe fallback */ }

        return rightX;
    }

    /// <summary>
    /// Returns the safe lower Y boundary above STS2's combat card hand so bottom-anchored enemy
    /// indicators (like the Focus Reticle) never collide with cards in hand.
    /// </summary>
    public static float GetCombatHandSafeTopY(Vector2 vpSize)
    {
        float fallback = vpSize.Y - Math.Max(148f, vpSize.Y * 0.165f);
        try
        {
            Control? hand = NCombatRoom.Instance?.Ui?.Hand;
            if (hand != null && GodotObject.IsInstanceValid(hand) && hand.IsVisibleInTree())
            {
                Rect2 hr = GetScreenRect(hand);
                // Only use hand's top Y if it looks like a bottom-docked hand region (not a full-screen anchor)
                if (hr.Position.Y >= vpSize.Y * 0.55f && hr.Position.Y < vpSize.Y - 40f)
                {
                    return Math.Min(fallback, hr.Position.Y - 8f);
                }
            }
        }
        catch { /* safe fallback */ }

        return fallback;
    }
}
