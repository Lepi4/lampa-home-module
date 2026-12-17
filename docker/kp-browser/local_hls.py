"""Write a local HLS sample from MPEG-TS segments already received by Chrome."""

from base64 import b64decode
from bisect import bisect_right
from collections import OrderedDict, deque
from dataclasses import dataclass
from functools import partial
import json
from math import ceil, isfinite
import re
try:
    import resource
except ImportError:
    resource = None
import subprocess
from tempfile import TemporaryFile
import time
from typing import BinaryIO
import unicodedata
from urllib.parse import urljoin, urlsplit
from uuid import uuid4
from site_backoff import SITE_BACKOFF


RESOURCE_SLOTS = 1_000_000_000
VOD_CLOCK_TOLERANCE = 0.25


@dataclass(frozen=True)
class Segment:
    sequence: int
    duration: float
    url: str


@dataclass(frozen=True)
class Renditions:
    video: str
    audio: str
    bandwidth: int = 0


class InsufficientCoverage(ValueError):
    pass


class HlsRecoverable(ValueError):
    pass


class PermanentCdpError(RuntimeError):
    pass
    """Recoverable HLS window state that can be rebuilt on a fresh playback generation."""
    pass


def is_transport_stream(payload):
    return len(payload) >= 376 and len(payload) % 188 == 0 and payload[0] == payload[188] == 0x47


SEGMENT_BYTE_LIMIT = 16 * 1024 * 1024
HD_SEGMENT_BYTE_LIMIT = 24 * 1024 * 1024
UHD_SEGMENT_BYTE_LIMIT = 80 * 1024 * 1024


def rendition_dimensions_match(decoded, declared):
    # Some SD playlists omit horizontal codec padding (e.g. 720 vs 736).
    width_delta = decoded[0] - declared[0]
    return (decoded[1] == declared[1] and 0 < declared[0]
            and (0 <= width_delta <= 1 or (0 < declared[1] <= 576 and 0 <= width_delta <= 16)))


def decode_chrome_segment(response, *, max_bytes=SEGMENT_BYTE_LIMIT):
    """Decode a completed Network.getResponseBody result without re-fetching its URL."""
    body = response.get("body")
    if response.get("base64Encoded") is not True or not isinstance(body, str):
        raise ValueError("Chrome did not return a binary response")
    if len(body) > 4 * ((max_bytes + 2) // 3):
        raise ValueError("Chrome response exceeds segment limit")
    payload = b64decode(body, validate=True)
    if len(payload) > max_bytes or not is_transport_stream(payload):
        raise ValueError("invalid MPEG-TS response")
    return payload


class TelemetryRing:
    """Bounded call-timing ring buffer and safe per-operation aggregates (allowlist only)."""

    def __init__(self, max_recent=24):
        self.recent = deque(maxlen=max_recent)
        self.ops = {}

    def record(self, op, wall_ms, *, ok=True, cpu_ms=None, rc=None, exc_type=None, size_bytes=None):
        wall_ms = round(float(wall_ms), 2)
        entry = {"op": str(op), "ms": wall_ms, "ok": bool(ok)}
        if cpu_ms is not None:
            entry["cpu_ms"] = round(float(cpu_ms), 2)
        if rc is not None:
            entry["rc"] = int(rc)
        if exc_type:
            entry["exc"] = str(exc_type)
        if size_bytes is not None:
            entry["bytes"] = int(size_bytes)
        self.recent.append(entry)

        stat = self.ops.get(op)
        if stat is None:
            stat = {"count": 0, "errors": 0, "total_ms": 0.0, "max_ms": 0.0, "samples": deque(maxlen=256)}
            if cpu_ms is not None:
                stat["cpu_ms"] = 0.0
            self.ops[op] = stat
        stat["count"] += 1
        if not ok:
            stat["errors"] += 1
            if exc_type:
                stat["last_exc"] = str(exc_type)
            if rc is not None:
                stat["last_rc"] = int(rc)
        stat["total_ms"] = round(stat["total_ms"] + wall_ms, 2)
        if wall_ms > stat["max_ms"]:
            stat["max_ms"] = wall_ms
        stat["samples"].append(wall_ms)
        if cpu_ms is not None:
            stat["cpu_ms"] = round(stat.get("cpu_ms", 0.0) + float(cpu_ms), 2)

    def summary(self):
        by_op = {}
        for op, stat in self.ops.items():
            ordered = sorted(stat["samples"])
            p95 = ordered[min(len(ordered) - 1, int((len(ordered) - 1) * 0.95))] if ordered else 0.0
            row = {
                "count": stat["count"],
                "errors": stat["errors"],
                "total_ms": stat["total_ms"],
                "p95_ms": p95,
                "max_ms": stat["max_ms"],
            }
            if "cpu_ms" in stat:
                row["cpu_ms"] = stat["cpu_ms"]
            if "last_exc" in stat:
                row["last_exc"] = stat["last_exc"]
            if "last_rc" in stat:
                row["last_rc"] = stat["last_rc"]
            by_op[op] = row
        return {"by_op": by_op, "recent": list(self.recent)}


def _children_cpu_seconds():
    if resource is None:
        return None
    usage = resource.getrusage(resource.RUSAGE_CHILDREN)
    return usage.ru_utime + usage.ru_stime


def probe_transport_segment(payload, kind, dimensions=None, *, telemetry=None, allow_ac3=False):
    """Validate one original split rendition and return its actual start PTS in seconds."""
    codecs_by_kind = {
        "video": {"h264", "hevc"},
        "audio": {"aac", "ac3", "eac3"} if allow_ac3 else {"aac"},
    }
    if kind not in codecs_by_kind or not is_transport_stream(payload):
        raise ValueError("invalid MPEG-TS rendition")
    started = time.perf_counter()
    cpu_before = _children_cpu_seconds() if telemetry is not None else None
    rc = None
    exc_type = None
    ok = False
    try:
        result = subprocess.run(
            ["ffprobe", "-v", "error", "-f", "mpegts", "-protocol_whitelist", "pipe",
             "-show_entries", "stream=codec_type,codec_name,start_time,width,height", "-of", "json", "-i", "pipe:0"],
            input=payload, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, check=True, timeout=5,
        )
        rc = result.returncode
        streams = [stream for stream in json.loads(result.stdout)["streams"] if stream.get("codec_type") in codecs_by_kind]
        if len(streams) != 1 or streams[0].get("codec_type") != kind or streams[0].get("codec_name") not in codecs_by_kind[kind]:
            observed = ",".join(str(stream.get("codec_name")) for stream in streams)
            raise ValueError(f"unexpected MPEG-TS {kind} codec: {observed}")
        stream = streams[0]
        if kind == "video" and not rendition_dimensions_match(dimensions, (stream["width"], stream["height"])):
            raise ValueError(f"MPEG-TS dimensions {stream.get('width')}x{stream.get('height')} differ from Chrome")
        pts = float(stream["start_time"])
        if not isfinite(pts):
            raise ValueError("invalid MPEG-TS start PTS")
        ok = True
        return pts
    except subprocess.CalledProcessError as error:
        rc = error.returncode
        exc_type = type(error).__name__
        raise ValueError("unable to read MPEG-TS metadata") from error
    except (OSError, subprocess.SubprocessError, KeyError, TypeError) as error:
        exc_type = type(error).__name__
        raise ValueError("unable to read MPEG-TS metadata") from error
    except ValueError as error:
        exc_type = type(error).__name__
        raise
    finally:
        if telemetry is not None:
            cpu_after = _children_cpu_seconds()
            cpu_ms = (cpu_after - cpu_before) * 1000.0 if cpu_before is not None and cpu_after is not None else None
            telemetry.record(
                f"ffprobe:{kind}", (time.perf_counter() - started) * 1000.0,
                ok=ok, cpu_ms=cpu_ms, rc=rc, exc_type=exc_type, size_bytes=len(payload),
            )


class VodTimeline:
    """Translate title-relative positions on a complete, explicitly marked HLS VOD."""

    def __init__(self, url, text, duration, *, duration_tolerance=0.5, allow_shorter_tail=False):
        tags = {line.strip() for line in text.splitlines()}
        if not {"#EXT-X-PLAYLIST-TYPE:VOD", "#EXT-X-ENDLIST"} <= tags:
            raise ValueError("source playlist does not declare a complete VOD timeline")
        self.segments = parse_media_playlist(url, text)
        starts = []
        end = 0.0
        for segment in self.segments:
            starts.append(end)
            end += segment.duration
        if not isfinite(duration) or duration <= 0:
            raise ValueError("source playlist duration differs from Chrome")
        lower_tolerance = (min(120.0, max(float(duration_tolerance), 0.05 * duration))
                           if allow_shorter_tail else duration_tolerance)
        if end - duration > duration_tolerance or duration - end > lower_tolerance:
            raise ValueError("source playlist duration differs from Chrome")
        self.starts = starts
        self.duration = end

    def starting_sequence(self, position, previous=None):
        if not isfinite(position) or not 0 <= position < self.duration:
            raise ValueError("position outside source playlist")
        index = bisect_right(self.starts, position) - 1
        sequence = self.segments[index].sequence
        if previous is None:
            return sequence
        first, last = previous
        if sequence < first:
            raise ValueError("backward seek requires a new HLS generation")
        return min(last, max(first, sequence - 3))

    def position_of(self, sequence):
        index = sequence - self.segments[0].sequence
        if not 0 <= index < len(self.starts):
            raise ValueError("sequence outside source playlist")
        return self.starts[index]


class ChromeSegmentInbox:
    """Track only expected segment responses from one Chrome tab and one generation."""

    def __init__(self, *, max_segments=16, buffer_unselected=False, max_body_bytes=SEGMENT_BYTE_LIMIT):
        if max_segments < 1 or max_body_bytes < 376:
            raise ValueError("invalid Chrome segment buffer")
        self.max_segments = max_segments
        self.max_body_bytes = max_body_bytes
        self.buffer_unselected = buffer_unselected
        self.expected = set()
        self.audio_urls = set()
        self.pending = OrderedDict()
        self.ready = OrderedDict()
        self.read_attempts = {}

    def reset(self):
        self.expected.clear()
        self.audio_urls.clear()
        self.pending.clear()
        self.ready.clear()
        self.read_attempts.clear()

    def _clear_ready_attempts(self, url, request_id=None):
        if request_id is not None:
            self.read_attempts.pop((url, request_id), None)
            return
        for key in [k for k in self.read_attempts if k[0] == url]:
            del self.read_attempts[key]

    def expect(self, urls, *, audio_urls=None):
        expected = set(urls)
        if len(expected) > self.max_segments:
            raise ValueError("too many expected Chrome segments")
        self.expected = expected
        if audio_urls is not None:
            self.audio_urls = set(audio_urls)
        if self.buffer_unselected:
            return
        for request_id in tuple(self.pending):
            if self.pending[request_id] not in expected:
                del self.pending[request_id]
        for url in tuple(self.ready):
            if url not in expected:
                rid = self.ready.pop(url)
                self._clear_ready_attempts(url, rid)

    def event(self, message):
        method = message.get("method")
        params = message.get("params", {})
        request_id = params.get("requestId")
        if not request_id:
            return
        if method == "Network.responseReceived":
            response = params["response"]
            url = response.get("url")
            status = response.get("status")
            if status == 429:
                SITE_BACKOFF.observe(429, response.get("headers") or {})
                return
            if status != 200 or not self.accepts(response):
                return
            self.pending[request_id] = url
            if len(self.pending) > self.max_segments:
                self.pending.popitem(last=False)
        elif method in ("Network.loadingFinished", "Network.loadingFailed"):
            url = self.pending.pop(request_id, None)
            if url is not None and method == "Network.loadingFinished":
                previous_rid = self.ready.get(url)
                if previous_rid is not None and previous_rid != request_id:
                    self._clear_ready_attempts(url, previous_rid)
                self.ready[url] = request_id
                self.ready.move_to_end(url)
                if len(self.ready) > self.max_segments:
                    evict_url = next((u for u in self.ready if u not in self.expected), None)
                    if evict_url is None:
                        evict_url = next(iter(self.ready))
                    evict_rid = self.ready.pop(evict_url)
                    self._clear_ready_attempts(evict_url, evict_rid)

    def accepts(self, response):
        url = response.get("url", "")
        if url in self.expected:
            return True
        if not self.buffer_unselected:
            return False
        mime = response.get("mimeType", "").partition(";")[0].lower()
        return mime == "video/mp2t" or urlsplit(url).path.lower().endswith(".ts")

    def can_collect(self, url):
        return url in self.expected

    def collect(self, call, decode=None, *, urls=None):
        decoder = decode if decode is not None else partial(decode_chrome_segment, max_bytes=self.max_body_bytes)
        payloads = {}
        failures = set()
        for url, request_id in tuple(self.ready.items()):
            if (urls is not None and url not in urls) or not self.can_collect(url) or self.ready.get(url) != request_id:
                continue
            key = (url, request_id)
            try:
                payloads[url] = self.read_body(call, request_id, decoder)
                if self.ready.get(url) == request_id:
                    del self.ready[url]
                self.read_attempts.pop(key, None)
            except (PermanentCdpError, ValueError):
                if self.ready.get(url) == request_id:
                    del self.ready[url]
                self.read_attempts.pop(key, None)
                failures.add(url)
            except RuntimeError:
                attempts = self.read_attempts.get(key, 0) + 1
                if attempts >= 2:
                    if self.ready.get(url) == request_id:
                        del self.ready[url]
                    self.read_attempts.pop(key, None)
                    failures.add(url)
                else:
                    self.read_attempts[key] = attempts
        return payloads, failures

    def read_body(self, call, request_id, decoder):
        return decoder(call("Network.getResponseBody", requestId=request_id))


@dataclass
class SegmentTransfer:
    file: BinaryIO
    expected_size: int | None = None
    command: int | None = None
    size: int = 0
    prefix: bytes | None = None
    finished: dict | None = None
    whole_body: bool = False
    url: str | None = None


class StreamingSegmentInbox(ChromeSegmentInbox):
    """Stream large responses to temporary files while retaining the small-response path."""

    STORAGE_LIMIT = 192 * 1024 * 1024
    _AUDIO_PROTECT_BYTES = 2 * 1024 * 1024

    def __init__(self, *, storage_limit=STORAGE_LIMIT, **options):
        super().__init__(**options)
        self.storage_limit = max(1, int(storage_limit))
        self.transfers = OrderedDict()
        self.commands = {}
        self.stored_bytes = 0

    def reset(self):
        for request_id in tuple(self.transfers):
            self.discard(request_id)
        self.commands.clear()
        super().reset()

    def discard(self, request_id):
        transfer = self.transfers.pop(request_id)
        self.commands.pop(transfer.command, None)
        self.stored_bytes -= transfer.size
        transfer.file.close()

    def _pick_eviction_candidate(self, current_item):
        expected = frozenset(self.expected)
        audio_urls = frozenset(self.audio_urls)
        completed = [
            (rid, other) for rid, other in self.transfers.items()
            if other is not current_item and other.finished is not None and other.prefix is not None
        ]
        if not completed:
            return None
        # Tier 1: completed transfers outside expected (prefer large video segments on early start).
        tier1 = [(rid, other) for rid, other in completed if other.url not in expected]
        if tier1:
            if not expected:
                large = [rid for rid, other in tier1 if other.size > self._AUDIO_PROTECT_BYTES]
                if large:
                    return large[0]
            return tier1[0][0]
        # Tier 2: protect audio track segments from 4K video bursts.
        tier2 = [
            rid for rid, other in completed
            if other.url not in audio_urls and other.size > self._AUDIO_PROTECT_BYTES
        ]
        if tier2:
            return tier2[0]
        # Tier 3: fallback to oldest completed transfer.
        return completed[0][0]

    def append(self, item, data, *, prefix=False):
        length = len(data)
        if item.size + length > self.max_body_bytes:
            raise ValueError("Chrome response exceeds segment limit")
        while self.stored_bytes + length > self.storage_limit:
            completed = self._pick_eviction_candidate(item)
            if completed is None:
                raise ValueError("Chrome stream storage limit")
            self.discard(completed)
        if prefix:
            item.prefix = data
        else:
            item.file.write(data)
        item.size += length
        self.stored_bytes += length

    def event(self, message, send=None):
        command = message.get("id")
        params = message.get("params", {})
        request_id = self.commands.pop(command, None) if command is not None else params.get("requestId")
        item = self.transfers.get(request_id)
        method = message.get("method")
        # If Chrome rejected streaming, collect the completed body before it
        # ages out of the inspector buffer while waiting for the HLS window.
        if (item is None and method == "Network.loadingFinished"
                and request_id in self.pending and send is not None
                and self.start_transfer(send, request_id, None, finished=message)):
            return
        if item is not None:
            try:
                if command is not None:
                    result = message["result"]
                    payload = (decode_chrome_segment(result, max_bytes=self.max_body_bytes) if item.whole_body
                               else b64decode(result["bufferedData"], validate=True))
                    self.append(item, payload, prefix=True)
                elif method == "Network.dataReceived" and "data" in params:
                    self.append(item, b64decode(params["data"], validate=True))
                elif method == "Network.loadingFinished":
                    item.finished = message
                    if item.prefix is None:
                        return
                elif method == "Network.loadingFailed":
                    self.discard(request_id)
                if command is not None and item.finished is not None:
                    super().event(item.finished)
            except (KeyError, TypeError, ValueError, OSError):
                self.discard(request_id)
                if item.finished is not None:
                    if (item.whole_body or send is None or not self.start_transfer(
                            send, request_id, item.expected_size, finished=item.finished)):
                        super().event(item.finished)
        super().event(message)
        if method == "Network.responseReceived" and request_id in self.pending and request_id not in self.transfers:
            response = params["response"]
            headers = {name.lower(): str(value) for name, value in response.get("headers", {}).items()}
            declared = headers.get("content-length", "")
            if send is not None:
                # Chrome can fetch audio well ahead of the published window.
                # Retain small responses as streams too, before video evicts them.
                identity = headers.get("content-encoding", "identity").strip().lower() == "identity"
                expected_size = int(declared) if declared.isdecimal() and identity else None
                self.start_transfer(send, request_id, expected_size)
        # A completed stream can be evicted by the base inbox or replaced by a retry.
        if method in ("Network.responseReceived", "Network.loadingFinished") or command is not None:
            retained = set(self.ready.values()) | self.pending.keys()
            for rid in tuple(self.transfers):
                if rid not in retained:
                    self.discard(rid)

    def start_transfer(self, send, request_id, expected_size, *, finished=None):
        if expected_size is not None and expected_size > self.max_body_bytes:
            return False
        while len(self.transfers) >= self.max_segments:
            completed = self._pick_eviction_candidate(None)
            if completed is None:
                return False
            self.discard(completed)
        try:
            item = SegmentTransfer(TemporaryFile(), expected_size, finished=finished,
                                   whole_body=finished is not None, url=self.pending.get(request_id))
        except OSError:
            return False
        self.transfers[request_id] = item
        method = "Network.getResponseBody" if item.whole_body else "Network.streamResourceContent"
        item.command = send(method, requestId=request_id)
        self.commands[item.command] = request_id
        return True

    def read_body(self, call, request_id, decoder):
        item = self.transfers.get(request_id)
        if item is None:
            return super().read_body(call, request_id, decoder)
        try:
            item.file.seek(0)
            payload = item.prefix + item.file.read()
            if (len(payload) != item.size or (item.expected_size is not None and len(payload) != item.expected_size)
                    or not is_transport_stream(payload)):
                raise ValueError("invalid streamed MPEG-TS response")
            self.discard(request_id)
            return payload
        except ValueError:
            self.discard(request_id)
            raise


class ChromePlaylistInbox(ChromeSegmentInbox):
    """Observe bounded HLS playlists already loaded by the current browser tab."""

    def __init__(self, **options):
        super().__init__(**options)
        self.commands = {}
        self.bodies = OrderedDict()

    def reset(self):
        self.commands.clear()
        self.bodies.clear()
        super().reset()

    def accepts(self, response):
        mime = response.get("mimeType", "").partition(";")[0].lower()
        path = urlsplit(response.get("url", "")).path.lower()
        return mime in ("application/vnd.apple.mpegurl", "application/x-mpegurl", "audio/mpegurl") or path.endswith(".m3u8")

    def event(self, message, send=None):
        command = message.get("id")
        if command is not None:
            pending = self.commands.pop(command, None)
            if pending is not None and "error" not in message and "result" in message:
                request_id, url = pending
                if self.ready.get(url) == request_id:
                    self.bodies[request_id] = message["result"]
                    self.bodies.move_to_end(request_id)
                    while len(self.bodies) > self.max_segments:
                        self.bodies.popitem(last=False)
            return
        method = message.get("method")
        params = message.get("params", {})
        request_id = params.get("requestId")
        url = self.pending.get(request_id) if method == "Network.loadingFinished" and request_id else None
        super().event(message)
        # Collect small playlists as soon as Chrome finishes them so incoming
        # segment bursts cannot evict them from the inspector response cache.
        if url is not None and send is not None and self.ready.get(url) == request_id:
            cmd = send("Network.getResponseBody", requestId=request_id)
            self.commands[cmd] = (request_id, url)
        if method in ("Network.loadingFinished", "Network.responseReceived"):
            retained = set(self.ready.values())
            for cached_rid in tuple(self.bodies):
                if cached_rid not in retained:
                    del self.bodies[cached_rid]

    def read_body(self, call, request_id, decoder):
        cached = self.bodies.pop(request_id, None)
        if cached is not None:
            return decoder(cached)
        return super().read_body(call, request_id, decoder)

    def collect(self, call):
        return super().collect(call, decode_chrome_playlist)

    def can_collect(self, url):
        return True


def decode_chrome_playlist(response, *, max_bytes=2 * 1024 * 1024):
    body = response.get("body")
    if not isinstance(body, str):
        raise ValueError("invalid Chrome playlist response")
    if response.get("base64Encoded"):
        if len(body) > 4 * ((max_bytes + 2) // 3):
            raise ValueError("Chrome playlist exceeds limit")
        body = b64decode(body, validate=True).decode("utf-8-sig")
    if len(body.encode("utf-8")) > max_bytes or not body.startswith("#EXTM3U"):
        raise ValueError("invalid Chrome playlist")
    return body


_ATTRIBUTE = re.compile(r'([A-Z0-9-]+)=("[^"\r\n]*"|[^,"\r\n]+)(?:,|$)')


def _attributes(line):
    attributes = {}
    offset = 0
    while offset < len(line):
        match = _ATTRIBUTE.match(line, offset)
        if not match or match[1] in attributes:
            raise ValueError("invalid HLS attributes")
        attributes[match[1]] = match[2].strip('"')
        offset = match.end()
    return attributes


def _source_url(base, path):
    url = urljoin(base, path)
    safe = urlsplit(url)
    if safe.scheme != "https" or not safe.hostname or safe.username is not None or safe.fragment:
        raise ValueError("unsupported source URL")
    return url


def selected_renditions(url, text, dimensions, audio_label, *, audio_lang=None):
    """Match the browser-confirmed dimensions and audio label to a split HLS variant."""
    lines = text.splitlines()
    if not lines or lines[0].strip() != "#EXTM3U" or not audio_label:
        raise ValueError("invalid HLS master or audio selection")
    videos, all_audios = [], []
    variant = None
    for raw in lines[1:]:
        line = raw.strip()
        if line.startswith(("#EXT-X-SESSION-KEY:", "#EXT-X-KEY:")):
            raise ValueError("protected HLS is unsupported")
        if line.startswith("#EXT-X-MEDIA:"):
            attrs = _attributes(line.partition(":")[2])
            if attrs.get("TYPE") == "AUDIO" and attrs.get("URI") and attrs.get("GROUP-ID"):
                all_audios.append((attrs["GROUP-ID"], attrs["URI"], attrs.get("NAME", ""), attrs.get("LANGUAGE", "")))
        elif line.startswith("#EXT-X-STREAM-INF:"):
            if variant is not None:
                raise ValueError("variant missing URI")
            variant = _attributes(line.partition(":")[2])
        elif line and not line.startswith("#") and variant is not None:
            resolution = re.fullmatch(r"([0-9]{1,5})x([0-9]{1,5})", variant.get("RESOLUTION", ""))
            if (resolution and rendition_dimensions_match(dimensions, tuple(map(int, resolution.groups())))
                    and variant.get("AUDIO")):
                bandwidth = variant.get("BANDWIDTH", "")
                if bandwidth.isascii() and bandwidth.isdecimal() and 0 < int(bandwidth) <= 200_000_000:
                    videos.append((variant["AUDIO"], line, int(bandwidth)))
            variant = None
    if variant is not None:
        raise ValueError("variant missing URI")

    def exact_key(value):
        return " ".join(str(value or "").split()).casefold()

    def norm_key(value):
        folded = " ".join(unicodedata.normalize("NFKC", str(value or "")).replace("ё", "е").replace("Ё", "Е").split())
        return re.sub(r"^\d+\.\s*", "", folded).casefold()

    def clean_key(value):
        stripped = re.sub(r"\s*(?:\([^)]*\)|\[[^\]]*\])\s*", " ", str(value or ""))
        stripped = re.sub(r"(?:^|\s)(?:ac3|eac3|aac|ddp?|5\.1|2\.0|7\.1|ru|rus|en|eng|orig|original|4k|hdr)\b", " ",
                          stripped, flags=re.IGNORECASE)
        return norm_key(stripped)

    def build_matches(audio_entries):
        return {
            Renditions(_source_url(url, video), _source_url(url, audio_uri), bandwidth)
            for group, video, bandwidth in videos
            for audio_group, audio_uri, _, _ in audio_entries if group == audio_group
        }

    video_groups = {group for group, _, _ in videos}
    group_audios = [entry for entry in all_audios if entry[0] in video_groups]
    stages = [
        [entry for entry in all_audios if exact_key(entry[2]) == exact_key(audio_label)],
        [entry for entry in all_audios if norm_key(entry[2]) == norm_key(audio_label)],
        [entry for entry in all_audios if clean_key(entry[2]) == clean_key(audio_label)],
        group_audios if len(group_audios) == 1 else [],
    ]
    lang_target = exact_key(audio_lang)
    for matched_audios in stages:
        if not matched_audios:
            continue
        matches = build_matches(matched_audios)
        if len(matches) == 1:
            return matches.pop()
        if len(matches) > 1 and lang_target:
            narrowed = [entry for entry in matched_audios if exact_key(entry[3]) == lang_target]
            if narrowed:
                matches = build_matches(narrowed)
                if len(matches) == 1:
                    return matches.pop()
        if len(matches) > 1:
            raise ValueError("ambiguous_audio_match")
    raise ValueError("HLS selection missing or ambiguous")


def parse_media_playlist(url, text):
    """Read plain MPEG-TS media playlists without resolving external resources."""
    lines = text.splitlines()
    if not lines or lines[0].strip() != "#EXTM3U":
        raise ValueError("invalid HLS playlist")
    sequence, duration = 0, None
    result = []
    for raw in lines[1:]:
        line = raw.strip()
        if line.startswith(("#EXT-X-KEY:", "#EXT-X-SESSION-KEY:", "#EXT-X-MAP:",
                            "#EXT-X-BYTERANGE:", "#EXT-X-DISCONTINUITY", "#EXT-X-STREAM-INF:")):
            raise ValueError("unsupported playlist for local sample")
        if line.startswith("#EXT-X-MEDIA-SEQUENCE:"):
            sequence = int(line.partition(":")[2])
            if sequence < 0 or result:
                raise ValueError("invalid media sequence")
        elif line.startswith("#EXTINF:"):
            if duration is not None:
                raise ValueError("segment missing URL")
            duration = float(line.partition(":")[2].split(",", 1)[0])
            if not isfinite(duration) or duration <= 0:
                raise ValueError("invalid segment duration")
        elif line and not line.startswith("#"):
            if duration is None:
                raise ValueError("segment missing duration")
            result.append(Segment(sequence + len(result), duration, _source_url(url, line)))
            duration = None
    if duration is not None or not result:
        raise ValueError("incomplete media playlist")
    return result


def common_window(video, audio, timestamps, *, minimum_overlap):
    """Select segments covering a common MPEG-TS timeline. Timestamps are in seconds."""
    if not isfinite(minimum_overlap) or minimum_overlap <= 0:
        raise ValueError("invalid minimum overlap")

    def spans(segments):
        ranges = []
        for segment in segments:
            start = timestamps.get(segment.url)
            if start is None or not isfinite(start):
                raise ValueError("missing or invalid segment PTS")
            end = start + segment.duration
            if ranges:
                previous, previous_start, previous_end = ranges[-1]
                if (segment.sequence != previous.sequence + 1 or start <= previous_start
                        or abs(start - previous_end) > 0.1):
                    raise ValueError("discontinuous segment timeline")
            ranges.append((segment, start, end))
        if not ranges:
            raise ValueError("missing rendition")
        return ranges

    video_spans = spans(video)
    audio_spans = spans(audio)
    start = max(video_spans[0][1], audio_spans[0][1])
    end = min(video_spans[-1][2], audio_spans[-1][2])
    if end - start < minimum_overlap:
        raise InsufficientCoverage("insufficient common audio/video coverage")

    def overlapping(ranges):
        return [segment for segment, left, right in ranges if right > start and left < end]

    return overlapping(video_spans), overlapping(audio_spans), (start, end)


class RollingHls:
    """Publish a bounded, single-writer HLS window in a fresh generation directory."""

    def __init__(self, directory, dimensions, *, target_duration, bandwidth, max_segments=8, generation=0):
        if target_duration < 1 or bandwidth < 1 or max_segments < 2:
            raise ValueError("invalid rolling HLS limits")
        if not isinstance(generation, int) or not 0 <= generation <= 2147483647:
            raise ValueError("invalid rolling HLS generation")
        self.directory = directory
        self.dimensions = dimensions
        self.target_duration = target_duration
        self.max_segments = max_segments
        self.generation = generation
        self.next_resource = generation * RESOURCE_SLOTS
        self.playlists = {track: self._resource_name("m3u8") for track in ("video", "audio")}
        self.resources = {track: {} for track in self.playlists}
        self.resource_to_seq = {track: {} for track in self.playlists}
        self.source_segments = {track: {} for track in self.playlists}
        self.published = {}
        self.finished = False
        self.index = directory / "index.m3u8"
        width, height = dimensions
        self.master = (
            "#EXTM3U\n#EXT-X-VERSION:3\n"
            '#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="sound",NAME="Selected",DEFAULT=YES,AUTOSELECT=YES,'
            f'URI="{self.playlists["audio"]}"\n'
            f'#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},RESOLUTION={width}x{height},AUDIO="sound"\n'
            f'{self.playlists["video"]}\n'
        ).encode("ascii")

    def _resource_name(self, extension):
        if self.next_resource // RESOURCE_SLOTS != self.generation:
            raise ValueError("rolling HLS generation exhausted")
        name = f"{self.next_resource:032x}.{extension}"
        self.next_resource += 1
        return name

    def media(self, resource):
        if resource == "index":
            name, content_type = "index.m3u8", "application/vnd.apple.mpegurl"
        elif len(resource) == 32 and all(ch in "0123456789abcdef" for ch in resource):
            name = resource + ".m3u8"
            if name in self.playlists.values():
                content_type = "application/vnd.apple.mpegurl"
            else:
                name, content_type = resource + ".bin", "video/mp2t"
        else:
            return None
        try:
            return content_type, (self.directory / name).read_bytes()
        except FileNotFoundError:
            return None

    def _publish(self, name, data):
        target = self.directory / name
        temporary = target.with_suffix(".tmp")
        temporary.write_bytes(data)
        temporary.replace(target)

    def finish(self):
        if self.finished:
            return
        if len(self.published) != len(self.playlists):
            raise ValueError("cannot finish an unpublished HLS window")
        for name in self.playlists.values():
            contents = (self.directory / name).read_bytes()
            if not contents.endswith(b"#EXT-X-ENDLIST\n"):
                self._publish(name, contents + b"#EXT-X-ENDLIST\n")
        self.finished = True

    def update(self, video, audio, payloads, timestamps, *, minimum_overlap):
        video, audio, interval = common_window(video, audio, timestamps, minimum_overlap=minimum_overlap)
        tracks = {"video": video, "audio": audio}
        for track, segments in tracks.items():
            first, last = segments[0].sequence, segments[-1].sequence
            previous = self.published.get(track)
            if previous and (first < previous[0] or last < previous[1] or first > previous[1]):
                raise HlsRecoverable("rolling window changed generations")
            if len(segments) > self.max_segments:
                raise ValueError("rolling window exceeds segment limit")
            for segment in segments:
                if ceil(segment.duration) > self.target_duration:
                    raise HlsRecoverable("segment exceeds target duration")
                if segment.sequence not in self.resources[track] and not is_transport_stream(payloads[segment.url]):
                    raise ValueError("expected MPEG-TS payload")
        for track, segments in tracks.items():
            resources = self.resources[track]
            first = segments[0].sequence
            lines = ["#EXTM3U", "#EXT-X-VERSION:3", f"#EXT-X-TARGETDURATION:{self.target_duration}",
                     f"#EXT-X-MEDIA-SEQUENCE:{first}", "#EXT-X-START:TIME-OFFSET=0,PRECISE=YES"]
            for segment in segments:
                if segment.sequence not in resources:
                    name = self._resource_name("bin")
                    self._publish(name, payloads[segment.url])
                    resources[segment.sequence] = name
                    self.resource_to_seq[track][name] = segment.sequence
                    self.source_segments[track][segment.sequence] = segment, timestamps[segment.url]
                lines.extend((f"#EXTINF:{segment.duration:.6f},", resources[segment.sequence]))
            self._publish(self.playlists[track], "\n".join([*lines, ""]).encode("ascii"))
            self.published[track] = first, segments[-1].sequence
            # Keep one extra window so clients with the preceding playlist can still finish requests.
            for sequence in [seq for seq in resources if seq < first - self.max_segments]:
                removed_name = resources.pop(sequence)
                self.resource_to_seq[track].pop(removed_name, None)
                (self.directory / removed_name).unlink(missing_ok=True)
                self.source_segments[track].pop(sequence, None)
        if not self.index.exists():
            self._publish(self.index.name, self.master)
        return interval


class ObservedHlsWindow:
    """Accumulate validated responses for one selected pair and publish its contiguous prefix."""

    def __init__(self, publisher, renditions, *, minimum_overlap, initial_min_segments=1, initial_min_ahead=0.0):
        self.publisher = publisher
        self.renditions = renditions
        self.minimum_overlap = minimum_overlap
        self.initial_min_segments = max(1, int(initial_min_segments))
        self.initial_min_ahead = max(0.0, float(initial_min_ahead))
        self.payloads = {}
        self.timestamps = {}
        self.segments = {}
        self.interval = None
        self.requested_position = None
        self.start_position = None
        self.start_offset = None
        self.vod_timelines = None
        self.previous_publishers = ()

    def restore_published_segments(self, kind, segments):
        for segment in segments:
            if segment.url in self.timestamps:
                continue
            for publisher in self.previous_publishers:
                saved = publisher.source_segments[kind].get(segment.sequence)
                if saved is None or saved[0] != segment:
                    continue
                name = publisher.resources[kind][segment.sequence]
                try:
                    self.payloads[segment.url] = (publisher.directory / name).read_bytes()
                except FileNotFoundError:
                    continue
                self.timestamps[segment.url] = saved[1]
                break

    def timelines(self, video_url, video_text, audio_url, audio_text, duration):
        source = (video_url, video_text, audio_url, audio_text, duration)
        if self.vod_timelines is None or self.vod_timelines[0] != source:
            video = VodTimeline(video_url, video_text, duration)
            audio = VodTimeline(audio_url, audio_text, duration, duration_tolerance=2, allow_shorter_tail=True)
            self.vod_timelines = source, (video, audio)
        return self.vod_timelines[1]

    def readiness(self):
        return {
            kind: {
                "expected": [sequence for (track, sequence) in self.segments if track == kind],
                "received": [sequence for (track, sequence), segment in self.segments.items()
                             if track == kind and segment.url in self.timestamps],
            }
            for kind in ("video", "audio")
        }

    def missing_prefix_target(self):
        """Return earliest missing (track, sequence, position) blocking the contiguous prefix."""
        if not self.segments or self.vod_timelines is None:
            return None
        _, timelines = self.vod_timelines
        candidates = []
        for kind, timeline in zip(("video", "audio"), timelines):
            seqs = sorted(seq for (track, seq) in self.segments if track == kind)
            if not seqs:
                continue
            for seq in seqs:
                seg = self.segments.get((kind, seq))
                if seg is not None and seg.url not in self.timestamps:
                    try:
                        pos = timeline.position_of(seq)
                    except ValueError:
                        pos = 0.0
                    candidates.append((pos, kind, seq))
                    break
        if not candidates:
            return None
        pos, kind, seq = min(candidates, key=lambda item: item[0])
        return kind, seq, pos

    def follow_startup_position(self, position):
        if self.interval is not None or self.requested_position is None or self.vod_timelines is None:
            return False
        if position <= self.requested_position:
            return False
        _, timelines = self.vod_timelines
        for kind, timeline in zip(("video", "audio"), timelines):
            if not 0 <= position < timeline.duration:
                return False
            sequence = timeline.starting_sequence(position)
            needed = self.initial_min_segments
            for offset in range(needed):
                seg = self.segments.get((kind, sequence + offset))
                if seg is None:
                    if offset > 0 and sequence + offset > timeline.segments[-1].sequence:
                        break
                    return False
                if seg.url not in self.timestamps:
                    return False
        self.requested_position = position
        return True

    def reuse_unchanged_tracks(self, previous):
        for (track, _), segment in previous.segments.items():
            if getattr(self.renditions, track) != getattr(previous.renditions, track):
                continue
            if track == "video" and self.publisher.dimensions != previous.publisher.dimensions:
                continue
            if segment.url in previous.timestamps:
                self.payloads[segment.url] = previous.payloads[segment.url]
                self.timestamps[segment.url] = previous.timestamps[segment.url]

    def update(self, renditions, video, audio, collect, *, timelines=None):
        if renditions != self.renditions:
            raise ValueError("rendition change requires a new HLS generation")
        if self.publisher.finished:
            return None, set()
        tracks = {"video": video, "audio": audio}
        candidates = {}
        for kind, segments in tracks.items():
            if not 0 < len(segments) <= self.publisher.max_segments:
                raise ValueError("invalid observed HLS window size")
            if any(b.sequence != a.sequence + 1 for a, b in zip(segments, segments[1:])):
                raise ValueError("noncontiguous input playlist")
            previous = self.publisher.published.get(kind)
            if previous and not (previous[0] <= segments[0].sequence <= previous[1] <= segments[-1].sequence):
                raise HlsRecoverable("observed HLS window left its published range")
            for segment in segments:
                key = kind, segment.sequence
                if key in self.segments and self.segments[key] != segment:
                    raise ValueError("segment changed within an HLS generation")
                candidates[key] = segment

        payloads, timestamps, failures = collect(video, audio)
        expected = {segment.url for segment in candidates.values()}
        for url in set(payloads) & set(timestamps) & expected:
            self.payloads[url] = payloads[url]
            self.timestamps[url] = timestamps[url]
        for kind, segments in tracks.items():
            self.restore_published_segments(kind, segments)
        self.payloads = {url: self.payloads[url] for url in expected if url in self.payloads}
        self.timestamps = {url: self.timestamps[url] for url in self.payloads}
        self.segments = candidates

        def prefix(segments):
            for count, segment in enumerate(segments):
                if segment.url not in self.timestamps:
                    return segments[:count]
            return segments

        if (self.interval is None and timelines is not None and self.requested_position is not None
                and len(audio) > 1 and audio[0].url not in self.timestamps and audio[1].url in self.timestamps
                and self.requested_position + VOD_CLOCK_TOLERANCE >= timelines[1].position_of(audio[1].sequence)):
            # The browser can start audio in the next fragment at a video boundary.
            # Publish only when the observed audio still covers the target within the same PTS tolerance.
            audio = audio[1:]
        video, audio = prefix(video), prefix(audio)
        if not video or not audio:
            return None, failures
        if timelines is not None:
            offsets = [
                self.timestamps[segment.url] - timeline.position_of(segment.sequence)
                for timeline, segments in zip(timelines, (video, audio))
                for segment in segments
            ]
            if max(offsets) - min(offsets) > VOD_CLOCK_TOLERANCE:
                raise ValueError("audio and video do not share the expected VOD clock")
        try:
            aligned_video, aligned_audio, interval = common_window(video, audio, self.timestamps, minimum_overlap=self.minimum_overlap)
        except InsufficientCoverage:
            return None, failures
        if self.interval is not None and interval[1] <= self.interval[1]:
            return None, failures
        reaches_end = False
        if timelines is not None:
            v_tl, a_tl = timelines
            v_end = v_tl.position_of(video[-1].sequence) + video[-1].duration
            a_end = a_tl.position_of(audio[-1].sequence) + audio[-1].duration
            reaches_end = min(v_end, a_end) >= min(v_tl.duration, a_tl.duration) - 0.5
        anchor = None
        if self.interval is None and timelines is not None and self.requested_position is not None:
            first = aligned_video[0]
            start = timelines[0].position_of(first.sequence)
            offset = self.requested_position - start
            if -VOD_CLOCK_TOLERANCE <= offset < 0:
                offset = 0
            target_pts = self.timestamps[first.url] + offset
            if offset < 0 or target_pts >= interval[1]:
                return None, failures
            if target_pts + VOD_CLOCK_TOLERANCE < interval[0]:
                return None, failures
            if not reaches_end:
                if (len(aligned_video) < self.initial_min_segments
                        or len(aligned_audio) < self.initial_min_segments):
                    return None, failures
                if self.initial_min_ahead > 0:
                    common_end = min(timelines[0].duration, timelines[1].duration)
                    req_ahead = min(self.initial_min_ahead, max(0.0, common_end - self.requested_position - 0.5))
                    if interval[1] - target_pts < req_ahead:
                        return None, failures
            anchor = start, offset
        elif self.interval is None and not reaches_end:
            if len(aligned_video) < self.initial_min_segments or len(aligned_audio) < self.initial_min_segments:
                return None, failures
        self.interval = self.publisher.update(video, audio, self.payloads, self.timestamps,
                                              minimum_overlap=self.minimum_overlap)
        if anchor is not None:
            self.start_position, self.start_offset = anchor
        return self.interval, failures


def write_sample(directory, video, audio, payloads, dimensions, *, timestamps=None, minimum_overlap=1.0):
    """Write a finite two-rendition HLS sample. No source URL enters the output."""
    if timestamps is not None:
        video, audio, _ = common_window(video, audio, timestamps, minimum_overlap=minimum_overlap)
    tracks = {"video": video, "audio": audio}
    playlists = {name: f"{uuid4().hex}.m3u8" for name in tracks}
    for segments in tracks.values():
        if not segments or any(b.sequence != a.sequence + 1 for a, b in zip(segments, segments[1:])):
            raise ValueError("noncontiguous sample")
        for segment in segments:
            payload = payloads[segment.url]
            if not is_transport_stream(payload):
                raise ValueError("expected MPEG-TS payload")
    for name, segments in tracks.items():
        target = ceil(max(segment.duration for segment in segments))
        lines = ["#EXTM3U", "#EXT-X-VERSION:3", f"#EXT-X-TARGETDURATION:{target}",
                 f"#EXT-X-MEDIA-SEQUENCE:{segments[0].sequence}", "#EXT-X-PLAYLIST-TYPE:VOD"]
        for segment in segments:
            file = f"{uuid4().hex}.bin"
            (directory / file).write_bytes(payloads[segment.url])
            lines.extend((f"#EXTINF:{segment.duration:.6f},", file))
        (directory / playlists[name]).write_text("\n".join([*lines, "#EXT-X-ENDLIST", ""]), encoding="ascii")
    width, height = dimensions
    bandwidth = sum(ceil(max(len(payloads[segment.url]) * 8 / segment.duration
                             for segment in segments)) for segments in tracks.values())
    entry = (
        "#EXTM3U\n#EXT-X-VERSION:3\n"
        '#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="sound",NAME="Selected",DEFAULT=YES,AUTOSELECT=YES,'
        f'URI="{playlists["audio"]}"\n'
        f'#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},RESOLUTION={width}x{height},AUDIO="sound"\n{playlists["video"]}\n'
    )
    index = directory / "index.m3u8"
    index.write_text(entry, encoding="ascii")
    return index
