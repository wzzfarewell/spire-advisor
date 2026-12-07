using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireAdvisor;

/// <summary>
/// User configuration (SpireAdvisor.config.json), auto-generated with safe defaults on first launch.
/// Stored next to SpireAdvisor.dll for local installs, or in %LOCALAPPDATA%\SpireAdvisor (~/Library/Application Support/SpireAdvisor
/// on macOS) when loaded from Steam Workshop so Workshop updates never overwrite user settings.
/// </summary>
public sealed class Config
{
    [JsonPropertyName("server_host")] public string ServerHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("server_port")] public int ServerPort { get; set; } = 47800;
    [JsonPropertyName("auto_manage_server")] public bool AutoManageServer { get; set; } = true;
    [JsonPropertyName("models_dir")] public string ModelsDir { get; set; } = "";
    [JsonPropertyName("selected_model")] public string SelectedModel { get; set; } = "auto";
    [JsonPropertyName("server_device")] public string ServerDevice { get; set; } = "auto";
    [JsonPropertyName("server_python")] public string ServerPython { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "auto";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("top_n")] public int TopN { get; set; } = 8;

    // ---- Hotkeys (Godot Key enum names) ----
    [JsonPropertyName("highlight_key")] public string HighlightKey { get; set; } = "F6";
    [JsonPropertyName("detail_key")] public string DetailKey { get; set; } = "F7";
    [JsonPropertyName("toggle_key")] public string ToggleKey { get; set; } = "F8";
    [JsonPropertyName("assist_key")] public string AssistKey { get; set; } = "F9";
    [JsonPropertyName("autoplay_key")] public string AutoplayKey { get; set; } = "F10";
    [JsonPropertyName("settings_key")] public string SettingsKey { get; set; } = "F11";

    // ---- In-Game Highlight & Single-Step Assist ----
    [JsonPropertyName("highlight_enabled")] public bool HighlightEnabled { get; set; } = true;
    [JsonPropertyName("highlight_top_k")] public int HighlightTopK { get; set; } = 3;
    [JsonPropertyName("assist_click_enabled")] public bool AssistClickEnabled { get; set; } = false;

    // ---- Watchable Auto-Play (ALL OFF by default; press F10 in-game to toggle) ----
    [JsonPropertyName("autoplay_enabled")] public bool AutoplayEnabled { get; set; } = false;
    [JsonPropertyName("autoplay_auto_restart")] public bool AutoplayAutoRestart { get; set; } = false;
    [JsonPropertyName("autoplay_character")] public string AutoplayCharacter { get; set; } = "AUTO";
    [JsonPropertyName("autoplay_ascension")] public int AutoplayAscension { get; set; } = -1;
    [JsonPropertyName("autoplay_delay_combat_card_ms")] public int AutoplayDelayCombatCardMs { get; set; } = 650;
    [JsonPropertyName("autoplay_delay_combat_end_turn_ms")] public int AutoplayDelayCombatEndTurnMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_map_ms")] public int AutoplayDelayMapMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_macro_ms")] public int AutoplayDelayMacroMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_card_select_ms")] public int AutoplayDelayCardSelectMs { get; set; } = 900;
    [JsonPropertyName("autoplay_delay_shop_open_ms")] public int AutoplayDelayShopOpenMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_auto_proceed_ms")] public int AutoplayDelayAutoProceedMs { get; set; } = 500;
    [JsonPropertyName("autoplay_delay_game_over_ms")] public int AutoplayDelayGameOverMs { get; set; } = 4000;
    [JsonPropertyName("autoplay_delay_menu_start_ms")] public int AutoplayDelayMenuStartMs { get; set; } = 2500;
    [JsonPropertyName("autoplay_hover_clear_ms")] public int AutoplayHoverClearMs { get; set; } = 1000;
    [JsonPropertyName("autoplay_double_click_guard_ms")] public int AutoplayDoubleClickGuardMs { get; set; } = 3500;

    // Keep full FPS & background audio only while Auto-Play is active (never mutates game save prefs).
    [JsonPropertyName("background_keep_alive")] public bool BackgroundKeepAlive { get; set; } = true;

    // ---- Diagnostics & HUD Appearance ----
    [JsonPropertyName("log_decisions")] public bool LogDecisions { get; set; } = false;
    [JsonPropertyName("dump_frames")] public bool DumpFrames { get; set; } = false;
    [JsonPropertyName("hud_scale")] public float HudScale { get; set; } = 1.0f;
    [JsonPropertyName("hud_x")] public float HudX { get; set; } = -1;
    [JsonPropertyName("hud_y")] public float HudY { get; set; } = 132;
    [JsonPropertyName("start_visible")] public bool StartVisible { get; set; } = true;
    [JsonPropertyName("start_detailed")] public bool StartDetailed { get; set; } = false;
    [JsonPropertyName("show_topbar_winrate")] public bool ShowTopbarWinrate { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

    public void ClampTimings()
    {
        ServerHost = string.IsNullOrWhiteSpace(ServerHost) ? "127.0.0.1" : ServerHost.Trim();
        ServerPort = ServerPort is >= 1 and <= 65535 ? ServerPort : 47800;
        SelectedModel = string.IsNullOrWhiteSpace(SelectedModel) ? "auto" : SelectedModel.Trim();
        HudScale = float.IsFinite(HudScale) ? Math.Clamp(HudScale, 0.65f, 1.8f) : 1.0f;
        TopN = Math.Clamp(TopN, 1, 16);
        HighlightTopK = Math.Clamp(HighlightTopK, 0, 16);
        AutoplayCharacter = string.IsNullOrWhiteSpace(AutoplayCharacter) ? "AUTO" : AutoplayCharacter.Trim().ToUpperInvariant();
        AutoplayAscension = Math.Clamp(AutoplayAscension, -1, 10);
        ScanIntervalMs = Math.Clamp(ScanIntervalMs, 30, 2000);
        AutoplayDelayCombatCardMs = Math.Clamp(AutoplayDelayCombatCardMs, 50, 15000);
        AutoplayDelayCombatEndTurnMs = Math.Clamp(AutoplayDelayCombatEndTurnMs, 50, 15000);
        AutoplayDelayMapMs = Math.Clamp(AutoplayDelayMapMs, 50, 30000);
        AutoplayDelayMacroMs = Math.Clamp(AutoplayDelayMacroMs, 50, 30000);
        AutoplayDelayCardSelectMs = Math.Clamp(AutoplayDelayCardSelectMs, 50, 15000);
        AutoplayDelayShopOpenMs = Math.Clamp(AutoplayDelayShopOpenMs, 100, 15000);
        AutoplayDelayAutoProceedMs = Math.Clamp(AutoplayDelayAutoProceedMs, 50, 15000);
        AutoplayDelayGameOverMs = Math.Clamp(AutoplayDelayGameOverMs, 500, 30000);
        AutoplayDelayMenuStartMs = Math.Clamp(AutoplayDelayMenuStartMs, 500, 30000);
        AutoplayHoverClearMs = Math.Clamp(AutoplayHoverClearMs, 0, 10000);
        AutoplayDoubleClickGuardMs = Math.Clamp(AutoplayDoubleClickGuardMs, 500, 15000);
    }

    public void ResetSettingsToDefaults()
    {
        Config d = new Config();
        SelectedModel = d.SelectedModel;
        ScanIntervalMs = d.ScanIntervalMs;
        HighlightEnabled = d.HighlightEnabled;
        AssistClickEnabled = d.AssistClickEnabled;
        ShowTopbarWinrate = d.ShowTopbarWinrate;
        AutoplayAutoRestart = d.AutoplayAutoRestart;
        AutoplayCharacter = d.AutoplayCharacter;
        AutoplayAscension = d.AutoplayAscension;
        BackgroundKeepAlive = d.BackgroundKeepAlive;
        AutoplayDelayCombatCardMs = d.AutoplayDelayCombatCardMs;
        AutoplayDelayCombatEndTurnMs = d.AutoplayDelayCombatEndTurnMs;
        AutoplayDelayMapMs = d.AutoplayDelayMapMs;
        AutoplayDelayMacroMs = d.AutoplayDelayMacroMs;
        AutoplayDelayCardSelectMs = d.AutoplayDelayCardSelectMs;
        AutoplayDelayShopOpenMs = d.AutoplayDelayShopOpenMs;
        AutoplayDelayAutoProceedMs = d.AutoplayDelayAutoProceedMs;
        AutoplayDelayGameOverMs = d.AutoplayDelayGameOverMs;
        AutoplayDelayMenuStartMs = d.AutoplayDelayMenuStartMs;
        AutoplayHoverClearMs = d.AutoplayHoverClearMs;
        AutoplayDoubleClickGuardMs = d.AutoplayDoubleClickGuardMs;
    }

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            Config c = new Config();
            c.Save(path);
            return c;
        }
        Config loaded = JsonSerializer.Deserialize<Config>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty config " + path);
        loaded.ClampTimings();
        return loaded;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
