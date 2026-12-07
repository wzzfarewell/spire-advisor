"""Self-contained automated unittest suite for SpireAdvisor v1.7.4 server, 1207 6-role control / Wave3Ult spire/, and UXGuard v6.

Always binds an ephemeral localhost port (port 0) — never touches the default server port 47800.
Runs without requiring downloaded .pt model weights by building lightweight in-memory / temporary
SpireNet checkpoints plus testing UXGuard v6 and RemovalRule directly against repo vocab/vocab.json.
"""
from __future__ import annotations

import json
import math
import os
import struct
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

import numpy as np
import torch

_SERVER_DIR = Path(__file__).resolve().parents[1]
_REPO_DIR = _SERVER_DIR.parent
if str(_SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(_SERVER_DIR))

import advisor_server
import infer as infer_mod
from advisor_server import AdvisorTCPServer
from infer import (
    AdvisorEngine,
    LoadedModel,
    attach_score_hook,
    cache_ckpt_character,
    candidate_ckpts,
    discover_character_ckpts,
    infer_character_from_ckpt_name,
    load_model,
    warmup_model,
)
from protocol import AdvisorClient, encode_response
from spire import schema as S
from spire.cycle import CycleBan, dominated_potion_discard_rows, is_dominated_potion_discard
from spire.model import ModelConfig, SpireNet, model_config_dict
from spire.proto import fnv1a32, frame_problems, parse_frame
from spire.pubv2_rms import PUBV2_OUT_PROJECTIONS, compute_pubv2_rms
from spire.removal import RemovalRule, load_rule
from spire.structured_obs import N_SR_ROLES, SR_ROLE_EMB_KEY, pad_sr_role_emb_state_dict
from spire.tokenize import Ent, Tokenizer, TokenizerConfig, _native as _tok_native, _resolve
from spire.vocab import Catalog, Vocab, make_synthetic_catalog, make_synthetic_vocab
from ux_guard import UXGuard, UXGuardConfig, build_card_reward_preinfer_frame


def _i32(x: int) -> int:
    """Wrap unsigned 32-bit int into signed int32 range."""
    x &= 0xFFFFFFFF
    return x - 0x100000000 if x >= 0x80000000 else x


def _pack_obs_frame(
    *,
    vocab_hash: int,
    catalog_hash: int,
    episode_id: int = 1,
    step_id: int = 0,
    kind: int = int(S.Kind.COMBAT),
    kind_sub: int = 0,
    in_combat: bool = True,
    floor: int = 5,
    actions: list[tuple[int, int]] | list[tuple[int, int, int]] | None = None,
    creatures: list[tuple[int, int, int, int]] | None = None,
    options: list[tuple[int, int, int]] | list[tuple[int, int, int, int, int, int]] | None = None,
    seats: list[tuple[int, int, int]] | None = None,  # (seat, char_id, draw_count)
    cards: list[tuple[int, int, int, int, int]] | None = None,  # (zone, pos, count, card_id, upgrade)
    relics: list[tuple[int, int, int, int]] | None = None,  # (zone, seat, relic_id, flags)
    map_nodes: int = 0,
    sel_count: int = 0,
    sel_max: int = 0,
    event_id: int = 0,
    include_forecast: bool = False,
    include_calc: bool = False,
    include_struct_ref: bool = False,
    struct_refs: list[tuple[int, int, int, int, int, int, int]] | None = None,
    include_public_v2: bool = False,
    include_pub_v2_r2: bool = True,
    pub_v2_tables: dict[int, list[tuple[int, ...]]] | None = None,
    include_calc5: bool = False,
    include_calc6: bool = False,
    potions: list[tuple[int, int, int]] | None = None,  # (zone, slot, potion_id)
    potion_slots: int = 0,
    powers: list[tuple[int, int, int]] | None = None,  # (owner_row, power_id, amount)
    cells: list[tuple[int, int, int, int, int, int]] | None = None,  # (x, y, hidden, item_type, item_good, item_idx)
    refs: list[tuple[int, int, int, int]] | None = None,  # (owner_table, owner_row, category, vocab_id)
    crystal_divinations: int = 0,
) -> bytes:
    """Build a valid binary OBS frame (base 16 tables + optional FORECAST / CALC / STRUCT_REF trailers)."""
    if actions is None:
        actions = [(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)]
    if creatures is None:
        creatures = [(0, 1, 60, 0), (-1, 1, 12, 0)]

    gvals = np.zeros(S.GLOBAL_LEN, dtype=np.int32)
    gvals[int(S.G.KIND)] = kind
    gvals[int(S.G.KIND_SUB)] = kind_sub
    gvals[int(S.G.N_SEATS)] = len(seats) if seats else 1
    gvals[int(S.G.IN_COMBAT)] = 1 if in_combat else 0
    gvals[int(S.G.TOTAL_FLOOR)] = floor
    gvals[int(S.G.ACT_INDEX)] = 0 if floor <= 17 else 1
    gvals[int(S.G.SEL_COUNT)] = sel_count
    gvals[int(S.G.SEL_MAX)] = sel_max
    gvals[int(S.G.EVENT_ID)] = event_id
    gvals[int(S.G.CRYSTAL_DIVINATIONS)] = crystal_divinations

    tables: list[np.ndarray] = [np.zeros((0, S.N_COLS[t]), dtype=np.int32) for t in range(S.N_TABLES)]

    if seats is not None:
        s_arr = np.zeros((len(seats), S.N_COLS[int(S.Table.SEATS)]), dtype=np.int32)
        for i, (seat_i, char_id, draw_cnt) in enumerate(seats):
            s_arr[i, int(S.SeatCol.SEAT)] = seat_i
            s_arr[i, int(S.SeatCol.CHARACTER_ID)] = char_id
            s_arr[i, int(S.SeatCol.DRAW_COUNT)] = draw_cnt
            s_arr[i, int(S.SeatCol.CREATURE_ROW)] = 0 if len(creatures) > 0 else -1
            if potion_slots > 0:
                s_arr[i, int(S.SeatCol.POTION_SLOTS)] = potion_slots
        tables[int(S.Table.SEATS)] = s_arr

    if cards is not None:
        c_arr = np.zeros((len(cards), S.N_COLS[int(S.Table.CARDS)]), dtype=np.int32)
        c_arr[:, int(S.CardCol.LINK_ROW)] = -1
        c_arr[:, int(S.CardCol.VAR_OFF)] = -1
        for i, (zone, pos, cnt, cid, up) in enumerate(cards):
            c_arr[i, int(S.CardCol.ZONE)] = zone
            c_arr[i, int(S.CardCol.SEAT)] = 0
            c_arr[i, int(S.CardCol.POS)] = pos
            c_arr[i, int(S.CardCol.COUNT)] = cnt
            c_arr[i, int(S.CardCol.CARD_ID)] = cid
            c_arr[i, int(S.CardCol.UPGRADE_LEVEL)] = up
        tables[int(S.Table.CARDS)] = c_arr

    if relics is not None:
        r_arr = np.zeros((len(relics), S.N_COLS[int(S.Table.RELICS)]), dtype=np.int32)
        r_arr[:, int(S.RelicCol.VAR_OFF)] = -1
        for i, (zone, seat_i, rid, fl) in enumerate(relics):
            r_arr[i, int(S.RelicCol.ZONE)] = zone
            r_arr[i, int(S.RelicCol.SEAT)] = seat_i
            r_arr[i, int(S.RelicCol.RELIC_ID)] = rid
            r_arr[i, int(S.RelicCol.FLAGS)] = fl
        tables[int(S.Table.RELICS)] = r_arr

    if potions is not None:
        p_arr = np.zeros((len(potions), S.N_COLS[int(S.Table.POTIONS)]), dtype=np.int32)
        p_arr[:, int(S.PotionCol.VAR_OFF)] = -1
        for i, (zone, slot, pid) in enumerate(potions):
            p_arr[i, int(S.PotionCol.ZONE)] = zone
            p_arr[i, int(S.PotionCol.SEAT)] = 0
            p_arr[i, int(S.PotionCol.SLOT)] = slot
            p_arr[i, int(S.PotionCol.POTION_ID)] = pid
        tables[int(S.Table.POTIONS)] = p_arr

    cre_arr = np.zeros((len(creatures), S.N_COLS[int(S.Table.CREATURES)]), dtype=np.int32)
    for i, (seat, alive, hp, poison) in enumerate(creatures):
        cre_arr[i, int(S.CreatureCol.SEAT)] = seat
        cre_arr[i, int(S.CreatureCol.KIND)] = int(S.CreatureKind.PLAYER if seat >= 0 else S.CreatureKind.ENEMY)
        cre_arr[i, int(S.CreatureCol.ALIVE)] = alive
        cre_arr[i, int(S.CreatureCol.HP)] = hp
        cre_arr[i, int(S.CreatureCol.MAX_HP)] = max(hp, 60)
        cre_arr[i, int(S.CreatureCol.POISON_NEXT_TURN)] = poison
    tables[int(S.Table.CREATURES)] = cre_arr

    if powers is not None:
        pw_arr = np.zeros((len(powers), S.N_COLS[int(S.Table.POWERS)]), dtype=np.int32)
        pw_arr[:, int(S.PowerCol.APPLIER_ROW)] = -1
        pw_arr[:, int(S.PowerCol.VAR_OFF)] = -1
        for i, (owner_r, pid, amt) in enumerate(powers):
            pw_arr[i, int(S.PowerCol.OWNER_ROW)] = owner_r
            pw_arr[i, int(S.PowerCol.POWER_ID)] = pid
            pw_arr[i, int(S.PowerCol.AMOUNT)] = amt
        tables[int(S.Table.POWERS)] = pw_arr

    if cells is not None:
        cl_arr = np.zeros((len(cells), S.N_COLS[int(S.Table.CELLS)]), dtype=np.int32)
        for i, (cx, cy, hid, itype, igood, iidx) in enumerate(cells):
            cl_arr[i, int(S.CellCol.X)] = cx
            cl_arr[i, int(S.CellCol.Y)] = cy
            cl_arr[i, int(S.CellCol.HIDDEN)] = hid
            cl_arr[i, int(S.CellCol.ITEM_TYPE)] = itype
            cl_arr[i, int(S.CellCol.ITEM_GOOD)] = igood
            cl_arr[i, int(S.CellCol.ITEM_IDX)] = iidx
        tables[int(S.Table.CELLS)] = cl_arr

    if refs is not None:
        rf_arr = np.zeros((len(refs), S.N_COLS[int(S.Table.REFS)]), dtype=np.int32)
        rf_arr[:, int(S.RefCol.ENT_TABLE)] = -1
        rf_arr[:, int(S.RefCol.ENT_ROW)] = -1
        for i, (ot, orow, cat, vid) in enumerate(refs):
            rf_arr[i, int(S.RefCol.OWNER_TABLE)] = ot
            rf_arr[i, int(S.RefCol.OWNER_ROW)] = orow
            rf_arr[i, int(S.RefCol.CATEGORY)] = cat
            rf_arr[i, int(S.RefCol.VOCAB_ID)] = vid
        tables[int(S.Table.REFS)] = rf_arr

    if map_nodes > 0:
        mn_arr = np.zeros((map_nodes, S.N_COLS[int(S.Table.MAP_NODES)]), dtype=np.int32)
        for i in range(map_nodes):
            mn_arr[i, int(S.MapNodeCol.ROW)] = i
            mn_arr[i, int(S.MapNodeCol.COL)] = 0
            mn_arr[i, int(S.MapNodeCol.POINT_TYPE)] = 1
        tables[int(S.Table.MAP_NODES)] = mn_arr

    act_arr = np.zeros((len(actions), S.N_COLS[int(S.Table.ACTIONS)]), dtype=np.int32)
    act_arr[:, int(S.ActionCol.SRC_TABLE)] = -1
    act_arr[:, int(S.ActionCol.TGT_ROW)] = -1
    for i, act in enumerate(actions):
        act_arr[i, int(S.ActionCol.VERB)] = act[0]
        act_arr[i, int(S.ActionCol.SRC_ROW)] = act[1]
        if len(act) >= 3:
            act_arr[i, int(S.ActionCol.SRC_TABLE)] = act[2]
        if len(act) >= 4:
            act_arr[i, int(S.ActionCol.AUX)] = act[3]
    tables[int(S.Table.ACTIONS)] = act_arr

    if options is not None:
        opt_arr = np.zeros((len(options), S.N_COLS[int(S.Table.OPTIONS)]), dtype=np.int32)
        opt_arr[:, int(S.OptionCol.REF_TABLE)] = -1
        opt_arr[:, int(S.OptionCol.REF_ROW)] = -1
        opt_arr[:, int(S.OptionCol.VAR_OFF)] = -1
        opt_arr[:, int(S.OptionCol.REF_OFF)] = -1
        for i, opt in enumerate(options):
            opt_arr[i, int(S.OptionCol.KIND)] = opt[0]
            opt_arr[i, int(S.OptionCol.POS)] = opt[1]
            opt_arr[i, int(S.OptionCol.KEY_ID)] = opt[2]
            if len(opt) >= 6:
                opt_arr[i, int(S.OptionCol.FLAGS)] = opt[3]
                opt_arr[i, int(S.OptionCol.REF_TABLE)] = opt[4]
                opt_arr[i, int(S.OptionCol.REF_ROW)] = opt[5]
            if len(opt) >= 8:
                opt_arr[i, int(S.OptionCol.REF_OFF)] = opt[6]
                opt_arr[i, int(S.OptionCol.REF_CNT)] = opt[7]
        tables[int(S.Table.OPTIONS)] = opt_arr

    dir_words = np.zeros((S.N_TABLES, S.DIR_STRIDE), dtype=np.int32)
    body = bytearray()
    for t in range(S.N_TABLES):
        arr = tables[t]
        rows, cols = arr.shape
        raw_t = arr.astype("<i4", copy=False).tobytes()
        byte_off = S.DATA_OFFSET + len(body)
        dir_words[t] = (t, rows, cols, byte_off, _i32(fnv1a32(raw_t)))
        body.extend(raw_t)

    n_tables = S.N_TABLES
    trailers = bytearray()

    def _append_trailer(tid: int, arr: np.ndarray) -> None:
        nonlocal n_tables
        raw_t = np.ascontiguousarray(arr, dtype="<i4").tobytes()
        dir_off = S.DATA_OFFSET + len(body) + len(trailers)
        data_off = dir_off + S.DIR_STRIDE * S.WORD
        trailers.extend(struct.pack("<5i", tid, arr.shape[0], arr.shape[1], data_off, _i32(fnv1a32(raw_t))))
        trailers.extend(raw_t)
        n_tables += 1

    if include_forecast:
        _append_trailer(S.FORECAST_TABLE, np.zeros((0, S.FORECAST_N_COLS), dtype=np.int32))
    if include_calc:
        for tid, nc in zip(S.CALC_TABLES, S.CALC_N_COLS):
            _append_trailer(tid, np.zeros((0, nc), dtype=np.int32))
    if include_struct_ref:
        if struct_refs:
            sr_arr = np.array(struct_refs, dtype=np.int32).reshape(-1, S.STRUCT_REF_N_COLS)
        else:
            sr_arr = np.zeros((0, S.STRUCT_REF_N_COLS), dtype=np.int32)
        _append_trailer(S.STRUCT_REF_TABLE, sr_arr)
    if include_public_v2:
        pv2_map = pub_v2_tables or {}
        pv2_pairs = list(zip(S.PUB_V2_TABLES, S.PUB_V2_N_COLS))
        if not include_pub_v2_r2:
            pv2_pairs = pv2_pairs[:4]
        for tid, nc in pv2_pairs:
            rows_spec = pv2_map.get(int(tid))
            if rows_spec:
                arr = np.array(rows_spec, dtype=np.int32).reshape(-1, nc)
            else:
                arr = np.zeros((0, nc), dtype=np.int32)
            _append_trailer(int(tid), arr)
    if include_calc5:
        for tid, nc in zip(S.CALC5_TABLES, S.CALC5_N_COLS):
            _append_trailer(int(tid), np.zeros((0, nc), dtype=np.int32))
    if include_calc6:
        for tid, nc in zip(S.CALC6_TABLES, S.CALC6_N_COLS):
            _append_trailer(int(tid), np.zeros((0, nc), dtype=np.int32))

    total_bytes = S.DATA_OFFSET + len(body) + len(trailers)
    header = np.zeros(S.HEADER_LEN, dtype=np.int32)
    header[int(S.H.MAGIC)] = S.FRAME_MAGIC
    header[int(S.H.SCHEMA_VERSION)] = S.SCHEMA_VERSION
    header[int(S.H.N_TABLES)] = n_tables
    header[int(S.H.GLOBAL_LEN)] = S.GLOBAL_LEN
    header[int(S.H.FRAME_BYTES)] = total_bytes
    header[int(S.H.MSG_TYPE)] = int(S.MsgType.OBS)
    header[int(S.H.FLAGS)] = 0
    header[int(S.H.RESULT)] = int(S.Result.IN_PROGRESS)
    header[int(S.H.N_ACTIONS)] = len(actions)
    header[int(S.H.EPISODE_ID)] = episode_id
    header[int(S.H.STEP_ID)] = step_id
    header[int(S.H.VOCAB_HASH)] = _i32(vocab_hash)
    header[int(S.H.CATALOG_HASH)] = _i32(catalog_hash)

    raw = b"".join([
        header.astype("<i4", copy=False).tobytes(),
        gvals.astype("<i4", copy=False).tobytes(),
        dir_words.astype("<i4", copy=False).tobytes(),
        bytes(body),
        bytes(trailers),
    ])
    parsed = parse_frame(raw, verify_hashes=True)
    assert parsed.n_actions == len(actions)
    return raw


def _build_tiny_loaded_model(
    *,
    name: str = "synthetic-test-model",
    version: int = 42,
    forecast: bool = False,
    calc: bool = False,
    route_summary: bool = False,
    known_draw_positions: bool = False,
    structured_obs: bool = False,
    public_inputs_v2: bool = False,
    fool_mech: bool = False,
    crystal_mech: bool = False,
    class_deck_mech: bool = False,
    random_ban_input: bool = False,
    ckpt_reset_flags: int | None = None,
    vocab: Vocab | None = None,
    catalog: Catalog | None = None,
) -> LoadedModel:
    torch.manual_seed(0)
    if vocab is None:
        vocab = Vocab(make_synthetic_vocab())
    if catalog is None:
        catalog = Catalog(make_synthetic_catalog(vocab, seed=1), vocab)
    tok_cfg = TokenizerConfig(
        public_history=True,
        cycle_ban=True,
        commit_select=False,
        removal_rule=False,
        rules_mode="mask",
        forecast=forecast,
        calc=calc,
        map_tokens="no_combat" if route_summary else "frame",
        route_summary=route_summary,
        second_boss_table=False,
        coop_features=False,
        known_draw_positions=known_draw_positions,
        structured_obs=structured_obs,
        public_inputs_v2=public_inputs_v2,
    )
    tok = Tokenizer(vocab, tok_cfg)
    model_cfg = ModelConfig(
        d_model=32,
        n_heads=2,
        n_layers=1,
        d_ff=64,
        d_id=16,
        d_cond=16,
        d_static=32,
        structured_obs=structured_obs,
        public_inputs_v2=public_inputs_v2,
        fool_mech=fool_mech,
        crystal_mech=crystal_mech,
        class_deck_mech=class_deck_mech,
        random_ban_input=random_ban_input,
    )
    net = SpireNet(tok.layout, model_cfg, catalog).eval().requires_grad_(False)
    raw_score_box = attach_score_hook(net)
    loaded = LoadedModel(
        ckpt_path=Path(f"{name}.pt"),
        weights="ema",
        requested_rules_mode="mask",
        device=torch.device("cpu"),
        vocab=vocab,
        vocab_path=None,
        catalog=catalog,
        catalog_path=None,
        removal_path=None,
        removal=None,
        tok=tok,
        net=net,
        version=version,
        samples_seen=12345,
        floors_scale=50.0,
        extra={},
        accepted_vocab_hashes=frozenset({vocab.hash}),
        raw_score_box=raw_score_box,
        ckpt_reset_flags=ckpt_reset_flags,
    )
    warmup_model(loaded)
    return loaded


def _save_synthetic_ckpt(
    path: Path,
    *,
    version: int = 10,
    forecast: bool = False,
    calc: bool = False,
    route_summary: bool = False,
    known_draw_positions: bool = False,
    structured_obs: bool = False,
    public_inputs_v2: bool = False,
    calc5_inputs: bool = False,
    calc6_inputs: bool = False,
    tactical_mech: bool = False,
    fool_mech: bool = False,
    crystal_mech: bool = False,
    crystal_mech_v2: bool = False,
    class_deck_mech: bool = False,
    combat_tactical_v2: bool = False,
    pile_forecast_v1: bool = False,
    macro_obs_v1: bool = False,
    orb_control_v1: bool = False,
    fool_control_v1: bool = False,
    defect_detail_v1: bool = False,
    ironclad_control_v1: bool = False,
    ironclad_control_v2: bool = False,
    silent_control_v1: bool = False,
    silent_control_v2: bool = False,
    regent_control_v1: bool = False,
    regent_control_v2: bool = False,
    necro_control_v1: bool = False,
    necro_control_v2: bool = False,
    random_ban_input: bool = False,
    removal_rule: bool = False,
    rules_mode: str = "mask",
    actor_reset_flags: int | None = None,
    cfg_actor_reset_flags: int | None = None,
    character: str | None = None,
    vocab: Vocab | None = None,
    catalog: Catalog | None = None,
) -> LoadedModel:
    """Save a real loadable SpireNet .pt checkpoint using synthetic (or provided) vocab/catalog."""
    torch.manual_seed(version)
    is_synth = vocab is None
    if vocab is None:
        vocab = Vocab(make_synthetic_vocab())
    if catalog is None:
        catalog = Catalog(make_synthetic_catalog(vocab, seed=1), vocab)
    rem_ratings = str(_REPO_DIR / "vocab" / "removal-ratings.json") if removal_rule else ""
    tok_cfg = TokenizerConfig(
        public_history=True,
        cycle_ban=True,
        commit_select=False,
        removal_rule=removal_rule,
        removal_ratings=rem_ratings,
        rules_mode=rules_mode if removal_rule else "mask",
        forecast=forecast,
        calc=calc,
        map_tokens="no_combat" if route_summary else "frame",
        route_summary=route_summary,
        second_boss_table=False,
        coop_features=False,
        known_draw_positions=known_draw_positions,
        structured_obs=structured_obs,
        public_inputs_v2=public_inputs_v2,
        calc5_inputs=calc5_inputs,
        calc6_inputs=calc6_inputs,
    )
    tok = Tokenizer(vocab, tok_cfg)
    model_cfg = ModelConfig(
        d_model=32,
        n_heads=2,
        n_layers=1,
        d_ff=64,
        d_id=16,
        d_cond=16,
        d_static=32,
        tactical_mech=tactical_mech,
        structured_obs=structured_obs,
        public_inputs_v2=public_inputs_v2,
        fool_mech=fool_mech,
        crystal_mech=crystal_mech,
        crystal_mech_v2=crystal_mech_v2,
        class_deck_mech=class_deck_mech,
        combat_tactical_v2=combat_tactical_v2,
        pile_forecast_v1=pile_forecast_v1,
        macro_obs_v1=macro_obs_v1,
        calc5_inputs=calc5_inputs,
        calc6_inputs=calc6_inputs,
        orb_control_v1=orb_control_v1,
        fool_control_v1=fool_control_v1,
        defect_detail_v1=defect_detail_v1,
        ironclad_control_v1=ironclad_control_v1,
        ironclad_control_v2=ironclad_control_v2,
        silent_control_v1=silent_control_v1,
        silent_control_v2=silent_control_v2,
        regent_control_v1=regent_control_v1,
        regent_control_v2=regent_control_v2,
        necro_control_v1=necro_control_v1,
        necro_control_v2=necro_control_v2,
        random_ban_input=random_ban_input,
    )
    net = SpireNet(tok.layout, model_cfg, catalog).eval()
    extra: dict[str, object] = {
        "vocab": "synthetic" if is_synth else "vocab.json",
        "vocab_hash": int(vocab.hash),
        "catalog": "synthetic" if is_synth else "catalog.json",
        "catalog_hash": int(catalog.hash),
        "tokenizer": {
            "public_history": tok_cfg.public_history,
            "cycle_ban": tok_cfg.cycle_ban,
            "commit_select": tok_cfg.commit_select,
            "removal_rule": tok_cfg.removal_rule,
            "removal_ratings": tok_cfg.removal_ratings,
            "rules_mode": tok_cfg.rules_mode,
            "forecast": tok_cfg.forecast,
            "calc": tok_cfg.calc,
            "map_tokens": tok_cfg.map_tokens,
            "route_summary": tok_cfg.route_summary,
            "second_boss_table": tok_cfg.second_boss_table,
            "coop_features": tok_cfg.coop_features,
            "known_draw_positions": tok_cfg.known_draw_positions,
            "structured_obs": tok_cfg.structured_obs,
            "public_inputs_v2": tok_cfg.public_inputs_v2,
            "calc5_inputs": tok_cfg.calc5_inputs,
            "calc6_inputs": tok_cfg.calc6_inputs,
        },
        "model_config": model_config_dict(model_cfg),
    }
    if character is not None:
        extra["character"] = character
    if actor_reset_flags is not None:
        extra["actor_reset_flags"] = int(actor_reset_flags)
    cfg_dict: dict[str, object] = {"floors_scale": 50.0}
    if cfg_actor_reset_flags is not None:
        cfg_dict["actor"] = {"reset_flags": int(cfg_actor_reset_flags)}
    payload = {
        "ema": net.state_dict(),
        "counters": {"version": version, "samples_seen": version * 1000},
        "extra": extra,
        "config": cfg_dict,
    }
    torch.save(payload, path)
    return load_model(path, device=torch.device("cpu"), weights="ema", rules_mode="mask")


def _build_tiny_engine(*, ux_guard: bool = True, **kwargs) -> AdvisorEngine:
    return AdvisorEngine.from_loaded_model(_build_tiny_loaded_model(**kwargs), ux_guard=ux_guard)


def _make_mock_frame(
    *,
    kind: int,
    floor: int = 10,
    episode_id: int = 1,
    actions: list[tuple[int, int]] | list[tuple[int, int, int]],
    creatures: list[tuple[int, int, int, int]] | None = None,
    powers: list[tuple[int, int]] | None = None,
    relics: list[int] | None = None,
    cards: list[tuple[int, int]] | None = None,
    options: list[tuple[int, int, int]] | list[tuple[int, int, int, int, int, int]] | None = None,
    potion_slots: int | None = None,
    potions: list[tuple[int, int, int]] | None = None,  # (zone, slot, potion_id)
    event_id: int = 0,
    event_flags: int = 0,
    relic_rows: list[tuple[int, int, int]] | list[tuple[int, int, int, int]] | None = None,  # (zone, seat, rid[, flags])
):
    gvals = np.zeros(S.GLOBAL_LEN, dtype=np.int32)
    gvals[int(S.G.KIND)] = kind
    gvals[int(S.G.TOTAL_FLOOR)] = floor
    gvals[int(S.G.ACT_INDEX)] = 0 if floor <= 17 else 1
    gvals[int(S.G.EVENT_ID)] = event_id
    gvals[int(S.G.EVENT_FLAGS)] = event_flags

    tables: list[np.ndarray | None] = [None] * S.N_TABLES
    act_arr = np.zeros((len(actions), S.N_COLS[int(S.Table.ACTIONS)]), dtype=np.int32)
    for i, act in enumerate(actions):
        act_arr[i, int(S.ActionCol.VERB)] = act[0]
        act_arr[i, int(S.ActionCol.SRC_ROW)] = act[1]
        if len(act) >= 3:
            act_arr[i, int(S.ActionCol.SRC_TABLE)] = act[2]
    tables[int(S.Table.ACTIONS)] = act_arr

    if potion_slots is not None:
        s_arr = np.zeros((1, S.N_COLS[int(S.Table.SEATS)]), dtype=np.int32)
        s_arr[0, int(S.SeatCol.POTION_SLOTS)] = potion_slots
        tables[int(S.Table.SEATS)] = s_arr

    if potions is not None:
        p_arr = np.zeros((len(potions), S.N_COLS[int(S.Table.POTIONS)]), dtype=np.int32)
        for i, (zone, slot, pid) in enumerate(potions):
            p_arr[i, int(S.PotionCol.ZONE)] = zone
            p_arr[i, int(S.PotionCol.SEAT)] = 0
            p_arr[i, int(S.PotionCol.SLOT)] = slot
            p_arr[i, int(S.PotionCol.POTION_ID)] = pid
        tables[int(S.Table.POTIONS)] = p_arr

    if creatures is not None:
        cre_arr = np.zeros((len(creatures), S.N_COLS[int(S.Table.CREATURES)]), dtype=np.int32)
        for i, (seat, alive, hp, poison) in enumerate(creatures):
            cre_arr[i, int(S.CreatureCol.SEAT)] = seat
            cre_arr[i, int(S.CreatureCol.ALIVE)] = alive
            cre_arr[i, int(S.CreatureCol.HP)] = hp
            cre_arr[i, int(S.CreatureCol.POISON_NEXT_TURN)] = poison
        tables[int(S.Table.CREATURES)] = cre_arr

    if powers is not None:
        pw_arr = np.zeros((len(powers), S.N_COLS[int(S.Table.POWERS)]), dtype=np.int32)
        for i, (owner, pid) in enumerate(powers):
            pw_arr[i, int(S.PowerCol.OWNER_ROW)] = owner
            pw_arr[i, int(S.PowerCol.POWER_ID)] = pid
        tables[int(S.Table.POWERS)] = pw_arr

    if relic_rows is not None:
        rel_arr = np.zeros((len(relic_rows), S.N_COLS[int(S.Table.RELICS)]), dtype=np.int32)
        for i, rrow in enumerate(relic_rows):
            rel_arr[i, int(S.RelicCol.ZONE)] = rrow[0]
            rel_arr[i, int(S.RelicCol.SEAT)] = rrow[1]
            rel_arr[i, int(S.RelicCol.RELIC_ID)] = rrow[2]
            if len(rrow) >= 4:
                rel_arr[i, int(S.RelicCol.FLAGS)] = rrow[3]
        tables[int(S.Table.RELICS)] = rel_arr
    elif relics is not None:
        rel_arr = np.zeros((len(relics), S.N_COLS[int(S.Table.RELICS)]), dtype=np.int32)
        for i, rid in enumerate(relics):
            rel_arr[i, int(S.RelicCol.ZONE)] = int(S.ItemZone.OWNED)
            rel_arr[i, int(S.RelicCol.SEAT)] = 0
            rel_arr[i, int(S.RelicCol.RELIC_ID)] = rid
        tables[int(S.Table.RELICS)] = rel_arr

    if cards is not None:
        c_arr = np.zeros((len(cards), S.N_COLS[int(S.Table.CARDS)]), dtype=np.int32)
        c_arr[:, int(S.CardCol.VAR_OFF)] = -1
        c_arr[:, int(S.CardCol.LINK_ROW)] = -1
        for i, (zone, cid) in enumerate(cards):
            c_arr[i, int(S.CardCol.ZONE)] = zone
            c_arr[i, int(S.CardCol.CARD_ID)] = cid
            c_arr[i, int(S.CardCol.COUNT)] = 1
        tables[int(S.Table.CARDS)] = c_arr

    if options is not None:
        o_arr = np.zeros((len(options), S.N_COLS[int(S.Table.OPTIONS)]), dtype=np.int32)
        o_arr[:, int(S.OptionCol.REF_TABLE)] = -1
        o_arr[:, int(S.OptionCol.REF_ROW)] = -1
        o_arr[:, int(S.OptionCol.VAR_OFF)] = -1
        o_arr[:, int(S.OptionCol.REF_OFF)] = -1
        for i, opt in enumerate(options):
            o_arr[i, int(S.OptionCol.KIND)] = opt[0]
            o_arr[i, int(S.OptionCol.POS)] = opt[1]
            o_arr[i, int(S.OptionCol.KEY_ID)] = opt[2]
            if len(opt) >= 6:
                o_arr[i, int(S.OptionCol.FLAGS)] = opt[3]
                o_arr[i, int(S.OptionCol.REF_TABLE)] = opt[4]
                o_arr[i, int(S.OptionCol.REF_ROW)] = opt[5]
        tables[int(S.Table.OPTIONS)] = o_arr

    return SimpleNamespace(gvals=gvals, tables=tables, episode_id=episode_id, step_id=0, n_actions=len(actions))


class TestUXGuardV6(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        vocab_path = _REPO_DIR / "vocab" / "vocab.json"
        assert vocab_path.is_file(), f"missing {vocab_path}"
        cls.vocab = Vocab.load(vocab_path)

    def test_baseline_rules_and_peek(self) -> None:
        guard = UXGuard(self.vocab, S)
        # Rule 1: safe poison-lethal EndTurn shortcut vs unsafe hazards
        safe_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            floor=5,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
        )
        dec = guard.evaluate("g1", safe_combat, np.array([5.0, 0.2]), orig_action=0, observe=True)
        self.assertEqual((dec.chosen, dec.event, dec.orig_action), (1, "poison_lethal", 0))
        self.assertEqual(guard.stats.poison_shortcuts, 1)

        dec_peek = guard.evaluate("g1", safe_combat, np.array([5.0, 0.2]), orig_action=0, peek=True)
        self.assertEqual((dec_peek.chosen, dec_peek.event), (1, "poison_lethal"))
        self.assertEqual(guard.stats.poison_shortcuts, 1)

        # Unsafe enemy power / counter relic / meta card
        unsafe_pid = next(iter(guard.unsafe_enemy_powers))
        unsafe_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            floor=5,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
            powers=[(1, unsafe_pid)],
        )
        self.assertIsNone(guard.evaluate("g1", unsafe_combat, np.array([5.0, 0.2]), orig_action=0).event)

        counter_rid = next(iter(guard.counter_relics))
        relic_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            floor=5,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
            relics=[counter_rid],
        )
        self.assertIsNone(guard.evaluate("g1", relic_combat, np.array([5.0, 0.2]), orig_action=0).event)

        meta_cid = next(iter(guard.meta_or_heal_cards))
        meta_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            floor=5,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 12, 15)],
            cards=[(int(S.Zone.DRAW), meta_cid)],
        )
        self.assertIsNone(guard.evaluate("g1", meta_combat, np.array([5.0, 0.2]), orig_action=0).event)

        # Guard empty/None actions table in evaluate()
        empty_f = _make_mock_frame(kind=int(S.Kind.COMBAT), actions=[])
        dec_empty = guard.evaluate("g1", empty_f, np.zeros(0), orig_action=0)
        self.assertIsNone(dec_empty.event)
        empty_f.tables[int(S.Table.ACTIONS)] = None
        dec_none = guard.evaluate("g1", empty_f, np.zeros(0), orig_action=0)
        self.assertIsNone(dec_none.event)

    def test_trial_double_down_ban_and_extra_banned_masking(self) -> None:
        guard = UXGuard(self.vocab, S)
        dd_key = self.vocab["event_option_key"].index["TRIAL.pages.REJECT.options.DOUBLE_DOWN"]
        acc_key = self.vocab["event_option_key"].index["TRIAL.pages.REJECT.options.ACCEPT"]

        ev_frame = _make_mock_frame(
            kind=int(S.Kind.EVENT),
            floor=15,
            actions=[
                (int(S.Verb.CHOOSE_OPTION), 0),  # DOUBLE_DOWN
                (int(S.Verb.CHOOSE_OPTION), 1),  # ACCEPT
            ],
            options=[
                (int(S.OptionKind.EVENT_OPTION), 0, dd_key, 0, -1, -1),
                (int(S.OptionKind.EVENT_OPTION), 1, acc_key, 0, -1, -1),
            ],
        )
        # Raw argmax = DOUBLE_DOWN -> blocked, switches to ACCEPT, emits trial_double_down + extra_banned={0}
        dec = guard.evaluate("t1", ev_frame, np.array([6.0, 1.0]), orig_action=0)
        self.assertEqual(dec.event, "trial_double_down")
        self.assertEqual(dec.chosen, 1)
        self.assertIn(0, dec.extra_banned)
        self.assertEqual(guard.stats.trial_double_down_blocked, 1)

        # Raw argmax = ACCEPT -> still includes DOUBLE_DOWN in extra_banned so probs mask it to 0%, no stat bump
        dec_ok = guard.evaluate("t1", ev_frame, np.array([1.0, 6.0]), orig_action=1)
        self.assertIsNone(dec_ok.event)
        self.assertEqual(dec_ok.chosen, 1)
        self.assertIn(0, dec_ok.extra_banned)
        self.assertEqual(guard.stats.trial_double_down_blocked, 1)

        # Only 1 legal action (DOUBLE_DOWN alone) -> must NOT mask all legal actions!
        only_dd = _make_mock_frame(
            kind=int(S.Kind.EVENT),
            floor=15,
            actions=[(int(S.Verb.CHOOSE_OPTION), 0)],
            options=[(int(S.OptionKind.EVENT_OPTION), 0, dd_key, 0, -1, -1)],
        )
        dec_sole = guard.evaluate("t1", only_dd, np.array([5.0]), orig_action=0)
        self.assertIsNone(dec_sole.event)
        self.assertEqual(dec_sole.chosen, 0)
        self.assertEqual(dec_sole.extra_banned, frozenset())

        # Incremental ban union: DOUBLE_DOWN + DISCARD_POTION + ACCEPT -> bans both 0 & 2, keeps ACCEPT (1)
        ev_with_pot = _make_mock_frame(
            kind=int(S.Kind.EVENT),
            floor=15,
            actions=[
                (int(S.Verb.CHOOSE_OPTION), 0),   # DOUBLE_DOWN
                (int(S.Verb.CHOOSE_OPTION), 1),   # ACCEPT
                (int(S.Verb.DISCARD_POTION), 0),  # pointless discard
            ],
            options=[
                (int(S.OptionKind.EVENT_OPTION), 0, dd_key, 0, -1, -1),
                (int(S.OptionKind.EVENT_OPTION), 1, acc_key, 0, -1, -1),
            ],
            potion_slots=2,
            potions=[(int(S.ItemZone.OWNED), 0, 10)],
        )
        dec_combo = guard.evaluate("t1", ev_with_pot, np.array([2.0, 0.5, 5.0]), orig_action=2)
        self.assertEqual(dec_combo.event, "pointless_potion_discard")
        self.assertEqual(dec_combo.chosen, 1)
        self.assertEqual(dec_combo.extra_banned, frozenset({0, 2}))

    def test_poison_lethal_debt_hunt_hidden_hp_and_dead_reviving_enemy(self) -> None:
        guard = UXGuard(self.vocab, S)
        card_idx = self.vocab["card"].index
        pw_idx = self.vocab["power"].index

        # DEBT in hand blocks shortcut; DEBT in draw only allows shortcut
        debt_hand = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 10, 15)],
            cards=[(int(S.Zone.HAND), card_idx["DEBT"])],
        )
        self.assertIsNone(guard.evaluate("p1", debt_hand, np.array([5.0, 0.0]), orig_action=0).event)

        debt_draw = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 10, 15)],
            cards=[(int(S.Zone.DRAW), card_idx["DEBT"])],
        )
        self.assertEqual(guard.evaluate("p1", debt_draw, np.array([5.0, 0.0]), orig_action=0).event, "poison_lethal")

        # THE_HUNT in hand or draw blocks shortcut
        for zone in (int(S.Zone.HAND), int(S.Zone.DRAW)):
            hunt_f = _make_mock_frame(
                kind=int(S.Kind.COMBAT),
                actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
                creatures=[(0, 1, 60, 0), (-1, 1, 10, 15)],
                cards=[(zone, card_idx["THE_HUNT"])],
            )
            self.assertIsNone(guard.evaluate("p1", hunt_f, np.array([5.0, 0.0]), orig_action=0).event)

        # Alive enemy with HP <= 0 (hidden HP sentinel -1 or 0) MUST block shortcut!
        for hidden_hp in (-1, 0):
            hidden_f = _make_mock_frame(
                kind=int(S.Kind.COMBAT),
                actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
                creatures=[(0, 1, 60, 0), (-1, 1, 10, 15), (-1, 1, hidden_hp, 0)],
            )
            self.assertIsNone(guard.evaluate("p1", hidden_f, np.array([5.0, 0.0]), orig_action=0).event)

        # Dead enemy (ALIVE == 0) carrying REATTACH_POWER / ADAPTABLE_POWER / ILLUSION_POWER MUST block shortcut!
        for pname in ("REATTACH_POWER", "ADAPTABLE_POWER", "ILLUSION_POWER"):
            if pname not in pw_idx:
                continue
            revive_f = _make_mock_frame(
                kind=int(S.Kind.COMBAT),
                actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
                creatures=[(0, 1, 60, 0), (-1, 1, 10, 20), (-1, 0, 0, 0)],
                powers=[(2, pw_idx[pname])],
            )
            self.assertIsNone(
                guard.evaluate("p1", revive_f, np.array([5.0, 0.0]), orig_action=0).event,
                f"dead enemy with {pname} should block poison_lethal",
            )

    def test_rule3_to_rule1_combat_poison_lethal(self) -> None:
        guard = UXGuard(self.vocab, S)
        # Raw argmax = DISCARD_POTION (0), #2 = PLAY_CARD (1), #3 = END_TURN (2) on safe poison-lethal turn!
        combat_f = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            floor=8,
            actions=[
                (int(S.Verb.DISCARD_POTION), 0),
                (int(S.Verb.PLAY_CARD), 0),
                (int(S.Verb.END_TURN), 0),
            ],
            creatures=[(0, 1, 60, 0), (-1, 1, 10, 25)],
            potion_slots=3,
            potions=[(int(S.ItemZone.OWNED), 0, 10)],
        )
        dec = guard.evaluate("r3r1", combat_f, np.array([6.0, 3.0, 0.5]), orig_action=0)
        self.assertEqual(dec.event, "poison_lethal")
        self.assertEqual(dec.chosen, 2)
        self.assertIn(0, dec.extra_banned)
        self.assertEqual(guard.stats.poison_shortcuts, 1)
        self.assertEqual(guard.stats.potion_discards_blocked, 0)

    def test_potion_discard_relic_and_entropic_exemptions(self) -> None:
        guard = UXGuard(self.vocab, S)
        rel_idx = self.vocab["relic"].index
        pot_idx = self.vocab["potion"].index

        # Batch 0/1/2 relic exemption rules:
        # 1. BELT_BUCKLE: exempt in COMBAT ONLY; blocked in MAP and REST
        bb_id = rel_idx["BELT_BUCKLE"]
        bb_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 40, 0)],
            relics=[bb_id],
            potion_slots=3,
            potions=[(int(S.ItemZone.OWNED), 0, 10)],
        )
        self.assertIsNone(guard.evaluate("bb", bb_combat, np.array([5.0, 0.5]), orig_action=0).event)
        for kind, other_verb, rsn in (
            (int(S.Kind.MAP), int(S.Verb.TRAVEL), "map"),
            (int(S.Kind.REST), int(S.Verb.PROCEED), "rest"),
        ):
            f_bb = _make_mock_frame(
                kind=kind,
                actions=[(int(S.Verb.DISCARD_POTION), 0), (other_verb, 0)],
                relics=[bb_id],
                potion_slots=3,
                potions=[(int(S.ItemZone.OWNED), 0, 10)],
            )
            dec_bb = guard.evaluate("bb", f_bb, np.array([5.0, 0.5]), orig_action=0)
            self.assertEqual((dec_bb.event, dec_bb.reason, dec_bb.chosen), ("pointless_potion_discard", rsn, 1))

        # 2. DELICATE_FROND: exempt outside COMBAT (MAP / REST), blocked in COMBAT
        df_id = rel_idx["DELICATE_FROND"]
        df_combat = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 40, 0)],
            relics=[df_id],
            potion_slots=3,
            potions=[(int(S.ItemZone.OWNED), 0, 10)],
        )
        dec_dfc = guard.evaluate("df", df_combat, np.array([5.0, 0.5]), orig_action=0)
        self.assertEqual((dec_dfc.event, dec_dfc.reason, dec_dfc.chosen), ("pointless_potion_discard", "combat", 1))
        for kind, other_verb in ((int(S.Kind.MAP), int(S.Verb.TRAVEL)), (int(S.Kind.REST), int(S.Verb.PROCEED))):
            f_df = _make_mock_frame(
                kind=kind,
                actions=[(int(S.Verb.DISCARD_POTION), 0), (other_verb, 0)],
                relics=[df_id],
                potion_slots=3,
                potions=[(int(S.ItemZone.OWNED), 0, 10)],
            )
            self.assertIsNone(guard.evaluate("df", f_df, np.array([5.0, 0.5]), orig_action=0).event)

        # 3. PETRIFIED_TOAD: exempt outside COMBAT ONLY when belt is FULL (owned >= slots)
        pt_id = rel_idx["PETRIFIED_TOAD"]
        pt_not_full = _make_mock_frame(
            kind=int(S.Kind.REST),
            actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.PROCEED), 0)],
            relics=[pt_id],
            potion_slots=3,
            potions=[(int(S.ItemZone.OWNED), 0, 10)],
        )
        dec_ptnf = guard.evaluate("pt", pt_not_full, np.array([5.0, 0.5]), orig_action=0)
        self.assertEqual((dec_ptnf.event, dec_ptnf.reason, dec_ptnf.chosen), ("pointless_potion_discard", "rest", 1))
        pt_full = _make_mock_frame(
            kind=int(S.Kind.REST),
            actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.PROCEED), 0)],
            relics=[pt_id],
            potion_slots=2,
            potions=[(int(S.ItemZone.OWNED), 0, 10), (int(S.ItemZone.OWNED), 1, 11)],
        )
        self.assertIsNone(guard.evaluate("pt", pt_full, np.array([5.0, 0.5]), orig_action=0).event)
        pt_combat_full = _make_mock_frame(
            kind=int(S.Kind.COMBAT),
            actions=[(int(S.Verb.DISCARD_POTION), 0), (int(S.Verb.END_TURN), 0)],
            creatures=[(0, 1, 60, 0), (-1, 1, 40, 0)],
            relics=[pt_id],
            potion_slots=2,
            potions=[(int(S.ItemZone.OWNED), 0, 10), (int(S.ItemZone.OWNED), 1, 11)],
        )
        dec_ptc = guard.evaluate("pt", pt_combat_full, np.array([5.0, 0.5]), orig_action=0)
        self.assertEqual((dec_ptc.event, dec_ptc.reason, dec_ptc.chosen), ("pointless_potion_discard", "combat", 1))

        # 4. TINY_MAILBOX: REMOVED from REST exemption -> blocked on BOTH REST and MAP
        tm_id = rel_idx["TINY_MAILBOX"]
        for kind, other_verb, rsn in (
            (int(S.Kind.REST), int(S.Verb.PROCEED), "rest"),
            (int(S.Kind.MAP), int(S.Verb.TRAVEL), "map"),
        ):
            f_tm = _make_mock_frame(
                kind=kind,
                actions=[(int(S.Verb.DISCARD_POTION), 0), (other_verb, 0)],
                relics=[tm_id],
                potion_slots=3,
                potions=[(int(S.ItemZone.OWNED), 0, 10)],
            )
            dec_tm = guard.evaluate("tm", f_tm, np.array([5.0, 0.5]), orig_action=0)
            self.assertEqual((dec_tm.event, dec_tm.reason, dec_tm.chosen), ("pointless_potion_discard", rsn, 1))

        # 5. ENTROPIC_BREW exemption: discarding another potion before lone usable EntropicBrew is allowed,
        #    discarding the lone EntropicBrew itself is still blocked.
        eb_id = pot_idx["ENTROPIC_BREW"]
        foul_id = pot_idx["FOUL_POTION"]
        eb_frame = _make_mock_frame(
            kind=int(S.Kind.REST),
            actions=[
                (int(S.Verb.PROCEED), 0),
                (int(S.Verb.DISCARD_POTION), 0),  # FOUL_POTION
                (int(S.Verb.DISCARD_POTION), 1),  # ENTROPIC_BREW
                (int(S.Verb.USE_POTION), 1),      # usable ENTROPIC_BREW
            ],
            potion_slots=3,
            potions=[
                (int(S.ItemZone.OWNED), 0, foul_id),
                (int(S.ItemZone.OWNED), 1, eb_id),
            ],
        )
        dec_foul = guard.evaluate("eb", eb_frame, np.array([0.0, 5.0, -1.0, 1.0]), orig_action=1)
        self.assertIsNone(dec_foul.event)
        self.assertEqual(dec_foul.chosen, 1)

        dec_eb_self = guard.evaluate("eb", eb_frame, np.array([0.0, -1.0, 5.0, 1.0]), orig_action=2)
        self.assertEqual(dec_eb_self.event, "pointless_potion_discard")
        self.assertEqual(dec_eb_self.chosen, 3)

    def test_reward_deck_invalidation_and_relic_before_card_order(self) -> None:
        guard = UXGuard(self.vocab, S)
        card_idx = self.vocab["card"].index
        rel_idx = self.vocab["relic"].index
        skip_alt_id = next(iter(guard.alt_skip_ids))

        # Part A: REWARD_RELIC_BEFORE_CARD_RELICS (normal + WAX variant + SpecialCard)
        for rname, wax in (("TOXIC_EGG", False), ("FRESNEL_LENS", True)):
            rid = rel_idx[rname]
            rflags = int(S.RelicFlag.WAX) if wax else 0
            rew_egg = _make_mock_frame(
                kind=int(S.Kind.REWARD),
                floor=11,
                actions=[
                    (int(S.Verb.CHOOSE_OPTION), 0),  # SpecialCardReward
                    (int(S.Verb.CHOOSE_OPTION), 1),  # Target Relic
                    (int(S.Verb.PROCEED), 0),
                ],
                options=[
                    (int(S.OptionKind.REWARD_ITEM), 0, guard.reward_special_card_id, 0, -1, -1),
                    (int(S.OptionKind.REWARD_ITEM), 1, guard.reward_relic_id, 0, int(S.Table.RELICS), 0),
                ],
                relic_rows=[(int(S.ItemZone.OFFER), 0, rid, rflags)],
            )
            dec = guard.evaluate("egg", rew_egg, np.array([6.0, 2.0, 0.5]), orig_action=0)
            self.assertEqual(dec.event, "reward_relic_order")
            self.assertEqual(dec.chosen, 1)
            self.assertIn(0, dec.extra_banned)
            self.assertEqual(dec.reason, f"{rname}_WAX" if wax else rname)

        # Part B: Per-RewardsSet skipped CardReward + deck-change invalidation + Verb.SKIP
        base_deck = [(int(S.Zone.DECK), card_idx["STRIKE_SILENT"]), (int(S.Zone.DECK), card_idx["DEFEND_SILENT"])]
        rew0 = _make_mock_frame(
            kind=int(S.Kind.REWARD),
            floor=12,
            actions=[
                (int(S.Verb.CHOOSE_OPTION), 0),
                (int(S.Verb.CHOOSE_OPTION), 1),
                (int(S.Verb.PROCEED), 0),
            ],
            options=[
                (int(S.OptionKind.REWARD_ITEM), 0, guard.reward_card_id),
                (int(S.OptionKind.REWARD_ITEM), 1, guard.reward_card_id),
            ],
            cards=base_deck,
        )
        cr_skip_verb = _make_mock_frame(
            kind=int(S.Kind.CARD_REWARD),
            floor=12,
            actions=[(int(S.Verb.PICK_OFFER_CARD), 0), (int(S.Verb.SKIP), 0)],
            cards=base_deck + [(int(S.Zone.OFFER), card_idx["BLADE_DANCE"])],
            options=[(int(S.OptionKind.CARD_REWARD_ALT), 0, skip_alt_id)],
        )
        guard.observe_action("dk", rew0, 0)           # open pos=0
        guard.observe_action("dk", cr_skip_verb, 1)   # decline via Verb.SKIP
        # Deck unchanged -> reopen pos=0 blocked
        dec_blk = guard.evaluate("dk", rew0, np.array([5.0, 1.0, 0.0]), orig_action=0)
        self.assertEqual((dec_blk.event, dec_blk.chosen), ("reward_reopen", 1))
        # Deck changes (added ACCURACY) -> pos=0 unblocked once without preinfer_fn
        rew_after_deck = _make_mock_frame(
            kind=int(S.Kind.REWARD),
            floor=12,
            actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.PROCEED), 0)],
            options=[(int(S.OptionKind.REWARD_ITEM), 0, guard.reward_card_id)],
            cards=base_deck + [(int(S.Zone.DECK), card_idx["ACCURACY"])],
        )
        dec_allow = guard.evaluate("dk", rew_after_deck, np.array([5.0, 0.0]), orig_action=0)
        self.assertIsNone(dec_allow.event)
        self.assertEqual(dec_allow.chosen, 0)

        # Stats breakdown sum always matches
        sd = guard.stats.as_dict()
        self.assertEqual(sum(sd["potion_breakdown"].values()), sd["potion_discards_blocked"])


class TestSpireHardening(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        cls.removal = load_rule(cls.vocab, _REPO_DIR / "vocab" / "removal-ratings.json")

    def test_removal_rule_unk_status_and_modded_character(self) -> None:
        card_idx = self.vocab["card"].index
        burn_id = card_idx["BURN"]       # Status card (unrated -> rating == -1)
        asc_curse = card_idx["ASCENDERS_BANE"]  # Curse
        strike_s = card_idx["STRIKE_SILENT"]

        # 1. Offered <UNK> (1), <PAD> (0), Status (BURN), out-of-bounds id (999999), and STRIKE_SILENT
        raw = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=0,
            kind=int(S.Kind.CARD_SELECT),
            kind_sub=int(S.CardSelectSub.DECK_REMOVAL),
            in_combat=False,
            sel_count=0,
            sel_max=1,
            seats=[(0, self.vocab.id("character", "SILENT"), 0)],
            cards=[
                (int(S.Zone.CHOICE), 0, 1, 1, 0),       # <UNK>
                (int(S.Zone.CHOICE), 1, 1, 0, 0),       # <PAD>
                (int(S.Zone.CHOICE), 2, 1, burn_id, 0), # Status (rating -1)
                (int(S.Zone.CHOICE), 3, 1, 999999, 0),  # out of range
                (int(S.Zone.CHOICE), 4, 1, strike_s, 0),
            ],
            actions=[(int(S.Verb.SELECT_CARD), i, int(S.Table.CARDS)) for i in range(5)],
        )
        frame = parse_frame(raw)
        row, cls_name = self.removal.choose(frame)
        self.assertEqual((row, cls_name), (4, "strike"))

        # 2. Only <UNK> and Status offered (all rating < 0) -> falls back to rating 3 & _OTHER without crashing
        raw_unk_only = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=0,
            kind=int(S.Kind.CARD_SELECT),
            kind_sub=int(S.CardSelectSub.DECK_REMOVAL),
            in_combat=False,
            sel_count=0,
            sel_max=1,
            seats=[(0, self.vocab.id("character", "SILENT"), 0)],
            cards=[
                (int(S.Zone.CHOICE), 0, 1, 1, 0),
                (int(S.Zone.CHOICE), 1, 1, burn_id, 0),
            ],
            actions=[(int(S.Verb.SELECT_CARD), 0, int(S.Table.CARDS)), (int(S.Verb.SELECT_CARD), 1, int(S.Table.CARDS))],
        )
        row2, cls2 = self.removal.choose(parse_frame(raw_unk_only))
        self.assertEqual((row2, cls2), (0, "other"))

        # 3. Modded / <UNK> / out-of-range character id -> falls back to base (Curse > other, no Strike tier!)
        for bad_char_id in (1, 9999):
            raw_mod = _pack_obs_frame(
                vocab_hash=self.vocab.hash,
                catalog_hash=0,
                kind=int(S.Kind.CARD_SELECT),
                kind_sub=int(S.CardSelectSub.DECK_REMOVAL),
                in_combat=False,
                sel_count=0,
                sel_max=1,
                seats=[(0, bad_char_id, 0)],
                cards=[
                    (int(S.Zone.CHOICE), 0, 1, strike_s, 0),
                    (int(S.Zone.CHOICE), 1, 1, asc_curse, 0),
                ],
                actions=[(int(S.Verb.SELECT_CARD), 0, int(S.Table.CARDS)), (int(S.Verb.SELECT_CARD), 1, int(S.Table.CARDS))],
            )
            r_m, c_m = self.removal.choose(parse_frame(raw_mod))
            self.assertEqual((r_m, c_m), (1, "curse"))

    def test_cycle_architect_oob_and_observe_exception_safety(self) -> None:
        cyc = CycleBan(self.vocab, removal=self.removal, mode="mask")
        raw = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=0,
            kind=int(S.Kind.EVENT),
            in_combat=False,
            event_id=999999,  # out-of-range event id
            options=[(int(S.OptionKind.EVENT_OPTION), 0, 999999)],
            actions=[(int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS))],
        )
        frame = parse_frame(raw)
        self.assertFalse(cyc._advances_architect_dialogue(frame, 0))

        # If removal.choose raises inside observe(), cyc.observed MUST remain None!
        tok = Tokenizer(self.vocab, TokenizerConfig(cycle_ban=True))
        raw_rem = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=0,
            kind=int(S.Kind.CARD_SELECT),
            kind_sub=int(S.CardSelectSub.DECK_REMOVAL),
            in_combat=False,
            sel_count=0,
            sel_max=1,
            seats=[(0, self.vocab.id("character", "SILENT"), 0)],
            cards=[(int(S.Zone.CHOICE), 0, 1, 2, 0)],
            actions=[(int(S.Verb.SELECT_CARD), 0, int(S.Table.CARDS))],
        )
        f_rem = parse_frame(raw_rem)
        sample = tok.encode(f_rem)
        with mock.patch.object(self.removal, "choose", side_effect=RuntimeError("boom")):
            with self.assertRaises(RuntimeError):
                cyc.observe(f_rem, sample)
        self.assertIsNone(cyc.observed)

    def test_tokenize_resolve_upper_bound_and_negative_upgrade(self) -> None:
        off = np.array([0, 100, 300], dtype=np.int64)
        rows = np.array([0, 50, 80], dtype=np.int64)
        res = _resolve(off, rows, np.array([1, 1, 1, 9]), np.array([5, 50, 999, 5]))
        # id=5 valid -> 105; id=50 == r -> 0 (not 150!); id=999 -> 0; disc=9 OOB -> 0
        self.assertEqual(res.tolist(), [105, 0, 0, 0])

        vocab = Vocab(make_synthetic_vocab())
        tok = Tokenizer(vocab, TokenizerConfig())
        # Negative upgrade (-3) must clamp to 0 (same static slot as upgrade=0), not alias prev card!
        raw_neg = _pack_obs_frame(
            vocab_hash=vocab.hash,
            catalog_hash=0,
            cards=[(int(S.Zone.HAND), 0, 1, 5, -3), (int(S.Zone.HAND), 1, 1, 5, 0)],
            actions=[(int(S.Verb.END_TURN), 0)],
        )
        s = tok.encode(parse_frame(raw_neg))
        card_rows = np.flatnonzero(s.types == int(Ent.CARD))
        self.assertEqual(len(card_rows), 2)
        ds = tok._d_card[0]
        self.assertEqual(int(s.raw[card_rows[0], ds]), int(s.raw[card_rows[1], ds]))


class TestInferAndServerResilience(unittest.TestCase):
    def test_character_detection_natural_sort_and_cached_metadata(self) -> None:
        self.assertEqual(infer_character_from_ckpt_name(Path("defect_steps350k.pt")), "DEFECT")
        self.assertIsNone(infer_character_from_ckpt_name(Path("custom_steps350k.pt")))
        self.assertEqual(infer_character_from_ckpt_name(Path("ironclad_s49_v2.pt")), "IRONCLAD")
        self.assertEqual(infer_character_from_ckpt_name(Path("s49_ema.pt")), "IRONCLAD")
        self.assertEqual(infer_character_from_ckpt_name(Path("fool_s44_v1.pt")), "FOOL")
        self.assertEqual(infer_character_from_ckpt_name(Path("s44_ema.pt")), "FOOL")
        self.assertEqual(infer_character_from_ckpt_name(Path("silent_s35_v2.pt")), "SILENT")

        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            for fname in ("silent_v2.pt", "silent_v10.pt", "ironclad_s49_v3.pt", "ironclad_s49_v12.pt", "opaque.pt"):
                (d / fname).write_bytes(b"placeholder")
            discovered = discover_character_ckpts(d)
            self.assertEqual(discovered["SILENT"].name, "silent_v10.pt")
            self.assertEqual(discovered["IRONCLAD"].name, "ironclad_s49_v12.pt")
            self.assertIsNone(infer_character_from_ckpt_name(d / "opaque.pt"))

            cache_ckpt_character(d / "opaque.pt", "FOOL")
            self.assertEqual(infer_character_from_ckpt_name(d / "opaque.pt"), "FOOL")
            discovered2 = discover_character_ckpts(d)
            self.assertEqual(discovered2["FOOL"].name, "opaque.pt")

    def test_hot_add_corrupt_auto_switch_and_startup_fallback(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            silent_p = d / "silent_v1.pt"
            _save_synthetic_ckpt(silent_p, version=10)
            vocab = Vocab(make_synthetic_vocab())
            ch = Catalog(make_synthetic_catalog(vocab, seed=1), vocab).hash
            char_entries = vocab["character"].entries
            # Find actual character names present in synthetic vocab (e.g. SILENT / IRONCLAD / DEFECT)
            iron_cid = vocab["character"].index.get("IRONCLAD")
            def_cid = vocab["character"].index.get("DEFECT")
            sil_cid = vocab["character"].index.get("SILENT")
            self.assertIsNotNone(iron_cid)
            self.assertIsNotNone(def_cid)
            self.assertIsNotNone(sil_cid)

            # Start with ONLY silent_v1.pt -> allow_auto_switch=True watches models_dir
            engine = AdvisorEngine(
                silent_p,
                device="cpu",
                weights="ema",
                rules_mode="mask",
                models_dir=d,
                allow_auto_switch=True,
            )
            self.assertTrue(engine.allow_auto_switch)
            self.assertEqual(engine.model.ckpt_path.name, "silent_v1.pt")

            # Hot-add ironclad_s49_v1.pt AFTER startup!
            iron_p = d / "ironclad_s49_v1.pt"
            _save_synthetic_ckpt(iron_p, version=20)
            f_iron = _pack_obs_frame(
                vocab_hash=vocab.hash,
                catalog_hash=ch,
                episode_id=1,
                step_id=0,
                seats=[(0, int(iron_cid), 0)],
            )
            r_iron = engine.infer(req_id=1, game="hot-1", frame_bytes=f_iron)
            self.assertTrue(r_iron["ok"])
            self.assertEqual(r_iron["model"], "ironclad_s49_v1")
            self.assertEqual(r_iron["version"], 20)

            # Hot-add CORRUPT defect_v1.pt -> auto-switch must fail gracefully, blacklist it, and keep ironclad!
            bad_def = d / "defect_v1.pt"
            bad_def.write_bytes(b"not a valid torch checkpoint at all")
            f_def = _pack_obs_frame(
                vocab_hash=vocab.hash,
                catalog_hash=ch,
                episode_id=2,
                step_id=0,
                seats=[(0, int(def_cid), 0)],
            )
            r_def = engine.infer(req_id=2, game="hot-2", frame_bytes=f_def)
            self.assertTrue(r_def["ok"])
            self.assertEqual(r_def["model"], "ironclad_s49_v1")
            self.assertIn(bad_def.resolve(), engine._failed_ckpts)

            # Out-of-range cid on valid vocab_hash must not crash auto-switch
            f_oob_cid = _pack_obs_frame(
                vocab_hash=vocab.hash,
                catalog_hash=ch,
                episode_id=3,
                step_id=0,
                seats=[(0, len(char_entries) + 99, 0)],
            )
            r_oob = engine.infer(req_id=3, game="hot-3", frame_bytes=f_oob_cid)
            self.assertTrue(r_oob["ok"])

            # Non-mapping torch.load payload rejected cleanly
            bad_list = d / "list_ckpt.pt"
            torch.save([1, 2, 3], bad_list)
            with self.assertRaises(ValueError):
                load_model(bad_list, device=torch.device("cpu"))

            # Startup corrupt-only dir returns exit code 4 (LOAD_FAILED)
            with tempfile.TemporaryDirectory() as bad_dir:
                (Path(bad_dir) / "silent_v2.pt").write_bytes(b"corrupt")
                rc = advisor_server.main(["--models-dir", bad_dir, "--device", "cpu", "--port", "0"])
                self.assertEqual(rc, 4)

            # Startup fallback: corrupt silent_v2.pt + valid silent_v1.pt -> skips v2 and loads v1!
            with tempfile.TemporaryDirectory() as mix_dir:
                md = Path(mix_dir)
                _save_synthetic_ckpt(md / "silent_v1.pt", version=11)
                (md / "silent_v2.pt").write_bytes(b"corrupt newer checkpoint")
                loaded_names: list[str] = []

                class _AbortAfterLoad(RuntimeError):
                    pass

                def _capture_bind(addr, eng):
                    loaded_names.append(eng.model.ckpt_path.name)
                    raise OSError("stop test after verifying fallback load")

                with mock.patch.object(advisor_server, "AdvisorTCPServer", side_effect=_capture_bind):
                    rc_mix = advisor_server.main(["--models-dir", mix_dir, "--device", "cpu", "--port", "0"])
                self.assertEqual(rc_mix, 3)
                self.assertEqual(loaded_names, ["silent_v1.pt"])

    def test_mid_infer_exception_recovery_and_nan_sanitization(self) -> None:
        engine = _build_tiny_engine(ux_guard=True)
        m = engine.model
        vh = m.vocab.hash
        ch = m.catalog.hash if m.catalog is not None else 0

        f0 = _pack_obs_frame(
            vocab_hash=vh,
            catalog_hash=ch,
            episode_id=1,
            step_id=0,
            kind=int(S.Kind.EVENT),
            in_combat=False,
            actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.CHOOSE_OPTION), 1)],
        )
        # Force mid-infer failure AFTER hist.observe / cyc.observe
        orig_forward = m.net.forward
        with mock.patch.object(m.net, "forward", side_effect=RuntimeError("transient forward error")):
            with self.assertRaises(RuntimeError):
                engine.infer(req_id=1, game="recov", frame_bytes=f0, peek=False)

        # CycleBan must NOT be bricked (observed is None), so next infer succeeds cleanly!
        st = engine.games["recov"]
        self.assertIsNotNone(st.cycle)
        self.assertIsNone(st.cycle.observed)
        r_ok = engine.infer(req_id=2, game="recov", frame_bytes=f0, peek=False)
        self.assertTrue(r_ok["ok"])

        # NaN sanitization: non-finite scalar outputs & banned-row raw logit must still produce strict JSON!
        def _nan_forward(batch):
            res = orig_forward(batch)
            res["pwin_logit"] = torch.tensor([float("nan")])
            res["value"] = torch.tensor([float("inf")])
            res["floors_pred"] = torch.tensor([float("-inf")])
            res["hp_pred"] = torch.tensor([float("nan")])
            # Also inject NaN on row 1 (which will be banned on step 1) in raw_score_box
            raw_t = m.raw_score_box[0].clone()
            raw_t.view(1, -1)[0, 1] = float("nan")
            m.raw_score_box[0] = raw_t
            return res

        # Trigger CycleBan on row 1 first
        f1 = _pack_obs_frame(
            vocab_hash=vh,
            catalog_hash=ch,
            episode_id=1,
            step_id=1,
            kind=int(S.Kind.EVENT),
            in_combat=False,
            actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.CHOOSE_OPTION), 1)],
        )
        with mock.patch.object(m.net, "forward", side_effect=_nan_forward):
            r_nan = engine.infer(req_id=3, game="recov", frame_bytes=f1, prev_action=1, peek=False)
        self.assertTrue(r_nan["ok"])
        self.assertTrue(math.isfinite(r_nan["pwin"]))
        self.assertTrue(math.isfinite(r_nan["value"]))
        self.assertTrue(math.isfinite(r_nan["floors_pred"]))
        self.assertTrue(math.isfinite(r_nan["entropy"]))
        self.assertTrue(math.isfinite(r_nan["entropy_norm"]))
        # Strict JSON serialization (allow_nan=False) must succeed!
        encoded = encode_response(r_nan)
        self.assertIsInstance(encoded, bytes)

    def test_gpu_auto_fallback_and_non_latching_localization(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "silent_v1.pt"
            _save_synthetic_ckpt(p, version=7, tactical_mech=True)

            # 1. Verify SPIREHOST_LOCALIZATION is NOT permanently latched across load_model
            prev_env = os.environ.pop("SPIREHOST_LOCALIZATION", None)
            try:
                load_model(p, device=torch.device("cpu"), weights="ema", rules_mode="mask")
                self.assertNotIn("SPIREHOST_LOCALIZATION", os.environ)
            finally:
                if prev_env is not None:
                    os.environ["SPIREHOST_LOCALIZATION"] = prev_env

            # 2. Verify device="auto" GPU load/warmup failure retries cleanly on CPU
            real_load = infer_mod.load_model
            calls: list[str] = []

            def _fake_load(ckpt, *, device, **kw):
                calls.append(device.type)
                if device.type != "cpu":
                    raise RuntimeError("simulated CUDA kernel error")
                return real_load(ckpt, device=device, **kw)

            with mock.patch.object(infer_mod, "resolve_device", return_value=torch.device("cuda")), \
                 mock.patch.object(infer_mod, "load_model", side_effect=_fake_load):
                eng = AdvisorEngine(p, device="auto", weights="ema", rules_mode="mask")
            self.assertEqual(calls, ["cuda", "cpu"])
            self.assertEqual(eng.device.type, "cpu")

    def test_s49_structured_refs_6939_and_dynamic_reset_flags_mismatch(self) -> None:
        # Build full S49 model: forecast + calc + route_summary + known_draw_positions + structured_obs => 6939!
        s49_model = _build_tiny_loaded_model(
            name="ironclad_s49_test",
            version=49,
            forecast=True,
            calc=True,
            route_summary=True,
            known_draw_positions=True,
            structured_obs=True,
        )
        self.assertEqual(s49_model.reset_flags, 6939)
        self.assertEqual(s49_model.expected_n_tables, 21)

        s49_engine = AdvisorEngine.from_loaded_model(s49_model, ux_guard=True)
        hello = s49_engine.hello()
        self.assertEqual(hello["model"]["tokenizer"]["reset_flags"], 6939)
        self.assertTrue(hello["model"]["tokenizer"]["structured_obs"])
        self.assertTrue(hello["model"]["tokenizer"]["known_draw_positions"])

        vh = s49_model.vocab.hash
        ch = s49_model.catalog.hash if s49_model.catalog is not None else 0

        # 21-table S49 frame WITH Table 20 STRUCT_REF rows + known draw-pile position (pos=0, count=1)
        f_6939 = _pack_obs_frame(
            vocab_hash=vh,
            catalog_hash=ch,
            episode_id=10,
            step_id=0,
            kind=int(S.Kind.COMBAT),
            in_combat=True,
            seats=[(0, 2, 2)],
            cards=[
                (int(S.Zone.DRAW), 0, 1, 2, 0),   # known top of draw pile
                (int(S.Zone.DRAW), -1, 1, 3, 0),  # unknown remainder
            ],
            relics=[(int(S.ItemZone.OWNED), 0, 2, 0)],
            map_nodes=1,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=True,
            struct_refs=[
                (int(S.Table.RELICS), 0, int(S.StructRefRole.RELIC_STORED_CARD), 2, 1, 0, 1),
            ],
        )
        parsed = parse_frame(f_6939, verify_hashes=True)
        self.assertIsNotNone(parsed.struct_refs)
        self.assertEqual(parsed.struct_refs.shape, (1, 7))
        self.assertEqual(int(parsed.header[int(S.H.N_TABLES)]), 21)

        r_s49 = s49_engine.infer(req_id=101, game="s49-g", frame_bytes=f_6939)
        self.assertTrue(r_s49["ok"], r_s49)
        self.assertEqual(r_s49["reset_flags"], 6939)

        # Sending a 20-table legacy 795 frame to a 6939 model returns reset_flags_mismatch with reset_flags=6939!
        f_795 = _pack_obs_frame(
            vocab_hash=vh,
            catalog_hash=ch,
            episode_id=10,
            step_id=1,
            kind=int(S.Kind.COMBAT),
            in_combat=True,
            seats=[(0, 2, 2)],
            map_nodes=1,
            actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=False,
        )
        r_mm1 = s49_engine.infer(req_id=102, game="s49-g", frame_bytes=f_795)
        self.assertFalse(r_mm1["ok"])
        self.assertEqual(r_mm1["error"], "reset_flags_mismatch")
        self.assertEqual(r_mm1["reset_flags"], 6939)
        self.assertEqual(r_mm1["model"]["tokenizer"]["reset_flags"], 6939)

        # Sending a 21-table 6939 frame to a legacy 795 model returns reset_flags_mismatch with reset_flags=795!
        leg_model = _build_tiny_loaded_model(
            name="silent_795_test",
            version=35,
            forecast=True,
            calc=True,
            route_summary=True,
            known_draw_positions=False,
            structured_obs=False,
        )
        self.assertEqual(leg_model.reset_flags, 795)
        self.assertEqual(leg_model.expected_n_tables, 20)
        leg_engine = AdvisorEngine.from_loaded_model(leg_model, ux_guard=True)
        r_mm2 = leg_engine.infer(req_id=103, game="leg-g", frame_bytes=f_6939)
        self.assertFalse(r_mm2["ok"])
        self.assertEqual(r_mm2["error"], "reset_flags_mismatch")
        self.assertEqual(r_mm2["reset_flags"], 795)
        self.assertEqual(r_mm2["model"]["tokenizer"]["reset_flags"], 795)

        # Auto-switch across 795 <-> 6939 checkpoints triggers reset_flags_mismatch cleanly and then infers!
        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            p_795 = d / "silent_s35_v1.pt"
            p_6939 = d / "ironclad_s49_v1.pt"
            _save_synthetic_ckpt(
                p_795, version=35, forecast=True, calc=True, route_summary=True,
                known_draw_positions=False, structured_obs=False,
            )
            _save_synthetic_ckpt(
                p_6939, version=49, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True,
            )
            eng = AdvisorEngine(p_795, device="cpu", weights="ema", rules_mode="mask", models_dir=d, allow_auto_switch=True)
            iron_cid = eng.model.vocab["character"].index["IRONCLAD"]
            f_iron_795 = _pack_obs_frame(
                vocab_hash=vh, catalog_hash=ch, episode_id=1, step_id=0,
                seats=[(0, iron_cid, 0)], map_nodes=1,
                include_forecast=True, include_calc=True, include_struct_ref=False,
            )
            r_sw = eng.infer(req_id=200, game="sw-g", frame_bytes=f_iron_795)
            self.assertFalse(r_sw["ok"])
            self.assertEqual(r_sw["error"], "reset_flags_mismatch")
            self.assertEqual(r_sw["reset_flags"], 6939)
            self.assertEqual(eng.model.ckpt_path.name, "ironclad_s49_v1.pt")

            # Re-encode with 6939 (21 tables) -> succeeds immediately!
            f_iron_6939 = _pack_obs_frame(
                vocab_hash=vh, catalog_hash=ch, episode_id=1, step_id=0,
                seats=[(0, iron_cid, 0)], map_nodes=1,
                include_forecast=True, include_calc=True, include_struct_ref=True,
            )
            r_sw_ok = eng.infer(req_id=201, game="sw-g", frame_bytes=f_iron_6939)
            self.assertTrue(r_sw_ok["ok"], r_sw_ok)
            self.assertEqual(r_sw_ok["reset_flags"], 6939)


class TestMultiplayerHistory(unittest.TestCase):
    def test_single_action_commit_and_refresh_keep_history(self) -> None:
        engine = _build_tiny_engine(ux_guard=False)
        hello = engine.hello()
        self.assertIs(hello["multiplayer_history"], True)
        self.assertIs(hello["frame_reset_flags_validation"], True)
        game = "multiplayer-history"
        model = engine.model

        def send(step: int, prev_step: int = -1, prev_action: int = -1,
                 frame_reset_flags: int | None = None) -> dict:
            frame = _pack_obs_frame(
                vocab_hash=model.vocab.hash,
                catalog_hash=model.catalog.hash,
                episode_id=5,
                step_id=step,
                actions=[(int(S.Verb.END_TURN), 0)],
            )
            return engine.handle_request({
                "op": "infer", "id": step, "game": game,
                "prev_step": prev_step, "prev_action": prev_action,
                "frame_reset_flags": frame_reset_flags,
            }, frame)

        self.assertTrue(send(1)["ok"])
        self.assertTrue(send(2, prev_step=1, prev_action=0)["ok"])
        history = engine.games[game].history
        self.assertIsNotNone(history)
        action_count = 2 + int(S.Kind.COMBAT)
        self.assertEqual(history.stats[action_count], 1)

        # Retransmission, no-input refresh, and mismatched sources must not duplicate or clear history.
        self.assertTrue(send(2, prev_step=1, prev_action=0)["ok"])
        self.assertFalse(send(3)["trackers_reset"])
        self.assertFalse(send(4, prev_step=2, prev_action=0)["trackers_reset"])
        self.assertIs(engine.games[game].history, history)
        self.assertEqual(history.stats[action_count], 1)

        # Different flag sets can produce the same table count. Reject the stale frame
        # before it changes history, and accept the same step when re-encoded correctly.
        mismatch = send(5, prev_step=4, prev_action=0, frame_reset_flags=model.reset_flags ^ (1 << 5))
        self.assertEqual(mismatch["error"], "reset_flags_mismatch")
        self.assertEqual(mismatch["reset_flags"], model.reset_flags)
        self.assertEqual(engine.games[game].history.stats[action_count], 1)
        self.assertTrue(send(5, prev_step=4, prev_action=0, frame_reset_flags=model.reset_flags)["ok"])
        self.assertEqual(engine.games[game].history.stats[action_count], 2)


class TestTCPServerProtocol(unittest.TestCase):
    def test_tcp_protocol_poison_entropy_double_down_and_double_bind(self) -> None:
        engine = _build_tiny_engine(ux_guard=True)
        m = engine.model
        vh = m.vocab.hash
        ch = m.catalog.hash if m.catalog is not None else 0

        server = AdvisorTCPServer(("127.0.0.1", 0), engine)
        host, port = server.server_address
        self.assertGreater(port, 0)
        self.assertNotEqual(port, 47800)

        # Windows SO_EXCLUSIVEADDRUSE / double-bind prevention: second bind on same port MUST raise OSError!
        with self.assertRaises(OSError):
            AdvisorTCPServer((host, port), engine)

        th = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
        th.start()

        try:
            with AdvisorClient(host, port, timeout=15.0) as client:
                # 1. hello
                hello = client.hello()
                self.assertTrue(hello["ok"])
                self.assertEqual(hello["server"], "advisor/1")
                self.assertEqual(hello["model"]["name"], "synthetic-test-model")
                self.assertEqual(hello["model"]["version"], 42)
                self.assertEqual(hello["vocab_hash"], vh)
                self.assertEqual(hello["model"]["tokenizer"]["reset_flags"], m.reset_flags)

                # 2. Combat infer + probability distribution sanity + reset_flags in reply
                f0 = _pack_obs_frame(
                    vocab_hash=vh,
                    catalog_hash=ch,
                    episode_id=1,
                    step_id=0,
                    kind=int(S.Kind.COMBAT),
                    in_combat=True,
                    floor=3,
                    actions=[
                        (int(S.Verb.PLAY_CARD), 0),
                        (int(S.Verb.PLAY_CARD), 1),
                        (int(S.Verb.END_TURN), 0),
                    ],
                    creatures=[(0, 1, 60, 0), (-1, 1, 30, 0)],
                )
                r0 = client.infer(1, "game-1", f0, prev_action=-1, peek=False)
                self.assertTrue(r0["ok"])
                self.assertEqual(r0["reset_flags"], m.reset_flags)
                self.assertIsNotNone(r0["hp_pred"])
                self.assertAlmostEqual(sum(a["prob"] for a in r0["actions"]), 1.0, places=5)
                self.assertFalse(r0["trackers_reset"])

                # 3. Duplicate (episode_id, step_id) cache
                r_dup = client.infer(2, "game-1", f0, prev_action=-1, peek=False)
                self.assertEqual(r_dup["id"], 2)
                self.assertEqual(r_dup["value"], r0["value"])
                self.assertEqual(r_dup["actions"], r0["actions"])

                # 4. Non-combat infer
                f_map = _pack_obs_frame(
                    vocab_hash=vh,
                    catalog_hash=ch,
                    episode_id=1,
                    step_id=1,
                    kind=int(S.Kind.MAP),
                    in_combat=False,
                    floor=4,
                    actions=[(int(S.Verb.TRAVEL), 0), (int(S.Verb.TRAVEL), 1)],
                    creatures=[(0, 1, 60, 0)],
                )
                r_map = client.infer(3, "game-1", f_map, prev_action=0, peek=False)
                self.assertTrue(r_map["ok"])
                self.assertIsNone(r_map["hp_pred"])

                # 5. CycleBan masking + human picking banned action resets trackers
                f_ev0 = _pack_obs_frame(
                    vocab_hash=vh,
                    catalog_hash=ch,
                    episode_id=2,
                    step_id=0,
                    kind=int(S.Kind.EVENT),
                    in_combat=False,
                    floor=5,
                    actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.CHOOSE_OPTION), 1)],
                    creatures=[(0, 1, 60, 0)],
                )
                f_ev1 = bytearray(f_ev0)
                struct.pack_into("<i", f_ev1, int(S.H.STEP_ID) * 4, 1)
                f_ev2 = bytearray(f_ev0)
                struct.pack_into("<i", f_ev2, int(S.H.STEP_ID) * 4, 2)
                rc0 = client.infer(10, "g-cyc", f_ev0)
                self.assertFalse(rc0["status"]["cycle_banned"])
                rc1 = client.infer(11, "g-cyc", bytes(f_ev1), prev_action=0)
                self.assertTrue(rc1["status"]["cycle_banned"])
                self.assertIn(0, rc1["status"]["banned_rows"])
                rc2 = client.infer(12, "g-cyc", bytes(f_ev2), prev_action=0)
                self.assertTrue(rc2["trackers_reset"])

                # 6. Error handling keeps server alive
                bad_frame = bytearray(f0)
                struct.pack_into("<i", bad_frame, int(S.H.VOCAB_HASH) * 4, 0x12345678)
                rb = client.infer(20, "g-err", bytes(bad_frame))
                self.assertFalse(rb["ok"])
                self.assertIn("VOCAB_HASH", rb["error"])
                self.assertFalse(client.call({"op": "unknown_op"})["ok"])
                self.assertFalse(client.infer(21, "g-err", b"")["ok"])
                self.assertTrue(client.hello()["ok"])

                # 7. Handler encode_response NaN safety keeps connection alive!
                with mock.patch.object(engine, "handle_request", return_value={"ok": True, "bad": float("nan")}):
                    r_bad_json = client.hello()
                    self.assertFalse(r_bad_json["ok"])
                    self.assertIn("response encode error", r_bad_json["error"])
                self.assertTrue(client.hello()["ok"])

                # 8. reset op
                self.assertTrue(client.reset("game-1")["cleared"])
                self.assertFalse(client.reset("game-1")["cleared"])

                # 9. UXGuard poison-lethal sets entropy == 0.0 and entropy_norm == 0.0 over TCP
                f_poison = _pack_obs_frame(
                    vocab_hash=vh,
                    catalog_hash=ch,
                    episode_id=3,
                    step_id=0,
                    kind=int(S.Kind.COMBAT),
                    in_combat=True,
                    floor=6,
                    actions=[(int(S.Verb.PLAY_CARD), 0), (int(S.Verb.END_TURN), 0)],
                    creatures=[(0, 1, 60, 0), (-1, 1, 10, 20)],
                )
                orig_fwd = m.net.forward

                def _force_play_card(batch):
                    out = orig_fwd(batch)
                    out["logits"] = out["logits"].clone()
                    out["logits"][0, 0] = 5.0
                    out["logits"][0, 1] = 0.0
                    raw_t = m.raw_score_box[0].clone()
                    raw_flat = raw_t.view(1, -1)
                    raw_flat[0, 0] = 5.0
                    raw_flat[0, 1] = 0.0
                    m.raw_score_box[0] = raw_t
                    return out

                with mock.patch.object(m.net, "forward", side_effect=_force_play_card):
                    rp = client.infer(30, "g-poison", f_poison, peek=True)
                self.assertTrue(rp["ok"])
                self.assertEqual(rp["ux_guard_event"], "poison_lethal")
                self.assertEqual(rp["actions"][0]["row"], 1)
                self.assertEqual(rp["actions"][0]["prob"], 1.0)
                self.assertEqual(rp["entropy"], 0.0)
                self.assertEqual(rp["entropy_norm"], 0.0)

                # 10. End-to-end infer.py extra_banned masking on Trial.DoubleDown!
                # Inject synthetic event_option_key ID 2 as unsafe_event_option_keys on engine.ux_guard
                engine.ux_guard.unsafe_event_option_keys = {2}
                f_dd = _pack_obs_frame(
                    vocab_hash=vh,
                    catalog_hash=ch,
                    episode_id=4,
                    step_id=0,
                    kind=int(S.Kind.EVENT),
                    in_combat=False,
                    floor=9,
                    options=[
                        (int(S.OptionKind.EVENT_OPTION), 0, 2),  # DOUBLE_DOWN
                        (int(S.OptionKind.EVENT_OPTION), 1, 3),  # ACCEPT
                    ],
                    actions=[(int(S.Verb.CHOOSE_OPTION), 0), (int(S.Verb.CHOOSE_OPTION), 1)],
                )
                with mock.patch.object(m.net, "forward", side_effect=_force_play_card):
                    rdd = client.infer(31, "g-dd", f_dd, peek=True)
                self.assertTrue(rdd["ok"])
                self.assertEqual(rdd["ux_guard_event"], "trial_double_down")
                self.assertEqual(rdd["actions"][0]["row"], 1)
                self.assertAlmostEqual(rdd["actions"][0]["prob"], 1.0, places=5)
                self.assertEqual(rdd["actions"][1]["row"], 0)
                self.assertEqual(rdd["actions"][1]["prob"], 0.0)
                self.assertTrue(rdd["actions"][1]["banned"])
        finally:
            server.shutdown()
            server.server_close()


class TestPublicInputsV2AndSixRoles(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        cls.catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", cls.vocab)

    def test_public_inputs_v2_15131_8987_fool_mech_random_ban_pure_python(self) -> None:
        # Pure Python runtime verification (no _native C extension required)
        self.assertIsNone(_tok_native)

        # 1. PublicInputsV2 + StructuredObs + KnownDrawPositions + Calc3 => reset_flags=16775963, expected_n_tables=27
        #    Test both Fool (fool_mech=True) and Regent (random_ban_input=True) architectures on real v0.114.0 vocab!
        for name, extra_kw in (
            ("fool_pubv2", {"fool_mech": True}),
            ("regent_pubv2", {"random_ban_input": True}),
        ):
            m = _build_tiny_loaded_model(
                name=name,
                version=100,
                forecast=True,
                calc=True,
                route_summary=True,
                known_draw_positions=True,
                structured_obs=True,
                public_inputs_v2=True,
                vocab=self.vocab,
                catalog=self.catalog,
                **extra_kw,
            )
            self.assertFalse(m.tok.native)
            self.assertEqual(m.reset_flags, 16775963)
            self.assertEqual(m.expected_n_tables, 27)
            self.assertEqual(m.allowed_n_tables, (25, 27))
            self.assertTrue(m.summary()["tokenizer"]["public_inputs_v2"])
            self.assertEqual(m.summary()["tokenizer"]["reset_flags"], 16775963)

            # Verify pubv2_rms helper reports all 8 zero-init output projections cleanly
            rms = compute_pubv2_rms(m.net.state_dict())
            self.assertEqual(tuple(rms.keys()), PUBV2_OUT_PROJECTIONS)
            self.assertTrue(all(v == 0.0 for v in rms.values()))

            eng = AdvisorEngine.from_loaded_model(m, ux_guard=True)
            card_id = self.vocab.id("card", "STRIKE_IRONCLAD")
            relic_id = self.vocab.id("relic", "BURNING_BLOOD")
            char_id = self.vocab.id("character", "FOOL" if extra_kw.get("fool_mech") else "REGENT")

            # Populated 27-table PublicInputsV2 frame (Tables 21-26 + TriggerArmed relic bit + Table 20 STRUCT_REF)
            f_15131 = _pack_obs_frame(
                vocab_hash=self.vocab.hash,
                catalog_hash=self.catalog.hash,
                episode_id=1,
                step_id=0,
                kind=int(S.Kind.COMBAT),
                in_combat=True,
                floor=6,
                seats=[(0, char_id, 2)],
                cards=[
                    (int(S.Zone.HAND), 0, 1, card_id, 0),
                    (int(S.Zone.DRAW), 0, 1, card_id, 0),
                    (int(S.Zone.DRAW), -1, 1, card_id, 0),
                ],
                creatures=[(0, 1, 60, 0), (-1, 1, 30, 0)],
                relics=[(int(S.ItemZone.OWNED), 0, relic_id, int(S.RelicFlag.TRIGGER_ARMED))],
                map_nodes=1,
                actions=[(int(S.Verb.PLAY_CARD), 0, int(S.Table.CARDS)), (int(S.Verb.END_TURN), 0)],
                include_forecast=True,
                include_calc=True,
                include_struct_ref=True,
                struct_refs=[(int(S.Table.RELICS), 0, int(S.StructRefRole.RELIC_STORED_CARD), card_id, 0, 0, 1)],
                include_public_v2=True,
                pub_v2_tables={
                    int(S.PUB_RUN_TABLE): [(1, 100, 2, 1, 3, 0, 0, 1000, 0, 200, 300, 8500)],
                    int(S.PUB_CARD_META_TABLE): [
                        (int(S.Table.RELICS), 0, int(S.PubCardMetaRole.RELIC_STORED_CARD), card_id, 0, 0, -1, 1, 6, -1, 0, 0, 1)
                    ],
                    int(S.PUB_FOE_PASSIVE_TABLE): [(1, 5, 0, 2, int(S.PubFoePassiveFlag.END_TURN_CAN_KILL))],
                    int(S.PUB_CARD_ROW_EXTRA_TABLE): [(1, 1, 0, 0, 0, int(S.PubCardRowExtraFlag.HAS_RETURNS_NEXT_TURN))],
                    int(S.PUB_MAP_NODE_ODDS_TABLE): [(0, 1000, 0, 200, 300, 8500, int(S.PubMapNodeOddsFlag.WINGED_REACHABLE))],
                    int(S.PUB_PARENT_MENU_TABLE): [
                        (int(S.Kind.SHOP), int(S.PubParentMenuItemKind.SHOP_REMOVAL), int(S.PubParentMenuVocabCat.NONE), 0, 75, 1, int(S.PubParentMenuFlag.AFFORDABLE), 0)
                    ],
                },
            )
            parsed = parse_frame(f_15131, verify_hashes=True)
            self.assertEqual(int(parsed.header[int(S.H.N_TABLES)]), 27)
            self.assertEqual(parsed.pub_run.shape, (1, 12))
            self.assertEqual(parsed.pub_card_meta.shape, (1, 13))
            self.assertEqual(parsed.pub_foe_passive.shape, (1, 5))
            self.assertEqual(parsed.pub_card_row_extra.shape, (1, 6))
            self.assertEqual(parsed.pub_map_node_odds.shape, (1, 7))
            self.assertEqual(parsed.pub_parent_menu.shape, (1, 8))

            resp = eng.infer(req_id=1, game=f"g-{name}", frame_bytes=f_15131)
            self.assertTrue(resp["ok"], resp)
            self.assertEqual(resp["reset_flags"], 16775963)
            self.assertAlmostEqual(sum(a["prob"] for a in resp["actions"]), 1.0, places=5)

            # Sending a 21-table (6939) or 20-table (795) frame triggers clean reset_flags_mismatch -> 16775963
            f_6939 = _pack_obs_frame(
                vocab_hash=self.vocab.hash,
                catalog_hash=self.catalog.hash,
                episode_id=1,
                step_id=1,
                seats=[(0, char_id, 0)],
                map_nodes=1,
                include_forecast=True,
                include_calc=True,
                include_struct_ref=True,
                include_public_v2=False,
            )
            mm = eng.infer(req_id=2, game=f"g-{name}", frame_bytes=f_6939)
            self.assertFalse(mm["ok"])
            self.assertEqual(mm["error"], "reset_flags_mismatch")
            self.assertEqual(mm["reset_flags"], 16775963)

        # 2. PublicInputsV2 WITHOUT structured_obs => reset_flags = 8987 | RESET_FLAGS_CALC3_ALL (16769819), allowed=(24, 26)
        m_8987 = _build_tiny_loaded_model(
            name="pubv2_only",
            version=89,
            forecast=True,
            calc=True,
            route_summary=True,
            known_draw_positions=False,
            structured_obs=False,
            public_inputs_v2=True,
        )
        self.assertEqual(m_8987.reset_flags, 8987 | int(S.RESET_FLAGS_CALC3_ALL))
        self.assertEqual(m_8987.expected_n_tables, 26)
        self.assertEqual(m_8987.allowed_n_tables, (24, 26))

    def test_six_roles_and_v20_filename_detection(self) -> None:
        # All 6 new A10 19M EMA release filenames
        new_six = {
            "IRONCLAD": "IRONCLAD-S49-v41954-ema.pt",
            "SILENT": "SILENT-S35v3-v133333-ema.pt",
            "DEFECT": "DEFECT-S48-v31332-ema.pt",
            "REGENT": "REGENT-S58-v8515-ema.pt",
            "NECROBINDER": "NECROBINDER-S50-v43692-ema.pt",
            "FOOL": "FOOL-S44f-v186154-ema.pt",
        }
        for char, fname in new_six.items():
            self.assertEqual(infer_character_from_ckpt_name(Path(fname)), char)

        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            for fname in new_six.values():
                (d / fname).write_bytes(b"placeholder")
            discovered = discover_character_ckpts(d)
            self.assertEqual(set(discovered.keys()), set(new_six.keys()))
            for char, fname in new_six.items():
                self.assertEqual(discovered[char].name, fname)

        # Backward compatibility with all 4 v2.0 filenames
        v20_four = {
            "IRONCLAD": "ironclad-4m-ema.pt",
            "SILENT": "silent-19m-ema.pt",
            "DEFECT": "defect-19m-ema.pt",
            "FOOL": "fool-19m-ema.pt",
        }
        for char, fname in v20_four.items():
            self.assertEqual(infer_character_from_ckpt_name(Path(fname)), char)

    def test_ux_guard_preinfer_reopen_on_pubv2_and_cycle_entropic_brew(self) -> None:
        guard = UXGuard(self.vocab, S, UXGuardConfig())
        card_idx = self.vocab["card"].index
        rkind_card = self.vocab["enum:RewardType"].index["Card"]
        alt_skip = self.vocab["card_reward_alt"].index["SKIP"]
        sil_id = self.vocab.id("character", "SILENT")

        # Build real binary 27-table PublicInputsV2 REWARD and CARD_REWARD frames
        rew0_bytes = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=self.catalog.hash,
            episode_id=5,
            step_id=10,
            kind=int(S.Kind.REWARD),
            in_combat=False,
            floor=12,
            seats=[(0, sil_id, 0)],
            cards=[(int(S.Zone.DECK), -1, 1, card_idx["STRIKE_SILENT"], 0)],
            options=[
                (int(S.OptionKind.REWARD_ITEM), 0, rkind_card),
                (int(S.OptionKind.REWARD_ITEM), 1, rkind_card),
            ],
            actions=[
                (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
                (int(S.Verb.CHOOSE_OPTION), 1, int(S.Table.OPTIONS)),
                (int(S.Verb.PROCEED), 0),
            ],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=True,
            include_public_v2=True,
            pub_v2_tables={int(S.PUB_RUN_TABLE): [(0, 75, 2, 0, 3, 0, 0, 1000, 0, 200, 300, 8500)]},
        )
        cr0_bytes = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=self.catalog.hash,
            episode_id=5,
            step_id=11,
            kind=int(S.Kind.CARD_REWARD),
            in_combat=False,
            floor=12,
            seats=[(0, sil_id, 0)],
            cards=[
                (int(S.Zone.DECK), -1, 1, card_idx["STRIKE_SILENT"], 0),
                (int(S.Zone.OFFER), 0, 1, card_idx["BLADE_DANCE"], 0),
            ],
            options=[(int(S.OptionKind.CARD_REWARD_ALT), 0, alt_skip)],
            actions=[
                (int(S.Verb.PICK_OFFER_CARD), 1, int(S.Table.CARDS)),
                (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
            ],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=True,
            include_public_v2=True,
            pub_v2_tables={int(S.PUB_RUN_TABLE): [(0, 75, 2, 0, 3, 0, 0, 1000, 0, 200, 300, 8500)]},
        )
        rew1_bytes = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=self.catalog.hash,
            episode_id=5,
            step_id=14,
            kind=int(S.Kind.REWARD),
            in_combat=False,
            floor=12,
            seats=[(0, sil_id, 0)],
            cards=[
                (int(S.Zone.DECK), -1, 1, card_idx["STRIKE_SILENT"], 0),
                (int(S.Zone.DECK), -1, 1, card_idx["ACCURACY"], 0),
            ],
            options=[(int(S.OptionKind.REWARD_ITEM), 0, rkind_card)],
            actions=[
                (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
                (int(S.Verb.PROCEED), 0),
            ],
            include_forecast=True,
            include_calc=True,
            include_struct_ref=True,
            include_public_v2=True,
            pub_v2_tables={int(S.PUB_RUN_TABLE): [(0, 75, 2, 0, 3, 0, 0, 1000, 0, 200, 300, 8500)]},
        )
        rew0 = parse_frame(rew0_bytes, verify_hashes=True)
        cr0 = parse_frame(cr0_bytes, verify_hashes=True)
        rew1 = parse_frame(rew1_bytes, verify_hashes=True)

        # Verify build_card_reward_preinfer_frame preserves 27-table PublicInputsV2 binary frames!
        pre_f = build_card_reward_preinfer_frame(rew1, cr0, S)
        self.assertIsNotNone(pre_f)
        self.assertEqual(int(pre_f.header[int(S.H.N_TABLES)]), 27)
        self.assertIsNotNone(pre_f.pub_run)

        # Skip pos=0 -> deck changes (added ACCURACY) -> preinfer says PICK -> reopens!
        guard.evaluate("e-pick", rew0, np.array([5.0, 1.0, -1.0]), observe=True)
        guard.evaluate("e-pick", cr0, np.array([-1.0, 5.0]), observe=True)
        d_blk = guard.evaluate("e-pick", rew0, np.array([5.0, 1.0, 0.0]), observe=False)
        self.assertEqual(d_blk.event, "reward_reopen")

        def _pre_wants_pick(pf, _ai):
            acts = pf.tables[int(S.Table.ACTIONS)]
            return np.array([10.0 if int(acts[i, int(S.ActionCol.VERB)]) == int(S.Verb.PICK_OFFER_CARD) else -1.0 for i in range(len(acts))])

        def _pre_wants_skip(pf, _ai):
            acts = pf.tables[int(S.Table.ACTIONS)]
            return np.array([10.0 if int(acts[i, int(S.ActionCol.VERB)]) == int(S.Verb.CHOOSE_OPTION) else -1.0 for i in range(len(acts))])

        d_open = guard.evaluate("e-pick", rew1, np.array([5.0, 0.0]), observe=False, preinfer_fn=_pre_wants_pick)
        self.assertIsNone(d_open.event)
        self.assertEqual(d_open.chosen, 0)
        self.assertEqual(guard.stats.reward_preinfer_reopens, 1)

        # Same deck change, but preinfer says still SKIP -> blocked with reason="preinfer_skip"
        guard2 = UXGuard(self.vocab, S, UXGuardConfig())
        guard2.evaluate("e-skip", rew0, np.array([5.0, 1.0, -1.0]), observe=True)
        guard2.evaluate("e-skip", cr0, np.array([-1.0, 5.0]), observe=True)
        d_skip = guard2.evaluate("e-skip", rew1, np.array([5.0, 0.0]), observe=False, preinfer_fn=_pre_wants_skip)
        self.assertEqual((d_skip.event, d_skip.reason, d_skip.chosen), ("reward_reopen", "preinfer_skip", 1))

        # CycleBan Entropic Brew exemption: discarding another potion before usable EntropicBrew is NOT dominated!
        entropic_id = self.vocab["potion"].index["ENTROPIC_BREW"]
        foul_id = self.vocab["potion"].index["FOUL_POTION"]
        eb_bytes = _pack_obs_frame(
            vocab_hash=self.vocab.hash,
            catalog_hash=self.catalog.hash,
            episode_id=6,
            step_id=0,
            kind=int(S.Kind.REST),
            in_combat=False,
            seats=[(0, sil_id, 0)],
            potion_slots=3,
            potions=[
                (int(S.ItemZone.OWNED), 0, foul_id),
                (int(S.ItemZone.OWNED), 1, entropic_id),
            ],
            actions=[
                (int(S.Verb.PROCEED), 0),
                (int(S.Verb.DISCARD_POTION), 0, int(S.Table.POTIONS)),
                (int(S.Verb.USE_POTION), 1, int(S.Table.POTIONS)),
            ],
        )
        eb_frame = parse_frame(eb_bytes, verify_hashes=True)
        self.assertFalse(is_dominated_potion_discard(eb_frame, entropic_brew_id=entropic_id))

    def test_tcp_six_roles_auto_switch_and_reset_flags_negotiation(self) -> None:
        role_specs = [
            ("SILENT", "SILENT-S35v3-v133333-ema.pt", 133333, False, False, False, False, False, 795, 20),
            ("DEFECT", "DEFECT-S48-v31332-ema.pt", 31332, True, True, False, False, False, 6939, 21),
            ("IRONCLAD", "IRONCLAD-S49-v41954-ema.pt", 41954, True, True, True, False, False, 16775963, 27),
            ("REGENT", "REGENT-S58-v8515-ema.pt", 8515, True, True, True, False, True, 16775963, 27),
            ("NECROBINDER", "NECROBINDER-S50-v43692-ema.pt", 43692, True, True, True, False, False, 16775963, 27),
            ("FOOL", "FOOL-S44f-v186154-ema.pt", 186154, True, True, True, True, False, 16775963, 27),
        ]
        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            for _ch, fname, ver, kdp, so, pv2, fm, rbi, _rf, _nt in role_specs:
                _save_synthetic_ckpt(
                    d / fname,
                    version=ver,
                    forecast=True,
                    calc=True,
                    route_summary=True,
                    known_draw_positions=kdp,
                    structured_obs=so,
                    public_inputs_v2=pv2,
                    fool_mech=fm,
                    random_ban_input=rbi,
                    vocab=self.vocab,
                    catalog=self.catalog,
                )

            first_ckpt = infer_mod.find_default_ckpt(d)
            self.assertIsNotNone(first_ckpt)
            self.assertEqual(first_ckpt.name, "SILENT-S35v3-v133333-ema.pt")

            engine = AdvisorEngine(
                first_ckpt,
                device="cpu",
                weights="ema",
                rules_mode="mask",
                vocab_dir=_REPO_DIR / "vocab",
                models_dir=d,
                allow_auto_switch=True,
            )
            server = AdvisorTCPServer(("127.0.0.1", 0), engine)
            host, port = server.server_address
            th = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
            th.start()
            try:
                with AdvisorClient(host, port, timeout=30.0) as client:
                    hello = client.hello()
                    self.assertTrue(hello["ok"])
                    self.assertEqual(hello["model"]["tokenizer"]["reset_flags"], 795)
                    self.assertEqual(len(hello["available_character_models"]), 6)

                    cur_rf = 795
                    req_id = 1
                    for ep, (ch, fname, ver, _kdp, so, pv2, _fm, _rbi, want_rf, want_nt) in enumerate(role_specs, start=1):
                        cid = self.vocab.id("character", ch)
                        # Simulate C# mod encoding with its current reset_flags
                        f_cur = _pack_obs_frame(
                            vocab_hash=self.vocab.hash,
                            catalog_hash=self.catalog.hash,
                            episode_id=ep,
                            step_id=0,
                            seats=[(0, cid, 0)],
                            map_nodes=1,
                            include_forecast=True,
                            include_calc=True,
                            include_struct_ref=(cur_rf in (6939, 16775963, 33553179)),
                            include_public_v2=(cur_rf in (16775963, 33553179)),
                        )
                        r = client.infer(req_id, f"tcp-{ch}", f_cur)
                        req_id += 1
                        if cur_rf != want_rf:
                            self.assertFalse(r["ok"])
                            self.assertEqual(r["error"], "reset_flags_mismatch")
                            self.assertEqual(r["reset_flags"], want_rf)
                            cur_rf = int(r["reset_flags"])
                            # Mod re-encodes with negotiated reset_flags
                            f_new = _pack_obs_frame(
                                vocab_hash=self.vocab.hash,
                                catalog_hash=self.catalog.hash,
                                episode_id=ep,
                                step_id=0,
                                seats=[(0, cid, 0)],
                                map_nodes=1,
                                include_forecast=True,
                                include_calc=True,
                                include_struct_ref=so,
                                include_public_v2=pv2,
                            )
                            self.assertEqual(int(parse_frame(f_new).header[int(S.H.N_TABLES)]), want_nt)
                            r = client.infer(req_id, f"tcp-{ch}", f_new)
                            req_id += 1
                        self.assertTrue(r["ok"], r)
                        self.assertEqual(r["model"], Path(fname).stem)
                        self.assertEqual(r["version"], ver)
                        self.assertEqual(r["reset_flags"], want_rf)
            finally:
                server.shutdown()
                server.server_close()


class TestSixRoleMechAndCalc4(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        cls.catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", cls.vocab)

    def test_crystal_mech_and_class_deck_mech_end_to_end(self) -> None:
        # 1. ModelConfig to_dict / from_dict round-trip and default omission
        base_mc = ModelConfig(d_model=32, n_heads=2, n_layers=1, d_ff=64, d_id=16, d_cond=16, d_static=32)
        self.assertNotIn("crystal_mech", base_mc.to_dict())
        self.assertNotIn("class_deck_mech", base_mc.to_dict())
        ext_mc = ModelConfig(
            d_model=32, n_heads=2, n_layers=1, d_ff=64, d_id=16, d_cond=16, d_static=32,
            structured_obs=True, public_inputs_v2=True, fool_mech=True,
            crystal_mech=True, class_deck_mech=True,
        )
        d = ext_mc.to_dict()
        self.assertTrue(d["crystal_mech"])
        self.assertTrue(d["class_deck_mech"])
        self.assertEqual(ModelConfig.from_dict(d), ext_mc)

        # 2. Step-0 exact 0.0 parity when zero-init crystal_mech + class_deck_mech are added
        m_old = _build_tiny_loaded_model(
            name="base_pubv2", version=1, forecast=True, calc=True, route_summary=True,
            known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
            fool_mech=True, vocab=self.vocab, catalog=self.catalog,
        )
        m_new = _build_tiny_loaded_model(
            name="full_mech_test", version=1, forecast=True, calc=True, route_summary=True,
            known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
            fool_mech=True, crystal_mech=True, class_deck_mech=True,
            vocab=self.vocab, catalog=self.catalog,
        )
        sd = dict(m_new.net.state_dict())
        for k, v in m_old.net.state_dict().items():
            sd[k] = v.clone()
        m_new.net.load_state_dict(sd, strict=True)

        sil_id = self.vocab.id("character", "SILENT")
        big_tool = self.vocab.id("enum:CrystalSphereToolType", "Big")
        small_tool = self.vocab.id("enum:CrystalSphereToolType", "Small")
        curse_item = self.vocab.id("enum:CrystalSphereItemType", "Curse")
        cells = []
        for y in range(3, 6):
            for x in range(3, 6):
                if (x, y) == (4, 4):
                    cells.append((x, y, 0, curse_item, 0, 1))  # revealed Curse
                elif (x, y) == (5, 4):
                    cells.append((x, y, 0, 2, 1, 2))           # revealed Good
                else:
                    cells.append((x, y, 1, -1, -1, -1))        # hidden
        f_crystal = _pack_obs_frame(
            vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
            episode_id=20, step_id=0, kind=int(S.Kind.CRYSTAL), in_combat=False,
            seats=[(0, sil_id, 0)], cells=cells, crystal_divinations=3,
            actions=[
                (int(S.Verb.CRYSTAL_CLICK), 0, int(S.Table.CELLS), big_tool),
                (int(S.Verb.CRYSTAL_CLICK), 1, int(S.Table.CELLS), small_tool),
            ],
            include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
        )
        rt_id = self.vocab.id("event", "RELIC_TRADER")
        rid_a = self.vocab.id("relic", "ANCHOR")
        rid_b = self.vocab.id("relic", "VAJRA")
        r_lo, r_hi = sorted((rid_a, rid_b))
        def _rt_frame(owned_rid: int, ep: int) -> bytes:
            return _pack_obs_frame(
                vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                episode_id=ep, step_id=0, kind=int(S.Kind.EVENT), in_combat=False,
                event_id=rt_id, seats=[(0, sil_id, 0)],
                relics=[(int(S.ItemZone.OWNED), 0, owned_rid, 0)],
                options=[
                    (int(S.OptionKind.EVENT_OPTION), 0, 2, 0, -1, -1, 0, 2),
                    (int(S.OptionKind.EVENT_OPTION), 1, 3, 0, -1, -1, -1, 0),
                ],
                refs=[
                    (int(S.Table.OPTIONS), 0, int(S.RefCategory.RELIC), r_lo),
                    (int(S.Table.OPTIONS), 0, int(S.RefCategory.RELIC), r_hi),
                ],
                actions=[
                    (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
                    (int(S.Verb.CHOOSE_OPTION), 1, int(S.Table.OPTIONS)),
                ],
                include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
            )
        f_rt_a = _rt_frame(rid_a, 21)
        f_rt_b = _rt_frame(rid_b, 22)

        eng_old = AdvisorEngine.from_loaded_model(m_old, ux_guard=False)
        eng_new = AdvisorEngine.from_loaded_model(m_new, ux_guard=False)
        for idx, fb in enumerate((f_crystal, f_rt_a, f_rt_b)):
            r1 = eng_old.infer(req_id=idx + 1, game=f"p0-{idx}", frame_bytes=fb)
            r2 = eng_new.infer(req_id=idx + 1, game=f"p0-{idx}", frame_bytes=fb)
            self.assertEqual([a["logit"] for a in r1["actions"]], [a["logit"] for a in r2["actions"]])

        # 3. Non-zero crystal_mech + class_deck_mech: active on CRYSTAL & breaks RELIC_TRADER symmetry,
        #    and act_score hook matches forward logits on CRYSTAL (post cm_act_delta)
        gen = torch.Generator().manual_seed(1234)
        with torch.no_grad():
            for pname, p in m_new.net.named_parameters():
                if pname.startswith(("crystal_mech.", "class_deck_mech.")):
                    p.copy_(torch.randn(p.shape, generator=gen, dtype=p.dtype) * 0.2)
        rc = eng_new.infer(req_id=10, game="tr-c", frame_bytes=f_crystal)
        self.assertTrue(rc["ok"])
        ra = eng_new.infer(req_id=11, game="tr-a", frame_bytes=f_rt_a)
        rb = eng_new.infer(req_id=12, game="tr-b", frame_bytes=f_rt_b)
        la = {a["row"]: a["logit"] for a in ra["actions"]}
        lb = {a["row"]: a["logit"] for a in rb["actions"]}
        self.assertGreater(max(abs(la[i] - lb[i]) for i in (0, 1)), 1e-4)

        # 4. Loading class_deck_mech-only checkpoint binds localization cleanly without latching env var
        with tempfile.TemporaryDirectory() as td:
            p_cdm = Path(td) / "silent_cdm.pt"
            _save_synthetic_ckpt(
                p_cdm, version=55, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
                tactical_mech=False, class_deck_mech=True, crystal_mech=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            prev_loc = os.environ.pop("SPIREHOST_LOCALIZATION", None)
            try:
                lm = load_model(p_cdm, device=torch.device("cpu"), vocab_dir=_REPO_DIR / "vocab")
                self.assertNotIn("SPIREHOST_LOCALIZATION", os.environ)
                self.assertIsNotNone(lm.net.class_deck_mech)
                self.assertGreater(float(lm.net.class_deck_mech.power_table.abs().sum()), 0.0)
            finally:
                if prev_loc is not None:
                    os.environ["SPIREHOST_LOCALIZATION"] = prev_loc

    def test_calc4_struct_ref_roles_6_7_and_hidden_stripping(self) -> None:
        self.assertEqual(int(S.ResetFlag.CALC4_TRUTH), 1 << 24)
        self.assertEqual(
            S.reset_flags_for(
                True, calc=True, map_in_combat=True, known_draw_positions=True,
                structured_obs=True, public_inputs_v2=True, calc3=True, calc4=True,
            ),
            33553179,
        )
        self.assertEqual(int(S.StructRefRole.EVENT_LOSE_RELIC), 6)
        self.assertEqual(int(S.StructRefRole.EVENT_GAIN_RELIC), 7)

        # Verify pad_sr_role_emb_state_dict expands 6-row legacy tensor -> 8 rows cleanly
        legacy_w = torch.randn(6, 16)
        padded = pad_sr_role_emb_state_dict({SR_ROLE_EMB_KEY: legacy_w})
        self.assertEqual(tuple(padded[SR_ROLE_EMB_KEY].shape), (N_SR_ROLES, 16))
        self.assertTrue(torch.equal(padded[SR_ROLE_EMB_KEY][:6], legacy_w))
        self.assertTrue(torch.equal(padded[SR_ROLE_EMB_KEY][6:], torch.zeros(2, 16)))

        # Verify slim Calc4 ckpt (extra['actor_reset_flags'] = 33553179 | HIDDEN) AND config.actor fallback
        with tempfile.TemporaryDirectory() as td:
            p_slim = Path(td) / "ironclad_calc4_slim.pt"
            _save_synthetic_ckpt(
                p_slim, version=90, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
                crystal_mech=True, class_deck_mech=True,
                actor_reset_flags=33553179 | int(S.ResetFlag.HIDDEN),
                vocab=self.vocab, catalog=self.catalog,
            )
            eng_c4 = AdvisorEngine(p_slim, device="cpu", vocab_dir=_REPO_DIR / "vocab", ux_guard=False)
            self.assertEqual(eng_c4.model.reset_flags, 33553179)
            self.assertEqual(eng_c4.hello()["model"]["tokenizer"]["reset_flags"], 33553179)

            p_cfg_fb = Path(td) / "ironclad_calc4_cfg.pt"
            _save_synthetic_ckpt(
                p_cfg_fb, version=91, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
                cfg_actor_reset_flags=33553179 | int(S.ResetFlag.HIDDEN),
                vocab=self.vocab, catalog=self.catalog,
            )
            eng_fb = AdvisorEngine(p_cfg_fb, device="cpu", vocab_dir=_REPO_DIR / "vocab", ux_guard=False)
            self.assertEqual(eng_fb.model.reset_flags, 33553179)

            # Verify StructRefRole.EVENT_LOSE_RELIC (6) & EVENT_GAIN_RELIC (7) drive logits when non-zero
            with torch.no_grad():
                gen = torch.Generator().manual_seed(42)
                for n, p in eng_c4.model.net.named_parameters():
                    if n.startswith("structured_obs.sr_"):
                        p.copy_(torch.randn(p.shape, generator=gen, dtype=p.dtype) * 0.5)
                eng_c4.model.net.ids.weight.mul_(5.0)

            sil_id = self.vocab.id("character", "SILENT")
            rid_a = self.vocab.id("relic", "ANCHOR")
            rid_b = self.vocab.id("relic", "VAJRA")
            def _c4_event(lose_rid: int, gain_rid: int, ep: int) -> bytes:
                return _pack_obs_frame(
                    vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                    episode_id=ep, step_id=0, kind=int(S.Kind.EVENT), in_combat=False,
                    seats=[(0, sil_id, 0)],
                    options=[
                        (int(S.OptionKind.EVENT_OPTION), 0, 2),
                        (int(S.OptionKind.EVENT_OPTION), 1, 3),
                    ],
                    actions=[
                        (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
                        (int(S.Verb.CHOOSE_OPTION), 1, int(S.Table.OPTIONS)),
                    ],
                    include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
                    struct_refs=[
                        (int(S.Table.OPTIONS), 0, int(S.StructRefRole.EVENT_LOSE_RELIC), lose_rid, 0, 0, 1),
                        (int(S.Table.OPTIONS), 0, int(S.StructRefRole.EVENT_GAIN_RELIC), gain_rid, 0, 0, 1),
                    ],
                )
            ra = eng_c4.infer(req_id=1, game="c4-a", frame_bytes=_c4_event(rid_a, rid_b, 30))
            rb = eng_c4.infer(req_id=2, game="c4-b", frame_bytes=_c4_event(rid_b, rid_a, 31))
            self.assertTrue(ra["ok"] and rb["ok"])
            self.assertEqual(ra["reset_flags"], 33553179)
            la = {a["row"]: a["logit"] for a in ra["actions"]}
            lb = {a["row"]: a["logit"] for a in rb["actions"]}
            self.assertGreater(max(abs(la[i] - lb[i]) for i in (0, 1)), 1e-4)

    def test_allowed_n_tables_25_and_27_vs_stale_20_21(self) -> None:
        m = _build_tiny_loaded_model(
            name="pubv2_ntab", version=10, forecast=True, calc=True, route_summary=True,
            known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
            crystal_mech=True, class_deck_mech=True, vocab=self.vocab, catalog=self.catalog,
        )
        self.assertEqual(m.allowed_n_tables, (25, 27))
        eng = AdvisorEngine.from_loaded_model(m, ux_guard=False)
        sil_id = self.vocab.id("character", "SILENT")

        # Both 27-table (r2) and 25-table (r1) PubV2 frames succeed
        for ntab, inc_r2, ep in ((27, True, 40), (25, False, 41)):
            fb = _pack_obs_frame(
                vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                episode_id=ep, step_id=0, seats=[(0, sil_id, 0)], map_nodes=1,
                include_forecast=True, include_calc=True, include_struct_ref=True,
                include_public_v2=True, include_pub_v2_r2=inc_r2,
            )
            self.assertEqual(int(parse_frame(fb, verify_hashes=True).header[int(S.H.N_TABLES)]), ntab)
            r = eng.infer(req_id=ep, game=f"ntab-{ntab}", frame_bytes=fb)
            self.assertTrue(r["ok"], r)

        # Stale 20-table (795) and 21-table (6939) frames STILL trigger reset_flags_mismatch!
        for ntab, inc_sr, ep in ((20, False, 42), (21, True, 43)):
            fb = _pack_obs_frame(
                vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                episode_id=ep, step_id=0, seats=[(0, sil_id, 0)], map_nodes=1,
                include_forecast=True, include_calc=True, include_struct_ref=inc_sr,
                include_public_v2=False,
            )
            self.assertEqual(int(parse_frame(fb, verify_hashes=True).header[int(S.H.N_TABLES)]), ntab)
            r = eng.infer(req_id=ep, game=f"stale-{ntab}", frame_bytes=fb)
            self.assertFalse(r["ok"])
            self.assertEqual(r["error"], "reset_flags_mismatch")
            self.assertEqual(r["reset_flags"], 16775963)

    def test_rules_mode_ckpt_inheritance_and_overrides(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            p_mask = d / "silent_mask_v1.pt"
            p_free = d / "defect_free_v1.pt"
            _save_synthetic_ckpt(
                p_mask, version=1, removal_rule=True, rules_mode="mask",
                vocab=self.vocab, catalog=self.catalog,
            )
            _save_synthetic_ckpt(
                p_free, version=2, removal_rule=True, rules_mode="free",
                vocab=self.vocab, catalog=self.catalog,
            )

            # Default rules_mode='ckpt' inherits each checkpoint's trained mode, including across auto-switch!
            eng = AdvisorEngine(
                p_mask, device="cpu", vocab_dir=_REPO_DIR / "vocab",
                models_dir=d, allow_auto_switch=True, ux_guard=False,
            )
            self.assertEqual(eng.model.requested_rules_mode, "ckpt")
            self.assertEqual(eng.model.tok.config.rules_mode, "mask")
            self.assertEqual(eng.hello()["rules_mode"], "mask")

            def_cid = self.vocab.id("character", "DEFECT")
            f_def = _pack_obs_frame(
                vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                episode_id=50, step_id=0, seats=[(0, def_cid, 0)],
            )
            r_sw = eng.infer(req_id=1, game="rm-sw", frame_bytes=f_def)
            self.assertTrue(r_sw["ok"], r_sw)
            self.assertEqual(eng.model.ckpt_path.name, "defect_free_v1.pt")
            self.assertEqual(eng.model.tok.config.rules_mode, "free")

            # Explicit CLI/API overrides still take precedence
            lm_ov_free = load_model(p_mask, device=torch.device("cpu"), rules_mode="free", vocab_dir=_REPO_DIR / "vocab")
            self.assertEqual(lm_ov_free.tok.config.rules_mode, "free")
            lm_ov_mask = load_model(p_free, device=torch.device("cpu"), rules_mode="mask", vocab_dir=_REPO_DIR / "vocab")
            self.assertEqual(lm_ov_mask.tok.config.rules_mode, "mask")

    def test_ux_guard_table26_and_gold_relic_order(self) -> None:
        guard = UXGuard(self.vocab, S)
        rel_idx = self.vocab["relic"].index
        sil_id = self.vocab.id("character", "SILENT")
        rkind_card = self.vocab["enum:RewardType"].index["Card"]
        alt_skip = self.vocab["card_reward_alt"].index["SKIP"]

        # 1. build_card_reward_preinfer_frame preserves Table 26 PUB_PARENT_MENU with valid FNV-1a
        ppm_rows = [
            (int(S.Kind.REWARD), 1, 2, 10, -1, -1, 0b1100, 0),
            (int(S.Kind.REWARD), 4, 0, 0, -1, 25, 0b1100, 1),
        ]
        rew_b = _pack_obs_frame(
            vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
            episode_id=60, step_id=1, kind=int(S.Kind.REWARD), in_combat=False,
            seats=[(0, sil_id, 0)],
            options=[(int(S.OptionKind.REWARD_ITEM), 0, rkind_card)],
            actions=[(int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)), (int(S.Verb.PROCEED), 0)],
            include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
        )
        cr_b = _pack_obs_frame(
            vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
            episode_id=60, step_id=2, kind=int(S.Kind.CARD_REWARD), in_combat=False,
            seats=[(0, sil_id, 0)],
            cards=[(int(S.Zone.OFFER), 0, 1, self.vocab.id("card", "BLADE_DANCE"), 0)],
            options=[(int(S.OptionKind.CARD_REWARD_ALT), 0, alt_skip)],
            actions=[
                (int(S.Verb.PICK_OFFER_CARD), 0, int(S.Table.CARDS)),
                (int(S.Verb.CHOOSE_OPTION), 0, int(S.Table.OPTIONS)),
            ],
            include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
            pub_v2_tables={int(S.PUB_PARENT_MENU_TABLE): ppm_rows},
        )
        rew_f = parse_frame(rew_b, verify_hashes=True)
        cr_f = parse_frame(cr_b, verify_hashes=True)
        pre_f = build_card_reward_preinfer_frame(rew_f, cr_f, S)
        self.assertIsNotNone(pre_f)
        pre_v = parse_frame(bytes(pre_f.payload), verify_hashes=True)
        self.assertIsNotNone(pre_v.pub_parent_menu)
        self.assertTrue(np.array_equal(pre_v.pub_parent_menu, cr_f.pub_parent_menu))

        # 2. BOWLER_HAT / DRAGON_FRUIT ban claiming Gold first — UNLESS player owns ECTOPLASM!
        for rname, wax in (("BOWLER_HAT", False), ("DRAGON_FRUIT", True)):
            rid = rel_idx[rname]
            rflags = int(S.RelicFlag.WAX) if wax else 0
            f_no_ecto = _make_mock_frame(
                kind=int(S.Kind.REWARD),
                floor=14,
                actions=[
                    (int(S.Verb.CHOOSE_OPTION), 0),  # Gold
                    (int(S.Verb.CHOOSE_OPTION), 1),  # Target gold relic
                    (int(S.Verb.PROCEED), 0),
                ],
                options=[
                    (int(S.OptionKind.REWARD_ITEM), 0, guard.reward_gold_id, 0, -1, -1),
                    (int(S.OptionKind.REWARD_ITEM), 1, guard.reward_relic_id, 0, int(S.Table.RELICS), 0),
                ],
                relic_rows=[(int(S.ItemZone.OFFER), 0, rid, rflags)],
            )
            dec = guard.evaluate("gold", f_no_ecto, np.array([6.0, 2.0, 0.5]), orig_action=0)
            self.assertEqual(dec.event, "reward_relic_order")
            self.assertEqual(dec.chosen, 1)
            self.assertEqual(dec.reason, f"{rname}_WAX" if wax else rname)

            f_with_ecto = _make_mock_frame(
                kind=int(S.Kind.REWARD),
                floor=14,
                actions=[
                    (int(S.Verb.CHOOSE_OPTION), 0),  # Gold
                    (int(S.Verb.CHOOSE_OPTION), 1),  # Target gold relic
                    (int(S.Verb.PROCEED), 0),
                ],
                options=[
                    (int(S.OptionKind.REWARD_ITEM), 0, guard.reward_gold_id, 0, -1, -1),
                    (int(S.OptionKind.REWARD_ITEM), 1, guard.reward_relic_id, 0, int(S.Table.RELICS), 0),
                ],
                relic_rows=[
                    (int(S.ItemZone.OFFER), 0, rid, rflags),
                    (int(S.ItemZone.OWNED), 0, rel_idx["ECTOPLASM"], 0),
                ],
            )
            dec_e = guard.evaluate("gold", f_with_ecto, np.array([6.0, 2.0, 0.5]), orig_action=0)
            self.assertIsNone(dec_e.event)
            self.assertEqual(dec_e.chosen, 0)

    def test_modded_oob_ids_safety_across_mech_and_calc4(self) -> None:
        m = _build_tiny_loaded_model(
            name="oob_full", version=100, forecast=True, calc=True, route_summary=True,
            known_draw_positions=True, structured_obs=True, public_inputs_v2=True,
            fool_mech=True, crystal_mech=True, class_deck_mech=True,
            ckpt_reset_flags=33553179, vocab=self.vocab, catalog=self.catalog,
        )
        eng = AdvisorEngine.from_loaded_model(m, ux_guard=True)

        # Modded/out-of-vocab IDs across cards, relics, powers, struct_refs (roles 6/7 & OOB 99), and CRYSTAL cells
        f_combat_oob = _pack_obs_frame(
            vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
            episode_id=70, step_id=0, kind=int(S.Kind.COMBAT), in_combat=True,
            seats=[(0, 999999, 2)],
            cards=[
                (int(S.Zone.HAND), 0, 1, 999999, -2),
                (int(S.Zone.DECK), -1, 2, 999999, 0),
            ],
            creatures=[(0, 1, 60, 0), (-1, 1, 30, 0)],
            powers=[(0, 999999, 5), (1, 999999, 2)],
            relics=[(int(S.ItemZone.OWNED), 0, 999999, int(S.RelicFlag.TRIGGER_ARMED))],
            map_nodes=1,
            actions=[(int(S.Verb.PLAY_CARD), 0, int(S.Table.CARDS)), (int(S.Verb.END_TURN), 0)],
            include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
            struct_refs=[
                (int(S.Table.RELICS), 0, int(S.StructRefRole.EVENT_LOSE_RELIC), 999999, 0, 0, 1),
                (int(S.Table.RELICS), 0, int(S.StructRefRole.EVENT_GAIN_RELIC), 999999, 0, 0, 1),
                (int(S.Table.RELICS), 0, 99, 999999, 0, 0, 1),
            ],
        )
        r1 = eng.infer(req_id=1, game="oob-1", frame_bytes=f_combat_oob)
        self.assertTrue(r1["ok"], r1)
        self.assertAlmostEqual(sum(a["prob"] for a in r1["actions"]), 1.0, places=5)
        self.assertTrue(all(math.isfinite(a["logit"]) for a in r1["actions"]))

        f_crystal_oob = _pack_obs_frame(
            vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
            episode_id=71, step_id=0, kind=int(S.Kind.CRYSTAL), in_combat=False,
            seats=[(0, 999999, 0)],
            cells=[(-5, 99, 0, 999999, 1, 0), (4, 4, 1, 999999, -1, -1)],
            actions=[(int(S.Verb.CRYSTAL_CLICK), 0, int(S.Table.CELLS), 999999)],
            include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
        )
        r2 = eng.infer(req_id=2, game="oob-2", frame_bytes=f_crystal_oob)
        self.assertTrue(r2["ok"], r2)
        self.assertAlmostEqual(sum(a["prob"] for a in r2["actions"]), 1.0, places=5)

        # Peek snapshot uses CycleBan.fork cleanly even mid-session
        r3 = eng.infer(req_id=3, game="oob-1", frame_bytes=f_combat_oob, peek=True)
        self.assertTrue(r3["ok"], r3)

    def test_relic_trader_bbcode_and_sr_role_zero_init(self) -> None:
        from spire.class_deck_mech import parse_relic_trader_desc
        from spire.structured_obs import SR_ROLE_EMB_KEY, zero_init_calc4_sr_roles_state_dict

        self.assertEqual(int(S.G.SEL_ENCHANT_ID), 60)
        # BBCode [gold]...[/gold] highlight tags must NOT falsely set col 21 (economy/gold).
        v_non_gold = parse_relic_trader_desc(
            "TEST_SHIELD",
            {"rarity": "Common", "pool": "Shared", "text": "Whenever you play a [gold]Skill[/gold], gain 2 Block."},
        )
        self.assertEqual(float(v_non_gold[21]), 0.0)
        self.assertEqual(float(v_non_gold[19]), 1.0)
        # Actual gold text still triggers col 21.
        v_gold = parse_relic_trader_desc(
            "TEST_GOLD",
            {"rarity": "Common", "pool": "Shared", "text": "Gain 50 [gold]Gold[/gold]."},
        )
        self.assertEqual(float(v_gold[21]), 1.0)
        # Negative draw ("draw 1 fewer card") must NOT falsely set col 17 (draw relic).
        v_neg_draw = parse_relic_trader_desc(
            "BIG_MUSHROOM",
            {"rarity": "Event", "pool": "Event", "text": "Draw 2 fewer cards on turn 1."},
        )
        self.assertEqual(float(v_neg_draw[17]), 0.0)
        # zero_init_calc4_sr_roles_state_dict zeroes rows 6..7 while preserving rows 0..5.
        sd = {SR_ROLE_EMB_KEY: torch.ones((8, 16), dtype=torch.float32)}
        sd0 = zero_init_calc4_sr_roles_state_dict(sd)
        self.assertEqual(float(sd0[SR_ROLE_EMB_KEY][:6].min()), 1.0)
        self.assertEqual(float(sd0[SR_ROLE_EMB_KEY][6:8].abs().max()), 0.0)
        self.assertEqual(float(sd[SR_ROLE_EMB_KEY][6:8].min()), 1.0)  # original untouched


class TestManualSelectAndMismatch(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        cls.catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", cls.vocab)

    def test_renamed_chinese_series_and_zip_metadata_probe(self) -> None:
        # Series codes & Chinese filenames resolve cleanly without reading tensors
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S48-v31332-ema.pt"), probe_file=False), "DEFECT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S49-v41954-ema.pt"), probe_file=False), "IRONCLAD")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S50-v43692-ema.pt"), probe_file=False), "NECROBINDER")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S58-v8515-ema.pt"), probe_file=False), "REGENT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S44f-v186154-ema.pt"), probe_file=False), "FOOL")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("S35v3-v133333-ema.pt"), probe_file=False), "SILENT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("故障机器人.pt"), probe_file=False), "DEFECT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("铁甲战士.pt"), probe_file=False), "IRONCLAD")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("静默猎手.pt"), probe_file=False), "SILENT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("储君.pt"), probe_file=False), "REGENT")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("亡灵契约师.pt"), probe_file=False), "NECROBINDER")
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("愚者.pt"), probe_file=False), "FOOL")
        # Explicit name takes precedence over series code
        self.assertEqual(infer_mod.infer_character_from_ckpt_name(Path("IRONCLAD-S50-exp.pt"), probe_file=False), "IRONCLAD")

        # Opaque renamed .pt files (1.pt, 2.pt, 3.pt) recovered via fast zip data.pkl probe
        with tempfile.TemporaryDirectory() as td:
            d = Path(td)
            p1 = d / "1.pt"
            _save_synthetic_ckpt(
                p1, version=11, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            ck1 = torch.load(p1, map_location="cpu", weights_only=True)
            ck1["extra"]["run"] = "S48-lr15e5-from-h24-v01140"
            torch.save(ck1, p1)

            p2 = d / "2.pt"
            _save_synthetic_ckpt(
                p2, version=22, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True, public_inputs_v2=True, fool_mech=True,
                vocab=self.vocab, catalog=self.catalog,
            )

            p3 = d / "3.pt"
            _save_synthetic_ckpt(
                p3, version=33, forecast=True, calc=True, route_summary=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            ck3 = torch.load(p3, map_location="cpu", weights_only=True)
            ck3["extra"]["characters"] = ["REGENT"]
            torch.save(ck3, p3)

            self.assertEqual(infer_mod.probe_character_from_ckpt_file(p1), "DEFECT")
            self.assertEqual(infer_mod.probe_character_from_ckpt_file(p2), "FOOL")
            self.assertEqual(infer_mod.probe_character_from_ckpt_file(p3), "REGENT")
            discovered = infer_mod.discover_character_ckpts(d)
            self.assertEqual(discovered.get("DEFECT"), p1.resolve())
            self.assertEqual(discovered.get("FOOL"), p2.resolve())
            self.assertEqual(discovered.get("REGENT"), p3.resolve())

    def test_multi_dir_manual_select_mismatch_and_auto_recovery_tcp(self) -> None:
        with tempfile.TemporaryDirectory() as td1, tempfile.TemporaryDirectory() as td2:
            d1, d2 = Path(td1), Path(td2)
            # Split weights across TWO directories (simulating %LOCALAPPDATA%\SpireAdvisor\models + mods\SpireAdvisor\models)
            p_silent = d1 / "SILENT-S35v3-v133333-ema.pt"
            p_defect = d2 / "DEFECT-S48-v31332-ema.pt"
            p_regent = d2 / "REGENT-S58-v8515-ema.pt"
            _save_synthetic_ckpt(
                p_silent, version=133333, forecast=True, calc=True, route_summary=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            _save_synthetic_ckpt(
                p_defect, version=31332, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            _save_synthetic_ckpt(
                p_regent, version=8515, forecast=True, calc=True, route_summary=True,
                known_draw_positions=True, structured_obs=True, public_inputs_v2=True, random_ban_input=True,
                vocab=self.vocab, catalog=self.catalog,
            )

            engine = AdvisorEngine(
                p_silent,
                device="cpu",
                weights="ema",
                rules_mode="mask",
                vocab_dir=_REPO_DIR / "vocab",
                models_dir=d1,
                extra_models_dirs=(d2,),
                allow_auto_switch=True,
            )
            server = AdvisorTCPServer(("127.0.0.1", 0), engine)
            host, port = server.server_address
            th = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
            th.start()
            try:
                with AdvisorClient(host, port, timeout=30.0) as client:
                    hello = client.hello()
                    self.assertTrue(hello["ok"])
                    self.assertEqual(hello["selection_mode"], "auto")
                    self.assertEqual(hello["selected_model"], "auto")
                    self.assertEqual(hello["model_character"], "SILENT")
                    avail_files = {e["file"] for e in hello["available_models"]}
                    self.assertEqual(
                        avail_files,
                        {"SILENT-S35v3-v133333-ema.pt", "DEFECT-S48-v31332-ema.pt", "REGENT-S58-v8515-ema.pt"},
                    )

                    # 1. list_models discovers checkpoints from BOTH primary + extra dirs
                    lm = client.list_models(refresh=True)
                    self.assertTrue(lm["ok"])
                    self.assertEqual(len(lm["available_models"]), 3)

                    # 2. Manually pin DEFECT model (rf=6939) over TCP
                    sel_def = client.select_model("DEFECT-S48-v31332-ema.pt")
                    self.assertTrue(sel_def["ok"])
                    self.assertEqual(sel_def["op"], "select_model")
                    self.assertEqual(sel_def["selection_mode"], "manual")
                    self.assertEqual(sel_def["selected_model"], "DEFECT-S48-v31332-ema.pt")
                    self.assertEqual(sel_def["model_character"], "DEFECT")
                    self.assertEqual(sel_def["reset_flags"], 6939)

                    # 3. Playing SILENT while DEFECT is manually pinned -> NO auto-switch + character_mismatch=True
                    silent_cid = self.vocab.id("character", "SILENT")
                    f_silent_6939 = _pack_obs_frame(
                        vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                        episode_id=1, step_id=0, seats=[(0, silent_cid, 0)], map_nodes=1,
                        include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=False,
                    )
                    r_mm = client.infer(1, "g-pin", f_silent_6939)
                    self.assertTrue(r_mm["ok"], r_mm)
                    self.assertEqual(r_mm["model_file"], "DEFECT-S48-v31332-ema.pt")
                    self.assertEqual(r_mm["model_character"], "DEFECT")
                    self.assertEqual(r_mm["frame_character"], "SILENT")
                    self.assertTrue(r_mm["character_mismatch"])
                    self.assertEqual(r_mm["selection_mode"], "manual")

                    # 4. Selecting missing file returns clean error without breaking active DEFECT model
                    bad_sel = client.select_model("does-not-exist.pt")
                    self.assertFalse(bad_sel["ok"])
                    self.assertEqual(client.hello()["model_file"], "DEFECT-S48-v31332-ema.pt")

                    # 5. Switch back to Auto with current character='SILENT' -> IMMEDIATELY loads SILENT (rf=795)
                    sel_auto = client.select_model("auto", character="SILENT")
                    self.assertTrue(sel_auto["ok"])
                    self.assertEqual(sel_auto["selection_mode"], "auto")
                    self.assertEqual(sel_auto["model_file"], "SILENT-S35v3-v133333-ema.pt")
                    self.assertEqual(sel_auto["reset_flags"], 795)

                    f_silent_795 = _pack_obs_frame(
                        vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                        episode_id=1, step_id=1, seats=[(0, silent_cid, 0)], map_nodes=1,
                        include_forecast=True, include_calc=True, include_struct_ref=False, include_public_v2=False,
                    )
                    r_ok = client.infer(2, "g-pin", f_silent_795)
                    self.assertTrue(r_ok["ok"], r_ok)
                    self.assertFalse(r_ok["character_mismatch"])
                    self.assertEqual(r_ok["model_character"], "SILENT")
                    self.assertEqual(r_ok["frame_character"], "SILENT")

                    # 6. Auto-switch across extra_models_dirs to REGENT (rf=16775963)
                    regent_cid = self.vocab.id("character", "REGENT")
                    f_regent_795 = _pack_obs_frame(
                        vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                        episode_id=2, step_id=0, seats=[(0, regent_cid, 0)], map_nodes=1,
                        include_forecast=True, include_calc=True, include_struct_ref=False, include_public_v2=False,
                    )
                    r_reg_mm = client.infer(3, "g-reg", f_regent_795)
                    self.assertFalse(r_reg_mm["ok"])
                    self.assertEqual(r_reg_mm["error"], "reset_flags_mismatch")
                    self.assertEqual(r_reg_mm["reset_flags"], 16775963)
                    self.assertEqual(r_reg_mm["model_character"], "REGENT")
                    self.assertFalse(r_reg_mm["character_mismatch"])

                    f_regent_pubv2 = _pack_obs_frame(
                        vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                        episode_id=2, step_id=0, seats=[(0, regent_cid, 0)], map_nodes=1,
                        include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
                    )
                    r_reg_ok = client.infer(4, "g-reg", f_regent_pubv2)
                    self.assertTrue(r_reg_ok["ok"], r_reg_ok)
                    self.assertEqual(r_reg_ok["model_file"], "REGENT-S58-v8515-ema.pt")
                    self.assertFalse(r_reg_ok["character_mismatch"])

                    # 7. Missing character (IRONCLAD not in either dir) in Auto mode -> character_mismatch=True
                    iron_cid = self.vocab.id("character", "IRONCLAD")
                    f_iron = _pack_obs_frame(
                        vocab_hash=self.vocab.hash, catalog_hash=self.catalog.hash,
                        episode_id=3, step_id=0, seats=[(0, iron_cid, 0)], map_nodes=1,
                        include_forecast=True, include_calc=True, include_struct_ref=True, include_public_v2=True,
                    )
                    r_iron = client.infer(5, "g-iron", f_iron)
                    self.assertTrue(r_iron["ok"], r_iron)
                    self.assertTrue(r_iron["character_mismatch"])
                    self.assertEqual(r_iron["frame_character"], "IRONCLAD")
                    self.assertEqual(r_iron["model_character"], "REGENT")
                    self.assertEqual(r_iron["selection_mode"], "auto")

                    # 8. Corrupt character checkpoint -> auto_switch_error surfaced on infer response
                    bad_iron = d1 / "IRONCLAD-corrupt.pt"
                    bad_iron.write_bytes(b"not a valid checkpoint")
                    r_iron_bad = client.infer(6, "g-iron2", f_iron)
                    self.assertTrue(r_iron_bad["ok"], r_iron_bad)
                    self.assertTrue(r_iron_bad["character_mismatch"])
                    self.assertIsNotNone(r_iron_bad["auto_switch_error"])
                    self.assertIn("IRONCLAD-corrupt.pt", r_iron_bad["auto_switch_error"])
            finally:
                server.shutdown()
                server.server_close()

    def test_select_model_and_reload_restrict_allowed_dirs_and_no_abs_paths(self) -> None:
        with tempfile.TemporaryDirectory() as td_allowed, tempfile.TemporaryDirectory() as td_outside:
            allowed_dir = Path(td_allowed)
            outside_dir = Path(td_outside)
            p_in = allowed_dir / "SILENT-S35v3-v133333-ema.pt"
            p_out = outside_dir / "outside.pt"
            _save_synthetic_ckpt(
                p_in, version=133333, forecast=True, calc=True, route_summary=True,
                vocab=self.vocab, catalog=self.catalog,
            )
            _save_synthetic_ckpt(
                p_out, version=999, forecast=True, calc=True, route_summary=True,
                vocab=self.vocab, catalog=self.catalog,
            )

            engine = AdvisorEngine(
                p_in,
                device="cpu",
                weights="ema",
                rules_mode="mask",
                vocab_dir=_REPO_DIR / "vocab",
                models_dir=allowed_dir,
                allow_auto_switch=True,
            )
            server = AdvisorTCPServer(("127.0.0.1", 0), engine)
            host, port = server.server_address
            th = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
            th.start()
            try:
                with AdvisorClient(host, port, timeout=30.0) as client:
                    # 1. hello and list_models must NOT expose raw absolute local filesystem paths
                    hello = client.hello()
                    lm = client.list_models(refresh=True)
                    self.assertTrue(hello["ok"] and lm["ok"])
                    for resp in (hello, lm):
                        self.assertNotIn("models_dir", resp)
                        if "model" in resp and isinstance(resp["model"], dict):
                            self.assertNotIn("path", resp["model"])
                        for item in resp["available_models"]:
                            self.assertNotIn("path", item)
                            self.assertIn("id", item)
                            self.assertEqual(item["file"], "SILENT-S35v3-v133333-ema.pt")
                        blob = json.dumps(resp)
                        self.assertNotIn(str(allowed_dir.resolve()), blob)
                        self.assertNotIn(str(p_in.resolve()), blob)
                        self.assertNotIn(allowed_dir.resolve().as_posix(), blob)

                    # 2. select_model rejects outside absolute .pt path and .. traversal
                    r_abs = client.select_model(str(p_out.resolve()))
                    self.assertFalse(r_abs["ok"])
                    self.assertIn("outside allowed models directories", r_abs["error"])
                    self.assertNotIn(str(outside_dir.resolve()), r_abs["error"])

                    rel_escape = os.path.relpath(p_out.resolve(), allowed_dir.resolve())
                    r_trav = client.select_model(rel_escape)
                    self.assertFalse(r_trav["ok"])
                    self.assertIn("outside allowed models directories", r_trav["error"])

                    # 3. reload over TCP also rejects outside absolute .pt path and .. traversal
                    r_rel_abs = client.reload(str(p_out.resolve()))
                    self.assertFalse(r_rel_abs["ok"])
                    self.assertIn("outside allowed models directories", r_rel_abs["error"])

                    r_rel_trav = client.reload(rel_escape)
                    self.assertFalse(r_rel_trav["ok"])
                    self.assertIn("outside allowed models directories", r_rel_trav["error"])

                    # Active model remains intact after rejected attempts
                    self.assertEqual(client.hello()["model_file"], "SILENT-S35v3-v133333-ema.pt")
            finally:
                server.shutdown()
                server.server_close()


class TestWave3UltAndDreadV170(unittest.TestCase):
    """v1.7.0 pure-Python Wave3Ult (Calc5/Calc6/Calc6r4) + orb_control_v1 + Dread checks."""

    def test_calc5_calc6_orb_control_v1_hello_ntables_and_error_reset_flags(self) -> None:
        vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            p_c5 = Path(td) / "IRONCLAD-w3c5-v100-ema.pt"
            _save_synthetic_ckpt(
                p_c5,
                version=100,
                forecast=True,
                calc=True,
                route_summary=True,
                known_draw_positions=True,
                structured_obs=True,
                public_inputs_v2=True,
                calc5_inputs=True,
                calc6_inputs=False,
                macro_obs_v1=True,
                combat_tactical_v2=True,
                pile_forecast_v1=True,
                character="IRONCLAD",
                vocab=vocab,
                catalog=catalog,
            )
            p_c6 = Path(td) / "DEFECT-S61-dread-1207r4orb-h3-v91619-ema.pt"
            _save_synthetic_ckpt(
                p_c6,
                version=91619,
                forecast=True,
                calc=True,
                route_summary=True,
                known_draw_positions=True,
                structured_obs=True,
                public_inputs_v2=True,
                calc5_inputs=True,
                calc6_inputs=True,
                macro_obs_v1=True,
                combat_tactical_v2=True,
                pile_forecast_v1=True,
                crystal_mech_v2=True,
                orb_control_v1=True,
                character="DEFECT",
                vocab=vocab,
                catalog=catalog,
            )

            # Series character inference for new S61 / S54 / S59 / S60 series codes
            self.assertEqual(infer_character_from_ckpt_name(Path("s61-h3-v91619.pt"), probe_file=False), "DEFECT")
            self.assertEqual(infer_character_from_ckpt_name(Path("s54-h18-v58646.pt"), probe_file=False), "SILENT")
            self.assertEqual(infer_character_from_ckpt_name(Path("s59-v221552.pt"), probe_file=False), "SILENT")
            self.assertEqual(infer_character_from_ckpt_name(Path("s60-v234502.pt"), probe_file=False), "FOOL")

            # Calc5: reset_flags=67107611, N_TABLES=30
            eng5 = AdvisorEngine(p_c5, device="cpu", weights="ema", rules_mode="mask", ux_guard=True)
            self.assertEqual(eng5.model.reset_flags, 67107611)
            self.assertEqual(eng5.model.expected_n_tables, 30)
            self.assertEqual(eng5.model.allowed_n_tables, (30,))
            h5 = eng5.hello()
            self.assertEqual(h5["server_version"], "1.7.4")
            self.assertEqual(h5["reset_flags"], 67107611)
            self.assertTrue(h5["model"]["tokenizer"]["calc5_inputs"])
            self.assertFalse(h5["model"]["tokenizer"]["calc6_inputs"])
            self.assertFalse(h5["model"]["model_config"]["orb_control_v1"])

            f30 = _pack_obs_frame(
                vocab_hash=vocab.hash, catalog_hash=catalog.hash, map_nodes=3,
                include_forecast=True, include_calc=True, include_struct_ref=True,
                include_public_v2=True, include_calc5=True, include_calc6=False,
            )
            r5 = eng5.infer(req_id=1, game="g5", frame_bytes=f30)
            self.assertTrue(r5["ok"])
            self.assertEqual(r5["reset_flags"], 67107611)

            # Calc6 + orb_control_v1 over TCP: reset_flags=134216475, N_TABLES=32
            eng6 = AdvisorEngine(
                p_c6, device="cpu", weights="ema", rules_mode="mask",
                models_dir=Path(td), allow_auto_switch=False, ux_guard=True,
            )
            self.assertEqual(eng6.model.reset_flags, 134216475)
            self.assertEqual(eng6.model.expected_n_tables, 32)
            self.assertEqual(eng6.model.allowed_n_tables, (32,))

            server = AdvisorTCPServer(("127.0.0.1", 0), eng6)
            port = server.server_address[1]
            thr = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
            thr.start()
            try:
                with AdvisorClient("127.0.0.1", port, timeout=10.0) as client:
                    h6 = client.hello()
                    self.assertEqual(h6["server_version"], "1.7.4")
                    self.assertEqual(h6["reset_flags"], 134216475)
                    self.assertEqual(h6["model"]["tokenizer"]["reset_flags"], 134216475)
                    self.assertTrue(h6["model"]["tokenizer"]["calc5_inputs"])
                    self.assertTrue(h6["model"]["tokenizer"]["calc6_inputs"])
                    self.assertTrue(h6["model"]["model_config"]["orb_control_v1"])

                    # Stale 27-table frame triggers reset_flags_mismatch with reset_flags=134216475
                    f27 = _pack_obs_frame(
                        vocab_hash=vocab.hash, catalog_hash=catalog.hash, map_nodes=3,
                        include_forecast=True, include_calc=True, include_struct_ref=True,
                        include_public_v2=True,
                    )
                    rmm = client.infer(1, "g6", f27)
                    self.assertFalse(rmm["ok"])
                    self.assertEqual(rmm["error"], "reset_flags_mismatch")
                    self.assertEqual(rmm["reset_flags"], 134216475)

                    # Valid 32-table frame succeeds
                    f32 = _pack_obs_frame(
                        vocab_hash=vocab.hash, catalog_hash=catalog.hash, map_nodes=3,
                        include_forecast=True, include_calc=True, include_struct_ref=True,
                        include_public_v2=True, include_calc5=True, include_calc6=True,
                    )
                    rok = client.infer(2, "g6", f32)
                    self.assertTrue(rok["ok"])
                    self.assertEqual(rok["reset_flags"], 134216475)

                    # Non-mismatch TCP error reply also includes active reset_flags for hot-switch sync
                    rerr = client.call({"op": "unknown_op_v170"})
                    self.assertFalse(rerr["ok"])
                    self.assertEqual(rerr["reset_flags"], 134216475)
            finally:
                server.shutdown()
                server.server_close()


class TestAppleM1MpsCompatibilityV171(unittest.TestCase):
    """v1.7.1 Apple M1 (AGXMetalG13X) MPS int64-atomic avoidance & auto-fallback guards."""

    def test_no_int64_scatter_reduce_or_index_add_in_full_wave3ult_forward(self) -> None:
        from torch.utils._python_dispatch import TorchDispatchMode

        vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "DEFECT-w3ult-mps-v171-ema.pt"
            _save_synthetic_ckpt(
                p,
                version=171,
                forecast=True,
                calc=True,
                route_summary=True,
                known_draw_positions=True,
                structured_obs=True,
                public_inputs_v2=True,
                calc5_inputs=True,
                calc6_inputs=True,
                class_deck_mech=True,
                crystal_mech=True,
                crystal_mech_v2=True,
                macro_obs_v1=True,
                combat_tactical_v2=True,
                pile_forecast_v1=True,
                orb_control_v1=True,
                fool_control_v1=True,
                defect_detail_v1=True,
                ironclad_control_v1=True,
                ironclad_control_v2=True,
                silent_control_v1=True,
                silent_control_v2=True,
                regent_control_v1=True,
                regent_control_v2=True,
                necro_control_v1=True,
                necro_control_v2=True,
                character="DEFECT",
                vocab=vocab,
                catalog=catalog,
            )
            eng = AdvisorEngine(p, device="cpu", weights="ema", rules_mode="mask", ux_guard=False)
            bad_ops: list[str] = []

            class _NoInt64AtomicMode(TorchDispatchMode):
                def __torch_dispatch__(self, func, types, args=(), kwargs=None):
                    fn = str(func)
                    if ("scatter_reduce" in fn or "index_add" in fn) and args and isinstance(args[0], torch.Tensor):
                        if args[0].dtype == torch.int64:
                            bad_ops.append(f"{fn}(self={tuple(args[0].shape)}, dtype=int64)")
                    return func(*args, **(kwargs or {}))

            f32 = _pack_obs_frame(
                vocab_hash=vocab.hash,
                catalog_hash=catalog.hash,
                map_nodes=3,
                include_forecast=True,
                include_calc=True,
                include_struct_ref=True,
                include_public_v2=True,
                include_calc5=True,
                include_calc6=True,
            )
            with _NoInt64AtomicMode():
                warmup_model(eng.model)
                res = eng.infer(req_id=1, game="mps_guard", frame_bytes=f32)
                self.assertTrue(res["ok"])
                # Also exercise crystal_mech & crystal_mech_v2 fallback tool branch (_id_big_tool == -1)
                for cm_attr in ("crystal_mech", "crystal_mech_v2"):
                    cm = getattr(eng.model.net, cm_attr, None)
                    if cm is not None:
                        prev_id = cm._id_big_tool
                        cm._id_big_tool = -1
                        try:
                            warmup_model(eng.model)
                        finally:
                            cm._id_big_tool = prev_id

            self.assertEqual(bad_ops, [], f"int64 scatter_reduce/index_add breaks Apple M1 MPS: {bad_ops}")

    def test_reload_model_auto_fallback_to_cpu_on_mps_runtime_error(self) -> None:
        from unittest import mock

        vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            p1 = Path(td) / "SILENT-S35v3-v100-ema.pt"
            p2 = Path(td) / "IRONCLAD-S49-v200-ema.pt"
            _save_synthetic_ckpt(p1, version=100, character="SILENT", vocab=vocab, catalog=catalog)
            _save_synthetic_ckpt(
                p2, version=200, structured_obs=True, public_inputs_v2=True,
                character="IRONCLAD", vocab=vocab, catalog=catalog,
            )

            eng = AdvisorEngine(p1, device="cpu", weights="ema", rules_mode="mask", models_dir=Path(td))
            real_load = infer_mod.load_model
            fake_mps = torch.device("mps")
            mps_err = RuntimeError(
                'Failed to created pipeline state object, error: Error Domain=AGXMetalG13X Code=3 '
                '"Unsupported float atomic operation for given target."'
            )

            # 1) Under device_spec == "auto", switching models retries cleanly on CPU when MPS fails
            eng.device_spec = "auto"
            eng.device = fake_mps
            calls: list[str] = []

            def _fake_load(ckpt, *, device, **kw):
                calls.append(device.type)
                if device.type == "mps":
                    raise mps_err
                return real_load(ckpt, device=device, **kw)

            with mock.patch.object(infer_mod, "load_model", side_effect=_fake_load):
                resp = eng.select_model(p2.name)
            self.assertTrue(resp["ok"])
            self.assertEqual(calls, ["mps", "cpu"])
            self.assertEqual(eng.device.type, "cpu")
            self.assertEqual(eng.model.device.type, "cpu")
            self.assertEqual(eng.model.ckpt_path.resolve(), p2.resolve())

            # 2) Under explicit device_spec == "mps", switching MUST raise without silent fallback
            eng.device_spec = "mps"
            eng.device = fake_mps
            calls.clear()
            with mock.patch.object(infer_mod, "load_model", side_effect=_fake_load):
                with self.assertRaises(RuntimeError):
                    eng.select_model(p1.name)
            self.assertEqual(calls, ["mps"])

    def test_infer_runtime_auto_fallback_to_cpu_on_mps_error(self) -> None:
        vocab = Vocab.load(_REPO_DIR / "vocab" / "vocab.json")
        catalog = Catalog.load(_REPO_DIR / "vocab" / "catalog.json", vocab)
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "IRONCLAD-S49-v300-ema.pt"
            _save_synthetic_ckpt(
                p, version=300,
                forecast=True, calc=True, route_summary=True, known_draw_positions=True,
                structured_obs=True, public_inputs_v2=True,
                character="IRONCLAD", vocab=vocab, catalog=catalog,
            )
            eng = AdvisorEngine(p, device="cpu", weights="ema", rules_mode="mask", ux_guard=False)
            eng.device_spec = "auto"
            eng.device = torch.device("mps")
            eng.model.device = torch.device("mps")

            f27 = _pack_obs_frame(
                vocab_hash=vocab.hash,
                catalog_hash=catalog.hash,
                map_nodes=2,
                include_forecast=True,
                include_calc=True,
                include_struct_ref=True,
                include_public_v2=True,
            )
            orig_batch_to = infer_mod.batch_to
            seen_devs: list[str] = []

            def _fail_mps_batch_to(b, dev, non_blocking=False):
                seen_devs.append(dev.type)
                if dev.type == "mps":
                    raise RuntimeError("Simulated AGXMetalG13X runtime MPS error")
                return orig_batch_to(b, dev, non_blocking=non_blocking)

            from unittest import mock
            with mock.patch.object(infer_mod, "batch_to", side_effect=_fail_mps_batch_to):
                res = eng.infer(req_id=1, game="rt_mps", frame_bytes=f27)
            self.assertTrue(res["ok"])
            self.assertEqual(seen_devs, ["mps", "cpu"])
            self.assertEqual(eng.device.type, "cpu")
            self.assertEqual(eng.model.device.type, "cpu")


if __name__ == "__main__":
    unittest.main(verbosity=2)
