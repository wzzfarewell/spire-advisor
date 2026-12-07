using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using SpireAdvisor.Decisions;
using SpireAdvisor.Net;

namespace SpireAdvisor.Ui;

public readonly struct ModelOption
{
    public readonly string Id;
    public readonly string File;
    public readonly string Character;
    public readonly bool Active;
    public readonly bool Failed;

    public ModelOption(string file, string character, bool active, bool failed, string? id = null)
    {
        Id = string.IsNullOrEmpty(id) ? file : id;
        File = file;
        Character = character;
        Active = active;
        Failed = failed;
    }
}

/// <summary>
/// In-game Settings overlay (Layer 95, toggled via HUD header button or F11, closed via Esc/F11).
/// Uses ONLY plain Godot engine nodes (no custom Node subclasses) styled identically to <see cref="Hud"/>.
/// Exposes every timing/delay parameter with slider + step buttons, speed presets, quick toggles,
/// live immediate application, debounced persistence to SpireAdvisor.config.json, and Reset Defaults.
/// </summary>
public sealed class SettingsPanel
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly Func<bool> _getAutoplayEnabled;
    private readonly Action<bool> _setAutoplayEnabled;
    private readonly ManagedServer? _server;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly ScrollContainer _scroll;
    private readonly Label _statusLabel;
    private readonly Label _modelInfoLabel;
    private readonly Label _modelWarnLabel;
    private readonly Label _modelEmptyLabel;
    private readonly VBoxContainer _modelListBox;
    private readonly List<Button> _modelBtns = new List<Button>();
    private readonly List<string> _modelTargets = new List<string>();
    private string _modelUiSig = "";
    private readonly StyleBoxFlat _modelAutoActiveStyle;
    private readonly StyleBoxFlat _modelManualActiveStyle;
    private readonly StyleBoxFlat _modelMismatchActiveStyle;
    private readonly StyleBoxFlat _modelIdleStyle;
    private readonly StyleBoxFlat _modelHoverStyle;
    private readonly StyleBoxFlat _modelFailedStyle;
    private readonly float _scale;

    private readonly List<Action> _refreshers = new List<Action>();
    private bool _suppressCallbacks;
    private bool _dragging;
    private Vector2 _dragOffset;
    private bool _positionedOnce;

    private bool _saveDirty;
    private double _saveDueMs;
    private double _savedToastUntilMs;
    private double _lastTickMs;

    private readonly Action _onEscPressed;
    private readonly Action _onEscReleased;
    private bool _escPressedBound;
    private bool _escReleasedBound;
    private bool _escBlocking;
    private double _escReleaseMinCleanupMs;
    private double _escReleaseCleanupAtMs;

    /// <summary>Invoked immediately whenever any setting changes so AutoPlay, Highlighter, and BackgroundGuard apply live.</summary>
    public Action? Changed;

    /// <summary>Invoked when the settings overlay closes so the advisor loop can immediately refresh UI highlights.</summary>
    public Action? Closed;

    /// <summary>Invoked when the user clicks "Auto" or a specific .pt model in Settings.</summary>
    public Action<string>? SelectModelRequested;

    /// <summary>Invoked when Settings opens or the user clicks Refresh to hot-scan models/.</summary>
    public Action? RefreshModelsRequested;

    public bool Visible => _layer.Visible;

    public SettingsPanel(
        Node parent,
        Config cfg,
        string configPath,
        float scale,
        Func<bool> getAutoplayEnabled,
        Action<bool> setAutoplayEnabled,
        ManagedServer? server = null)
    {
        _cfg = cfg;
        _configPath = configPath;
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        _getAutoplayEnabled = getAutoplayEnabled;
        _setAutoplayEnabled = setAutoplayEnabled;
        _server = server;
        _onEscPressed = () =>
        {
            if (Visible)
            {
                Hide(fromEsc: true);
            }
        };
        _onEscReleased = () =>
        {
            if (!Visible)
            {
                UnbindEscAll();
            }
        };

        bool zh = Labels.Chinese;

        _layer = new CanvasLayer { Layer = 95, Name = "SpireAdvisorSettings", Visible = false };
        parent.AddChild(_layer);

        _panel = new PanelContainer
        {
            Name = "SettingsPanel",
            MouseFilter = Control.MouseFilterEnum.Stop,
            FocusMode = Control.FocusModeEnum.All,
        };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.050f, 0.062f, 0.082f, 0.95f),
            BorderColor = new Color(Hud.Gold, 0.92f),
            ShadowColor = new Color(0f, 0f, 0f, 0.65f),
            ShadowSize = (int)(16 * _scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * _scale)));
        box.SetCornerRadiusAll((int)(12 * _scale));
        box.SetContentMarginAll(14 * _scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer root = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.AddThemeConstantOverride("separation", (int)(8 * _scale));
        _panel.AddChild(root);

        // ---- Header (draggable handle) ----
        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", (int)(8 * _scale));
        root.AddChild(head);

        MakeLabel(head, zh ? "⚙ SpireAdvisor 设置与时长调节" : "⚙ SpireAdvisor Settings & Timings", 17, Hud.Gold, bold: true);
        Control headSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddChild(headSpacer);
        MakeLabel(head, $"{cfg.SettingsKey} / Esc", 12, Hud.GoldDim);
        Button closeX = MakeButton(head, "✕", 13, new Color(Hud.Gold, 0.10f), new Color(Hud.Gold, 0.45f), Hud.Cream);
        closeX.CustomMinimumSize = new Vector2(28 * _scale, 24 * _scale);
        closeX.Pressed += Hide;

        AddSeparator(root);

        // ---- Speed Presets Bar ----
        HBoxContainer presetRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        presetRow.AddThemeConstantOverride("separation", (int)(6 * _scale));
        root.AddChild(presetRow);

        Label presetTitle = MakeLabel(presetRow, zh ? "节奏预设:" : "Presets:", 13, Hud.Gold, bold: true);
        presetTitle.CustomMinimumSize = new Vector2(76 * _scale, 0);

        AddPresetButton(presetRow, zh ? "极速" : "Fast",
            combat: 280, endTurn: 350, cardSel: 450, map: 900, macro: 700, shopOpen: 450, autoProc: 250, gameOver: 2500, menuStart: 1500);
        AddPresetButton(presetRow, zh ? "标准 (默认)" : "Standard",
            combat: 650, endTurn: 800, cardSel: 900, map: 1500, macro: 1500, shopOpen: 800, autoProc: 500, gameOver: 4000, menuStart: 2500);
        AddPresetButton(presetRow, zh ? "舒适观赏" : "Watchable",
            combat: 1000, endTurn: 1200, cardSel: 1400, map: 2400, macro: 2200, shopOpen: 1100, autoProc: 750, gameOver: 5000, menuStart: 3000);
        AddPresetButton(presetRow, zh ? "慢速解说" : "Slow",
            combat: 1500, endTurn: 1800, cardSel: 2000, map: 3500, macro: 3200, shopOpen: 1500, autoProc: 1000, gameOver: 6500, menuStart: 4000);

        // ---- Scrollable Settings Body (prevents overflow on 720p / scaled HUDs) ----
        _scroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        root.AddChild(_scroll);

        VBoxContainer body = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        body.AddThemeConstantOverride("separation", (int)(6 * _scale));
        _scroll.AddChild(body);

        // ---- Section 0: Model Selection (Auto / Manual) ----
        _modelAutoActiveStyle = MakeStyle(new Color(Hud.Good, 0.20f), new Color(Hud.Good, 0.82f), 6, 8, 4);
        _modelManualActiveStyle = MakeStyle(new Color(Hud.Gold, 0.22f), new Color(Hud.Gold, 0.90f), 6, 8, 4);
        _modelMismatchActiveStyle = MakeStyle(new Color(Hud.Bad, 0.20f), new Color(Hud.Bad, 0.85f), 6, 8, 4);
        _modelIdleStyle = MakeStyle(new Color(1f, 1f, 1f, 0.05f), new Color(Hud.GoldDim, 0.40f), 6, 8, 4);
        _modelHoverStyle = MakeStyle(new Color(Hud.Gold, 0.16f), new Color(Hud.Gold, 0.78f), 6, 8, 4);
        _modelFailedStyle = MakeStyle(new Color(Hud.Bad, 0.10f), new Color(Hud.Bad, 0.45f), 6, 8, 4);

        AddSectionHeader(body, zh ? "模型选择（自动按角色 / 手动指定）" : "Model Selection (Auto / Manual)");

        HBoxContainer modelHeadRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        modelHeadRow.AddThemeConstantOverride("separation", (int)(6 * _scale));
        body.AddChild(modelHeadRow);

        _modelInfoLabel = MakeLabel(modelHeadRow, zh ? "当前模型: 读取中…" : "Active model: loading…", 12, Hud.Cream);
        _modelInfoLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _modelInfoLabel.ClipText = true;
        _modelInfoLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        Button refreshModelsBtn = MakeButton(modelHeadRow, zh ? "🔄 刷新列表" : "🔄 Refresh", 12, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.60f), Hud.Cream);
        refreshModelsBtn.Pressed += () => RefreshModelsRequested?.Invoke();

        _modelWarnLabel = MakeLabel(body, "", 12, Hud.Mid, bold: true);
        _modelWarnLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _modelWarnLabel.Visible = false;

        _modelListBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _modelListBox.AddThemeConstantOverride("separation", (int)(4 * _scale));
        body.AddChild(_modelListBox);

        _modelEmptyLabel = MakeLabel(body, zh ? "模型目录暂无 .pt 文件，请放入权重后点击「刷新列表」" : "No .pt files found; add weights and click Refresh", 12, Hud.Muted);
        _modelEmptyLabel.Visible = false;

        // ---- Section 1: Quick Toggles ----
        AddSectionHeader(body, zh ? "功能开关" : "Feature Toggles");
        HBoxContainer toggleRow1 = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        toggleRow1.AddThemeConstantOverride("separation", (int)(8 * _scale));
        body.AddChild(toggleRow1);

        AddTogglePill(toggleRow1, zh ? $"自动爬塔 ({cfg.AutoplayKey})" : $"Auto-Play ({cfg.AutoplayKey})",
            _getAutoplayEnabled,
            v => { _setAutoplayEnabled(v); Changed?.Invoke(); });

        AddTogglePill(toggleRow1, zh ? $"画面高亮 ({cfg.HighlightKey})" : $"Highlights ({cfg.HighlightKey})",
            () => _cfg.HighlightEnabled,
            v => { _cfg.HighlightEnabled = v; NotifyChanged(immediateSave: true); });

        AddTogglePill(toggleRow1, zh ? $"单步辅助 ({cfg.AssistKey})" : $"Assist ({cfg.AssistKey})",
            () => _cfg.AssistClickEnabled,
            v => { _cfg.AssistClickEnabled = v; NotifyChanged(immediateSave: true); });

        HBoxContainer toggleRow2 = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        toggleRow2.AddThemeConstantOverride("separation", (int)(8 * _scale));
        body.AddChild(toggleRow2);

        AddTogglePill(toggleRow2, zh ? "结算后自动开新局" : "Auto-Restart After Run",
            () => _cfg.AutoplayAutoRestart,
            v => { _cfg.AutoplayAutoRestart = v; NotifyChanged(immediateSave: true); });

        AddTogglePill(toggleRow2, zh ? "自动运行时后台保活" : "Background Keep-Alive",
            () => _cfg.BackgroundKeepAlive,
            v => { _cfg.BackgroundKeepAlive = v; NotifyChanged(immediateSave: true); });

        AddTogglePill(toggleRow2, zh ? "顶栏实时胜率" : "Top-Bar Win Rate",
            () => _cfg.ShowTopbarWinrate,
            v => { _cfg.ShowTopbarWinrate = v; NotifyChanged(immediateSave: true); });

        if (_server != null)
        {
            HBoxContainer srvRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            srvRow.AddThemeConstantOverride("separation", (int)(6 * _scale));
            body.AddChild(srvRow);

            AddTogglePill(srvRow, zh ? "自动启停本地服务" : "Auto Server",
                () => _cfg.AutoManageServer,
                v =>
                {
                    _cfg.AutoManageServer = v;
                    _server.ApplyAutoManageSetting(v);
                    NotifyChanged(immediateSave: true);
                });

            Button openModels = MakeButton(srvRow, zh ? "📂 模型目录" : "📂 Models", 12, new Color(Hud.Gold, 0.12f), new Color(Hud.Gold, 0.55f), Hud.Gold);
            openModels.Pressed += _server.OpenModelsFolder;

            Button restartSrv = MakeButton(srvRow, zh ? "🔄 重启服务" : "🔄 Restart", 12, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.60f), Hud.Cream);
            restartSrv.Pressed += _server.RequestRestart;

            Button dlModels = MakeButton(srvRow, zh ? "🌐 下载权重" : "🌐 Weights", 12, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.60f), Hud.Cream);
            dlModels.Pressed += _server.OpenDownloadPage;
        }

        // Auto-restart target character & ascension (default: follow last played run)
        HBoxContainer restartRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        restartRow.AddThemeConstantOverride("separation", (int)(8 * _scale));
        body.AddChild(restartRow);

        (string Id, string Zh, string En)[] charOpts =
        {
            ("AUTO", "跟随上局", "Follow Last"),
            ("IRONCLAD", "铁甲战士", "Ironclad"),
            ("SILENT", "静默猎手", "Silent"),
            ("DEFECT", "故障机器人", "Defect"),
            ("FOOL", "愚者", "Fool"),
            ("REGENT", "储君", "Regent"),
            ("NECROBINDER", "亡灵契约师", "Necrobinder"),
        };
        AddCycleSelector(restartRow, zh ? "重开角色:" : "Restart Char:", charOpts.Length,
            () =>
            {
                string cur = (_cfg.AutoplayCharacter ?? "AUTO").Trim().ToUpperInvariant();
                for (int i = 0; i < charOpts.Length; i++)
                {
                    if (string.Equals(charOpts[i].Id, cur, StringComparison.OrdinalIgnoreCase)) return i;
                }
                return 0;
            },
            idx =>
            {
                _cfg.AutoplayCharacter = charOpts[idx].Id;
                NotifyChanged(immediateSave: true);
            },
            idx => zh ? charOpts[idx].Zh : charOpts[idx].En);

        AddCycleSelector(restartRow, zh ? "重开进阶:" : "Ascension:", 12,
            () => Math.Clamp(_cfg.AutoplayAscension, -1, 10) + 1,
            idx =>
            {
                _cfg.AutoplayAscension = idx - 1;
                NotifyChanged(immediateSave: true);
            },
            idx => idx == 0 ? (zh ? "跟随上局" : "Follow Last") : $"A{idx - 1}");

        // ---- Section 2: Combat & Action Delays ----
        AddSectionHeader(body, zh ? "战斗与操作时长（毫秒 / 秒）" : "Combat & Action Delays (ms / s)");

        AddTimerRow(body,
            zh ? "战斗出牌 / 用药间隔" : "Combat Card / Potion",
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCombatCardMs,
            v => _cfg.AutoplayDelayCombatCardMs = v);

        AddTimerRow(body,
            zh ? "战斗结束回合延迟" : "Combat End Turn",
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCombatEndTurnMs,
            v => _cfg.AutoplayDelayCombatEndTurnMs = v);

        AddTimerRow(body,
            zh ? "选牌界面每步延迟" : "Card Select Pick",
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayCardSelectMs,
            v => _cfg.AutoplayDelayCardSelectMs = v);

        AddTimerRow(body,
            zh ? "选地图路线延迟" : "Map Node Travel",
            50, 10000, 30000, 100,
            () => _cfg.AutoplayDelayMapMs,
            v => _cfg.AutoplayDelayMapMs = v);

        AddTimerRow(body,
            zh ? "商店 / 事件 / 火堆 / 奖励延迟" : "Shop / Event / Rest / Reward",
            50, 10000, 30000, 100,
            () => _cfg.AutoplayDelayMacroMs,
            v => _cfg.AutoplayDelayMacroMs = v);

        AddTimerRow(body,
            zh ? "打开商店货架等待" : "Shop Inventory Open Wait",
            100, 5000, 15000, 50,
            () => _cfg.AutoplayDelayShopOpenMs,
            v => _cfg.AutoplayDelayShopOpenMs = v);

        AddTimerRow(body,
            zh ? "自动推进 / 拾金币延迟" : "Auto-Proceed & Gold",
            50, 5000, 15000, 50,
            () => _cfg.AutoplayDelayAutoProceedMs,
            v => _cfg.AutoplayDelayAutoProceedMs = v);

        // ---- Section 3: Flow, Scan & Safety Timers ----
        AddSectionHeader(body, zh ? "结算、扫描与保护时长" : "Flow, Scan & Protection Timers");

        AddTimerRow(body,
            zh ? "结算界面停留时长" : "Game Over Summary Pause",
            500, 20000, 30000, 250,
            () => _cfg.AutoplayDelayGameOverMs,
            v => _cfg.AutoplayDelayGameOverMs = v);

        AddTimerRow(body,
            zh ? "主菜单自动开局等待" : "Main Menu Auto-Start Wait",
            500, 15000, 30000, 250,
            () => _cfg.AutoplayDelayMenuStartMs,
            v => _cfg.AutoplayDelayMenuStartMs = v);

        AddTimerRow(body,
            zh ? "决策画面扫描间隔" : "Decision Scan Interval",
            30, 1000, 2000, 10,
            () => _cfg.ScanIntervalMs,
            v => _cfg.ScanIntervalMs = v);

        AddTimerRow(body,
            zh ? "防悬浮窗遮挡延迟 (0=关)" : "Hover Tooltip Clear (0=Off)",
            0, 5000, 10000, 100,
            () => _cfg.AutoplayHoverClearMs,
            v => _cfg.AutoplayHoverClearMs = v,
            zeroLabel: zh ? "关闭" : "Off");

        AddTimerRow(body,
            zh ? "防连点冷却时长" : "Anti-Double-Click Guard",
            500, 10000, 15000, 250,
            () => _cfg.AutoplayDoubleClickGuardMs,
            v => _cfg.AutoplayDoubleClickGuardMs = v);

        // ---- Footer ----
        AddSeparator(root);
        HBoxContainer foot = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        foot.AddThemeConstantOverride("separation", (int)(8 * _scale));
        root.AddChild(foot);

        _statusLabel = MakeLabel(foot, DefaultStatusText(), 12, Hud.Muted);
        _statusLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

        Button resetBtn = MakeButton(foot, zh ? "恢复默认" : "Reset Defaults", 13, new Color(Hud.Bad, 0.14f), new Color(Hud.Bad, 0.55f), Hud.Cream);
        resetBtn.Pressed += ResetDefaults;

        Button closeBtn = MakeButton(foot, zh ? "关闭" : "Close", 13, new Color(Hud.Gold, 0.18f), new Color(Hud.Gold, 0.80f), Hud.Gold);
        closeBtn.CustomMinimumSize = new Vector2(76 * _scale, 0);
        closeBtn.Pressed += Hide;

        _panel.GuiInput += OnGuiInput;
        RefreshFromConfig();
    }

    private static string DefaultStatusText() =>
        Labels.Chinese ? "拖动面板顶部可移动 · 所有修改实时生效并自动保存" : "Drag panel to move · Changes apply live & auto-save";

    public void Toggle()
    {
        if (Visible) Hide();
        else Show();
    }

    public void Show()
    {
        RefreshFromConfig();
        RefreshModelsRequested?.Invoke();
        FitToViewport();
        _layer.Visible = true;
        BindEsc();
        _panel.GrabFocus();
    }

    public void SetModelState(
        IReadOnlyList<ModelOption> models,
        string selectionMode,
        string selectedModel,
        string activeModelFile,
        string activeModelChar,
        string runChar,
        bool switching,
        string? warningText,
        bool warningSevere)
    {
        bool zh = Labels.Chinese;
        bool isAuto = !string.Equals(selectionMode, "manual", StringComparison.OrdinalIgnoreCase);

        if (switching)
        {
            _modelInfoLabel.Text = zh ? "⏳ 正在切换并加载模型，请稍候…" : "⏳ Switching & loading model…";
            _modelInfoLabel.AddThemeColorOverride("font_color", Hud.Mid);
        }
        else if (!string.IsNullOrEmpty(activeModelFile))
        {
            string charTag = string.IsNullOrEmpty(activeModelChar)
                ? (zh ? "未识别角色" : "Unknown role")
                : Labels.CharacterName(activeModelChar);
            string modeTag = isAuto ? (zh ? "自动匹配" : "Auto") : (zh ? "手动固定" : "Manual");
            _modelInfoLabel.Text = zh
                ? $"当前: {activeModelFile} [{charTag}] · {modeTag}"
                : $"Active: {activeModelFile} [{charTag}] · {modeTag}";
            _modelInfoLabel.AddThemeColorOverride("font_color", isAuto ? Hud.Good : Hud.Gold);
        }
        else
        {
            _modelInfoLabel.Text = zh ? "当前: 未连接推理服务" : "Active: server not connected";
            _modelInfoLabel.AddThemeColorOverride("font_color", Hud.Muted);
        }

        bool hasWarn = !string.IsNullOrEmpty(warningText);
        _modelWarnLabel.Visible = hasWarn;
        if (hasWarn)
        {
            _modelWarnLabel.Text = warningText!;
            _modelWarnLabel.AddThemeColorOverride("font_color", warningSevere ? Hud.Bad : Hud.Mid);
        }

        System.Text.StringBuilder sig = new System.Text.StringBuilder(256);
        sig.Append(isAuto ? 'A' : 'M').Append('|').Append(selectedModel).Append('|').Append(activeModelFile).Append('|').Append(runChar).Append('|').Append(switching ? '1' : '0');
        for (int i = 0; i < models.Count; i++)
        {
            sig.Append('|').Append(models[i].Id).Append(':').Append(models[i].File).Append(':').Append(models[i].Character).Append(':').Append(models[i].Active ? '1' : '0').Append(models[i].Failed ? 'F' : 'O');
        }
        string sigStr = sig.ToString();
        if (sigStr == _modelUiSig)
        {
            return;
        }
        _modelUiSig = sigStr;

        int totalRows = 1 + models.Count;
        while (_modelBtns.Count < totalRows)
        {
            int idx = _modelBtns.Count;
            Button b = MakeButton(_modelListBox, "", 12, new Color(1f, 1f, 1f, 0.05f), new Color(Hud.GoldDim, 0.40f), Hud.Cream);
            b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            b.Alignment = HorizontalAlignment.Left;
            b.ClipText = true;
            b.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            b.Pressed += () =>
            {
                if (_suppressCallbacks || idx < 0 || idx >= _modelTargets.Count) return;
                string target = _modelTargets[idx];
                _cfg.SelectedModel = target;
                NotifyChanged(immediateSave: true);
                SelectModelRequested?.Invoke(target);
            };
            _modelBtns.Add(b);
        }
        _modelTargets.Clear();

        // Row 0: Auto mode
        Button autoBtn = _modelBtns[0];
        autoBtn.Visible = true;
        autoBtn.Disabled = switching;
        _modelTargets.Add("auto");
        autoBtn.Text = isAuto
            ? (zh ? "★ 自动按角色匹配 (Auto)  ● 当前启用" : "★ Auto-Match by Character (Auto)  ● Active")
            : (zh ? "☆ 切换回自动按角色匹配 (Auto)" : "☆ Switch to Auto-Match by Character (Auto)");
        autoBtn.AddThemeColorOverride("font_color", isAuto ? Hud.Good : Hud.Cream);
        autoBtn.AddThemeStyleboxOverride("normal", isAuto ? _modelAutoActiveStyle : _modelIdleStyle);
        autoBtn.AddThemeStyleboxOverride("hover", _modelHoverStyle);
        autoBtn.AddThemeStyleboxOverride("pressed", _modelHoverStyle);

        // Rows 1..N: Individual .pt checkpoints
        for (int i = 0; i < models.Count; i++)
        {
            ModelOption m = models[i];
            Button btn = _modelBtns[i + 1];
            btn.Visible = true;
            btn.Disabled = switching;
            _modelTargets.Add(m.Id);

            bool isPinnedHere = !isAuto && (string.Equals(selectedModel, m.Id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(selectedModel, m.File, StringComparison.OrdinalIgnoreCase));
            bool isMismatchActive = m.Active && !string.IsNullOrEmpty(runChar) && !string.IsNullOrEmpty(m.Character)
                && !string.Equals(runChar, m.Character, StringComparison.OrdinalIgnoreCase);

            string roleTag = string.IsNullOrEmpty(m.Character)
                ? (zh ? "[未识别]" : "[?]")
                : "[" + Labels.CharacterName(m.Character) + "]";
            string prefix = m.Active ? "▶ " : "   ";
            string suffix = m.Failed
                ? (zh ? "  [加载失败]" : "  [Failed]")
                : isPinnedHere
                    ? (zh ? "  [已手动固定]" : "  [Pinned]")
                    : m.Active
                        ? (zh ? "  [当前运行]" : "  [Active]")
                        : "";
            string displayName = string.Equals(m.Id, m.File, StringComparison.Ordinal) ? m.File : m.Id;
            btn.Text = $"{prefix}{roleTag} {displayName}{suffix}";

            if (m.Failed)
            {
                btn.AddThemeColorOverride("font_color", Hud.Bad);
                btn.AddThemeStyleboxOverride("normal", _modelFailedStyle);
            }
            else if (isMismatchActive)
            {
                btn.AddThemeColorOverride("font_color", Hud.Bad);
                btn.AddThemeStyleboxOverride("normal", _modelMismatchActiveStyle);
            }
            else if (isPinnedHere)
            {
                btn.AddThemeColorOverride("font_color", Hud.Gold);
                btn.AddThemeStyleboxOverride("normal", _modelManualActiveStyle);
            }
            else if (m.Active)
            {
                btn.AddThemeColorOverride("font_color", Hud.Good);
                btn.AddThemeStyleboxOverride("normal", _modelAutoActiveStyle);
            }
            else
            {
                btn.AddThemeColorOverride("font_color", Hud.Cream);
                btn.AddThemeStyleboxOverride("normal", _modelIdleStyle);
            }
            btn.AddThemeStyleboxOverride("hover", _modelHoverStyle);
            btn.AddThemeStyleboxOverride("pressed", _modelHoverStyle);
        }

        for (int i = totalRows; i < _modelBtns.Count; i++)
        {
            _modelBtns[i].Visible = false;
        }
        _modelEmptyLabel.Visible = models.Count == 0;
    }

    public void Hide() => Hide(fromEsc: false);

    private void Hide(bool fromEsc)
    {
        bool wasVisible = _layer.Visible;
        FlushSaveNow();
        _layer.Visible = false;
        _dragging = false;
        if (_panel.HasFocus())
        {
            _panel.ReleaseFocus();
        }
        UnbindEscPressed();
        if (fromEsc)
        {
            // Keep one-shot released handler and blocking screen bound until Esc key-up
            // so releasing Esc never opens STS2's Pause Menu. _layer is a CanvasLayer (not CanvasItem),
            // so NHotkeyManager.CanFire(_layer, _layer) still returns true while _layer.Visible == false.
            double now = _lastTickMs > 0 ? _lastTickMs : Time.GetTicksMsec();
            _escReleaseMinCleanupMs = now + 250;
            _escReleaseCleanupAtMs = now + 1500;
        }
        else
        {
            UnbindEscAll();
        }
        if (wasVisible)
        {
            Closed?.Invoke();
        }
    }

    private void BindEsc()
    {
        NHotkeyManager? hm = NHotkeyManager.Instance;
        if (hm == null)
        {
            return;
        }
        _escReleaseMinCleanupMs = 0;
        _escReleaseCleanupAtMs = 0;
        // Re-add _layer at the top of _blockingScreens so SettingsPanel beats any modal/capstone underneath.
        hm.RemoveBlockingScreen(_layer);
        hm.AddBlockingScreen(_layer);
        _escBlocking = true;
        if (_escPressedBound)
        {
            hm.RemoveHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
        }
        hm.PushHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
        _escPressedBound = true;
        if (_escReleasedBound)
        {
            hm.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        }
        hm.PushHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        _escReleasedBound = true;
    }

    private void UnbindEscPressed()
    {
        if (!_escPressedBound)
        {
            return;
        }
        _escPressedBound = false;
        NHotkeyManager.Instance?.RemoveHotkeyPressedBinding(MegaInput.pauseAndBack, _layer, _onEscPressed);
    }

    private void UnbindEscAll()
    {
        _escReleaseMinCleanupMs = 0;
        _escReleaseCleanupAtMs = 0;
        UnbindEscPressed();
        if (_escReleasedBound)
        {
            _escReleasedBound = false;
            NHotkeyManager.Instance?.RemoveHotkeyReleasedBinding(MegaInput.pauseAndBack, _layer, _onEscReleased);
        }
        if (_escBlocking)
        {
            _escBlocking = false;
            NHotkeyManager.Instance?.RemoveBlockingScreen(_layer);
        }
    }

    public void RefreshFromConfig()
    {
        _suppressCallbacks = true;
        try
        {
            foreach (Action refresh in _refreshers)
            {
                refresh();
            }
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    public void Tick(double nowMs)
    {
        _lastTickMs = nowMs;
        if ((_escReleasedBound || _escBlocking) && !Visible && _escReleaseCleanupAtMs > 0
            && (nowMs >= _escReleaseCleanupAtMs || (nowMs >= _escReleaseMinCleanupMs && !Input.IsKeyPressed(Key.Escape))))
        {
            UnbindEscAll();
        }
        if (_saveDirty && nowMs >= _saveDueMs)
        {
            FlushSaveNow();
        }
        if (_savedToastUntilMs > 0 && nowMs >= _savedToastUntilMs)
        {
            _savedToastUntilMs = 0;
            _statusLabel.Text = DefaultStatusText();
            _statusLabel.AddThemeColorOverride("font_color", Hud.Muted);
        }
    }

    private void FitToViewport()
    {
        Vector2 vp = _panel.GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            vp = new Vector2(1920, 1080);
        }
        float panelW = Math.Clamp(640f * _scale, 460f, Math.Max(460f, vp.X - 32f));
        float scrollH = Math.Clamp(vp.Y * 0.80f - 170f * _scale, 240f, 650f * _scale);
        _panel.CustomMinimumSize = new Vector2(panelW, 0);
        _scroll.CustomMinimumSize = new Vector2(panelW - 32f * _scale, scrollH);
        _panel.ResetSize();

        Vector2 size = _panel.Size;
        if (size.X < panelW) size.X = panelW;
        if (!_positionedOnce)
        {
            _positionedOnce = true;
            _panel.Position = new Vector2(
                Math.Max(16f, (vp.X - size.X) * 0.5f),
                Math.Max(16f, (vp.Y - size.Y) * 0.5f));
        }
        else
        {
            Vector2 p = _panel.Position;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 60));
            _panel.Position = p;
        }
    }

    private void AddPresetButton(
        Control parent,
        string label,
        int combat,
        int endTurn,
        int cardSel,
        int map,
        int macro,
        int shopOpen,
        int autoProc,
        int gameOver,
        int menuStart)
    {
        Button b = MakeButton(parent, label, 12, new Color(Hud.Gold, 0.10f), new Color(Hud.Gold, 0.45f), Hud.Cream);
        b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        b.Pressed += () =>
        {
            _cfg.AutoplayDelayCombatCardMs = combat;
            _cfg.AutoplayDelayCombatEndTurnMs = endTurn;
            _cfg.AutoplayDelayCardSelectMs = cardSel;
            _cfg.AutoplayDelayMapMs = map;
            _cfg.AutoplayDelayMacroMs = macro;
            _cfg.AutoplayDelayShopOpenMs = shopOpen;
            _cfg.AutoplayDelayAutoProceedMs = autoProc;
            _cfg.AutoplayDelayGameOverMs = gameOver;
            _cfg.AutoplayDelayMenuStartMs = menuStart;
            _cfg.ClampTimings();
            RefreshFromConfig();
            NotifyChanged(immediateSave: true);
        };
    }

    private void AddTogglePill(Control parent, string label, Func<bool> getter, Action<bool> setter)
    {
        Button b = MakeButton(parent, label, 12, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.Gold, 0.35f), Hud.Cream);
        b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

        StyleBoxFlat onNormal = MakeStyle(new Color(Hud.Good, 0.20f), new Color(Hud.Good, 0.80f), 6, 8, 4);
        StyleBoxFlat onHover = MakeStyle(new Color(Hud.Good, 0.30f), Hud.Good, 6, 8, 4);
        StyleBoxFlat offNormal = MakeStyle(new Color(1f, 1f, 1f, 0.05f), new Color(Hud.GoldDim, 0.45f), 6, 8, 4);
        StyleBoxFlat offHover = MakeStyle(new Color(1f, 1f, 1f, 0.12f), new Color(Hud.Gold, 0.70f), 6, 8, 4);

        void Sync()
        {
            bool on = getter();
            string state = Labels.Chinese ? (on ? "● 开" : "○ 关") : (on ? "● ON" : "○ OFF");
            b.Text = $"{label}  {state}";
            b.AddThemeColorOverride("font_color", on ? Hud.Good : Hud.Muted);
            b.AddThemeColorOverride("font_hover_color", on ? Hud.Good : Hud.Cream);
            b.AddThemeStyleboxOverride("normal", on ? onNormal : offNormal);
            b.AddThemeStyleboxOverride("hover", on ? onHover : offHover);
            b.AddThemeStyleboxOverride("pressed", on ? onHover : offHover);
        }

        b.Pressed += () =>
        {
            if (_suppressCallbacks) return;
            setter(!getter());
            Sync();
        };
        _refreshers.Add(Sync);
    }

    private void AddCycleSelector(
        Control parent,
        string label,
        int count,
        Func<int> getIndex,
        Action<int> setIndex,
        Func<int, string> formatIndex)
    {
        HBoxContainer wrap = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        wrap.AddThemeConstantOverride("separation", (int)(4 * _scale));
        parent.AddChild(wrap);

        Label title = MakeLabel(wrap, label, 12, Hud.Muted);
        title.CustomMinimumSize = new Vector2(68 * _scale, 0);

        Button prev = MakeButton(wrap, "◀", 11, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.55f), Hud.Cream);
        prev.CustomMinimumSize = new Vector2(24 * _scale, 24 * _scale);

        Button valBtn = MakeButton(wrap, "", 12, new Color(Hud.Gold, 0.12f), new Color(Hud.Gold, 0.50f), Hud.Gold);
        valBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

        Button next = MakeButton(wrap, "▶", 11, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.55f), Hud.Cream);
        next.CustomMinimumSize = new Vector2(24 * _scale, 24 * _scale);

        void Sync()
        {
            int idx = ((getIndex() % count) + count) % count;
            valBtn.Text = formatIndex(idx);
            valBtn.AddThemeColorOverride("font_color", idx == 0 ? Hud.Good : Hud.Gold);
        }

        void Step(int delta)
        {
            if (_suppressCallbacks) return;
            int idx = (((getIndex() + delta) % count) + count) % count;
            setIndex(idx);
            Sync();
        }

        prev.Pressed += () => Step(-1);
        next.Pressed += () => Step(1);
        valBtn.Pressed += () => Step(1);
        _refreshers.Add(Sync);
    }

    private void AddTimerRow(
        Control parent,
        string label,
        int minMs,
        int sliderMaxMs,
        int hardMaxMs,
        int stepMs,
        Func<int> getter,
        Action<int> setter,
        string? zeroLabel = null)
    {
        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", (int)(6 * _scale));
        parent.AddChild(row);

        Label name = MakeLabel(row, label, 13, Hud.Cream);
        name.CustomMinimumSize = new Vector2(215 * _scale, 0);
        name.ClipText = true;
        name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        Button minus = MakeButton(row, "−", 13, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.55f), Hud.Cream);
        minus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        HSlider slider = new HSlider
        {
            MinValue = minMs,
            MaxValue = sliderMaxMs,
            Step = stepMs,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        StyleBoxFlat track = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.14f) };
        track.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        track.ContentMarginTop = 3 * _scale;
        track.ContentMarginBottom = 3 * _scale;
        StyleBoxFlat fill = new StyleBoxFlat { BgColor = new Color(Hud.Gold, 0.85f) };
        fill.SetCornerRadiusAll(Math.Max(2, (int)(3 * _scale)));
        fill.ContentMarginTop = 3 * _scale;
        fill.ContentMarginBottom = 3 * _scale;
        slider.AddThemeStyleboxOverride("slider", track);
        slider.AddThemeStyleboxOverride("grabber_area", fill);
        slider.AddThemeStyleboxOverride("grabber_area_highlight", fill);
        row.AddChild(slider);

        Button plus = MakeButton(row, "+", 13, new Color(1f, 1f, 1f, 0.06f), new Color(Hud.GoldDim, 0.55f), Hud.Cream);
        plus.CustomMinimumSize = new Vector2(26 * _scale, 24 * _scale);

        Label valLbl = MakeLabel(row, "", 13, Hud.Gold);
        valLbl.CustomMinimumSize = new Vector2(106 * _scale, 0);
        valLbl.HorizontalAlignment = HorizontalAlignment.Right;

        void UpdateVisual(int v)
        {
            if (v > slider.MaxValue)
            {
                slider.MaxValue = Math.Min(hardMaxMs, v);
            }
            slider.Value = v;
            valLbl.Text = FormatMs(v, zeroLabel);
            valLbl.AddThemeColorOverride("font_color", v == 0 && zeroLabel != null ? Hud.Muted : Hud.Gold);
        }

        void Apply(int next, bool immediateSave)
        {
            int clamped = Math.Clamp(next, minMs, hardMaxMs);
            setter(clamped);
            _suppressCallbacks = true;
            try
            {
                UpdateVisual(clamped);
            }
            finally
            {
                _suppressCallbacks = false;
            }
            NotifyChanged(immediateSave);
        }

        slider.ValueChanged += (double raw) =>
        {
            if (_suppressCallbacks) return;
            Apply((int)Math.Round(raw), immediateSave: false);
        };
        slider.DragEnded += (bool changed) =>
        {
            if (changed)
            {
                FlushSaveNow();
            }
        };
        minus.Pressed += () => Apply(getter() - stepMs, immediateSave: true);
        plus.Pressed += () => Apply(getter() + stepMs, immediateSave: true);

        _refreshers.Add(() =>
        {
            int v = Math.Clamp(getter(), minMs, hardMaxMs);
            slider.MaxValue = Math.Max(sliderMaxMs, v);
            UpdateVisual(v);
        });
    }

    private static string FormatMs(int ms, string? zeroLabel)
    {
        if (ms == 0 && zeroLabel != null)
        {
            return zeroLabel;
        }
        if (ms >= 1000)
        {
            double sec = ms / 1000.0;
            return $"{ms} ms ({sec:0.##}s)";
        }
        return $"{ms} ms";
    }

    private void ResetDefaults()
    {
        _cfg.ResetSettingsToDefaults();
        RefreshFromConfig();
        NotifyChanged(immediateSave: true);
        SelectModelRequested?.Invoke(_cfg.SelectedModel);
        _statusLabel.Text = Labels.Chinese ? "✓ 已恢复默认设置并保存" : "✓ Defaults restored & saved";
        _statusLabel.AddThemeColorOverride("font_color", Hud.Good);
        _savedToastUntilMs = _lastTickMs + 2400;
    }

    private void NotifyChanged(bool immediateSave)
    {
        Changed?.Invoke();
        if (immediateSave)
        {
            _saveDirty = true;
            FlushSaveNow();
        }
        else
        {
            _saveDirty = true;
            _saveDueMs = _lastTickMs + 250;
        }
    }

    private void FlushSaveNow()
    {
        if (!_saveDirty)
        {
            return;
        }
        _saveDirty = false;
        try
        {
            _cfg.ClampTimings();
            _cfg.Save(_configPath);
            _statusLabel.Text = Labels.Chinese ? "✓ 设置已实时生效并保存" : "✓ Settings applied & saved";
            _statusLabel.AddThemeColorOverride("font_color", Hud.Good);
            _savedToastUntilMs = _lastTickMs + 2000;
        }
        catch (Exception e)
        {
            Log.Warn("settings save failed: " + e.Message);
            _statusLabel.Text = (Labels.Chinese ? "保存失败: " : "Save failed: ") + e.Message;
            _statusLabel.AddThemeColorOverride("font_color", Hud.Bad);
        }
    }

    private void AddSectionHeader(Control parent, string text)
    {
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(8 * _scale));
        parent.AddChild(h);
        Label l = MakeLabel(h, "▸ " + text, 13, Hud.Gold, bold: true);
        l.CustomMinimumSize = new Vector2(0, 22 * _scale);
        HSeparator sep = new HSeparator
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        sep.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = new Color(Hud.Gold, 0.25f), Thickness = Math.Max(1, (int)_scale) });
        h.AddChild(sep);
    }

    private void AddSeparator(Control parent)
    {
        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        sep.AddThemeStyleboxOverride("separator", new StyleBoxLine { Color = new Color(Hud.Gold, 0.35f), Thickness = Math.Max(1, (int)_scale) });
        parent.AddChild(sep);
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? Hud.BoldFont ?? Hud.BodyFont : Hud.BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(2 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private StyleBoxFlat MakeStyle(Color bg, Color border, int radius, float padH, float padV)
    {
        StyleBoxFlat sb = new StyleBoxFlat { BgColor = bg, BorderColor = border };
        sb.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
        sb.SetCornerRadiusAll(Math.Max(2, (int)(radius * _scale)));
        sb.ContentMarginLeft = padH * _scale;
        sb.ContentMarginRight = padH * _scale;
        sb.ContentMarginTop = padV * _scale;
        sb.ContentMarginBottom = padV * _scale;
        return sb;
    }

    private Button MakeButton(Control parent, string text, int size, Color bg, Color border, Color textColor)
    {
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        if (Hud.BodyFont != null)
        {
            b.AddThemeFontOverride("font", Hud.BodyFont);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(size * _scale)));
        b.AddThemeColorOverride("font_color", textColor);
        b.AddThemeColorOverride("font_hover_color", Hud.Cream);
        b.AddThemeColorOverride("font_pressed_color", Hud.Gold);
        b.AddThemeStyleboxOverride("normal", MakeStyle(bg, border, 5, 7, 3));
        b.AddThemeStyleboxOverride("hover", MakeStyle(new Color(border, 0.28f), new Color(border, 0.95f), 5, 7, 3));
        b.AddThemeStyleboxOverride("pressed", MakeStyle(new Color(border, 0.40f), border, 5, 7, 3));
        parent.AddChild(b);
        return b;
    }

    private void OnGuiInput(InputEvent e)
    {
        if (e is InputEventKey key && key.Keycode == Key.Escape)
        {
            if (Visible && key.Pressed && !key.Echo)
            {
                Hide(fromEsc: true);
            }
            _panel.AcceptEvent();
            _panel.GetViewport()?.SetInputAsHandled();
            return;
        }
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
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _dragging)
        {
            Vector2 vp = _panel.GetViewportRect().Size;
            Vector2 p = mm.GlobalPosition - _dragOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _panel.Size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 60));
            _panel.Position = p;
            _panel.AcceptEvent();
        }
    }
}
