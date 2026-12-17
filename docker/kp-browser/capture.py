"""Local playback pilot. The only capture source is the bundled test page."""

from base64 import b64decode
from collections import deque
import json
from math import ceil, isfinite
import os
import random
import re
import secrets
import select
import shutil
import signal
import socket
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from chrome_capture import CatalogueRateLimited, ChromeVideo, EpisodeNotFound, LoginRequired
from chrome_catalog import Catalog
import gpu_detect
from site_backoff import SITE_BACKOFF
from warm_pool import SharedWarmBrowser, launch_browser_entry
from chrome_lifecycle import (
    AUTOMATION_CONTROLLED_FLAG,
    acquire_profile_lock,
    prepare_profile_for_launch,
    terminate_chrome_process,
)
from chrome_session import ChromeSession
from local_hls import (ChromeSegmentInbox, HD_SEGMENT_BYTE_LIMIT, HlsRecoverable, ObservedHlsWindow,
                       RESOURCE_SLOTS, RollingHls, SEGMENT_BYTE_LIMIT, StreamingSegmentInbox,
                       UHD_SEGMENT_BYTE_LIMIT, rendition_dimensions_match)


IDLE_TIMEOUT = 180
PAUSE_IDLE = 600
SEGMENT = re.compile(r"segment-(\d{9})\.ts")
FIXTURE = Path(__file__).with_name("capture-fixture.html")
FIXTURE_VIDEOS = {
    "s1e8": FIXTURE.with_name("fixture.webm"),
    "s2e1": FIXTURE.with_name("fixture-second.webm"),
}
CHROME_ITEM = os.getenv("HOME_KP_CHROME_ITEM", "")
MAPPED_CATALOG = not CHROME_ITEM and os.getenv("HOME_KP_CAPTURE_MAPPED_CATALOG") == "1"
CHROME_PROFILE = os.getenv("HOME_KP_CHROME_PROFILE", "")
CHROME_CATALOG = os.getenv("HOME_KP_CHROME_CATALOG", "").strip()
CHROME_CATALOG_CACHE = os.getenv("HOME_KP_CHROME_CATALOG_CACHE", "").strip()
CATALOG_ONLY = os.getenv("HOME_KP_CHROME_CATALOG_ONLY") == "1"
CHROME_OUTPUT = os.getenv("HOME_KP_CHROME_OUTPUT", "720p")
NATIVE_HLS_PILOT = os.getenv("HOME_KP_NATIVE_HLS_PILOT") == "1"
CHROME_STREAM_PILOT = os.getenv("HOME_KP_CHROME_STREAM_PILOT") == "1"
TRACE_WEB = os.getenv("HOME_KP_CHROME_TRACE") == "1"
QUALITY_STABILITY_SECONDS = 1.2
QUALITY_STALL_SECONDS = 2.5
PLAYBACK_IDLE_SECONDS = max(0, int(os.environ.get("HOME_KP_PLAYBACK_IDLE_S", "300") or 0))
NATIVE_SKIP_PULSE = os.environ.get("HOME_KP_NATIVE_SKIP_PULSE", "1") != "0"
QUALITY_FRAGMENT_GRACE_SECONDS = 8
NATIVE_START_REANCHOR_SECONDS = 4
MAX_START_TIMEOUT = 105
OUTPUT_SIZES = {"720p": ("1440x1000", 1280, 720), "1080p": ("1920x1200", 1920, 1080),
                "2160p": ("3840x2160", 3840, 2160)}
if CHROME_OUTPUT not in OUTPUT_SIZES:
    raise SystemExit("invalid HOME_KP_CHROME_OUTPUT")
DEVICE_OUTPUTS = {0: CHROME_OUTPUT, 1080: "1080p", 2160: "2160p"}
DEFAULT_USE_WESTON = bool(os.environ.get("HOME_KP_CHROME_BACKEND") == "weston" and NATIVE_HLS_PILOT)
DEFAULT_CAPTURE_SIZE = (
    OUTPUT_SIZES["1080p"][0] if (NATIVE_HLS_PILOT and CHROME_OUTPUT == "2160p") else OUTPUT_SIZES[CHROME_OUTPUT][0]
)
catalog = (Catalog(os.environ.get("CHROMIUM", "chromium"), CHROME_CATALOG, CHROME_CATALOG_CACHE)
           if CHROME_CATALOG or CHROME_CATALOG_CACHE else None)
CHROME_EPISODES = frozenset(filter(None, os.getenv("HOME_KP_CHROME_EPISODES", "").split(",")))
if any(not re.fullmatch(r"s[1-9][0-9]{0,2}e[1-9][0-9]{0,3}", episode) for episode in CHROME_EPISODES):
    raise ValueError("invalid HOME_KP_CHROME_EPISODES")

def allowed_chrome_item(item):
    return type(item) is int and 1 <= item <= 999999999 and (MAPPED_CATALOG or str(item) == CHROME_ITEM)


def valid_mapped_episode(episode):
    match = re.fullmatch(r"s([1-9][0-9]{0,2})e([1-9][0-9]{0,3})", episode or "")
    return bool(match and 1 <= int(match[1]) <= 400 and 1 <= int(match[2]) <= 5000)

VOICES = [{"id": 0, "name": "Test 440 Hz"}, {"id": 1, "name": "Test 880 Hz"}]


_NATIVE_HLS_REASONS = {
    "source playlist does not declare a complete VOD timeline": "vod_missing_tags",
    "source playlist duration differs from Chrome": "vod_duration_mismatch",
    "quality change requires a new HLS generation": "quality_drift",
    "rendition change requires a new HLS generation": "rendition_change",
    "ambiguous_audio_match": "ambiguous_audio",
    "HLS selection missing or ambiguous": "selection_missing",
    "unsupported playlist for local sample": "unsupported_playlist_tag",
    "protected HLS is unsupported": "protected_hls",
    "too many expected Chrome segments": "inbox_expect_overflow",
    "position outside source playlist": "window_out_of_range",
    "sequence outside source playlist": "window_out_of_range",
    "source playlist no longer contains the requested window": "window_out_of_range",
}


def _classify_native_hls_reason(error):
    return _NATIVE_HLS_REASONS.get(str(error), "unknown_value_error")


class Capture:
    def __init__(self, device, ticket, voice=0, episode="s1e8", web_url=None, output=CHROME_OUTPUT, title="",
                 position_ms=0, restart=False, expected_duration_ms=0, allow_ac3=False):
        self.device = device
        self.ticket = ticket
        self.initial_voice = voice
        self.web_voices = []
        self.web_voice = voice
        self.initial_episode = episode
        self.web_episode = episode
        self.web_url = web_url
        target = re.fullmatch(r"https://kino\.watch/item/view/([1-9][0-9]{0,8})/s[0-9]+e[0-9]+", web_url or "")
        self.item = int(target[1]) if target else None
        self.title = title
        self.output = output
        self.initial_position_ms = max(0, int(position_ms))
        self.restart = bool(restart)
        self.expected_duration_ms = max(0, int(expected_duration_ms))
        self.allow_ac3 = bool(allow_ac3)
        self.quality_limit = OUTPUT_SIZES[output][1:] if output != "720p" else None
        self.quality_error = "capture_4k_unavailable" if output == "2160p" else "capture_1080p_unavailable"
        self.start_timeout = 105 if output != "720p" else 65
        self.web = None
        self.browser_process = None
        self.browser_profile = None
        self.profile_lock = None
        self._catalog_preempted = False
        self._warm_runtime_dir = None
        self._use_weston = False
        self._started_ok = False
        self._fatal_error = False
        self._reused_warm = False
        self._warm_at_home = False
        self.cancel = threading.Event()
        self.page_ready = threading.Event()
        self.ready = threading.Event()
        self.done = threading.Event()
        self.touched = time.monotonic()
        self.directory = None
        self.processes = []
        self.error = "capture_unavailable"
        self.preparation = "browser" if web_url else "video"
        self.subscription_days = None
        self.control_lock = threading.Lock()
        self.command = None
        self.sample = None
        self.encoder = None
        self.native_hls = None
        self.native_window = None
        self.native_master = None
        self.native_hls_reason = None
        self.native_hls_metrics = None
        self.native_reset_sequence = None
        self.native_seek_started = None
        self.native_seek_resume_attempted = None
        self.native_seek_time = None
        self.native_audio_trace = None
        self.native_previous = None
        self.episode_attempted = None
        self.native_episode_position = None
        self.native_episode_audio_retry = None
        self.native_start_quality_retry = False
        self.native_start_drift_at = None
        self.held = False
        self.held_first_media_at = None
        self.native_invalidated_generation = None
        self.hls_min_target_duration = 1
        self.hls_recoveries = deque(maxlen=4)
        self.generation = 0
        self.published_generation = 0
        self.capture_env = None
        self.generation_position = 0
        self.client_cursor = {}
        self.command_error = None
        self.episode_stage = None
        self.live_stall_seek_at = {}
        self.last_window_advance_at = None
        self.live_stall_state = {}
        self.unexpected_pause_state = {}
        self.native_pending_since = {}
        self.native_pending_retry = set()
        self.missing_video_since = None
        self.generation_start_offset = None
        self.encoder_end_at = None
        self.quality_lost_at = None
        self.source_size = None
        self.start_wall = time.monotonic()
        self.phase_ms = {}
        self._stage0_timeout_logged = False
        self._stage0_summary_logged = False

    def _mark_phase(self, name, started):
        self.phase_ms[name] = round((time.perf_counter() - started) * 1000.0, 2)

    def _collect_native_hls_metrics(self):
        metrics = {}
        window = self.native_window
        if window is not None and getattr(window, "publisher", None) is not None:
            metrics["window_dims"] = list(window.publisher.dimensions)
        web = self.web
        if web is not None:
            try:
                sample = web.sample()
                if isinstance(sample, dict):
                    metrics["sample_dims"] = [sample.get("width"), sample.get("height")]
                    metrics["chrome_dur"] = sample.get("duration")
            except Exception:
                pass
            try:
                inbox = getattr(web, "segment_inbox", None)
                if inbox is not None and hasattr(inbox, "expected"):
                    metrics["inbox_expect_len"] = len(inbox.expected)
            except Exception:
                pass
            try:
                observed = web.find_observed_master()
                if observed is not None:
                    _, (_, _, video, audio) = observed
                    metrics["video_dur"] = round(sum(s.duration for s in video), 3) if video else None
                    metrics["audio_dur"] = round(sum(s.duration for s in audio), 3) if audio else None
                master_url = self.native_master
                playlists = getattr(web, "observed_playlists", None)
                if master_url and isinstance(playlists, dict) and window is not None:
                    renditions = getattr(window, "renditions", None)
                    for key, label in (("video", "video"), ("audio", "audio")):
                        uri = getattr(renditions, key, None)
                        raw = playlists.get(uri) if uri else None
                        if isinstance(raw, str):
                            metrics[f"{label}_has_vod_tag"] = "#EXT-X-PLAYLIST-TYPE:VOD" in raw
                            metrics[f"{label}_has_endlist"] = "#EXT-X-ENDLIST" in raw
            except Exception:
                pass
        return metrics

    def emit_stage0_telemetry(self, event, *, exc=None, probe_web=True):
        if event == "readiness_timeout" and self._stage0_timeout_logged:
            return
        if event == "readiness_timeout":
            self._stage0_timeout_logged = True
        if event == "playback_summary":
            if self._stage0_summary_logged:
                return
            self._stage0_summary_logged = True
        payload = {
            "event": event,
            "stage": self.preparation,
            "output": self.output,
            "touched_age_s": round(time.monotonic() - self.touched, 3),
            "elapsed_s": round(time.monotonic() - self.start_wall, 3),
            "phase_ms": dict(self.phase_ms),
        }
        if event != "start_ok":
            payload["error_code"] = self.error
        if self.native_hls_reason is not None:
            payload["native_hls_reason"] = self.native_hls_reason
        if self.native_hls_metrics is not None:
            payload["native_hls_metrics"] = self.native_hls_metrics
        if exc is not None:
            payload["exc_type"] = type(exc).__name__
        window = self.native_window
        if window is not None:
            payload["window_readiness"] = window.readiness()
        web = self.web
        if web is not None:
            stage0_getter = getattr(web, "stage0_telemetry", None)
            if callable(stage0_getter):
                payload["telemetry"] = stage0_getter()
            if probe_web:
                for key, fn in (
                    ("hls_readiness", web.hls_readiness),
                    ("web_readiness", web.readiness),
                ):
                    try:
                        payload[key] = fn()
                    except Exception as probe_error:
                        payload[key] = {"exc_type": type(probe_error).__name__}
                if self.quality_limit:
                    try:
                        raw_q = web.select_quality(*self.quality_limit, request=False) or {}
                        payload["quality"] = {
                            k: raw_q.get(k)
                            for k in ("supported", "width", "height", "selected", "selectedHeight", "auto", "engineManual")
                        }
                    except Exception as probe_error:
                        payload["quality"] = {"exc_type": type(probe_error).__name__}
        print(f"Stage0 {event}: {json.dumps(payload, sort_keys=True)}", flush=True)

    def control(self, sequence, action, position, playing=False, voice=None, episode=None):
        with self.control_lock:
            if action in ("seek", "selectAudio") and (not self.sample or position > self.sample["duration"]):
                return {"error": "playback_position"}, 400
            if self.command and sequence < self.command["sequence"]:
                return {"error": "command_superseded"}, 409
            command = {"sequence": sequence, "action": action, "position": position, "playing": playing, "voice": voice, "episode": episode}
            if self.command and sequence == self.command["sequence"] and command != self.command:
                return {"error": "command_conflict"}, 409
            self.command = command
            self.command_error = None
            self.held = False
            self.held_first_media_at = None
            self.touched = time.monotonic()
        if action == "openEpisode":
            timeout = 48 if self.web_url else 22
        elif action in ("seek", "selectAudio"):
            timeout = 35 if self.web_url and NATIVE_HLS_PILOT and self.output == "2160p" else 22
        else:
            timeout = 4
        until = time.monotonic() + timeout
        while time.monotonic() < until and not self.cancel.wait(0.05) and not self.done.is_set():
            with self.control_lock:
                if self.command["sequence"] != sequence:
                    return {"error": "command_superseded"}, 409
                if self.command_error and self.command_error[0] == sequence:
                    _, err_code, http_status = self.command_error
                    return {"error": err_code}, http_status
                if self.sample and self.sample["sequence"] == sequence:
                    if action not in ("seek", "selectAudio", "openEpisode") or self.published_generation == sequence:
                        result = {**self.sample, "generation": self.published_generation}
                        if action in ("seek", "selectAudio", "openEpisode"):
                            result["position"] = self.generation_position
                            if self.generation_start_offset is not None:
                                result["start_offset"] = self.generation_start_offset
                        return result, 200
        if TRACE_WEB:
            with self.control_lock:
                acknowledged = self.sample and self.sample["sequence"] == sequence
                published = self.published_generation
            print("Chrome command deadline:", action, "sequence", sequence, "acknowledged", bool(acknowledged),
                  "published_generation", published, flush=True)
        return {"error": "command_unconfirmed"}, 504

    def exchange(self, sample):
        with self.control_lock:
            if not self.sample or sample["sequence"] >= self.sample["sequence"]:
                self.sample = sample
            if self.command and self.command["sequence"] > sample["sequence"]:
                return self.command
            return {}

    def process(self, args, env, **kwargs):
        if self.cancel.is_set():
            raise RuntimeError("cancelled")
        process = subprocess.Popen(args, env=env, start_new_session=True, **kwargs)
        self.processes.append(process)
        return process

    def wait_for(self, condition, timeout):
        end = time.monotonic() + timeout
        while not self.cancel.is_set() and time.monotonic() < end:
            if any(process.poll() is not None for process in self.processes):
                raise RuntimeError("child exited")
            if condition():
                return
            self.cancel.wait(0.1)
        raise RuntimeError("cancelled" if self.cancel.is_set() else "readiness timeout")

    def start_processes(self, directory):
        profile = Path(CHROME_PROFILE) if self.web_url else directory / "chrome"
        if self.web_url:
            self.capture_size = OUTPUT_SIZES["1080p"][0] if (NATIVE_HLS_PILOT and self.output == "2160p") else OUTPUT_SIZES[self.output][0]
        else:
            self.capture_size = "1280x720"
        use_weston = bool(self.web_url and os.environ.get("HOME_KP_CHROME_BACKEND") == "weston" and NATIVE_HLS_PILOT)
        self._use_weston = use_weston
        self.skip_pulse = bool(self.web_url and NATIVE_HLS_PILOT and NATIVE_SKIP_PULSE)
        self._reused_warm = False
        self._warm_at_home = False
        env = None
        if self.web_url:
            if not profile.is_absolute() or not (profile / "Local State").is_file():
                raise LoginRequired("Chrome pilot profile unavailable")
            if catalog is not None:
                if not catalog.preempt(12.0):
                    self.error = "chrome_profile_busy"
                    raise RuntimeError("Chrome pilot profile is busy with catalogue")
                self._catalog_preempted = True
            warm = pool.pop_warm_playback(self.capture_size, use_weston, skip_pulse=self.skip_pulse)
            if warm is not None:
                try:
                    warm["tab"].evaluate("location.href", call_timeout=1.5)
                    self.profile_lock = warm["fd"]
                    self.browser_process = warm["browser"]
                    self.processes = warm["processes"]
                    self.web = warm["tab"]
                    self._warm_runtime_dir = warm["runtime_dir"]
                    self.browser_profile = profile
                    self._warm_at_home = bool(warm.get("at_home"))
                    if warm.get("env"):
                        env = dict(warm["env"])
                    self.web.prepare_for_reuse()
                    self._reused_warm = True
                except Exception:
                    pool._destroy_warm(warm)
            if not self._reused_warm:
                self.lock_web_profile(profile, preempt_catalog=False)
        if env is None:
            env = os.environ.copy()
        if not self._reused_warm:
            if self.web_url:
                runtime = Path(tempfile.mkdtemp(prefix="kp-rt-"))
                os.chmod(runtime, 0o700)
                self._warm_runtime_dir = runtime
            else:
                runtime = directory / "runtime"
                runtime.mkdir(mode=0o700)
            env["XDG_RUNTIME_DIR"] = str(runtime)
            skip_pulse = bool(self.web_url and NATIVE_HLS_PILOT and NATIVE_SKIP_PULSE)
            if not skip_pulse:
                env.update(PULSE_RUNTIME_PATH=str(runtime / "pulse"), PULSE_SINK="capture")
            if use_weston:
                w_width, w_height = self.capture_size.split("x", 1)
                wayland_socket = f"wayland-kp-{os.getpid()}-{int(time.monotonic() * 1000)}"
                self.process(["weston", "--backend=headless-backend.so", f"--width={w_width}", f"--height={w_height}",
                              f"--socket={wayland_socket}", "--idle-time=0"], env)
                self.wait_for(lambda: (runtime / wayland_socket).exists(), 5)
                env["WAYLAND_DISPLAY"] = wayland_socket
            else:
                xvfb = self.process(["Xvfb", "-displayfd", "1", "-nolisten", "tcp", "-screen", "0", self.capture_size + "x24"],
                                    env, stdout=subprocess.PIPE)
                with xvfb.stdout as display:
                    self.wait_for(lambda: select.select([display], [], [], 0)[0], 5)
                    number = display.readline().decode().strip()
                if not number.isdecimal():
                    raise RuntimeError("display unavailable")
                env["DISPLAY"] = ":" + number
            if not skip_pulse:
                self.process(["pulseaudio", "-n", "--daemonize=no", "--use-pid-file=false", "--exit-idle-time=-1",
                              "--load=module-native-protocol-unix",
                              "--log-level=error", "--load=module-null-sink sink_name=capture rate=48000"], env)
                self.wait_for(lambda: subprocess.run(["pactl", "list", "short", "sinks"], env=env,
                                                     capture_output=True, timeout=1).stdout.find(b"\tcapture\t") >= 0, 5)
            if not use_weston:
                self.process(["openbox"], env)
            url = "about:blank" if self.web_url else f"http://127.0.0.1:8091/fixture/{self.ticket}"
            browser_args = (["--remote-debugging-port=0"] if self.web_url
                            else ["--autoplay-policy=no-user-gesture-required"])
            self.browser_profile = profile
            anti_detect = [AUTOMATION_CONTROLLED_FLAG] if self.web_url else []
            gpu_args = gpu_detect.build_browser_gpu_args(use_weston, env)
            self.browser_process = self.process([os.environ.get("CHROMIUM", "chromium"), "--no-sandbox", "--disable-dev-shm-usage",
                          "--disable-background-networking", "--no-first-run", "--password-store=basic", "--disable-features=Translate", *anti_detect, *gpu_args,
                          "--kiosk", f"--window-size={self.capture_size.replace('x', ',')}", f"--user-data-dir={profile}", *browser_args, url],
                         env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.capture_env = env
        if self.web_url:
            self.open_web(profile)
        else:
            self.wait_for(self.page_ready.is_set, 12)
            self.wait_for(lambda: self.sample is not None, 3)
        with self.control_lock:
            self.generation_position = self.sample["position"]
        if self.web and NATIVE_HLS_PILOT:
            self.error = "native_hls_unavailable"
            t_native = time.perf_counter()
            try:
                self.prepare_native_start()
                self._mark_phase("prepare_native_start", t_native)
            except RuntimeError as error:
                self._mark_phase("prepare_native_start", t_native)
                if str(error) == "readiness timeout":
                    self.emit_stage0_telemetry("readiness_timeout", exc=error, probe_web=True)
                raise
        else:
            self.start_encoder(0)
        if self.web:
            self.emit_stage0_telemetry("start_ok", probe_web=False)

    def prepare_native_start(self):
        started_at = time.monotonic()
        retry_at = started_at + 10.0
        reanchor_attempts = 0
        l1_tried = False
        l2_tried = False

        def ready():
            nonlocal reanchor_attempts, retry_at, l1_tried, l2_tried
            if self.poll_native_hls(0, self.generation_position):
                return True
            window = self.native_window
            if window is None:
                return False
            elapsed = time.monotonic() - started_at
            missing = window.missing_prefix_target()
            if elapsed >= 2.5 and not l1_tried and missing is not None:
                l1_tried = True
                self.web.flush_hls_and_seek(missing[2], track=missing[0], playing=True)
                return False
            if elapsed >= 6.0 and not l2_tried and missing is not None:
                l2_tried = True
                self.web.flush_hls_and_seek(max(0.0, missing[2] - 1.0), track=missing[0], playing=True)
                return False
            if time.monotonic() < retry_at:
                return False
            view = self.web.sample()
            if (not view or not view["ready"] or view["paused"] or view["ended"]
                    or (view["width"], view["height"]) != window.publisher.dimensions):
                return False
            if reanchor_attempts < 2:
                reanchored = window.follow_startup_position(view["position"])
                reanchor_attempts += 1
                retry_at = time.monotonic() + 2.0
                if reanchored:
                    if TRACE_WEB:
                        print("Chrome HLS startup anchor:", round(view["position"], 3), flush=True)
                    if self.poll_native_hls(0, view["position"]):
                        return True
            return False

        self.wait_for(ready, 20 if self.output == "2160p" else 15)

    def lock_web_profile(self, profile, *, preempt_catalog=True):
        if not profile.is_absolute() or not (profile / "Local State").is_file():
            raise LoginRequired("Chrome pilot profile unavailable")
        if preempt_catalog and catalog is not None:
            if not catalog.preempt(12.0):
                self.error = "chrome_profile_busy"
                raise RuntimeError("Chrome pilot profile is busy with catalogue")
            self._catalog_preempted = True
        try:
            fd = acquire_profile_lock(profile, wait_seconds=10.0, cancel=self.cancel)
        except BlockingIOError as error:
            self.error = "chrome_profile_busy"
            raise RuntimeError("Chrome pilot profile is already in use") from error
        self.profile_lock = fd
        prepare_profile_for_launch(profile)

    def open_web(self, profile):
        if not self._reused_warm:
            def attach():
                try:
                    self.web = ChromeVideo(profile, blank=True)
                    return True
                except (OSError, RuntimeError):
                    return False

            t0 = time.perf_counter()
            self.wait_for(attach, 8)
            self._mark_phase("attach", t0)
        # Subscribe CDP observers on about:blank before any site navigation.
        self.web.catalogue_network = True
        if NATIVE_HLS_PILOT:
            segment_limit = {"2160p": UHD_SEGMENT_BYTE_LIMIT, "1080p": HD_SEGMENT_BYTE_LIMIT}.get(
                self.output, SEGMENT_BYTE_LIMIT)
            storage_limit = (384 * 1024 * 1024) if self.output == "2160p" else (192 * 1024 * 1024)
            self.web.max_observed_segment_bytes = (256 * 1024 * 1024) if self.output == "2160p" else (128 * 1024 * 1024)
            inbox_type = StreamingSegmentInbox if CHROME_STREAM_PILOT else ChromeSegmentInbox
            inbox_opts = {"max_segments": 64, "buffer_unselected": True, "max_body_bytes": segment_limit}
            if CHROME_STREAM_PILOT:
                inbox_opts["storage_limit"] = storage_limit
            self.web.enable_segment_inbox(inbox_type(**inbox_opts))
        else:
            self.web.enable_catalogue_network()
        if self._reused_warm:
            try:
                self.web.call("Network.setBlockedURLs", urls=[])
            except Exception:
                pass
        self.error = 'chrome_navigation_unavailable'
        already_home = bool(self._reused_warm and self._warm_at_home and self.web.is_on_home())
        if self.title:
            if not already_home:
                if self.web.call("Page.navigate", url='https://kino.watch/').get("errorText"):
                    self.web.check_catalogue_rate_limit()
                    raise RuntimeError("Chrome navigation failed")
        else:
            if already_home:
                self.web.open_episode(self.web_url)
            elif self.web.call("Page.navigate", url=self.web_url).get("errorText"):
                self.web.check_catalogue_rate_limit()
                raise RuntimeError("Chrome navigation failed")
        if self.title:
            t_nav = time.perf_counter()
            self.preparation = "card"
            try:
                self.web.find_item_link(self.item, self.title, self.wait_for)
            except (LoginRequired, CatalogueRateLimited):
                raise
            except RuntimeError as err:
                if not self.web_url:
                    raise
                print(f"Chrome navigation: search fallback to direct URL ({err})", flush=True)
                self.web.open_episode(self.web_url)
            if TRACE_WEB:
                print('Chrome navigation: search result selected', flush=True)
            path = f'/item/view/{self.item}/{self.web_episode}'
            root = f'/item/view/{self.item}'
            self.wait_for(lambda: any(self.web.on_episode_page(p) for p in (root, root + '/', root + '/s0e1', root + '/s1e1')), 8)
            if not self.web.on_episode_page(path):
                if self.web_episode not in ('s0e1', 's1e1'):
                    season_path = path.rsplit('e', 1)[0] + 'e1'
                    if not self.web.on_episode_page(season_path):
                        self.preparation = "season"
                        self.web.open_episode('https://kino.watch' + season_path)
                        self.wait_for(lambda: self.web.on_episode_page(season_path), 8)
                if not self.web.on_episode_page(path):
                    self.preparation = "episode"
                    self.web.open_episode(self.web_url)
                    self.wait_for(lambda: self.web.on_episode_page(path), 8)
            self._mark_phase("navigation", t_nav)
        elif self.item is not None:
            self.wait_for(lambda: self.web.on_episode_page(f'/item/view/{self.item}/{self.web_episode}'), 8)
        self.preparation = "video"
        self.subscription_days = self.web.subscription_days()
        self.error = "chrome_player_control_unavailable"
        t_play = time.perf_counter()
        self.wait_for(self.start_web_video, 20)
        self._mark_phase("start_web_video", t_play)
        self.error = "chrome_video_not_ready"
        check_play = time.monotonic() + 5

        def playing():
            nonlocal check_play
            if self.sample_web(0, playing=True):
                return True
            if check_play is not None and time.monotonic() >= check_play:
                check_play = None
                state = self.web.readiness() or {}
                if state.get("limit"):
                    self.error = "device_limit"
                    raise RuntimeError("device_limit")
                if state.get("access"):
                    self.error = "no_access"
                    raise RuntimeError("no_access")
                if (state.get("paused") and state.get("ready") == 0 and state.get("network") in (0, 1, 2)
                        and not state.get("alerts") and not state.get("error")):
                    if self.start_web_video():
                        print("Chrome startup: Play retried before media load", flush=True)
            return False

        t_ready = time.perf_counter()
        try:
            self.wait_for(playing, 30 if self.output == "2160p" else 20)
            self._mark_phase("initial_playing", t_ready)
        except RuntimeError as error:
            self._mark_phase("initial_playing", t_ready)
            if str(error) == "readiness timeout":
                self.emit_stage0_telemetry("readiness_timeout", exc=error, probe_web=True)
            raise
        if NATIVE_HLS_PILOT:
            self.web.collect_observed_playlists()
        duration = float((self.sample or {}).get("duration") or 0.0)
        current_pos = float((self.sample or {}).get("position") or 0.0)
        target_s = 0.0 if self.restart else self.initial_position_ms / 1000.0
        target_s = min(target_s, max(0.0, duration - 1.0)) if duration > 2.0 else 0.0
        will_seek = not (target_s == 0.0 and current_pos <= 1.5)
        self.web_voices = self.web.voices(allow_ac3=self.allow_ac3)
        if self.web_voices:
            if catalog and self.item is not None:
                catalog.cache_voices(self.item, self.initial_episode != "s0e1", self.web_voices)
            ids = {track["id"] for track in self.web_voices}
            default_voice = next((track["id"] for track in self.web_voices if track.get("lang") in ("ru", "rus")),
                                 self.web_voices[0]["id"])
            target = self.initial_voice if self.initial_voice in ids else default_voice
            if self.sample.get("audio") != str(target):
                self.error = "capture_audio_unavailable"
                if not self.web.command("selectAudio", None, False, target):
                    raise RuntimeError("initial audio unavailable")
                self.wait_for(lambda: self.sample_web(0, playing=False, voice=target), 6)
                if not will_seek:
                    self.web.command("resume", None, True)
                    self.wait_for(lambda: self.sample_web(0, playing=True, voice=target), 5)
        if not NATIVE_HLS_PILOT:
            self.error = "chrome_fullscreen_unavailable"
            self.wait_for(lambda: self.web.fullscreen(), 4)
        # Isolate position before selecting HD/4K quality so initial segments load at target.
        if will_seek:
            self.error = "chrome_episode_seek_unavailable"
            if not self.web.command("seek", target_s, False):
                raise RuntimeError("Chrome could not position episode")

            def positioned():
                if not self.sample_web(0, playing=False):
                    return False
                pos = self.sample["position"]
                return pos <= 1.5 if target_s == 0 else abs(pos - target_s) <= 1.5

            self.wait_for(positioned, 8)
        if NATIVE_HLS_PILOT:
            try:
                self.web.prime_startup_expect(target_s)
            except Exception:
                pass
        self.error = self.quality_error
        t_qual = time.perf_counter()
        self.apply_web_quality(timeout=60 if self.output == "2160p" else 40, restore_play=True)
        self._mark_phase("apply_quality", t_qual)
        self.error = "chrome_video_not_ready"
        t_conf = time.perf_counter()
        self.confirm_web_playback()
        self._mark_phase("confirm_playback", t_conf)
        if self.subscription_days is None:
            # The site's subscription badge can appear after the player page hydrates.
            self.subscription_days = self.web.subscription_days()
        self.sample_web(0)
        if catalog and self.item is not None:
            h = self._normalized_capture_height()
            catalog.cache_voices(self.item, self.initial_episode != "s0e1", self.web_voices, max_height=h)
        self._started_ok = True
        self.error = "capture_unavailable"

    def _normalized_capture_height(self):
        w, h = self.source_size or ((self.sample or {}).get("width", 0), (self.sample or {}).get("height", 0))
        if not w and not h:
            w, h = OUTPUT_SIZES[self.output][1:]
        if w >= 3800 or h >= 2100:
            return 2160
        if w >= 1900 or h >= 1000:
            return 1080
        if w >= 1200 or h >= 700:
            return 720
        return 480 if (w > 0 or h > 0) else None

    def start_web_video(self):
        result = self.web.start_playing()
        if result == "login":
            raise LoginRequired("Chrome session needs sign-in")
        return result is True

    def confirm_web_playback(self):
        # A rendition change may leave the media element paused even though
        # initial Play already succeeded. Confirm movement before publishing HLS.
        first = self.web.sample()
        if (self.quality_limit is None and first and first["paused"] and not first["ended"]
                and not (self.web.readiness() or {}).get("alerts")):
            self.start_web_video()
        anchor = None

        def advancing():
            nonlocal anchor
            view = self.web.sample()
            if not view or view["paused"] or not view["ready"] or view["ended"]:
                return False
            if self.source_size and (view["width"], view["height"]) != self.source_size:
                return False
            if anchor is None:
                anchor = view["position"]
            return view["position"] > anchor + .2

        try:
            self.wait_for(advancing, 6)
        except RuntimeError as error:
            if str(error) == "readiness timeout":
                self.emit_stage0_telemetry("readiness_timeout", exc=error, probe_web=True)
            raise

    def apply_web_quality(self, timeout=8, restore_play=False):
        if self.quality_limit is None:
            return
        quality = self.web.select_quality(*self.quality_limit) or {}
        view = None
        started = time.monotonic()
        next_check = started + 2
        deadline = started + timeout
        measure_fragment = NATIVE_HLS_PILOT and self.output == "2160p" and timeout >= 40
        fragment_before_deadline = None
        requests = 1 if quality.get("supported") else 0
        resume_after = started + 2
        resumed = False
        stable_since = None
        stable_size = None
        stalled_since = None
        stalled_size = None
        stalled_position = None
        refreshed = False
        buffered_seek_retried = False
        stability_seconds = random.uniform(1.0, 1.4)
        stall_seconds = random.uniform(2.0, 3.0)

        def native_quality():
            nonlocal quality, view, next_check, requests, resumed, resume_after, stable_since, stable_size
            nonlocal stalled_since, stalled_size, stalled_position, refreshed, fragment_before_deadline
            nonlocal buffered_seek_retried
            view = self.web.sample()
            now = time.monotonic()
            check_quality = now >= next_check
            if check_quality:
                if NATIVE_HLS_PILOT:
                    self.web.collect_observed_playlists()
                quality = self.web.select_quality(*self.quality_limit, request=False) or {}
                desired = (quality.get("width"), quality.get("height"))
                selected = (quality.get("selected"), quality.get("selectedHeight"))
                if requests < 3 and quality.get("supported") and (
                        selected != desired or quality.get("auto") is not False or quality.get("engineManual") is False):
                    quality = self.web.select_quality(*self.quality_limit) or {}
                    requests += 1
                next_check = now + 2
                if measure_fragment and fragment_before_deadline is None and now >= deadline - 5:
                    fragment_before_deadline = self.quality_fragment_progress()
            desired = (quality.get("width"), quality.get("height"))
            if (view and view["ready"] and quality.get("supported") and quality.get("auto") is False
                    and quality.get("engineManual") is not False
                    and rendition_dimensions_match((view["width"], view["height"]), desired)
                    and (quality.get("selected"), quality.get("selectedHeight")) == desired
                    and (not restore_play or not view["paused"])):
                if stable_since is None or stable_size != desired:
                    stable_since, stable_size = now, desired
                if now - stable_since >= stability_seconds:
                    # Check the manual menu selection again after the decoded frames have settled.
                    confirmed = self.web.select_quality(*self.quality_limit, request=False) or {}
                    if (confirmed.get("auto") is False and confirmed.get("supported")
                            and confirmed.get("engineManual") is not False
                            and (confirmed.get("selected"), confirmed.get("selectedHeight")) == desired
                            and (confirmed.get("width"), confirmed.get("height")) == desired):
                        self.source_size = (view["width"], view["height"])
                        print(f"Chrome capture source: {view['width']}x{view['height']}", flush=True)
                        return True
                    quality = confirmed
                    stable_since = None
            else:
                stable_since = None
            if (NATIVE_HLS_PILOT and (not refreshed or not buffered_seek_retried) and view and not view["ended"]
                    and quality.get("supported") and quality.get("auto") is False
                    and quality.get("engineManual") is True
                    and (quality.get("selected"), quality.get("selectedHeight")) == desired
                    and (not view["ready"] or (view["width"], view["height"]) != desired)):
                if (stalled_since is None or stalled_size != desired
                        or abs(view["position"] - stalled_position) >= .1):
                    stalled_since, stalled_size, stalled_position = now, desired, view["position"]
                if check_quality and now - stalled_since >= stall_seconds:
                    if not buffered_seek_retried and self.web.retry_buffered_quality_seek(*desired):
                        buffered_seek_retried = True
                        stalled_since = now
                        print(f"Chrome capture: retrying seek inside buffered {desired[0]}x{desired[1]}",
                              flush=True)
                    elif not refreshed:
                        retry = self.web.refresh_selected_quality(*desired)
                        refreshed = retry is not None
                        if retry:
                            resumed = False
                            resume_after = now + 2
                            print(f"Chrome capture: retrying buffered quality {desired[0]}x{desired[1]}",
                                  flush=True)
            else:
                stalled_since = None
            if (restore_play and not resumed and view and view["paused"] and not view["ended"]
                    and now >= resume_after and (not NATIVE_HLS_PILOT or view["ready"])):
                resumed = True
                if not (self.web.readiness() or {}).get("alerts"):
                    if NATIVE_HLS_PILOT:
                        self.web.command("resume", None, True)
                    else:
                        self.start_web_video()
            return False

        try:
            try:
                self.wait_for(native_quality, timeout)
            except RuntimeError as error:
                if str(error) != "readiness timeout" or fragment_before_deadline is None:
                    raise
                fragment = self.quality_fragment_progress()
                if fragment is None or fragment[:2] != fragment_before_deadline[:2] or fragment[2] <= fragment_before_deadline[2]:
                    raise
                if fragment[2] < fragment[3] * .7:
                    raise
                if TRACE_WEB:
                    print("Chrome quality fragment still downloading:", fragment, flush=True)
                self.wait_for(native_quality, QUALITY_FRAGMENT_GRACE_SECONDS)
        except RuntimeError as error:
            if str(error) == "readiness timeout":
                decoded = {key: view[key] for key in ("width", "height", "paused", "position", "ready")} if view else None
                print(f"Chrome {self.output} unavailable: decoded={decoded} quality={self.web.select_quality(*self.quality_limit, request=False)}",
                      flush=True)
                if TRACE_WEB:
                    print("Chrome quality readiness:", self.web.quality_readiness(), flush=True)
            raise

    def quality_fragment_progress(self):
        state = self.web.quality_readiness() or {}
        video = state.get("video") or {}
        level, sequence, loaded, total = (video.get(key) for key in ("level", "sequence", "loaded", "total"))
        if (video.get("state") == "FRAG_LOADING" and level == state.get("manualLevel")
                and all(type(value) is int for value in (level, sequence, loaded, total))
                and 0 < loaded < total):
            return level, sequence, loaded, total
        return None

    def sample_web(self, sequence, position=None, playing=None, voice=None, native=False, view=None):
        if view is None:
            view = self.web.sample()
        if not view or view["path"] != f"/item/view/{self.item}/{self.web_episode}":
            return False
        if TRACE_WEB:
            state = (view["paused"], view["ready"], view["width"], view["ended"])
            if state != getattr(self, "trace_state", None):
                self.trace_state = state
                print(f"Chrome state: seq={sequence} t={view['position']:.3f} "
                      f"paused={state[0]} ready={state[1]} width={state[2]} ended={state[3]}", flush=True)
        if position is not None and abs(view["position"] - position) > 1:
            return False
        if playing is not None and (not view["ready"] or view["paused"] == playing):
            return False
        if native and self.source_size and (view["width"], view["height"]) != self.source_size:
            return False
        if voice is not None and str(view.get("audio")) != str(voice):
            return False
        if view.get("audio") is not None:
            self.web_voice = next((t["id"] for t in self.web_voices if str(t["id"]) == str(view["audio"])), self.web_voice)
        self.exchange(dict(view, sequence=sequence, voice=self.web_voice, episode=self.web_episode, voices=self.web_voices))
        return True

    def poll_web(self):
        with self.control_lock:
            sequence = self.sample["sequence"]
            command = self.command
        if not command or command["sequence"] <= sequence:
            matched = self.sample_web(sequence)
            if matched:
                self.missing_video_since = None
                if self.source_size:
                    with self.control_lock:
                        view = self.sample
                    if view["ended"] or not view["ready"] or (view["width"], view["height"]) == self.source_size:
                        self.quality_lost_at = None
                    elif self.quality_lost_at is None:
                        self.quality_lost_at = time.monotonic()
                    elif time.monotonic() - self.quality_lost_at >= 4:
                        self.error = self.quality_error
                        raise RuntimeError(f"source resolution changed to {view['width']}x{view['height']} during capture")
            else:
                try:
                    missing = bool(self.web.evaluate(
                        "location.origin === 'https://kino.watch' && !location.pathname.startsWith('/user/login') "
                        "&& !document.querySelector('video')"
                    ))
                except (OSError, RuntimeError):
                    missing = False
                if missing:
                    now = time.monotonic()
                    if self.missing_video_since is None:
                        self.missing_video_since = now
                    elif now - self.missing_video_since >= 15.0:
                        self.error = "capture_ended"
                        raise RuntimeError("web video missing")
                else:
                    self.missing_video_since = None
            return
        action = command["action"]
        if (NATIVE_HLS_PILOT and action in ("seek", "selectAudio", "openEpisode")
                and self.native_reset_sequence != command["sequence"]):
            if action == "openEpisode":
                self.native_episode_position = None
                if self.native_previous is not None:
                    shutil.rmtree(self.native_previous.directory)
                    self.native_previous = None
                if self.native_window is not None and self.native_window.publisher is not self.native_hls:
                    shutil.rmtree(self.native_window.publisher.directory)
                self.native_window = None
            elif action == "seek":
                self.web.expect_seek_anchors(self.native_window, command["position"])
            else:
                self.web.seek_anchor_urls.clear()
            self.native_reset_sequence = command["sequence"]
        if TRACE_WEB and command["sequence"] != getattr(self, "trace_command", None):
            self.trace_command = command["sequence"]
            print(f"Chrome command: seq={self.trace_command} action={action}", flush=True)
        if action == "openEpisode":
            if self.episode_attempted == command["sequence"]:
                return
            self.episode_attempted = command["sequence"]
            try:
                self.switch_web_episode(command)
            except RuntimeError as error:
                with self.control_lock:
                    self.command_error = (command["sequence"], "episode_switch_failed", 502)
                if str(error) != "readiness timeout":
                    raise
                print("Chrome episode readiness timed out:", command["episode"], self.episode_stage, flush=True)
            return
        reposition = action in ("seek", "selectAudio")
        position = command["position"] if reposition else None
        voice = command["voice"] if action == "selectAudio" else None
        playing = action == "resume" or (reposition and command["playing"])
        if NATIVE_HLS_PILOT and reposition and (playing or voice is not None):
            self.seek_native_playing(command, voice, playing=playing)
            return
        if self.web.command(action, None if voice is not None else position, playing and not reposition, voice):
            try:
                if voice is not None:
                    self.wait_for(lambda: self.web_audio_ready(voice), 6)
                    self.web.command("seek", position, False)
                if reposition:
                    self.wait_for(lambda: self.web_audio_ready(voice, position), 6)
                if reposition and playing:
                    self.web.command("resume", None, True)
                self.wait_for(lambda: self.sample_web(command["sequence"],
                    position if not playing else None, playing, voice, native=reposition), 8)
                if action == "resume":
                    self.last_window_advance_at = time.monotonic()
                    self.live_stall_state.pop(self.generation, None)
                    self.unexpected_pause_state.pop(self.generation, None)
            except RuntimeError as error:
                if str(error) != "readiness timeout":
                    raise
                if TRACE_WEB:
                    print("Chrome command not ready:", action, self.web.readiness(), flush=True)

    def seek_native_playing(self, command, voice, *, playing=True):
        sequence, position = command["sequence"], command["position"]
        if self.native_seek_started != sequence:
            action = "selectAudio" if voice is not None else "seek"
            args = (action, position, playing) if voice is None else (action, position, playing, voice)
            if not self.web.command(*args):
                return
            self.native_seek_started = sequence
            self.native_seek_time = time.monotonic()
        view = self.web.sample()
        elapsed = time.monotonic() - self.native_seek_time
        if TRACE_WEB and voice is not None and elapsed >= 8 and self.native_audio_trace != sequence:
            self.native_audio_trace = sequence
            print("Chrome audio readiness:", "selected", bool(view and str(view.get("audio")) == str(voice)),
                  self.web.quality_readiness(), flush=True)
        allowed_drift = elapsed if playing else 0
        tolerance = 2 if playing and voice is not None else 1
        if view and position - tolerance <= view["position"] <= position + allowed_drift + tolerance:
            if (playing and (view["ready"] or elapsed >= 2) and view["paused"] and not view["ended"]
                    and self.native_seek_resume_attempted != sequence):
                # The web player may pause again while replacing its media buffer.
                self.native_seek_resume_attempted = sequence
                self.web.command("resume", None, True)
                return
            self.sample_web(sequence, playing=playing, voice=voice, native=True, view=view)

    def switch_web_episode(self, command):
        episode = command["episode"]
        path = f"/item/view/{self.item}/{episode}"
        deadline = time.monotonic() + 42.0

        def step_wait(condition, cap):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise RuntimeError("readiness timeout")
            self.wait_for(condition, min(cap, remaining))

        def sync_actual_episode():
            try:
                actual = self.web.evaluate("location.origin === 'https://kino.watch' ? location.pathname : ''")
                match = re.fullmatch(rf"/item/view/{self.item}/([^/?#]+)", str(actual or ""))
                if match:
                    self.web_episode = match[1]
            except (OSError, RuntimeError):
                pass

        def voice_name(track):
            return re.sub(r"^\d+\.\s*", "", track["name"]).casefold()

        old_voice = next((voice_name(t) for t in self.web_voices if t["id"] == command["voice"]), None)
        try:
            self.episode_stage = "open"
            self.web.reopen_episode("https://kino.watch" + path, step_wait)
            step_wait(lambda: self.web.on_episode_page(path) and self.start_web_video(), 10)
            self.web_episode = episode
            view = None

            def loaded():
                nonlocal view
                view = self.web.sample()
                return view and view["path"] == path and view["ready"] and not view["paused"]

            self.episode_stage = "load"
            step_wait(loaded, 16)
            voices = self.web.voices(allow_ac3=self.allow_ac3)
            default_voice = next((t for t in voices if t.get("lang") in ("ru", "rus")), voices[0] if voices else None)
            chosen = next((t for t in voices if voice_name(t) == old_voice), default_voice)
            voice = chosen["id"] if chosen else None
            self.episode_stage = "audio"
            if voice is not None and str(view.get("audio")) != str(voice):
                if not self.web.command("selectAudio", None, False, voice):
                    raise RuntimeError("episode audio unavailable")
                step_wait(lambda: self.web_audio_ready(voice), 5)
            self.episode_stage = "fullscreen"
            if not NATIVE_HLS_PILOT:
                step_wait(self.web.fullscreen, 4)
            position = command["position"] if command["position"] < view["duration"] * 0.9 else 0
            if NATIVE_HLS_PILOT:
                # Prepare the selected quality where the viewer will start, rather
                # than downloading it around the position saved by the website.
                self.episode_stage = "position"
                if not self.web.command("seek", position, True):
                    raise RuntimeError("episode seek unavailable")
                step_wait(lambda: (current := self.web.sample()) and current["path"] == path
                          and abs(current["position"] - position) <= 1, 5)
            self.episode_stage = "quality"
            if self.quality_limit is not None:
                self.apply_web_quality(timeout=min(18 if NATIVE_HLS_PILOT else 8, max(1.0, deadline - time.monotonic())),
                                       restore_play=True)
            if NATIVE_HLS_PILOT:
                self.native_episode_position = position
            else:
                self.episode_stage = "seek"
                self.web.command("seek", position, False)
                step_wait(lambda: self.web_audio_ready(voice, position), 8)
            self.web_voices = voices
            self.web_voice = voice if voice is not None else 0
            self.episode_stage = "confirm"
            if NATIVE_HLS_PILOT:
                step_wait(lambda: self.sample_web(command["sequence"], playing=True, voice=voice, native=True), 5)
            else:
                step_wait(lambda: self.sample_web(command["sequence"], position, False, voice, native=True), 5)
        except Exception:
            sync_actual_episode()
            raise

    def web_audio_ready(self, voice, position=None):
        view = self.web.sample()
        return (view and view["ready"] and view["paused"]
                and (voice is None or str(view.get("audio")) == str(voice))
                and (position is None or abs(view["position"] - position) <= 1))

    def start_encoder(self, generation):
        if self.encoder:
            self.encoder.terminate()
            try:
                self.encoder.wait(timeout=2)
            except subprocess.TimeoutExpired:
                self.encoder.kill()
                self.encoder.wait()
            self.processes.remove(self.encoder)
        if generation != self.generation:
            shutil.rmtree(self.directory / str(self.generation))
        self.generation = generation
        self.encoder_end_at = None
        directory = self.directory / str(generation)
        directory.mkdir()
        env = self.capture_env
        _, width, height = OUTPUT_SIZES[self.output]
        video_filter = []
        video_size = self.capture_size
        display = env["DISPLAY"]
        if self.web_url and self.output == "720p":
            video_filter = ["-vf", f"crop=iw:trunc(iw*9/32)*2,scale={width}:{height}"]
        elif self.source_size:
            width, height = self.source_size
            region = self.web.native_capture_region(width, height)
            if region is None:
                raise RuntimeError("native capture region unavailable")
            video_size = f"{width}x{height}"
            display += f"+{region[0]},{region[1]}"
            if width % 2 or height % 2:
                video_filter = ["-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2"]
        self.encoder = self.process(["ffmpeg", "-nostdin", "-loglevel", "error",
                      "-thread_queue_size", "256", "-f", "x11grab", "-framerate", "25",
                      "-video_size", video_size, "-i", display,
                      "-thread_queue_size", "256", "-f", "pulse", "-i", "capture.monitor",
                      *video_filter, "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                      "-g", "50", "-keyint_min", "50", "-sc_threshold", "0",
                      "-c:a", "aac", "-b:a", "128k", "-f", "hls", "-hls_time", "2",
                      "-hls_list_size", "6", "-hls_flags", "delete_segments+independent_segments+temp_file",
                      "-hls_segment_filename", str(directory / "segment-%09d.ts"),
                      str(directory / "index.m3u8")], env)

    def poll_native_hls(self, generation, position):
        if generation == 0 and self.native_hls is None and self.source_size is not None:
            sample = self.web.sample()
            if sample and sample["ready"] and (sample["width"], sample["height"]) != self.source_size:
                now = time.monotonic()
                if self.native_start_drift_at is None:
                    self.native_start_drift_at = now
                elif not self.native_start_quality_retry and now - self.native_start_drift_at >= QUALITY_STABILITY_SECONDS:
                    self.native_start_quality_retry = True
                    quality = self.web.select_quality(*self.source_size, request=False) or {}
                    if (quality.get("auto") is not False or quality.get("engineManual") is False
                            or (quality.get("selected"), quality.get("selectedHeight")) != self.source_size):
                        self.web.select_quality(*self.source_size)
                return False
            self.native_start_drift_at = None
        window = self.native_window
        with self.control_lock:
            command = self.command
        if window is not None and window.publisher.generation == generation and window.publisher.finished:
            return self.native_hls is window.publisher
        if window is None or window.publisher.generation != generation:
            observed = self.web.find_observed_master()
            if observed is None:
                if TRACE_WEB and getattr(self, "native_missing_master_generation", None) != generation:
                    self.native_missing_master_generation = generation
                    print("Chrome HLS awaiting manifests:", generation, self.web.hls_readiness(), flush=True)
                return False
            master, (pair, dimensions, video, audio) = observed
            if self.source_size is not None and dimensions != self.source_size:
                return False
            if window is not None and window.publisher is not self.native_hls:
                shutil.rmtree(window.publisher.directory)
            directory = self.directory / str(generation)
            directory.mkdir()
            publisher = RollingHls(directory, dimensions, generation=generation,
                                   target_duration=max(ceil(max(segment.duration for segment in (*video, *audio))),
                                                       self.hls_min_target_duration, 1),
                                   bandwidth=pair.bandwidth, max_segments=8)
            next_window = ObservedHlsWindow(publisher, pair, minimum_overlap=2,
                                            initial_min_segments=2,
                                            initial_min_ahead=12.0 if generation == 0 else 8.0)
            if (window is not None and command and command["action"] in ("seek", "selectAudio")
                    and command["sequence"] == generation):
                next_window.reuse_unchanged_tracks(window)
                next_window.previous_publishers = tuple(p for p in (self.native_hls, self.native_previous)
                                                        if p is not None and p.dimensions == dimensions)
            window = self.native_window = next_window
            self.native_master = master
        previous = self.native_hls
        interval, _ = self.update_native_hls(window, self.native_master, position=position)
        if (self.native_hls is window.publisher and interval is None and window.interval is not None
                and window.vod_timelines is not None and not window.publisher.finished):
            with self.control_lock:
                held = self.held
            user_paused = bool(
                command and (
                    command["action"] == "pause"
                    or (command["action"] in ("seek", "selectAudio", "openEpisode")
                        and not command.get("playing", False))
                )
            )
            if held or user_paused:
                self.live_stall_state.pop(generation, None)
            else:
                now = time.monotonic()
                view = self.web.sample()
                if view and view["paused"] and not view["ended"]:
                    pstate = self.unexpected_pause_state.setdefault(generation, {"count": 0, "at": 0.0})
                    if pstate["count"] < 3 and now - pstate["at"] >= 3.0:
                        pstate["count"] += 1
                        pstate["at"] = now
                        self.web.command("resume", None, True)
                elif view and not view["paused"] and not view["ended"]:
                    video_tl, audio_tl = window.vod_timelines[1]
                    candidates = []
                    for kind, tl in (("video", video_tl), ("audio", audio_tl)):
                        pub = window.publisher.published.get(kind)
                        if pub is None:
                            continue
                        next_seq = pub[1] + 1
                        if next_seq <= tl.segments[-1].sequence:
                            try:
                                candidates.append((tl.position_of(next_seq), kind, next_seq))
                            except ValueError:
                                pass
                    if candidates:
                        pos, track, seq = min(candidates, key=lambda item: item[0])
                        last_adv = self.last_window_advance_at or self.start_wall
                        staleness = now - last_adv
                        staleness_limit = max(8.0, float(window.publisher.target_duration) + 4.0)
                        st = self.live_stall_state.setdefault(generation, {"level": 0, "at": 0.0})
                        if st["level"] == 0 and staleness >= staleness_limit:
                            st["level"] = 1
                            st["at"] = now
                            print(f"Chrome HLS stall L1: gen={generation} track={track} seq={seq} pos={pos:.1f}", flush=True)
                            self.web.flush_hls_and_seek(pos, track=track, playing=True)
                        elif st["level"] == 1 and now - st["at"] >= 8.0:
                            st["level"] = 2
                            st["at"] = now
                            print(f"Chrome HLS stall L2: gen={generation} track={track} seq={seq} pos={pos:.1f}", flush=True)
                            self.web.flush_hls_and_seek(max(0.0, pos - 1.0), track=track, playing=True)
                        elif st["level"] == 2 and now - st["at"] >= 10.0:
                            print(f"Chrome HLS stall L3: gen={generation} track={track} seq={seq} pos={pos:.1f}", flush=True)
                            raise HlsRecoverable("live window stalled")
        if self.native_hls is not window.publisher and generation > 0:
            since = self.native_pending_since.setdefault(generation, time.monotonic())
            if time.monotonic() - since >= 2.5 and generation not in self.native_pending_retry:
                missing = window.missing_prefix_target()
                if missing is not None:
                    self.native_pending_retry.add(generation)
                    self.web.flush_hls_and_seek(missing[2], track=missing[0], playing=True)
        if (self.native_hls is not window.publisher and command and command["action"] == "openEpisode"
                and command["sequence"] == generation and self.native_episode_audio_retry != generation):
            audio = window.readiness()["audio"]
            if (window.vod_timelines is not None and len(audio["expected"]) > 1
                    and audio["expected"][0] not in audio["received"] and audio["expected"][1] in audio["received"]):
                # Prime the missing leading audio fragment through the site's player once.
                # Keep the original requested TV position and validate both tracks before publishing.
                _, (_, timeline) = window.vod_timelines
                retry_position = timeline.position_of(audio["expected"][0])
                self.native_episode_audio_retry = generation
                if 0 <= retry_position < position:
                    self.web.command("seek", retry_position, True)
        if TRACE_WEB and self.native_hls is not window.publisher:
            readiness = window.readiness()
            trace = generation, readiness
            if trace != getattr(self, "native_window_trace", None):
                self.native_window_trace = trace
                print("Chrome HLS pending:", generation, readiness, flush=True)
        if previous is not None and previous is not self.native_hls:
            if self.native_previous is not None:
                shutil.rmtree(self.native_previous.directory)
            # Keep one retired window for backwards seeks. Its HTTP resources
            # remain inaccessible because media() only serves the current generation.
            if command and command["sequence"] == generation and command["action"] in ("seek", "selectAudio"):
                self.native_previous = previous
            else:
                self.native_previous = None
                shutil.rmtree(previous.directory)
            window.previous_publishers = ()
        return self.native_hls is window.publisher

    def update_native_hls(self, window, master_url, *, position, video_sequence=None, audio_sequence=None):
        if self.web is None or self.encoder is not None:
            raise RuntimeError("native Chrome playback is unavailable")
        if not isfinite(position) or position < 0:
            raise ValueError("invalid native HLS position")
        publisher = window.publisher
        current = self.native_hls
        if current is not None and current is not publisher and publisher.generation <= current.generation:
            raise ValueError("obsolete native HLS generation")
        with self.control_lock:
            cursor = dict(self.client_cursor)
            held = self.held
        try:
            interval, failures = self.web.update_hls_window(
                window, master_url, video_sequence=video_sequence, audio_sequence=audio_sequence,
                position=position if video_sequence is None and audio_sequence is None else None,
                client_cursor=cursor, held=held, allow_ac3=self.allow_ac3
            )
        except ValueError as error:
            if self.native_hls_reason is None:
                self.native_hls_reason = _classify_native_hls_reason(error)
                self.native_hls_metrics = self._collect_native_hls_metrics()
            raise
        if interval is not None:
            self.last_window_advance_at = time.monotonic()
            self.live_stall_state.pop(publisher.generation, None)
            self.unexpected_pause_state.pop(publisher.generation, None)
        if interval is not None and current is not publisher:
            if publisher.generation == 0 and self.web is not None:
                self.web.command("pause", None, False)
            self.publish_native(publisher, window.start_position if window.start_position is not None else position,
                                start_offset=window.start_offset)
            self.web.seek_anchor_urls.clear()
        return interval, failures

    def publish_native(self, publisher, position, *, start_offset=None):
        if not isfinite(position) or position < 0:
            raise ValueError("invalid native HLS position")
        with self.control_lock:
            if self.encoder is not None or publisher.media("index") is None:
                raise ValueError("native HLS is not ready")
            if self.native_hls is not None and publisher.generation <= self.native_hls.generation:
                raise ValueError("obsolete native HLS generation")
            self.error = None
            self.touched = time.monotonic()
            self.last_window_advance_at = self.touched
            self.live_stall_state.pop(publisher.generation, None)
            self.unexpected_pause_state.pop(publisher.generation, None)
            self.held = publisher.generation == 0
            self.held_first_media_at = None
            self.native_invalidated_generation = None
            self.client_cursor.clear()
            self.generation_position = position
            self.generation_start_offset = start_offset
            self.native_hls = publisher
            self.generation = self.published_generation = publisher.generation
            self.ready.set()

    def media(self, resource, generation=0, minimum_segments=1):
        native = self.native_hls
        if native is not None:
            requested = generation if resource == "index" else int(resource, 16) // RESOURCE_SLOTS
            if requested != native.generation:
                return None
            result = native.media(resource)
            if result is not None and resource != "index":
                filename = resource + ".bin"
                for track in ("video", "audio"):
                    seq = native.resource_to_seq[track].get(filename)
                    if seq is not None:
                        with self.control_lock:
                            self.client_cursor[track] = seq
                        break
            return result
        directory = self.directory
        if directory is None:
            return None
        if resource != "index":
            value = int(resource, 16)
            generation, index = divmod(value, RESOURCE_SLOTS)
        directory = directory / str(generation)
        try:
            if resource == "index":
                playlist = (directory / "index.m3u8").read_text(encoding="ascii")
                if sum(1 for line in playlist.splitlines() if SEGMENT.fullmatch(line)) < minimum_segments:
                    return None
                lines = []
                for line in playlist.splitlines():
                    match = SEGMENT.fullmatch(line)
                    lines.append(f"{generation * RESOURCE_SLOTS + int(match[1]):032x}.bin" if match else line)
                return "application/vnd.apple.mpegurl", ("\n".join(lines) + "\n").encode("ascii")
            return "video/mp2t", (directory / f"segment-{index:09d}.ts").read_bytes()
        except FileNotFoundError:
            pass
        return None

    def run(self, previous):
        try:
            if previous and not previous.done.wait(30):
                raise RuntimeError("previous capture did not close")
            if self.cancel.is_set():
                return
            with tempfile.TemporaryDirectory(prefix="lampa-capture-") as root:
                clean_exit = False
                try:
                    self.directory = Path(root)
                    self.start_processes(self.directory)
                    self.wait_for(lambda: self.media("index", minimum_segments=3), 15)
                    self.error = None
                    self._started_ok = True
                    with self.control_lock:
                        self.touched = time.monotonic()
                    self.ready.set()
                    while not self.cancel.wait(0.5):
                        resume_held = False
                        with self.control_lock:
                            if (self.held and self.held_first_media_at is not None
                                    and time.monotonic() - self.held_first_media_at >= 3.0):
                                self.held = False
                                self.held_first_media_at = None
                                resume_held = True
                        if resume_held and self.web is not None:
                            self.web.command("resume", None, True)
                            self.last_window_advance_at = time.monotonic()
                            self.live_stall_state.pop(self.generation, None)
                        if self.web:
                            self.poll_web()
                        with self.control_lock:
                            command = self.command
                            seek = command and command["action"] in ("seek", "selectAudio", "openEpisode") and self.sample and (
                                command["sequence"] == self.sample["sequence"] > self.generation)
                            target = command["sequence"] if seek else None
                        if self.native_hls is not None:
                            # The previous episode's window was detached before navigation.
                            # Do not recreate it from responses belonging to the pending episode.
                            if target is not None or (self.native_window is not None and not self.native_hls.finished):
                                generation = target if target is not None else self.generation
                                position = self.sample["position"]
                                if target is not None:
                                    position = (self.native_episode_position if command["action"] == "openEpisode"
                                                else command["position"])
                                elif self.sample["ended"]:
                                    position = min(position, self.sample["duration"] - 0.501)
                                try:
                                    self.poll_native_hls(generation, position)
                                except HlsRecoverable:
                                    now = time.monotonic()
                                    while self.hls_recoveries and now - self.hls_recoveries[0] > 60:
                                        self.hls_recoveries.popleft()
                                    if len(self.hls_recoveries) >= 3:
                                        self.error = "native_hls_unsupported"
                                        raise
                                    self.hls_recoveries.append(now)
                                    bad_publisher = self.native_hls
                                    if (self.native_window is not None
                                            and self.native_window.publisher is not self.native_hls):
                                        shutil.rmtree(self.native_window.publisher.directory, ignore_errors=True)
                                    self.native_window = None
                                    if self.native_previous is not None:
                                        shutil.rmtree(self.native_previous.directory, ignore_errors=True)
                                        self.native_previous = None
                                    with self.control_lock:
                                        self.native_invalidated_generation = self.published_generation
                                    if bad_publisher is not None:
                                        self.hls_min_target_duration = max(
                                            self.hls_min_target_duration, bad_publisher.target_duration + 1)
                        elif target is not None:
                            with self.control_lock:
                                self.generation_position = self.sample["position"]
                            self.start_encoder(target)
                        if self.generation != self.published_generation and self.media(
                                "index", self.generation, minimum_segments=3):
                            with self.control_lock:
                                self.published_generation = self.generation
                        with self.control_lock:
                            ended = self.sample and self.sample["ended"] and self.sample["sequence"] >= self.generation
                        if self.encoder and ended and self.encoder_end_at is None:
                            self.encoder_end_at = time.monotonic() + 2.5
                        if (self.encoder and self.generation == self.published_generation
                                and self.encoder_end_at is not None
                                and time.monotonic() >= self.encoder_end_at):
                            # Let FFmpeg finish its final segment and write EXT-X-ENDLIST.
                            self.encoder.send_signal(signal.SIGINT)
                            self.encoder.wait(timeout=4)
                            self.processes.remove(self.encoder)
                            self.encoder = None
                        with self.control_lock:
                            is_paused = not self.held and bool(self.sample and self.sample.get("paused"))
                            last_touched = self.touched
                        idle_limit = PAUSE_IDLE if is_paused else IDLE_TIMEOUT
                        if time.monotonic() - last_touched >= idle_limit:
                            break
                        if any(process.poll() is not None for process in self.processes):
                            self.error = "capture_ended"
                            break
                    if self.error is None:
                        clean_exit = True
                finally:
                    self.directory = None
                    if self.web:
                        try:
                            self.emit_stage0_telemetry("playback_summary", probe_web=False)
                        except Exception as exc:
                            print("Stage0 telemetry error:", type(exc).__name__, flush=True)
                    parked = False
                    if (self.web_url and self._started_ok and clean_exit and not self._fatal_error and self.cancel.is_set()
                            and PLAYBACK_IDLE_SECONDS > 0 and self.web is not None and self.browser_process is not None
                            and all(p.poll() is None for p in self.processes)
                            and not pool.warm_pool.is_closing() and SITE_BACKOFF.remaining() <= 0):
                        try:
                            if self.encoder is not None:
                                if self.encoder.poll() is None:
                                    try:
                                        self.encoder.send_signal(signal.SIGINT)
                                        self.encoder.wait(timeout=1.5)
                                    except Exception:
                                        pass
                                if self.encoder.poll() is not None and self.encoder in self.processes:
                                    self.processes.remove(self.encoder)
                                self.encoder = None
                            park_deadline = time.monotonic() + 3.0
                            stopped = self.web.stop_media()
                            if not stopped:
                                self.web.call("Page.navigate", url="about:blank", call_timeout=1.5)
                            self.web.call("Network.disable", call_timeout=1.5)
                            self.web.prepare_for_reuse()
                            self.web.catalogue_network = True
                            self.web.enable_catalogue_network()
                            rem = park_deadline - time.monotonic()
                            if rem > 0.2 and self.web.navigate_home(timeout=rem, stop_event=pool.shutdown_event):
                                self.web.call("Network.disable", call_timeout=1.5)
                                warm_entry = {
                                    "browser": self.browser_process,
                                    "processes": list(self.processes),
                                    "fd": self.profile_lock,
                                    "tab": self.web,
                                    "runtime_dir": self._warm_runtime_dir,
                                    "capture_size": self.capture_size,
                                    "output": self.output,
                                    "use_weston": self._use_weston,
                                    "skip_pulse": getattr(self, "skip_pulse", True),
                                    "env": self.capture_env,
                                    "profile": self.browser_profile,
                                    "at_home": True,
                                }
                                if pool.park_warm_playback(warm_entry):
                                    parked = True
                                    self.browser_process = None
                                    self.web = None
                                    self.processes = []
                                    self.profile_lock = None
                                    self._warm_runtime_dir = None
                        except Exception:
                            parked = False
                    if not parked:
                        if self.browser_process is not None or self.web is not None:
                            terminate_chrome_process(
                                self.browser_process,
                                tab=self.web,
                                profile=self.browser_profile if self.web_url else None,
                            )
                        self.close_processes()
                        self.clear_owned_chrome_lock()
                        if self._warm_runtime_dir is not None:
                            shutil.rmtree(self._warm_runtime_dir, ignore_errors=True)
                            self._warm_runtime_dir = None
        except LoginRequired:
            self._fatal_error = True
            self.error = "browser_login"
        except EpisodeNotFound:
            self._fatal_error = True
            self.error = "episode_not_found"
        except CatalogueRateLimited:
            self._fatal_error = True
            self.error = "rate_limited"
        except ImportError:
            self._fatal_error = True
            self.error = "chrome_driver_unavailable"
        except ValueError as error:
            self._fatal_error = True
            self.error = "native_hls_unsupported"
            self.native_hls_reason = _classify_native_hls_reason(error)
            self.native_hls_metrics = self._collect_native_hls_metrics()
        except (OSError, RuntimeError, subprocess.SubprocessError) as error:
            if not self.cancel.is_set():
                self._fatal_error = True
                print("Capture failed:", self.error, type(error).__name__, flush=True)
        finally:
            if self.profile_lock is not None:
                os.close(self.profile_lock)
            if self._catalog_preempted and catalog is not None:
                self._catalog_preempted = False
                catalog.release_preempt()
            self.done.set()
            self.ready.set()

    def close_processes(self):
        remaining = [p for p in self.processes if p.poll() is None]
        kill_sig = getattr(signal, "SIGKILL", signal.SIGTERM)
        for sig in (signal.SIGTERM, kill_sig):
            for process in reversed(remaining):
                try:
                    os.killpg(process.pid, sig)
                except ProcessLookupError:
                    pass
            if sig == signal.SIGTERM:
                end = time.monotonic() + 2
                for process in remaining:
                    try:
                        process.wait(timeout=max(0, end - time.monotonic()))
                    except subprocess.TimeoutExpired:
                        break
        for process in remaining:
            process.wait()

    def clear_owned_chrome_lock(self):
        if not self.web_url or not self.browser_process or not self.browser_profile:
            return
        lock = self.browser_profile / "SingletonLock"
        try:
            target = os.readlink(lock)
        except OSError:
            return
        if target != f"{socket.gethostname()}-{self.browser_process.pid}":
            return
        for name in ("SingletonSocket", "SingletonCookie", "SingletonLock"):
            (self.browser_profile / name).unlink(missing_ok=True)


class CapturePool:
    def __init__(self):
        self.lock = threading.Lock()
        self.current = None
        self.retired = {}
        self.shutdown_event = threading.Event()
        self.warm_pool = SharedWarmBrowser(idle_seconds=PLAYBACK_IDLE_SECONDS)

    def _destroy_warm(self, warm):
        self.warm_pool.destroy_entry(warm)

    def pop_warm_playback(self, capture_size_or_output, use_weston, *, skip_pulse=None):
        expected_size = (
            OUTPUT_SIZES["1080p"][0]
            if (NATIVE_HLS_PILOT and capture_size_or_output == "2160p")
            else OUTPUT_SIZES.get(capture_size_or_output, (capture_size_or_output,))[0]
        )
        warm = self.warm_pool.acquire(wait_warming_s=10.0, cancel_warming=False)
        if not warm:
            return None
        warm_size = warm.get("capture_size") or (
            OUTPUT_SIZES["1080p"][0]
            if (NATIVE_HLS_PILOT and warm.get("output") == "2160p")
            else OUTPUT_SIZES.get(warm.get("output"), (warm.get("capture_size"),))[0]
        )
        pulse_ok = skip_pulse is None or warm.get("skip_pulse", True) == skip_pulse
        if warm_size == expected_size and warm.get("use_weston") == use_weston and pulse_ok:
            return warm
        self.warm_pool.destroy_entry(warm)
        return None

    def park_warm_playback(self, warm):
        return self.warm_pool.park(warm)

    def close_warm_playback(self):
        self.warm_pool.close(cancel_warming=True)

    def trigger_warm(self, cat=None):
        profile = Path(CHROME_PROFILE) if CHROME_PROFILE else None
        if profile is None or not profile.is_absolute() or not (profile / "Local State").is_file():
            return {"status": "login_required"}
        if SITE_BACKOFF.remaining() > 0:
            return {"status": "rate_limited"}
        if cat is not None and cat.auth_state == "login_required":
            return {"status": "login_required"}

        def is_busy():
            if self.has_live_capture():
                return True
            if cat is not None:
                with cat.lock:
                    if cat.active is not None or cat._preempt_event.is_set():
                        return True
            return False

        def launch_fn(cancel_ev):
            entry = launch_browser_entry(
                profile,
                DEFAULT_CAPTURE_SIZE,
                use_weston=DEFAULT_USE_WESTON,
                skip_pulse=bool(NATIVE_HLS_PILOT and NATIVE_SKIP_PULSE),
                cancel_event=cancel_ev,
                profile_wait_seconds=1.0,
            )
            try:
                tab = entry["tab"]
                tab.catalogue_network = True
                tab.enable_catalogue_network()
                if not tab.navigate_home(timeout=15.0, stop_event=cancel_ev):
                    raise RuntimeError("warm home navigation failed")
                tab.call("Network.disable", call_timeout=1.5)
                tab.prepare_for_reuse()
                return entry
            except Exception:
                self.warm_pool.destroy_entry(entry)
                raise

        return self.warm_pool.trigger_warm(
            launch_fn,
            is_busy,
            on_login_required=(cat.mark_login_required if cat is not None else None),
        )

    def start(self, device, ticket, voice=0, episode="s1e8", web_url=None, output=CHROME_OUTPUT, title="",
              position_ms=0, restart=False, expected_duration_ms=0, allow_ac3=False):
        with self.lock:
            now = time.monotonic()
            self.retired = {key: expiry for key, expiry in self.retired.items() if expiry > now}
            current = self.current
            if (device, ticket) in self.retired:
                return None, "playback_closed", 410
            if current and (current.device, current.ticket) == (device, ticket):
                if (current.initial_voice != voice or current.initial_episode != episode
                        or current.web_url != web_url or current.output != output or current.title != title
                        or current.initial_position_ms != position_ms or current.restart != restart
                        or current.expected_duration_ms != expected_duration_ms or current.allow_ac3 != allow_ac3):
                    return None, "playback_conflict", 409
                capture = current
            else:
                if current and not current.done.is_set() and not current.cancel.is_set() and current.device != device:
                    return None, "browser_capacity", 503
                if current:
                    self.retired[(current.device, current.ticket)] = now + IDLE_TIMEOUT
                    current.cancel.set()
                capture = self.current = Capture(
                    device, ticket, voice, episode, web_url, output, title,
                    position_ms=position_ms, restart=restart,
                    expected_duration_ms=expected_duration_ms, allow_ac3=allow_ac3)
                threading.Thread(target=capture.run, args=(current,), daemon=True).start()
        if not capture.ready.wait(capture.start_timeout):
            capture.cancel.set()
            return None, "capture_timeout", 504
        if capture.cancel.is_set() or capture.done.is_set():
            if capture.error == "browser_login":
                return None, capture.error, 401
            if capture.error == "no_access":
                return None, capture.error, 403
            if capture.error == "episode_not_found":
                return None, capture.error, 404
            if capture.error in ("chrome_profile_busy", "device_limit"):
                return None, capture.error, 409
            if capture.error == "rate_limited":
                return None, capture.error, 429
            return None, capture.error or "playback_closed", 410 if capture.cancel.is_set() else 502
        return capture, None, 200

    def active(self, device, ticket):
        with self.lock:
            capture = self.current
            if (capture and (capture.device, capture.ticket) == (device, ticket) and capture.ready.is_set()
                    and not capture.cancel.is_set() and not capture.done.is_set()):
                capture.touched = time.monotonic()
                return capture
        return None

    def preparation(self, device, ticket):
        with self.lock:
            capture = self.current
            if (capture and (capture.device, capture.ticket) == (device, ticket)
                    and not capture.cancel.is_set() and not capture.done.is_set()):
                return "video" if capture.ready.is_set() else capture.preparation
        return None

    def fixture(self, ticket):
        with self.lock:
            capture = self.current
            if capture and capture.ticket == ticket and not capture.cancel.is_set() and not capture.done.is_set():
                return capture
        return None

    def has_active(self):
        with self.lock:
            capture = self.current
            return bool(capture and not capture.done.is_set() and not capture.cancel.is_set())

    def has_live_capture(self):
        with self.lock:
            capture = self.current
            return bool(capture and not capture.done.is_set())

    def stop(self, device=None, ticket=None):
        if device is None:
            self.shutdown_event.set()
            self.warm_pool.mark_closing()
            if catalog is not None:
                catalog.preempt(5.0)
        with self.lock:
            capture = self.current
            if device is not None:
                now = time.monotonic()
                self.retired = {key: expiry for key, expiry in self.retired.items() if expiry > now}
                self.retired[(device, ticket)] = now + MAX_START_TIMEOUT + IDLE_TIMEOUT
                if not capture or (capture.device, capture.ticket) != (device, ticket):
                    return True
            if not capture:
                if device is None:
                    self.warm_pool.shutdown()
                return True
            capture.cancel.set()
        done = capture.done.wait(25)
        if device is None:
            self.warm_pool.shutdown()
        return done


pool = CapturePool()
if catalog is not None:
    catalog.set_playback_busy(pool.has_active)
    if (not CATALOG_ONLY and CHROME_PROFILE and CHROME_CATALOG
            and Path(CHROME_PROFILE).resolve() == Path(CHROME_CATALOG).resolve()):
        catalog.set_warm_pool(
            pool.warm_pool,
            capture_size=DEFAULT_CAPTURE_SIZE,
            use_weston=DEFAULT_USE_WESTON,
            skip_pulse=bool(NATIVE_HLS_PILOT and NATIVE_SKIP_PULSE),
        )
    else:
        catalog.set_before_lock(pool.close_warm_playback)
session_key = os.getenv('HOME_KP_CAPTURE_SESSION_KEY', '')
session_profile = CHROME_CATALOG if CATALOG_ONLY and MAPPED_CATALOG else CHROME_PROFILE if not CATALOG_ONLY else ""
chrome_session = (ChromeSession(os.environ.get('CHROMIUM', 'chromium'), session_profile,
                                default_4k=not CATALOG_ONLY and CHROME_OUTPUT == "2160p")
                  if session_profile and len(session_key) >= 32 else None)


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/health":
            self.reply(200, {"ok": True, "mode": "chrome" if CHROME_ITEM or MAPPED_CATALOG else "fixture"})
            return
        fixture_path = re.fullmatch(r"/fixture/([0-9a-f]{64})(/ready|/video/(s1e8|s2e1))?", self.path)
        if fixture_path and self.client_address[0] == "127.0.0.1":
            capture = pool.fixture(fixture_path[1])
            if capture:
                if fixture_path[2] == "/ready":
                    capture.page_ready.set()
                    return self.reply(204)
                if fixture_path[3]:
                    return self.fixture_video(FIXTURE_VIDEOS[fixture_path[3]])
                page = FIXTURE.read_text(encoding="utf-8").replace("let voice = 0;", f"let voice = {capture.initial_voice};")
                page = page.replace('let episode = "s1e8";', f'let episode = {json.dumps(capture.initial_episode)};')
                return self.reply(200, page.encode(), "text/html; charset=utf-8")
        self.reply(404, {"error": "not_found"})

    def fixture_video(self, path):
        size = path.stat().st_size
        start, end = 0, size - 1
        requested = self.headers.get("Range")
        status = 200
        if requested:
            match = re.fullmatch(r"bytes=(\d{1,12})-(\d{0,12})", requested)
            if not match:
                return self.reply(416)
            start = int(match[1])
            end = min(end, int(match[2])) if match[2] else end
            if end < start:
                return self.reply(416)
            status = 206
        self.send_response(status)
        self.send_header("Content-Type", "video/webm")
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(end - start + 1))
        if status == 206:
            self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
        self.end_headers()
        try:
            with path.open("rb") as media:
                media.seek(start)
                left = end - start + 1
                while left:
                    chunk = media.read(min(left, 65536))
                    if not chunk:
                        break
                    self.wfile.write(chunk)
                    left -= len(chunk)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def check_session_key(self):
        chrome_mode = bool(CHROME_ITEM or MAPPED_CATALOG or CATALOG_ONLY)
        if len(session_key) < 32:
            if not chrome_mode:
                return True
            self.reply(503, {"error": "session_key_unconfigured"})
            return False
        if not secrets.compare_digest(session_key.encode(), self.headers.get("X-Kp-Session-Key", "").encode()):
            self.reply(403, {"error": "forbidden"})
            return False
        return True

    def do_POST(self):
        fixture_path = re.fullmatch(r"/fixture/([0-9a-f]{64})/control", self.path)
        if self.path not in ("/v1/playback", "/v1/playback/warm", "/v1/catalog", "/v1/catalog/search", "/v1/session") and not fixture_path:
            return self.reply(404, {"error": "not_found"})
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if not 0 < length <= 4096:
                raise ValueError("length")
            body = json.loads(self.rfile.read(length))
            if not isinstance(body, dict):
                raise ValueError("body")
            if self.path == '/v1/session':
                if chrome_session is None or (body.get("scope") == "catalogue") != CATALOG_ONLY:
                    return self.reply(404, {'error': 'chrome_session_unavailable'})
                if not secrets.compare_digest(session_key.encode(), self.headers.get('X-Kp-Session-Key', '').encode()):
                    return self.reply(403, {'error': 'forbidden'})
                if CATALOG_ONLY:
                    status, payload = catalog.session(chrome_session, body)
                elif body.get("action") != "status":
                    pool.warm_pool.begin_session()
                    try:
                        pool.close_warm_playback()
                        if catalog is not None:
                            if not catalog.preempt(12.0):
                                return self.reply(409, {'error': 'chrome_profile_busy'})
                            pool.close_warm_playback()
                            try:
                                status, payload = chrome_session.handle(body)
                                catalog.update_auth_from_session(payload)
                            finally:
                                catalog.release_preempt()
                        else:
                            status, payload = chrome_session.handle(body)
                    finally:
                        pool.warm_pool.end_session()
                else:
                    status, payload = chrome_session.handle(body)
                return self.reply(status, payload)
            if self.path == "/v1/playback/warm":
                if not self.check_session_key():
                    return
                if CATALOG_ONLY:
                    return self.reply(404, {"error": "catalogue_only"})
                return self.reply(200, pool.trigger_warm(catalog))
            if self.path == "/v1/catalog/search":
                if not self.check_session_key():
                    return
                if not MAPPED_CATALOG or not CHROME_CATALOG:
                    return self.reply(404, {"error": "not_found"})
                tmdb, series = body.get("tmdb"), body.get("serial")
                title, year = body.get("title"), body.get("year")
                poll = body.get("poll", False)
                if (type(tmdb) is not int or not 1 <= tmdb <= 2147483647 or type(series) is not bool
                        or type(poll) is not bool
                        or not isinstance(title, str) or not 1 <= len(title.strip()) <= 160
                        or type(year) is not int or not 1870 <= year <= 2100):
                    return self.reply(400, {"error": "catalogue_search"})
                payload, status = catalog.discover(tmdb, series, title.strip(), year, poll)
                return self.reply(status, payload)
            if self.path == "/v1/catalog":
                if not self.check_session_key():
                    return
                item, series = body.get("item"), body.get("serial")
                title = body.get('title', '')
                season = body.get('season', -1)
                if not CHROME_CATALOG or not allowed_chrome_item(item) or type(series) is not bool:
                    return self.reply(404, {"error": "chrome_pilot_item"})
                if not isinstance(title, str) or len(title) > 160:
                    return self.reply(400, {'error': 'catalogue_title'})
                if type(season) is not int or not -1 <= season <= 400 or (season > 0 and not series):
                    return self.reply(400, {'error': 'catalogue_season'})
                payload, status = catalog.read(item, series, title.strip(), season)
                return self.reply(status, payload)
            if CATALOG_ONLY:
                return self.reply(404, {"error": "catalogue_only"})
            if fixture_path:
                capture = pool.fixture(fixture_path[1]) if self.client_address[0] == "127.0.0.1" else None
                if not capture:
                    return self.reply(404, {"error": "not_found"})
                sequence, position, paused = body.get("sequence"), body.get("position"), body.get("paused")
                ended = body.get("ended")
                if (type(sequence) is not int or sequence < 0 or type(paused) is not bool
                        or type(ended) is not bool
                        or type(position) not in (int, float) or not 0 <= position <= 86400):
                    raise ValueError("sample")
                duration = body.get("duration")
                if type(duration) not in (int, float) or not 0 < duration <= 86400:
                    raise ValueError("duration")
                if position > duration:
                    raise ValueError("position")
                voice = body.get("voice")
                if type(voice) is not int or voice not in (0, 1):
                    raise ValueError("voice")
                episode = body.get("episode")
                if episode not in ("s1e8", "s2e1"):
                    raise ValueError("episode")
                sample = {"sequence": sequence, "position": position, "paused": paused, "ended": ended, "duration": duration, "voice": voice, "episode": episode}
                return self.reply(200, capture.exchange(sample))
            if not self.check_session_key():
                return
            device, ticket = str(body.get("device")), str(body.get("playback"))
            if not re.fullmatch(r"p_[0-9a-f]{24}", device) or not re.fullmatch(r"[0-9a-f]{64}", ticket):
                raise ValueError("scope")
        except (ValueError, UnicodeError):
            return self.reply(400, {"error": "playback_request"})
        if body.get("stop") is True:
            return self.reply(204) if pool.stop(device, ticket) else self.reply(503, {"error": "capture_stopping"})
        if body.get("operation") == "preparation":
            stage = pool.preparation(device, ticket)
            return self.reply(200, {"stage": stage}) if stage else self.reply(404, {"error": "not_found"})
        if body.get("operation") == "control":
            sequence, action, position = body.get("sequence"), body.get("action"), body.get("position")
            if (type(sequence) is not int or not 0 < sequence <= 2147483647
                    or action not in ("pause", "resume", "seek", "selectAudio", "openEpisode")
                    or (action in ("seek", "selectAudio", "openEpisode") and (type(position) not in (int, float) or not 0 <= position <= 86400))):
                return self.reply(400, {"error": "playback_command"})
            capture = pool.active(device, ticket)
            if not capture:
                return self.reply(410, {"error": "playback_closed"})
            episode = body.get("episode_target")
            if action == "openEpisode":
                if capture.web_url and capture.initial_episode == "s0e1":
                    return self.reply(400, {"error": "playback_episode"})
                if type(episode) is not str or not (episode in ('s1e8', 's2e1') if not capture.web_url else
                        episode in CHROME_EPISODES if CHROME_EPISODES and not MAPPED_CATALOG else
                        valid_mapped_episode(episode) if MAPPED_CATALOG else
                        catalog and catalog.allows_episode(capture.item, episode)):
                    return self.reply(400, {"error": "playback_episode"})
            playing = body.get("playing", False)
            if type(playing) is not bool:
                return self.reply(400, {"error": "playback_command"})
            voice = body.get("voice")
            allowed_voices = {t["id"] for t in capture.web_voices} if capture.web_url else {0, 1}
            if action == "selectAudio" and (type(voice) is not int or voice not in allowed_voices):
                return self.reply(400, {"error": "audio_unavailable"})
            if action == "openEpisode" and (type(voice) is not int or voice not in (range(1001) if capture.web_url else (0, 1))):
                return self.reply(400, {"error": "audio_unavailable"})
            result, status = capture.control(sequence, action,
                position if action in ("seek", "selectAudio", "openEpisode") else None, playing,
                voice if action in ("selectAudio", "openEpisode") else None, episode)
            return self.reply(status, result)
        resource = str(body.get("resource"))
        generation = body.get("generation", 0)
        if type(generation) is not int or not 0 <= generation <= 2147483647:
            return self.reply(400, {"error": "playback_generation"})
        if body.get("operation") == "start" and resource == "index":
            movie = (body.get("item"), body.get("season"), body.get("episode"))
            episode_key = f"s{movie[1]}e{movie[2]}"
            web_url = None
            if CHROME_ITEM or MAPPED_CATALOG:
                unavailable = "chrome_catalog_unmapped" if MAPPED_CATALOG else "chrome_pilot_item"
                if not allowed_chrome_item(movie[0]) or type(movie[1]) is not int or type(movie[2]) is not int:
                    return self.reply(404, {"error": unavailable})
                if body.get("serial") is True:
                    allowed = (episode_key in CHROME_EPISODES if CHROME_EPISODES and not MAPPED_CATALOG else
                               valid_mapped_episode(episode_key) if MAPPED_CATALOG else
                               catalog and catalog.allows_episode(movie[0], episode_key))
                else:
                    allowed = body.get("serial") is False and episode_key == "s0e1" and (
                        True if MAPPED_CATALOG else not CHROME_EPISODES)
                if not allowed:
                    return self.reply(404, {"error": unavailable})
                web_url = f"https://kino.watch/item/view/{movie[0]}/{episode_key}"
            if ((not web_url and movie not in ((1, 0, 1), (1, 1, 8), (1, 2, 1)))
                    or type(body.get("voice")) is not int or body["voice"] not in (range(1001) if web_url else (0, 1))):
                return self.reply(404, {"error": "fixture_only"})
            initial_episode = episode_key if web_url or body["season"] else "s1e8"
            height = body.get("max_height", 0)
            if type(height) is not int or height not in DEVICE_OUTPUTS:
                return self.reply(400, {"error": "capture_quality"})
            title = body.get('title', '') if web_url else ''
            if not isinstance(title, str) or len(title) > 160:
                return self.reply(400, {'error': 'playback_title'})
            position_ms = body.get("position_ms", 0)
            expected_duration_ms = body.get("expected_duration_ms", 0)
            restart = body.get("restart", False)
            allow_ac3 = body.get("allow_ac3", False)
            if (type(position_ms) is not int or not 0 <= position_ms <= 86_400_000
                    or type(expected_duration_ms) is not int or not 0 <= expected_duration_ms <= 86_400_000
                    or type(restart) is not bool or type(allow_ac3) is not bool):
                return self.reply(400, {"error": "playback_position"})
            if web_url and SITE_BACKOFF.remaining() > 0:
                rem = ceil(SITE_BACKOFF.remaining())
                return self.reply(429, {"error": "rate_limited", "retry_after": rem},
                                  extra_headers={"Retry-After": str(max(1, rem))})
            capture, error, status = pool.start(
                device, ticket, body["voice"], initial_episode, web_url, DEVICE_OUTPUTS[height], title.strip(),
                position_ms=position_ms, restart=restart,
                expected_duration_ms=expected_duration_ms, allow_ac3=allow_ac3)
            if error:
                extra = SITE_BACKOFF.retry_after_header() if status == 429 else None
                return self.reply(status, {"error": error, **({"retry_after": int(extra["Retry-After"])} if extra else {})},
                                  extra_headers=extra)
        elif body.get("operation") == "media" and re.fullmatch(r"index|[0-9a-f]{32}", resource):
            capture = pool.active(device, ticket)
            if capture is None:
                return self.reply(410, {"error": "playback_closed"})
            if resource == "index" and capture.quality_lost_at is not None:
                return self.reply(503, {"error": capture.quality_error})
            if resource != "index":
                with capture.control_lock:
                    if capture.held and capture.held_first_media_at is None:
                        capture.held_first_media_at = time.monotonic()
        else:
            return self.reply(400, {"error": "playback_request"})
        with capture.control_lock:
            invalidated = capture.native_invalidated_generation
            published = capture.published_generation
        requested = generation if resource == "index" else int(resource, 16) // RESOURCE_SLOTS
        if invalidated is not None and requested == invalidated:
            return self.reply(410, {"error": "playback_generation"})
        if requested != published:
            return self.reply(410, {"error": "playback_generation"})
        media = capture.media(resource, generation)
        if media is None:
            return self.reply(404, {"error": "segment_unavailable"})
        content_type, payload = media
        self.reply(200, payload, content_type, capture.generation_position,
                   capture.sample["duration"] if capture.sample else None,
                   capture.web_voices if capture.web_url else VOICES, capture.sample["voice"] if capture.sample else None,
                   capture.subscription_days if body.get("operation") == "start" else None,
                   start_offset=capture.generation_start_offset, generation=published,
                   max_height=capture._normalized_capture_height() if capture.web_url else None)

    def reply(self, status, payload=None, content_type="application/json", capture_position=None,
              capture_duration=None, voices=VOICES, voice=None, subscription_days=None,
              start_offset=None, generation=None, extra_headers=None, max_height=None):
        data = b""
        if payload is not None:
            data = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("Connection", "close")
        sent_retry_after = False
        for k, v in (extra_headers or {}).items():
            if str(k).lower() == "retry-after":
                sent_retry_after = True
            self.send_header(k, str(v))
        if status == 429 and not sent_retry_after and isinstance(payload, dict) and payload.get("retry_after"):
            self.send_header("Retry-After", str(max(1, int(payload["retry_after"]))))
        if capture_position is not None:
            self.send_header("X-Capture-Position", str(capture_position))
        if start_offset is not None:
            self.send_header("X-Capture-Start-Offset", str(start_offset))
        if generation is not None:
            self.send_header("X-Capture-Generation", str(generation))
        if capture_duration is not None:
            self.send_header("X-Capture-Duration", str(capture_duration))
            self.send_header("X-Capture-Voices", json.dumps(voices))
        if voice is not None:
            self.send_header("X-Capture-Voice", str(voice))
        if type(subscription_days) is int and 0 <= subscription_days <= 9999:
            self.send_header("X-Capture-Subscription-Days", str(subscription_days))
        if type(max_height) is int and max_height in (480, 720, 1080, 2160):
            self.send_header("X-Capture-Height", str(max_height))
        self.end_headers()
        try:
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def log_request(self, code="-", size="-"):
        if not self.path.startswith("/fixture/"):
            super().log_request(code, size)


def shutdown(*_):
    raise KeyboardInterrupt


class PlaybackHTTPServer(ThreadingHTTPServer):
    request_queue_size = 64
    daemon_threads = True


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, shutdown)
    with PlaybackHTTPServer(("0.0.0.0", 8091), Handler) as server:
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pool.stop()
            if catalog is not None:
                catalog.close_warm()
