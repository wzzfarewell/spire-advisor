using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireAdvisor.Net;

namespace SpireAdvisor;

/// <summary>
/// Mod entry point (ModManager calls Init once on the main thread during game startup).
/// Installs read-only Harmony prefixes (selection prompt capture, intent tracker, input log, optional background guard),
/// starts the optional managed local Python inference server in the background (auto-exits when the game closes),
/// then attaches the HUD overlay, Top-K highlighter, and advisor loop after game startup completes.
/// Never modifies game rules, saves, or RNG; auto-play and single-step assist are disabled by default.
/// </summary>
[ModInitializer("Init")]
public static class Entry
{
    public const string Version = "1.7.4";

    public static string ModDir = "";
    public static string DataDir = "";
    public static Config Config = null!;
    public static ManagedServer? Server;
    public static AdvisorLoop? Loop;

    public static void Init()
    {
        try
        {
            ModDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location) ?? "";
            // Logs, decision logs, frame dumps, persistent models/, and Workshop-safe configs live outside the game's save directory.
            string? envLogDir = System.Environment.GetEnvironmentVariable("SPIRE_ADVISOR_LOG_DIR");
            string dataDir = string.IsNullOrEmpty(envLogDir)
                ? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "SpireAdvisor")
                : envLogDir;
            DataDir = dataDir;
            Log.Open(dataDir);

            string configPath = ResolveConfigPath(ModDir, dataDir);
            try
            {
                Config = Config.Load(configPath);
            }
            catch (Exception ce)
            {
                Log.Warn($"config load failed ({configPath}), using defaults: {ce.Message}");
                Config = new Config();
            }
            Log.Info($"SpireAdvisor {Version} init: mod dir {ModDir}, data dir {dataDir}, config {configPath}, server {Config.ServerHost}:{Config.ServerPort}, autoManage={Config.AutoManageServer}");

            // Start the managed local Python server early in the background so it warms up while the game boots.
            Server = new ManagedServer(Config, ModDir, dataDir);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            Server.Start();

            Harmony h = new Harmony("yuuluo.spireadvisor");
            TryInstallPatch("SelectionCapture", () => SelectionCapture.Install(h));
            TryInstallPatch("IntentTracker", () => IntentTracker.Install(h));
            TryInstallPatch("DrawKnowledgeTracker", () => DrawKnowledgeTracker.Install(h));
            TryInstallPatch("InputLog", () => InputLog.Install(h));
            TryInstallPatch("BackgroundGuard", () => BackgroundGuard.Install(h));
            string drawStatus = DrawKnowledgeTracker.IsFullyInstalled
                ? $"{DrawKnowledgeTracker.PatchCount} draw knowledge"
                : $"0/{DrawKnowledgeTracker.ExpectedPatchCount} draw knowledge (DISABLED - KnownDrawPositions masked off)";
            Log.Info("read-only patches installed: " + SelectionCapture.PatchCount + " selection captures, intent tracker, " + drawStatus + ", " + InputLog.PatchCount + " input log, " + BackgroundGuard.PatchCount + " background guards");
            Callable.From(() => { _ = Start(configPath); }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Error("init failed: " + e);
        }
    }

    public static void Shutdown()
    {
        try
        {
            Loop?.Dispose();
        }
        catch { }
        try
        {
            Server?.Stop();
        }
        catch { }
    }

    private static void TryInstallPatch(string name, Action install)
    {
        try
        {
            install();
        }
        catch (Exception e)
        {
            Log.Error($"patch group '{name}' failed (continuing for multi-mod compatibility): {e}");
        }
    }

    private static string ResolveConfigPath(string modDir, string dataDir)
    {
        string localCfg = Path.Combine(modDir, "SpireAdvisor.config.json");
        if (File.Exists(localCfg))
        {
            return localCfg;
        }
        // When subscribed via Steam Workshop (steamapps/workshop/content/2868840/...), store config in the
        // per-user data directory so Workshop updates never overwrite user settings.
        string normalized = modDir.Replace('\\', '/');
        bool isWorkshop = normalized.Contains("/workshop/content/2868840/", StringComparison.OrdinalIgnoreCase);
        if (isWorkshop)
        {
            return Path.Combine(dataDir, "SpireAdvisor.config.json");
        }
        return localCfg;
    }

    private static async Task Start(string configPath)
    {
        SceneTree? tree = null;
        try
        {
            tree = Engine.GetMainLoop() as SceneTree;
            // Wait briefly if another mod's initialization delayed NGame.Instance creation.
            for (int wait = 0; NGame.Instance == null && wait < 60 && tree != null; wait++)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            NGame game = NGame.Instance ?? throw new InvalidOperationException("NGame missing");
            await game.GameStartupComplete;
            string version = ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "unknown";
            Labels.Detect(Config.Language);
            FrameSource frames = new FrameSource(Path.Combine(ModDir, "vocab"), version);
            Log.Info($"vocabulary 0x{frames.VocabHash:X8} catalog 0x{unchecked((uint)frames.CatalogHash):X8} for game {version}; language {(Labels.Chinese ? "zh" : "en")}; moddedModels={frames.ModdedModelCount}");
            tree ??= (SceneTree)Engine.GetMainLoop();
            string lang = LocManager.Instance?.Language ?? "";
            TryLoadFonts(game, lang);
            Log.Info($"fonts: game language {lang}, hud body {Ui.Hud.BodyFont?.ResourcePath ?? "-"}, bold {Ui.Hud.BoldFont?.ResourcePath ?? "-"}");
            Loop = new AdvisorLoop(Config, configPath, frames, tree.Root, Server);
            Loop.Assist = Assist.Apply;
            tree.Root.TreeExiting += Shutdown;
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(Loop.OnFrame));
            Log.Info("advisor started");
        }
        catch (Exception e)
        {
            Log.Error("start failed: " + e);
            ShowStartupErrorBanner(tree ?? Engine.GetMainLoop() as SceneTree, e);
        }
    }

    private static void TryLoadFonts(NGame game, string lang)
    {
        try
        {
            if (Labels.Chinese || FontManager.NeedsFontSubstitution(lang))
            {
                string set = FontManager.NeedsFontSubstitution(lang) ? lang : "zhs";
                Ui.Hud.BodyFont = set == "zhs" ? ResourceLoader.Load<Font>("res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres") : FontManager.GetSubstituteFont(set, FontType.Regular);
                Ui.Hud.BoldFont = FontManager.GetSubstituteFont(set, FontType.Bold);
            }
            else
            {
                Label? sample = Game.Assist.FindAll<Label>(game).Find(l => l.GetThemeFont("font")?.ResourcePath is { Length: > 0 });
                Ui.Hud.BodyFont = sample?.GetThemeFont("font");
            }
        }
        catch (Exception fe)
        {
            Log.Warn("font load failed (falling back to default font): " + fe.Message);
        }
    }

    private static void ShowStartupErrorBanner(SceneTree? tree, Exception e)
    {
        try
        {
            if (tree?.Root == null)
            {
                return;
            }
            CanvasLayer layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorError" };
            tree.Root.AddChild(layer);
            PanelContainer panel = new PanelContainer
            {
                Position = new Vector2(24, 24),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            StyleBoxFlat box = new StyleBoxFlat
            {
                BgColor = new Color(0.14f, 0.05f, 0.05f, 0.92f),
                BorderColor = new Color(0.92f, 0.43f, 0.35f, 0.95f),
            };
            box.SetBorderWidthAll(2);
            box.SetCornerRadiusAll(8);
            box.SetContentMarginAll(12);
            panel.AddThemeStyleboxOverride("panel", box);
            Label lbl = new Label
            {
                Text = $"SpireAdvisor startup error: {e.Message}\nLog: {Path.Combine(Log.Dir, "advisor.log")}",
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            lbl.AddThemeColorOverride("font_color", new Color(0.98f, 0.90f, 0.85f));
            lbl.AddThemeFontSizeOverride("font_size", 14);
            panel.AddChild(lbl);
            layer.AddChild(panel);
        }
        catch
        {
            // Never throw from fallback UI.
        }
    }
}
