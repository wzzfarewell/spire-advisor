using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Obs.Encoding;

namespace SpireAdvisor.Decisions;

// CARD_SELECT for the real client. Ported from SpireHost.Driver.Combat:
//   CandidateList.Rebuild     = RemoteSelection.cs RemoteCandidates.Rebuild (the list the entry point hands its screen)
//   SelectionRules.Compute    = CardSelection.cs SelectionRules.Compute
//   Classes.Build             = CardSelection.cs CanonicalCandidates.Build / BuildWithProvider (provider = the obs encoder)
//   CardSelectBuilder.Build   = CardSelection.cs CardSelectFrame.Initialise + Build
// The picks so far come from the open screen (the real UI's selection) instead of the host's own SELECT log.

public static class CandidateList
{
    public static List<CardModel> Rebuild(SelectionPrompt p)
    {
        Player player = p.Player;
        switch (p.InnerEntry)
        {
            case CardSelectEntry.ChooseACardScreen:
                return new List<CardModel>(p.GivenCards!);
            case CardSelectEntry.SimpleGridForRewards:
                return p.GivenResults!.Select((CardCreationResult c) => c.Card).ToList();
            case CardSelectEntry.SimpleGrid:
                return p.GivenCards!.ToList();
            case CardSelectEntry.CombatPileFiltered:
            {
                CardPile pile = p.Pile!;
                Func<CardModel, bool>? filter = p.Filter;
                IEnumerable<CardModel> enumerable = filter == null ? pile.Cards : pile.Cards.Where(filter).ToList();
                if (pile.Type == PileType.Draw)
                {
                    enumerable = from x in enumerable
                                 orderby x.Rarity, x
                                 select x;
                }
                return enumerable.ToList();
            }
            case CardSelectEntry.DeckForUpgrade:
                return PileType.Deck.GetPile(player).Cards.Where((CardModel c) => c.IsUpgradable).ToList();
            case CardSelectEntry.DeckForTransformation:
                return PileType.Deck.GetPile(player).Cards.Where((CardModel c) => c.Type != CardType.Quest && c.IsTransformable).ToList();
            case CardSelectEntry.DeckForEnchantmentCards:
            {
                IReadOnlyList<CardModel> cards = p.GivenCards!;
                List<CardModel> list = new List<CardModel>();
                if (cards.Count > 0)
                {
                    Player owner = cards[0].Owner;
                    Dictionary<CardModel, int> indexMap = PileType.Deck.GetPile(owner).Cards.Select((CardModel card, int index) => new { card, index }).ToDictionary(x => x.card, x => x.index);
                    list = cards.OrderBy((CardModel c) => indexMap[c]).ToList();
                }
                return list;
            }
            case CardSelectEntry.DeckGeneric:
            {
                List<CardModel> source = PileType.Deck.GetPile(player).Cards.ToList();
                Func<CardModel, bool>? filter = p.Filter;
                List<CardModel> list = filter == null ? source.ToList() : source.Where(filter).ToList();
                Func<CardModel, int>? sortingOrder = p.SortingOrder;
                if (sortingOrder != null)
                {
                    list = list.OrderBy(sortingOrder).ToList();
                }
                return list;
            }
            case CardSelectEntry.Hand:
            {
                Func<CardModel, bool>? filter = p.Filter;
                return PileType.Hand.GetPile(player).Cards.Where(filter ?? ((CardModel _) => true)).ToList();
            }
            case CardSelectEntry.HandForUpgrade:
                return PileType.Hand.GetPile(player).Cards.Where((CardModel c) => c.IsUpgradable).ToList();
            default:
                throw new InvalidOperationException("no candidate list for the innermost entry " + p.InnerEntry + " of prompt " + p);
        }
    }
}

public struct SelectionRules
{
    public int EffMin;
    public int EffMax;
    public bool NeedConfirm;
    public bool Cancelable;
    public bool ZeroAllowed;
    public int ContextMin;
    public int ContextMax;
    public bool OnlyCancel;
    public bool SoftlockAvoided;

    public static bool IsDeckKind(CardSelectKind kind)
    {
        return kind == CardSelectKind.DeckUpgrade || kind == CardSelectKind.DeckTransform || kind == CardSelectKind.DeckEnchant
            || kind == CardSelectKind.DeckRemoval || kind == CardSelectKind.DeckGeneric;
    }

    public static SelectionRules Compute(SelectionPrompt p, int n)
    {
        bool manual;
        int lo;
        int hi;
        int prefMin = p.HasPrefs ? Math.Max(0, p.Prefs.MinSelect) : 0;
        int prefMax = p.HasPrefs ? p.Prefs.MaxSelect : 0;
        switch (p.Kind)
        {
            case CardSelectKind.ChooseACard:
                lo = 1;
                hi = 1;
                manual = false;
                break;
            case CardSelectKind.HandUpgrade:
                lo = 1;
                hi = 1;
                manual = false;
                break;
            case CardSelectKind.CombatPile:
                lo = Math.Min(prefMin, n);
                hi = Math.Min(prefMax, n);
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckUpgrade:
                lo = prefMax;
                hi = prefMax;
                manual = p.Prefs.RequireManualConfirmation;
                break;
            case CardSelectKind.DeckEnchant:
            case CardSelectKind.DeckTransform:
            case CardSelectKind.DeckRemoval:
            case CardSelectKind.DeckGeneric:
                lo = prefMin;
                hi = prefMin != prefMax ? Math.Min(prefMax, n) : prefMax;
                if (p.Kind == CardSelectKind.DeckEnchant && lo < 1)
                {
                    lo = 1;
                }
                manual = p.Prefs.RequireManualConfirmation;
                break;
            default:
                lo = prefMin;
                hi = Math.Min(prefMax, n);
                manual = p.HasPrefs && p.Prefs.RequireManualConfirmation;
                break;
        }
        SelectionRules r = default;
        r.Cancelable = p.HasPrefs && p.Prefs.Cancelable && IsDeckKind(p.Kind);
        bool completable = lo <= hi && hi <= n;
        if (!completable)
        {
            if (r.Cancelable)
            {
                r.OnlyCancel = true;
                lo = 1;
                hi = 0;
            }
            else
            {
                r.SoftlockAvoided = true;
                hi = Math.Min(Math.Max(prefMax, 1), n);
                lo = hi;
            }
        }
        r.EffMin = lo;
        r.EffMax = hi;
        bool fixedCount = p.Kind == CardSelectKind.ChooseACard || p.Kind == CardSelectKind.HandUpgrade;
        r.NeedConfirm = !fixedCount && (manual || lo != hi);
        r.ZeroAllowed = (lo == 0 || (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)) && !r.Cancelable;
        r.ContextMin = Math.Max(0, Math.Min(lo, hi));
        r.ContextMax = Math.Max(0, hi);
        if (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)
        {
            r.ContextMin = 0;
        }
        return r;
    }
}

/// <summary>Classes of identical candidates in the encoder's canonical content-key order (host CanonicalCandidates.BuildWithProvider).</summary>
public static class Classes
{
    public static void Build(ObsEncoder provider, RunContext ctx, IReadOnlyList<CardModel> raw, PileType pile, int seat, bool unpowered,
        out List<CardModel> options, out List<int>? counts, out List<List<CardModel>> members)
    {
        int n = raw.Count;
        if (n == 0)
        {
            options = new List<CardModel>();
            counts = null;
            members = new List<List<CardModel>>();
            return;
        }
        List<CardModel> representatives = new List<CardModel>(n);
        List<int> sizes = new List<int>(n);
        provider.CanonicalClasses(ctx, raw, pile, seat, unpowered, representatives, sizes);
        int k = representatives.Count;
        if (k == 0 || sizes.Count != k)
        {
            throw new InvalidOperationException($"the class provider returned {k} classes and {sizes.Count} sizes for {n} candidates");
        }
        int total = 0;
        for (int j = 0; j < k; j++)
        {
            if (sizes[j] < 1)
            {
                throw new InvalidOperationException($"the class provider returned a class of size {sizes[j]}");
            }
            total += sizes[j];
        }
        if (total != n)
        {
            throw new InvalidOperationException($"the class sizes of the provider sum to {total} for {n} candidates");
        }
        int[] classOf = new int[n];
        Array.Fill(classOf, -1);
        int[] assigned = new int[k];
        for (int j = 0; j < k; j++)
        {
            int at = -1;
            for (int i = 0; i < n; i++)
            {
                if (ReferenceEquals(raw[i], representatives[j]))
                {
                    at = i;
                    break;
                }
            }
            if (at < 0 || classOf[at] >= 0)
            {
                throw new InvalidOperationException(at < 0 ? "a class representative of the provider is not one of the candidates" : "the provider returned one card as the representative of two classes");
            }
            classOf[at] = j;
            assigned[j] = 1;
        }
        if (k < n)
        {
            string[] representativeKey = new string[k];
            for (int j = 0; j < k; j++)
            {
                representativeKey[j] = CardClassKey.Of(representatives[j]);
            }
            List<CardModel> pair = new List<CardModel>(2);
            List<CardModel> pairClasses = new List<CardModel>(2);
            List<int> pairCounts = new List<int>(2);
            for (int i = 0; i < n; i++)
            {
                if (classOf[i] >= 0)
                {
                    continue;
                }
                string key = CardClassKey.Of(raw[i]);
                int found = -1;
                for (int pass = 0; pass < 2 && found < 0; pass++)
                {
                    for (int j = 0; j < k; j++)
                    {
                        if (assigned[j] >= sizes[j] || (representativeKey[j] == key) != (pass == 0))
                        {
                            continue;
                        }
                        pair.Clear();
                        pair.Add(representatives[j]);
                        pair.Add(raw[i]);
                        pairClasses.Clear();
                        pairCounts.Clear();
                        provider.CanonicalClasses(ctx, pair, pile, seat, unpowered, pairClasses, pairCounts);
                        bool same = pairClasses.Count == 1 && pairCounts.Count == 1 && pairCounts[0] == 2;
                        bool different = pairClasses.Count == 2 && pairCounts.Count == 2 && pairCounts[0] == 1 && pairCounts[1] == 1;
                        if (same == different)
                        {
                            throw new InvalidOperationException($"the class provider answered {pairClasses.Count} classes for a pair of cards");
                        }
                        if (same)
                        {
                            found = j;
                            break;
                        }
                    }
                }
                if (found < 0)
                {
                    throw new InvalidOperationException("a candidate belongs to none of the provider's classes that still has room: " + raw[i].Id.Entry);
                }
                classOf[i] = found;
                assigned[found]++;
            }
        }
        members = new List<List<CardModel>>(k);
        for (int j = 0; j < k; j++)
        {
            if (assigned[j] != sizes[j])
            {
                throw new InvalidOperationException($"class {j}: {assigned[j]} instances found, the provider said {sizes[j]}");
            }
            members.Add(new List<CardModel>(sizes[j]));
        }
        for (int i = 0; i < n; i++)
        {
            members[classOf[i]].Add(raw[i]);
        }
        options = new List<CardModel>(k);
        bool anyMerged = false;
        for (int j = 0; j < k; j++)
        {
            options.Add(members[j][0]);
            anyMerged |= sizes[j] > 1;
        }
        counts = anyMerged ? sizes : null;
    }
}

/// <summary>
/// One open prompt as a CARD_SELECT decision. Built once per prompt (candidates, classes, rules: host
/// CardSelectFrame.Initialise), then per scan with the current picks (host CardSelectFrame.Build).
/// </summary>
public sealed class CardSelectBuilder
{
    public readonly SelectionPrompt Prompt;
    private readonly CardSelectContext _context = new CardSelectContext();
    private readonly List<CardModel> _raw;
    private List<CardModel> _options = null!;
    private List<int>? _counts;
    private List<List<CardModel>>? _members;
    private SelectionRules _rules;

    /// <summary>Picked instances in pick order (kept across scans: the screens hold their selection in a HashSet).</summary>
    private readonly List<CardModel> _pickOrder = new List<CardModel>(8);

    public CardSelectBuilder(SelectionPrompt prompt, RunContext ctx, ObsEncoder classProvider, int seat)
    {
        Prompt = prompt;
        // Rebuilt when the prompt's screen is first seen open: the real branch of every entry point awaits
        // SignalPlayerChoiceBegun before it computes the list, so the list does not exist yet when the From* call returns.
        _raw = CandidateList.Rebuild(prompt);
        Initialise(ctx, classProvider, seat);
    }

    public CardSelectContext Context => _context;

    public IReadOnlyList<CardModel> Raw => _raw;

    public IReadOnlyList<CardModel> Options => _options;

    public int ClassSize(int ordinal) => _counts != null ? _counts[ordinal] : 1;

    private static bool MergesCandidates(SelectionPrompt p)
    {
        switch (p.Kind)
        {
            case CardSelectKind.CombatPile:
            case CardSelectKind.DeckUpgrade:
            case CardSelectKind.DeckTransform:
            case CardSelectKind.DeckEnchant:
            case CardSelectKind.DeckRemoval:
            case CardSelectKind.DeckGeneric:
                return true;
            default:
                return false;
        }
    }

    private void Initialise(RunContext ctx, ObsEncoder classProvider, int seat)
    {
        SelectionPrompt p = Prompt;
        int n = _raw.Count;
        if (MergesCandidates(p))
        {
            bool unpowered = p.HasPrefs && p.Prefs.UnpoweredPreviews;
            Classes.Build(classProvider, ctx, _raw, p.PileType ?? PileType.None, seat, unpowered, out _options, out _counts, out List<List<CardModel>> members);
            _members = members;
        }
        else
        {
            _options = _raw;
            _counts = null;
            _members = null;
            if ((p.Kind == CardSelectKind.SimpleGrid || p.Kind == CardSelectKind.SimpleGridRewards) && p.HasPrefs && p.Prefs.Comparison != null && n > 1)
            {
                List<CardModel> shown = new List<CardModel>(_raw);
                shown.Sort(p.Prefs.Comparison);
                _options = shown;
                _context.SortedByComparison = true;
            }
        }
        _rules = SelectionRules.Compute(p, n);
        _context.Kind = p.Kind;
        _context.Player = p.Player;
        _context.Options = _options;
        _context.OptionCounts = _counts;
        _context.MinSelect = _rules.ContextMin;
        _context.MaxSelect = _rules.ContextMax;
        _context.Cancelable = _rules.Cancelable;
        _context.CanSkip = _rules.ZeroAllowed;
        _context.RequireManualConfirmation = _rules.NeedConfirm;
        _context.Prefs = p.HasPrefs ? p.Prefs : null;
        _context.SourceModel = p.SourceModel;
        _context.Pile = p.PileType;
        _context.Entry = p.Entry;
        _context.ContextKind = p.ContextKind;
        _context.RawMin = p.ExpectMin;
        _context.RawMax = p.ExpectMax;
        _context.InstanceCount = n;
        _context.Merged = _counts != null;
        _context.OptionPicked = new int[_options.Count];
        _context.Enchantment = p.Enchantment;
        _context.EnchantmentAmount = p.EnchantmentAmount;
        _context.CardToTransformation = p.CardToTransformation;
        if (p.HasPrefs && p.Prefs.Prompt != null)
        {
            _context.PromptTable = p.Prefs.Prompt.LocTable ?? "";
            _context.PromptKey = p.Prefs.Prompt.LocEntryKey ?? "";
        }
        else if (p.Kind == CardSelectKind.ChooseACard)
        {
            _context.PromptTable = "gameplay_ui";
            _context.PromptKey = "CHOOSE_CARD_HEADER";
        }
        else if (p.Kind == CardSelectKind.HandUpgrade)
        {
            _context.PromptTable = "gameplay_ui";
            _context.PromptKey = "CHOOSE_CARD_UPGRADE_HEADER";
        }
    }

    /// <summary>Ordinal of the class (option) that contains this candidate instance; -1 if it is none.</summary>
    public int OrdinalOf(CardModel instance)
    {
        if (_members == null)
        {
            for (int i = 0; i < _options.Count; i++)
            {
                if (ReferenceEquals(_options[i], instance))
                {
                    return i;
                }
            }
            return -1;
        }
        for (int i = 0; i < _members.Count; i++)
        {
            List<CardModel> m = _members[i];
            for (int j = 0; j < m.Count; j++)
            {
                if (ReferenceEquals(m[j], instance))
                {
                    return i;
                }
            }
        }
        return -1;
    }

    /// <summary>
    /// The decision for the current selection of the screen (<paramref name="selected"/>: the instances the screen shows
    /// as selected, any order). Picks keep the order in which they first appeared.
    /// </summary>
    public void Build(Decision d, IReadOnlyCollection<CardModel> selected, int seat)
    {
        for (int i = _pickOrder.Count - 1; i >= 0; i--)
        {
            if (!selected.Contains(_pickOrder[i]))
            {
                _pickOrder.RemoveAt(i);
            }
        }
        foreach (CardModel c in selected)
        {
            if (!_pickOrder.Contains(c))
            {
                _pickOrder.Add(c);
            }
        }
        _context.Picked.Clear();
        _context.PickedOrdinals.Clear();
        Array.Clear(_context.OptionPicked);
        for (int i = 0; i < _pickOrder.Count; i++)
        {
            int o = OrdinalOf(_pickOrder[i]);
            if (o < 0)
            {
                throw new InvalidOperationException("a selected card of the open screen is not a candidate of prompt " + Prompt + ": " + _pickOrder[i].Id.Entry);
            }
            _context.Picked.Add(_pickOrder[i]);
            _context.PickedOrdinals.Add(o);
            _context.OptionPicked[o]++;
        }
        CombatManager cm = CombatManager.Instance;
        bool inCombat = cm.IsInProgress;
        _context.InCombat = inCombat;
        if (inCombat)
        {
            CombatState? state = cm.DebugOnlyGetState();
            PlayerCombatState? pcs = Prompt.Player.PlayerCombatState;
            _context.DuringEnemyTurn = state != null && state.CurrentSide != CombatSide.Player;
            _context.OutsidePlayPhase = _context.DuringEnemyTurn || pcs == null || pcs.Phase != PlayerTurnPhase.Play;
        }
        else
        {
            _context.DuringEnemyTurn = false;
            _context.OutsidePlayPhase = false;
        }
        int k = _context.Picked.Count;
        UiConfirmOnly = false;
        d.Reset(DecisionKind.CardSelect, null, actingSeat: seat, subKind: (int)_context.Kind, context: _context);
        if (k == _rules.EffMax && !_rules.NeedConfirm && k > 0)
        {
            // The host completes a prompt without manual confirmation with the pick that reaches its upper bound; the
            // real hand selection (NPlayerHand never calls its CheckIfSelectionComplete in v0.113) and the deck
            // screens' preview still wait for the confirm button. That click is UI only: one action, auto-advanced.
            // Checked BEFORE adding Verb.Cancel so cancelable deck screens (Smith / Shop removal / Blitz) confirm the
            // preview instead of emitting Auto(Cancel) in an infinite Pick<->Cancel loop.
            d.Add(Verb.ConfirmSelection, seat);
            UiConfirmOnly = true;
            return;
        }
        if (k < _rules.EffMax)
        {
            int[] taken = _context.OptionPicked;
            for (int i = 0; i < _options.Count; i++)
            {
                int size = _counts != null ? _counts[i] : 1;
                if (taken[i] < size)
                {
                    d.Add(Verb.SelectCard, seat, GameRef.OfCard(_options[i], i));
                }
            }
        }
        if (k == 0)
        {
            if (_rules.ZeroAllowed)
            {
                d.Add(Verb.Skip, seat);
            }
        }
        else if (k >= _rules.EffMin && _rules.NeedConfirm)
        {
            d.Add(Verb.ConfirmSelection, seat);
        }
        if (_rules.Cancelable)
        {
            d.Add(Verb.Cancel, seat);
        }
        if (d.Actions.Count == 0 && k > 0)
        {
            d.Add(Verb.ConfirmSelection, seat);
            UiConfirmOnly = true;
        }
    }

    /// <summary>The last Build produced only the UI confirm click that the host folds into the completing pick (not a host decision).</summary>
    public bool UiConfirmOnly { get; private set; }
}
