using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Tutor;

namespace BotTheSpire.Brain;

/// <summary>
/// Fast, zero-dependency co-op heuristic brain. Proves the entire 3D virtual-peer multiplayer loop works
/// completely offline (and serves as a graceful fallback whenever a neural server is offline).
/// </summary>
public sealed class HeuristicBrain : IBotBrain
{
    public string Name => "Co-op Heuristic (Offline)";
    public bool IsReady => true;

    public JointCombatChoice? ChooseJointCombatMove(RunState run, CombatState combat, bool allowYieldToHuman)
    {
        // Cooperative check: if Seat 0 (human) is still acting and holds a playable TRUE damage-amplifying setup card
        // (e.g. Bash/Terror/Vulnerable or ally-targeted support — never Weak-only Neutralize!), yield first!
        if (allowYieldToHuman && run.Players.Count > 0)
        {
            Player human = run.Players[0];
            if (human.Creature.IsAlive && !CombatManager.Instance.IsPlayerReadyToEndTurn(human) && human.PlayerCombatState != null)
            {
                bool anyEnemyHasArtifact = false;
                foreach (Creature e in combat.Enemies)
                {
                    if (e == null || !e.IsAlive || e.Powers == null) continue;
                    foreach (PowerModel pw in e.Powers)
                    {
                        if (pw != null && pw.Amount > 0 && string.Equals(pw.Id?.Entry, "ARTIFACT_POWER", StringComparison.OrdinalIgnoreCase))
                        {
                            anyEnemyHasArtifact = true;
                            break;
                        }
                    }
                    if (anyEnemyHasArtifact) break;
                }

                foreach (CardModel c in human.PlayerCombatState.Hand.Cards)
                {
                    if (!c.CanPlay()) continue;
                    IEnumerable<string>? varKeys = null;
                    try { if (c.DynamicVars != null && c.DynamicVars.Count > 0) varKeys = c.DynamicVars.Keys; } catch { }
                    bool isSetup = TacticalSanityOverrides.IsTrueAttackSetupCard(
                        new AttackSetupCardFacts
                        {
                            CardId = c.Id.Entry ?? "",
                            TargetType = c.TargetType.ToString(),
                            DynamicVarKeys = varKeys,
                            DescriptionLower = "",
                            EnemyHasArtifact = anyEnemyHasArtifact,
                            TargetsAllyOrTeam = c.TargetType == TargetType.AnyAlly || c.TargetType == TargetType.AllAllies,
                        },
                        out _);
                    if (isSetup)
                    {
                        int speakerSeat = 1;
                        for (int s = 1; s < run.Players.Count; s++)
                        {
                            if (run.Players[s].Creature.IsAlive && !CombatManager.Instance.IsPlayerReadyToEndTurn(run.Players[s]))
                            {
                                speakerSeat = s;
                                break;
                            }
                        }
                        string speech = c.TargetType == TargetType.AnyAlly
                            ? $"Hey! Can you play {c.Title} on me?"
                            : $"Hold on — hit them with {c.Title} first so I can follow up!";
                        return new JointCombatChoice
                        {
                            YieldToHuman = true,
                            YieldHint = c.Title,
                            RequestSpeakerSeat = speakerSeat,
                            RequestSpeech = speech,
                            ActingSeat = 0,
                        };
                    }
                }
            }
        }
        return null; // fall back to round-robin per-seat ChooseCombatMove
    }

    public CombatMove ChooseCombatMove(RunState run, CombatState combat, Player player, int seat)
    {
        PlayerCombatState? pcs = player.PlayerCombatState;
        if (pcs == null) return CombatMove.EndTurn();

        List<Creature> enemies = combat.Enemies.Where(e => e.IsAlive).ToList();
        if (enemies.Count == 0) return CombatMove.EndTurn();

        // Pick focus enemy (lowest HP alive enemy to finish threats fast)
        Creature focusEnemy = enemies.OrderBy(e => e.CurrentHp + e.Block).First();

        // Find lowest-HP alive ally (including Seat 0 human!) for support cards/potions
        Player? needyAlly = run.Players
            .Where(p => p.Creature.IsAlive)
            .OrderBy(p => (float)p.Creature.CurrentHp / Math.Max(1, p.Creature.MaxHp))
            .FirstOrDefault();

        bool lowHp = player.Creature.CurrentHp < player.Creature.MaxHp * 0.55f;
        bool needBlock = player.Creature.Block < 12;

        // Gather playable cards in hand
        IReadOnlyList<CardModel> hand = pcs.Hand.Cards;
        CardModel? bestCard = null;
        Creature? bestTarget = null;
        double bestScore = double.NegativeInfinity;

        for (int i = 0; i < hand.Count; i++)
        {
            CardModel c = hand[i];
            if (!c.CanPlay()) continue;

            Creature? tgt = ResolveTarget(c, focusEnemy, player, needyAlly, enemies, run);
            if (RequiresTarget(c.TargetType) && tgt == null) continue;

            double score = ScoreCard(c, lowHp, needBlock, pcs.Energy);
            if (score > bestScore)
            {
                bestScore = score;
                bestCard = c;
                bestTarget = tgt;
            }
        }

        if (bestCard != null)
        {
            string tgtTxt = bestTarget != null ? $" -> {bestTarget.Name}" : "";
            return new CombatMove
            {
                Kind = CombatMoveKind.PlayCard,
                Card = bestCard,
                Target = bestTarget,
                Description = $"Play {bestCard.Title}{tgtTxt}",
            };
        }

        return CombatMove.EndTurn();
    }

    private static bool RequiresTarget(TargetType tt) =>
        tt == TargetType.AnyEnemy || tt == TargetType.AnyAlly || tt == TargetType.AnyPlayer;

    private static Creature? ResolveTarget(
        CardModel card,
        Creature focusEnemy,
        Player self,
        Player? needyAlly,
        List<Creature> enemies,
        RunState run)
    {
        return card.TargetType switch
        {
            TargetType.AnyEnemy => focusEnemy,
            TargetType.AnyAlly => run.Players.Where(p => p.Creature.IsAlive && !ReferenceEquals(p, self))
                                      .OrderBy(p => (float)p.Creature.CurrentHp / Math.Max(1, p.Creature.MaxHp))
                                      .FirstOrDefault()?.Creature,
            TargetType.AnyPlayer => (needyAlly ?? self).Creature,
            _ => null,
        };
    }

    private static double ScoreCard(CardModel c, bool lowHp, bool needBlock, int energy)
    {
        double s = 0.0;
        int cost = c.EnergyCost.GetResolved();
        if (cost == 0) s += 4.5; // Always play free value cards first

        if (c.Type == CardType.Power) s += 6.0;
        else if (c.Type == CardType.Skill)
        {
            string id = c.Id.Entry;
            bool isDefend = id.Contains("DEFEND") || id.Contains("BLOCK") || id.Contains("SHRUG") || id.Contains("BACKFLIP") || id.Contains("SURVIVOR");
            s += isDefend ? (lowHp ? 5.5 : (needBlock ? 4.2 : 1.5)) : 3.6;
        }
        else if (c.Type == CardType.Attack)
        {
            s += (lowHp && needBlock) ? 2.5 : 4.8;
            if (!c.Id.Entry.Contains("STRIKE")) s += 1.4; // Prefer non-starter attacks
        }
        else
        {
            s -= 1.0; // Status / Curse
        }

        if (c.IsUpgraded) s += 0.6;
        if (cost > 0 && cost <= energy) s += 0.2 * cost;
        return s;
    }

    public RestMove ChooseRestMove(RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options)
    {
        float myHpFrac = (float)player.Creature.CurrentHp / Math.Max(1, player.Creature.MaxHp);

        // 1. If we're hurt (< 55% HP), Heal first
        if (myHpFrac < 0.55f)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i].IsEnabled && options[i].OptionId.Contains("HEAL", StringComparison.OrdinalIgnoreCase))
                {
                    return new RestMove { OptionIndex = i, Description = "Rest (Heal)" };
                }
            }
        }

        // 2. Co-op altruism! If an ally (especially Seat 0 human!) is hurt (< 65% HP), Mend them!
        Player? hurtAlly = run.Players
            .Where(p => p.Creature.IsAlive && !ReferenceEquals(p, player))
            .OrderBy(p => (float)p.Creature.CurrentHp / Math.Max(1, p.Creature.MaxHp))
            .FirstOrDefault();

        if (hurtAlly != null && (float)hurtAlly.Creature.CurrentHp / Math.Max(1, hurtAlly.Creature.MaxHp) < 0.65f)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i].IsEnabled && options[i] is MendRestSiteOption)
                {
                    int tSeat = 0;
                    for (int s = 0; s < run.Players.Count; s++)
                        if (ReferenceEquals(run.Players[s], hurtAlly)) { tSeat = s; break; }
                    return new RestMove
                    {
                        OptionIndex = i,
                        MendTarget = hurtAlly,
                        Description = $"Mend -> Seat {tSeat} ({hurtAlly.Character.Id.Entry})",
                    };
                }
            }
        }

        // 3. Otherwise Smith if enabled (or Heal if < 80%)
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].IsEnabled && options[i].OptionId.Contains("SMITH", StringComparison.OrdinalIgnoreCase))
            {
                return new RestMove { OptionIndex = i, Description = "Smith (Upgrade)" };
            }
        }
        for (int i = 0; i < options.Count; i++)
        {
            if (options[i].IsEnabled && !(options[i] is MendRestSiteOption))
            {
                return new RestMove { OptionIndex = i, Description = options[i].OptionId };
            }
        }
        return new RestMove { OptionIndex = -1, Description = "Proceed" };
    }

    public int ChooseEventOption(RunState run, Player player, int seat, IReadOnlyList<EventOption> options)
    {
        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsLocked) return i;
        }
        return 0;
    }

    public int ChooseTreasureRelic(RunState run, Player player, int seat, IReadOnlyList<RelicModel> relics, IReadOnlyList<int> humanTakenIndices)
    {
        // Pick a relic index that doesn't collide with Seat 0's vote!
        for (int i = 0; i < relics.Count; i++)
        {
            if (!humanTakenIndices.Contains(i)) return i;
        }
        return seat % Math.Max(1, relics.Count);
    }

    public (int ChoiceIndex, string Description) ChooseCardReward(
        RunState run,
        Player player,
        int seat,
        CardReward reward,
        IReadOnlyList<CardRewardAlternative> alternatives)
    {
        List<CardCreationResult> cards = reward._cards;
        if (cards == null || cards.Count == 0)
        {
            return (0, "Skip Card");
        }
        // Keep decks lean in late acts if already bloated (>= 24 cards) and only commons offered
        int bestIdx = -1;
        double bestScore = -1.0;
        for (int i = 0; i < cards.Count; i++)
        {
            CardModel c = cards[i].Card;
            double s = c.Rarity switch
            {
                CardRarity.Rare => 4.0,
                CardRarity.Uncommon => 2.5,
                _ => 1.2,
            };
            if (c.Type == CardType.Power) s += 1.0;
            if (c.IsUpgraded) s += 0.8;
            if (s > bestScore)
            {
                bestScore = s;
                bestIdx = i;
            }
        }
        if (player.Deck.Cards.Count >= 24 && bestScore < 2.5 && alternatives.Count > 0)
        {
            return (cards.Count, "Skip Card");
        }
        if (bestIdx >= 0)
        {
            return (bestIdx, $"Draft {cards[bestIdx].Card.Title}");
        }
        return (cards.Count, "Skip Card");
    }

    public MapPoint? ChooseMapNode(RunState run, Player player, int seat, IReadOnlyList<MapPoint> travelable, MapPoint? humanVote)
    {
        if (travelable.Count == 0) return null;
        // Cooperative default: follow the human's voted map node immediately!
        if (humanVote != null)
        {
            for (int i = 0; i < travelable.Count; i++)
            {
                if (travelable[i].coord.Equals(humanVote.coord)) return travelable[i];
            }
        }
        // Smart heuristic recommendation when humans haven't voted yet (or when tie-breaking split humans)
        double hpFrac = player.Creature.MaxHp > 0
            ? (double)player.Creature.CurrentHp / player.Creature.MaxHp
            : 1.0;
        int gold = player.Gold;
        MapPoint best = travelable[0];
        double bestScore = double.NegativeInfinity;
        for (int i = 0; i < travelable.Count; i++)
        {
            MapPoint mp = travelable[i];
            double s = mp.PointType switch
            {
                MapPointType.RestSite => hpFrac < 0.60 ? 5.5 : 2.6,
                MapPointType.Shop => gold >= 220 ? 4.8 : (gold >= 130 ? 3.2 : 1.5),
                MapPointType.Elite => hpFrac >= 0.72 ? 4.6 : 1.2,
                MapPointType.Treasure => 4.4,
                MapPointType.Unknown => 3.1,
                MapPointType.Monster => 2.5,
                MapPointType.Boss => 4.0,
                _ => 2.0,
            };
            // Subtle per-seat preference variation so teammates can express distinct preferences on close calls
            s += ((seat * 37 + mp.coord.col * 13 + mp.coord.row * 7) % 11) * 0.04;
            if (s > bestScore)
            {
                bestScore = s;
                best = mp;
            }
        }
        return best;
    }
}
