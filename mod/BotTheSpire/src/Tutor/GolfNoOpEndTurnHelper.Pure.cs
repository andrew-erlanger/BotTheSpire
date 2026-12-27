using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BotTheSpire.Tutor;

/// <summary>Coarse classification of one ranked combat move fed to <see cref="GolfNoOpEndTurnHelper"/>.</summary>
public enum NoOpEndTurnMoveKind
{
    Other = 0,     // potions, unknown verbs, anything that is not a card play / End Turn
    EndTurn = 1,
    PlayCard = 2,
}

/// <summary>
/// One ranked (grouped) combat move with the minimal, game-free facts needed to decide whether playing it is a
/// provable zero-effect pure-Block card. Built on the main thread from <c>CardModel</c> by the controller.
/// </summary>
public sealed class NoOpEndTurnMove
{
    public int Row { get; init; } = -1;
    public float Probability { get; init; }
    public string Label { get; init; } = "";
    public NoOpEndTurnMoveKind Kind { get; init; }

    // PlayCard facts (ignored for other kinds)
    public string CardId { get; init; } = "";
    public string CardType { get; init; } = "";
    public string TargetType { get; init; } = "";
    /// <summary>True when the action explicitly targets a creature other than the acting player (e.g. an ally).</summary>
    public bool TargetsOtherCreature { get; init; }
    public IReadOnlyCollection<string>? Keywords { get; init; }
    public IReadOnlyCollection<string>? DynamicVarKeys { get; init; }
    public bool HasEnchantment { get; init; }
    public bool HasAffliction { get; init; }
    public bool CostsX { get; init; }
    public bool RetainsThisTurn { get; init; }
    public bool HasTurnEndInHandEffect { get; init; }
    /// <summary>True if any live-model fact could not be read (fail closed: never a no-op).</summary>
    public bool FactsIncomplete { get; init; }
}

/// <summary>
/// Game-free snapshot of the local player's combat board used to decide whether extra Block this turn
/// literally does nothing.
/// </summary>
public sealed class NoOpEndTurnBoard
{
    /// <summary>Total attack-intent damage aimed at the local player this enemy turn (already includes Strength/Vulnerable/etc.).</summary>
    public int IncomingAttackDamage { get; init; }
    public int PlayerBlock { get; init; }
    /// <summary>True if any alive enemy intent is Hidden / Unknown / unreadable (damage cannot be bounded).</summary>
    public bool HasUnknownIntent { get; init; }
    public IReadOnlyCollection<string>? PlayerPowerIds { get; init; }
    public IReadOnlyCollection<string>? PlayerRelicIds { get; init; }
    public IReadOnlyCollection<string>? EnemyPowerIds { get; init; }
    /// <summary>Local hand card IDs (the candidate Defend itself may be included; it is never a payoff).</summary>
    public IReadOnlyCollection<string>? HandCardIds { get; init; }
    /// <summary>True if any card in the local hand has an end-of-turn-in-hand effect (Burn, Decay, Regret, ...).</summary>
    public bool HandHasTurnEndInHandEffect { get; init; }
    /// <summary>All local combat-pile card IDs (hand + draw + discard) for per-combat play counters (Gold Axe).</summary>
    public IReadOnlyCollection<string>? CombatPileCardIds { get; init; }
    /// <summary>Co-op allies' hand card IDs (empty in 1P solo).</summary>
    public IReadOnlyCollection<string>? AllyHandCardIds { get; init; }
    /// <summary>True if board facts could not be read (fail closed).</summary>
    public bool FactsIncomplete { get; init; }
}

public enum NoOpEndTurnOutcome
{
    /// <summary>Grade End Turn normally against GM's real top move.</summary>
    NotApplicable = 0,
    /// <summary>GM's only preferred moves were zero-effect pure-Block plays: End Turn is effectively optimal (★, 0.0pp).</summary>
    Forgive = 1,
    /// <summary>Zero-effect Block plays were skipped, but a real move still beats End Turn: grade against that move instead.</summary>
    RegradeAgainstMeaningfulMove = 2,
}

public sealed class NoOpEndTurnDecision
{
    public NoOpEndTurnOutcome Outcome { get; init; }
    public string Reason { get; init; } = "";
    public int EndTurnRow { get; init; } = -1;
    public float EndTurnProb { get; init; }
    public int EffectiveBestRow { get; init; } = -1;
    public float EffectiveBestProb { get; init; }
    public string EffectiveBestLabel { get; init; } = "";
    public IReadOnlyList<string> SkippedNoOpLabels { get; init; } = Array.Empty<string>();
    public float SkippedNoOpMass { get; init; }
    public int UnblockedIncomingDamage { get; init; }

    public bool IsForgiven => Outcome == NoOpEndTurnOutcome.Forgive;
    public bool IsRegrade => Outcome == NoOpEndTurnOutcome.RegradeAgainstMeaningfulMove;

    public static NoOpEndTurnDecision NotApplicable(string reason) =>
        new NoOpEndTurnDecision { Outcome = NoOpEndTurnOutcome.NotApplicable, Reason = reason ?? "" };

    public string FormatSkippedSummary()
    {
        if (SkippedNoOpLabels.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < SkippedNoOpLabels.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(SkippedNoOpLabels[i]);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Pure-C# (zero Godot / MegaCrit dependencies) detector for the "skipping a useless Defend" Golf/Live Tutor case.
///
/// Pressing <c>End Turn</c> instead of GM's top move is forgiven ONLY when every move GM ranks above End Turn is a
/// provably zero-effect pure-Block card play:
///   1. the card is on a conservative whitelist of "Gain X Block." Skills (basic Defends, Ultimate Defend, Deflect, Leap)
///      AND structurally checks out live (Skill, Self target, only a Block var, no Exhaust/Retain/Ethereal/Sly keywords,
///      no enchantment/affliction, not X-cost, not targeting another creature);
///   2. the extra Block does nothing this turn: incoming attack damage &lt;= current Block and no enemy intent is hidden;
///   3. no Block retention, block-gain / card-play / skill-play / discard triggers, hand-retention, energy carry-over,
///      end-of-turn blockable self-damage, block-payoff cards in hand, per-combat play counters, or ally block-copy cards.
/// If a real (non-no-op) move still outranks End Turn after skipping the no-op Block plays, End Turn is regraded against
/// that real move — so skipping a real Strike is never accidentally forgiven.
/// </summary>
public static class GolfNoOpEndTurnHelper
{
    /// <summary>Exact STS2 card IDs whose ONLY printed effect is "Gain {Block} Block." with no keyword side effects.</summary>
    public static readonly IReadOnlySet<string> PureBlockCardIds = NewSet(
        "DEFEND_IRONCLAD",
        "DEFEND_SILENT",
        "DEFEND_DEFECT",
        "DEFEND_NECROBINDER",
        "DEFEND_REGENT",
        "DEFEND_FOOL",
        "ULTIMATE_DEFEND",
        "DEFLECT",
        "LEAP");

    /// <summary>
    /// Player-side powers that make playing a Block Skill change real state: Block retention, block-gain triggers,
    /// card/skill-play triggers or consumable charges, hand retention, auto-play at end of turn, Ethereal/Tainted
    /// conversion, play counters, and blockable end-of-turn self-damage.
    /// </summary>
    public static readonly IReadOnlySet<string> PlayerPowerBlacklist = NewSet(
        // Block retention / block-as-value
        "BARRICADE_POWER", "BLUR_POWER", "REFLECT_POWER", "PROLONG_POWER",
        // Block-gain triggers & consumable block charges
        "JUGGERNAUT_POWER", "BEACON_OF_HOPE_POWER", "STRETCH_POWER",
        // Card-play / skill-play triggers & consumable "next card" charges
        "AFTERIMAGE_POWER", "GRAVITY_POWER", "MONOLOGUE_POWER", "MASTER_PLANNER_POWER", "NOSTALGIA_POWER",
        "REBOUND_POWER", "PALE_BLUE_DOT_POWER", "PANACHE_POWER", "SERPENT_FORM_POWER", "THE_SEALED_THRONE_POWER",
        "BURST_POWER", "DUPLICATION_POWER", "ECHO_FORM_POWER", "VOID_FORM_POWER", "FREE_SKILL_POWER",
        "DANSE_MACABRE_POWER", "CORRUPTION_POWER", "TENDER_POWER", "WITHERING_PRESENCE_POWER", "ORBIT_POWER",
        "SLOW_POWER",
        // Hand retention / end-of-turn auto-play / card conversion
        "RETAIN_HAND_POWER", "WELL_LAID_PLANS_POWER", "SIMPLETON_POWER", "HEX_POWER", "VITAL_SPARK_POWER",
        // Blockable end-of-turn self-damage (extra Block would absorb it)
        "INSATIABLE_DOMINION_POWER", "MAGIC_BOMB_POWER", "CONSTRICT_POWER", "DISINTEGRATION_POWER");

    /// <summary>Enemy-side powers that react to the player playing a card / Skill.</summary>
    public static readonly IReadOnlySet<string> EnemyPowerBlacklist = NewSet(
        "OBLIVION_POWER", "STRANGLE_POWER", "ENRAGE_POWER", "SLOW_POWER", "HEX_POWER", "VITAL_SPARK_POWER");

    /// <summary>
    /// Relics that make playing a Block Skill change real state: Block persistence, hand retention, energy carry-over,
    /// card/skill-play counters &amp; first-card charges, hand-size end-of-turn effects, and discard triggers.
    /// (Attack-only counters like Kunai / Shuriken / Nunchaku / Ornamental Fan / Pen Nib are unaffected by a Skill.)
    /// </summary>
    public static readonly IReadOnlySet<string> RelicBlacklist = NewSet(
        // Block persistence (Calipers analogues)
        "STURDY_CLAMP", "DIAMOND_DIADEM",
        // Hand retention
        "RUNIC_PYRAMID", "RINGING_TRIANGLE", "BOOKMARK",
        // Energy carry-over / "end turn without playing" payoffs
        "ICE_CREAM", "PAELS_TEARS", "PAELS_EYE", "POCKETWATCH",
        // Card / Skill play counters & triggers (Letter Opener, Ink Bottle analogues, ...)
        "LETTER_OPENER", "TUNING_FORK", "IRON_CLUB", "RAZOR_TOOTH", "RAINBOW_RING", "INTIMIDATING_HELMET",
        "IVORY_TILE", "VELVET_CHOKER", "THROWING_AXE",
        // Consumable "first Block from a card" doublers
        "VAMBRACE", "PAELS_LEGION",
        // Hand-size / end-of-turn block thresholds
        "OBSIDIAN_VICE", "SCREAMING_FLAGON", "UNCEASING_TOP", "PARRYING_SHIELD",
        // Discard triggers (end-of-turn discard of the unplayed Defend)
        "TINGSHA", "TOUGH_BANDAGES");

    /// <summary>Cards in hand that convert current Block / Skills played this turn into value (Body Slam & friends).</summary>
    public static readonly IReadOnlySet<string> HandPayoffCardIds = NewSet(
        "BODY_SLAM", "ENTRENCH", "PROLONG", "DEMONIC_SHIELD", "LUNAR_BLAST", "PINPOINT", "FLECHETTES", "GOLD_AXE");

    /// <summary>Curses / Statuses with an end-of-turn-in-hand effect (blockable damage, HP loss per card in hand, ...).</summary>
    public static readonly IReadOnlySet<string> TurnEndInHandCardIds = NewSet(
        "BURN", "DECAY", "DOUBT", "INFECTION", "BAD_LUCK", "BECKON", "REGRET", "SHAME", "TOXIC", "WITHER", "DEBT");

    /// <summary>Cards anywhere in the local combat piles that count cards played this combat.</summary>
    public static readonly IReadOnlySet<string> CombatPlayCounterCardIds = NewSet("GOLD_AXE");

    /// <summary>Co-op ally cards that copy the local player's Block.</summary>
    public static readonly IReadOnlySet<string> AllyBlockCopyCardIds = NewSet("MIMIC");

    private static readonly HashSet<string> AllowedKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "", "NONE", "INNATE",
    };

    /// <summary>Normalizes <c>"card.defend_ironclad+"</c> / <c>" Defend_Ironclad "</c> → <c>"DEFEND_IRONCLAD"</c>.</summary>
    public static string NormalizeId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        int dot = s.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < s.Length) s = s.Substring(dot + 1);
        s = s.TrimEnd('+').Trim();
        return s.ToUpperInvariant();
    }

    public static bool IsWhitelistedPureBlockCardId(string? cardId) =>
        PureBlockCardIds.Contains(NormalizeId(cardId));

    /// <summary>
    /// True only if <paramref name="move"/> is a card play whose ONLY effect is granting plain Block to the acting player.
    /// </summary>
    public static bool IsPureBlockOnlyCard(NoOpEndTurnMove? move, out string reason)
    {
        if (move == null) { reason = "null_move"; return false; }
        if (move.Kind != NoOpEndTurnMoveKind.PlayCard) { reason = "not_card_play"; return false; }
        if (move.FactsIncomplete) { reason = "card_facts_incomplete"; return false; }

        string id = NormalizeId(move.CardId);
        if (!PureBlockCardIds.Contains(id)) { reason = "not_whitelisted:" + id; return false; }
        if (!string.Equals(move.CardType?.Trim(), "Skill", StringComparison.OrdinalIgnoreCase))
        {
            reason = "not_skill:" + move.CardType;
            return false;
        }
        if (!string.Equals(move.TargetType?.Trim(), "Self", StringComparison.OrdinalIgnoreCase))
        {
            reason = "not_self_target:" + move.TargetType;
            return false;
        }
        if (move.TargetsOtherCreature) { reason = "targets_other_creature"; return false; }
        if (move.HasEnchantment) { reason = "enchanted"; return false; }
        if (move.HasAffliction) { reason = "afflicted"; return false; }
        if (move.CostsX) { reason = "costs_x"; return false; }
        if (move.RetainsThisTurn) { reason = "retains"; return false; }
        if (move.HasTurnEndInHandEffect) { reason = "turn_end_in_hand_effect"; return false; }

        if (move.Keywords != null)
        {
            foreach (string kw in move.Keywords)
            {
                string k = (kw ?? "").Trim();
                if (!AllowedKeywords.Contains(k)) { reason = "keyword:" + k; return false; }
            }
        }

        if (move.DynamicVarKeys == null) { reason = "vars_unknown"; return false; }
        bool sawBlock = false;
        foreach (string key in move.DynamicVarKeys)
        {
            if (string.Equals(key, "Block", StringComparison.OrdinalIgnoreCase)) { sawBlock = true; continue; }
            reason = "extra_var:" + key;
            return false;
        }
        if (!sawBlock) { reason = "no_block_var"; return false; }

        reason = "pure_block";
        return true;
    }

    /// <summary>
    /// Returns <c>null</c> when extra Block provably does nothing this turn, otherwise a short machine-readable reason.
    /// </summary>
    public static string? FindBoardBlocker(NoOpEndTurnBoard? board)
    {
        if (board == null) return "no_board";
        if (board.FactsIncomplete) return "board_facts_incomplete";
        if (board.HasUnknownIntent) return "unknown_intent";

        int unblocked = ComputeUnblocked(board);
        if (unblocked > 0) return "unblocked_incoming=" + unblocked.ToString(CultureInfo.InvariantCulture);

        string? hit = FirstHit(board.PlayerPowerIds, PlayerPowerBlacklist);
        if (hit != null) return "player_power:" + hit;
        hit = FirstHit(board.PlayerRelicIds, RelicBlacklist);
        if (hit != null) return "relic:" + hit;
        hit = FirstHit(board.EnemyPowerIds, EnemyPowerBlacklist);
        if (hit != null) return "enemy_power:" + hit;
        hit = FirstHit(board.HandCardIds, HandPayoffCardIds);
        if (hit != null) return "hand_payoff:" + hit;
        if (board.HandHasTurnEndInHandEffect) return "hand_turn_end_effect";
        hit = FirstHit(board.HandCardIds, TurnEndInHandCardIds);
        if (hit != null) return "hand_turn_end_card:" + hit;
        hit = FirstHit(board.CombatPileCardIds, CombatPlayCounterCardIds);
        if (hit != null) return "combat_play_counter:" + hit;
        hit = FirstHit(board.AllyHandCardIds, AllyBlockCopyCardIds);
        if (hit != null) return "ally_block_copy:" + hit;
        return null;
    }

    public static int ComputeUnblocked(NoOpEndTurnBoard board) =>
        Math.Max(0, Math.Max(0, board.IncomingAttackDamage) - Math.Max(0, board.PlayerBlock));

    /// <summary>
    /// Decides how a human <c>End Turn</c> should be graded given GM's ranked (grouped) move list.
    /// </summary>
    public static NoOpEndTurnDecision Evaluate(IReadOnlyList<NoOpEndTurnMove>? moves, NoOpEndTurnBoard? board)
    {
        if (moves == null || moves.Count == 0) return NoOpEndTurnDecision.NotApplicable("no_moves");

        var sorted = new List<NoOpEndTurnMove>(moves.Count);
        NoOpEndTurnMove? endTurn = null;
        for (int i = 0; i < moves.Count; i++)
        {
            NoOpEndTurnMove? m = moves[i];
            if (m == null) continue;
            sorted.Add(m);
            if (m.Kind == NoOpEndTurnMoveKind.EndTurn && (endTurn == null || SafeProb(m) > SafeProb(endTurn)))
            {
                endTurn = m;
            }
        }
        if (endTurn == null) return NoOpEndTurnDecision.NotApplicable("no_end_turn");

        // Highest probability first; on exact ties a real move outranks End Turn (fail closed), then lowest row.
        sorted.Sort((a, b) =>
        {
            int c = SafeProb(b).CompareTo(SafeProb(a));
            if (c != 0) return c;
            int ak = a.Kind == NoOpEndTurnMoveKind.EndTurn ? 1 : 0;
            int bk = b.Kind == NoOpEndTurnMoveKind.EndTurn ? 1 : 0;
            if (ak != bk) return ak.CompareTo(bk);
            return a.Row.CompareTo(b.Row);
        });

        NoOpEndTurnMove top = sorted[0];
        if (top.Kind == NoOpEndTurnMoveKind.EndTurn) return NoOpEndTurnDecision.NotApplicable("end_turn_is_gm_top");
        if (!IsPureBlockOnlyCard(top, out string topReason)) return NoOpEndTurnDecision.NotApplicable("gm_top_not_pure_block:" + topReason);

        string? blocker = FindBoardBlocker(board);
        if (blocker != null) return NoOpEndTurnDecision.NotApplicable("board:" + blocker);

        var skipped = new List<string>();
        float skippedMass = 0f;
        NoOpEndTurnMove? effective = null;
        for (int i = 0; i < sorted.Count; i++)
        {
            NoOpEndTurnMove m = sorted[i];
            if (m.Kind == NoOpEndTurnMoveKind.PlayCard && IsPureBlockOnlyCard(m, out _))
            {
                skipped.Add(string.IsNullOrWhiteSpace(m.Label) ? NormalizeId(m.CardId) : m.Label.Trim());
                skippedMass += SafeProb(m);
                continue;
            }
            effective = m;
            break;
        }
        // End Turn is always in the list and never a no-op card, so the walk always stops on it at the latest.
        effective ??= endTurn;

        bool forgive = effective.Kind == NoOpEndTurnMoveKind.EndTurn;
        return new NoOpEndTurnDecision
        {
            Outcome = forgive ? NoOpEndTurnOutcome.Forgive : NoOpEndTurnOutcome.RegradeAgainstMeaningfulMove,
            Reason = forgive ? "noop_block_only_above_end_turn" : "meaningful_move_beats_end_turn",
            EndTurnRow = endTurn.Row,
            EndTurnProb = SafeProb(endTurn),
            EffectiveBestRow = effective.Row,
            EffectiveBestProb = SafeProb(effective),
            EffectiveBestLabel = effective.Label ?? "",
            SkippedNoOpLabels = skipped,
            SkippedNoOpMass = skippedMass,
            UnblockedIncomingDamage = board != null ? ComputeUnblocked(board) : 0,
        };
    }

    /// <summary>
    /// Maps a forgiven End Turn onto the (unchanged, Lean-proven) <see cref="TutorGolfGrader"/> input: the move is treated
    /// as GM-equivalent at End Turn's own probability mass, so it grades <c>★ Best</c> with <c>0.0pp</c> regret and 100% move
    /// accuracy. Non-forgiven decisions return <paramref name="input"/> untouched.
    /// </summary>
    public static TutorGolfGradeInput ApplyForgiveness(TutorGolfGradeInput input, NoOpEndTurnDecision? decision)
    {
        if (decision == null || !decision.IsForgiven) return input;
        float p = float.IsFinite(decision.EndTurnProb) ? Math.Clamp(decision.EndTurnProb, 0f, 1f) : 0f;
        string chosen = string.IsNullOrWhiteSpace(input.ChosenLabel) ? "End Turn" : input.ChosenLabel;
        return input with
        {
            ChoseGmTop = true,
            ChosenProb = p,
            BestProb = p,
            DeltaPwinPp = 0f,
            ChosenLabel = chosen,
            GmLabel = chosen,
        };
    }

    /// <summary>Crisp <c>BotTheSpire.log</c> line for a forgiven End Turn.</summary>
    public static string FormatForgiveLogLine(NoOpEndTurnDecision d, NoOpEndTurnBoard? board, string mode)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "[Tutor/{0}] Forgave End Turn over no-op pure-Block move ({1}; {2:0}% skipped mass, End Turn {3:0}%, incoming={4} vs block={5}, unblocked=0)",
            string.IsNullOrWhiteSpace(mode) ? "Golf" : mode,
            d.FormatSkippedSummary(),
            d.SkippedNoOpMass * 100f,
            d.EndTurnProb * 100f,
            board?.IncomingAttackDamage ?? 0,
            board?.PlayerBlock ?? 0);
    }

    /// <summary>Grounded explanation shown for a forgiven End Turn verdict.</summary>
    public static string BuildForgiveExplanation(NoOpEndTurnDecision d, NoOpEndTurnBoard? board)
    {
        string skipped = d.FormatSkippedSummary();
        if (string.IsNullOrEmpty(skipped)) skipped = "the extra Block";
        int incoming = board?.IncomingAttackDamage ?? 0;
        string why = incoming <= 0
            ? "no attacks are coming this turn"
            : string.Format(CultureInfo.InvariantCulture, "your {0} Block already covers the {1} incoming damage", board?.PlayerBlock ?? 0, incoming);
        return $"Free skip — {skipped} would add Block that does nothing: {why}, and nothing retains or pays off Block. Ending the turn is just as good.";
    }

    private static float SafeProb(NoOpEndTurnMove m) =>
        float.IsFinite(m.Probability) ? Math.Clamp(m.Probability, 0f, 1f) : 0f;

    private static string? FirstHit(IReadOnlyCollection<string>? ids, IReadOnlySet<string> blacklist)
    {
        if (ids == null) return null;
        foreach (string raw in ids)
        {
            string id = NormalizeId(raw);
            if (id.Length > 0 && blacklist.Contains(id)) return id;
        }
        return null;
    }

    private static IReadOnlySet<string> NewSet(params string[] ids)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in ids) set.Add(id);
        return set;
    }
}
