#!/usr/bin/env python3
"""Single-file, standard-library client for Modelib (protocol modelib/1) with visible_state/1 support.

Copy this file next to your agent. Typical use::

    from modelib_client import ModelibClient
    with ModelibClient() as c:
        c.hello(adapter={"id": "none"}, capabilities=["visible_state"])
        frame = c.reset(seed="MYSEED01", character="SILENT", ascension=10)
        while not frame.done:
            i = my_policy(frame.state, frame.candidates)      # index into frame.candidates
            frame = c.step(descriptor=frame.candidates[i])     # or c.step(action=i)

A frame's ``state`` is the visible_state/1 snapshot (see ``spec/visible_state.v1.schema.json``),
``candidates`` the candidate descriptors v1, ``adapter_bytes`` the observation adapter's output (empty for "none").
``validate_visible_state`` checks a state against the schema with no third-party package.
"""
from __future__ import annotations

import json
import os
import socket
import struct
import threading
import time
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

PROTOCOL = "modelib/1"
KIND_JSON, KIND_FRAME, KIND_ERROR = 0, 1, 2
TERMINAL_KINDS = ("GameOver", "Stuck")
SCHEMA_PATH = Path(__file__).resolve().parent.parent / "spec" / "visible_state.v1.schema.json"


class ModelibError(RuntimeError):
    """An error reply from Modelib (refused request, unsupported capability, failed step, ...)."""


@dataclass
class Frame:
    header: dict[str, Any]
    adapter_bytes: bytes
    state: dict[str, Any] | None = field(default=None)

    @property
    def kind(self) -> str:
        return self.header["decision"]["kind"]

    @property
    def candidates(self) -> list[dict[str, Any]]:
        return self.header["candidates"]

    @property
    def done(self) -> bool:
        return self.kind in TERMINAL_KINDS


class ModelibClient:
    """One connection. With kinds (e.g. ["Combat"]) the model handles only those decisions and the player the rest;
    a step then waits while the player acts, so give it a large wait_timeout_ms and a matching socket timeout.
    Every write (reset, step) carries a fresh seq; a resent request with the same seq returns the
    first reply, so after a timeout you may resend the same dict unchanged."""

    def __init__(self, host: str | None = None, port: int | None = None, timeout: float = 120.0) -> None:
        """host/port default to MODELIB_HOST/MODELIB_PORT, else the port the running game published (find_port())."""
        host, port = _endpoint(host, port)
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock.settimeout(timeout)
        self.seq = 0
        self.hello_reply: dict[str, Any] | None = None

    def __enter__(self) -> "ModelibClient":
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()

    def close(self) -> None:
        try:
            self._send({"op": "close"})
        except OSError:
            pass  # the server may already have closed the socket
        self.sock.close()

    # -- protocol ---------------------------------------------------------------------------------------------
    def status(self) -> dict[str, Any]:
        return self._json(self._roundtrip({"op": "status"}))

    def hello(self, adapter: dict[str, Any], capabilities: list[str] | None = None) -> dict[str, Any]:
        """adapter: {"id": "none"} or {"id": "alphadefect", "obs_format": 23, ...}; capabilities e.g. ["visible_state"]."""
        reply = self._json(self._roundtrip({"op": "hello", "protocol": PROTOCOL, "adapter": adapter,
                                            "capabilities": list(capabilities or [])}))
        self.hello_reply = reply
        return reply

    def reset(self, seed: str, character: str = "SILENT", ascension: int = 10, *, auto_gold: bool = True,
              auto_relics: bool = False, loop_cut: bool = True, kinds: list[str] | None = None,
              wait_timeout_ms: int = 60000) -> Frame:
        """Start a new run from the main menu. auto_relics (take no-downside relics automatically) needs the
        AlphaDefect catalog on the game side, so it is off by default."""
        req = {"op": "reset", "seq": self._next_seq(), "mode": "run", "game_mode": "standard", "seed": seed,
               "character": character, "ascension": int(ascension), "auto_gold": auto_gold, "auto_relics": auto_relics,
               "loop_cut": loop_cut, "stall_turns": 0, "wait_timeout_ms": wait_timeout_ms, "run_id": uuid.uuid4().hex}
        if kinds is not None:
            req["kinds"] = list(kinds)
        return self._frame(self._roundtrip(req))

    def attach(self, *, auto_gold: bool = True, auto_relics: bool = False, kinds: list[str] | None = None,
               wait_timeout_ms: int = 60000) -> Frame:
        """Take control of the run already in progress (started in the game's menu, by reset, or a continued save),
        from its current decision. Needs the "attach" capability in hello. frame.header["attached_mid_run"] is true
        when the run was past its first map node (run-history features of the alphadefect adapter are then partial)."""
        req = {"op": "attach", "seq": self._next_seq(), "auto_gold": auto_gold, "auto_relics": auto_relics,
               "loop_cut": True, "stall_turns": 0, "wait_timeout_ms": wait_timeout_ms}
        if kinds is not None:
            req["kinds"] = list(kinds)
        return self._frame(self._roundtrip(req))

    def release(self) -> dict[str, Any]:
        """Stop controlling and give the run back to the player, leaving it as it is (needs "attach" in hello)."""
        return self._json(self._roundtrip({"op": "release"}))

    def step(self, action: int | None = None, descriptor: dict[str, Any] | None = None,
             wait_timeout_ms: int = 60000) -> Frame:
        if (action is None) == (descriptor is None):
            raise ValueError("pass exactly one of action (index) or descriptor (a candidate from the frame header)")
        req: dict[str, Any] = {"op": "step", "seq": self._next_seq(), "wait_timeout_ms": wait_timeout_ms}
        if action is not None:
            req["action"] = int(action)
        else:
            req["descriptor"] = descriptor
        return self._frame(self._roundtrip(req))

    def advice_wait(self, wait_timeout_ms: int = 30000) -> Frame | None:
        """Advisor connection (hello with "advise"): wait for the next advice request; None on timeout. The frame
        header carries request_id; answer it with advice()."""
        kind, body = self._roundtrip({"op": "advice_wait", "wait_timeout_ms": wait_timeout_ms})
        if kind == KIND_JSON:
            return None
        return self._frame((kind, body))

    def advice(self, request_id: str, choice: dict[str, Any] | None = None, scores: list[float] | None = None,
               note: str | None = None, values: dict[str, float] | None = None,
               candidate_values: list[dict[str, float] | None] | None = None,
               meta: dict[str, Any] | None = None) -> dict[str, Any]:
        """Answer an advice request: a candidate descriptor from that frame, per-candidate scores, a note,
        values (model estimates by name, up to 16; "run_win" and "fight_win" are win probabilities 0-1),
        candidate_values (per-candidate named numbers), and/or meta (arbitrary JSON object up to 64 KiB)."""
        req: dict[str, Any] = {"op": "advice", "request_id": request_id, "choice": choice,
                               "scores": scores, "note": note, "values": values}
        if candidate_values is not None:
            req["candidate_values"] = candidate_values
        if meta is not None:
            req["meta"] = meta
        return self._json(self._roundtrip(req))

    # -- framing ----------------------------------------------------------------------------------------------
    def _next_seq(self) -> int:
        self.seq += 1
        return self.seq

    def _send(self, req: dict[str, Any]) -> None:
        self.sock.sendall((json.dumps(req, ensure_ascii=False) + "\n").encode("utf-8"))

    def _roundtrip(self, req: dict[str, Any]) -> tuple[int, bytes]:
        self._send(req)
        (n,) = struct.unpack("<i", _read_exact(self.sock, 4))
        if n <= 0:
            raise ModelibError(f"bad reply length {n}")
        payload = _read_exact(self.sock, n)
        kind, body = payload[0], payload[1:]
        if kind == KIND_ERROR:
            raise ModelibError(body.decode("utf-8", "replace"))
        return kind, body

    @staticmethod
    def _json(reply: tuple[int, bytes]) -> dict[str, Any]:
        kind, body = reply
        if kind != KIND_JSON:
            raise ModelibError(f"expected a JSON reply, got kind {kind}")
        return json.loads(body.decode("utf-8"))

    @staticmethod
    def _frame(reply: tuple[int, bytes]) -> Frame:
        kind, body = reply
        if kind != KIND_FRAME:
            raise ModelibError(f"expected a decision frame, got kind {kind}")
        (hlen,) = struct.unpack_from("<i", body, 0)
        if hlen < 0 or 4 + hlen > len(body):
            raise ModelibError(f"frame header length out of range: {hlen}")
        header = json.loads(body[4:4 + hlen].decode("utf-8"))
        return Frame(header=header, adapter_bytes=body[4 + hlen:], state=header.get("state"))


LEGACY_PORT = 8765  # Modelib 0.7.0 and earlier always listened here


def discovery_path() -> Path:
    """<ApplicationData>/Modelib/bridge.json, written by the game (client mode) with the port it listens on."""
    # .NET's ApplicationData: %APPDATA% on Windows, $XDG_CONFIG_HOME or ~/.config on macOS and Linux
    base = os.environ.get("APPDATA") or os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config"
    return Path(base) / "Modelib" / "bridge.json"


def find_port() -> int:
    """The running game's port: MODELIB_PORT if set, else bridge.json, else 8765 (Modelib 0.7.0 and earlier).
    From 0.7.1 Modelib lets the system pick a free port each time the game starts, so call this on every reconnect."""
    if os.environ.get("MODELIB_PORT"):
        return int(os.environ["MODELIB_PORT"])
    try:
        return int(json.loads(discovery_path().read_text(encoding="utf-8"))["port"])
    except (OSError, ValueError, KeyError, TypeError):
        return LEGACY_PORT  # no game has published a port yet (or an older Modelib is running)


def _endpoint(host: str | None, port: int | None) -> tuple[str, int]:
    return host or os.environ.get("MODELIB_HOST", "127.0.0.1"), int(port or find_port())


def run_play_loop(choose: Callable[[Frame], int], adapter: dict[str, Any] | None = None,
                  capabilities: tuple[str, ...] = ("visible_state",), kinds: list[str] | None = None,
                  host: str | None = None, port: int | None = None, poll: float = 1.0,
                  log: Callable[[str], None] = print) -> None:
    """Runner loop for a "play" model package: when the model is asked to play the run in progress (status
    "play_requested", set by ModelibApi.RequestPlay or the config file), attach, play it with choose(frame) ->
    candidate index until it ends or the player takes control back, then release. Each play request is served once.
    Reconnects if the game restarts. Never returns."""
    caps = sorted(set(capabilities) | {"attach"})
    done: set[tuple[str, int]] = set()
    while True:
        try:
            with ModelibClient(host, port, timeout=900) as c:
                c.hello(adapter or {"id": "none"}, caps)
                while True:
                    st = c.status()
                    seed, request = st.get("run_seed"), st.get("play_request_id", 0)
                    if (not st.get("has_active_run") or not st.get("play_requested") or not seed
                            or (seed, request) in done or st.get("has_active_session")):
                        time.sleep(poll)
                        continue
                    done.add((seed, request))
                    opts = st.get("play_request_options") or {}
                    req_kinds = opts.get("kinds") if opts.get("kinds") is not None else kinds
                    req_auto_gold = True if opts.get("auto_gold") is None else bool(opts["auto_gold"])
                    req_auto_relics = False if opts.get("auto_relics") is None else bool(opts["auto_relics"])
                    log(f"attaching to run {seed}")
                    try:
                        frame = c.attach(auto_gold=req_auto_gold, auto_relics=req_auto_relics, kinds=req_kinds, wait_timeout_ms=600000)
                        while not frame.done:
                            frame = c.step(descriptor=frame.candidates[choose(frame)], wait_timeout_ms=600000)
                        log(f"run {seed} ended: {frame.kind}")
                    except ModelibError as e:
                        log(f"run {seed} stopped: {e}")  # e.g. the player took control back
                    try:
                        c.release()
                    except ModelibError:
                        pass  # nothing to release (the run is already over or was taken back)
        except (OSError, ModelibError) as e:
            log(f"connection lost ({e}); retrying")
            time.sleep(3)


def run_model(choose: Callable[[Frame], int] | None = None,
              advise: Callable[[Frame], tuple[Any, ...]] | None = None,
              adapter: dict[str, Any] | None = None, capabilities: tuple[str, ...] = ("visible_state",),
              roles: list[str] | None = None, log: Callable[[str], None] = print) -> None:
    """Entry point for a model package runner: serves the roles Modelib asks for (MODELIB_MODEL_ROLES, e.g.
    "play,advise") in one process, advise on a background thread and play on this one. Never returns."""
    roles = roles or [r for r in os.environ.get("MODELIB_MODEL_ROLES", "play").split(",") if r]
    if "advise" in roles and advise is not None:
        threading.Thread(target=run_advise_loop, args=(advise,),
                         kwargs={"adapter": adapter, "capabilities": capabilities, "log": log}, daemon=True).start()
    if "play" in roles and choose is not None:
        run_play_loop(choose, adapter=adapter, capabilities=capabilities, log=log)
    threading.Event().wait()


def run_advise_loop(advise: Callable[[Frame], tuple[Any, ...]],
                    adapter: dict[str, Any] | None = None, capabilities: tuple[str, ...] = ("visible_state",),
                    host: str | None = None, port: int | None = None, log: Callable[[str], None] = print) -> None:
    """Runner loop for an "advise" model package: answer each advice request with advise(frame) ->
    (candidate index or None, per-candidate scores or None, note or None[, values dict or None]).
    Reconnects if the game restarts."""
    caps = sorted(set(capabilities) | {"advise"})
    while True:
        try:
            with ModelibClient(host, port, timeout=900) as c:
                c.hello(adapter or {"id": "none"}, caps)
                while True:
                    frame = c.advice_wait(wait_timeout_ms=60000)
                    if frame is None:
                        continue
                    idx, scores, note, *rest = advise(frame)
                    values = rest[0] if len(rest) > 0 else None
                    cand_values = rest[1] if len(rest) > 1 else None
                    meta = rest[2] if len(rest) > 2 else None
                    try:
                        c.advice(frame.header["request_id"], choice=None if idx is None else frame.candidates[idx],
                                 scores=scores, note=note, values=values, candidate_values=cand_values, meta=meta)
                    except ModelibError as e:
                        log(f"answer refused: {e}")  # e.g. the request timed out meanwhile
        except (OSError, ModelibError) as e:
            log(f"connection lost ({e}); retrying")
            time.sleep(3)


def _read_exact(sock: socket.socket, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ModelibError("connection closed by Modelib")
        buf.extend(chunk)
    return bytes(buf)


# -- visible_state/1 schema check (the subset of JSON Schema the schema file uses) -------------------------------
_TYPES = {"object": dict, "array": list, "string": str, "boolean": bool, "null": type(None)}


def load_schema(path: str | Path = SCHEMA_PATH) -> dict[str, Any]:
    return json.loads(Path(path).read_text(encoding="utf-8"))


def validate_visible_state(state: Any, schema: dict[str, Any] | None = None, *, strict: bool = False) -> list[str]:
    """Problems found (empty = valid). Supports type, const, enum, required, properties, additionalProperties,
    items, minItems, maxItems, oneOf and local $ref, which is all visible_state.v1.schema.json uses.
    By default strict=False so consumers ignore newly added keys within visible_state/1; pass strict=True in
    producer/schema tests to enforce additionalProperties: false."""
    schema = schema or load_schema()
    errors: list[str] = []
    _check(state, schema, schema, "$", errors, strict)
    return errors


def _type_ok(value: Any, t: str) -> bool:
    if t == "integer":
        return isinstance(value, int) and not isinstance(value, bool)
    if t == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    return isinstance(value, _TYPES[t])


def _check(v: Any, s: dict[str, Any], root: dict[str, Any], path: str, errors: list[str], strict: bool) -> None:
    if "$ref" in s:
        node: Any = root
        for part in s["$ref"].lstrip("#/").split("/"):
            node = node[part]
        _check(v, node, root, path, errors, strict)
        return
    if "oneOf" in s:
        matches = sum(1 for sub in s["oneOf"] if not _sub_errors(v, sub, root, path, strict))
        if matches != 1:
            errors.append(f"{path}: matches {matches} of oneOf")
        return
    if "const" in s and v != s["const"]:
        errors.append(f"{path}: expected {s['const']!r}")
    if "enum" in s and v not in s["enum"]:
        errors.append(f"{path}: {v!r} not in {s['enum']}")
    if "type" in s:
        types = s["type"] if isinstance(s["type"], list) else [s["type"]]
        if not any(_type_ok(v, t) for t in types):
            errors.append(f"{path}: expected {types}, got {type(v).__name__}")
            return
    if isinstance(v, dict):
        for k in s.get("required", []):
            if k not in v:
                errors.append(f"{path}: missing {k}")
        props = s.get("properties", {})
        addl = s.get("additionalProperties")
        for k, sub in v.items():
            if k in props:
                _check(sub, props[k], root, f"{path}.{k}", errors, strict)
            elif isinstance(addl, dict):
                _check(sub, addl, root, f"{path}.{k}", errors, strict)
            elif addl is False and strict:
                errors.append(f"{path}: unexpected key {k}")
    if isinstance(v, list):
        if "minItems" in s and len(v) < s["minItems"]:
            errors.append(f"{path}: fewer than {s['minItems']} items")
        if "maxItems" in s and len(v) > s["maxItems"]:
            errors.append(f"{path}: more than {s['maxItems']} items")
        if "items" in s:
            for i, item in enumerate(v):
                _check(item, s["items"], root, f"{path}[{i}]", errors, strict)


def _sub_errors(v: Any, s: dict[str, Any], root: dict[str, Any], path: str, strict: bool) -> list[str]:
    errs: list[str] = []
    _check(v, s, root, path, errs, strict)
    return errs
