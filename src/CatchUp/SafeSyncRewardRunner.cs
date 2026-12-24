using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

namespace MidRunJoin.CatchUp;

/// <summary>
/// Executes catch-up rewards locally for the joining guest without ever registering
/// a <see cref="RewardsSet"/> with <see cref="RewardsSetSynchronizer"/> or requiring
/// existing teammates to have MidRunJoin installed.
///
/// Every claimed reward is broadcast via STS2's native <see cref="RewardSynchronizer"/>
/// (<c>RewardObtainedMessage</c> / <c>CardRemovedMessage</c>), which is always active on every peer
/// — including completely unmodded vanilla teammates — eliminating <c>RewardsSetSynchronizer</c> Set ID
/// mismatches, join-order races, SL mode fallbacks, and <c>StateDivergence</c> checksum failures.
/// </summary>
[HarmonyPatch]
internal static class SafeSyncRewardRunner
{
    private static readonly FieldInfo? RelicRewardRelicField =
        AccessTools.Field(typeof(RelicReward), "_relic");

    private static readonly FieldInfo? CardRewardCardsField =
        AccessTools.Field(typeof(CardReward), "_cards");

    private static readonly PropertyInfo? RewardSuccessfullySelectedProp =
        AccessTools.Property(typeof(Reward), nameof(Reward.SuccessfullySelected));

    private static readonly FieldInfo? OverlayStackOverlaysField =
        AccessTools.Field(typeof(NOverlayStack), "_overlays");

    private static readonly FieldInfo? OverlayStackBackstopField =
        AccessTools.Field(typeof(NOverlayStack), "_backstop");

    private static readonly HashSet<Reward> ActiveRewards = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<RewardsSet> ActiveRewardsSets = new(ReferenceEqualityComparer.Instance);
    private static readonly HashSet<NRewardsScreen> ActiveScreens = new(ReferenceEqualityComparer.Instance);
    private static bool _roomExitedHooked;

    internal static bool IsSafeSyncReward(Reward? reward) =>
        reward != null && ActiveRewards.Contains(reward);

    internal static bool IsSafeSyncRewardsSet(RewardsSet? set) =>
        set != null && ActiveRewardsSets.Contains(set);

    internal static bool IsSafeSyncScreen(NRewardsScreen? screen) =>
        screen != null && ActiveScreens.Contains(screen);

    internal static bool IsTopOverlaySafeSyncScreen() =>
        NOverlayStack.Instance?.Peek() is NRewardsScreen top && ActiveScreens.Contains(top);

    internal static void ClearAllActive()
    {
        ActiveRewards.Clear();
        ActiveRewardsSets.Clear();
        ActiveScreens.Clear();
    }

    internal static RelicModel CloneRelicForSync(RelicModel relic)
    {
        if (!relic.IsMutable)
            return relic.ToMutable();

        try
        {
            return RelicModel.FromSerializable(relic.ToSerializable());
        }
        catch (Exception ex)
        {
            Log.Warn($"[MidRunJoin] Failed to roundtrip-clone relic {relic.Id.Entry}, falling back to ModelDb canonical copy: {ex.Message}");
            return ModelDb.GetByIdOrNull<RelicModel>(relic.Id)?.ToMutable() ?? relic;
        }
    }

    private static void EnsureRoomExitedHook()
    {
        if (_roomExitedHooked)
            return;
        var rm = RunManager.Instance;
        if (rm == null)
            return;
        rm.RoomExited += OnRoomExited;
        _roomExitedHooked = true;
    }

    private static void CloseActiveScreens(string reason)
    {
        try
        {
            foreach (var screen in ActiveScreens.ToList())
            {
                if (GodotObject.IsInstanceValid(screen))
                    NOverlayStack.Instance?.Remove(screen);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[MidRunJoin] SafeSync cleanup on {reason} encountered: {ex.Message}");
        }
        finally
        {
            ActiveRewards.Clear();
            ActiveRewardsSets.Clear();
            ActiveScreens.Clear();
        }
    }

    private static void OnRoomExited() => CloseActiveScreens("RoomExited");

    internal static async Task OfferAsync(RunState state, Player guest, List<Reward> safeRewards)
    {
        if (safeRewards.Count == 0)
            return;

        if (CombatManager.Instance.IsInProgress)
        {
            Log.Warn($"[MidRunJoin] SafeSyncRewardRunner skipped opening rewards for guest {guest.NetId} because combat is in progress.");
            return;
        }

        EnsureRoomExitedHook();

        // Construct RewardsSet and populate using our detached deterministic RNG without calling Offer() / BeginRewardsSet().
        var rewardsSet = new RewardsSet(guest, RunManager.Instance?.RewardsSetSynchronizer!);
        rewardsSet.WithCustomRewards(safeRewards);
        await rewardsSet.GenerateWithoutOffering();

        if (rewardsSet.Rewards.Count == 0)
            return;

        ActiveRewardsSets.Add(rewardsSet);
        foreach (var reward in rewardsSet.Rewards)
            ActiveRewards.Add(reward);

        if (TestMode.IsOn)
        {
            // Headless unit/fixture test path without Godot UI.
            try
            {
                foreach (var reward in rewardsSet.Rewards.ToList())
                    await SelectSafeSyncRewardAsync(reward);
            }
            finally
            {
                ActiveRewardsSets.Remove(rewardsSet);
                foreach (var reward in rewardsSet.Rewards)
                    ActiveRewards.Remove(reward);
            }
            return;
        }

        var screen = NRewardsScreen.ShowScreen(rewardsSet, isTerminal: false, state);
        if (screen == null)
        {
            ActiveRewardsSets.Remove(rewardsSet);
            foreach (var reward in rewardsSet.Rewards)
                ActiveRewards.Remove(reward);
            return;
        }

        ActiveScreens.Add(screen);
        var trackedRewards = rewardsSet.Rewards.ToList();
        screen.TreeExiting += () =>
        {
            ActiveScreens.Remove(screen);
            ActiveRewardsSets.Remove(rewardsSet);
            foreach (var r in trackedRewards)
                ActiveRewards.Remove(r);
        };

        Log.Info($"[MidRunJoin] SafeSyncRewardRunner opened local NRewardsScreen with {trackedRewards.Count} reward(s) for guest {guest.NetId} (detached from RewardsSetSynchronizer).");
    }

    internal static async Task<bool> SelectSafeSyncRewardAsync(Reward reward)
    {
        if (CombatManager.Instance.IsInProgress)
        {
            Log.Warn($"[MidRunJoin] SafeSyncRewardRunner blocked claiming {reward.GetType().Name} during active combat to prevent RewardSynchronizer error/desync.");
            CloseActiveScreens("ActiveCombatGuard");
            return false;
        }

        try
        {
            bool claimed = reward switch
            {
                GoldReward gold => await ClaimGoldAsync(gold),
                PotionReward potion => await ClaimPotionAsync(potion),
                RelicReward relic => await ClaimRelicAsync(relic),
                AncientRelicChoiceReward ancient => await ClaimAncientChoiceAsync(ancient),
                CardReward card => await ClaimCardAsync(card),
                CardRemovalReward removal => await ClaimCardRemovalAsync(removal),
                _ => await ClaimFallbackAsync(reward)
            };

            if (claimed)
                ActiveRewards.Remove(reward);
            return claimed;
        }
        catch (Exception ex)
        {
            Log.Error($"[MidRunJoin] SafeSyncRewardRunner failed to claim {reward.GetType().Name}: {ex}");
            return false;
        }
    }

    private static async Task<bool> ClaimGoldAsync(GoldReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        int amount = reward.Amount;
        bool ok = await reward.SelectUnsynchronized();
        if (ok && amount > 0 && !CombatManager.Instance.IsInProgress)
            RunManager.Instance?.RewardSynchronizer?.SyncLocalObtainedGold(amount);
        return ok;
    }

    private static async Task<bool> ClaimPotionAsync(PotionReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        bool ok = await reward.SelectUnsynchronized();
        if (ok && reward.ClaimedPotion != null && !CombatManager.Instance.IsInProgress)
            RunManager.Instance?.RewardSynchronizer?.SyncLocalObtainedPotion(reward.ClaimedPotion);
        return ok;
    }

    private static async Task<bool> ClaimRelicAsync(RelicReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        // Capture a clean pre-obtain mutable clone so remote peers receive the exact same
        // unmutated SerializableRelic before local RelicCmd.Obtain runs AfterObtained hooks.
        var populated = RelicRewardRelicField?.GetValue(reward) as RelicModel;
        RelicModel? syncCopy = populated != null ? CloneRelicForSync(populated) : null;

        bool ok = await reward.SelectUnsynchronized();
        if (!ok)
            return false;

        if (!CombatManager.Instance.IsInProgress)
        {
            var toSync = syncCopy ?? (reward.ClaimedRelic != null ? CloneRelicForSync(reward.ClaimedRelic) : null);
            if (toSync != null)
                RunManager.Instance?.RewardSynchronizer?.SyncLocalObtainedRelic(toSync);
        }
        return true;
    }

    private static async Task<bool> ClaimAncientChoiceAsync(AncientRelicChoiceReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        RelicModel? chosen;
        if (reward.Candidates.Count == 1 || TestMode.IsOn || NOverlayStack.Instance == null)
        {
            chosen = reward.Candidates[0];
        }
        else
        {
            var screen = NChooseARelicSelection.ShowScreen(reward.Candidates);
            if (screen == null)
                return false;
            foreach (var candidate in reward.Candidates)
                SaveManager.Instance?.MarkRelicAsSeen(candidate);
            var selected = await screen.RelicsSelected();
            chosen = selected?.FirstOrDefault();
        }

        if (chosen == null || CombatManager.Instance.IsInProgress)
            return false;

        var syncCopy = CloneRelicForSync(chosen);
        Log.Info($"[MidRunJoin] SafeSync player {reward.Player.NetId} chose {chosen.Id.Entry} from {reward.Ancient?.Id.Entry ?? "ANCIENT"} 1-of-{reward.Candidates.Count} reward.");
        var claimed = await RelicCmd.Obtain(chosen, reward.Player);
        if (!CombatManager.Instance.IsInProgress)
            RunManager.Instance?.RewardSynchronizer?.SyncLocalObtainedRelic(syncCopy);
        reward.SetSafeSyncClaimedRelic(claimed);
        SetSuccessfullySelected(reward, true);
        return true;
    }

    private static async Task<bool> ClaimCardAsync(CardReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        var cards = CardRewardCardsField?.GetValue(reward) as List<CardCreationResult>;
        if (cards == null || cards.Count == 0)
        {
            SetSuccessfullySelected(reward, true);
            return true;
        }

        int? chosenIndex;
        if (TestMode.IsOn || NOverlayStack.Instance == null)
        {
            chosenIndex = 0;
        }
        else
        {
            foreach (var entry in cards)
                SaveManager.Instance?.MarkCardAsSeen(entry.Card);

            // Include only the native "Skip" alternative so no relic/mod alternative can touch PlayerChoiceSynchronizer.
            var alternatives = CardRewardAlternative.Generate(reward)
                .Where(a => string.Equals(a.OptionId, "Skip", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var screen = NCardRewardSelectionScreen.ShowScreen(cards, alternatives);
            if (screen == null)
                return false;
            try
            {
                chosenIndex = await screen.OptionSelected();
            }
            finally
            {
                if (GodotObject.IsInstanceValid(screen))
                    NOverlayStack.Instance?.Remove(screen);
            }
        }

        if (CombatManager.Instance.IsInProgress)
            return false;

        if (!chosenIndex.HasValue || chosenIndex.Value < 0 || chosenIndex.Value >= cards.Count)
        {
            // Player skipped/dismissed the card selection screen; keep the reward button available like vanilla.
            return false;
        }

        var player = reward.Player;
        var chosenCard = cards[chosenIndex.Value].Card;
        if (chosenCard.Owner == null)
            player.RunState.AddCard(chosenCard, player);
        var addResult = await CardPileCmd.Add(chosenCard, PileType.Deck);
        var addedCard = addResult.cardAdded ?? chosenCard;

        // Record CardChoices in local history entry to mirror RewardSynchronizer.HandleRewardObtainedMessage.
        var historyEntry = player.RunState.CurrentMapPointHistoryEntry?.GetEntry(player.NetId);
        historyEntry?.CardChoices.Add(new CardChoiceHistoryEntry(addedCard, wasPicked: true));

        var sync = RunManager.Instance?.RewardSynchronizer;
        sync?.SyncLocalObtainedCard(addedCard);

        for (int i = 0; i < cards.Count; i++)
        {
            if (i == chosenIndex.Value)
                continue;
            var skippedCard = cards[i].Card;
            historyEntry?.CardChoices.Add(new CardChoiceHistoryEntry(skippedCard, wasPicked: false));
            sync?.SyncLocalSkippedCard(skippedCard);
        }

        SetSuccessfullySelected(reward, true);
        Log.Info($"[MidRunJoin] SafeSync player {player.NetId} obtained {addedCard.Id.Entry} from card reward.");
        return true;
    }

    private static async Task<bool> ClaimCardRemovalAsync(CardRemovalReward reward)
    {
        if (CombatManager.Instance.IsInProgress)
            return false;

        var sync = RunManager.Instance?.RewardSynchronizer;
        if (sync == null)
            return await reward.SelectUnsynchronized();

        // DoLocalCardRemoval sends vanilla CardRemovedMessage so all remote peers (including unmodded)
        // execute DoUnsyncedCardRemoval in lockstep with PlayerChoiceSynchronizer.
        bool ok = await sync.DoLocalCardRemoval();
        if (ok)
            SetSuccessfullySelected(reward, true);
        return ok;
    }

    private static async Task<bool> ClaimFallbackAsync(Reward reward)
    {
        Log.Warn($"[MidRunJoin] SafeSyncRewardRunner encountered unexpected reward type {reward.GetType().Name}; running unsynchronized.");
        return await reward.SelectUnsynchronized();
    }

    private static void SetSuccessfullySelected(Reward reward, bool value)
    {
        RewardSuccessfullySelectedProp?.SetValue(reward, value);
    }

    /// <summary>
    /// Ensures that when a post-combat <see cref="NRewardsScreen"/> (e.g. from <c>PreFinishedRoom</c>)
    /// is pushed onto <see cref="NOverlayStack"/> while a Safe-Sync mid-run join <see cref="NRewardsScreen"/>
    /// is already open, the join catch-up reward screen stays on the surface so the player always claims
    /// join catch-up rewards first and post-combat rewards second.
    /// </summary>
    internal static void EnsureSafeSyncScreenOnTopOfVanillaRewards(NOverlayStack stack, IOverlayScreen pushedScreen)
    {
        if (pushedScreen is not NRewardsScreen pushedRewards || IsSafeSyncScreen(pushedRewards))
            return;

        if (OverlayStackOverlaysField?.GetValue(stack) is not List<IOverlayScreen> overlays || overlays.Count < 2)
            return;

        NRewardsScreen? safeScreen = null;
        int safeIdx = -1;
        for (int i = overlays.Count - 1; i >= 0; i--)
        {
            if (overlays[i] is NRewardsScreen rs && IsSafeSyncScreen(rs) && GodotObject.IsInstanceValid(rs))
            {
                safeScreen = rs;
                safeIdx = i;
                break;
            }
        }

        if (safeScreen == null || safeIdx == overlays.Count - 1)
            return;

        // Only promote above other NRewardsScreen overlays, never above active selection modals (card/relic pickers).
        if (overlays[^1] != pushedScreen)
            return;

        pushedScreen.AfterOverlayHidden();
        overlays.RemoveAt(safeIdx);
        overlays.Add(safeScreen);

        stack.MoveChild(safeScreen, stack.GetChildCount() - 1);
        if (OverlayStackBackstopField?.GetValue(stack) is Control backstop && GodotObject.IsInstanceValid(backstop))
        {
            int targetBackstopIdx = Math.Max(0, safeScreen.GetIndex() - 1);
            stack.MoveChild(backstop, targetBackstopIdx);
        }

        safeScreen.AfterOverlayShown();
        ActiveScreenContext.Instance?.Update();
        Log.Info("[MidRunJoin] Promoted mid-run join catch-up NRewardsScreen above post-combat NRewardsScreen.");
    }

    // Intercept RewardsSetSynchronizer.SelectLocalReward for Safe-Sync rewards so
    // RewardSelectedMessage is NEVER broadcast to peers that did not create this RewardsSet.
    [HarmonyPrefix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward))]
    private static bool PrefixSelectLocalReward(Reward reward, ref Task<bool> __result)
    {
        if (!IsSafeSyncReward(reward))
            return true;

        __result = SelectSafeSyncRewardAsync(reward);
        return false;
    }

    // Intercept RewardsSetSynchronizer.IsRewardsSetCompleted(RewardsSet) so NRewardsScreen.UpdateScreenState
    // does not emit a false error when the final Safe-Sync reward is claimed.
    [HarmonyPrefix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.IsRewardsSetCompleted), [typeof(RewardsSet)])]
    private static bool PrefixIsRewardsSetCompleted(RewardsSet set, ref bool __result)
    {
        if (!IsSafeSyncRewardsSet(set))
            return true;

        __result = set.Rewards.All(r => r.SuccessfullySelected || !ActiveRewards.Contains(r));
        return false;
    }

    // Intercept RewardsSetSynchronizer.SkipLocalRewardsSet when dismissing a Safe-Sync NRewardsScreen
    // so RewardSetSkippedMessage is NEVER broadcast and RewardsSetSynchronizer never throws.
    [HarmonyPrefix, HarmonyPatch(typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet))]
    private static bool PrefixSkipLocalRewardsSet()
    {
        if (!IsTopOverlaySafeSyncScreen())
            return true;

        if (NOverlayStack.Instance?.Peek() is NRewardsScreen top)
            ActiveScreens.Remove(top);

        Log.Info("[MidRunJoin] SafeSyncRewardRunner dismissed local NRewardsScreen without touching RewardsSetSynchronizer.");
        return false;
    }

    // Close any open Safe-Sync reward overlay before an Event sub-combat or room-without-exit transition.
    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.EnterRoomWithoutExitingCurrentRoom))]
    private static void PrefixEnterRoomWithoutExitingCurrentRoom(AbstractRoom room)
    {
        if (ActiveScreens.Count > 0 || ActiveRewards.Count > 0)
            CloseActiveScreens($"EnterRoomWithoutExitingCurrentRoom({room?.RoomType})");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static void PrefixRunCleanUp()
    {
        if (ActiveScreens.Count > 0 || ActiveRewards.Count > 0)
            ClearAllActive();
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NOverlayStack), nameof(NOverlayStack.Push))]
    private static void PostfixOverlayPush(NOverlayStack __instance, IOverlayScreen screen)
    {
        try
        {
            EnsureSafeSyncScreenOnTopOfVanillaRewards(__instance, screen);
        }
        catch (Exception ex)
        {
            Log.Warn($"[MidRunJoin] PostfixOverlayPush failed: {ex.Message}");
        }
    }
}
