using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>One row of the recommendation list.</summary>
public struct HudRow
{
    public string Text;
    public double Prob;
    public double DeltaLogit;
    public bool Banned;
    public bool Best;
    public bool Pending;
}

/// <summary>
/// The in-game overlay: a CanvasLayer above the game UI with one dark, gold-trimmed panel in the style of the game's
/// own tooltips. No node subclass (a mod assembly has no Godot script glue): plain engine nodes, built once, updated in
/// place; dragging through the panel's gui_input signal. The panel only takes mouse input where it is drawn.
/// </summary>
public sealed class Hud
{
    public static readonly Color Gold = new Color(0.86f, 0.70f, 0.38f);
    public static readonly Color GoldDim = new Color(0.62f, 0.50f, 0.30f);
    public static readonly Color Cream = new Color(0.95f, 0.91f, 0.82f);
    public static readonly Color Muted = new Color(0.66f, 0.64f, 0.60f);
    public static readonly Color Good = new Color(0.47f, 0.84f, 0.52f);
    public static readonly Color Mid = new Color(0.96f, 0.77f, 0.33f);
    public static readonly Color Bad = new Color(0.92f, 0.43f, 0.35f);
    private static readonly Color BarBack = new Color(1f, 1f, 1f, 0.08f);
    private static readonly Color BarFill = new Color(0.36f, 0.70f, 0.78f, 0.95f);
    private static readonly Color BarBest = new Color(0.90f, 0.72f, 0.36f, 1f);

    /// <summary>The game's own fonts for the HUD (FontManager substitutes for zhs etc.); null = the project theme's default.</summary>
    public static Font? BodyFont, BoldFont;

    private const int MaxRows = 16;
    private const float BarWidth = 120f;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly Label _title;
    private readonly Label _model;
    private readonly Label _keys;
    private readonly Button _settingsBtn;
    private readonly Label _win;
    private readonly Label _value;
    private readonly Label _hp;
    private readonly Label _floors;
    private readonly Label _latency;
    private readonly Label _context;
    private readonly PanelContainer _warningPanel;
    private readonly StyleBoxFlat _warningStyle;
    private readonly Label _warning;
    private bool _warningSevere;
    private readonly Label _status;
    private readonly HBoxContainer _actionBar;
    private readonly Button[] _actionBtns = new Button[3];
    private readonly Action?[] _actionHandlers = new Action?[3];
    private string _actionSignature = "";
    private readonly VBoxContainer _rows;
    private readonly List<RowNodes> _rowNodes = new List<RowNodes>(MaxRows);
    private readonly Label _extraHeader;
    private readonly Label _footer;
    private readonly float _scale;
    private bool _dragging;
    private Vector2 _dragOffset;

    public bool Detailed { get; private set; }

    public bool Visible => _layer.Visible;

    /// <summary>Called with the new position after a drag ends.</summary>
    public Action<Vector2>? Moved;

    /// <summary>Called when the user clicks the HUD header's Settings button.</summary>
    public Action? OpenSettings;

    private sealed class RowNodes
    {
        public PanelContainer Root = null!;
        public StyleBoxFlat Style = null!;
        public Label Rank = null!;
        public Label Text = null!;
        public ColorRect Fill = null!;
        public Label Pct = null!;
        public Label Delta = null!;
    }

    public Hud(Node parent, float scale, Vector2 position, bool visible, bool detailed)
    {
        _scale = scale;
        Detailed = detailed;
        _layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorHud" };
        parent.AddChild(_layer);
        _panel = new PanelContainer { Name = "Panel", MouseFilter = Control.MouseFilterEnum.Stop };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.067f, 0.086f, 0.86f),
            BorderColor = new Color(Gold, 0.85f),
            ShadowColor = new Color(0f, 0f, 0f, 0.45f),
            ShadowSize = (int)(10 * scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * scale)));
        box.SetCornerRadiusAll((int)(10 * scale));
        box.SetContentMarginAll(12 * scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", (int)(4 * scale));
        _panel.AddChild(v);

        HBoxContainer head = Row(v, 8);
        _title = MakeLabel(head, "◆ SpireAdvisor", 17, Gold, bold: true);
        _model = MakeLabel(head, "", 13, Muted);
        _model.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _model.ClipText = true;
        _model.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _keys = MakeLabel(head, "", 12, GoldDim);
        _settingsBtn = MakeHeaderButton(head, "⚙");
        _settingsBtn.Pressed += () => OpenSettings?.Invoke();

        HBoxContainer metrics = Row(v, 14);
        _win = MakeLabel(metrics, "", 18, Cream, bold: true);
        _value = MakeLabel(metrics, "", 15, Cream);
        _hp = MakeLabel(metrics, "", 15, Cream);
        _floors = MakeLabel(metrics, "", 15, Cream);
        _latency = MakeLabel(metrics, "", 13, Muted);

        _context = MakeLabel(v, "", 14, Gold);
        _context.ClipText = true;
        _context.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _warningPanel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _warningStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.28f, 0.14f, 0.04f, 0.88f),
            BorderColor = new Color(Mid, 0.92f),
        };
        _warningStyle.SetBorderWidthAll(Math.Max(1, (int)(1 * scale)));
        _warningStyle.SetCornerRadiusAll(Math.Max(3, (int)(6 * scale)));
        _warningStyle.ContentMarginLeft = 8 * scale;
        _warningStyle.ContentMarginRight = 8 * scale;
        _warningStyle.ContentMarginTop = 4 * scale;
        _warningStyle.ContentMarginBottom = 4 * scale;
        _warningPanel.AddThemeStyleboxOverride("panel", _warningStyle);
        v.AddChild(_warningPanel);
        _warning = MakeLabel(_warningPanel, "", 13, Mid, bold: true);
        _warning.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _status = MakeLabel(v, "", 14, Mid);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _status.Visible = false;

        _actionBar = Row(v, 8);
        _actionBar.Visible = false;
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            int slot = i;
            Button b = MakeHeaderButton(_actionBar, "");
            b.Visible = false;
            b.Pressed += () => _actionHandlers[slot]?.Invoke();
            _actionBtns[i] = b;
        }

        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        StyleBoxLine line = new StyleBoxLine { Color = new Color(Gold, 0.35f), Thickness = Math.Max(1, (int)scale) };
        sep.AddThemeStyleboxOverride("separator", line);
        v.AddChild(sep);

        _rows = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _rows.AddThemeConstantOverride("separation", (int)(2 * scale));
        v.AddChild(_rows);
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes.Add(MakeRow(_rows));
        }
        _extraHeader = MakeLabel(v, "", 12, Muted);
        _footer = MakeLabel(v, "", 12, Muted);
        _footer.ClipText = true;
        _footer.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        _panel.GuiInput += OnGuiInput;
        _layer.Visible = visible;
        _panel.ResetSize();
        Vector2 vp = parent.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            vp = new Vector2(1920, 1080);
        }
        if (position.X < 0)
        {
            position = new Vector2(vp.X - 560 * scale - 24, position.Y);
        }
        position.X = Math.Clamp(position.X, 0, Math.Max(0, vp.X - 180 * scale));
        position.Y = Math.Clamp(position.Y, 0, Math.Max(0, vp.Y - 80 * scale));
        _panel.Position = position;
        _panel.CustomMinimumSize = new Vector2(520 * scale, 0);
        SetKeysHint("F7", "F8", "F11");
    }

    public Vector2 Position => _panel.Position;

    public void SetKeysHint(string detail, string toggle, string settings = "F11")
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _keys.Text = zh ? $"{detail} 详情 · {toggle} 隐藏" : $"{detail} details · {toggle} hide";
        _settingsBtn.Text = zh ? $"⚙ 设置({settings})" : $"⚙ Settings({settings})";
        _settingsBtn.TooltipText = zh ? $"打开 SpireAdvisor 时长与偏好设置 ({settings})" : $"Open SpireAdvisor timing & preferences ({settings})";
    }

    private Button MakeHeaderButton(Control parent, string text)
    {
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        Font? font = BodyFont;
        if (font != null)
        {
            b.AddThemeFontOverride("font", font);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(12 * _scale)));
        b.AddThemeColorOverride("font_color", Gold);
        b.AddThemeColorOverride("font_hover_color", Cream);
        b.AddThemeColorOverride("font_pressed_color", Cream);

        StyleBoxFlat MakeBtnBox(Color bg, Color border)
        {
            StyleBoxFlat sb = new StyleBoxFlat { BgColor = bg, BorderColor = border };
            sb.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
            sb.SetCornerRadiusAll(Math.Max(3, (int)(5 * _scale)));
            sb.ContentMarginLeft = 7 * _scale;
            sb.ContentMarginRight = 7 * _scale;
            sb.ContentMarginTop = 2 * _scale;
            sb.ContentMarginBottom = 2 * _scale;
            return sb;
        }

        b.AddThemeStyleboxOverride("normal", MakeBtnBox(new Color(Gold, 0.10f), new Color(Gold, 0.50f)));
        b.AddThemeStyleboxOverride("hover", MakeBtnBox(new Color(Gold, 0.24f), new Color(Gold, 0.90f)));
        b.AddThemeStyleboxOverride("pressed", MakeBtnBox(new Color(Gold, 0.34f), Gold));
        parent.AddChild(b);
        return b;
    }

    public void Toggle()
    {
        _layer.Visible = !_layer.Visible;
        if (!_layer.Visible)
        {
            _dragging = false;
        }
    }

    public void SetVisible(bool visible)
    {
        _layer.Visible = visible;
        if (!visible)
        {
            _dragging = false;
        }
    }

    private void ResetSize()
    {
        _panel.ResetSize();
        Vector2 vp = _panel.GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            return;
        }
        Vector2 sz = _panel.Size;
        Vector2 p = _panel.Position;
        p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - sz.X));
        p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - sz.Y));
        _panel.Position = p;
    }

    public void ToggleDetail() => Detailed = !Detailed;

    private HBoxContainer Row(Control parent, int sep)
    {
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(sep * _scale));
        parent.AddChild(h);
        return h;
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? BoldFont ?? BodyFont : BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", (int)(size * _scale));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(3 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private RowNodes MakeRow(Control parent)
    {
        RowNodes r = new RowNodes();
        r.Root = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        r.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0) };
        r.Style.SetCornerRadiusAll((int)(5 * _scale));
        r.Style.ContentMarginLeft = 6 * _scale;
        r.Style.ContentMarginRight = 6 * _scale;
        r.Style.ContentMarginTop = 1 * _scale;
        r.Style.ContentMarginBottom = 1 * _scale;
        r.Root.AddThemeStyleboxOverride("panel", r.Style);
        parent.AddChild(r.Root);
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(8 * _scale));
        r.Root.AddChild(h);
        r.Rank = MakeLabel(h, "", 14, GoldDim);
        r.Rank.CustomMinimumSize = new Vector2(22 * _scale, 0);
        r.Text = MakeLabel(h, "", 15, Cream);
        r.Text.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        r.Text.ClipText = true;
        r.Text.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        r.Text.CustomMinimumSize = new Vector2(200 * _scale, 0);
        Control bar = new Control { CustomMinimumSize = new Vector2(BarWidth * _scale, 10 * _scale), MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        ColorRect back = new ColorRect { Color = BarBack, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(BarWidth * _scale, 10 * _scale) };
        r.Fill = new ColorRect { Color = BarFill, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(0, 10 * _scale) };
        bar.AddChild(back);
        bar.AddChild(r.Fill);
        h.AddChild(bar);
        r.Pct = MakeLabel(h, "", 15, Cream);
        r.Pct.CustomMinimumSize = new Vector2(62 * _scale, 0);
        r.Pct.HorizontalAlignment = HorizontalAlignment.Right;
        r.Delta = MakeLabel(h, "", 12, Muted);
        r.Delta.CustomMinimumSize = new Vector2(52 * _scale, 0);
        r.Delta.HorizontalAlignment = HorizontalAlignment.Right;
        r.Root.Visible = false;
        return r;
    }

    private void OnGuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _dragging = true;
                _dragOffset = mb.GlobalPosition - _panel.Position;
            }
            else if (_dragging)
            {
                _dragging = false;
                Moved?.Invoke(_panel.Position);
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _dragging)
        {
            Vector2 vp = _panel.GetViewportRect().Size;
            Vector2 p = mm.GlobalPosition - _dragOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _panel.Size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 40));
            _panel.Position = p;
            _panel.AcceptEvent();
        }
    }

    public void SetModel(string text) => _model.Text = text;

    public void SetWarning(string? text, bool severe = false)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        if (_warningPanel.Visible != vis || _warning.Text != t || _warningSevere != severe)
        {
            _warningPanel.Visible = vis;
            _warning.Text = t;
            _warningSevere = severe;
            Color accent = severe ? Bad : Mid;
            _warningStyle.BgColor = severe
                ? new Color(0.30f, 0.07f, 0.06f, 0.92f)
                : new Color(0.28f, 0.14f, 0.04f, 0.88f);
            _warningStyle.BorderColor = new Color(accent, 0.92f);
            _warning.AddThemeColorOverride("font_color", accent);
            ResetSize();
        }
    }

    public void SetStatus(string? text)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        if (_status.Visible != vis || _status.Text != t)
        {
            _status.Visible = vis;
            _status.Text = t;
            ResetSize();
        }
    }

    public void SetQuickActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        int count = actions == null ? 0 : Math.Min(actions.Count, _actionBtns.Length);
        string sig = count == 0 ? "" : string.Join("|", System.Linq.Enumerable.Take(System.Linq.Enumerable.Select(actions!, a => a.Label), count));
        if (sig == _actionSignature)
        {
            for (int i = 0; i < count; i++)
            {
                _actionHandlers[i] = actions![i].OnClick;
            }
            return;
        }
        _actionSignature = sig;
        _actionBar.Visible = count > 0;
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            if (i < count)
            {
                _actionBtns[i].Text = actions![i].Label;
                _actionBtns[i].Visible = true;
                _actionHandlers[i] = actions[i].OnClick;
            }
            else
            {
                _actionBtns[i].Visible = false;
                _actionHandlers[i] = null;
            }
        }
        ResetSize();
    }

    public void SetContext(string text) => _context.Text = text;

    public static Color WinColor(double p) => p >= 0.6 ? Good : p >= 0.3 ? Mid : Bad;

    public void SetMetrics(double? pwin, double? value, double? hp, double? floors, double? ms)
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _win.Text = pwin.HasValue ? (zh ? "胜率 " : "P(win) ") + (pwin.Value * 100).ToString("0.0") + "%" : (zh ? "胜率 —" : "P(win) —");
        _win.AddThemeColorOverride("font_color", pwin.HasValue ? WinColor(pwin.Value) : Muted);
        _value.Text = value.HasValue ? "V " + value.Value.ToString("0.000") : "";
        _hp.Visible = hp.HasValue;
        _hp.Text = hp.HasValue ? (zh ? "战后HP " : "HP after ") + (hp.Value * 100).ToString("0") + "%" : "";
        _floors.Text = floors.HasValue ? (zh ? "剩余 " : "floors ") + floors.Value.ToString("0.0") + (zh ? " 层" : "") : "";
        _latency.Text = ms.HasValue ? ms.Value.ToString("0") + " ms" : "";
    }

    /// <summary>The ranked rows, then the extra rows (end turn / potions outside the top N) under a small header.</summary>
    public void SetRows(IReadOnlyList<HudRow> rows, IReadOnlyList<HudRow> extra, string extraTitle, string footer)
    {
        int n = 0;
        for (int i = 0; i < rows.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], (i + 1).ToString(), rows[i]);
        }
        for (int i = 0; i < extra.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], "·", extra[i]);
        }
        for (int i = n; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _extraHeader.Visible = false;
        _ = extraTitle;
        _footer.Visible = Detailed && footer.Length > 0;
        _footer.Text = footer;
        ResetSize();
    }

    private void Fill(RowNodes r, string rank, HudRow row)
    {
        r.Root.Visible = true;
        r.Rank.Text = row.Best ? "▶" : rank;
        r.Rank.AddThemeColorOverride("font_color", row.Best ? Gold : GoldDim);
        r.Text.Text = row.Text;
        r.Text.AddThemeColorOverride("font_color", (row.Banned || row.Pending) ? Muted : row.Best ? Gold : Cream);
        r.Style.BgColor = row.Best ? new Color(Gold, 0.13f) : new Color(0, 0, 0, 0);
        float w = row.Pending ? 0f : (float)Math.Clamp(row.Prob, 0, 1) * BarWidth * _scale;
        r.Fill.Size = new Vector2(Math.Max(w, (!row.Pending && row.Prob > 0) ? 2 * _scale : 0), 10 * _scale);
        r.Fill.Color = row.Best ? BarBest : BarFill;
        r.Pct.Text = row.Pending ? "…" : row.Banned ? "—" : (row.Prob * 100).ToString(row.Prob >= 0.995 ? "0" : row.Prob >= 0.1 ? "0.0" : "0.00") + "%";
        r.Pct.AddThemeColorOverride("font_color", row.Pending ? Muted : row.Best ? Gold : Cream);
        r.Delta.Visible = Detailed;
        r.Delta.Text = row.Pending ? "…" : row.Banned ? "ban" : "Δ" + row.DeltaLogit.ToString("0.00");
    }

    public void ClearRows()
    {
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _extraHeader.Visible = false;
        _footer.Visible = false;
        ResetSize();
    }
}
