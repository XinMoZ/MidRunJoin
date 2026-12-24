using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MidRunJoin;

namespace MidRunJoinSmoke;

/// <summary>
/// Full-run multi-segment stress E2E test modeled after CombatReconnect's FullRunStressTest:
/// Plays a COMPLETE Slay the Spire 2 run from Act 1 Floor 1 to Act 3 Boss Victory across 5 segments:
///   seg1_2p_act1           : 2P (1,2) -> play Act 1 to Floor >= 3 clean non-combat checkpoint
///   seg2_3p_safesync_act1  : 2P -> 3P (1,2,3) with peer2 WITHOUT MidRunJoin (Safe-Sync!) -> Act 1 Boss -> Act 2
///   seg3_5p_act2           : 3P -> 5P (1,2,3,4,5) (>4 players with MultiplayerLimitBreak!) -> 5P scaling + 5th-player RestSite -> Act 2 Boss -> Act 3
///   seg4_4p_stash_act3     : 5P -> 4P (1,2,3,5) Remove Peer 4 via GUI "Save Progress" (Stash) -> advance >= 2 floors in Act 3
///   seg5_5p_restore_victory: 4P -> 5P (1,2,3,4,5) Re-add Stashed Peer 4 (Restore + Delta Catch-Up) -> Act 3 Boss Victory!
/// </summary>
[HarmonyPatch]
internal static class FullRunStressTest
{
    private static string _segment = "";
    private static int _expectedPlayers = 2;
    private static bool _enabled;
    private static bool _done;
    private static bool _hostReadyLogged;
    private static bool _lobbyReadySent;
    private static bool _hostDialogHandled;
    private static double _cooldown;
    private static double _elapsedSeconds;

    private static readonly Random _rng = new(System.Environment.TickCount ^ (System.Environment.ProcessId * 7919));

    // Per-floor / per-stage tracking
    private static int _initialFloor = -1;
    private static bool _catchUpClaimStarted;
    private static bool _catchUpClaimDone;
    private static bool _scalingVerified;
    private static bool _restSite5PVerified;
    private static int _lastTurnPlayedKey = -1;
    private static int _cardsPlayedThisTurn;
    private static string _lastKilledCombatKey = "";
    private static double _lastKillSentTime = -99;
    private static string _lastTreasureFloorKey = "";
    private static string _lastRestFloorKey = "";
    private static string _lastShopFloorKey = "";
    private static string _lastMapVoteKey = "";
    private static string _lastBossActReadyKey = "";
    private static int _eventChoiceCooldownKey = -1;
    private static bool _shopOpened;

    // Watchdog
    private static string _lastProgressSig = "";
    private static double _lastProgressTime;
    private static int _lastSlowWarnBucket;

    internal static void Init()
    {
        if (!CommandLineHelper.TryGetValue("mrj-stress", out var seg) || string.IsNullOrWhiteSpace(seg))
            return;

        _segment = seg.Trim().ToLowerInvariant();
        if (CommandLineHelper.TryGetValue("mrj-expected-players", out var epStr) && int.TryParse(epStr, out var ep) && ep >= 2)
            _expectedPlayers = ep;

        _enabled = true;
        new Harmony("xinmo.MidRunJoin.FullStress").CreateClassProcessor(typeof(FullRunStressTest)).Patch();
        Log.Info($"[MrjStress] Enabled segment={_segment} expectedPlayers={_expectedPlayers}");
    }

    // Intercept fastmp=load StartHost on Host to drive MidRunJoin's Roster Modal GUI for segments 2..5
    [HarmonyPrefix, HarmonyPriority(Priority.First), HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu.StartHost))]
    private static bool InterceptHostLoadForDialog(NMultiplayerSubmenu __instance, SerializableRun run, ref bool __state)
    {
        if (!_enabled || _hostDialogHandled || _segment == "seg1_2p_act1")
            return true;
        if (!CommandLineHelper.TryGetValue("fastmp", out var mode) || mode != "load")
            return true;

        _hostDialogHandled = true;
        __state = true;
        var openDialog = AccessTools.Method(typeof(Entry).Assembly.GetType("MidRunJoin.JoinLobby")!, "OpenGuestDialog")!;
        openDialog.Invoke(null, [__instance, run]);
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerSubmenu), nameof(NMultiplayerSubmenu.StartHost))]
    private static void SubmitHostDialog(NMultiplayerSubmenu __instance, SerializableRun run, bool __state)
    {
        if (!__state)
            return;
        try
        {
            var dialog = __instance.GetNode<Control>("MidRunJoinRosterModal");
            var confirmBtn = (Button)dialog.FindChild("ConfirmButton", recursive: true, owned: false);
            var inputRow = (HBoxContainer)dialog.FindChild("GuestInputRow", recursive: true, owned: false);
            var input = inputRow.GetChildren().OfType<LineEdit>().Single();
            var picker = inputRow.GetChildren().OfType<OptionButton>().Single();
            var addButton = (Button)inputRow.FindChild("AddGuestButton", recursive: true, owned: false);
            var characters = ModelDb.AllCharacters.ToArray();

            int FindCharIdx(string entry) =>
                Math.Max(0, Array.FindIndex(characters, c => c.Id.Entry.Equals(entry, StringComparison.OrdinalIgnoreCase)));

            if (_segment == "seg2_3p_safesync_act1")
            {
                picker.Selected = FindCharIdx("SILENT");
                input.Text = "3";
                Log.Info("[MrjStress] Host seg2: adding guest 3 (SILENT) for 2P -> 3P Mixed-Mod Safe-Sync");
                confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
            }
            else if (_segment == "seg3_5p_act2")
            {
                picker.Selected = FindCharIdx("DEFECT");
                input.Text = "4";
                addButton.EmitSignal(BaseButton.SignalName.Pressed);

                // Select Random or REGENT for 5th player
                picker.Selected = FindCharIdx("REGENT");
                input.Text = "5";
                Log.Info("[MrjStress] Host seg3: adding guests 4 (DEFECT) & 5 (REGENT) for 3P -> 5P (>4 players!)");
                confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
            }
            else if (_segment == "seg4_4p_stash_act3")
            {
                var existingScroll = (ScrollContainer)dialog.FindChild("ExistingMembersScroll", recursive: true, owned: false);
                var remove4 = existingScroll.FindChild("RemoveExisting_4", recursive: true, owned: false) as Button;
                Require(remove4 != null, "Seg4 missing RemoveExisting_4 button");
                remove4!.EmitSignal(BaseButton.SignalName.Pressed);
                var stash4 = existingScroll.FindChild("ConfirmStash_4", recursive: true, owned: false) as Button;
                Require(stash4 != null, "Seg4 missing ConfirmStash_4 button (Save Progress)");
                stash4!.EmitSignal(BaseButton.SignalName.Pressed);
                Log.Info("[MrjStress] Host seg4: stashing peer 4 via ConfirmStash_4 (5P -> 4P Save Progress)");
                confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
            }
            else if (_segment == "seg5_5p_restore_victory")
            {
                input.Text = "4";
                Log.Info("[MrjStress] Host seg5: re-adding stashed peer 4 (4P -> 5P Restore + Delta Catch-Up)");
                confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
            }

            Require(!dialog.Visible, $"Host dialog remained visible after Confirm in {_segment}");
        }
        catch (Exception ex)
        {
            Fail($"Host dialog submission failed in {_segment}: {ex}");
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NCharacterSelectScreen), "_Process")]
    private static void TickCharSelect(NCharacterSelectScreen __instance)
    {
        if (!_enabled || _done || _segment != "seg1_2p_act1")
            return;
        var lobby = __instance.Lobby;
        if (lobby == null)
            return;

        ConfigureFastHeadless();

        if (!_hostReadyLogged && lobby.NetService.Type == NetGameType.Host)
        {
            _hostReadyLogged = true;
            Log.Info("[MrjStress] HOST_READY");
        }
        if (_lobbyReadySent || lobby.Players.Count < _expectedPlayers)
            return;
        _lobbyReadySent = true;
        lobby.SetReady(true);
        Log.Info($"[MrjStress] CharSelect ready sent peer={lobby.NetService.NetId} players={lobby.Players.Count}");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerLoadGameScreen), "_Process")]
    private static void TickLoadLobby(LoadRunLobby? ____runLobby)
    {
        if (!_enabled || _done || _segment == "seg1_2p_act1")
            return;
        if (____runLobby is not { } lobby)
            return;

        ConfigureFastHeadless();

        if (!_hostReadyLogged && lobby.NetService.Type == NetGameType.Host)
        {
            _hostReadyLogged = true;
            Log.Info("[MrjStress] HOST_READY");
        }
        if (_lobbyReadySent)
            return;
        if (lobby.NetService.Type == NetGameType.Host && lobby.Players.Count < _expectedPlayers)
            return;
        _lobbyReadySent = true;
        lobby.SetReady(true);
        Log.Info($"[MrjStress] LoadLobby ready sent peer={lobby.NetService.NetId} players={lobby.Players.Count} runPlayers={lobby.Run.Players.Count}");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
    private static void OnRunEnded(bool isVictory)
    {
        if (!_enabled || _done)
            return;
        var net = RunManager.Instance?.NetService;
        var state = RunManager.Instance?.DebugOnlyGetState();
        Log.Info($"[MrjStress] RUN_ENDED segment={_segment} peer={net?.NetId ?? 0} isVictory={isVictory} act={(state?.CurrentActIndex ?? -1) + 1} floor={state?.TotalFloor ?? -1}");
        if (_segment == "seg5_5p_restore_victory")
        {
            Require(isVictory, "Seg5 expected Act 3 Boss Victory, got Defeat!");
            Log.Info($"[MrjStress] SEGMENT_PASS segment={_segment} peer={net?.NetId ?? 0} outcome=Victory players={state?.Players.Count ?? 0} act={(state?.CurrentActIndex ?? -1) + 1} floor={state?.TotalFloor ?? -1}");
            _done = true;
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NRun), "_Process")]
    private static void TickRun(double delta)
    {
        if (!_enabled || _done)
            return;
        _elapsedSeconds += delta;

        var rm = RunManager.Instance;
        if (rm == null || !rm.IsInProgress || rm.IsChangingRooms)
            return;
        var state = rm.DebugOnlyGetState();
        var me = state != null ? LocalContext.GetMe(state) : null;
        if (state == null || me == null)
            return;

        ConfigureFastHeadless();

        if (_initialFloor < 0)
            _initialFloor = state.TotalFloor;

        // Progress watchdog
        var cm = CombatManager.Instance;
        var cs = cm.DebugOnlyGetState();
        string progressSig = $"A{state.CurrentActIndex}_F{state.TotalFloor}_R{state.CurrentRoom?.RoomType}_C{cm.IsInProgress}_Rd{cs?.RoundNumber ?? 0}_O{NOverlayStack.Instance?.Peek()?.GetType().Name ?? "none"}";
        if (progressSig != _lastProgressSig)
        {
            _lastProgressSig = progressSig;
            _lastProgressTime = _elapsedSeconds;
            _lastSlowWarnBucket = 0;
        }
        else
        {
            int stuckSec = (int)(_elapsedSeconds - _lastProgressTime);
            int bucket = stuckSec / 15;
            if (bucket > _lastSlowWarnBucket && stuckSec >= 15)
            {
                _lastSlowWarnBucket = bucket;
                Log.Warn($"[MrjStress] SLOW_PROGRESS peer={me.NetId} sec={stuckSec} sig={progressSig}");
            }
        }

        _cooldown -= delta;
        if (_cooldown > 0)
            return;

        try
        {
            // 1. Handle newly joined guests' catch-up NRewardsScreen BEFORE doing anything else (including map voting!)
            if (IsJoiningGuestInThisSegment(me.NetId) && !_catchUpClaimDone)
            {
                if (!_catchUpClaimStarted && NOverlayStack.Instance?.Peek() is NRewardsScreen catchUpScreen)
                {
                    bool isTerminal = (bool)AccessTools.Field(typeof(NRewardsScreen), "_isTerminal").GetValue(catchUpScreen)!;
                    if (!isTerminal)
                    {
                        _catchUpClaimStarted = true;
                        var rewardsSet = (RewardsSet)AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet").GetValue(catchUpScreen)!;
                        _ = TaskHelper.RunSafely(ClaimCatchUpRewardsAsync(catchUpScreen, rewardsSet, me));
                        _cooldown = 0.5;
                        return;
                    }
                }
                if (_catchUpClaimStarted || _elapsedSeconds < 6.0)
                {
                    _cooldown = 0.3;
                    return;
                }
            }

            // (GUEST3_STATE is logged deterministically at SEGMENT_PASS so all 3 peers sample at the exact same floor/room)

            // 2. Check segment completion checkpoint (when NOT in combat and Host has a clean non-combat-start save)
            if (TryCompleteSegmentCheckpoint(state, me))
                return;

            // 3. Handle overlays (Rewards, Card/Relic selection, etc.)
            var topOverlay = NOverlayStack.Instance?.Peek();
            if (topOverlay != null)
            {
                if (HandleOverlay(topOverlay, state, me))
                {
                    _cooldown = 0.35;
                    return;
                }
            }

            // 4. Active combat
            if (cm.IsInProgress && cs != null)
            {
                if (!_scalingVerified && IsLocalPlayPhase(me))
                {
                    _scalingVerified = true;
                    VerifyCombatScaling(state, cs, me);
                }
                HandleCombat(state, cs, me);
                _cooldown = 0.25;
                return;
            }

            // 5. Non-combat rooms
            var roomType = state.CurrentRoom?.RoomType;
            if (roomType == RoomType.Event && HandleEventRoom(state, me))
            {
                _cooldown = 0.4;
                return;
            }
            if (roomType == RoomType.Treasure && HandleTreasureRoom(state, me))
            {
                _cooldown = 0.4;
                return;
            }
            if (roomType == RoomType.RestSite && HandleRestSiteRoom(state, me))
            {
                _cooldown = 0.4;
                return;
            }
            if (roomType == RoomType.Shop && HandleShopRoom(state, me))
            {
                _cooldown = 0.4;
                return;
            }

            // 6. Map voting
            if (TryVoteNextMapNode(state, me))
            {
                _cooldown = 0.5;
            }
        }
        catch (Exception ex)
        {
            Fail($"TickRun exception in {_segment} peer={me.NetId}: {ex}");
        }
    }

    private static bool IsJoiningGuestInThisSegment(ulong netId) => _segment switch
    {
        "seg2_3p_safesync_act1" => netId == 3,
        "seg3_5p_act2" => netId == 4 || netId == 5,
        "seg5_5p_restore_victory" => netId == 4,
        _ => false
    };

    private static async Task ClaimCatchUpRewardsAsync(NRewardsScreen screen, RewardsSet rewardsSet, Player me)
    {
        try
        {
            int beforeGold = me.Gold;
            int beforeDeck = me.Deck.Cards.Count;
            int beforeRelics = me.Relics.Count;

            var gold = rewardsSet.Rewards.OfType<GoldReward>().FirstOrDefault();
            if (gold != null)
            {
                bool gOk = await RunManager.Instance.RewardsSetSynchronizer.SelectLocalReward(gold);
                Require(gOk && me.Gold > beforeGold, $"Catch-up Gold claim failed in {_segment} peer={me.NetId} (ok={gOk}, {beforeGold}->{me.Gold})");
            }

            // Claim 1 CardReward (driving NCardRewardSelectionScreen)
            var cardReward = rewardsSet.Rewards.OfType<CardReward>().FirstOrDefault();
            if (cardReward != null)
            {
                var cardTask = RunManager.Instance.RewardsSetSynchronizer.SelectLocalReward(cardReward);
                for (int i = 0; i < 40 && !cardTask.IsCompleted; i++)
                {
                    await Task.Delay(50);
                    if (NOverlayStack.Instance?.Peek() is { } top && top.GetType().Name == "NCardRewardSelectionScreen")
                    {
                        var tcs = AccessTools.Field(top.GetType(), "_completionSource")?.GetValue(top) as TaskCompletionSource<int?>;
                        if (tcs != null && !tcs.Task.IsCompleted)
                        {
                            tcs.TrySetResult(0);
                            break;
                        }
                    }
                }
                bool cOk = await cardTask;
                Require(cOk && me.Deck.Cards.Count > beforeDeck, $"Catch-up Card claim failed in {_segment} peer={me.NetId} (ok={cOk}, deck {beforeDeck}->{me.Deck.Cards.Count})");
            }

            // Claim 1 non-interactive RelicReward if present
            var relicReward = rewardsSet.Rewards.OfType<RelicReward>()
                .FirstOrDefault(r => r.Relic != null && !r.Relic.HasUponPickupEffect);
            if (relicReward != null)
            {
                bool rOk = await RunManager.Instance.RewardsSetSynchronizer.SelectLocalReward(relicReward);
                Require(rOk && me.Relics.Count > beforeRelics, $"Catch-up Relic claim failed in {_segment} peer={me.NetId} (ok={rOk}, relics {beforeRelics}->{me.Relics.Count})");
            }

            // Claim 1 PotionReward if present
            var potionReward = rewardsSet.Rewards.OfType<PotionReward>().FirstOrDefault();
            if (potionReward != null)
                await RunManager.Instance.RewardsSetSynchronizer.SelectLocalReward(potionReward);

            if (!RunManager.Instance.RewardsSetSynchronizer.IsRewardsSetCompleted(rewardsSet))
                RunManager.Instance.RewardsSetSynchronizer.SkipLocalRewardsSet();
            if (GodotObject.IsInstanceValid(screen) && NOverlayStack.Instance?.Peek() == screen)
                NOverlayStack.Instance.Remove(screen);

            Log.Info($"[MrjStress] CATCHUP_CLAIMED segment={_segment} peer={me.NetId} totalRewards={rewardsSet.Rewards.Count} goldDelta={me.Gold - beforeGold} deckDelta={me.Deck.Cards.Count - beforeDeck} relicDelta={me.Relics.Count - beforeRelics}");
            _catchUpClaimDone = true;
        }
        catch (Exception ex)
        {
            Fail($"ClaimCatchUpRewardsAsync failed in {_segment} peer={me.NetId}: {ex}");
        }
    }

    private static bool TryCompleteSegmentCheckpoint(RunState state, Player me)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;
        if (RunManager.Instance.IsChangingRooms)
            return false;
        if (NOverlayStack.Instance?.Peek() != null)
            return false;
        if (state.CurrentRoom == null || state.CurrentRoom.RoomType == RoomType.Boss || state.CurrentRoom.RoomType == RoomType.Map)
            return false;
        if (state.CurrentRoom is CombatRoom combatRoom && !combatRoom.IsPreFinished)
            return false;

        bool targetReached = _segment switch
        {
            "seg1_2p_act1" => state.CurrentActIndex == 0 && state.TotalFloor >= 3,
            "seg2_3p_safesync_act1" => state.CurrentActIndex >= 1,
            "seg3_5p_act2" => state.CurrentActIndex >= 2,
            "seg4_4p_stash_act3" => state.CurrentActIndex >= 2 && state.TotalFloor >= _initialFloor + 2,
            _ => false
        };
        if (!targetReached)
            return false;

        // Wait until room is finished (map open or non-combat room done) so the save is NOT at combat start
        if (state.CurrentRoom is EventRoom evRoom && !evRoom.LocalMutableEvent.IsFinished)
            return false;
        if (state.CurrentRoom is RestSiteRoom && NRestSiteRoom.Instance?.ProceedButton?.IsEnabled != true && NMapScreen.Instance?.IsOpen != true)
            return false;

        // Only Host (peer 1) decides segment checkpoint completion after verifying the clean on-disk save;
        // clients stay active so they never stop voting before Host finishes saving!
        if (me.NetId != 1)
            return false;

        var saved = SaveManager.Instance.LoadAndCanonicalizeMultiplayerRunSave(1);
        if (saved.SaveData == null || saved.SaveData.Players.Count != _expectedPlayers)
            return false;
        if (saved.SaveData.CurrentActIndex < state.CurrentActIndex)
            return false;
        var isCombatStart = (bool)AccessTools.Method(typeof(Entry).Assembly.GetType("MidRunJoin.Candidate")!, "IsCombatStartSave")!
            .Invoke(null, [saved.SaveData])!;
        if (isCombatStart)
            return false;

        Log.Info($"[MrjStress] SEGMENT_PASS segment={_segment} peer={me.NetId} players={state.Players.Count} act={state.CurrentActIndex + 1} floor={state.TotalFloor} room={state.CurrentRoom.RoomType}");
        _done = true;
        return true;
    }

    private static void VerifyCombatScaling(RunState state, CombatState cs, Player me)
    {
        Require(state.Players.Count == _expectedPlayers,
            $"[{_segment}] Expected {_expectedPlayers} players, got {state.Players.Count}");
        Require(cs.Players.Count == _expectedPlayers,
            $"[{_segment}] Expected {_expectedPlayers} combat players, got {cs.Players.Count}");

        foreach (var enemy in cs.Enemies)
        {
            int baseHp = enemy.MonsterMaxHpBeforeModification ?? 0;
            if (baseHp <= 0) continue;
            int expectedScaled = (int)Creature.ScaleHpForMultiplayer(baseHp, cs.Encounter, _expectedPlayers, state.CurrentActIndex);
            Require(enemy.MaxHp == expectedScaled,
                $"[{_segment}] Enemy {enemy.Name} MaxHp={enemy.MaxHp} != expected {_expectedPlayers}P HP {expectedScaled}");
        }
        if (_segment == "seg2_3p_safesync_act1")
        {
            var g3 = state.Players.First(p => p.NetId == 3);
            Log.Info($"[MrjStress] GUEST3_STATE peer={me.NetId} gold={g3.Gold} deck={g3.Deck.Cards.Count} relics={g3.Relics.Count} potions={g3.Potions.Count()}");
        }
        Log.Info($"[MrjStress] SCALING_OK segment={_segment} peer={me.NetId} players={_expectedPlayers} act={state.CurrentActIndex + 1} floor={state.TotalFloor}");
    }

    private static bool HandleOverlay(IOverlayScreen topOverlay, RunState state, Player me)
    {
        if (topOverlay.GetType().Name == "NCrystalSphereScreen")
        {
            if (NMapScreen.Instance?.IsOpen == true)
            {
                NOverlayStack.Instance?.Remove(topOverlay);
                return true;
            }
        }

        if (topOverlay is NRewardsScreen rewardsScreen)
        {
            if (state.CurrentRoom?.RoomType == RoomType.Boss)
            {
                var bossKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
                if (_lastBossActReadyKey != bossKey)
                {
                    _lastBossActReadyKey = bossKey;
                    Log.Info($"[MrjStress] BOSS_ACT_READY peer={me.NetId} act={state.CurrentActIndex + 1} floor={state.TotalFloor}");
                    RunManager.Instance.ActChangeSynchronizer.SetLocalPlayerReady();
                }
                return true;
            }

            bool isTerminal = (bool)AccessTools.Field(typeof(NRewardsScreen), "_isTerminal").GetValue(rewardsScreen)!;
            if (isTerminal)
            {
                if (NMapScreen.Instance?.IsOpen == true)
                    return false;
                RunManager.Instance.ProceedFromTerminalRewardsScreen();
            }
            else
            {
                RunManager.Instance.RewardsSetSynchronizer.SkipLocalRewardsSet();
                NOverlayStack.Instance?.Remove(rewardsScreen);
            }
            return true;
        }

        if (topOverlay is NCardRewardSelectionScreen cardReward)
        {
            var holders = UiHelper.FindAll<NCardHolder>(cardReward);
            if (holders.Count > 0)
            {
                var pick = holders[_rng.Next(holders.Count)];
                pick.EmitSignal(NCardHolder.SignalName.Pressed, pick);
                return true;
            }
        }

        if (topOverlay is NChooseACardSelectionScreen chooseCard)
        {
            var holders = UiHelper.FindAll<NCardHolder>(chooseCard);
            if (holders.Count > 0)
            {
                var pick = holders[_rng.Next(holders.Count)];
                pick.EmitSignal(NCardHolder.SignalName.Pressed, pick);
                return true;
            }
        }

        if (topOverlay is NChooseARelicSelection chooseRelic)
        {
            var clickables = UiHelper.FindAll<NClickableControl>(chooseRelic).Where(c => c.Visible && c.IsEnabled).ToList();
            if (clickables.Count > 0)
            {
                ClickControl(clickables[_rng.Next(clickables.Count)]);
                return true;
            }
        }

        if (topOverlay is Control ctrl)
        {
            var previewContainer = ctrl.GetNodeOrNull<Control>("%PreviewContainer");
            if (previewContainer?.Visible == true)
            {
                var previewConfirm = previewContainer.GetNodeOrNull<NConfirmButton>("%PreviewConfirm");
                if (previewConfirm != null && previewConfirm.IsEnabled)
                {
                    ClickControl(previewConfirm);
                    return true;
                }
            }

            var confirms = UiHelper.FindAll<NConfirmButton>(ctrl).Where(b => b.Visible && b.IsEnabled).ToList();
            if (confirms.Count > 0)
            {
                ClickControl(confirms[0]);
                return true;
            }

            var gridHolders = UiHelper.FindAll<NGridCardHolder>(ctrl).Where(h => h.Visible).ToList();
            if (gridHolders.Count > 0)
            {
                var pick = gridHolders[_rng.Next(gridHolders.Count)];
                var grid = UiHelper.FindFirst<NCardGrid>(ctrl);
                if (grid != null && topOverlay is NSimpleCardSelectScreen)
                    grid.EmitSignal(NCardGrid.SignalName.HolderPressed, pick);
                else
                    pick.EmitSignal(NCardHolder.SignalName.Pressed, pick);
                return true;
            }

            var anyHolders = UiHelper.FindAll<NCardHolder>(ctrl).Where(h => h.Visible).ToList();
            if (anyHolders.Count > 0)
            {
                var pick = anyHolders[_rng.Next(anyHolders.Count)];
                pick.EmitSignal(NCardHolder.SignalName.Pressed, pick);
                return true;
            }

            var proceedBtns = UiHelper.FindAll<NProceedButton>(ctrl).Where(b => b.Visible && b.IsEnabled).ToList();
            if (proceedBtns.Count > 0)
            {
                ClickControl(proceedBtns[0]);
                return true;
            }
        }

        return false;
    }

    private static void HandleCombat(RunState state, CombatState cs, Player me)
    {
        var hand = NCombatRoom.Instance?.Ui?.Hand;
        if (hand != null && hand.IsInCardSelection)
        {
            var confirmBtn = AccessTools.Field(typeof(NPlayerHand), "_selectModeConfirmButton")?.GetValue(hand) as NConfirmButton;
            if (confirmBtn != null && confirmBtn.IsEnabled)
            {
                ClickControl(confirmBtn);
                return;
            }
            var holders = UiHelper.FindAll<NHandCardHolder>(hand).Where(h => h.Visible).ToList();
            if (holders.Count > 0)
            {
                var pick = holders[_rng.Next(holders.Count)];
                pick.EmitSignal(NCardHolder.SignalName.Pressed, pick);
                return;
            }
            return;
        }

        if (!IsLocalPlayPhase(me))
            return;

        // Host victory assist: play Turn 1 normally so real multiplayer combat actions & checksums are exercised,
        // then clear remaining enemies on Round >= 2 (or if anyone drops below 60% HP) to keep full-run time fast.
        // Non-host peers hold off on enqueueing new cards once victory assist triggers so PlayCardAction never
        // races with Host's DevConsole 'kill all' ending combat mid-flight across peers.
        bool shouldAssist = cs.RoundNumber >= 2
            || state.Players.Any(p => !p.Creature.IsAlive || p.Creature.CurrentHp * 100 <= p.Creature.MaxHp * 60);
        if (shouldAssist)
        {
            if (me.NetId == 1 && !RunManager.Instance.ActionExecutor.IsRunning && RunManager.Instance.ActionQueueSet.IsEmpty)
            {
                var combatKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}_R{cs.RoundNumber}";
                if (_lastKilledCombatKey != combatKey || _elapsedSeconds - _lastKillSentTime >= 2.5)
                {
                    _lastKilledCombatKey = combatKey;
                    _lastKillSentTime = _elapsedSeconds;
                    Log.Info($"[MrjStress] VICTORY_ASSIST_KILL_ALL act={state.CurrentActIndex + 1} floor={state.TotalFloor} round={cs.RoundNumber}");
                    RunConsoleCommand("kill all");
                }
            }
            return;
        }

        int turnKey = state.TotalFloor * 1000 + cs.RoundNumber;
        if (turnKey != _lastTurnPlayedKey)
        {
            _lastTurnPlayedKey = turnKey;
            _cardsPlayedThisTurn = 0;
        }

        bool hasHittableEnemy = cs.HittableEnemies.Any();
        var playable = PileType.Hand.GetPile(me).Cards
            .Where(c => c.CanPlay() && (hasHittableEnemy || c.TargetType != TargetType.AnyEnemy))
            .ToList();
        if (playable.Count > 0 && _cardsPlayedThisTurn < 3)
        {
            var card = playable[_rng.Next(playable.Count)];
            Creature? target = null;
            if (card.TargetType == TargetType.AnyEnemy)
            {
                var enemies = cs.HittableEnemies.ToList();
                target = enemies[_rng.Next(enemies.Count)];
            }
            else if (card.TargetType == TargetType.AnyAlly)
            {
                var allies = cs.Allies.Where(a => a.IsAlive).ToList();
                if (allies.Count > 0) target = allies[_rng.Next(allies.Count)];
            }
            _cardsPlayedThisTurn++;
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card, target));
            return;
        }

        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, cs.RoundNumber));
    }

    private static bool HandleEventRoom(RunState state, Player me)
    {
        if (NMapScreen.Instance?.IsOpen == true && state.CurrentRoom?.IsVictoryRoom != true)
            return false;
        if (NEventRoom.Instance == null)
            return true;
        var evSync = RunManager.Instance.EventSynchronizer;
        EventModel? ev;
        try { ev = evSync.GetLocalEvent(); } catch { return false; }
        if (ev == null) return false;
        if (ev.IsFinished)
            return state.CurrentRoom?.IsVictoryRoom == true;

        var options = ev.CurrentOptions;
        if (options == null || options.Count == 0) return false;

        var unlocked = new List<int>();
        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsLocked) unlocked.Add(i);
        }
        if (unlocked.Count == 0) return false;

        int choiceKey = HashCode.Combine(state.TotalFloor, options.Count, options[0].TextKey);
        if (_eventChoiceCooldownKey == choiceKey && _elapsedSeconds - _lastProgressTime < 3)
            return true;

        _eventChoiceCooldownKey = choiceKey;
        int pick = unlocked[_rng.Next(unlocked.Count)];
        evSync.ChooseLocalOption(pick);
        return true;
    }

    private static bool HandleTreasureRoom(RunState state, Player me)
    {
        var ts = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var relics = ts.CurrentRelics;
        if (relics == null || relics.Count == 0) return false;

        var floorKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        if (_lastTreasureFloorKey == floorKey)
            return true;

        _lastTreasureFloorKey = floorKey;
        ts.PickRelicLocally(_rng.Next(relics.Count));
        return true;
    }

    private static bool HandleRestSiteRoom(RunState state, Player me)
    {
        var floorKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        var rs = RunManager.Instance.RestSiteSynchronizer;
        var opts = rs.GetLocalOptions();

        if (_lastRestFloorKey != floorKey && opts != null && opts.Count > 0)
        {
            var enabled = new List<int>();
            for (int i = 0; i < opts.Count; i++)
            {
                if (opts[i].IsEnabled) enabled.Add(i);
            }
            if (enabled.Count > 0)
            {
                _lastRestFloorKey = floorKey;
                if (me.NetId == 5 && state.Players.Count >= 5)
                {
                    _restSite5PVerified = true;
                    Log.Info($"[MrjStress] REST_SITE_5P_OK peer=5 floor={state.TotalFloor} options={opts.Count} enabled={enabled.Count}");
                }
                int pick = enabled.Contains(0) ? 0 : enabled[0];
                TaskHelper.RunSafely(rs.ChooseLocalOption(pick));
                return true;
            }
        }

        if (NRestSiteRoom.Instance != null && NRestSiteRoom.Instance.ProceedButton?.IsEnabled != true && _elapsedSeconds - _lastProgressTime < 5)
            return true;

        return false;
    }

    private static bool HandleShopRoom(RunState state, Player me)
    {
        var floorKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}";
        if (_lastShopFloorKey == floorKey) return false;
        var room = NMerchantRoom.Instance;
        if (room == null) return false;

        if (!_shopOpened)
        {
            _shopOpened = true;
            room.OpenInventory();
            return true;
        }
        _lastShopFloorKey = floorKey;
        var back = UiHelper.FindFirst<NBackButton>(room);
        if (back != null && back.IsEnabled) ClickControl(back);
        return true;
    }

    private static bool TryVoteNextMapNode(RunState state, Player me)
    {
        if (state.CurrentRoom == null) return false;
        var mapSync = RunManager.Instance.MapSelectionSynchronizer;
        if (mapSync.GetVote(me) != null) return false;

        var candidates = new List<MapPoint>();
        if (state.CurrentMapCoord == null)
        {
            var startPts = state.Map.StartingMapPoint?.Children;
            if (startPts != null) candidates.AddRange(startPts);
        }
        else if (state.CurrentMapPoint?.Children != null)
        {
            candidates.AddRange(state.CurrentMapPoint.Children);
        }
        if (candidates.Count == 0) return false;

        // Deterministic node choice (all peers pick the same node so voting completes immediately!)
        // In 5P Act 2, prefer RestSite if we haven't verified 5th-player RestSite yet!
        MapPoint? chosen = null;
        if (_segment == "seg3_5p_act2" && !_restSite5PVerified)
            chosen = candidates.FirstOrDefault(p => p.PointType == MapPointType.RestSite);
        chosen ??= candidates.OrderBy(p => p.coord.col).ThenBy(p => p.coord.row).First();

        var voteKey = $"A{state.CurrentActIndex}_F{state.TotalFloor}_{chosen.coord.row}_{chosen.coord.col}";
        if (_lastMapVoteKey == voteKey && _elapsedSeconds - _lastProgressTime < 4) return false;
        _lastMapVoteKey = voteKey;

        if (NMapScreen.Instance != null && !NMapScreen.Instance.IsOpen)
            NMapScreen.Instance.Open();

        Log.Info($"[MrjStress] MAP_VOTE peer={me.NetId} act={state.CurrentActIndex + 1} floor={state.TotalFloor} target=({chosen.coord.col},{chosen.coord.row}) type={chosen.PointType}");
        var vote = new MapVote
        {
            coord = chosen.coord,
            mapGenerationCount = mapSync.MapGenerationCount
        };
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new VoteForMapCoordAction(me, state.MapLocation, vote));
        return true;
    }

    private static bool IsLocalPlayPhase(Player me)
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

    private static void ConfigureFastHeadless()
    {
        try
        {
            SaveManager.Instance.SetFtuesEnabled(false);
            SaveManager.Instance.PrefsSave.FastMode = FastModeType.Instant;
        }
        catch { }
    }

    private static void ClickControl(NClickableControl ctrl)
    {
        ctrl.EmitSignal(NClickableControl.SignalName.Released, ctrl);
    }

    private static void RunConsoleCommand(string cmd)
    {
        var devConsole = AccessTools.Field(typeof(NDevConsole), "_devConsole")?.GetValue(NDevConsole.Instance) as DevConsole;
        devConsole?.ProcessCommand(cmd);
    }

    private static void Require(bool cond, string msg)
    {
        if (!cond) Fail(msg);
    }

    private static void Fail(string msg)
    {
        _done = true;
        Log.Error($"[MrjStress] FAIL: {msg}");
    }
}
