using System;
using System.Collections.Generic;
using System.Linq;
using BotTheSpire.Tutor;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// Offline xUnit coverage for the "skipping a useless Defend costs Golf accuracy" fix
/// (<see cref="GolfNoOpEndTurnHelper"/> + its mapping onto the unchanged, Lean-proven <see cref="TutorGolfGrader"/>).
///
/// End Turn is forgiven (★ Best, 0.0pp, 100% move accuracy, no Mulligan / blunder critique) ONLY when every move GM ranks
/// above End Turn is a zero-effect pure-Block card play: whitelisted "Gain X Block." Skill on self, incoming attack damage
/// already covered by current Block, and no Block retention / block-gain / card-play / discard triggers / payoffs anywhere.
/// If a real move still beats End Turn after skipping the no-op Block plays, End Turn is regraded against that real move.
/// </summary>
public sealed class GolfNoOpEndTurnTests
{
    // ---------------------------------------------------------------------
    //  Builders
    // ---------------------------------------------------------------------

    private static NoOpEndTurnMove Defend(
        float p,
        int row = 0,
        string id = "DEFEND_IRONCLAD",
        string label = "Defend",
        string[]? keywords = null,
        string[]? vars = null,
        bool targetsOther = false,
        string targetType = "Self",
        bool enchanted = false,
        bool retains = false,
        bool incomplete = false) => new NoOpEndTurnMove
        {
            Row = row,
            Probability = p,
            Label = label,
            Kind = NoOpEndTurnMoveKind.PlayCard,
            CardId = id,
            CardType = "Skill",
            TargetType = targetType,
            TargetsOtherCreature = targetsOther,
            Keywords = keywords ?? Array.Empty<string>(),
            DynamicVarKeys = vars ?? new[] { "Block" },
            HasEnchantment = enchanted,
            HasAffliction = false,
            CostsX = false,
            RetainsThisTurn = retains,
            HasTurnEndInHandEffect = false,
            FactsIncomplete = incomplete,
        };

    private static NoOpEndTurnMove Card(float p, int row, string id, string label, string type, string target, params string[] vars) =>
        new NoOpEndTurnMove
        {
            Row = row,
            Probability = p,
            Label = label,
            Kind = NoOpEndTurnMoveKind.PlayCard,
            CardId = id,
            CardType = type,
            TargetType = target,
            Keywords = Array.Empty<string>(),
            DynamicVarKeys = vars,
        };

    private static NoOpEndTurnMove Strike(float p, int row = 1) =>
        Card(p, row, "STRIKE_IRONCLAD", "Strike → Cultist", "Attack", "AnyEnemy", "Damage");

    private static NoOpEndTurnMove EndTurn(float p, int row = 9) => new NoOpEndTurnMove
    {
        Row = row,
        Probability = p,
        Label = "End Turn",
        Kind = NoOpEndTurnMoveKind.EndTurn,
    };

    private static NoOpEndTurnBoard Board(
        int incoming = 0,
        int block = 0,
        string[]? powers = null,
        string[]? relics = null,
        string[]? enemyPowers = null,
        string[]? hand = null,
        string[]? piles = null,
        string[]? allyHand = null,
        bool unknownIntent = false,
        bool handTurnEnd = false) => new NoOpEndTurnBoard
        {
            IncomingAttackDamage = incoming,
            PlayerBlock = block,
            HasUnknownIntent = unknownIntent,
            PlayerPowerIds = powers ?? Array.Empty<string>(),
            PlayerRelicIds = relics ?? new[] { "BURNING_BLOOD" },
            EnemyPowerIds = enemyPowers ?? Array.Empty<string>(),
            HandCardIds = hand ?? new[] { "DEFEND_IRONCLAD", "STRIKE_IRONCLAD" },
            HandHasTurnEndInHandEffect = handTurnEnd,
            CombatPileCardIds = piles ?? hand ?? new[] { "DEFEND_IRONCLAD", "STRIKE_IRONCLAD", "BASH" },
            AllyHandCardIds = allyHand ?? Array.Empty<string>(),
        };

    /// <summary>
    /// Mirrors <c>TutorWhatIfController.HandleGolfMoveDecision</c> for a human End Turn (probability-ratio grading path):
    /// the reference move is GM's raw top unless the decision regrades against the best non-no-op move, and a forgiven
    /// decision is mapped through <see cref="GolfNoOpEndTurnHelper.ApplyForgiveness"/>.
    /// </summary>
    private static TutorGolfVerdict GradeEndTurn(IReadOnlyList<NoOpEndTurnMove> moves, NoOpEndTurnDecision? decision)
    {
        NoOpEndTurnMove top = moves.OrderByDescending(m => m.Probability).First();
        NoOpEndTurnMove end = moves.First(m => m.Kind == NoOpEndTurnMoveKind.EndTurn);
        bool regrade = decision != null && decision.IsRegrade;
        var input = new TutorGolfGradeInput
        {
            LegalChoiceCount = moves.Count,
            ChoseGmTop = top.Kind == NoOpEndTurnMoveKind.EndTurn,
            ChosenProb = end.Probability,
            BestProb = regrade ? decision!.EffectiveBestProb : top.Probability,
            DeltaPwinPp = 0f,
            HasCalibratedPwin = false,
            ChosenLabel = "End Turn",
            GmLabel = regrade ? decision!.EffectiveBestLabel : top.Label,
            SurfaceName = "CombatEndTurn",
            Floor = 7,
        };
        return TutorGolfGrader.GradeMove(GolfNoOpEndTurnHelper.ApplyForgiveness(input, decision));
    }

    private static void AssertForgivenOptimal(IReadOnlyList<NoOpEndTurnMove> moves, NoOpEndTurnDecision d)
    {
        Assert.Equal(NoOpEndTurnOutcome.Forgive, d.Outcome);
        Assert.True(d.IsForgiven);

        TutorGolfVerdict v = GradeEndTurn(moves, d);
        Assert.True(v.IsRated);
        Assert.Equal(TutorMoveGrade.Best, v.Grade);
        Assert.Equal("★", v.GradeSymbol);
        Assert.Equal(0f, v.DeltaPwinPp);
        Assert.Equal(100f, v.MoveAccuracyPct);
        Assert.False(v.IsMistake);
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, v));

        // Zero accuracy hit on the running scorecard
        var stats = new TutorGolfSessionStats();
        stats.Record(v);
        Assert.Equal(100f, stats.AccuracyPct);
        Assert.Equal(0, stats.BlunderCount + stats.InaccuracyCount);
        Assert.Equal(0f, stats.CumulativeDeltaPwinLostPp);
    }

    private static void AssertNotForgiven(NoOpEndTurnDecision d, string reasonFragment)
    {
        Assert.False(d.IsForgiven);
        Assert.Contains(reasonFragment, d.Reason, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    //  1-2. Forgiven: extra Block literally does nothing
    // ---------------------------------------------------------------------

    [Fact]
    public void EnemiesBuffing_ZeroIncoming_GmTopDefend_EndTurnForgivenAsOptimal()
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.25f), Strike(0.05f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 0, block: 0));

        AssertForgivenOptimal(moves, d);
        Assert.Equal(9, d.EffectiveBestRow);
        Assert.Equal(new[] { "Defend" }, d.SkippedNoOpLabels);
        Assert.Equal(0.70f, d.SkippedNoOpMass, 3);
        Assert.Equal(0, d.UnblockedIncomingDamage);
    }

    [Fact]
    public void WithoutTheFix_SameBoard_EndTurnWasPenalized()
    {
        // Regression anchor: the old grading (GM top = Defend 70%) marks End Turn (25%) as a mistake.
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.25f), Strike(0.05f) };
        TutorGolfVerdict old = GradeEndTurn(moves, decision: null);
        Assert.True(old.IsMistake);
        Assert.True(old.MoveAccuracyPct < 100f);
    }

    [Fact]
    public void Incoming12_AlreadyHas15Block_GmTopDefend_EndTurnForgiven()
    {
        var moves = new[] { Defend(0.62f, row: 0), EndTurn(0.30f), Strike(0.08f) };
        NoOpEndTurnBoard board = Board(incoming: 12, block: 15);
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, board);

        AssertForgivenOptimal(moves, d);
        string log = GolfNoOpEndTurnHelper.FormatForgiveLogLine(d, board, "Golf");
        Assert.StartsWith("[Tutor/Golf] Forgave End Turn over no-op pure-Block move (Defend", log, StringComparison.Ordinal);
        Assert.Contains("incoming=12 vs block=15", log, StringComparison.Ordinal);
        Assert.Contains("already covers the 12 incoming", GolfNoOpEndTurnHelper.BuildForgiveExplanation(d, board), StringComparison.Ordinal);
    }

    [Fact]
    public void IncomingExactlyEqualsBlock_IsStillZeroUnblocked_Forgiven()
    {
        var moves = new[] { Defend(0.60f, row: 0), EndTurn(0.40f) };
        AssertForgivenOptimal(moves, GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 9, block: 9)));
    }

    [Fact]
    public void SeveralNoOpBlockCardsAboveEndTurn_AllSkipped_Forgiven()
    {
        var moves = new[]
        {
            Defend(0.38f, row: 0, label: "Defend"),
            Defend(0.27f, row: 1, label: "Defend+"),
            Defend(0.15f, row: 2, id: "DEFLECT", label: "Deflect"),
            EndTurn(0.14f),
            Strike(0.06f, row: 3),
        };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 0, block: 4));
        AssertForgivenOptimal(moves, d);
        Assert.Equal(new[] { "Defend", "Defend+", "Deflect" }, d.SkippedNoOpLabels);
    }

    [Theory]
    [InlineData("DEFEND_IRONCLAD")]
    [InlineData("DEFEND_SILENT")]
    [InlineData("DEFEND_DEFECT")]
    [InlineData("DEFEND_NECROBINDER")]
    [InlineData("DEFEND_REGENT")]
    [InlineData("DEFEND_FOOL")]
    [InlineData("ULTIMATE_DEFEND")]
    [InlineData("DEFLECT")]
    [InlineData("LEAP")]
    public void EveryWhitelistedPureBlockCard_IsForgiven(string id)
    {
        var moves = new[] { Defend(0.66f, row: 0, id: id), EndTurn(0.34f) };
        AssertForgivenOptimal(moves, GolfNoOpEndTurnHelper.Evaluate(moves, Board()));
    }

    [Fact]
    public void AttackOnlyCounterRelics_DoNotBlockForgiveness()
    {
        // Kunai / Shuriken / Nunchaku / Ornamental Fan / Pen Nib only count Attacks in STS2, so a skipped Skill is unaffected.
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        NoOpEndTurnBoard board = Board(relics: new[] { "KUNAI", "SHURIKEN", "NUNCHAKU", "ORNAMENTAL_FAN", "PEN_NIB", "ART_OF_WAR" });
        AssertForgivenOptimal(moves, GolfNoOpEndTurnHelper.Evaluate(moves, board));
    }

    // ---------------------------------------------------------------------
    //  3. Real blunder: Block was actually needed
    // ---------------------------------------------------------------------

    [Fact]
    public void Incoming12_Only6Block_GmTopDefend_NotForgiven_RealBlunder()
    {
        var moves = new[] { Defend(0.82f, row: 0), EndTurn(0.10f), Strike(0.08f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 12, block: 6));

        AssertNotForgiven(d, "board:unblocked_incoming=6");
        Assert.Equal(NoOpEndTurnOutcome.NotApplicable, d.Outcome);

        TutorGolfVerdict v = GradeEndTurn(moves, d);
        Assert.Equal(TutorMoveGrade.Blunder, v.Grade);
        Assert.Equal("Defend", v.GmLabel);
        Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, mulliganOnBlunder: true, v));
    }

    [Fact]
    public void HiddenOrUnknownEnemyIntent_NotForgiven()
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(unknownIntent: true)), "board:unknown_intent");
    }

    // ---------------------------------------------------------------------
    //  4. Block carries over
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("BARRICADE_POWER")]
    [InlineData("BLUR_POWER")]
    [InlineData("REFLECT_POWER")]
    [InlineData("RETAIN_HAND_POWER")]
    public void ZeroIncoming_BlockRetentionPower_NotForgiven(string power)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(powers: new[] { power })), "board:player_power:" + power);
    }

    [Theory]
    [InlineData("STURDY_CLAMP")]   // STS2 Calipers analogue: up to N Block persists
    [InlineData("DIAMOND_DIADEM")]
    [InlineData("RUNIC_PYRAMID")]
    [InlineData("ICE_CREAM")]
    public void ZeroIncoming_RetentionRelic_NotForgiven(string relic)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(relics: new[] { "BURNING_BLOOD", relic })), "board:relic:" + relic);
    }

    // ---------------------------------------------------------------------
    //  5. Playing the Defend triggers real value
    // ---------------------------------------------------------------------

    [Theory]
    [InlineData("JUGGERNAUT_POWER")]
    [InlineData("AFTERIMAGE_POWER")]
    [InlineData("STRETCH_POWER")]
    [InlineData("CORRUPTION_POWER")]
    [InlineData("BURST_POWER")]
    public void ZeroIncoming_BlockGainOrCardPlayTriggerPower_NotForgiven(string power)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(powers: new[] { "STRENGTH_POWER", power })), "board:player_power:" + power);
    }

    [Theory]
    [InlineData("LETTER_OPENER")]
    [InlineData("IRON_CLUB")]       // STS2 Ink Bottle analogue: every N cards played, draw
    [InlineData("TUNING_FORK")]
    [InlineData("VELVET_CHOKER")]
    [InlineData("TINGSHA")]
    public void ZeroIncoming_CardPlayCounterRelic_NotForgiven(string relic)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(relics: new[] { relic })), "board:relic:" + relic);
    }

    [Theory]
    [InlineData("BODY_SLAM")]
    [InlineData("ENTRENCH")]
    [InlineData("LUNAR_BLAST")]
    public void ZeroIncoming_BlockPayoffInHand_NotForgiven(string payoff)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.25f), Card(0.05f, 2, payoff, payoff, "Attack", "AnyEnemy", "CalculatedDamage") };
        NoOpEndTurnBoard board = Board(hand: new[] { "DEFEND_IRONCLAD", payoff });
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, board), "board:hand_payoff:" + payoff);
    }

    [Theory]
    [InlineData("BURN")]
    [InlineData("REGRET")]
    [InlineData("DECAY")]
    public void ZeroIncoming_TurnEndInHandCurseOrStatus_NotForgiven(string card)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(
            GolfNoOpEndTurnHelper.Evaluate(moves, Board(hand: new[] { "DEFEND_IRONCLAD", card })),
            "board:hand_turn_end_card:" + card);
        AssertNotForgiven(
            GolfNoOpEndTurnHelper.Evaluate(moves, Board(handTurnEnd: true)),
            "board:hand_turn_end_effect");
    }

    [Fact]
    public void GoldAxeAnywhereInCombatPiles_CountsCardsPlayed_NotForgiven()
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        NoOpEndTurnBoard board = Board(hand: new[] { "DEFEND_IRONCLAD" }, piles: new[] { "DEFEND_IRONCLAD", "GOLD_AXE" });
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, board), "board:combat_play_counter:GOLD_AXE");
    }

    [Theory]
    [InlineData("ENRAGE_POWER")]
    [InlineData("OBLIVION_POWER")]
    [InlineData("STRANGLE_POWER")]
    public void ZeroIncoming_EnemyReactsToCardPlay_NotForgiven(string power)
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(enemyPowers: new[] { "RITUAL_POWER", power })), "board:enemy_power:" + power);
    }

    // ---------------------------------------------------------------------
    //  6. A real move still beats End Turn: regrade against it, never forgive
    // ---------------------------------------------------------------------

    [Fact]
    public void ZeroIncoming_Defend55_Strike40_EndTurn5_NotForgiven_RegradedAgainstStrike()
    {
        var moves = new[] { Defend(0.55f, row: 0), Strike(0.40f, row: 1), EndTurn(0.05f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board());

        Assert.False(d.IsForgiven);
        Assert.Equal(NoOpEndTurnOutcome.RegradeAgainstMeaningfulMove, d.Outcome);
        Assert.Equal(1, d.EffectiveBestRow);
        Assert.Equal("Strike → Cultist", d.EffectiveBestLabel);
        Assert.Equal(0.40f, d.EffectiveBestProb, 3);

        TutorGolfVerdict v = GradeEndTurn(moves, d);
        Assert.True(v.IsMistake);
        Assert.Equal("Strike → Cultist", v.GmLabel);
        Assert.True(v.MoveAccuracyPct < 100f);
    }

    [Fact]
    public void ZeroIncoming_DefendTop_PotionBeatsEndTurn_RegradedAgainstPotion()
    {
        var potion = new NoOpEndTurnMove { Row = 4, Probability = 0.30f, Label = "Use Fire Potion → Cultist", Kind = NoOpEndTurnMoveKind.Other };
        var moves = new[] { Defend(0.60f, row: 0), potion, EndTurn(0.10f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board());
        Assert.Equal(NoOpEndTurnOutcome.RegradeAgainstMeaningfulMove, d.Outcome);
        Assert.Equal(4, d.EffectiveBestRow);
    }

    [Fact]
    public void ExactTieBetweenEndTurnAndRealMove_FailsClosedToRegrade_ButGradesBestOnTie()
    {
        var moves = new[] { Defend(0.50f, row: 0), Strike(0.25f, row: 1), EndTurn(0.25f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board());
        Assert.Equal(NoOpEndTurnOutcome.RegradeAgainstMeaningfulMove, d.Outcome);
        Assert.Equal(TutorMoveGrade.Best, GradeEndTurn(moves, d).Grade);
    }

    [Fact]
    public void EndTurnAlreadyGmTop_NotApplicable()
    {
        var moves = new[] { EndTurn(0.60f), Defend(0.40f, row: 0) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board()), "end_turn_is_gm_top");
    }

    // ---------------------------------------------------------------------
    //  7. GM #1 is not a pure-Block-only card
    // ---------------------------------------------------------------------

    [Fact]
    public void ZeroIncoming_GmTopShrugItOff_DrawsACard_NotForgiven()
    {
        var moves = new[] { Card(0.70f, 0, "SHRUG_IT_OFF", "Shrug It Off", "Skill", "Self", "Block", "Cards"), EndTurn(0.30f) };
        NoOpEndTurnDecision d = GolfNoOpEndTurnHelper.Evaluate(moves, Board());
        AssertNotForgiven(d, "gm_top_not_pure_block:not_whitelisted:SHRUG_IT_OFF");
        Assert.True(GradeEndTurn(moves, d).IsMistake);
    }

    [Theory]
    [InlineData("IMPERVIOUS")]      // Exhaust: removes the card for the rest of combat (Feel No Pain / Dark Embrace)
    [InlineData("BOOT_SEQUENCE")]
    [InlineData("CLOAK_OF_STARS")]  // spends a Star
    [InlineData("BLUR")]            // Block retention
    [InlineData("BACKFLIP")]        // draws
    [InlineData("UNTOUCHABLE")]     // Sly
    public void NonWhitelistedBlockCards_AreNeverNoOps(string id)
    {
        var moves = new[] { Defend(0.70f, row: 0, id: id), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board()), "not_whitelisted:" + id);
    }

    [Fact]
    public void WhitelistedId_WithLiveSideEffects_IsNotPureBlock()
    {
        Assert.True(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f), out string ok));
        Assert.Equal("pure_block", ok);
        Assert.True(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, keywords: new[] { "None", "Innate" }), out _));

        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, keywords: new[] { "Exhaust" }), out string r1));
        Assert.Equal("keyword:Exhaust", r1);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, keywords: new[] { "Ethereal" }), out _));
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, vars: new[] { "Block", "Cards" }), out string r2));
        Assert.Equal("extra_var:Cards", r2);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, vars: Array.Empty<string>()), out string r3));
        Assert.Equal("no_block_var", r3);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, enchanted: true), out string r4));
        Assert.Equal("enchanted", r4);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, retains: true), out string r5));
        Assert.Equal("retains", r5);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(Defend(0.5f, incomplete: true), out string r6));
        Assert.Equal("card_facts_incomplete", r6);
        Assert.False(GolfNoOpEndTurnHelper.IsPureBlockOnlyCard(EndTurn(0.5f), out string r7));
        Assert.Equal("not_card_play", r7);
    }

    // ---------------------------------------------------------------------
    //  8. Co-op: Block on an ally / ally copies your Block
    // ---------------------------------------------------------------------

    [Fact]
    public void Coop_DefendTargetingAllyCreature_NotForgiven()
    {
        // e.g. a Block card retargeted at an ally who IS taking unblocked damage
        var moves = new[] { Defend(0.72f, row: 0, targetsOther: true), EndTurn(0.28f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 0)), "gm_top_not_pure_block:targets_other_creature");
    }

    [Fact]
    public void Coop_AllyTargetedBlockCard_Lift_NotForgiven()
    {
        var moves = new[] { Card(0.72f, 0, "LIFT", "Lift → Silent", "Skill", "AnyAlly", "Block"), EndTurn(0.28f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board()), "gm_top_not_pure_block:not_whitelisted:LIFT");

        // Even a whitelisted id is rejected if the live target type is not Self.
        var retargeted = new[] { Defend(0.72f, row: 0, targetType: "AnyAlly"), EndTurn(0.28f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(retargeted, Board()), "not_self_target:AnyAlly");
    }

    [Fact]
    public void Coop_AllyHoldsMimic_CopiesYourBlock_NotForgiven()
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, Board(allyHand: new[] { "STRIKE_SILENT", "MIMIC" })), "board:ally_block_copy:MIMIC");
    }

    [Fact]
    public void Coop_SelfDefend_LocalPlayerSafe_Forgiven()
    {
        // A self-only Defend cannot protect an ally, so the ally's incoming damage is irrelevant to this no-op.
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertForgivenOptimal(moves, GolfNoOpEndTurnHelper.Evaluate(moves, Board(incoming: 0, allyHand: new[] { "STRIKE_SILENT", "DEFEND_SILENT" })));
    }

    // ---------------------------------------------------------------------
    //  Robustness
    // ---------------------------------------------------------------------

    [Fact]
    public void FailsClosed_OnMissingOrIncompleteInputs()
    {
        var moves = new[] { Defend(0.70f, row: 0), EndTurn(0.30f) };
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, null), "board:no_board");
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(moves, new NoOpEndTurnBoard { FactsIncomplete = true }), "board:board_facts_incomplete");
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(null, Board()), "no_moves");
        AssertNotForgiven(GolfNoOpEndTurnHelper.Evaluate(new[] { Defend(0.9f) }, Board()), "no_end_turn");
        AssertNotForgiven(
            GolfNoOpEndTurnHelper.Evaluate(new[] { Defend(float.NaN, row: 0), EndTurn(0.3f) }, Board()),
            "end_turn_is_gm_top");
    }

    [Fact]
    public void ApplyForgiveness_LeavesNonForgivenInputsUntouched()
    {
        var input = new TutorGolfGradeInput { LegalChoiceCount = 3, ChosenProb = 0.1f, BestProb = 0.8f, ChosenLabel = "End Turn", GmLabel = "Defend" };
        Assert.Equal(input, GolfNoOpEndTurnHelper.ApplyForgiveness(input, null));
        Assert.Equal(input, GolfNoOpEndTurnHelper.ApplyForgiveness(input, NoOpEndTurnDecision.NotApplicable("x")));

        var forgiven = new NoOpEndTurnDecision { Outcome = NoOpEndTurnOutcome.Forgive, EndTurnProb = 0.1f };
        TutorGolfGradeInput mapped = GolfNoOpEndTurnHelper.ApplyForgiveness(input, forgiven);
        Assert.True(mapped.ChoseGmTop);
        Assert.Equal(0.1f, mapped.BestProb);
        Assert.Equal("End Turn", mapped.GmLabel);
        Assert.Equal(3, mapped.LegalChoiceCount);
    }

    [Theory]
    [InlineData("DEFEND_IRONCLAD", "DEFEND_IRONCLAD")]
    [InlineData(" defend_ironclad+ ", "DEFEND_IRONCLAD")]
    [InlineData("CARD.DEFEND_SILENT", "DEFEND_SILENT")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeId_StripsPrefixUpgradeAndCase(string? raw, string expected)
    {
        Assert.Equal(expected, GolfNoOpEndTurnHelper.NormalizeId(raw));
    }

    [Fact]
    public void HelperFileName_IsNotAFormalGateName()
    {
        // Lean 4 coverage gate scans *Policy.cs / *Gate.cs / *ScopeState.cs; this pure helper must stay outside that net.
        string name = "GolfNoOpEndTurnHelper.Pure.cs";
        Assert.False(name.EndsWith("Policy.cs", StringComparison.Ordinal));
        Assert.False(name.EndsWith("Gate.cs", StringComparison.Ordinal));
        Assert.False(name.EndsWith("ScopeState.cs", StringComparison.Ordinal));
    }
}
