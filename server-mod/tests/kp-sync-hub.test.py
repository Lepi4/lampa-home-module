import gzip
import hashlib
import hmac
import importlib.util
import json
import tempfile
import threading
import time
import unittest
import urllib.error
import urllib.request
from pathlib import Path

HUB_PATH = Path(__file__).resolve().parents[2] / "docker" / "kp-sync-hub" / "hub.py"
spec = importlib.util.spec_from_file_location("kp_sync_hub", HUB_PATH)
hub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(hub)


class KpSyncHubTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        tmp_dir = Path(self.tmp.name)
        hub.DB_PATH = tmp_dir / "hub.db"
        hub.PEERS_PATH = tmp_dir / "peers.json"
        hub.PEERS_PATH.write_text(json.dumps({
            "peers": {
                "home": {"current": "sec_home_1", "next": "sec_home_next"},
                "box": {"current": "sec_box_1", "next": ""},
                "old": {"current": "sec_old", "revoked": True},
            }
        }), encoding="utf-8")
        hub.load_peers(force=True)
        self.conn = hub.init_db(hub.DB_PATH)
        self.srv = hub.SyncServer(("127.0.0.1", 0), hub.make_handler(self.conn))
        self.port = self.srv.server_address[1]
        self.thread = threading.Thread(target=self.srv.serve_forever, daemon=True)
        self.thread.start()

    def tearDown(self):
        self.srv.shutdown()
        self.srv.server_close()
        self.conn.close()
        self.tmp.cleanup()

    def _req(self, method: str, path: str, peer: str, secret: str, body: dict | None = None, use_gzip: bool = False, ts: int | None = None):
        raw = b""
        headers = {"Accept-Encoding": "gzip"}
        if body is not None:
            raw_json = json.dumps(body).encode("utf-8")
            if use_gzip:
                raw = gzip.compress(raw_json)
                headers["Content-Encoding"] = "gzip"
            else:
                raw = raw_json
            headers["Content-Type"] = "application/json"
        ts_val = int(time.time()) if ts is None else ts
        if peer and secret:
            canon = f"{method}\n{path}\n{ts_val}\n{hashlib.sha256(raw).hexdigest()}".encode("utf-8")
            sig = hmac.new(secret.encode("utf-8"), canon, hashlib.sha256).hexdigest()
            headers["X-KP-Sync-Peer"] = peer
            headers["X-KP-Sync-Ts"] = str(ts_val)
            headers["X-KP-Sync-Sig"] = sig
        req = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=raw if method == "POST" else None, method=method, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=5) as resp:
                data = resp.read()
                if resp.headers.get("Content-Encoding") == "gzip":
                    data = gzip.decompress(data)
                return resp.status, json.loads(data.decode("utf-8"))
        except urllib.error.HTTPError as e:
            return e.code, e.read()

    def test_auth_and_stealth_404(self):
        self.assertEqual(self._req("GET", "/unknown", "home", "sec_home_1")[0], 404)
        self.assertEqual(self._req("GET", "/v1/sync/pull?since_seq=0", "", "")[0], 404)
        self.assertEqual(self._req("GET", "/v1/sync/pull?since_seq=0", "home", "wrong")[0], 404)
        self.assertEqual(self._req("GET", "/v1/sync/pull?since_seq=0", "old", "sec_old")[0], 404)
        self.assertEqual(self._req("GET", "/v1/sync/pull?since_seq=0", "home", "sec_home_1", ts=int(time.time()) - 400)[0], 404)
        # Rotation next secret works
        code, body = self._req("GET", "/v1/sync/pull?since_seq=0", "home", "sec_home_next")
        self.assertEqual(code, 200)
        self.assertTrue(body["hub_epoch"])

    def test_push_pull_merge_and_anti_echo(self):
        code, res = self._req("POST", "/v1/sync/push", "home", "sec_home_1", {
            "maps": [
                {"m": "tv", "t": 100, "kp": 5001},
                {"m": "tv", "t": 100, "kp": 5002},  # conflict on tmdb -> skipped
                {"m": "tv", "t": 101, "kp": 5001},  # conflict on kp -> skipped
            ],
            "items": [
                {
                    "id": 5001, "type": "serial", "title": "Test", "capture_card": True,
                    "max_height": 1080, "quality_source": "catalog",
                    "voices": [{"id": 1, "title": "Dub"}], "voices_source": "catalog",
                    "seasons": [{"number": 1, "kp_scanned_at": 100, "episodes": [{"number": 1, "title": "Ep1", "files": ["secret_url"]}]}],
                    "timeline": "must_strip",
                },
                {"id": 5009, "type": "movie", "capture_card": False},  # dropped
            ],
        }, use_gzip=True)
        self.assertEqual(code, 200)
        self.assertEqual(res["applied_maps"], 1)
        self.assertEqual(res["applied_items"], 1)
        self.assertEqual(res["conflicts"], 2)
        seq1 = res["max_seq"]

        # Exact duplicate re-push is strict no-op (max_seq unchanged)
        code, res_dup = self._req("POST", "/v1/sync/push", "box", "sec_box_1", {
            "maps": [{"m": "tv", "t": 100, "kp": 5001}],
            "items": [{
                "id": 5001, "type": "serial", "capture_card": True,
                "max_height": 720, "quality_source": "catalog",
                "seasons": [{"number": 1, "kp_scanned_at": 200, "episodes": [{"number": 1}]}],
            }],
        })
        self.assertEqual(code, 200)
        self.assertEqual(res_dup["applied_maps"], 0)
        self.assertEqual(res_dup["applied_items"], 0)
        self.assertEqual(res_dup["max_seq"], seq1)

        # Pull as box: personal/files fields stripped, captures present
        code, pull = self._req("GET", "/v1/sync/pull?since_seq=0&limit=10", "box", "sec_box_1")
        self.assertEqual(code, 200)
        self.assertEqual(len(pull["maps"]), 1)
        self.assertEqual(pull["maps"][0]["kp"], 5001)
        it = pull["items"][0]
        self.assertNotIn("timeline", it)
        self.assertNotIn("files", it["seasons"][0]["episodes"][0])
        self.assertEqual(it["seasons"][0]["episodes"][0]["title"], "Ep1")

        # Upgrade from box: higher season count + play quality wins while preserving Ep1 title
        code, res2 = self._req("POST", "/v1/sync/push", "box", "sec_box_1", {
            "maps": [],
            "items": [{
                "id": 5001, "type": "serial", "capture_card": True,
                "max_height": 2160, "quality_source": "play",
                "voices": [{"id": 2, "title": "MVO"}], "voices_source": "play",
                "seasons": [{"number": 1, "kp_scanned_at": 300, "episodes": [{"number": 1}, {"number": 2, "title": "Ep2"}]}],
            }],
        })
        self.assertEqual(res2["applied_items"], 1)
        code, pull2 = self._req("GET", f"/v1/sync/pull?since_seq={seq1}&limit=10", "home", "sec_home_1")
        it2 = pull2["items"][0]
        self.assertEqual(it2["max_height"], 2160)
        self.assertEqual([v["title"] for v in it2["voices"]], ["MVO"])
        self.assertEqual([e["number"] for e in it2["seasons"][0]["episodes"]], [1, 2])
        self.assertEqual(it2["seasons"][0]["episodes"][0]["title"], "Ep1")

    def test_path_prefix_stealth_and_hmac(self):
        with self.assertRaises(ValueError):
            hub.normalize_path_prefix("../bad")
        with self.assertRaises(ValueError):
            hub.normalize_path_prefix("a?b")
        prefixed_srv = hub.SyncServer(("127.0.0.1", 0), hub.make_handler(self.conn, "/k9x4_test_prefix"))
        port = prefixed_srv.server_address[1]
        thread = threading.Thread(target=prefixed_srv.serve_forever, daemon=True)
        thread.start()
        try:
            def call(method: str, req_path: str, sign_path: str, body: dict | None = None):
                raw = json.dumps(body).encode("utf-8") if body is not None else b""
                ts_val = int(time.time())
                canon = f"{method}\n{sign_path}\n{ts_val}\n{hashlib.sha256(raw).hexdigest()}".encode("utf-8")
                sig = hmac.new(b"sec_home_1", canon, hashlib.sha256).hexdigest()
                headers = {"X-KP-Sync-Peer": "home", "X-KP-Sync-Ts": str(ts_val), "X-KP-Sync-Sig": sig}
                if body is not None:
                    headers["Content-Type"] = "application/json"
                req = urllib.request.Request(f"http://127.0.0.1:{port}{req_path}", data=raw if method == "POST" else None, method=method, headers=headers)
                try:
                    with urllib.request.urlopen(req, timeout=5) as r:
                        return r.status, json.loads(r.read().decode("utf-8"))
                except urllib.error.HTTPError as e:
                    return e.code, None

            # Bare endpoints return stealth 404 even with valid HMAC
            self.assertEqual(call("GET", "/v1/sync/pull?since_seq=0", "/v1/sync/pull?since_seq=0")[0], 404)
            self.assertEqual(call("POST", "/v1/sync/push", "/v1/sync/push", {"maps": [], "items": []})[0], 404)
            # Prefixed endpoint signed with bare path returns 404
            self.assertEqual(call("GET", "/k9x4_test_prefix/v1/sync/pull?since_seq=0", "/v1/sync/pull?since_seq=0")[0], 404)
            # Prefixed endpoint signed with full PathAndQuery succeeds
            code, pull = call("GET", "/k9x4_test_prefix/v1/sync/pull?since_seq=0&limit=5", "/k9x4_test_prefix/v1/sync/pull?since_seq=0&limit=5")
            self.assertEqual(code, 200)
            self.assertTrue(pull["hub_epoch"])
            code2, push = call("POST", "/k9x4_test_prefix/v1/sync/push", "/k9x4_test_prefix/v1/sync/push", {"maps": [{"m": "movie", "t": 777, "kp": 8888}], "items": []})
            self.assertEqual(code2, 200)
            self.assertEqual(push["applied_maps"], 1)
        finally:
            prefixed_srv.shutdown()
            prefixed_srv.server_close()


if __name__ == "__main__":
    unittest.main()
