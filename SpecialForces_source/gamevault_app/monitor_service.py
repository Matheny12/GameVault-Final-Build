"""Auto-tracking state, rig/catalog sync, player/in-game stats, and live telemetry helpers."""
from concurrent.futures import ThreadPoolExecutor
import base64
import glob
import json
import os
import re
import secrets
import shutil
import socket
import sqlite3
import ssl
import struct
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime, timedelta

_MOJIBAKE_RUN_RE = re.compile(r"[^\x00-\x7F]+")
_ZERO_WIDTH_RE = re.compile(r"[\u200b\u200c\u200d\ufeff]+")
_TRADEMARK_GLYPH_RE = re.compile(
    r"[ \t]*[\u00ae\u2122\u2120]+|[ \t]*[\(\[]\s*(?:TM|R|SM|tm)\s*[\)\]]"
)
_CP1252_EXTRA_REVERSE = {
    "\u0081": 0x81,
    "\u008d": 0x8D,
    "\u008f": 0x8F,
    "\u0090": 0x90,
    "\u009d": 0x9D,
}


def _char_to_cp1252_byte(ch):
    code = ord(ch)
    if code < 128:
        return code
    if ch in _CP1252_EXTRA_REVERSE:
        return _CP1252_EXTRA_REVERSE[ch]
    try:
        b = ch.encode("cp1252")
        if len(b) == 1:
            return b[0]
    except UnicodeEncodeError:
        pass
    if 0x80 <= code <= 0xFF:
        return code
    return None


def _decode_mojibake_run(run):
    """Repair contiguous UTF-8 bytes misdecoded as cp1252/latin1 while preserving genuine Unicode."""
    segments = []
    cur_bytes = bytearray()
    cur_orig = []

    def flush_bytes():
        nonlocal cur_bytes, cur_orig
        if not cur_bytes:
            return
        raw = bytes(cur_bytes)
        n = len(raw)
        i = 0
        while i < n:
            b0 = raw[i]
            seq_len = 0
            if 0xC2 <= b0 <= 0xDF and i + 1 < n and 0x80 <= raw[i + 1] <= 0xBF:
                seq_len = 2
            elif 0xE0 <= b0 <= 0xEF and i + 2 < n and 0x80 <= raw[i + 1] <= 0xBF and 0x80 <= raw[i + 2] <= 0xBF:
                seq_len = 3
            elif 0xF0 <= b0 <= 0xF4 and i + 3 < n and all(0x80 <= raw[i + k] <= 0xBF for k in (1, 2, 3)):
                seq_len = 4
            if seq_len:
                try:
                    decoded = raw[i:i + seq_len].decode("utf-8", "strict")
                    if decoded and "\ufffd" not in decoded and not any(
                        ord(c) < 32 or (0x7F <= ord(c) <= 0x9F) for c in decoded
                    ):
                        segments.append(decoded)
                        i += seq_len
                        continue
                except UnicodeDecodeError:
                    pass
            segments.append(cur_orig[i])
            i += 1
        cur_bytes = bytearray()
        cur_orig = []

    for ch in run:
        b = _char_to_cp1252_byte(ch)
        if b is None:
            flush_bytes()
            segments.append(ch)
        else:
            cur_bytes.append(b)
            cur_orig.append(ch)
    flush_bytes()
    return "".join(segments)


def fix_mojibake(text):
    """Repair single- or double-encoded UTF-8-as-Windows-1252/Latin-1 strings."""
    if text is None:
        return ""
    s = str(text)
    if not s or all(ord(c) < 128 for c in s):
        return s
    for _ in range(3):
        updated = _MOJIBAKE_RUN_RE.sub(lambda m: _decode_mojibake_run(m.group(0)), s)
        if updated == s:
            break
        s = updated
    return s


def clean_game_title(raw, default=""):
    """Normalize a game title: repair mojibake, strip trademark clutter, and collapse whitespace."""
    if raw is None:
        return default
    s = fix_mojibake(raw)
    s = _ZERO_WIDTH_RE.sub("", s).replace("\u00a0", " ")
    s = _TRADEMARK_GLYPH_RE.sub("", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s or default


def _clean_specs(specs):
    if not isinstance(specs, dict):
        return specs
    out = dict(specs)
    for k in ("rig_name", "cpu_model", "gpu_model", "driver_version"):
        if out.get(k):
            out[k] = re.sub(r"\s+", " ", _ZERO_WIDTH_RE.sub("", fix_mojibake(out[k])).replace("\u00a0", " ")).strip()
    return out


def clean_game_item(item):
    if not isinstance(item, dict):
        return None
    title = clean_game_title(item.get("title"))[:150]
    if not title:
        return None
    out = dict(item)
    out["title"] = title
    if out.get("storefront"):
        out["storefront"] = re.sub(r"\s+", " ", fix_mojibake(out["storefront"])).strip()[:50] or "Direct"
    if out.get("developer"):
        out["developer"] = re.sub(r"\s+", " ", fix_mojibake(out["developer"])).strip()[:100]
    if out.get("genre"):
        out["genre"] = re.sub(r"\s+", " ", fix_mojibake(out["genre"])).strip()[:40]
    return out


def clean_game_list(games):
    cleaned = []
    seen = set()
    for it in games or []:
        c = clean_game_item(it)
        if not c:
            continue
        k = f"{c['title'].lower()}|{(c.get('storefront') or '').lower()}"
        if k in seen:
            continue
        seen.add(k)
        cleaned.append(c)
    return cleaned


def clean_active_session(sess):
    if not isinstance(sess, dict):
        return sess
    out = dict(sess)
    game = out.get("game")
    if isinstance(game, dict):
        cgame = clean_game_item({**game, "title": game.get("title") or out.get("process_name") or "Unknown Game"})
        if cgame:
            out["game"] = cgame
    if out.get("player_name"):
        out["player_name"] = fix_mojibake(out["player_name"]).strip()[:100]
    return out


def _sanitize_monitor_state(state):
    if not isinstance(state, dict):
        return state
    if state.get("pc_specs"):
        state["pc_specs"] = _clean_specs(state["pc_specs"])
    if isinstance(state.get("installed_games"), list):
        state["installed_games"] = clean_game_list(state["installed_games"])
    if isinstance(state.get("active_session"), dict):
        state["active_session"] = clean_active_session(state["active_session"])
    if isinstance(state.get("last_saved_session"), dict):
        lss = dict(state["last_saved_session"])
        if lss.get("title"):
            lss["title"] = clean_game_title(lss["title"], default="Unknown Game")[:150]
        if lss.get("player_name"):
            lss["player_name"] = fix_mojibake(lss["player_name"]).strip()[:100]
        state["last_saved_session"] = lss
    if isinstance(state.get("player_identities"), list):
        pids = []
        for p in state["player_identities"]:
            if isinstance(p, dict):
                cp = dict(p)
                if cp.get("player_name"):
                    cp["player_name"] = fix_mojibake(cp["player_name"]).strip()[:100]
                pids.append(cp)
        state["player_identities"] = pids
    rigs_live = state.get("rigs_live")
    if isinstance(rigs_live, dict):
        for rkey, rval in list(rigs_live.items()):
            if not isinstance(rval, dict):
                continue
            rv = dict(rval)
            if rv.get("pc_specs"):
                rv["pc_specs"] = _clean_specs(rv["pc_specs"])
            if isinstance(rv.get("installed_games"), list):
                rv["installed_games"] = clean_game_list(rv["installed_games"])
            if isinstance(rv.get("active_session"), dict):
                rv["active_session"] = clean_active_session(rv["active_session"])
            rigs_live[rkey] = rv
    return state


STATE_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "monitor_state.json")
USER_STATE_OFFSET = 10000
_LOCK = threading.Lock()
_DB_Q = None
_DB_TX = None
_DB_CTX = None

DEFAULT_STATE = {
    "active_user_id": None,
    "pc_specs": {},
    "readiness": {},
    "last_seen": None,
    "active_session": None,
    "installed_games": [],
    "player_identities": [],
    "custom_rules": [],
    "last_saved_session": None,
    "scan_requested_id": 0,
    "scan_completed_id": 0,
    "agent_secret": None,
    "flask_secret": None,
    "public_url": None,
}

USER_DEFAULT_STATE = {
    "user_id": None,
    "agent_token": None,
    "pc_specs": {},
    "readiness": {},
    "last_seen": None,
    "active_session": None,
    "installed_games": [],
    "player_identities": [],
    "custom_rules": [],
    "last_saved_session": None,
    "scan_requested_id": 0,
    "scan_completed_id": 0,
    "selected_rig": None,
    "rigs_live": {},
}


def configure_db(q_fn, tx_fn, has_ctx_fn=None):
    """Enable PostgreSQL-backed state storage (used on serverless hosts like Vercel)."""
    global _DB_Q, _DB_TX, _DB_CTX
    _DB_Q = q_fn
    _DB_TX = tx_fn
    _DB_CTX = has_ctx_fn


def _use_db_state():
    if not (_DB_Q and _DB_TX):
        return False
    if not (
        os.environ.get("VERCEL")
        or os.environ.get("DATABASE_URL")
        or os.environ.get("POSTGRES_URL")
        or os.environ.get("GV_STATE_BACKEND") == "db"
    ):
        return False
    return _DB_CTX() if _DB_CTX else True


def get_or_create_agent_secret():
    env_val = (os.environ.get("GV_AGENT_KEY") or "").strip()
    if env_val:
        return env_val
    val = read_state().get("agent_secret")
    if val:
        return val
    token = secrets.token_urlsafe(24)
    update_state(lambda s: s.__setitem__("agent_secret", s.get("agent_secret") or token))
    return read_state().get("agent_secret") or token


def get_or_create_flask_secret():
    env_val = (os.environ.get("GV_SECRET") or "").strip()
    if env_val:
        return env_val
    val = read_state().get("flask_secret")
    if val:
        return val
    token = secrets.token_hex(32)
    update_state(lambda s: s.__setitem__("flask_secret", s.get("flask_secret") or token))
    return read_state().get("flask_secret") or token


def set_public_url(url):
    val = (url or "").strip() or None
    update_state(lambda s: s.__setitem__("public_url", val))


def _state_id_for(user_id=None):
    return USER_STATE_OFFSET + int(user_id) if user_id is not None else 1


def _state_path_for(user_id=None):
    if user_id is None:
        return STATE_PATH
    return os.path.join(os.path.dirname(STATE_PATH), f"monitor_state_u{int(user_id)}.json")


def _default_for(user_id=None):
    if user_id is None:
        return json.loads(json.dumps(DEFAULT_STATE))
    d = json.loads(json.dumps(USER_DEFAULT_STATE))
    d["user_id"] = int(user_id)
    return d


def _load_unlocked(user_id=None):
    path = _state_path_for(user_id)
    if not os.path.exists(path):
        return _default_for(user_id)
    try:
        with open(path, "r", encoding="utf-8") as f:
            data = json.load(f)
    except (OSError, json.JSONDecodeError):
        return _default_for(user_id)
    merged = _default_for(user_id)
    merged.update(data)
    return merged


def _save_unlocked(state, user_id=None):
    path = _state_path_for(user_id)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(state, f, indent=2, default=str)
    os.replace(tmp, path)


def read_state(user_id=None):
    sid = _state_id_for(user_id)
    if _use_db_state():
        try:
            row = _DB_Q("SELECT data FROM MONITOR_STATE WHERE state_id = %s", (sid,), one=True)
            if row and isinstance(row.get("data"), dict):
                merged = _default_for(user_id)
                merged.update(row["data"])
                return _sanitize_monitor_state(merged)
            if user_id is not None:
                return _sanitize_monitor_state(_default_for(user_id))
        except Exception:
            pass
    with _LOCK:
        return _sanitize_monitor_state(_load_unlocked(user_id))


def update_state(fn, user_id=None):
    sid = _state_id_for(user_id)
    if _use_db_state():
        try:
            with _DB_TX() as cur:
                cur.execute("SELECT data FROM MONITOR_STATE WHERE state_id = %s FOR UPDATE", (sid,))
                row = cur.fetchone()
                state = _default_for(user_id)
                if row and isinstance(row.get("data"), dict):
                    state.update(row["data"])
                elif user_id is None:
                    state.update(_load_unlocked(None))
                result = fn(state)
                _sanitize_monitor_state(state)
                cur.execute(
                    """INSERT INTO MONITOR_STATE(state_id, data, updated_at)
                       VALUES (%s, %s::jsonb, CURRENT_TIMESTAMP)
                       ON CONFLICT (state_id) DO UPDATE
                       SET data = EXCLUDED.data, updated_at = CURRENT_TIMESTAMP""",
                    (sid, json.dumps(state, default=str)),
                )
            try:
                with _LOCK:
                    _save_unlocked(state, user_id)
            except OSError:
                pass
            return result
        except Exception:
            pass
    with _LOCK:
        state = _load_unlocked(user_id)
        result = fn(state)
        _sanitize_monitor_state(state)
        try:
            _save_unlocked(state, user_id)
        except OSError:
            pass
        return result


def delete_user_state(user_id):
    if user_id is None:
        return
    sid = _state_id_for(user_id)
    if _use_db_state():
        try:
            with _DB_TX() as cur:
                cur.execute("DELETE FROM MONITOR_STATE WHERE state_id = %s", (sid,))
        except Exception:
            pass
    path = _state_path_for(user_id)
    try:
        if os.path.exists(path):
            os.remove(path)
    except OSError:
        pass


def get_or_create_user_agent_token(user_id):
    if user_id is None:
        return None
    val = read_state(user_id).get("agent_token")
    if val:
        return val
    token = "gva_" + secrets.token_urlsafe(24)

    def _set(s):
        s["user_id"] = int(user_id)
        if not s.get("agent_token"):
            s["agent_token"] = token
        return s["agent_token"]

    return update_state(_set, user_id=user_id)


def rotate_user_agent_token(user_id):
    if user_id is None:
        return None
    token = "gva_" + secrets.token_urlsafe(24)

    def _set(s):
        s["user_id"] = int(user_id)
        s["agent_token"] = token
        return token

    return update_state(_set, user_id=user_id)


def resolve_agent_key(provided_key, users=None):
    """Resolve X-GV-Agent-Key (or token) to ('user', user_id) or ('global', None)."""
    key = (provided_key or "").strip()
    if not key:
        return None, None
    valid_uids = {u["user_id"] for u in users} if users is not None else None
    if _use_db_state():
        try:
            row = _DB_Q(
                "SELECT state_id, data FROM MONITOR_STATE WHERE state_id >= %s AND data->>'agent_token' = %s LIMIT 1",
                (USER_STATE_OFFSET, key),
                one=True,
            )
            if row and isinstance(row.get("data"), dict):
                tok = str(row["data"].get("agent_token") or "")
                if tok and secrets.compare_digest(tok, key):
                    uid_val = int(row["state_id"]) - USER_STATE_OFFSET
                    if valid_uids is None or uid_val in valid_uids:
                        return "user", uid_val
        except Exception:
            pass
    base_dir = os.path.dirname(STATE_PATH)
    for p in glob.glob(os.path.join(base_dir, "monitor_state_u*.json")):
        try:
            with open(p, "r", encoding="utf-8") as f:
                data = json.load(f)
            tok = str(data.get("agent_token") or "")
            if tok and secrets.compare_digest(tok, key):
                uid_val = data.get("user_id")
                if uid_val is None:
                    m = re.search(r"monitor_state_u(\d+)\.json$", p)
                    uid_val = int(m.group(1)) if m else None
                if uid_val is not None and (valid_uids is None or int(uid_val) in valid_uids):
                    return "user", int(uid_val)
        except (OSError, json.JSONDecodeError, ValueError):
            pass

    global_secret = get_or_create_agent_secret()
    if global_secret and secrets.compare_digest(str(global_secret), key):
        return "global", None
    return None, None


def _rig_last_seen_ts(entry):
    ts = (entry or {}).get("last_seen")
    if not ts:
        return 0.0
    try:
        return datetime.fromisoformat(str(ts)).timestamp()
    except ValueError:
        return 0.0


def apply_selected_rig_view(state, db_rig=None):
    """Populate top-level view fields from the selected rig (or best active rig in Auto mode)."""
    rigs_live = state.get("rigs_live")
    if not isinstance(rigs_live, dict):
        rigs_live = {}
    sel = (state.get("selected_rig") or "").strip() or None
    chosen = None
    if sel and sel in rigs_live:
        chosen = rigs_live[sel]
    elif sel and db_rig:
        state["last_seen"] = None
        state["pc_specs"] = {
            "rig_name": db_rig.get("rig_name") or sel,
            "cpu_model": db_rig.get("cpu_model") or "Unknown CPU",
            "gpu_model": db_rig.get("gpu_model") or "Unknown GPU",
            "driver_version": "offline",
            "ram_gb": db_rig.get("ram_gb") or 16,
            "resolutions": [x.strip() for x in (db_rig.get("res") or "").split(",") if x.strip()],
        }
        state["readiness"] = {}
        state["active_session"] = None
        state["installed_games"] = []
        return state
    elif not sel and rigs_live:
        playing = [rv for rv in rigs_live.values() if rv.get("active_session") and is_agent_online(rv)]
        online = [rv for rv in rigs_live.values() if is_agent_online(rv)]
        if playing:
            chosen = max(playing, key=_rig_last_seen_ts)
        elif online:
            chosen = max(online, key=_rig_last_seen_ts)
        else:
            chosen = max(rigs_live.values(), key=_rig_last_seen_ts)
    if chosen:
        state["last_seen"] = chosen.get("last_seen")
        state["pc_specs"] = chosen.get("pc_specs") or {}
        state["readiness"] = chosen.get("readiness") or {}
        state["active_session"] = chosen.get("active_session") if is_agent_online(chosen) else None
        if sel:
            state["installed_games"] = chosen.get("installed_games") or []
        else:
            by_key = {}
            for rv in rigs_live.values():
                for it in (rv.get("installed_games") or []):
                    k = f"{(it.get('title') or '').lower()}|{(it.get('storefront') or '').lower()}"
                    if it.get("title") and k not in by_key:
                        by_key[k] = it
            state["installed_games"] = list(by_key.values())
    return state


def get_active_devices(state):
    """Return live telemetry cards for every PC on this account currently playing a game."""
    rigs_live = state.get("rigs_live") if isinstance(state.get("rigs_live"), dict) else {}
    out = []
    for name, live in rigs_live.items():
        if not is_agent_online(live):
            continue
        sess = live.get("active_session")
        if not isinstance(sess, dict) or not sess:
            continue
        game = sess.get("game") or {}
        out.append({
            "rig_name": name,
            "game_title": game.get("title") or sess.get("process_name") or "Game",
            "storefront": game.get("storefront") or "PC",
            "process_name": sess.get("process_name") or "",
            "player_name": sess.get("player_name") or "",
            "live_fps": round(float(sess.get("live_fps") or 0), 1),
            "avg_fps": round(float(sess.get("avg_fps") or 0), 1),
            "live_cpu": round(float(sess.get("live_cpu") or 0), 1),
            "live_gpu": round(float(sess.get("live_gpu") or 0), 1),
            "peak_vram": int(sess.get("peak_vram") or 0),
            "elapsed_sec": round(float(sess.get("elapsed_sec") or 0), 1),
            "game_version": sess.get("game_version") or "",
            "last_seen": live.get("last_seen"),
        })
    out.sort(key=lambda x: _rig_last_seen_ts({"last_seen": x.get("last_seen")}), reverse=True)
    return out


def select_tracked_rig(user_id, rig_name=None, db_rig=None):
    """Pin Live Monitor view to a specific PC rig (or None/'auto' for automatic switching)."""
    clean = (rig_name or "").strip()
    if not clean or clean.lower() == "auto":
        clean = None

    def _upd(s):
        s["selected_rig"] = clean
        apply_selected_rig_view(s, db_rig=db_rig)
        return s

    return update_state(_upd, user_id=user_id)


def _rig_live_metrics(name, live):
    on = is_agent_online(live)
    sess = live.get("active_session") if (on and isinstance(live.get("active_session"), dict)) else None
    game = (sess or {}).get("game") or {}
    return {
        "online": on,
        "playing": bool(sess),
        "active_title": (game.get("title") or (sess or {}).get("process_name")) if sess else None,
        "live_fps": round(float((sess or {}).get("live_fps") or 0), 1) if sess else None,
        "avg_fps": round(float((sess or {}).get("avg_fps") or 0), 1) if sess else None,
        "live_cpu": round(float((sess or {}).get("live_cpu") or 0), 0) if sess else None,
        "live_gpu": round(float((sess or {}).get("live_gpu") or 0), 0) if sess else None,
        "player_name": (sess or {}).get("player_name") if sess else None,
        "last_seen": live.get("last_seen"),
    }


def build_known_rigs(state, db_rigs):
    """Merge DB RIG_PROFILE rows and live heartbeating PCs into unified PC switcher items."""
    rigs_live = state.get("rigs_live") if isinstance(state.get("rigs_live"), dict) else {}
    by_name = {}
    for r in db_rigs or []:
        name = r.get("rig_name")
        if not name:
            continue
        live = rigs_live.get(name) or {}
        metrics = _rig_live_metrics(name, live)
        by_name[name] = {
            "rig_id": r.get("rig_id"),
            "rig_name": name,
            "cpu_model": (live.get("pc_specs") or {}).get("cpu_model") or r.get("cpu_model"),
            "gpu_model": (live.get("pc_specs") or {}).get("gpu_model") or r.get("gpu_model"),
            "ram_gb": (live.get("pc_specs") or {}).get("ram_gb") or r.get("ram_gb"),
            "res": r.get("res") or ", ".join((live.get("pc_specs") or {}).get("resolutions") or []),
            "sessions": int(r.get("sessions") or 0),
            **metrics,
        }
    for name, live in rigs_live.items():
        if name not in by_name:
            sp = live.get("pc_specs") or {}
            metrics = _rig_live_metrics(name, live)
            by_name[name] = {
                "rig_id": None,
                "rig_name": name,
                "cpu_model": sp.get("cpu_model") or "Unknown CPU",
                "gpu_model": sp.get("gpu_model") or "Unknown GPU",
                "ram_gb": sp.get("ram_gb") or 16,
                "res": ", ".join(sp.get("resolutions") or []),
                "sessions": 0,
                **metrics,
            }
    return sorted(by_name.values(), key=lambda x: (not x["playing"], not x["online"], x["rig_name"].lower()))


def merge_rig_telemetry(state, rig_name, specs=None, readiness=None, installed_games=None, active_session=..., last_seen=None):
    """Update per-PC live state inside a user's monitor state while preserving multi-PC switching."""
    now_iso = last_seen or datetime.now().isoformat(timespec="seconds")
    specs = _clean_specs(specs) if specs else specs
    if installed_games is not None:
        installed_games = clean_game_list(installed_games)
    if active_session is not ... and isinstance(active_session, dict):
        active_session = clean_active_session(active_session)
    rname = (fix_mojibake(rig_name or (specs or {}).get("rig_name") or "This PC")).strip()[:60] or "This PC"
    rigs_live = state.get("rigs_live")
    if not isinstance(rigs_live, dict):
        rigs_live = {}
        state["rigs_live"] = rigs_live
    entry = dict(rigs_live.get(rname) or {"rig_name": rname})
    entry["rig_name"] = rname
    entry["last_seen"] = now_iso
    if specs:
        entry["pc_specs"] = specs
    if readiness:
        entry["readiness"] = readiness
    if installed_games is not None:
        entry["installed_games"] = installed_games
    if active_session is not ...:
        entry["active_session"] = active_session
    rigs_live[rname] = entry

    apply_selected_rig_view(state)
    if installed_games is not None:
        by_key = {}
        sel = (state.get("selected_rig") or "").strip() or None
        source_rigs = [rigs_live[sel]] if (sel and sel in rigs_live) else list(rigs_live.values())
        for rv in source_rigs:
            for it in (rv.get("installed_games") or []):
                k = f"{(it.get('title') or '').lower()}|{(it.get('storefront') or '').lower()}"
                if it.get("title") and k not in by_key:
                    by_key[k] = it
        state["installed_games"] = list(by_key.values()) if by_key else installed_games
    _sanitize_monitor_state(state)


def get_active_user_id(users):
    state = read_state()
    uid = state.get("active_user_id")
    if uid is not None and users and any(u["user_id"] == uid for u in users):
        return uid
    return None


def set_active_user_id(user_id):
    val = int(user_id) if user_id is not None else None
    update_state(lambda s: s.__setitem__("active_user_id", val))


def ensure_rig(tx, user_id, specs, allowed_resolutions):
    """Create or update the RIG_PROFILE + RIG_SUPPORTED_RES for this computer."""
    specs = _clean_specs(specs) or {}
    rig_name = (specs.get("rig_name") or "This PC").strip()[:60] or "This PC"
    cpu_model = (specs.get("cpu_model") or "Unknown CPU").strip()[:100] or "Unknown CPU"
    gpu_model = (specs.get("gpu_model") or "Unknown GPU").strip()[:100] or "Unknown GPU"
    try:
        ram_gb = max(1, min(32767, int(round(float(specs.get("ram_gb") or 16)))))
    except (TypeError, ValueError):
        ram_gb = 16
    res = [r for r in (specs.get("resolutions") or ["1080p"]) if r in allowed_resolutions]
    if not res:
        res = ["1080p"]

    with tx() as cur:
        cur.execute(
            "SELECT rig_id FROM RIG_PROFILE WHERE user_id = %s AND rig_name = %s",
            (user_id, rig_name),
        )
        row = cur.fetchone()
        if row:
            rig_id = row["rig_id"]
            cur.execute(
                """UPDATE RIG_PROFILE
                   SET cpu_model = %s, gpu_model = %s, ram_gb = %s
                   WHERE rig_id = %s""",
                (cpu_model, gpu_model, ram_gb, rig_id),
            )
        else:
            cur.execute(
                """INSERT INTO RIG_PROFILE(user_id, rig_name, cpu_model, gpu_model, ram_gb)
                   VALUES (%s, %s, %s, %s, %s) RETURNING rig_id""",
                (user_id, rig_name, cpu_model, gpu_model, ram_gb),
            )
            rig_id = cur.fetchone()["rig_id"]

        cur.execute("DELETE FROM RIG_SUPPORTED_RES WHERE rig_id = %s", (rig_id,))
        for r in res:
            cur.execute(
                "INSERT INTO RIG_SUPPORTED_RES(rig_id, resolution) VALUES (%s, %s)",
                (rig_id, r),
            )
    return rig_id


def _ensure_pc_platform(cur):
    cur.execute(
        """SELECT platform_id FROM PLATFORM
           WHERE platform_type = 'PC'
           ORDER BY (LOWER(name) = 'pc') DESC, platform_id
           LIMIT 1"""
    )
    row = cur.fetchone()
    if row:
        return row["platform_id"]
    cur.execute(
        "INSERT INTO PLATFORM(name, platform_type) VALUES ('PC', 'PC') RETURNING platform_id"
    )
    return cur.fetchone()["platform_id"]


def _ensure_developer(cur, dev_name, country=None):
    clean = re.sub(r"\s+", " ", fix_mojibake(dev_name or "Independent")).strip()[:100] or "Independent"
    cur.execute("SELECT dev_id FROM DEVELOPER WHERE LOWER(name) = LOWER(%s) LIMIT 1", (clean,))
    row = cur.fetchone()
    if row:
        return row["dev_id"]
    clean_country = re.sub(r"\s+", " ", fix_mojibake(country or "")).strip()[:60] or None
    cur.execute(
        "INSERT INTO DEVELOPER(name, country) VALUES (%s, %s) RETURNING dev_id",
        (clean, clean_country),
    )
    return cur.fetchone()["dev_id"]


def _ensure_genre(cur, genre_name):
    clean = re.sub(r"\s+", " ", fix_mojibake(genre_name or "Action")).strip()[:40] or "Action"
    cur.execute("SELECT genre_id FROM GENRE WHERE LOWER(name) = LOWER(%s) LIMIT 1", (clean,))
    row = cur.fetchone()
    if row:
        return row["genre_id"]
    cur.execute("INSERT INTO GENRE(name) VALUES (%s) RETURNING genre_id", (clean,))
    return cur.fetchone()["genre_id"]


def ensure_game_and_entry(tx, user_id, game_info, allowed_formats, mark_playing=True):
    """Find or create Catalog GAME + BASE_GAME + GAME_GENRE + USER_LIB_ENTRY on PC."""
    title = clean_game_title(game_info.get("title"), default="Unknown Game")[:150] or "Unknown Game"
    storefront = re.sub(r"\s+", " ", fix_mojibake(game_info.get("storefront") or "Direct")).strip()[:50] or "Direct"
    ownership_fmt = game_info.get("ownership_fmt")
    if ownership_fmt not in allowed_formats:
        ownership_fmt = "Digital"

    dev_name = re.sub(r"\s+", " ", fix_mojibake(game_info.get("developer") or "Unknown")).strip()[:100] or "Unknown"
    country = game_info.get("country")
    default_year = datetime.now().year
    default_hours = 20.0
    genre_name = re.sub(r"\s+", " ", fix_mojibake(game_info.get("genre") or "Action")).strip()[:40] or "Action"

    try:
        release_year = max(1970, min(2100, int(game_info.get("release_year") or default_year)))
    except (TypeError, ValueError):
        release_year = max(1970, datetime.now().year)
    try:
        est_hours = max(0.5, min(9999.0, float(game_info.get("est_hours") or default_hours)))
    except (TypeError, ValueError):
        est_hours = 20.0

    created_game = False
    created_entry = False

    with tx() as cur:
        platform_id = _ensure_pc_platform(cur)
        cur.execute("SELECT game_id FROM GAME WHERE LOWER(title) = LOWER(%s) LIMIT 1", (title,))
        grow = cur.fetchone()
        if grow:
            game_id = grow["game_id"]
        else:
            dev_id = _ensure_developer(cur, dev_name, country)
            genre_id = _ensure_genre(cur, genre_name)
            cur.execute(
                """INSERT INTO GAME(title, release_year, est_hours, dev_id, game_type)
                   VALUES (%s, %s, %s, %s, 'BASE') RETURNING game_id""",
                (title, release_year, est_hours, dev_id),
            )
            game_id = cur.fetchone()["game_id"]
            cur.execute("INSERT INTO BASE_GAME(game_id, metacritic) VALUES (%s, NULL)", (game_id,))
            cur.execute(
                "INSERT INTO GAME_GENRE(game_id, genre_id, is_primary) VALUES (%s, %s, TRUE)",
                (game_id, genre_id),
            )
            created_game = True

        cur.execute(
            """SELECT entry_id, status FROM USER_LIB_ENTRY
               WHERE user_id = %s AND game_id = %s AND platform_id = %s
                 AND LOWER(storefront) = LOWER(%s)
               LIMIT 1""",
            (user_id, game_id, platform_id, storefront),
        )
        erow = cur.fetchone()
        if not erow and storefront.lower() in ("direct", "pc", "custom"):
            # Reuse an existing PC copy when launched directly outside a specific storefront.
            cur.execute(
                """SELECT entry_id, status FROM USER_LIB_ENTRY
                   WHERE user_id = %s AND game_id = %s AND platform_id = %s
                   ORDER BY entry_id LIMIT 1""",
                (user_id, game_id, platform_id),
            )
            erow = cur.fetchone()

        if erow:
            entry_id = erow["entry_id"]
            if mark_playing and erow["status"] == "Backlog":
                cur.execute(
                    "UPDATE USER_LIB_ENTRY SET status = 'Playing' WHERE entry_id = %s",
                    (entry_id,),
                )
        else:
            status = "Playing" if mark_playing else "Backlog"
            cur.execute(
                """INSERT INTO USER_LIB_ENTRY(user_id, game_id, platform_id, ownership_fmt, storefront, status)
                   VALUES (%s, %s, %s, %s, %s, %s) RETURNING entry_id""",
                (user_id, game_id, platform_id, ownership_fmt, storefront, status),
            )
            entry_id = cur.fetchone()["entry_id"]
            created_entry = True

    return {
        "game_id": game_id,
        "entry_id": entry_id,
        "title": title,
        "created_game": created_game,
        "created_entry": created_entry,
    }


def _parse_ts(val, fallback):
    if not val:
        return fallback
    try:
        dt = datetime.fromisoformat(str(val).replace("Z", "+00:00"))
        return dt.replace(tzinfo=None)
    except ValueError:
        return fallback


def save_agent_session(tx, q, user_id, payload, allowed_resolutions, allowed_formats, allowed_presets):
    """Ensure rig + game + library entry, then insert or update PLAY_SESSION."""
    rig_specs = payload.get("rig") or read_state(user_id).get("pc_specs") or {}
    rig_id = ensure_rig(tx, user_id, rig_specs, allowed_resolutions)
    entry_info = ensure_game_and_entry(
        tx, user_id, payload.get("game") or {}, allowed_formats, mark_playing=True
    )
    entry_id = entry_info["entry_id"]

    now = datetime.now().replace(microsecond=0)
    start_time = _parse_ts(payload.get("start_time"), now - timedelta(seconds=1))
    end_time = _parse_ts(payload.get("end_time"), now)
    if end_time <= start_time:
        end_time = start_time + timedelta(seconds=1)

    def num(key, lo, hi, default=0.0):
        try:
            v = float(payload.get(key, default))
        except (TypeError, ValueError):
            v = float(default)
        return max(lo, min(hi, v))

    avg_fps = round(num("avg_fps", 0.0, 9999.99, 0.0), 2)
    avg_cpu = round(num("avg_cpu", 0.0, 100.0, 0.0), 2)
    avg_gpu = round(num("avg_gpu", 0.0, 100.0, 0.0), 2)
    peak_vram = int(round(num("peak_vram", 0.0, 2147483647.0, 0.0)))
    driver_version = (fix_mojibake(str(payload.get("driver_version") or rig_specs.get("driver_version") or "unknown")).strip() or "unknown")[:30]
    game_version = (fix_mojibake(str(payload.get("game_version") or "unknown")).strip() or "unknown")[:30]
    player_name = (fix_mojibake(str(payload.get("player_name") or "")).strip())[:100] or None
    preset = payload.get("graphics_preset")
    if preset not in allowed_presets:
        preset = "Custom"

    req_session_num = payload.get("session_num")
    session_num = None
    with tx() as cur:
        if req_session_num is not None:
            try:
                sn = int(req_session_num)
            except (TypeError, ValueError):
                sn = 0
            if sn >= 1:
                cur.execute(
                    """UPDATE PLAY_SESSION
                       SET rig_id = %s, start_time = %s, end_time = %s,
                           avg_fps = %s, avg_cpu = %s, avg_gpu = %s, peak_vram = %s,
                           driver_version = %s, game_version = %s, graphics_preset = %s,
                           player_name = COALESCE(%s, player_name)
                       WHERE entry_id = %s AND session_num = %s""",
                    (
                        rig_id, start_time, end_time,
                        avg_fps, avg_cpu, avg_gpu, peak_vram,
                        driver_version, game_version, preset,
                        player_name, entry_id, sn,
                    ),
                )
                if cur.rowcount > 0:
                    session_num = sn

        if session_num is None:
            # Deduplicate: reuse an existing session on this entry+rig with matching start_time (±10s)
            # or a very recent active checkpoint on the same entry to prevent double-recording.
            cur.execute(
                """SELECT session_num FROM PLAY_SESSION
                   WHERE entry_id = %s AND rig_id = %s
                     AND ABS(EXTRACT(EPOCH FROM (start_time - %s))) <= 10
                   ORDER BY session_num DESC LIMIT 1""",
                (entry_id, rig_id, start_time),
            )
            dup = cur.fetchone()
            if not dup:
                cur.execute(
                    """SELECT session_num FROM PLAY_SESSION
                       WHERE entry_id = %s
                         AND ABS(EXTRACT(EPOCH FROM (start_time - %s))) <= 5
                         AND end_time >= %s - INTERVAL '15 seconds'
                       ORDER BY session_num DESC LIMIT 1""",
                    (entry_id, start_time, end_time),
                )
                dup = cur.fetchone()
            if dup:
                sn = dup["session_num"]
                cur.execute(
                    """UPDATE PLAY_SESSION
                       SET rig_id = %s, end_time = GREATEST(end_time, %s),
                           avg_fps = %s, avg_cpu = %s, avg_gpu = %s, peak_vram = GREATEST(peak_vram, %s),
                           driver_version = %s, game_version = %s, graphics_preset = %s,
                           player_name = COALESCE(%s, player_name)
                       WHERE entry_id = %s AND session_num = %s""",
                    (
                        rig_id, end_time,
                        avg_fps, avg_cpu, avg_gpu, peak_vram,
                        driver_version, game_version, preset,
                        player_name, entry_id, sn,
                    ),
                )
                session_num = sn

        if session_num is None:
            cur.execute(
                """INSERT INTO PLAY_SESSION(entry_id, rig_id, start_time, end_time,
                       avg_fps, avg_cpu, avg_gpu, peak_vram, driver_version, game_version,
                       graphics_preset, player_name)
                   VALUES (%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s) RETURNING session_num""",
                (
                    entry_id, rig_id, start_time, end_time,
                    avg_fps, avg_cpu, avg_gpu, peak_vram,
                    driver_version, game_version, preset, player_name,
                ),
            )
            session_num = cur.fetchone()["session_num"]

    in_game_stats = payload.get("in_game_stats") or []
    if in_game_stats:
        save_game_stats(tx, entry_id, session_num, player_name or "", in_game_stats)

    session_peers = payload.get("session_peers") or []
    if session_peers:
        sync_session_peers(tx, entry_id, session_num, session_peers)

    prog = q(
        "SELECT hours_played, completion_pct FROM LIB_ENTRY_PROGRESS WHERE entry_id = %s",
        (entry_id,),
        one=True,
    )
    return {
        "entry_id": entry_id,
        "game_id": entry_info["game_id"],
        "title": entry_info["title"],
        "rig_id": rig_id,
        "session_num": session_num,
        "player_name": player_name,
        "hours_played": float(prog["hours_played"]) if prog else 0.0,
        "completion_pct": float(prog["completion_pct"]) if prog else 0.0,
    }


def sync_installed_games(tx, user_id, games, allowed_formats):
    """Ensure every detected PC game exists in Catalog + user's PC library."""
    total = 0
    added = 0
    for item in clean_game_list(games):
        res = ensure_game_and_entry(tx, user_id, item, allowed_formats, mark_playing=False)
        total += 1
        if res.get("created_entry"):
            added += 1
    return total, added


def sync_player_identities(tx, user_id, identities):
    """Persist detected or manual player names for a GameVault user."""
    cleaned = []
    for item in identities or []:
        pname = fix_mojibake(str(item.get("player_name") or "")).strip()[:100]
        plat = fix_mojibake(str(item.get("platform_name") or "PC")).strip()[:50] or "PC"
        if not pname:
            continue
        ext_id = str(item.get("external_id") or "").strip()[:100] or None
        src = "manual" if item.get("source") == "manual" else "auto"
        cleaned.append((plat, pname, ext_id, src))
    if not cleaned:
        return 0
    with tx() as cur:
        for plat, pname, ext_id, src in cleaned:
            cur.execute(
                """INSERT INTO PLAYER_IDENTITY(user_id, platform_name, player_name, external_id, source)
                   VALUES (%s, %s, %s, %s, %s)
                   ON CONFLICT (user_id, LOWER(platform_name), LOWER(player_name))
                   DO UPDATE SET
                       external_id = COALESCE(NULLIF(EXCLUDED.external_id, ''), PLAYER_IDENTITY.external_id),
                       source = CASE WHEN PLAYER_IDENTITY.source = 'manual' THEN 'manual' ELSE EXCLUDED.source END,
                       updated_at = CURRENT_TIMESTAMP""",
                (user_id, plat, pname, ext_id, src),
            )
    return len(cleaned)


def _parse_stat_num(val, explicit=None):
    if explicit is not None and not isinstance(explicit, bool):
        try:
            f = float(explicit)
            if abs(f) < 1e11:
                return round(f, 4)
        except (TypeError, ValueError):
            pass
    if isinstance(val, (int, float)) and not isinstance(val, bool):
        if abs(float(val)) < 1e11:
            return round(float(val), 4)
    s = str(val or "").strip().replace(",", "")
    if re.fullmatch(r"[-+]?\d+(?:\.\d+)?", s):
        try:
            f = float(s)
            if abs(f) < 1e11:
                return round(f, 4)
        except ValueError:
            pass
    return None


def _upsert_stat_row(cur, entry_id, session_num, pname, skey, slabel, sval, snum, sunit, cat, src):
    cur.execute(
        """INSERT INTO GAME_STAT(entry_id, session_num, player_name, stat_key, stat_label,
               stat_value, stat_num, stat_unit, category, source)
           VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s)
           ON CONFLICT (entry_id, COALESCE(session_num, 0), LOWER(player_name), LOWER(stat_key))
           DO UPDATE SET
               player_name = EXCLUDED.player_name,
               stat_label  = EXCLUDED.stat_label,
               stat_value  = EXCLUDED.stat_value,
               stat_num    = EXCLUDED.stat_num,
               stat_unit   = EXCLUDED.stat_unit,
               category    = EXCLUDED.category,
               source      = EXCLUDED.source,
               captured_at = CURRENT_TIMESTAMP""",
        (entry_id, session_num, pname, skey, slabel, sval, snum, sunit, cat, src),
    )


def save_game_stats(tx, entry_id, session_num, default_player, stats_list, update_latest=True):
    """Upsert arbitrary key-value stats into GAME_STAT for a session and/or latest snapshot."""
    rows = []
    for item in (stats_list or [])[:80]:
        if not isinstance(item, dict):
            continue
        raw_key = str(item.get("stat_key") or item.get("stat_label") or "").strip()
        if not raw_key:
            continue
        skey = re.sub(r"[^a-z0-9_.-]+", "_", raw_key.lower()).strip("_")[:100] or raw_key.lower()[:100]
        slabel = str(item.get("stat_label") or raw_key).strip()[:120] or skey
        sval = str(item.get("stat_value") if item.get("stat_value") is not None else "").strip()[:255]
        if not sval:
            continue
        pname = str(item.get("player_name") or default_player or "").strip()[:100]
        snum = _parse_stat_num(sval, item.get("stat_num"))
        sunit = str(item.get("stat_unit") or "").strip()[:30] or None
        cat = str(item.get("category") or "Gameplay").strip()[:40] or "Gameplay"
        src = str(item.get("source") or "Monitor").strip()[:80] or "Monitor"
        rows.append((pname, skey, slabel, sval, snum, sunit, cat, src))

    if not rows:
        return 0
    with tx() as cur:
        for pname, skey, slabel, sval, snum, sunit, cat, src in rows:
            if session_num is not None and int(session_num) >= 1:
                _upsert_stat_row(cur, entry_id, int(session_num), pname, skey, slabel, sval, snum, sunit, cat, src)
            if update_latest or session_num is None:
                _upsert_stat_row(cur, entry_id, None, pname, skey, slabel, sval, snum, sunit, cat, src)
    return len(rows)


def _fetch_json(url, method="GET", payload=None, timeout=3.5):
    headers = {"User-Agent": "GameVault/1.0", "Accept": "application/json"}
    data = None
    if payload is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(payload).encode("utf-8")
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _lookup_roblox(player_name):
    res = _fetch_json(
        "https://users.roblox.com/v1/usernames/users",
        method="POST",
        payload={"usernames": [player_name], "excludeBannedUsers": False},
    )
    items = res.get("data") or []
    if not items:
        return None
    u = items[0]
    uid_r = u.get("id")
    detail = _fetch_json(f"https://users.roblox.com/v1/users/{uid_r}")
    stats = [
        {"stat_key": "roblox_user_id", "stat_label": "Roblox User ID", "stat_value": str(uid_r), "category": "Identity", "source": "Roblox Public API"},
        {"stat_key": "roblox_username", "stat_label": "Roblox Username", "stat_value": str(detail.get("name") or player_name), "category": "Identity", "source": "Roblox Public API"},
        {"stat_key": "roblox_display_name", "stat_label": "Display Name", "stat_value": str(detail.get("displayName") or player_name), "category": "Identity", "source": "Roblox Public API"},
        {"stat_key": "roblox_created", "stat_label": "Account Created", "stat_value": str(detail.get("created") or "")[:10], "category": "Identity", "source": "Roblox Public API"},
        {"stat_key": "roblox_verified", "stat_label": "Verified Badge", "stat_value": "Yes" if detail.get("hasVerifiedBadge") else "No", "category": "Identity", "source": "Roblox Public API"},
    ]
    return {"platform": "Roblox", "canonical_name": detail.get("name") or player_name, "external_id": str(uid_r), "stats": stats}


def _lookup_minecraft(player_name):
    data = _fetch_json(f"https://api.mojang.com/users/profiles/minecraft/{urllib.parse.quote(player_name)}")
    if not data or not data.get("id"):
        return None
    raw_id = data["id"]
    fmt_uuid = f"{raw_id[:8]}-{raw_id[8:12]}-{raw_id[12:16]}-{raw_id[16:20]}-{raw_id[20:]}" if len(raw_id) == 32 else raw_id
    stats = [
        {"stat_key": "mc_username", "stat_label": "Minecraft Username", "stat_value": data.get("name") or player_name, "category": "Identity", "source": "Mojang Public API"},
        {"stat_key": "mc_uuid", "stat_label": "Minecraft UUID", "stat_value": fmt_uuid, "category": "Identity", "source": "Mojang Public API"},
    ]
    return {"platform": "Minecraft: Java Edition", "canonical_name": data.get("name") or player_name, "external_id": fmt_uuid, "stats": stats}


def _lookup_osrs(player_name):
    data = _fetch_json(f"https://secure.runescape.com/m=hiscore_oldschool/index_lite.json?player={urllib.parse.quote(player_name)}")
    skills = data.get("skills") or []
    if not skills:
        return None
    stats = []
    for sk in skills[:8]:
        name = sk.get("name")
        lvl = sk.get("level")
        xp = sk.get("xp")
        rk = sk.get("rank")
        if name and lvl is not None:
            stats.append({"stat_key": f"osrs_{name.lower()}_level", "stat_label": f"OSRS {name} Level", "stat_value": str(lvl), "stat_num": lvl, "category": "Gameplay", "source": "OSRS Hiscores"})
        if name == "Overall" and xp is not None and int(xp) >= 0:
            stats.append({"stat_key": "osrs_overall_xp", "stat_label": "OSRS Total XP", "stat_value": str(xp), "stat_num": xp, "stat_unit": "XP", "category": "Gameplay", "source": "OSRS Hiscores"})
        if name == "Overall" and rk is not None and int(rk) > 0:
            stats.append({"stat_key": "osrs_overall_rank", "stat_label": "OSRS Overall Rank", "stat_value": str(rk), "stat_num": rk, "category": "Gameplay", "source": "OSRS Hiscores"})
    return {"platform": "Old School RuneScape", "canonical_name": player_name, "external_id": None, "stats": stats}


def _lookup_chess(player_name):
    data = _fetch_json(f"https://api.chess.com/pub/player/{urllib.parse.quote(player_name.lower())}/stats")
    stats = []
    for mode in ("chess_rapid", "chess_blitz", "chess_bullet"):
        blk = data.get(mode)
        if isinstance(blk, dict) and isinstance(blk.get("last"), dict):
            rating = blk["last"].get("rating")
            rec = blk.get("record") or {}
            label = mode.replace("chess_", "").title()
            if rating is not None:
                stats.append({"stat_key": f"chess_{label.lower()}_rating", "stat_label": f"Chess.com {label} Rating", "stat_value": str(rating), "stat_num": rating, "stat_unit": "Elo", "category": "Gameplay", "source": "Chess.com Public API"})
            if rec:
                w, l, d = rec.get("win", 0), rec.get("loss", 0), rec.get("draw", 0)
                stats.append({"stat_key": f"chess_{label.lower()}_wins", "stat_label": f"Chess.com {label} Wins", "stat_value": str(w), "stat_num": w, "category": "Gameplay", "source": "Chess.com Public API"})
                stats.append({"stat_key": f"chess_{label.lower()}_record", "stat_label": f"Chess.com {label} W/L/D", "stat_value": f"{w}-{l}-{d}", "category": "Gameplay", "source": "Chess.com Public API"})
    if not stats:
        return None
    return {"platform": "Chess.com", "canonical_name": player_name, "external_id": None, "stats": stats}


def _lookup_lichess(player_name):
    data = _fetch_json(f"https://lichess.org/api/user/{urllib.parse.quote(player_name)}")
    if not data or data.get("disabled"):
        return None
    perfs = data.get("perfs") or {}
    cnt = data.get("count") or {}
    stats = []
    for mode in ("blitz", "rapid", "classical", "bullet"):
        m = perfs.get(mode)
        if isinstance(m, dict) and m.get("games", 0) > 0:
            stats.append({"stat_key": f"lichess_{mode}_rating", "stat_label": f"Lichess {mode.title()} Rating", "stat_value": str(m.get("rating")), "stat_num": m.get("rating"), "stat_unit": "Elo", "category": "Gameplay", "source": "Lichess Public API"})
    if cnt.get("all") is not None:
        stats.append({"stat_key": "lichess_total_games", "stat_label": "Lichess Total Games", "stat_value": str(cnt["all"]), "stat_num": cnt["all"], "category": "Gameplay", "source": "Lichess Public API"})
    if cnt.get("win") is not None:
        stats.append({"stat_key": "lichess_wins", "stat_label": "Lichess Wins", "stat_value": str(cnt["win"]), "stat_num": cnt["win"], "category": "Gameplay", "source": "Lichess Public API"})
    if not stats:
        return None
    return {"platform": "Lichess", "canonical_name": data.get("username") or player_name, "external_id": data.get("id"), "stats": stats}


def lookup_player_stats_by_name(player_name, service="auto"):
    """Query public read-only game APIs for real stats matching a player name."""
    pname = (player_name or "").strip()
    if not pname:
        return []
    providers = {
        "roblox": _lookup_roblox,
        "minecraft": _lookup_minecraft,
        "osrs": _lookup_osrs,
        "chess": _lookup_chess,
        "lichess": _lookup_lichess,
    }
    selected = list(providers.items()) if service in ("auto", "", None) else ([(service, providers[service])] if service in providers else [])
    results = []

    def _safe_run(item):
        key, fn = item
        try:
            return fn(pname)
        except Exception:
            return None

    with ThreadPoolExecutor(max_workers=len(selected) or 1) as ex:
        for res in ex.map(_safe_run, selected):
            if res and res.get("stats"):
                results.append(res)
    return results


def is_agent_online(state, timeout_seconds=15):
    ts = state.get("last_seen")
    if not ts:
        return False
    try:
        dt = datetime.fromisoformat(ts)
        return (datetime.now() - dt).total_seconds() <= timeout_seconds
    except ValueError:
        return False


def sync_session_peers(tx, entry_id, session_num, peers_list):
    """Persist usernames of teammates/co-op peers played with in a game/session."""
    cleaned = []
    seen = set()
    for p in peers_list or []:
        if isinstance(p, dict):
            pname = str(p.get("peer_name") or p.get("name") or "").strip()[:100]
            psrc = str(p.get("peer_source") or p.get("source") or "Monitor").strip()[:60] or "Monitor"
        else:
            pname = str(p or "").strip()[:100]
            psrc = "Monitor"
        if not pname or pname.lower() in seen:
            continue
        seen.add(pname.lower())
        cleaned.append((pname, psrc))
    if not cleaned:
        return 0
    with tx() as cur:
        for pname, psrc in cleaned:
            cur.execute(
                """SELECT user_id FROM PLAYER_IDENTITY
                   WHERE LOWER(player_name) = LOWER(%s)
                   ORDER BY (source = 'manual') DESC, identity_id LIMIT 1""",
                (pname,),
            )
            mrow = cur.fetchone()
            matched_uid = mrow["user_id"] if mrow else None
            targets = [int(session_num), None] if session_num is not None and int(session_num) >= 1 else [None]
            for sn in targets:
                cur.execute(
                    """INSERT INTO SESSION_PEER(entry_id, session_num, peer_name, peer_source, matched_user_id)
                       VALUES (%s, %s, %s, %s, %s)
                       ON CONFLICT (entry_id, COALESCE(session_num, 0), LOWER(peer_name))
                       DO UPDATE SET
                           peer_name = EXCLUDED.peer_name,
                           peer_source = EXCLUDED.peer_source,
                           matched_user_id = COALESCE(EXCLUDED.matched_user_id, SESSION_PEER.matched_user_id),
                           last_seen = CURRENT_TIMESTAMP""",
                    (entry_id, sn, pname, psrc, matched_uid),
                )
    return len(cleaned)


def sync_itch_butler_stats(tx, user_id, allowed_formats):
    """Read local itch.io butler.db (playtime/game URLs for standalone indie .exes)."""
    candidates = sorted(glob.glob("/mnt/c/Users/*/AppData/Roaming/itch/db/butler.db"))
    synced = 0
    for db_path in candidates:
        tmp_path = "/tmp/gv_butler_ro.db"
        try:
            shutil.copyfile(db_path, tmp_path)
            con = sqlite3.connect(tmp_path)
            rows = con.execute(
                """SELECT g.id, g.title, g.url, c.seconds_run, c.last_touched_at
                   FROM caves c JOIN games g ON g.id = c.game_id"""
            ).fetchall()
            con.close()
        except Exception:
            continue
        for gid, title, gurl, sec_run, last_ts in rows:
            if not title:
                continue
            ent = ensure_game_and_entry(
                tx, user_id,
                {"title": title, "storefront": "itch.io", "developer": "itch.io", "genre": "Indie"},
                allowed_formats, mark_playing=False,
            )
            stats = [
                {"stat_key": "itch_game_id", "stat_label": "itch.io Game ID", "stat_value": str(gid), "stat_num": gid, "category": "Identity", "source": "itch.io butler.db"},
            ]
            if sec_run is not None:
                mins = round(float(sec_run) / 60.0, 1)
                stats.append({"stat_key": "itch_playtime_min", "stat_label": "itch.io Launcher Playtime", "stat_value": str(mins), "stat_num": mins, "stat_unit": "min", "category": "Progression", "source": "itch.io butler.db"})
            if last_ts:
                stats.append({"stat_key": "itch_last_launched", "stat_label": "itch.io Last Launched", "stat_value": str(last_ts)[:19].replace("T", " "), "category": "World", "source": "itch.io butler.db"})
            if gurl:
                stats.append({"stat_key": "itch_page_url", "stat_label": "itch.io Store Page", "stat_value": str(gurl)[:255], "category": "Identity", "source": "itch.io butler.db"})
            save_game_stats(tx, ent["entry_id"], None, "", stats)
            synced += 1
    return synced


_ED_RELAY_CACHE = {"ts": 0.0, "stats": [], "peers": []}


def fetch_endless_decay_lobby_peers(player_name=""):
    """Query Endless Decay's relay server (get_rooms) when active for lobby & teammate usernames."""
    now = time.time()
    if now - _ED_RELAY_CACHE["ts"] < 12.0:
        return _ED_RELAY_CACHE["stats"], _ED_RELAY_CACHE["peers"]

    stats_out, peers_out = [], []
    host = "endless-decay-server.onrender.com"
    try:
        ctx = ssl.create_default_context()
        with socket.create_connection((host, 443), timeout=2.5) as sock:
            with ctx.wrap_socket(sock, server_hostname=host) as ss:
                key = base64.b64encode(os.urandom(16)).decode()
                req = (
                    f"GET / HTTP/1.1\r\nHost: {host}\r\nUpgrade: websocket\r\n"
                    f"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
                )
                ss.sendall(req.encode())
                resp = ss.recv(2048)
                if b"101" in resp[:60]:
                    payload = json.dumps({"type": "get_rooms"}).encode()
                    mask = os.urandom(4)
                    hdr = bytearray([0x81, 0x80 | len(payload)]) + mask
                    masked = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
                    ss.sendall(bytes(hdr) + masked)
                    ss.settimeout(2.0)
                    frame = ss.recv(8192)
                    if len(frame) >= 2:
                        ln = frame[1] & 0x7F
                        idx = 2
                        if ln == 126 and len(frame) >= 4:
                            ln = struct.unpack(">H", frame[2:4])[0]
                            idx = 4
                        data = json.loads(frame[idx:idx + ln].decode("utf-8", "ignore"))
                        rooms = data.get("rooms") or []
                        stats_out.append({
                            "stat_key": "ed_relay_rooms", "stat_label": "Active Relay Rooms",
                            "stat_value": str(len(rooms)), "stat_num": len(rooms),
                            "category": "Network", "source": "Endless Decay Relay",
                        })
                        for rm in rooms:
                            names = [str(n).strip() for n in (rm.get("names") or []) if str(n).strip()]
                            host_name = str(rm.get("host") or "").strip()
                            all_names = list(dict.fromkeys(([host_name] if host_name else []) + names))
                            is_my_room = (not player_name) or any(n.lower() == player_name.lower() for n in all_names)
                            if is_my_room and all_names:
                                if rm.get("map"):
                                    stats_out.append({"stat_key": "ed_lobby_map", "stat_label": "Lobby Map", "stat_value": str(rm["map"]), "category": "World", "source": "Endless Decay Relay"})
                                if rm.get("difficulty"):
                                    stats_out.append({"stat_key": "ed_lobby_diff", "stat_label": "Lobby Difficulty", "stat_value": str(rm["difficulty"]), "category": "Gameplay", "source": "Endless Decay Relay"})
                                stats_out.append({"stat_key": "ed_lobby_players", "stat_label": "Players In Lobby", "stat_value": str(len(all_names)), "stat_num": len(all_names), "category": "Network", "source": "Endless Decay Relay"})
                                for pn in all_names:
                                    if not player_name or pn.lower() != player_name.lower():
                                        peers_out.append({"peer_name": pn, "peer_source": "Endless Decay Relay"})
    except Exception:
        pass

    _ED_RELAY_CACHE["ts"] = now
    _ED_RELAY_CACHE["stats"] = stats_out
    _ED_RELAY_CACHE["peers"] = peers_out
    return stats_out, peers_out


CATEGORY_ORDER = ["Combat", "Gameplay", "Progression", "World", "Network", "Performance", "Engine", "Identity", "Custom"]


def organize_stats_by_game(stat_rows, peer_rows=None, entry_meta=None):
    """Group GAME_STAT and SESSION_PEER rows into clean per-game organized cards."""
    by_entry = {}
    peers_by_entry = {}
    for pr in peer_rows or []:
        peers_by_entry.setdefault(pr["entry_id"], []).append(pr)
    meta_by_entry = {m["entry_id"]: m for m in (entry_meta or [])}

    for r in stat_rows or []:
        eid = r["entry_id"]
        if eid not in by_entry:
            meta = meta_by_entry.get(eid) or {}
            by_entry[eid] = {
                "entry_id": eid,
                "game_title": r.get("game_title") or meta.get("title") or "Game",
                "storefront": r.get("storefront") or meta.get("storefront") or "PC",
                "platform": r.get("platform") or meta.get("platform") or "PC",
                "status": meta.get("status") or "Playing",
                "hours_played": float(meta.get("hours_played") or 0.0),
                "players": [],
                "last_captured": r["captured_at"],
                "stats": [],
                "categories": {},
                "highlights": [],
                "peers": peers_by_entry.get(eid, []),
            }
        grp = by_entry[eid]
        grp["stats"].append(r)
        if r.get("player_name") and r["player_name"] not in grp["players"]:
            grp["players"].append(r["player_name"])
        if r["captured_at"] and (not grp["last_captured"] or r["captured_at"] > grp["last_captured"]):
            grp["last_captured"] = r["captured_at"]
        cat = r.get("category") or "Gameplay"
        grp["categories"].setdefault(cat, []).append(r)

    # Also ensure games that ONLY have peers show up cleanly if meta_by_entry provided
    for eid, plist in peers_by_entry.items():
        if eid not in by_entry and eid in meta_by_entry:
            meta = meta_by_entry[eid]
            by_entry[eid] = {
                "entry_id": eid,
                "game_title": meta.get("title") or "Game",
                "storefront": meta.get("storefront") or "PC",
                "platform": meta.get("platform") or "PC",
                "status": meta.get("status") or "Playing",
                "hours_played": float(meta.get("hours_played") or 0.0),
                "players": [],
                "last_captured": plist[0]["last_seen"] if plist else None,
                "stats": [],
                "categories": {},
                "highlights": [],
                "peers": plist,
            }

    games = list(by_entry.values())
    for grp in games:
        ordered_cats = []
        for c in CATEGORY_ORDER:
            if c in grp["categories"]:
                ordered_cats.append((c, grp["categories"][c]))
        for c, items in grp["categories"].items():
            if c not in CATEGORY_ORDER:
                ordered_cats.append((c, items))
        grp["ordered_categories"] = ordered_cats

        # Pick top 4 non-trivial highlights prioritizing gameplay/combat/progression/world/performance
        pri = {"Combat": 0, "Gameplay": 1, "Progression": 2, "World": 3, "Network": 4, "Performance": 5, "Engine": 6, "Identity": 7}
        ranked = sorted(grp["stats"], key=lambda s: (pri.get(s.get("category"), 8), -(1 if s.get("stat_num") is not None else 0)))
        grp["highlights"] = ranked[:4]

    games.sort(key=lambda g: (-(len(g["stats"])), g["game_title"].lower()))
    return games


def get_db_storage_info(q):
    """Query exact filesystem / cloud storage paths for PostgreSQL and live state cache."""
    is_cloud = bool(os.environ.get("VERCEL") or os.environ.get("DATABASE_URL") or os.environ.get("POSTGRES_URL"))
    info = {
        "pg_data_dir": "Managed Cloud PostgreSQL (Supabase)" if is_cloud else "/var/lib/postgresql/17/main",
        "db_name": "gamevault",
        "db_size_bytes": 0,
        "db_size_pretty": "–",
        "state_json_path": "PostgreSQL table: MONITOR_STATE" if _use_db_state() else STATE_PATH,
        "wsl_vhdx_path": "Vercel Serverless Cloud (24/7 HTTPS)" if is_cloud else None,
        "tables_sample": {},
    }
    try:
        if not is_cloud:
            d = q("SHOW data_directory", one=True)
            if d:
                info["pg_data_dir"] = d.get("data_directory") or info["pg_data_dir"]
        sz = q(
            """SELECT current_database() AS db,
                      pg_database_size(current_database()) AS bytes,
                      pg_size_pretty(pg_database_size(current_database())) AS pretty""",
            one=True,
        )
        if sz:
            info["db_name"] = sz["db"] or info["db_name"]
            info["db_size_bytes"] = int(sz["bytes"] or 0)
            info["db_size_pretty"] = sz["pretty"] or "–"
    except Exception:
        pass
    if not is_cloud:
        vhdx = sorted(glob.glob("/mnt/c/Users/*/AppData/Local/Packages/TheDebianProject.DebianGNULinux*/LocalState/*.vhdx"))
        if vhdx:
            p = vhdx[0]
            if p.startswith("/mnt/") and len(p) > 6:
                info["wsl_vhdx_path"] = p[5].upper() + ":" + p[6:].replace("/", "\\")
            else:
                info["wsl_vhdx_path"] = p
    return info
