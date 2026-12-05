using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Game;
using SpireAdvisor.Ui;
using SpireHost.Driver;

namespace SpireAdvisor.Decisions;

public enum ScanState
{
    /// <summary>No run, game over, main menu.</summary>
    NoRun,

    /// <summary>The game is busy (animation, enemy turn, room change, an action executing): no decision point.</summary>
    Busy,

    /// <summary>A decision point the host would advance without asking the policy (one action, or a gold reward).</summary>
    Auto,

    /// <summary>A decision point the policy is asked at.</summary>
    Ask,
}

public sealed class ScanResult
{
    public ScanState State;
    public bool RunEnded;
    public string Note = "";
    public Decision Decision = null!;

    /// <summary>Auto: the index of the action the host applies.</summary>
    public int AutoIndex = -1;

    public CardSelectBuilder? Selection;
    public NChooseABundleSelectionScreen? BundleScreen;
    public bool BundlePreview;

    /// <summary>Auto: a click the real UI needs and the host does not have (it is not counted as a host auto step).</summary>
    public bool UiOnly;
}

/// <summary>
/// Finds the decision point the real client is at and builds the host's Decision for it (single seat), in the host's
/// priority order (DRIVER-API.md 5.2): an open selection prompt first, then the map, the reward screen, the combat,
/// the room. The central rules of RunDriver.Ask are applied (frame extensions, abandon filter, canonical sort, auto
/// gold, auto single). Main thread only.
/// </summary>
public sealed class Scanner
{
    private readonly Decision _d = new Decision();
    private readonly MapContext _map = new MapContext();
    private readonly CombatContext _combat = new CombatContext();
    private readonly RewardContext _reward = new RewardContext();
    private readonly CardRewardContext _cardReward = new CardRewardContext();
    private readonly List<CardRewardAlternative> _exposed = new List<CardRewardAlternative>(4);
    private readonly ShopContext _shop = new ShopContext();
    private readonly RestContext _rest = new RestContext();
    private readonly TreasureContext _treasure = new TreasureContext();
    private readonly EventContext _event = new EventContext();
    private readonly CrystalContext _crystal = new CrystalContext();
    private readonly BundleContext _bundle = new BundleContext();
    private readonly ConfirmContext _confirm = new ConfirmContext();
    private readonly ScanResult _result = new ScanResult();
    private readonly SpireAdvisor.Advisor.FrameSource _frames;

    private CardSelectBuilder? _selection;
    private RunState? _run;

    public RunContext? Context { get; private set; }

    public readonly EpisodeCounters Counters = new EpisodeCounters();

    /// <summary>Changes whenever a new run is attached (the frame header's episode id).</summary>
    public int Episode { get; private set; }

    public Scanner(SpireAdvisor.Advisor.FrameSource frames)
    {
        _frames = frames;
        _result.Decision = _d;
    }

    public static bool IsMultiplayerRun(RunState? run) =>
        run != null && (run.Players.Count > 1 || !RunManager.Instance.IsSingleplayerOrFakeMultiplayer);

    public RunContext? EnsureRunContext()
    {
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        if (run == null)
        {
            return null;
        }
        bool multiplayer = IsMultiplayerRun(run);
        Player? localPlayer = multiplayer ? LocalContext.GetMe(run)
            : run.Players.Count == 1 ? run.Players[0] : null;
        if (localPlayer == null)
        {
            Context = null;
            return null;
        }
        if (!ReferenceEquals(run, _run) || Context == null || Context.IsReadOnly != multiplayer
            || !ReferenceEquals(Context.Players[0], localPlayer))
        {
            _run = run;
            Context = new RunContext(run, Counters, localPlayer, multiplayer);
            Episode++;
            _selection = null;
            SelectionCapture.Clear();
            DrawKnowledgeTracker.ResetTransientState();
        }
        return Context;
    }

    public ScanResult Scan()
    {
        ScanResult r = _result;
        r.AutoIndex = -1;
        r.RunEnded = false;
        r.Selection = null;
        r.BundleScreen = null;
        r.BundlePreview = false;
        r.UiOnly = false;
        r.Note = "";
        RunManager rm = RunManager.Instance;
        RunState? run = rm.DebugOnlyGetState();
        if (run == null || NRun.Instance == null)
        {
            if (run == null)
            {
                _run = null;
                Context = null;
                r.RunEnded = true;
            }
            else
            {
                EnsureRunContext();
            }
            r.State = ScanState.NoRun;
            return r;
        }
        bool multiplayer = IsMultiplayerRun(run);
        r.State = ScanState.Busy;
        RunContext? context = EnsureRunContext();
        if (context == null)
        {
            r.Note = "waiting for local player";
            return r;
        }
        if (rm.HasRunEnded || NOverlayStack.Instance?.Peek() is NGameOverScreen)
        {
            r.State = ScanState.NoRun;
            r.RunEnded = rm.HasRunEnded;
            r.Note = "game over";
            return r;
        }
        if (run.IsGameOver)
        {
            // Guard against transient HP==0 frames during Fairy in a Bottle / Lizard Tail revivals.
            r.State = ScanState.Busy;
            r.Note = "reviving";
            return r;
        }
        Player me = context.Players[0];
        r.State = ScanState.Busy;
        if (rm.IsChangingRooms || (NMapScreen.Instance?.IsTraveling ?? false))
        {
            r.Note = "room change";
            return r;
        }
        bool built;
        var openModal = NModalContainer.Instance?.OpenModal;
        if (multiplayer)
        {
            if (rm.IsPaused || openModal != null || NCapstoneContainer.Instance?.InUse == true
                || NMapScreen.Instance?.IsOpen == true)
            {
                r.Note = "multiplayer: waiting for local input";
                return r;
            }
            WinHistory.Fill(run, Counters);
            built = BuildMultiplayerDecision(rm, run, me, r);
        }
        else if (openModal != null)
        {
            if (openModal is NAbandonRunConfirmPopup abandon
                && GodotObject.IsInstanceValid(abandon)
                && abandon._mainMenuNode == null
                && abandon._verticalPopup != null
                && GodotObject.IsInstanceValid(abandon._verticalPopup)
                && NCapstoneContainer.Instance?.InUse != true
                && !rm.IsPaused)
            {
                WinHistory.Fill(run, Counters);
                EventModel? activeEvent = run.CurrentRoom is EventRoom ? rm.EventSynchronizer.GetEventForPlayer(me) : null;
                _confirm.Key = ConfirmKeys.AbandonRun;
                _confirm.SourceModel = activeEvent;
                _d.Reset(DecisionKind.Confirm, null, actingSeat: 0, context: _confirm);
                _d.Add(Verb.ChooseOption, 0, GameRef.OfConfirm(false));
                _d.Add(Verb.ChooseOption, 0, GameRef.OfConfirm(true), flags: ActionFlags.Abandon);
                built = true;
            }
            else
            {
                r.Note = "popup";
                return r;
            }
        }
        else
        {
            if (NCapstoneContainer.Instance?.InUse == true || rm.IsPaused)
            {
                r.Note = "paused";
                return r;
            }
            WinHistory.Fill(run, Counters);
            built = BuildDecision(rm, run, me, r);
        }
        if (!built)
        {
            return r;
        }
        Decision d = _d;
        d.Episode = Context!;
        if (!multiplayer && d.Kind is (DecisionKind.Map or DecisionKind.Shop or DecisionKind.Rest or DecisionKind.Event or DecisionKind.Reward or DecisionKind.Treasure))
        {
            RoomDecisions.ExtendPotions(run, me, d);
        }
        d.Seal(allowAbandon: false);
        if (d.Actions.Count == 0)
        {
            r.Note = "no legal action";
            return r;
        }
        for (int i = 0; i < d.Actions.Count; i++)
        {
            if ((d.Actions[i].Flags & ActionFlags.AutoGold) != 0)
            {
                r.State = ScanState.Auto;
                r.AutoIndex = i;
                return r;
            }
        }
        if (d.Actions.Count == 1)
        {
            r.State = ScanState.Auto;
            r.AutoIndex = 0;
            r.UiOnly |= d.Kind == DecisionKind.CardSelect && _selection != null && _selection.UiConfirmOnly;
            r.Selection = d.Kind == DecisionKind.CardSelect ? _selection : null;
            return r;
        }
        r.State = ScanState.Ask;
        r.Selection = d.Kind == DecisionKind.CardSelect ? _selection : null;
        return r;
    }

    private static bool Quiet(RunManager rm)
    {
        return !rm.ActionExecutor.IsRunning && rm.ActionExecutor.CurrentlyRunningAction == null && rm.ActionQueueSet.IsEmpty;
    }

    private bool BuildCombatDecision(RunManager rm, Player me, ScanResult r, bool multiplayer)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if ((multiplayer && (hand == null || !hand.IsVisibleInTree())) || hand?.IsInCardSelection == true)
        {
            r.Note = "hand unavailable or in selection";
            return false;
        }
        Decision decision = _d.Reset(DecisionKind.Combat, null, actingSeat: 0, context: _combat);
        NotReady why = CombatDecision.Enumerate(CombatManager.Instance, rm, me, _combat, decision, multiplayer);
        if (why != NotReady.Ready)
        {
            r.Note = why.ToString();
            return false;
        }
        if (multiplayer)
        {
            var endTurn = NCombatRoom.Instance?.Ui?.EndTurnButton;
            decision.Actions.RemoveAll(action => action.Verb switch
            {
                Verb.EndTurn => endTurn == null || !GodotObject.IsInstanceValid(endTurn)
                    || !endTurn.IsEnabled || !endTurn.IsVisibleInTree(),
                Verb.PlayCard => !Visible(UiLocator.HandHolder(action.Source.Card))
                    || (action.Target.Kind == RefKind.Creature && !Visible(UiLocator.CreatureNode(action.Target))),
                Verb.UsePotion => !Visible(UiLocator.PotionHolder(action.Source.Index))
                    || (action.Target.Kind == RefKind.Creature
                        && !ReferenceEquals(action.Target.Creature, me.Creature)
                        && !Visible(UiLocator.CreatureNode(action.Target))),
                _ => true,
            });
        }
        return true;
    }

    private static bool Visible(Control? control) =>
        control != null && GodotObject.IsInstanceValid(control) && control.IsVisibleInTree();

    private bool BuildMultiplayerDecision(RunManager rm, RunState run, Player me, ScanResult r)
    {
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        bool inCombat = CombatManager.Instance.IsInProgress;
        if (!inCombat && run.CurrentRoom is (CombatRoom or EventRoom) && top is NCardRewardSelectionScreen reward)
        {
            _selection = null;
            return CardRewardDecision(reward, r, me, allowStandalone: run.CurrentRoom is EventRoom);
        }
        if (!inCombat && run.CurrentRoom is EventRoom && top is NChooseABundleSelectionScreen bundle)
        {
            _selection = null;
            return BuildEventBundle(me, bundle, r);
        }
        SelectionPrompt? prompt = SelectionCapture.Top(me);
        if (prompt != null && (inCombat || run.CurrentRoom is EventRoom
            || (run.CurrentRoom is RestSiteRoom && prompt.Kind == CardSelectKind.DeckUpgrade)
            || (run.CurrentRoom is MerchantRoom && prompt.Kind == CardSelectKind.DeckRemoval)))
        {
            return BuildSelection(me, prompt, top, r, multiplayer: true);
        }

        _selection = null;
        if (!inCombat && Quiet(rm) && run.CurrentRoom is MerchantRoom
            && NRun.Instance?.MerchantRoom is { } merchant && GodotObject.IsInstanceValid(merchant)
            && (top == null || ReferenceEquals(top, merchant.Inventory)))
        {
            return BuildCardShopDecision(rm, run, me, merchant, r);
        }
        if (top == null)
        {
            if (inCombat)
            {
                return BuildCombatDecision(rm, me, r, multiplayer: true);
            }
            if (Quiet(rm) && run.CurrentRoom is RestSiteRoom
                && NRun.Instance?.RestSiteRoom is { } rest && GodotObject.IsInstanceValid(rest))
            {
                return BuildRestDecision(run, me, rest, r, multiplayer: true);
            }
            if (run.CurrentRoom is EventRoom)
            {
                return BuildMultiplayerEvent(rm, me, r);
            }
        }
        r.Note = "multiplayer: waiting for local input";
        return false;
    }

    private bool BuildMultiplayerEvent(RunManager rm, Player me, ScanResult r)
    {
        r.Note = "multiplayer: waiting for event options";
        if (NRun.Instance?.EventRoom?.Layout is not { } layout || !GodotObject.IsInstanceValid(layout)
            || !layout.OptionButtons.Any(Assist.Clickable))
        {
            return false;
        }

        var synchronizer = rm.EventSynchronizer;
        EventModel model = synchronizer.GetEventForPlayer(me);
        if (!ReferenceEquals(model.Owner, me) || model.IsFinished)
        {
            return false;
        }
        if (model.IsShared && synchronizer.GetPlayerVote(me).HasValue)
        {
            r.Note = "multiplayer: waiting for other votes";
            return false;
        }

        // The model's actions must match real buttons on this client's event page.
        return RoomDecisions.Event(model, me, _event, _d, (option, willKill) =>
            !willKill && layout.OptionButtons.Any(button =>
                Assist.Clickable(button) && ReferenceEquals(button.Option, option)));
    }

    private bool BuildSelection(Player me, SelectionPrompt prompt, IOverlayScreen? top, ScanResult r, bool multiplayer)
    {
        if (!ReferenceEquals(prompt.Player, me))
        {
            r.Note = "prompt of another player";
            return false;
        }
        if (multiplayer && IsPeekingAtCombat(prompt.Kind, top))
        {
            r.Note = "selection screen hidden";
            return false;
        }
        IReadOnlyCollection<CardModel>? selected = OpenSelection(prompt, top);
        if (selected == null)
        {
            r.Note = "selection screen opening";
            return false;
        }
        if (prompt.Kind == CardSelectKind.ChooseACard && top is NChooseACardSelectionScreen choose)
        {
            ulong nowTicks = Time.GetTicksMsec();
            if (choose._screenComplete || choose._openedTicks == 0 || nowTicks < choose._openedTicks || nowTicks - choose._openedTicks <= 350)
            {
                r.Note = "card select";
                return false;
            }
        }
        if (_selection == null || !ReferenceEquals(_selection.Prompt, prompt))
        {
            _selection = new CardSelectBuilder(prompt, Context!, _frames.ClassProvider, 0);
        }
        _selection.Build(_d, selected, 0);
        return true;
    }

    private static bool IsPeekingAtCombat(CardSelectKind kind, IOverlayScreen? top)
    {
        var button = kind switch
        {
            CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade =>
                NPlayerHand.Instance?.PeekButton,
            _ => top switch
            {
                NCardGridSelectionScreen grid => grid._peekButton,
                NChooseACardSelectionScreen choose => choose._peekButton,
                _ => null,
            },
        };
        return button != null && GodotObject.IsInstanceValid(button) && button.IsPeeking;
    }

    private bool BuildDecision(RunManager rm, RunState run, Player me, ScanResult r)
    {
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();

        // P1: a selection prompt the game is waiting for (CARD_SELECT), or a nested selection screen.
        SelectionPrompt? prompt = SelectionCapture.Top();
        if (prompt != null)
        {
            return BuildSelection(me, prompt, top, r, multiplayer: false);
        }
        _selection = null;
        switch (top)
        {
            case NCardRewardSelectionScreen crs:
                return CardRewardDecision(crs, r);
            case NChooseABundleSelectionScreen bs:
                RoomDecisions.Bundle(me, bs._bundles, bs._canSkip, _bundle, _d);
                return true;
            case NCrystalSphereScreen cs when cs._entity.DivinationCount > 0:
                if (!Quiet(rm))
                {
                    r.Note = "crystal sphere";
                    return false;
                }
                RoomDecisions.Crystal(cs._entity, _crystal, _d);
                return true;
        }

        // the map (it opens on top of a finished terminal reward screen)
        NMapScreen? map = NMapScreen.Instance;
        if (map != null && map.IsOpen && map.IsTravelEnabled)
        {
            if (!Quiet(rm))
            {
                r.Note = "busy";
                return false;
            }
            return RoomDecisions.Map(run, _map, _d);
        }

        if (top is NRewardsScreen rw)
        {
            RewardsSet set = rw._rewardsSet;
            bool completed = rm.RewardsSetSynchronizer.IsRewardsSetCompleted(set);
            if ((completed && !rw._isTerminal) || !Quiet(rm))
            {
                r.Note = "rewards";
                return false;
            }
            _reward.Set = set;
            _reward.Terminal = rw._isTerminal;
            RoomDecisions.Reward(run, set, _reward, _d);
            return true;
        }

        // Unknown overlay screen (or finished Crystal Sphere still animating before Proceed enables):
        // do NOT fall through to P2/P3 behind the overlay.
        if (top is NCrystalSphereScreen csDone)
        {
            if (csDone._proceedButton == null || !GodotObject.IsInstanceValid(csDone._proceedButton) || !csDone._proceedButton.IsEnabled)
            {
                r.Note = "crystal sphere";
                return false;
            }
        }
        else if (top != null)
        {
            r.Note = "overlay";
            return false;
        }

        // P2: combat
        CombatManager cm = CombatManager.Instance;
        if (cm.IsInProgress)
        {
            return BuildCombatDecision(rm, me, r, multiplayer: false);
        }

        // P3: the room
        if (!Quiet(rm))
        {
            r.Note = "busy";
            return false;
        }
        NRun nrun = NRun.Instance!;
        NEventRoom? ev = nrun.EventRoom;
        if (ev != null && run.CurrentRoom is EventRoom)
        {
            EventModel model = rm.EventSynchronizer.GetEventForPlayer(me);
            if (rm.EventSynchronizer._pendingOptionTasks.Exists(t => !t.IsCompleted))
            {
                r.Note = "event option running";
                return false;
            }
            if (model is FakeMerchant fm && !fm.StartedFight)
            {
                RoomDecisions.FakeMerchantShop(fm, _shop, _d);
                return true;
            }
            if (ev.CustomEventNode == null && ev.Layout != null && !ev.Layout.OptionButtons.Any())
            {
                r.Note = "event loading";
                return false;
            }
            return RoomDecisions.Event(model, me, _event, _d);
        }
        NRestSiteRoom? rest = nrun.RestSiteRoom;
        if (rest != null && run.CurrentRoom is RestSiteRoom)
        {
            return BuildRestDecision(run, me, rest, r, multiplayer: false);
        }
        NMerchantRoom? merchant = nrun.MerchantRoom;
        if (merchant != null && run.CurrentRoom is MerchantRoom)
        {
            string? wait = RoomDecisions.Shop(me, run, rm.MerchantSynchronizer.GetInventoryFor(me), _shop, _d);
            if (wait != null)
            {
                r.Note = wait;
                return false;
            }
            return true;
        }
        NTreasureRoom? treasure = nrun.TreasureRoom;
        if (treasure != null && run.CurrentRoom is TreasureRoom troom)
        {
            return TreasureDecision(rm, treasure, troom, r);
        }
        r.Note = "no decision";
        return false;
    }

    private bool BuildRestDecision(RunState run, Player me, NRestSiteRoom rest, ScanResult r, bool multiplayer)
    {
        if (rest._roomExiting)
        {
            r.Note = "rest";
            return false;
        }
        List<NRestSiteButton> restButtons = Assist.FindAll<NRestSiteButton>(rest);
        if (restButtons.Exists(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b._executingOption))
        {
            r.Note = "rest";
            return false;
        }
        if (!RoomDecisions.Rest(run, me, _rest, _d))
        {
            r.Note = "rest";
            return false;
        }
        if (multiplayer)
        {
            _d.Actions.RemoveAll(action => action.Verb == Verb.Proceed
                ? !Assist.Clickable(rest.ProceedButton)
                : !restButtons.Exists(button => Assist.Clickable(button)
                    && ReferenceEquals(button.Option, action.Source.RestOption)));
            return _d.Actions.Count > 0;
        }

        bool anyEnabled = false;
        for (int i = 0; i < _d.Actions.Count; i++)
        {
            LegalAction act = _d.Actions[i];
            if (act.Verb == Verb.Proceed)
            {
                if (rest.ProceedButton != null && GodotObject.IsInstanceValid(rest.ProceedButton) && rest.ProceedButton.IsEnabled)
                {
                    anyEnabled = true;
                    break;
                }
            }
            else if (act.Verb == Verb.ChooseOption)
            {
                if (restButtons.Exists(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b.IsEnabled && ReferenceEquals(b.Option, act.Source.RestOption)))
                {
                    anyEnabled = true;
                    break;
                }
            }
        }
        if (!anyEnabled)
        {
            r.Note = "rest";
            return false;
        }
        return true;
    }

    private bool BuildCardShopDecision(RunManager rm, RunState run, Player me, NMerchantRoom room, ScanResult r)
    {
        var inventory = room.Inventory;
        if (inventory == null || !GodotObject.IsInstanceValid(inventory)
            || !inventory.IsOpen || !inventory.IsVisibleInTree())
        {
            r.Note = "open the local shop to see advice";
            return false;
        }
        string? wait = RoomDecisions.Shop(me, run, rm.MerchantSynchronizer.GetInventoryFor(me), _shop, _d);
        if (wait != null)
        {
            r.Note = wait;
            return false;
        }
        _d.Actions.RemoveAll(action => action.Verb == Verb.Proceed
            ? !Assist.Clickable(inventory._backButton)
            : !Assist.Clickable(UiLocator.MerchantEntryHitbox(inventory, action.Source.Object)));
        return _d.Actions.Count > 0;
    }

    private bool BuildEventBundle(Player me, NChooseABundleSelectionScreen screen, ScanResult r)
    {
        if (!Visible(screen) || screen._bundles.Count == 0)
        {
            r.Note = "event card bundles opening";
            return false;
        }

        r.BundleScreen = screen;
        r.BundlePreview = UiLocator.IsBundlePreviewOpen(screen);
        if (r.BundlePreview)
        {
            r.Note = "card bundle preview";
            return false;
        }

        // The game creates this overlay only for the client making the local choice.
        RoomDecisions.Bundle(me, screen._bundles, screen._canSkip, _bundle, _d);
        _d.Actions.RemoveAll(action => !Assist.Clickable(UiLocator.BundleControl(screen, action)));
        return _d.Actions.Count > 0;
    }

    private bool CardRewardDecision(NCardRewardSelectionScreen screen, ScanResult r, Player? owner = null,
        bool allowStandalone = false)
    {
        if (screen._completionSource == null || screen._completionSource.Task.IsCompleted
            || (owner != null && !Visible(screen)))
        {
            r.Note = "card reward";
            return false;
        }
        CardReward? reward = null;
        if (NOverlayStack.Instance!._overlays is { } overlays)
        {
            foreach (IOverlayScreen o in overlays)
            {
                if (o is NRewardsScreen rs && (owner == null || ReferenceEquals(rs._rewardsSet.Player, owner)))
                {
                    foreach (Reward x in rs._rewardsSet.Rewards)
                    {
                        if (x is CardReward cr && ReferenceEquals(cr._currentlyShownScreen, screen)
                            && (owner == null || ReferenceEquals(cr.Player, owner)))
                        {
                            reward = cr;
                        }
                    }
                }
            }
        }
        if (reward == null && (!allowStandalone || owner == null
            || screen._options.Count == 0 || screen._options.Any(option => !ReferenceEquals(option.Card.Owner, owner))))
        {
            r.Note = "card reward without a local owner";
            return false;
        }
        RoomDecisions.CardReward(reward, screen._options, screen._extraOptions, _cardReward, _exposed, _d);
        if (owner != null)
        {
            _d.Actions.RemoveAll(action => !Assist.Clickable(UiLocator.CardRewardControl(screen, action)));
            _cardReward.CanSkip = HasRewardAlternative("SKIP");
            _cardReward.CanReroll = HasRewardAlternative("REROLL");
        }
        return _d.Actions.Count > 0;
    }

    private bool HasRewardAlternative(string id) => _d.Actions.Exists(action =>
        action.Source.Kind == RefKind.CardRewardAlt
        && string.Equals(action.Source.CardRewardAlt.OptionId, id, StringComparison.OrdinalIgnoreCase));

    private bool TreasureDecision(RunManager rm, NTreasureRoom node, TreasureRoom room, ScanResult r)
    {
        IReadOnlyList<RelicModel>? relics = rm.TreasureRoomRelicSynchronizer.CurrentRelics;
        if (node._isRelicCollectionOpen)
        {
            if (relics == null || relics.Count == 0)
            {
                r.Note = "relic picking";
                return false;
            }
            RoomDecisions.Treasure(room, TreasurePhase.Relic, relics, false, _treasure, _d);
            return true;
        }
        if (node._proceedButtonState == NTreasureRoom.ProceedButtonState.Proceed)
        {
            RoomDecisions.Treasure(room, TreasurePhase.Relic, Array.Empty<RelicModel>(), true, _treasure, _d);
            return true;
        }
        if (node._chestButton.IsEnabled)
        {
            RoomDecisions.Treasure(room, TreasurePhase.Chest, Array.Empty<RelicModel>(), false, _treasure, _d);
            return true;
        }
        r.Note = "chest opening";
        return false;
    }

    /// <summary>
    /// The current selection of the screen that shows this prompt, or null while that screen is not open yet
    /// (hand prompts: NPlayerHand in selection mode; the others: their overlay on top of the stack).
    /// </summary>
    private static IReadOnlyCollection<CardModel>? OpenSelection(SelectionPrompt p, IOverlayScreen? top)
    {
        switch (p.Kind)
        {
            case CardSelectKind.Hand:
            case CardSelectKind.HandDiscard:
            case CardSelectKind.HandUpgrade:
            {
                NPlayerHand? hand = NPlayerHand.Instance;
                return hand != null && hand.IsInCardSelection ? hand._selectedCards : null;
            }
            case CardSelectKind.ChooseACard:
                return top is NChooseACardSelectionScreen ? Array.Empty<CardModel>() : null;
            default:
                return top switch
                {
                    NSimpleCardSelectScreen s => s._selectedCards,
                    NCombatPileCardSelectScreen s => s._selectedCards,
                    NDeckUpgradeSelectScreen s => s._selectedCards,
                    NDeckTransformSelectScreen s => s._selectedCards,
                    NDeckEnchantSelectScreen s => s._selectedCards,
                    NDeckCardSelectScreen s => s._selectedCards,
                    _ => null,
                };
        }
    }
}
