using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using SpireHost.Driver;

namespace SpireAdvisor.Decisions;

/// <summary>
/// One readable line per legal action, with the game's own localized names (what the player sees on screen) and the
/// advisor's fixed words in Chinese or English.
/// </summary>
public static class Labels
{
    public static bool Chinese = true;

    public static void Detect(string setting)
    {
        Chinese = setting switch
        {
            "zh" => true,
            "en" => false,
            _ => (LocManager.Instance?.Language ?? "").StartsWith("zh", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static string T(string zh, string en) => Chinese ? zh : en;

    public static string Kind(DecisionKind k) => k switch
    {
        DecisionKind.Map => T("地图", "Map"),
        DecisionKind.Combat => T("战斗", "Combat"),
        DecisionKind.CardSelect => T("选牌", "Card select"),
        DecisionKind.Reward => T("奖励", "Rewards"),
        DecisionKind.CardReward => T("卡牌奖励", "Card reward"),
        DecisionKind.Event => T("事件", "Event"),
        DecisionKind.Shop => T("商店", "Shop"),
        DecisionKind.Rest => T("火堆", "Rest site"),
        DecisionKind.Treasure => T("宝箱", "Treasure"),
        DecisionKind.Confirm => T("确认", "Confirm"),
        DecisionKind.Bundle => T("卡包", "Bundle"),
        DecisionKind.Crystal => T("水晶球", "Crystal sphere"),
        _ => k.ToString(),
    };

    public static string Of(Decision d, int index)
    {
        LegalAction a = d.Actions[index];
        switch (a.Verb)
        {
            case Verb.EndTurn:
                return T("结束回合", "End turn");
            case Verb.PlayCard:
                return T("打出 ", "Play ") + Card(a.Source.Card) + Target(d, a);
            case Verb.UsePotion:
            {
                PotionModel? p = PotionAt(a);
                return T("喝下 ", "Use ") + (p == null ? "?" : Text(p.Title)) + Target(d, a);
            }
            case Verb.DiscardPotion:
            {
                PotionModel? p = PotionAt(a);
                return T("丢弃 ", "Discard ") + (p == null ? "?" : Text(p.Title));
            }
            case Verb.Travel:
            {
                MapPoint mp = a.Source.MapPoint;
                return T("路线 ", "Go ") + Side(d, mp) + T(" · ", " · ") + PointType(mp.PointType) + T("（第", " (row ") + (mp.coord.row + 1) + T("行）", ")");
            }
            case Verb.SelectCard:
            {
                string verb = d.Context is CardSelectContext sc ? SelectVerb(sc.Kind) : T("选择 ", "Pick ");
                if (d.Context is CardSelectContext sc2 && sc2.OptionCounts != null)
                {
                    int idx = a.Source.Index;
                    int total = idx >= 0 && idx < sc2.OptionCounts.Count ? sc2.OptionCounts[idx] : 1;
                    int taken = sc2.OptionPicked != null && idx >= 0 && idx < sc2.OptionPicked.Length ? sc2.OptionPicked[idx] : 0;
                    int rem = Math.Max(1, total - taken);
                    if (rem > 1)
                    {
                        return verb + Card(a.Source.Card) + (Chinese ? $"（余{rem}张）" : $" ({rem} left)");
                    }
                }
                return verb + Card(a.Source.Card);
            }
            case Verb.ConfirmSelection:
                return T("确认选择", "Confirm");
            case Verb.Cancel:
                return T("取消", "Cancel");
            case Verb.Skip:
                return d.Kind switch
                {
                    DecisionKind.CardSelect => T("跳过选牌", "Skip"),
                    DecisionKind.Treasure => T("跳过遗物", "Skip relic"),
                    DecisionKind.Bundle => T("跳过卡包", "Skip bundle"),
                    _ => T("跳过", "Skip"),
                };
            case Verb.PickOfferCard:
                return T("选牌 ", "Take ") + Card(a.Source.Card);
            case Verb.Proceed:
                return d.Kind switch
                {
                    DecisionKind.Shop => T("离开商店", "Leave shop"),
                    DecisionKind.Rest => T("离开火堆", "Leave rest site"),
                    DecisionKind.Reward => T("继续 (放弃剩余奖励)", "Proceed (skip the rest)"),
                    _ => T("继续", "Proceed"),
                };
            case Verb.OpenChest:
                return T("打开宝箱", "Open chest");
            case Verb.CrystalClick:
            {
                var cell = (MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereCell)a.Source.Object!;
                bool big = a.Aux == (int)MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame.CrystalSphereToolType.Big;
                return T("占卜 第", "Divine row ") + (cell.Y + 1) + T("行第", " col ") + (cell.X + 1) + T("列", "") + (big ? T("（大）", " (big)") : T("（小）", " (small)"));
            }
            case Verb.ChooseOption:
                return Option(d, a);
            default:
                return a.Verb.ToString();
        }
    }

    private static string Option(Decision d, LegalAction a)
    {
        switch (a.Source.Kind)
        {
            case RefKind.Reward:
                return T("领取 ", "Take ") + Reward(a.Source.Reward);
            case RefKind.CardRewardAlt:
            {
                CardRewardAlternative alt = a.Source.CardRewardAlt;
                return alt.OptionId == "Skip" ? T("跳过卡牌奖励", "Skip card reward") : alt.OptionId == "REROLL" ? T("重新抽取", "Reroll") : Text(alt.Title);
            }
            case RefKind.ShopEntry:
                return T("购买 ", "Buy ") + ShopEntry(a.Source.ShopEntry);
            case RefKind.RestOption:
            {
                RestSiteOption o = a.Source.RestOption;
                return o.OptionId switch
                {
                    "HEAL" => T("休息", "Rest"),
                    "SMITH" => T("锻造 (升级)", "Smith"),
                    _ => Text(o.Title),
                };
            }
            case RefKind.EventOption:
            {
                EventOption o = a.Source.EventOption;
                string title = Text(o.Title);
                return T("选项 ", "Option ") + (a.Source.Index + 1) + ": " + (title.Length > 0 ? title : o.TextKey);
            }
            case RefKind.TreasureRelic:
                return T("拿取 ", "Take ") + Text(a.Source.Relic.Title);
            case RefKind.Bundle:
            {
                IReadOnlyList<CardModel> cards = (IReadOnlyList<CardModel>)a.Source.Object!;
                List<string> names = new List<string>(cards.Count);
                foreach (CardModel c in cards)
                {
                    names.Add(Card(c));
                }
                return T("卡包 ", "Bundle ") + (a.Source.Index + 1) + ": " + string.Join(", ", names);
            }
            case RefKind.ConfirmChoice:
                return a.Source.Index == 1 ? T("是", "Yes") : T("否", "No");
            default:
                return a.Source.ToString();
        }
    }

    private static string SelectVerb(CardSelectKind kind) => kind switch
    {
        CardSelectKind.HandUpgrade or CardSelectKind.DeckUpgrade => T("升级 ", "Upgrade "),
        CardSelectKind.DeckTransform => T("变化 ", "Transform "),
        CardSelectKind.DeckEnchant => T("附魔 ", "Enchant "),
        CardSelectKind.DeckRemoval => T("移除 ", "Remove "),
        CardSelectKind.HandDiscard => T("弃掉 ", "Discard "),
        _ => T("选择 ", "Pick "),
    };

    public static string Card(CardModel? c)
    {
        if (c == null)
        {
            return "?";
        }
        try
        {
            return string.IsNullOrEmpty(c.Title) ? c.Id.Entry : c.Title;
        }
        catch
        {
            return c.Id?.Entry ?? "?";
        }
    }

    private static string Target(Decision d, LegalAction a)
    {
        if (a.Target.IsNone)
        {
            return "";
        }
        Creature c = a.Target.Creature;
        if (c.IsPlayer)
        {
            return T(" -> 自己", " -> self");
        }
        string name = c.Name;
        int same = 0, mine = 0;
        if (d.Context is CombatContext cc)
        {
            for (int i = cc.AllyCount; i < cc.Creatures.Count; i++)
            {
                if (cc.Creatures[i].Name == name)
                {
                    same++;
                    if (ReferenceEquals(cc.Creatures[i], c))
                    {
                        mine = same;
                    }
                }
            }
        }
        return " -> " + name + (same > 1 ? " #" + mine : "");
    }

    private static PotionModel? PotionAt(LegalAction a)
    {
        Player owner = a.Source.PotionOwner;
        int slot = a.Source.Index;
        return slot < owner.PotionSlots.Count ? owner.PotionSlots[slot] : null;
    }

    /// <summary>Where the node lies among this decision's choices, left to right as the map shows them.</summary>
    private static string Side(Decision d, MapPoint mp)
    {
        if (d.Context is not MapContext mc || mc.Travelable.Count <= 1)
        {
            return T("唯一", "only");
        }
        int n = mc.Travelable.Count, k = 0;
        for (int i = 0; i < n; i++)
        {
            if (mc.Travelable[i].coord.col < mp.coord.col)
            {
                k++;
            }
        }
        if (n == 2)
        {
            return k == 0 ? T("左", "left") : T("右", "right");
        }
        if (n == 3)
        {
            return k == 0 ? T("左", "left") : k == 1 ? T("中", "middle") : T("右", "right");
        }
        return T("左起第", "") + (k + 1) + T("个", Chinese ? "" : (k == 0 ? "st from left" : k == 1 ? "nd from left" : k == 2 ? "rd from left" : "th from left"));
    }

    private static string PointType(MapPointType t) => t switch
    {
        MapPointType.Unknown => T("未知", "Unknown"),
        MapPointType.Shop => T("商店", "Shop"),
        MapPointType.Treasure => T("宝箱", "Treasure"),
        MapPointType.RestSite => T("火堆", "Rest"),
        MapPointType.Monster => T("普通怪", "Monster"),
        MapPointType.Elite => T("精英", "Elite"),
        MapPointType.Boss => T("Boss", "Boss"),
        MapPointType.Ancient => T("古神", "Ancient"),
        _ => t.ToString(),
    };

    private static string Reward(Reward r) => r switch
    {
        GoldReward g => g.Amount + T(" 金币", " gold"),
        PotionReward p when p.Potion != null => T("药水 ", "potion ") + Text(p.Potion.Title),
        RelicReward rr when rr.Relic != null => T("遗物 ", "relic ") + Text(rr.Relic.Title),
        CardReward => T("卡牌奖励", "card reward"),
        SpecialCardReward s when s._card != null => Card(s._card),
        CardRemovalReward => T("移除一张牌", "card removal"),
        CardUpgradeReward => T("升级一张牌", "card upgrade"),
        _ => r.GetType().Name,
    };

    private static string ShopEntry(MerchantEntry e)
    {
        string what = e switch
        {
            MerchantCardEntry ce when ce.CreationResult != null => Card(ce.CreationResult.Card),
            MerchantRelicEntry re when re.Model != null => Text(re.Model.Title),
            MerchantPotionEntry pe when pe.Model != null => Text(pe.Model.Title),
            MerchantCardRemovalEntry => T("移除卡牌服务", "card removal"),
            _ => e.GetType().Name,
        };
        return what + " (" + e.Cost + T("金", "g") + ")";
    }

    private static string Text(LocString? s)
    {
        if (s == null || s.IsEmpty)
        {
            return "";
        }
        string t;
        try
        {
            t = s.GetFormattedText();
        }
        catch
        {
            try
            {
                t = s.GetRawText() ?? s.LocEntryKey ?? "";
            }
            catch
            {
                t = s.LocEntryKey ?? "";
            }
        }
        if (string.IsNullOrEmpty(t))
        {
            return "";
        }
        // strip the game's rich-text tags ([gold]...[/gold] and the like)
        System.Text.StringBuilder sb = new System.Text.StringBuilder(t.Length);
        int depth = 0;
        foreach (char ch in t)
        {
            if (ch == '[')
            {
                depth++;
                continue;
            }
            if (ch == ']' && depth > 0)
            {
                depth--;
                continue;
            }
            if (depth == 0)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Trim();
    }

    public static string NormalizeCharacterId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }
        string up = raw.Trim().ToUpperInvariant();
        return up switch
        {
            "IRONCLAD" or "THE_IRONCLAD" or "WARRIOR" => "IRONCLAD",
            "SILENT" or "THE_SILENT" => "SILENT",
            "DEFECT" or "THE_DEFECT" or "ROBOT" => "DEFECT",
            "FOOL" or "THE_FOOL" => "FOOL",
            "REGENT" or "THE_REGENT" => "REGENT",
            "NECROBINDER" or "THE_NECROBINDER" or "NECRO" => "NECROBINDER",
            _ => up,
        };
    }

    public static string CharacterName(string? canonicalId)
    {
        string id = NormalizeCharacterId(canonicalId);
        return id switch
        {
            "IRONCLAD" => T("铁甲战士", "Ironclad"),
            "SILENT" => T("静默猎手", "Silent"),
            "DEFECT" => T("故障机器人", "Defect"),
            "FOOL" => T("愚者", "Fool"),
            "REGENT" => T("储君", "Regent"),
            "NECROBINDER" => T("亡灵契约师", "Necrobinder"),
            "" => T("未知角色", "Unknown"),
            _ => id,
        };
    }
}
