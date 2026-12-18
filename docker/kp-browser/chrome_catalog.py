"""Bounded read-only catalogue jobs using ordinary Chrome pages."""

import json
import math
import os
import re
import subprocess
import tempfile
import threading
import time
import unicodedata
import uuid
from collections import OrderedDict
from contextlib import contextmanager
from pathlib import Path

from chrome_capture import CatalogueRateLimited, ChromeVideo, LoginRequired
from site_backoff import SITE_BACKOFF
from warm_pool import launch_browser_entry
from chrome_lifecycle import (
    AUTOMATION_CONTROLLED_FLAG,
    acquire_profile_lock,
    prepare_profile_for_launch,
    start_ephemeral_xvfb,
    stop_ephemeral_xvfb,
    terminate_chrome_process,
)

FRESH_SECONDS = 900
MAX_CACHE_BYTES = 4 * 1024 * 1024
QUEUE_MAX = 16
QUEUE_TTL_S = 40.0
WARM_IDLE_SECONDS = max(0, int(os.environ.get("HOME_KP_CATALOG_IDLE_S", "60") or 0))


def _format_error(error):
    msg = re.sub(r"https?://\S+", "<url>", str(error or ""))[:160]
    return f"{type(error).__name__}: {msg}" if msg else type(error).__name__


class CatalogueTimeout(RuntimeError):
    pass


class CancelledByPlayback(Exception):
    pass


def catalogue_match_outcome(links, title, year, series):
    def normalized(value):
        return " ".join(unicodedata.normalize("NFKC", value).casefold().replace("ё", "е").split())

    expected = normalized(title)
    candidates = {}
    first = 's1e1' if series else 's0e1'
    for path, labels in links:
        match = re.fullmatch(r"/item/view/([1-9][0-9]{0,8})(?:/([^/?#]{0,160}))?", path)
        if not match:
            continue
        suffix = match[2] or ""
        if re.fullmatch(r"s[0-9]+e[0-9]+", suffix, re.I) and suffix != first:
            continue
        lines = [normalized(label) for label in labels if isinstance(label, str)]
        separate_labels = expected in lines and any(
            re.match(rf"^(?:{year}(?:\s*[,·]|$)|\({year}\)$)", line) for line in lines)
        combined_label = any(line in (f"{expected} ({year})", f"{expected} {year}") for line in lines)
        if not (separate_labels or combined_label):
            continue
        if match[1] not in candidates or suffix == first:
            candidates[match[1]] = path
    if len(candidates) == 1:
        return "found", next(iter(candidates.values()))
    if len(candidates) > 1:
        return "ambiguous", None
    return "not_found", None


def catalogue_match(links, title, year, series):
    return catalogue_match_outcome(links, title, year, series)[1]


class Catalog:
    def __init__(self, browser, profile, storage=None, playback_busy_fn=None):
        self.browser = browser
        self.profile = Path(profile) if profile else None
        self.storage = Path(storage) if storage else self.profile / ".lampa-catalogue"
        self.lock = threading.Lock()
        self.active = None
        self.queue = OrderedDict()
        self.ephemeral_outcomes = OrderedDict()
        self.cache = {}
        self.file_stats = {}
        self.retry_at = 0
        self.auth_state = "unknown"
        self._preempt_event = threading.Event()
        self._preempt_count = 0
        self._browser_idle = threading.Event()
        self._browser_idle.set()
        self._playback_busy_fn = playback_busy_fn
        self._before_lock_fn = None
        self._warm_pool = None
        self._warm_capture_size = "1440x1000"
        self._warm_use_weston = False
        self._warm_skip_pulse = True
        self._warm_lock = threading.Lock()
        self._warm = None
        self._warm_timer = None

    def set_playback_busy(self, fn):
        self._playback_busy_fn = fn

    def set_before_lock(self, fn):
        self._before_lock_fn = fn

    def set_warm_pool(self, warm_pool, *, capture_size="1440x1000", use_weston=False, skip_pulse=True):
        self._warm_pool = warm_pool
        self._warm_capture_size = capture_size
        self._warm_use_weston = use_weston
        self._warm_skip_pulse = skip_pulse

    def mark_login_required(self):
        with self.lock:
            self.auth_state = "login_required"

    def update_auth_from_session(self, payload):
        if not isinstance(payload, dict):
            return
        with self.lock:
            if payload.get("state") == "active":
                self.auth_state = "active"
                self.cache = {key: value for key, value in self.cache.items() if value[1][1] == 200}
            elif payload.get("state") in ("login_required", "code_required") or payload.get("error") == "login_rejected":
                self.auth_state = "login_required"

    def _is_playback_busy(self):
        return self._preempt_event.is_set() or bool(self._playback_busy_fn and self._playback_busy_fn())

    def close_warm(self):
        if self._warm_pool is not None:
            self._warm_pool.close(cancel_warming=True)
        with self._warm_lock:
            timer = self._warm_timer
            self._warm_timer = None
            if timer is not None:
                timer.cancel()
            warm = self._warm
            self._warm = None
            if not warm:
                return
            terminate_chrome_process(warm.get("browser"), tab=warm.get("tab"), profile=self.profile)
            stop_ephemeral_xvfb(warm.get("xvfb"))
            fd = warm.get("fd")
            if fd is not None:
                try:
                    os.close(fd)
                except OSError:
                    pass

    def preempt(self, wait_seconds=12.0):
        with self.lock:
            self._preempt_count += 1
            self._preempt_event.set()
        if self._browser_idle.wait(wait_seconds):
            if self._warm_pool is None:
                self.close_warm()
            return True
        self.release_preempt()
        return False

    def release_preempt(self):
        with self.lock:
            self._preempt_count = max(0, self._preempt_count - 1)
            if self._preempt_count == 0:
                self._preempt_event.clear()
                if self.active is None:
                    self._drain_next_locked()

    def rate_limit(self):
        remaining = max(self.retry_at - time.monotonic(), SITE_BACKOFF.remaining())
        return ({"error": "chrome_catalog_rate_limited", "retry_after": math.ceil(remaining)}, 429) if remaining > 0 else None

    def _prune_queue(self, now=None):
        t = time.monotonic() if now is None else now
        stale = [k for k, entry in self.queue.items() if t - entry["last_poll"] > QUEUE_TTL_S]
        for k in stale:
            self.queue.pop(k, None)

    def _enqueue_or_start(self, key, kind, args, *, poll=False):
        now = time.monotonic()
        self._prune_queue(now)
        if self.active == key:
            return {"pending": True, "checking": True}, 202
        if key in self.queue:
            entry = self.queue[key]
            entry["last_poll"] = now
            if poll:
                self.queue.move_to_end(key, last=False)
            return {"pending": True, "checking": False}, 202
        if self.active is None:
            if kind == "discover" and poll:
                return {"pending": True, "checking": False}, 202
            self.active = key
            target = self.refresh_match if kind == "discover" else self.refresh
            threading.Thread(target=target, args=args, daemon=True).start()
            return {"pending": True, "checking": True}, 202
        if kind == "discover" and poll:
            return {"pending": True, "checking": False}, 202
        if len(self.queue) >= QUEUE_MAX:
            return {"error": "catalogue_queue_full", "retry_after": 10}, 429
        self.queue[key] = {"kind": kind, "args": args, "enqueued_at": now, "last_poll": now}
        return {"pending": True, "checking": False}, 202

    def _drain_next_locked(self):
        self._prune_queue()
        if self._preempt_event.is_set() or self.rate_limit() or self.auth_state == "login_required":
            self.active = None
            return
        if not self.queue:
            self.active = None
            return
        next_key, entry = self.queue.popitem(last=False)
        self.active = next_key
        target = self.refresh_match if entry["kind"] == "discover" else self.refresh
        threading.Thread(target=target, args=entry["args"], daemon=True).start()

    def session(self, sign_in, body):
        action = body.get("action")
        reservation = object()
        with self.lock:
            if action == "status":
                return 200, {"state": self.auth_state}
            if self.active is not None:
                return 409, {"error": "chrome_busy"}
            blocked = self.rate_limit()
            if blocked and action in ("start", "code"):
                return blocked[1], blocked[0]
            self.active = reservation
        self.close_warm()
        try:
            status, payload = sign_in.handle(body)
            self.update_auth_from_session(payload)
            return status, payload
        finally:
            with self.lock:
                self._drain_next_locked()

    def discover(self, tmdb, series, title, year, poll=False):
        key = ("discover", tmdb, series, title, year)
        with self.lock:
            now = time.monotonic()
            for ek in [k for k, (exp, _) in self.ephemeral_outcomes.items() if exp <= now]:
                self.ephemeral_outcomes.pop(ek, None)
            blocked = self.rate_limit()
            if blocked:
                return blocked
            if self.auth_state == "login_required":
                return {"error": "browser_login"}, 401
            cached = self.cache.get(key)
            if cached and cached[0] > now and cached[1][1] == 200:
                return cached[1]
            if cached and cached[0] > now:
                return cached[1]
            if poll:
                eph = self.ephemeral_outcomes.pop(key, None)
                if eph and eph[0] > now:
                    return eph[1]
            else:
                self.ephemeral_outcomes.pop(key, None)
            if self._is_playback_busy():
                return {"error": "slot_busy_playback"}, 409
            return self._enqueue_or_start(key, "discover", (key, series, title, year), poll=poll)

    def refresh_match(self, key, series, title, year):
        result = ({"status": "not_found", "match": None}, 200)
        cache_ttl = 0
        try:
            outcome, item = self.find_match(series, title, year)
            if outcome == "found" and item:
                result = ({"status": "found", "match": item}, 200)
                cache_ttl = FRESH_SECONDS
            elif outcome == "confirmed_not_found":
                result = ({"status": "not_found", "match": None}, 200)
                cache_ttl = 60
            elif outcome == "ambiguous":
                result = ({"status": "ambiguous", "match": None}, 200)
                cache_ttl = 0
        except CancelledByPlayback:
            result = ({"error": "slot_busy_playback"}, 409)
        except LoginRequired:
            result = ({"error": "browser_login"}, 401)
        except CatalogueRateLimited as error:
            SITE_BACKOFF.set_until(error.retry_after)
            with self.lock:
                self.retry_at = max(self.retry_at, time.monotonic() + SITE_BACKOFF.remaining())
            result = ({"error": "chrome_catalog_rate_limited", "retry_after": math.ceil(max(error.retry_after, SITE_BACKOFF.remaining()))}, 429)
        except CatalogueTimeout:
            result = ({"error": "catalogue_timeout"}, 504)
        except (OSError, RuntimeError, TypeError, ValueError, KeyError) as error:
            print("Chrome catalogue search:", _format_error(error), flush=True)
            result = ({"error": "chrome_catalog_unavailable"}, 502)
        finally:
            with self.lock:
                if result[1] == 401:
                    self.auth_state = "login_required"
                elif result[0].get("match"):
                    self.auth_state = "active"
                if cache_ttl > 0:
                    self.cache[key] = (time.monotonic() + cache_ttl, result)
                    if len(self.cache) > 16:
                        self.cache.pop(next(iter(self.cache)))
                elif result[1] in (200, 409, 502, 504):
                    self.ephemeral_outcomes[key] = (time.monotonic() + 30.0, result)
                    self.ephemeral_outcomes.move_to_end(key)
                    if len(self.ephemeral_outcomes) > 32:
                        self.ephemeral_outcomes.popitem(last=False)
                self._drain_next_locked()

    def read(self, item, series, title='', season=-1):
        key = (item, series) if season == -1 else (item, series, season)
        with self.lock:
            blocked = self.rate_limit()
            if not blocked and self.auth_state == "login_required":
                blocked = ({"error": "browser_login"}, 401)
            cached = self.cached(key)
            if blocked:
                if cached and cached[1][1] == 200:
                    return {**cached[1][0], 'refresh_pending': True}, 200
                return blocked
            if cached and cached[0] > time.monotonic() and cached[1][1] == 200:
                return cached[1]
            if cached and cached[0] > time.monotonic():
                return cached[1]
            if self._is_playback_busy():
                if cached and cached[1][1] == 200:
                    return {**cached[1][0], 'refresh_pending': True}, 200
                return {"error": "slot_busy_playback"}, 409
            queued_resp = self._enqueue_or_start(key, "read", (key, title))
            if cached and cached[1][1] == 200:
                return {**cached[1][0], 'refresh_pending': True}, 200
            return queued_resp

    def allows_episode(self, item, episode):
        match = re.fullmatch(r's([1-9][0-9]{0,2})e([1-9][0-9]{0,3})', episode)
        if not match:
            return False
        season, number = map(int, match.groups())
        with self.lock:
            for key in ((item, True, season), (item, True, 0), (item, True)):
                cached = self.cached(key) if self.profile else self.load(key)
                if cached and cached[1][1] == 200:
                    for row in cached[1][0]['item']['seasons']:
                        if row['number'] == season and (any(e['number'] == number for e in row['episodes'])
                                or (number == 1 and row.get('first_episode') == 1)):
                            return True
        return False

    def allows_movie(self, item):
        with self.lock:
            for key in ((item, False, 0), (item, False)):
                entry = self.cached(key) if self.profile else self.load(key)
                if entry and entry[1][1] == 200:
                    return True
        return False

    def cached(self, key):
        path = self.cache_path(key)
        try:
            st = os.stat(path)
            sig = (st.st_mtime_ns, st.st_size)
        except OSError:
            sig = None
        cached = self.cache.get(key)
        if cached is None or (sig is not None and self.file_stats.get(key) != sig):
            loaded = self.load(key)
            if loaded is not None:
                self.cache[key] = loaded
                if sig is not None:
                    self.file_stats[key] = sig
                return loaded
        return cached

    def cache_path(self, key):
        item, series, *season = key
        suffix = f'-s{season[0]}' if season else ''
        return self.storage / f"{item}-{'tv' if series else 'movie'}{suffix}.json"

    def load(self, key):
        try:
            flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0)
            fd = os.open(self.cache_path(key), flags)
            with os.fdopen(fd, "rb") as stream:
                raw = stream.read(MAX_CACHE_BYTES + 1)
            if len(raw) > MAX_CACHE_BYTES:
                return None
            data = json.loads(raw)
            saved = data["saved"]
            if data["version"] != 1 or type(saved) is not int or saved <= 0 or saved > time.time() + 60:
                return None
            payload = self.validate(data["item"], *key)
            remaining = max(0, min(FRESH_SECONDS, FRESH_SECONDS - (time.time() - saved)))
            return time.monotonic() + remaining, ({"item": payload}, 200)
        except (OSError, KeyError, TypeError, ValueError):
            return None

    @staticmethod
    def validate(payload, item, series, selected=-1):
        def number(value, limit):
            return type(value) is int and 1 <= value <= limit

        title = payload["title"]
        if payload["id"] != item or not isinstance(title, str) or len(title) > 160:
            raise ValueError("invalid catalogue identity")
        voices_state = payload.get("voices_state")
        if voices_state not in ("ready", "pending_playback"):
            voices_state = "ready" if isinstance(payload.get("voices"), list) and payload["voices"] else "pending_playback"
        base = dict(id=item, title=title, type="serial" if series else "movie", capture_card=True, voices_state=voices_state)
        max_height = payload.get("max_height")
        if type(max_height) is int and max_height in (480, 720, 1080, 2160):
            base["max_height"] = max_height
        quality_source = payload.get("quality_source")
        if quality_source in ("play", "dom"):
            base["quality_source"] = quality_source
        voices_source = payload.get("voices_source")
        if voices_source in ("play", "dom"):
            base["voices_source"] = voices_source
        if isinstance(payload.get("voices"), list) and payload["voices"]:
            base["voices"] = payload["voices"][:20]
        if not series:
            return dict(base, videos=[{"number": 1}])
        rows = payload["seasons"]
        if not isinstance(rows, list) or not 1 <= len(rows) <= 40:
            raise ValueError("invalid catalogue seasons")
        result = []
        total = 0
        for row in rows:
            season, episodes = row["number"], row["episodes"]
            if (not number(season, 400) or not isinstance(episodes, list) or len(episodes) > 500
                    or (not episodes and (selected == -1 or season == selected or row.get('first_episode') != 1))):
                raise ValueError("invalid catalogue season")
            clean = []
            for entry in episodes:
                episode, label = entry["number"], entry["title"]
                if not number(episode, 5000) or not isinstance(label, str) or len(label) > 160:
                    raise ValueError("invalid catalogue episode")
                clean.append(dict(number=episode, title=label))
            total += len(clean)
            if total > 5000:
                raise ValueError("too many catalogue episodes")
            entry = dict(number=season, episodes=clean)
            if not clean:
                entry['first_episode'] = 1
            result.append(entry)
        if selected > 0 and not any(row['number'] == selected for row in result):
            raise ValueError('requested season missing')
        return dict(base, seasons=result)

    @staticmethod
    def _merge_play_priority(incoming, existing):
        if not isinstance(existing, dict) or not isinstance(incoming, dict):
            return incoming
        merged = dict(incoming)
        if existing.get("quality_source") == "play" and existing.get("max_height") and merged.get("quality_source") != "play":
            merged["max_height"] = existing["max_height"]
            merged["quality_source"] = "play"
        if existing.get("voices_source") == "play" and existing.get("voices") and merged.get("voices_source") != "play":
            merged["voices"] = existing["voices"]
            merged["voices_source"] = "play"
            merged["voices_state"] = "ready"
        return merged

    def save(self, key, payload):
        temporary = None
        target = self.cache_path(key)
        try:
            if target.is_file():
                try:
                    with open(target, "r", encoding="utf-8") as existing_stream:
                        existing_data = json.load(existing_stream)
                    if isinstance(existing_data, dict) and isinstance(existing_data.get("item"), dict):
                        payload = self._merge_play_priority(payload, existing_data["item"])
                except (OSError, KeyError, TypeError, ValueError):
                    pass
            self.storage.mkdir(mode=0o700, exist_ok=True)
            temporary = self.storage / f".{target.name}.tmp.{os.getpid()}.{uuid.uuid4().hex[:8]}"
            with open(temporary, "w", encoding="utf-8") as stream:
                json.dump(dict(version=1, saved=int(time.time()), item=payload), stream, ensure_ascii=False)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, target)
            temporary = None
            try:
                st = os.stat(target)
                self.file_stats[key] = (st.st_mtime_ns, st.st_size)
            except OSError:
                pass
        except OSError as error:
            print("Chrome catalogue cache:", type(error).__name__, flush=True)
        finally:
            if temporary:
                try:
                    temporary.unlink(missing_ok=True)
                except OSError:
                    pass

    def refresh(self, key, title=''):
        started = time.monotonic()
        try:
            payload = self.validate(self.scan(*key[:2], title, *key[2:]), *key)
            self.save(key, payload)
            result = ({"item": payload}, 200)
        except CancelledByPlayback:
            result = ({"error": "slot_busy_playback"}, 409)
        except LoginRequired:
            result = ({"error": "browser_login"}, 401)
        except CatalogueRateLimited as error:
            SITE_BACKOFF.set_until(error.retry_after)
            with self.lock:
                self.retry_at = max(self.retry_at, time.monotonic() + SITE_BACKOFF.remaining())
            result = ({"error": "chrome_catalog_rate_limited", "retry_after": math.ceil(max(error.retry_after, SITE_BACKOFF.remaining()))}, 429)
        except BlockingIOError:
            result = ({"pending": True}, 202)
        except (OSError, RuntimeError, ImportError, IndexError, KeyError, TypeError, ValueError) as error:
            print("Chrome catalogue:", _format_error(error), flush=True)
            result = ({"error": "chrome_catalog_unavailable"}, 502)
        with self.lock:
            if result[1] in (200, 401):
                self.auth_state = "active" if result[1] == 200 else "login_required"
            if result[1] != 409:
                ttl = {200: FRESH_SECONDS, 202: 4, 401: 30, 429: 0, 502: 30}[result[1]]
                previous = self.cache.get(key)
                if result[1] != 200 and previous and previous[1][1] == 200:
                    result = ({**previous[1][0], "refresh_pending": True}, 200)
                self.cache[key] = (time.monotonic() + ttl, result)
                if len(self.cache) > 16:
                    self.cache.pop(next(iter(self.cache)))
            self._drain_next_locked()
        print(f"Chrome catalogue: status={result[1]} elapsed={time.monotonic() - started:.1f}s", flush=True)

    def _navigate_with_retry(self, tab, browser, url, deadline):
        for attempt in (0, 1):
            if self._preempt_event.is_set():
                raise CancelledByPlayback("preempted during navigate")
            if browser.poll() is not None:
                raise RuntimeError("catalogue browser exited")
            nav_timeout = min(45.0, max(5.0, deadline - time.monotonic()))
            err_text = ""
            try:
                res = tab.call("Page.navigate", url=url, call_timeout=nav_timeout) or {}
                err_text = str(res.get("errorText") or "").strip()
            except (OSError, RuntimeError, TimeoutError) as exc:
                tab.check_catalogue_rate_limit()
                err_text = type(exc).__name__
            if not err_text:
                return
            tab.check_catalogue_rate_limit()
            if self._preempt_event.is_set():
                raise CancelledByPlayback("preempted during navigate")
            if (
                attempt == 0
                and browser.poll() is None
                and SITE_BACKOFF.remaining() <= 0
                and (deadline - time.monotonic()) > 7.5
            ):
                safe_err = re.sub(r"https?://\S+", "<url>", err_text)[:80]
                print(f"Chrome catalogue navigate retry: {safe_err}", flush=True)
                if self._preempt_event.wait(2.5):
                    raise CancelledByPlayback("preempted during navigate retry")
                continue
            safe_err = re.sub(r"https?://\S+", "<url>", err_text)[:80]
            raise RuntimeError(f"catalogue page unavailable: {safe_err}")

    @contextmanager
    def browser_page(self, url):
        if not self.profile.is_absolute() or not (self.profile / "Local State").is_file():
            raise LoginRequired("catalogue profile unavailable")
        with self.lock:
            if self._preempt_event.is_set():
                raise CancelledByPlayback("preempted before launch")
            self._browser_idle.clear()
        if self._warm_pool is not None:
            entry = None
            normal_exit = False
            preempted = False
            try:
                entry = self._warm_pool.acquire(
                    wait_warming_s=10.0,
                    cancel_warming=False,
                    preempt_event=self._preempt_event,
                )
                if self._preempt_event.is_set():
                    preempted = True
                    raise CancelledByPlayback("preempted after acquire")
                if entry is None:
                    entry = launch_browser_entry(
                        self.profile,
                        self._warm_capture_size,
                        use_weston=self._warm_use_weston,
                        skip_pulse=self._warm_skip_pulse,
                        browser_bin=self.browser,
                        cancel_event=self._preempt_event,
                        before_lock_fn=self._before_lock_fn,
                        profile_wait_seconds=10.0,
                    )
                browser = entry["browser"]
                tab = entry["tab"]
                tab.catalogue_network = True
                tab.enable_catalogue_network()
                try:
                    tab.call("Network.setBlockedURLs", urls=["*.m3u8", "*.m3u8?*", "*.mp4", "*.mp4?*", "*.ts", "*.ts?*"])
                except Exception:
                    pass
                deadline = time.monotonic() + 95
                already_home = (url == "https://kino.watch/" and entry.get("at_home") and tab.is_on_home())
                if not already_home:
                    self._navigate_with_retry(tab, browser, url, deadline)
                def wait_for(predicate, seconds):
                    until = min(deadline, time.monotonic() + seconds)
                    while browser.poll() is None and time.monotonic() < until:
                        if self._preempt_event.is_set():
                            raise CancelledByPlayback("preempted during wait")
                        if predicate():
                            return
                        time.sleep(.2)
                    if self._preempt_event.is_set():
                        raise CancelledByPlayback("preempted during wait")
                    raise RuntimeError('catalogue navigation timeout')
                yield tab, deadline, wait_for
                normal_exit = True
            except CancelledByPlayback:
                preempted = True
                raise
            finally:
                parked = False
                if entry is not None:
                    browser = entry["browser"]
                    tab = entry["tab"]
                    if (normal_exit and not self._preempt_event.is_set() and browser.poll() is None
                            and not self._warm_pool.is_closing() and SITE_BACKOFF.remaining() <= 0):
                        try:
                            tab.call("Network.setBlockedURLs", urls=[], call_timeout=1.5)
                            if tab.navigate_home(timeout=8.0, stop_event=self._preempt_event):
                                tab.call("Network.disable", call_timeout=1.5)
                                tab.prepare_for_reuse()
                                entry["at_home"] = True
                                parked = self._warm_pool.park(entry)
                        except Exception:
                            parked = False
                    elif (preempted and browser.poll() is None and not self._warm_pool.is_closing()
                            and SITE_BACKOFF.remaining() <= 0):
                        try:
                            tab.call("Network.setBlockedURLs", urls=[], call_timeout=1.5)
                            tab.call("Page.navigate", url="about:blank", call_timeout=1.5)
                            tab.call("Network.disable", call_timeout=1.5)
                            tab.prepare_for_reuse()
                            entry["at_home"] = False
                            parked = self._warm_pool.park(entry)
                        except Exception:
                            parked = False
                    if not parked:
                        self._warm_pool.destroy_entry(entry)
                self._browser_idle.set()
            return
        fd = browser = tab = xvfb = None
        keep_warm = False
        try:
            with self._warm_lock:
                timer = self._warm_timer
                self._warm_timer = None
                if timer is not None:
                    timer.cancel()
                warm = self._warm
                self._warm = None
            if warm:
                b_warm = warm.get("browser")
                t_warm = warm.get("tab")
                if b_warm is not None and b_warm.poll() is None and t_warm is not None:
                    browser, xvfb, fd, tab = b_warm, warm.get("xvfb"), warm.get("fd"), t_warm
                else:
                    terminate_chrome_process(b_warm, tab=t_warm, profile=self.profile)
                    stop_ephemeral_xvfb(warm.get("xvfb"))
                    if warm.get("fd") is not None:
                        try:
                            os.close(warm["fd"])
                        except OSError:
                            pass
            if browser is None:
                if self._before_lock_fn is not None:
                    self._before_lock_fn()
                fd = acquire_profile_lock(self.profile, wait_seconds=10.0)
                if self._preempt_event.is_set():
                    raise CancelledByPlayback("preempted after lock")
                prepare_profile_for_launch(self.profile)
                xvfb, display = start_ephemeral_xvfb("1440x1000")
                env = dict(os.environ, DISPLAY=display)
                browser = subprocess.Popen([self.browser, "--no-sandbox", "--disable-dev-shm-usage",
                                            "--no-first-run", "--password-store=basic", "--window-size=1440,1000", "--remote-debugging-port=0",
                                            AUTOMATION_CONTROLLED_FLAG,
                                            f"--user-data-dir={self.profile}", 'about:blank'],
                                           env=env, start_new_session=True,
                                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                for _ in range(40):
                    if self._preempt_event.is_set():
                        raise CancelledByPlayback("preempted during launch")
                    if browser.poll() is not None:
                        break
                    try:
                        tab = ChromeVideo(self.profile, blank=True)
                        break
                    except (OSError, RuntimeError, IndexError, ValueError):
                        time.sleep(.2)
                if tab is None:
                    raise RuntimeError("catalogue tab unavailable")
                tab.enable_catalogue_network()
                try:
                    tab.call("Network.setBlockedURLs", urls=["*.m3u8", "*.m3u8?*", "*.mp4", "*.mp4?*", "*.ts", "*.ts?*"])
                except Exception:
                    pass
            deadline = time.monotonic() + 95
            self._navigate_with_retry(tab, browser, url, deadline)
            def wait_for(predicate, seconds):
                until = min(deadline, time.monotonic() + seconds)
                while browser.poll() is None and time.monotonic() < until:
                    if self._preempt_event.is_set():
                        raise CancelledByPlayback("preempted during wait")
                    if predicate():
                        return
                    time.sleep(.2)
                if self._preempt_event.is_set():
                    raise CancelledByPlayback("preempted during wait")
                raise RuntimeError('catalogue navigation timeout')
            yield tab, deadline, wait_for
            if WARM_IDLE_SECONDS > 0 and not self._preempt_event.is_set() and browser.poll() is None:
                keep_warm = True
        finally:
            parked = False
            if keep_warm:
                try:
                    tab.call("Page.navigate", url="about:blank")
                    with self._warm_lock:
                        if not self._preempt_event.is_set() and browser.poll() is None:
                            self._warm = {"browser": browser, "xvfb": xvfb, "fd": fd, "tab": tab}
                            timer = threading.Timer(WARM_IDLE_SECONDS, self.close_warm)
                            timer.daemon = True
                            self._warm_timer = timer
                            timer.start()
                            parked = True
                except Exception:
                    parked = False
            if not parked:
                terminate_chrome_process(browser, tab=tab, profile=self.profile)
                stop_ephemeral_xvfb(xvfb)
                if fd is not None:
                    try:
                        os.close(fd)
                    except OSError:
                        pass
            self._browser_idle.set()

    def cache_voices(self, item, series, voices, max_height=None):
        """Cache discovered audio voices (and optional max_height) to RAM and disk with play > dom priority."""
        clean = [{"id": int(v["id"]), "name": str(v["name"])[:120],
                  **({"lang": str(v["lang"])[:16]} if v.get("lang") else {})} for v in (voices or [])[:20]]
        valid_height = max_height if (type(max_height) is int and max_height in (480, 720, 1080, 2160)) else None
        if not clean and valid_height is None:
            return
        to_save = []
        with self.lock:
            for key in list(self.cache.keys()):
                if len(key) >= 2 and key[0] == item and key[1] == series:
                    expires, (payload, status) = self.cache[key]
                    if status == 200 and isinstance(payload, dict) and isinstance(payload.get("item"), dict):
                        updated_item = dict(payload["item"])
                        if clean:
                            updated_item["voices_state"] = "ready"
                            updated_item["voices"] = clean
                            updated_item["voices_source"] = "play"
                        if valid_height is not None:
                            updated_item["max_height"] = valid_height
                            updated_item["quality_source"] = "play"
                        self.cache[key] = (expires, ({**payload, "item": updated_item}, 200))
                        to_save.append((key, updated_item))
        seen_keys = {k for k, _ in to_save}
        prefix = f"{item}-{'tv' if series else 'movie'}"
        if self.storage.is_dir():
            for path in self.storage.glob(f"{prefix}*.json"):
                stem = path.stem
                if stem == prefix:
                    key = (item, series)
                elif stem.startswith(prefix + "-s"):
                    try:
                        key = (item, series, int(stem[len(prefix) + 2:]))
                    except ValueError:
                        continue
                else:
                    continue
                if key in seen_keys:
                    continue
                try:
                    with open(path, "r", encoding="utf-8") as stream:
                        data = json.load(stream)
                    disk_item = data.get("item") if isinstance(data, dict) else None
                    if not isinstance(disk_item, dict):
                        continue
                    updated_item = dict(disk_item)
                    if clean:
                        updated_item["voices_state"] = "ready"
                        updated_item["voices"] = clean
                        updated_item["voices_source"] = "play"
                    if valid_height is not None:
                        updated_item["max_height"] = valid_height
                        updated_item["quality_source"] = "play"
                    to_save.append((key, updated_item))
                except (OSError, KeyError, TypeError, ValueError):
                    continue
        for key, updated_item in to_save:
            self.save(key, updated_item)

    def find_match(self, series, title, year):
        with self.browser_page("https://kino.watch/") as (tab, deadline, wait_for):
            tab.enter_search(title, wait_for)
            tab.submit_search()
            candidate = observed = None
            observed_at = 0
            last_outcome = "not_found"
            search_loaded = False

            def matching_result():
                nonlocal candidate, observed, observed_at, last_outcome, search_loaded
                data = tab.evaluate(r"""(() => {
                  if (location.origin !== 'https://kino.watch' || document.readyState !== 'complete') return null;
                  if (location.pathname.startsWith('/user/login')) return {login:true};
                  if (location.pathname === '/' || !/search/i.test(location.pathname)) return null;
                  const links = [...document.querySelectorAll('a[href]')]
                    .filter(a => a.origin === location.origin && a.pathname.startsWith('/item/view/') && a.getClientRects().length);
                  if (links.length > 100) return null;
                  const itemId = a => a.pathname.match(/^\/item\/view\/([1-9][0-9]{0,8})(?:\/|$)/)?.[1];
                  return {links:links.map(a => {
                    const id = itemId(a);
                    const parent = a.parentElement;
                    const sameCard = id && parent && [...parent.querySelectorAll('a[href]')]
                      .filter(link => link.origin === location.origin && itemId(link)).every(link => itemId(link) === id);
                    const labels = (sameCard ? parent.innerText : a.innerText).trim().slice(0,480).split(/\n+/);
                    return [a.pathname, labels];
                  })};
                })()""")
                if data and data.get("login"):
                    raise LoginRequired("catalogue profile requires sign-in")
                if data is not None:
                    search_loaded = True
                    last_outcome, candidate = catalogue_match_outcome(data["links"], title, year, series)
                else:
                    candidate = None
                if candidate != observed:
                    observed, observed_at = candidate, time.monotonic()
                return candidate is not None and time.monotonic() - observed_at >= .5

            try:
                wait_for(matching_result, 8)
            except (CancelledByPlayback, LoginRequired, CatalogueRateLimited):
                raise
            except RuntimeError as error:
                if last_outcome == "ambiguous":
                    return "ambiguous", None
                if search_loaded and last_outcome == "not_found":
                    return "confirmed_not_found", None
                raise CatalogueTimeout("catalogue search timeout") from error
            if not tab.follow_link([candidate]):
                raise RuntimeError("catalogue follow_link failed")
            item = int(candidate.split("/")[3])
            first = f"/item/view/{item}/" + ("s1e1" if series else "s0e1")
            root = first.rsplit("/", 1)[0]
            wait_for(lambda: any(tab.on_episode_page(p) for p in (root, root + "/", first, candidate)), 6)
            if not tab.on_episode_page(first) and not tab.follow_link([first]):
                raise RuntimeError("catalogue episode page unavailable")
            view = self.page(tab, item, 1 if series else 0, deadline)
            result = dict(id=item, title=view["title"],
                          voices_state="ready" if view.get("voices") else "pending_playback")
            if view.get("max_height"):
                result["max_height"] = view["max_height"]
                result["quality_source"] = "dom"
            if view.get("voices"):
                result["voices"] = view["voices"]
                result["voices_source"] = "dom"
            if series:
                result["seasons"] = [
                    dict(number=n, episodes=view["episodes"]) if n == 1
                    else dict(number=n, episodes=[], first_episode=1)
                    for n in sorted(view["seasons"] | {1})
                ]
            self.save((item, series, 0), self.validate(result, item, series, 0))
            return "found", item

    def scan(self, item, series, title='', selected=-1):
        base = f"https://kino.watch/item/view/{item}/"
        first_path = f'/item/view/{item}/' + ('s1e1' if series else 's0e1')
        url = 'https://kino.watch/' if title else 'https://kino.watch' + first_path
        with self.browser_page(url) as (tab, deadline, wait_for):
            if title:
                tab.find_item_link(item, title, wait_for)
                root = first_path.rsplit('/', 1)[0]
                wait_for(lambda: any(tab.on_episode_page(p) for p in (root, root + '/', first_path)), 8)
                if not tab.on_episode_page(first_path):
                    tab.open_episode('https://kino.watch' + first_path)
            first = self.page(tab, item, 1 if series else 0, deadline)
            result = dict(id=item, title=first["title"], type="serial" if series else "movie",
                          capture_card=True,
                          voices_state="ready" if first.get("voices") else "pending_playback")
            if first.get("max_height"):
                result["max_height"] = first["max_height"]
                result["quality_source"] = "dom"
            if first.get("voices"):
                result["voices"] = first["voices"]
                result["voices_source"] = "dom"
            if not series:
                return dict(result, videos=[{"number": 1}])
            seasons = sorted(set(first["seasons"]) | {1})
            if len(seasons) > 40:
                raise RuntimeError("catalogue season limit exceeded")
            rows = []
            episode_count = 0
            if selected > 0 and selected not in seasons:
                raise RuntimeError('catalogue season unavailable')
            if selected >= 0:
                season_rows = first['episodes']
                if selected > 1:
                    tab.open_episode(base + f's{selected}e1')
                    season_rows = self.page(tab, item, selected, deadline)['episodes']
                loaded = selected or 1
                return dict(result, seasons=[dict(number=n, episodes=season_rows) if n == loaded
                    else dict(number=n, episodes=[], first_episode=1) for n in seasons])
            for season in seasons:
                if season == 1:
                    view = first
                else:
                    tab.open_episode(base + f"s{season}e1")
                    view = self.page(tab, item, season, deadline)
                rows.append(dict(number=season, episodes=view["episodes"]))
                episode_count += len(view["episodes"])
                if episode_count > 5000:
                    raise RuntimeError("catalogue episode limit exceeded")
            return dict(result, seasons=rows)

    @staticmethod
    def _parse_max_height(quality_text):
        if not quality_text or not isinstance(quality_text, str):
            return None
        heights = []
        for token in re.findall(r"(4k|2160|1080|720|480)p?", quality_text, re.I):
            heights.append(2160 if token.lower() == "4k" else int(token))
        return max(heights) if heights else None

    @staticmethod
    def _parse_dom_voices(raw_voices):
        if not raw_voices or not isinstance(raw_voices, list):
            return []
        lang_map = {"русский": "ru", "английский": "en", "украинский": "uk", "немецкий": "de",
                    "французский": "fr", "испанский": "es", "итальянский": "it", "японский": "ja",
                    "корейский": "ko", "китайский": "zh"}
        voices = []
        seen = set()
        for raw in raw_voices:
            if not isinstance(raw, str):
                continue
            name = re.sub(r"^\d+\.\s*", "", raw.strip())[:120]
            if not name or name in seen:
                continue
            seen.add(name)
            first_word = re.split(r"[\s.,:/()]+", name.casefold())[0]
            entry = {"id": len(voices) + 1, "name": name}
            if first_word in lang_map:
                entry["lang"] = lang_map[first_word]
            voices.append(entry)
            if len(voices) >= 20:
                break
        return voices

    @classmethod
    def _read_dom_meta(cls, tab, deadline):
        quality_text = tab.evaluate(r"""(() => {
          const labels = [...document.querySelectorAll('span,div,dt,th,td,p')];
          for (const el of labels) {
            if (el.children.length || el.closest('a[href*="/item/view/"]')) continue;
            if (el.textContent.trim() === 'Качество') {
              const row = el.parentElement;
              return row ? row.innerText.trim().slice(0, 120) : '';
            }
          }
          return '';
        })()""")
        max_height = cls._parse_max_height(quality_text)
        voices = []
        if deadline - time.monotonic() >= 1.0:
            clicked = tab.evaluate(r"""(() => {
              for (const btn of document.querySelectorAll('button,[role="tab"]')) {
                if (btn.textContent.replace(/\s+/g, ' ').trim() === 'Аудио') { btn.click(); return true; }
              }
              return false;
            })()""")
            if clicked:
                for delay in (0.35, 0.35):
                    if deadline - time.monotonic() < delay:
                        break
                    time.sleep(delay)
                    raw_list = tab.evaluate(r"""(() => {
                      const btn = [...document.querySelectorAll('button,[role="tab"]')]
                        .find(b => b.textContent.replace(/\s+/g, ' ').trim() === 'Аудио');
                      if (!btn) return [];
                      let root = btn.parentElement;
                      for (let i = 0; i < 6 && root; i++, root = root.parentElement) {
                        const items = [...root.querySelectorAll('ol li')]
                          .filter(li => !li.closest('a[href*="/item/view/"]'))
                          .map(li => li.innerText.trim()).filter(Boolean);
                        if (items.length) return items.slice(0, 20);
                      }
                      return [...document.querySelectorAll('ol li')]
                        .filter(li => !li.closest('a[href*="/item/view/"]'))
                        .map(li => li.innerText.trim()).filter(Boolean).slice(0, 20);
                    })()""")
                    if raw_list:
                        voices = cls._parse_dom_voices(raw_list)
                        break
        return max_height, voices

    @classmethod
    def page(cls, tab, item, season, deadline):
        prefix = f"/item/view/{item}/"
        until = min(deadline, time.monotonic() + 9)
        while time.monotonic() < until:
            data = tab.evaluate(r"""(() => {
              if (location.origin !== 'https://kino.watch') return null;
              if (location.pathname.startsWith('/user/login')) return {login:true};
              if (document.readyState !== 'complete' || !document.querySelector('media-player')) return null;
              const links = [...document.querySelectorAll('a[href]')].flatMap(a => {
                if (a.origin !== location.origin) return [];
                return [[a.pathname, a.textContent.trim().replace(/\s+/g,' ').slice(0,160)]];
              });
              return {path:location.pathname,title:document.title,links};
            })()""")
            if data and data.get("login"):
                raise LoginRequired("catalogue profile requires sign-in")
            if data and data["path"] == prefix + f"s{season}e1":
                seasons, episodes = set(), {}
                for path, label in data["links"]:
                    if not path.startswith(prefix):
                        continue
                    match = re.fullmatch(r"s([1-9][0-9]{0,2})e([1-9][0-9]{0,3})", path[len(prefix):])
                    if not match:
                        continue
                    sn, ep = map(int, match.groups())
                    if sn > 400 or ep > 5000:
                        continue
                    seasons.add(sn)
                    if sn == season and re.search(rf"\bS0*{sn}E0*{ep}\b", label, re.I):
                        episodes[ep] = re.sub(r"\s+S\d+E\d+\b.*$", "", label, flags=re.I)
                    elif sn == season and label.casefold() == f"эпизод {ep}":
                        episodes.setdefault(ep, label)
                if len(episodes) > 500:
                    raise RuntimeError("catalogue episode limit exceeded")
                if season == 0 or episodes:
                    max_height, voices = cls._read_dom_meta(tab, deadline)
                    return dict(title=data["title"][:160], seasons=seasons,
                                episodes=[dict(number=n, title=episodes[n]) for n in sorted(episodes)],
                                max_height=max_height, voices=voices)
            time.sleep(.25)
        raise RuntimeError("catalogue page is incomplete")
