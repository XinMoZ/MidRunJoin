using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;

namespace UnmoddedPeerBot;

/// <summary>
/// Standalone E2E test bot with ZERO dependency on MidRunJoin.dll.
/// Supports both short Safe-Sync E2E (--unmodded-peer-bot=1) and full-run stress Safe-Sync segment (--unmodded-peer-bot=stress).
/// </summary>
[ModInitializer(nameof(Init))]
[HarmonyPatch]
public static class Entry
{
    private static string _mode = ""; // "1" (Run-SafeSync-E2E) or "stress" (Run-FullStress seg2)
    private static bool _done;
    private static bool _lobbyReadySent;
    private static double _cooldown;
    private static double _elapsedSeconds;

    // Short E2E mode state
    private static bool _combatEntered;
    private static bool _preFinishedProceedSent;
    private static bool _rewardsProceedSent;
    private static bool _scalingLogged;
    private static int _turn1CardsPlayed;
    private static bool _turn1Ended;
    private static int _initialVisitedCount = -1;
    private static readonly HashSet<int> _mapVoteSentForVisitedCount = new();

    // Full-stress mode state
    private static int _initialFloor = -1;
    private static bool _stressCombatLogged;
    private static int _lastTurnPlayedKey = -1;
    private static int _cardsPlayedThisTurn;
    private static string _lastTreasureFloorKey = "";
    private static string _lastRestFloorKey = "";
    private static string _lastShopFloorKey = "";
    private static string _lastMapVoteKey = "";
    private static string _lastBossActReadyKey = "";
    private static int _eventChoiceCooldownKey = -1;
    private static bool _shopOpened;
    private static double _lastProgressTime;
    private static string _lastProgressSig = "";

    private static Random? _rng;

    public static void Init()
    {
        if (!CommandLineHelper.TryGetValue("unmodded-peer-bot", out var flag) || string.IsNullOrWhiteSpace(flag))
            return;
        _mode = flag.Trim().ToLowerInvariant();
        if (_mode != "1" && _mode != "stress")
            return;
        new Harmony("xinmo.UnmoddedPeerBot").PatchAll(typeof(Entry).Assembly);
        Log.Info($"[UnmoddedPeerBot] Enabled mode={_mode} (NO MidRunJoin installed).");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerLoadGameScreen), "_Process")]
    private static void TickLoadLobby(LoadRunLobby? ____runLobby)
    {
        if (string.IsNullOrEmpty(_mode) || _done || _lobbyReadySent)
            return;
        if (____runLobby is not { } lobby || lobby.Players.Count < 3)
            return;
        _lobbyReadySent = true;
        try
        {
            SaveManager.Instance.SetFtuesEnabled(false);
            SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
        }
        catch { }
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
        if (string.IsNullOrEmpty(_mode) || _done || !RunManager.Instance.IsInProgress)
            return;
        _elapsedSeconds += delta;
        _cooldown -= delta;
        if (_cooldown > 0)
            return;

        var state = RunManager.Instance.DebugOnlyGetState();
        var me = state != null ? LocalContext.GetMe(state) : null;
        if (state == null || me == null)
            return;
        if (RunManager.Instance.IsChangingRooms)
            return;

        if (_mode == "stress")
        {
            TickStressMode(state, me);
            return;
        }

        TickShortSafeSyncMode(state, me);
    }

    private static void TickShortSafeSyncMode(RunState state, Player me)
    {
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
                VoteForNextNodeShort(state, me);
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

    private static void TickStressMode(RunState state, Player me)
    {
        try
        {
            SaveManager.Instance.SetFtuesEnabled(false);
            SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
        }
        catch { }

        if (_initialFloor < 0)
            _initialFloor = state.TotalFloor;

        var cm = CombatManager.Instance;
        var cs = cm.DebugOnlyGetState();
        string sig = $"A{state.CurrentActIndex}_F{state.TotalFloor}_R{state.CurrentRoom?.RoomType}_C{cm.IsInProgress}_O{NOverlayStack.Instance?.Peek()?.GetType().Name ?? "none"}";
        if (sig != _lastProgressSig)
        {
            _lastProgressSig = sig;
            _lastProgressTime = _elapsedSeconds;
        }

        // In stress mode, peer 2 stays active until Host finishes saving the Act 2 checkpoint and stops the segment.

        var topOverlay = NOverlayStack.Instance?.Peek();
        if (topOverlay != null && HandleStressOverlay(topOverlay, state, me))
        {
            _cooldown = 0.35;
            return;
        }

        if (cm.IsInProgress && cs != null)
        {
            if (!_stressCombatLogged && IsLocalPlayPhaseStrict(me))
            {
                _stressCombatLogged = true;
                var g3 = state.Players.First(p => p.NetId == 3);
                Log.Info($"[MrjStress] GUEST3_STATE peer={me.NetId} gold={g3.Gold} deck={g3.Deck.Cards.Count} relics={g3.Relics.Count} potions={g3.Potions.Count()}");
            }
            HandleStressCombat(state, cs, me);
            _cooldown = 0.25;
            return;
        }

        var rt = state.CurrentRoom?.RoomType;
        if (rt == RoomType.Event && HandleStressEvent(state)) { _cooldown = 0.4; return; }
        if (rt == RoomType.Treasure && HandleStressTreasure(state)) { _cooldown = 0.4; return; }
        if (rt == RoomType.RestSite && HandleStressRestSite(state)) { _cooldown = 0.4; return; }
        if (rt == RoomType.Shop && HandleStressShop(state)) { _cooldown = 0.4; return; }

        VoteForNextNodeStress(state, me);
        _cooldown = 0.5;
    }

    private static bool HandleStressOverlay(IOverlayScreen topOverlay, RunState state, Player me)
    {
        if (topOverlay is NRewardsScreen rewardsScreen)
        {
            if (state.CurrentRoom?.RoomType == RoomType.Boss)
            {
                var bossKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
                if (_lastBossActReadyKey != bossKey)
                {
                    _lastBossActReadyKey = bossKey;
                    RunManager.Instance.ActChangeSynchronizer.SetLocalPlayerReady();
                }
                return true;
            }
            bool isTerminal = (bool)AccessTools.Field(typeof(NRewardsScreen), "_isTerminal").GetValue(rewardsScreen)!;
            if (isTerminal)
            {
                if (NMapScreen.Instance?.IsOpen == true) return false;
                RunManager.Instance.ProceedFromTerminalRewardsScreen();
            }
            else
            {
                RunManager.Instance.RewardsSetSynchronizer.SkipLocalRewardsSet();
                NOverlayStack.Instance?.Remove(rewardsScreen);
            }
            return true;
        }

        if (topOverlay is Control ctrl)
        {
            var confirms = UiHelper.FindAll<NConfirmButton>(ctrl).Where(b => b.Visible && b.IsEnabled).ToList();
            if (confirms.Count > 0) { Click(confirms[0]); return true; }

            var gridHolders = UiHelper.FindAll<NGridCardHolder>(ctrl).Where(h => h.Visible).ToList();
            if (gridHolders.Count > 0)
            {
                var grid = UiHelper.FindFirst<NCardGrid>(ctrl);
                if (grid != null && topOverlay is NSimpleCardSelectScreen)
                    grid.EmitSignal(NCardGrid.SignalName.HolderPressed, gridHolders[0]);
                else
                    gridHolders[0].EmitSignal(NCardHolder.SignalName.Pressed, gridHolders[0]);
                return true;
            }

            var holders = UiHelper.FindAll<NCardHolder>(ctrl).Where(h => h.Visible).ToList();
            if (holders.Count > 0) { holders[0].EmitSignal(NCardHolder.SignalName.Pressed, holders[0]); return true; }

            var clickables = UiHelper.FindAll<NClickableControl>(ctrl).Where(c => c.Visible && c.IsEnabled).ToList();
            if (clickables.Count > 0 && topOverlay is NChooseARelicSelection) { Click(clickables[0]); return true; }
        }
        return false;
    }

    private static void HandleStressCombat(RunState state, CombatState cs, Player me)
    {
        var hand = NCombatRoom.Instance?.Ui?.Hand;
        if (hand != null && hand.IsInCardSelection)
        {
            var confirmBtn = AccessTools.Field(typeof(NPlayerHand), "_selectModeConfirmButton")?.GetValue(hand) as NConfirmButton;
            if (confirmBtn != null && confirmBtn.IsEnabled) { Click(confirmBtn); return; }
            var holders = UiHelper.FindAll<NHandCardHolder>(hand).Where(h => h.Visible).ToList();
            if (holders.Count > 0) holders[0].EmitSignal(NCardHolder.SignalName.Pressed, holders[0]);
            return;
        }

        if (!IsLocalPlayPhaseStrict(me))
            return;

        // Match FullRunStressTest: when Host is about to run victory-assist 'kill all', avoid enqueueing
        // concurrent PlayCardAction requests that can race with DevConsole combat termination across peers.
        if (cs.RoundNumber >= 2 || state.Players.Any(p => !p.Creature.IsAlive || p.Creature.CurrentHp * 100 <= p.Creature.MaxHp * 60))
            return;

        int turnKey = state.TotalFloor * 1000 + cs.RoundNumber;
        if (turnKey != _lastTurnPlayedKey)
        {
            _lastTurnPlayedKey = turnKey;
            _cardsPlayedThisTurn = 0;
        }

        var playable = PileType.Hand.GetPile(me).Cards.Where(c => c.CanPlay()).ToList();
        if (playable.Count > 0 && _cardsPlayedThisTurn < 3)
        {
            var card = playable[0];
            Creature? target = card.TargetType == TargetType.AnyEnemy
                ? cs.HittableEnemies.FirstOrDefault()
                : (card.TargetType == TargetType.AnyAlly ? me.Creature : null);
            if (card.TargetType != TargetType.AnyEnemy || target != null)
            {
                _cardsPlayedThisTurn++;
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card, target));
                return;
            }
        }
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, cs.RoundNumber));
    }

    private static bool HandleStressEvent(RunState state)
    {
        if (NMapScreen.Instance?.IsOpen == true) return false;
        var evSync = RunManager.Instance.EventSynchronizer;
        EventModel? ev;
        try { ev = evSync.GetLocalEvent(); } catch { return false; }
        if (ev == null || ev.IsFinished) return false;
        var opts = ev.CurrentOptions;
        if (opts == null || opts.Count == 0) return false;
        int key = state.TotalFloor * 100 + opts.Count;
        if (_eventChoiceCooldownKey == key && _elapsedSeconds - _lastProgressTime < 3) return true;
        for (int i = 0; i < opts.Count; i++)
        {
            if (!opts[i].IsLocked)
            {
                _eventChoiceCooldownKey = key;
                evSync.ChooseLocalOption(i);
                return true;
            }
        }
        return false;
    }

    private static bool HandleStressTreasure(RunState state)
    {
        var ts = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var relics = ts.CurrentRelics;
        if (relics == null || relics.Count == 0) return false;
        var fk = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        if (_lastTreasureFloorKey == fk) return true;
        _lastTreasureFloorKey = fk;
        ts.PickRelicLocally(0);
        return true;
    }

    private static bool HandleStressRestSite(RunState state)
    {
        var fk = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        var rs = RunManager.Instance.RestSiteSynchronizer;
        var opts = rs.GetLocalOptions();
        if (_lastRestFloorKey != fk && opts != null && opts.Count > 0)
        {
            for (int i = 0; i < opts.Count; i++)
            {
                if (opts[i].IsEnabled)
                {
                    _lastRestFloorKey = fk;
                    TaskHelper.RunSafely(rs.ChooseLocalOption(i));
                    return true;
                }
            }
        }
        if (NRestSiteRoom.Instance != null && NRestSiteRoom.Instance.ProceedButton?.IsEnabled != true && _elapsedSeconds - _lastProgressTime < 5)
            return true;
        return false;
    }

    private static bool HandleStressShop(RunState state)
    {
        var fk = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        if (_lastShopFloorKey == fk) return false;
        var room = NMerchantRoom.Instance;
        if (room == null) return false;
        if (!_shopOpened) { _shopOpened = true; room.OpenInventory(); return true; }
        _lastShopFloorKey = fk;
        var back = UiHelper.FindFirst<NBackButton>(room);
        if (back != null && back.IsEnabled) Click(back);
        return true;
    }

    private static void VoteForNextNodeStress(RunState state, Player me)
    {
        if (state.CurrentRoom == null) return;
        var mapSync = RunManager.Instance.MapSelectionSynchronizer;
        if (mapSync.GetVote(me) != null) return;
        var candidates = state.CurrentMapCoord == null
            ? state.Map.StartingMapPoint?.Children?.ToList()
            : state.CurrentMapPoint?.Children?.ToList();
        if (candidates == null || candidates.Count == 0) return;

        var chosen = candidates.OrderBy(p => p.coord.col).ThenBy(p => p.coord.row).First();
        var vk = $"A{state.CurrentActIndex}_F{state.TotalFloor}_{chosen.coord.row}_{chosen.coord.col}";
        if (_lastMapVoteKey == vk && _elapsedSeconds - _lastProgressTime < 4) return;
        _lastMapVoteKey = vk;

        if (NMapScreen.Instance != null && !NMapScreen.Instance.IsOpen)
            NMapScreen.Instance.Open();
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
            new VoteForMapCoordAction(me, state.MapLocation, new MapVote { coord = chosen.coord, mapGenerationCount = mapSync.MapGenerationCount }));
    }

    private static void VoteForNextNodeShort(RunState state, Player me)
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
               && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase
               && cm.IsPartOfPlayerTurn(me)
               && me.PlayerCombatState != null
               && me.PlayerCombatState.Hand.Cards.Count > 0;
    }

    private static bool IsLocalPlayPhaseStrict(Player me)
    {
        var cm = CombatManager.Instance;
        return cm.IsInProgress
               && !cm.IsStarting
               && !cm.IsEnemyTurnStarted
               && !cm.IsOverOrEnding
               && !cm.IsPlayerReadyToEndTurn(me)
               && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase
               && cm.IsPartOfPlayerTurn(me)
               && !RunManager.Instance.ActionExecutor.IsRunning
               && RunManager.Instance.ActionQueueSet.IsEmpty;
    }

    private static void Click(NClickableControl ctrl) =>
        ctrl.EmitSignal(NClickableControl.SignalName.Released, ctrl);
}
