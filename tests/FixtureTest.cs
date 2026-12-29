using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MidRunJoin;
using MidRunJoin.CatchUp;

namespace MidRunJoinSmoke;

[ModInitializer(nameof(Init)), HarmonyPatch]
public static class FixtureTest
{
    private static bool lobbyChecked;
    private static int checkCount;
    private static string expectedGuest3Char = "";
    private static string expectedGuest4Char = "";

    public static void Init()
    {
        if (CommandLineHelper.HasArg("midrunjoin-smoke") && CommandLineHelper.HasArg("fastmp"))
            new Harmony("xinmo.MidRunJoin.Smoke").CreateClassProcessor(typeof(FixtureTest)).Patch();
        if (CommandLineHelper.HasArg("midrunjoin-e2e"))
            E2ETest.Init();
            FullRunStressTest.Init();
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NMainMenu), "CheckCommandLineArgs")]
    private static bool OpenFixture(NMainMenu __instance)
    {
        try
        {
            var menu = (NMultiplayerSubmenu)AccessTools.Method(typeof(NMainMenu), "OpenMultiplayerSubmenu")
                .Invoke(__instance, null)!;
            var checkpoint = CreateMapCheckpoint([1, 2], ascension: 0, hostGoldPerFloor: [45, 75]);

            CheckRejectionAndAllSaveStatesMatrix(checkpoint);
            CheckPlayerRemovalAndCombinedEdit(checkpoint);
            CheckMultiGuestAndAllCharacters();
            CheckCatchUpFlowsAndRegistry(checkpoint);
            CheckAscensionScaling();
            CheckZeroImpactAndDeterminism(checkpoint);
            if (AccessTools.Field(typeof(NMultiplayerSubmenu), "_loadButton")?.GetValue(menu) != null)
            {
                CheckMultiGuestDialogAndSelection(menu, checkpoint);
            }
            else
            {
                // On mainline v0.111.1, OpenMultiplayerSubmenu adds NMultiplayerSubmenu via AddChildSafely (deferred).
                menu.Ready += () => Callable.From(() =>
                {
                    try
                    {
                        CheckMultiGuestDialogAndSelection(menu, checkpoint);
                    }
                    catch (Exception deferredEx)
                    {
                        Log.Error($"[MidRunJoinSmoke] FAIL: {deferredEx}");
                        __instance.GetTree().Quit(1);
                    }
                }).CallDeferred();
            }
        }
        catch (Exception e)
        {
            Log.Error($"[MidRunJoinSmoke] FAIL: {e}");
            __instance.GetTree().Quit(1);
        }
        return false;
    }

    private static MethodInfo GetPrepareMulti() =>
        AccessTools.Method(AccessTools.TypeByName("MidRunJoin.Candidate"), "Prepare",
            [typeof(SerializableRun), typeof(IReadOnlyList<GuestSpec>), typeof(IReadOnlyCollection<ulong>), typeof(string)])!;

    private static SerializableRun InvokePrepare(SerializableRun run, IReadOnlyList<GuestSpec> guests, IReadOnlyCollection<ulong>? removedIds = null, string? flowId = null)
    {
        try
        {
            return (SerializableRun)GetPrepareMulti().Invoke(null, [run, guests, removedIds, flowId])!;
        }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            throw tie.InnerException;
        }
    }

    private static SerializableRun InvokePrepare(SerializableRun run, params GuestSpec[] guests) =>
        InvokePrepare(run, (IReadOnlyList<GuestSpec>)guests, null, null);

    private static SerializableRun CloneRun(SerializableRun run)
    {
        var type = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        return System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(run, type), type)!;
    }

    private static void ExpectInvalidOp(Action action, string caseName)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            checkCount++;
            return;
        }
        throw new InvalidOperationException($"Expected InvalidOperationException for case: {caseName}");
    }

    private static void CheckRejectionAndAllSaveStatesMatrix(SerializableRun validMapCp)
    {
        var ironclad = ModelDb.Character<Ironclad>();

        // 1. Daily run still rejected (leaderboard integrity)
        var nonStd = CloneRun(validMapCp);
        nonStd.GameMode = GameMode.Daily;
        ExpectInvalidOp(() => InvokePrepare(nonStd, new GuestSpec(3, ironclad)), "GameMode == Daily");

        // 2. Custom game flag (when present in this game build) is now ACCEPTED
        var isCustomProp = AccessTools.Property(typeof(SerializableRun), "IsCustomGame");
        if (isCustomProp != null)
        {
            var custom = CloneRun(validMapCp);
            isCustomProp.SetValue(custom, true);
            var customCand = InvokePrepare(custom, new GuestSpec(3, ironclad));
            Require(customCand.Players.Count == 3 && (bool)isCustomProp.GetValue(customCand)!, "Custom game save should be accepted");
        }

        // 3. DailyTime present still rejected
        var daily = CloneRun(validMapCp);
        daily.DailyTime = DateTimeOffset.UtcNow;
        ExpectInvalidOp(() => InvokePrepare(daily, new GuestSpec(3, ironclad)), "DailyTime.HasValue");

        // 4. Modifiers present (e.g. gameplay mods / custom rules) are now ACCEPTED
        var firstMod = ModelDb.GoodModifiers.FirstOrDefault();
        if (firstMod != null)
        {
            var modded = CloneRun(validMapCp);
            modded.Modifiers.Add(firstMod.ToMutable().ToSerializable());
            var moddedCand = InvokePrepare(modded, new GuestSpec(3, ironclad));
            Require(moddedCand.Players.Count == 3 && moddedCand.Modifiers.Count == 1, "Modded/modifier save should be accepted");
        }

        // 5. Neither adding nor removing anyone
        ExpectInvalidOp(() => InvokePrepare(validMapCp), "No changes");

        // 6. Zero players in checkpoint
        var zero = CloneRun(validMapCp);
        zero.Players.Clear();
        ExpectInvalidOp(() => InvokePrepare(zero, new GuestSpec(3, ironclad)), "Players.Count == 0");

        // 7. Duplicate existing player IDs & duplicate within guests & zero ID
        ExpectInvalidOp(() => InvokePrepare(validMapCp, new GuestSpec(1, ironclad)), "Duplicate seat 1");
        ExpectInvalidOp(() => InvokePrepare(validMapCp, new GuestSpec(2, ironclad)), "Duplicate seat 2");
        ExpectInvalidOp(() => InvokePrepare(validMapCp, new GuestSpec(3, ironclad), new GuestSpec(3, ironclad)), "Duplicate within guests");
        ExpectInvalidOp(() => InvokePrepare(validMapCp, new GuestSpec(0, ironclad)), "GuestId == 0");

        // 8. Save states: combat-start (PreFinishedRoom == null on Monster/Elite/Boss) allows No Catch-Up
        //    but MUST block catch-up rewards to prevent mid-combat multiplayer desync; act-start & pre-finished allow catch-up.
        var midCombat = CloneRun(validMapCp);
        midCombat.PreFinishedRoom = null;
        Require(midCombat.VisitedMapCoords.Count > 0, "midCombat should have visited coords");
        var midCombatCand = InvokePrepare(midCombat, new GuestSpec(3, ironclad));
        Require(midCombatCand.Players.Count == 3, "Mid-combat save with No Catch-Up should be accepted");
        ExpectInvalidOp(() => InvokePrepare(midCombat, [new GuestSpec(3, ironclad)], null, HistoryBellCatchUpFlow.FlowId),
            "Combat-start save with catch-up rewards must be blocked");

        var actStart = CloneRun(validMapCp);
        actStart.PreFinishedRoom = null;
        actStart.VisitedMapCoords.Clear();
        var actStartCand = InvokePrepare(actStart, [new GuestSpec(3, ironclad)], null, HistoryBellCatchUpFlow.FlowId);
        Require(actStartCand.Players.Count == 3, "Act-start map save with catch-up should be accepted");

        // 8b. Unresolved Unknown (?) node at room-entry save (VisitedMapCoords ahead of MapPointHistory):
        //     Must accurately predict Monster/Elite rolls as combat-start (blocking catch-up) while allowing
        //     Event rolls and non-combat Shop nodes even if the previous floor in MapPointHistory was Monster!
        var savedMap = validMapCp.Acts[0].SavedMap!;
        var unknownPt = savedMap.Points.FirstOrDefault(p => p.PointType == MapPointType.Unknown);
        if (unknownPt != null)
        {
            var priorUnknownHistory = new MapPointHistoryEntry
            {
                MapPointType = MapPointType.Unknown,
                Rooms = [new MapPointRoomHistoryEntry { RoomType = RoomType.Event }],
                PlayerStats = validMapCp.Players.Select(p => new PlayerMapPointHistoryEntry { PlayerId = p.NetId, MaxHp = p.MaxHp, CurrentHp = p.CurrentHp }).ToList()
            };

            var unknownMonster = CloneRun(validMapCp);
            unknownMonster.PreFinishedRoom = null;
            // Include 3 prior Unknown rooms in history so STS2's first-run (NumberOfRuns==0) scripted
            // first-3-'?' tutorial sequence (Event, Event, Monster) falls through to normal odds rolling.
            for (int u = 0; u < 3; u++)
            {
                unknownMonster.MapPointHistory[0].Add(priorUnknownHistory);
                unknownMonster.VisitedMapCoords.Add(unknownPt.Coord);
            }
            // Add the 4th (unresolved, room-entry) Unknown coord without a corresponding MapPointHistory entry
            unknownMonster.VisitedMapCoords.Add(unknownPt.Coord);
            var tmpMonsterState = RunState.FromSerializable(unknownMonster);
            tmpMonsterState.Odds.UnknownMapPoint.MonsterOdds = 1f;
            tmpMonsterState.Odds.UnknownMapPoint.EliteOdds = 0f;
            tmpMonsterState.Odds.UnknownMapPoint.TreasureOdds = 0f;
            tmpMonsterState.Odds.UnknownMapPoint.ShopOdds = 0f;
            unknownMonster.SerializableOdds = tmpMonsterState.Odds.ToSerializable();
            ExpectInvalidOp(() => InvokePrepare(unknownMonster, [new GuestSpec(3, ironclad)], null, HistoryBellCatchUpFlow.FlowId),
                "Unresolved Unknown (?) node rolling Monster must block catch-up");

            var unknownEvent = CloneRun(unknownMonster);
            var tmpEventState = RunState.FromSerializable(unknownEvent);
            tmpEventState.Odds.UnknownMapPoint.MonsterOdds = 0f;
            tmpEventState.Odds.UnknownMapPoint.EliteOdds = 0f;
            tmpEventState.Odds.UnknownMapPoint.TreasureOdds = 0f;
            tmpEventState.Odds.UnknownMapPoint.ShopOdds = 0f;
            unknownEvent.SerializableOdds = tmpEventState.Odds.ToSerializable();
            var unknownEventCand = InvokePrepare(unknownEvent, [new GuestSpec(3, ironclad)], null, HistoryBellCatchUpFlow.FlowId);
            Require(unknownEventCand.Players.Count == 3, "Unresolved Unknown (?) node rolling Event should allow catch-up");
        }

        var shopPt = savedMap.Points.FirstOrDefault(p => p.PointType == MapPointType.Shop);
        if (shopPt != null)
        {
            var shopAfterMonster = CloneRun(validMapCp);
            shopAfterMonster.PreFinishedRoom = null;
            shopAfterMonster.VisitedMapCoords.Add(shopPt.Coord);
            var shopCand = InvokePrepare(shopAfterMonster, [new GuestSpec(3, ironclad)], null, HistoryBellCatchUpFlow.FlowId);
            Require(shopCand.Players.Count == 3, "Shop room-entry save after previous Monster floor should allow catch-up");
        }

        Log.Info($"[MidRunJoinSmoke] PASS: RejectionAndAllSaveStatesMatrix ({checkCount} checks)");
    }

    private static void CheckPlayerRemovalAndCombinedEdit(SerializableRun cp2)
    {
        var silent = ModelDb.Character<Silent>();
        var cp3 = CreateMapCheckpoint([1, 2, 3], ascension: 0);

        // Cannot remove host (seat 0)
        ExpectInvalidOp(() => InvokePrepare(cp3, [], [1UL]), "Removing host must be rejected");
        // Cannot remove non-existent player
        ExpectInvalidOp(() => InvokePrepare(cp3, [], [99UL]), "Removing unknown player must be rejected");

        // Pure removal: 3P -> 2P (remove player 2)
        string before3 = JsonSerializationUtility.ToJson(cp3);
        var removed2 = InvokePrepare(cp3, [], [2UL]);
        Require(before3 == JsonSerializationUtility.ToJson(cp3), "Removal mutated original checkpoint");
        Require(removed2.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 3 }), "3P->2P seat order mismatch");

        // Pure removal: 3P -> 1P (remove players 2 and 3)
        var removed23 = InvokePrepare(cp3, [], [2UL, 3UL]);
        Require(removed23.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1 }), "3P->1P seat order mismatch");

        // Combined edit: remove player 2 AND add player 4 (Silent) simultaneously
        var swapped = InvokePrepare(cp3, [new GuestSpec(4, silent)], [2UL]);
        var restored = RunState.FromSerializable(swapped);
        Require(restored.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 3, 4 }), "Combined remove+add seat order mismatch");
        Require(restored.Players[2].Character.Id == silent.Id, "Combined add guest char mismatch");

        Log.Info($"[MidRunJoinSmoke] PASS: PlayerRemoval & CombinedEdit ({checkCount} checks)");
    }

    private static void CheckMultiGuestAndAllCharacters()
    {
        var allChars = ModelDb.AllCharacters.ToArray();
        Require(allChars.Length >= 3, $"Expected >=3 characters, got {allChars.Length}");

        // 1P -> +3 guests (4P total, 3 distinct characters!)
        var cp1 = CreateMapCheckpoint([1], ascension: 0);
        var cand1To4 = InvokePrepare(cp1,
            new GuestSpec(2, allChars[0]),
            new GuestSpec(3, allChars[1]),
            new GuestSpec(4, allChars[2]));
        var restored1To4 = RunState.FromSerializable(cand1To4);
        Require(restored1To4.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 2, 3, 4 }), "1P->4P seat order");
        Require(restored1To4.Players[1].Character.Id == allChars[0].Id, "1P->4P guest 2 char");
        Require(restored1To4.Players[2].Character.Id == allChars[1].Id, "1P->4P guest 3 char");
        Require(restored1To4.Players[3].Character.Id == allChars[2].Id, "1P->4P guest 4 char");

        // 2P -> +2 guests (4P total)
        var cp2 = CreateMapCheckpoint([1, 2], ascension: 0);
        var cand2To4 = InvokePrepare(cp2, new GuestSpec(3, allChars[1]), new GuestSpec(4, allChars[2]));
        Require(cand2To4.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 2, 3, 4 }), "2P->4P seat order");

        // Limit-agnostic multi-guest expansion: 4P -> 6P and 2P -> 8P work without any hardcoded player cap
        var cp4 = CreateMapCheckpoint([1, 2, 3, 4], ascension: 0);
        var cand4To6 = InvokePrepare(cp4, new GuestSpec(5, allChars[1]), new GuestSpec(6, allChars[2]));
        Require(cand4To6.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 2, 3, 4, 5, 6 }), "Limit-agnostic 4P->6P seat order");
        var cand2To8 = InvokePrepare(cp2,
            Enumerable.Range(3, 6).Select(i => new GuestSpec((ulong)i, allChars[i % allChars.Length])).ToArray());
        Require(cand2To8.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 2, 3, 4, 5, 6, 7, 8 }), "Limit-agnostic 2P->8P seat order");

        // Every character in ModelDb.AllCharacters
        var distinctRelics = new HashSet<string>();
        foreach (var ch in allChars)
        {
            var c1 = InvokePrepare(cp2, new GuestSpec(3, ch));
            var c2 = InvokePrepare(cp2, new GuestSpec(3, ch));
            Require(JsonSerializationUtility.ToJson(c1) == JsonSerializationUtility.ToJson(c2),
                $"Retry diverged for character {ch.Id.Entry}");

            var restored = RunState.FromSerializable(c1);
            var guest = restored.Players[2];
            Require(guest.Character.Id == ch.Id, $"Guest character mismatch: expected {ch.Id}, got {guest.Character.Id}");
            Require(guest.Deck.Cards.Count > 0, $"Guest {ch.Id.Entry} deck empty");
            Require(guest.Relics.Count > 0, $"Guest {ch.Id.Entry} relics empty");
            Require(guest.RelicGrabBag.IsPopulated, $"Guest {ch.Id.Entry} relic grab bag not populated");
            distinctRelics.Add(guest.Relics[0].Id.Entry);
        }
        Require(distinctRelics.Count >= 2, "Expected distinct starter relics across characters");
        Log.Info($"[MidRunJoinSmoke] PASS: MultiGuest (1P->4P, 2P->4P) & AllCharacters ({allChars.Length} chars, {checkCount} checks)");
    }

    private static void CheckCatchUpFlowsAndRegistry(SerializableRun checkpoint)
    {
        // Build a rich multi-room history with SPECIFIC Ancients (Neow + Darv + Orobas) AND uneven existing HP:
        // Peer 1: 40/80 (50%), Peer 2: 60/75 (80%) -> avg 65% -> new Silent (MaxHp=70) should spawn at 46/70!
        var rich = CloneRun(checkpoint);
        rich.Players[0].MaxHp = 80;
        rich.Players[0].CurrentHp = 40;
        rich.Players[1].MaxHp = 75;
        rich.Players[1].CurrentHp = 60;

        var tmpState = RunState.FromSerializable(CloneRun(checkpoint));
        var actHistory = new List<MapPointHistoryEntry>();
        MapPointHistoryEntry MakeEntry(MapPointType mpt, RoomType rt, ModelId? modelId = null)
        {
            var e = new MapPointHistoryEntry(mpt, tmpState);
            e.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = rt, ModelId = modelId });
            return e;
        }
        var neow = ModelDb.Event<Neow>();
        var darv = ModelDb.Event<Darv>();
        var orobas = ModelDb.Event<Orobas>();
        actHistory.Add(MakeEntry(MapPointType.Ancient, RoomType.Event, neow.Id));
        actHistory.Add(MakeEntry(MapPointType.Ancient, RoomType.Event, darv.Id));
        actHistory.Add(MakeEntry(MapPointType.Ancient, RoomType.Event, orobas.Id));
        actHistory.Add(MakeEntry(MapPointType.Monster, RoomType.Monster));
        actHistory.Add(MakeEntry(MapPointType.Monster, RoomType.Monster));
        actHistory.Add(MakeEntry(MapPointType.Elite, RoomType.Elite));
        actHistory.Add(MakeEntry(MapPointType.Boss, RoomType.Boss));
        actHistory.Add(MakeEntry(MapPointType.Unknown, RoomType.Event));
        actHistory.Add(MakeEntry(MapPointType.Unknown, RoomType.Event));
        actHistory.Add(MakeEntry(MapPointType.Shop, RoomType.Shop));
        actHistory.Add(MakeEntry(MapPointType.Treasure, RoomType.Treasure));
        actHistory.Add(MakeEntry(MapPointType.RestSite, RoomType.RestSite));
        actHistory.Add(MakeEntry(MapPointType.RestSite, RoomType.RestSite));
        actHistory.Add(MakeEntry(MapPointType.RestSite, RoomType.RestSite));
        rich.MapPointHistory = [actHistory];

        var cand = InvokePrepare(rich, [new GuestSpec(3, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId);
        var state1 = RunState.FromSerializable(CloneRun(cand));
        var state2 = RunState.FromSerializable(CloneRun(cand));
        var guest1 = state1.GetPlayer(3)!;
        var guest2 = state2.GetPlayer(3)!;

        // Verify HP percentage sync: avg(40/80, 60/75) = 65% of Silent MaxHp
        int expectedSyncedHp = CatchUpHealthFormula.ComputeSyncedCurrentHp([(40, 80), (60, 75)], guest1.Creature.MaxHp);
        Require(guest1.Creature.CurrentHp == expectedSyncedHp,
            $"Guest HP sync mismatch: expected {expectedSyncedHp}/{guest1.Creature.MaxHp}, got {guest1.Creature.CurrentHp}/{guest1.Creature.MaxHp}");

        // Verify marker travels inside starter relic FloorAddedToDeck and is consumed idempotently
        Require(CatchUpCoordinator.TryConsumeMarker(guest1, out string flowId) && flowId == HistoryBellCatchUpFlow.FlowId,
            $"Expected catch-up marker '{HistoryBellCatchUpFlow.FlowId}'");
        Require(!CatchUpCoordinator.TryConsumeMarker(guest1, out _), "Marker must only be consumed once");

        // Verify HistoryBellCatchUpFlow builds exact expected native Rewards
        var defaultFlow = CatchUpRegistry.Default;
        Require(defaultFlow.Id == HistoryBellCatchUpFlow.FlowId, $"Unexpected default flow: {defaultFlow.Id}");
        var rewards1 = defaultFlow.BuildRewards(state1, guest1);
        var rewards2 = defaultFlow.BuildRewards(state2, guest2);

        Require(rewards1.Count == rewards2.Count, "Bell rewards count diverged across peers");
        var goldRewards = rewards1.OfType<GoldReward>().ToList();
        Require(goldRewards.Count == 1, $"All gold must stack into 1 GoldReward, got {goldRewards.Count}");
        Require(rewards1.OfType<RelicReward>().Count() == 2, $"Expected 2 random RelicRewards (1 Elite + 1 Treasure), got {rewards1.OfType<RelicReward>().Count()}");

        var ancientChoices = rewards1.OfType<AncientRelicChoiceReward>().ToList();
        Require(ancientChoices.Count == 3, $"Expected 3 AncientRelicChoiceRewards (Neow, Darv, Orobas), got {ancientChoices.Count}");
        Require(ancientChoices[0].Ancient?.Id == neow.Id && ancientChoices[0].Candidates.Count == 3, "1st ancient choice must be 3 relics from Neow");
        Require(ancientChoices[1].Ancient?.Id == darv.Id && ancientChoices[1].Candidates.Count == 3, "2nd ancient choice must be 3 relics from Darv");
        Require(ancientChoices[2].Ancient?.Id == orobas.Id && ancientChoices[2].Candidates.Count == 3, "3rd ancient choice must be 3 relics from Orobas");

        // Verify every candidate belongs strictly to its corresponding Ancient's own AllPossibleOptions pool!
        var neowPoolIds = new HashSet<ModelId>(HistoryBellCatchUpFlow.GetRelicPoolForAncient(neow, state1, guest1, new()).Select(r => r.Id));
        var darvPoolIds = new HashSet<ModelId>(HistoryBellCatchUpFlow.GetRelicPoolForAncient(darv, state1, guest1, new()).Select(r => r.Id));
        var orobasPoolIds = new HashSet<ModelId>(HistoryBellCatchUpFlow.GetRelicPoolForAncient(orobas, state1, guest1, new()).Select(r => r.Id));
        Require(ancientChoices[0].Candidates.All(c => neowPoolIds.Contains(c.Id)), "Neow choice contained non-Neow relic");
        Require(ancientChoices[1].Candidates.All(c => darvPoolIds.Contains(c.Id)), "Darv choice contained non-Darv relic");
        Require(ancientChoices[2].Candidates.All(c => orobasPoolIds.Contains(c.Id)), "Orobas choice contained non-Orobas relic");

        // Verify all vanilla Ancients produce valid non-empty pools without throwing
        foreach (var anc in ModelDb.AllAncients)
        {
            var pool = HistoryBellCatchUpFlow.GetRelicPoolForAncient(anc, state1, guest1, new());
            Require(pool.Count > 0, $"Ancient {anc.Id.Entry} produced empty relic pool");
        }

        int upgradeCount = rewards1.Count(r => r.GetType().Name.Contains("CardUpgradeReward", StringComparison.Ordinal));
        Require(upgradeCount == 1, $"Expected 1 CardUpgradeReward (floor(3/2)), got {upgradeCount}");
        Require(rewards1.OfType<CardRemovalReward>().Count() == 1, $"Expected 1 CardRemovalReward (1 Boss), got {rewards1.OfType<CardRemovalReward>().Count()}");
        Require(rewards1.OfType<CardReward>().Count() == 4, $"Expected 4 CardRewards (2 Monster + 1 Elite + 1 Boss), got {rewards1.OfType<CardReward>().Count()}");

        // Verify native Hook.ModifyRewards integration: with Vintage modifier active, Monster combats
        // convert their CardRewards into RelicRewards automatically via STS2's own modifier hook!
        var vintageRun = CloneRun(rich);
        vintageRun.Modifiers.Add(ModelDb.Modifier<MegaCrit.Sts2.Core.Models.Modifiers.Vintage>().ToMutable().ToSerializable());
        vintageRun.Modifiers.Add(ModelDb.Modifier<MegaCrit.Sts2.Core.Models.Modifiers.AllStar>().ToMutable().ToSerializable());
        var vintageCand = InvokePrepare(vintageRun, [new GuestSpec(3, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId);
        var vintageState = RunState.FromSerializable(vintageCand);
        var vintageGuest = vintageState.GetPlayer(3)!;
        var vintageRewards = defaultFlow.BuildRewards(vintageState, vintageGuest);
        Require(vintageRewards.OfType<RelicReward>().Count() == 4,
            $"Vintage should convert 2 Monster CardRewards into RelicRewards (expected 4 RelicRewards total, got {vintageRewards.OfType<RelicReward>().Count()})");
        Require(vintageRewards.OfType<CardReward>().Count() == 2,
            $"Vintage should leave only Elite+Boss CardRewards (expected 2, got {vintageRewards.OfType<CardReward>().Count()})");

        // Verify per-player run-start modifier detection: AllStar is detected (GenerateNeowOption != null), Vintage is not
        var perPlayerMods = CatchUpCoordinator.CollectPerPlayerRunStartModifiers(vintageState, vintageGuest);
        Require(perPlayerMods.Count == 1 && perPlayerMods[0].Modifier is MegaCrit.Sts2.Core.Models.Modifiers.AllStar,
            $"Expected only AllStar as per-player startup modifier, got {perPlayerMods.Count}");

        // Verify split-path mod safety: divergent entries visited ONLY by non-host player 2 (host 1 absent)
        // must be ignored so catch-up strictly follows the host's route!
        var splitRun = CloneRun(rich);
        MapPointHistoryEntry MakeNonHostOnlyEntry(MapPointType mpt, RoomType rt, ModelId? modelId = null)
        {
            var e = new MapPointHistoryEntry { MapPointType = mpt };
            e.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = rt, ModelId = modelId });
            e.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 2 });
            return e;
        }
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.Monster, RoomType.Monster));
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.Elite, RoomType.Elite));
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.Boss, RoomType.Boss));
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.Treasure, RoomType.Treasure));
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.RestSite, RoomType.RestSite));
        splitRun.MapPointHistory[0].Add(MakeNonHostOnlyEntry(MapPointType.Ancient, RoomType.Event, neow.Id));

        var splitCand = InvokePrepare(splitRun, [new GuestSpec(3, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId);
        var splitState = RunState.FromSerializable(splitCand);
        var hostCounts = CatchUpHistoryScanner.Scan(state1);
        var splitCounts = CatchUpHistoryScanner.Scan(splitState);
        Require(splitCounts == hostCounts,
            $"Split-path scan diverged from host route: expected {hostCounts}, got {splitCounts}");
        Require(CatchUpHistoryScanner.GetVisitedCombatRooms(splitState).Count == CatchUpHistoryScanner.GetVisitedCombatRooms(state1).Count,
            "Split-path combat room list included non-host rooms");
        Require(CatchUpHistoryScanner.GetVisitedAncientIds(splitState).Count == CatchUpHistoryScanner.GetVisitedAncientIds(state1).Count,
            "Split-path ancient list included non-host ancients");

        // Verify live unfinished Ancient room (e.g. Act 2 start DARV, Act 1 start NEOW) is NOT double-compensated:
        // 1) Act 2 DARV live & unfinished -> only Act 1 NEOW is compensated (DARV excluded because guest picks live).
        var darvAct2Run = CloneRun(checkpoint);
        darvAct2Run.CurrentActIndex = 1;
        darvAct2Run.PreFinishedRoom = null;
        var act1ForDarv = new List<MapPointHistoryEntry>
        {
            MakeEntry(MapPointType.Ancient, RoomType.Event, neow.Id),
            MakeEntry(MapPointType.Monster, RoomType.Monster),
            MakeEntry(MapPointType.Boss, RoomType.Boss)
        };
        var act2ForDarv = new List<MapPointHistoryEntry>
        {
            MakeEntry(MapPointType.Ancient, RoomType.Event, darv.Id)
        };
        darvAct2Run.MapPointHistory = [act1ForDarv, act2ForDarv];
        var darvCand = InvokePrepare(darvAct2Run, [new GuestSpec(3, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId);
        var darvLiveState = RunState.FromSerializable(CloneRun(darvCand));
        var darvLiveGuest = darvLiveState.GetPlayer(3)!;
        var liveDarvRoom = new EventRoom(darv);
        darvLiveState.PushRoom(liveDarvRoom);
        var liveDarvCounts = CatchUpHistoryScanner.Scan(darvLiveState);
        var liveDarvIds = CatchUpHistoryScanner.GetVisitedAncientIds(darvLiveState);
        var liveDarvRewards = defaultFlow.BuildSafeSyncRewards(darvLiveState, darvLiveGuest, isRestored: false);
        var liveDarvAncients = liveDarvRewards.OfType<AncientRelicChoiceReward>().ToList();
        Require(liveDarvCounts.AncientRooms == 1, $"Act 2 unfinished DARV must count only Act 1 NEOW (1), got {liveDarvCounts.AncientRooms}");
        Require(liveDarvIds.Count == 1 && liveDarvIds[0] == neow.Id,
            $"Act 2 unfinished DARV must only compensate NEOW, got [{string.Join(",", liveDarvIds.Select(id => id?.Entry ?? "null"))}]");
        Require(liveDarvAncients.Count == 1 && liveDarvAncients[0].Ancient?.Id == neow.Id,
            $"Act 2 unfinished DARV SafeSync must emit 1 AncientRelicChoiceReward (NEOW), got {liveDarvAncients.Count}");

        // 2) Act 2 DARV already pre-finished (host saved AFTER picking Darv relic) -> BOTH NEOW and DARV are compensated!
        AccessTools.Method(typeof(EventRoom), "MarkPreFinished")?.Invoke(liveDarvRoom, null);
        var finishedDarvCounts = CatchUpHistoryScanner.Scan(darvLiveState);
        var finishedDarvIds = CatchUpHistoryScanner.GetVisitedAncientIds(darvLiveState);
        Require(finishedDarvCounts.AncientRooms == 2, $"Act 2 pre-finished DARV must count both NEOW and DARV (2), got {finishedDarvCounts.AncientRooms}");
        Require(finishedDarvIds.Count == 2 && finishedDarvIds[0] == neow.Id && finishedDarvIds[1] == darv.Id,
            "Act 2 pre-finished DARV must compensate both NEOW and DARV");

        // 3) Act 1 NEOW live & unfinished (even with StartedWithNeow == true) -> 0 Ancients compensated!
        var neowAct1Run = CloneRun(checkpoint);
        neowAct1Run.CurrentActIndex = 0;
        neowAct1Run.PreFinishedRoom = null;
        neowAct1Run.VisitedMapCoords = [neowAct1Run.Acts[0].SavedMap!.StartingPoint.Coord];
        neowAct1Run.MapPointHistory = [[MakeEntry(MapPointType.Ancient, RoomType.Event, neow.Id)]];
        var neowCand = InvokePrepare(neowAct1Run, [new GuestSpec(3, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId);
        var neowLiveState = RunState.FromSerializable(neowCand);
        neowLiveState.ExtraFields.StartedWithNeow = true;
        neowLiveState.PushRoom(new EventRoom(neow));
        Require(CatchUpHistoryScanner.Scan(neowLiveState).AncientRooms == 0,
            "Act 1 unfinished NEOW must compensate 0 Ancients (even with StartedWithNeow=true)");
        Require(CatchUpHistoryScanner.GetVisitedAncientIds(neowLiveState).Count == 0,
            "Act 1 unfinished NEOW must return 0 visited Ancient IDs");

        // None flow
        var noneFlow = CatchUpRegistry.GetById(NoneCatchUpFlow.FlowId);
        Require(noneFlow.BuildRewards(state1, guest1).Count == 0, "NoneCatchUpFlow must produce 0 rewards");

        // Custom ICatchUpFlow pluggability
        var custom = new TestCustomFlow();
        CatchUpRegistry.Register(custom);
        Require(ReferenceEquals(CatchUpRegistry.GetById("test_custom"), custom), "Custom ICatchUpFlow registration failed");
        Require(CatchUpRegistry.GetById("unknown_id_xyz").Id == CatchUpRegistry.Default.Id, "Unknown flow id must fall back to Default");

        Log.Info($"[MidRunJoinSmoke] PASS: HistoryBellCatchUpFlow & Registry ({checkCount} checks)");
    }

    private static void CheckAscensionScaling()
    {
        var cpA0 = CreateMapCheckpoint([1, 2], ascension: 0);
        var cpA10 = CreateMapCheckpoint([1, 2], ascension: 10);
        var ironclad = ModelDb.Character<Ironclad>();

        var guestA0 = RunState.FromSerializable(InvokePrepare(cpA0, new GuestSpec(3, ironclad))).Players[2];
        var guestA10 = RunState.FromSerializable(InvokePrepare(cpA10, new GuestSpec(3, ironclad))).Players[2];

        bool changed = guestA10.Creature.MaxHp != guestA0.Creature.MaxHp
                       || guestA10.Creature.CurrentHp != guestA0.Creature.CurrentHp
                       || guestA10.Deck.Cards.Count != guestA0.Deck.Cards.Count
                       || guestA10.Gold != guestA0.Gold;
        Require(changed, "Ascension 10 did not affect guest");
        Log.Info($"[MidRunJoinSmoke] PASS: AscensionScaling (A0 deck={guestA0.Deck.Cards.Count} vs A10 deck={guestA10.Deck.Cards.Count})");
    }

    private static void CheckZeroImpactAndDeterminism(SerializableRun checkpoint)
    {
        var ironclad = ModelDb.Character<Ironclad>();
        var silent = ModelDb.Character<Silent>();
        string beforeJson = JsonSerializationUtility.ToJson(checkpoint);
        var candidate = InvokePrepare(checkpoint, new GuestSpec(3, ironclad), new GuestSpec(4, silent));
        string afterJson = JsonSerializationUtility.ToJson(checkpoint);
        Require(beforeJson == afterJson, "Checkpoint mutated in-place by Candidate.Prepare");
        Require(JsonSerializationUtility.ToJson(candidate) ==
                JsonSerializationUtility.ToJson(InvokePrepare(checkpoint, new GuestSpec(3, ironclad), new GuestSpec(4, silent))),
            "Multi-guest retry diverged");

        var origState = RunState.FromSerializable(CloneRun(checkpoint));
        var candState = RunState.FromSerializable(CloneRun(candidate));
        for (int i = 0; i < 32; i++)
        {
            Require(origState.Rng.UnknownMapPoint.NextInt(10000) == candState.Rng.UnknownMapPoint.NextInt(10000),
                $"UnknownMapPoint RNG diverged at step {i}");
            Require(origState.Rng.UpFront.NextInt(10000) == candState.Rng.UpFront.NextInt(10000),
                $"UpFront RNG diverged at step {i}");
            Require(origState.Players[0].PlayerRng.Rewards.NextInt(10000) == candState.Players[0].PlayerRng.Rewards.NextInt(10000),
                $"Player 1 Rewards RNG diverged at step {i}");
            Require(origState.Players[1].PlayerRng.Rewards.NextInt(10000) == candState.Players[1].PlayerRng.Rewards.NextInt(10000),
                $"Player 2 Rewards RNG diverged at step {i}");
        }

        string candJson = JsonSerializationUtility.ToJson(candidate);
        using (var origDoc = System.Text.Json.JsonDocument.Parse(beforeJson))
        using (var candDoc = System.Text.Json.JsonDocument.Parse(candJson))
        {
            Require(origDoc.RootElement.GetProperty("shared_relic_grab_bag").GetRawText() ==
                    candDoc.RootElement.GetProperty("shared_relic_grab_bag").GetRawText(),
                "SharedRelicGrabBag mutated");
            Require(origDoc.RootElement.GetProperty("odds").GetRawText() ==
                    candDoc.RootElement.GetProperty("odds").GetRawText(),
                "SerializableOdds mutated");
            Require(origDoc.RootElement.GetProperty("rng").GetRawText() ==
                    candDoc.RootElement.GetProperty("rng").GetRawText(),
                "SerializableRng mutated");
        }

        // Network packet roundtrip for 4-player expanded candidate
        var writer = new PacketWriter();
        candidate.Serialize(writer);
        var reader = new PacketReader();
        reader.Reset(writer.Buffer);
        var packet = new SerializableRun();
        packet.Deserialize(reader);
        var restored = RunState.FromSerializable(packet);
        Require(restored.Players.Select(p => p.NetId).SequenceEqual(new ulong[] { 1, 2, 3, 4 }), "4P seat order changed");
        Require(restored.CurrentMapPointHistoryEntry?.GetEntry(3).PlayerId == 3, "Guest 3 boundary history missing");
        Require(restored.CurrentMapPointHistoryEntry?.GetEntry(4).PlayerId == 4, "Guest 4 boundary history missing");
        Require(restored.MapPointHistory[0][0].PlayerStats.Count == 4,
            $"Earlier floor history should backfill guests for unmodded peer safety (expected 4, got {restored.MapPointHistory[0][0].PlayerStats.Count})");
        Require(restored.MapPointHistory[0][0].GetEntry(3).MaxHp == 0 && restored.MapPointHistory[0][0].GetEntry(4).MaxHp == 0,
            "Backfilled earlier floor placeholders must have MaxHp == 0");

        // Post-run settlement safety: SafeGetEntry on a detached entry missing player 99 must NOT throw or mutate PlayerStats.
        var earlyFloor = restored.MapPointHistory[0][0];
        var detachedStats = earlyFloor.GetEntry(99);
        Require(detachedStats.PlayerId == 99 && detachedStats.GoldGained == 0,
            "SafeGetEntry should return detached empty stats for absent player");
        Require(earlyFloor.PlayerStats.Count == 4,
            $"SafeGetEntry must not mutate earlier floor PlayerStats (got {earlyFloor.PlayerStats.Count})");
        int guestTotalGold = restored.MapPointHistory.SelectMany(act => act).Sum(e => e.GetEntry(3).GoldGained);
        Require(guestTotalGold == 0, $"Unexpected guest total gold across history: {guestTotalGold}");

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 5; i++) InvokePrepare(checkpoint, new GuestSpec(3, ironclad), new GuestSpec(4, silent));
        sw.Stop();
        double prepareAvgMs = sw.Elapsed.TotalMilliseconds / 5.0;
        Require(prepareAvgMs < 150.0, $"Candidate.Prepare(2 guests) too slow: {prepareAvgMs:F1} ms (budget < 150 ms)");
        Log.Info($"[MidRunJoinSmoke] PASS: ZeroImpact + 4P Determinism + PacketRoundtrip (Prepare2 avg={prepareAvgMs:F1} ms, {checkCount} checks)");
    }

    private static void CheckMultiGuestDialogAndSelection(NMultiplayerSubmenu menu, SerializableRun checkpoint)
    {
        // 0. Verify floating overlay button attached to NMultiplayerSubmenu._loadButton
        Require(menu != null, "OpenMultiplayerSubmenu returned null");
        var loadButton = AccessTools.Field(typeof(NMultiplayerSubmenu), "_loadButton")?.GetValue(menu) as Control;
        Require(loadButton != null, "_loadButton was null on NMultiplayerSubmenu");
        var floatingBtn = loadButton!.GetNodeOrNull<Button>("MidRunJoinOverlayButton");
        Require(floatingBtn != null, "Floating MidRunJoinOverlayButton missing from _loadButton");
        Require(floatingBtn!.MouseFilter == Control.MouseFilterEnum.Stop, "Floating button must stop mouse propagation");

        // 1. Open and Cancel + verify bounded vanilla modal size & Confirm button visibility
        var dialog = ShiftLoad(menu!, checkpoint);
        Require(dialog != null, "ShiftLoad returned null dialog");
        var panel = dialog!.FindChild("RosterPanel", recursive: true, owned: false) as PanelContainer;
        var confirmBtn = dialog.FindChild("ConfirmButton", recursive: true, owned: false) as Button;
        var cancelBtn = dialog.FindChild("CancelButton", recursive: true, owned: false) as Button;
        Require(panel != null && confirmBtn != null && cancelBtn != null,
            $"Modal core controls missing: panel={panel != null} confirm={confirmBtn != null} cancel={cancelBtn != null}");
        Require(panel!.CustomMinimumSize.Y is >= 320 and <= 810, $"Dialog height unexpectedly inflated: {panel.CustomMinimumSize}");
        Require(confirmBtn!.Visible, "Dialog Confirm button must be visible");

        // Verify 2-step remove menu (Delete / Save Progress / Cancel) exists for non-host player 2 (and not for host player 1)
        var existingScroll = (ScrollContainer)dialog.FindChild("ExistingMembersScroll", recursive: true, owned: false);
        var removeP2Btn = existingScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) as Button;
        Require(removeP2Btn != null, "RemoveExisting_2 button missing");
        Require(existingScroll.FindChild("RemoveExisting_1", recursive: true, owned: false) == null, "Host must not have remove button");
        removeP2Btn!.EmitSignal(BaseButton.SignalName.Pressed);

        var confirmDelP2 = existingScroll.FindChild("ConfirmDelete_2", recursive: true, owned: false) as Button;
        var confirmStashP2 = existingScroll.FindChild("ConfirmStash_2", recursive: true, owned: false) as Button;
        var cancelRemoveP2 = existingScroll.FindChild("CancelRemove_2", recursive: true, owned: false) as Button;
        Require(confirmDelP2 != null && confirmStashP2 != null && cancelRemoveP2 != null,
            "Secondary 3-button remove menu (Delete / Save Progress / Cancel) missing");

        // Cancel secondary menu restores RemoveExisting_2
        cancelRemoveP2!.EmitSignal(BaseButton.SignalName.Pressed);
        Require(existingScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) != null,
            "CancelRemove_2 did not restore RemoveExisting_2");

        // Test Save Progress -> player disappears from upper list -> re-entering their ID locks character picker!
        (existingScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
        (existingScroll.FindChild("ConfirmStash_2", recursive: true, owned: false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
        Require(existingScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) == null,
            "Stashed player 2 should disappear from upper existing members list");
        var stashTestInputRow = (HBoxContainer)dialog.FindChild("GuestInputRow", recursive: true, owned: false);
        var stashTestInput = stashTestInputRow.GetChildren().OfType<LineEdit>().Single();
        var stashTestPicker = stashTestInputRow.GetChildren().OfType<OptionButton>().Single();
        stashTestInput.Text = "2";
        stashTestInput.EmitSignal(LineEdit.SignalName.TextChanged, "2");
        Require(stashTestPicker.Disabled, "Character picker must lock when selecting a stashed player");
        stashTestInput.Text = "3";
        stashTestInput.EmitSignal(LineEdit.SignalName.TextChanged, "3");
        Require(!stashTestPicker.Disabled, "Character picker must unlock when selecting a fresh player");

        cancelBtn!.EmitSignal(BaseButton.SignalName.Pressed);
        Require(!dialog.Visible, "Cancel button did not close modal");

        // 2. Open on valid checkpoint -> test invalid inputs & multi-guest add (guest 3 + guest 4)
        dialog = ShiftLoad(menu!, checkpoint);
        confirmBtn = (Button)dialog.FindChild("ConfirmButton", recursive: true, owned: false);
        var msg = (Label)dialog.FindChild("StatusLabel", recursive: true, owned: false);
        var inputRow = (HBoxContainer)dialog.FindChild("GuestInputRow", recursive: true, owned: false);
        var input = inputRow.GetChildren().OfType<LineEdit>().Single();
        var charPicker = inputRow.GetChildren().OfType<OptionButton>().Single();
        var addButton = (Button)inputRow.FindChild("AddGuestButton", recursive: true, owned: false);

        var allChars = ModelDb.AllCharacters.ToArray();
        Require(charPicker.ItemCount == allChars.Length + 1, "Character picker should contain all characters plus Random");
        string randomItemText = charPicker.GetItemText(allChars.Length);
        Require(randomItemText == "随机" || randomItemText == "Random", $"Unexpected random character option text: {randomItemText}");

        foreach (string badText in new[] { "", "   ", "0", "-1", "abc" })
        {
            input.Text = badText;
            confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
            Require(dialog.Visible, $"Invalid input '{badText}' unexpectedly closed dialog");
        }

        // Duplicate existing player ID
        input.Text = "2";
        confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
        Require(dialog.Visible, "Existing player accepted");

        // Add Guest 3 (index 1) via Add button
        charPicker.Selected = 1;
        expectedGuest3Char = allChars[1].Id.Entry;
        input.Text = "3";
        addButton.EmitSignal(BaseButton.SignalName.Pressed);
        Require(input.Text == "", "Input should clear after adding guest 3");

        // Duplicate guest 3 rejected
        input.Text = "3";
        addButton.EmitSignal(BaseButton.SignalName.Pressed);
        Require(msg.Text.Contains("已在队伍中或已添加到列表") || msg.Text.Contains("already in the party"),
            $"Duplicate guest 3 msg unexpected: {msg.Text}");

        // Enter Guest 4 (index 2) and submit directly via ConfirmButton (tests auto-include + multi-guest!)
        charPicker.Selected = 2;
        expectedGuest4Char = allChars[2].Id.Entry;
        input.Text = "  4  ";
        confirmBtn.EmitSignal(BaseButton.SignalName.Pressed);
        Require(!dialog.Visible, "Valid 2-guest submission rejected");

        // 3. Multi-removal GUI check on a 4P save: verify all 4 rows are visible and 2+ members can be removed at once
        var cp4 = InvokePrepare(checkpoint, [new GuestSpec(3, allChars[1]), new GuestSpec(4, allChars[2])], null, NoneCatchUpFlow.FlowId);
        var rmDialog = ShiftLoad(menu!, cp4);
        var rmScroll = (ScrollContainer)rmDialog.FindChild("ExistingMembersScroll", recursive: true, owned: false);
        Require(rmScroll.CustomMinimumSize.Y >= 140, $"4P existing members list too short ({rmScroll.CustomMinimumSize.Y}px), would clip 3rd/4th players");
        var rmBtn2 = rmScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) as Button;
        var rmBtn3 = rmScroll.FindChild("RemoveExisting_3", recursive: true, owned: false) as Button;
        var rmBtn4 = rmScroll.FindChild("RemoveExisting_4", recursive: true, owned: false) as Button;
        Require(rmBtn2 != null && rmBtn3 != null && rmBtn4 != null, "4P dialog missing RemoveExisting buttons for seats 2/3/4");
        rmBtn2!.EmitSignal(BaseButton.SignalName.Pressed);
        (rmScroll.FindChild("ConfirmDelete_2", recursive: true, owned: false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
        Require(rmScroll.FindChild("RemoveExisting_2", recursive: true, owned: false) == null,
            "Deleted seat 2 should be removed from upper list");
        // Re-fetch after RebuildExistingUi and remove a 2nd player (seat 3)
        rmBtn3 = rmScroll.FindChild("RemoveExisting_3", recursive: true, owned: false) as Button;
        Require(rmBtn3 != null, "RemoveExisting_3 disappeared after removing seat 2");
        rmBtn3!.EmitSignal(BaseButton.SignalName.Pressed);
        (rmScroll.FindChild("ConfirmDelete_3", recursive: true, owned: false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
        var rmMsg = (Label)rmDialog.FindChild("StatusLabel", recursive: true, owned: false);
        Require(rmMsg.Text.Contains("移除 2") || rmMsg.Text.Contains("Removing 2"), $"Multi-remove summary mismatch: {rmMsg.Text}");
        var rmCancelBtn = (Button)rmDialog.FindChild("CancelButton", recursive: true, owned: false);
        rmCancelBtn.EmitSignal(BaseButton.SignalName.Pressed);

        // 4. Stash fingerprint validation + delta catch-up rewards + cleanup on DeleteCurrentMultiplayerRun
        var stashType = typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.PlayerStash")!;
        var createEntry = AccessTools.Method(stashType, "CreateEntry")!;
        var saveForRun = AccessTools.Method(stashType, "SaveForRun")!;
        var loadForRun = AccessTools.Method(stashType, "LoadForRun")!;
        var deserializePlayer = AccessTools.Method(stashType, "DeserializePlayer")!;
        var clearStash = AccessTools.Method(stashType, "Clear")!;

        clearStash.Invoke(null, null);
        var cp3ForStash = InvokePrepare(checkpoint, [new GuestSpec(3, ModelDb.Character<Silent>())], null, NoneCatchUpFlow.FlowId);
        cp3ForStash.Players[2].Gold = 321;
        var stashedEntry = createEntry.Invoke(null, [cp3ForStash, cp3ForStash.Players[2]])!;
        var entryList = Array.CreateInstance(stashedEntry.GetType(), 1);
        entryList.SetValue(stashedEntry, 0);
        saveForRun.Invoke(null, [cp3ForStash, entryList]);

        // Matching run loads the stash; mismatched seed or start_time rejects it
        var loadedMatching = (System.Collections.IDictionary)loadForRun.Invoke(null, [cp3ForStash])!;
        Require(loadedMatching.Contains(3UL), "Matching run must load stashed player 3");
        var diffSeedRun = CloneRun(cp3ForStash);
        diffSeedRun.SerializableRng.Seed = "DIFFERENT_SEED";
        Require(((System.Collections.IDictionary)loadForRun.Invoke(null, [diffSeedRun])!).Count == 0,
            "Mismatched seed must reject stashed player");
        var diffTimeRun = CloneRun(cp3ForStash);
        diffTimeRun.StartTime += 999;
        Require(((System.Collections.IDictionary)loadForRun.Invoke(null, [diffTimeRun])!).Count == 0,
            "Mismatched StartTime must reject stashed player");

        // Advance host-only run by 2 new floors (1 Monster + 1 Elite) without player 3, then restore player 3
        var progressedRun = InvokePrepare(cp3ForStash, [], [3UL]);
        var newMonster = new MapPointHistoryEntry { MapPointType = MapPointType.Monster };
        newMonster.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = RoomType.Monster });
        newMonster.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 1 });
        newMonster.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 2 });
        var newElite = new MapPointHistoryEntry { MapPointType = MapPointType.Elite };
        newElite.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = RoomType.Elite });
        newElite.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 1 });
        newElite.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 2 });
        progressedRun.MapPointHistory[0].Add(newMonster);
        progressedRun.MapPointHistory[0].Add(newElite);

        var restoredPlayerData = (SerializablePlayer)deserializePlayer.Invoke(null, [stashedEntry])!;
        var restoredCand = InvokePrepare(progressedRun, [new GuestSpec(3, ModelDb.Character<Silent>(), restoredPlayerData)], null, HistoryBellCatchUpFlow.FlowId);
        var restoredState = RunState.FromSerializable(restoredCand);
        var restoredP3 = restoredState.GetPlayer(3)!;
        Require(restoredP3.Gold == 321, $"Restored player 3 gold mismatch: expected 321, got {restoredP3.Gold}");
        Require(CatchUpCoordinator.TryConsumeMarker(restoredP3, out string restoredFlowId, out bool isRestored)
                && restoredFlowId == HistoryBellCatchUpFlow.FlowId && isRestored,
            "Restored player 3 must carry restored delta catch-up marker");
        // Delta rewards should ONLY count the missed Monster room (newElite is the boundary floor they're entering)
        var deltaCounts = CatchUpHistoryScanner.Scan(restoredState, excludePlayerPresentId: 3UL);
        Require(deltaCounts.MonsterCombats == 1 && deltaCounts.AncientRooms == 0,
            $"Delta catch-up should only include missed rooms since stash (got {deltaCounts})");

        // Deleting multiplayer run must automatically clear the stash via Harmony postfix
        SaveManager.Instance.DeleteCurrentMultiplayerRun();
        Require(((System.Collections.IDictionary)loadForRun.Invoke(null, [cp3ForStash])!).Count == 0,
            "DeleteCurrentMultiplayerRun must clear stashed player cache");

        // 5. Scheme B: mod presence accuracy (complex mod lists, version tolerance, no false positives/negatives) +
        //    early-floor history backfill + safe-sync markers + safe-sync rewards + host missing-mod modal
        var missingModType = typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.MissingModWarning")!;
        var containsMidRunJoin = AccessTools.Method(missingModType, "ContainsMidRunJoin")!;
        var hasMidRunJoinMod = AccessTools.Method(missingModType, "HasMidRunJoinMod")!;

        // Exact match & compatible versions (>= 0.5.6 / 0.6.0 / bare id / prerelease)
        Require((bool)containsMidRunJoin.Invoke(null, [new[] { "OtherMod-1.0.0", "MidRunJoin-0.5.6" }])!,
            "Must detect MidRunJoin-0.5.6 in mod list");
        Require((bool)containsMidRunJoin.Invoke(null, [new[] { "midrunjoin-0.5.6" }])!,
            "Must accept case-insensitive MidRunJoin-0.5.6");
        Require((bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin-0.6.0" }])!,
            "Must accept newer version 0.6.0");
        Require((bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin-0.5.6-beta+abc" }])!,
            "Must accept prerelease/build metadata suffix");
        Require((bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin" }])!,
            "Must accept bare MidRunJoin id");

        // Incompatible older versions (< 0.5.6) must NOT pass for newly joining guests
        Require(!(bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin-0.5.5" }])!,
            "Older version 0.5.5 must be flagged for newly joining guests");
        Require(!(bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin-0.5.3" }])!,
            "Older version 0.5.3 must be flagged for newly joining guests");
        Require(!(bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoin-0.4.0" }])!,
            "Incompatible old version 0.4.0 must be flagged");

        // No false positives on similarly named mods!
        Require(!(bool)containsMidRunJoin.Invoke(null, [new[] { "MidRunJoinSmoke-1.0.0", "MidRunJoinHelper-0.5.6", "NotMidRunJoin-0.5.6", "MidRunJoin_Patch-1.0.0" }])!,
            "Similarly named mods must NOT false-positive as MidRunJoin");
        Require(!(bool)containsMidRunJoin.Invoke(null, [new[] { "OtherMod-1.0.0" }])!,
            "Must return false when MidRunJoin is absent");

        // Complex shuffled mod lists across PeerVersionInfo.Serialize -> PacketReader -> TryDeserialize roundtrip
        var complexInfo = MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo.LocalDefault();
        complexInfo.gameplayAffectingMods = [.. Enumerable.Range(1, 15).Select(i => $"GameplayMod_{i:D2}-1.{i}.0")];
        complexInfo.otherMods = ["ZetaUi-2.1.0", "AlphaQol-0.9.0", "MidRunJoinSmoke-1.0.0", "MidRunJoin-0.5.6", "BetaAudio-3.4.5"];
        var pvWriter = new PacketWriter();
        complexInfo.Serialize(pvWriter);
        var pvReader = new PacketReader();
        pvReader.Reset(pvWriter.Buffer);
        var roundtrippedInfo = new MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo();
        Require(roundtrippedInfo.TryDeserialize(pvReader), "PeerVersionInfo roundtrip failed");
        Require((bool)hasMidRunJoinMod.Invoke(null, [roundtrippedInfo])!,
            "PeerVersionInfo roundtrip with complex shuffled mod list + MidRunJoin-0.5.6 must be detected");

        // Same complex list WITHOUT MidRunJoin (only decoy MidRunJoinSmoke) must return false after roundtrip
        complexInfo.otherMods = ["ZetaUi-2.1.0", "AlphaQol-0.9.0", "MidRunJoinSmoke-1.0.0", "BetaAudio-3.4.5"];
        var pvWriter2 = new PacketWriter();
        complexInfo.Serialize(pvWriter2);
        var pvReader2 = new PacketReader();
        pvReader2.Reset(pvWriter2.Buffer);
        var roundtrippedNoMod = new MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo();
        Require(roundtrippedNoMod.TryDeserialize(pvReader2), "PeerVersionInfo (no mod) roundtrip failed");
        Require(!(bool)hasMidRunJoinMod.Invoke(null, [roundtrippedNoMod])!,
            "PeerVersionInfo roundtrip with only MidRunJoinSmoke decoy must NOT false-positive");

        // Verify 4-band marker encoding/decoding (240..255)
        int mFullFresh = CatchUpCoordinator.EncodeFlowMarker(HistoryBellCatchUpFlow.FlowId, isRestored: false, safeSync: false);
        int mSafeFresh = CatchUpCoordinator.EncodeFlowMarker(HistoryBellCatchUpFlow.FlowId, isRestored: false, safeSync: true);
        int mFullRestored = CatchUpCoordinator.EncodeFlowMarker(HistoryBellCatchUpFlow.FlowId, isRestored: true, safeSync: false);
        int mSafeRestored = CatchUpCoordinator.EncodeFlowMarker(HistoryBellCatchUpFlow.FlowId, isRestored: true, safeSync: true);
        Require(mFullFresh == 240 && mSafeFresh == 244 && mFullRestored == 248 && mSafeRestored == 252,
            $"Unexpected 4-band markers: {mFullFresh},{mSafeFresh},{mFullRestored},{mSafeRestored}");
        CatchUpCoordinator.DecodeMarker(mSafeRestored, out int decIdx, out bool decRestored, out bool decSafe);
        Require(decIdx == 0 && decRestored && decSafe, "DecodeMarker failed for SafeSyncRestored");

        var candidateType = typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.Candidate")!;
        var prepare4 = AccessTools.Method(candidateType, "Prepare",
            [typeof(SerializableRun), typeof(IReadOnlyList<GuestSpec>), typeof(IReadOnlyCollection<ulong>), typeof(string)])!;

        // Verify Candidate.Prepare inherits party UnlockState (fixes Kaleidoscope 1-of-1 card reward bug when UnlockState.none was used)
        var unlockCp = CreateMapCheckpoint([1, 2], 0);
        unlockCp.Players[0].UnlockState = UnlockState.all.ToSerializable();
        var unlockCand = (SerializableRun)prepare4.Invoke(null, [unlockCp, (IReadOnlyList<GuestSpec>)[new GuestSpec(3, ModelDb.Character<Ironclad>())], null, HistoryBellCatchUpFlow.FlowId])!;
        var unlockState = RunState.FromSerializable(unlockCand);
        var unlockGuest = unlockState.Players.First(p => p.NetId == 3);
        int otherCharPools = unlockGuest.UnlockState.CharacterCardPools.Count(p => p != unlockGuest.Character.CardPool);
        Require(otherCharPools >= 3,
            $"Guest must inherit party UnlockState so relics like Kaleidoscope offer 3 choices (got {otherCharPools} other character pools)");

        // Verify Candidate.Prepare backfills earlier floors for unmodded peer safety
        var cp2ForBackfill = CreateMapCheckpoint([1, 2], 0);
        var backfillCheck = (SerializableRun)prepare4.Invoke(null, [cp2ForBackfill, (IReadOnlyList<GuestSpec>)[new GuestSpec(3, ModelDb.Character<Ironclad>())], null, HistoryBellCatchUpFlow.FlowId])!;
        foreach (var actEntries in backfillCheck.MapPointHistory)
        {
            foreach (var hEntry in actEntries)
            {
                Require(hEntry.PlayerStats.Any(ps => ps.PlayerId == 3),
                    "Candidate.Prepare must backfill earlier MapPointHistory floors for unmodded peer safety");
            }
        }

        // Verify Candidate.Prepare always encodes Safe-Sync markers (244/252) so SL never falls back to Full mode
        var safeMarkerCand = (SerializableRun)prepare4.Invoke(null, [backfillCheck, (IReadOnlyList<GuestSpec>)[new GuestSpec(4, ModelDb.Character<Silent>())], null, HistoryBellCatchUpFlow.FlowId])!;
        var safeMarkerP4 = safeMarkerCand.Players.First(p => p.NetId == 4);
        Require(safeMarkerP4.Relics[0].FloorAddedToDeck == 244,
            $"Candidate.Prepare must always encode Safe-Sync fresh marker 244, got {safeMarkerP4.Relics[0].FloorAddedToDeck}");

        // Verify deterministic seed + guestId random character resolution (order-independent across mod lists)
        var resolveRandomChar = AccessTools.Method(candidateType, "ResolveRandomCharacter")!;
        var allCharsArr = ModelDb.AllCharacters.ToArray();
        var reversedCharsArr = allCharsArr.Reverse().ToArray();
        var rcA1 = (CharacterModel)resolveRandomChar.Invoke(null, ["SEED_ALPHA", 76561198000000123UL, (IReadOnlyList<CharacterModel>)allCharsArr])!;
        var rcA2 = (CharacterModel)resolveRandomChar.Invoke(null, ["SEED_ALPHA", 76561198000000123UL, (IReadOnlyList<CharacterModel>)reversedCharsArr])!;
        Require(rcA1.Id == rcA2.Id, "ResolveRandomCharacter must be strictly deterministic for same (seed, guestId) regardless of list order");
        var distinctRandomChars = new HashSet<ModelId>();
        for (ulong gid = 1; gid <= 20; gid++)
            distinctRandomChars.Add(((CharacterModel)resolveRandomChar.Invoke(null, ["SEED_ALPHA", gid, (IReadOnlyList<CharacterModel>)allCharsArr])!).Id);
        Require(distinctRandomChars.Count >= 2, "ResolveRandomCharacter should vary across different guestIds");

        // Verify BuildSafeSyncRewards skips CardUpgradeReward, does NOT mutate guest.PlayerRng / PlayerOdds
        // EVEN AFTER RewardsSet.GenerateWithoutOffering() populates CardRewards, and is 100% SL seed-deterministic!
        var slRichRun = CloneRun(backfillCheck);
        var slTmpState = RunState.FromSerializable(CloneRun(backfillCheck));
        MapPointHistoryEntry MakeSlEntry(MapPointType mpt, RoomType rt, ModelId? modelId = null)
        {
            var e = new MapPointHistoryEntry(mpt, slTmpState);
            e.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = rt, ModelId = modelId });
            return e;
        }
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.Ancient, RoomType.Event, ModelDb.Event<Neow>().Id));
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.Elite, RoomType.Elite));
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.Treasure, RoomType.Treasure));
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.Monster, RoomType.Monster));
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.RestSite, RoomType.RestSite));
        slRichRun.MapPointHistory[0].Add(MakeSlEntry(MapPointType.RestSite, RoomType.RestSite));

        var safeState = RunState.FromSerializable(CloneRun(slRichRun));
        var safeGuest = safeState.Players.First(p => p.NetId == 3);
        var rngTypeInfo = JsonSerializationUtility.GetTypeInfo<SerializablePlayerRngSet>();
        string rngBeforeJson = System.Text.Json.JsonSerializer.Serialize(safeGuest.PlayerRng.ToSerializable(), rngTypeInfo);
        float oddsBefore = safeGuest.PlayerOdds.CardRarity.CurrentValue;
        var safeRewards = ((HistoryBellCatchUpFlow)CatchUpRegistry.Default).BuildSafeSyncRewards(safeState, safeGuest, isRestored: false);
        var safeSet1 = new RewardsSet(safeGuest);
        safeSet1.WithCustomRewards(safeRewards);
        safeSet1.GenerateWithoutOffering().GetAwaiter().GetResult();
        string rngAfterJson = System.Text.Json.JsonSerializer.Serialize(safeGuest.PlayerRng.ToSerializable(), rngTypeInfo);
        float oddsAfter = safeGuest.PlayerOdds.CardRarity.CurrentValue;
        Require(safeRewards.Count > 0, "BuildSafeSyncRewards must produce rewards for visited rooms");
        Require(!safeRewards.Any(r => r.GetType().Name.Contains("CardUpgradeReward", StringComparison.Ordinal)),
            "BuildSafeSyncRewards must skip CardUpgradeReward (PlayerChoiceSynchronizer)");
        Require(rngBeforeJson == rngAfterJson,
            "BuildSafeSyncRewards + GenerateWithoutOffering (including CardRewards) must NOT mutate guest.PlayerRng");
        Require(Math.Abs(oddsBefore - oddsAfter) < 0.0001f,
            $"BuildSafeSyncRewards + GenerateWithoutOffering must NOT mutate guest.PlayerOdds.CardRarity ({oddsBefore} -> {oddsAfter})");

        // Simulate SL reload where live PlayerRng / PlayerOdds / RelicGrabBag have ALREADY been mutated
        // (e.g. PreFinishedRoom rewards ran first): BuildSafeSyncRewards MUST still produce 100% identical rewards!
        var slState2 = RunState.FromSerializable(CloneRun(slRichRun));
        var slGuest2 = slState2.Players.First(p => p.NetId == 3);
        for (int adv = 0; adv < 17; adv++)
            slGuest2.PlayerRng.Rewards.NextInt(1000);
        slGuest2.PlayerOdds.CardRarity.Roll(CardRarityOddsType.RegularEncounter);
        slGuest2.RelicGrabBag.PullFromFront(MegaCrit.Sts2.Core.Entities.Relics.RelicRarity.Common, slState2);
        var safeRewards2 = ((HistoryBellCatchUpFlow)CatchUpRegistry.Default).BuildSafeSyncRewards(slState2, slGuest2, isRestored: false);
        var safeSet2 = new RewardsSet(slGuest2);
        safeSet2.WithCustomRewards(safeRewards2);
        safeSet2.GenerateWithoutOffering().GetAwaiter().GetResult();

        string SnapshotRewards(List<Reward> list)
        {
            var cardsFld = AccessTools.Field(typeof(CardReward), "_cards")!;
            var relicFld = AccessTools.Field(typeof(RelicReward), "_relic")!;
            var parts = new List<string>();
            foreach (var r in list)
            {
                if (r is GoldReward g) parts.Add($"G:{g.Amount}");
                else if (r is RelicReward rr) parts.Add($"R:{(relicFld.GetValue(rr) as RelicModel)?.Id.Entry}");
                else if (r is AncientRelicChoiceReward anc) parts.Add($"A:{anc.Ancient?.Id.Entry}=[{string.Join(",", anc.Candidates.Select(c => c.Id.Entry))}]");
                else if (r is PotionReward pr) parts.Add($"P:{pr.Potion?.Id.Entry}");
                else if (r is CardReward cr)
                {
                    var cards = cardsFld.GetValue(cr) as List<MegaCrit.Sts2.Core.Entities.Cards.CardCreationResult>;
                    parts.Add($"C:[{string.Join(",", cards?.Select(c => c.Card.Id.Entry) ?? [])}]");
                }
                else parts.Add(r.GetType().Name);
            }
            return string.Join("|", parts);
        }
        string snap1 = SnapshotRewards(safeSet1.Rewards);
        string snap2 = SnapshotRewards(safeSet2.Rewards);
        Require(snap1 == snap2, $"SL seed determinism violated!\n  Run1: {snap1}\n  Run2: {snap2}");

        // Verify SafeSyncRewardRunner actually claims Gold + Relic + Ancient 1-of-3 + Card + Potion without throwing MutableModelException!
        var safeRunnerType = typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.CatchUp.SafeSyncRewardRunner")!;
        var selectSafeSyncMethod = AccessTools.Method(safeRunnerType, "SelectSafeSyncRewardAsync")!;
        var cloneRelicMethod = AccessTools.Method(safeRunnerType, "CloneRelicForSync")!;
        int preClaimGold = safeGuest.Gold;
        int preClaimRelics = safeGuest.Relics.Count;
        int preClaimDeck = safeGuest.Deck.Cards.Count;
        var claimGold = safeSet1.Rewards.OfType<GoldReward>().First();
        var claimRelic = safeSet1.Rewards.OfType<RelicReward>().First();
        var claimAncient = safeSet1.Rewards.OfType<AncientRelicChoiceReward>().First();
        var claimCard = safeSet1.Rewards.OfType<CardReward>().First();
        var testRelicClone = (RelicModel)cloneRelicMethod.Invoke(null, [AccessTools.Field(typeof(RelicReward), "_relic")!.GetValue(claimRelic)!])!;
        Require(testRelicClone.IsMutable, "CloneRelicForSync must return a mutable RelicModel copy");
        bool gOk = ((Task<bool>)selectSafeSyncMethod.Invoke(null, [claimGold])!).GetAwaiter().GetResult();
        bool rOk = ((Task<bool>)selectSafeSyncMethod.Invoke(null, [claimRelic])!).GetAwaiter().GetResult();
        bool aOk = ((Task<bool>)selectSafeSyncMethod.Invoke(null, [claimAncient])!).GetAwaiter().GetResult();
        bool cOk = ((Task<bool>)selectSafeSyncMethod.Invoke(null, [claimCard])!).GetAwaiter().GetResult();
        Require(gOk && safeGuest.Gold > preClaimGold, $"SafeSync Gold claim failed (ok={gOk}, {preClaimGold}->{safeGuest.Gold})");
        Require(rOk && safeGuest.Relics.Count >= preClaimRelics + 1, $"SafeSync Relic claim failed (ok={rOk}, {preClaimRelics}->{safeGuest.Relics.Count})");
        Require(aOk && claimAncient.ClaimedRelic != null, $"SafeSync Ancient 1-of-3 claim failed (ok={aOk}, claimed={claimAncient.ClaimedRelic?.Id.Entry})");
        Require(cOk && safeGuest.Deck.Cards.Count == preClaimDeck + 1, $"SafeSync Card claim failed (ok={cOk}, deck {preClaimDeck}->{safeGuest.Deck.Cards.Count})");

        // Verify Safe-Sync relic pulls come strictly from guest's native RelicGrabBag (NEVER another character's exclusive relics!)
        var otherCharRelicPools = new HashSet<RelicPoolModel>(
            ModelDb.AllCharacters.Where(c => c.Id != safeGuest.Character.Id && c.RelicPool != null).Select(c => c.RelicPool!));
        var safeTreasureRun = CloneRun(backfillCheck);
        for (int t = 0; t < 12; t++)
        {
            var tr = new MapPointHistoryEntry { MapPointType = MapPointType.Treasure };
            tr.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = RoomType.Treasure });
            tr.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 1, MaxHp = 80, CurrentHp = 80 });
            safeTreasureRun.MapPointHistory[0].Add(tr);
        }
        var safeTreasureState = RunState.FromSerializable(safeTreasureRun);
        var safeTreasureGuest = safeTreasureState.Players.First(p => p.NetId == 3);
        var safeTreasureRewards = ((HistoryBellCatchUpFlow)CatchUpRegistry.Default).BuildSafeSyncRewards(safeTreasureState, safeTreasureGuest, isRestored: false);
        int checkedSafeRelics = 0;
        var relicProp = AccessTools.Property(typeof(RelicReward), "Relic") ?? AccessTools.Property(typeof(RelicReward), "Model");
        var relicField = AccessTools.Field(typeof(RelicReward), "_relic");
        foreach (var rr in safeTreasureRewards.OfType<RelicReward>())
        {
            var rm = (relicProp?.GetValue(rr) ?? relicField?.GetValue(rr)) as RelicModel;
            Require(rm != null, "Safe-sync RelicReward must have a pre-populated RelicModel");
            Require(rm!.Pool == null || !otherCharRelicPools.Contains(rm.Pool),
                $"Safe-sync RelicReward leaked another character's exclusive relic: {rm.Id.Entry} (pool={rm.Pool?.GetType().Name}) for {safeTreasureGuest.Character.Id.Entry}");
            checkedSafeRelics++;
        }
        Require(checkedSafeRelics >= 12, $"Expected >= 12 safe-sync RelicRewards for pool check, got {checkedSafeRelics}");

        // Verify SafeSyncRewardRunner isolation: never registers with RewardsSetSynchronizer and tracks active rewards cleanly
        var isSafeSyncRewardMethod = AccessTools.Method(safeRunnerType, "IsSafeSyncReward")!;
        var clearAllActiveMethod = AccessTools.Method(safeRunnerType, "ClearAllActive")!;
        clearAllActiveMethod.Invoke(null, null);
        Require(!(bool)isSafeSyncRewardMethod.Invoke(null, [safeRewards[0]])!,
            "Unregistered reward must not be marked active in SafeSyncRewardRunner");

        // Verify mod version status parsing (MinCompatibleCatchUpVersion == 0.5.6)
        var tryGetStatusMethod = AccessTools.Method(missingModType, "TryGetMidRunJoinVersionStatus")!;
        object?[] statusArgs1 = [new MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo { otherMods = ["OtherMod-1.0.0", "MidRunJoin-0.5.6"] }, null, null];
        Require((bool)tryGetStatusMethod.Invoke(null, statusArgs1)! && (bool)statusArgs1[2]! && (string)statusArgs1[1]! == "0.5.6",
            $"Expected compatible status '0.5.6', got '{statusArgs1[1]}' compat={statusArgs1[2]}");
        object?[] statusArgs2 = [new MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo { otherMods = ["MidRunJoin-0.5.5"] }, null, null];
        Require((bool)tryGetStatusMethod.Invoke(null, statusArgs2)! && !(bool)statusArgs2[2]! && ((string)statusArgs2[1]!).Contains("Incompatible"),
            $"Expected Incompatible(0.5.5), got '{statusArgs2[1]}' compat={statusArgs2[2]}");
        object?[] statusArgs3 = [new MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo { otherMods = ["QuickSL-1.2.0"] }, null, null];
        Require(!(bool)tryGetStatusMethod.Invoke(null, statusArgs3)! && !(bool)statusArgs3[2]! && (string)statusArgs3[1]! == "Missing",
            $"Expected Missing status for other-modded peer, got '{statusArgs3[1]}' compat={statusArgs3[2]}");

        // Verify Host Missing-Mod Warning Modal UI (vertical list of multiple missing-mod players + 2 buttons)
        var showOrRefresh = AccessTools.Method(missingModType, "ShowOrRefresh")!;
        var getIgnoreBtnText = AccessTools.Method(missingModType, "GetIgnoreButtonText")!;
        var modLocType = typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.ModLoc")!;
        var langOverrideProp = AccessTools.Property(modLocType, "LanguageOverride")!;
        var freshOnlyPeers = new List<MidRunJoin.MissingModPeerInfo>
        {
            new(3, "FreshGuestA", MidRunJoin.MissingModPeerRole.NewGuest),
            new(4, "FreshGuestB", MidRunJoin.MissingModPeerRole.NewGuest)
        };
        var savedOnlyPeers = new List<MidRunJoin.MissingModPeerInfo>
        {
            new(2, "OldTeammate", MidRunJoin.MissingModPeerRole.ExistingTeammate)
        };
        var mixedPeers = new List<MidRunJoin.MissingModPeerInfo>
        {
            new(3, "FreshGuestA", MidRunJoin.MissingModPeerRole.NewGuest),
            new(2, "OldTeammate", MidRunJoin.MissingModPeerRole.ExistingTeammate)
        };
        langOverrideProp.SetValue(null, "zhs");
        Require(((string)getIgnoreBtnText.Invoke(null, [freshOnlyPeers])!).Contains("初始状态", StringComparison.Ordinal),
            "Fresh-only ignore button must mention 初始状态");
        Require(((string)getIgnoreBtnText.Invoke(null, [savedOnlyPeers])!).Contains("保存状态", StringComparison.Ordinal),
            "Existing/restored-only ignore button must mention 保存状态");
        Require(((string)getIgnoreBtnText.Invoke(null, [mixedPeers])!).Contains("初始状态", StringComparison.Ordinal),
            "Mixed missing-mod list must prioritize 忽视并以初始状态进入");
        bool ignoreClicked = false;
        var warnModal = (Control)showOrRefresh.Invoke(null, [menu, mixedPeers, (Action)(() => ignoreClicked = true)])!;
        var warnList = warnModal.FindChild("MissingModPlayerList", true, false) as VBoxContainer;
        Require(warnList != null && warnList.GetChildCount() == 2,
            $"MissingModPlayerList expected 2 rows, got {warnList?.GetChildCount()}");
        var workshopBtn = warnModal.FindChild("OpenWorkshopButton", true, false) as Button;
        var ignoreBtn = warnModal.FindChild("IgnoreMissingModButton", true, false) as Button;
        Require(workshopBtn != null && workshopBtn.Text.Contains("创意工坊", StringComparison.Ordinal),
            "MissingMod modal must have OpenWorkshopButton");
        if (workshopBtn != null)
            workshopBtn.EmitSignal(BaseButton.SignalName.Pressed);
        var toastNode = warnModal.GetNodeOrNull<Control>("MidRunJoinToast");
        var toastLabel = toastNode?.FindChild("ToastLabel", true, false) as Label;
        Require(toastNode != null && toastLabel != null && toastLabel.Text == "无法跳转，关注XinMoZinc谢谢喵",
            $"Expected unavailable Workshop toast, got: {toastLabel?.Text}");
        Require(ignoreBtn != null, "MissingMod modal must have IgnoreMissingModButton");
        if (ignoreBtn != null)
            ignoreBtn.EmitSignal(BaseButton.SignalName.Pressed);
        Require(ignoreClicked, "Clicking IgnoreMissingModButton must invoke onIgnore callback");
        Require(menu!.GetNodeOrNull<Control>("MidRunJoinMissingModModal") == null,
            "Clicking IgnoreMissingModButton must close the warning modal");
        langOverrideProp.SetValue(null, null);

        // 5b. Combat-start save guard on ConfirmButton click: flowPicker stays selectable, clicking ConfirmButton
        //     with a catch-up flow blocks lobby creation and displays the error message in StatusLabel.
        var combatStartSave = CloneRun(checkpoint);
        combatStartSave.PreFinishedRoom = null;
        var combatStartDialog = ShiftLoad(menu!, combatStartSave);
        var combatFlowPicker = combatStartDialog.FindChild("CatchUpFlowPicker", true, false) as OptionButton;
        Require(combatFlowPicker != null && !combatFlowPicker.Disabled,
            "CatchUpFlowPicker should stay selectable on combat-start save (blocking happens on Confirm)");
        var combatInput = combatStartDialog.FindChild("GuestIdInput", true, false) as LineEdit;
        combatInput!.Text = "3";
        (combatStartDialog.FindChild("ConfirmButton", true, false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
        Require(menu!.GetNodeOrNull<Control>("MidRunJoinRosterModal") != null,
            "Combat-start save with catch-up must block lobby creation and keep modal open");
        var combatStatus = combatStartDialog.FindChild("StatusLabel", true, false) as Label;
        Require(combatStatus != null && (combatStatus.Text.Contains("战斗开始", StringComparison.Ordinal) || combatStatus.Text.Contains("start of combat", StringComparison.OrdinalIgnoreCase)),
            $"Expected combat-start blocked message in StatusLabel, got: {combatStatus?.Text}");
        (combatStartDialog.FindChild("CancelButton", true, false) as Button)?.EmitSignal(BaseButton.SignalName.Pressed);

        // 6. In-game performance / anti-stutter regression budgets (modal open, 30-floor late-game catch-up, SafeGetEntry)
        {
            // 6a. Roster modal open latency
            var perfSw = Stopwatch.StartNew();
            var perfModal = ShiftLoad(menu!, checkpoint);
            perfSw.Stop();
            double rosterModalMs = perfSw.Elapsed.TotalMilliseconds;
            (perfModal.FindChild("CancelButton", true, false) as Button)?.EmitSignal(BaseButton.SignalName.Pressed);
            Require(rosterModalMs < 250.0, $"Roster modal open too slow: {rosterModalMs:F1} ms (budget < 250 ms)");

            // 6b. Missing-mod warning modal open latency (4 missing peers)
            var fourMissing = new List<MidRunJoin.MissingModPeerInfo>
            {
                new(2, "TeammateA", MidRunJoin.MissingModPeerRole.ExistingTeammate),
                new(3, "GuestB", MidRunJoin.MissingModPeerRole.NewGuest),
                new(4, "GuestC", MidRunJoin.MissingModPeerRole.NewGuest),
                new(5, "RestoredD", MidRunJoin.MissingModPeerRole.RestoredGuest)
            };
            perfSw.Restart();
            var perfWarn = (Control)showOrRefresh.Invoke(null, [menu!, fourMissing, (Action)(() => { })])!;
            perfSw.Stop();
            double warnModalMs = perfSw.Elapsed.TotalMilliseconds;
            (perfWarn.FindChild("IgnoreMissingModButton", true, false) as Button)?.EmitSignal(BaseButton.SignalName.Pressed);
            Require(warnModalMs < 100.0, $"Missing-mod modal open too slow: {warnModalMs:F1} ms (budget < 100 ms)");

            // 6c. Late-game 30-floor HistoryBell BuildRewards & BuildSafeSyncRewards latency
            var lateRun = CloneRun(backfillCheck);
            var act0 = lateRun.MapPointHistory[0];
            for (int f = 0; f < 28; f++)
            {
                var pt = (f % 7) switch
                {
                    0 or 1 or 2 => MapPointType.Monster,
                    3 => MapPointType.Elite,
                    4 => MapPointType.RestSite,
                    5 => MapPointType.Treasure,
                    _ => MapPointType.Unknown
                };
                var rt = pt switch
                {
                    MapPointType.Elite => RoomType.Elite,
                    MapPointType.Monster => RoomType.Monster,
                    MapPointType.RestSite => RoomType.RestSite,
                    MapPointType.Treasure => RoomType.Treasure,
                    _ => RoomType.Event
                };
                var e = new MapPointHistoryEntry { MapPointType = pt };
                e.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = rt });
                e.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 1, MaxHp = 80, CurrentHp = 70 });
                e.PlayerStats.Add(new PlayerMapPointHistoryEntry { PlayerId = 2, MaxHp = 80, CurrentHp = 70 });
                act0.Add(e);
            }
            var lateState = RunState.FromSerializable(lateRun);
            var lateGuest = lateState.Players.First(p => p.NetId == 3);
            var bellFlow = (HistoryBellCatchUpFlow)CatchUpRegistry.Default;
            perfSw.Restart();
            var fullLateRewards = bellFlow.BuildRewards(lateState, lateGuest);
            perfSw.Stop();
            double buildFullMs = perfSw.Elapsed.TotalMilliseconds;
            perfSw.Restart();
            var safeLateRewards = bellFlow.BuildSafeSyncRewards(lateState, lateGuest, isRestored: false);
            perfSw.Stop();
            double buildSafeMs = perfSw.Elapsed.TotalMilliseconds;
            Require(fullLateRewards.Count > 5 && safeLateRewards.Count > 5, "30-floor catch-up produced too few rewards");
            Require(buildFullMs < 150.0, $"30-floor BuildRewards too slow: {buildFullMs:F1} ms (budget < 150 ms)");
            Require(buildSafeMs < 150.0, $"30-floor BuildSafeSyncRewards too slow: {buildSafeMs:F1} ms (budget < 150 ms)");

            // 6d. HistorySafety.SafeGetEntry hot path (1000 calls on missing player)
            var sampleEntry = lateState.MapPointHistory[0][0];
            for (int i = 0; i < 50; i++) _ = sampleEntry.GetEntry(999);
            perfSw.Restart();
            for (int i = 0; i < 1000; i++) _ = sampleEntry.GetEntry(999);
            perfSw.Stop();
            double safeGet1kMs = perfSw.Elapsed.TotalMilliseconds;
            Require(safeGet1kMs < 15.0, $"HistorySafety.SafeGetEntry x1000 too slow: {safeGet1kMs:F2} ms (budget < 15 ms)");

            Log.Info($"[MidRunJoinSmoke] PERF PASS: RosterModal={rosterModalMs:F1}ms, WarnModal={warnModalMs:F1}ms, BuildFull30F={buildFullMs:F1}ms, BuildSafe30F={buildSafeMs:F1}ms, SafeGetEntry1k={safeGet1kMs:F2}ms");
        }

        Log.Info($"[MidRunJoinSmoke] PASS: MultiGuestDialog + MultiRemoveGUI + SchemeB ({expectedGuest3Char}, {expectedGuest4Char}, {checkCount} checks)");
    }

    private static Control ShiftLoad(NMultiplayerSubmenu menu, SerializableRun checkpoint)
    {
        var openDialog = AccessTools.Method(typeof(MidRunJoin.Entry).Assembly.GetType("MidRunJoin.JoinLobby")!, "OpenGuestDialog")!;
        openDialog.Invoke(null, [menu, checkpoint]);
        return menu.GetNode<Control>("MidRunJoinRosterModal");
    }

    private static SerializableRun CreateMapCheckpoint(ulong[] playerIds, int ascension, int[]? hostGoldPerFloor = null)
    {
        Player[] players = playerIds.Select(id => Player.CreateForNewRun<Ironclad>(UnlockState.none, id)).ToArray();
        var acts = ActModel.GetDefaultList().Select(a => a.ToMutable()).ToList();
        var state = CreateRunStateCompat(players, acts, ascension, "MIDJOIN");
        GenerateActRoomsCompat(state);
        foreach (var player in players)
            player.PopulateRelicGrabBagIfNecessary(state.Rng.UpFront);
        var map = SerializableActMap.FromActMap(state.Act.CreateMap(state, false));
        var savedActs = state.Acts.Select(a => a.ToSave()).ToList();
        savedActs[0].SavedMap = map;

        var floor1 = new MapPointHistoryEntry(MapPointType.Ancient, state);
        floor1.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = RoomType.Event, ModelId = ModelDb.Event<Neow>().Id });
        foreach (var ps in floor1.PlayerStats) { ps.MaxHp = 80; ps.CurrentHp = 80; }
        if (hostGoldPerFloor is { Length: > 0 })
            floor1.GetEntry(playerIds[0]).GoldGained = hostGoldPerFloor[0];

        var floor2 = new MapPointHistoryEntry(MapPointType.Monster, state);
        floor2.Rooms.Add(new MapPointRoomHistoryEntry { RoomType = RoomType.Monster });
        foreach (var ps in floor2.PlayerStats) { ps.MaxHp = 80; ps.CurrentHp = 80; }
        if (hostGoldPerFloor is { Length: > 1 })
            floor2.GetEntry(playerIds[0]).GoldGained = hostGoldPerFloor[1];

        return new SerializableRun
        {
            SchemaVersion = SaveManager.Instance.GetLatestSchemaVersion<SerializableRun>(),
            Players = players.Select(p => p.ToSerializable()).ToList(),
            Acts = savedActs,
            GameMode = GameMode.Standard,
            Ascension = ascension,
            PreFinishedRoom = new SerializableRoom { RoomType = RoomType.Monster, IsPreFinished = true },
            VisitedMapCoords = [map.StartingPoint.Coord, map.Points.First(p => p.PointType == MapPointType.Monster).Coord],
            MapPointHistory = [[floor1, floor2]],
            SerializableRng = state.Rng.ToSerializable(),
            SerializableOdds = state.Odds.ToSerializable(),
            SerializableSharedRelicGrabBag = state.SharedRelicGrabBag.ToSerializable()
        };
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NMultiplayerLoadGameScreen), "_Process")]
    private static void CheckLobby(NMultiplayerLoadGameScreen __instance, LoadRunLobby? ____runLobby)
    {
        if (lobbyChecked || ____runLobby is not { } lobby)
            return;
        lobbyChecked = true;
        var original = lobby.Players.ToArray();
        try
        {
            var restored = RunState.FromSerializable(lobby.Run);
            Require(restored.Players.Count == 4, $"Lobby run expected 4 players, got {restored.Players.Count}");
            Require(restored.Players[2].Character.Id.Entry == expectedGuest3Char,
                $"Lobby guest 3 char expected {expectedGuest3Char}, got {restored.Players[2].Character.Id.Entry}");
            Require(restored.Players[3].Character.Id.Entry == expectedGuest4Char,
                $"Lobby guest 4 char expected {expectedGuest4Char}, got {restored.Players[3].Character.Id.Entry}");

            void SetLobby(params (ulong id, bool ready)[] entries)
            {
                lobby.Players.Clear();
                foreach (var (id, ready) in entries)
                    lobby.Players.Add(new LoadRunLobbyPlayer { id = id, isReady = ready });
            }

            SetLobby((1, true), (2, true), (3, true));
            Require(!lobby.IsAboutToBeginGame(), "Missing guest 4 accepted");

            SetLobby((1, true), (2, true), (3, true), (5, true));
            Require(!lobby.IsAboutToBeginGame(), "Wrong guest 4 ID accepted");

            SetLobby((1, true), (2, true), (3, true), (4, false));
            Require(!lobby.IsAboutToBeginGame(), "Unready guest 4 accepted");

            SetLobby((1, true), (2, true), (3, false), (4, true));
            Require(!lobby.IsAboutToBeginGame(), "Unready guest 3 accepted");

            SetLobby((1, true), (2, true), (3, true), (4, true));
            Require(lobby.IsAboutToBeginGame(), "Complete 4P ready roster rejected");

            // Verify host mod-presence logic on live LoadRunLobby:
            // 1) Existing teammate (seat 2) without MidRunJoin must be COMPLETELY IGNORED (no check, no popup, no marker changes).
            var processPeerVersion = AccessTools.Method(AccessTools.TypeByName("MidRunJoin.MissingModWarning"), "ProcessPeerVersionOnHost")!;
            int? guest3MarkerBefore = lobby.Run.Players[2].Relics[0].FloorAddedToDeck;
            var unmoddedPeer = MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo.LocalDefault();
            unmoddedPeer.gameplayAffectingMods = [];
            unmoddedPeer.otherMods = [];
            Require(!(bool)processPeerVersion.Invoke(null, [lobby, 2UL, (MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo?)unmoddedPeer])!,
                "Existing teammate without MidRunJoin must NOT raise host warning popup");
            Require(lobby.Run.Players[2].Relics[0].FloorAddedToDeck == guest3MarkerBefore && guest3MarkerBefore == 244,
                "Existing teammate check must leave guest 3 Safe-Sync marker (244) untouched");
            Require(__instance.GetNodeOrNull<Control>("MidRunJoinMissingModModal") == null,
                "Existing teammate without MidRunJoin must NOT attach warning modal");
            Require(lobby.IsAboutToBeginGame(), "Existing teammate without MidRunJoin must NOT block IsAboutToBeginGame");

            // 2) Newly joined guest (seat 3) WITH compatible latest MidRunJoin-0.5.6 among many shuffled mods must NOT warn.
            var moddedGuest3 = MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo.LocalDefault();
            moddedGuest3.gameplayAffectingMods = ["ModA-1.0.0", "ModB-2.0.0"];
            moddedGuest3.otherMods = ["ZMod-1.0.0", "MidRunJoin-0.5.6", "AMod-3.0.0"];
            Require(!(bool)processPeerVersion.Invoke(null, [lobby, 3UL, (MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo?)moddedGuest3])!,
                "Guest 3 with compatible MidRunJoin-0.5.6 must NOT raise warning");

            // 2b) Newly joined guest (seat 4) with older MidRunJoin-0.5.5 MUST warn (minimum version bumped to 0.5.6).
            var oldGuest4 = MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo.LocalDefault();
            oldGuest4.gameplayAffectingMods = [];
            oldGuest4.otherMods = ["MidRunJoin-0.5.5"];
            Require((bool)processPeerVersion.Invoke(null, [lobby, 4UL, (MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo?)oldGuest4])!,
                "Guest 4 with older MidRunJoin-0.5.5 must raise host warning");
            Require(lobby.Run.Players[3].Relics[0].FloorAddedToDeck == 1,
                "Incompatible guest 4 catch-up marker must be cleared to 1");
            Require(lobby.Run.Players[2].Relics[0].FloorAddedToDeck == 244,
                "Compatible guest 3 Safe-Sync marker must stay intact when guest 4 is incompatible");

            // 3) Newly joined guest (seat 4) with ONLY decoy MidRunJoinSmoke-1.0.0 MUST warn & block until ignored.
            var decoyGuest4 = MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo.LocalDefault();
            decoyGuest4.gameplayAffectingMods = [];
            decoyGuest4.otherMods = ["MidRunJoinSmoke-1.0.0", "OtherUi-2.0.0"];
            Require((bool)processPeerVersion.Invoke(null, [lobby, 4UL, (MegaCrit.Sts2.Core.Multiplayer.PeerVersionInfo?)decoyGuest4])!,
                "Guest 4 with only decoy MidRunJoinSmoke must raise host warning");
            var liveWarnModal = __instance.GetNodeOrNull<Control>("MidRunJoinMissingModModal");
            Require(liveWarnModal != null, "Warning modal must appear for unmodded newly joining guest 4");
            Require(!lobby.IsAboutToBeginGame(), "Unacknowledged missing-mod guest 4 must block IsAboutToBeginGame");
            (liveWarnModal!.FindChild("IgnoreMissingModButton", true, false) as Button)!.EmitSignal(BaseButton.SignalName.Pressed);
            Require(lobby.IsAboutToBeginGame(), "Acknowledging missing-mod warning must unblock IsAboutToBeginGame");

            // Verify non-expanded (vanilla) run passthrough
            var expandedField = AccessTools.Field(AccessTools.TypeByName("MidRunJoin.JoinLobby"), "Expanded");
            var table = expandedField.GetValue(null)!;
            var removeMethod = table.GetType().GetMethod("Remove", [typeof(SerializableRun)])!;
            Require((bool)removeMethod.Invoke(table, [lobby.Run])!, "Expanded table did not contain lobby.Run");
            SetLobby((1, true), (2, true), (3, true), (4, true));
            Require(lobby.IsAboutToBeginGame(), "Non-expanded lobby passthrough broken");

            Log.Info($"[MidRunJoinSmoke] PASS: 4P LobbyMatrix + Passthrough ({checkCount} total checks)");
            Log.Info("[MidRunJoinSmoke] PASS");
            __instance.GetTree().Quit(0);
        }
        catch (Exception e)
        {
            Log.Error($"[MidRunJoinSmoke] FAIL: {e}");
            __instance.GetTree().Quit(1);
        }
        finally
        {
            lobby.Players.Clear();
            lobby.Players.AddRange(original);
        }
    }

    private static RunState CreateRunStateCompat(Player[] players, List<ActModel> acts, int ascension, string seed)
    {
        var modifiers = Array.Empty<ModifierModel>();
        foreach (var m in typeof(RunState).GetMethods(BindingFlags.Public | BindingFlags.Static)
                     .Where(m => m.Name == nameof(RunState.CreateForNewRun)))
        {
            var ps = m.GetParameters();
            var args = new object?[ps.Length];
            bool ok = true;
            for (int i = 0; i < ps.Length; i++)
            {
                var pt = ps[i].ParameterType;
                if (pt.IsAssignableFrom(typeof(Player[]))) args[i] = players;
                else if (pt.IsAssignableFrom(typeof(List<ActModel>))) args[i] = acts;
                else if (pt.IsAssignableFrom(typeof(ModifierModel[]))) args[i] = modifiers;
                else if (pt == typeof(GameMode)) args[i] = GameMode.Standard;
                else if (pt == typeof(bool)) args[i] = false;
                else if (pt == typeof(int)) args[i] = ascension;
                else if (pt == typeof(string)) args[i] = seed;
                else if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else if (!pt.IsValueType || Nullable.GetUnderlyingType(pt) != null) args[i] = null;
                else { ok = false; break; }
            }
            if (ok)
                return (RunState)m.Invoke(null, args)!;
        }
        throw new MissingMethodException("No compatible RunState.CreateForNewRun overload found.");
    }

    private static void GenerateActRoomsCompat(RunState state)
    {
        var m1 = AccessTools.Method(typeof(ActModel), "GenerateRooms", [typeof(RunState)]);
        if (m1 != null)
        {
            foreach (var act in state.Acts)
                m1.Invoke(act, [state]);
            return;
        }
        var m3 = AccessTools.Method(typeof(ActModel), "GenerateRooms",
            [typeof(MegaCrit.Sts2.Core.Random.Rng), typeof(UnlockState), typeof(bool)]);
        if (m3 != null)
        {
            foreach (var act in state.Acts)
                m3.Invoke(act, [state.Rng.UpFront, UnlockState.none, false]);
            return;
        }
        throw new MissingMethodException("No compatible ActModel.GenerateRooms overload found.");
    }

    private static void Require(bool condition, string error)
    {
        checkCount++;
        if (!condition)
            throw new InvalidOperationException(error);
    }

    private sealed class TestCustomFlow : ICatchUpFlow
    {
        public string Id => "test_custom";
        public string DisplayName => "Custom Test Flow";
        public string Description => "Test";
        public List<Reward> BuildRewards(RunState state, Player guest) => [];
    }
}
