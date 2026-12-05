using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

// Read-only instrumentation of the running game: the host's two read-only driver captures, ported to plain Harmony
// (no argument, result or game state is changed by any patch here):
//   * the CardSelectCmd.From* prompt context (host SpireHost.Driver.Combat/SelectionCapture.cs), which the CARD_SELECT
//     decision needs and no screen node holds completely (entry point, prefs, filter, source model, choice context);
//   * enemy-turn-intent-performed (host SpireHost.Driver/DriverPatches.cs): which enemies already began their move.

/// <summary>One CardSelectCmd.From* prompt (host SelectionCapture.cs SelectionPrompt, fields the advisor reads).</summary>
public sealed class SelectionPrompt
{
    public long Serial;
    public CardSelectEntry Entry;
    public CardSelectEntry InnerEntry;
    public CardSelectKind Kind;
    public Player Player = null!;
    public bool HasPrefs;
    public CardSelectorPrefs Prefs;
    public bool CanSkip;
    public CardPile? Pile;
    public PileType? PileType;
    public AbstractModel? SourceModel;
    public PlayerChoiceContext? ChoiceContext;
    public ChoiceContextKind ContextKind;
    public IReadOnlyList<CardModel>? GivenCards;
    public List<CardCreationResult>? GivenResults;
    public bool HasFilter;
    public Func<CardModel, bool>? Filter;
    public Func<CardModel, int>? SortingOrder;
    public EnchantmentModel? Enchantment;
    public int EnchantmentAmount;
    public Func<CardModel, CardTransformation>? CardToTransformation;
    public int ExpectMin;
    public int ExpectMax;
    public Task? Task;

    internal CardSelectEntry AwaitingInner;
    internal CardSelectEntry AwaitingInner2;

    public bool IsOpen => Task != null && !Task.IsCompleted;

    public override string ToString() => $"#{Serial} {Entry}/{Kind}";
}

public sealed class SelectionScope
{
    public SelectionPrompt Prompt = null!;
    public SelectionPrompt? Previous;
    public bool Created;
}

public static class SelectionCapture
{
    private static readonly AsyncLocal<SelectionPrompt?> _current = new AsyncLocal<SelectionPrompt?>();
    private static long _serial;

    /// <summary>Prompts whose outermost From* call has returned its Task, newest last (main thread only).</summary>
    private static readonly List<SelectionPrompt> _open = new List<SelectionPrompt>();

    public static int PatchCount { get; private set; }

    /// <summary>The newest open prompt, optionally for one player. Completed prompts are dropped.</summary>
    public static SelectionPrompt? Top(Player? player = null)
    {
        SelectionPrompt? newest = null;
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            SelectionPrompt prompt = _open[i];
            if (!prompt.IsOpen)
            {
                _open.RemoveAt(i);
            }
            else if (newest == null && (player == null || ReferenceEquals(prompt.Player, player)))
            {
                newest = prompt;
            }
        }
        return newest;
    }

    public static void Clear() => _open.Clear();

    public static void Install(Harmony h)
    {
        Type ctx = typeof(PlayerChoiceContext);
        Type prefs = typeof(CardSelectorPrefs);
        Type player = typeof(Player);
        Type cards = typeof(IReadOnlyList<CardModel>);
        Patch(h, nameof(CardSelectCmd.FromChooseACardScreen), nameof(PreChooseACard), ctx, cards, player, typeof(bool));
        Patch(h, nameof(CardSelectCmd.FromSimpleGridForRewards), nameof(PreSimpleGridForRewards), ctx, typeof(List<CardCreationResult>), player, prefs);
        Patch(h, nameof(CardSelectCmd.FromSimpleGrid), nameof(PreSimpleGrid), ctx, cards, player, prefs);
        Patch(h, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPile), ctx, typeof(CardPile), player, prefs);
        Patch(h, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPileFiltered), ctx, typeof(CardPile), player, prefs, typeof(Func<CardModel, bool>));
        Patch(h, nameof(CardSelectCmd.FromDeckForUpgrade), nameof(PreDeckForUpgrade), player, prefs);
        Patch(h, nameof(CardSelectCmd.FromDeckForTransformation), nameof(PreDeckForTransformation), player, prefs, typeof(Func<CardModel, CardTransformation>));
        Patch(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantment), player, typeof(EnchantmentModel), typeof(int), prefs);
        Patch(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentFiltered), player, typeof(EnchantmentModel), typeof(int), typeof(Func<CardModel, bool>), prefs);
        Patch(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentCards), cards, typeof(EnchantmentModel), typeof(int), prefs);
        // Host order: FromDeckGeneric before its non-async wrapper FromDeckForRemoval (else the inner call is inlined unpatched).
        Patch(h, nameof(CardSelectCmd.FromDeckGeneric), nameof(PreDeckGeneric), player, prefs, typeof(Func<CardModel, bool>), typeof(Func<CardModel, int>));
        Patch(h, nameof(CardSelectCmd.FromDeckForRemoval), nameof(PreDeckForRemoval), player, prefs, typeof(Func<CardModel, bool>));
        Patch(h, nameof(CardSelectCmd.FromHand), nameof(PreHand), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        Patch(h, nameof(CardSelectCmd.FromHandForDiscard), nameof(PreHandForDiscard), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        Patch(h, nameof(CardSelectCmd.FromHandForUpgrade), nameof(PreHandForUpgrade), ctx, player, typeof(AbstractModel));
        if (PatchCount != 15)
        {
            Log.Warn($"SelectionCapture installed {PatchCount} of 15 CardSelectCmd.From* captures (continuing for multi-mod compatibility).");
        }
    }

    private static void Patch(Harmony h, string method, string prefix, params Type[] signature)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(CardSelectCmd), method, signature);
            if (target == null)
            {
                Log.Warn("SelectionCapture skipped missing target CardSelectCmd." + method + "(" + string.Join(", ", Array.ConvertAll(signature, t => t.Name)) + ")");
                return;
            }
            h.Patch(target,
                prefix: new HarmonyMethod(typeof(SelectionCapture).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)),
                postfix: new HarmonyMethod(typeof(SelectionCapture).GetMethod(nameof(Post), BindingFlags.NonPublic | BindingFlags.Static)));
            PatchCount++;
        }
        catch (Exception e)
        {
            Log.Warn($"SelectionCapture patch CardSelectCmd.{method} failed: {e.Message}");
        }
    }

    private static SelectionPrompt Enter(CardSelectEntry entry, Player? player, out SelectionScope scope)
    {
        SelectionPrompt? previous = _current.Value;
        SelectionPrompt prompt;
        bool created;
        if (previous != null && previous.Task == null
            && (previous.AwaitingInner == entry || previous.AwaitingInner2 == entry)
            && (player == null || ReferenceEquals(previous.Player, player)))
        {
            prompt = previous;
            prompt.AwaitingInner = CardSelectEntry.None;
            prompt.AwaitingInner2 = CardSelectEntry.None;
            created = false;
        }
        else
        {
            prompt = new SelectionPrompt { Serial = ++_serial, Entry = entry };
            if (player != null)
            {
                prompt.Player = player;
            }
            created = true;
        }
        prompt.InnerEntry = entry;
        scope = new SelectionScope { Prompt = prompt, Previous = previous, Created = created };
        _current.Value = prompt;
        return prompt;
    }

    private static void Post(object __result, SelectionScope __state)
    {
        if (__state == null)
        {
            return;
        }
        if (__state.Created)
        {
            __state.Prompt.Task = __result as Task;
            if (__state.Prompt.IsOpen)
            {
                _open.Add(__state.Prompt);
            }
        }
        _current.Value = __state.Previous;
    }

    private static void SetContext(SelectionPrompt p, PlayerChoiceContext? context, AbstractModel? explicitSource)
    {
        p.ChoiceContext = context;
        p.ContextKind = KindOf(context, p.Player);
        AbstractModel? source = explicitSource ?? context?.LastInvolvedModel;
        if (source == null)
        {
            source = context switch
            {
                HookPlayerChoiceContext hook => hook.Source,
                BranchingPlayerChoiceContext branching => branching.Source,
                _ => null,
            };
        }
        if (source != null)
        {
            p.SourceModel = source;
        }
    }

    private static ChoiceContextKind KindOf(PlayerChoiceContext? context, Player? chooser)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            switch (context)
            {
                case null:
                    return ChoiceContextKind.None;
                case GameActionPlayerChoiceContext:
                    return ChoiceContextKind.GameAction;
                case HookPlayerChoiceContext:
                    return ChoiceContextKind.Hook;
                case BlockingPlayerChoiceContext:
                    return ChoiceContextKind.Blocking;
                case BranchingPlayerChoiceContext branching:
                {
                    PlayerChoiceContext original = branching._originalContext;
                    if (branching._createdContext != null)
                    {
                        return ChoiceContextKind.Hook;
                    }
                    if (!original.OwnerId.HasValue || !original.GameActionType.HasValue || chooser == null || chooser.NetId == original.OwnerId)
                    {
                        context = original;
                        continue;
                    }
                    return ChoiceContextKind.Hook;
                }
                default:
                    return ChoiceContextKind.Other;
            }
        }
        return ChoiceContextKind.Other;
    }

    private static void SetPrefs(SelectionPrompt p, CardSelectorPrefs prefs)
    {
        p.HasPrefs = true;
        p.Prefs = prefs;
        p.ExpectMin = prefs.MinSelect;
        p.ExpectMax = prefs.MaxSelect;
    }

    // ---- prefixes (parameter names = the game's parameter names) ----

    private static void PreChooseACard(PlayerChoiceContext context, IReadOnlyList<CardModel> cards, Player player, bool canSkip, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.ChooseACardScreen, player, out __state);
        p.Kind = CardSelectKind.ChooseACard;
        p.CanSkip = canSkip;
        p.GivenCards = cards;
        p.ExpectMin = 0;
        p.ExpectMax = 1;
        SetContext(p, context, null);
    }

    private static void PreSimpleGridForRewards(PlayerChoiceContext context, List<CardCreationResult> cards, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.SimpleGridForRewards, player, out __state);
        p.Kind = CardSelectKind.SimpleGridRewards;
        p.GivenResults = cards;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreSimpleGrid(PlayerChoiceContext context, IReadOnlyList<CardModel> cardsIn, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.SimpleGrid, player, out __state);
        p.Kind = CardSelectKind.SimpleGrid;
        p.GivenCards = cardsIn;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreCombatPile(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.CombatPile, player, out __state);
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
        p.AwaitingInner = CardSelectEntry.CombatPileFiltered;
    }

    private static void PreCombatPileFiltered(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.CombatPileFiltered, player, out __state);
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        p.HasFilter = filter != null && p.Entry == CardSelectEntry.CombatPileFiltered;
        p.Filter = p.HasFilter ? filter : null;
        SetPrefs(p, prefs);
        SetContext(p, context, null);
    }

    private static void PreDeckForUpgrade(Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckForUpgrade, player, out __state);
        p.Kind = CardSelectKind.DeckUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetPrefs(p, prefs);
    }

    private static void PreDeckForTransformation(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckForTransformation, player, out __state);
        p.Kind = CardSelectKind.DeckTransform;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.CardToTransformation = cardToTransformation;
        SetPrefs(p, prefs);
    }

    private static void PreDeckForEnchantment(Player player, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantment, player, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        SetPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentFiltered;
    }

    private static void PreDeckForEnchantmentFiltered(Player player, EnchantmentModel enchantment, int amount, Func<CardModel?, bool>? additionalFilter, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantmentFiltered, player, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.HasFilter = additionalFilter != null;
        SetPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentCards;
    }

    private static void PreDeckForEnchantmentCards(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        Player? owner = cards != null && cards.Count > 0 ? cards[0].Owner : null;
        SelectionPrompt p = Enter(CardSelectEntry.DeckForEnchantmentCards, owner, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.GivenCards = cards;
        SetPrefs(p, prefs);
    }

    private static void PreDeckForRemoval(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckForRemoval, player, out __state);
        p.Kind = CardSelectKind.DeckRemoval;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.HasFilter = filter != null;
        SetPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckGeneric;
    }

    private static void PreDeckGeneric(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.DeckGeneric, player, out __state);
        if (p.Entry == CardSelectEntry.DeckGeneric)
        {
            p.Kind = CardSelectKind.DeckGeneric;
            p.HasFilter = filter != null;
        }
        p.Filter = filter;
        p.SortingOrder = sortingOrder;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetPrefs(p, prefs);
    }

    private static void PreHand(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.Hand, player, out __state);
        if (p.Entry == CardSelectEntry.Hand)
        {
            p.Kind = CardSelectKind.Hand;
        }
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetPrefs(p, prefs);
        SetContext(p, context, source);
    }

    private static void PreHandForDiscard(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.HandForDiscard, player, out __state);
        p.Kind = CardSelectKind.HandDiscard;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetPrefs(p, prefs);
        SetContext(p, context, source);
        p.AwaitingInner = CardSelectEntry.Hand;
    }

    private static void PreHandForUpgrade(PlayerChoiceContext context, Player player, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = Enter(CardSelectEntry.HandForUpgrade, player, out __state);
        p.Kind = CardSelectKind.HandUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.ExpectMin = 1;
        p.ExpectMax = 1;
        SetContext(p, context, source);
    }
}

/// <summary>
/// Which enemies have begun their move in the current enemy turn (host DriverPatches.cs, enemy-turn-intent-performed):
/// the UI hides an enemy's intent right before Creature.TakeTurn (CombatManager.ExecuteEnemyTurn). Read-only prefix.
/// </summary>
public static class IntentTracker
{
    private static readonly List<Creature> _acted = new List<Creature>(8);
    private static CombatState? _state;
    private static int _round = -1;

    public static void Install(Harmony h)
    {
        MethodInfo target = AccessTools.Method(typeof(Creature), nameof(Creature.TakeTurn))
            ?? throw new MissingMethodException("Creature.TakeTurn");
        h.Patch(target, prefix: new HarmonyMethod(typeof(IntentTracker).GetMethod(nameof(TakeTurnPrefix), BindingFlags.NonPublic | BindingFlags.Static)));
    }

    private static void TakeTurnPrefix(Creature __instance)
    {
        if (__instance.CombatState is not CombatState cs)
        {
            return;
        }
        if (!ReferenceEquals(cs, _state) || cs.RoundNumber != _round)
        {
            _acted.Clear();
            _state = cs;
            _round = cs.RoundNumber;
        }
        _acted.Add(__instance);
    }

    public static bool IntentPerformed(Creature creature)
    {
        if (_state == null || !ReferenceEquals(creature.CombatState, _state) || _state.CurrentSide != CombatSide.Enemy || _state.RoundNumber != _round)
        {
            return false;
        }
        for (int i = 0; i < _acted.Count; i++)
        {
            if (ReferenceEquals(_acted[i], creature))
            {
                return true;
            }
        }
        return false;
    }
}
