using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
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
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace Modelib.Adapters.SpireNet;

/// <summary>One CardSelectCmd.From* prompt captured read-only for SpireNet's CardSelectContext.</summary>
internal sealed class SelectionPrompt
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

/// <summary>
/// Strictly read-only Harmony instrumentation for the SpireNet Modelib adapter:
///   1. Public draw-pile position knowledge (14 patches matching SpireHost DrawPileKnowledgePatches; zero RNG/hidden reads).
///   2. CardSelectCmd.From* metadata capture (15 patches; zero behavioral change).
///   3. Enemy-turn intent-performed tracking (1 prefix on Creature.TakeTurn).
///   4. EncodingWriteGuard preview-clone event isolation (1 prefix on CardModel.DeepCloneFields active ONLY
///      while SpireNetEncoder.Encode is cloning a temporary upgrade/enchant/transform preview card, preventing
///      copied event delegates on the throwaway clone from waking CombatStateTracker).
/// </summary>
internal static class SpireNetInstrumentation
{
    private const string HarmonyId = "sts2.modelib.spirenet";
    private const string DrawHarmonyId = "sts2.modelib.spirenet.draw";
    public const int ExpectedDrawPatchCount = 14;

    private static readonly object Gate = new object();
    private static bool _installed;
    private static volatile bool _drawHooksFullyInstalled;
    private static readonly ConditionalWeakTable<IRunState, DrawPileKnowledge> SharedDrawKnowledge = new();
    private static WeakReference<IRunState>? _lastInstrumentedRun;

    // ---- Preview clone isolation (active ONLY during SpireNetEncoder.Encode) ----

    private static readonly FieldInfo[] CardModelDelegateFields = DiscoverCardDelegateFields();

    [ThreadStatic]
    private static bool _isolatingPreviewClone;

    [ThreadStatic]
    private static HashSet<CardModel>? _liveCardsSnapshot;

    public readonly struct PreviewCloneScope : IDisposable
    {
        private readonly bool _prevFlag;
        private readonly HashSet<CardModel>? _prevLive;

        internal PreviewCloneScope(HashSet<CardModel> liveCards)
        {
            _prevFlag = _isolatingPreviewClone;
            _prevLive = _liveCardsSnapshot;
            _liveCardsSnapshot = liveCards;
            _isolatingPreviewClone = true;
        }

        public void Dispose()
        {
            _isolatingPreviewClone = _prevFlag;
            _liveCardsSnapshot = _prevLive;
        }
    }

    public static PreviewCloneScope EnterPreviewCloneGuard(HashSet<CardModel> liveCards) =>
        new PreviewCloneScope(liveCards);

    private static FieldInfo[] DiscoverCardDelegateFields()
    {
        var list = new List<FieldInfo>();
        Type? cur = typeof(CardModel);
        while (cur != null && cur != typeof(object))
        {
            foreach (FieldInfo fi in cur.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (typeof(MulticastDelegate).IsAssignableFrom(fi.FieldType))
                {
                    list.Add(fi);
                }
            }
            cur = cur.BaseType;
        }
        return list.ToArray();
    }

    private static void BeforeCardDeepCloneFields(CardModel __instance)
    {
        if (!_isolatingPreviewClone)
        {
            return;
        }
        if (_liveCardsSnapshot != null && _liveCardsSnapshot.Contains(__instance))
        {
            return;
        }
        // Clear all copied event delegate fields on the throwaway preview clone before DeepCloneFields
        // runs EnchantInternal / AfflictInternal, so CombatStateTracker is never woken during encoding.
        for (int i = 0; i < CardModelDelegateFields.Length; i++)
        {
            CardModelDelegateFields[i].SetValue(__instance, null);
        }
    }

    // ---- Lifecycle ----

    /// <summary>
    /// Returns the single shared <see cref="DrawPileKnowledge"/> instance for <paramref name="run"/>.
    /// Sharing per <see cref="RunState"/> guarantees that alternating advisor and play encoders (attach / shuffle /
    /// release / re-encode) always observe the exact same up-to-date draw-pile knowledge and never retain stale slots.
    /// </summary>
    public static DrawPileKnowledge GetOrCreateDrawKnowledge(IRunState run)
    {
        DrawPileKnowledge dk = SharedDrawKnowledge.GetOrCreateValue(run);
        if (!_drawHooksFullyInstalled)
        {
            dk.Clear();
        }
        return dk;
    }

    internal static DrawPileKnowledge? ResolveDrawKnowledge(Player? player)
    {
        if (!_drawHooksFullyInstalled)
        {
            return null;
        }
        IRunState? run = player?.RunState;
        return run != null ? SharedDrawKnowledge.GetOrCreateValue(run) : null;
    }

    public static void EnsureRunTracked(IRunState run)
    {
        if (_lastInstrumentedRun != null && _lastInstrumentedRun.TryGetTarget(out IRunState? prev) && ReferenceEquals(prev, run))
        {
            if (!_drawHooksFullyInstalled && SharedDrawKnowledge.TryGetValue(run, out DrawPileKnowledge? existing))
            {
                existing.Clear();
            }
            return;
        }
        _lastInstrumentedRun = new WeakReference<IRunState>(run);
        ResetTransientState();
        DrawPileKnowledge dk = SharedDrawKnowledge.GetOrCreateValue(run);
        if (!_drawHooksFullyInstalled)
        {
            dk.Clear();
        }
    }

    public static bool IsInstalled => _installed;
    public static bool DrawHooksFullyInstalled => _drawHooksFullyInstalled;

    public static void ResetTransientState()
    {
        _drawOp.Value = null;
        _openPrompts.Clear();
        _actedEnemies.Clear();
        _actedState = null;
        _actedRound = -1;
    }

    public static void TryEnsureInstalled()
    {
        if (_installed)
        {
            return;
        }
        // Only install Harmony hooks inside the running game on the main thread (never during headless unit tests).
        try
        {
            if (!NGame.IsMainThread())
            {
                return;
            }
        }
        catch
        {
            return;
        }

        lock (Gate)
        {
            if (_installed)
            {
                return;
            }
            var h = new Harmony(HarmonyId);
            var drawHarmony = new Harmony(DrawHarmonyId);
            _drawPatchCount = 0;
            _drawHooksFullyInstalled = false;
            try
            {
                try
                {
                    InstallDrawKnowledge(drawHarmony);
                    if (_drawPatchCount != ExpectedDrawPatchCount)
                    {
                        throw new InvalidOperationException($"expected {ExpectedDrawPatchCount} draw-knowledge patches, installed {_drawPatchCount}");
                    }
                    _drawHooksFullyInstalled = true;
                }
                catch (Exception ex)
                {
                    try { drawHarmony.UnpatchAll(DrawHarmonyId); } catch { }
                    _drawPatchCount = 0;
                    _drawHooksFullyInstalled = false;
                    _drawOp.Value = null;
                    if (_lastInstrumentedRun != null && _lastInstrumentedRun.TryGetTarget(out IRunState? activeRun)
                        && SharedDrawKnowledge.TryGetValue(activeRun, out DrawPileKnowledge? dk))
                    {
                        dk.Clear();
                    }
                    Log.Warn($"[Modelib.SpireNet] Draw-pile hooks incomplete ({ex.Message}); rolled back and disabled KnownDrawPositions (bit 11).");
                }

                InstallSelectionCapture(h);
                InstallIntentTracker(h);
                InstallPreviewCloneIsolation(h);
                _installed = true;
            }
            catch
            {
                try { drawHarmony.UnpatchAll(DrawHarmonyId); } catch { }
                try { h.UnpatchAll(HarmonyId); } catch { }
                _drawPatchCount = 0;
                _drawHooksFullyInstalled = false;
                throw;
            }
            string drawMsg = _drawHooksFullyInstalled ? $"{_drawPatchCount}" : "0 (DISABLED)";
            Log.Info($"[Modelib.SpireNet] Read-only instrumentation installed (draw={drawMsg}, select={_selectPatchCount}, intent=1, cloneGuard={CardModelDelegateFields.Length} delegate fields).");
        }
    }

    private static void InstallPreviewCloneIsolation(Harmony h)
    {
        MethodInfo? deepClone = AccessTools.DeclaredMethod(typeof(CardModel), "DeepCloneFields");
        if (deepClone != null)
        {
            h.Patch(
                deepClone,
                prefix: new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(nameof(BeforeCardDeepCloneFields), BindingFlags.NonPublic | BindingFlags.Static)!));
        }
    }

    // =====================================================================================================
    //  1. Enemy-turn intent-performed tracker
    // =====================================================================================================

    private static readonly List<Creature> _actedEnemies = new List<Creature>(8);
    private static CombatState? _actedState;
    private static int _actedRound = -1;

    private static void InstallIntentTracker(Harmony h)
    {
        MethodInfo target = AccessTools.Method(typeof(Creature), nameof(Creature.TakeTurn))
            ?? throw new MissingMethodException("Creature.TakeTurn");
        h.Patch(target, prefix: new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(nameof(TakeTurnPrefix), BindingFlags.NonPublic | BindingFlags.Static)!));
    }

    private static void TakeTurnPrefix(Creature __instance)
    {
        if (__instance.CombatState is not CombatState cs)
        {
            return;
        }
        if (!ReferenceEquals(cs, _actedState) || cs.RoundNumber != _actedRound)
        {
            _actedEnemies.Clear();
            _actedState = cs;
            _actedRound = cs.RoundNumber;
        }
        _actedEnemies.Add(__instance);
    }

    public static bool IntentPerformed(Creature creature)
    {
        if (_actedState == null || !ReferenceEquals(creature.CombatState, _actedState) || _actedState.CurrentSide != CombatSide.Enemy || _actedState.RoundNumber != _actedRound)
        {
            return false;
        }
        for (int i = 0; i < _actedEnemies.Count; i++)
        {
            if (ReferenceEquals(_actedEnemies[i], creature))
            {
                return true;
            }
        }
        return false;
    }

    // =====================================================================================================
    //  2. CardSelectCmd.From* read-only capture
    // =====================================================================================================

    private sealed class SelectionScope
    {
        public SelectionPrompt Prompt = null!;
        public SelectionPrompt? Previous;
        public bool Created;
    }

    private static readonly AsyncLocal<SelectionPrompt?> _currentPrompt = new AsyncLocal<SelectionPrompt?>();
    private static readonly List<SelectionPrompt> _openPrompts = new List<SelectionPrompt>();
    private static long _promptSerial;
    private static int _selectPatchCount;

    public static SelectionPrompt? TopSelectionPrompt()
    {
        for (int i = _openPrompts.Count - 1; i >= 0; i--)
        {
            if (!_openPrompts[i].IsOpen)
            {
                _openPrompts.RemoveAt(i);
            }
        }
        return _openPrompts.Count == 0 ? null : _openPrompts[_openPrompts.Count - 1];
    }

    private static void InstallSelectionCapture(Harmony h)
    {
        Type ctx = typeof(PlayerChoiceContext);
        Type prefs = typeof(CardSelectorPrefs);
        Type player = typeof(Player);
        Type cards = typeof(IReadOnlyList<CardModel>);
        PatchSel(h, nameof(CardSelectCmd.FromChooseACardScreen), nameof(PreChooseACard), ctx, cards, player, typeof(bool));
        PatchSel(h, nameof(CardSelectCmd.FromSimpleGridForRewards), nameof(PreSimpleGridForRewards), ctx, typeof(List<CardCreationResult>), player, prefs);
        PatchSel(h, nameof(CardSelectCmd.FromSimpleGrid), nameof(PreSimpleGrid), ctx, cards, player, prefs);
        PatchSel(h, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPile), ctx, typeof(CardPile), player, prefs);
        PatchSel(h, nameof(CardSelectCmd.FromCombatPile), nameof(PreCombatPileFiltered), ctx, typeof(CardPile), player, prefs, typeof(Func<CardModel, bool>));
        PatchSel(h, nameof(CardSelectCmd.FromDeckForUpgrade), nameof(PreDeckForUpgrade), player, prefs);
        PatchSel(h, nameof(CardSelectCmd.FromDeckForTransformation), nameof(PreDeckForTransformation), player, prefs, typeof(Func<CardModel, CardTransformation>));
        PatchSel(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantment), player, typeof(EnchantmentModel), typeof(int), prefs);
        PatchSel(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentFiltered), player, typeof(EnchantmentModel), typeof(int), typeof(Func<CardModel, bool>), prefs);
        PatchSel(h, nameof(CardSelectCmd.FromDeckForEnchantment), nameof(PreDeckForEnchantmentCards), cards, typeof(EnchantmentModel), typeof(int), prefs);
        PatchSel(h, nameof(CardSelectCmd.FromDeckGeneric), nameof(PreDeckGeneric), player, prefs, typeof(Func<CardModel, bool>), typeof(Func<CardModel, int>));
        PatchSel(h, nameof(CardSelectCmd.FromDeckForRemoval), nameof(PreDeckForRemoval), player, prefs, typeof(Func<CardModel, bool>));
        PatchSel(h, nameof(CardSelectCmd.FromHand), nameof(PreHand), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        PatchSel(h, nameof(CardSelectCmd.FromHandForDiscard), nameof(PreHandForDiscard), ctx, player, prefs, typeof(Func<CardModel, bool>), typeof(AbstractModel));
        PatchSel(h, nameof(CardSelectCmd.FromHandForUpgrade), nameof(PreHandForUpgrade), ctx, player, typeof(AbstractModel));
    }

    private static void PatchSel(Harmony h, string method, string prefix, params Type[] signature)
    {
        MethodInfo target = AccessTools.Method(typeof(CardSelectCmd), method, signature)
            ?? throw new MissingMethodException("CardSelectCmd." + method);
        h.Patch(
            target,
            prefix: new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)!),
            postfix: new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(nameof(SelPost), BindingFlags.NonPublic | BindingFlags.Static)!));
        _selectPatchCount++;
    }

    private static SelectionPrompt EnterSel(CardSelectEntry entry, Player? player, out SelectionScope scope)
    {
        SelectionPrompt? previous = _currentPrompt.Value;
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
            prompt = new SelectionPrompt { Serial = ++_promptSerial, Entry = entry };
            if (player != null)
            {
                prompt.Player = player;
            }
            created = true;
        }
        prompt.InnerEntry = entry;
        scope = new SelectionScope { Prompt = prompt, Previous = previous, Created = created };
        _currentPrompt.Value = prompt;
        return prompt;
    }

    private static void SelPost(object __result, SelectionScope __state)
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
                _openPrompts.Add(__state.Prompt);
            }
        }
        _currentPrompt.Value = __state.Previous;
    }

    private static void SetSelContext(SelectionPrompt p, PlayerChoiceContext? context, AbstractModel? explicitSource)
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

    private static void SetSelPrefs(SelectionPrompt p, CardSelectorPrefs prefs)
    {
        p.HasPrefs = true;
        p.Prefs = prefs;
        p.ExpectMin = prefs.MinSelect;
        p.ExpectMax = prefs.MaxSelect;
    }

    private static void PreChooseACard(PlayerChoiceContext context, IReadOnlyList<CardModel> cards, Player player, bool canSkip, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.ChooseACardScreen, player, out __state);
        p.Kind = CardSelectKind.ChooseACard;
        p.CanSkip = canSkip;
        p.GivenCards = cards;
        p.ExpectMin = 0;
        p.ExpectMax = 1;
        SetSelContext(p, context, null);
    }

    private static void PreSimpleGridForRewards(PlayerChoiceContext context, List<CardCreationResult> cards, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.SimpleGridForRewards, player, out __state);
        p.Kind = CardSelectKind.SimpleGridRewards;
        p.GivenResults = cards;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, null);
    }

    private static void PreSimpleGrid(PlayerChoiceContext context, IReadOnlyList<CardModel> cardsIn, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.SimpleGrid, player, out __state);
        p.Kind = CardSelectKind.SimpleGrid;
        p.GivenCards = cardsIn;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, null);
    }

    private static void PreCombatPile(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.CombatPile, player, out __state);
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, null);
        p.AwaitingInner = CardSelectEntry.CombatPileFiltered;
    }

    private static void PreCombatPileFiltered(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.CombatPileFiltered, player, out __state);
        p.Kind = CardSelectKind.CombatPile;
        p.Pile = pile;
        p.PileType = pile?.Type;
        p.HasFilter = filter != null && p.Entry == CardSelectEntry.CombatPileFiltered;
        p.Filter = p.HasFilter ? filter : null;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, null);
    }

    private static void PreDeckForUpgrade(Player player, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForUpgrade, player, out __state);
        p.Kind = CardSelectKind.DeckUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetSelPrefs(p, prefs);
    }

    private static void PreDeckForTransformation(Player player, CardSelectorPrefs prefs, Func<CardModel, CardTransformation>? cardToTransformation, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForTransformation, player, out __state);
        p.Kind = CardSelectKind.DeckTransform;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.CardToTransformation = cardToTransformation;
        SetSelPrefs(p, prefs);
    }

    private static void PreDeckForEnchantment(Player player, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForEnchantment, player, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        SetSelPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentFiltered;
    }

    private static void PreDeckForEnchantmentFiltered(Player player, EnchantmentModel enchantment, int amount, Func<CardModel?, bool>? additionalFilter, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForEnchantmentFiltered, player, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.HasFilter = additionalFilter != null;
        SetSelPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckForEnchantmentCards;
    }

    private static void PreDeckForEnchantmentCards(IReadOnlyList<CardModel> cards, EnchantmentModel enchantment, int amount, CardSelectorPrefs prefs, out SelectionScope __state)
    {
        Player? owner = cards != null && cards.Count > 0 ? cards[0].Owner : null;
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForEnchantmentCards, owner, out __state);
        p.Kind = CardSelectKind.DeckEnchant;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.Enchantment = enchantment;
        p.EnchantmentAmount = amount;
        p.GivenCards = cards;
        SetSelPrefs(p, prefs);
    }

    private static void PreDeckForRemoval(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckForRemoval, player, out __state);
        p.Kind = CardSelectKind.DeckRemoval;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        p.HasFilter = filter != null;
        SetSelPrefs(p, prefs);
        p.AwaitingInner = CardSelectEntry.DeckGeneric;
    }

    private static void PreDeckGeneric(Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, Func<CardModel, int>? sortingOrder, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.DeckGeneric, player, out __state);
        if (p.Entry == CardSelectEntry.DeckGeneric)
        {
            p.Kind = CardSelectKind.DeckGeneric;
            p.HasFilter = filter != null;
        }
        p.Filter = filter;
        p.SortingOrder = sortingOrder;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Deck;
        SetSelPrefs(p, prefs);
    }

    private static void PreHand(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.Hand, player, out __state);
        if (p.Entry == CardSelectEntry.Hand)
        {
            p.Kind = CardSelectKind.Hand;
        }
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, source);
    }

    private static void PreHandForDiscard(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool>? filter, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.HandForDiscard, player, out __state);
        p.Kind = CardSelectKind.HandDiscard;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.HasFilter = filter != null;
        p.Filter = filter;
        SetSelPrefs(p, prefs);
        SetSelContext(p, context, source);
        p.AwaitingInner = CardSelectEntry.Hand;
    }

    private static void PreHandForUpgrade(PlayerChoiceContext context, Player player, AbstractModel source, out SelectionScope __state)
    {
        SelectionPrompt p = EnterSel(CardSelectEntry.HandForUpgrade, player, out __state);
        p.Kind = CardSelectKind.HandUpgrade;
        p.PileType = MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand;
        p.ExpectMin = 1;
        p.ExpectMax = 1;
        SetSelContext(p, context, source);
    }

    // =====================================================================================================
    //  3. Public DrawPileKnowledge read-only hooks (identical to SpireHost DrawPileKnowledgePatches)
    // =====================================================================================================

    private enum DrawOpKind
    {
        None = 0,
        AddTop,
        AddBottom,
        AddRandom,
        ShuffleRebuild,
        DrawLoop,
        DrawRemoveTop,
        AutoPlayLoop,
        AutoPlayRemoveTop,
        AutoPlayRemoveBottom,
        AutoPlayRemoveRandom,
        Transform,
    }

    private sealed class TransformEntry
    {
        public CardModel Original = null!;
        public Player Owner = null!;
        public bool KeepInPlace;
    }

    private sealed class DrawOpContext
    {
        public DrawOpKind Kind;
        public Player? Player;
        public CardPile? TargetPile;
        public CardPilePosition AutoPlayPosition;
        public bool SkipVisuals;
        public bool Armed;
        public bool Consumed;
        public int ExpectedValidCount;
        public int AddedCount;
        public List<KnownDrawSlot>? PendingTop;
        public List<KnownDrawSlot>? PendingTopUnordered;
        public HashSet<CardModel>? AddedSet;
        public bool IsSamePileTopMove;
        public bool SamePileAllExact;
        public int SamePileRemaining;
        public bool ClearedTopForUnordered;
        public List<TransformEntry>? Transforms;
    }

    private readonly struct UpgradeSnapshot
    {
        public readonly CardModel Card;
        public readonly Player Owner;
        public readonly ulong PreHash;
        public readonly int PreMatches;

        public UpgradeSnapshot(CardModel card, Player owner, ulong preHash, int preMatches)
        {
            Card = card;
            Owner = owner;
            PreHash = preHash;
            PreMatches = preMatches;
        }
    }

    private sealed class ShufflePreState
    {
        public PlayerDrawKnowledge Knowledge = null!;
        public HashSet<CardModel> DrawExactTop = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        public HashSet<CardModel> DrawExactBottom = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        public HashSet<CardModel> DrawHidden = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
    }

    private static readonly AsyncLocal<DrawOpContext?> _drawOp = new AsyncLocal<DrawOpContext?>();
    private static int _drawPatchCount;

    private static void InstallDrawKnowledge(Harmony h)
    {
        PatchDraw(h, typeof(CardPile), nameof(CardPile.RandomizeOrderInternal),
            new[] { typeof(Player), typeof(Rng), typeof(ICombatState) },
            prefix: null, postfix: nameof(RandomizeOrderPostfix));

        PatchDraw(h, typeof(Hook), nameof(Hook.ModifyShuffleOrder),
            new[] { typeof(ICombatState), typeof(Player), typeof(List<CardModel>), typeof(bool) },
            prefix: nameof(ModifyShuffleOrderPrefix), postfix: nameof(ModifyShuffleOrderPostfix));

        PatchDraw(h, typeof(CardPileCmd), nameof(CardPileCmd.Add),
            new[] { typeof(IEnumerable<CardModel>), typeof(CardPile), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool), typeof(bool) },
            prefix: nameof(CmdAddPrefix), postfix: nameof(CmdAddPostfix));

        PatchDraw(h, typeof(CardPileCmd), "DrawInternal",
            new[] { typeof(PlayerChoiceContext), typeof(decimal), typeof(Player), typeof(bool) },
            prefix: nameof(DrawInternalPrefix), postfix: nameof(DrawInternalPostfix));

        PatchDraw(h, typeof(Hook), nameof(Hook.AfterCardDrawn),
            new[] { typeof(ICombatState), typeof(PlayerChoiceContext), typeof(CardModel), typeof(bool) },
            prefix: nameof(ClearDrawOpPrefix), postfix: nameof(ClearDrawOpPostfix));

        PatchDraw(h, typeof(CardPileCmd), nameof(CardPileCmd.AutoPlayFromDrawPile),
            new[] { typeof(PlayerChoiceContext), typeof(Player), typeof(int), typeof(CardPilePosition), typeof(bool), typeof(Action<CardModel>) },
            prefix: nameof(AutoPlayFromDrawPilePrefix), postfix: nameof(AutoPlayFromDrawPilePostfix));

        PatchDraw(h, typeof(CardCmd), nameof(CardCmd.AutoPlay),
            new[] { typeof(PlayerChoiceContext), typeof(CardModel), typeof(Creature), typeof(AutoPlayType), typeof(bool), typeof(bool) },
            prefix: nameof(ClearDrawOpPrefix), postfix: nameof(ClearDrawOpPostfix));

        PatchDraw(h, typeof(CardCmd), nameof(CardCmd.Transform),
            new[] { typeof(IEnumerable<CardTransformation>), typeof(Rng), typeof(CardPreviewStyle) },
            prefix: nameof(TransformPrefix), postfix: nameof(TransformPostfix));

        PatchDraw(h, typeof(CardPile), nameof(CardPile.AddInternal),
            new[] { typeof(CardModel), typeof(int), typeof(bool) },
            prefix: nameof(PileAddPrefix), postfix: nameof(PileAddPostfix));

        PatchDraw(h, typeof(CardPile), nameof(CardPile.RemoveInternal),
            new[] { typeof(CardModel), typeof(bool) },
            prefix: nameof(PileRemovePrefix), postfix: null);

        PatchDraw(h, typeof(CardPile), nameof(CardPile.MoveToTopInternal),
            new[] { typeof(CardModel) },
            prefix: null, postfix: nameof(MoveToTopPostfix));

        PatchDraw(h, typeof(CardPile), nameof(CardPile.MoveToBottomInternal),
            new[] { typeof(CardModel) },
            prefix: null, postfix: nameof(MoveToBottomPostfix));

        PatchDraw(h, typeof(CardCmd), nameof(CardCmd.Upgrade),
            new[] { typeof(IEnumerable<CardModel>), typeof(CardPreviewStyle) },
            prefix: nameof(UpgradePrefix), postfix: nameof(UpgradePostfix));

        PatchDraw(h, typeof(CardCmd), nameof(CardCmd.Preview),
            new[] { typeof(CardModel), typeof(float), typeof(CardPreviewStyle) },
            prefix: nameof(PreviewPrefix), postfix: null);
    }

    private static void PatchDraw(Harmony h, Type targetType, string method, Type[] signature, string? prefix, string? postfix)
    {
        MethodInfo target = AccessTools.Method(targetType, method, signature)
            ?? throw new MissingMethodException($"{targetType.Name}.{method}");
        HarmonyMethod? pre = prefix != null
            ? new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)!)
            : null;
        HarmonyMethod? post = postfix != null
            ? new HarmonyMethod(typeof(SpireNetInstrumentation).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static)!)
            : null;
        h.Patch(target, prefix: pre, postfix: post);
        _drawPatchCount++;
    }

    private static void RandomizeOrderPostfix(CardPile __instance, Player player)
    {
        if (__instance.Type != PileType.Draw || player == null)
        {
            return;
        }
        ResolveDrawKnowledge(player)?.ClearPlayer(player);
    }

    private static void ModifyShuffleOrderPrefix(Player player, List<CardModel> cards, bool isInitialShuffle, out ShufflePreState? __state)
    {
        __state = null;
        if (isInitialShuffle || player == null || cards == null)
        {
            return;
        }
        DrawPileKnowledge? dk = ResolveDrawKnowledge(player);
        PlayerCombatState? pcs = player.PlayerCombatState;
        if (dk == null || pcs == null)
        {
            return;
        }
        PlayerDrawKnowledge k = dk.GetOrCreate(player);
        IReadOnlyList<CardModel> preDraw = pcs.DrawPile.Cards;
        k.VerifyAgainstLive(preDraw);
        k.PreShuffleAllExactTop = k.Top.Count == preDraw.Count;

        var st = new ShufflePreState { Knowledge = k };
        for (int i = 0; i < k.Top.Count; i++)
        {
            st.DrawExactTop.Add(k.Top[i].Card);
        }
        for (int i = 0; i < k.Bottom.Count; i++)
        {
            st.DrawExactBottom.Add(k.Bottom[i].Card);
        }
        for (int i = 0; i < preDraw.Count; i++)
        {
            CardModel c = preDraw[i];
            if (!st.DrawExactTop.Contains(c) && !st.DrawExactBottom.Contains(c))
            {
                st.DrawHidden.Add(c);
            }
        }
        __state = st;
    }

    private static void ModifyShuffleOrderPostfix(Player player, List<CardModel> cards, bool isInitialShuffle, ShufflePreState? __state)
    {
        if (isInitialShuffle || __state == null || cards == null)
        {
            return;
        }
        PlayerDrawKnowledge k = __state.Knowledge;
        k.ClearPendingShuffle();

        int pfCount = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            if (cards[i].Enchantment is PerfectFit)
            {
                pfCount++;
            }
        }
        int leadingPf = 0;
        while (leadingPf < pfCount && leadingPf < cards.Count && cards[leadingPf].Enchantment is PerfectFit)
        {
            leadingPf++;
        }

        List<KnownDrawSlot>? pendingTop = null;
        List<KnownDrawSlot>? pendingTopUnordered = null;
        if (leadingPf == 1)
        {
            pendingTop = new List<KnownDrawSlot>(1)
            {
                new KnownDrawSlot(cards[0], DrawPileKnowledge.ComputePublicClassHash(cards[0])),
            };
        }
        else if (leadingPf >= 2)
        {
            int hiddenPfCount = 0;
            int firstHiddenIdx = -1;
            int lastHiddenIdx = -1;
            for (int i = 0; i < leadingPf; i++)
            {
                if (__state.DrawHidden.Contains(cards[i]))
                {
                    hiddenPfCount++;
                    if (firstHiddenIdx < 0) firstHiddenIdx = i;
                    lastHiddenIdx = i;
                }
            }
            if (hiddenPfCount <= 1)
            {
                pendingTop = new List<KnownDrawSlot>(leadingPf);
                for (int i = 0; i < leadingPf; i++)
                {
                    pendingTop.Add(new KnownDrawSlot(cards[i], DrawPileKnowledge.ComputePublicClassHash(cards[i])));
                }
            }
            else
            {
                if (firstHiddenIdx > 0)
                {
                    pendingTop = new List<KnownDrawSlot>(firstHiddenIdx);
                    for (int i = 0; i < firstHiddenIdx; i++)
                    {
                        pendingTop.Add(new KnownDrawSlot(cards[i], DrawPileKnowledge.ComputePublicClassHash(cards[i])));
                    }
                }
                pendingTopUnordered = new List<KnownDrawSlot>(lastHiddenIdx - firstHiddenIdx + 1);
                for (int i = firstHiddenIdx; i <= lastHiddenIdx; i++)
                {
                    pendingTopUnordered.Add(new KnownDrawSlot(cards[i], DrawPileKnowledge.ComputePublicClassHash(cards[i])));
                }
            }
        }

        k.PendingShuffleList = cards;
        k.PendingShuffleTop = pendingTop;
        k.PendingShuffleTopUnordered = pendingTopUnordered;
    }

    private static void CmdAddPrefix(IEnumerable<CardModel> cards, CardPile newPile, CardPilePosition position, bool skipVisuals, out DrawOpContext? __state)
    {
        DrawOpContext? prev = _drawOp.Value;
        __state = prev;
        if (newPile == null || cards == null)
        {
            return;
        }

        if (newPile.Type == PileType.Draw)
        {
            Player? owner = null;
            int validCount = 0;
            int fromSameDrawCount = 0;
            foreach (CardModel c in cards)
            {
                owner ??= c.Owner;
                if (!c.HasBeenRemovedFromState && c.Owner != null && !c.Owner.Creature.IsDead
                    && (!c.IsInCombat || c.Owner.Creature.CombatState != null))
                {
                    validCount++;
                    if (ReferenceEquals(c.Pile, newPile))
                    {
                        fromSameDrawCount++;
                    }
                }
            }
            if (owner == null || validCount == 0)
            {
                return;
            }
            DrawPileKnowledge? dk = ResolveDrawKnowledge(owner);
            if (dk == null)
            {
                return;
            }
            PlayerDrawKnowledge k = dk.GetOrCreate(owner);
            if (ReferenceEquals(cards, k.PendingShuffleList))
            {
                var shuffleOp = new DrawOpContext
                {
                    Kind = DrawOpKind.ShuffleRebuild,
                    Player = owner,
                    TargetPile = newPile,
                    ExpectedValidCount = validCount,
                    PendingTop = k.PendingShuffleTop,
                    PendingTopUnordered = k.PendingShuffleTopUnordered,
                    AddedSet = new HashSet<CardModel>(ReferenceEqualityComparer.Instance),
                };
                k.ClearAll();
                k.ClearPendingShuffle();
                k.ShuffleClears++;
                _drawOp.Value = shuffleOp;
                return;
            }
            DrawOpKind kind = position switch
            {
                CardPilePosition.Top => DrawOpKind.AddTop,
                CardPilePosition.Bottom => DrawOpKind.AddBottom,
                _ => DrawOpKind.AddRandom,
            };
            var addOp = new DrawOpContext { Kind = kind, Player = owner, TargetPile = newPile, SkipVisuals = skipVisuals };
            if (kind == DrawOpKind.AddTop && skipVisuals && fromSameDrawCount > 0)
            {
                addOp.IsSamePileTopMove = true;
                addOp.SamePileRemaining = fromSameDrawCount;
                addOp.SamePileAllExact = fromSameDrawCount <= 1 || k.PreShuffleAllExactTop;
            }
            _drawOp.Value = addOp;
            return;
        }

        if (newPile.Type == PileType.Hand && prev != null && prev.Kind == DrawOpKind.DrawLoop)
        {
            _drawOp.Value = new DrawOpContext { Kind = DrawOpKind.DrawRemoveTop, Player = prev.Player, TargetPile = newPile, Armed = true };
            return;
        }
        if (newPile.Type == PileType.Play && prev != null && prev.Kind == DrawOpKind.AutoPlayLoop)
        {
            DrawOpKind apKind = prev.AutoPlayPosition switch
            {
                CardPilePosition.Top => DrawOpKind.AutoPlayRemoveTop,
                CardPilePosition.Bottom => DrawOpKind.AutoPlayRemoveBottom,
                _ => DrawOpKind.AutoPlayRemoveRandom,
            };
            _drawOp.Value = new DrawOpContext { Kind = apKind, Player = prev.Player, TargetPile = newPile, Armed = true };
            return;
        }

        _drawOp.Value = null;
    }

    private static void CmdAddPostfix(DrawOpContext? __state) => _drawOp.Value = __state;

    private static void DrawInternalPrefix(Player player, out DrawOpContext? __state)
    {
        __state = _drawOp.Value;
        _drawOp.Value = new DrawOpContext { Kind = DrawOpKind.DrawLoop, Player = player };
    }

    private static void DrawInternalPostfix(DrawOpContext? __state) => _drawOp.Value = __state;

    private static void AutoPlayFromDrawPilePrefix(Player player, CardPilePosition position, out DrawOpContext? __state)
    {
        __state = _drawOp.Value;
        _drawOp.Value = new DrawOpContext { Kind = DrawOpKind.AutoPlayLoop, Player = player, AutoPlayPosition = position };
    }

    private static void AutoPlayFromDrawPilePostfix(DrawOpContext? __state) => _drawOp.Value = __state;

    private static void ClearDrawOpPrefix(out DrawOpContext? __state)
    {
        __state = _drawOp.Value;
        _drawOp.Value = null;
    }

    private static void ClearDrawOpPostfix(DrawOpContext? __state) => _drawOp.Value = __state;

    private static void TransformPrefix(IEnumerable<CardTransformation> transformations, out DrawOpContext? __state)
    {
        __state = _drawOp.Value;
        if (transformations == null)
        {
            return;
        }
        List<TransformEntry>? entries = null;
        foreach (CardTransformation t in transformations)
        {
            CardModel orig = t.Original;
            if (orig?.Pile?.Type != PileType.Draw || orig.Owner == null)
            {
                continue;
            }
            DrawPileKnowledge? dk = ResolveDrawKnowledge(orig.Owner);
            if (dk == null)
            {
                continue;
            }
            PlayerDrawKnowledge k = dk.GetOrCreate(orig.Owner);
            IReadOnlyList<CardModel> live = orig.Pile.Cards;
            ulong hash = DrawPileKnowledge.ComputePublicClassHash(orig);
            int matches = 0;
            for (int i = 0; i < live.Count; i++)
            {
                if (DrawPileKnowledge.ComputePublicClassHash(live[i]) == hash)
                {
                    matches++;
                }
            }
            bool keepInPlace = false;
            if (k.HasHashInKnown(hash) || k.ContainsRef(orig))
            {
                if (matches <= 1 && k.ContainsRef(orig))
                {
                    keepInPlace = true;
                }
                else
                {
                    k.TruncateAmbiguous(hash);
                }
            }
            entries ??= new List<TransformEntry>(2);
            entries.Add(new TransformEntry { Original = orig, Owner = orig.Owner, KeepInPlace = keepInPlace });
        }
        if (entries != null)
        {
            _drawOp.Value = new DrawOpContext { Kind = DrawOpKind.Transform, Transforms = entries };
        }
    }

    private static void TransformPostfix(DrawOpContext? __state) => _drawOp.Value = __state;

    private static void PileAddPrefix(CardPile __instance, out int __state) => __state = __instance.Cards.Count;

    private static void PileAddPostfix(CardPile __instance, CardModel card, int index, int __state)
    {
        if (__instance.Type != PileType.Draw || card?.Owner == null)
        {
            return;
        }
        DrawPileKnowledge? dk = ResolveDrawKnowledge(card.Owner);
        DrawOpContext? op = _drawOp.Value;
        if (dk == null || op == null)
        {
            return;
        }
        PlayerDrawKnowledge k = dk.GetOrCreate(card.Owner);

        switch (op.Kind)
        {
            case DrawOpKind.ShuffleRebuild:
                if (op.Consumed) return;
                op.AddedSet!.Add(card);
                op.AddedCount++;
                if (op.AddedCount >= op.ExpectedValidCount)
                {
                    op.Consumed = true;
                    CommitShuffleRebuild(k, __instance.Cards, op);
                }
                break;

            case DrawOpKind.AddTop:
                if (op.IsSamePileTopMove)
                {
                    if (op.SamePileAllExact)
                    {
                        k.OnAddTop(card);
                    }
                    else
                    {
                        if (!op.ClearedTopForUnordered)
                        {
                            k.Top.Clear();
                            op.ClearedTopForUnordered = true;
                        }
                        k.RemoveReferenceOnly(card);
                        k.TopUnordered.Add(new KnownDrawSlot(card, DrawPileKnowledge.ComputePublicClassHash(card)));
                    }
                    op.SamePileRemaining--;
                    if (op.SamePileRemaining <= 0)
                    {
                        k.NormalizeUnordered();
                    }
                }
                else
                {
                    k.OnAddTop(card);
                }
                break;

            case DrawOpKind.AddBottom:
                k.OnAddBottom(card);
                break;

            case DrawOpKind.AddRandom:
                k.OnAddRandom();
                break;

            case DrawOpKind.Transform:
                if (op.Transforms != null)
                {
                    for (int i = 0; i < op.Transforms.Count; i++)
                    {
                        TransformEntry te = op.Transforms[i];
                        if (ReferenceEquals(te.Owner, card.Owner))
                        {
                            op.Transforms.RemoveAt(i);
                            if (te.KeepInPlace)
                            {
                                k.ReplaceInPlace(te.Original, card);
                            }
                            break;
                        }
                    }
                }
                break;
        }
    }

    private static void CommitShuffleRebuild(PlayerDrawKnowledge k, IReadOnlyList<CardModel> liveCards, DrawOpContext op)
    {
        int cursor = 0;
        if (op.PendingTop != null)
        {
            for (int i = 0; i < op.PendingTop.Count; i++)
            {
                KnownDrawSlot slot = op.PendingTop[i];
                if (cursor < liveCards.Count && ReferenceEquals(liveCards[cursor], slot.Card))
                {
                    k.Top.Add(slot);
                    cursor++;
                }
            }
        }
        if (op.PendingTopUnordered != null && op.PendingTopUnordered.Count > 0)
        {
            int count = op.PendingTopUnordered.Count;
            if (cursor + count <= liveCards.Count)
            {
                bool allMatch = true;
                for (int i = 0; i < count; i++)
                {
                    if (!op.AddedSet!.Contains(op.PendingTopUnordered[i].Card))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                {
                    k.TopUnordered.AddRange(op.PendingTopUnordered);
                }
            }
        }
        k.NormalizeUnordered();
        if (k.Top.Count > 0 || k.TopUnordered.Count > 0)
        {
            k.PerfectFitShuffleEvents++;
        }
    }

    private static void PileRemovePrefix(CardPile __instance, CardModel card)
    {
        if (__instance.Type != PileType.Draw || card?.Owner == null)
        {
            return;
        }
        DrawPileKnowledge? dk = ResolveDrawKnowledge(card.Owner);
        if (dk == null)
        {
            return;
        }
        PlayerDrawKnowledge? k = dk.TryGet(card.Owner);
        if (k == null || !k.HasAnyConstraint)
        {
            return;
        }
        DrawOpContext? op = _drawOp.Value;
        if (op != null)
        {
            switch (op.Kind)
            {
                case DrawOpKind.ShuffleRebuild when !op.Consumed:
                    return;
                case DrawOpKind.AddTop when op.IsSamePileTopMove:
                    k.RemoveReferenceOnly(card);
                    return;
                case DrawOpKind.AddTop or DrawOpKind.AddBottom or DrawOpKind.AddRandom when ReferenceEquals(op.TargetPile, __instance):
                    k.RemoveReferenceOnly(card);
                    return;
                case DrawOpKind.DrawRemoveTop when op.Armed && ReferenceEquals(op.Player, card.Owner):
                    op.Armed = false;
                    k.OnPopTop(card, __instance.Cards);
                    return;
                case DrawOpKind.AutoPlayRemoveTop when op.Armed && ReferenceEquals(op.Player, card.Owner):
                    op.Armed = false;
                    k.OnPopTop(card, __instance.Cards);
                    return;
                case DrawOpKind.AutoPlayRemoveBottom when op.Armed && ReferenceEquals(op.Player, card.Owner):
                    op.Armed = false;
                    k.OnPopBottom(card, __instance.Cards);
                    return;
                case DrawOpKind.AutoPlayRemoveRandom when op.Armed && ReferenceEquals(op.Player, card.Owner):
                    op.Armed = false;
                    k.OnRemoveAgnostic(card, __instance.Cards);
                    return;
                case DrawOpKind.Transform when op.Transforms != null:
                    for (int i = 0; i < op.Transforms.Count; i++)
                    {
                        if (ReferenceEquals(op.Transforms[i].Original, card))
                        {
                            return;
                        }
                    }
                    break;
            }
        }
        k.OnRemoveAgnostic(card, __instance.Cards);
    }

    private static void MoveToTopPostfix(CardPile __instance, CardModel card)
    {
        if (__instance.Type != PileType.Draw || card?.Owner == null) return;
        ResolveDrawKnowledge(card.Owner)?.GetOrCreate(card.Owner).OnMoveToTop(card);
    }

    private static void MoveToBottomPostfix(CardPile __instance, CardModel card)
    {
        if (__instance.Type != PileType.Draw || card?.Owner == null) return;
        ResolveDrawKnowledge(card.Owner)?.GetOrCreate(card.Owner).OnMoveToBottom(card);
    }

    private static void UpgradePrefix(IEnumerable<CardModel> cards, out List<UpgradeSnapshot>? __state)
    {
        __state = null;
        if (cards == null || CombatManager.Instance.IsEnding)
        {
            return;
        }
        foreach (CardModel c in cards)
        {
            if (c?.Pile?.Type != PileType.Draw || c.Owner == null || !c.IsUpgradable)
            {
                continue;
            }
            PlayerDrawKnowledge? k = ResolveDrawKnowledge(c.Owner)?.TryGet(c.Owner);
            if (k == null || !k.HasAnyConstraint)
            {
                continue;
            }
            ulong hash = DrawPileKnowledge.ComputePublicClassHash(c);
            if (!k.HasHashInKnown(hash) && !k.ContainsRef(c))
            {
                continue;
            }
            IReadOnlyList<CardModel> live = c.Pile.Cards;
            int matches = 0;
            for (int i = 0; i < live.Count; i++)
            {
                if (DrawPileKnowledge.ComputePublicClassHash(live[i]) == hash)
                {
                    matches++;
                }
            }
            __state ??= new List<UpgradeSnapshot>(2);
            __state.Add(new UpgradeSnapshot(c, c.Owner, hash, matches));
        }
    }

    private static void UpgradePostfix(List<UpgradeSnapshot>? __state)
    {
        if (__state == null) return;
        for (int i = 0; i < __state.Count; i++)
        {
            UpgradeSnapshot snap = __state[i];
            PlayerDrawKnowledge? k = ResolveDrawKnowledge(snap.Owner)?.TryGet(snap.Owner);
            if (k == null || !k.HasAnyConstraint) continue;
            if (snap.PreMatches > 1)
            {
                k.TruncateAmbiguous(snap.PreHash);
            }
            else
            {
                k.RefreshHash(snap.Card);
            }
        }
    }

    private static void PreviewPrefix(CardModel card)
    {
        if (card?.Pile?.Type != PileType.Draw || card.Owner == null) return;
        PlayerDrawKnowledge? k = ResolveDrawKnowledge(card.Owner)?.TryGet(card.Owner);
        if (k == null || !k.HasAnyConstraint) return;
        k.OnUnexpectedInPlacePreview(card, card.Pile.Cards);
    }
}
