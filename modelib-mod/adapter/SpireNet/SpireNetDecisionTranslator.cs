using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Obs.Encoding;
using Sts2Headless;
using ModelibDecision = Sts2Headless.Decision;
using ModelibDecisionKind = Sts2Headless.DecisionKind;
using SpireDecision = SpireHost.Driver.Decision;
using SpireDecisionKind = SpireHost.Driver.DecisionKind;

namespace Modelib.Adapters.SpireNet;

internal readonly struct TranslatedSpireNetDecision
{
    public required SpireDecision Spire { get; init; }
    public required SpireNetActionMapResult Mapping { get; init; }
    public required bool UsedCardSelectFallback { get; init; }
}

/// <summary>
/// Translates a live Modelib <see cref="ModelibDecision"/> + live game state into the exact SpireNet
/// <see cref="SpireDecision"/> expected by <see cref="ObsEncoder"/> and builds the exact action mapping
/// via <see cref="SpireNetActionMapper"/>. Strictly read-only: never mutates game state or RNG.
/// </summary>
internal sealed class SpireNetDecisionTranslator
{
    private readonly SpireDecision _d = new();
    private readonly MapContext _map = new();
    private readonly CombatContext _combat = new();
    private readonly RewardContext _reward = new();
    private readonly CardRewardContext _cardReward = new();
    private readonly List<CardRewardAlternative> _exposedAlts = new(4);
    private readonly ShopContext _shop = new();
    private readonly RestContext _rest = new();
    private readonly TreasureContext _treasure = new();
    private readonly EventContext _event = new();
    private readonly CrystalContext _crystal = new();
    private readonly BundleContext _bundle = new();
    private readonly HookCache _hooks = new();

    private SpireNetCardSelectBridge.PromptState? _activeCardSelect;

    public void ResetTransientState() => _activeCardSelect = null;

    public TranslatedSpireNetDecision Translate(
        RunSession session,
        RunContext ctx,
        ObsEncoder classProvider,
        ModelibDecision modelibDecision)
    {
        RunState run = ctx.Run;
        Player me = run.Players[0];
        RunManager rm = RunManager.Instance;
        bool usedFallback = false;

        if (modelibDecision.Kind != ModelibDecisionKind.CardSelect)
            _activeCardSelect = null;

        switch (modelibDecision.Kind)
        {
            case ModelibDecisionKind.Combat:
                BuildCombat(CombatManager.Instance, rm, me, _combat, _d);
                break;

            case ModelibDecisionKind.CardSelect:
                usedFallback = BuildCardSelect(session, ctx, classProvider, me, modelibDecision, _d);
                break;

            case ModelibDecisionKind.CardReward:
                BuildCardReward(me, modelibDecision, _cardReward, _exposedAlts, _d);
                break;

            case ModelibDecisionKind.Bundle:
                BuildBundle(me, _bundle, _d);
                break;

            case ModelibDecisionKind.Rewards:
                BuildRewards(run, me, _reward, _d);
                ExtendPotions(run, me, _d);
                break;

            case ModelibDecisionKind.Event:
                BuildEvent(rm, me, _event, _d);
                ExtendPotions(run, me, _d);
                break;

            case ModelibDecisionKind.RestSite:
                BuildRest(run, rm, me, _rest, _d);
                ExtendPotions(run, me, _d);
                break;

            case ModelibDecisionKind.Shop:
                BuildShop(run, rm, me, _shop, _d);
                ExtendPotions(run, me, _d);
                break;

            case ModelibDecisionKind.Treasure:
                BuildTreasure(run, rm, _treasure, _d);
                ExtendPotions(run, me, _d);
                break;

            case ModelibDecisionKind.Minigame:
                BuildCrystal(_crystal, _d);
                break;

            case ModelibDecisionKind.Map:
                BuildMap(run, _map, _d);
                ExtendPotions(run, me, _d);
                break;

            default:
                throw new NotSupportedException($"Unexpected non-terminal Modelib decision kind: {modelibDecision.Kind}");
        }

        _d.Episode = ctx;
        _d.Seal(allowAbandon: false);

        List<SpireActionKey> spireKeys = ProjectSpireActions(_d, me, _activeCardSelect);
        List<ModelibChoiceKey> modelibKeys = ProjectModelibChoices(modelibDecision, me);
        SpireNetActionMapResult mapping = SpireNetActionMapper.Map(spireKeys, modelibKeys);

        return new TranslatedSpireNetDecision
        {
            Spire = _d,
            Mapping = mapping,
            UsedCardSelectFallback = usedFallback,
        };
    }

    private void BuildCombat(CombatManager cm, RunManager rm, Player player, CombatContext info, SpireDecision d)
    {
        CombatState state = (player.Creature.CombatState as CombatState)
            ?? cm.DebugOnlyGetState()
            ?? throw new InvalidOperationException("CombatState is null during Combat decision.");

        info.State = state;
        List<Creature> allies = state._allies;
        List<Creature> enemies = state._enemies;
        info.Creatures.Clear();
        info.Hittable.Clear();
        info.AllyCount = allies.Count;
        for (int i = 0; i < allies.Count; i++) { info.Creatures.Add(allies[i]); info.Hittable.Add(0); }
        for (int i = 0; i < enemies.Count; i++) { info.Creatures.Add(enemies[i]); info.Hittable.Add(0); }

        d.Reset(SpireDecisionKind.Combat, null, actingSeat: 0, context: info);
        _hooks.Begin(state);
        try
        {
            CombatSeatInfo seat = info.SeatSlot(0, player);
            seat.State = NotReady.Ready;
            seat.ReadyToEndTurn = false;

            Creature self = player.Creature;
            List<Creature> creatures = info.Creatures;
            int allyCount = info.AllyCount;
            IReadOnlyList<CardModel> hand = player.PlayerCombatState!.Hand.Cards;

            for (int i = 0; i < hand.Count; i++)
            {
                CardModel card = hand[i];
                bool playable = _hooks.CanPlay(card, out UnplayableReason reason, out AbstractModel? preventer);
                seat.HandPlayable.Add(playable);
                seat.HandReason.Add(reason);
                seat.HandPreventer.Add(preventer);
                if (!playable) continue;

                GameRef source = GameRef.OfCard(card, i);
                switch (card.TargetType)
                {
                    case TargetType.AnyEnemy:
                        for (int c = allyCount; c < creatures.Count; c++)
                        {
                            Creature target = creatures[c];
                            if (card.IsValidTarget(target) && IsHittable(info, c))
                                d.Add(Verb.PlayCard, 0, source, GameRef.OfCreature(target, c));
                        }
                        break;
                    case TargetType.AnyAlly:
                        for (int c = 0; c < allyCount; c++)
                        {
                            Creature target = creatures[c];
                            if (target.IsPlayer && !ReferenceEquals(target, self) && card.IsValidTarget(target) && IsHittable(info, c))
                                d.Add(Verb.PlayCard, 0, source, GameRef.OfCreature(target, c));
                        }
                        break;
                    default:
                        if (card.IsValidTarget(null))
                            d.Add(Verb.PlayCard, 0, source);
                        break;
                }
            }

            IReadOnlyList<PotionModel?> slots = player.PotionSlots;
            bool beltOpen = player.CanUseOrRemovePotions && !rm.IsPotionUseLocked;
            for (int i = 0; i < slots.Count; i++)
            {
                PotionModel? potion = slots[i];
                bool usable = false;
                bool discardable = false;
                if (potion != null && beltOpen && !potion.IsQueued)
                {
                    discardable = true;
                    GameRef slot = GameRef.OfPotionSlot(player, i);
                    d.Add(Verb.DiscardPotion, 0, slot);
                    PotionUsage usage = potion.Usage;
                    if ((usage == PotionUsage.CombatOnly || usage == PotionUsage.AnyTime) && potion.PassesCustomUsabilityCheck)
                    {
                        int before = d.Actions.Count;
                        AddCombatPotionUses(info, d, player, potion, slot);
                        usable = d.Actions.Count > before;
                    }
                }
                seat.PotionUsable.Add(usable);
                seat.PotionDiscardable.Add(discardable);
            }

            d.Add(Verb.EndTurn, 0);
        }
        finally
        {
            _hooks.End();
        }
    }

    private void AddCombatPotionUses(CombatContext info, SpireDecision d, Player player, PotionModel potion, GameRef slot)
    {
        Creature self = player.Creature;
        List<Creature> creatures = info.Creatures;
        int allyCount = info.AllyCount;
        switch (potion.TargetType)
        {
            case TargetType.AnyEnemy:
                for (int c = allyCount; c < creatures.Count; c++)
                {
                    Creature target = creatures[c];
                    if (potion.IsValidTarget(target) && IsHittable(info, c))
                        d.Add(Verb.UsePotion, 0, slot, GameRef.OfCreature(target, c));
                }
                break;
            case TargetType.AnyPlayer:
                if (potion.CanThrowAtAlly())
                {
                    for (int c = 0; c < allyCount; c++)
                    {
                        Creature target = creatures[c];
                        if (target.IsPlayer && potion.IsValidTarget(target))
                            d.Add(Verb.UsePotion, 0, slot, GameRef.OfCreature(target, c));
                    }
                }
                else if (potion.IsValidTarget(self))
                {
                    d.Add(Verb.UsePotion, 0, slot, GameRef.OfCreature(self, IndexOfCreature(creatures, self)));
                }
                break;
            case TargetType.Self:
                if (potion.IsValidTarget(self))
                    d.Add(Verb.UsePotion, 0, slot, GameRef.OfCreature(self, IndexOfCreature(creatures, self)));
                break;
            case TargetType.AnyAlly:
            case TargetType.TargetedNoCreature:
                break;
            default:
                if (potion.IsValidTarget(null))
                    d.Add(Verb.UsePotion, 0, slot);
                break;
        }
    }

    private bool IsHittable(CombatContext info, int index)
    {
        byte v = info.Hittable[index];
        if (v == 0)
        {
            v = _hooks.IsHittable(info.Creatures[index]) ? (byte)1 : (byte)2;
            info.Hittable[index] = v;
        }
        return v == 1;
    }

    private static int IndexOfCreature(List<Creature> creatures, Creature creature)
    {
        for (int i = 0; i < creatures.Count; i++)
            if (ReferenceEquals(creatures[i], creature)) return i;
        return -1;
    }

    private bool BuildCardSelect(
        RunSession session,
        RunContext ctx,
        ObsEncoder classProvider,
        Player me,
        ModelibDecision modelibDecision,
        SpireDecision d)
    {
        SelectionPrompt? prompt = SpireNetInstrumentation.TopSelectionPrompt();
        if (prompt != null && ReferenceEquals(prompt.Player, me))
        {
            if (_activeCardSelect == null || !ReferenceEquals(_activeCardSelect.Prompt, prompt))
                _activeCardSelect = new SpireNetCardSelectBridge.PromptState(prompt, ctx, classProvider, 0);
            _activeCardSelect.BuildDecision(session, d, modelibDecision, 0);
            return false;
        }

        _activeCardSelect = null;
        SpireNetCardSelectBridge.BuildFallbackDecision(d, me, modelibDecision, 0);
        return true;
    }

    private static void BuildCardReward(
        Player me,
        ModelibDecision modelibDecision,
        CardRewardContext context,
        List<CardRewardAlternative> exposed,
        SpireDecision d)
    {
        NCardRewardSelectionScreen? screen = FindOverlay<NCardRewardSelectionScreen>();
        CardReward? reward = RewardsFlow.ActiveChoice as CardReward;
        if (reward == null && screen != null && NOverlayStack.Instance?._overlays is { } overlays)
        {
            foreach (IOverlayScreen ov in overlays)
            {
                if (ov is NRewardsScreen rs)
                {
                    foreach (Reward rw in rs._rewardsSet.Rewards)
                    {
                        if (rw is CardReward cr && ReferenceEquals(cr._currentlyShownScreen, screen))
                        {
                            reward = cr;
                            break;
                        }
                    }
                }
                if (reward != null) break;
            }
        }

        IReadOnlyList<CardCreationResult> options;
        IReadOnlyList<CardRewardAlternative> shownAlts;
        if (screen != null)
        {
            options = screen._options ?? Array.Empty<CardCreationResult>();
            shownAlts = screen._extraOptions ?? Array.Empty<CardRewardAlternative>();
        }
        else
        {
            var fallbackOpts = new List<CardCreationResult>();
            foreach (var ch in modelibDecision.Choices)
            {
                if (ch.Kind == ActionKind.PickCardReward && ch.A is CardModel cm)
                    fallbackOpts.Add(new CardCreationResult(cm));
            }
            options = fallbackOpts;
            shownAlts = Array.Empty<CardRewardAlternative>();
        }

        exposed.Clear();
        for (int k = 0; k < shownAlts.Count; k++)
        {
            CardRewardAlternative alt = shownAlts[k];
            if (alt.OptionId == "REROLL" && reward != null && !reward.CanReroll) continue;
            exposed.Add(alt);
        }

        CardReward effectiveReward = reward ?? CreateFallbackCardReward(exposed);
        context.CanSkip = effectiveReward.CanSkip;
        context.CanReroll = effectiveReward.CanReroll;
        context.Options = options;
        context.Alternatives = exposed;
        d.Reset(SpireDecisionKind.CardReward, null, actingSeat: 0, context: context);
        for (int i = 0; i < options.Count; i++)
            d.Add(Verb.PickOfferCard, 0, GameRef.OfCard(options[i].Card, i));
        for (int k = 0; k < exposed.Count; k++)
            d.Add(Verb.ChooseOption, 0, GameRef.OfCardRewardAlt(exposed[k], k));
    }

    private static readonly FieldInfo? CardRewardCanSkipField =
        typeof(CardReward).GetField("<CanSkip>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// Creates a detached fallback <see cref="CardReward"/> carrying ONLY the two public flags read by
    /// <c>ObsEncoder.CardRewardOptions</c> (<c>CanSkip</c> and <c>CanReroll</c>), without invoking the game
    /// constructor (which would subscribe <c>player.RelicObtained += OnRelicObtained</c> on the live Player).
    /// </summary>
    internal static CardReward CreateFallbackCardReward(IReadOnlyList<CardRewardAlternative> alts)
    {
        bool canSkip = false;
        bool canReroll = false;
        for (int i = 0; i < alts.Count; i++)
        {
            if (string.Equals(alts[i].OptionId, "SKIP", StringComparison.OrdinalIgnoreCase))
                canSkip = true;
            else if (string.Equals(alts[i].OptionId, "REROLL", StringComparison.OrdinalIgnoreCase))
                canReroll = true;
        }
        var dummy = (CardReward)RuntimeHelpers.GetUninitializedObject(typeof(CardReward));
        CardRewardCanSkipField?.SetValue(dummy, canSkip);
        dummy.CanReroll = canReroll;
        return dummy;
    }

    private static void BuildBundle(Player me, BundleContext context, SpireDecision d)
    {
        NChooseABundleSelectionScreen? screen = FindOverlay<NChooseABundleSelectionScreen>();
        IReadOnlyList<IReadOnlyList<CardModel>> bundles = screen?._bundles ?? Array.Empty<IReadOnlyList<CardModel>>();
        bool canSkip = screen != null && screen._skipButton != null && screen._skipButton.Visible;

        context.Player = me;
        context.Bundles = bundles;
        context.CanSkip = canSkip;
        d.Reset(SpireDecisionKind.Bundle, null, actingSeat: 0, context: context);
        for (int i = 0; i < bundles.Count; i++)
            d.Add(Verb.ChooseOption, 0, GameRef.OfBundle(bundles[i], i));
        if (canSkip)
            d.Add(Verb.Skip, 0);
    }

    private static void BuildRewards(RunState run, Player me, RewardContext context, SpireDecision d)
    {
        RewardsSet? set = RewardsFlow.Pending?.Set;
        bool terminal = RewardsFlow.Pending?.IsTerminal ?? (run.CurrentRoom is CombatRoom);
        if (set == null && FindOverlay<NRewardsScreen>() is { } rwScreen)
        {
            set = rwScreen._rewardsSet;
            terminal = rwScreen._isTerminal;
        }
        if (set == null)
            throw new InvalidOperationException("No active RewardsSet found during Rewards decision.");

        context.Set = set;
        context.Terminal = terminal;
        d.Reset(SpireDecisionKind.Reward, null, actingSeat: 0, context: context);

        List<Reward> rewards = set.Rewards;
        bool anyUntaken = false;
        for (int i = 0; i < rewards.Count; i++)
        {
            Reward r = rewards[i];
            if (r.SuccessfullySelected) continue;
            anyUntaken = true;
            if (r is LinkedRewardSet) continue;
            if (!IsRewardTakeEffective(r, me, run)) continue;
            d.Add(Verb.ChooseOption, 0, GameRef.OfReward(r, i), flags: r is GoldReward ? ActionFlags.AutoGold : ActionFlags.None);
        }

        bool skipDisallowed = set.DisallowSkipping && anyUntaken;
        if (!skipDisallowed && Hook.ShouldProceedToNextMapPoint(run))
            d.Add(Verb.Proceed, 0);
    }

    private static bool IsRewardTakeEffective(Reward r, Player player, RunState run) => r switch
    {
        PotionReward pr => !(!player.HasOpenPotionSlots && pr.Potion != null && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pr.Potion, player)),
        CardUpgradeReward => AnyDeckCard(player, upgradable: true),
        CardRemovalReward => AnyDeckCard(player, upgradable: false),
        _ => true,
    };

    private static bool AnyDeckCard(Player player, bool upgradable)
    {
        IReadOnlyList<CardModel> deck = player.Deck.Cards;
        for (int i = 0; i < deck.Count; i++)
            if (upgradable ? deck[i].IsUpgradable : deck[i].IsRemovable) return true;
        return false;
    }

    private static void BuildEvent(RunManager rm, Player me, EventContext context, SpireDecision d)
    {
        EventModel ev = rm.EventSynchronizer.GetLocalEvent()
            ?? rm.EventSynchronizer.GetEventForPlayer(me)
            ?? throw new InvalidOperationException("Local event is null during Event decision.");

        context.BeginPage(ev);
        context.SeatVotes.Clear();
        d.Reset(SpireDecisionKind.Event, null, actingSeat: 0, context: context);

        if (ev.IsFinished)
        {
            context.AddSynthesizedProceed();
            d.Add(Verb.Proceed, 0);
            return;
        }

        IReadOnlyList<EventOption> options = ev.CurrentOptions;
        for (int i = 0; i < options.Count; i++)
        {
            EventOption o = options[i];
            bool willKill = o.WillKillPlayer?.Invoke(me) ?? false;
            EventOptionInfo view = context.AddOption(o, i, willKill);
            if (o.IsLocked || (o.WasChosen && o.DisableOnChosen)) continue;
            view.Legal = true;
            d.Add(Verb.ChooseOption, 0, GameRef.OfEventOption(o, i));
        }
    }

    private static void BuildRest(RunState run, RunManager rm, Player me, RestContext context, SpireDecision d)
    {
        IReadOnlyList<RestSiteOption> options = rm.RestSiteSynchronizer.GetOptionsForPlayer(me);
        int successes = run.CurrentMapPointHistoryEntry?.GetEntry(me.NetId).RestSiteChoices.Count ?? 0;

        context.Options = options;
        context.Successes = successes;
        d.Reset(SpireDecisionKind.Rest, null, actingSeat: 0, context: context);
        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsEnabled || options[i] is MendRestSiteOption) continue;
            d.Add(Verb.ChooseOption, 0, GameRef.OfRestOption(options[i], i));
        }
        if (successes > 0 || options.Count == 0)
            d.Add(Verb.Proceed, 0);
    }

    private static void BuildShop(RunState run, RunManager rm, Player me, ShopContext context, SpireDecision d)
    {
        if (run.CurrentRoom is EventRoom && rm.EventSynchronizer.GetLocalEvent() is FakeMerchant fm && !fm.StartedFight)
        {
            MerchantInventory inv = fm.Inventory ?? throw new InvalidOperationException("FakeMerchant inventory is null.");
            context.Inventory = inv;
            context.FakeMerchant = true;
            d.Reset(SpireDecisionKind.Shop, null, actingSeat: 0, context: context);
            List<MerchantEntry> entries = inv.AllEntries;
            for (int i = 0; i < entries.Count; i++)
            {
                MerchantEntry e = entries[i];
                if (e.IsStocked && e.EnoughGold)
                    d.Add(Verb.ChooseOption, 0, GameRef.OfShopEntry(e, i));
            }
            d.Add(Verb.Proceed, 0);
            return;
        }

        MerchantInventory merchantInv = rm.MerchantSynchronizer.GetInventoryFor(me)
            ?? rm.MerchantSynchronizer.GetLocalInventory();
        context.Inventory = merchantInv;
        context.FakeMerchant = false;
        d.Reset(SpireDecisionKind.Shop, null, actingSeat: 0, context: context);
        List<MerchantEntry> all = merchantInv.AllEntries;
        for (int i = 0; i < all.Count; i++)
        {
            MerchantEntry e = all[i];
            if (IsShopEntryPurchasable(e, me, run))
                d.Add(Verb.ChooseOption, 0, GameRef.OfShopEntry(e, i));
        }
        d.Add(Verb.Proceed, 0);
    }

    private static bool IsShopEntryPurchasable(MerchantEntry e, Player player, RunState run)
    {
        if (!e.IsStocked || !e.EnoughGold) return false;
        return e switch
        {
            MerchantPotionEntry pe => pe.Model != null && player.HasOpenPotionSlots && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pe.Model, player),
            MerchantCardRemovalEntry => AnyDeckCard(player, upgradable: false),
            _ => true,
        };
    }

    private static void BuildTreasure(RunState run, RunManager rm, TreasureContext context, SpireDecision d)
    {
        TreasureRoom room = (TreasureRoom)run.CurrentRoom!;
        IReadOnlyList<RelicModel> relics = rm.TreasureRoomRelicSynchronizer.CurrentRelics ?? Array.Empty<RelicModel>();
        context.Room = room;
        context.Finished = false;
        context.SeatVotes.Clear();
        context.Relics = relics;
        d.Reset(SpireDecisionKind.Treasure, null, actingSeat: 0, subKind: (int)TreasurePhase.Relic, context: context);
        for (int i = 0; i < relics.Count; i++)
            d.Add(Verb.ChooseOption, 0, GameRef.OfTreasureRelic(relics[i], i));
        d.Add(Verb.Skip, 0);
    }

    private static void BuildCrystal(CrystalContext context, SpireDecision d)
    {
        CrystalSphereMinigame? m = FakeScreens.CrystalSphere;
        if (m == null && FindOverlay<NCrystalSphereScreen>() is { } csScreen)
            m = csScreen._entity;
        if (m == null)
            throw new InvalidOperationException("CrystalSphereMinigame is null during Minigame decision.");

        context.Minigame = m;
        context.FillPublicView();
        d.Reset(SpireDecisionKind.Crystal, null, actingSeat: 0, context: context);

        CrystalSphereCell[,] cells = m.cells;
        int w = cells.GetLength(0);
        int h = cells.GetLength(1);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                CrystalSphereCell c = cells[x, y];
                if (!c.IsHidden) continue;
                GameRef cellRef = GameRef.OfCrystalCell(c, y * w + x);
                d.Add(Verb.CrystalClick, 0, cellRef, aux: (int)CrystalSphereMinigame.CrystalSphereToolType.Small);
                d.Add(Verb.CrystalClick, 0, cellRef, aux: (int)CrystalSphereMinigame.CrystalSphereToolType.Big);
            }
        }
    }

    private static void BuildMap(RunState run, MapContext context, SpireDecision d)
    {
        ActMap map = run.Map;
        List<MapPoint> travelable = context.Travelable;
        travelable.Clear();
        context.Map = map;
        context.SeatVotes.Clear();

        foreach (MapPoint pt in RunSessionMap.Travelable(run))
            travelable.Add(pt);
        travelable.Sort(static (a, b) => a.coord.row != b.coord.row ? a.coord.row.CompareTo(b.coord.row) : a.coord.col.CompareTo(b.coord.col));
        d.Reset(SpireDecisionKind.Map, null, actingSeat: 0, context: context);
        for (int i = 0; i < travelable.Count; i++)
            d.Add(Verb.Travel, 0, GameRef.OfMapPoint(travelable[i]));
    }

    private static void ExtendPotions(RunState run, Player player, SpireDecision d)
    {
        if (CombatManager.Instance.IsInProgress || run.IsGameOver || RunManager.Instance.IsPotionUseLocked) return;
        if (player.Creature.IsDead || !player.CanUseOrRemovePotions) return;
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? p = slots[i];
            if (p == null || p.IsQueued || p.HasBeenRemovedFromState) continue;
            d.Add(Verb.DiscardPotion, 0, GameRef.OfPotionSlot(player, i), payload: p);
            if (TryOutOfCombatPotionUse(p, player, out Creature? target))
                d.Add(Verb.UsePotion, 0, GameRef.OfPotionSlot(player, i), payload: target);
        }
    }

    private static bool TryOutOfCombatPotionUse(PotionModel p, Player owner, out Creature? target)
    {
        target = null;
        if (p.Usage != PotionUsage.AnyTime || !p.PassesCustomUsabilityCheck) return false;
        TargetType tt = p.TargetType;
        Creature self = owner.Creature;
        if (tt == TargetType.AnyEnemy || p.CanThrowAtAlly()) return false;
        Creature? uiTarget = tt == TargetType.Self ? self : null;
        Creature? enqueued = uiTarget ?? (p.IsValidTarget(self) ? self : null);
        Creature? atExecution = enqueued != null ? enqueued.Player!.Creature : (tt != TargetType.TargetedNoCreature ? self : null);
        if (!p.IsValidTarget(atExecution)) return false;
        target = uiTarget;
        return true;
    }

    private static T? FindOverlay<T>() where T : class, IOverlayScreen
    {
        if (NOverlayStack.Instance?._overlays is not { } overlays) return null;
        for (int i = overlays.Count - 1; i >= 0; i--)
            if (overlays[i] is T match) return match;
        return null;
    }

    private static SpireActionVerb ToPureVerb(Verb verb) => verb switch
    {
        Verb.PlayCard => SpireActionVerb.PlayCard,
        Verb.UsePotion => SpireActionVerb.UsePotion,
        Verb.DiscardPotion => SpireActionVerb.DiscardPotion,
        Verb.EndTurn => SpireActionVerb.EndTurn,
        Verb.Travel => SpireActionVerb.Travel,
        Verb.SelectCard => SpireActionVerb.SelectCard,
        Verb.ConfirmSelection => SpireActionVerb.ConfirmSelection,
        Verb.Cancel => SpireActionVerb.Cancel,
        Verb.Skip => SpireActionVerb.Skip,
        Verb.PickOfferCard => SpireActionVerb.PickOfferCard,
        Verb.Proceed => SpireActionVerb.Proceed,
        Verb.ChooseOption => SpireActionVerb.ChooseOption,
        Verb.CrystalClick => SpireActionVerb.CrystalClick,
        Verb.OpenChest => SpireActionVerb.OpenChest,
        Verb.UndoEndTurn => SpireActionVerb.UndoEndTurn,
        _ => SpireActionVerb.Unknown,
    };

    private static SpireActionRefKind ToPureRefKind(RefKind kind) => kind switch
    {
        RefKind.Card => SpireActionRefKind.Card,
        RefKind.Creature => SpireActionRefKind.Creature,
        RefKind.PotionSlot => SpireActionRefKind.PotionSlot,
        RefKind.MapPoint => SpireActionRefKind.MapPoint,
        RefKind.EventOption => SpireActionRefKind.EventOption,
        RefKind.RestOption => SpireActionRefKind.RestOption,
        RefKind.Reward => SpireActionRefKind.Reward,
        RefKind.ShopEntry => SpireActionRefKind.ShopEntry,
        RefKind.CardRewardAlt => SpireActionRefKind.CardRewardAlt,
        RefKind.TreasureRelic => SpireActionRefKind.TreasureRelic,
        RefKind.Bundle => SpireActionRefKind.Bundle,
        RefKind.CrystalCell => SpireActionRefKind.CrystalCell,
        _ => SpireActionRefKind.None,
    };

    private static ModelibChoiceKind ToPureChoiceKind(ActionKind kind) => kind switch
    {
        ActionKind.PlayCard => ModelibChoiceKind.PlayCard,
        ActionKind.UsePotion => ModelibChoiceKind.UsePotion,
        ActionKind.DiscardPotion => ModelibChoiceKind.DiscardPotion,
        ActionKind.EndTurn => ModelibChoiceKind.EndTurn,
        ActionKind.MapMove => ModelibChoiceKind.MapMove,
        ActionKind.PickCardReward => ModelibChoiceKind.PickCardReward,
        ActionKind.CardRewardAlt => ModelibChoiceKind.CardRewardAlt,
        ActionKind.TakeReward => ModelibChoiceKind.TakeReward,
        ActionKind.EventOption => ModelibChoiceKind.EventOption,
        ActionKind.RestOption => ModelibChoiceKind.RestOption,
        ActionKind.Buy => ModelibChoiceKind.Buy,
        ActionKind.SelectCard => ModelibChoiceKind.SelectCard,
        ActionKind.ConfirmSelection => ModelibChoiceKind.ConfirmSelection,
        ActionKind.PickRelic => ModelibChoiceKind.PickRelic,
        ActionKind.SkipRelic => ModelibChoiceKind.SkipRelic,
        ActionKind.PickBundle => ModelibChoiceKind.PickBundle,
        ActionKind.MinigameCell => ModelibChoiceKind.MinigameCell,
        ActionKind.Leave => ModelibChoiceKind.Leave,
        _ => ModelibChoiceKind.Unknown,
    };

    private static List<SpireActionKey> ProjectSpireActions(
        SpireDecision d,
        Player me,
        SpireNetCardSelectBridge.PromptState? cardSelect)
    {
        var list = new List<SpireActionKey>(d.Actions.Count);
        CrystalContext? crystalCtx = d.Context as CrystalContext;

        for (int i = 0; i < d.Actions.Count; i++)
        {
            LegalAction a = d.Actions[i];
            GameRef src = a.Source;
            GameRef tgt = a.Target;

            CardModel? card = src.Kind == RefKind.Card ? src.Object as CardModel : null;
            PotionModel? potion = null;
            int potionSlot = -1;
            if (src.Kind == RefKind.PotionSlot && src.Object is Player pOwner && src.Index >= 0 && src.Index < pOwner.PotionSlots.Count)
            {
                potionSlot = src.Index;
                potion = pOwner.PotionSlots[src.Index];
            }

            Creature? tgtCreature = tgt.Kind == RefKind.Creature ? tgt.Object as Creature : null;
            bool tgtIsSelf = tgtCreature != null && ReferenceEquals(tgtCreature, me.Creature);

            MapPoint? mp = src.Kind == RefKind.MapPoint ? src.Object as MapPoint : null;
            EventOption? evOpt = src.Kind == RefKind.EventOption ? src.Object as EventOption : null;
            RestSiteOption? restOpt = src.Kind == RefKind.RestOption ? src.Object as RestSiteOption : null;
            CardRewardAlternative? alt = src.Kind == RefKind.CardRewardAlt ? src.Object as CardRewardAlternative : null;
            MerchantEntry? shopEntry = src.Kind == RefKind.ShopEntry ? src.Object as MerchantEntry : null;

            object? shopItemObj = shopEntry switch
            {
                MerchantCardEntry { CreationResult.Card: { } sc } => sc,
                MerchantRelicEntry { Model: { } sr } => sr,
                MerchantPotionEntry { Model: { } sp } => sp,
                _ => shopEntry,
            };

            object? bundleFirstCard = src.Kind == RefKind.Bundle && src.Object is IReadOnlyList<CardModel> bCards && bCards.Count > 0
                ? bCards[0]
                : null;

            int cx = -1, cy = -1;
            if (src.Kind == RefKind.CrystalCell && crystalCtx != null && crystalCtx.Width > 0 && src.Index >= 0)
            {
                cx = src.Index % crystalCtx.Width;
                cy = src.Index / crystalCtx.Width;
            }

            IReadOnlyList<object>? mergedMembers = a.Verb == Verb.SelectCard && cardSelect != null
                ? cardSelect.MembersForOrdinal(src.Index)
                : null;

            list.Add(new SpireActionKey
            {
                Verb = ToPureVerb(a.Verb),
                SourceKind = ToPureRefKind(src.Kind),
                SourceObj = src.Kind == RefKind.Bundle ? bundleFirstCard : src.Object,
                SourceIndex = src.Index,
                TargetObj = tgtCreature,
                TargetIsSelf = tgtIsSelf,
                Aux = a.Aux,
                CardId = card?.Id.Entry,
                CardUpgrade = card?.CurrentUpgradeLevel ?? 0,
                HandPos = a.Verb == Verb.PlayCard ? src.Index : -1,
                PotionSlot = potionSlot,
                PotionObj = potion,
                MergedCardMembers = mergedMembers,
                CardRewardAltId = alt?.OptionId,
                MapRow = mp != null ? mp.coord.row : -1,
                MapCol = mp != null ? mp.coord.col : -1,
                OptionKey = evOpt?.TextKey,
                RestOptionId = restOpt?.OptionId,
                IsShopCardRemoval = shopEntry is MerchantCardRemovalEntry,
                ShopItemObj = shopItemObj,
                CrystalX = cx,
                CrystalY = cy,
            });
        }
        return list;
    }

    private static List<ModelibChoiceKey> ProjectModelibChoices(ModelibDecision d, Player me)
    {
        var list = new List<ModelibChoiceKey>(d.Choices.Count);
        IReadOnlyList<PotionModel?> slots = me.PotionSlots;
        IReadOnlyList<CardModel>? handCards = me.PlayerCombatState?.Hand.Cards;

        for (int i = 0; i < d.Choices.Count; i++)
        {
            Choice ch = d.Choices[i];
            CardModel? card = ch.A as CardModel;
            int handPos = -1;
            if (card != null && handCards != null)
            {
                for (int h = 0; h < handCards.Count; h++)
                {
                    if (ReferenceEquals(handCards[h], card)) { handPos = h; break; }
                }
            }

            int potionSlot = -1;
            if (ch.A is PotionModel pm)
            {
                for (int s = 0; s < slots.Count; s++)
                {
                    if (ReferenceEquals(slots[s], pm)) { potionSlot = s; break; }
                }
            }

            MapPoint? mp = ch.A as MapPoint;
            EventOption? evOpt = ch.A as EventOption;
            RestSiteOption? restOpt = ch.A as RestSiteOption;

            list.Add(new ModelibChoiceKey
            {
                Kind = ToPureChoiceKind(ch.Kind),
                A = ch.A,
                B = ch.B,
                Key = ch.Key,
                Label = ch.Label,
                F0 = ch.F0,
                F1 = ch.F1,
                F2 = ch.F2,
                CardId = card?.Id.Entry,
                CardUpgrade = card?.CurrentUpgradeLevel ?? 0,
                HandPos = handPos,
                PotionSlot = potionSlot,
                TargetIsSelf = ch.B is Creature bCr && ReferenceEquals(bCr, me.Creature),
                MapRow = mp != null ? mp.coord.row : -1,
                MapCol = mp != null ? mp.coord.col : -1,
                OptionKey = evOpt?.TextKey,
                OptionIsProceed = evOpt?.IsProceed ?? false,
                RestOptionId = restOpt?.OptionId,
                IsShopCardRemoval = ch.A is MerchantCardRemovalEntry,
            });
        }
        return list;
    }
}
