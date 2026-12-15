"""Compile full HomeMedia in an isolated CT116 netns clone and verify Layer 2 P0 HTTP contracts."""
import argparse
import base64
import io
import json
import pathlib
import shlex
import subprocess
import tarfile

ROOT = pathlib.Path(__file__).resolve().parents[2]

P0_HTTP_TEST = r'''
import concurrent.futures
import json
import os
import sqlite3
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

BASE = os.environ["PROFILE_TEST_URL"].rstrip("/")
SESSION_KEY = os.environ["HOME_KP_CAPTURE_SESSION_KEY"]
ROUTE_DIR = Path(os.environ["HOME_KP_PROXY_ROUTE_DIR"])
MOCK_URL = os.environ["P0_MOCK_URL"].rstrip("/")
DB_PATH = Path(os.environ["P0_DB_PATH"])
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
PASSED = []


def check(name, cond):
    assert cond, f"FAILED: {name}"
    PASSED.append(name)
    print(f"PASS {name}", flush=True)


def http_req(base, path, method=None, token=None, body=None, headers=None, timeout=30):
    h = dict(headers or {})
    if token:
        h["X-Home-Session"] = token
    data = None
    if body is not None:
        h.setdefault("Content-Type", "application/json")
        data = json.dumps(body).encode() if isinstance(body, (dict, list)) else body.encode()
    m = method or ("POST" if body is not None else "GET")
    req = urllib.request.Request(base + path, data=data, headers=h, method=m)
    try:
        with OPENER.open(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", "replace")
            return resp.status, (json.loads(raw) if raw.lstrip().startswith(("{", "[")) else raw)
    except urllib.error.HTTPError as err:
        raw = err.read().decode("utf-8", "replace")
        try:
            parsed = json.loads(raw) if raw.lstrip().startswith(("{", "[")) else raw
        except Exception:
            parsed = raw
        return err.code, parsed


# 1. Seed legacy watchlist + bookmark rows BEFORE activating profiles (K-C1) and register test devices
con = sqlite3.connect(DB_PATH)
con.execute("INSERT OR IGNORE INTO watchlist(profile_id, media, tmdb, at) VALUES('u_default', 'movie', 603, 1700000000)")
con.execute("INSERT OR IGNORE INTO bookmarks(profile_id, cat, k, card, u, s, deleted) VALUES('u_default', 'book', 'tv:1399', '{\"id\":1399,\"media_type\":\"tv\"}', 1700000001000, 1, 0)")
con.execute("INSERT OR IGNORE INTO devices(id, name, seen, cfg) VALUES('tv_p0_test', 'TV P0', 1, '{}')")
con.execute("INSERT OR IGNORE INTO devices(id, name, seen, cfg) VALUES('tv_p0_other', 'TV Other', 1, '{}')")
con.commit()
con.close()

# Login admin on u_default (Profiles.Enabled starts false)
st, prof_info = http_req(BASE, "/home/profiles")
check("test instance active & profiles initially disabled", st == 200 and prof_info["test_instance"] is True)
st, admin_login = http_req(BASE, "/home/admin/login", body={"profile_id": "u_default", "device": "p0_admin_dev", "boot": "b_admin"})
check("admin login succeeds", st == 200 and admin_login.get("token"))
admin = admin_login["token"]

# 2. K-C1: activate-profiles succeeds WITHOUT KpStore.Token() and imports legacy delta
st, act = http_req(BASE, "/home/admin/activate-profiles", method="POST", token=admin, body={})
check("K-C1 activate-profiles returns 200 local_only", st == 200 and act.get("enabled") is True and act.get("cloud_import") == "local_only")

con = sqlite3.connect(DB_PATH)
mems = con.execute("SELECT content_id, collection, active, origin FROM memberships WHERE profile_id='u_default'").fetchall()
con.close()
check("K-C1 ImportLegacyDelta imported watchlist & bookmarks",
      ("tmdb:movie:603", "my", 1, "legacy") in mems and ("tmdb:tv:1399", "favorite", 1, "legacy") in mems)

# 3. K-M3: route.json v2 + PublishBrowser error status
st, proxy_state = http_req(BASE, "/home/admin/proxy", token=admin)
check("K-M3 initial proxy state accessible", st == 200 and "browser_route_ok" in proxy_state)

st, saved = http_req(BASE, "/home/admin/proxy", token=admin, body={
    "revision": proxy_state["revision"],
    "connections": [{"id": "mihomo", "name": "Mihomo", "url": "socks5://192.168.1.61:7893"}],
    "routes": {s: ("mihomo" if s == "kinopub" else "direct") for s in proxy_state["routes"]},
})
check("K-M3 proxy save reports browser_route_ok", st == 200 and saved.get("browser_route_ok") is True and saved.get("browser_route_error") is None)
route_v2 = json.loads((ROUTE_DIR / "route.json").read_text(encoding="utf-8"))
check("K-M3 route.json v2 proxy schema written",
      route_v2.get("mode") == "proxy" and route_v2.get("url") == "socks5://192.168.1.61:7893" and route_v2.get("reason") == "configured_proxy")

st, saved_direct = http_req(BASE, "/home/admin/proxy", token=admin, body={
    "revision": saved["revision"],
    "connections": saved["connections"],
    "routes": {s: "direct" for s in saved["routes"]},
})
check("K-M3 direct route save reports browser_route_ok", st == 200 and saved_direct.get("browser_route_ok") is True)
route_direct = json.loads((ROUTE_DIR / "route.json").read_text(encoding="utf-8"))
check("K-M3 route.json v2 direct schema written",
      route_direct.get("mode") == "direct" and route_direct.get("url") == "" and route_direct.get("reason") == "configured_direct")

# 4. Prepare profiles & bind tv_p0_test -> slot1 for S-C1 / P-C2 / K-H5
st, _ = http_req(BASE, "/home/admin/profiles", token=admin, body={"id": "u_p0_b", "name": "Adult B", "is_child": False, "max_age": 18})
check("create adult profile B", st == 200)
st, _ = http_req(BASE, "/home/admin/profiles", token=admin, body={"id": "u_p0_child", "name": "Child", "is_child": True, "max_age": 12})
check("create child profile", st == 200)

tv_dev = "tv_p0_test"
other_dev = "tv_p0_other"
st, tok_a_res = http_req(BASE, "/home/admin/login", body={"profile_id": "u_default", "device": tv_dev, "boot": "boot_1"})
check("login A on tv_dev", st == 200)
tok_a = tok_a_res["token"]

st, tok_other_res = http_req(BASE, "/home/admin/login", body={"profile_id": "u_default", "device": other_dev, "boot": "boot_other"})
check("login other device", st == 200)
tok_other = tok_other_res["token"]

st, bindings = http_req(BASE, "/kp/chrome/bindings", token=admin)
check("list bindings shows slot1", st == 200 and any(s["slot"] == "slot1" for s in bindings["slots"]))
slot1 = next(s for s in bindings["slots"] if s["slot"] == "slot1")
st, move_resp = http_req(BASE, "/kp/chrome/bindings/move", method="POST", token=admin, body={"slot": "slot1", "device": tv_dev, "revision": slot1["revision"]})
check(f"bind tv_dev to slot1 (got {st} {move_resp})", st == 204)

# 5. S-C1 & K-H5: validation, request forwarding, headers & response fields
st, _ = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0&position_ms=-1", method="POST", token=tok_a, body="")
check("S-C1 negative position_ms rejected with 400", st == 400)

st, err_rep = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0&replace_ticket=" + "a"*64 + "&replace_attempt=" + "b"*32,
                       method="POST", token=tok_a, body="")
check("P-C2 simultaneous replace_ticket and replace_attempt returns 400 bad_replace", st == 400 and err_rep.get("error") == "bad_replace")

http_req(MOCK_URL, "/__mock/reset", method="POST", body={})
http_req(MOCK_URL, "/__mock/config", method="POST", body={"delay_s": 0.0, "start_offset": 2.5})

st, start1 = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0&position_ms=538000&expected_duration_ms=100000&restart=false&allow_ac3=true&attempt=" + "1"*32,
                      method="POST", token=tok_a, body="")
check("S-C1 start1 returns 200 with contract fields",
      st == 200 and start1.get("position_ms") == 538000 and start1.get("start_offset_ms") == 2500
      and start1.get("duration_ms") == 888000 and start1.get("duration_mismatch") is True
      and start1.get("generation") == 0 and start1.get("capture_position_ms") == 538000)

_, mock_state = http_req(MOCK_URL, "/__mock/state")
start_reqs = [r for r in mock_state["requests"] if r["op"] == "start"]
check("K-H5 worker received X-Kp-Session-Key and S-C1 fields",
      len(start_reqs) == 1 and start_reqs[0]["session_key_ok"] is True
      and start_reqs[0]["body"]["position_ms"] == 538000 and start_reqs[0]["body"]["allow_ac3"] is True)

ticket1 = start1["ticket"]
st, media1 = http_req(BASE, f"/kp/stream/{ticket1}/0/1/0/index.m3u8?generation=0")
check("stream ticket1 active", st == 200)

# Same owner + boot without replace_* -> 503 browser_capacity, ticket1 untouched
st, cap_err = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0", method="POST", token=tok_a, body="")
check("P-C2 same owner/boot without replace_* returns 503 and preserves ticket1",
      st == 503 and cap_err.get("error") == "browser_capacity")
st, _ = http_req(BASE, f"/kp/stream/{ticket1}/0/1/0/index.m3u8?generation=0")
check("P-C2 ticket1 remains alive after atomic 503", st == 200)

# P-C2 (a): Profile B on same device & boot starts without replace_* -> replaces ticket1
st, tok_b_res = http_req(BASE, "/home/session/switch", token=tok_a, body={"profile_id": "u_p0_b"})
check("switch to Profile B", st == 200)
tok_b = tok_b_res["token"]

st, start_b = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0&restart=true&position_ms=538000",
                       method="POST", token=tok_b, body="")
check("P-C2 (a) Profile B replaces Profile A without replace_*", st == 200 and start_b["ticket"] != ticket1)
ticket_b = start_b["ticket"]
_, mock_state2 = http_req(MOCK_URL, "/__mock/state")
last_start = [r for r in mock_state2["requests"] if r["op"] == "start"][-1]
check("S-C1 restart=true forces position_ms=0 to worker", last_start["body"]["restart"] is True and last_start["body"]["position_ms"] == 0)

st, _ = http_req(BASE, f"/kp/stream/{ticket1}/0/1/0/index.m3u8?generation=0")
check("P-C2 old ticket1 now 410", st == 410)

# P-C2 (b): late stop(ticket1) from Profile B -> 204, ticket_b stays alive
st, _ = http_req(BASE, f"/kp/playback/stop?ticket={ticket1}", method="POST", token=tok_b, body="")
check("P-C2 (b) late stop(ticket1) returns 204", st == 204)
st, _ = http_req(BASE, f"/kp/stream/{ticket_b}/0/1/0/index.m3u8?generation=0")
check("P-C2 (b) ticket_b stays alive after late stop(ticket1)", st == 200)

# P-C2 (c): stop auth checks
st, _ = http_req(BASE, f"/kp/playback/stop?ticket={ticket_b}", method="POST", body="")
check("P-C2 (c) stop without X-Home-Session returns 401", st == 401)
st, _ = http_req(BASE, f"/kp/playback/stop?ticket={ticket_b}", method="POST", token=tok_other, body="")
check("P-C2 (c) stop from another device returns 403", st == 403)

# P-C2 (d): Child profile forbidden start (403) but permitted stop(ticket_b) -> 204
st, tok_child_res = http_req(BASE, "/home/session/switch", token=tok_b, body={"profile_id": "u_p0_child"})
check("switch to Child", st == 200)
tok_child = tok_child_res["token"]
st, _ = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0", method="POST", token=tok_child, body="")
check("P-C2 (d) child StartPlayback returns 403", st == 403)
st, _ = http_req(BASE, f"/kp/playback/stop?ticket={ticket_b}", method="POST", token=tok_child, body="")
check("P-C2 (d) child stop(ticket_b) on same device returns 204", st == 204)
st, _ = http_req(BASE, f"/kp/stream/{ticket_b}/0/1/0/index.m3u8?generation=0")
check("P-C2 ticket_b revoked after child stop", st == 410)

# P-C2 (d1): replace_attempt replaces in-flight StartPlayback #1 -> #1 gets 409 playback_replaced, #2 gets 200
st, tok_a2_res = http_req(BASE, "/home/session/switch", token=tok_child, body={"profile_id": "u_default"})
tok_a2 = tok_a2_res["token"]
attempt1 = "a" * 32
attempt2 = "b" * 32
http_req(MOCK_URL, "/__mock/config", method="POST", body={"delay_s": 0.6})
with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
    f1 = pool.submit(http_req, BASE, f"/kp/playback/start?id=2277&season=0&episode=1&voice=0&attempt={attempt1}", "POST", tok_a2, "")
    time.sleep(0.15)
    f2 = pool.submit(http_req, BASE, f"/kp/playback/start?id=2277&season=0&episode=1&voice=0&attempt={attempt2}&replace_attempt={attempt1}", "POST", tok_a2, "")
    st1, body1 = f1.result()
    st2, body2 = f2.result()
check("P-C2 (d1) in-flight attempt1 replaced with 409 and attempt2 returns 200",
      st1 == 409 and body1.get("error") == "playback_replaced" and st2 == 200 and bool(body2.get("ticket")))

# P-C2 Boot change replaces without replace_*
st, tok_reboot_res = http_req(BASE, "/home/session/bootstrap", body={"device": tv_dev, "boot": "boot_restarted"})
check("bootstrap new boot on tv_dev", st == 200)
tok_reboot = tok_reboot_res["token"]
st, body3 = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0", method="POST", token=tok_reboot, body="")
check("P-C2 new Boot replaces active session on same Owner", st == 200 and body3["ticket"] != body2["ticket"])

# P2: StartPlayback forwards 409 device_limit, 403 no_access, 429 rate_limited + Retry-After
http_req(BASE, f"/kp/playback/stop?ticket={body3['ticket']}", method="POST", token=tok_reboot, body="")
for code_err, exp_st in (("device_limit", 409), ("no_access", 403), ("rate_limited", 429)):
    http_req(MOCK_URL, "/__mock/config", method="POST", body={"start_status": exp_st, "start_error": code_err, "retry_after": 42})
    st_err, body_err = http_req(BASE, "/kp/playback/start?id=2277&season=0&episode=1&voice=0", method="POST", token=tok_reboot, body="")
    check(f"P2 StartPlayback forwards {exp_st} {code_err}", st_err == exp_st and body_err.get("error") == code_err)
http_req(MOCK_URL, "/__mock/config", method="POST", body={"start_status": 200, "start_error": "", "retry_after": 0})

# P2 S-L1: LastPlay.Delete enforces Guard.Ok unconditionally
st_lp_evil, _ = http_req(BASE, "/home/lastplay/delete?card=123_movie", method="POST", token=tok_reboot, headers={"Origin": "https://evil.example"})
check("P2 S-L1 LastPlay.Delete rejects cross-origin with 403", st_lp_evil == 403)
st_lp_ok, _ = http_req(BASE, "/home/lastplay/delete?card=123_movie", method="POST", token=tok_reboot)
check("P2 S-L1 LastPlay.Delete succeeds for local Guard.Ok", st_lp_ok == 200)

print(f"ALL {len(PASSED)} SERVER P0 CONTRACT TESTS PASSED", flush=True)
'''


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="proxmox")
    parser.add_argument("--ct", type=int, default=116)
    args = parser.parse_args()

    manifest = json.loads((ROOT / "server-mod/HomeMedia/manifest.json").read_text(encoding="utf-8"))
    assets = [
        "manifest.json", "panel.html", "profiles.html", "kinopub.js",
        "tv.js", "anime.js", "youtube.js", "yamusic.js", "cardplus.js", "continue.js", "wrestling.js",
    ]
    bundle = io.BytesIO()
    with tarfile.open(fileobj=bundle, mode="w:gz") as archive:
        for name in manifest["tree"] + assets:
            path = ROOT / "server-mod/HomeMedia" / name
            if path.exists():
                data = path.read_bytes()
                member = tarfile.TarInfo(f"payload/{name}")
                member.size = len(data)
                archive.addfile(member, io.BytesIO(data))
        test_bytes = P0_HTTP_TEST.encode("utf-8")
        m_test = tarfile.TarInfo("p0-http.py")
        m_test.size = len(test_bytes)
        archive.addfile(m_test, io.BytesIO(test_bytes))

    remote_code = """import base64, http.server, io, json, os, pathlib, sys, tarfile, tempfile, threading, time
sys.path.insert(0, '/opt/lmpc-control')
import service_catalog

state_lock = threading.Lock()
mock_cfg = {'delay_s': 0.0, 'start_offset': 0.0, 'start_status': 200, 'start_error': '', 'retry_after': 0, 'requests': []}
session_key = 'k' * 32

class MockWorker(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def reply(self, status, payload=b'', ctype='application/json', headers=None):
        data = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
        self.send_response(status)
        self.send_header('Content-Type', ctype)
        self.send_header('Content-Length', str(len(data)))
        for k, v in (headers or {}).items():
            self.send_header(k, v)
        self.end_headers()
        if data:
            self.wfile.write(data)
    def do_GET(self):
        if self.path == '/health':
            return self.reply(200, {'ok': True, 'mode': 'chrome'})
        if self.path == '/__mock/state':
            with state_lock:
                return self.reply(200, {'requests': list(mock_cfg['requests'])})
        return self.reply(404, {'error': 'not_found'})
    def do_POST(self):
        length = int(self.headers.get('Content-Length', '0') or '0')
        body = json.loads(self.rfile.read(length).decode() or '{}') if length else {}
        if self.path == '/__mock/reset':
            with state_lock:
                mock_cfg['requests'].clear()
                mock_cfg['delay_s'] = 0.0
                mock_cfg['start_offset'] = 0.0
                mock_cfg['start_status'] = 200
                mock_cfg['start_error'] = ''
                mock_cfg['retry_after'] = 0
            return self.reply(200, {'ok': True})
        if self.path == '/__mock/config':
            with state_lock:
                for k in ('delay_s', 'start_offset'):
                    if k in body:
                        mock_cfg[k] = float(body[k])
                if 'start_status' in body:
                    mock_cfg['start_status'] = int(body['start_status'])
                if 'start_error' in body:
                    mock_cfg['start_error'] = str(body['start_error'])
                if 'retry_after' in body:
                    mock_cfg['retry_after'] = int(body['retry_after'])
            return self.reply(200, {'ok': True})
        if self.path == '/v1/playback':
            key_ok = self.headers.get('X-Kp-Session-Key') == session_key
            if body.get('stop') is True:
                with state_lock:
                    mock_cfg['requests'].append({'op': 'stop', 'playback': body.get('playback'), 'session_key_ok': key_ok})
                return self.reply(204)
            op = body.get('operation')
            if op == 'preparation':
                with state_lock:
                    mock_cfg['requests'].append({'op': 'preparation', 'playback': body.get('playback'), 'session_key_ok': key_ok})
                return self.reply(200, {'stage': 'video'})
            if op == 'start':
                with state_lock:
                    delay_s = mock_cfg['delay_s']
                    offset_s = mock_cfg['start_offset']
                    st_code = mock_cfg['start_status']
                    st_err = mock_cfg['start_error']
                    ra = mock_cfg['retry_after']
                    mock_cfg['requests'].append({'op': 'start', 'body': body, 'session_key_ok': key_ok})
                if st_code != 200:
                    hdrs = {'Retry-After': str(ra)} if st_code == 429 and ra > 0 else None
                    pl = {'error': st_err}
                    if st_code == 429 and ra > 0:
                        pl['retry_after'] = ra
                    return self.reply(st_code, pl, headers=hdrs)
                if delay_s > 0:
                    time.sleep(delay_s)
                pos_s = float(body.get('position_ms', 0)) / 1000.0
                return self.reply(200, b'#EXTM3U\\n', 'application/vnd.apple.mpegurl', headers={
                    'X-Capture-Position': str(pos_s),
                    'X-Capture-Start-Offset': str(offset_s),
                    'X-Capture-Generation': '0',
                    'X-Capture-Duration': '888',
                    'X-Capture-Voices': '[{"id":0,"name":"Original"}]',
                    'X-Capture-Voice': '0',
                })
            if op == 'media':
                with state_lock:
                    mock_cfg['requests'].append({'op': 'media', 'playback': body.get('playback'), 'resource': body.get('resource')})
                return self.reply(200, b'#EXTM3U\\n', 'application/vnd.apple.mpegurl')
        return self.reply(404, {'error': 'not_found'})

srv = http.server.ThreadingHTTPServer(('127.0.0.1', 0), MockWorker)
srv_thread = threading.Thread(target=srv.serve_forever, daemon=True)
srv_thread.start()
mock_port = srv.server_address[1]
route_dir = tempfile.mkdtemp(prefix='lmpc-p0-routes-')
os.environ['HOME_KP_CAPTURE_SESSION_KEY'] = session_key
os.environ['HOME_KP_PROXY_ROUTE_DIR'] = route_dir
os.environ['P0_MOCK_URL'] = f'http://127.0.0.1:{mock_port}'

launch = service_catalog.subprocess.Popen
def start(args, *pargs, **kwargs):
    env = dict(kwargs.get('env') or os.environ)
    env['HOME_KP_CAPTURE_SESSION_KEY'] = session_key
    env['HOME_KP_PROXY_ROUTE_DIR'] = route_dir
    env['P0_MOCK_URL'] = f'http://127.0.0.1:{mock_port}'
    if any(str(x).endswith('/Core.dll') for x in args):
        cwd = pathlib.Path(kwargs['cwd'])
        db_path = cwd / 'database' / 'home.db'
        os.environ['P0_DB_PATH'] = str(db_path)
        env['HOME_PROFILES_ENABLED'] = '0'
        env['HOME_KP_CAPTURE_DEVICE_ROUTES'] = json.dumps({'slot1': f'http://127.0.0.1:{mock_port}/'})
    if 'P0_DB_PATH' in os.environ:
        env['P0_DB_PATH'] = os.environ['P0_DB_PATH']
    kwargs['env'] = env
    return launch(args, *pargs, **kwargs)
service_catalog.subprocess.Popen = start

try:
    with tempfile.TemporaryDirectory(prefix='lmpc-p0-contract-') as name:
        p = pathlib.Path(name)
        tarfile.open(fileobj=io.BytesIO(base64.b64decode(sys.stdin.buffer.read())), mode='r:gz').extractall(p, filter='data')
        c = {'id': 'homemedia', 'catalog_dir': str(p / 'catalog'), 'compatibility_tests': [str(p / 'p0-http.py')]}
        try:
            service_catalog.stage_core(dict(c, isolate_network=False, _network_isolated=True), p / 'payload')
        finally:
            for filename in ['compatibility-tests.log', 'compatibility.log']:
                log = p / 'catalog/homemedia' / filename
                if log.exists():
                    txt = log.read_text()
                    print('=== ' + filename + ' ===')
                    print(txt if filename.endswith('tests.log') else '\\n'.join(x for x in txt.splitlines() if 'error CS' in x or 'Exception' in x))
finally:
    srv.shutdown()
"""
    wrapper = "import subprocess, sys; subprocess.run(['ip', 'link', 'set', 'lo', 'up'], check=True); exec(sys.argv[1])"
    cmd = f"pct exec {args.ct} -- unshare --net python3 -c " + shlex.quote(wrapper) + " " + shlex.quote(remote_code)
    r = subprocess.run(["ssh", "-o", "BatchMode=yes", args.host, cmd], input=base64.b64encode(bundle.getvalue()), capture_output=True, timeout=310)
    print(r.stdout.decode(errors="replace"))
    if r.returncode:
        print(r.stderr.decode(errors="replace"))
    raise SystemExit(r.returncode)


if __name__ == "__main__":
    main()
