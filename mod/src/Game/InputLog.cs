using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>One input of the local player as the game received it (read-only prefixes on the entry points the UI calls).</summary>
public struct InputEvent
{
    public Verb Verb;
    public object? Source;
    public object? Target;
    public int Index;

    public override string ToString() => Verb + " " + (Source?.GetType().Name ?? "-") + " #" + Index;
}

/// <summary>
/// The local player's inputs since the last decision point, so that the advisor can tell the inference server which
/// action was taken at the previous asked decision (the server keeps the actor's per-game trackers: public history and
/// cycle bans). Every patch is a prefix that only records its arguments.
/// </summary>
public static class InputLog
{
    public static readonly List<InputEvent> Events = new List<InputEvent>(8);
    public static int PatchCount { get; private set; }

    public static void Install(Harmony h)
    {
        PatchCount = 0;
        Patch(h, typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue), nameof(PreEnqueue));
        Patch(h, typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor), nameof(PreMapVote));
        Patch(h, typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption), nameof(PreEventOption));
        Patch(h, typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption), nameof(PreRestOption));
        Patch(h, typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry), nameof(PrePurchase));
        Patch(h, typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward), nameof(PreReward));
        Patch(h, typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet), nameof(PreProceed));
        Patch(h, typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally), nameof(PreRelic));
        Patch(h, typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.SkipRelicLocally), nameof(PreRelicSkip));
        Patch(h, typeof(RunManager), nameof(RunManager.Proceed), nameof(PreProceed));
        Patch(h, typeof(RunManager), nameof(RunManager.ProceedFromTerminalRewardsScreen), nameof(PreProceed));
        Patch(h, typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.SetLocalPlayerReady), nameof(PreProceed));
        Patch(h, typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.SelectCard), nameof(PreRewardCard));
        Patch(h, typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.OnAlternateRewardSelected), nameof(PreRewardAlternative));
        Patch(h, typeof(NChooseABundleSelectionScreen), nameof(NChooseABundleSelectionScreen.ConfirmSelection), nameof(PreBundleConfirm));
        Patch(h, typeof(NChooseABundleSelectionScreen), nameof(NChooseABundleSelectionScreen.OnSkipButtonReleased), nameof(PreBundleSkip));
        Patch(h, typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked), nameof(PreCrystalCell));
        Patch(h, typeof(NTreasureRoom), nameof(NTreasureRoom.OnChestButtonReleased), nameof(PreOpenChest));
        Patch(h, typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked), nameof(PreEventOptionButton));
        Patch(h, typeof(NAbandonRunConfirmPopup), nameof(NAbandonRunConfirmPopup.OnNoButtonPressed), nameof(PreAbandonNo));
        Patch(h, typeof(NAbandonRunConfirmPopup), nameof(NAbandonRunConfirmPopup.OnYesButtonPressed), nameof(PreAbandonYes));
    }

    private static void Patch(Harmony h, Type type, string method, string prefix)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(type, method);
            if (target == null)
            {
                Log.Warn($"InputLog skipped missing target {type.Name}.{method}");
                return;
            }
            h.Patch(target, prefix: new HarmonyMethod(typeof(InputLog).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)));
            PatchCount++;
        }
        catch (Exception e)
        {
            Log.Warn($"InputLog patch {type.Name}.{method} failed: {e.Message}");
        }
    }

    private static void Add(Verb verb, object? source, object? target = null, int index = -1)
    {
        if (Events.Count < 64)
        {
            Events.Add(new InputEvent { Verb = verb, Source = source, Target = target, Index = index });
        }
    }

    private static void PreEnqueue(GameAction action)
    {
        switch (action)
        {
            case PlayCardAction pc:
                Add(Verb.PlayCard, pc.NetCombatCard.ToCardModel(), pc.Target);
                break;
            case UsePotionAction up:
                Add(Verb.UsePotion, up.Player, up.Player.Creature.CombatState?.GetCreature(up.TargetId), (int)up.PotionIndex);
                break;
            case DiscardPotionGameAction dp:
                Add(Verb.DiscardPotion, dp._player, null, (int)dp._potionSlotIndex);
                break;
            case EndPlayerTurnAction:
                Add(Verb.EndTurn, null);
                break;
        }
    }

    private static void PreMapVote(MapCoord coord) => Add(Verb.Travel, null, null, coord.row * 64 + coord.col);

    private static void PreEventOption(int index) => Add(Verb.ChooseOption, typeof(MegaCrit.Sts2.Core.Events.EventOption), null, index);

    private static void PreRestOption(int index) => Add(Verb.ChooseOption, typeof(MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption), null, index);

    private static void PrePurchase(MerchantEntry entry) => Add(Verb.ChooseOption, entry);

    private static void PreReward(Reward reward) => Add(Verb.ChooseOption, reward);

    private static void PreRelic(int? index) => Add(index.HasValue ? Verb.ChooseOption : Verb.Skip, typeof(RelicModel), null, index ?? -1);

    private static void PreRelicSkip() => Add(Verb.Skip, typeof(RelicModel));

    private static void PreProceed() => Add(Verb.Proceed, null);

    private static void PreRewardCard(NCardHolder cardHolder) => Add(Verb.PickOfferCard, cardHolder.CardNode?.Model);

    private static void PreRewardAlternative(NCardRewardSelectionScreen __instance, int index) =>
        Add(Verb.ChooseOption, index < __instance._extraOptions.Count ? __instance._extraOptions[index] : null);

    private static void PreBundleConfirm(NChooseABundleSelectionScreen __instance)
    {
        if (__instance._selectedBundle?.Bundle != null)
        {
            Add(Verb.ChooseOption, __instance._selectedBundle.Bundle);
        }
    }

    private static void PreBundleSkip() => Add(Verb.Skip, null);

    private static void PreCrystalCell(CrystalSphereMinigame __instance, CrystalSphereCell clickedCell)
    {
        if (clickedCell != null)
        {
            Add(Verb.CrystalClick, clickedCell, null, (int)__instance.CrystalSphereTool);
        }
    }

    private static void PreOpenChest() => Add(Verb.OpenChest, null);

    private static void PreEventOptionButton(NEventRoom __instance, EventOption option, int index)
    {
        if (option == null || option.IsLocked || !option.IsProceed || __instance._event == null || __instance._event.IsFinished)
        {
            return;
        }
        Add(Verb.ChooseOption, option, null, index);
    }

    private static void PreAbandonNo(NAbandonRunConfirmPopup __instance)
    {
        if (__instance._mainMenuNode == null)
        {
            Add(Verb.ChooseOption, typeof(ConfirmContext), null, 0);
        }
    }

    private static void PreAbandonYes(NAbandonRunConfirmPopup __instance)
    {
        if (__instance._mainMenuNode == null)
        {
            Add(Verb.ChooseOption, typeof(ConfirmContext), null, 1);
        }
    }

    /// <summary>
    /// The index in <paramref name="actions"/> (the asked decision's canonical list) of the single input recorded since,
    /// or -1 when there was none, several, or one that matches no action. Several inputs of one kind that the host
    /// counts as one action (PROCEED reaches more than one entry point) collapse.
    /// </summary>
    public static int Match(List<LegalAction> actions, List<InputEvent> events, out bool multiple)
    {
        multiple = false;
        InputEvent? first = null;
        int found = -1;
        foreach (InputEvent e in events)
        {
            int k = MatchOne(actions, e);
            // Ignore the secondary Proceed raised internally by a matched Skip or event option.
            if (k < 0 && found >= 0 && e.Verb == Verb.Proceed && !actions.Exists(a => a.Verb == Verb.Proceed))
            {
                continue;
            }
            if (first is not { } previous)
            {
                first = e;
                found = k;
                continue;
            }
            bool same = found >= 0 ? found == k : k < 0 && e.Verb == previous.Verb && e.Index == previous.Index
                && ReferenceEquals(e.Source, previous.Source) && ReferenceEquals(e.Target, previous.Target);
            if (!same)
            {
                multiple = true;
                return -1;
            }
        }
        return found;
    }

    private static int MatchOne(List<LegalAction> actions, InputEvent e)
    {
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != e.Verb)
            {
                continue;
            }
            bool ok = e.Verb switch
            {
                Verb.PlayCard => ReferenceEquals(a.Source.Object, e.Source) && (a.Target.IsNone ? e.Target == null : ReferenceEquals(a.Target.Object, e.Target)),
                Verb.UsePotion => a.Source.Index == e.Index && (a.Target.IsNone || ReferenceEquals(a.Target.Object, e.Target)),
                Verb.DiscardPotion => a.Source.Index == e.Index,
                Verb.EndTurn or Verb.Proceed or Verb.OpenChest => true,
                Verb.Travel => a.Source.Index == e.Index,
                Verb.PickOfferCard => ReferenceEquals(a.Source.Object, e.Source),
                Verb.Skip => true,
                Verb.CrystalClick => ReferenceEquals(a.Source.Object, e.Source) && a.Aux == e.Index,
                Verb.ChooseOption => e.Source is Type t
                    ? (t == typeof(ConfirmContext)
                        ? a.Source.Kind == RefKind.ConfirmChoice && a.Source.Index == e.Index
                        : a.Source.Object != null && t.IsInstanceOfType(a.Source.Object) && a.Source.Index == e.Index)
                    : ReferenceEquals(a.Source.Object, e.Source),
                _ => false,
            };
            if (ok)
            {
                return i;
            }
        }
        return -1;
    }
}
