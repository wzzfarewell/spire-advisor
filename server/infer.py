"""Inference engine for SpireAdvisor: checkpoint loading, hash-resolved vocab/catalog/removal,
per-game PublicHistory + CycleBan trackers, UXGuard v6 zero-loss polish, optional per-character
auto model switching, and exact SpireNet single-frame forward."""
from __future__ import annotations

import dataclasses
import json
import logging
import math
import os
import pickletools
import re
import sys
import threading
import time
import types
import typing
import zipfile
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Literal, Mapping, Sequence

_SERVER_DIR = Path(__file__).resolve().parent
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

import numpy as np
import torch
from torch import Tensor

import spire.schema as schema_mod
from spire.cycle import CycleBan, CycleStatus
from spire.history import PublicHistory
from spire.model import ModelConfig, SpireNet, model_config_dict
from spire.proto import Frame, parse_frame
from spire.removal import TABLE_VERSION as REMOVAL_TABLE_VERSION, RemovalRule, load_rule
from spire.rules import RULES_MODES
from spire.schema import G, Kind, ResetFlag, SeatCol, Table, n_tables_for, reset_flags_for
from spire.tokenize import (
    Ent,
    Sample,
    Tokenizer,
    TokenizerConfig,
    batch_to,
    history_width,
)
from spire.vocab import Catalog, Vocab, make_synthetic_catalog, make_synthetic_vocab
from ux_guard import UXGuard, UXGuardDecision

log = logging.getLogger("advisor_infer")

# Known v0.114.0, v0.113.1, and v0.113.0 hashes (append-only category ids).
VOCAB_HASH_V01140 = -2099757099  # 0x82D83FD5
CATALOG_HASH_V01140 = -1799481386  # 0x94BE17D6
VOCAB_HASH_V01131 = -1205581798  # 0xB824481A
CATALOG_HASH_V01131 = 1838713250  # 0x6D9889A2
VOCAB_HASH_V01130 = 1201051404  # 0x4796970C
CATALOG_HASH_V01130 = 191823033  # 0x0B6EFCB9
COMPATIBLE_VOCAB_HASHES = frozenset({VOCAB_HASH_V01140, VOCAB_HASH_V01131, VOCAB_HASH_V01130})

DEFAULT_FLOORS_SCALE = 50.0
WEIGHTS_DOWNLOAD_URL = "https://github.com/YuuLuo/spirenet/releases"
VALID_RULES_MODES: tuple[str, ...] = ("ckpt", *RULES_MODES)


def _build_dataclass(cls: Any, data: Any) -> Any:
    """Recursively build dataclass ``cls`` from plain dict/list data; unknown keys raise."""
    if data is None:
        return None
    if isinstance(cls, type) and dataclasses.is_dataclass(cls):
        if isinstance(data, cls):
            return data
        if not isinstance(data, Mapping):
            raise TypeError(f"{cls.__name__}: expected a mapping, got {data!r}")
        hints = typing.get_type_hints(cls)
        names = {f.name for f in dataclasses.fields(cls)}
        unknown = set(data) - names
        if unknown:
            raise ValueError(f"{cls.__name__}: unknown keys {sorted(unknown)}")
        return cls(**{k: _build_dataclass(hints[k], v) for k, v in data.items()})
    origin = typing.get_origin(cls)
    args = typing.get_args(cls)
    if origin in (typing.Union, types.UnionType):
        inner = [a for a in args if a is not type(None)]
        return _build_dataclass(inner[0], data) if len(inner) == 1 else data
    if origin is tuple:
        if len(args) == 2 and args[1] is Ellipsis:
            return tuple(_build_dataclass(args[0], x) for x in data)
        return tuple(_build_dataclass(a, x) for a, x in zip(args, data))
    if cls is float and isinstance(data, int):
        return float(data)
    return data


_NAT_SPLIT_RE = re.compile(r"(\d+)")
_KNOWN_CHARACTERS = frozenset({"IRONCLAD", "SILENT", "DEFECT", "FOOL", "REGENT", "NECROBINDER"})
_CHAR_DISPLAY_ORDER: dict[str, int] = {
    "IRONCLAD": 0,
    "SILENT": 1,
    "DEFECT": 2,
    "REGENT": 3,
    "NECROBINDER": 4,
    "FOOL": 5,
}
_EXPLICIT_CHAR_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    ("DEFECT", re.compile(r"(?<![a-z])(?:defect|robot)(?![a-z])|故障|机器人")),
    ("IRONCLAD", re.compile(r"(?<![a-z])(?:ironclad|warrior)(?![a-z])|铁甲|战士")),
    ("FOOL", re.compile(r"(?<![a-z])fool(?![a-z])|愚者")),
    ("REGENT", re.compile(r"(?<![a-z])regent(?![a-z])|储君")),
    ("NECROBINDER", re.compile(r"(?<![a-z])(?:necrobinder|necro)(?![a-z])|亡灵|契约师")),
    ("SILENT", re.compile(r"(?<![a-z])silent(?![a-z])|静默|猎手")),
)
_SERIES_CHAR_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    ("DEFECT", re.compile(r"(?<![a-z0-9])s(?:48|61)(?:[a-z]|v\d+)?(?![a-z0-9])")),
    ("IRONCLAD", re.compile(r"(?<![a-z0-9])s49(?:[a-z]|v\d+)?(?![a-z0-9])")),
    ("FOOL", re.compile(r"(?<![a-z0-9])s(?:44|60)(?:[a-z]|v\d+)?(?![a-z0-9])")),
    ("REGENT", re.compile(r"(?<![a-z0-9])s58(?:[a-z]|v\d+)?(?![a-z0-9])")),
    ("NECROBINDER", re.compile(r"(?<![a-z0-9])s50(?:[a-z]|v\d+)?(?![a-z0-9])")),
    ("SILENT", re.compile(r"(?<![a-z0-9])s(?:25|34|35|54|59)(?:[a-z]|v\d+)?(?![a-z0-9])")),
)
_CKPT_CHAR_CACHE: dict[tuple[str, int, int], str | None] = {}
_CKPT_PROBE_CACHE: dict[tuple[str, int, int], str | None] = {}
_FAILED_CKPT_COOLDOWN_S = 30.0
_MAX_PKL_PROBE_BYTES = 4 * 1024 * 1024


def _natural_sort_key(path: Path) -> tuple[Any, ...]:
    """Natural numeric sort key so e.g. v10 > v2 and s49_1000 > s49_200."""
    parts = _NAT_SPLIT_RE.split(path.name.lower())
    return tuple((0, int(p)) if p.isdigit() else (1, p) for p in parts)


def _file_stat_sig(path: Path) -> tuple[int, int] | None:
    try:
        st = path.stat()
        return (st.st_mtime_ns, st.st_size)
    except OSError:
        return None


def _normalize_character_name(val: Any) -> str | None:
    if not isinstance(val, str):
        return None
    up = val.strip().upper()
    if up in _KNOWN_CHARACTERS:
        return up
    if up in ("ROBOT", "THE_DEFECT"):
        return "DEFECT"
    if up in ("NECRO", "THE_NECROBINDER"):
        return "NECROBINDER"
    if up in ("THE_SILENT",):
        return "SILENT"
    if up in ("THE_IRONCLAD", "WARRIOR"):
        return "IRONCLAD"
    if up in ("THE_FOOL",):
        return "FOOL"
    if up in ("THE_REGENT",):
        return "REGENT"
    return None


def _infer_character_from_text(text: Any) -> str | None:
    """Infer canonical character from a filename stem or checkpoint run label (explicit names beat series codes)."""
    if not isinstance(text, str):
        return None
    s = text.strip()
    if not s:
        return None
    direct = _normalize_character_name(s)
    if direct is not None:
        return direct
    low = s.lower()
    for char_name, pat in _EXPLICIT_CHAR_PATTERNS:
        if pat.search(low) is not None:
            return char_name
    for char_name, pat in _SERIES_CHAR_PATTERNS:
        if pat.search(low) is not None:
            return char_name
    return None


def extract_character_from_ckpt(ck: Mapping[str, Any]) -> str | None:
    """Extract canonical character name from checkpoint metadata if unambiguously present."""
    for section_key in ("extra", "config"):
        sec = ck.get(section_key)
        if not isinstance(sec, Mapping):
            continue
        ch = _normalize_character_name(sec.get("character"))
        if ch is not None:
            return ch
        chars = sec.get("characters")
        if isinstance(chars, (list, tuple)) and len(chars) == 1:
            ch = _normalize_character_name(chars[0])
            if ch is not None:
                return ch
    for section_key in ("extra", "config"):
        sec = ck.get(section_key)
        if not isinstance(sec, Mapping):
            continue
        ch = _infer_character_from_text(sec.get("run"))
        if ch is not None:
            return ch
    extra = ck.get("extra")
    if isinstance(extra, Mapping):
        mc = extra.get("model_config")
        if isinstance(mc, Mapping) and mc.get("fool_mech") is True:
            return "FOOL"
    return None


def probe_character_from_ckpt_file(path: Path) -> str | None:
    """Fast, zero-execution metadata probe reading only ``data.pkl`` inside a PyTorch zip checkpoint (~1-3 ms)."""
    sig = _file_stat_sig(path)
    cache_key: tuple[str, int, int] | None = None
    if sig is not None:
        try:
            cache_key = (str(path.resolve()), sig[0], sig[1])
        except OSError:
            cache_key = (str(path), sig[0], sig[1])
        if cache_key in _CKPT_PROBE_CACHE:
            return _CKPT_PROBE_CACHE[cache_key]

    resolved: str | None = None
    try:
        if zipfile.is_zipfile(path):
            with zipfile.ZipFile(path, "r") as zf:
                pkl_info = next((zi for zi in zf.infolist() if zi.filename.endswith("data.pkl")), None)
                if pkl_info is not None and 0 < pkl_info.file_size <= _MAX_PKL_PROBE_BYTES:
                    raw = zf.read(pkl_info.filename)
                    chars_single: list[str] = []
                    runs: list[str] = []
                    explicit_char: str | None = None
                    has_fool_mech = False
                    prev_str: str | None = None
                    in_chars = False
                    cur_chars: list[str] = []
                    for op, arg, _pos in pickletools.genops(raw):
                        name = op.name
                        if name in (
                            "SHORT_BINUNICODE",
                            "BINUNICODE",
                            "BINUNICODE8",
                            "UNICODE",
                            "SHORT_BINSTRING",
                            "BINSTRING",
                            "STRING",
                        ):
                            s = arg if isinstance(arg, str) else arg.decode("utf-8", "ignore")
                            if in_chars:
                                cur_chars.append(s)
                            elif prev_str == "character":
                                ch = _normalize_character_name(s)
                                if ch is not None and explicit_char is None:
                                    explicit_char = ch
                            elif prev_str == "run":
                                runs.append(s)
                            if s == "characters":
                                in_chars = True
                                cur_chars = []
                            prev_str = s
                        elif name in ("APPEND", "APPENDS", "TUPLE1", "TUPLE2", "TUPLE3", "TUPLE"):
                            if in_chars:
                                if len(cur_chars) == 1:
                                    ch = _normalize_character_name(cur_chars[0])
                                    if ch is not None:
                                        chars_single.append(ch)
                                in_chars = False
                            prev_str = None
                        elif name in ("EMPTY_LIST", "MARK"):
                            prev_str = None
                        elif name in ("NEWTRUE", "NEWFALSE"):
                            if prev_str == "fool_mech" and name == "NEWTRUE":
                                has_fool_mech = True
                            prev_str = None
                        elif name not in ("MEMOIZE", "BINPUT", "LONG_BINPUT", "PUT"):
                            in_chars = False
                            prev_str = None

                    if explicit_char is not None:
                        resolved = explicit_char
                    elif chars_single:
                        resolved = chars_single[0]
                    else:
                        for r in runs:
                            ch = _infer_character_from_text(r)
                            if ch is not None:
                                resolved = ch
                                break
                        if resolved is None and has_fool_mech:
                            resolved = "FOOL"
    except Exception:
        resolved = None

    if cache_key is not None:
        _CKPT_PROBE_CACHE[cache_key] = resolved
    return resolved


def cache_ckpt_character(path: Path, char: str | None) -> None:
    """Record resolved character metadata for ``path`` keyed by (resolved_path, mtime_ns, size)."""
    sig = _file_stat_sig(path)
    if sig is None:
        return
    try:
        key = (str(path.resolve()), sig[0], sig[1])
    except OSError:
        key = (str(path), sig[0], sig[1])
    _CKPT_CHAR_CACHE[key] = _normalize_character_name(char)


def infer_character_from_ckpt_name(path: Path, *, probe_file: bool = True) -> str | None:
    """Infer character key (e.g. 'SILENT', 'DEFECT', 'IRONCLAD', 'FOOL', 'REGENT', 'NECROBINDER') from cached metadata, filename, or fast zip metadata probe."""
    sig = _file_stat_sig(path)
    if sig is not None:
        try:
            key = (str(path.resolve()), sig[0], sig[1])
        except OSError:
            key = (str(path), sig[0], sig[1])
        if key in _CKPT_CHAR_CACHE:
            cached = _CKPT_CHAR_CACHE[key]
            if cached is not None:
                return cached
    by_name = _infer_character_from_text(path.stem)
    if by_name is not None:
        return by_name
    if probe_file and sig is not None:
        return probe_character_from_ckpt_file(path)
    return None


def resolve_models_dir(models_dir: Path | None = None) -> Path:
    """Resolve the models/ directory (explicit argument > SPIREADVISOR_MODELS_DIR env > repo models/)."""
    if models_dir is not None:
        return Path(models_dir)
    env_dir = os.environ.get("SPIREADVISOR_MODELS_DIR", "").strip()
    if env_dir:
        return Path(env_dir)
    return _REPO_DIR / "models"


def _iter_model_files(
    models_dir: Path | None = None,
    *,
    extra_models_dirs: Sequence[Path] = (),
) -> list[Path]:
    """Return deduplicated .pt files across primary and extra models directories (natural ascending order)."""
    dirs: list[Path] = []
    if models_dir is not None:
        dirs.append(Path(models_dir))
    else:
        dirs.append(resolve_models_dir(None))
    for ed in extra_models_dirs:
        if ed is not None:
            dirs.append(Path(ed))
    seen_dirs: set[str] = set()
    seen_files: set[Path] = set()
    found: list[Path] = []
    for d in dirs:
        try:
            dk = str(d.resolve())
        except OSError:
            dk = str(d)
        if dk in seen_dirs or not d.is_dir():
            continue
        seen_dirs.add(dk)
        for p in d.glob("*.pt"):
            if not p.is_file():
                continue
            rp = p.resolve()
            if rp not in seen_files:
                seen_files.add(rp)
                found.append(rp)
    found.sort(key=_natural_sort_key)
    return found


def discover_character_ckpts(
    models_dir: Path | None = None,
    *,
    exclude: Iterable[Path] = (),
    extra_models_dirs: Sequence[Path] = (),
) -> dict[str, Path]:
    """Discover per-character .pt checkpoints in models/ (highest natural-sorted file wins per character)."""
    excluded = {Path(p).resolve() for p in exclude}
    found: dict[str, Path] = {}
    for rp in _iter_model_files(models_dir, extra_models_dirs=extra_models_dirs):
        if rp in excluded:
            continue
        ch = infer_character_from_ckpt_name(rp)
        if ch is not None:
            found[ch] = rp
    return found


def candidate_ckpts(
    models_dir: Path | None = None,
    selector: str = "auto",
    *,
    extra_models_dirs: Sequence[Path] = (),
) -> list[Path]:
    """Return ordered deduplicated candidate .pt checkpoints in models/ (highest natural-sorted first)."""
    pts_desc = list(reversed(_iter_model_files(models_dir, extra_models_dirs=extra_models_dirs)))
    if not pts_desc:
        return []
    sel = (selector or "auto").strip()
    out: list[Path] = []
    seen: set[Path] = set()

    def _add(p: Path) -> None:
        if p not in seen:
            seen.add(p)
            out.append(p)

    if not sel or sel.lower() == "auto":
        char_map = discover_character_ckpts(models_dir, extra_models_dirs=extra_models_dirs)
        if "SILENT" in char_map:
            _add(char_map["SILENT"])
        for ch in ("IRONCLAD", "DEFECT", "FOOL", "REGENT", "NECROBINDER"):
            if ch in char_map:
                _add(char_map[ch])
        for p in pts_desc:
            _add(p)
        return out

    sel_up = sel.upper()
    sel_low = sel.lower()
    for p in pts_desc:
        if p.name.lower() == sel_low or p.stem.lower() == sel_low:
            _add(p)
    for p in pts_desc:
        if infer_character_from_ckpt_name(p) == sel_up:
            _add(p)
    for p in pts_desc:
        if sel_low in p.name.lower():
            _add(p)
    return out


def find_default_ckpt(models_dir: Path | None = None) -> Path | None:
    """Return the default .pt checkpoint in models/ (preferring SILENT when multiple exist)."""
    cands = candidate_ckpts(models_dir, "auto")
    return cands[0] if cands else None


def find_ckpt_for_selector(selector: str, models_dir: Path | None = None) -> Path | None:
    """Resolve --model selector ('auto', 'silent', 'defect', 'ironclad', 'fool', 'regent', 'necrobinder', or filename substring)."""
    cands = candidate_ckpts(models_dir, selector)
    return cands[0] if cands else None


def _finite_float(x: float, default: float = 0.0) -> float:
    return x if math.isfinite(x) else default


def _bf16_autocast_enabled(device: torch.device) -> bool:
    return device.type == "cuda" and bool(torch.cuda.is_bf16_supported())


def hex32(x: int) -> str:
    return f"0x{int(x) & 0xFFFFFFFF:08X}"


def _clear_accelerator_cache(device: torch.device) -> None:
    if device.type == "cuda":
        try:
            torch.cuda.empty_cache()
        except Exception:
            pass
    elif device.type == "mps":
        try:
            torch.mps.empty_cache()
        except Exception:
            pass


def resolve_device(spec: str) -> torch.device:
    """Resolve 'auto' | 'cuda' | 'mps' | 'cpu' (or 'cuda:N') without silent fallbacks on explicit choices."""
    if spec == "auto":
        if torch.cuda.is_available():
            return torch.device("cuda")
        mps = getattr(torch.backends, "mps", None)
        if mps is not None and mps.is_available():
            return torch.device("mps")
        return torch.device("cpu")
    dev = torch.device(spec)
    if dev.type == "cuda" and not torch.cuda.is_available():
        raise RuntimeError(f"requested device {spec!r} but CUDA is not available")
    if dev.type == "mps":
        mps = getattr(torch.backends, "mps", None)
        if mps is None or not mps.is_available():
            raise RuntimeError(f"requested device {spec!r} but MPS is not available")
    return dev


def _unique_dirs(dirs: Sequence[Path]) -> list[Path]:
    out: list[Path] = []
    seen: set[str] = set()
    for d in dirs:
        try:
            key = str(d.resolve())
        except OSError:
            key = str(d)
        if key not in seen:
            seen.add(key)
            out.append(d)
    return out


def candidate_vocab_dirs(ckpt_path: Path, extra: Mapping[str, Any], vocab_dir: Path | None = None) -> list[Path]:
    """Local directories searched for vocab.json / catalog.json."""
    dirs: list[Path] = []
    if vocab_dir is not None:
        vd = Path(vocab_dir)
        dirs.append(vd)
        dirs.append(vd / "v01131")
    dirs.extend([
        _REPO_DIR / "vocab",
        _REPO_DIR / "vocab" / "v01131",
        _SERVER_DIR / "vocab",
        _SERVER_DIR / "vocab" / "v01131",
        ckpt_path.parent.parent / "vocab",
        ckpt_path.parent.parent / "vocab" / "v01131",
        ckpt_path.parent / "vocab",
        ckpt_path.parent,
    ])
    raw_v = extra.get("vocab")
    if isinstance(raw_v, str) and raw_v not in ("synthetic", "host", "none"):
        p = Path(raw_v)
        if p.is_file():
            dirs.append(p.parent)
    return _unique_dirs(dirs)


_KNOWN_VOCAB_VERSIONS: dict[int, str] = {
    VOCAB_HASH_V01140: "STS2 v0.114.0 (vocab/vocab.json)",
    VOCAB_HASH_V01131: "STS2 v0.113.1 (vocab/v01131/vocab.json)",
    VOCAB_HASH_V01130: "STS2 v0.113.0",
}


def resolve_vocab_and_catalog(
    ckpt_path: Path,
    extra: Mapping[str, Any],
    vocab_dir: Path | None = None,
) -> tuple[Vocab, Path | None, Catalog | None, Path | None]:
    """Resolve local vocab.json and catalog.json strictly by the checkpoint's hashes."""
    want_vhash = int(extra["vocab_hash"])
    want_chash = int(extra["catalog_hash"])
    raw_v = str(extra["vocab"])
    raw_c = str(extra["catalog"])

    if raw_v == "synthetic":
        vocab = Vocab(make_synthetic_vocab())
        if vocab.hash != want_vhash:
            raise ValueError(
                f"synthetic vocab hash {hex32(vocab.hash)} != checkpoint {hex32(want_vhash)}"
            )
        vocab_path: Path | None = None
    else:
        searched: list[str] = []
        vocab = None
        vocab_path = None
        for d in candidate_vocab_dirs(ckpt_path, extra, vocab_dir):
            p = d / "vocab.json"
            if not p.is_file():
                continue
            v = Vocab.load(p)
            searched.append(f"{p} ({hex32(v.hash)})")
            if v.hash == want_vhash:
                vocab = v
                vocab_path = p.resolve()
                break
        if vocab is None:
            ver_hint = _KNOWN_VOCAB_VERSIONS.get(want_vhash)
            hint_txt = f" [checkpoint targets {ver_hint}]" if ver_hint else ""
            raise FileNotFoundError(
                f"no local vocab.json matches checkpoint vocab_hash {hex32(want_vhash)} ({want_vhash}){hint_txt}; "
                f"checked: {searched}"
            )

    if raw_c == "none":
        catalog: Catalog | None = None
        catalog_path: Path | None = None
        if want_chash != 0:
            raise ValueError(f"checkpoint catalog is 'none' but catalog_hash={hex32(want_chash)}")
    elif raw_c == "synthetic":
        catalog = Catalog(make_synthetic_catalog(vocab, seed=1), vocab)
        catalog_path = None
        if catalog.hash != want_chash:
            raise ValueError(
                f"synthetic catalog hash {hex32(catalog.hash)} != checkpoint {hex32(want_chash)}"
            )
    else:
        cdirs = candidate_vocab_dirs(ckpt_path, extra, vocab_dir)
        if vocab_path is not None:
            cdirs = _unique_dirs([vocab_path.parent, *cdirs])
        searched_c: list[str] = []
        catalog = None
        catalog_path = None
        for d in cdirs:
            p = d / "catalog.json"
            if not p.is_file():
                continue
            try:
                c = Catalog.load(p, vocab)
            except Exception as e:
                searched_c.append(f"{p} (incompatible: {e})")
                continue
            searched_c.append(f"{p} ({hex32(c.hash)})")
            if c.hash == want_chash:
                catalog = c
                catalog_path = p.resolve()
                break
        if catalog is None:
            raise FileNotFoundError(
                f"no local catalog.json matches checkpoint catalog_hash {hex32(want_chash)} ({want_chash}); "
                f"checked: {searched_c}"
            )

    return vocab, vocab_path, catalog, catalog_path


def resolve_removal_ratings(
    ckpt_path: Path,
    vocab: Vocab,
    extra_ratings: str,
    vocab_dir: Path | None = None,
) -> Path:
    """Resolve local removal-ratings.json strictly by version and vocab.hash."""
    candidates: list[Path] = []
    if vocab_dir is not None:
        vd = Path(vocab_dir)
        candidates.append(vd / "removal-ratings.json")
        candidates.append(vd / "v01131" / "removal-ratings.json")
    candidates.extend([
        _REPO_DIR / "vocab" / "removal-ratings.json",
        _REPO_DIR / "vocab" / "v01131" / "removal-ratings.json",
        _SERVER_DIR / "vocab" / "removal-ratings.json",
        _SERVER_DIR / "vocab" / "v01131" / "removal-ratings.json",
        ckpt_path.parent.parent / "vocab" / "removal-ratings.json",
        ckpt_path.parent.parent / "vocab" / "v01131" / "removal-ratings.json",
        ckpt_path.parent / "removal-ratings.json",
    ])
    if extra_ratings:
        p = Path(extra_ratings)
        if p.is_file():
            candidates.append(p)
    checked: list[str] = []
    seen: set[str] = set()
    for p in candidates:
        if not p.is_file():
            continue
        key = str(p.resolve())
        if key in seen:
            continue
        seen.add(key)
        table = json.loads(p.read_text(encoding="utf-8"))
        vh = int(table.get("vocab_hash", 0))
        ver = table.get("version")
        checked.append(f"{p} (v={ver}, hash={hex32(vh)})")
        if ver == REMOVAL_TABLE_VERSION and vh == vocab.hash:
            return p.resolve()
    raise FileNotFoundError(
        f"no local removal-ratings.json matches vocab_hash {hex32(vocab.hash)} ({vocab.hash}); "
        f"checked: {checked}"
    )


@dataclass
class LoadedModel:
    ckpt_path: Path
    weights: Literal["ema", "online"]
    requested_rules_mode: str
    device: torch.device
    vocab: Vocab
    vocab_path: Path | None
    catalog: Catalog | None
    catalog_path: Path | None
    removal_path: Path | None
    removal: RemovalRule | None
    tok: Tokenizer
    net: SpireNet
    version: int
    samples_seen: int
    floors_scale: float
    extra: dict[str, Any]
    accepted_vocab_hashes: frozenset[int]
    raw_score_box: list[Tensor | None]
    ckpt_reset_flags: int | None = None
    character: str | None = None

    @property
    def effective_character(self) -> str | None:
        if self.character is not None:
            return self.character
        return infer_character_from_ckpt_name(self.ckpt_path, probe_file=False)

    @property
    def reset_flags(self) -> int:
        tc = self.tok.config
        c5 = bool(getattr(tc, "calc5_inputs", False))
        c6 = bool(getattr(tc, "calc6_inputs", False))
        base = int(
            reset_flags_for(
                tc.forecast,
                calc=tc.calc,
                map_in_combat=tc.route_summary,
                known_draw_positions=tc.known_draw_positions,
                structured_obs=tc.structured_obs,
                public_inputs_v2=tc.public_inputs_v2,
                calc3=bool(tc.public_inputs_v2 and tc.calc),
                calc4=bool(c5 or c6),
                calc5=bool(c5 or c6),
                calc6=c6,
            )
        )
        if self.ckpt_reset_flags is not None:
            base |= int(self.ckpt_reset_flags) & ~int(ResetFlag.HIDDEN)
        return base

    @property
    def expected_n_tables(self) -> int:
        tc = self.tok.config
        c5 = bool(getattr(tc, "calc5_inputs", False))
        c6 = bool(getattr(tc, "calc6_inputs", False))
        return int(
            n_tables_for(
                tc.forecast,
                tc.calc,
                hidden=self.tok.allow_hidden,
                structured_obs=tc.structured_obs,
                public_inputs_v2=tc.public_inputs_v2,
                calc5_inputs=c5,
                calc6_inputs=c6,
            )
        )

    @property
    def allowed_n_tables(self) -> tuple[int, ...]:
        exact = self.expected_n_tables
        tc = self.tok.config
        if getattr(tc, "calc5_inputs", False) or getattr(tc, "calc6_inputs", False):
            return (exact,)
        if tc.public_inputs_v2:
            # Accept both 6-table r2 PubV2 frames (27/26) and 4-table r1 PubV2 frames (25/24),
            # while still rejecting stale 20/21 frames so auto-switch triggers reset_flags_mismatch.
            return (exact - 2, exact)
        return (exact,)

    def summary(self) -> dict[str, Any]:
        tc = self.tok.config
        mc_dict = dict(model_config_dict(self.net.config))
        mc_dict["orb_control_v1"] = bool(getattr(self.net.config, "orb_control_v1", False))
        return {
            "name": self.ckpt_path.stem,
            "file": self.ckpt_path.name,
            "character": self.effective_character,
            "version": self.version,
            "samples_seen": self.samples_seen,
            "model_config": mc_dict,
            "tokenizer": {
                "pool_children": tc.pool_children,
                "public_history": tc.public_history,
                "cycle_ban": tc.cycle_ban,
                "commit_select": tc.commit_select,
                "removal_rule": tc.removal_rule,
                "rules_mode": tc.rules_mode,
                "forecast": tc.forecast,
                "calc": tc.calc,
                "map_tokens": tc.map_tokens,
                "route_summary": tc.route_summary,
                "second_boss_table": tc.second_boss_table,
                "coop_features": tc.coop_features,
                "mend_target": tc.mend_target,
                "mask_dominated_potion_discard": tc.mask_dominated_potion_discard,
                "mask_reward_relic_before_card": tc.mask_reward_relic_before_card,
                "known_draw_positions": tc.known_draw_positions,
                "structured_obs": tc.structured_obs,
                "public_inputs_v2": tc.public_inputs_v2,
                "calc5_inputs": bool(getattr(tc, "calc5_inputs", False)),
                "calc6_inputs": bool(getattr(tc, "calc6_inputs", False)),
                "reset_flags": int(self.reset_flags),
            },
            "weights": self.weights,
        }


def attach_score_hook(net: SpireNet) -> list[Tensor | None]:
    """Register forward hook on net.act_score to capture unmasked action logits before CycleBan masking."""
    raw_score_box: list[Tensor | None] = [None]

    def _capture_act_score(_mod: Any, _inp: Any, out: Tensor) -> None:
        raw_score_box[0] = out

    net.act_score.register_forward_hook(_capture_act_score)
    return raw_score_box


def warmup_model(m: LoadedModel) -> None:
    """Run one minimal forward pass to warm up device kernels and verify act_score hook."""
    types_arr = np.array([int(Ent.GLOBAL), int(Ent.DECISION), int(Ent.ACTION)], dtype=np.int8)
    raw = np.zeros((3, m.tok.width), dtype=np.int16)
    rel = np.full((3, 3), -1, dtype=np.int16)
    edges = np.zeros((0, 3), dtype=np.int16)
    cond = np.array([0, 1, 2, 0, 0, 0], dtype=np.int16)
    hist = np.zeros(history_width(m.tok.width), dtype=np.int16)
    sample = Sample(types_arr, raw, rel, edges, cond, (2, 0, 0, 1), hist)
    batch = m.tok.collate([sample])
    m.raw_score_box[0] = None
    with torch.inference_mode(), torch.autocast(
        m.device.type, dtype=torch.bfloat16, enabled=_bf16_autocast_enabled(m.device)
    ):
        out = m.net(batch_to(batch, m.device, non_blocking=False))
    if m.device.type == "cuda":
        torch.cuda.synchronize(m.device)
    elif m.device.type == "mps":
        torch.mps.synchronize()
    assert m.raw_score_box[0] is not None, "act_score hook did not fire during warmup"
    assert torch.isfinite(out["value"][0]), "non-finite value during warmup"
    m.raw_score_box[0] = None


def load_model(
    ckpt: str | Path,
    *,
    device: torch.device,
    weights: Literal["ema", "online"] = "ema",
    rules_mode: str = "ckpt",
    vocab_dir: Path | None = None,
) -> LoadedModel:
    """Load checkpoint, resolve local vocab/catalog/removal-ratings by hash, configure SpireNet, warm up."""
    if weights not in ("ema", "online"):
        raise ValueError(f"weights must be 'ema' or 'online', got {weights!r}")
    if rules_mode not in VALID_RULES_MODES:
        raise ValueError(f"rules_mode must be one of {VALID_RULES_MODES}, got {rules_mode!r}")

    ckpt_path = Path(ckpt).resolve()
    if not ckpt_path.is_file():
        raise FileNotFoundError(
            f"checkpoint not found: {ckpt_path}\n"
            f"Download pre-trained weights from {WEIGHTS_DOWNLOAD_URL} and place the .pt file in models/."
        )

    ck = torch.load(ckpt_path, map_location="cpu", weights_only=True)
    if not isinstance(ck, Mapping):
        raise ValueError(f"{ckpt_path}: expected a checkpoint mapping, got {type(ck).__name__}")
    extra = ck.get("extra")
    if not isinstance(extra, Mapping):
        raise ValueError(f"{ckpt_path}: missing 'extra'; not a SpireNet checkpoint")
    state_key = "ema" if weights == "ema" else "model"
    if state_key not in ck:
        if state_key == "model" and "ema" in ck:
            raise ValueError(
                f"{ckpt_path.name}: EMA-only checkpoint has no 'online' ('model') weights; run with --weights ema"
            )
        raise ValueError(f"{ckpt_path}: checkpoint has no {state_key!r} weights")
    counters = ck.get("counters")
    if not isinstance(counters, Mapping) or "version" not in counters:
        raise ValueError(f"{ckpt_path}: missing 'counters.version'")

    meta_char = extract_character_from_ckpt(ck)
    if meta_char is not None:
        cache_ckpt_character(ckpt_path, meta_char)

    vocab, vocab_path, catalog, catalog_path = resolve_vocab_and_catalog(ckpt_path, extra, vocab_dir)

    tok_dict = dict(extra["tokenizer"])
    removal_path: Path | None = None
    if tok_dict.get("removal_rule", False):
        removal_path = resolve_removal_ratings(
            ckpt_path, vocab, str(tok_dict.get("removal_ratings", "")), vocab_dir
        )
        tok_dict["removal_ratings"] = str(removal_path)
        if rules_mode == "ckpt":
            ckpt_mode = str(tok_dict.get("rules_mode", "mask"))
            tok_dict["rules_mode"] = ckpt_mode if ckpt_mode in RULES_MODES else "mask"
        else:
            tok_dict["rules_mode"] = rules_mode
    else:
        if rules_mode == "teach":
            raise ValueError(
                f"{ckpt_path}: checkpoint has removal_rule=False; rules_mode='teach' requires removal_rule=True"
            )
        tok_dict["rules_mode"] = "mask"

    tok_cfg = _build_dataclass(TokenizerConfig, tok_dict)
    tok = Tokenizer(vocab, tok_cfg)
    model_cfg = _build_dataclass(ModelConfig, extra["model_config"])
    # Temporarily bind SPIREHOST_LOCALIZATION only for constructing this SpireNet instance;
    # never latch it permanently across reload_model calls targeting different vocab dirs.
    prev_loc = os.environ.get("SPIREHOST_LOCALIZATION")
    temp_loc_set = False
    if (
        model_cfg.tactical_mech
        or model_cfg.class_deck_mech
        or getattr(model_cfg, "combat_tactical_v2", False)
        or getattr(model_cfg, "macro_obs_v1", False)
    ) and not prev_loc:
        loc_candidates: list[Path] = []
        if vocab_dir is not None:
            loc_candidates.append(Path(vocab_dir) / "fair-localization-eng.json")
        if vocab_path is not None:
            loc_candidates.append(vocab_path.parent / "fair-localization-eng.json")
        loc_candidates.append(_REPO_DIR / "vocab" / "fair-localization-eng.json")
        for lp in loc_candidates:
            if lp.is_file():
                os.environ["SPIREHOST_LOCALIZATION"] = str(lp.resolve())
                temp_loc_set = True
                break
    try:
        net = SpireNet(tok.layout, model_cfg, catalog)
    finally:
        if temp_loc_set:
            os.environ.pop("SPIREHOST_LOCALIZATION", None)
    net.load_state_dict(ck[state_key], strict=True)
    net = net.to(device).eval().requires_grad_(False)

    raw_score_box = attach_score_hook(net)
    removal = load_rule(vocab, removal_path) if removal_path is not None else None

    cfg_dict = ck.get("config")
    if isinstance(cfg_dict, Mapping) and "floors_scale" in cfg_dict:
        floors_scale = float(cfg_dict["floors_scale"])
    else:
        floors_scale = DEFAULT_FLOORS_SCALE
    if not (math.isfinite(floors_scale) and floors_scale > 0.0):
        raise ValueError(f"invalid floors_scale {floors_scale}")

    raw_ckpt_rf = extra.get("actor_reset_flags")
    if raw_ckpt_rf is None:
        raw_ckpt_rf = extra.get("reset_flags")
    if raw_ckpt_rf is None and isinstance(cfg_dict, Mapping):
        actor_cfg = cfg_dict.get("actor")
        if isinstance(actor_cfg, Mapping):
            raw_ckpt_rf = actor_cfg.get("reset_flags")
    ckpt_reset_flags: int | None = None
    if isinstance(raw_ckpt_rf, int) and not isinstance(raw_ckpt_rf, bool) and raw_ckpt_rf > 0:
        ckpt_reset_flags = int(raw_ckpt_rf) & ~int(ResetFlag.HIDDEN)

    accepted = (
        COMPATIBLE_VOCAB_HASHES
        if vocab.hash in COMPATIBLE_VOCAB_HASHES
        else frozenset({vocab.hash})
    )

    loaded_char = meta_char or infer_character_from_ckpt_name(ckpt_path, probe_file=False)
    if loaded_char is not None:
        cache_ckpt_character(ckpt_path, loaded_char)

    loaded = LoadedModel(
        ckpt_path=ckpt_path,
        weights=weights,
        requested_rules_mode=rules_mode,
        device=device,
        vocab=vocab,
        vocab_path=vocab_path,
        catalog=catalog,
        catalog_path=catalog_path,
        removal_path=removal_path,
        removal=removal,
        tok=tok,
        net=net,
        version=int(counters["version"]),
        samples_seen=int(counters.get("samples_seen", 0)),
        floors_scale=floors_scale,
        extra=dict(extra),
        accepted_vocab_hashes=accepted,
        raw_score_box=raw_score_box,
        ckpt_reset_flags=ckpt_reset_flags,
        character=loaded_char,
    )
    warmup_model(loaded)
    return loaded


def _snapshot_cycle(cycle: CycleBan | None) -> CycleBan | None:
    """Non-mutating copy of CycleBan for peek=True (delegates to CycleBan.fork)."""
    if cycle is None:
        return None
    saved_obs = cycle.observed
    try:
        cycle.observed = None
        other = cycle.fork()
    finally:
        cycle.observed = saved_obs
    other.observed = None
    other.active_bans = ()
    other.status = CycleStatus()
    other.rule_row = None
    other.rule_class = None
    return other


@dataclass
class GameTrackers:
    history: PublicHistory | None
    cycle: CycleBan | None
    pending_frame: Frame | None = None
    pending_sample: Sample | None = None
    pending_recommended: int | None = None
    pending_history: PublicHistory | None = None
    pending_cycle: CycleBan | None = None
    last_key: tuple[int, int] | None = None
    last_response: dict[str, Any] | None = None

    def clear(self) -> None:
        if self.history is not None:
            self.history.clear()
        if self.cycle is not None:
            self.cycle.clear()
        self.clear_pending()
        self.last_key = None
        self.last_response = None

    def clear_pending(self) -> None:
        self.pending_frame = None
        self.pending_sample = None
        self.pending_recommended = None
        self.pending_history = None
        self.pending_cycle = None


class AdvisorEngine:
    """Stateful inference engine shared across TCP client threads (guarded by one RLock)."""

    def __init__(
        self,
        ckpt: str | Path,
        *,
        device: str = "auto",
        weights: Literal["ema", "online"] = "ema",
        rules_mode: str = "ckpt",
        vocab_dir: Path | None = None,
        ux_guard: bool = True,
        char_ckpts: Mapping[str, Path] | None = None,
        auto_switch_models: bool = False,
        models_dir: Path | None = None,
        extra_models_dirs: Sequence[Path] = (),
        allow_auto_switch: bool | None = None,
        selection_mode: Literal["auto", "manual"] | None = None,
    ) -> None:
        self.lock = threading.RLock()
        self.device_spec = device
        self.device = resolve_device(device)
        self.vocab_dir = vocab_dir
        self.models_dir: Path | None = resolve_models_dir(models_dir) if models_dir is not None else None
        self.extra_models_dirs: tuple[Path, ...] = tuple(Path(d) for d in extra_models_dirs if d is not None)
        self.allow_auto_switch = bool(allow_auto_switch if allow_auto_switch is not None else auto_switch_models)
        if selection_mode is None:
            self.selection_mode: Literal["auto", "manual"] = "auto" if self.allow_auto_switch else "manual"
        else:
            self.selection_mode = selection_mode
            self.allow_auto_switch = (selection_mode == "auto")
        self.char_ckpts: dict[str, Path] = {k.upper(): Path(v).resolve() for k, v in (char_ckpts or {}).items()}
        if self.models_dir is not None and not self.char_ckpts:
            self.char_ckpts = discover_character_ckpts(
                self.models_dir, extra_models_dirs=self.extra_models_dirs
            )
        self._last_scan_ts: float = time.monotonic()
        self._last_dir_sig: tuple[tuple[str, int, tuple[tuple[str, int, int], ...]], ...] | None = (
            self._models_dir_signature()
        )
        self._failed_ckpts: dict[Path, float] = {}
        self._failed_ckpt_sigs: dict[Path, tuple[int, int] | None] = {}
        self.last_auto_switch_error: str | None = None
        self.model = self._load_model_with_auto_fallback(
            ckpt, weights=weights, rules_mode=rules_mode
        )
        self.selected_model: str = "auto" if self.selection_mode == "auto" else self.model.ckpt_path.name
        init_parent = self.model.ckpt_path.resolve().parent
        search_resolved = [d.resolve() for d in self._search_dirs()]
        self._explicit_ckpt_dir: Path | None = (
            init_parent if (self.model.ckpt_path.is_file() and init_parent not in search_resolved) else None
        )
        self.ux_guard_enabled = bool(ux_guard)
        self.ux_guard = UXGuard(self.model.vocab, schema_mod)
        self.games: dict[str, GameTrackers] = {}

    @property
    def auto_switch_models(self) -> bool:
        return bool(self.allow_auto_switch and (self.models_dir is not None or len(self.char_ckpts) > 1))

    @classmethod
    def from_loaded_model(
        cls,
        model: LoadedModel,
        *,
        ux_guard: bool = True,
        models_dir: Path | None = None,
        extra_models_dirs: Sequence[Path] = (),
        char_ckpts: Mapping[str, Path] | None = None,
        allow_auto_switch: bool = False,
        selection_mode: Literal["auto", "manual"] | None = None,
    ) -> "AdvisorEngine":
        """Construct an engine directly from an in-memory LoadedModel (used by automated tests)."""
        inst = cls.__new__(cls)
        inst.lock = threading.RLock()
        inst.device_spec = str(model.device)
        inst.device = model.device
        inst.vocab_dir = None
        inst.models_dir = Path(models_dir).resolve() if models_dir is not None else None
        inst.extra_models_dirs = tuple(Path(d).resolve() for d in extra_models_dirs if d is not None)
        inst.allow_auto_switch = bool(allow_auto_switch)
        if selection_mode is None:
            inst.selection_mode = "auto" if inst.allow_auto_switch else "manual"
        else:
            inst.selection_mode = selection_mode
            inst.allow_auto_switch = (selection_mode == "auto")
        inst.char_ckpts = {k.upper(): Path(v).resolve() for k, v in (char_ckpts or {}).items()}
        inst._last_scan_ts = 0.0
        inst._last_dir_sig = None
        inst._failed_ckpts = {}
        inst._failed_ckpt_sigs = {}
        inst.last_auto_switch_error = None
        inst.model = model
        inst.selected_model = "auto" if inst.selection_mode == "auto" else model.ckpt_path.name
        init_parent = model.ckpt_path.resolve().parent
        search_resolved = [d.resolve() for d in inst._search_dirs()]
        inst._explicit_ckpt_dir = (
            init_parent if (model.ckpt_path.is_file() and init_parent not in search_resolved) else None
        )
        inst.ux_guard_enabled = bool(ux_guard)
        inst.ux_guard = UXGuard(model.vocab, schema_mod)
        inst.games = {}
        return inst

    def _search_dirs(self) -> list[Path]:
        dirs: list[Path] = []
        if self.models_dir is not None:
            dirs.append(self.models_dir)
        dirs.extend(self.extra_models_dirs)
        return _unique_dirs(dirs)

    def _allowed_model_dirs(self) -> list[Path]:
        dirs = [d.resolve() for d in self._search_dirs()]
        if self._explicit_ckpt_dir is not None:
            ec = self._explicit_ckpt_dir.resolve()
            if ec not in dirs:
                dirs.append(ec)
        return dirs

    def _is_path_allowed(self, rp: Path) -> bool:
        if rp.suffix.lower() != ".pt":
            return False
        for d in self._allowed_model_dirs():
            if rp != d and rp.is_relative_to(d):
                return True
        return False

    def _resolve_allowed_ckpt(
        self,
        selector: str | Path,
        *,
        allow_stem: bool = True,
        refresh: bool = False,
    ) -> tuple[Path, str]:
        """Resolve a model selector or path strictly within allowed models directories."""
        sel = str(selector).strip()
        if not sel or "\x00" in sel:
            raise ValueError(f"invalid model checkpoint selector: {selector!r}")

        avail = self._discover_available_model_entries(refresh=refresh)
        sel_low = sel.lower()
        for rp, e in avail:
            if e["id"] == sel or e["file"] == sel or (allow_stem and e["stem"] == sel):
                return rp, str(e["id"])
        for rp, e in avail:
            if e["id"].lower() == sel_low or e["file"].lower() == sel_low or (allow_stem and e["stem"].lower() == sel_low):
                return rp, str(e["id"])

        cand = Path(sel)
        if cand.is_absolute():
            rp = cand.resolve()
            if not self._is_path_allowed(rp):
                raise PermissionError(f"checkpoint path outside allowed models directories: {cand.name!r}")
            if not rp.is_file():
                raise FileNotFoundError(f"model checkpoint not found: {cand.name!r}")
            for known_rp, e in avail:
                if known_rp == rp:
                    return rp, str(e["id"])
            return rp, rp.name

        if "/" in sel or "\\" in sel or ".." in cand.parts:
            for base_dir in self._allowed_model_dirs():
                rp = (base_dir / cand).resolve()
                if self._is_path_allowed(rp) and rp.is_file():
                    for known_rp, e in avail:
                        if known_rp == rp:
                            return rp, str(e["id"])
                    return rp, rp.name
            raise PermissionError(f"checkpoint path outside allowed models directories: {cand.name!r}")

        raise FileNotFoundError(f"model checkpoint not found: {sel!r}")

    def _models_dir_signature(self) -> tuple[tuple[str, int, tuple[tuple[str, int, int], ...]], ...] | None:
        dirs = self._search_dirs()
        if not dirs:
            return None
        out: list[tuple[str, int, tuple[tuple[str, int, int], ...]]] = []
        any_exist = False
        for d in dirs:
            if not d.is_dir():
                continue
            any_exist = True
            try:
                dir_mtime = d.stat().st_mtime_ns
                entries: list[tuple[str, int, int]] = []
                for p in sorted(d.glob("*.pt"), key=_natural_sort_key):
                    try:
                        st = p.stat()
                        if p.is_file():
                            entries.append((p.name, st.st_mtime_ns, st.st_size))
                    except OSError:
                        continue
                out.append((str(d.resolve()), dir_mtime, tuple(entries)))
            except OSError:
                continue
        return tuple(out) if any_exist else None

    def _active_failed_ckpts(self) -> set[Path]:
        now = time.monotonic()
        active: set[Path] = set()
        for fp, until in list(self._failed_ckpts.items()):
            cur_sig = _file_stat_sig(fp)
            if cur_sig != self._failed_ckpt_sigs.get(fp) or now >= until:
                self._failed_ckpts.pop(fp, None)
                self._failed_ckpt_sigs.pop(fp, None)
            else:
                active.add(fp)
        return active

    def mark_failed_ckpt(self, path: Path, *, cooldown_s: float = _FAILED_CKPT_COOLDOWN_S) -> None:
        """Record a broken/corrupt checkpoint path with a stat-aware cooldown."""
        rp = Path(path).resolve()
        self._failed_ckpts[rp] = time.monotonic() + cooldown_s
        self._failed_ckpt_sigs[rp] = _file_stat_sig(rp)
        if self.models_dir is not None:
            self.char_ckpts = discover_character_ckpts(
                self.models_dir,
                exclude=self._active_failed_ckpts(),
                extra_models_dirs=self.extra_models_dirs,
            )
        else:
            self.char_ckpts = {k: v for k, v in self.char_ckpts.items() if v.resolve() != rp}

    def refresh_character_ckpts(self, *, force: bool = False, min_interval: float = 2.0) -> bool:
        """Re-scan configured models directories when mtime/file listing changes (throttled unless force=True)."""
        if self.models_dir is None and not self.extra_models_dirs:
            return False
        now = time.monotonic()
        if not force and (now - self._last_scan_ts) < min_interval:
            return False
        self._last_scan_ts = now
        sig = self._models_dir_signature()
        if not force and sig == self._last_dir_sig:
            return False
        self._last_dir_sig = sig
        active_failed = self._active_failed_ckpts()
        primary = self.models_dir if self.models_dir is not None else self.extra_models_dirs[0]
        extras = self.extra_models_dirs if self.models_dir is not None else self.extra_models_dirs[1:]
        new_map = discover_character_ckpts(primary, exclude=active_failed, extra_models_dirs=extras)
        if new_map != self.char_ckpts:
            self.char_ckpts = new_map
            listing = ", ".join(f"{k}={p.name}" for k, p in sorted(self.char_ckpts.items()))
            log.info("models/ rescanned: %s", listing or "(none)")
            return True
        return False

    def _discover_available_model_entries(self, *, refresh: bool = False) -> list[tuple[Path, dict[str, Any]]]:
        """Discover all .pt checkpoints in allowed dirs (plus active model) with safe non-path IDs."""
        if refresh:
            self._failed_ckpts.clear()
            self._failed_ckpt_sigs.clear()
            self.refresh_character_ckpts(force=True)
        else:
            self.refresh_character_ckpts(force=False)

        active_failed = self._active_failed_ckpts()
        active_rp = self.model.ckpt_path.resolve()
        paths: list[Path] = []
        seen: set[Path] = set()
        if self.models_dir is not None or self.extra_models_dirs:
            primary = self.models_dir if self.models_dir is not None else self.extra_models_dirs[0]
            extras = self.extra_models_dirs if self.models_dir is not None else self.extra_models_dirs[1:]
            for rp in _iter_model_files(primary, extra_models_dirs=extras):
                if rp not in seen:
                    seen.add(rp)
                    paths.append(rp)
        for p in self.char_ckpts.values():
            rp = p.resolve()
            if rp not in seen and rp.is_file():
                seen.add(rp)
                paths.append(rp)
        if active_rp not in seen:
            seen.add(active_rp)
            paths.append(active_rp)

        allowed_dirs = self._allowed_model_dirs()
        name_counts: dict[str, int] = {}
        for rp in paths:
            key = rp.name.lower()
            name_counts[key] = name_counts.get(key, 0) + 1

        def _safe_id(rp: Path) -> str:
            if name_counts.get(rp.name.lower(), 0) <= 1:
                return rp.name
            for idx, d in enumerate(allowed_dirs):
                if rp != d and rp.is_relative_to(d):
                    return f"{idx}/{rp.name}"
            return rp.name

        items: list[tuple[Path, dict[str, Any]]] = []
        for rp in paths:
            is_active = rp == active_rp
            ch = self.model.effective_character if is_active else infer_character_from_ckpt_name(rp)
            items.append((
                rp,
                {
                    "id": _safe_id(rp),
                    "file": rp.name,
                    "stem": rp.stem,
                    "character": ch,
                    "active": is_active,
                    "failed": rp in active_failed,
                },
            ))
        items.sort(
            key=lambda pair: (
                _CHAR_DISPLAY_ORDER.get(pair[1]["character"] or "", 99),
                _natural_sort_key(Path(pair[1]["file"])),
                pair[1]["id"],
            )
        )
        return items

    def list_available_models(self, *, refresh: bool = False) -> list[dict[str, Any]]:
        """List all discovered .pt checkpoints (plus the active model) with resolved character metadata."""
        return [entry for _, entry in self._discover_available_model_entries(refresh=refresh)]

    def list_models(self, *, refresh: bool = False) -> dict[str, Any]:
        with self.lock:
            m = self.model
            return {
                "ok": True,
                "op": "list_models",
                "selection_mode": self.selection_mode,
                "selected_model": self.selected_model,
                "model_file": m.ckpt_path.name,
                "model_character": m.effective_character,
                "auto_switch_models": self.auto_switch_models,
                "available_models": self.list_available_models(refresh=refresh),
                "available_character_models": {k: p.name for k, p in sorted(self.char_ckpts.items())},
            }

    def select_model(self, selector: str, *, character: str | None = None) -> dict[str, Any]:
        """Switch between automatic per-character matching ('auto') and a manually pinned .pt checkpoint."""
        if not isinstance(selector, str):
            raise ValueError(f"'model' must be a string, got {selector!r}")
        sel = selector.strip()
        with self.lock:
            if not sel or sel.lower() == "auto":
                self.selection_mode = "auto"
                self.selected_model = "auto"
                self.allow_auto_switch = True
                self.last_auto_switch_error = None
                self._failed_ckpts.clear()
                self._failed_ckpt_sigs.clear()
                self.refresh_character_ckpts(force=True)
                want_char = _normalize_character_name(character) if character else None
                if want_char is not None:
                    target = self.char_ckpts.get(want_char)
                    if target is not None and target.resolve() != self.model.ckpt_path.resolve() and target.is_file():
                        log.info(
                            "select_model('auto', character=%s): switching %s -> %s",
                            want_char,
                            self.model.ckpt_path.name,
                            target.name,
                        )
                        try:
                            self.reload_model(
                                target,
                                weights=self.model.weights,
                                rules_mode=self.model.requested_rules_mode,
                            )
                        except Exception as e:
                            self.last_auto_switch_error = f"{target.name}: {type(e).__name__}: {e}"
                            self.mark_failed_ckpt(target)
                            log.warning("select_model('auto') switch to %s failed: %s", target.name, e)
                for st in self.games.values():
                    st.last_response = None
                resp = self.hello()
                resp["op"] = "select_model"
                resp["reset_flags"] = int(self.model.reset_flags)
                return resp

            # Resolve manually selected checkpoint strictly within allowed models directories.
            target_res, matched_id = self._resolve_allowed_ckpt(sel, allow_stem=True, refresh=True)
            if target_res != self.model.ckpt_path.resolve():
                log.info(
                    "select_model manual: switching %s -> %s",
                    self.model.ckpt_path.name,
                    target_res.name,
                )
                self.reload_model(
                    target_res,
                    weights=self.model.weights,
                    rules_mode=self.model.requested_rules_mode,
                )
            else:
                for st in self.games.values():
                    st.last_response = None

            self.selection_mode = "manual"
            self.selected_model = matched_id
            self.allow_auto_switch = False
            self.last_auto_switch_error = None
            self._failed_ckpts.pop(target_res, None)
            self._failed_ckpt_sigs.pop(target_res, None)
            resp = self.hello()
            resp["op"] = "select_model"
            resp["reset_flags"] = int(self.model.reset_flags)
            return resp

    def set_ux_guard_enabled(self, enabled: bool) -> None:
        with self.lock:
            self.ux_guard_enabled = bool(enabled)

    def _new_trackers(self) -> GameTrackers:
        m = self.model
        tc = m.tok.config
        hist = PublicHistory(m.tok.width) if tc.public_history else None
        cyc_kw: dict[str, Any] = {}
        if getattr(tc, "mask_dominated_potion_discard", False):
            cyc_kw["mask_dominated_potion_discard"] = True
        if getattr(tc, "mask_reward_relic_before_card", False):
            cyc_kw["mask_reward_relic_before_card"] = True
        cyc = (
            CycleBan(m.vocab, commit_select=tc.commit_select, removal=m.removal, mode=tc.rules_mode, **cyc_kw)
            if tc.cycle_ban
            else None
        )
        return GameTrackers(history=hist, cycle=cyc)

    def _get_game(self, key: str) -> GameTrackers:
        st = self.games.get(key)
        if st is None:
            st = self._new_trackers()
            self.games[key] = st
        return st

    def hello(self) -> dict[str, Any]:
        with self.lock:
            avail_models = self.list_available_models(refresh=False)
            m = self.model
            tc = m.tok.config
            c_hash = 0 if m.catalog is None else int(m.catalog.hash)
            return {
                "ok": True,
                "server": "advisor/1",
                "multiplayer_history": True,
                "frame_reset_flags_validation": True,
                "server_version": "1.7.4",
                "reset_flags": int(m.reset_flags),
                "model": m.summary(),
                "model_file": m.ckpt_path.name,
                "model_character": m.effective_character,
                "selection_mode": self.selection_mode,
                "selected_model": self.selected_model,
                "device": str(m.device),
                "vocab_hash": int(m.vocab.hash),
                "vocab_hash_hex": hex32(m.vocab.hash),
                "catalog_hash": c_hash,
                "catalog_hash_hex": hex32(c_hash),
                "rules_mode": tc.rules_mode,
                "floors_scale": m.floors_scale,
                "ux_guard_enabled": self.ux_guard_enabled,
                "ux_guard_stats": self.ux_guard.stats.as_dict(),
                "auto_switch_models": self.auto_switch_models,
                "auto_switch_error": self.last_auto_switch_error,
                "available_character_models": {k: p.name for k, p in sorted(self.char_ckpts.items())},
                "available_models": avail_models,
            }

    def reset_game(self, game: str) -> dict[str, Any]:
        if not isinstance(game, str) or not game:
            raise ValueError("'game' must be a non-empty string")
        with self.lock:
            existed = self.games.pop(game, None) is not None
            self.ux_guard.reset_env(game)
            return {"ok": True, "game": game, "cleared": existed}

    def _load_model_with_auto_fallback(
        self,
        ckpt: str | Path,
        *,
        weights: Literal["ema", "online"],
        rules_mode: str,
    ) -> LoadedModel:
        """Load and warm up ``ckpt`` on ``self.device``, cleanly falling back to CPU under ``device='auto'``."""
        try:
            return load_model(
                ckpt, device=self.device, weights=weights, rules_mode=rules_mode, vocab_dir=self.vocab_dir
            )
        except Exception as e:
            if (
                self.device_spec == "auto"
                and self.device.type != "cpu"
                and not isinstance(e, (FileNotFoundError, PermissionError, ValueError))
            ):
                log.warning(
                    "failed to load/warmup %s on %s (%s: %s); retrying cleanly on cpu",
                    ckpt,
                    self.device,
                    type(e).__name__,
                    e,
                )
                _clear_accelerator_cache(self.device)
                cpu_dev = torch.device("cpu")
                loaded = load_model(
                    ckpt, device=cpu_dev, weights=weights, rules_mode=rules_mode, vocab_dir=self.vocab_dir
                )
                self.device = cpu_dev
                return loaded
            raise

    def reload_model(
        self,
        ckpt: str | Path,
        *,
        weights: Literal["ema", "online"] = "ema",
        rules_mode: str | None = None,
    ) -> dict[str, Any]:
        with self.lock:
            target_res, matched_id = self._resolve_allowed_ckpt(ckpt, allow_stem=False, refresh=False)
            mode = self.model.requested_rules_mode if rules_mode is None else rules_mode
            new_model = self._load_model_with_auto_fallback(
                target_res, weights=weights, rules_mode=mode
            )
            self.model = new_model
            if self.selection_mode == "manual":
                self.selected_model = matched_id
            self.ux_guard = UXGuard(self.model.vocab, schema_mod)
            self.games.clear()
            return self.hello()

    @staticmethod
    def _extract_frame_character(frame: Frame, vocab: Vocab) -> str | None:
        seats = frame.tables[int(Table.SEATS)]
        if seats is None or len(seats) == 0:
            return None
        seat_idx = int(frame.gvals[int(G.ACTING_SEAT)])
        seat_idx = seat_idx if seat_idx >= 0 else 0
        cid = int(seats[min(seat_idx, len(seats) - 1), int(SeatCol.CHARACTER_ID)])
        char_cat = vocab.categories.get("character")
        if char_cat is None or not (0 <= cid < len(char_cat.entries)):
            return None
        raw = char_cat.entries[cid].upper()
        if not raw or raw.startswith("<"):
            return None
        return _normalize_character_name(raw) or raw

    def _maybe_auto_switch(self, frame: Frame) -> tuple[LoadedModel, str | None]:
        """Hot-scan models_dir and switch checkpoint if a valid model exists for the acting character."""
        m = self.model
        char_name = self._extract_frame_character(frame, m.vocab)
        if not self.allow_auto_switch or char_name is None:
            return m, char_name
        self.refresh_character_ckpts(force=False)

        target_ckpt = self.char_ckpts.get(char_name)
        if target_ckpt is None and (self.models_dir is not None or self.extra_models_dirs):
            # Unmatched character: immediately check if the user hot-added a checkpoint in models/.
            self.refresh_character_ckpts(force=True)
            target_ckpt = self.char_ckpts.get(char_name)
        if target_ckpt is None:
            return m, char_name

        target_res = target_ckpt.resolve()
        if target_res == m.ckpt_path.resolve():
            self.last_auto_switch_error = None
            return m, char_name

        if not target_res.is_file():
            log.warning("auto-switch target %s no longer exists; rescanning models/", target_res.name)
            self.refresh_character_ckpts(force=True)
            return m, char_name

        now = time.monotonic()
        cur_sig = _file_stat_sig(target_res)
        fail_until = self._failed_ckpts.get(target_res, 0.0)
        if now < fail_until and cur_sig == self._failed_ckpt_sigs.get(target_res):
            return m, char_name

        log.info(
            "auto-switching checkpoint for %s: %s -> %s",
            char_name,
            m.ckpt_path.name,
            target_res.name,
        )
        try:
            self.reload_model(
                target_res,
                weights=m.weights,
                rules_mode=m.requested_rules_mode,
            )
            self._failed_ckpts.pop(target_res, None)
            self._failed_ckpt_sigs.pop(target_res, None)
            self.last_auto_switch_error = None
            return self.model, char_name
        except Exception as e:
            self.last_auto_switch_error = f"{target_res.name}: {type(e).__name__}: {e}"
            log.warning(
                "auto-switch to %s failed (%s: %s); keeping current model %s (cooldown %.0fs)",
                target_res.name,
                type(e).__name__,
                e,
                m.ckpt_path.name,
                _FAILED_CKPT_COOLDOWN_S,
            )
            self.mark_failed_ckpt(target_res)
            return m, char_name

    def _record_multiplayer_action(
        self, state: GameTrackers, game: str, episode: int, step: int, action: int
    ) -> bool:
        frame, sample = state.pending_frame, state.pending_sample
        if frame is None or sample is None or (frame.episode_id, frame.step_id) != (episode, step):
            return False
        hist, cycle = state.pending_history, state.pending_cycle
        state.clear_pending()
        if not 0 <= action < frame.n_actions or (cycle is not None and action in cycle.active_bans):
            if state.history is not None:
                state.history.clear()
            if state.cycle is not None:
                state.cycle.clear()
            return True
        if hist is not None:
            hist.record(frame, sample, action)
        if cycle is not None:
            cycle.record(frame, action)
        state.history, state.cycle = hist, cycle
        self.ux_guard.observe_action(game, frame, action)
        return False

    def infer(
        self,
        *,
        req_id: int,
        game: str,
        frame_bytes: bytes,
        prev_action: int = -1,
        peek: bool = False,
        prev_step: int | None = None,
        frame_reset_flags: int | None = None,
    ) -> dict[str, Any]:
        if isinstance(req_id, bool) or not isinstance(req_id, int):
            raise ValueError(f"'id' must be an int, got {req_id!r}")
        if not isinstance(game, str) or not game:
            raise ValueError("'game' must be a non-empty string")
        if isinstance(prev_action, bool) or not isinstance(prev_action, int):
            raise ValueError(f"'prev_action' must be an int, got {prev_action!r}")
        if not isinstance(peek, bool):
            raise ValueError(f"'peek' must be a bool, got {peek!r}")
        if prev_step is not None and (type(prev_step) is not int or prev_step < -1):
            raise ValueError("'prev_step' must be a nonnegative source step or -1 for a refresh")
        if frame_reset_flags is not None and (type(frame_reset_flags) is not int or frame_reset_flags <= 0):
            raise ValueError("'frame_reset_flags' must be a positive integer")
        if not frame_bytes:
            raise ValueError("empty OBS frame payload")

        with self.lock:
            m = self.model
            frame = parse_frame(frame_bytes)
            if not frame.is_obs:
                raise ValueError(f"expected OBS frame (msg_type=1), got msg_type={frame.msg_type}")
            if frame.elided:
                raise ValueError(f"elided tables {frame.elided} are not supported on advisor infer")
            if frame.n_actions <= 0:
                raise ValueError(f"OBS frame has n_actions={frame.n_actions}, expected > 0")

            # Validate frame vocab hash BEFORE bounds-checked cid lookup & auto-switching.
            if frame.vocab_hash not in m.accepted_vocab_hashes:
                accepted_hex = ", ".join(sorted(hex32(h) for h in m.accepted_vocab_hashes))
                raise ValueError(
                    f"frame VOCAB_HASH {hex32(frame.vocab_hash)} ({frame.vocab_hash}) refused; "
                    f"accepted: [{accepted_hex}]"
                )

            m, frame_char = self._maybe_auto_switch(frame)
            if frame.vocab_hash not in m.accepted_vocab_hashes:
                accepted_hex = ", ".join(sorted(hex32(h) for h in m.accepted_vocab_hashes))
                raise ValueError(
                    f"frame VOCAB_HASH {hex32(frame.vocab_hash)} ({frame.vocab_hash}) refused; "
                    f"accepted: [{accepted_hex}]"
                )

            model_char = m.effective_character
            char_mismatch = bool(frame_char and model_char and frame_char != model_char)
            if not char_mismatch:
                self.last_auto_switch_error = None

            hdr_ntab = int(frame.header[8])  # H.N_TABLES
            if hdr_ntab not in m.allowed_n_tables or (
                frame_reset_flags is not None and frame_reset_flags != m.reset_flags
            ):
                return {
                    "ok": False,
                    "id": req_id,
                    "error": "reset_flags_mismatch",
                    "reset_flags": int(m.reset_flags),
                    "model": m.summary(),
                    "model_file": m.ckpt_path.name,
                    "model_character": model_char,
                    "frame_character": frame_char,
                    "character_mismatch": char_mismatch,
                    "selection_mode": self.selection_mode,
                    "selected_model": self.selected_model,
                    "auto_switch_error": self.last_auto_switch_error,
                }

            state = self._get_game(game)
            key = (frame.episode_id, frame.step_id)

            # Duplicate (episode_id, step_id) returns cached response without observing twice.
            if not peek and state.last_key == key and state.last_response is not None:
                return {
                    **state.last_response,
                    "id": req_id,
                    "model_file": m.ckpt_path.name,
                    "model_character": model_char,
                    "frame_character": frame_char,
                    "character_mismatch": char_mismatch,
                    "selection_mode": self.selection_mode,
                    "selected_model": self.selected_model,
                    "auto_switch_error": self.last_auto_switch_error,
                }

            multiplayer = prev_step is not None
            trackers_reset = False
            if prev_step is not None and prev_step >= 0:
                trackers_reset = self._record_multiplayer_action(state, game, frame.episode_id, prev_step, prev_action)
            if not multiplayer and not peek and state.pending_frame is not None:
                pf = state.pending_frame
                ps = state.pending_sample
                assert ps is not None
                valid_prev = (
                    0 <= prev_action < pf.n_actions
                    and (state.cycle is None or prev_action not in state.cycle.active_bans)
                )
                if valid_prev:
                    if state.history is not None:
                        state.history.record(pf, ps, prev_action)
                    if state.cycle is not None:
                        state.cycle.record(pf, prev_action)
                else:
                    if state.history is not None:
                        state.history.clear()
                    if state.cycle is not None:
                        state.cycle.clear()
                    trackers_reset = True

                pf_floor = int(pf.gvals[G.TOTAL_FLOOR])
                cur_floor = int(frame.gvals[G.TOTAL_FLOOR])
                if frame.episode_id != pf.episode_id or cur_floor < pf_floor:
                    self.ux_guard.reset_env(game)
                elif 0 <= prev_action < pf.n_actions:
                    self.ux_guard.observe_action(game, pf, prev_action)
                elif (
                    state.pending_recommended is not None
                    and cur_floor == pf_floor
                    and (
                        (pf.kind == Kind.REWARD and frame.kind == Kind.CARD_REWARD)
                        or (pf.kind == Kind.CARD_REWARD and frame.kind == Kind.REWARD)
                    )
                ):
                    self.ux_guard.observe_action(game, pf, state.pending_recommended)

                state.clear_pending()

            t_enc0 = time.perf_counter_ns()
            enc = m.tok.encode_batch([frame], sort=True)
            samples = enc.samples()
            sample = samples[0]

            if peek or multiplayer:
                # Refreshes must observe on a copy. Only an acknowledged local action
                # can promote the corresponding snapshot into the committed history.
                hist = None if state.history is None else state.history.fork()
                cyc = _snapshot_cycle(state.cycle)
            else:
                hist = state.history
                cyc = state.cycle

            try:
                if hist is not None:
                    enc.history[0] = hist.observe(frame)
                if cyc is not None:
                    cyc_status = cyc.observe(frame, sample)
                    active_bans = cyc.active_bans
                    rule_row = cyc.rule_row
                else:
                    cyc_status = CycleStatus()
                    active_bans = ()
                    rule_row = None

                batch = m.tok.collate_encoded(enc, 0, 1)
                t_enc1 = time.perf_counter_ns()

                t_inf0 = time.perf_counter_ns()
                m.raw_score_box[0] = None
                try:
                    with torch.inference_mode(), torch.autocast(
                        m.device.type, dtype=torch.bfloat16, enabled=_bf16_autocast_enabled(m.device)
                    ):
                        dev_batch = batch_to(batch, m.device, non_blocking=False)
                        out = m.net(dev_batch)
                        raw_score_t = m.raw_score_box[0]
                except RuntimeError as e:
                    m.raw_score_box[0] = None
                    if self.device_spec == "auto" and m.device.type != "cpu":
                        log.warning(
                            "runtime forward failed on %s (%s: %s); falling back to cpu",
                            m.device,
                            type(e).__name__,
                            e,
                        )
                        prev_dev = m.device
                        cpu_dev = torch.device("cpu")
                        m.net = m.net.to(cpu_dev).eval().requires_grad_(False)
                        m.device = cpu_dev
                        self.device = cpu_dev
                        _clear_accelerator_cache(prev_dev)
                        with torch.inference_mode():
                            out = m.net(batch_to(batch, cpu_dev, non_blocking=False))
                            raw_score_t = m.raw_score_box[0]
                    else:
                        raise
                m.raw_score_box[0] = None
                assert raw_score_t is not None, "act_score hook did not capture raw logits"

                n_act = frame.n_actions
                masked_logits = out["logits"][0, :n_act].float().cpu().numpy()
                raw_logits = raw_score_t.view(1, -1)[0, :n_act].float().cpu().numpy()
                pwin = _finite_float(float(torch.sigmoid(out["pwin_logit"][0]).float().cpu()), 0.5)
                value = _finite_float(float(out["value"][0].float().cpu()), 0.0)
                floors_pred = _finite_float(float(out["floors_pred"][0].float().cpu()) * m.floors_scale, 0.0)
                in_combat = bool(frame.gvals[G.IN_COMBAT])
                hp_pred: float | None = (
                    _finite_float(float(out["hp_pred"][0].float().cpu()), 0.0) if in_combat else None
                )
                t_inf1 = time.perf_counter_ns()

                legal = np.isfinite(masked_logits)
                assert legal.any(), "all actions masked to -inf"
                assert np.array_equal(raw_logits[legal], masked_logits[legal]), \
                    "captured raw logits differ from forward logits on legal actions"
                banned_idx = set(np.flatnonzero(~legal).tolist())
                assert banned_idx == set(active_bans), \
                    f"model masked rows {sorted(banned_idx)} != CycleBan active_bans {sorted(active_bans)}"

                zm_base = np.where(legal, masked_logits, -np.inf)
                orig_action = int(np.argmax(zm_base))

                if self.ux_guard_enabled:
                    def _preinfer_card_reward(pre_frame: Frame, card_act_idx: int) -> np.ndarray | None:
                        try:
                            enc_pre = m.tok.encode_batch([pre_frame], sort=True)
                            if hist is not None:
                                h_fork = hist.fork()
                                h_fork.record(frame, sample, card_act_idx)
                                enc_pre.history[0] = h_fork.observe(pre_frame)
                            pre_batch = m.tok.collate_encoded(enc_pre, 0, 1)
                            m.raw_score_box[0] = None
                            with torch.inference_mode(), torch.autocast(
                                m.device.type, dtype=torch.bfloat16, enabled=_bf16_autocast_enabled(m.device)
                            ):
                                pre_out = m.net(batch_to(pre_batch, m.device, non_blocking=False))
                            m.raw_score_box[0] = None
                            return pre_out["logits"][0, : pre_frame.n_actions].float().cpu().numpy()
                        except Exception as e:
                            m.raw_score_box[0] = None
                            log.warning("UXGuard card-reward pre-inference skipped (%s: %s)", type(e).__name__, e)
                            return None

                    ux_res = self.ux_guard.evaluate(
                        game,
                        frame,
                        zm_base,
                        orig_action=orig_action,
                        peek=peek or multiplayer,
                        observe=False,
                        preinfer_fn=_preinfer_card_reward,
                    )
                else:
                    ux_res = UXGuardDecision(chosen=orig_action, orig_action=orig_action, event=None)

                eff_legal = legal
                if ux_res.extra_banned:
                    cand_legal = legal.copy()
                    for ai in ux_res.extra_banned:
                        if 0 <= ai < n_act:
                            cand_legal[ai] = False
                    assert cand_legal.any(), "UXGuard masked all legal actions"
                    eff_legal = cand_legal

                zm = np.where(eff_legal, masked_logits, -np.inf)
                z_max_f32 = zm.max()
                e = np.where(eff_legal, np.exp(zm - z_max_f32), 0.0)
                s = e.sum()
                logp_all = np.where(eff_legal, zm - z_max_f32 - np.log(s), 0.0)
                probs = e / s
                n_unbanned = int(eff_legal.sum())
                ent_f32 = float(-(probs * logp_all).sum())
                if ux_res.event == "poison_lethal" or n_unbanned <= 1:
                    entropy = 0.0
                    entropy_norm = 0.0
                else:
                    entropy = _finite_float(0.0 if ent_f32 <= 0.0 else ent_f32, 0.0)
                    entropy_norm = _finite_float(entropy / math.log(n_unbanned), 0.0)

                z_max = _finite_float(float(z_max_f32), 0.0)
                actions = []
                if ux_res.event == "poison_lethal":
                    for row in range(n_act):
                        is_banned = not bool(eff_legal[row])
                        z = _finite_float(float(raw_logits[row]), 0.0)
                        p = 1.0 if row == ux_res.chosen else 0.0
                        actions.append({
                            "row": row,
                            "prob": p,
                            "logit": z,
                            "delta_logit": _finite_float(float(z - z_max), 0.0),
                            "banned": is_banned,
                        })
                    actions.sort(
                        key=lambda item: (
                            item["row"] != ux_res.chosen,
                            item["banned"],
                            -_finite_float(float(probs[item["row"]]), 0.0) if not item["banned"] else 0.0,
                            -item["logit"],
                            item["row"],
                        )
                    )
                else:
                    for row in range(n_act):
                        is_banned = not bool(eff_legal[row])
                        z = _finite_float(float(raw_logits[row]), 0.0)
                        p = 0.0 if is_banned else _finite_float(float(probs[row]), 0.0)
                        actions.append({
                            "row": row,
                            "prob": p,
                            "logit": z,
                            "delta_logit": _finite_float(float(z - z_max), 0.0),
                            "banned": is_banned,
                        })
                    actions.sort(key=lambda item: (item["banned"], -item["prob"], -item["logit"], item["row"]))

                resp: dict[str, Any] = {
                    "ok": True,
                    "id": req_id,
                    "pwin": pwin,
                    "value": value,
                    "floors_pred": floors_pred,
                    "hp_pred": hp_pred,
                    "entropy": entropy,
                    "entropy_norm": entropy_norm,
                    "n_actions": n_act,
                    "actions": actions,
                    "status": {
                        "cycle_banned": bool(cyc_status.banned),
                        "banned_rows": list(active_bans),
                        "removal_rule": bool(cyc_status.removal_rule),
                        "rule_row": rule_row,
                        "ux_guard_event": ux_res.event,
                        "ux_guard_reason": ux_res.reason,
                        "ux_guard_banned_rows": sorted(ux_res.extra_banned),
                    },
                    "ux_guard_enabled": self.ux_guard_enabled,
                    "ux_guard_event": ux_res.event,
                    "ux_guard_reason": ux_res.reason,
                    "ux_guard_orig_row": ux_res.orig_action if ux_res.event is not None else None,
                    "trackers_reset": trackers_reset,
                    "infer_ms": (t_inf1 - t_inf0) / 1e6,
                    "encode_ms": (t_enc1 - t_enc0) / 1e6,
                    "model": m.ckpt_path.stem,
                    "model_file": m.ckpt_path.name,
                    "model_character": model_char,
                    "frame_character": frame_char,
                    "character_mismatch": char_mismatch,
                    "selection_mode": self.selection_mode,
                    "selected_model": self.selected_model,
                    "auto_switch_error": self.last_auto_switch_error,
                    "version": m.version,
                    "reset_flags": int(m.reset_flags),
                }

                if not peek:
                    state.pending_frame = frame
                    state.pending_sample = sample
                    state.pending_recommended = ux_res.chosen
                    if multiplayer:
                        state.pending_history = hist
                        state.pending_cycle = cyc
                    state.last_key = key
                    state.last_response = resp

                return resp
            except Exception:
                # Roll back live trackers on any mid-infer failure so the next call does not
                # hit CycleBan/PublicHistory 'record before observing again' and brick the session.
                if not peek and not multiplayer:
                    if state.cycle is not None:
                        state.cycle.clear()
                    if state.history is not None:
                        state.history.clear()
                    state.clear_pending()
                raise

    def handle_request(self, header: Mapping[str, Any], frame_bytes: bytes) -> dict[str, Any]:
        op = header.get("op")
        if op == "hello":
            if frame_bytes:
                raise ValueError(f"op 'hello' takes no frame bytes, got {len(frame_bytes)}")
            return self.hello()
        if op == "infer":
            if "id" not in header:
                raise ValueError("op 'infer' requires 'id'")
            if "game" not in header:
                raise ValueError("op 'infer' requires 'game'")
            return self.infer(
                req_id=header["id"],
                game=header["game"],
                frame_bytes=frame_bytes,
                prev_action=header.get("prev_action", -1),
                peek=header.get("peek", False),
                prev_step=header.get("prev_step"),
                frame_reset_flags=header.get("frame_reset_flags"),
            )
        if op == "list_models":
            if frame_bytes:
                raise ValueError(f"op 'list_models' takes no frame bytes, got {len(frame_bytes)}")
            return self.list_models(refresh=bool(header.get("refresh", False)))
        if op == "select_model":
            if frame_bytes:
                raise ValueError(f"op 'select_model' takes no frame bytes, got {len(frame_bytes)}")
            if "model" not in header:
                raise ValueError("op 'select_model' requires 'model'")
            return self.select_model(header["model"], character=header.get("character"))
        if op == "reload":
            if frame_bytes:
                raise ValueError(f"op 'reload' takes no frame bytes, got {len(frame_bytes)}")
            if "ckpt" not in header:
                raise ValueError("op 'reload' requires 'ckpt'")
            return self.reload_model(
                header["ckpt"],
                weights=header.get("weights", "ema"),
                rules_mode=header.get("rules_mode"),
            )
        if op == "reset":
            if frame_bytes:
                raise ValueError(f"op 'reset' takes no frame bytes, got {len(frame_bytes)}")
            if "game" not in header:
                raise ValueError("op 'reset' requires 'game'")
            return self.reset_game(header["game"])
        raise ValueError(f"unknown op {op!r}")
