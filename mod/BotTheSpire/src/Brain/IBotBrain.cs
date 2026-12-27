using System.Collections.Generic;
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
using SpireHost.Driver;

namespace BotTheSpire.Brain;

public enum CombatMoveKind
{
    EndTurn,
    PlayCard,
    UsePotion,
}

public readonly struct CombatMove
{
    public CombatMoveKind Kind { get; init; }
    public CardModel? Card { get; init; }
    public PotionModel? Potion { get; init; }
    public Creature? Target { get; init; }
    public string Description { get; init; }

    public static CombatMove EndTurn() => new CombatMove
    {
        Kind = CombatMoveKind.EndTurn,
        Description = "End Turn",
    };
}

public readonly struct JointCombatChoice
{
    public bool YieldToHuman { get; init; }
    public string YieldHint { get; init; }
    public int RequestSpeakerSeat { get; init; } // 1..N-1 seat that pops up the speech bubble
    public string RequestSpeech { get; init; }   // natural teammate request text for the speech bubble
    public int ActingSeat { get; init; }         // >= 1 when an AI seat should move
    public CombatMove Move { get; init; }
    public float? Pwin { get; init; }            // Live SpireNet win probability (0..1) if available
    public IReadOnlyList<LegalAction>? Actions { get; init; }
    public float[]? ActionProbs { get; init; }
    public int? ProbsSeat { get; init; }         // null = joint probs (filter by seat), >= 0 = already masked to that seat
}

public readonly struct RestMove
{
    public int OptionIndex { get; init; } // -1 = skip / proceed
    public Player? MendTarget { get; init; }
    public string Description { get; init; }
}

/// <summary>
/// Pluggable AI teammate decision backend.
/// Milestone 1 ships <see cref="HeuristicBrain"/> (zero-dependency built-in fallback) and <see cref="TcpBrain"/>
/// (SpireNet server bridge); Milestone 2 adds native in-process C# ONNX (<c>OnnxBrain</c>) for 1-click Workshop.
/// </summary>
public interface IBotBrain
{
    string Name { get; }
    bool IsReady { get; }

    CombatMove ChooseCombatMove(RunState run, CombatState combat, Player player, int seat);
    JointCombatChoice? ChooseJointCombatMove(RunState run, CombatState combat, bool allowYieldToHuman);
    RestMove ChooseRestMove(RunState run, Player player, int seat, IReadOnlyList<RestSiteOption> options);
    int ChooseEventOption(RunState run, Player player, int seat, IReadOnlyList<EventOption> options);
    int ChooseTreasureRelic(RunState run, Player player, int seat, IReadOnlyList<RelicModel> relics, IReadOnlyList<int> humanTakenIndices);
    (int ChoiceIndex, string Description) ChooseCardReward(RunState run, Player player, int seat, CardReward reward, IReadOnlyList<CardRewardAlternative> alternatives);
    MapPoint? ChooseMapNode(RunState run, Player player, int seat, IReadOnlyList<MapPoint> travelable, MapPoint? humanVote);
}
