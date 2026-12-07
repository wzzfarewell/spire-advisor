using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Obs.Encoding;
using Sts2Headless;
using ModelibActionKind = Sts2Headless.ActionKind;
using ModelibDecision = Sts2Headless.Decision;
using SpireDecision = SpireHost.Driver.Decision;
using SpireDecisionKind = SpireHost.Driver.DecisionKind;

namespace Modelib.Adapters.SpireNet;

internal static class SpireNetCardSelectBridge
{
    private static readonly Regex RangePattern = new(@"(\d+)\.\.(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// Rebuilds the candidate card list handed to the open CardSelect screen, mirroring SpireHost
    /// RemoteCandidates.Rebuild (SpireHost.Driver.Combat/RemoteSelection.cs).
    /// </summary>
    public static List<CardModel> RebuildCandidates(SelectionPrompt p)
    {
        Player player = p.Player;
        switch (p.InnerEntry)
        {
            case CardSelectEntry.ChooseACardScreen:
                return new List<CardModel>(p.GivenCards!);
            case CardSelectEntry.SimpleGridForRewards:
                return p.GivenResults!.Select(static c => c.Card).ToList();
            case CardSelectEntry.SimpleGrid:
                return p.GivenCards!.ToList();
            case CardSelectEntry.CombatPileFiltered:
            {
                CardPile pile = p.Pile!;
                Func<CardModel, bool>? filter = p.Filter;
                IEnumerable<CardModel> seq = filter == null ? pile.Cards : pile.Cards.Where(filter).ToList();
                if (pile.Type == PileType.Draw)
                    seq = seq.OrderBy(static x => x.Rarity).ThenBy(static x => x);
                return seq.ToList();
            }
            case CardSelectEntry.DeckForUpgrade:
                return PileType.Deck.GetPile(player).Cards.Where(static c => c.IsUpgradable).ToList();
            case CardSelectEntry.DeckForTransformation:
                return PileType.Deck.GetPile(player).Cards.Where(static c => c.Type != CardType.Quest && c.IsTransformable).ToList();
            case CardSelectEntry.DeckForEnchantmentCards:
            {
                IReadOnlyList<CardModel> cards = p.GivenCards!;
                var list = new List<CardModel>();
                if (cards.Count > 0)
                {
                    Player owner = cards[0].Owner;
                    var indexMap = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
                    IReadOnlyList<CardModel> deck = PileType.Deck.GetPile(owner).Cards;
                    for (int i = 0; i < deck.Count; i++) indexMap[deck[i]] = i;
                    list = cards.OrderBy(c => indexMap.TryGetValue(c, out int idx) ? idx : int.MaxValue).ToList();
                }
                return list;
            }
            case CardSelectEntry.DeckGeneric:
            {
                List<CardModel> source = PileType.Deck.GetPile(player).Cards.ToList();
                Func<CardModel, bool>? filter = p.Filter;
                List<CardModel> list = filter == null ? source : source.Where(filter).ToList();
                Func<CardModel, int>? sortingOrder = p.SortingOrder;
                if (sortingOrder != null) list = list.OrderBy(sortingOrder).ToList();
                return list;
            }
            case CardSelectEntry.Hand:
            {
                Func<CardModel, bool>? filter = p.Filter;
                return PileType.Hand.GetPile(player).Cards.Where(filter ?? (static _ => true)).ToList();
            }
            case CardSelectEntry.HandForUpgrade:
                return PileType.Hand.GetPile(player).Cards.Where(static c => c.IsUpgradable).ToList();
            default:
                throw new InvalidOperationException("No candidate list for CardSelect inner entry " + p.InnerEntry);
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

        public static bool IsDeckKind(CardSelectKind kind) =>
            kind is CardSelectKind.DeckUpgrade or CardSelectKind.DeckTransform or CardSelectKind.DeckEnchant
                or CardSelectKind.DeckRemoval or CardSelectKind.DeckGeneric;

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
                case CardSelectKind.HandUpgrade:
                    lo = 1; hi = 1; manual = false;
                    break;
                case CardSelectKind.CombatPile:
                    lo = Math.Min(prefMin, n); hi = Math.Min(prefMax, n); manual = p.Prefs.RequireManualConfirmation;
                    break;
                case CardSelectKind.DeckUpgrade:
                    lo = prefMax; hi = prefMax; manual = p.Prefs.RequireManualConfirmation;
                    break;
                case CardSelectKind.DeckEnchant:
                case CardSelectKind.DeckTransform:
                case CardSelectKind.DeckRemoval:
                case CardSelectKind.DeckGeneric:
                    lo = prefMin;
                    hi = prefMin != prefMax ? Math.Min(prefMax, n) : prefMax;
                    if (p.Kind == CardSelectKind.DeckEnchant && lo < 1) lo = 1;
                    manual = p.Prefs.RequireManualConfirmation;
                    break;
                default:
                    lo = prefMin; hi = Math.Min(prefMax, n); manual = p.HasPrefs && p.Prefs.RequireManualConfirmation;
                    break;
            }

            SelectionRules r = default;
            r.Cancelable = p.HasPrefs && p.Prefs.Cancelable && IsDeckKind(p.Kind);
            bool completable = lo <= hi && hi <= n;
            if (!completable)
            {
                if (r.Cancelable)
                {
                    r.OnlyCancel = true; lo = 1; hi = 0;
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
            bool fixedCount = p.Kind is CardSelectKind.ChooseACard or CardSelectKind.HandUpgrade;
            r.NeedConfirm = !fixedCount && (manual || lo != hi);
            r.ZeroAllowed = (lo == 0 || (p.Kind == CardSelectKind.ChooseACard && p.CanSkip)) && !r.Cancelable;
            r.ContextMin = Math.Max(0, Math.Min(lo, hi));
            r.ContextMax = Math.Max(0, hi);
            if (p.Kind == CardSelectKind.ChooseACard && p.CanSkip) r.ContextMin = 0;
            return r;
        }
    }

    public static void BuildCanonicalClasses(
        ObsEncoder provider,
        RunContext ctx,
        IReadOnlyList<CardModel> raw,
        PileType pile,
        int seat,
        bool unpowered,
        out List<CardModel> options,
        out List<int>? counts,
        out List<List<CardModel>> members)
    {
        int n = raw.Count;
        if (n == 0)
        {
            options = new List<CardModel>();
            counts = null;
            members = new List<List<CardModel>>();
            return;
        }

        var representatives = new List<CardModel>(n);
        var sizes = new List<int>(n);
        provider.CanonicalClasses(ctx, raw, pile, seat, unpowered, representatives, sizes);
        int k = representatives.Count;

        int[] classOf = new int[n];
        Array.Fill(classOf, -1);
        int[] assigned = new int[k];

        for (int j = 0; j < k; j++)
        {
            int at = -1;
            for (int i = 0; i < n; i++)
            {
                if (ReferenceEquals(raw[i], representatives[j])) { at = i; break; }
            }
            if (at < 0 || classOf[at] >= 0)
                throw new InvalidOperationException("Canonical class provider returned an invalid representative.");
            classOf[at] = j;
            assigned[j] = 1;
        }

        if (k < n)
        {
            string[] repKeys = new string[k];
            for (int j = 0; j < k; j++) repKeys[j] = CardClassKey.Of(representatives[j]);
            var pair = new List<CardModel>(2);
            var pairClasses = new List<CardModel>(2);
            var pairCounts = new List<int>(2);
            for (int i = 0; i < n; i++)
            {
                if (classOf[i] >= 0) continue;
                string key = CardClassKey.Of(raw[i]);
                int found = -1;
                for (int pass = 0; pass < 2 && found < 0; pass++)
                {
                    for (int j = 0; j < k; j++)
                    {
                        if (assigned[j] >= sizes[j] || (repKeys[j] == key) != (pass == 0)) continue;
                        pair.Clear(); pair.Add(representatives[j]); pair.Add(raw[i]);
                        pairClasses.Clear(); pairCounts.Clear();
                        provider.CanonicalClasses(ctx, pair, pile, seat, unpowered, pairClasses, pairCounts);
                        if (pairClasses.Count == 1 && pairCounts.Count == 1 && pairCounts[0] == 2)
                        {
                            found = j; break;
                        }
                    }
                }
                if (found < 0)
                    throw new InvalidOperationException("Candidate did not match any canonical class: " + raw[i].Id.Entry);
                classOf[i] = found;
                assigned[found]++;
            }
        }

        members = new List<List<CardModel>>(k);
        for (int j = 0; j < k; j++) members.Add(new List<CardModel>(sizes[j]));
        for (int i = 0; i < n; i++) members[classOf[i]].Add(raw[i]);

        options = new List<CardModel>(k);
        bool anyMerged = false;
        for (int j = 0; j < k; j++)
        {
            options.Add(members[j][0]);
            anyMerged |= sizes[j] > 1;
        }
        counts = anyMerged ? sizes : null;
    }

    internal sealed class PromptState
    {
        public readonly SelectionPrompt Prompt;
        public readonly CardSelectContext Context = new();
        public readonly List<CardModel> Raw;
        public readonly List<CardModel> Options;
        public readonly List<int>? Counts;
        public readonly List<List<CardModel>>? Members;
        public readonly SelectionRules Rules;
        private readonly List<CardModel> _pickOrder = new(8);

        public PromptState(SelectionPrompt prompt, RunContext ctx, ObsEncoder classProvider, int seat)
        {
            Prompt = prompt;
            Raw = RebuildCandidates(prompt);
            int n = Raw.Count;

            if (MergesCandidates(prompt))
            {
                bool unpowered = prompt.HasPrefs && prompt.Prefs.UnpoweredPreviews;
                BuildCanonicalClasses(classProvider, ctx, Raw, prompt.PileType ?? PileType.None, seat, unpowered, out Options, out Counts, out List<List<CardModel>> members);
                Members = members;
            }
            else
            {
                Options = Raw;
                Counts = null;
                Members = null;
                if (prompt.Kind is CardSelectKind.SimpleGrid or CardSelectKind.SimpleGridRewards
                    && prompt.HasPrefs
                    && prompt.Prefs.Comparison != null
                    && n > 1)
                {
                    var sorted = new List<CardModel>(Raw);
                    sorted.Sort(prompt.Prefs.Comparison);
                    Options = sorted;
                    Context.SortedByComparison = true;
                }
            }

            Rules = SelectionRules.Compute(prompt, n);
            Context.Kind = prompt.Kind;
            Context.Player = prompt.Player;
            Context.Options = Options;
            Context.OptionCounts = Counts;
            Context.MinSelect = Rules.ContextMin;
            Context.MaxSelect = Rules.ContextMax;
            Context.Cancelable = Rules.Cancelable;
            Context.CanSkip = Rules.ZeroAllowed;
            Context.RequireManualConfirmation = Rules.NeedConfirm;
            Context.Prefs = prompt.HasPrefs ? prompt.Prefs : null;
            Context.SourceModel = prompt.SourceModel;
            Context.Pile = prompt.PileType;
            Context.Entry = prompt.Entry;
            Context.ContextKind = prompt.ContextKind;
            Context.RawMin = prompt.ExpectMin;
            Context.RawMax = prompt.ExpectMax;
            Context.InstanceCount = n;
            Context.Merged = Counts != null;
            Context.OptionPicked = new int[Options.Count];
            Context.Enchantment = prompt.Enchantment;
            Context.EnchantmentAmount = prompt.EnchantmentAmount;
            Context.CardToTransformation = prompt.CardToTransformation;

            if (prompt.HasPrefs && prompt.Prefs.Prompt != null)
            {
                Context.PromptTable = prompt.Prefs.Prompt.LocTable ?? "";
                Context.PromptKey = prompt.Prefs.Prompt.LocEntryKey ?? "";
            }
            else if (prompt.Kind == CardSelectKind.ChooseACard)
            {
                Context.PromptTable = "gameplay_ui";
                Context.PromptKey = "CHOOSE_CARD_HEADER";
            }
            else if (prompt.Kind == CardSelectKind.HandUpgrade)
            {
                Context.PromptTable = "gameplay_ui";
                Context.PromptKey = "CHOOSE_CARD_UPGRADE_HEADER";
            }
        }

        private static bool MergesCandidates(SelectionPrompt p) =>
            p.Kind is CardSelectKind.CombatPile or CardSelectKind.DeckUpgrade or CardSelectKind.DeckTransform
                or CardSelectKind.DeckEnchant or CardSelectKind.DeckRemoval or CardSelectKind.DeckGeneric;

        public int OrdinalOf(CardModel instance)
        {
            if (Members == null)
            {
                for (int i = 0; i < Options.Count; i++)
                    if (ReferenceEquals(Options[i], instance)) return i;
                return -1;
            }
            for (int i = 0; i < Members.Count; i++)
            {
                List<CardModel> m = Members[i];
                for (int j = 0; j < m.Count; j++)
                    if (ReferenceEquals(m[j], instance)) return i;
            }
            return -1;
        }

        private static readonly System.Reflection.PropertyInfo? PropSelecting =
            typeof(RunSession).GetProperty("Selecting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        private static readonly System.Reflection.PropertyInfo? PropSelectedIndices =
            typeof(RunSession).GetProperty("SelectedIndices", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        private static System.Reflection.PropertyInfo? _propPendingOptions;

        private static bool TryReadSessionPicks(RunSession session, List<CardModel> dest)
        {
            try
            {
                object? selecting = PropSelecting?.GetValue(session);
                if (selecting == null) return false;
                _propPendingOptions ??= selecting.GetType().GetProperty("Options", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (_propPendingOptions?.GetValue(selecting) is not IReadOnlyList<CardModel> sessionOpts) return false;
                if (PropSelectedIndices?.GetValue(session) is not IReadOnlyList<int> indices) return false;
                dest.Clear();
                for (int i = 0; i < indices.Count; i++)
                {
                    int idx = indices[i];
                    if (idx >= 0 && idx < sessionOpts.Count)
                        dest.Add(sessionOpts[idx]);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void BuildDecision(RunSession session, SpireDecision d, ModelibDecision modelibDecision, int seat)
        {
            // Prefer exact ordered picks directly from Modelib's RunSession.Selecting/SelectedIndices when active
            // (including 0 picks so stale _pickOrder cannot linger); fall back to Raw \ remaining Modelib choices
            // when session.Selecting is null (e.g. read-only sessions).
            if (TryReadSessionPicks(session, _pickOrder))
            {
                // Populated directly from active session picks.
            }
            else
            {
                var remainingRefs = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
                foreach (var ch in modelibDecision.Choices)
                {
                    if (ch.Kind == ModelibActionKind.SelectCard && ch.A is CardModel cm)
                        remainingRefs.Add(cm);
                }

                var selectedNow = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < Raw.Count; i++)
                {
                    if (!remainingRefs.Contains(Raw[i]))
                        selectedNow.Add(Raw[i]);
                }

                for (int i = _pickOrder.Count - 1; i >= 0; i--)
                {
                    if (!selectedNow.Contains(_pickOrder[i]))
                        _pickOrder.RemoveAt(i);
                }
                for (int i = 0; i < Raw.Count; i++)
                {
                    CardModel c = Raw[i];
                    if (selectedNow.Contains(c) && !_pickOrder.Contains(c))
                        _pickOrder.Add(c);
                }
            }

            Context.Picked.Clear();
            Context.PickedOrdinals.Clear();
            Array.Clear(Context.OptionPicked);
            for (int i = 0; i < _pickOrder.Count; i++)
            {
                int ord = OrdinalOf(_pickOrder[i]);
                if (ord >= 0)
                {
                    Context.Picked.Add(_pickOrder[i]);
                    Context.PickedOrdinals.Add(ord);
                    Context.OptionPicked[ord]++;
                }
            }

            FillCombatFlags(Context, Prompt.Player);

            int k = Context.Picked.Count;
            d.Reset(SpireDecisionKind.CardSelect, null, actingSeat: seat, subKind: (int)Context.Kind, context: Context);
            if (k < Rules.EffMax)
            {
                for (int i = 0; i < Options.Count; i++)
                {
                    int size = Counts != null ? Counts[i] : 1;
                    if (Context.OptionPicked[i] < size)
                        d.Add(Verb.SelectCard, seat, GameRef.OfCard(Options[i], i));
                }
            }
            if (k == 0)
            {
                if (Rules.ZeroAllowed) d.Add(Verb.Skip, seat);
            }
            else if (k >= Rules.EffMin && Rules.NeedConfirm)
            {
                d.Add(Verb.ConfirmSelection, seat);
            }
            if (Rules.Cancelable) d.Add(Verb.Cancel, seat);
            if (d.Actions.Count == 0 && k > 0) d.Add(Verb.ConfirmSelection, seat);
        }

        public IReadOnlyList<object>? MembersForOrdinal(int ordinal) =>
            Members != null && ordinal >= 0 && ordinal < Members.Count ? Members[ordinal] : null;
    }

    public static void BuildFallbackDecision(SpireDecision d, Player player, ModelibDecision modelibDecision, int seat)
    {
        var cards = new List<CardModel>();
        bool hasConfirm = false;
        bool hasCancel = false;
        bool hasUpgradePreview = false;

        foreach (var ch in modelibDecision.Choices)
        {
            if (ch.Kind == ModelibActionKind.SelectCard && ch.A is CardModel cm)
            {
                cards.Add(cm);
                if (ch.B is CardModel) hasUpgradePreview = true;
            }
            else if (ch.Kind == ModelibActionKind.ConfirmSelection) hasConfirm = true;
            else if (ch.Kind == ModelibActionKind.Leave) hasCancel = true;
        }

        int minSel = 1;
        int maxSel = Math.Max(1, modelibDecision.Selected + 1);
        Match m = RangePattern.Match(modelibDecision.Context ?? "");
        if (m.Success)
        {
            int.TryParse(m.Groups[1].Value, out minSel);
            int.TryParse(m.Groups[2].Value, out maxSel);
        }

        PileType? pile = cards.Count > 0 ? cards[0].Pile?.Type : null;
        CardSelectKind kind = hasUpgradePreview
            ? (pile == PileType.Hand ? CardSelectKind.HandUpgrade : CardSelectKind.DeckUpgrade)
            : pile switch
            {
                PileType.Hand => CardSelectKind.Hand,
                PileType.Deck => CardSelectKind.DeckGeneric,
                PileType.Draw or PileType.Discard or PileType.Exhaust => CardSelectKind.CombatPile,
                _ => CardSelectKind.SimpleGrid,
            };

        var ctx = new CardSelectContext
        {
            Kind = kind,
            Player = player,
            Options = cards,
            OptionCounts = null,
            MinSelect = minSel,
            MaxSelect = maxSel,
            Cancelable = hasCancel,
            CanSkip = minSel == 0 && !hasCancel,
            RequireManualConfirmation = hasConfirm || minSel != maxSel,
            Pile = pile,
            RawMin = minSel,
            RawMax = maxSel,
            InstanceCount = cards.Count,
            Merged = false,
            OptionPicked = new int[cards.Count],
        };
        FillCombatFlags(ctx, player);

        d.Reset(SpireDecisionKind.CardSelect, null, actingSeat: seat, subKind: (int)kind, context: ctx);
        for (int i = 0; i < cards.Count; i++)
            d.Add(Verb.SelectCard, seat, GameRef.OfCard(cards[i], i));
        if (hasConfirm)
            d.Add(modelibDecision.Selected == 0 && minSel == 0 ? Verb.Skip : Verb.ConfirmSelection, seat);
        if (hasCancel)
            d.Add(Verb.Cancel, seat);
    }

    private static void FillCombatFlags(CardSelectContext ctx, Player player)
    {
        CombatManager cm = CombatManager.Instance;
        bool inCombat = cm.IsInProgress;
        ctx.InCombat = inCombat;
        if (inCombat)
        {
            CombatState? cs = cm.DebugOnlyGetState();
            PlayerCombatState? pcs = player.PlayerCombatState;
            ctx.DuringEnemyTurn = cs != null && cs.CurrentSide != CombatSide.Player;
            ctx.OutsidePlayPhase = ctx.DuringEnemyTurn || pcs == null || pcs.Phase != PlayerTurnPhase.Play;
        }
        else
        {
            ctx.DuringEnemyTurn = false;
            ctx.OutsidePlayPhase = false;
        }
    }
}
