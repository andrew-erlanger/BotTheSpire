using System;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace BotTheSpire.Net;

/// <summary>
/// Virtual peer for one AI teammate seat. Sends real client -&gt; host messages via
/// <see cref="HybridHostBridge.InjectBotMessage{T}"/> into either <see cref="LocalAiHostNetService"/>
/// (solo-with-bots) or STS2's native <see cref="MegaCrit.Sts2.Core.Multiplayer.NetHostGameService"/>
/// (hybrid Steam/ENet multiplayer) so both the host and remote friends animate every AI action natively.
/// </summary>
public sealed class AiVirtualClient
{
    private readonly INetGameService _net;
    private readonly RunManager _rm;

    public AiVirtualClient(INetGameService net, RunManager rm, Player player, int seat)
    {
        _net = net;
        _rm = rm;
        Player = player;
        Seat = seat;
        NetId = player.NetId;
    }

    public Player Player { get; }
    public int Seat { get; }
    public ulong NetId { get; }
    public string LastActionText { get; set; } = "Ready";

    public RunLocation Location => _rm.RunLocationTargetedBuffer.CurrentLocation;

    public void SendAction(GameAction action)
    {
        if (action.OwnerId != NetId)
        {
            Log.Warn($"Seat {Seat} tried to send action owned by {action.OwnerId} (expected {NetId})");
            return;
        }
        if (action.ActionType == GameActionType.CombatPlayPhaseOnly &&
            _rm.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.NotPlayPhase)
        {
            return;
        }
        HybridHostBridge.InjectBotMessage(_net, new RequestEnqueueActionMessage { action = action.ToNetAction(), location = Location }, NetId);
    }

    public void SendPotionUse(PotionModel potion, Creature? target, bool isCombatInProgress)
    {
        if (target == null && potion.IsValidTarget(Player.Creature))
        {
            target = Player.Creature;
        }
        SendAction(new UsePotionAction(potion, target, isCombatInProgress));
    }

    public void SendHookEnqueue(uint hookActionId, GameActionType gameActionType)
    {
        HybridHostBridge.InjectBotMessage(_net, new RequestEnqueueHookActionMessage
        {
            hookActionId = hookActionId,
            gameActionType = gameActionType,
            location = Location,
        }, NetId);
    }

    public void SendChoice(uint choiceId, PlayerChoiceResult result)
    {
        HybridHostBridge.InjectBotMessage(_net, new PlayerChoiceMessage
        {
            choiceId = choiceId,
            result = result.ToNetData(),
        }, NetId);
    }

    public void SendResume(uint actionId)
    {
        HybridHostBridge.InjectBotMessage(_net, new RequestResumeActionAfterPlayerChoiceMessage
        {
            actionId = actionId,
            location = Location,
        }, NetId);
    }

    public void SendPlayerData(SerializablePlayer data)
    {
        HybridHostBridge.InjectBotMessage(_net, new SyncPlayerDataMessage { player = data }, NetId);
    }

    public void Send<T>(T message) where T : INetMessage
    {
        HybridHostBridge.InjectBotMessage(_net, message, NetId);
    }
}
