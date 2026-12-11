using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace UnmoddedPeerBot;

/// <summary>
/// Standalone E2E test bot with ZERO dependency on MidRunJoin.dll.
/// Used to simulate an existing teammate who has other mods (isModded=true) but NOT MidRunJoin,
/// verifying Safe-Sync catch-up over real ENet multiplayer.
/// </summary>
[ModInitializer(nameof(Init))]
[HarmonyPatch]
public static class Entry
{
    private static bool _enabled;
    private static bool _done;
    private static bool _lobbyReadySent;
    private static double _cooldown;
    private static bool _combatEntered;
    private static bool _preFinishedProceedSent;
    private static bool _rewardsProceedSent;
    private static bool _scalingLogged;
    private static int _turn1CardsPlayed;
    private static bool _turn1Ended;
    private static int _initialVisitedCount = -1;
    private static readonly HashSet<int> _mapVoteSentForVisitedCount = new();
    private static Random? _rng;

    public static void Init()
    {
        if (!CommandLineHelper.TryGetValue("unmodded-peer-bot", out var flag) || flag != "1")
            return;
        _enabled = true;
        new Harmony("xinmo.UnmoddedPeerBot").PatchAll(typeof(Entry).Assembly);
        Log.Info("[UnmoddedPeerBot] Enabled (NO MidRunJoin installed).");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerLoadGameScreen), "_Process")]
    private static void TickLoadLobby(LoadRunLobby? ____runLobby)
    {
        if (!_enabled || _done || _lobbyReadySent)
            return;
        if (____runLobby is not { } lobby || lobby.Players.Count < 3)
            return;
        _lobbyReadySent = true;
        SaveManager.Instance.MarkFtueAsComplete("accept_tutorials_ftue");
        SaveManager.Instance.MarkFtueAsComplete("combat_reward_ftue");
        SaveManager.Instance.MarkFtueAsComplete("combat_rules_ftue");
        SaveManager.Instance.MarkFtueAsComplete("map_select_ftue");
        Log.Info($"[MidRunJoinE2E] UnmoddedPeerBot LoadLobby ready-up (players={lobby.Players.Count})");
        lobby.SetReady(true);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NRun), "_Process")]
    private static void TickGame(double delta)
    {
        if (!_enabled || _done || !RunManager.Instance.IsInProgress)
            return;
        _cooldown -= delta;
        if (_cooldown > 0)
            return;

        var state = RunManager.Instance.DebugOnlyGetState();
        var me = state != null ? LocalContext.GetMe(state) : null;
        if (state == null || me == null)
            return;

        if (_initialVisitedCount < 0)
            _initialVisitedCount = state.VisitedMapCoords.Count;

        var cm = CombatManager.Instance;
        var cs = cm.DebugOnlyGetState();

        if (_combatEntered && _turn1Ended && state.VisitedMapCoords.Count > _initialVisitedCount)
        {
            if (state.CurrentRoom == null)
                return;
            if (state.CurrentRoom is CombatRoom && !IsLocalPlayPhase(me))
                return;

            var g3 = state.Players.First(p => p.NetId == 3);
            Log.Info($"[MidRunJoinE2E] GUEST3_STATE peer={me.NetId} gold={g3.Gold} deck={g3.Deck.Cards.Count} relics={g3.Relics.Count} potions={g3.Potions.Count()}");
            Log.Info($"[MidRunJoinE2E] ROOM_NEXT_ENTERED peer={me.NetId} visited={state.VisitedMapCoords.Count} room={state.CurrentRoom.RoomType}");
            Log.Info($"[MidRunJoinE2E] PHASE2_PASS peer={me.NetId} turn1CardsPlayed={_turn1CardsPlayed}");
            _done = true;
            return;
        }

        if (!cm.IsInProgress || cs == null)
        {
            if (NOverlayStack.Instance?.Peek() is NRewardsScreen)
            {
                if (_combatEntered && !_rewardsProceedSent)
                {
                    _rewardsProceedSent = true;
                    Log.Info($"[MidRunJoinE2E] REWARDS_OK peer={me.NetId} proceeding from 3P combat rewards");
                    SaveManager.Instance.MarkFtueAsComplete("combat_reward_ftue");
                    RunManager.Instance.ProceedFromTerminalRewardsScreen();
                    _cooldown = 0.8;
                    return;
                }
                if (!_combatEntered && !_preFinishedProceedSent)
                {
                    _preFinishedProceedSent = true;
                    SaveManager.Instance.MarkFtueAsComplete("combat_reward_ftue");
                    RunManager.Instance.ProceedFromTerminalRewardsScreen();
                    _cooldown = 0.8;
                    return;
                }
            }
            if (NMapScreen.Instance?.IsOpen == true || (_combatEntered ? _rewardsProceedSent : _preFinishedProceedSent))
            {
                if (!_combatEntered && _mapVoteSentForVisitedCount.Count > 0)
                    return;
                VoteForNextNode(state, me);
            }
            return;
        }

        if (!_combatEntered)
        {
            _combatEntered = true;
            _initialVisitedCount = state.VisitedMapCoords.Count;
        }
        if (!IsLocalPlayPhase(me))
            return;

        if (!_scalingLogged)
        {
            _scalingLogged = true;
            Log.Info($"[MidRunJoinE2E] SCALING_OK peer={me.NetId} players={state.Players.Count}");
        }

        if (cs.RoundNumber == 1 && !_turn1Ended)
        {
            if (cm.IsExecutingCardOrPotionEffect(me))
            {
                _cooldown = 0.25;
                return;
            }
            _rng ??= new Random((int)(me.NetId * 7919 + 42));
            var playable = me.PlayerCombatState!.Hand.Cards
                .Where(c => c.CanPlay(out _, out _) && !string.Equals(c.Id.Entry, "SURVIVOR", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (playable.Count > 0 && _turn1CardsPlayed < 3)
            {
                var card = playable[_rng.Next(playable.Count)];
                Creature? target = card.TargetType == TargetType.AnyEnemy
                    ? cs.HittableEnemies.FirstOrDefault()
                    : (card.TargetType == TargetType.AnyAlly ? me.Creature : null);
                if (card.IsValidTarget(target))
                {
                    _turn1CardsPlayed++;
                    Log.Info($"[MidRunJoinE2E] PLAYED peer={me.NetId} card={card.Id.Entry} target={target?.Name ?? "none"}");
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card, target));
                    _cooldown = 0.4;
                    return;
                }
            }
            _turn1Ended = true;
            Log.Info($"[MidRunJoinE2E] END_TURN_1 peer={me.NetId} cardsPlayed={_turn1CardsPlayed}");
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, me.PlayerCombatState!.TurnNumber));
            _cooldown = 0.5;
            return;
        }

        if (cs.RoundNumber >= 2)
        {
            Log.Info($"[MidRunJoinE2E] TURN_2_REACHED peer={me.NetId} round={cs.RoundNumber}");
            _cooldown = 1.0;
        }
    }

    private static void VoteForNextNode(RunState state, Player me)
    {
        if (!_mapVoteSentForVisitedCount.Add(state.VisitedMapCoords.Count))
            return;
        var current = state.CurrentMapPoint;
        if (current == null || current.Children.Count == 0)
            return;
        var chosen = current.Children
            .Where(p => p.PointType == MapPointType.Monster)
            .OrderBy(p => p.coord.col)
            .ThenBy(p => p.coord.row)
            .FirstOrDefault()
            ?? current.Children.OrderBy(p => p.coord.col).ThenBy(p => p.coord.row).FirstOrDefault();
        if (chosen == null)
            return;
        var vote = new MapVote
        {
            coord = chosen.coord,
            mapGenerationCount = RunManager.Instance.MapSelectionSynchronizer.MapGenerationCount
        };
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(me, state.MapLocation, vote));
        _cooldown = 1.0;
    }

    private static bool IsLocalPlayPhase(Player me)
    {
        var cm = CombatManager.Instance;
        return cm.IsInProgress
               && !cm.IsStarting
               && !cm.IsEnemyTurnStarted
               && !cm.IsOverOrEnding
               && cm.IsPartOfPlayerTurn(me)
               && me.PlayerCombatState != null
               && me.PlayerCombatState.Hand.Cards.Count > 0;
    }
}
