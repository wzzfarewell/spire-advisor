#!/usr/bin/env python3
"""Standalone Modelib 0.9.1 Play + Advise runner for Modelib.SpireNet.

Features:
- Connects to Modelib's ``spirenet`` observation adapter plugin (``SNM1`` binary envelope).
- Auto-discovers bare ``.pt`` checkpoints across user/mod/SpireAdvisor folders (zero ``.modelpack`` needed):
    1. ``MODELIB_WEIGHTS`` / ``SPIRENET_CKPT`` (explicit pinned file)
    2. ``SPIRENET_MODELS_DIR`` / ``SPIREADVISOR_MODELS_DIR`` (explicit folder)
    3. ``%APPDATA%/Modelib/spirenet_models/`` (auto-created; survives Workshop updates)
    4. ``<MODELIB_MODEL_DIR>/models/``
    5. ``%LOCALAPPDATA%/SpireAdvisor/models/`` & sibling ``SpireAdvisor/models/`` (automatic sharing)
- Reuses SpireAdvisor's ``infer.AdvisorEngine`` (PublicInputsV2 + Calc3 + Calc4 + UXGuard v6 +
  CycleBan + zero-exec ``data.pkl`` character probing for renamed/Chinese ``.pt`` files).
- Automatically re-negotiates ``adapter.reset_flags`` via Modelib re-``hello`` when switching across
  characters with different observation schemas (e.g. ``795`` / ``6939`` / ``16775963`` / ``33553179``).
- Emits full Modelib 0.9.1 ``advise`` responses (``choice``, ``scores``, ``note``, ``values``,
  ``candidate_values``, ``meta``) and honors F9 ``play_request_options`` (``kinds``, ``auto_gold``, ``auto_relics``).
"""
from __future__ import annotations

import argparse
import logging
import math
import os
import sys
import threading
import time
from pathlib import Path
from typing import Any, Mapping

RUNNER_DIR = Path(__file__).resolve().parent
MOD_DIR = Path(os.environ.get("MODELIB_MODEL_DIR") or RUNNER_DIR.parent).resolve()

if str(RUNNER_DIR) not in sys.path:
    sys.path.insert(0, str(RUNNER_DIR))

import infer as infer_mod  # noqa: E402
from modelib_client import Frame, ModelibClient, ModelibError  # noqa: E402
from spirenet_envelope import (  # noqa: E402
    FLAG_IS_TERMINAL,
    SpireNetEnvelope,
    project_candidate_values_to_modelib,
    select_mapped_action,
    unpack_envelope,
)

log = logging.getLogger("modelib.spirenet")


def _app_data_dir() -> Path:
    if sys.platform == "win32":
        base = os.environ.get("APPDATA") or str(Path.home() / "AppData" / "Roaming")
        return Path(base)
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support"
    return Path(os.environ.get("XDG_CONFIG_HOME") or (Path.home() / ".config"))


def _local_app_data_dir() -> Path:
    if sys.platform == "win32":
        base = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
        return Path(base)
    if sys.platform == "darwin":
        return Path.home() / "Library" / "Application Support"
    return Path(os.environ.get("XDG_DATA_HOME") or (Path.home() / ".local" / "share"))


def default_model_search_dirs(mod_dir: Path | None = None) -> list[Path]:
    """Ordered deduplicated list of directories scanned for bare ``.pt`` checkpoints."""
    root = (mod_dir or MOD_DIR).resolve()
    candidates: list[Path] = []
    for env_key in ("SPIRENET_MODELS_DIR", "SPIREADVISOR_MODELS_DIR"):
        raw = os.environ.get(env_key, "").strip()
        if raw:
            for part in raw.split(os.pathsep):
                if part.strip():
                    candidates.append(Path(part.strip()))

    user_models = _app_data_dir() / "Modelib" / "spirenet_models"
    try:
        user_models.mkdir(parents=True, exist_ok=True)
    except OSError:
        pass
    candidates.append(user_models)
    candidates.append(root / "models")
    candidates.append(_local_app_data_dir() / "SpireAdvisor" / "models")
    candidates.append(root.parent / "SpireAdvisor" / "models")

    out: list[Path] = []
    seen: set[str] = set()
    for p in candidates:
        try:
            key = str(p.resolve()).lower() if sys.platform == "win32" else str(p.resolve())
        except OSError:
            key = str(p).lower() if sys.platform == "win32" else str(p)
        if key not in seen:
            seen.add(key)
            out.append(p)
    return out


def resolve_vocab_dir(explicit: str | None = None, mod_dir: Path | None = None) -> Path:
    root = (mod_dir or MOD_DIR).resolve()
    for cand in (
        explicit,
        os.environ.get("MODELIB_SPIRENET_VOCAB_DIR"),
        os.environ.get("SPIRENET_VOCAB_DIR"),
        str(root / "vocab"),
        str(root.parent / "vocab"),
        str(root.parent / "SpireAdvisor" / "vocab"),
    ):
        if cand and (Path(cand) / "vocab.json").is_file():
            return Path(cand).resolve()
    return (root / "vocab").resolve()


def _find_any_ckpt(dirs: list[Path]) -> Path | None:
    pts: list[Path] = []
    for d in dirs:
        if d.is_dir():
            pts.extend(sorted(p for p in d.glob("*.pt") if p.is_file()))
    return pts[0] if pts else None


def build_engine(
    *,
    ckpt: str | None = None,
    vocab_dir: Path,
    model_dirs: list[Path],
    device: str = "auto",
    weights: str = "ema",
    rules_mode: str = "ckpt",
    ux_guard: bool = True,
    wait_for_models: bool = True,
) -> infer_mod.AdvisorEngine:
    explicit_ckpt = ckpt or os.environ.get("MODELIB_WEIGHTS") or os.environ.get("SPIRENET_CKPT") or ""
    explicit_ckpt = explicit_ckpt.strip()
    primary_dir = model_dirs[0] if model_dirs else (MOD_DIR / "models")
    extra_dirs = model_dirs[1:] if len(model_dirs) > 1 else []

    if explicit_ckpt:
        ckpt_path = Path(explicit_ckpt)
        if not ckpt_path.is_file():
            raise FileNotFoundError(f"Specified SpireNet checkpoint not found: {ckpt_path}")
        return infer_mod.AdvisorEngine(
            ckpt=ckpt_path,
            vocab_dir=vocab_dir,
            models_dir=primary_dir,
            extra_models_dirs=extra_dirs,
            device=device,
            weights=weights,
            rules_mode=rules_mode,
            ux_guard=ux_guard,
            allow_auto_switch=False,
        )

    found = _find_any_ckpt(model_dirs)
    warned = False
    while found is None:
        if not wait_for_models:
            raise FileNotFoundError(
                "No .pt SpireNet weights found. Searched: " + ", ".join(str(d) for d in model_dirs)
            )
        if not warned:
            log.warning(
                "No .pt weights found yet. Download bare .pt weights from "
                "https://github.com/YuuLuo/spirenet/releases and place them in: %s (also scanning: %s)",
                primary_dir,
                ", ".join(str(d) for d in extra_dirs),
            )
            warned = True
        time.sleep(3.0)
        found = _find_any_ckpt(model_dirs)

    log.info("Initializing SpireNet engine with %s (auto-switch across %d dir(s))", found, len(model_dirs))
    return infer_mod.AdvisorEngine(
        ckpt=found,
        vocab_dir=vocab_dir,
        models_dir=primary_dir,
        extra_models_dirs=extra_dirs,
        device=device,
        weights=weights,
        rules_mode=rules_mode,
        ux_guard=ux_guard,
        allow_auto_switch=True,
    )


def _extract_action_arrays(resp: Mapping[str, Any]) -> tuple[list[float], list[float], list[bool], int | None]:
    n_act = int(resp.get("n_actions") or 0)
    raw_logits = [0.0] * n_act
    masked_logits = [float("-inf")] * n_act
    eff_legal = [False] * n_act
    actions = resp.get("actions") or []
    preferred: int | None = None

    for idx, item in enumerate(actions):
        row = int(item["row"])
        if not (0 <= row < n_act):
            continue
        logit = float(item.get("logit", 0.0))
        banned = bool(item.get("banned", False))
        raw_logits[row] = logit
        if not banned:
            eff_legal[row] = True
            masked_logits[row] = logit
            if preferred is None and idx == 0:
                preferred = row
    return raw_logits, masked_logits, eff_legal, preferred


def _build_values_dict(resp: Mapping[str, Any], env: SpireNetEnvelope) -> dict[str, float]:
    values: dict[str, float] = {}
    pwin = resp.get("pwin")
    if isinstance(pwin, (int, float)) and math.isfinite(pwin):
        values["run_win"] = max(0.0, min(1.0, float(pwin)))
    val = resp.get("value")
    if isinstance(val, (int, float)) and math.isfinite(val):
        values["value"] = float(val)
    fp = resp.get("floors_pred")
    if isinstance(fp, (int, float)) and math.isfinite(fp):
        values["floors_pred"] = float(fp)
    hp = resp.get("hp_pred")
    if isinstance(hp, (int, float)) and math.isfinite(hp) and env.meta.get("modelib_kind") == "Combat":
        values["hp_pred"] = float(hp)
    return values


def _build_meta_dict(resp: Mapping[str, Any], tier: str | None = None) -> dict[str, Any]:
    meta: dict[str, Any] = {
        "model": resp.get("model") or "",
        "model_file": resp.get("model_file") or "",
        "model_character": resp.get("model_character"),
        "frame_character": resp.get("frame_character"),
        "character_mismatch": bool(resp.get("character_mismatch", False)),
        "version": resp.get("version"),
        "reset_flags": resp.get("reset_flags"),
    }
    if resp.get("ux_guard_event"):
        meta["ux_guard_event"] = resp.get("ux_guard_event")
    if tier:
        meta["tier"] = tier
    return meta


def _is_unknown_adapter_error(exc: Exception) -> bool:
    msg = str(exc)
    low = msg.lower()
    return (
        "未知的观测适配器" in msg
        or ("unknown" in low and "adapter" in low)
        or ("unsupported" in low and "adapter" in low)
    )


def evaluate_frame(
    engine: infer_mod.AdvisorEngine,
    frame: Frame,
    *,
    req_id: int,
    game: str,
    prev_action: int = -1,
    peek: bool = False,
) -> tuple[str, dict[str, Any]]:
    """Run SpireNet inference on a Modelib ``Frame`` carrying an ``SNM1`` payload.

    Returns:
      - ``("terminal", {})`` for terminal frames
      - ``("reset_flags_mismatch", resp)`` when Modelib needs a re-``hello`` with ``resp["reset_flags"]``
      - ``("ok", payload)`` containing ``selection``, ``resp``, ``values``, ``candidate_values``, ``meta``, ``note``
    """
    env = unpack_envelope(frame.adapter_bytes)
    if env.is_terminal or frame.done:
        return "terminal", {}

    frame_rf_raw = env.meta.get("reset_flags")
    frame_rf = int(frame_rf_raw) if frame_rf_raw is not None else None

    resp = engine.infer(
        req_id=req_id,
        game=game,
        frame_bytes=env.spire_frame_bytes,
        prev_action=prev_action,
        peek=peek,
    )
    if not resp.get("ok"):
        if resp.get("error") == "reset_flags_mismatch":
            return "reset_flags_mismatch", resp
        raise RuntimeError(f"SpireNet infer error: {resp.get('error')}")

    # Even when table counts are identical (e.g. 15131, 16775963, and 33553179 all emit 27 tables),
    # compare the envelope's reset_flags against the active model's reset_flags so any schema/Calc
    # mismatch after an auto-switch or cross-thread model change triggers immediate re-hello.
    model_rf = int(resp["reset_flags"]) if resp.get("reset_flags") is not None else int(engine.model.reset_flags)
    if frame_rf is not None and frame_rf != model_rf:
        return "reset_flags_mismatch", {
            "ok": False,
            "error": "reset_flags_mismatch",
            "reset_flags": model_rf,
            "frame_reset_flags": frame_rf,
            "model_file": resp.get("model_file") or engine.model.ckpt_path.name,
            "model_character": resp.get("model_character"),
            "frame_character": resp.get("frame_character"),
        }

    raw_logits, masked_logits, eff_legal, preferred = _extract_action_arrays(resp)
    sel = select_mapped_action(
        raw_logits=raw_logits,
        masked_logits=masked_logits,
        eff_legal=eff_legal,
        spire_to_modelib=env.spire_to_modelib,
        n_candidates=len(frame.candidates),
        candidates=frame.candidates,
        merged_choice_groups=env.merged_choice_groups,
        preferred_spire_index=preferred,
    )
    if sel.tier == "candidate_fallback":
        log.warning(
            "no SpireNet action mapped to any Modelib candidate (modelib_kind=%s spire_kind=%s "
            "n_spire=%d n_candidates=%d unmapped_spire=%s); falling back to candidate[%d]",
            env.meta.get("modelib_kind"),
            env.meta.get("spire_kind"),
            len(raw_logits),
            len(frame.candidates),
            env.meta.get("unmapped_spire_actions"),
            sel.modelib_index,
        )
    cand_values = project_candidate_values_to_modelib(
        raw_logits=raw_logits,
        masked_logits=masked_logits,
        mapped_spire_probs=sel.mapped_spire_probs,
        spire_to_modelib=env.spire_to_modelib,
        n_candidates=len(frame.candidates),
        merged_choice_groups=env.merged_choice_groups,
        chosen_spire_index=sel.spire_index,
    )
    values = _build_values_dict(resp, env)
    meta = _build_meta_dict(resp, tier=sel.tier)

    parts = [f"{resp.get('model', 'SpireNet')}"]
    if "run_win" in values:
        parts.append(f"P(Win)={values['run_win'] * 100:.1f}%")
    if resp.get("ux_guard_event"):
        parts.append(f"UXGuard:{resp['ux_guard_event']}")
    if resp.get("character_mismatch"):
        parts.append(f"⚠ mismatch({resp.get('frame_character')}!={resp.get('model_character')})")

    return "ok", {
        "selection": sel,
        "resp": resp,
        "values": values,
        "candidate_values": cand_values,
        "meta": meta,
        "note": " | ".join(parts),
    }


def _adapter_spec(reset_flags: int, vocab_dir: Path | None) -> dict[str, Any]:
    spec: dict[str, Any] = {
        "id": "spirenet",
        "reset_flags": int(reset_flags),
    }
    if vocab_dir is not None:
        spec["vocab_dir"] = str(vocab_dir)
    return spec


def run_spirenet_play_loop(
    engine: infer_mod.AdvisorEngine,
    vocab_dir: Path | None,
    *,
    host: str | None = None,
    port: int | None = None,
    poll: float = 0.8,
    stop_event: threading.Event | None = None,
) -> bool:
    """Run the Modelib play loop. Returns False if stopped due to a fatal incompatible Modelib error."""
    caps = ["attach"]
    done: set[tuple[str, int]] = set()
    req_seq = 0

    while stop_event is None or not stop_event.is_set():
        try:
            with ModelibClient(host, port, timeout=900) as c:
                cur_rf = int(engine.model.reset_flags)
                try:
                    c.hello(_adapter_spec(cur_rf, vocab_dir), caps)
                except ModelibError as e:
                    if _is_unknown_adapter_error(e):
                        log.error(
                            "Modelib refused adapter 'spirenet' (%s). Modelib.SpireNet requires Modelib >= 0.10.0 "
                            "(with cross-Mod 'modelib_adapter' plugin support); stopping runner.",
                            e,
                        )
                        if stop_event is not None:
                            stop_event.set()
                        return False
                    raise
                log.info("play connected (adapter=spirenet rf=%d model=%s)", cur_rf, engine.model.ckpt_path.name)

                while stop_event is None or not stop_event.is_set():
                    st = c.status()
                    seed, req_id = st.get("run_seed"), st.get("play_request_id", 0)
                    if (
                        not st.get("has_active_run")
                        or not st.get("play_requested")
                        or not seed
                        or (seed, req_id) in done
                        or st.get("has_active_session")
                    ):
                        time.sleep(poll)
                        continue

                    done.add((seed, req_id))
                    opts = st.get("play_request_options") or {}
                    req_kinds = opts.get("kinds")
                    req_auto_gold = True if opts.get("auto_gold") is None else bool(opts["auto_gold"])
                    req_auto_relics = False if opts.get("auto_relics") is None else bool(opts["auto_relics"])
                    game_key = f"play-{seed}-{req_id}"

                    # Sync reset_flags if another thread (e.g. advise) switched the active model while idle.
                    live_rf = int(engine.model.reset_flags)
                    if live_rf != cur_rf:
                        log.info("syncing play adapter reset_flags %d -> %d (%s)", cur_rf, live_rf, engine.model.ckpt_path.name)
                        cur_rf = live_rf
                        c.hello(_adapter_spec(cur_rf, vocab_dir), caps)

                    log.info("attaching to run %s (kinds=%s)", seed, req_kinds)

                    try:
                        frame = c.attach(
                            auto_gold=req_auto_gold,
                            auto_relics=req_auto_relics,
                            kinds=req_kinds,
                            wait_timeout_ms=600000,
                        )
                        prev_spire_action = -1
                        rf_retries = 0
                        while not frame.done and (stop_event is None or not stop_event.is_set()):
                            req_seq += 1
                            status, payload = evaluate_frame(
                                engine,
                                frame,
                                req_id=req_seq,
                                game=game_key,
                                prev_action=prev_spire_action,
                                peek=False,
                            )
                            if status == "terminal":
                                break
                            if status == "reset_flags_mismatch":
                                want_rf = int(payload["reset_flags"])
                                rf_retries += 1
                                if rf_retries > 2 or want_rf == cur_rf:
                                    raise RuntimeError(f"reset_flags negotiation stuck (cur={cur_rf}, want={want_rf})")
                                log.info("re-negotiating play adapter reset_flags %d -> %d (%s)", cur_rf, want_rf, payload.get("model_file"))
                                try:
                                    c.release()
                                except ModelibError:
                                    pass
                                cur_rf = want_rf
                                c.hello(_adapter_spec(cur_rf, vocab_dir), caps)
                                frame = c.attach(
                                    auto_gold=req_auto_gold,
                                    auto_relics=req_auto_relics,
                                    kinds=req_kinds,
                                    wait_timeout_ms=600000,
                                )
                                prev_spire_action = -1
                                continue

                            resp = payload["resp"]
                            if resp.get("character_mismatch"):
                                log.error(
                                    "play paused due to character/model mismatch (run=%s, loaded=%s/%s, err=%s); "
                                    "releasing control so wrong-character model does not act.",
                                    resp.get("frame_character"),
                                    resp.get("model_character"),
                                    resp.get("model_file"),
                                    resp.get("auto_switch_error"),
                                )
                                break

                            rf_retries = 0
                            sel = payload["selection"]
                            prev_spire_action = -1 if sel.spire_index is None else int(sel.spire_index)
                            frame = c.step(descriptor=frame.candidates[sel.modelib_index], wait_timeout_ms=600000)

                        log.info("run %s ended (%s)", seed, frame.kind)
                    except (ModelibError, ValueError, KeyError, RuntimeError) as e:
                        log.warning("run %s stopped: %s", seed, e)
                    try:
                        c.release()
                    except ModelibError:
                        pass
        except (OSError, ModelibError, RuntimeError, ValueError, KeyError) as e:
            if stop_event is not None and stop_event.is_set():
                return False
            log.warning("play loop connection/error (%s); retrying in 3s", e)
            time.sleep(3.0)
    return True


def run_spirenet_advise_loop(
    engine: infer_mod.AdvisorEngine,
    vocab_dir: Path | None,
    *,
    host: str | None = None,
    port: int | None = None,
    stop_event: threading.Event | None = None,
) -> bool:
    """Run the Modelib advise loop. Returns False if stopped due to a fatal incompatible Modelib error."""
    caps = ["advise"]
    req_seq = 0

    while stop_event is None or not stop_event.is_set():
        try:
            with ModelibClient(host, port, timeout=900) as c:
                cur_rf = int(engine.model.reset_flags)
                try:
                    c.hello(_adapter_spec(cur_rf, vocab_dir), caps)
                except ModelibError as e:
                    if _is_unknown_adapter_error(e):
                        log.error(
                            "Modelib refused adapter 'spirenet' (%s). Modelib.SpireNet requires Modelib >= 0.10.0 "
                            "(with cross-Mod 'modelib_adapter' plugin support); stopping advise loop.",
                            e,
                        )
                        if stop_event is not None:
                            stop_event.set()
                        return False
                    raise
                log.info("advise connected (adapter=spirenet rf=%d model=%s)", cur_rf, engine.model.ckpt_path.name)

                while stop_event is None or not stop_event.is_set():
                    live_rf = int(engine.model.reset_flags)
                    if live_rf != cur_rf:
                        log.info("syncing advise adapter reset_flags %d -> %d (%s)", cur_rf, live_rf, engine.model.ckpt_path.name)
                        cur_rf = live_rf
                        c.hello(_adapter_spec(cur_rf, vocab_dir), caps)

                    frame = c.advice_wait(wait_timeout_ms=30000)
                    if frame is None:
                        continue
                    req_seq += 1
                    req_id_str = ""
                    try:
                        req_id_str = str(frame.header["request_id"])
                        status, payload = evaluate_frame(
                            engine,
                            frame,
                            req_id=req_seq,
                            game=f"advise-{req_id_str}",
                            prev_action=-1,
                            peek=True,
                        )
                        if status == "terminal":
                            continue
                        if status == "reset_flags_mismatch":
                            want_rf = int(payload["reset_flags"])
                            note = f"Switched model to {payload.get('model_file')} (rf={want_rf}); retry advice"
                            try:
                                c.advice(req_id_str, note=note, meta=_build_meta_dict(payload))
                            except ModelibError as e:
                                log.debug("transitional advice reply refused: %s", e)
                            if want_rf != cur_rf:
                                log.info("re-negotiating advise adapter reset_flags %d -> %d (%s)", cur_rf, want_rf, payload.get("model_file"))
                                cur_rf = want_rf
                                c.hello(_adapter_spec(cur_rf, vocab_dir), caps)
                            continue

                        sel = payload["selection"]
                        choice = frame.candidates[sel.modelib_index] if frame.candidates else None
                        c.advice(
                            req_id_str,
                            choice=choice,
                            scores=sel.modelib_scores,
                            note=payload["note"],
                            values=payload["values"] or None,
                            candidate_values=payload["candidate_values"] or None,
                            meta=payload["meta"],
                        )
                    except ModelibError as e:
                        log.debug("advice answer refused: %s", e)
                    except Exception as e:
                        log.warning("advice infer failed: %s", e)
                        if req_id_str:
                            try:
                                c.advice(req_id_str, note=f"SpireNet error: {e}")
                            except ModelibError:
                                pass
        except (OSError, ModelibError, RuntimeError, ValueError, KeyError) as e:
            if stop_event is not None and stop_event.is_set():
                return False
            log.warning("advise loop connection/error (%s); retrying in 3s", e)
            time.sleep(3.0)
    return True


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Modelib.SpireNet 6-role Play + Advise runner")
    parser.add_argument("--ckpt", default="")
    parser.add_argument("--vocab-dir", default="")
    parser.add_argument("--host", default=None)
    parser.add_argument("--port", type=int, default=None)
    parser.add_argument("--device", default=os.environ.get("SPIRENET_DEVICE", "auto"))
    parser.add_argument("--weights", choices=("ema", "online"), default=os.environ.get("SPIRENET_WEIGHTS", "ema"))
    parser.add_argument("--rules-mode", choices=("ckpt", "free", "mask", "teach"), default="ckpt")
    parser.add_argument("--no-ux-guard", action="store_true")
    parser.add_argument("--roles", default=os.environ.get("MODELIB_MODEL_ROLES", "play,advise"))
    args = parser.parse_args(argv)

    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
        stream=sys.stdout,
    )

    vocab_dir = resolve_vocab_dir(args.vocab_dir or None)
    # Only pass explicit vocab_dir over TCP when explicitly configured; otherwise let the adapter
    # auto-discover its own bundled ModManager vocab/ directory.
    hello_vocab_dir = vocab_dir if (args.vocab_dir or os.environ.get("MODELIB_SPIRENET_VOCAB_DIR")) else None
    model_dirs = default_model_search_dirs()
    engine = build_engine(
        ckpt=args.ckpt or None,
        vocab_dir=vocab_dir,
        model_dirs=model_dirs,
        device=args.device,
        weights=args.weights,
        rules_mode=args.rules_mode,
        ux_guard=not args.no_ux_guard,
        wait_for_models=True,
    )

    stop_event = threading.Event()
    roles = [r.strip().lower() for r in args.roles.split(",") if r.strip()]
    advise_ok = [True]
    advise_thread: threading.Thread | None = None
    if "advise" in roles:
        def _advise_entry() -> None:
            advise_ok[0] = run_spirenet_advise_loop(
                engine, hello_vocab_dir, host=args.host, port=args.port, stop_event=stop_event
            )
        advise_thread = threading.Thread(
            target=_advise_entry,
            name="spirenet-advise",
            daemon=True,
        )
        advise_thread.start()

    if "play" in roles:
        play_ok = run_spirenet_play_loop(
            engine, hello_vocab_dir, host=args.host, port=args.port, stop_event=stop_event
        )
        if not play_ok or not advise_ok[0]:
            return 2
    else:
        stop_event.wait()
        if advise_thread is not None:
            advise_thread.join(timeout=2.0)
        if not advise_ok[0]:
            return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
