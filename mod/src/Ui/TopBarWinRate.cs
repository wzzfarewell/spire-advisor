using System;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Ui;

/// <summary>
/// Displays the live AI win-rate estimate (<c>P(Win)</c>) directly inside the game's native top bar
/// (<see cref="NTopBar.RightContainer"/>) immediately to the left of the run timer (<see cref="NTopBar.Timer"/>).
/// Styled to match STS2's native top-bar typography (Kreon Bold numerals, dark-teal outline, subtle drop shadow)
/// using plain engine nodes only (no custom Godot Node subclasses). Toggled independently of the main HUD (F8).
/// </summary>
public sealed class TopBarWinRate : IDisposable
{
    private const string NodeName = "SpireAdvisorTopBarWinRate";

    // Exact native STS2 top_bar.tscn label colors & shadow/outline settings
    private static readonly Color TopBarOutline = new Color(0.0980392f, 0.160784f, 0.188235f, 1f);
    private static readonly Color TopBarShadow = new Color(0f, 0f, 0f, 0.12549f);
    private static readonly Color TopBarPrefixColor = new Color(0.95f, 0.91f, 0.82f, 0.96f);

    private NTopBar? _attachedBar;
    private MarginContainer? _root;
    private Label? _prefixLabel;
    private Label? _valueLabel;

    private double? _pwin;
    private double? _renderedPwin = double.NaN;
    private bool? _renderedZh;
    private bool _enabled;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled != value)
            {
                _enabled = value;
                if (!_enabled && _root != null && GodotObject.IsInstanceValid(_root))
                {
                    _root.Visible = false;
                }
            }
        }
    }

    public TopBarWinRate(bool enabled)
    {
        _enabled = enabled;
    }

    /// <summary>Updates the displayed win probability (<c>null</c> renders a neutral placeholder <c>--%</c>).</summary>
    public void SetWinRate(double? pwin)
    {
        double? clamped = pwin.HasValue && double.IsFinite(pwin.Value)
            ? Math.Clamp(pwin.Value, 0.0, 1.0)
            : null;
        _pwin = clamped;
        RefreshLabelsIfAttached();
    }

    /// <summary>
    /// Ensures the node is attached to the active run's <see cref="NTopBar"/> immediately to the left of
    /// <see cref="NTopBar.Timer"/>, and keeps visibility &amp; text synchronized. Safe to call every frame.
    /// </summary>
    public void Sync(bool inSoloRun)
    {
        try
        {
            NTopBar? topBar = inSoloRun ? NRun.Instance?.GlobalUi?.TopBar : null;
            if (topBar == null || !GodotObject.IsInstanceValid(topBar))
            {
                if (_root != null && GodotObject.IsInstanceValid(_root))
                {
                    _root.Visible = false;
                }
                if (topBar == null)
                {
                    _attachedBar = null;
                    _root = null;
                    _prefixLabel = null;
                    _valueLabel = null;
                    _renderedPwin = double.NaN;
                    _renderedZh = null;
                }
                return;
            }

            if (!_enabled)
            {
                if (_root != null && GodotObject.IsInstanceValid(_root))
                {
                    _root.Visible = false;
                }
                return;
            }

            if (_attachedBar != topBar || _root == null || !GodotObject.IsInstanceValid(_root))
            {
                Attach(topBar);
            }

            if (_root != null && GodotObject.IsInstanceValid(_root))
            {
                if (!_root.Visible)
                {
                    _root.Visible = true;
                }
                RefreshLabelsIfAttached();
            }
        }
        catch (Exception e)
        {
            Log.Warn("topbar win-rate sync failed: " + e.Message);
        }
    }

    private void Attach(NTopBar topBar)
    {
        _attachedBar = topBar;
        _root = null;
        _prefixLabel = null;
        _valueLabel = null;
        _renderedPwin = double.NaN;
        _renderedZh = null;

        Container? right = topBar.RightContainer;
        if (right == null || !GodotObject.IsInstanceValid(right) || right.GetChildCount() == 0)
        {
            return;
        }

        // Remove any stale instance left behind in this RightContainer.
        Node? existing = right.GetNodeOrNull(NodeName);
        if (existing != null && GodotObject.IsInstanceValid(existing))
        {
            right.RemoveChild(existing);
            existing.QueueFree();
        }

        Control? timer = topBar.Timer;
        Label? timerLabel = timer != null && GodotObject.IsInstanceValid(timer)
            ? timer.GetNodeOrNull<Label>("TimerLabel")
            : null;
        Font? numFont = timerLabel?.GetThemeFont("font") ?? Hud.BoldFont ?? Hud.BodyFont;
        Font? textFont = Hud.BoldFont ?? Hud.BodyFont ?? numFont;

        MarginContainer wrap = new MarginContainer
        {
            Name = NodeName,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(0, 80),
        };
        wrap.AddThemeConstantOverride("margin_left", 6);
        wrap.AddThemeConstantOverride("margin_right", 20);
        wrap.AddThemeConstantOverride("margin_top", 0);
        wrap.AddThemeConstantOverride("margin_bottom", 0);

        HBoxContainer row = new HBoxContainer
        {
            Name = "Row",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(0, 80),
        };
        row.AddThemeConstantOverride("separation", 6);
        wrap.AddChild(row);

        Label prefix = new Label
        {
            Name = "PrefixLabel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(0, 80),
        };
        ApplyTopBarStyle(prefix, textFont, fontSize: 24, outlineSize: 10, shadowX: 4, shadowY: 3, TopBarPrefixColor);
        row.AddChild(prefix);

        Label val = new Label
        {
            Name = "ValueLabel",
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            CustomMinimumSize = new Vector2(96, 80),
        };
        ApplyTopBarStyle(val, numFont, fontSize: 32, outlineSize: 12, shadowX: 5, shadowY: 4, Hud.Muted);
        row.AddChild(val);

        right.AddChild(wrap);
        if (timer != null && GodotObject.IsInstanceValid(timer) && timer.GetParent() == right)
        {
            right.MoveChild(wrap, timer.GetIndex());
        }
        else if (topBar.Map != null && GodotObject.IsInstanceValid(topBar.Map) && topBar.Map.GetParent() == right)
        {
            right.MoveChild(wrap, topBar.Map.GetIndex());
        }

        _root = wrap;
        _prefixLabel = prefix;
        _valueLabel = val;
        RefreshLabelsIfAttached();
    }

    private static void ApplyTopBarStyle(Label label, Font? font, int fontSize, int outlineSize, int shadowX, int shadowY, Color color)
    {
        if (font != null)
        {
            label.AddThemeFontOverride("font", font);
        }
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", TopBarOutline);
        label.AddThemeColorOverride("font_shadow_color", TopBarShadow);
        label.AddThemeConstantOverride("outline_size", outlineSize);
        label.AddThemeConstantOverride("shadow_offset_x", shadowX);
        label.AddThemeConstantOverride("shadow_offset_y", shadowY);
        label.AddThemeConstantOverride("shadow_outline_size", 0);
    }

    private void RefreshLabelsIfAttached()
    {
        if (_prefixLabel == null || _valueLabel == null
            || !GodotObject.IsInstanceValid(_prefixLabel)
            || !GodotObject.IsInstanceValid(_valueLabel))
        {
            return;
        }
        bool zh = Labels.Chinese;
        if (_renderedZh != zh)
        {
            _renderedZh = zh;
            _prefixLabel.Text = zh ? "胜率" : "Win";
        }
        bool samePwin = (_pwin.HasValue == _renderedPwin.HasValue)
            && (!_pwin.HasValue || (double.IsFinite(_renderedPwin!.Value) && Math.Abs(_pwin.Value - _renderedPwin.Value) < 1e-4));
        if (!samePwin)
        {
            _renderedPwin = _pwin;
            if (_pwin.HasValue)
            {
                _valueLabel.Text = (_pwin.Value * 100.0).ToString("0.0") + "%";
                _valueLabel.AddThemeColorOverride("font_color", Hud.WinColor(_pwin.Value));
            }
            else
            {
                _valueLabel.Text = "--%";
                _valueLabel.AddThemeColorOverride("font_color", Hud.Muted);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (_root != null && GodotObject.IsInstanceValid(_root))
            {
                _root.GetParent()?.RemoveChild(_root);
                _root.QueueFree();
            }
        }
        catch
        {
            // Never throw during shutdown.
        }
        _root = null;
        _prefixLabel = null;
        _valueLabel = null;
        _attachedBar = null;
    }
}
