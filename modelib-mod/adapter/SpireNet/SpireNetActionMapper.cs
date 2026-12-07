namespace Modelib.Adapters.SpireNet;

/// <summary>Pure mirror of <c>Sts2Headless.ActionKind</c> so <see cref="SpireNetActionMapper"/> compiles without game assemblies.</summary>
public enum ModelibChoiceKind
{
    Unknown = 0,
    PlayCard,
    UsePotion,
    DiscardPotion,
    EndTurn,
    MapMove,
    PickCardReward,
    CardRewardAlt,
    TakeReward,
    EventOption,
    RestOption,
    Buy,
    SelectCard,
    ConfirmSelection,
    PickRelic,
    SkipRelic,
    PickBundle,
    MinigameCell,
    Leave,
}

/// <summary>Pure mirror of <c>SpireHost.Driver.Verb</c>.</summary>
public enum SpireActionVerb
{
    Unknown = 0,
    PlayCard,
    UsePotion,
    DiscardPotion,
    EndTurn,
    Travel,
    SelectCard,
    ConfirmSelection,
    Cancel,
    Skip,
    PickOfferCard,
    Proceed,
    ChooseOption,
    CrystalClick,
    OpenChest,
    UndoEndTurn,
}

/// <summary>Pure mirror of <c>SpireHost.Driver.RefKind</c>.</summary>
public enum SpireActionRefKind
{
    None = 0,
    Card,
    Creature,
    PotionSlot,
    MapPoint,
    EventOption,
    RestOption,
    Reward,
    ShopEntry,
    CardRewardAlt,
    TreasureRelic,
    Bundle,
    CrystalCell,
}

/// <summary>
/// Pure, game-object-agnostic representation of a Modelib <c>Sts2Headless.Choice</c> for deterministic mapping and unit tests.
/// </summary>
public sealed class ModelibChoiceKey
{
    public ModelibChoiceKind Kind { get; init; }
    public object? A { get; init; }
    public object? B { get; init; }
    public string? Key { get; init; }
    public string Label { get; init; } = "";
    public float F0 { get; init; }
    public float F1 { get; init; }
    public float F2 { get; init; }

    public string? CardId { get; init; }
    public int CardUpgrade { get; init; }
    public int HandPos { get; init; } = -1;
    public int PotionSlot { get; init; } = -1;
    public bool TargetIsSelf { get; init; }
    public int MapRow { get; init; } = -1;
    public int MapCol { get; init; } = -1;
    public string? OptionKey { get; init; }
    public bool OptionIsProceed { get; init; }
    public string? RestOptionId { get; init; }
    public bool IsShopCardRemoval { get; init; }
}

/// <summary>
/// Pure, game-object-agnostic representation of a SpireNet <c>SpireHost.Driver.LegalAction</c> for deterministic mapping and unit tests.
/// </summary>
public sealed class SpireActionKey
{
    public SpireActionVerb Verb { get; init; }
    public SpireActionRefKind SourceKind { get; init; }
    public object? SourceObj { get; init; }
    public int SourceIndex { get; init; } = -1;
    public object? TargetObj { get; init; }
    public bool TargetIsSelf { get; init; }
    public int Aux { get; init; }

    public string? CardId { get; init; }
    public int CardUpgrade { get; init; }
    public int HandPos { get; init; } = -1;
    public int PotionSlot { get; init; } = -1;
    public object? PotionObj { get; init; }
    public IReadOnlyList<object>? MergedCardMembers { get; init; }
    public string? CardRewardAltId { get; init; }
    public int MapRow { get; init; } = -1;
    public int MapCol { get; init; } = -1;
    public string? OptionKey { get; init; }
    public string? RestOptionId { get; init; }
    public bool IsShopCardRemoval { get; init; }
    public object? ShopItemObj { get; init; }
    public int CrystalX { get; init; } = -1;
    public int CrystalY { get; init; } = -1;
}

public sealed class SpireNetActionMapResult
{
    public required int[] SpireToModelib { get; init; }
    public Dictionary<string, int[]>? MergedChoiceGroups { get; init; }
    public required List<UnmappedSpireAction> UnmappedSpire { get; init; }
    public required List<int> UnmappedModelib { get; init; }
}

/// <summary>
/// Deterministic, exhaustive mapper between SpireNet canonical action rows and Modelib <c>Decision.Choices</c> indices.
/// Pure (no game types), so <c>Modelib.Tests</c> links and unit-tests every decision kind without game assemblies.
/// Never guesses indices; any SpireNet action without an exact Modelib counterpart maps to <c>-1</c> with a diagnostic reason.
/// </summary>
public static class SpireNetActionMapper
{
    public static SpireNetActionMapResult Map(
        IReadOnlyList<SpireActionKey> spireActions,
        IReadOnlyList<ModelibChoiceKey> modelibChoices)
    {
        int nSpire = spireActions.Count;
        int nModelib = modelibChoices.Count;

        int[] spireToModelib = new int[nSpire];
        Array.Fill(spireToModelib, -1);

        bool[] claimed = new bool[nModelib];
        Dictionary<string, int[]>? mergedGroups = null;
        var unmappedSpire = new List<UnmappedSpireAction>();

        for (int si = 0; si < nSpire; si++)
        {
            SpireActionKey a = spireActions[si];
            if (a.Verb == SpireActionVerb.SelectCard && a.MergedCardMembers is { Count: > 0 } members)
            {
                List<int> matches = FindMergedSelectCardChoices(members, modelibChoices, claimed);
                if (matches.Count > 0)
                {
                    spireToModelib[si] = matches[0];
                    for (int k = 0; k < matches.Count; k++)
                        claimed[matches[k]] = true;
                    if (matches.Count > 1)
                    {
                        mergedGroups ??= new Dictionary<string, int[]>(StringComparer.Ordinal);
                        mergedGroups[si.ToString()] = matches.ToArray();
                    }
                    continue;
                }
                unmappedSpire.Add(new UnmappedSpireAction
                {
                    SpireIndex = si,
                    Verb = a.Verb.ToString(),
                    Reason = "merged_card_class_not_in_modelib_choices",
                });
                continue;
            }

            (int mi, string? reason) = FindMatch(a, modelibChoices, claimed);
            if (mi >= 0)
            {
                spireToModelib[si] = mi;
                claimed[mi] = true;
            }
            else
            {
                unmappedSpire.Add(new UnmappedSpireAction
                {
                    SpireIndex = si,
                    Verb = a.Verb.ToString(),
                    Reason = reason ?? "not_offered_by_modelib",
                });
            }
        }

        var unmappedModelib = new List<int>();
        for (int mi = 0; mi < nModelib; mi++)
        {
            if (!claimed[mi])
                unmappedModelib.Add(mi);
        }

        return new SpireNetActionMapResult
        {
            SpireToModelib = spireToModelib,
            MergedChoiceGroups = mergedGroups,
            UnmappedSpire = unmappedSpire,
            UnmappedModelib = unmappedModelib,
        };
    }

    private static List<int> FindMergedSelectCardChoices(
        IReadOnlyList<object> members,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        var memberSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < members.Count; i++)
            memberSet.Add(members[i]);

        var result = new List<int>(members.Count);
        for (int mi = 0; mi < choices.Count; mi++)
        {
            if (claimed[mi] || choices[mi].Kind != ModelibChoiceKind.SelectCard)
                continue;
            if (choices[mi].A != null && memberSet.Contains(choices[mi].A!))
                result.Add(mi);
        }
        return result;
    }

    private static (int index, string? reason) FindMatch(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed) => a.Verb switch
    {
        SpireActionVerb.EndTurn => FirstKind(ModelibChoiceKind.EndTurn, choices, claimed),
        SpireActionVerb.PlayCard => MatchPlayCard(a, choices, claimed),
        SpireActionVerb.UsePotion => MatchUsePotion(a, choices, claimed),
        SpireActionVerb.DiscardPotion => MatchDiscardPotion(a, choices, claimed),
        SpireActionVerb.Travel => MatchMapMove(a, choices, claimed),
        SpireActionVerb.SelectCard => MatchSelectCard(a, choices, claimed),
        SpireActionVerb.ConfirmSelection => FirstKind(ModelibChoiceKind.ConfirmSelection, choices, claimed),
        SpireActionVerb.Cancel => FirstKind(ModelibChoiceKind.Leave, choices, claimed),
        SpireActionVerb.Skip => MatchSkip(choices, claimed),
        SpireActionVerb.PickOfferCard => MatchPickOfferCard(a, choices, claimed),
        SpireActionVerb.Proceed => MatchProceed(choices, claimed),
        SpireActionVerb.ChooseOption => MatchChooseOption(a, choices, claimed),
        SpireActionVerb.CrystalClick => MatchCrystalClick(a, choices, claimed),
        SpireActionVerb.OpenChest => (-1, "modelib_auto_opens_chest"),
        SpireActionVerb.UndoEndTurn => (-1, "single_seat_only"),
        _ => (-1, "unsupported_verb"),
    };

    private static (int, string?) FirstKind(
        ModelibChoiceKind kind,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        for (int i = 0; i < choices.Count; i++)
        {
            if (!claimed[i] && choices[i].Kind == kind)
                return (i, null);
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchPlayCard(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        if (a.SourceObj != null)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.PlayCard
                    && ReferenceEquals(choices[i].A, a.SourceObj)
                    && ReferenceEquals(choices[i].B, a.TargetObj))
                {
                    return (i, null);
                }
            }
        }

        if (!string.IsNullOrEmpty(a.CardId))
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (claimed[i] || choices[i].Kind != ModelibChoiceKind.PlayCard)
                    continue;
                ModelibChoiceKey ch = choices[i];
                bool posMatch = a.HandPos < 0 || ch.HandPos < 0 || a.HandPos == ch.HandPos;
                if (posMatch
                    && string.Equals(ch.CardId, a.CardId, StringComparison.Ordinal)
                    && ch.CardUpgrade == a.CardUpgrade
                    && ReferenceEquals(ch.B, a.TargetObj))
                {
                    return (i, null);
                }
            }
        }

        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchUsePotion(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        bool SamePotion(ModelibChoiceKey ch) =>
            (a.PotionObj != null && ch.A != null && ReferenceEquals(ch.A, a.PotionObj))
            || (a.PotionSlot >= 0 && ch.PotionSlot >= 0 && a.PotionSlot == ch.PotionSlot);

        for (int i = 0; i < choices.Count; i++)
        {
            if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.UsePotion
                && SamePotion(choices[i]) && ReferenceEquals(choices[i].B, a.TargetObj))
            {
                return (i, null);
            }
        }

        if (a.TargetObj == null || a.TargetIsSelf)
        {
            int found = -1;
            int count = 0;
            for (int i = 0; i < choices.Count; i++)
            {
                if (claimed[i] || choices[i].Kind != ModelibChoiceKind.UsePotion)
                    continue;
                if (SamePotion(choices[i]) && (choices[i].B == null || choices[i].TargetIsSelf))
                {
                    found = i;
                    count++;
                }
            }
            if (count == 1)
                return (found, null);
        }

        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchDiscardPotion(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        for (int i = 0; i < choices.Count; i++)
        {
            if (claimed[i] || choices[i].Kind != ModelibChoiceKind.DiscardPotion)
                continue;
            if ((a.PotionObj != null && ReferenceEquals(choices[i].A, a.PotionObj))
                || (a.PotionSlot >= 0 && choices[i].PotionSlot >= 0 && choices[i].PotionSlot == a.PotionSlot))
            {
                return (i, null);
            }
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchMapMove(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        if (a.SourceObj != null)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.MapMove && ReferenceEquals(choices[i].A, a.SourceObj))
                    return (i, null);
            }
        }
        if (a.MapRow >= 0 && a.MapCol >= 0)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i]
                    && choices[i].Kind == ModelibChoiceKind.MapMove
                    && choices[i].MapRow == a.MapRow
                    && choices[i].MapCol == a.MapCol)
                {
                    return (i, null);
                }
            }
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchSelectCard(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        if (a.SourceObj != null)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.SelectCard && ReferenceEquals(choices[i].A, a.SourceObj))
                    return (i, null);
            }
        }
        if (!string.IsNullOrEmpty(a.CardId))
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i]
                    && choices[i].Kind == ModelibChoiceKind.SelectCard
                    && string.Equals(choices[i].CardId, a.CardId, StringComparison.Ordinal)
                    && choices[i].CardUpgrade == a.CardUpgrade)
                {
                    return (i, null);
                }
            }
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchSkip(IReadOnlyList<ModelibChoiceKey> choices, bool[] claimed)
    {
        (int sr, _) = FirstKind(ModelibChoiceKind.SkipRelic, choices, claimed);
        if (sr >= 0) return (sr, null);
        (int cs, _) = FirstKind(ModelibChoiceKind.ConfirmSelection, choices, claimed);
        if (cs >= 0) return (cs, null);
        return FirstKind(ModelibChoiceKind.Leave, choices, claimed);
    }

    private static (int, string?) MatchPickOfferCard(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        if (a.SourceObj != null)
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.PickCardReward && ReferenceEquals(choices[i].A, a.SourceObj))
                    return (i, null);
            }
        }
        if (!string.IsNullOrEmpty(a.CardId))
        {
            for (int i = 0; i < choices.Count; i++)
            {
                if (!claimed[i]
                    && choices[i].Kind == ModelibChoiceKind.PickCardReward
                    && string.Equals(choices[i].CardId, a.CardId, StringComparison.Ordinal)
                    && choices[i].CardUpgrade == a.CardUpgrade)
                {
                    return (i, null);
                }
            }
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchProceed(IReadOnlyList<ModelibChoiceKey> choices, bool[] claimed)
    {
        (int leave, _) = FirstKind(ModelibChoiceKind.Leave, choices, claimed);
        if (leave >= 0) return (leave, null);
        for (int i = 0; i < choices.Count; i++)
        {
            if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.EventOption && choices[i].OptionIsProceed)
                return (i, null);
        }
        return (-1, "not_offered_by_modelib");
    }

    private static (int, string?) MatchChooseOption(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        switch (a.SourceKind)
        {
            case SpireActionRefKind.EventOption:
                if (a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.EventOption && ReferenceEquals(choices[i].A, a.SourceObj))
                            return (i, null);
                    }
                }
                if (!string.IsNullOrEmpty(a.OptionKey))
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i]
                            && choices[i].Kind == ModelibChoiceKind.EventOption
                            && (string.Equals(choices[i].OptionKey, a.OptionKey, StringComparison.Ordinal)
                                || string.Equals(choices[i].Label, a.OptionKey, StringComparison.Ordinal)))
                        {
                            return (i, null);
                        }
                    }
                }
                return (-1, "event_option_not_offered_by_modelib");

            case SpireActionRefKind.RestOption:
                if (a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.RestOption && ReferenceEquals(choices[i].A, a.SourceObj))
                            return (i, null);
                    }
                }
                if (!string.IsNullOrEmpty(a.RestOptionId))
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i]
                            && choices[i].Kind == ModelibChoiceKind.RestOption
                            && (string.Equals(choices[i].RestOptionId, a.RestOptionId, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(choices[i].Label, a.RestOptionId, StringComparison.OrdinalIgnoreCase)))
                        {
                            return (i, null);
                        }
                    }
                }
                return (-1, "rest_option_not_offered_by_modelib");

            case SpireActionRefKind.Reward:
                if (a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.TakeReward && ReferenceEquals(choices[i].A, a.SourceObj))
                            return (i, null);
                    }
                }
                return (-1, "reward_not_offered_by_modelib");

            case SpireActionRefKind.ShopEntry:
                if (a.IsShopCardRemoval)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i]
                            && choices[i].Kind == ModelibChoiceKind.Buy
                            && ((a.SourceObj != null && ReferenceEquals(choices[i].A, a.SourceObj)) || choices[i].IsShopCardRemoval))
                        {
                            return (i, null);
                        }
                    }
                    return (-1, "shop_removal_not_offered_by_modelib");
                }
                if (a.ShopItemObj != null || a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (claimed[i] || choices[i].Kind != ModelibChoiceKind.Buy)
                            continue;
                        if ((a.ShopItemObj != null && ReferenceEquals(choices[i].A, a.ShopItemObj))
                            || (a.SourceObj != null && ReferenceEquals(choices[i].A, a.SourceObj)))
                        {
                            return (i, null);
                        }
                    }
                }
                return (-1, "shop_entry_not_offered_by_modelib");

            case SpireActionRefKind.CardRewardAlt:
                if (!string.IsNullOrEmpty(a.CardRewardAltId))
                {
                    string altId = a.CardRewardAltId!;
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (claimed[i] || choices[i].Kind != ModelibChoiceKind.CardRewardAlt)
                            continue;
                        if (string.Equals(choices[i].Label, altId, StringComparison.OrdinalIgnoreCase)
                            || MatchesAltKey(choices[i].Key, altId))
                        {
                            return (i, null);
                        }
                    }
                }
                return (-1, "card_reward_alt_not_offered_by_modelib");

            case SpireActionRefKind.TreasureRelic:
                if (a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.PickRelic && ReferenceEquals(choices[i].A, a.SourceObj))
                            return (i, null);
                    }
                }
                return (-1, "treasure_relic_not_offered_by_modelib");

            case SpireActionRefKind.Bundle:
                for (int i = 0; i < choices.Count; i++)
                {
                    if (!claimed[i]
                        && choices[i].Kind == ModelibChoiceKind.PickBundle
                        && (int)MathF.Round(choices[i].F0) == a.SourceIndex)
                    {
                        return (i, null);
                    }
                }
                if (a.SourceObj != null)
                {
                    for (int i = 0; i < choices.Count; i++)
                    {
                        if (!claimed[i] && choices[i].Kind == ModelibChoiceKind.PickBundle && ReferenceEquals(choices[i].A, a.SourceObj))
                            return (i, null);
                    }
                }
                return (-1, "bundle_not_offered_by_modelib");

            default:
                return (-1, "unsupported_option_kind");
        }
    }

    private static (int, string?) MatchCrystalClick(
        SpireActionKey a,
        IReadOnlyList<ModelibChoiceKey> choices,
        bool[] claimed)
    {
        for (int i = 0; i < choices.Count; i++)
        {
            if (claimed[i] || choices[i].Kind != ModelibChoiceKind.MinigameCell)
                continue;
            if ((int)MathF.Round(choices[i].F0) == a.CrystalX
                && (int)MathF.Round(choices[i].F1) == a.CrystalY
                && (int)MathF.Round(choices[i].F2) == a.Aux)
            {
                return (i, null);
            }
        }
        return (-1, "crystal_cell_not_offered_by_modelib");
    }

    private static bool MatchesAltKey(string? modelibKey, string altOptionId)
    {
        if (string.IsNullOrEmpty(modelibKey))
            return false;
        if (string.Equals(modelibKey, altOptionId, StringComparison.OrdinalIgnoreCase))
            return true;
        int sep = modelibKey.IndexOf(':');
        if (sep >= 0 && sep + 1 < modelibKey.Length
            && string.Equals(modelibKey.Substring(sep + 1), altOptionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (modelibKey.StartsWith("ALT_", StringComparison.OrdinalIgnoreCase)
            && string.Equals(modelibKey.Substring(4), altOptionId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }
}
