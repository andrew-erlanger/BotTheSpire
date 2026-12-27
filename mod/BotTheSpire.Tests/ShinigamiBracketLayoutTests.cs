using System;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class ShinigamiBracketLayoutTests
{
    private const float Eps = 1e-3f;

    private static void AssertContained(in HudRect inner, in HudRect outer, string label)
    {
        Assert.False(inner.IsEmpty, $"{label}: inner rect unexpectedly empty");
        Assert.False(outer.IsEmpty, $"{label}: outer rect unexpectedly empty");
        Assert.True(inner.X >= outer.X - Eps, $"{label}: left {inner.X} < {outer.X}");
        Assert.True(inner.Y >= outer.Y - Eps, $"{label}: top {inner.Y} < {outer.Y}");
        Assert.True(inner.Right <= outer.Right + Eps, $"{label}: right {inner.Right} > {outer.Right}");
        Assert.True(inner.Bottom <= outer.Bottom + Eps, $"{label}: bottom {inner.Bottom} > {outer.Bottom}");
    }

    [Theory]
    [InlineData(ShinigamiEntityKind.Relic, 48f, 48f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Relic, 56f, 56f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Relic, 64f, 64f, 1.5f)]
    [InlineData(ShinigamiEntityKind.Relic, 24f, 24f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Relic, 14f, 14f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Card, 160f, 220f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Card, 160f, 220f, 1.25f)]
    [InlineData(ShinigamiEntityKind.Card, 160f, 220f, 2.0f)]
    [InlineData(ShinigamiEntityKind.Creature, 180f, 240f, 0.75f)]
    [InlineData(ShinigamiEntityKind.Creature, 180f, 240f, 1.0f)]
    [InlineData(ShinigamiEntityKind.Creature, 50f, 50f, 1.0f)]
    public void InnerTag_AlwaysContainedUpperLeftWithinBox(ShinigamiEntityKind kind, float w, float h, float scale)
    {
        HudRect raw = new HudRect(100f, 80f, w, h);
        HudRect bracket = ShinigamiBracketLayout.ComputeBracketBox(raw, kind, scale, 1920f, 1080f, ReadOnlySpan<HudRect>.Empty);
        ShinigamiTagLayout tag = ShinigamiBracketLayout.ComputeInnerTagLayout(
            bracket, kind,
            fullTagW: 68f * scale, fullTagH: 14f * scale,
            compactTagW: 34f * scale, compactTagH: 14f * scale,
            alpha: 0.28f, scale: scale);

        AssertContained(bracket, raw, $"{kind} bracket {w}x{h}@{scale}");
        AssertContained(tag.Rect, bracket, $"{kind} tag-in-bracket {w}x{h}@{scale}");
        AssertContained(tag.Rect, raw, $"{kind} tag-in-raw {w}x{h}@{scale}");

        // Upper-left anchored: within a tiny inset of bracket's top-left corner.
        float maxInset = MathF.Max(2f, MathF.Round(2f * scale)) + 0.5f;
        Assert.InRange(tag.Rect.X - bracket.X, 0f, maxInset);
        Assert.InRange(tag.Rect.Y - bracket.Y, 0f, maxInset);

        // Shinigami never uses '%' (that's the Tutor's language).
        Assert.DoesNotContain("%", tag.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(52f)] // standard STS2 spacing (4px gap)
    [InlineData(48f)] // edge-to-edge touching
    public void AdjacentRelics_48x48_ZeroBracketAndTagOverlap(float pitch)
    {
        const int count = 6;
        HudRect[] brackets = new HudRect[count];
        HudRect[] tags = new HudRect[count];

        for (int i = 0; i < count; i++)
        {
            HudRect raw = new HudRect(40f + i * pitch, 72f, 48f, 48f);
            brackets[i] = ShinigamiBracketLayout.ComputeBracketBox(
                raw, ShinigamiEntityKind.Relic, 1.0f, 1920f, 1080f, ReadOnlySpan<HudRect>.Empty);
            AssertContained(brackets[i], raw, $"relic[{i}] bracket");

            ShinigamiTagLayout layout = ShinigamiBracketLayout.ComputeInnerTagLayout(
                brackets[i], ShinigamiEntityKind.Relic,
                fullTagW: 72f, fullTagH: 14f,
                compactTagW: 34f, compactTagH: 14f,
                alpha: 0.25f, scale: 1.0f);
            Assert.Equal(ShinigamiTagMode.MicroBar, layout.Mode);
            tags[i] = layout.Rect;
            AssertContained(tags[i], brackets[i], $"relic[{i}] tag");
            AssertContained(tags[i], raw, $"relic[{i}] tag-in-raw");

            // Check corner bracket metrics stay strictly inside the relic box at both start and end of lock-in.
            foreach (float lockEase in new[] { 0f, 0.5f, 1f })
            {
                ShinigamiBracketMetrics m = ShinigamiBracketLayout.ComputeBracketMetrics(
                    brackets[i], ShinigamiEntityKind.Relic, isPrimary: i == 0, lockEase, 1.0f);
                Assert.True(m.Thickness * 2f <= brackets[i].W);
                Assert.True(m.ArmLength * 2f <= brackets[i].W);
                Assert.True(m.ArmLength * 2f <= brackets[i].H);
            }
        }

        for (int i = 0; i < count; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(brackets[i], brackets[j]));
                Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(tags[i], tags[j]));
            }
        }
    }

    [Fact]
    public void CreatureBox_TrimmedAgainstBottomHpBarAndTopIntent_ZeroOverlap()
    {
        HudRect hitbox = new HudRect(1100f, 340f, 200f, 240f);
        HudRect hpBar = new HudRect(1090f, 540f, 220f, 30f);       // overlaps bottom 40 px of hitbox
        HudRect powers = new HudRect(1090f, 572f, 220f, 28f);      // below hpBar
        HudRect intent = new HudRect(1160f, 310f, 80f, 55f);       // overlaps top 25 px of hitbox
        HudRect neighborHp = new HudRect(1260f, 510f, 180f, 28f);  // adjacent enemy HP bar overlapping bottom-right

        HudRect[] obstacles = { hpBar, powers, intent, neighborHp };
        HudRect trimmed = ShinigamiBracketLayout.ComputeBracketBox(
            hitbox, ShinigamiEntityKind.Creature, 1.0f, 1920f, 1080f, obstacles);

        Assert.False(trimmed.IsEmpty);
        for (int i = 0; i < obstacles.Length; i++)
        {
            Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(trimmed, obstacles[i]));
        }
        Assert.True(trimmed.Bottom <= neighborHp.Y);
        Assert.True(trimmed.Y >= intent.Bottom);

        ShinigamiTagLayout tag = ShinigamiBracketLayout.ComputeInnerTagLayout(
            trimmed, ShinigamiEntityKind.Creature,
            fullTagW: 68f, fullTagH: 14f,
            compactTagW: 32f, compactTagH: 14f,
            alpha: 0.42f, scale: 1.0f);
        AssertContained(tag.Rect, trimmed, "creature tag");
        for (int i = 0; i < obstacles.Length; i++)
        {
            Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(tag.Rect, obstacles[i]));
        }
    }

    [Fact]
    public void CreatureBox_CompletelyCoveredByObstacle_ReturnsEmpty()
    {
        HudRect hitbox = new HudRect(400f, 400f, 100f, 80f);
        HudRect giantOverlay = new HudRect(350f, 350f, 200f, 200f);
        HudRect trimmed = ShinigamiBracketLayout.ComputeBracketBox(
            hitbox, ShinigamiEntityKind.Creature, 1.0f, 1920f, 1080f, new[] { giantOverlay });
        Assert.True(trimmed.IsEmpty);
    }

    [Fact]
    public void CompactMode_DegradesGracefullyAcrossWidths()
    {
        // Box < 56 px wide always uses MicroBar even if kind is Card/Creature.
        HudRect narrow = new HudRect(0f, 0f, 55f, 80f);
        ShinigamiTagLayout narrowTag = ShinigamiBracketLayout.ComputeInnerTagLayout(
            narrow, ShinigamiEntityKind.Card, 60f, 12f, 28f, 12f, 0.5f, 1.0f);
        Assert.Equal(ShinigamiTagMode.MicroBar, narrowTag.Mode);
        AssertContained(narrowTag.Rect, narrow, "narrow <56px");

        // Relic >= 56 px still uses ultra-compact MicroBar so wide text never obscures relic art.
        HudRect relic64 = new HudRect(0f, 0f, 64f, 64f);
        ShinigamiTagLayout relicTag = ShinigamiBracketLayout.ComputeInnerTagLayout(
            relic64, ShinigamiEntityKind.Relic, 60f, 12f, 28f, 12f, 0.5f, 1.0f);
        Assert.Equal(ShinigamiTagMode.MicroBar, relicTag.Mode);
        AssertContained(relicTag.Rect, relic64, "relic 64px");

        // Card where fullTag doesn't fit but compactTag does -> CompactTag.
        HudRect midCard = new HudRect(0f, 0f, 60f, 100f);
        ShinigamiTagLayout compact = ShinigamiBracketLayout.ComputeInnerTagLayout(
            midCard, ShinigamiEntityKind.Card, 72f, 14f, 34f, 14f, 0.37f, 1.0f);
        Assert.Equal(ShinigamiTagMode.CompactTag, compact.Mode);
        Assert.Equal("α.37", compact.Text);
        AssertContained(compact.Rect, midCard, "midCard compact");

        // Card where neither full nor compact text fits -> MicroBar.
        ShinigamiTagLayout fallback = ShinigamiBracketLayout.ComputeInnerTagLayout(
            midCard, ShinigamiEntityKind.Card, 80f, 14f, 70f, 14f, 0.37f, 1.0f);
        Assert.Equal(ShinigamiTagMode.MicroBar, fallback.Mode);
        AssertContained(fallback.Rect, midCard, "midCard fallback micro");

        // Wide Card where full tag fits -> FullTag.
        HudRect wideCard = new HudRect(0f, 0f, 160f, 220f);
        ShinigamiTagLayout full = ShinigamiBracketLayout.ComputeInnerTagLayout(
            wideCard, ShinigamiEntityKind.Card, 72f, 14f, 34f, 14f, 0.28f, 1.0f);
        Assert.Equal(ShinigamiTagMode.FullTag, full.Mode);
        AssertContained(full.Rect, wideCard, "wideCard full");
    }

    [Fact]
    public void MicroPips_ContainedAndNonOverlapping()
    {
        Span<HudRect> pips = stackalloc HudRect[4];
        foreach (HudRect chip in new[] { new HudRect(10f, 10f, 24f, 7f), new HudRect(0f, 0f, 12f, 6f), new HudRect(2f, 2f, 8f, 4f) })
        {
            int n = ShinigamiBracketLayout.ComputeMicroPips(chip, 1.0f, pips);
            Assert.Equal(4, n);
            for (int i = 0; i < n; i++)
            {
                AssertContained(pips[i], chip, $"pip[{i}] in {chip.W}x{chip.H}");
                if (i > 0) Assert.True(pips[i].X >= pips[i - 1].Right - Eps);
                for (int j = i + 1; j < n; j++)
                    Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(pips[i], pips[j]));
            }
        }
    }

    [Fact]
    public void Deconfliction_EnforcesRelicCapAndDropsCollisions()
    {
        HudRect[] boxes = new HudRect[6];
        HudRect[] tags = new HudRect[6];
        ShinigamiEntityKind[] kinds = new ShinigamiEntityKind[6];
        int accepted = 0;
        int relics = 0;

        // 5 well-spaced relics -> only first 3 accepted (maxRelics = 3).
        for (int i = 0; i < 5; i++)
        {
            HudRect b = ShinigamiBracketLayout.ComputeBracketBox(
                new HudRect(i * 52f, 72f, 48f, 48f), ShinigamiEntityKind.Relic, 1.0f, 1920f, 1080f, ReadOnlySpan<HudRect>.Empty);
            HudRect t = ShinigamiBracketLayout.ComputeInnerTagLayout(b, ShinigamiEntityKind.Relic, 70f, 14f, 34f, 14f, 0.2f, 1.0f).Rect;
            if (ShinigamiBracketLayout.CanAcceptCandidate(b, t, ShinigamiEntityKind.Relic, boxes, tags, kinds, accepted, relics))
            {
                boxes[accepted] = b;
                tags[accepted] = t;
                kinds[accepted] = ShinigamiEntityKind.Relic;
                accepted++;
                relics++;
            }
        }
        Assert.Equal(3, relics);
        Assert.Equal(3, accepted);

        // Overlapping creature rejected when >10% overlap with accepted creature.
        HudRect c1 = new HudRect(1000f, 400f, 180f, 200f);
        HudRect t1 = new HudRect(1002f, 402f, 68f, 14f);
        Assert.True(ShinigamiBracketLayout.CanAcceptCandidate(c1, t1, ShinigamiEntityKind.Creature, boxes, tags, kinds, accepted, relics));
        boxes[accepted] = c1; tags[accepted] = t1; kinds[accepted] = ShinigamiEntityKind.Creature; accepted++;

        HudRect c2HeavyOverlap = new HudRect(1050f, 420f, 180f, 200f);
        HudRect t2 = new HudRect(1052f, 422f, 68f, 14f);
        Assert.False(ShinigamiBracketLayout.CanAcceptCandidate(c2HeavyOverlap, t2, ShinigamiEntityKind.Creature, boxes, tags, kinds, accepted, relics));

        // Disjoint creature with colliding tag is still rejected.
        HudRect c3TagCollide = new HudRect(1000f, 400f, 10f, 10f);
        Assert.False(ShinigamiBracketLayout.CanAcceptCandidate(c3TagCollide, t1, ShinigamiEntityKind.Creature, boxes, tags, kinds, accepted, relics));
    }

    [Fact]
    public void DegenerateInputs_NeverThrow()
    {
        HudRect nan = new HudRect(float.NaN, 10f, 48f, 48f);
        Assert.True(ShinigamiBracketLayout.ComputeBracketBox(nan, ShinigamiEntityKind.Relic, float.NaN, 1920f, 1080f, ReadOnlySpan<HudRect>.Empty).IsEmpty);
        ShinigamiTagLayout t = ShinigamiBracketLayout.ComputeInnerTagLayout(default, ShinigamiEntityKind.Relic, float.NaN, -1f, float.PositiveInfinity, 0f, float.NaN, 0f);
        Assert.True(t.Rect.IsEmpty);
        Assert.Equal(0, t.LitSegments);
        Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(nan, new HudRect(0, 0, 100, 100)));
    }

    [Fact]
    public void TryMergeNonEmptyRects_SkipsZeroSizedNHealthBarAndMergesContainerLabelAndHitbox()
    {
        // Regression for #63: NHealthBar root is 0x0 in STS2 while HpBarContainer / _hpLabel hold rendered bounds.
        HudRect zeroHealthBarRoot = new HudRect(350f, 760f, 0f, 0f);
        HudRect hpBarContainer = new HudRect(348f, 756f, 168f, 20f);
        HudRect hpLabel = new HudRect(390f, 752f, 84f, 26f);
        HudRect blockContainer = new HudRect(334f, 752f, 26f, 26f);
        HudRect hpBarHitbox = new HudRect(344f, 754f, 174f, 24f);
        HudRect[] candidates = { zeroHealthBarRoot, hpBarContainer, hpLabel, blockContainer, hpBarHitbox };

        Assert.True(ShinigamiBracketLayout.TryMergeNonEmptyRects(candidates, 2f, 2f, 4f, 4f, out HudRect merged));
        Assert.Equal(334f, merged.X, 3);
        Assert.Equal(752f, merged.Y, 3);
        Assert.Equal(518f, merged.Right, 3);
        Assert.Equal(778f, merged.Bottom, 3);

        // Trim a Necrobinder ally reticle overlapping the 52/66 HP bar -> strictly 0.0 px² overlap.
        HudRect allyHitbox = new HudRect(330f, 520f, 195f, 265f);
        HudRect trimmed = ShinigamiBracketLayout.ComputeBracketBox(
            allyHitbox, ShinigamiEntityKind.Creature, 1.0f, 1920f, 1080f, new[] { merged });
        Assert.False(trimmed.IsEmpty);
        Assert.Equal(0f, ShinigamiBracketLayout.OverlapArea(trimmed, merged));
        Assert.True(trimmed.Bottom <= merged.Y);

        // Fallback to _hpBarHitbox alone when NHealthBar root and containers are empty.
        HudRect[] hitboxOnly = { zeroHealthBarRoot, default, hpBarHitbox };
        Assert.True(ShinigamiBracketLayout.TryMergeNonEmptyRects(hitboxOnly, 2f, 2f, 4f, 4f, out HudRect hbOnly));
        Assert.Equal(hpBarHitbox.X, hbOnly.X, 3);
        Assert.Equal(hpBarHitbox.Y, hbOnly.Y, 3);
        Assert.Equal(hpBarHitbox.W, hbOnly.W, 3);
        Assert.Equal(hpBarHitbox.H, hbOnly.H, 3);

        // All empty / NaN / too small -> returns false cleanly.
        HudRect[] degenerate = { zeroHealthBarRoot, new HudRect(float.NaN, 10f, 100f, 20f), new HudRect(1f, 1f, 1f, 1f) };
        Assert.False(ShinigamiBracketLayout.TryMergeNonEmptyRects(degenerate, 2f, 2f, 4f, 4f, out HudRect empty));
        Assert.True(empty.IsEmpty);
    }

    [Fact]
    public void CreatureReticle_TrimsCleanlyAboveAllOverlappingNeighborAndSelfHpBars_ZeroOverlap()
    {
        // Exact v0.8.0 pre-pt LAW5 co-op regression: ally[0] creature box vs neighbor ally[1] HP bar.
        HudRect ally0CreatureBox = new HudRect(225f, 530f, 211f, 267f);
        HudRect ally0OwnHpBar = new HudRect(476f, 761f, 239f, 54f);
        HudRect ally1NeighborHpBar = new HudRect(193f, 761f, 258f, 70f);
        HudRect[] hpBars = { ally0OwnHpBar, ally1NeighborHpBar };

        HudRect trimmed = ShinigamiBracketLayout.ComputeBracketBox(
            ally0CreatureBox,
            ShinigamiEntityKind.Creature,
            1.0f,
            1920f,
            1200f,
            hpBars,
            hpBars);

        Assert.False(trimmed.IsEmpty);
        Assert.Equal(0.0f, ShinigamiBracketLayout.OverlapArea(trimmed, ally1NeighborHpBar));
        Assert.Equal(0.0f, ShinigamiBracketLayout.OverlapArea(trimmed, ally0OwnHpBar));
        Assert.True(trimmed.Bottom <= ally1NeighborHpBar.Y - ShinigamiBracketLayout.HpBarClearanceMargin + Eps);

        // Sub-pixel grazing regression (pixel-snap rounding safety margin >= 4 px).
        HudRect grazingBox = new HudRect(1399f, 508f, 285f, 285.4f);
        HudRect bossHpBar = new HudRect(1388.4f, 793.5f, 306f, 27.9f);
        HudRect[] bossHpBars = { bossHpBar };

        HudRect trimmedGrazing = ShinigamiBracketLayout.ComputeBracketBox(
            grazingBox,
            ShinigamiEntityKind.Creature,
            1.0f,
            1920f,
            1200f,
            bossHpBars,
            bossHpBars);

        Assert.False(trimmedGrazing.IsEmpty);
        Assert.Equal(0.0f, ShinigamiBracketLayout.OverlapArea(trimmedGrazing, bossHpBar));
        Assert.True(trimmedGrazing.Bottom <= bossHpBar.Y - ShinigamiBracketLayout.HpBarClearanceMargin + Eps);
    }
}
