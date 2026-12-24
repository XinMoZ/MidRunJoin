using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Factories;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace MidRunJoin.CatchUp;

/// <summary>
/// Default catch-up flow:
/// Scans all visited rooms in MapPointHistory and delegates combat drops to STS2's native
/// <see cref="RewardsSet"/> room reward generator + <see cref="Hook.ModifyRewards"/> (so vanilla
/// and modded modifiers such as Vintage / BigGameHunter / custom reward hooks apply naturally),
/// then merges all generated rewards into a single reward screen for the joining player:
/// - Monster/Elite/Boss combats: native encounter Gold + Card/Relic/Potion/modded drops (+ CardRemoval per Boss)
/// - Unknown / Shop: +10 Gold each
/// - Treasure: rolled Treasure Gold + random RelicReward
/// - RestSite: floor(count / 2) CardUpgradeReward
/// - Ancient: 1 native "choose 1 of 3" AncientRelicChoiceReward per visited Ancient
/// All Gold is merged into a single GoldReward slot, and PotionRewards are capped to the player's potion slots.
/// </summary>
public sealed class HistoryBellCatchUpFlow : ICatchUpFlow
{
    public const string FlowId = "history_bell";

    private static readonly MethodInfo? GenerateRewardsForMethod =
        AccessTools.Method(typeof(RewardsSet), "GenerateRewardsFor", [typeof(Player), typeof(AbstractRoom)]);

    public string Id => FlowId;
    public string DisplayName => ModLoc.FlowHistoryBellName;
    public string Description => ModLoc.FlowHistoryBellDesc;

    public List<Reward> BuildRewards(RunState state, Player guest) =>
        BuildRewardsCore(state, guest, excludePlayerPresentId: null);

    public List<Reward> BuildDeltaRewards(RunState state, Player guest) =>
        BuildRewardsCore(state, guest, excludePlayerPresentId: guest.NetId);

    /// <summary>
    /// Strictly seed-deterministic Safe-Sync reward generation used for all mid-run catch-up deliveries.
    /// Every reward category (Gold, Relics, Ancients, Potions, Cards) uses isolated seed-derived
    /// <see cref="MegaCrit.Sts2.Core.Random.Rng"/> streams keyed by <c>(StringSeed, guest.NetId, isRestored)</c>
    /// so neither <see cref="Player.PlayerRng"/>, <see cref="Player.PlayerOdds"/>, nor live grab bags are mutated,
    /// guaranteeing 100% identical rewards across SL reloads and zero conflicts with <c>PreFinishedRoom</c>.
    /// </summary>
    public List<Reward> BuildSafeSyncRewards(RunState state, Player guest, bool isRestored)
    {
        ulong? excludeId = isRestored ? guest.NetId : null;
        var counts = CatchUpHistoryScanner.Scan(state, excludeId);
        var breakdown = HistoryBellFormula.Compute(counts);
        string seed = state.Rng.StringSeed;
        string streamPrefix = isRestored
            ? $"MidRunJoin.CatchUp.Delta.{guest.NetId}"
            : $"MidRunJoin.CatchUp.Fresh.{guest.NetId}";

        var goldRng = Compat.CreateDeterministicRng(seed, 0, $"{streamPrefix}.Gold");
        var relicRng = Compat.CreateDeterministicRng(seed, 0, $"{streamPrefix}.Relics");
        var relicBagRng = Compat.CreateDeterministicRng(seed, 0, $"{streamPrefix}.RelicBag");
        var potionRollRng = Compat.CreateDeterministicRng(seed, 0, $"{streamPrefix}.PotionRoll");

        int totalGold = breakdown.FlatBonusGold;
        var visitedCombats = CatchUpHistoryScanner.GetVisitedCombatRooms(state, excludeId);
        var cardRewards = new List<Reward>();
        int relicCount = counts.TreasureRooms;
        int potionCount = 0;

        for (int combatIdx = 0; combatIdx < visitedCombats.Count; combatIdx++)
        {
            var (roomType, encounterId) = visitedCombats[combatIdx];
            var (minGold, maxGoldExclusive) = ResolveCombatGoldRange(roomType, encounterId);
            totalGold += minGold < maxGoldExclusive
                ? goldRng.NextInt(minGold, maxGoldExclusive)
                : minGold;

            // Bind each CardReward to its own seed-derived Rng via CardCreationOptions.WithRngOverride
            // and CardCreationSource.Other so CardFactory.RollForRarity uses RollWithBaseOdds (exact room
            // rarity table) and NEVER reads or mutates guest.PlayerRng / guest.PlayerOdds.CardRarity.
            var cardRng = Compat.CreateDeterministicRng(seed, combatIdx, $"{streamPrefix}.Card");
            var rarityOdds = roomType switch
            {
                RoomType.Elite => CardRarityOddsType.EliteEncounter,
                RoomType.Boss => CardRarityOddsType.BossEncounter,
                _ => CardRarityOddsType.RegularEncounter
            };
            var cardOpts = Compat.WithRngOverrideIfSupported(
                Compat.WithIsFromCombatIfSupported(
                    new CardCreationOptions([guest.Character.CardPool], CardCreationSource.Other, rarityOdds)),
                cardRng);
            var cardReward = Compat.CreateCardReward(cardOpts, 3, guest);
            cardReward.SetRng(cardRng);
            cardRewards.Add(cardReward);

            if (roomType == RoomType.Elite)
                relicCount++;

            if (potionCount < Math.Max(1, guest.MaxPotionCount) && potionRollRng.NextFloat() < 0.40f)
                potionCount++;
        }

        for (int i = 0; i < counts.TreasureRooms; i++)
            totalGold += goldRng.NextInt(HistoryBellFormula.TreasureGoldMin, HistoryBellFormula.TreasureGoldMaxExclusive);

        var rewards = new List<Reward>();

        if (totalGold > 0)
        {
            var goldReward = new GoldReward(totalGold, guest);
            goldReward.SetRng(goldRng);
            rewards.Add(goldReward);
        }

        // Build a fresh detached RelicGrabBag strictly from seed + guest's native character/shared pools
        // so PreFinishedRoom relic drops or SL timing can NEVER shift relic order, while excluding relics
        // already owned by the guest.
        var excludedRelics = new HashSet<ModelId>(guest.Relics.Select(r => r.Id));
        var detachedGrabBag = BuildDetachedSeededRelicGrabBag(guest, relicBagRng);
        for (int i = 0; i < relicCount; i++)
        {
            var rarity = RelicFactory.RollRarity(relicRng);
            var chosen = detachedGrabBag.PullFromFront(rarity, r => !excludedRelics.Contains(r.Id), state)
                         ?? RelicFactory.FallbackRelic;
            excludedRelics.Add(chosen.Id);
            rewards.Add(new RelicReward(chosen.ToMutable(), guest));
        }

        var visitedAncientIds = CatchUpHistoryScanner.GetVisitedAncientIds(state, excludeId);
        int ancientChoiceCount = 0;
        if (visitedAncientIds.Count > 0)
        {
            for (int aIdx = 0; aIdx < visitedAncientIds.Count; aIdx++)
            {
                var ancientId = visitedAncientIds[aIdx];
                var ancient = ResolveAncient(ancientId);
                var ancientRng = Compat.CreateDeterministicRng(seed, aIdx, $"{streamPrefix}.Ancient.{ancientId?.Entry ?? "UNKNOWN"}");
                var candidates = GenerateNativeAncientCandidates(ancient, state, guest, excludedRelics, ancientRng);
                if (candidates.Count > 0)
                {
                    rewards.Add(new AncientRelicChoiceReward(ancient, candidates, guest));
                    ancientChoiceCount++;
                }
            }
        }

        for (int i = 0; i < breakdown.CardRemovalRewards; i++)
            rewards.Add(new CardRemovalReward(guest));

        for (int i = 0; i < potionCount; i++)
        {
            var potionRng = Compat.CreateDeterministicRng(seed, i, $"{streamPrefix}.Potion");
            var potionReward = new PotionReward(guest);
            potionReward.SetRng(potionRng);
            rewards.Add(potionReward);
        }

        rewards.AddRange(cardRewards);

        Log.Info($"[MidRunJoin] HistoryBell built {rewards.Count} safe-sync reward(s) for guest {guest.NetId} (restored={isRestored}): gold={totalGold}, relics={relicCount}+{ancientChoiceCount} ancient(1-of-3), potions={potionCount}, removals={breakdown.CardRemovalRewards}, cards={cardRewards.Count}");
        return rewards;
    }

    private static (int Min, int MaxExclusive) ResolveCombatGoldRange(RoomType roomType, ModelId? encounterId)
    {
        try
        {
            var encounter = ResolveEncounter(roomType, encounterId);
            if (encounter != null && encounter.MaxGoldReward >= encounter.MinGoldReward && encounter.MaxGoldReward > 0)
                return (Math.Max(0, encounter.MinGoldReward), encounter.MaxGoldReward + 1);
        }
        catch
        {
            // Fall through to formula defaults.
        }

        return roomType switch
        {
            RoomType.Elite => (HistoryBellFormula.EliteGoldMin, HistoryBellFormula.EliteGoldMaxExclusive),
            RoomType.Boss => (HistoryBellFormula.BossGoldMin, HistoryBellFormula.BossGoldMaxExclusive),
            _ => (HistoryBellFormula.MonsterGoldMin, HistoryBellFormula.MonsterGoldMaxExclusive)
        };
    }

    /// <summary>
    /// Populates a detached <see cref="RelicGrabBag"/> using STS2's native per-character and shared relic
    /// pools with a strictly seed-derived <see cref="Rng"/>, completely independent of live grab-bag mutations.
    /// </summary>
    private static RelicGrabBag BuildDetachedSeededRelicGrabBag(Player guest, Rng bagRng)
    {
        var fresh = new RelicGrabBag();
        fresh.Populate(guest, bagRng);
        return fresh;
    }

    private List<Reward> BuildRewardsCore(RunState state, Player guest, ulong? excludePlayerPresentId)
    {
        var counts = CatchUpHistoryScanner.Scan(state, excludePlayerPresentId);
        var breakdown = HistoryBellFormula.Compute(counts);
        var rng = guest.PlayerRng.Rewards;

        int totalGold = breakdown.FlatBonusGold;
        var relicRewards = new List<Reward>();
        var potionRewards = new List<Reward>();
        var cardAndOtherRewards = new List<Reward>();

        // 1. Combat rooms: invoke STS2's native room reward generation + Hook.ModifyRewards per visited combat
        var visitedCombats = CatchUpHistoryScanner.GetVisitedCombatRooms(state, excludePlayerPresentId);
        foreach (var (roomType, encounterId) in visitedCombats)
        {
            var roomRewards = GenerateNativeCombatRoomRewards(state, guest, roomType, encounterId);
            foreach (var reward in roomRewards)
            {
                if (reward is GoldReward gold)
                {
                    if (!gold.IsPopulated)
                        gold.Populate();
                    totalGold += Math.Max(0, gold.Amount);
                }
                else if (reward is PotionReward)
                {
                    if (potionRewards.Count < Math.Max(1, guest.MaxPotionCount))
                        potionRewards.Add(reward);
                }
                else if (reward is RelicReward)
                {
                    relicRewards.Add(reward);
                }
                else
                {
                    cardAndOtherRewards.Add(reward);
                }
            }
        }

        // 2. Treasure rooms: rolled treasure gold + random relic
        for (int i = 0; i < counts.TreasureRooms; i++)
        {
            totalGold += rng.NextInt(HistoryBellFormula.TreasureGoldMin, HistoryBellFormula.TreasureGoldMaxExclusive);
            relicRewards.Add(new RelicReward(guest));
        }

        var rewards = new List<Reward>();

        // Merged Gold (1 single slot)
        if (totalGold > 0)
            rewards.Add(new GoldReward(totalGold, guest));

        // Relics (from native Elite drops, Treasures, and modifiers like Vintage)
        rewards.AddRange(relicRewards);

        // 3. Specific visited Ancients: 1 native "choose 1 of 3" reward per visited Ancient,
        //    generated via STS2's own AncientEventModel.GenerateInitialOptionsWrapper().
        var visitedAncientIds = CatchUpHistoryScanner.GetVisitedAncientIds(state, excludePlayerPresentId);
        int ancientChoiceCount = 0;
        if (visitedAncientIds.Count > 0)
        {
            var excludedIds = new HashSet<ModelId>(guest.Relics.Select(r => r.Id));
            foreach (var ancientId in visitedAncientIds)
            {
                var ancient = ResolveAncient(ancientId);
                var candidates = GenerateNativeAncientCandidates(ancient, state, guest, excludedIds, rng);
                if (candidates.Count > 0)
                {
                    rewards.Add(new AncientRelicChoiceReward(ancient, candidates, guest));
                    ancientChoiceCount++;
                }
            }
        }

        // 4. Card Upgrades (1 per 2 Rest Sites, floor)
        for (int i = 0; i < breakdown.CardUpgradeRewards; i++)
            rewards.Add(Compat.CreateCardUpgradeReward(guest));

        // 5. Card Removals (1 per Boss defeated)
        for (int i = 0; i < breakdown.CardRemovalRewards; i++)
            rewards.Add(new CardRemovalReward(guest));

        // 6. Native Potion drops (capped to player's potion slots)
        rewards.AddRange(potionRewards);

        // 7. Native Card drops & any custom modded rewards
        rewards.AddRange(cardAndOtherRewards);

        Log.Info($"[MidRunJoin] HistoryBell built {rewards.Count} merged reward(s) for guest {guest.NetId}: gold={totalGold}, relics={relicRewards.Count}+{ancientChoiceCount} ancient(1-of-3), potions={potionRewards.Count}, upgrades={breakdown.CardUpgradeRewards}, removals={breakdown.CardRemovalRewards}, cards/other={cardAndOtherRewards.Count}");
        return rewards;
    }

    private static List<Reward> GenerateNativeCombatRoomRewards(
        RunState state,
        Player guest,
        RoomType roomType,
        ModelId? encounterId)
    {
        try
        {
            var encounter = ResolveEncounter(roomType, encounterId);
            if (encounter != null && GenerateRewardsForMethod != null && RunManager.Instance != null)
            {
                var combatRoom = new CombatRoom(encounter.ToMutable(), state);
                var rewardsSet = new RewardsSet(guest);
                var generated = (List<Reward>)GenerateRewardsForMethod.Invoke(rewardsSet, [guest, combatRoom])!;
                Hook.ModifyRewards(state, guest, generated, combatRoom);
                return generated;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[MidRunJoin] Native room reward generation failed for {roomType} ({encounterId?.Entry ?? "default"}), using fallback: {ex.Message}");
        }

        // Fallback if RunManager.Instance is unavailable (e.g. detached offline tests)
        var fallback = new List<Reward>();
        var (minGold, maxGold) = roomType switch
        {
            RoomType.Elite => (HistoryBellFormula.EliteGoldMin, HistoryBellFormula.EliteGoldMaxExclusive - 1),
            RoomType.Boss => (HistoryBellFormula.BossGoldMin, HistoryBellFormula.BossGoldMaxExclusive - 1),
            _ => (HistoryBellFormula.MonsterGoldMin, HistoryBellFormula.MonsterGoldMaxExclusive - 1)
        };
        fallback.Add(new GoldReward(minGold, maxGold, guest));
        fallback.Add(Compat.CreateCardReward(Compat.WithIsFromCombatIfSupported(CardCreationOptions.ForRoom(guest, roomType)), 3, guest));
        if (roomType == RoomType.Elite)
            fallback.Add(new RelicReward(guest));
        return fallback;
    }

    private static EncounterModel? ResolveEncounter(RoomType roomType, ModelId? encounterId)
    {
        if (encounterId != null)
        {
            try
            {
                var byId = SaveUtil.EncounterOrDeprecated(encounterId);
                if (byId != null && byId.RoomType == roomType)
                    return byId;
            }
            catch
            {
                // Fall through to room-type default.
            }
        }

        return ModelDb.AllEncounters
            .Where(e => e.RoomType == roomType)
            .OrderBy(e => e.Id.Entry, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static AncientEventModel? ResolveAncient(ModelId? id)
    {
        if (id == null)
            return null;
        return ModelDb.AllAncients.FirstOrDefault(a => a.Id == id)
            ?? ModelDb.GetByIdOrNull<EventModel>(id) as AncientEventModel;
    }

    private static readonly MethodInfo? GenerateInitialOptionsWrapperMethod =
        AccessTools.Method(typeof(AncientEventModel), "GenerateInitialOptionsWrapper");

    /// <summary>
    /// Generates Ancient relic candidates for <paramref name="guest"/> using STS2's own
    /// <c>AncientEventModel.GenerateInitialOptionsWrapper()</c> (preserving Neow's 3-pool structure,
    /// per-character <c>IsAllowedAtNeow</c> / <c>AllowedOptions</c> filters, and seed RNG), falling
    /// back to <see cref="GetRelicPoolForAncient"/> if the event requires live room state.
    /// </summary>
    public static List<RelicModel> GenerateNativeAncientCandidates(
        AncientEventModel? ancient,
        RunState state,
        Player guest,
        HashSet<ModelId> excludedIds,
        Rng rng)
    {
        var candidates = new List<RelicModel>();
        if (ancient != null && GenerateInitialOptionsWrapperMethod != null)
        {
            try
            {
                var mutableAncient = (AncientEventModel)ancient.ToMutable();
                AccessTools.Property(typeof(EventModel), nameof(EventModel.Owner))?.SetValue(mutableAncient, guest);
                AccessTools.Property(typeof(EventModel), nameof(EventModel.Rng))?.SetValue(mutableAncient, rng);
                if (GenerateInitialOptionsWrapperMethod.Invoke(mutableAncient, null) is System.Collections.IEnumerable options)
                {
                    foreach (var obj in options)
                    {
                        var relicProp = obj?.GetType().GetProperty("Relic");
                        if (relicProp?.GetValue(obj) is RelicModel relic &&
                            !excludedIds.Contains(relic.Id) &&
                            relic.IsAllowed(state) &&
                            !candidates.Any(c => c.Id == relic.Id))
                        {
                            excludedIds.Add(relic.Id);
                            candidates.Add(relic.IsMutable ? relic : relic.ToMutable());
                            if (candidates.Count >= HistoryBellFormula.AncientRelicChoicesPerPick)
                                break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[MidRunJoin] Native GenerateInitialOptionsWrapper failed for Ancient {ancient.Id.Entry}, falling back to AllowedOptions pool: {ex.Message}");
            }
        }

        if (candidates.Count > 0)
            return candidates;

        var pool = GetRelicPoolForAncient(ancient, state, guest, excludedIds);
        int pickCount = Math.Min(HistoryBellFormula.AncientRelicChoicesPerPick, pool.Count);
        for (int i = 0; i < pickCount; i++)
        {
            int pick = rng.NextInt(pool.Count);
            var chosen = pool[pick];
            pool.RemoveAt(pick);
            excludedIds.Add(chosen.Id);
            candidates.Add(chosen);
        }
        return candidates;
    }

    public static List<RelicModel> GetRelicPoolForAncient(
        AncientEventModel? ancient,
        RunState state,
        Player guest,
        HashSet<ModelId> excludedIds)
    {
        var byId = new Dictionary<ModelId, RelicModel>();
        if (ancient != null)
        {
            try
            {
                var mutableAncient = (AncientEventModel)ancient.ToMutable();
                AccessTools.Property(typeof(EventModel), nameof(EventModel.Owner))?.SetValue(mutableAncient, guest);
                foreach (var opt in mutableAncient.AllPossibleOptions)
                {
                    var relic = opt.Relic;
                    if (relic == null || excludedIds.Contains(relic.Id) || byId.ContainsKey(relic.Id))
                        continue;
                    if (!relic.IsAllowed(state))
                        continue;
                    byId[relic.Id] = relic.IsMutable ? relic : relic.ToMutable();
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[MidRunJoin] Failed to inspect AllPossibleOptions for Ancient {ancient.Id.Entry}, falling back to global Ancient pool: {ex.Message}");
            }
        }

        if (byId.Count == 0)
        {
            foreach (var relic in ModelDb.AllRelics)
            {
                if (relic.Rarity == RelicRarity.Ancient && relic.IsAllowed(state) && !excludedIds.Contains(relic.Id))
                    byId[relic.Id] = relic.ToMutable();
            }
        }

        return byId.Values
            .OrderBy(r => r.Id.Entry, StringComparer.Ordinal)
            .ToList();
    }
}

/// <summary>
/// Minimal catch-up flow: no extra rewards; guest joins directly with starter kit.
/// </summary>
public sealed class NoneCatchUpFlow : ICatchUpFlow
{
    public const string FlowId = "none";

    public string Id => FlowId;
    public string DisplayName => ModLoc.FlowNoneName;
    public string Description => ModLoc.FlowNoneDesc;

    public List<Reward> BuildRewards(RunState state, Player guest) => new();
}

/// <summary>
/// Registry of available catch-up flows, enabling UI selection and future configuration/extensions.
/// </summary>
public static class CatchUpRegistry
{
    private static readonly List<ICatchUpFlow> _flows = new()
    {
        new HistoryBellCatchUpFlow(),
        new NoneCatchUpFlow()
    };

    public static IReadOnlyList<ICatchUpFlow> All => _flows;
    public static ICatchUpFlow Default => _flows[0];

    public static void Register(ICatchUpFlow flow)
    {
        if (flow == null) throw new ArgumentNullException(nameof(flow));
        if (string.IsNullOrWhiteSpace(flow.Id)) throw new ArgumentException("Flow Id cannot be empty.", nameof(flow));
        int existing = _flows.FindIndex(f => f.Id.Equals(flow.Id, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
            _flows[existing] = flow;
        else
            _flows.Add(flow);
    }

    public static ICatchUpFlow GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Default;
        return _flows.FirstOrDefault(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? Default;
    }

    public static int GetIndexById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return 0;
        int idx = _flows.FindIndex(f => f.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 ? idx : 0;
    }

    public static ICatchUpFlow GetByIndex(int index) =>
        index >= 0 && index < _flows.Count ? _flows[index] : Default;
}
