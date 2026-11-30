#!/usr/bin/env python3
"""Check TMDB through a local Lampac and publish a small health snapshot."""

import argparse
import concurrent.futures
import json
import os
import pathlib
import re
import subprocess
import tempfile
import time
import urllib.parse
import urllib.request

TITLE_ID = 196322
POSTER = "/t/p/w92/5xPnvJmV3MbWZ4QAt1SNOFgx67x.jpg"
LOCAL = "http://127.0.0.1:9118"
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def check_card(root):
    settings = root / "database/kinopub.json"
    key = json.loads(settings.read_text()).get("tmdb_key") if settings.exists() else None
    if not key:
        source = (root / "mods/HomeMedia/KpMap.cs").read_text()
        key = re.search(r'tmdb_key"\]\s*\?\?\s*"([^"]+)"', source)[1]
    query = urllib.parse.urlencode({"api_key": key, "language": "ru"})
    with OPENER.open(f"{LOCAL}/tmdb/api/3/tv/{TITLE_ID}?{query}", timeout=7) as reply:
        item = json.load(reply)
        return reply.status == 200 and item.get("id") == TITLE_ID and bool(item.get("poster_path"))


def check_poster():
    with OPENER.open(LOCAL + "/tmdb/img" + POSTER, timeout=7) as reply:
        return (reply.status == 200 and reply.headers.get_content_type() == "image/jpeg"
                and reply.read(3) == b"\xff\xd8\xff")


def get_proxy(root, route):
    config = json.loads((root / "init.conf").read_text())
    settings = config.get("tmdb", {}).get(route) or {}
    if not settings.get("useproxy"):
        return ""
    urls = (settings.get("proxy") or {}).get("list") or []
    if isinstance(urls, str):
        urls = [urls]
    if not urls:
        raise ValueError("Enabled TMDB proxy has no URL")
    proxy = urls[0]
    return "socks5h://" + proxy[len("socks5://"):] if proxy.startswith("socks5://") else proxy


def upstream(root, route, url):
    proxy = get_proxy(root, route)
    # Pass any proxy credentials over stdin and avoid logging curl output.
    result = subprocess.run(
        ["curl", "--config", "-", "--silent", "--noproxy", "", "--connect-timeout", "4",
         "--max-time", "8", "--write-out", "\n%{http_code} %{ssl_verify_result}\n", url],
        input=("proxy = " + json.dumps(proxy) + "\n").encode(),
        capture_output=True, timeout=10,
    )
    if result.returncode:
        return b"", b""
    body, _, status = result.stdout.rstrip(b"\n").rpartition(b"\n")
    return body, status


def check_upstream_api(root):
    body, status = upstream(root, "proxyapi", "https://api.themoviedb.org/3/configuration")
    return status == b"401 0" and json.loads(body).get("status_code") == 7


def check_upstream_image(root):
    body, status = upstream(root, "proxyimg", "https://image.tmdb.org" + POSTER)
    return status == b"200 0" and body.startswith(b"\xff\xd8\xff")


def collect(root):
    checks = {
        "card": lambda: check_card(root),
        "poster": check_poster,
        "upstream_api": lambda: check_upstream_api(root),
        "upstream_image": lambda: check_upstream_image(root),
    }

    def run(check):
        try:
            return bool(check())
        except Exception:
            return False

    with concurrent.futures.ThreadPoolExecutor(max_workers=len(checks)) as pool:
        results = dict(zip(checks, pool.map(run, checks.values())))
    return {"ok": all(results.values()), "checked_at": int(time.time()), "checks": results}


def publish(path, status):
    fd, temporary = tempfile.mkstemp(prefix=".tmdb-health-", dir=path.parent)
    try:
        with os.fdopen(fd, "w") as stream:
            json.dump(status, stream, separators=(",", ":"))
        os.chmod(temporary, 0o644)
        os.replace(temporary, path)
    finally:
        pathlib.Path(temporary).unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--lampac-root", type=pathlib.Path, required=True)
    parser.add_argument("--publish", action="store_true")
    args = parser.parse_args()
    status = collect(args.lampac_root)
    if args.publish:
        publish(args.lampac_root / "database/tmdb-health.json", status)
    print(json.dumps(status))
    return 0 if status["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
