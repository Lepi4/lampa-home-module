#!/usr/bin/env python3
import gzip
import hashlib
import hmac
import http.server
import io
import json
import os
import re
import signal
import socketserver
import sqlite3
import sys
import threading
import time
import urllib.parse
import uuid
from pathlib import Path

DATA_DIR = Path(os.environ.get("HUB_DATA_DIR", "/data"))
DB_PATH = Path(os.environ.get("HUB_DB_PATH", str(DATA_DIR / "hub.db")))
PEERS_PATH = Path(os.environ.get("HUB_PEERS_PATH", str(DATA_DIR / "peers.json")))
LISTEN_HOST = os.environ.get("HUB_HOST", "127.0.0.1")
LISTEN_PORT = int(os.environ.get("HUB_PORT", "18765"))
MAX_RAW_BODY = 10 * 1024 * 1024
MAX_GZIP_BODY = 2 * 1024 * 1024
REPLAY_WINDOW_SEC = 300
PUSH_RATE_PER_MIN = 20
PULL_RATE_PER_MIN = 120
_PREFIX_RX = re.compile(r"^[A-Za-z0-9_-]{1,64}(?:/[A-Za-z0-9_-]{1,64}){0,3}$")


def normalize_path_prefix(raw: str | None) -> str:
    cleaned = (raw or "").strip().strip("/")
    if not cleaned:
        return ""
    if not _PREFIX_RX.fullmatch(cleaned):
        raise ValueError("Invalid HUB_PATH_PREFIX")
    return "/" + cleaned


PATH_PREFIX = normalize_path_prefix(os.environ.get("HUB_PATH_PREFIX", ""))

ITEM_ALLOWED_FIELDS = (
    "id", "type", "subtype", "title", "year", "cast", "plot", "overview",
    "directors", "countries", "genres", "posters", "duration", "imdb",
    "kinopoisk", "voices", "voices_source", "voices_state", "max_height",
    "quality_source", "seasons", "capture_card", "kp_updated_at"
)
SEASON_ALLOWED_FIELDS = ("number", "episodes", "kp_scanned_at")
EPISODE_ALLOWED_FIELDS = ("number", "title", "duration")
VOICE_ALLOWED_FIELDS = ("id", "index", "lang", "name", "title", "type", "author")

_db_lock = threading.Lock()
_peers_lock = threading.Lock()
_peers_cache = {"mtime": -1.0, "peers": {}}
_rate_lock = threading.Lock()
_rate_buckets = {}


def load_peers(force: bool = False) -> dict:
    with _peers_lock:
        try:
            st = PEERS_PATH.stat()
            if not force and st.st_mtime == _peers_cache["mtime"]:
                return _peers_cache["peers"]
            raw = json.loads(PEERS_PATH.read_text(encoding="utf-8"))
            peers = raw.get("peers", raw) if isinstance(raw, dict) else {}
            clean = {}
            for pid, info in peers.items():
                if not isinstance(info, dict):
                    continue
                if info.get("revoked"):
                    continue
                cur = str(info.get("current") or info.get("secret") or "")
                nxt = str(info.get("next") or "")
                if cur:
                    clean[str(pid)] = {"current": cur, "next": nxt}
            _peers_cache["mtime"] = st.st_mtime
            _peers_cache["peers"] = clean
            return clean
        except FileNotFoundError:
            _peers_cache["mtime"] = -1.0
            _peers_cache["peers"] = {}
            return {}
        except Exception:
            return _peers_cache["peers"]


def init_db(db_path: Path = DB_PATH) -> sqlite3.Connection:
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(str(db_path), check_same_thread=False, timeout=30.0)
    conn.execute("PRAGMA journal_mode=WAL")
    conn.execute("PRAGMA synchronous=NORMAL")
    conn.executescript(
        """
        CREATE TABLE IF NOT EXISTS hub_meta (
            k TEXT PRIMARY KEY,
            v TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS kp_map (
            key TEXT PRIMARY KEY,
            media TEXT NOT NULL,
            tmdb INTEGER NOT NULL,
            kp INTEGER NOT NULL,
            rev INTEGER NOT NULL DEFAULT 1,
            seq INTEGER NOT NULL,
            source_peer TEXT NOT NULL,
            updated_ms INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_kp_map_seq ON kp_map(seq);
        CREATE INDEX IF NOT EXISTS ix_kp_map_kp ON kp_map(kp);
        CREATE TABLE IF NOT EXISTS kp_items (
            kp INTEGER PRIMARY KEY,
            payload TEXT NOT NULL,
            kp_updated_ms INTEGER NOT NULL DEFAULT 0,
            seq INTEGER NOT NULL,
            source_peer TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_kp_items_seq ON kp_items(seq);
        """
    )
    row = conn.execute("SELECT v FROM hub_meta WHERE k='hub_epoch'").fetchone()
    if not row:
        conn.execute("INSERT INTO hub_meta(k, v) VALUES('hub_epoch', ?)", (uuid.uuid4().hex,))
    seq_row = conn.execute("SELECT v FROM hub_meta WHERE k='last_seq'").fetchone()
    if not seq_row:
        conn.execute("INSERT INTO hub_meta(k, v) VALUES('last_seq', '0')")
    conn.commit()
    return conn


def next_seq(conn: sqlite3.Connection) -> int:
    row = conn.execute("SELECT CAST(v AS INTEGER) FROM hub_meta WHERE k='last_seq'").fetchone()
    val = (int(row[0]) if row else 0) + 1
    conn.execute("UPDATE hub_meta SET v=? WHERE k='last_seq'", (str(val),))
    return val


def get_epoch(conn: sqlite3.Connection) -> str:
    return conn.execute("SELECT v FROM hub_meta WHERE k='hub_epoch'").fetchone()[0]


def get_max_seq(conn: sqlite3.Connection) -> int:
    return int(conn.execute("SELECT CAST(v AS INTEGER) FROM hub_meta WHERE k='last_seq'").fetchone()[0])


def check_rate(peer_id: str, bucket_name: str, limit: int) -> bool:
    now = time.monotonic()
    key = (peer_id, bucket_name)
    with _rate_lock:
        arr = [t for t in _rate_buckets.get(key, ()) if now - t < 60.0]
        if len(arr) >= limit:
            _rate_buckets[key] = arr
            return False
        arr.append(now)
        _rate_buckets[key] = arr
        return True


def verify_hmac(peer_id: str, ts_str: str, sig_hex: str, method: str, path_and_query: str, raw_body: bytes) -> bool:
    if not peer_id or not ts_str or not sig_hex:
        return False
    try:
        ts = int(ts_str)
    except ValueError:
        return False
    if abs(int(time.time()) - ts) > REPLAY_WINDOW_SEC:
        return False
    peers = load_peers()
    info = peers.get(peer_id)
    if not info:
        return False
    body_hash = hashlib.sha256(raw_body).hexdigest()
    canonical = f"{method}\n{path_and_query}\n{ts}\n{body_hash}".encode("utf-8")
    sig_lower = sig_hex.strip().lower()
    for secret in (info.get("current"), info.get("next")):
        if not secret:
            continue
        expected = hmac.new(secret.encode("utf-8"), canonical, hashlib.sha256).hexdigest().lower()
        if hmac.compare_digest(expected, sig_lower):
            return True
    return False


def sanitize_item(raw: dict) -> dict | None:
    if not isinstance(raw, dict):
        return None
    if raw.get("capture_card") is not True:
        return None
    kp = raw.get("id")
    if not isinstance(kp, int) or kp < 1 or kp > 999_999_999:
        return None
    typ = raw.get("type")
    if typ not in ("movie", "serial", "docuserial", "tvshow", "concert", "3d", "4k"):
        typ = "serial" if isinstance(raw.get("seasons"), list) else "movie"

    out = {}
    for k in ITEM_ALLOWED_FIELDS:
        if k not in raw or raw[k] is None:
            continue
        if k == "seasons":
            seasons = []
            for s in raw.get("seasons") or []:
                if not isinstance(s, dict):
                    continue
                sn = s.get("number")
                if not isinstance(sn, int) or sn <= 0:
                    continue
                eps_raw = s.get("episodes")
                if not isinstance(eps_raw, list) or len(eps_raw) == 0:
                    continue
                eps = []
                for ep in eps_raw:
                    if not isinstance(ep, dict):
                        continue
                    en = ep.get("number")
                    if not isinstance(en, int) or en <= 0:
                        continue
                    ce = {"number": en}
                    if isinstance(ep.get("title"), str) and ep["title"]:
                        ce["title"] = ep["title"][:300]
                    if isinstance(ep.get("duration"), int) and ep["duration"] > 0:
                        ce["duration"] = ep["duration"]
                    eps.append(ce)
                if not eps:
                    continue
                cs = {"number": sn, "episodes": eps}
                if isinstance(s.get("kp_scanned_at"), int) and s["kp_scanned_at"] > 0:
                    cs["kp_scanned_at"] = s["kp_scanned_at"]
                seasons.append(cs)
            out["seasons"] = seasons
        elif k == "voices":
            voices = []
            for v in raw.get("voices") or []:
                if isinstance(v, dict):
                    cv = {vk: v[vk] for vk in VOICE_ALLOWED_FIELDS if vk in v and v[vk] is not None}
                    if cv:
                        voices.append(cv)
            out["voices"] = voices
        else:
            out[k] = raw[k]
    out["id"] = kp
    out["type"] = typ
    out["capture_card"] = True
    if not isinstance(out.get("kp_updated_at"), int):
        out["kp_updated_at"] = 0
    return out


def source_prio(val) -> int:
    if val == "play":
        return 2
    if val == "catalog":
        return 1
    return 0


def voice_key(v: dict) -> str:
    if v.get("id") is not None:
        return f"id:{v['id']}"
    if v.get("index") is not None:
        return f"idx:{v['index']}"
    return f"nm:{v.get('lang','')}|{v.get('title') or v.get('name') or ''}"


def merge_voices(loc: list, inc: list) -> tuple[list, bool]:
    by_k = {voice_key(v): dict(v) for v in (loc or []) if isinstance(v, dict)}
    changed = False
    for v in (inc or []):
        if not isinstance(v, dict):
            continue
        k = voice_key(v)
        if k not in by_k:
            by_k[k] = dict(v)
            changed = True
    return list(by_k.values()), changed


def merge_items(loc: dict | None, inc: dict) -> tuple[dict, bool]:
    if loc is None:
        return inc, True
    if loc.get("type") and inc.get("type") and (loc.get("type") == "serial") != (inc.get("type") == "serial"):
        return loc, False

    merged = json.loads(json.dumps(loc))
    changed = False

    # Scalar descriptive fields (fill missing)
    for k in ("title", "year", "cast", "plot", "overview", "directors", "countries", "genres", "posters", "duration", "imdb", "kinopoisk", "subtype"):
        if (not merged.get(k)) and inc.get(k):
            merged[k] = inc[k]
            changed = True

    # Monotonic seasons merge
    loc_seasons = {s["number"]: s for s in (merged.get("seasons") or []) if isinstance(s, dict) and isinstance(s.get("number"), int)}
    for ns in (inc.get("seasons") or []):
        sn = ns["number"]
        in_eps = {e["number"]: e for e in (ns.get("episodes") or [])}
        if sn not in loc_seasons:
            loc_seasons[sn] = ns
            changed = True
            continue
        ls = loc_seasons[sn]
        loc_eps = {e["number"]: e for e in (ls.get("episodes") or [])}
        if len(in_eps) > len(loc_eps):
            # Merge titles from existing if incoming is missing any title
            for en, le in loc_eps.items():
                if en in in_eps and not in_eps[en].get("title") and le.get("title"):
                    in_eps[en]["title"] = le["title"]
            ls["episodes"] = [in_eps[k] for k in sorted(in_eps)]
            if isinstance(ns.get("kp_scanned_at"), int) and ns["kp_scanned_at"] > (ls.get("kp_scanned_at") or 0):
                ls["kp_scanned_at"] = ns["kp_scanned_at"]
            changed = True
        elif len(in_eps) == len(loc_eps):
            for en, ie in in_eps.items():
                if en in loc_eps and not loc_eps[en].get("title") and ie.get("title"):
                    loc_eps[en]["title"] = ie["title"]
                    changed = True
            ls["episodes"] = [loc_eps[k] for k in sorted(loc_eps)]

    if loc_seasons:
        merged["seasons"] = [loc_seasons[k] for k in sorted(loc_seasons)]

    # Quality & voices tuple: (source_prio, max_height, voices_count)
    loc_q_tuple = (source_prio(merged.get("quality_source")), int(merged.get("max_height") or 0))
    inc_q_tuple = (source_prio(inc.get("quality_source")), int(inc.get("max_height") or 0))
    if inc_q_tuple > loc_q_tuple:
        merged["max_height"] = inc.get("max_height", 0)
        if inc.get("quality_source"):
            merged["quality_source"] = inc["quality_source"]
        changed = True

    loc_v = merged.get("voices") or []
    inc_v = inc.get("voices") or []
    loc_v_tuple = (source_prio(merged.get("voices_source")), len(loc_v))
    inc_v_tuple = (source_prio(inc.get("voices_source")), len(inc_v))
    if inc_v_tuple[0] > loc_v_tuple[0] and len(inc_v) > 0:
        merged["voices"] = json.loads(json.dumps(inc_v))
        if inc.get("voices_source"):
            merged["voices_source"] = inc["voices_source"]
        if inc.get("voices_state"):
            merged["voices_state"] = inc["voices_state"]
        changed = True
    elif len(inc_v) > 0 and inc_v_tuple[0] == loc_v_tuple[0]:
        combined_v, v_changed = merge_voices(loc_v, inc_v)
        if v_changed:
            merged["voices"] = combined_v
            changed = True

    if changed and int(inc.get("kp_updated_at") or 0) > int(merged.get("kp_updated_at") or 0):
        merged["kp_updated_at"] = inc["kp_updated_at"]

    return merged, changed


class SyncServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True
    allow_reuse_address = True


def make_handler(conn: sqlite3.Connection, path_prefix: str | None = None):
    prefix = PATH_PREFIX if path_prefix is None else normalize_path_prefix(path_prefix)

    class Handler(http.server.BaseHTTPRequestHandler):
        server_version = ""
        sys_version = ""

        def log_message(self, format, *args):
            return

        def send_404(self):
            self.send_response(404)
            self.send_header("Content-Length", "0")
            self.end_headers()

        def send_json(self, code: int, obj: dict):
            raw = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
            ae = (self.headers.get("Accept-Encoding") or "").lower()
            use_gzip = "gzip" in ae and len(raw) > 512
            payload = gzip.compress(raw, compresslevel=6) if use_gzip else raw
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            if use_gzip:
                self.send_header("Content-Encoding", "gzip")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def read_raw_body(self) -> bytes | None:
            try:
                cl = int(self.headers.get("Content-Length") or "0")
            except ValueError:
                return None
            if cl < 0 or cl > MAX_RAW_BODY:
                return None
            return self.rfile.read(cl) if cl > 0 else b""

        def authenticate(self, raw_body: bytes) -> str | None:
            peer_id = (self.headers.get("X-KP-Sync-Peer") or "").strip()
            ts = (self.headers.get("X-KP-Sync-Ts") or "").strip()
            sig = (self.headers.get("X-KP-Sync-Sig") or "").strip()
            if not verify_hmac(peer_id, ts, sig, self.command, self.path, raw_body):
                return None
            return peer_id

        def do_GET(self):
            parsed = urllib.parse.urlparse(self.path)
            if parsed.path != f"{prefix}/v1/sync/pull":
                self.send_404()
                return
            peer_id = self.authenticate(b"")
            if not peer_id or not check_rate(peer_id, "pull", PULL_RATE_PER_MIN):
                self.send_404()
                return
            qs = urllib.parse.parse_qs(parsed.query)
            try:
                since_seq = max(0, int((qs.get("since_seq") or ["0"])[0]))
                limit = max(1, min(1000, int((qs.get("limit") or ["500"])[0])))
            except ValueError:
                self.send_404()
                return

            with _db_lock:
                epoch = get_epoch(conn)
                max_seq = get_max_seq(conn)
                map_rows = conn.execute(
                    "SELECT key, media, tmdb, kp, rev, seq FROM kp_map WHERE seq > ? ORDER BY seq LIMIT ?",
                    (since_seq, limit),
                ).fetchall()
                item_rows = conn.execute(
                    "SELECT kp, payload, kp_updated_ms, seq FROM kp_items WHERE seq > ? ORDER BY seq LIMIT ?",
                    (since_seq, limit),
                ).fetchall()

            # Unified stream cut at min high-watermark so mixed table pages don't skip items/maps
            combined = sorted(
                [("map", r[5], r) for r in map_rows] + [("item", r[3], r) for r in item_rows],
                key=lambda x: x[1],
            )
            has_more = len(combined) > limit
            page_entries = combined[:limit]
            next_seq = page_entries[-1][1] if page_entries else max(since_seq, max_seq)
            if not has_more and (len(map_rows) == limit or len(item_rows) == limit):
                has_more = next_seq < max_seq

            maps_out = []
            items_out = []
            for kind, seq, row in page_entries:
                if kind == "map":
                    maps_out.append({"m": row[1], "t": row[2], "kp": row[3], "rev": row[4], "seq": row[5]})
                else:
                    obj = json.loads(row[1])
                    obj["seq"] = row[3]
                    items_out.append(obj)

            self.send_json(200, {
                "hub_epoch": epoch,
                "max_seq": max_seq,
                "next_seq": next_seq,
                "has_more": has_more,
                "maps": maps_out,
                "items": items_out,
            })

        def do_POST(self):
            parsed = urllib.parse.urlparse(self.path)
            if parsed.path != f"{prefix}/v1/sync/push":
                self.send_404()
                return
            raw_body = self.read_raw_body()
            if raw_body is None:
                self.send_404()
                return
            peer_id = self.authenticate(raw_body)
            if not peer_id or not check_rate(peer_id, "push", PUSH_RATE_PER_MIN):
                self.send_404()
                return

            body_bytes = raw_body
            if (self.headers.get("Content-Encoding") or "").lower() == "gzip":
                if len(raw_body) > MAX_GZIP_BODY:
                    self.send_404()
                    return
                try:
                    with gzip.GzipFile(fileobj=io.BytesIO(raw_body)) as gz:
                        body_bytes = gz.read(MAX_RAW_BODY + 1)
                except Exception:
                    self.send_404()
                    return
                if len(body_bytes) > MAX_RAW_BODY:
                    self.send_404()
                    return
            try:
                data = json.loads(body_bytes.decode("utf-8"))
                if not isinstance(data, dict):
                    self.send_404()
                    return
            except Exception:
                self.send_404()
                return

            maps_in = data.get("maps") or []
            items_in = data.get("items") or []
            if not isinstance(maps_in, list) or not isinstance(items_in, list):
                self.send_404()
                return

            now_ms = int(time.time() * 1000)
            applied_maps = 0
            applied_items = 0
            conflicts = 0

            with _db_lock:
                conn.execute("BEGIN")
                try:
                    for m in maps_in:
                        if not isinstance(m, dict):
                            continue
                        media = m.get("m")
                        tmdb = m.get("t")
                        kp = m.get("kp")
                        rev = int(m.get("rev") or 1)
                        if media not in ("movie", "tv") or not isinstance(tmdb, int) or tmdb <= 0:
                            continue
                        if not isinstance(kp, int) or kp < 1 or kp > 999_999_999 or rev < 1:
                            continue
                        key = f"{media}:{tmdb}"
                        existing = conn.execute("SELECT kp, rev FROM kp_map WHERE key=?", (key,)).fetchone()
                        if existing:
                            ex_kp, ex_rev = int(existing[0]), int(existing[1])
                            if ex_kp == kp and rev <= ex_rev:
                                continue
                            if ex_kp != kp and rev <= ex_rev:
                                conflicts += 1
                                continue
                        rev_row = conn.execute("SELECT key, rev FROM kp_map WHERE kp=? AND key<>?", (kp, key)).fetchone()
                        if rev_row and rev <= int(rev_row[1]):
                            conflicts += 1
                            continue
                        if rev_row:
                            conn.execute("DELETE FROM kp_map WHERE kp=? AND key<>?", (kp, key))
                        seq = next_seq(conn)
                        conn.execute(
                            """
                            INSERT INTO kp_map(key, media, tmdb, kp, rev, seq, source_peer, updated_ms)
                            VALUES(?,?,?,?,?,?,?,?)
                            ON CONFLICT(key) DO UPDATE SET kp=excluded.kp, rev=excluded.rev, seq=excluded.seq,
                                source_peer=excluded.source_peer, updated_ms=excluded.updated_ms
                            """,
                            (key, media, tmdb, kp, rev, seq, peer_id, now_ms),
                        )
                        applied_maps += 1

                    for raw_it in items_in:
                        inc = sanitize_item(raw_it)
                        if not inc:
                            continue
                        kp = inc["id"]
                        row = conn.execute("SELECT payload FROM kp_items WHERE kp=?", (kp,)).fetchone()
                        loc = json.loads(row[0]) if row else None
                        merged, changed = merge_items(loc, inc)
                        if not changed:
                            continue
                        seq = next_seq(conn)
                        conn.execute(
                            """
                            INSERT INTO kp_items(kp, payload, kp_updated_ms, seq, source_peer)
                            VALUES(?,?,?,?,?)
                            ON CONFLICT(kp) DO UPDATE SET payload=excluded.payload, kp_updated_ms=excluded.kp_updated_ms,
                                seq=excluded.seq, source_peer=excluded.source_peer
                            """,
                            (kp, json.dumps(merged, ensure_ascii=False, separators=(",", ":")), int(merged.get("kp_updated_at") or 0), seq, peer_id),
                        )
                        applied_items += 1

                    epoch = get_epoch(conn)
                    max_seq = get_max_seq(conn)
                    conn.commit()
                except Exception:
                    conn.rollback()
                    raise

            self.send_json(200, {
                "ok": True,
                "hub_epoch": epoch,
                "max_seq": max_seq,
                "applied_maps": applied_maps,
                "applied_items": applied_items,
                "conflicts": conflicts,
            })

    return Handler


def main():
    load_peers(force=True)
    conn = init_db()
    signal.signal(signal.SIGHUP, lambda *_: load_peers(force=True))
    srv = SyncServer((LISTEN_HOST, LISTEN_PORT), make_handler(conn))
    print(f"kp-sync-hub listening on {LISTEN_HOST}:{LISTEN_PORT} db={DB_PATH} prefix={'enabled' if PATH_PREFIX else 'none'}", file=sys.stderr)
    srv.serve_forever()


if __name__ == "__main__":
    main()
