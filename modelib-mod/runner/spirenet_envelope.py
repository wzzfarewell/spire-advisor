"""Pure standard-library SNM1 binary envelope codec and deterministic SpireNet-to-Modelib action mapper.

Zero third-party dependencies: works with plain Python lists or NumPy arrays.

Envelope wire format (SNM1, version 1):
    [0..4)         ASCII "SNM1"
    [4..8)         uint32 LE version (= 1)
    [8..12)        uint32 LE flags (FLAG_*)
    [12..16)       uint32 LE spire_frame_len (N)
    [16..16+N)     raw SpireNet SPOB binary frame bytes
    [16+N..20+N)   uint32 LE meta_json_len (M)
    [20+N..20+N+M) UTF-8 JSON metadata object (includes spire_to_modelib and merged_choice_groups)
"""
from __future__ import annotations

import json
import math
import struct
from dataclasses import dataclass, field
from typing import Any, Mapping, Sequence

SNM1_MAGIC = b"SNM1"
SNM1_VERSION = 1
SNM1_HEADER_SIZE = 16

FLAG_IS_TERMINAL = 1 << 0
FLAG_HAS_UNMAPPED_SPIRE_ACTIONS = 1 << 1
FLAG_CARD_SELECT_FALLBACK = 1 << 2
FLAG_ATTACHED_MID_RUN_DRAW_PARTIAL = 1 << 3

_SAFE_FALLBACK_KINDS = ("EndTurn", "ConfirmSelection", "Leave", "SkipRelic")


@dataclass(frozen=True)
class SpireNetEnvelope:
    version: int
    flags: int
    spire_frame_bytes: bytes
    meta: dict[str, Any]

    @property
    def is_terminal(self) -> bool:
        return bool(self.flags & FLAG_IS_TERMINAL)

    @property
    def has_unmapped_spire_actions(self) -> bool:
        return bool(self.flags & FLAG_HAS_UNMAPPED_SPIRE_ACTIONS)

    @property
    def card_select_fallback(self) -> bool:
        return bool(self.flags & FLAG_CARD_SELECT_FALLBACK)

    @property
    def attached_mid_run_draw_partial(self) -> bool:
        return bool(self.flags & FLAG_ATTACHED_MID_RUN_DRAW_PARTIAL)

    @property
    def spire_to_modelib(self) -> list[int]:
        raw = self.meta.get("spire_to_modelib", [])
        return [int(x) for x in raw]

    @property
    def merged_choice_groups(self) -> dict[int, list[int]]:
        raw = self.meta.get("merged_choice_groups") or {}
        return {int(k): [int(x) for x in v] for k, v in raw.items()}


def pack_envelope(
    spire_frame_bytes: bytes,
    meta: Mapping[str, Any],
    *,
    flags: int = 0,
    version: int = SNM1_VERSION,
) -> bytes:
    """Pack a raw SpireNet SPOB frame and metadata dict into an SNM1 binary envelope."""
    meta_bytes = json.dumps(meta, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    header = struct.pack("<4sIII", SNM1_MAGIC, int(version), int(flags), len(spire_frame_bytes))
    return header + spire_frame_bytes + struct.pack("<I", len(meta_bytes)) + meta_bytes


def unpack_envelope(payload: bytes | bytearray | memoryview) -> SpireNetEnvelope:
    """Decode and strictly validate an SNM1 binary envelope produced by Modelib's spirenet adapter."""
    mv = memoryview(payload)
    if len(mv) < SNM1_HEADER_SIZE + 4:
        raise ValueError(f"SNM1 envelope too short: {len(mv)} bytes")
    magic, version, flags, frame_len = struct.unpack_from("<4sIII", mv, 0)
    if magic != SNM1_MAGIC:
        raise ValueError(f"Invalid SNM1 magic: {magic!r}")
    if version != SNM1_VERSION:
        raise ValueError(f"Unsupported SNM1 envelope version: {version} (expected {SNM1_VERSION})")
    if frame_len > len(mv) - SNM1_HEADER_SIZE - 4:
        raise ValueError(f"SNM1 spire_frame_len out of range: {frame_len}")

    frame_bytes = bytes(mv[SNM1_HEADER_SIZE : SNM1_HEADER_SIZE + frame_len])
    meta_off = SNM1_HEADER_SIZE + frame_len
    (meta_len,) = struct.unpack_from("<I", mv, meta_off)
    meta_start = meta_off + 4
    if meta_len > len(mv) - meta_start:
        raise ValueError(f"SNM1 meta_json_len out of range: {meta_len}")
    if meta_start + meta_len != len(mv):
        raise ValueError(f"SNM1 trailing bytes: expected {meta_start + meta_len}, got {len(mv)}")

    meta = json.loads(bytes(mv[meta_start : meta_start + meta_len]).decode("utf-8"))
    if not isinstance(meta, dict):
        raise ValueError("SNM1 metadata JSON must be an object")
    return SpireNetEnvelope(version=version, flags=flags, spire_frame_bytes=frame_bytes, meta=meta)


@dataclass(frozen=True)
class MappedSelection:
    spire_index: int | None
    modelib_index: int
    tier: str  # "legal_mapped" | "raw_mapped_fallback" | "candidate_fallback"
    modelib_scores: list[float]
    mapped_spire_probs: list[float] = field(repr=False)


def select_mapped_action(
    *,
    raw_logits: Sequence[float],
    masked_logits: Sequence[float],
    eff_legal: Sequence[bool],
    spire_to_modelib: Sequence[int],
    n_candidates: int,
    candidates: Sequence[Mapping[str, Any]] | None = None,
    merged_choice_groups: Mapping[int, Sequence[int]] | None = None,
    preferred_spire_index: int | None = None,
) -> MappedSelection:
    """Choose the best SpireNet action that maps to a valid Modelib candidate index.

    Masks out any SpireNet action whose ``spire_to_modelib[i]`` is ``< 0`` or out of range
    (for example combat DiscardPotion which Modelib does not offer, or LoopCut-pruned actions).
    """
    raw_f = [float(x) for x in raw_logits]
    masked_f = [float(x) for x in masked_logits]
    legal_b = [bool(x) for x in eff_legal]
    n_spire = len(raw_f)
    if len(masked_f) != n_spire or len(legal_b) != n_spire:
        raise ValueError("raw_logits, masked_logits, and eff_legal must have equal length")
    if len(spire_to_modelib) != n_spire:
        raise ValueError(f"spire_to_modelib length {len(spire_to_modelib)} != n_spire_actions {n_spire}")
    if n_candidates <= 0:
        raise ValueError("n_candidates must be > 0 for non-terminal selection")

    mapped_mask = [0 <= int(m) < n_candidates for m in spire_to_modelib]
    legal_and_mapped = [legal_b[i] and mapped_mask[i] and math.isfinite(masked_f[i]) for i in range(n_spire)]

    chosen_spire: int | None = None
    tier = "legal_mapped"

    if preferred_spire_index is not None and 0 <= preferred_spire_index < n_spire and legal_and_mapped[preferred_spire_index]:
        chosen_spire = int(preferred_spire_index)
    elif any(legal_and_mapped):
        chosen_spire = max((i for i in range(n_spire) if legal_and_mapped[i]), key=lambda i: masked_f[i])
    elif any(mapped_mask):
        tier = "raw_mapped_fallback"
        finite_mapped = [i for i in range(n_spire) if mapped_mask[i] and math.isfinite(raw_f[i])]
        if finite_mapped:
            chosen_spire = max(finite_mapped, key=lambda i: raw_f[i])
        else:
            chosen_spire = next(i for i in range(n_spire) if mapped_mask[i])
    else:
        tier = "candidate_fallback"

    use_legal = any(legal_and_mapped)
    active = legal_and_mapped if use_legal else [mapped_mask[i] and math.isfinite(raw_f[i]) for i in range(n_spire)]
    src = masked_f if use_legal else raw_f
    mapped_probs = [0.0] * n_spire
    active_idx = [i for i in range(n_spire) if active[i]]
    if active_idx:
        zmax = max(src[i] for i in active_idx)
        exps = [math.exp(src[i] - zmax) for i in active_idx]
        denom = sum(exps)
        if denom > 0.0 and math.isfinite(denom):
            for idx, ex in zip(active_idx, exps):
                mapped_probs[idx] = ex / denom
        elif chosen_spire is not None:
            mapped_probs[chosen_spire] = 1.0

    modelib_scores = project_scores_to_modelib(
        mapped_probs,
        spire_to_modelib,
        n_candidates=n_candidates,
        merged_choice_groups=merged_choice_groups,
    )

    if chosen_spire is not None:
        modelib_index = int(spire_to_modelib[chosen_spire])
    else:
        modelib_index = _choose_safe_candidate_fallback(n_candidates, candidates)
        if n_candidates > 0 and sum(modelib_scores) == 0.0:
            modelib_scores[modelib_index] = 1.0

    return MappedSelection(
        spire_index=chosen_spire,
        modelib_index=modelib_index,
        tier=tier,
        modelib_scores=modelib_scores,
        mapped_spire_probs=mapped_probs,
    )


def project_scores_to_modelib(
    spire_probs: Sequence[float],
    spire_to_modelib: Sequence[int],
    *,
    n_candidates: int,
    merged_choice_groups: Mapping[int, Sequence[int]] | None = None,
) -> list[float]:
    """Project per-SpireNet-action probabilities onto Modelib candidate indices ``[0..n_candidates-1]``.

    When a merged canonical CardSelect class covers multiple identical Modelib card choices, every member in
    that group receives an equal share of the class probability so advice overlays score identical copies coherently.
    """
    scores = [0.0] * n_candidates
    groups = merged_choice_groups or {}
    for si, p in enumerate(spire_probs):
        pf = float(p)
        if not math.isfinite(pf) or pf <= 0.0:
            continue
        if si in groups and groups[si]:
            valid_targets = [int(mi) for mi in groups[si] if 0 <= int(mi) < n_candidates]
            if valid_targets:
                share = pf / len(valid_targets)
                for mi in valid_targets:
                    scores[mi] += share
                continue
        mi = int(spire_to_modelib[si])
        if 0 <= mi < n_candidates:
            scores[mi] += pf
    return scores


def project_candidate_values_to_modelib(
    *,
    raw_logits: Sequence[float],
    masked_logits: Sequence[float],
    mapped_spire_probs: Sequence[float],
    spire_to_modelib: Sequence[int],
    n_candidates: int,
    merged_choice_groups: Mapping[int, Sequence[int]] | None = None,
    chosen_spire_index: int | None = None,
) -> list[dict[str, float] | None]:
    """Build Modelib 0.9.1 ``candidate_values`` (one dict or ``None`` per Modelib candidate).

    Each mapped candidate receives strictly finite ``prob`` (projected probability share in ``[0, 1]``),
    ``logit`` (best covering policy logit), and ``delta_logit`` (``logit - best_logit`` relative to the
    chosen/best mapped SpireNet action). Unmapped Modelib candidates receive ``None``.
    """
    if n_candidates <= 0:
        return []
    n_spire = len(spire_to_modelib)
    if len(raw_logits) != n_spire or len(masked_logits) != n_spire or len(mapped_spire_probs) != n_spire:
        raise ValueError("raw_logits, masked_logits, mapped_spire_probs, and spire_to_modelib must have equal length")

    projected_probs = project_scores_to_modelib(
        mapped_spire_probs,
        spire_to_modelib,
        n_candidates=n_candidates,
        merged_choice_groups=merged_choice_groups,
    )

    def _effective_logit(si: int) -> float | None:
        ml = float(masked_logits[si])
        if math.isfinite(ml):
            return ml
        rl = float(raw_logits[si])
        if math.isfinite(rl):
            return rl
        return None

    groups = merged_choice_groups or {}
    covered = [False] * n_candidates
    cand_logit: list[float | None] = [None] * n_candidates

    for si in range(n_spire):
        if si in groups and groups[si]:
            targets = [int(mi) for mi in groups[si] if 0 <= int(mi) < n_candidates]
        else:
            mi = int(spire_to_modelib[si])
            targets = [mi] if 0 <= mi < n_candidates else []
        if not targets:
            continue
        lg = _effective_logit(si)
        for mi in targets:
            covered[mi] = True
            if lg is not None:
                prev = cand_logit[mi]
                if prev is None or lg > prev:
                    cand_logit[mi] = lg

    ref_logit: float | None = None
    if chosen_spire_index is not None and 0 <= chosen_spire_index < n_spire:
        ref_logit = _effective_logit(chosen_spire_index)
    if ref_logit is None:
        finite_logits = [lg for lg in cand_logit if lg is not None]
        if finite_logits:
            ref_logit = max(finite_logits)

    out: list[dict[str, float] | None] = []
    for mi in range(n_candidates):
        if not covered[mi]:
            out.append(None)
            continue
        entry: dict[str, float] = {}
        pf = float(projected_probs[mi])
        if math.isfinite(pf):
            entry["prob"] = min(1.0, max(0.0, pf))
        lg = cand_logit[mi]
        if lg is not None and math.isfinite(lg):
            entry["logit"] = lg
            if ref_logit is not None and math.isfinite(ref_logit):
                dl = lg - ref_logit
                if math.isfinite(dl):
                    entry["delta_logit"] = dl
        out.append(entry if entry else None)
    return out


def _choose_safe_candidate_fallback(
    n_candidates: int,
    candidates: Sequence[Mapping[str, Any]] | None,
) -> int:
    if candidates:
        for preferred_kind in _SAFE_FALLBACK_KINDS:
            for idx, cand in enumerate(candidates):
                if cand.get("kind") == preferred_kind:
                    return idx
    return 0 if n_candidates > 0 else -1
