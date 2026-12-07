#!/usr/bin/env python3
"""Pure-stdlib PyPI / PyTorch mirror speed probe and wheel verifier for SpireAdvisor.

Used by ``start_server.ps1`` (Windows) and ``start_server.sh`` (macOS / Linux) during
first-time environment setup to:
  1. Probe domestic and official PyPI / PyTorch CPU mirrors in parallel daemon threads
     with a strict wall-clock budget (never blocked by dead DNS lookups on Windows).
  2. Resolve the newest compatible ``torch`` wheel URL + SHA-256 directly from each
     mirror's PEP 503 simple index page so ``curl`` can pre-download it with a minimum
     speed guard (switching mirrors automatically if a mirror crawls).
  3. Verify downloaded ``.whl`` integrity (file size, SHA-256, and ZIP/wheel structure)
     before passing it directly to ``pip install``.

Zero third-party dependencies: runs on any Python 3.10+ (including minimal embeddable
Python before ``pip`` or ``packaging`` is installed).
"""

from __future__ import annotations

import argparse
import gzip
import hashlib
import html
import os
import platform
import re
import sys
import threading
import time
import urllib.parse
import urllib.request
import zipfile
from dataclasses import dataclass
from html.parser import HTMLParser
from pathlib import Path
from typing import Iterable, Sequence

PYPI_MIRRORS: tuple[tuple[str, str], ...] = (
    ("阿里云镜像", "https://mirrors.aliyun.com/pypi/simple/"),
    ("腾讯云镜像", "https://mirrors.cloud.tencent.com/pypi/simple/"),
    ("清华镜像", "https://pypi.tuna.tsinghua.edu.cn/simple/"),
    ("华为云镜像", "https://repo.huaweicloud.com/repository/pypi/simple/"),
    ("中科大镜像", "https://pypi.mirrors.ustc.edu.cn/simple/"),
    ("官方 PyPI", "https://pypi.org/simple/"),
)

PYTORCH_CPU_MIRRORS: tuple[tuple[str, str], ...] = (
    ("清华 PyTorch CPU 镜像", "https://mirrors.tuna.tsinghua.edu.cn/pytorch/whl/cpu/"),
    ("南大 PyTorch CPU 镜像", "https://mirrors.nju.edu.cn/pytorch/whl/cpu/"),
    ("交大 PyTorch CPU 镜像", "https://mirror.sjtu.edu.cn/pytorch-wheels/cpu/"),
    ("官方 PyTorch CPU 源", "https://download.pytorch.org/whl/cpu/"),
)

_MANYLINUX_LEGACY: dict[str, tuple[int, int]] = {
    "manylinux1": (2, 5),
    "manylinux2010": (2, 12),
    "manylinux2014": (2, 17),
}

_WHEEL_RE_CACHE: dict[str, re.Pattern[str]] = {}
_SAFE_WHEEL_NAME_RE = re.compile(r"^[A-Za-z0-9._+-]+\.whl$")
_SHA256_HEX_RE = re.compile(r"^[0-9a-f]{64}$")


def is_safe_wheel_filename(filename: str) -> bool:
    """Return True iff ``filename`` is a clean ``.whl`` basename with no path traversal or control chars."""
    if not filename or "/" in filename or "\\" in filename or ".." in filename:
        return False
    if any(ord(ch) < 32 or ord(ch) == 127 for ch in filename):
        return False
    return bool(_SAFE_WHEEL_NAME_RE.match(filename))


@dataclass(frozen=True)
class HostEnv:
    py_major: int
    py_minor: int
    py_micro: int
    os_name: str  # "windows" | "darwin" | "linux" | other
    arch: str  # "amd64" | "arm64" | other
    mac_ver: tuple[int, int] | None = None
    glibc_ver: tuple[int, int] | None = None


@dataclass(frozen=True)
class WheelCandidate:
    version: tuple[int, ...]
    local_rank: int
    plat_rank: int
    url: str
    filename: str
    sha256: str


@dataclass(frozen=True)
class ProbeResult:
    name: str
    index_url: str
    host: str
    latency_ms: int
    wheel_url: str
    wheel_filename: str
    wheel_sha256: str
    is_custom: bool = False
    ok: bool = False


def normalize_simple_url(raw: str) -> str:
    url = raw.strip()
    if not url:
        return ""
    if not url.endswith("/"):
        url += "/"
    return url


def extract_host(url: str) -> str:
    parsed = urllib.parse.urlparse(url)
    return (parsed.hostname or "").strip()


def normalize_arch(raw_machine: str) -> str:
    m = (raw_machine or "").strip().lower()
    if m in ("amd64", "x86_64", "x64"):
        return "amd64"
    if m in ("arm64", "aarch64"):
        return "arm64"
    return m


def _parse_int_tuple(s: str, min_len: int = 2) -> tuple[int, ...] | None:
    nums = [int(p) for p in re.findall(r"\d+", s)]
    if not nums:
        return None
    while len(nums) < min_len:
        nums.append(0)
    return tuple(nums)


def detect_host_env() -> HostEnv:
    sys_name = platform.system().strip().lower()
    if sys_name.startswith("win"):
        os_name = "windows"
    elif sys_name == "darwin":
        os_name = "darwin"
    elif sys_name == "linux":
        os_name = "linux"
    else:
        os_name = sys_name

    arch = normalize_arch(platform.machine())
    mac_ver: tuple[int, int] | None = None
    glibc_ver: tuple[int, int] | None = None

    if os_name == "darwin":
        mv = _parse_int_tuple(platform.mac_ver()[0], 2)
        if mv is not None:
            mac_ver = (mv[0], mv[1])
    elif os_name == "linux":
        libc_name, libc_ver_str = platform.libc_ver()
        if libc_name.lower() == "glibc":
            gv = _parse_int_tuple(libc_ver_str, 2)
            if gv is not None:
                glibc_ver = (gv[0], gv[1])

    vi = sys.version_info
    return HostEnv(
        py_major=vi.major,
        py_minor=vi.minor,
        py_micro=vi.micro,
        os_name=os_name,
        arch=arch,
        mac_ver=mac_ver,
        glibc_ver=glibc_ver,
    )


def parse_version_tuple(ver_s: str, pad: int = 3) -> tuple[int, ...]:
    parts = [int(x) for x in ver_s.split(".") if x.isdigit()]
    while len(parts) < pad:
        parts.append(0)
    return tuple(parts)


def satisfies_requires_python(spec: str, py_ver: tuple[int, int, int]) -> bool:
    if not spec or not spec.strip():
        return True
    for raw_clause in html.unescape(spec).split(","):
        clause = raw_clause.strip()
        if not clause:
            continue
        m = re.match(r"^(>=|<=|!=|==|~=|>|<)\s*(\d+(?:\.\d+)*)(\.\*)?$", clause)
        if not m:
            continue
        op, ver_s, wild = m.groups()
        v = parse_version_tuple(ver_s, 3)[:3]
        prefix_len = len(ver_s.split("."))
        if op == ">=":
            if py_ver < v:
                return False
        elif op == ">":
            if py_ver <= v:
                return False
        elif op == "<=":
            if py_ver > v:
                return False
        elif op == "<":
            if py_ver >= v:
                return False
        elif op == "==":
            if wild:
                if py_ver[:prefix_len] != v[:prefix_len]:
                    return False
            elif py_ver != v:
                return False
        elif op == "!=":
            if wild:
                if py_ver[:prefix_len] == v[:prefix_len]:
                    return False
            elif py_ver == v:
                return False
        elif op == "~=":
            if py_ver < v:
                return False
            if prefix_len >= 2 and py_ver[: prefix_len - 1] != v[: prefix_len - 1]:
                return False
    return True


def _match_platform_subtag(subtag: str, env: HostEnv) -> int:
    """Return >0 priority score if ``subtag`` is compatible with ``env``, else 0."""
    st = subtag.lower()
    if env.os_name == "windows":
        if env.arch == "amd64" and st == "win_amd64":
            return 100
        if env.arch == "arm64" and st == "win_arm64":
            return 100
        return 0

    if env.os_name == "darwin":
        m = re.match(r"^macosx_(\d+)_(\d+)_(arm64|x86_64|universal2)$", st)
        if not m:
            return 0
        maj, minor, tag_arch = int(m.group(1)), int(m.group(2)), m.group(3)
        if env.mac_ver is not None and (maj, minor) > env.mac_ver:
            return 0
        if env.arch == "arm64":
            if tag_arch == "arm64":
                return 200 + maj * 10 + minor
            if tag_arch == "universal2":
                return 100 + maj * 10 + minor
            return 0
        if env.arch == "amd64":
            if tag_arch == "x86_64":
                return 200 + maj * 10 + minor
            if tag_arch == "universal2":
                return 100 + maj * 10 + minor
            return 0
        return 0

    if env.os_name == "linux":
        target_arch = "x86_64" if env.arch == "amd64" else ("aarch64" if env.arch == "arm64" else env.arch)
        if not target_arch:
            return 0
        m = re.match(r"^manylinux_(\d+)_(\d+)_([a-z0-9_]+)$", st)
        if m:
            g_maj, g_min, tag_arch = int(m.group(1)), int(m.group(2)), m.group(3)
            if tag_arch != target_arch:
                return 0
            if env.glibc_ver is not None and (g_maj, g_min) > env.glibc_ver:
                return 0
            return 200 + g_maj * 100 + g_min
        for legacy_prefix, g_ver in _MANYLINUX_LEGACY.items():
            if st == f"{legacy_prefix}_{target_arch}":
                if env.glibc_ver is not None and g_ver > env.glibc_ver:
                    return 0
                return 150 + g_ver[0] * 100 + g_ver[1]
        if st == f"linux_{target_arch}":
            return 50
        return 0

    return 0


def _wheel_regex(package: str) -> re.Pattern[str]:
    norm = re.sub(r"[-_.]+", "_", package.strip().lower())
    pat = _WHEEL_RE_CACHE.get(norm)
    if pat is None:
        pat = re.compile(
            rf"^{re.escape(norm)}-(?P<ver>\d+(?:\.\d+)*)(?:\+(?P<local>[A-Za-z0-9._]+))?"
            r"-(?P<py>[A-Za-z0-9._]+)-(?P<abi>[A-Za-z0-9._]+)-(?P<plat>[A-Za-z0-9._]+)\.whl$",
            re.IGNORECASE,
        )
        _WHEEL_RE_CACHE[norm] = pat
    return pat


class _SimpleLinkParser(HTMLParser):
    def __init__(self) -> None:
        super().__init__()
        self.links: list[tuple[str, str]] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        if tag.lower() != "a":
            return
        attr_map = {k.lower(): (v if v is not None else "") for k, v in attrs}
        if "data-yanked" in attr_map:
            return
        href = attr_map.get("href", "").strip()
        if href:
            self.links.append((href, attr_map.get("data-requires-python", "")))


def select_best_wheel(
    html_body: str,
    base_url: str,
    env: HostEnv,
    *,
    package: str = "torch",
    min_version: tuple[int, ...] = (2, 2, 0),
    mode: str = "pypi",
) -> WheelCandidate | None:
    parser = _SimpleLinkParser()
    parser.feed(html_body)

    wheel_re = _wheel_regex(package)
    cp_tag = f"cp{env.py_major}{env.py_minor}"
    py_ver = (env.py_major, env.py_minor, env.py_micro)
    best: WheelCandidate | None = None

    for raw_href, req_py in parser.links:
        if req_py and not satisfies_requires_python(req_py, py_ver):
            continue

        href_no_frag, _, frag = raw_href.partition("#")
        if not href_no_frag.lower().endswith(".whl"):
            continue

        resolved_url = urllib.parse.urljoin(base_url, href_no_frag)
        url_path = urllib.parse.urlparse(resolved_url).path
        filename = urllib.parse.unquote(url_path.rsplit("/", 1)[-1])
        if not is_safe_wheel_filename(filename):
            continue
        m = wheel_re.match(filename)
        if not m:
            continue

        ver = parse_version_tuple(m.group("ver"), 3)
        if ver < min_version:
            continue

        local = (m.group("local") or "").lower()
        if mode == "pytorch-cpu":
            if local not in ("", "cpu"):
                continue
            local_rank = 1 if local == "cpu" else 0
        else:
            if local:
                continue
            local_rank = 0

        py_tags = {t.lower() for t in m.group("py").split(".")}
        if cp_tag not in py_tags and f"py{env.py_major}" not in py_tags and "py3" not in py_tags:
            continue

        abi_tags = {t.lower() for t in m.group("abi").split(".")}
        if cp_tag not in abi_tags and "none" not in abi_tags and "abi3" not in abi_tags:
            continue

        plat_rank = max((_match_platform_subtag(st, env) for st in m.group("plat").split(".")), default=0)
        if plat_rank <= 0:
            continue

        sha256 = ""
        if frag:
            m_sha = re.search(r"(?:^|&)sha256=([0-9a-fA-F]{64})(?:&|$)", frag)
            if m_sha:
                sha256 = m_sha.group(1).lower()
        if not sha256:
            continue

        cand = WheelCandidate(
            version=ver,
            local_rank=local_rank,
            plat_rank=plat_rank,
            url=resolved_url,
            filename=filename,
            sha256=sha256,
        )
        if best is None or (cand.version, cand.local_rank, cand.plat_rank) > (
            best.version,
            best.local_rank,
            best.plat_rank,
        ):
            best = cand

    return best


def build_mirror_list(
    mode: str,
    *,
    custom_url: str | None = None,
    extra_mirrors: Sequence[tuple[str, str]] | None = None,
) -> list[tuple[str, str, bool]]:
    """Return ``[(display_name, normalized_index_url, is_custom), ...]`` deduplicated by URL."""
    base_mirrors = extra_mirrors if extra_mirrors is not None else (
        PYTORCH_CPU_MIRRORS if mode == "pytorch-cpu" else PYPI_MIRRORS
    )
    out: list[tuple[str, str, bool]] = []
    seen: set[str] = set()

    if custom_url:
        norm = normalize_simple_url(custom_url)
        if norm:
            host = extract_host(norm) or norm
            out.append((f"自定义镜像 ({host})", norm, True))
            seen.add(norm.rstrip("/").lower())

    for name, url in base_mirrors:
        norm = normalize_simple_url(url)
        key = norm.rstrip("/").lower()
        if norm and key not in seen:
            out.append((name, norm, False))
            seen.add(key)

    return out


def probe_mirrors(
    mirrors: Sequence[tuple[str, str, bool]],
    env: HostEnv,
    *,
    package: str = "torch",
    min_version: tuple[int, ...] = (2, 2, 0),
    mode: str = "pypi",
    resolve_wheel: bool = True,
    timeout: float = 4.0,
    max_wait: float = 4.5,
    early_wait: float = 1.2,
    early_min_ok: int = 3,
) -> list[ProbeResult]:
    """Probe mirrors concurrently on daemon threads with a strict wall-clock deadline.

    Unresponsive mirrors (including Windows ``getaddrinfo`` DNS hangs) never block past
    ``max_wait``; successful mirrors are ranked fastest-first (with any explicit custom
    mirror preserved first if reachable), followed by remaining mirrors in default order.
    """
    results: dict[int, ProbeResult] = {}
    lock = threading.Lock()
    done_event = threading.Event()
    total = len(mirrors)
    probe_pkg = package.strip().lower() or "torch"

    def _worker(idx: int, name: str, index_url: str, is_custom: bool) -> None:
        host = extract_host(index_url)
        target_url = urllib.parse.urljoin(index_url, f"{probe_pkg}/")
        t0 = time.monotonic()
        try:
            req = urllib.request.Request(
                target_url,
                headers={
                    "User-Agent": "SpireAdvisor/1.7 (mirror-probe)",
                    "Accept-Encoding": "gzip",
                },
            )
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                effective_url = resp.geturl() or target_url
                if resolve_wheel:
                    raw_bytes = resp.read()
                    if resp.headers.get("Content-Encoding", "").strip().lower() == "gzip":
                        raw_bytes = gzip.decompress(raw_bytes)
                    body = raw_bytes.decode("utf-8", errors="replace")
                else:
                    # Lightweight probe: read first 4 KB to confirm HTTP 200 & real throughput.
                    resp.read(4096)
                    body = ""
            elapsed_ms = max(1, int((time.monotonic() - t0) * 1000))
            wheel: WheelCandidate | None = None
            if resolve_wheel and body:
                wheel = select_best_wheel(
                    body,
                    effective_url,
                    env,
                    package=probe_pkg,
                    min_version=min_version,
                    mode=mode,
                )
            res = ProbeResult(
                name=name,
                index_url=index_url,
                host=host,
                latency_ms=elapsed_ms,
                wheel_url=wheel.url if wheel else "",
                wheel_filename=wheel.filename if wheel else "",
                wheel_sha256=wheel.sha256 if wheel else "",
                is_custom=is_custom,
                ok=True,
            )
        except Exception:
            res = ProbeResult(
                name=name,
                index_url=index_url,
                host=host,
                latency_ms=-1,
                wheel_url="",
                wheel_filename="",
                wheel_sha256="",
                is_custom=is_custom,
                ok=False,
            )

        with lock:
            results[idx] = res
            if len(results) >= total:
                done_event.set()

    start = time.monotonic()
    for idx, (name, index_url, is_custom) in enumerate(mirrors):
        th = threading.Thread(
            target=_worker,
            args=(idx, name, index_url, is_custom),
            name=f"mirror-probe-{idx}",
            daemon=True,
        )
        th.start()

    while True:
        elapsed = time.monotonic() - start
        with lock:
            done_count = len(results)
            ok_count = sum(1 for r in results.values() if r.ok)
            custom_pending = any(
                mirrors[i][2] and i not in results for i in range(total)
            )
        if done_count >= total:
            break
        if elapsed >= max_wait:
            break
        if (
            not custom_pending
            and elapsed >= early_wait
            and ok_count >= min(early_min_ok, total)
        ):
            break
        remaining = max(0.02, min(0.05, max_wait - elapsed))
        done_event.wait(timeout=remaining)

    with lock:
        snapshot = dict(results)

    ranked_ok: list[tuple[int, ProbeResult]] = []
    fallback_rest: list[ProbeResult] = []

    for idx, (name, index_url, is_custom) in enumerate(mirrors):
        r = snapshot.get(idx)
        if r is not None and r.ok:
            ranked_ok.append((idx, r))
        else:
            fallback_rest.append(
                ProbeResult(
                    name=name,
                    index_url=index_url,
                    host=extract_host(index_url),
                    latency_ms=-1,
                    wheel_url="",
                    wheel_filename="",
                    wheel_sha256="",
                    is_custom=is_custom,
                    ok=False,
                )
            )

    # Custom mirror (if explicitly configured and reachable) always stays first;
    # otherwise sort reachable mirrors by latency_ms ascending, preserving default order on ties.
    ranked_ok.sort(key=lambda item: (0 if item[1].is_custom else 1, item[1].latency_ms, item[0]))
    return [r for _, r in ranked_ok] + fallback_rest


def format_probe_line(r: ProbeResult) -> str:
    """Format a single ``|``-delimited line safe for both PowerShell and POSIX ``sh`` ``read``."""
    def _clean(val: str) -> str:
        s = (val or "").replace("|", "").replace("\r", "").replace("\n", "").strip()
        return s if s else "-"

    return "|".join(
        (
            _clean(r.name),
            _clean(r.index_url),
            _clean(r.host),
            str(r.latency_ms),
            _clean(r.wheel_url),
            _clean(r.wheel_filename),
            _clean(r.wheel_sha256),
        )
    )


def verify_wheel(path: Path, *, expected_sha256: str = "", min_bytes: int = 5_000_000) -> tuple[bool, str]:
    if not path.is_file():
        return False, f"wheel file not found: {path}"
    size = path.stat().st_size
    if size < min_bytes:
        return False, f"wheel too small ({size} B < {min_bytes} B)"

    sha_target = (expected_sha256 or "").strip().lower()
    if sha_target == "-":
        sha_target = ""
    if not sha_target:
        return False, "missing_sha256"
    if not _SHA256_HEX_RE.match(sha_target):
        return False, f"invalid_sha256: {sha_target[:32]}"

    h = hashlib.sha256()
    with path.open("rb") as f:
        while True:
            chunk = f.read(1024 * 1024)
            if not chunk:
                break
            h.update(chunk)
    actual = h.hexdigest().lower()
    if actual != sha_target:
        return False, f"sha256 mismatch: expected {sha_target[:16]}..., got {actual[:16]}..."

    try:
        with zipfile.ZipFile(path, "r") as zf:
            names = zf.namelist()
            if not any(n.endswith(".dist-info/METADATA") for n in names):
                return False, "missing .dist-info/METADATA inside wheel"
    except zipfile.BadZipFile as exc:
        return False, f"invalid zip archive: {exc}"
    except Exception as exc:
        return False, f"wheel inspection error: {exc}"

    return True, f"ok ({size} B)"


def _cmd_probe(args: argparse.Namespace) -> int:
    env = detect_host_env()
    env_key = "SPIREADVISOR_TORCH_INDEX" if args.mode == "pytorch-cpu" else "SPIREADVISOR_PIP_INDEX"
    custom_url = args.custom_index or os.environ.get(env_key, "")
    mirrors = build_mirror_list(args.mode, custom_url=custom_url)
    min_ver = parse_version_tuple(args.min_version, 3)

    ranked = probe_mirrors(
        mirrors,
        env,
        package=args.package,
        min_version=min_ver,
        mode=args.mode,
        resolve_wheel=not args.no_wheel,
        timeout=args.timeout,
        max_wait=args.max_wait,
        early_wait=args.early_wait,
    )
    lines = [format_probe_line(row) for row in ranked]
    if args.out:
        out_path = Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text("\n".join(lines) + ("\n" if lines else ""), encoding="utf-8")
    else:
        for line in lines:
            print(line)
        sys.stdout.flush()
    # Daemon DNS/socket threads on Windows may linger inside getaddrinfo(); exit immediately
    # after flushing stdout/file so bootstrap startup never stalls waiting for dead mirrors.
    os._exit(0)


def _cmd_verify(args: argparse.Namespace) -> int:
    ok, msg = verify_wheel(
        Path(args.wheel),
        expected_sha256=args.sha256 or "",
        min_bytes=args.min_bytes,
    )
    if ok:
        print(msg, flush=True)
        return 0
    print(f"wheel verify failed: {msg}", file=sys.stderr, flush=True)
    return 1


def main(argv: Iterable[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="SpireAdvisor mirror probe & wheel verifier")
    sub = parser.add_subparsers(dest="cmd", required=True)

    p_probe = sub.add_parser("probe", help="Probe mirrors concurrently and print ranked lines")
    p_probe.add_argument("--mode", choices=("pypi", "pytorch-cpu"), default="pypi")
    p_probe.add_argument("--package", default="torch")
    p_probe.add_argument("--min-version", default="2.2.0")
    p_probe.add_argument("--no-wheel", action="store_true")
    p_probe.add_argument("--custom-index", default="")
    p_probe.add_argument("--timeout", type=float, default=4.0)
    p_probe.add_argument("--max-wait", type=float, default=4.5)
    p_probe.add_argument("--early-wait", type=float, default=1.2)
    p_probe.add_argument("--out", default="", help="Write UTF-8 output lines to file instead of stdout")
    p_probe.set_defaults(func=_cmd_probe)

    p_verify = sub.add_parser("verify", help="Verify downloaded wheel integrity")
    p_verify.add_argument("wheel")
    p_verify.add_argument("--sha256", default="")
    p_verify.add_argument("--min-bytes", type=int, default=5_000_000)
    p_verify.set_defaults(func=_cmd_verify)

    args = parser.parse_args(list(argv) if argv is not None else None)
    return int(args.func(args))


if __name__ == "__main__":
    raise SystemExit(main())
