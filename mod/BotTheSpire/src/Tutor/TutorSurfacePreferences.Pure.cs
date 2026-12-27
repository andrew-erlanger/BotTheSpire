using System;
using System.Collections.Generic;
using System.Globalization;

namespace BotTheSpire.Tutor;

/// <summary>
/// The 8 user-facing Tutor surface toggles shown in the <c>🎛 Tutor Surfaces</c> modal.
/// Order matches the modal checklist and <see cref="TutorSurfacePreferences.All"/>.
/// </summary>
public enum TutorSurfaceKind
{
    Combat = 0,
    CardRewards = 1,
    Loot = 2,
    Shop = 3,
    RestSite = 4,
    Map = 5,
    Events = 6,
    BossRelics = 7,
}

/// <summary>Immutable display &amp; persistence metadata for one <see cref="TutorSurfaceKind"/>.</summary>
public sealed class TutorSurfaceInfo
{
    public TutorSurfaceInfo(
        TutorSurfaceKind kind,
        string key,
        string icon,
        string title,
        string shortLabel,
        string subtitle)
    {
        Kind = kind;
        Key = key;
        Icon = icon;
        Title = title;
        ShortLabel = shortLabel;
        Subtitle = subtitle;
    }

    public TutorSurfaceKind Kind { get; }
    public string Key { get; }
    public string Icon { get; }
    public string Title { get; }
    public string ShortLabel { get; }
    public string Subtitle { get; }
    public int Bit => 1 << (int)Kind;
}

/// <summary>
/// Viewport-clamped geometry for the <c>🎛 Tutor Surfaces</c> modal across 1280×800, 1920×1080, and 2560×1440.
/// </summary>
public readonly struct TutorSurfacesModalLayout
{
    public TutorSurfacesModalLayout(
        float width,
        float height,
        float x,
        float y,
        float listMaxHeight,
        bool needsScroll,
        int headerFontPx,
        int rowFontPx,
        int subtitleFontPx,
        int buttonFontPx,
        int paddingPx)
    {
        Width = width;
        Height = height;
        X = x;
        Y = y;
        ListMaxHeight = listMaxHeight;
        NeedsScroll = needsScroll;
        HeaderFontPx = headerFontPx;
        RowFontPx = rowFontPx;
        SubtitleFontPx = subtitleFontPx;
        ButtonFontPx = buttonFontPx;
        PaddingPx = paddingPx;
    }

    public float Width { get; }
    public float Height { get; }
    public float X { get; }
    public float Y { get; }
    public float ListMaxHeight { get; }
    public bool NeedsScroll { get; }
    public int HeaderFontPx { get; }
    public int RowFontPx { get; }
    public int SubtitleFontPx { get; }
    public int ButtonFontPx { get; }
    public int PaddingPx { get; }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) per-surface Tutor preference mask, persistence helpers,
/// enum mappings, labels, and viewport-safe modal layout math.
/// All 8 surfaces default to ON so existing players see zero unexpected change on upgrade.
/// </summary>
public static class TutorSurfacePreferences
{
    public const int SurfaceCount = 8;
    public const int AllMask = (1 << SurfaceCount) - 1;

    public static readonly IReadOnlyList<TutorSurfaceInfo> All = new[]
    {
        new TutorSurfaceInfo(
            TutorSurfaceKind.Combat,
            key: "combat",
            icon: "⚔",
            title: "Combat",
            shortLabel: "Combat",
            subtitle: "Cards, targets, potions & End Turn"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.CardRewards,
            key: "card_rewards",
            icon: "🃏",
            title: "Card Rewards",
            shortLabel: "Cards",
            subtitle: "Post-combat & card selection drafts"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.Loot,
            key: "loot",
            icon: "💰",
            title: "Loot Screen",
            shortLabel: "Loot",
            subtitle: "Gold, potions, relics & Proceed"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.Shop,
            key: "shop",
            icon: "🛒",
            title: "Shop",
            shortLabel: "Shop",
            subtitle: "Buy, remove & merchant rug"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.RestSite,
            key: "rest_site",
            icon: "🔥",
            title: "Rest Site",
            shortLabel: "Campfire",
            subtitle: "Smith, Rest, Mend & Recall"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.Map,
            key: "map",
            icon: "🗺",
            title: "Map Pathing",
            shortLabel: "Map",
            subtitle: "Reachable nodes & drawn-route coach"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.Events,
            key: "events",
            icon: "📜",
            title: "Events & Neow",
            shortLabel: "Events",
            subtitle: "Neow blessings & event choices"),
        new TutorSurfaceInfo(
            TutorSurfaceKind.BossRelics,
            key: "boss_relics",
            icon: "👑",
            title: "Boss & Treasure Relics",
            shortLabel: "Relics",
            subtitle: "Boss relics & treasure chests"),
    };

    private static readonly string[] CanonicalAllKeys = BuildAllKeys();

    private static string[] BuildAllKeys()
    {
        var arr = new string[All.Count];
        for (int i = 0; i < All.Count; i++) arr[i] = All[i].Key;
        return arr;
    }

    public static string[] AllKeys() => (string[])CanonicalAllKeys.Clone();

    public static TutorSurfaceInfo GetInfo(TutorSurfaceKind kind)
    {
        int idx = (int)kind;
        if (idx >= 0 && idx < All.Count) return All[idx];
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown TutorSurfaceKind");
    }

    public static int Bit(TutorSurfaceKind kind)
    {
        int idx = (int)kind;
        if (idx < 0 || idx >= SurfaceCount)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown TutorSurfaceKind");
        return 1 << idx;
    }

    public static int NormalizeMask(int mask) => mask & AllMask;

    public static bool IsEnabled(int mask, TutorSurfaceKind kind) =>
        (NormalizeMask(mask) & Bit(kind)) != 0;

    public static int SetEnabled(int mask, TutorSurfaceKind kind, bool enabled)
    {
        int norm = NormalizeMask(mask);
        int bit = Bit(kind);
        return enabled ? (norm | bit) : (norm & ~bit);
    }

    public static int Toggle(int mask, TutorSurfaceKind kind) =>
        NormalizeMask(mask) ^ Bit(kind);

    public static int SetAll(bool enabled) => enabled ? AllMask : 0;

    public static int CountEnabled(int mask)
    {
        int norm = NormalizeMask(mask);
        int count = 0;
        for (int i = 0; i < SurfaceCount; i++)
        {
            if ((norm & (1 << i)) != 0) count++;
        }
        return count;
    }

    public static string[] MaskToKeys(int mask)
    {
        int norm = NormalizeMask(mask);
        int count = CountEnabled(norm);
        if (count == 0) return Array.Empty<string>();
        var result = new string[count];
        int w = 0;
        for (int i = 0; i < All.Count; i++)
        {
            if ((norm & All[i].Bit) != 0)
            {
                result[w++] = All[i].Key;
            }
        }
        return result;
    }

    /// <summary>
    /// Converts persisted JSON keys into a normalized bitmask.
    /// <c>null</c> (missing field in legacy configs) defaults safely to <see cref="AllMask"/>;
    /// an explicit empty array <c>[]</c> represents <c>0</c> (all OFF).
    /// Unknown keys are ignored safely.
    /// </summary>
    public static int KeysToMask(IReadOnlyList<string>? keys)
    {
        if (keys == null) return AllMask;
        int mask = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            if (TryParseKey(keys[i], out TutorSurfaceKind kind))
            {
                mask |= Bit(kind);
            }
        }
        return mask;
    }

    public static bool TryParseKey(string? raw, out TutorSurfaceKind kind)
    {
        kind = TutorSurfaceKind.Combat;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string norm = raw.Trim().ToLowerInvariant()
            .Replace("-", "_", StringComparison.Ordinal)
            .Replace(" ", "_", StringComparison.Ordinal);
        string compact = norm.Replace("_", "", StringComparison.Ordinal);

        switch (compact)
        {
            case "combat":
                kind = TutorSurfaceKind.Combat;
                return true;
            case "cardrewards":
            case "cardreward":
            case "cards":
            case "cardselect":
            case "bundle":
            case "bundles":
                kind = TutorSurfaceKind.CardRewards;
                return true;
            case "loot":
            case "reward":
            case "rewards":
            case "lootscreen":
                kind = TutorSurfaceKind.Loot;
                return true;
            case "shop":
            case "merchant":
                kind = TutorSurfaceKind.Shop;
                return true;
            case "restsite":
            case "rest":
            case "campfire":
                kind = TutorSurfaceKind.RestSite;
                return true;
            case "map":
            case "mappathing":
                kind = TutorSurfaceKind.Map;
                return true;
            case "events":
            case "event":
            case "neow":
                kind = TutorSurfaceKind.Events;
                return true;
            case "bossrelics":
            case "bossrelic":
            case "relics":
            case "relic":
            case "treasure":
            case "treasurerelics":
                kind = TutorSurfaceKind.BossRelics;
                return true;
            default:
                return false;
        }
    }

    public static TutorSurfaceKind? FromEvalSurface(EvalSurface surface) => surface switch
    {
        EvalSurface.Combat => TutorSurfaceKind.Combat,
        EvalSurface.CardReward => TutorSurfaceKind.CardRewards,
        EvalSurface.CardSelect => TutorSurfaceKind.CardRewards,
        EvalSurface.Bundle => TutorSurfaceKind.CardRewards,
        EvalSurface.RestSite => TutorSurfaceKind.RestSite,
        EvalSurface.Event => TutorSurfaceKind.Events,
        EvalSurface.Map => TutorSurfaceKind.Map,
        EvalSurface.Shop => TutorSurfaceKind.Shop,
        EvalSurface.Relic => TutorSurfaceKind.BossRelics,
        _ => null,
    };

    public static TutorSurfaceKind? FromOverlaySurfaceKind(TutorOverlaySurfaceKind surface) => surface switch
    {
        TutorOverlaySurfaceKind.Combat => TutorSurfaceKind.Combat,
        TutorOverlaySurfaceKind.CardReward => TutorSurfaceKind.CardRewards,
        TutorOverlaySurfaceKind.CardSelect => TutorSurfaceKind.CardRewards,
        TutorOverlaySurfaceKind.Bundle => TutorSurfaceKind.CardRewards,
        TutorOverlaySurfaceKind.Reward => TutorSurfaceKind.Loot,
        TutorOverlaySurfaceKind.Shop => TutorSurfaceKind.Shop,
        TutorOverlaySurfaceKind.Campfire => TutorSurfaceKind.RestSite,
        TutorOverlaySurfaceKind.Event => TutorSurfaceKind.Events,
        TutorOverlaySurfaceKind.Map => TutorSurfaceKind.Map,
        TutorOverlaySurfaceKind.Relic => TutorSurfaceKind.BossRelics,
        _ => null,
    };

    /// <summary>Compact count label such as <c>"8/8"</c>, <c>"1/8 (Cards)"</c>, or <c>"0/8"</c>.</summary>
    public static string FormatSummaryLabel(int mask)
    {
        int norm = NormalizeMask(mask);
        int count = CountEnabled(norm);
        string ratio = $"{count.ToString(CultureInfo.InvariantCulture)}/{SurfaceCount.ToString(CultureInfo.InvariantCulture)}";
        if (count == 1)
        {
            for (int i = 0; i < All.Count; i++)
            {
                if ((norm & All[i].Bit) != 0)
                {
                    return $"{ratio} ({All[i].ShortLabel})";
                }
            }
        }
        return ratio;
    }

    /// <summary>Compact button label for Deck › Tutor and F5 › 🎓 Tutor.</summary>
    public static string FormatDeckButtonLabel(int mask) =>
        $"🎛 Surfaces ({FormatSummaryLabel(mask)})";

    /// <summary>
    /// High-visibility Surfaces button label (#125) used on both the Control Deck and F5/Settings:
    /// calm <c>"Surfaces (8/8)"</c> when all enabled, amber warning <c>"⚠ Surfaces (k/8)"</c> when
    /// partially filtered, and strong warning <c>"⚠ Surfaces (0/8 OFF)"</c> when none are enabled.
    /// </summary>
    public static string FormatSurfacesButtonLabel(int enabledCount, int totalCount = SurfaceCount)
    {
        int safeTotal = Math.Max(1, totalCount);
        int safeEnabled = Math.Clamp(enabledCount, 0, safeTotal);
        if (safeEnabled == safeTotal)
        {
            return $"Surfaces ({safeEnabled.ToString(CultureInfo.InvariantCulture)}/{safeTotal.ToString(CultureInfo.InvariantCulture)})";
        }
        if (safeEnabled == 0)
        {
            return $"⚠ Surfaces (0/{safeTotal.ToString(CultureInfo.InvariantCulture)} OFF)";
        }
        return $"⚠ Surfaces ({safeEnabled.ToString(CultureInfo.InvariantCulture)}/{safeTotal.ToString(CultureInfo.InvariantCulture)})";
    }

    /// <summary>
    /// Multi-line tooltip explicitly listing enabled and disabled Tutor surfaces (#125)
    /// so players can see at a glance why highlights or grading may be suppressed.
    /// </summary>
    public static string FormatSurfacesTooltip(int mask)
    {
        int norm = NormalizeMask(mask);
        int count = CountEnabled(norm);
        var enabled = new List<string>(SurfaceCount);
        var disabled = new List<string>(SurfaceCount);
        for (int i = 0; i < All.Count; i++)
        {
            if ((norm & All[i].Bit) != 0) enabled.Add(All[i].Title);
            else disabled.Add(All[i].Title);
        }

        string countStr = $"{count.ToString(CultureInfo.InvariantCulture)}/{SurfaceCount.ToString(CultureInfo.InvariantCulture)}";
        if (count == SurfaceCount)
        {
            return $"All {countStr} Tutor surfaces enabled.\nEnabled: {string.Join(", ", enabled)}\nClick to customize individual screens.";
        }
        if (count == 0)
        {
            return $"⚠ All Tutor surfaces OFF (0/{SurfaceCount.ToString(CultureInfo.InvariantCulture)}) — Tutor is paused on every screen.\nDisabled: {string.Join(", ", disabled)}\nClick to enable screens.";
        }
        return $"⚠ Partial Tutor surfaces ({countStr} active).\nEnabled: {string.Join(", ", enabled)}\nDisabled: {string.Join(", ", disabled)}\nClick to enable or customize screens.";
    }

    /// <summary>
    /// Toast message displayed when toggling Live Tutor via hotkey (default F6) or UI button (#125/#132),
    /// warning explicitly whenever fewer than all 8 Tutor surfaces are enabled.
    /// Pass <c>null</c> or blank <paramref name="hotkeyLabel"/> when triggered with no bound hotkey.
    /// </summary>
    public static string FormatTutorToggleToast(bool nowOn, string? hotkeyLabel, int enabledMask)
    {
        string hk = string.IsNullOrWhiteSpace(hotkeyLabel) ? "" : hotkeyLabel.Trim();
        string suffix = hk.Length > 0 ? $" ({hk})" : "";
        if (!nowOn)
        {
            return $"🎓 Live Tutor: OFF{suffix}";
        }

        int norm = NormalizeMask(enabledMask);
        int count = CountEnabled(norm);
        if (count == SurfaceCount)
        {
            return $"🎓 Live Tutor: ON{suffix}";
        }
        if (count == 0)
        {
            return $"🎓 Live Tutor: ON{suffix} — ⚠ 0/{SurfaceCount.ToString(CultureInfo.InvariantCulture)} surfaces enabled! Open Surfaces to enable";
        }
        if (count == 1)
        {
            for (int i = 0; i < All.Count; i++)
            {
                if ((norm & All[i].Bit) != 0)
                {
                    return $"🎓 Live Tutor: ON{suffix} — ⚠ 1/{SurfaceCount.ToString(CultureInfo.InvariantCulture)} surfaces ({All[i].Title} only)";
                }
            }
        }
        return $"🎓 Live Tutor: ON{suffix} — ⚠ {count.ToString(CultureInfo.InvariantCulture)}/{SurfaceCount.ToString(CultureInfo.InvariantCulture)} surfaces active";
    }

    /// <summary>
    /// Returns the subtle toast duration for Live Tutor ON/OFF toggles: extended 3.6s when turning ON
    /// with fewer than all 8 surfaces enabled, otherwise 1.8s.
    /// </summary>
    public static ulong ResolveTutorToggleToastDurationMs(bool nowOn, int enabledMask) =>
        nowOn && CountEnabled(enabledMask) < SurfaceCount ? 3_600UL : 1_800UL;

    /// <summary>Live status footer displayed inside the Tutor Surfaces modal.</summary>
    public static string FormatFooterSummary(int mask)
    {
        int norm = NormalizeMask(mask);
        int count = CountEnabled(norm);
        if (count == SurfaceCount) return "All 8 surfaces active";
        if (count == 0) return "Active: 0/8 — Tutor paused on all screens";
        if (count == 1)
        {
            for (int i = 0; i < All.Count; i++)
            {
                if ((norm & All[i].Bit) != 0)
                {
                    return $"Active: 1/8 ({All[i].Title})";
                }
            }
        }
        if (count <= 3)
        {
            var names = new List<string>(count);
            for (int i = 0; i < All.Count; i++)
            {
                if ((norm & All[i].Bit) != 0) names.Add(All[i].ShortLabel);
            }
            return $"Active: {count.ToString(CultureInfo.InvariantCulture)}/{SurfaceCount.ToString(CultureInfo.InvariantCulture)} ({string.Join(", ", names)})";
        }
        return $"Active: {count.ToString(CultureInfo.InvariantCulture)}/{SurfaceCount.ToString(CultureInfo.InvariantCulture)} surfaces";
    }

    /// <summary>
    /// Computes viewport-safe modal dimensions and font sizes (all &gt;= 11px) so the modal never clips
    /// on 1280×800, 1920×1080, or 2560×1440 at any standard UI scale.
    /// </summary>
    public static TutorSurfacesModalLayout ComputeModalLayout(float vpW, float vpH, float uiScale)
    {
        float vw = float.IsFinite(vpW) && vpW >= 320f ? vpW : 1920f;
        float vh = float.IsFinite(vpH) && vpH >= 240f ? vpH : 1080f;
        float s = float.IsFinite(uiScale) ? Math.Clamp(uiScale, 0.80f, 1.50f) : 1.0f;

        const float margin = 16f;
        int headerFont = Math.Max(15, (int)MathF.Round(18f * s));
        int rowFont = Math.Max(12, (int)MathF.Round(13f * s));
        int subtitleFont = Math.Max(11, (int)MathF.Round(11f * s));
        int buttonFont = Math.Max(11, (int)MathF.Round(13f * s));
        int pad = Math.Clamp((int)MathF.Round(14f * s), 10, 22);

        float preferredW = MathF.Round(520f * s);
        float maxW = MathF.Max(300f, vw - 2f * margin);
        float width = Math.Clamp(preferredW, MathF.Min(420f, maxW), maxW);

        // Estimate 8 rows (each ~52px scaled) + header/actions/footer chrome (~188px scaled).
        float rowH = MathF.Ceiling(48f * s);
        float rowSep = MathF.Ceiling(5f * s);
        float fullListH = SurfaceCount * rowH + (SurfaceCount - 1) * rowSep;
        float chromeH = MathF.Ceiling(188f * s) + pad * 2f;
        float maxH = MathF.Max(220f, vh - 2f * margin);

        float preferredH = chromeH + fullListH;
        bool needsScroll = preferredH > maxH;
        float height = MathF.Min(preferredH, maxH);
        float listMaxH = MathF.Max(120f, needsScroll ? (maxH - chromeH) : fullListH);

        float x = Math.Clamp((vw - width) * 0.5f, margin, MathF.Max(margin, vw - width - margin));
        float y = Math.Clamp((vh - height) * 0.5f, margin, MathF.Max(margin, vh - height - margin));

        return new TutorSurfacesModalLayout(
            width,
            height,
            x,
            y,
            listMaxH,
            needsScroll,
            headerFont,
            rowFont,
            subtitleFont,
            buttonFont,
            pad);
    }
}
