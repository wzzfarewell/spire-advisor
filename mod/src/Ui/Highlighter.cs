using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;

namespace SpireAdvisor.Ui;

/// <summary>A game UI node that belongs to an action, and what part of the action it is.</summary>
public struct UiTarget
{
    public Control Node;

    /// <summary>0 = what you click (card, button, map node), 1 = the target of a card / potion.</summary>
    public int Role;
}

/// <summary>
/// Finds the game's own UI nodes for a legal action (read only: nodes are looked up, never changed). The same lookups the
/// assist uses to click; here they only tell the highlighter where to draw.
/// </summary>
public static class UiLocator
{
    public static void Find(DecisionKind kind, LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection, List<UiTarget> into)
    {
        into.Clear();
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        Node? topNode = top as Node;
        bool topValid = topNode != null && GodotObject.IsInstanceValid(topNode);
        switch (a.Verb)
        {
            case Verb.PlayCard:
                Add(into, HandHolder(a.Source.Card), 0);
                Add(into, CreatureNode(a.Target), 1);
                return;
            case Verb.UsePotion:
            case Verb.DiscardPotion:
            {
                Add(into, PotionHolder(a.Source.Index), 0);
                Add(into, CreatureNode(a.Target), 1);
                return;
            }
            case Verb.EndTurn:
            {
                NCombatRoom? combatRoom = NCombatRoom.Instance;
                Add(into, combatRoom != null && GodotObject.IsInstanceValid(combatRoom) ? combatRoom.Ui?.EndTurnButton : null, 0);
                return;
            }
            case Verb.Travel:
            {
                NMapScreen? map = NMapScreen.Instance;
                MapPoint mp = a.Source.MapPoint;
                Add(into, map != null && GodotObject.IsInstanceValid(map) ? Assist.FindAll<NMapPoint>(map).FirstOrDefault(p => GodotObject.IsInstanceValid(p) && p.Point == mp) : null, 0);
                return;
            }
        }
        switch (kind)
        {
            case DecisionKind.Confirm:
            {
                if (NModalContainer.Instance?.OpenModal is NAbandonRunConfirmPopup popup
                    && GodotObject.IsInstanceValid(popup)
                    && popup._verticalPopup is NVerticalPopup vp
                    && GodotObject.IsInstanceValid(vp))
                {
                    Add(into, a.Source.Index == 1 ? vp.YesButton : vp.NoButton, 0);
                }
                return;
            }
            case DecisionKind.Reward when topValid && top is NRewardsScreen rs:
                Add(into, a.Verb == Verb.Proceed ? rs._proceedButton : Assist.FindAll<NRewardButton>(rs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && b.Reward == a.Source.Reward), 0);
                return;
            case DecisionKind.CardReward when topValid && top is NCardRewardSelectionScreen cr:
                Add(into, CardRewardControl(cr, a), 0);
                return;
            case DecisionKind.CardSelect:
                CardSelect(a, selKind, picked, selection, topValid ? top : null, into);
                return;
            case DecisionKind.Event:
                Event(a, topValid ? top : null, into);
                return;
            case DecisionKind.Rest:
            {
                NRestSiteRoom? rest = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.RestSiteRoom : null;
                if (rest != null && GodotObject.IsInstanceValid(rest))
                {
                    Add(into, a.Verb == Verb.Proceed
                        ? rest.ProceedButton
                        : Assist.FindAll<NRestSiteButton>(rest).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && ReferenceEquals(b.Option, a.Source.RestOption)), 0);
                }
                return;
            }
            case DecisionKind.Shop:
                Shop(a, into);
                return;
            case DecisionKind.Treasure:
            {
                NTreasureRoom? t = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.TreasureRoom : null;
                if (t == null || !GodotObject.IsInstanceValid(t))
                {
                    return;
                }
                if (a.Verb == Verb.OpenChest)
                {
                    Add(into, t._chestButton, 0);
                }
                else if (a.Verb == Verb.ChooseOption)
                {
                    var holders = t._relicCollection != null && GodotObject.IsInstanceValid(t._relicCollection) ? t._relicCollection.HoldersInUse : null;
                    Add(into, holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count ? holders[a.Source.Index] : null, 0);
                }
                else
                {
                    Add(into, t.ProceedButton, 0);
                }
                return;
            }
            case DecisionKind.Bundle when topValid && top is NChooseABundleSelectionScreen bs:
                Add(into, BundleControl(bs, a), 0);
                return;
            case DecisionKind.Crystal when topValid && top is NCrystalSphereScreen cs:
            {
                CrystalSphereCell cell = (CrystalSphereCell)a.Source.Object!;
                Add(into, Assist.FindAll<NCrystalSphereCell>(cs).FirstOrDefault(c => GodotObject.IsInstanceValid(c) && ReferenceEquals(c.Entity, cell)), 0);
                CrystalSphereMinigame.CrystalSphereToolType tool = (CrystalSphereMinigame.CrystalSphereToolType)a.Aux;
                if (cs._entity.CrystalSphereTool != tool)
                {
                    Add(into, tool == CrystalSphereMinigame.CrystalSphereToolType.Big ? cs._bigDivinationButton : cs._smallDivinationButton, 0);
                }
                return;
            }
        }
    }

    private static void CardSelect(LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? b, IOverlayScreen? top, List<UiTarget> into)
    {
        bool handMode = selKind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade;
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && !GodotObject.IsInstanceValid(hand))
        {
            hand = null;
        }
        switch (a.Verb)
        {
            case Verb.SelectCard:
            {
                HashSet<CardModel> instances = new HashSet<CardModel>();
                if (b != null)
                {
                    foreach (CardModel c in b.Raw)
                    {
                        if (b.OrdinalOf(c) == a.Source.Index && !picked.Contains(c))
                        {
                            instances.Add(c);
                        }
                    }
                }
                else
                {
                    instances.Add(a.Source.Card);
                }
                if (handMode)
                {
                    Add(into, hand?.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode?.Model is CardModel cm && instances.Contains(cm))?.Hitbox, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindAll<NCardHolder>(screen).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardModel != null && instances.Contains(h.CardModel) && h.IsVisibleInTree())?.Hitbox, 0);
                }
                return;
            }
            case Verb.ConfirmSelection:
                if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Skip:
                if (top is NChooseACardSelectionScreen choose && GodotObject.IsInstanceValid(choose))
                {
                    Add(into, choose._skipButton, 0);
                }
                else if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Cancel:
                if (top is Node s && GodotObject.IsInstanceValid(s))
                {
                    Assist.FindDeckCancelButtons(s, out NBackButton? previewCancel, out NBackButton? closeBtn);
                    Control? target = Assist.Clickable(previewCancel)
                        ? previewCancel
                        : Assist.Clickable(closeBtn)
                            ? closeBtn
                            : Assist.FindAll<NBackButton>(s).FirstOrDefault(Assist.Clickable);
                    Add(into, target, 0);
                }
                return;
        }
    }

    private static void Event(LegalAction a, IOverlayScreen? top, List<UiTarget> into)
    {
        if (a.Verb == Verb.Proceed && top is NCrystalSphereScreen crystal && GodotObject.IsInstanceValid(crystal))
        {
            Add(into, crystal._proceedButton, 0);
            return;
        }
        NEventRoom? ev = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.EventRoom : null;
        if (ev == null || !GodotObject.IsInstanceValid(ev) || ev.Layout == null || !GodotObject.IsInstanceValid(ev.Layout))
        {
            return;
        }
        if (ev.Layout is NAncientEventLayout anc && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is Control hit && GodotObject.IsInstanceValid(hit)
            && hit.Visible && (hit is not MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl cc || cc.IsEnabled))
        {
            Add(into, hit, 0);
            return;
        }
        List<NEventOptionButton> buttons = ev.Layout.OptionButtons.Where(b => GodotObject.IsInstanceValid(b) && b.Option != null && !b.IsQueuedForDeletion()).ToList();
        Add(into, a.Verb == Verb.Proceed ? buttons.FirstOrDefault(b => b.IsVisibleInTree()) : buttons.FirstOrDefault(b => ReferenceEquals(b.Option, a.Source.EventOption)), 0);
    }

    private static void Shop(LegalAction a, List<UiTarget> into)
    {
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun))
        {
            return;
        }
        NMerchantRoom? room = nrun.MerchantRoom;
        if (room != null && !GodotObject.IsInstanceValid(room))
        {
            room = null;
        }
        NFakeMerchant? fake = nrun.EventRoom != null && GodotObject.IsInstanceValid(nrun.EventRoom) ? nrun.EventRoom.CustomEventNode as NFakeMerchant : null;
        if (fake != null && !GodotObject.IsInstanceValid(fake))
        {
            fake = null;
        }
        NMerchantInventory? inv = room != null ? room.Inventory : fake?.Inventory;
        if (inv != null && !GodotObject.IsInstanceValid(inv))
        {
            inv = null;
        }
        if (a.Verb == Verb.Proceed)
        {
            // leaving with the inventory open starts with its close button; the proceed button is marked once it is closed
            Add(into, inv != null && inv.IsOpen ? inv._backButton : room != null ? room.ProceedButton : fake?._proceedButton, 0);
            return;
        }
        if (inv != null && inv.IsOpen)
        {
            // the slot's click area: the slot root's own rect does not match the card / relic / potion drawn in it
            Add(into, MerchantEntryHitbox(inv, a.Source.Object), 0);
            return;
        }
        // the inventory is closed: the merchant opens it
        Add(into, room != null ? room.MerchantButton : fake?.MerchantButton, 0);
    }

    internal static Control? CardRewardControl(NCardRewardSelectionScreen screen, LegalAction action)
    {
        if (action.Verb == Verb.PickOfferCard)
        {
            return screen._cardRow != null && GodotObject.IsInstanceValid(screen._cardRow)
                ? Assist.FindAll<NCardHolder>(screen._cardRow).FirstOrDefault(holder =>
                    Assist.Clickable(holder) && holder._isClickable
                    && ReferenceEquals(holder.CardModel, action.Source.Card))?.Hitbox
                : null;
        }
        int index = IndexOf(screen._extraOptions, action.Source.Object);
        if (index < 0 || screen._rewardAlternativesContainer == null
            || !GodotObject.IsInstanceValid(screen._rewardAlternativesContainer))
        {
            return null;
        }
        return Assist.FindAll<NCardRewardAlternativeButton>(screen._rewardAlternativesContainer)
            .Where(button => GodotObject.IsInstanceValid(button) && !button.IsQueuedForDeletion())
            .ElementAtOrDefault(index);
    }

    internal static bool IsBundlePreviewOpen(NChooseABundleSelectionScreen screen) =>
        screen._bundlePreviewContainer != null && GodotObject.IsInstanceValid(screen._bundlePreviewContainer)
        && screen._bundlePreviewContainer.Visible;

    internal static bool IsPreviewedBundle(NChooseABundleSelectionScreen screen, LegalAction action) =>
        action.Verb == Verb.ChooseOption && screen._selectedBundle != null
        && ReferenceEquals(screen._selectedBundle.Bundle, action.Source.Object);

    internal static Control? BundleControl(NChooseABundleSelectionScreen screen, LegalAction action)
    {
        if (IsBundlePreviewOpen(screen))
        {
            return IsPreviewedBundle(screen, action) ? screen._previewConfirmButton : screen._previewCancelButton;
        }
        return action.Verb == Verb.Skip
            ? screen._skipButton
            : Assist.FindAll<NCardBundle>(screen).FirstOrDefault(bundle => GodotObject.IsInstanceValid(bundle)
                && !bundle.IsQueuedForDeletion() && ReferenceEquals(bundle.Bundle, action.Source.Object))?.Hitbox;
    }

    internal static Control? MerchantEntryHitbox(NMerchantInventory inventory, object? entry) =>
        Assist.FindAll<NMerchantSlot>(inventory).FirstOrDefault(slot => GodotObject.IsInstanceValid(slot)
            && !slot.IsQueuedForDeletion() && ReferenceEquals(slot.Entry, entry))?.Hitbox;

    internal static Control? PotionHolder(int index)
    {
        NRun? run = NRun.Instance;
        var holders = run != null && GodotObject.IsInstanceValid(run) ? run.GlobalUi?.TopBar?.PotionContainer?.Holders : null;
        return holders != null && index >= 0 && index < holders.Count ? holders[index] : null;
    }

    internal static Control? HandHolder(CardModel card)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand))
        {
            return null;
        }
        return hand.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode != null && h.CardNode.Model == card)?.Hitbox;
    }

    internal static Control? CreatureNode(GameRef target)
    {
        if (target.IsNone)
        {
            return null;
        }
        NCombatRoom? combat = NCombatRoom.Instance;
        if (combat == null || !GodotObject.IsInstanceValid(combat))
        {
            return null;
        }
        return combat.GetCreatureNode(target.Creature)?.Hitbox;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, object? o)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], o))
            {
                return i;
            }
        }
        return -1;
    }

    private static void Add(List<UiTarget> into, Control? node, int role)
    {
        if (node != null && GodotObject.IsInstanceValid(node))
        {
            into.Add(new UiTarget { Node = node, Role = role });
        }
    }
}

/// <summary>
/// Frames on the game's own UI: the recommended action pulses in gold with a badge "推荐 62%", the next ones get a small
/// badge with their probability; a card's target is framed too. Drawn on a CanvasLayer of the mod (just under the HUD),
/// mouse-transparent, positions read from the game nodes every frame (map scrolling, hand animations).
/// </summary>
public sealed class Highlighter
{
    private sealed class Mark
    {
        public Panel Frame = null!;
        public StyleBoxFlat Style = null!;
        public Label Badge = null!;
        public Control? Node;
        public int Rank;
        public int Role;
        public bool BadgeOnly;
    }

    private readonly CanvasLayer _layer;
    private readonly List<Mark> _marks = new List<Mark>();
    private readonly List<UiTarget> _tmp = new List<UiTarget>(4);
    private readonly float _scale;
    private int _used;
    private double _t;

    public bool Enabled = true;

    public Highlighter(Node parent, float scale)
    {
        _scale = scale;
        _layer = new CanvasLayer { Layer = 89, Name = "SpireAdvisorHighlights" };
        parent.AddChild(_layer);
    }

    /// <summary>For the coverage check of the test driver: the recommended action resolved to a game node, and a mark of it is on screen.</summary>
    public (bool resolved, bool visible, string nodes) TopStatus()
    {
        bool resolved = false, visible = false;
        List<string> names = new List<string>();
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            if (m.Rank != 0 || m.Role != 0)
            {
                continue;
            }
            resolved = true;
            visible |= m.Frame.Visible || m.Badge.Visible;
            names.Add(m.Node == null ? "null" : m.Node.GetType().Name + (GodotObject.IsInstanceValid(m.Node) ? " " + ScreenRect(m.Node).Size : " (freed)"));
        }
        return (resolved, visible, string.Join(", ", names));
    }

    public void Clear()
    {
        for (int i = 0; i < _used; i++)
        {
            _marks[i].Node = null;
            _marks[i].Frame.Visible = false;
            _marks[i].Badge.Visible = false;
        }
        _used = 0;
    }

    /// <summary>Marks the actions of <paramref name="ranked"/> (row index, probability, already merged by label) on the game UI.</summary>
    public void Set(DecisionKind kind, IReadOnlyList<LegalAction> actions, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection,
        IReadOnlyList<(int row, double prob)> ranked, bool auto)
    {
        Clear();
        if (!Enabled)
        {
            return;
        }
        bool zh = Labels.Chinese;
        HashSet<Control> taken = new HashSet<Control>();
        for (int rank = 0; rank < ranked.Count; rank++)
        {
            LegalAction act = actions[ranked[rank].row];
            UiLocator.Find(kind, act, selKind, picked, selection, _tmp);
            foreach (UiTarget t in _tmp)
            {
                if (rank > 0 && t.Role == 1)
                {
                    continue; // only the recommended card's target is framed
                }
                if (!taken.Add(t.Node))
                {
                    continue; // a better-ranked action already marks this node (e.g. the merchant for every purchase)
                }
                Mark m = Next();
                // overlapping hand cards: only the recommended one gets a frame, the others just their badge
                m.BadgeOnly = rank > 0 && act.Verb == Verb.PlayCard && t.Role == 0;
                m.Node = t.Node;
                m.Rank = rank;
                m.Role = t.Role;
                string pct = (ranked[rank].prob * 100).ToString(ranked[rank].prob >= 0.995 ? "0" : "0.0") + "%";
                m.Badge.Text = t.Role == 1
                    ? (zh ? "目标" : "target")
                    : rank == 0 ? (auto ? (zh ? "自动 " : "auto ") : (zh ? "推荐 " : "best ")) + pct : (rank + 1) + "  " + pct;
                Color c = rank == 0 ? Hud.Gold : new Color(0.55f, 0.80f, 0.86f);
                m.Style.BorderColor = t.Role == 1 ? new Color(0.92f, 0.43f, 0.35f) : c;
                m.Style.BgColor = rank == 0 && t.Role == 0 ? new Color(Hud.Gold, 0.10f) : new Color(0, 0, 0, 0);
                m.Style.ShadowSize = rank == 0 ? (int)(10 * _scale) : 0;
                m.Style.SetBorderWidthAll(Math.Max(1, (int)((rank == 0 ? 3 : 2) * _scale)));
                m.Badge.AddThemeColorOverride("font_color", rank == 0 && t.Role == 0 ? new Color(0.08f, 0.07f, 0.05f) : Hud.Cream);
                StyleBoxFlat badgeBox = (StyleBoxFlat)m.Badge.GetThemeStylebox("normal");
                badgeBox.BgColor = t.Role == 1 ? new Color(0.55f, 0.18f, 0.14f, 0.92f) : rank == 0 ? new Color(Hud.Gold, 0.95f) : new Color(0.08f, 0.10f, 0.13f, 0.88f);
            }
        }
        // the recommended action's frame and badge are drawn last, i.e. on top of neighbouring marks (small crystal cells)
        for (int i = 0; i < _used; i++)
        {
            if (_marks[i].Rank == 0)
            {
                _layer.MoveChild(_marks[i].Frame, -1);
                _layer.MoveChild(_marks[i].Badge, -1);
            }
        }
        Update(0);
    }

    private Mark Next()
    {
        if (_used == _marks.Count)
        {
            Mark m = new Mark();
            m.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0), ShadowColor = new Color(Hud.Gold, 0.35f), ShadowSize = (int)(8 * _scale) };
            m.Style.SetCornerRadiusAll((int)(10 * _scale));
            m.Frame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            m.Frame.AddThemeStyleboxOverride("panel", m.Style);
            _layer.AddChild(m.Frame);
            m.Badge = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            StyleBoxFlat bb = new StyleBoxFlat();
            bb.SetCornerRadiusAll((int)(6 * _scale));
            bb.ContentMarginLeft = bb.ContentMarginRight = 6 * _scale;
            bb.ContentMarginTop = bb.ContentMarginBottom = 1 * _scale;
            m.Badge.AddThemeStyleboxOverride("normal", bb);
            m.Badge.AddThemeFontSizeOverride("font_size", (int)(15 * _scale));
            Font? font = Hud.BoldFont ?? Hud.BodyFont;
            if (font != null)
            {
                m.Badge.AddThemeFontOverride("font", font);
            }
            _layer.AddChild(m.Badge);
            _marks.Add(m);
        }
        return _marks[_used++];
    }

    /// <summary>Every frame: follow the nodes (they move), pulse the recommended one, hide what is not on screen.</summary>
    public void Update(double delta)
    {
        _t += delta;
        float pulse = 0.65f + 0.35f * (float)Math.Sin(_t * 5.0);
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            Control? n = m.Node;
            if (n == null || !GodotObject.IsInstanceValid(n) || !n.IsVisibleInTree())
            {
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }
            Rect2 r = ScreenRect(n);
            if (r.Size.X < 4 || r.Size.Y < 4)
            {
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }
            // wide rows (event options, rewards, rest buttons) are stacked: the frame stays inside the row, the badge sits
            // inside its right end; compact things (cards, map nodes, enemies) get a margin and the badge above them
            bool wide = r.Size.X > 2.5f * r.Size.Y;
            float pad = wide ? 0 : 6 * _scale;
            m.Frame.Position = r.Position - new Vector2(pad, pad);
            m.Frame.Size = r.Size + new Vector2(2 * pad, 2 * pad);
            m.Frame.Modulate = new Color(1, 1, 1, m.Rank == 0 ? pulse : 0.8f);
            m.Frame.Visible = !m.BadgeOnly;
            m.Badge.ResetSize();
            Vector2 bs = m.Badge.Size;
            Vector2 vp = n.GetViewportRect().Size;
            Vector2 pos;
            if (wide)
            {
                pos = new Vector2(r.End.X - bs.X - 12 * _scale, r.Position.Y + (r.Size.Y - bs.Y) * 0.5f);
            }
            else
            {
                pos = new Vector2(r.Position.X + r.Size.X * 0.5f - bs.X * 0.5f, r.Position.Y - pad - bs.Y - 2 * _scale);
                if (pos.Y < 0)
                {
                    pos.Y = r.End.Y + pad + 2 * _scale;
                }
            }
            if (vp.X > 0)
            {
                pos.X = Math.Clamp(pos.X, 0, Math.Max(0, vp.X - bs.X));
            }
            if (vp.Y > 0)
            {
                pos.Y = Math.Clamp(pos.Y, 0, Math.Max(0, vp.Y - bs.Y));
            }
            m.Badge.Position = pos;
            m.Badge.Visible = true;
        }
    }

    /// <summary>The node's bounding box in viewport coordinates (the space of the mod's CanvasLayer), rotation / scale included.</summary>
    private static Rect2 ScreenRect(Control c)
    {
        Rect2 own = OwnRect(c);
        if (own.Size.X >= 4 && own.Size.Y >= 4)
        {
            return own;
        }
        // a container without a size of its own (card holders, shop slots ...): its click area, else its visible children
        Rect2? union = null;
        ChildRects(c, 0, ref union);
        return union ?? own;
    }

    private static void ChildRects(Node n, int depth, ref Rect2? union)
    {
        if (depth > 4)
        {
            return;
        }
        foreach (Node child in n.GetChildren())
        {
            if (child is not Control cc || !cc.IsVisibleInTree())
            {
                continue;
            }
            Rect2 r = OwnRect(cc);
            if (r.Size.X >= 4 && r.Size.Y >= 4)
            {
                union = union.HasValue ? union.Value.Merge(r) : r;
                continue;
            }
            ChildRects(cc, depth + 1, ref union);
        }
    }

    private static Rect2 OwnRect(Control c)
    {
        Transform2D t = c.GetGlobalTransformWithCanvas();
        Vector2 s = c.Size;
        Vector2 a = t * Vector2.Zero, b = t * new Vector2(s.X, 0), d = t * new Vector2(0, s.Y), e = t * s;
        float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(d.X, e.X)), maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(d.X, e.X));
        float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(d.Y, e.Y)), maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(d.Y, e.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }
}
