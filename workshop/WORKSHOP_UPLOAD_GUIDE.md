# Slay the Spire 2 (v0.114.0) Steam Workshop Upload Guide — SpireAdvisor v1.7.0

This guide documents the **ground-truth mod loading & Steam Workshop specifications** verified directly against `sts2.dll` (`v0.114.0`) alongside Mega Crit's official **`sts2-mod-uploader`** (`ModUploader.exe`) workflow.

---

## 1. Exact STS2 v0.114.0 Modding & Workshop Architecture (Verified from `sts2.dll`)

### 1.1 No Built-in In-Game Uploader
Decompilation of `MegaCrit.Sts2.Core.Nodes.Screens.ModdingScreen.NModdingScreen` confirms that Slay the Spire 2's Settings → Mods screen exposes only two external links:
- **Get Mods** → `https://steamcommunity.com/app/2868840/workshop/` (Steam App ID **`2868840`**)
- **Make Mods** → `https://github.com/Alchyr/ModTemplate-StS2`

Uploading to Steam Workshop is performed externally using Mega Crit's official CLI tool **`sts2-mod-uploader`** (`ModUploader.exe`, available from Mega Crit's GitHub repository `megacrit/sts2-mod-uploader`) or community GUI wrappers such as `sts2-mod-uploader-ui`.

### 1.2 Exact Manifest Schema (`MegaCrit.Sts2.Core.Modding.ModManifest`)
> **Important:** Older early-access guides mention `mod_manifest.json` and `pck_name`. In **v0.114.0**, `ModManager.ReadModsInDirRecursive` scans all `*.json` files recursively inside both `<GameDir>/mods/` and Steam Workshop folders (`steamapps/workshop/content/2868840/<PublishedFileId>/`) and deserializes any JSON containing an `id` field into `ModManifest`:

```json
{
  "id": "SpireAdvisor",
  "name": "SpireAdvisor — AI Advisor & Auto-Play",
  "author": "YuuLuo",
  "description": "Real-time AI decision advisor & watchable auto-play for Slay the Spire 2 (v0.114.0)...",
  "version": "1.7.0",
  "has_pck": false,
  "has_dll": true,
  "dependencies": [],
  "affects_gameplay": false,
  "min_game_version": "0.114.0"
}
```

| Field | Type | STS2 v0.114.0 Loader Behavior |
|---|---|---|
| `id` | `string` (required) | Unique mod ID. **Never change after publishing.** Dictates exact filenames `<id>.dll` and `<id>.pck`, plus Godot resource namespace `res://<id>/...`. |
| `name` | `string` | Display title shown in Settings → Mods. |
| `author` | `string` | Author label shown in Settings → Mods. |
| `description` | `string` | Description text shown in Settings → Mods (supports Godot BBCode `[gold]...[/gold]`). |
| `version` | `string` | Semantic version (`major.minor.patch`). Used when resolving duplicates between local `mods/` and Steam Workshop (higher semver wins; on equal version, local `mods/` wins). |
| `has_pck` | `bool` | If `true`, loads `<modDir>/<id>.pck` via `ProjectSettings.LoadResourcePack(...)`. **Not required for code-only/HUD mods** — `has_pck: false` loads cleanly with zero Godot `.pck` export needed! |
| `has_dll` | `bool` | If `true`, loads `<modDir>/<id>.dll` via `AssemblyLoadContext.LoadFromAssemblyPath(...)`, then invokes static methods tagged with `[ModInitializer("Init")]`. |
| `dependencies` | `array` | Array of `{"id": "...", "min_version": "..."}` objects (legacy string arrays trigger `MOD_ERROR.MIGRATION_REQUIRED`). Empty `[]` for SpireAdvisor. |
| `affects_gameplay` | `bool` | Defaults to `true` in `ModManifest` if omitted! Setting `false` marks SpireAdvisor as a non-gameplay-altering utility mod. |
| `min_game_version` | `string` | Checked via `SemanticVersion` against `release_info.json`. Prevents loading on older incompatible game builds (`MOD_ERROR.GAME_VERSION_UNSUPPORTED`). |

Non-manifest JSON files inside the mod directory (such as `vocab/vocab.json`, `vocab/catalog.json`, `vocab/v01131/*.json`, and `SpireAdvisor.config.json`) have no `id`/`name`/`author`/`description`/`version` fields, so `ModManager.ReadModManifest` skips them silently with a benign info log.

### 1.3 `.pck` vs `.dll` & In-Game Mod Icon (`mod_image.png`)
- **Steam Workshop thumbnail** (`image.png` in the `sts2-mod-uploader` workspace root) is completely separate from the in-game Mods menu icon.
- In-game, `NModInfoContainer.Fill` optionally displays `res://<id>/mod_image.png` if a `.pck` provides that imported Godot `Texture2D`. With `"has_pck": false`, STS2 simply skips the in-game texture gracefully without any warning or error.

### 1.4 Steam Branch Support & Local Workshop Testing
- `ModManager.CheckSteamBranchSupport()` queries `SteamUGC.GetSupportedGameVersionData` against STS2's Steam branches: `"public"`, `"public-beta"`, `"private-*"`, `"dev-test"`. If no branch restriction is set on the Workshop item, all branches are accepted.
- STS2 also supports local Workshop simulation: copying `workshop/upload/content/` into `<GameDir>/mods_STEAMTEST/SpireAdvisor/` loads it with `ModSource.SteamWorkshop`.

---

## 2. Steam Workshop Workspace Layout & Constraints

Mega Crit's `sts2-mod-uploader` (`ModUploader.exe`) expects this exact workspace layout (generated automatically at `workshop/upload/` by `scripts/package_workshop.ps1`):

```text
workshop/upload/
├── workshop.json          # Steam Workshop title, BBCode description, visibility, tags, changeNote
├── image.png              # Steam Workshop cover image (STRICTLY < 1 MB! 512x512 PNG provided)
├── previews/              # Cleaned every run; additional gallery images (uploaded by ModUploader v0.2.0+)
│   └── 01_showcase.png    # 1280x720 showcase banner (< 1 MB)
├── mod_id.txt             # Auto-created by ModUploader.exe after first upload (tracks PublishedFileId)
└── content/               # Exact payload downloaded to steamapps/workshop/content/2868840/<id>/ (~4.5 MB)
    ├── SpireAdvisor.dll   # Managed .NET 9 assembly (Windows + macOS)
    ├── SpireAdvisor.json  # ModManifest (id = "SpireAdvisor", version = "1.7.0", min_game_version = "0.114.0")
    ├── server/            # Clean Python inference sidecar (zero __pycache__/*.pyc/*.log!)
    │   ├── advisor_server.py
    │   ├── infer.py
    │   ├── protocol.py
    │   ├── ux_guard.py
    │   ├── requirements.txt
    │   ├── start_server.ps1
    │   ├── start_server.sh
    │   └── spire/         # Pure-Python SpireNet + Wave3Ult (Calc5/Calc6/MacroObs/CombatTacticalV2/PileForecast/CrystalMechV2/OrbControlV1) + legacy modules
    └── vocab/
        ├── vocab.json
        ├── catalog.json
        ├── removal-ratings.json
        ├── fair-localization-eng.json
        └── v01131/        # Compatibility tables for older v1.1 checkpoints
            ├── vocab.json
            ├── catalog.json
            └── removal-ratings.json
```

### Image Specifications
- **Workshop Cover (`image.png`)**: `workshop/images/workshop_cover.png` → **512 × 512 px**, PNG, **strictly < 1 MB** (Steam's hard backend limit for `SetItemPreview`).
- **Workshop Gallery Screenshot #1 (`previews/01_showcase.png`)**: `workshop/images/workshop_banner_16x9.png` → **1280 × 720 px** (16:9), PNG, **< 1 MB**. Staged automatically by `package_workshop.ps1`.

### Recommended Workshop Tags
- `Quality of Life`
- `UI`

---

## 3. Bundled Zero-Python Server & Persistence Design

1. **Bundle lean server source, NEVER `.pt` weights or Python binaries in Steam Workshop**: Keeping `content/` at ~4.5 MB (strictly purging `__pycache__`, `*.pyc`, `*.pyo`, `*.log`, `SpireAdvisor.config.json`) ensures fast downloads across Windows & macOS and avoids Steam file-size issues.
2. **Zero-Python first-run bootstrap**: On game launch, `ManagedServer` spawns `server/start_server.ps1` (Windows, guarded by a `KILL_ON_JOB_CLOSE` Job Object + `--parent-pid` watchdog) or `server/start_server.sh` (macOS/Linux). If no 64-bit Python 3.10–3.13 is installed, it automatically downloads an isolated **~11 MB** portable Python 3.11 runtime into `~/.spireadvisor/py311` (Windows) or `~/.spireadvisor/python` (macOS/Linux), guarded by `.bootstrap.lock` with self-healing venv/pip recovery.
3. **Config & model weight survival across Workshop updates**: When `SpireAdvisor.dll` is loaded from `.../steamapps/workshop/content/2868840/<id>/`, `Entry.cs` automatically stores `SpireAdvisor.config.json`, logs, and `models/` in `%LOCALAPPDATA%\SpireAdvisor\` (Windows) or `~/Library/Application Support/SpireAdvisor/` (macOS), so Steam Workshop updates **never wipe user hotkeys, delays, HUD coordinates, or downloaded `.pt` checkpoints**.
4. **First-time modded save safety**: STS2 itself automatically copies unmodded saves to a separate `modded/` directory on first modded launch (`ModManager.CopyUnmoddedSaveFilesIfNeeded`). SpireAdvisor never touches save files.

---

## 4. Step-by-Step Upload Checklist (v1.7.0)

1. **Build & stage the Workshop workspace**:
   ```powershell
   # Chinese Workshop description (preserves visibility if mod_id.txt exists, else private)
   powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang zh

   # Or English Workshop description
   powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang en
   ```
2. **Verify `workshop\upload\` contents**:
   - Confirm `content\SpireAdvisor.dll`, `content\SpireAdvisor.json` (`version = "1.7.0"`), `content\server\spire\{structured_obs,public_inputs_v2,pubv2_rms,fool_mech,crystal_mech_v2,combat_tactical_v2,pile_forecast_v1,macro_obs_v1,calc5_inputs,calc6_inputs,orb_control_v1}.py`, `content\vocab\*`, and `content\vocab\v01131\*` are present.
   - Confirm zero `__pycache__`, `*.pyc`, `*.log`, or `SpireAdvisor.config.json` files exist inside `content\`.
   - Confirm `image.png` and `previews\01_showcase.png` are `< 1,048,576` bytes.
   - Review `workshop.json` (`title`, `description` < 8000 UTF-8 bytes, `tags`, `visibility`, `changeNote`).
3. **Ensure Steam desktop client is running** and logged into the publisher account, with Mega Crit's `ModUploader.exe` ready.
4. **Upload**:
   ```powershell
   ModUploader.exe upload -w "<path-to-spire-advisor>\workshop\upload"
   ```
   - `ModUploader.exe` reads `workshop\upload\mod_id.txt` to update the existing Workshop item (or creates `mod_id.txt` on first publish). **Back up `mod_id.txt`**!
5. **Verify on Steam Workshop**:
   - Check the Workshop page (`https://steamcommunity.com/sharedfiles/filedetails/?id=<mod_id>`), verify localized descriptions (`description_zh.txt` / `description_en.txt`), and test subscribing cleanly on STS2 v0.114.0.
