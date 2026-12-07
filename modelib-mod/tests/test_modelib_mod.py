"""End-to-end automated tests for Modelib.SpireNet (standalone adapter plugin + 6-role bare-.pt runner).

Always uses ephemeral localhost ports (port 0) — never touches 47800/47801.
Tests manifest hygiene, launcher script syntax, Modelib 0.9.1 advice/play wire protocol,
multi-directory bare-.pt discovery, and live cross-character reset_flags re-negotiation.
"""
from __future__ import annotations

import json
import math
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any

import pytest

REPO_DIR = Path(__file__).resolve().parent.parent.parent
MOD_SRC_DIR = REPO_DIR / "modelib-mod"
RUNNER_DIR = MOD_SRC_DIR / "runner"
SERVER_DIR = REPO_DIR / "server"
VOCAB_DIR = REPO_DIR / "vocab"
DIST_MOD_DIR = REPO_DIR / "dist" / "Modelib.SpireNet"

for p in (str(REPO_DIR), str(RUNNER_DIR), str(SERVER_DIR)):
    if p not in sys.path:
        sys.path.insert(0, p)

import spirenet_modelib_runner as runner  # noqa: E402
from spirenet_envelope import pack_envelope, unpack_envelope  # noqa: E402
from server.tests.test_server import _pack_obs_frame, _save_synthetic_ckpt  # noqa: E402
from spire.vocab import Catalog, Vocab  # noqa: E402
from spire import schema as S  # noqa: E402


class _MockModelibBridge:
    """Minimal Modelib 0.9.1 loopback TCP server (port 0) testing play + advise + re-hello reset_flags."""

    def __init__(self, frame_factory: Any) -> None:
        self.frame_factory = frame_factory
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(8)
        self.port = self.sock.getsockname()[1]
        self.stop_event = threading.Event()
        self.hellos: list[dict[str, Any]] = []
        self.advices: list[dict[str, Any]] = []
        self.steps: list[dict[str, Any]] = []
        self.releases = 0
        self._lock = threading.Lock()
        self._pending_advice: list[str] = []
        self._play_requested = False
        self._play_req_id = 0
        self._run_seed = "SEEDTEST01"
        self._play_step_count = 0
        self._play_max_steps = 2
        self._thread = threading.Thread(target=self._accept_loop, daemon=True)
        self._thread.start()

    def queue_advice(self, req_id: str) -> None:
        with self._lock:
            self._pending_advice.append(req_id)

    def request_play(self, *, seed: str = "SEEDTEST01", max_steps: int = 2) -> None:
        with self._lock:
            self._run_seed = seed
            self._play_req_id += 1
            self._play_step_count = 0
            self._play_max_steps = max_steps
            self._play_requested = True

    def close(self) -> None:
        self.stop_event.set()
        try:
            self.sock.close()
        except OSError:
            pass

    def _accept_loop(self) -> None:
        self.sock.settimeout(0.2)
        while not self.stop_event.is_set():
            try:
                conn, _ = self.sock.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            threading.Thread(target=self._handle_conn, args=(conn,), daemon=True).start()

    @staticmethod
    def _send_reply(conn: socket.socket, kind: int, body: bytes) -> None:
        payload = bytes([kind]) + body
        conn.sendall(struct.pack("<i", len(payload)) + payload)

    def _send_json(self, conn: socket.socket, obj: dict[str, Any]) -> None:
        self._send_reply(conn, 0, json.dumps(obj, ensure_ascii=False).encode("utf-8"))

    def _send_frame(self, conn: socket.socket, header: dict[str, Any], adapter_bytes: bytes) -> None:
        hb = json.dumps(header, ensure_ascii=False).encode("utf-8")
        body = struct.pack("<i", len(hb)) + hb + adapter_bytes
        self._send_reply(conn, 1, body)

    def _handle_conn(self, conn: socket.socket) -> None:
        cur_rf = 16775963
        buf = b""
        conn.settimeout(0.5)
        try:
            while not self.stop_event.is_set():
                while b"\n" not in buf:
                    try:
                        chunk = conn.recv(65536)
                    except socket.timeout:
                        if self.stop_event.is_set():
                            return
                        continue
                    if not chunk:
                        return
                    buf += chunk
                line, buf = buf.split(b"\n", 1)
                if not line.strip():
                    continue
                req = json.loads(line.decode("utf-8"))
                op = req.get("op")
                if op == "hello":
                    adapter = req.get("adapter") or {}
                    cur_rf = int(adapter.get("reset_flags", 15131))
                    with self._lock:
                        self.hellos.append(req)
                    self._send_json(conn, {
                        "protocol": "modelib/1",
                        "bridge_version": "0.9.1",
                        "adapter": {"id": adapter.get("id", "spirenet"), "info": {"reset_flags": cur_rf}},
                        "granted": req.get("capabilities", []),
                    })
                elif op == "status":
                    with self._lock:
                        self._send_json(conn, {
                            "has_active_run": True,
                            "has_active_session": False,
                            "run_seed": self._run_seed,
                            "play_requested": self._play_requested,
                            "play_request_id": self._play_req_id,
                            "play_request_options": {"kinds": None, "auto_gold": True, "auto_relics": False},
                        })
                elif op == "attach":
                    header, ad_bytes = self.frame_factory(cur_rf, False, None, 0)
                    self._send_frame(conn, header, ad_bytes)
                elif op == "step":
                    with self._lock:
                        self.steps.append(req)
                        self._play_step_count += 1
                        done = self._play_step_count >= self._play_max_steps
                        step_no = self._play_step_count
                        if done:
                            self._play_requested = False
                    if done:
                        header = {"decision": {"kind": "GameOver"}, "candidates": []}
                        self._send_frame(conn, header, pack_envelope(b"", {"modelib_kind": "GameOver"}, flags=1))
                    else:
                        header, ad_bytes = self.frame_factory(cur_rf, False, None, step_no)
                        self._send_frame(conn, header, ad_bytes)
                elif op == "release":
                    with self._lock:
                        self.releases += 1
                    self._send_json(conn, {"ok": True})
                elif op == "advice_wait":
                    deadline = time.monotonic() + 0.5
                    rid = None
                    while time.monotonic() < deadline and not self.stop_event.is_set():
                        with self._lock:
                            if self._pending_advice:
                                rid = self._pending_advice.pop(0)
                                break
                        time.sleep(0.02)
                    if rid is None:
                        self._send_json(conn, {"timeout": True})
                    else:
                        header, ad_bytes = self.frame_factory(cur_rf, True, rid, 0)
                        self._send_frame(conn, header, ad_bytes)
                elif op == "advice":
                    with self._lock:
                        self.advices.append(req)
                    self._send_json(conn, {"ok": True})
                else:
                    self._send_reply(conn, 2, f"unknown op {op}".encode("utf-8"))
        except OSError:
            pass
        finally:
            try:
                conn.close()
            except OSError:
                pass


def test_manifest_and_launchers_hygiene() -> None:
    manifest = json.loads((MOD_SRC_DIR / "Modelib.SpireNet.json").read_text(encoding="utf-8"))
    assert manifest["id"] == "Modelib.SpireNet"
    assert manifest["has_dll"] is False
    assert manifest["has_pck"] is False
    assert manifest["dependencies"] == [{"id": "Modelib", "min_version": "0.10.0"}]
    assert manifest["modelib_adapter"]["assembly"] == "adapter/SpireNetAdapter.dll"
    m = manifest["modelib_model"]
    assert m["id"] == "spirenet"
    assert set(m["roles"]) == {"play", "advise"}
    assert set(m["characters"]) == {"IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL"}
    assert "weights" not in m  # weight-free bare-.pt discovery

    sh_bytes = (RUNNER_DIR / "launch.sh").read_bytes()
    assert b"\r" not in sh_bytes, "launch.sh must use LF line endings"
    assert "--trusted-host" not in sh_bytes.decode("utf-8"), "launch.sh must not disable TLS verification"

    ps1 = RUNNER_DIR / "launch.ps1"
    assert "--trusted-host" not in ps1.read_text(encoding="utf-8"), "launch.ps1 must not disable TLS verification"
    if sys.platform == "win32":
        res = subprocess.run(
            [
                "powershell.exe",
                "-NoProfile",
                "-Command",
                f"$t=$null;$e=$null;[void][System.Management.Automation.Language.Parser]::ParseFile('{ps1}',[ref]$t,[ref]$e);if($e.Count -gt 0){{$e|Write-Error;exit 1}}",
            ],
            capture_output=True,
            text=True,
            timeout=20,
        )
        assert res.returncode == 0, res.stderr

    # Verify THIRD_PARTY_NOTICES.md carries verbatim MIT notice and copyright line for modelib_client.py.
    notices = (MOD_SRC_DIR / "THIRD_PARTY_NOTICES.md").read_text(encoding="utf-8")
    assert "Copyright (c) 2026 iRyougi and contributors" in notices
    assert "Permission is hereby granted, free of charge" in notices
    assert "THE SOFTWARE IS PROVIDED \"AS IS\"" in notices

    # If dist/Modelib.SpireNet is staged, verify required layout and zero leaks.
    if DIST_MOD_DIR.is_dir():
        assert (DIST_MOD_DIR / "adapter" / "SpireNetAdapter.dll").is_file()
        assert (DIST_MOD_DIR / "runner" / "infer.py").is_file()
        assert (DIST_MOD_DIR / "runner" / "mirror_probe.py").is_file()
        assert (DIST_MOD_DIR / "vocab" / "vocab.json").is_file()
        assert not list(DIST_MOD_DIR.rglob("*.pt"))
        assert not list(DIST_MOD_DIR.rglob("__pycache__"))
        assert not list(DIST_MOD_DIR.rglob("Modelib.dll"))


def test_runner_multi_dir_auto_switch_and_dynamic_reset_flags_e2e(tmp_path: Path) -> None:
    vocab = Vocab.load(VOCAB_DIR / "vocab.json")
    catalog = Catalog.load(VOCAB_DIR / "catalog.json", vocab)

    dir_a = tmp_path / "user_models"
    dir_b = tmp_path / "advisor_models"
    dir_a.mkdir()
    dir_b.mkdir()

    # Role 1 in dir_a: IRONCLAD with Calc3 (16775963, 27 tables)
    ck_iron = dir_a / "IRONCLAD-S49-v100-ema.pt"
    _save_synthetic_ckpt(
        ck_iron, version=100, forecast=True, calc=True, route_summary=True,
        known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
        vocab=vocab, catalog=catalog,
    )
    # Role 2 in dir_b: SILENT with legacy v2.0 (795, 20 tables) -> requires re-hello reset_flags negotiation!
    ck_silent = dir_b / "SILENT-S35v3-v200-ema.pt"
    _save_synthetic_ckpt(
        ck_silent, version=200, forecast=True, calc=True, route_summary=True,
        known_draw_positions=False, structured_obs=False, public_inputs_v2=False,
        vocab=vocab, catalog=catalog,
    )

    engine = runner.build_engine(
        vocab_dir=VOCAB_DIR,
        model_dirs=[dir_a, dir_b],
        device="cpu",
        wait_for_models=False,
    )
    # Startup loaded IRONCLAD (16775963)
    assert engine.model.reset_flags == 16775963

    silent_cid = vocab["character"].entries.index("SILENT")
    strike_id = vocab["card"].entries.index("STRIKE_SILENT")

    def _frame_factory(rf: int, is_advise: bool, req_id: str | None, step_no: int) -> tuple[dict[str, Any], bytes]:
        include_sr = bool(rf & int(S.ResetFlag.STRUCTURED_REFS))
        include_pv2 = bool(rf & int(S.ResetFlag.PUBLIC_INPUTS_V2))
        spob = _pack_obs_frame(
            vocab_hash=vocab.hash,
            catalog_hash=catalog.hash,
            episode_id=1,
            step_id=step_no + 1,
            kind=int(S.Kind.COMBAT),
            in_combat=True,
            seats=[(0, silent_cid, 0)],
            cards=[(int(S.Zone.HAND), 0, 1, strike_id, 0)],
            map_nodes=1,
            actions=[
                (int(S.Verb.PLAY_CARD), 0, int(S.Table.CARDS), 0),
                (int(S.Verb.END_TURN), 0, 0, 0),
            ],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=include_sr,
            include_public_v2=include_pv2,
        )
        cands = [
            {"kind": "PlayCard", "a": {"t": "card", "id": "STRIKE_SILENT", "upgrade": 0, "pile": "Hand", "pos": 0}, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
            {"kind": "EndTurn", "a": None, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
        ]
        meta = {
            "version": 1,
            "modelib_kind": "Combat",
            "spire_kind": "Combat",
            "spire_sub_kind": 0,
            "reset_flags": rf,
            "n_modelib_choices": 2,
            "n_spire_actions": 2,
            "spire_to_modelib": [0, 1],
            "merged_choice_groups": {},
            "unmapped_spire_actions": [],
            "unmapped_modelib_choices": [],
            "episode_id": 1,
            "step_id": step_no + 1,
            "vocab_hash": vocab.hash,
            "catalog_hash": catalog.hash,
        }
        header: dict[str, Any] = {
            "decision": {"kind": "Combat"},
            "candidates": cands,
        }
        if is_advise and req_id is not None:
            header["advice"] = True
            header["request_id"] = req_id
        return header, pack_envelope(spob, meta)

    bridge = _MockModelibBridge(_frame_factory)
    try:
        # 1. Test advise loop: starts at rf=16775963, sees SILENT frame -> auto-switches to SILENT (795),
        #    re-hellos with rf=795, and second advice request returns full Modelib 0.9.1 6-field answer!
        t_adv = threading.Thread(
            target=runner.run_spirenet_advise_loop,
            args=(engine, VOCAB_DIR),
            kwargs={"host": "127.0.0.1", "port": bridge.port},
            daemon=True,
        )
        t_adv.start()
        deadline = time.monotonic() + 5.0
        while not bridge.hellos and time.monotonic() < deadline:
            time.sleep(0.02)
        assert len(bridge.hellos) >= 1

        bridge.queue_advice("adv-1")
        deadline = time.monotonic() + 5.0
        while len(bridge.advices) < 1 and time.monotonic() < deadline:
            time.sleep(0.02)
        assert len(bridge.advices) == 1
        # Wait briefly for re-hello with rf=795
        deadline = time.monotonic() + 5.0
        while not any(h["adapter"]["reset_flags"] == 795 for h in bridge.hellos) and time.monotonic() < deadline:
            time.sleep(0.02)
        assert any(h["adapter"]["reset_flags"] == 795 for h in bridge.hellos)

        bridge.queue_advice("adv-2")
        deadline = time.monotonic() + 5.0
        while len(bridge.advices) < 2 and time.monotonic() < deadline:
            time.sleep(0.02)
        ans = bridge.advices[1]
        assert ans["request_id"] == "adv-2"
        assert ans["choice"] in (
            {"kind": "PlayCard", "a": {"t": "card", "id": "STRIKE_SILENT", "upgrade": 0, "pile": "Hand", "pos": 0}, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
            {"kind": "EndTurn", "a": None, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
        )
        assert len(ans["scores"]) == 2
        assert abs(sum(ans["scores"]) - 1.0) < 1e-4
        assert "run_win" in ans["values"] and 0.0 <= ans["values"]["run_win"] <= 1.0
        assert len(ans["candidate_values"]) == 2
        assert all(cv is not None and math.isfinite(cv["logit"]) for cv in ans["candidate_values"])
        assert ans["meta"]["model_character"] == "SILENT"
        assert ans["meta"]["character_mismatch"] is False
        assert ans["meta"]["reset_flags"] == 795

        # 2. Test play loop: reset engine back to IRONCLAD (16775963), play loop attaches to SILENT run,
        #    automatically detects reset_flags_mismatch, releases, re-hellos with 795, re-attaches, and completes!
        engine.reload_model(ck_iron)
        assert engine.model.reset_flags == 16775963
        t_play = threading.Thread(
            target=runner.run_spirenet_play_loop,
            args=(engine, VOCAB_DIR),
            kwargs={"host": "127.0.0.1", "port": bridge.port, "poll": 0.05},
            daemon=True,
        )
        t_play.start()
        bridge.request_play(seed="SILENTRUN99", max_steps=2)
        deadline = time.monotonic() + 8.0
        while len(bridge.steps) < 2 and time.monotonic() < deadline:
            time.sleep(0.05)
        assert len(bridge.steps) == 2
        assert bridge.releases >= 1
    finally:
        bridge.close()


def test_play_pauses_on_character_mismatch_and_same_table_calc4_to_calc3_rehello(tmp_path: Path) -> None:
    """Verify play pauses on character mismatch and re-negotiates reset_flags across equal-table Calc4/Calc3 switches."""
    import torch

    vocab = Vocab.load(VOCAB_DIR / "vocab.json")
    catalog = Catalog.load(VOCAB_DIR / "catalog.json", vocab)

    # 1. Only IRONCLAD weight present, run is SILENT -> play MUST NOT step, MUST release!
    only_iron_dir = tmp_path / "only_iron"
    only_iron_dir.mkdir()
    ck_iron_c4 = only_iron_dir / "IRONCLAD-S49-v100-ema.pt"
    _save_synthetic_ckpt(
        ck_iron_c4, version=100, forecast=True, calc=True, route_summary=True,
        known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
        vocab=vocab, catalog=catalog,
    )
    # Mark IRONCLAD ckpt as Calc4 (33553179) via extra["actor_reset_flags"]
    raw_c4 = torch.load(ck_iron_c4, map_location="cpu", weights_only=True)
    raw_c4.setdefault("extra", {})["actor_reset_flags"] = 33553179
    torch.save(raw_c4, ck_iron_c4)

    silent_cid = vocab["character"].entries.index("SILENT")
    strike_id = vocab["card"].entries.index("STRIKE_SILENT")

    def _make_27tbl_frame(rf: int, is_advise: bool, req_id: str | None, step_no: int) -> tuple[dict[str, Any], bytes]:
        spob = _pack_obs_frame(
            vocab_hash=vocab.hash,
            catalog_hash=catalog.hash,
            episode_id=1,
            step_id=step_no + 1,
            kind=int(S.Kind.COMBAT),
            in_combat=True,
            seats=[(0, silent_cid, 0)],
            cards=[(int(S.Zone.HAND), 0, 1, strike_id, 0)],
            map_nodes=1,
            actions=[
                (int(S.Verb.PLAY_CARD), 0, int(S.Table.CARDS), 0),
                (int(S.Verb.END_TURN), 0, 0, 0),
            ],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=True,
            include_public_v2=True,
        )
        cands = [
            {"kind": "PlayCard", "a": {"t": "card", "id": "STRIKE_SILENT", "upgrade": 0, "pile": "Hand", "pos": 0}, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
            {"kind": "EndTurn", "a": None, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
        ]
        meta = {
            "version": 1,
            "modelib_kind": "Combat",
            "spire_kind": "Combat",
            "spire_sub_kind": 0,
            "reset_flags": rf,
            "n_modelib_choices": 2,
            "n_spire_actions": 2,
            "spire_to_modelib": [0, 1],
            "merged_choice_groups": {},
            "unmapped_spire_actions": [],
            "unmapped_modelib_choices": [],
            "episode_id": 1,
            "step_id": step_no + 1,
            "vocab_hash": vocab.hash,
            "catalog_hash": catalog.hash,
        }
        header: dict[str, Any] = {"decision": {"kind": "Combat"}, "candidates": cands}
        if is_advise and req_id is not None:
            header["advice"] = True
            header["request_id"] = req_id
        return header, pack_envelope(spob, meta)

    eng_mismatch = runner.build_engine(
        vocab_dir=VOCAB_DIR, model_dirs=[only_iron_dir], device="cpu", wait_for_models=False
    )
    assert eng_mismatch.model.reset_flags == 33553179

    bridge1 = _MockModelibBridge(_make_27tbl_frame)
    stop1 = threading.Event()
    try:
        t1 = threading.Thread(
            target=runner.run_spirenet_play_loop,
            args=(eng_mismatch, VOCAB_DIR),
            kwargs={"host": "127.0.0.1", "port": bridge1.port, "poll": 0.05, "stop_event": stop1},
            daemon=True,
        )
        t1.start()
        bridge1.request_play(seed="MISMATCH01", max_steps=2)
        deadline = time.monotonic() + 5.0
        while bridge1.releases < 1 and time.monotonic() < deadline:
            time.sleep(0.05)
        time.sleep(0.15)
        assert bridge1.releases >= 1, "Play loop must release control on character mismatch"
        assert len(bridge1.steps) == 0, f"Wrong-character model must NOT step, got {bridge1.steps}"
    finally:
        stop1.set()
        bridge1.close()

    # 2. Add SILENT Calc3 (16775963) alongside IRONCLAD Calc4 (33553179) — IDENTICAL 27 tables!
    #    Runner starts on IRONCLAD (33553179), sees SILENT frame encoded at 33553179 -> auto-switches to 16775963
    #    and MUST immediately re-hello with 16775963 even though table count is unchanged!
    ck_silent_c3 = only_iron_dir / "SILENT-S35v3-v200-ema.pt"
    _save_synthetic_ckpt(
        ck_silent_c3, version=200, forecast=True, calc=True, route_summary=True,
        known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
        vocab=vocab, catalog=catalog,
    )
    eng_c4_to_c3 = runner.build_engine(
        vocab_dir=VOCAB_DIR, model_dirs=[only_iron_dir], device="cpu", wait_for_models=False
    )
    eng_c4_to_c3.reload_model(ck_iron_c4)
    assert eng_c4_to_c3.model.reset_flags == 33553179

    bridge2 = _MockModelibBridge(_make_27tbl_frame)
    stop2 = threading.Event()
    try:
        t2 = threading.Thread(
            target=runner.run_spirenet_play_loop,
            args=(eng_c4_to_c3, VOCAB_DIR),
            kwargs={"host": "127.0.0.1", "port": bridge2.port, "poll": 0.05, "stop_event": stop2},
            daemon=True,
        )
        t2.start()
        bridge2.request_play(seed="CALC4TO3", max_steps=2)
        deadline = time.monotonic() + 8.0
        while len(bridge2.steps) < 2 and time.monotonic() < deadline:
            time.sleep(0.05)
        rfs = [h["adapter"]["reset_flags"] for h in bridge2.hellos]
        assert 33553179 in rfs and 16775963 in rfs, f"Expected 33553179 -> 16775963 re-hello, got {rfs}"
        assert len(bridge2.steps) == 2
    finally:
        stop2.set()
        bridge2.close()


def test_unknown_adapter_stops_cleanly_and_error_resilience(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    """Verify unknown-adapter errors stop immediately without infinite retry and candidate fallback logs a warning."""
    vocab = Vocab.load(VOCAB_DIR / "vocab.json")
    catalog = Catalog.load(VOCAB_DIR / "catalog.json", vocab)
    mdir = tmp_path / "m"
    mdir.mkdir()
    ck = mdir / "IRONCLAD-S49-v100-ema.pt"
    _save_synthetic_ckpt(
        ck, version=100, forecast=True, calc=True, route_summary=True,
        known_draw_positions=False, structured_obs=False, public_inputs_v2=False,
        vocab=vocab, catalog=catalog,
    )
    eng = runner.build_engine(vocab_dir=VOCAB_DIR, model_dirs=[mdir], device="cpu", wait_for_models=False)

    # 1. Mock old Modelib 0.9.1 rejecting unknown adapter "spirenet"
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.bind(("127.0.0.1", 0))
    srv.listen(4)
    port = srv.getsockname()[1]
    hello_attempts = 0

    def _reject_once() -> None:
        nonlocal hello_attempts
        srv.settimeout(3.0)
        try:
            conn, _ = srv.accept()
            with conn:
                conn.recv(4096)
                hello_attempts += 1
                msg = '未知的观测适配器 "spirenet"'.encode("utf-8")
                payload = bytes([2]) + msg
                conn.sendall(struct.pack("<i", len(payload)) + payload)
        except OSError:
            pass

    t_srv = threading.Thread(target=_reject_once, daemon=True)
    t_srv.start()
    try:
        stop_ev = threading.Event()
        t0 = time.monotonic()
        ok = runner.run_spirenet_play_loop(eng, VOCAB_DIR, host="127.0.0.1", port=port, poll=0.05, stop_event=stop_ev)
        elapsed = time.monotonic() - t0
        assert ok is False, "Unknown adapter error must return False and stop instead of retrying"
        assert stop_ev.is_set()
        assert hello_attempts == 1
        assert elapsed < 2.5, f"Should exit immediately without 3s retry sleep, took {elapsed:.2f}s"
    finally:
        srv.close()

    # 2. Verify candidate_fallback logs a warning when spire_to_modelib maps nothing
    iron_cid = vocab["character"].entries.index("IRONCLAD")
    strike_id = vocab["card"].entries.index("STRIKE_IRONCLAD")
    spob = _pack_obs_frame(
        vocab_hash=vocab.hash, catalog_hash=catalog.hash, episode_id=1, step_id=1,
        kind=int(S.Kind.COMBAT), in_combat=True,
        seats=[(0, iron_cid, 0)], cards=[(int(S.Zone.HAND), 0, 1, strike_id, 0)],
        map_nodes=1, actions=[(int(S.Verb.END_TURN), 0, 0, 0)],
        include_forecast=True, include_calc=True,
    )
    env_bytes = pack_envelope(spob, {
        "version": 1, "modelib_kind": "Combat", "spire_kind": "Combat", "reset_flags": 795,
        "spire_to_modelib": [-1], "unmapped_spire_actions": [{"spire_index": 0, "reason": "test"}],
    })
    from modelib_client import Frame
    fake_frame = Frame(
        header={"decision": {"kind": "Combat"}, "candidates": [{"kind": "EndTurn"}]},
        adapter_bytes=env_bytes,
    )
    with caplog.at_level("WARNING", logger="modelib.spirenet"):
        status, payload = runner.evaluate_frame(eng, fake_frame, req_id=1, game="fb-test", peek=True)
    assert status == "ok"
    assert payload["selection"].tier == "candidate_fallback"
    assert any("no SpireNet action mapped" in rec.message for rec in caplog.records)
