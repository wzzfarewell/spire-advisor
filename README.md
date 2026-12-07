# SpireAdvisor — Slay the Spire 2 AI Advisor & Auto-Play Mod

> **中文简介**：《杀戮尖塔2》（v0.114.0）游戏内实时 AI 决策顾问与可观赏自动爬塔 Mod（**v1.7.4**）。内置零 Python 自动引导本地推理服务（国内多镜像自动测速与防龟速下载），完整支持全 6 角色最新 1207 专精控制架构（`fool_control_v1` / `defect_detail_v1`+12L / `ironclad/silent/regent/necro_control_v1+v2`）、Wave3Ult（`Calc5`/`Calc6`/`Calc6r4`）与恐惧模式（Dread / `orb_control_v1`）开源 [SpireNet](https://github.com/YuuLuo/spirenet) 强化学习模型，实时展示动作概率、胜率 P(Win)、顶栏实时胜率、局面估值 V、游戏画面 Top-K 高亮框，支持游戏内手动选模与角色不匹配提醒，并支持一键辅助点击（F9）与可观赏自动爬塔（F10）。默认只读、不改游戏规则与存档。
>
> **English Summary**: Real-time AI tactical advisor overlay, native top-bar live win-rate indicator, on-screen Top-K highlights, single-step assist (F9), and watchable auto-play (F10) for **Slay the Spire 2 (v0.114.0)** (**v1.7.4**), backed by an auto-managed pure-Python zero-Python local [SpireNet](https://github.com/YuuLuo/spirenet) inference server with full 1207 per-character control modules (`fool_control_v1`, `defect_detail_v1` / 12L Defect, `ironclad/silent/regent/necro_control_v1+v2`), Wave3Ult (`Calc5`/`Calc6`/`Calc6r4`), & Dread-mode (`orb_control_v1`) support across all 6 characters, automatic fastest-mirror probing, and live in-game manual model selection. Strictly fair-play (public screen state only), read-only by default, cross-platform Windows & macOS.

---

## What's New in v1.7.4 / v1.7.4 更新亮点

- **Native Top-Bar Live Win-Rate Indicator / 游戏顶栏实时胜率显示（默认开启，可设置开关）**：Adds a native-styled live win-rate indicator (`胜率 84.2%` / `Win 84.2%`) inside `NTopBar.RightContainer` immediately to the left of the run timer (`NRunTimer`), matching STS2's Kreon Bold top-bar typography and win-rate color coding. Controlled independently of `F8` (stays visible and updating even when the main recommendation panel is hidden) via the new **`顶栏实时胜率` / `Top-Bar Win Rate`** toggle in `F11` Settings (`show_topbar_winrate`, enabled by default).
- **Includes All v1.7.3 / v1.7.2 / v1.7.1 / v1.7.0 Features / 包含全部 v1.7.3–v1.7.0 特性**：Pandora's Box RNG double-evaluation fix in `DrawKnowledgeTracker`, full 6-role 1207 control modules (`fool_control_v1`, `defect_detail_v1` + 12L Defect, `ironclad/silent/regent/necro_control_v1+v2`, bit-exact `max_logit_diff == 0.0`), Apple M1 MPS zero-`int64`-atomic guarantee & `--device auto` reload/infer CPU fallback, Wave3Ult (`Calc5`/`Calc6`/`Calc6r4`) & Dread (`orb_control_v1`), 100% backward compatibility (`1130all` / `v2.0` / `v2.1` / `rf=795`), Pandora's Box screen auto-confirm fix, and `FoulPotion` shop/FakeMerchant/Map usability fix.

---

## Features / 核心功能

- **Real-Time AI HUD (`F8` / `F7`)**: Ranked Top-8 legal actions (plus End Turn / Potions), run win probability `P(Win)`, value `V`, combat post-fight HP prediction, remaining floors estimate, and millisecond inference latency. Left-drag to move (position saved automatically).
- **In-Game Settings Menu (`F11` or HUD `⚙` button)**: Adjust all 12 timing/delay settings (combat card, end turn, card select, map travel, macro choices, shop open wait, auto-proceed, game-over pause, menu auto-start, scan interval, hover-tooltip auto-clear, anti-double-click guard) with sliders + `-`/`+` step buttons, 4 speed presets, quick toggles, live real-time application, automatic persistence, and one-click Reset Defaults.
- **On-Screen Top-K UI Highlights (`F6`)**: Pulsing gold frame + percentage badge on the #1 recommended card, map node, potion, shop slot, event option, rest option, reward, or card selection (with red target marker on the targeted enemy), plus #2/#3 blue badges. Purely mouse-transparent.
- **Single-Step Assist (`F9`, OFF by default)**: Enable via the in-game Settings menu (`F11`) or `"assist_click_enabled": true` in config to execute the #1 recommended action one click at a time.
- **Watchable Auto-Play (`F10`, OFF by default)**: Human-paced automatic play through the game's normal UI entry points, with configurable delays, hover-tooltip anti-blocking hygiene (never hijacks OS cursor), automatic shop inventory opening before purchases, `CardSelect` anti-stall handling, Fairy-in-a-Bottle / Lizard Tail revival guard, Trial event popup guard, duplicate-card argmax parity, optional `auto_restart` (OFF by default; defaults to `AUTO` / `-1` follow-last-run), and optional `background_keep_alive` while auto-play is active.
- **UXGuard (ON by default, `--no-ux-guard` to disable)**: Zero-win-rate-loss polish that ends turn immediately on guaranteed safe poison lethal, prevents re-opening skipped card rewards on the same floor, and blocks pointless potion discards across Combat, Map, Rest, Reward, Shop (including protecting potions bought during the current shop visit), and Event (including post-victory `THE_ARCHITECT` and Sozu checks).
- **Multi-Character Auto Model Switching & Hot-Add**: Place multiple character checkpoints across all 6 roles (Ironclad, Silent, Defect, Regent, Necrobinder, Fool) in `models/` — or drop new `.pt` files in while running — and the server automatically switches models and negotiates `reset_flags` (`795` / `6939` / `16775963` / `33553179` / `67107611` / `134216475`) when you start a run (or pin one via `F11` Settings / `--model` / `--ckpt`).
- **Fair-Play & Safe**: Uses the exact public observation encoder (`mod/HostSrc/`) — never reads draw order, RNG seeds, or unrevealed rooms; never mutates game rules or save files.

---

## Repository Layout / 目录结构

```text
spire-advisor/
├── mod/                     # C# (.NET 9) STS2 Mod source + SpireAdvisor.json manifest (v1.7.4)
│   ├── src/                 # Entry, Config, AdvisorLoop, AutoPlay, Assist, Hud, Highlighter, Scanner, Net
│   ├── HostSrc/             # Unmodified fair-play ObsEncoder (PublicInputsV2 + Calc3 + Calc4 + Calc5 + Calc6r4) & Driver types
│   ├── Shim/                # Compile-time access shims
│   └── refs/                # Compile-time game reference DLLs (gitignored; see mod/refs/README.md)
├── server/                  # Lightweight local Python TCP inference server (no web/broadcast bloat)
│   ├── advisor_server.py    # TCP server CLI (default 127.0.0.1:47800)
│   ├── infer.py             # Checkpoint loader, CycleBan + PublicHistory, SpireNet forward, UXGuard v6
│   ├── mirror_probe.py      # Pure-stdlib parallel PyPI/PyTorch mirror speed probe & SHA-256 wheel verifier
│   ├── protocol.py          # Length-prefixed TCP wire protocol
│   ├── ux_guard.py          # UXGuard v6 zero-loss inference polish
│   ├── spire/               # Pure-Python SpireNet, Tokenizer, Wave3Ult (Calc5/Calc6/MacroObs/CombatTacticalV2/PileForecast/CrystalMechV2/OrbControlV1) & legacy modules
│   ├── tests/               # Self-contained automated server & UXGuard tests
│   ├── requirements.txt     # torch>=2.2, numpy>=1.26
│   ├── start_server.ps1     # Windows zero-Python auto-bootstrap launcher
│   └── start_server.sh      # macOS / Linux zero-Python auto-bootstrap launcher
├── vocab/                   # STS2 v0.114.0 vocab.json, catalog.json, removal-ratings.json, fair-localization-eng.json (+ v01131/)
├── models/                  # Place downloaded .pt checkpoints here (*.pt is gitignored)
├── scripts/                 # build_mod.ps1, package_workshop.ps1, package_release_zip.ps1, install_mac.sh, uninstall_mac.sh
└── workshop/                # Steam Workshop upload guide, BBCode descriptions, cover & banner images
```

---

## Quickstart / 快速开始

### 1. Subscribe & Drop Model Weights / 订阅 Mod 并放入模型权重（推荐方式）
The Steam Workshop package bundles the local Python inference server (`server/`) and vocabulary tables directly inside the mod:
1. Subscribe to **SpireAdvisor** on Steam Workshop and enable it in **Settings → Mods**.
2. Download one or more `.pt` checkpoints from **https://github.com/YuuLuo/spirenet/releases** (game v0.114.0): supports all 6 characters (**Ironclad**, **Silent**, **Defect**, **Regent**, **Necrobinder**, **Fool**), including both the new 6-role 19M EMA checkpoints (`IRONCLAD-S49-v41954-ema.pt`, `SILENT-S35v3-v133333-ema.pt`, `DEFECT-S48-v31332-ema.pt`, `REGENT-S58-v8515-ema.pt`, `NECROBINDER-S50-v43692-ema.pt`, `FOOL-S44f-v186154-ema.pt`) and legacy `v2.0` weights (`silent-19m-ema.pt`, `defect-19m-ema.pt`, `ironclad-4m-ema.pt`, `fool-19m-ema.pt` — one file per character; multiple characters hot-switch automatically).
3. Launch the game and click **📂 Open Models Folder** on the HUD (or in `F11` Settings) to open `%LOCALAPPDATA%\SpireAdvisor\models\` and drop the `.pt` file(s) in.
   - **Zero-Python auto-start & auto-stop**: The mod automatically starts the local Python inference server on game launch (reusing 64-bit system Python 3.10–3.13 in `~/.spireadvisor/venv` if available, or auto-downloading an isolated **~11 MB** portable Python 3.11 into `~/.spireadvisor/py311` on Windows / `~/.spireadvisor/python` on macOS & Linux, then installing `torch` + `numpy` on first run with self-healing mirror fallback) and automatically terminates the entire process tree when the game exits (guarded by a Windows `KILL_ON_JOB_CLOSE` Job Object + `--parent-pid` watchdog).
   - **External server friendly**: If you already run an external server on `127.0.0.1:47800`, the mod passively connects to it without starting a duplicate or stopping your external server.

模型权重（`.pt`）不在 git 仓库或创意工坊包体中分发；将下载好的对应角色 `.pt` 权重放入 `%LOCALAPPDATA%\SpireAdvisor\models\` 即可（游戏内点击「📂 打开模型目录」一键定位，放好后几秒内自动拉起，运行中也可热添加新角色权重，无需重启游戏）。完整支持全部 6 个角色（铁甲战士 / 静默猎手 / 故障机器人 / 储君 / 亡灵契约师 / 愚者）新版 19M EMA 权重，并 100% 向后兼容 [SpireNet Releases](https://github.com/YuuLuo/spirenet/releases) 的 v2.0 / v1.1 权重。

### 2. Optional: Manual Local Python Inference Server / 可选：手动启动本地推理服务

**Windows (PowerShell):**
```powershell
powershell -ExecutionPolicy Bypass -File server\start_server.ps1
```

**macOS / Linux:**
```sh
sh server/start_server.sh
```

On first launch, the launcher sets up `~/.spireadvisor/venv` (or `~/.spireadvisor/py311` portable Python 3.11 if no system Python 3.10–3.13 is present) and installs `torch` + `numpy`. Wait until you see:
```text
listening on tcp://127.0.0.1:47800
```

Useful CLI options:
```powershell
server\start_server.ps1 -Model silent               # pin Silent model in models\
server\start_server.ps1 -Model defect               # pin Defect model in models\
server\start_server.ps1 -Ckpt models\other.pt -Device cpu -Port 47800
server\start_server.ps1 -NoUxGuard                 # disable UXGuard
server\start_server.ps1 -NoAutoSwitch              # disable automatic multi-character switching
server\start_server.ps1 -Weights online            # use online weights instead of EMA
```

### 3. Install the Mod / 安装 Mod
- **Via Steam Workshop (recommended)**: Subscribe to SpireAdvisor on the Slay the Spire 2 Steam Workshop, then enable it in **Settings → Mods** (restart once on first-time mod activation).
- **Build from source (Windows)**:
  ```powershell
  # Build & package only -> dist\SpireAdvisor\ (never touches your game install)
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1

  # Explicitly install into your Steam STS2 install (preserves config & models\; or pass -GameDir "<path>")
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Install

  # Uninstall (<GameDir>\mods\SpireAdvisor only)
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Uninstall
  ```
- **Stage Steam Workshop upload folder (`workshop/upload/`)**:
  ```powershell
  powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1
  ```
  See [workshop/WORKSHOP_UPLOAD_GUIDE.md](workshop/WORKSHOP_UPLOAD_GUIDE.md) for the full Steam Workshop specification and upload walkthrough.

---

## Hotkeys / 快捷键

| Key | Action (EN) | 作用（中文） |
|---|---|---|
| **F6** | Toggle on-screen Top-K highlights (default ON) | 开 / 关游戏画面 Top-K 高亮框（默认开） |
| **F7** | Toggle details (Δlogit, entropy, legal count, step, encode ms) | 展开 / 收起详情 |
| **F8** | Show / hide HUD overlay | 显示 / 隐藏 HUD 面板 |
| **F9** | Single-step assist click (requires `assist_click_enabled: true`) | 单步辅助点击（需设置或配置开启） |
| **F10** | Toggle watchable auto-play ON / OFF (default OFF) | 开 / 关自动爬塔（默认关） |
| **F11** | Open / close in-game Settings menu (also via HUD `⚙` button; `Esc` closes) | 打开 / 关闭游戏内设置菜单（也可点 HUD 右上角 `⚙ 设置`） |
| **Left-drag HUD** | Move HUD panel (saved automatically) | 拖动 HUD 面板（自动保存位置） |

---

## Configuration (`SpireAdvisor.config.json`) / 配置说明

Most timing & behavior settings can be adjusted live in-game via **`F11`** (or the HUD **`⚙ 设置`** button) and are saved automatically. Config file location:
- **Steam Workshop install**: `%LOCALAPPDATA%\SpireAdvisor\SpireAdvisor.config.json` (macOS: `~/Library/Application Support/SpireAdvisor/SpireAdvisor.config.json`) — survives Steam Workshop updates!
- **Local `mods/SpireAdvisor/` install**: `<GameDir>\mods\SpireAdvisor\SpireAdvisor.config.json`

| Field | Default | Description |
|---|---|---|
| `server_host` / `server_port` | `127.0.0.1` / `47800` | Inference server address |
| `auto_manage_server` | `true` | Auto-start bundled Python server on game launch and auto-stop on game exit (passive if an external server is already listening) |
| `models_dir` | `""` (auto) | Custom directory for `.pt` checkpoints (empty = `%LOCALAPPDATA%\SpireAdvisor\models`) |
| `selected_model` | `"auto"` | `"auto"` (auto-match by character) or a manually pinned `.pt` filename (changeable live in `F11` Settings) |
| `server_device` / `server_python` | `"auto"` / `""` | Device (`auto`/`cuda`/`mps`/`cpu`) & optional explicit `python.exe`/`python3` override for managed server |
| `language` | `"auto"` | `"auto"` (follow game language), `"zh"`, or `"en"` |
| `scan_interval_ms` | `100` | Decision-point scan interval in ms |
| `top_n` | `8` | Max ranked actions shown in HUD |
| `highlight_key` / `detail_key` / `toggle_key` / `assist_key` / `autoplay_key` / `settings_key` | `F6` / `F7` / `F8` / `F9` / `F10` / `F11` | Hotkeys (Godot `Key` names) |
| `highlight_enabled` / `highlight_top_k` | `true` / `3` | On-screen UI highlight toggle & count |
| `assist_click_enabled` | `false` | Opt-in gate for `F9` single-step assist click |
| `autoplay_enabled` | `false` | Start with auto-play enabled (`F10` toggles live) |
| `autoplay_auto_restart` | `false` | Automatically start next solo run after Game Over (resumes saved runs safely) |
| `autoplay_character` / `autoplay_ascension` | `"AUTO"` / `-1` | Target character & ascension for `autoplay_auto_restart` (`"AUTO"` / `-1` follows last played run; or pin e.g. `"SILENT"` / `10`) |
| `autoplay_delay_combat_card_ms` | `650` | Delay before playing a combat card or potion (ms) |
| `autoplay_delay_combat_end_turn_ms` | `800` | Delay before ending turn (ms) |
| `autoplay_delay_map_ms` | `1500` | Delay before clicking a map node (ms) |
| `autoplay_delay_macro_ms` | `1500` | Delay for shop / event / rest / reward choices (ms) |
| `autoplay_delay_card_select_ms` | `900` | Delay per pick in card selection screens (ms) |
| `autoplay_delay_shop_open_ms` | `800` | Wait after opening the merchant inventory before buying (ms) |
| `autoplay_delay_auto_proceed_ms` | `500` | Delay for single-action / auto-gold steps (ms) |
| `autoplay_delay_game_over_ms` | `4000` | Pause on Game Over summary before auto-restart (ms) |
| `autoplay_delay_menu_start_ms` | `2500` | Wait on main menu before auto-starting next run (ms) |
| `autoplay_hover_clear_ms` | `1000` | Idle delay before auto-clearing lingering hover tooltips during Auto-Play (`0` = off) |
| `autoplay_double_click_guard_ms` | `3500` | Anti-double-click cooldown for identical decision signature (ms) |
| `background_keep_alive` | `true` | Keep full FPS & audio while unfocused **only while Auto-Play is active** |
| `log_decisions` / `dump_frames` | `false` / `false` | Optional JSONL review logs / raw OBS frame dumps in `%LOCALAPPDATA%\SpireAdvisor\` |
| `hud_scale` / `hud_x` / `hud_y` / `start_visible` / `start_detailed` | `1.0` / `-1` / `132` / `true` / `false` | HUD scale, position, and initial state |

---

## Architecture / 架构

```text
Game Main Thread (Godot / C#)                        Background Thread            Local Python Server
─────────────────────────────                        ─────────────────            ───────────────────
process_frame ─► Scanner (Combat/Rewards/Map/Shop/
                 Rest/Event/Treasure/CardSelect)
              ─► ObsEncoder (public state only) ─► OBS Frame ─► TCP (47800) ──► Tokenizer + PublicHistory
                                                                                 + CycleBan + SpireNet
              ◄─ HUD + Settings + Top-K + AutoPlay ◄─────────── JSON reply ◄──── + UXGuard
```

- The game's main thread **never waits** for TCP I/O or server restarts.
- If the inference server starts late or restarts mid-run, `AdvisorClient` detects idle disconnects and auto-reconnects, immediately re-querying the active decision via `ConnectGeneration`.

---

## Running Automated Tests / 运行自动化测试

```powershell
python -B server\tests\test_server.py
```

Tests bind an ephemeral localhost port (`0`), run self-contained synthetic `SpireNet` TCP protocol checks (`hello`, `infer`, caching, `CycleBan`, error recovery, `reset`), and validate UXGuard rules against the real v0.114.0 `vocab/vocab.json`.

---

## FAQ / 常见问题

- **HUD shows "not connected" / 未连接推理服务**: Click **📂 Open Models Folder** on the HUD to verify `.pt` weights are placed (first-time PyTorch install takes 1–3 min; click **📄 View Setup Log** to inspect `server_bootstrap.log`). If using a manual server, verify `start_server.ps1` (or `start_server.sh`) is running on the configured host/port.
- **HUD does not appear in-game**: Verify SpireAdvisor is enabled in **Settings → Mods**; on first-ever mod enablement STS2 prompts you to approve mods and restart once. Check `%LOCALAPPDATA%\SpireAdvisor\advisor.log`.
- **Game updated past v0.114.0**: The vocabulary and observation encoder are pinned to STS2 `v0.114.0`. Update the mod & vocab when a new game patch releases.

## License

[MIT](LICENSE)
