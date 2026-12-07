"""SpireAdvisor lightweight local TCP inference sidecar server.

CLI:
    python -B advisor_server.py [--ckpt PATH] [--weights ema|online] [--host 127.0.0.1]
                                [--port 47800] [--device auto|cuda|mps|cpu]
                                [--rules-mode ckpt|free|mask|teach] [--vocab-dir DIR]
                                [--no-ux-guard] [--log FILE]
"""
from __future__ import annotations

import argparse
import ctypes
import logging
import logging.handlers
import os
import signal
import socket
import socketserver
import sys
import threading
import time
from pathlib import Path
from typing import Any

_SERVER_DIR = Path(__file__).resolve().parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

from infer import (
    WEIGHTS_DOWNLOAD_URL,
    AdvisorEngine,
    candidate_ckpts,
    discover_character_ckpts,
    hex32,
    resolve_models_dir,
)
from protocol import (
    WireError,
    decode_request,
    encode_response,
    read_message,
    write_message,
)

log = logging.getLogger("advisor_server")


class AdvisorTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = sys.platform != "win32"
    daemon_threads = True

    def __init__(self, server_address: tuple[str, int], engine: AdvisorEngine) -> None:
        self.engine = engine
        host, port = server_address
        infos = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)
        if not infos:
            raise OSError(f"cannot resolve bind address {host!r}:{port}")
        self.address_family = infos[0][0]
        super().__init__(server_address, AdvisorRequestHandler)

    def server_bind(self) -> None:
        if sys.platform == "win32" and hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        super().server_bind()


class AdvisorRequestHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        sock: socket.socket = self.request
        sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        sock.settimeout(None)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
        except OSError:
            pass
        addr = self.client_address
        peer = f"[{addr[0]}]:{addr[1]}" if ":" in str(addr[0]) else f"{addr[0]}:{addr[1]}"
        srv: AdvisorTCPServer = self.server  # type: ignore[assignment]
        engine: AdvisorEngine = srv.engine
        log.info("client connected: %s", peer)
        try:
            while True:
                try:
                    raw = read_message(sock)
                except WireError as e:
                    log.warning("%s: wire error: %s", peer, e)
                    try:
                        write_message(sock, encode_response({"ok": False, "error": str(e)}))
                    except (OSError, ValueError, WireError):
                        pass
                    return
                if raw is None:
                    return

                req_id: Any = None
                try:
                    header, frame_bytes = decode_request(raw)
                    req_id = header.get("id")
                    resp = engine.handle_request(header, frame_bytes)
                except Exception as e:
                    log.warning("%s: request error: %s: %s", peer, type(e).__name__, e)
                    resp = {"ok": False, "error": f"{type(e).__name__}: {e}"}
                    try:
                        resp["reset_flags"] = int(engine.model.reset_flags)
                    except Exception:
                        pass
                    if isinstance(req_id, int) and not isinstance(req_id, bool):
                        resp["id"] = req_id

                try:
                    payload = encode_response(resp)
                    write_message(sock, payload)
                except (ValueError, TypeError, WireError) as e:
                    log.error("%s: failed to encode/send response: %s: %s", peer, type(e).__name__, e)
                    err_resp: dict[str, Any] = {
                        "ok": False,
                        "error": f"response encode error: {type(e).__name__}: {e}",
                    }
                    if isinstance(req_id, int) and not isinstance(req_id, bool):
                        err_resp["id"] = req_id
                    try:
                        write_message(sock, encode_response(err_resp))
                    except (OSError, ValueError, WireError):
                        return
        except OSError as e:
            log.info("client disconnected (%s): %s", peer, e)
        else:
            log.info("client disconnected: %s", peer)


def _configure_logging(log_file: str | None) -> None:
    handlers: list[logging.Handler] = [logging.StreamHandler(sys.stderr)]
    if log_file:
        p = Path(log_file)
        p.parent.mkdir(parents=True, exist_ok=True)
        handlers.append(
            logging.handlers.RotatingFileHandler(
                p,
                maxBytes=2 * 1024 * 1024,
                backupCount=2,
                encoding="utf-8",
            )
        )
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
        handlers=handlers,
    )


def _start_parent_watchdog(
    parent_pid: int,
    server_ref: list[AdvisorTCPServer | None],
    stop_event: threading.Event,
) -> None:
    """Shut down the inference server automatically if the parent game process exits (even on crash).

    Armed immediately at startup before load_model(): if the parent exits before serve_forever()
    starts, terminates promptly via os._exit(0).
    """
    if parent_pid <= 0:
        return

    def _trigger_shutdown(reason: str) -> None:
        if stop_event.is_set():
            return
        log.info("parent process %d exited (%s); shutting down advisor_server", parent_pid, reason)
        stop_event.set()
        srv = server_ref[0]
        if srv is None:
            logging.shutdown()
            os._exit(0)
        threading.Thread(target=srv.shutdown, daemon=True).start()

    def _watch_windows() -> None:
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int, ctypes.c_uint32]
        kernel32.OpenProcess.restype = ctypes.c_void_p
        kernel32.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
        kernel32.WaitForSingleObject.restype = ctypes.c_uint32
        kernel32.GetExitCodeProcess.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32)]
        kernel32.GetExitCodeProcess.restype = ctypes.c_int
        kernel32.CloseHandle.argtypes = [ctypes.c_void_p]
        kernel32.CloseHandle.restype = ctypes.c_int

        SYNCHRONIZE = 0x00100000
        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        WAIT_OBJECT_0 = 0x00000000
        WAIT_TIMEOUT = 0x00000102
        STILL_ACTIVE = 259
        ERROR_ACCESS_DENIED = 5
        ERROR_INVALID_PARAMETER = 87

        handle = kernel32.OpenProcess(SYNCHRONIZE, 0, int(parent_pid))
        if not handle:
            err = ctypes.get_last_error()
            if err == ERROR_INVALID_PARAMETER:  # PID no longer exists
                _trigger_shutdown("already exited")
                return
            if err == ERROR_ACCESS_DENIED:
                q_handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, int(parent_pid))
                if not q_handle:
                    q_err = ctypes.get_last_error()
                    if q_err == ERROR_INVALID_PARAMETER:
                        _trigger_shutdown("already exited")
                        return
                    log.warning(
                        "parent watchdog OpenProcess(%d) denied (SYNCHRONIZE=%d, QUERY_LIMITED=%d); watchdog disabled",
                        parent_pid,
                        err,
                        q_err,
                    )
                    return
                try:
                    exit_code = ctypes.c_uint32(0)
                    while not stop_event.wait(0.5):
                        if not kernel32.GetExitCodeProcess(q_handle, ctypes.byref(exit_code)):
                            _trigger_shutdown(f"GetExitCodeProcess failed ({ctypes.get_last_error()})")
                            return
                        if exit_code.value != STILL_ACTIVE:
                            _trigger_shutdown(f"exit_code={exit_code.value}")
                            return
                finally:
                    kernel32.CloseHandle(q_handle)
                return
            log.warning("parent watchdog OpenProcess(%d) failed with WinError=%d; falling back to exit-only", parent_pid, err)
            return
        try:
            while not stop_event.is_set():
                res = kernel32.WaitForSingleObject(handle, 500)
                if res == WAIT_TIMEOUT:
                    continue
                if res == WAIT_OBJECT_0:
                    _trigger_shutdown("signaled")
                    return
                _trigger_shutdown(f"wait={res}")
                return
        finally:
            kernel32.CloseHandle(handle)

    initial_ppid = os.getppid() if sys.platform != "win32" else -1
    watch_ppid = initial_ppid == parent_pid

    def _watch_posix() -> None:
        while not stop_event.wait(0.5):
            if watch_ppid and os.getppid() != parent_pid:
                _trigger_shutdown("reparented")
                return
            try:
                os.kill(parent_pid, 0)
            except ProcessLookupError:
                _trigger_shutdown("not found")
                return
            except PermissionError:
                continue

    target = _watch_windows if sys.platform == "win32" else _watch_posix
    t = threading.Thread(target=target, name="parent-watchdog", daemon=True)
    t.start()
    log.info("parent watchdog armed for pid=%d", parent_pid)


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="SpireAdvisor local TCP inference server")
    ap.add_argument("--ckpt", type=Path, default=None, help="path to SpireNet checkpoint (.pt); pins a single model")
    ap.add_argument("--model", default="auto", help="auto|silent|defect|ironclad|fool|regent|necrobinder (or filename substring in models/) when --ckpt is omitted")
    ap.add_argument("--models-dir", type=Path, default=None, help="directory containing character .pt checkpoints (overrides default models/)")
    ap.add_argument("--extra-models-dir", type=Path, action="append", default=[], help="additional directories to scan for .pt checkpoints (repeatable)")
    ap.add_argument("--no-auto-switch", action="store_true", help="disable automatic per-character model switching in models/")
    ap.add_argument("--weights", choices=("ema", "online"), default="ema", help="checkpoint weight branch")
    ap.add_argument("--host", default="127.0.0.1", help="TCP bind host (default: 127.0.0.1)")
    ap.add_argument("--port", type=int, default=47800, help="TCP bind port (default: 47800)")
    ap.add_argument("--device", default="auto", help="auto|cuda|mps|cpu (or cuda:N)")
    ap.add_argument(
        "--rules-mode",
        choices=("ckpt", "free", "mask", "teach"),
        default="ckpt",
        help="removal-rule mode ('ckpt' inherits each checkpoint's trained mode)",
    )
    ap.add_argument("--vocab-dir", type=Path, default=None, help="directory containing vocab.json / catalog.json")
    ap.add_argument("--no-ux-guard", action="store_true", help="disable UXGuard zero-loss inference polish")
    ap.add_argument("--parent-pid", type=int, default=0, help="optional parent game PID; server auto-exits when parent exits")
    ap.add_argument("--log", default=None, help="optional log file path")
    args = ap.parse_args(argv)

    _configure_logging(args.log)

    stop_event = threading.Event()
    server_ref: list[AdvisorTCPServer | None] = [None]
    if args.parent_pid > 0:
        _start_parent_watchdog(args.parent_pid, server_ref, stop_event)

    explicit_pin = args.ckpt is not None or (args.model and args.model.strip().lower() != "auto")
    models_dir = resolve_models_dir(args.models_dir)
    extra_models_dirs = tuple(args.extra_models_dir or ())
    allow_auto_switch = (not explicit_pin) and (not args.no_auto_switch)
    selection_mode = "auto" if allow_auto_switch else "manual"

    candidates: list[Path]
    if args.ckpt is not None:
        candidates = [args.ckpt] if args.ckpt.is_file() else []
    else:
        candidates = candidate_ckpts(models_dir, args.model, extra_models_dirs=extra_models_dirs)

    if not candidates:
        log.error(
            "[SA_STAGE] NO_MODELS No model checkpoint (.pt) found%s.\n"
            "Please download pre-trained SpireNet weights from %s\n"
            "and place the .pt file inside models/ (or pass --ckpt <path>).",
            f" for {args.ckpt or args.model!r}" if explicit_pin else f" in {models_dir}",
            WEIGHTS_DOWNLOAD_URL,
        )
        return 2

    t0 = time.perf_counter()
    engine: AdvisorEngine | None = None
    failed_startup: list[Path] = []
    last_err: Exception | None = None
    for cand in candidates:
        char_ckpts = discover_character_ckpts(
            models_dir, exclude=failed_startup, extra_models_dirs=extra_models_dirs
        )
        try:
            engine = AdvisorEngine(
                cand,
                device=args.device,
                weights=args.weights,
                rules_mode=args.rules_mode,
                vocab_dir=args.vocab_dir,
                ux_guard=not args.no_ux_guard,
                char_ckpts=char_ckpts,
                models_dir=models_dir,
                extra_models_dirs=extra_models_dirs,
                allow_auto_switch=allow_auto_switch,
                selection_mode=selection_mode,
            )
            break
        except Exception as e:
            last_err = e
            failed_startup.append(cand)
            log.warning("skipping unloadable/corrupt checkpoint %s (%s: %s)", cand.name, type(e).__name__, e)

    if engine is None:
        log.error(
            "[SA_STAGE] LOAD_FAILED Failed to load any model checkpoint (%d candidate(s) tried; last error: %s: %s).",
            len(candidates),
            type(last_err).__name__ if last_err is not None else "Error",
            last_err,
        )
        return 4
    for bad_ckpt in failed_startup:
        engine.mark_failed_ckpt(bad_ckpt)

    m = engine.model
    log.info(
        "loaded %s (v%d, %s, rules_mode=%s, reset_flags=%d, ux_guard=%s, device=%s, vocab=%s, catalog=%s) in %.2fs",
        m.ckpt_path.name,
        m.version,
        m.weights,
        m.tok.config.rules_mode,
        m.reset_flags,
        "on" if engine.ux_guard_enabled else "off",
        m.device,
        hex32(m.vocab.hash),
        hex32(0 if m.catalog is None else m.catalog.hash),
        time.perf_counter() - t0,
    )
    if engine.allow_auto_switch:
        listing = ", ".join(f"{k}={p.name}" for k, p in sorted(engine.char_ckpts.items()))
        log.info("auto-switch character models enabled (models_dir=%s): %s", models_dir, listing or "(watching)")

    try:
        server = AdvisorTCPServer((args.host, args.port), engine)
    except OSError as e:
        log.error(
            "Failed to bind %s:%d (%s). Port %d may already be in use by another running SpireAdvisor window / "
            "端口 %d 已被占用，推理服务可能已在另一个窗口运行中！",
            args.host,
            args.port,
            e,
            args.port,
            args.port,
        )
        return 3
    server_ref[0] = server
    if stop_event.is_set():
        server.server_close()
        return 0
    actual_host, actual_port = server.server_address[0], server.server_address[1]
    fmt_host = f"[{actual_host}]" if ":" in str(actual_host) else str(actual_host)
    log.info("[SA_STAGE] READY listening on tcp://%s:%d", fmt_host, actual_port)

    def _on_signal(signum: int, _frame: Any) -> None:
        log.info("signal %d received, shutting down", signum)
        stop_event.set()
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGINT, _on_signal)
    if hasattr(signal, "SIGTERM"):
        signal.signal(signal.SIGTERM, _on_signal)

    try:
        server.serve_forever(poll_interval=0.2)
    finally:
        stop_event.set()
        server.server_close()
        log.info("server stopped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
