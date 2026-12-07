from __future__ import annotations

import gzip
import hashlib
import http.server
import socket
import subprocess
import sys
import threading
import time
import zipfile
from pathlib import Path

import pytest

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

import mirror_probe as mp  # noqa: E402


def test_select_best_wheel_windows() -> None:
    sha_ok = "a" * 64
    sha_old = "b" * 64
    html = f"""<!DOCTYPE html>
    <html><body>
      <a href="../../packages/torch-2.1.0-cp311-cp311-win_amd64.whl#sha256={sha_old}">old</a>
      <a href="../../packages/torch-2.8.0-cp311-cp311-win_amd64.whl#sha256={sha_old}">2.8</a>
      <a href="../../packages/torch-2.15.0-cp311-cp311-win_amd64.whl#sha256={sha_ok.upper()}">2.15</a>
      <a href="../../packages/torch-2.16.0-cp311-cp311-win_amd64.whl#sha256={sha_old}" data-yanked="broken">yanked</a>
      <a href="../../packages/torch-2.17.0rc1-cp311-cp311-win_amd64.whl#sha256={sha_old}">rc</a>
      <a href="../../packages/torch-2.17.0-cp312-cp312-win_amd64.whl#sha256={sha_old}">py312</a>
      <a href="../../packages/torch-2.17.0+cu124-cp311-cp311-win_amd64.whl#sha256={sha_old}">cuda</a>
    </body></html>"""
    env = mp.HostEnv(py_major=3, py_minor=11, py_micro=9, os_name="windows", arch="amd64")
    best = mp.select_best_wheel(html, "https://mirrors.aliyun.com/pypi/simple/torch/", env, mode="pypi")
    assert best is not None
    assert best.version == (2, 15, 0)
    assert best.filename == "torch-2.15.0-cp311-cp311-win_amd64.whl"
    assert best.url == "https://mirrors.aliyun.com/pypi/packages/torch-2.15.0-cp311-cp311-win_amd64.whl"
    assert best.sha256 == sha_ok


def test_select_best_wheel_macos_bounds_and_none_abi() -> None:
    sha = "d" * 64
    html = f"""<html><body>
      <a href="https://cdn.example/torch-2.9.1-cp311-none-macosx_11_0_arm64.whl#sha256={sha}">2.9.1</a>
      <a href="https://cdn.example/torch-2.15.0-cp311-cp311-macosx_14_0_arm64.whl#sha256={sha}">2.15.0</a>
      <a href="https://cdn.example/torch-2.2.2-cp311-none-macosx_10_9_x86_64.whl#sha256={sha}">intel</a>
    </body></html>"""

    env_mac13 = mp.HostEnv(3, 11, 8, "darwin", "arm64", mac_ver=(13, 6))
    best_13 = mp.select_best_wheel(html, "https://pypi.org/simple/torch/", env_mac13)
    assert best_13 is not None
    assert best_13.version == (2, 9, 1)
    assert best_13.filename == "torch-2.9.1-cp311-none-macosx_11_0_arm64.whl"

    env_mac15 = mp.HostEnv(3, 11, 8, "darwin", "arm64", mac_ver=(15, 1))
    best_15 = mp.select_best_wheel(html, "https://pypi.org/simple/torch/", env_mac15)
    assert best_15 is not None
    assert best_15.version == (2, 15, 0)
    assert best_15.filename == "torch-2.15.0-cp311-cp311-macosx_14_0_arm64.whl"

    env_intel = mp.HostEnv(3, 11, 8, "darwin", "amd64", mac_ver=(13, 5))
    best_intel = mp.select_best_wheel(html, "https://pypi.org/simple/torch/", env_intel)
    assert best_intel is not None
    assert best_intel.filename == "torch-2.2.2-cp311-none-macosx_10_9_x86_64.whl"


def test_select_best_wheel_linux_cpu_glibc_and_urlencoding() -> None:
    sha = "c" * 64
    html = f"""<html><body>
      <a href="torch-2.5.1%2Bcpu-cp311-cp311-manylinux2014_x86_64.whl#sha256={sha}">2.5.1</a>
      <a href="torch-2.9.1%2Bcpu-cp311-cp311-manylinux_2_28_x86_64.whl#sha256={sha}">2.9.1-cpu</a>
      <a href="torch-2.9.1-cp311-cp311-manylinux_2_28_x86_64.whl#sha256={sha}">2.9.1-plain</a>
      <a href="torch-2.10.0%2Bcu124-cp311-cp311-manylinux_2_28_x86_64.whl#sha256={sha}">2.10-cu</a>
    </body></html>"""

    env_modern = mp.HostEnv(3, 11, 9, "linux", "amd64", glibc_ver=(2, 35))
    best_modern = mp.select_best_wheel(
        html, "https://mirrors.tuna.tsinghua.edu.cn/pytorch/whl/cpu/torch/", env_modern, mode="pytorch-cpu"
    )
    assert best_modern is not None
    assert best_modern.version == (2, 9, 1)
    assert best_modern.filename == "torch-2.9.1+cpu-cp311-cp311-manylinux_2_28_x86_64.whl"
    assert "%2Bcpu" in best_modern.url

    env_old_glibc = mp.HostEnv(3, 11, 9, "linux", "amd64", glibc_ver=(2, 27))
    best_old = mp.select_best_wheel(
        html, "https://mirrors.tuna.tsinghua.edu.cn/pytorch/whl/cpu/torch/", env_old_glibc, mode="pytorch-cpu"
    )
    assert best_old is not None
    assert best_old.version == (2, 5, 1)
    assert best_old.filename == "torch-2.5.1+cpu-cp311-cp311-manylinux2014_x86_64.whl"


def test_select_best_wheel_requires_python() -> None:
    sha = "e" * 64
    html = f"""<html><body>
      <a href="torch-2.9.0-cp311-cp311-win_amd64.whl#sha256={sha}" data-requires-python="&gt;=3.12">too-new</a>
      <a href="torch-2.6.0-cp311-cp311-win_amd64.whl#sha256={sha}" data-requires-python="&gt;=3.10,&lt;3.13">ok</a>
    </body></html>"""
    env = mp.HostEnv(3, 11, 9, "windows", "amd64")
    best = mp.select_best_wheel(html, "https://example.test/simple/torch/", env)
    assert best is not None
    assert best.version == (2, 6, 0)
    assert best.sha256 == sha


def test_select_best_wheel_rejects_missing_sha256_and_path_traversal() -> None:
    sha = "f" * 64
    env = mp.HostEnv(3, 11, 9, "windows", "amd64")

    # Missing or malformed #sha256 fragment must be rejected (never accept unhashed wheel).
    html_no_sha = """<html><body>
      <a href="torch-2.9.0-cp311-cp311-win_amd64.whl">no-sha</a>
      <a href="torch-2.8.0-cp311-cp311-win_amd64.whl#sha256=deadbeef">short-sha</a>
    </body></html>"""
    assert mp.select_best_wheel(html_no_sha, "https://example.test/simple/torch/", env) is None

    # Path-traversal / backslash / URL-encoded traversal / control-char wheel names must be rejected.
    html_traversal = f"""<html><body>
      <a href="torch-2.9.0-cp311-cp311-win_amd64.%5C..%5C..%5Cx.whl#sha256={sha}">backslash-dotdot</a>
      <a href="torch-2.9.0-cp311-cp311-win_amd64..whl#sha256={sha}">dotdot</a>
      <a href="torch-2.9.0-cp311-cp311-win_amd64%2F..%2Fx.whl#sha256={sha}">encoded-slash</a>
      <a href="torch-2.9.0-cp311-cp311-win_amd64%0Ax.whl#sha256={sha}">ctrl-char</a>
      <a href="torch-2.5.0-cp311-cp311-win_amd64.whl#sha256={sha}">clean</a>
    </body></html>"""
    best = mp.select_best_wheel(html_traversal, "https://example.test/simple/torch/", env)
    assert best is not None
    assert best.filename == "torch-2.5.0-cp311-cp311-win_amd64.whl"

    assert mp.is_safe_wheel_filename("torch-2.5.1+cpu-cp311-cp311-manylinux_2_28_x86_64.whl")
    for bad_name in (
        "",
        "../evil.whl",
        "..\\evil.whl",
        "torch-2.5.0-cp311-cp311-win_amd64.\\..\\..\\x.whl",
        "sub/torch-2.5.0-cp311-cp311-win_amd64.whl",
        "torch-2.5.0-cp311-cp311-win_amd64\n.whl",
        "torch-2.5.0-cp311-cp311-win_amd64.tar.gz",
    ):
        assert not mp.is_safe_wheel_filename(bad_name), f"should reject {bad_name!r}"


def test_build_mirror_list_custom_first_and_dedup() -> None:
    mirrors = mp.build_mirror_list("pypi", custom_url="https://mirrors.aliyun.com/pypi/simple")
    assert mirrors[0][2] is True
    assert mirrors[0][1] == "https://mirrors.aliyun.com/pypi/simple/"
    # Deduplicated: Aliyun should not appear twice.
    urls = [m[1] for m in mirrors]
    assert urls.count("https://mirrors.aliyun.com/pypi/simple/") == 1


def test_probe_mirrors_concurrent_ranking_and_hung_timeout() -> None:
    sha_fast = "1" * 64
    sha_slow = "2" * 64

    def _make_handler(delay_s: float, wheel_ver: str, sha: str, use_gzip: bool):
        body = (
            f'<html><body><a href="../pkg/torch-{wheel_ver}-cp311-cp311-win_amd64.whl#sha256={sha}">w</a></body></html>'
        ).encode("utf-8")

        class _H(http.server.BaseHTTPRequestHandler):
            def do_GET(self) -> None:  # noqa: N802
                if delay_s > 0:
                    time.sleep(delay_s)
                payload = gzip.compress(body) if use_gzip else body
                self.send_response(200)
                self.send_header("Content-Type", "text/html; charset=utf-8")
                if use_gzip:
                    self.send_header("Content-Encoding", "gzip")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, format: str, *args: object) -> None:  # noqa: A002
                return

        return _H

    fast_srv = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(0.0, "2.15.0", sha_fast, True))
    slow_srv = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _make_handler(0.25, "2.14.0", sha_slow, False))
    hung_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    hung_sock.bind(("127.0.0.1", 0))
    hung_sock.listen(5)
    hung_port = hung_sock.getsockname()[1]

    t_fast = threading.Thread(target=fast_srv.serve_forever, daemon=True)
    t_slow = threading.Thread(target=slow_srv.serve_forever, daemon=True)
    t_fast.start()
    t_slow.start()

    try:
        fast_url = f"http://127.0.0.1:{fast_srv.server_address[1]}/simple/"
        slow_url = f"http://127.0.0.1:{slow_srv.server_address[1]}/simple/"
        hung_url = f"http://127.0.0.1:{hung_port}/simple/"
        env = mp.HostEnv(3, 11, 9, "windows", "amd64")

        t0 = time.monotonic()
        ranked = mp.probe_mirrors(
            [
                ("挂死源", hung_url, False),
                ("慢速源", slow_url, False),
                ("快速源", fast_url, False),
            ],
            env,
            timeout=1.5,
            max_wait=1.0,
            early_wait=0.3,
            early_min_ok=2,
        )
        elapsed = time.monotonic() - t0
        assert elapsed < 1.35, f"probe exceeded deadline: {elapsed:.2f}s"
        assert [r.name for r in ranked] == ["快速源", "慢速源", "挂死源"]
        assert ranked[0].ok and ranked[0].wheel_sha256 == sha_fast
        assert ranked[1].ok and ranked[1].wheel_sha256 == sha_slow
        assert not ranked[2].ok and ranked[2].latency_ms == -1

        line = mp.format_probe_line(ranked[0])
        fields = line.split("|")
        assert len(fields) == 7
        assert fields[0] == "快速源"
        assert fields[5] == "torch-2.15.0-cp311-cp311-win_amd64.whl"
        assert fields[6] == sha_fast

        # Custom mirror keeps #1 priority when reachable even if slightly slower.
        ranked_custom = mp.probe_mirrors(
            [
                ("自定义镜像", slow_url, True),
                ("快速源", fast_url, False),
            ],
            env,
            timeout=1.5,
            max_wait=1.0,
            early_wait=0.3,
            early_min_ok=2,
        )
        assert ranked_custom[0].name == "自定义镜像"
    finally:
        fast_srv.shutdown()
        slow_srv.shutdown()
        fast_srv.server_close()
        slow_srv.server_close()
        hung_sock.close()


def test_verify_wheel_sha256_and_structure(tmp_path: Path) -> None:
    whl = tmp_path / "torch-2.15.0-cp311-cp311-win_amd64.whl"
    with zipfile.ZipFile(whl, "w", compression=zipfile.ZIP_STORED) as zf:
        zf.writestr("torch-2.15.0.dist-info/METADATA", "Name: torch\nVersion: 2.15.0\n")
        zf.writestr("torch/__init__.py", "x" * 4096)

    good_sha = hashlib.sha256(whl.read_bytes()).hexdigest()
    ok, _ = mp.verify_wheel(whl, expected_sha256=good_sha, min_bytes=1024)
    assert ok

    ok_no_sha, msg_no_sha = mp.verify_wheel(whl, expected_sha256="", min_bytes=1024)
    assert not ok_no_sha and msg_no_sha == "missing_sha256"

    ok_dash_sha, msg_dash_sha = mp.verify_wheel(whl, expected_sha256="-", min_bytes=1024)
    assert not ok_dash_sha and msg_dash_sha == "missing_sha256"

    ok_short_sha, msg_short_sha = mp.verify_wheel(whl, expected_sha256="abcd1234", min_bytes=1024)
    assert not ok_short_sha and "invalid_sha256" in msg_short_sha

    bad_sha, msg = mp.verify_wheel(whl, expected_sha256="0" * 64, min_bytes=1024)
    assert not bad_sha and "sha256 mismatch" in msg

    too_small, msg2 = mp.verify_wheel(whl, expected_sha256=good_sha, min_bytes=10_000_000)
    assert not too_small and "too small" in msg2

    no_meta = tmp_path / "nometa.whl"
    with zipfile.ZipFile(no_meta, "w") as zf:
        zf.writestr("torch/__init__.py", "x" * 4096)
    no_meta_sha = hashlib.sha256(no_meta.read_bytes()).hexdigest()
    ok_nm, msg_nm = mp.verify_wheel(no_meta, expected_sha256=no_meta_sha, min_bytes=100)
    assert not ok_nm and "METADATA" in msg_nm

    corrupt = tmp_path / "corrupt.whl"
    corrupt.write_bytes(b"not-a-zip" * 500)
    corrupt_sha = hashlib.sha256(corrupt.read_bytes()).hexdigest()
    ok_c, msg_c = mp.verify_wheel(corrupt, expected_sha256=corrupt_sha, min_bytes=100)
    assert not ok_c and "zip" in msg_c.lower()


def test_bootstrap_scripts_syntax_and_lf() -> None:
    sh_path = SERVER_DIR / "start_server.sh"
    raw = sh_path.read_bytes()
    assert b"\r" not in raw, "start_server.sh must use LF line endings"
    sh_text = raw.decode("utf-8")
    assert "--trusted-host" not in sh_text, "start_server.sh must not disable TLS verification"
    assert "e9840948169972436f80241773458cdb95923a639f652c01bdc3f1066e45f113" in sh_text
    assert "3dd4e8c5fb66e8fa9bfcf5cb79d1c199d95aa04e93f9eedcc341e9622812165f" in sh_text
    assert "d873f435e58d396a18858d4f52a335f1abe8cea385cb9d411ec511f958249d54" in sh_text
    assert "564634e82b57d0b7bb98172594614a693a716bf2c5b33a66a2716c19ffb0233e" in sh_text

    ps1_path = SERVER_DIR / "start_server.ps1"
    assert ps1_path.is_file()
    ps1_text = ps1_path.read_text(encoding="utf-8")
    assert "--trusted-host" not in ps1_text, "start_server.ps1 must not disable TLS verification"
    assert "Mozilla/5.0" not in ps1_text, "start_server.ps1 must not spoof Mozilla/5.0 User-Agent"
    assert "009d6bf7e3b2ddca3d784fa09f90fe54336d5b60f0e0f305c37f400bf83cfd3b" in ps1_text
    if sys.platform == "win32":
        check_cmd = (
            "$t=$null;$e=$null;"
            f"[void][System.Management.Automation.Language.Parser]::ParseFile('{ps1_path}',[ref]$t,[ref]$e);"
            "if($e.Count -gt 0){$e|Write-Error;exit 1}"
        )
        res = subprocess.run(
            ["powershell.exe", "-NoProfile", "-Command", check_cmd],
            capture_output=True,
            text=True,
            timeout=20,
        )
        assert res.returncode == 0, res.stderr
