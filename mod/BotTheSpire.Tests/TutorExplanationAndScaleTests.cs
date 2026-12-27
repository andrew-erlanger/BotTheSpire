using System;
using System.Collections.Generic;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Permanent Tier 1 SRE Regression Gate for:
///   1. Rich English Hover Whisper (<see cref="LocalTacticalExplainer.ExplainHover(TutorCritiqueContext, HoverWhisperTier)"/>)
///      and Full-Paragraph [?]/H Deep Breakdown (<see cref="LocalTacticalExplainer.ExplainDeepParagraph"/>)
///      across ALL 8 STS2 decision surfaces (9 <see cref="TutorDecisionKind"/> values + Neow), ensuring
///      ZERO hollow boilerplate and concrete grounded tactical/macro reasoning.
///   2. Global UI Scale math (<see cref="UiScaleMath"/>) monotonicity, readable font floor (&gt;= 13px at 100%),
///      and 85%–150% preset scaling invariants.
/// </summary>
public sealed class TutorExplanationAndScaleTests
{
    public static IEnumerable<object[]> AllDecisionContexts()
    {
        yield return new object[]
        {
            "CombatPlayCard",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.CombatPlayCard,
                Act = 1,
                Floor = 4,
                RoundNumber = 1,
                PlayerHp = 68,
                PlayerMaxHp = 80,
                PlayerBlock = 0,
                PlayerEnergy = 3,
                IncomingDamage = 14,
                UnblockedIncomingDamage = 14,
                AliveEnemies = 2,
                HumanActionLabel = "Strike -> Jaw Worm",
                GmActionLabel = "Bash -> Jaw Worm",
                ThirdActionLabel = "Defend",
                HumanActionRow = 1,
                GmActionRow = 0,
                HumanProb = 0.08f,
                GmProb = 0.78f,
                ThirdProb = 0.14f,
                HasLogitGap = true,
                LogitGap = 2.1f,
                EstimatedPwinDropPct = 4.6f,
                CalibratedPwin = 0.74f,
                HumanCardId = "STRIKE_IRONCLAD",
                HumanCardTitle = "Strike",
                HumanCardIsAttack = true,
                HumanCardCost = 1,
                GmCardId = "BASH",
                GmCardTitle = "Bash",
                GmCardIsAttack = true,
                GmCardAppliesVulnerable = true,
                GmCardCost = 2,
                GmTargetName = "Jaw Worm",
                GmTargetHp = 42,
                GmTargetHasVulnerable = false,
            },
            new[] { "Bash", "Vulnerable", "Strike", "HP" },
        };

        yield return new object[]
        {
            "CombatEndTurn",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.CombatEndTurn,
                Act = 1,
                Floor = 5,
                RoundNumber = 2,
                PlayerHp = 54,
                PlayerMaxHp = 80,
                PlayerBlock = 5,
                PlayerEnergy = 2,
                IncomingDamage = 16,
                UnblockedIncomingDamage = 11,
                AliveEnemies = 1,
                HumanActionLabel = "End Turn",
                GmActionLabel = "Defend",
                ThirdActionLabel = "Strike -> Cultist",
                HumanActionRow = 3,
                GmActionRow = 0,
                HumanProb = 0.04f,
                GmProb = 0.81f,
                ThirdProb = 0.15f,
                HasLogitGap = true,
                LogitGap = 2.9f,
                EstimatedPwinDropPct = 6.2f,
                CalibratedPwin = 0.69f,
                GmCardTitle = "Defend",
                GmCardGainsBlock = true,
                GmCardCost = 1,
            },
            new[] { "Defend", "Block", "11", "HP" },
        };

        yield return new object[]
        {
            "CardReward",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.CardReward,
                Act = 1,
                Floor = 6,
                PlayerHp = 66,
                PlayerMaxHp = 80,
                PlayerGold = 142,
                DeckSize = 14,
                HumanActionLabel = "Clash",
                GmActionLabel = "Pommel Strike",
                ThirdActionLabel = "Skip",
                HumanActionRow = 2,
                GmActionRow = 0,
                HumanProb = 0.09f,
                GmProb = 0.72f,
                ThirdProb = 0.19f,
                EstimatedPwinDropPct = 3.8f,
                CalibratedPwin = 0.77f,
                HumanCardTitle = "Clash",
                HumanCardRarity = "Common",
                HumanCardType = "Attack",
                GmCardTitle = "Pommel Strike",
                GmCardRarity = "Common",
                GmCardType = "Attack",
            },
            new[] { "Pommel Strike", "14", "Act 1", "deck" },
        };

        yield return new object[]
        {
            "Event_Neow",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Event,
                Act = 1,
                Floor = 1,
                PlayerHp = 80,
                PlayerMaxHp = 80,
                PlayerGold = 99,
                DeckSize = 10,
                EventTitle = "Neow",
                IsNeowEvent = true,
                HumanActionLabel = "Gain 8 Max HP",
                HumanOptionDesc = "Gain 8 Max HP.",
                GmActionLabel = "Obtain a random common Relic",
                GmOptionDesc = "Obtain a random common Relic.",
                ThirdActionLabel = "Gain 100 Gold",
                HumanActionRow = 1,
                GmActionRow = 0,
                HumanProb = 0.11f,
                GmProb = 0.67f,
                ThirdProb = 0.22f,
                EstimatedPwinDropPct = 3.2f,
                CalibratedPwin = 0.61f,
            },
            new[] { "Relic", "Neow", "Act 1", "Max HP" },
        };

        yield return new object[]
        {
            "Event_Standard",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Event,
                Act = 2,
                Floor = 21,
                PlayerHp = 48,
                PlayerMaxHp = 80,
                PlayerGold = 185,
                DeckSize = 19,
                EventTitle = "Golden Idol",
                IsNeowEvent = false,
                HumanActionLabel = "Grab Idol (Curse)",
                HumanOptionDesc = "Obtain Golden Idol and become Cursed - Injury.",
                GmActionLabel = "Remove a Card",
                GmOptionDesc = "Remove a card from your deck.",
                ThirdActionLabel = "Leave",
                HumanActionRow = 1,
                GmActionRow = 0,
                HumanProb = 0.07f,
                GmProb = 0.74f,
                ThirdProb = 0.19f,
                EstimatedPwinDropPct = 4.9f,
                CalibratedPwin = 0.64f,
            },
            new[] { "Golden Idol", "48/80 HP", "185g", "Curse" },
        };

        yield return new object[]
        {
            "Map",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Map,
                Act = 1,
                Floor = 7,
                PlayerHp = 34,
                PlayerMaxHp = 80,
                PlayerGold = 240,
                HumanActionLabel = "Row 8 Elite (col 2)",
                GmActionLabel = "Row 8 Campfire (col 4)",
                ThirdActionLabel = "Row 8 Shop (col 5)",
                HumanActionRow = 0,
                GmActionRow = 1,
                HumanProb = 0.08f,
                GmProb = 0.76f,
                ThirdProb = 0.16f,
                EstimatedPwinDropPct = 7.1f,
                CalibratedPwin = 0.58f,
                HumanMapRoomType = "Elite",
                GmMapRoomType = "Campfire",
                HumanRouteSummary = "Elite → Monster → Elite",
                GmRouteSummary = "Campfire → Shop → Elite",
                GmRouteHasShop = true,
            },
            new[] { "Campfire", "34/80 HP", "240g", "Elite" },
        };

        yield return new object[]
        {
            "Shop",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Shop,
                Act = 2,
                Floor = 22,
                PlayerHp = 61,
                PlayerMaxHp = 80,
                PlayerGold = 275,
                DeckSize = 21,
                HumanActionLabel = "Heavy Blade",
                GmActionLabel = "Card Removal",
                ThirdActionLabel = "Save Gold",
                HumanActionRow = 2,
                GmActionRow = 0,
                HumanProb = 0.06f,
                GmProb = 0.73f,
                ThirdProb = 0.21f,
                EstimatedPwinDropPct = 3.9f,
                CalibratedPwin = 0.71f,
                HumanItemCost = 75,
                GmItemCost = 75,
                HumanItemCategory = "Card",
                GmItemCategory = "Card Removal",
                GmIsSaveGold = false,
            },
            new[] { "Card Removal", "275g", "21", "Heavy Blade" },
        };

        yield return new object[]
        {
            "RestSite",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.RestSite,
                Act = 1,
                Floor = 12,
                PlayerHp = 71,
                PlayerMaxHp = 80,
                PlayerGold = 120,
                DeckSize = 15,
                HumanActionLabel = "Rest",
                GmActionLabel = "Smith",
                HumanOptionId = "HEAL",
                GmOptionId = "SMITH",
                HumanActionRow = 0,
                GmActionRow = 1,
                HumanProb = 0.09f,
                GmProb = 0.88f,
                EstimatedPwinDropPct = 4.2f,
                CalibratedPwin = 0.79f,
            },
            new[] { "Smith", "71/80 HP", "Rest", "upgrade" },
        };

        yield return new object[]
        {
            "Relic",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Relic,
                Act = 1,
                Floor = 17,
                PlayerHp = 64,
                PlayerMaxHp = 80,
                PlayerGold = 160,
                DeckSize = 17,
                RelicCount = 4,
                IsBossOrChooseRelic = true,
                HumanActionLabel = "Tiny House",
                GmActionLabel = "Runic Pyramid",
                ThirdActionLabel = "Cursed Key",
                HumanRelicTitle = "Tiny House",
                GmRelicTitle = "Runic Pyramid",
                HumanRelicRarity = "Boss",
                GmRelicRarity = "Boss",
                HumanRelicDesc = "Gain 50 Gold, 5 Max HP, a potion, a card, and upgrade a random card.",
                GmRelicDesc = "At the end of your turn, you no longer discard your hand.",
                HumanActionRow = 2,
                GmActionRow = 0,
                HumanProb = 0.05f,
                GmProb = 0.79f,
                ThirdProb = 0.16f,
                EstimatedPwinDropPct = 8.4f,
                CalibratedPwin = 0.82f,
            },
            new[] { "Runic Pyramid", "Tiny House", "relic", "Act 1" },
        };

        yield return new object[]
        {
            "CardSelect",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.CardSelect,
                Act = 1,
                Floor = 12,
                PlayerHp = 71,
                PlayerMaxHp = 80,
                PlayerGold = 120,
                DeckSize = 15,
                CardSelectKindName = "Smith Upgrade",
                CardSelectIsUpgrade = true,
                HumanActionLabel = "Strike",
                GmActionLabel = "Bash",
                ThirdActionLabel = "Defend",
                HumanActionRow = 3,
                GmActionRow = 0,
                HumanProb = 0.04f,
                GmProb = 0.84f,
                ThirdProb = 0.12f,
                EstimatedPwinDropPct = 4.1f,
                CalibratedPwin = 0.78f,
            },
            new[] { "Bash", "Strike", "15", "upgrad" },
        };

        yield return new object[]
        {
            "Bundle",
            new TutorCritiqueContext
            {
                Kind = TutorDecisionKind.Bundle,
                Act = 1,
                Floor = 1,
                PlayerHp = 80,
                PlayerMaxHp = 80,
                PlayerGold = 99,
                DeckSize = 10,
                HumanActionLabel = "Pack #2 (Heavy Blade, Clash, Wild Strike)",
                GmActionLabel = "Pack #1 (Pommel Strike, Shrug It Off, Inflame)",
                ThirdActionLabel = "Pack #3 (Anger, Twin Strike, Flex)",
                HumanBundleCardsSummary = "Heavy Blade, Clash, Wild Strike",
                GmBundleCardsSummary = "Pommel Strike, Shrug It Off, Inflame",
                ThirdBundleCardsSummary = "Anger, Twin Strike, Flex",
                HumanBundleCardCount = 3,
                GmBundleCardCount = 3,
                HumanBundleAttacks = 3,
                HumanBundleSkills = 0,
                HumanBundlePowers = 0,
                HumanBundleAvgCost = 1.0f,
                GmBundleAttacks = 1,
                GmBundleSkills = 1,
                GmBundlePowers = 1,
                GmBundleAvgCost = 1.0f,
                BundleCanSkip = false,
                HumanActionRow = 1,
                GmActionRow = 0,
                HumanProb = 0.08f,
                GmProb = 0.74f,
                ThirdProb = 0.18f,
                EstimatedPwinDropPct = 5.2f,
                CalibratedPwin = 0.79f,
            },
            new[] { "Pommel Strike", "Inflame", "Heavy Blade", "Pack #1" },
        };
    }

    [Theory]
    [MemberData(nameof(AllDecisionContexts))]
    public void ExplainHover_All8Surfaces_AllTiers_AreRichNonHollowAndGrounded(
        string surfaceLabel,
        TutorCritiqueContext ctx,
        string[] expectedDomainTokens)
    {
        HoverWhisperTier[] tiers = { HoverWhisperTier.GmPick, HoverWhisperTier.CloseAlternative, HoverWhisperTier.Blunder };
        foreach (HoverWhisperTier tier in tiers)
        {
            string hover = LocalTacticalExplainer.ExplainHover(ctx, tier);
            Assert.True(hover.Length >= 40, $"{surfaceLabel}/{tier} hover too short ({hover.Length}): '{hover}'");
            Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(hover), $"{surfaceLabel}/{tier} emitted hollow boilerplate: '{hover}'");
            Assert.True(LocalTacticalExplainer.CountSentences(hover) >= 2, $"{surfaceLabel}/{tier} should be 2 crisp sentences: '{hover}'");

            bool mentionsDomain = false;
            foreach (string token in expectedDomainTokens)
            {
                if (hover.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    mentionsDomain = true;
                    break;
                }
            }
            Assert.True(mentionsDomain, $"{surfaceLabel}/{tier} missing concrete domain context ({string.Join(", ", expectedDomainTokens)}): '{hover}'");
        }
    }

    [Theory]
    [MemberData(nameof(AllDecisionContexts))]
    public void ExplainDeepParagraph_All8Surfaces_ProducesRichMultiSentenceBreakdown(
        string surfaceLabel,
        TutorCritiqueContext ctx,
        string[] expectedDomainTokens)
    {
        string para = LocalTacticalExplainer.ExplainDeepParagraph(ctx);
        Assert.True(para.Length >= 140, $"{surfaceLabel} deep paragraph too short ({para.Length}): '{para}'");
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(para), $"{surfaceLabel} deep paragraph flagged hollow: '{para}'");
        Assert.True(LocalTacticalExplainer.CountSentences(para) >= 3, $"{surfaceLabel} deep paragraph should have >= 3 sentences: '{para}'");
        Assert.Contains("Macro takeaway:", para, StringComparison.OrdinalIgnoreCase);

        int hits = 0;
        foreach (string token in expectedDomainTokens)
        {
            if (para.Contains(token, StringComparison.OrdinalIgnoreCase)) hits++;
        }
        Assert.True(hits >= 2, $"{surfaceLabel} deep paragraph should cite concrete state/option facts (hits={hits}): '{para}'");
    }

    [Theory]
    [InlineData("Gain 100 Gold", "Gain 100 Gold.", "gold")]
    [InlineData("Remove a Card", "Remove a card from your deck.", "thins")]
    [InlineData("Transform a Card", "Transform a card into a random card.", "starter")]
    [InlineData("Upgrade a Card", "Upgrade a card in your deck.", "tempo")]
    [InlineData("Choose a Rare Card", "Choose a Rare card to obtain.", "Rare")]
    [InlineData("Lose 7 HP for Relic", "Lose 7 HP. Obtain a random common Relic.", "HP")]
    [InlineData("Obtain a Curse for 250 Gold", "Gain 250 Gold. Obtain a random Curse.", "Curse")]
    [InlineData("Obtain 3 Random Potions", "Obtain 3 random Potions.", "elite")]
    public void NeowBlessings_KeywordAwareTradeoffsAreRich(string hoveredLabel, string hoveredDesc, string expectedConcept)
    {
        var ctx = new TutorCritiqueContext
        {
            Kind = TutorDecisionKind.Event,
            Act = 1,
            Floor = 1,
            PlayerHp = 80,
            PlayerMaxHp = 80,
            PlayerGold = 99,
            DeckSize = 10,
            EventTitle = "Neow",
            IsNeowEvent = true,
            HumanActionLabel = hoveredLabel,
            HumanOptionDesc = hoveredDesc,
            GmActionLabel = "Obtain a random common Relic",
            GmOptionDesc = "Obtain a random common Relic.",
            HumanProb = 0.10f,
            GmProb = 0.72f,
            EstimatedPwinDropPct = 3.5f,
            CalibratedPwin = 0.63f,
        };

        string hover = LocalTacticalExplainer.ExplainHover(ctx, HoverWhisperTier.Blunder);
        Assert.True(hover.Length >= 60);
        Assert.False(LocalTacticalExplainer.IsHollowBoilerplate(hover));
        Assert.Contains(expectedConcept, hover, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("GM doesn't like this")]
    [InlineData("GM prefers Bash over Strike.")]
    [InlineData("GM strongly prefers Runic Pyramid here.")]
    [InlineData("Tiny House is solid too (GM slightly prefers Runic Pyramid).")]
    public void IsHollowBoilerplate_RejectsOldHollowStubs(string stub)
    {
        Assert.True(LocalTacticalExplainer.IsHollowBoilerplate(stub), $"Expected hollow stub to be flagged: '{stub}'");
    }

    [Fact]
    public void UiScaleMath_PresetsAreMonotonicAndRespectReadableFloor()
    {
        float[] presets = UiScaleMath.Presets;
        Assert.Equal(new[] { 0.85f, 1.00f, 1.15f, 1.30f, 1.50f }, presets);

        for (int i = 1; i < presets.Length; i++)
        {
            Assert.True(presets[i] > presets[i - 1], $"Preset {i} must strictly exceed preset {i - 1}");
            Assert.True(UiScaleMath.ScaledFont(14, presets[i]) > UiScaleMath.ScaledFont(14, presets[i - 1]),
                $"ScaledFont(14) must strictly grow from {presets[i - 1]} to {presets[i]}");
            Assert.True(UiScaleMath.ScaledPx(340f, presets[i]) > UiScaleMath.ScaledPx(340f, presets[i - 1]),
                $"ScaledPx(340) must strictly grow from {presets[i - 1]} to {presets[i]}");
        }

        Assert.True(UiScaleMath.ScaledFont(14, 1.00f) >= 14);
        Assert.True(UiScaleMath.ScaledFont(14, 1.30f) >= 18);
        Assert.True(UiScaleMath.ScaledFont(14, 1.50f) >= 21);

        // Readable primary body floor at 100% scale (>= 13px)
        Assert.True(UiScaleMath.ScaledFont(11, 1.00f) >= 13);
        Assert.True(UiScaleMath.ScaledFont(12, 1.00f) >= 13);
        // Subtle captions remain allowed down to 11px at 100%
        Assert.Equal(12, UiScaleMath.ScaledFont(12, 1.00f, allowSubtleSmall: true));
        Assert.Equal(16, UiScaleMath.ScaledFont(12, 1.30f, allowSubtleSmall: true));

        // User-facing override clamping into [0.85, 1.50] & promoted effective baseline (1.40x)
        Assert.Equal(0.85f, UiScaleMath.ComputeUserScale(1080f, 0.50f), precision: 4);
        Assert.Equal(1.50f, UiScaleMath.ComputeUserScale(1080f, 2.25f), precision: 4);
        Assert.Equal(1.30f, UiScaleMath.ComputeUserScale(1080f, 1.30f), precision: 4);
        Assert.Equal(1.00f, UiScaleMath.ComputeUserScale(1080f, 0.0f), precision: 4);

        Assert.Equal(0.85f * UiScaleMath.DefaultBaselineMultiplier, UiScaleMath.ComputeEffectiveScale(1080f, 0.50f), precision: 4);
        Assert.Equal(1.50f * UiScaleMath.DefaultBaselineMultiplier, UiScaleMath.ComputeEffectiveScale(1080f, 2.25f), precision: 4);
        Assert.Equal(1.30f * UiScaleMath.DefaultBaselineMultiplier, UiScaleMath.ComputeEffectiveScale(1080f, 1.30f), precision: 4);
        Assert.Equal(1.00f * UiScaleMath.DefaultBaselineMultiplier, UiScaleMath.ComputeEffectiveScale(1080f, 0.0f), precision: 4);

        // Effective scales across all presets strictly grow in both font and pixel size
        for (int i = 1; i < presets.Length; i++)
        {
            float effPrev = UiScaleMath.ComputeEffectiveScale(1080f, presets[i - 1]);
            float effCurr = UiScaleMath.ComputeEffectiveScale(1080f, presets[i]);
            Assert.True(UiScaleMath.ScaledFont(14, effCurr) > UiScaleMath.ScaledFont(14, effPrev),
                $"Effective ScaledFont(14) must strictly grow from {presets[i - 1]} ({effPrev}) to {presets[i]} ({effCurr})");
            Assert.True(UiScaleMath.ScaledPx(356f, effCurr) > UiScaleMath.ScaledPx(356f, effPrev),
                $"Effective ScaledPx(356) must strictly grow from {presets[i - 1]} ({effPrev}) to {presets[i]} ({effCurr})");
        }

        // Stacked coach note label (13px base) satisfies readable floor at 100% and strictly grows at 130%
        Assert.True(UiScaleMath.ScaledFont(13, 1.00f) >= 13);
        Assert.True(UiScaleMath.ScaledFont(13, 1.30f) > UiScaleMath.ScaledFont(13, 1.00f));
    }

    [Theory]
    [InlineData(
        "💬 Coach: Getting Vulnerable down on Turn 1 punishes Jaw Worm before it curls up with Block and Strength.",
        "💬 Coach: Getting Vulnerable down on Turn 1 punishes Jaw Worm before it curls up with Block and Strength.")]
    [InlineData(
        "Coach: getting Vulnerable down on Turn 1 punishes Jaw Worm before it curls up with Block and Strength.",
        "💬 Coach: Getting Vulnerable down on Turn 1 punishes Jaw Worm before it curls up with Block and Strength.")]
    [InlineData(
        "**Coach:** **Bash** on Turn 1 also accelerates lethal before Jaw Worm stacks Strength next cycle.",
        "💬 Coach: Bash on Turn 1 also accelerates lethal before Jaw Worm stacks Strength next cycle.")]
    [InlineData(
        "\"💬 **Grandmaster:** Tip: Lock in Vulnerable now so your next draw cycle clears Jaw Worm cleanly.\"",
        "💬 Coach: Lock in Vulnerable now so your next draw cycle clears Jaw Worm cleanly.")]
    [InlineData(
        "SpireGPT: — Playing Bash early keeps your HP healthy ahead of the Act 1 Elite path.",
        "💬 Coach: Playing Bash early keeps your HP healthy ahead of the Act 1 Elite path.")]
    public void FormatStackedCoachNote_StripsRedundantPrefixesAndFormatsCleanly(string rawCoach, string expected)
    {
        const string grounded = "Bash on Jaw Worm (42 HP) lands Vulnerable first, amplifying damage by +50% for follow-up attacks. Sequencing it before spending remaining energy (3E) maximizes total turn output.";

        string? formatted = LocalTacticalExplainer.FormatStackedCoachNote(grounded, rawCoach);

        Assert.Equal(expected, formatted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("💬 Coach:   ")]
    [InlineData("Great choice!")]
    [InlineData("GM doesn't like this")]
    [InlineData("Coach: GM prefers Bash over Strike.")]
    [InlineData("GM strongly prefers Runic Pyramid here.")]
    [InlineData("Tiny House is solid too (GM slightly prefers Runic Pyramid).")]
    [InlineData("As an AI model, I cannot read this combat screen right now.")]
    [InlineData("Nothing else to add beyond the main grounded read above right now.")]
    public void FormatStackedCoachNote_RejectsEmptyAndHollowBoilerplate(string? hollowRaw)
    {
        const string grounded = "Bash on Jaw Worm (42 HP) lands Vulnerable first, amplifying damage by +50% for follow-up attacks. Sequencing it before spending remaining energy (3E) maximizes total turn output.";

        Assert.Null(LocalTacticalExplainer.FormatStackedCoachNote(grounded, hollowRaw));
    }

    [Fact]
    public void FormatStackedCoachNote_RejectsExactAndNearDuplicatesOfGroundedBody()
    {
        const string grounded = "Bash on Jaw Worm (42 HP) lands Vulnerable first, amplifying damage by +50% for follow-up attacks. Sequencing it before spending remaining energy (3E) maximizes total turn output.";

        // Exact copy (with or without speaker prefix & casing changes)
        Assert.Null(LocalTacticalExplainer.FormatStackedCoachNote(grounded, grounded));
        Assert.Null(LocalTacticalExplainer.FormatStackedCoachNote(grounded, "Coach: " + grounded.ToUpperInvariant()));

        // Single-sentence echo of grounded body
        const string singleSentenceEcho = "Coach: Bash on Jaw Worm (42 HP) lands Vulnerable first, amplifying damage by +50% for follow-up attacks.";
        Assert.Null(LocalTacticalExplainer.FormatStackedCoachNote(grounded, singleSentenceEcho));

        // Near-duplicate paraphrase adding no new tactical insight
        const string paraphraseDup = "Play Bash on Jaw Worm first to land Vulnerable and amplify damage by 50% for follow-up attacks before spending remaining energy for max turn output.";
        Assert.Null(LocalTacticalExplainer.FormatStackedCoachNote(grounded, paraphraseDup));
    }

    [Fact]
    public void FormatStackedCoachNote_PreservesDistinctConversationalCoachingNotes()
    {
        const string combatGrounded = "Bash on Jaw Worm (42 HP) lands Vulnerable first, amplifying damage by +50% for follow-up attacks. Sequencing it before spending remaining energy (3E) maximizes total turn output.";
        const string combatCoach = "GM: Once Vulnerable sticks on Jaw Worm, your follow-up Strike jumps from 6 to 9 and races its Bellow buff cleanly.";

        string? combatStacked = LocalTacticalExplainer.FormatStackedCoachNote(combatGrounded, combatCoach);
        Assert.NotNull(combatStacked);
        Assert.StartsWith("💬 Coach: ", combatStacked, StringComparison.Ordinal);
        Assert.Contains("Bellow", combatStacked, StringComparison.Ordinal);

        const string mapGrounded = "At 34/80 HP, pushing straight into an Elite risks getting chipped out before the Act 1 boss. Routing to Campfire lets you heal or Smith first and still hit the Shop with 240g.";
        const string mapCoach = "Saving your potion slot by resting first also lets you greed the late-Act burning Elite safely.";

        string? mapStacked = LocalTacticalExplainer.FormatStackedCoachNote(mapGrounded, mapCoach);
        Assert.NotNull(mapStacked);
        Assert.StartsWith("💬 Coach: ", mapStacked, StringComparison.Ordinal);
        Assert.Contains("potion slot", mapStacked, StringComparison.Ordinal);
    }
}
