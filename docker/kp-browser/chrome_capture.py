"""Controls the video of an ordinary Chrome tab. Media stays in Chrome."""

from collections import OrderedDict
from email.utils import parsedate_to_datetime
import json
import os
import random
import re
import time
import urllib.request
from pathlib import Path
from urllib.parse import urlsplit
from local_hls import (ChromePlaylistInbox, PermanentCdpError, StreamingSegmentInbox, TelemetryRing, VOD_CLOCK_TOLERANCE,
                       VodTimeline, parse_media_playlist, probe_transport_segment, selected_renditions)
from site_backoff import SITE_BACKOFF, SiteRateLimited, is_kinopub_url


def select_live_window_start(timeline, position, previous, limit, cursor=None, held=False):
    """Compute the rolling LIVE window start sequence respecting client_cursor and held state."""
    if previous is None:
        return timeline.starting_sequence(position, None)
    if held:
        return previous[0]
    chrome_seq = timeline.starting_sequence(position, None)
    if chrome_seq < previous[0]:
        raise ValueError("backward seek requires a new HLS generation")
    chrome_start = max(previous[0], chrome_seq - 3)
    if cursor is None:
        return min(previous[1], chrome_start)
    floor_seq = max(previous[0], chrome_seq - max(1, limit - 2))
    return min(previous[1], max(floor_seq, min(chrome_start, cursor - 1)))


class LoginRequired(RuntimeError):
    pass


class EpisodeNotFound(RuntimeError):
    pass


CatalogueRateLimited = SiteRateLimited


class ChromeVideo:
    def __init__(self, profile, blank=False):
        import websocket

        self.profile = Path(profile)
        port = (self.profile / "DevToolsActivePort").read_text().splitlines()[0]
        if not port.isdecimal():
            raise RuntimeError("invalid Chrome debugger port")
        with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/list", timeout=2) as response:
            pages = json.load(response)
        page = next((p for p in pages if p.get("type") == "page" and
                     (p.get("url") == "about:blank" if blank else
                      urlsplit(p.get("url", "")).hostname == "kino.watch")), None)
        if page is None:
            raise RuntimeError("Chrome video tab unavailable")
        endpoint = urlsplit(page["webSocketDebuggerUrl"])
        if (endpoint.scheme != "ws" or endpoint.hostname != "127.0.0.1"
                or endpoint.port != int(port) or not re.fullmatch(r"/devtools/page/[0-9A-Fa-f]+", endpoint.path)):
            raise RuntimeError("invalid Chrome debugger endpoint")
        try:
            self.socket = websocket.create_connection(endpoint.geturl(), timeout=10, suppress_origin=True)
        except websocket.WebSocketException as error:
            raise OSError("Chrome debugger not ready") from error
        self.socket_error = websocket.WebSocketException
        self.counter = 0
        self.segment_inbox = None
        self.playlist_inbox = None
        self.observed_playlists = OrderedDict()
        self.observed_redirects = OrderedDict()
        self.playlist_document = OrderedDict()
        self.observed_segments = OrderedDict()
        self.observed_segment_bytes = 0
        self.max_observed_segment_bytes = 128 * 1024 * 1024
        self.seek_anchor_urls = set()
        self.catalogue_network = False
        self.catalogue_retry_at = 0
        self.cdp_telemetry = TelemetryRing(max_recent=24)
        self.ffprobe_telemetry = TelemetryRing(max_recent=24)
        self.last_playlist_failure_count = 0
        self.last_segment_failure_count = 0
        self.last_master_miss_reason = None
        self.failed_playlist_urls = set()
        self.cdp_error_counts = {}

    def enable_catalogue_network(self):
        self.catalogue_network = True
        self.call("Network.enable", maxTotalBufferSize=65536, maxResourceBufferSize=16384)

    def observe_catalogue_rate_limit(self, event):
        if event.get("method") != "Network.responseReceived":
            return
        response = event.get("params", {}).get("response") or {}
        if response.get("status") != 429 or not is_kinopub_url(response.get("url", "")):
            return
        remaining = SITE_BACKOFF.observe(429, response.get("headers") or {})
        self.catalogue_retry_at = max(self.catalogue_retry_at, time.monotonic() + remaining)

    def check_catalogue_rate_limit(self):
        SITE_BACKOFF.check()

    def enable_segment_inbox(self, inbox):
        """Enable a bounded buffer of ordinary Chrome network responses on this tab."""
        self.segment_inbox = inbox
        self.playlist_inbox = ChromePlaylistInbox(max_segments=96)
        # Inspector keeps binary response bodies encoded as base64.
        encoded_limit = 4 * ((inbox.max_body_bytes + 2) // 3)
        total_limit = min(256 * 1024 * 1024, max(128 * 1024 * 1024, encoded_limit * 4))
        if isinstance(inbox, StreamingSegmentInbox):
            # Keep enough inspector buffer for fallback HD/UHD segments without
            # letting burst traffic evict finished HLS playlists.
            total_limit = min(256 * 1024 * 1024, max(128 * 1024 * 1024, 2 * encoded_limit))
        self.call("Network.enable", maxTotalBufferSize=total_limit,
                  maxResourceBufferSize=encoded_limit)

    def prepare_for_reuse(self):
        self.reset_hls_inboxes(new_episode=True)
        self.segment_inbox = None
        self.playlist_inbox = None
        self.catalogue_network = False
        self.catalogue_retry_at = 0
        self.cdp_telemetry = TelemetryRing(max_recent=24)
        self.ffprobe_telemetry = TelemetryRing(max_recent=24)
        self.last_playlist_failure_count = 0
        self.last_segment_failure_count = 0
        self.cdp_error_counts.clear()

    def reset_hls_inboxes(self, *, new_episode=False):
        self.seek_anchor_urls.clear()
        if self.segment_inbox is not None:
            self.segment_inbox.reset()
            self.playlist_inbox.reset()
        if new_episode:
            self.observed_playlists.clear()
            self.observed_redirects.clear()
            self.playlist_document.clear()
            self.observed_segments.clear()
            self.observed_segment_bytes = 0
            self.failed_playlist_urls.clear()
            self.last_master_miss_reason = None

    def observe_redirect(self, message):
        if message.get("method") != "Network.requestWillBeSent":
            return
        params = message.get("params", {})
        request_url = (params.get("request") or {}).get("url", "")
        document_url = params.get("documentURL") or ""
        loader_id = params.get("loaderId")
        if request_url and document_url:
            self.playlist_document[request_url] = (loader_id, urlsplit(document_url).path)
            self.playlist_document.move_to_end(request_url)
            if len(self.playlist_document) > 256:
                self.playlist_document.popitem(last=False)
        response = params.get("redirectResponse") or {}
        if response.get("status") not in (301, 302, 303, 307, 308):
            return
        source = response.get("url", "")
        target = request_url
        for url in (source, target):
            parsed = urlsplit(url)
            if parsed.scheme != "https" or not parsed.hostname or parsed.username is not None:
                return
        if source != target:
            self.observed_redirects[source] = target
            self.observed_redirects.move_to_end(source)
            if len(self.observed_redirects) > 256:
                self.observed_redirects.popitem(last=False)
            if source in self.playlist_document and target not in self.playlist_document:
                self.playlist_document[target] = self.playlist_document[source]
            inbox = self.segment_inbox
            if inbox is not None and source in inbox.expected and len(inbox.expected) < inbox.max_segments:
                inbox.expect(inbox.expected | {target})

    def effective_url(self, url):
        for _ in range(8):
            target = self.observed_redirects.get(url)
            if target is None:
                return url
            url = target
        raise ValueError("unresolved Chrome HLS redirect chain")

    def collect_observed_playlists(self):
        if self.playlist_inbox is None:
            raise RuntimeError("Chrome HLS capture is not enabled")
        manifests, failures = self.playlist_inbox.collect(self.call)
        self.last_playlist_failure_count = len(failures)
        if failures:
            self.failed_playlist_urls.update(failures)
        for url, text in manifests.items():
            self.failed_playlist_urls.discard(url)
            self.observed_playlists[url] = text
            self.observed_playlists.move_to_end(url)
        while len(self.observed_playlists) > self.playlist_inbox.max_segments:
            oldest_media = next((url for url, text in self.observed_playlists.items()
                                 if "#EXT-X-STREAM-INF:" not in text), None)
            if oldest_media is None:
                self.observed_playlists.popitem(last=False)
            else:
                del self.observed_playlists[oldest_media]
        return failures

    def observed_renditions(self, master_url, state=None):
        """Resolve the current selection using only manifests collected from this tab."""
        if state is None:
            state = self.sample()
        if not state or not state["ready"]:
            return None
        if state["protected"]:
            raise RuntimeError("protected HLS is unsupported")
        manifests = self.observed_playlists
        if not state["audioLabel"] or master_url not in manifests:
            return None
        pair = selected_renditions(master_url, manifests[master_url],
                                   (state["width"], state["height"]), state["audioLabel"],
                                   audio_lang=state.get("audioLang"))
        video, audio = self.effective_url(pair.video), self.effective_url(pair.audio)
        if video not in manifests or audio not in manifests:
            return None
        return (pair, (state["width"], state["height"]),
                parse_media_playlist(video, manifests[video]),
                parse_media_playlist(audio, manifests[audio]))

    def _master_has_confirmed_segments(self, selection):
        _, _, video, audio = selection
        seg_urls = {seg.url for seg in (*video, *audio)}
        effective_urls = {self.effective_url(u) for u in seg_urls} | seg_urls
        if any(url in effective_urls for (url, _, _) in self.observed_segments):
            return True
        inbox = self.segment_inbox
        if inbox is not None:
            known = set(inbox.ready) | set(inbox.pending.values()) | inbox.expected
            if effective_urls & known:
                return True
        return False

    def find_observed_master(self, expected_path=None):
        self.collect_observed_playlists()
        state = self.sample()
        if not state or not state["ready"]:
            self.last_master_miss_reason = "player_not_ready"
            return None
        if state["protected"]:
            raise RuntimeError("protected HLS is unsupported")
        if not state.get("audioLabel"):
            self.last_master_miss_reason = "audio_not_selected"
            return None
        deduped = OrderedDict()
        last_reason = None
        for url, text in self.observed_playlists.items():
            if "#EXT-X-STREAM-INF:" not in text:
                continue
            if expected_path is not None:
                doc = self.playlist_document.get(url)
                if doc is not None and doc[1] != expected_path:
                    continue
            try:
                selection = self.observed_renditions(url, state)
                if selection is None:
                    last_reason = last_reason or "media_playlists_missing"
                    continue
                pair = selection[0]
                key = (self.effective_url(pair.video), self.effective_url(pair.audio))
                deduped[key] = (url, selection)
            except ValueError as exc:
                msg = str(exc)
                last_reason = "ambiguous_audio_match" if msg == "ambiguous_audio_match" else "rendition_mismatch"
                continue
        candidates = list(deduped.values())
        if not candidates:
            self.last_master_miss_reason = last_reason or "no_matching_master"
            return None
        if len(candidates) > 1:
            confirmed = [cand for cand in candidates if self._master_has_confirmed_segments(cand[1])]
            if len(confirmed) == 1:
                self.last_master_miss_reason = None
                return confirmed[0]
            self.last_master_miss_reason = "ambiguous_master"
            return None
        self.last_master_miss_reason = None
        return candidates[0]

    def hls_readiness(self):
        state = self.sample() or {}
        manifests = self.observed_playlists.values()
        dimensions = state.get("width"), state.get("height")
        matches = []
        if state.get("audioLabel"):
            for url, text in self.observed_playlists.items():
                if "#EXT-X-STREAM-INF:" not in text:
                    continue
                try:
                    matches.append(selected_renditions(url, text, dimensions, state["audioLabel"]))
                except ValueError:
                    continue
        return {
            "ready": state.get("ready", False),
            "media_ready_state": state.get("readyState"),
            "audio_selected": bool(state.get("audioLabel")),
            "audio_lang": state.get("audioLang"),
            "last_master_miss_reason": self.last_master_miss_reason,
            "dimensions": dimensions,
            "masters": sum("#EXT-X-STREAM-INF:" in text for text in manifests),
            "media_playlists": sum("#EXTINF:" in text for text in manifests),
            "vod_playlists": sum("#EXT-X-PLAYLIST-TYPE:VOD" in text for text in manifests),
            "ended_playlists": sum("#EXT-X-ENDLIST" in text for text in manifests),
            "matched_pairs": len(matches),
            "loaded_pairs": sum(self.effective_url(pair.video) in self.observed_playlists
                                and self.effective_url(pair.audio) in self.observed_playlists
                                for pair in matches),
            "video_loaded": any(self.effective_url(pair.video) in self.observed_playlists for pair in matches),
            "audio_loaded": any(self.effective_url(pair.audio) in self.observed_playlists for pair in matches),
            "video_raw_loaded": any(pair.video in self.observed_playlists for pair in matches),
            "audio_raw_loaded": any(pair.audio in self.observed_playlists for pair in matches),
            "video_redirected": any(pair.video in self.observed_redirects for pair in matches),
            "audio_redirected": any(pair.audio in self.observed_redirects for pair in matches),
            "video_failed": any(pair.video in self.failed_playlist_urls
                                or self.effective_url(pair.video) in self.failed_playlist_urls for pair in matches),
            "audio_failed": any(pair.audio in self.failed_playlist_urls
                                or self.effective_url(pair.audio) in self.failed_playlist_urls for pair in matches),
            "inbox_pending": len(self.playlist_inbox.pending) if self.playlist_inbox is not None else None,
            "inbox_ready": len(self.playlist_inbox.ready) if self.playlist_inbox is not None else None,
            "observed_total": len(self.observed_playlists),
            "redirects_total": len(self.observed_redirects),
            "seg_transfers": len(self.segment_inbox.transfers) if isinstance(self.segment_inbox, StreamingSegmentInbox) else None,
            "seg_stored_bytes": self.segment_inbox.stored_bytes if isinstance(self.segment_inbox, StreamingSegmentInbox) else None,
            "seg_pending": len(self.segment_inbox.pending) if self.segment_inbox is not None else None,
            "seg_ready": len(self.segment_inbox.ready) if self.segment_inbox is not None else None,
        }

    def update_hls_window(self, window, master_url, *, video_sequence=None, audio_sequence=None, position=None,
                          client_cursor=None, held=False, allow_ac3=False):
        playlist_failures = self.collect_observed_playlists()
        state = self.sample()
        if not state or not state["ready"]:
            return None, playlist_failures
        observed = self.observed_renditions(master_url, state)
        if observed is None:
            return None, playlist_failures
        pair, dimensions, video, audio = observed
        if dimensions != window.publisher.dimensions:
            raise ValueError("quality change requires a new HLS generation")
        limit = window.publisher.max_segments
        timeline = None
        if position is not None:
            # Use the caller-confirmed title position. Chrome may have buffered well ahead.
            video_url, audio_url = self.effective_url(pair.video), self.effective_url(pair.audio)
            timeline, audio_timeline = window.timelines(
                video_url, self.observed_playlists[video_url], audio_url, self.observed_playlists[audio_url],
                state["duration"]
            )
            video, audio = timeline.segments, audio_timeline.segments
            if window.start_position is None:
                # Keep the initial anchor fixed while awaiting segments. A seek creates a new window.
                if window.requested_position is None:
                    window.requested_position = position
                position = window.requested_position
            video_cursor = client_cursor.get("video") if isinstance(client_cursor, dict) else client_cursor
            audio_cursor = client_cursor.get("audio") if isinstance(client_cursor, dict) else client_cursor
            video_sequence = select_live_window_start(
                timeline, position, window.publisher.published.get("video"), limit, cursor=video_cursor, held=held
            )
            published_audio = window.publisher.published.get("audio")
            audio_position = position
            if published_audio:
                # The initial audio fragment can follow the video anchor by up to the accepted PTS tolerance.
                audio_start = audio_timeline.position_of(published_audio[0])
                if 0 < audio_start - position <= VOD_CLOCK_TOLERANCE:
                    audio_position = audio_start
            if audio_position >= audio_timeline.duration:
                audio_position = max(0.0, audio_timeline.duration - 0.001)
            audio_sequence = select_live_window_start(
                audio_timeline, audio_position, published_audio, limit, cursor=audio_cursor, held=held
            )
        if video_sequence is None or audio_sequence is None:
            raise ValueError("missing HLS start position or sequences")
        # Keep one preceding segment in the observer's range. Chrome may still have
        # it buffered when the user seeks back across the local window boundary.
        video_start = video_sequence - video[0].sequence
        audio_start = audio_sequence - audio[0].sequence
        if video_start < 0 or audio_start < 0:
            raise ValueError("source playlist no longer contains the requested window")
        observed_video = video[max(0, video_start - 1):video_start + limit]
        observed_audio = audio[max(0, audio_start - 1):audio_start + limit]
        video = video[video_start:video_start + limit]
        audio = audio[audio_start:audio_start + limit]
        if not video or not audio:
            return None, playlist_failures
        if (video[0].sequence, audio[0].sequence) != (video_sequence, audio_sequence):
            raise ValueError("source playlist no longer contains the requested window")
        interval, segment_failures = window.update(
            pair, video, audio,
            lambda _v, _a: self.collect_observed_segments(observed_video, observed_audio, dimensions, allow_ac3=allow_ac3),
            timelines=(timeline, audio_timeline) if timeline is not None else None
        )
        if interval is not None and timeline is not None:
            published = window.publisher.published
            if (published["video"][1] == timeline.segments[-1].sequence
                    and published["audio"][1] == audio_timeline.segments[-1].sequence):
                window.publisher.finish()
        return interval, playlist_failures | segment_failures

    def expect_seek_anchors(self, window, position):
        self.seek_anchor_urls.clear()
        if window is None or window.vod_timelines is None:
            return
        _, timelines = window.vod_timelines
        if not all(0 <= position < timeline.duration for timeline in timelines):
            return
        urls = set()
        audio_urls = set()
        for kind, timeline in zip(("video", "audio"), timelines):
            sequence = timeline.starting_sequence(position)
            segment = timeline.segments[sequence - timeline.segments[0].sequence]
            urls.add(segment.url)
            if kind == "audio":
                audio_urls.add(segment.url)
        self.seek_anchor_urls = urls
        self.segment_inbox.expect(
            urls | {self.effective_url(url) for url in urls},
            audio_urls=audio_urls | {self.effective_url(url) for url in audio_urls},
        )

    def prime_startup_expect(self, position, window_size=8):
        if self.segment_inbox is None:
            return
        self.collect_observed_playlists()
        state = self.sample()
        if not state or not state.get("ready"):
            return
        observed = self.find_observed_master()
        if observed is None:
            return
        _, (pair, _, video, audio) = observed
        urls = set()
        audio_urls = set()
        for kind, segments in (("video", video), ("audio", audio)):
            if not segments:
                continue
            elapsed = 0.0
            start_idx = 0
            for idx, seg in enumerate(segments):
                if elapsed + seg.duration > position:
                    start_idx = idx
                    break
                elapsed += seg.duration
            for seg in segments[start_idx:start_idx + window_size]:
                urls.add(seg.url)
                if kind == "audio":
                    audio_urls.add(seg.url)
        if urls:
            self.segment_inbox.expect(
                urls | {self.effective_url(u) for u in urls},
                audio_urls=audio_urls | {self.effective_url(u) for u in audio_urls},
            )

    def collect_observed_segments(self, video_window, audio_window, dimensions, *, allow_ac3=False):
        """Return validated bytes and PTS for the current video and audio window."""
        if self.segment_inbox is None:
            raise RuntimeError("Chrome HLS capture is not enabled")
        video = {segment.url for segment in video_window}
        audio = {segment.url for segment in audio_window}
        if not video or not audio or video & audio:
            raise ValueError("invalid split HLS window")
        expected = video | audio
        mapped = {self.effective_url(url): url for url in expected}
        if len(mapped) != len(expected):
            raise ValueError("ambiguous redirected segment")
        # Polling the old generation while Chrome seeks must retain the new
        # generation's expected URLs. Read their bodies only in the new window.
        anchors = self.seek_anchor_urls
        self.segment_inbox.expect(
            expected | mapped.keys() | anchors | {self.effective_url(url) for url in anchors},
            audio_urls=audio | {self.effective_url(url) for url in audio},
        )
        received, failures = self.segment_inbox.collect(self.call, urls=expected | mapped.keys())
        failures = {mapped.get(url, url) for url in failures}
        ffprobe_stats = getattr(self, "ffprobe_telemetry", None)
        for observed, payload in received.items():
            url = mapped.get(observed, observed)
            kind = "video" if url in video else "audio"
            key = (url, kind, dimensions)
            try:
                timestamp = probe_transport_segment(payload, kind, dimensions, telemetry=ffprobe_stats, allow_ac3=allow_ac3)
            except ValueError as error:
                failures.add(url)
                if os.getenv("HOME_KP_CHROME_TRACE") == "1":
                    print("Chrome MPEG-TS:", kind, type(error).__name__, flush=True)
                continue
            previous = self.observed_segments.pop(key, None)
            self.observed_segment_bytes += len(payload) - (len(previous[0]) if previous else 0)
            self.observed_segments[key] = payload, timestamp
        payloads, timestamps = {}, {}
        protected_keys = set()
        for kind, segments in (("video", video_window), ("audio", audio_window)):
            # Keep the beginning of each requested window hot. Later segments
            # already belong to the rolling window and may be large in 4K.
            for segment in reversed(segments):
                url = segment.url
                key = (url, kind, dimensions)
                protected_keys.add(key)
                if key in self.observed_segments:
                    payloads[url], timestamps[url] = self.observed_segments[key]
                    self.observed_segments.move_to_end(key)
                    failures.discard(url)
        # The window and the recent history share immutable byte objects.
        limit_bytes = getattr(self, "max_observed_segment_bytes", 128 * 1024 * 1024)
        for key in list(self.observed_segments):
            if len(self.observed_segments) <= 48 and self.observed_segment_bytes <= limit_bytes:
                break
            if key in protected_keys:
                continue
            payload, _ = self.observed_segments.pop(key)
            self.observed_segment_bytes -= len(payload)
        self.last_segment_failure_count = len(failures)
        return payloads, timestamps, failures

    def stage0_telemetry(self):
        cdp = getattr(self, "cdp_telemetry", None)
        ffprobe = getattr(self, "ffprobe_telemetry", None)
        return {
            "cdp": cdp.summary() if cdp is not None else {"by_op": {}, "recent": []},
            "cdp_errors": dict(getattr(self, "cdp_error_counts", {})),
            "ffprobe": ffprobe.summary() if ffprobe is not None else {"by_op": {}, "recent": []},
            "failures": {
                "playlist": getattr(self, "last_playlist_failure_count", 0),
                "segment": getattr(self, "last_segment_failure_count", 0),
            },
        }

    def close(self):
        if self.segment_inbox is not None:
            self.segment_inbox.reset()
        try:
            self.socket.close(timeout=0)
        except (OSError, self.socket_error):
            pass

    def shutdown(self):
        sent = False
        try:
            self.call("Browser.close")
            sent = True
        except (OSError, RuntimeError):
            pass
        finally:
            self.close()
        return sent

    def send(self, method, **params):
        self.counter += 1
        self.socket.send(json.dumps(dict(id=self.counter, method=method, params=params)))
        return self.counter

    CALL_TIMEOUTS = {
        "Network.getResponseBody": 45.0,
        "IO.read": 30.0,
        "Page.navigate": 30.0,
        "Runtime.evaluate": 25.0,
        "Browser.close": 5.0,
    }

    def call(self, method, *, call_timeout=None, **params):
        started = time.perf_counter()
        timeout = self.CALL_TIMEOUTS.get(method, 10.0) if call_timeout is None else float(call_timeout)
        deadline = time.monotonic() + timeout
        settimeout = getattr(self.socket, "settimeout", None)
        ok = False
        exc_type = None
        try:
            if settimeout is not None:
                settimeout(timeout)
            command = self.send(method, **params)
            while True:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError("Chrome debugger timeout")
                if settimeout is not None:
                    settimeout(remaining)
                response = json.loads(self.socket.recv())
                if response.get("id") != command:
                    if self.catalogue_network:
                        self.observe_catalogue_rate_limit(response)
                    if self.segment_inbox is not None:
                        self.observe_redirect(response)
                        if isinstance(self.segment_inbox, StreamingSegmentInbox):
                            self.segment_inbox.event(response, self.send)
                        else:
                            self.segment_inbox.event(response)
                        self.playlist_inbox.event(response, self.send)
                    continue
                if "error" in response:
                    err = response["error"] or {}
                    err_code = err.get("code")
                    msg = str(err.get("message", "")).lower()
                    if "evict" in msg:
                        err_kind = "evicted"
                    elif "no resource" in msg:
                        err_kind = "no_resource"
                    elif "no data" in msg:
                        err_kind = "no_data"
                    elif "not finished" in msg or "pending" in msg:
                        err_kind = "not_loaded"
                    else:
                        err_kind = "other"
                    tag = f"{method}:{err_kind}:{err_code}"
                    counts = getattr(self, "cdp_error_counts", None)
                    if counts is not None:
                        counts[tag] = counts.get(tag, 0) + 1
                    if err_kind in ("evicted", "no_resource", "no_data"):
                        raise PermanentCdpError("Chrome command failed")
                    raise RuntimeError("Chrome command failed")
                ok = True
                return response["result"]
        except TimeoutError as error:
            exc_type = "TimeoutError"
            raise OSError("Chrome debugger timeout") from error
        except self.socket_error as error:
            is_timeout = "timeout" in type(error).__name__.lower()
            exc_type = "TimeoutError" if is_timeout else type(error).__name__
            raise OSError("Chrome debugger timeout" if is_timeout else "Chrome debugger disconnected") from error
        except Exception as error:
            exc_type = type(error).__name__
            raise
        finally:
            stats = getattr(self, "cdp_telemetry", None)
            if stats is not None:
                stats.record(method, (time.perf_counter() - started) * 1000.0, ok=ok, exc_type=exc_type)

    def evaluate(self, expression, gesture=False, call_timeout=None):
        self.check_catalogue_rate_limit()
        result = self.call("Runtime.evaluate", call_timeout=call_timeout, expression=expression, returnByValue=True,
                           awaitPromise=True, userGesture=gesture)
        self.check_catalogue_rate_limit()
        if "exceptionDetails" in result:
            raise RuntimeError("Chrome player command failed")
        return result["result"].get("value")

    def sample(self):
        view = self.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch') return null;
          if (location.pathname.startsWith('/user/login')) return {login: true};
          const p = document.querySelector('media-player');
          const v = p?.querySelector('video') || p?.shadowRoot?.querySelector('video') || document.querySelector('video');
          if (!v || !Number.isFinite(v.duration) || v.duration < 1 || v.duration > 86400) return null;
          if (v.error) return {error: true};
          return {path: location.pathname, position: v.currentTime, duration: v.duration, paused: v.paused,
                  width: v.videoWidth, height: v.videoHeight,
                  audio: p?.state?.audioTrack?.id ?? null,
                  audioLabel: p?.state?.audioTrack?.label ?? null,
                  audioLang: p?.state?.audioTrack?.language ?? null,
                  protected: Boolean(v.mediaKeys),
                  ended: v.ended, readyState: v.readyState, ready: v.readyState >= 2 && v.videoWidth > 0 && !v.seeking};
        })()""")
        if view and view.get("login"):
            raise LoginRequired("Chrome session needs sign-in")
        if view and view.get("error"):
            raise RuntimeError("web player reported a media error")
        return view

    def subscription_days(self):
        try:
            return self.evaluate(r"""(() => {
              if (location.origin !== 'https://kino.watch' || location.pathname.startsWith('/user/login')) return null;
              const days = new Set();
              for (const element of document.querySelectorAll('a, button, span, div')) {
                if (element.children.length) continue;
                const match = element.textContent.trim().match(/^(\d{1,4})\s*(?:дн\.?|день|дня|дней)$/iu);
                if (!match) continue;
                const rect = element.getBoundingClientRect();
                if (rect.width && rect.height && rect.top >= 0 && rect.top < 150 && rect.left >= innerWidth / 2)
                  days.add(Number(match[1]));
              }
              return days.size === 1 ? [...days][0] : null;
            })()""")
        except (OSError, RuntimeError):
            return None

    def provision_device_4k(self):
        self.enable_catalogue_network()
        if self.call("Page.navigate", url="https://kino.watch/device").get("errorText"):
            return False

        def wait_for(expression, gesture=False):
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                try:
                    value = self.evaluate(expression, gesture=gesture)
                    if value:
                        return value
                except CatalogueRateLimited:
                    raise
                except RuntimeError:
                    pass  # The device page can replace the execution context.
                time.sleep(.2)
            return None

        active_card = r"""
          if (location.origin !== 'https://kino.watch' || location.pathname !== '/device'
              || document.readyState !== 'complete') return null;
          const current = [...document.querySelectorAll('[data-kp-device]')].filter(card =>
            card.querySelector('img[src*="browser"]')
              && card.innerText.split(/\n+/).some(line => line.trim() === 'Активный'));
          if (current.length !== 1) return null;
          const card = current[0], id = card.getAttribute('data-kp-device');
          if (!/^[1-9][0-9]{0,15}$/.test(id)) return null;
          const enabled = card.querySelector('[data-setting-key="support4k"]')?.textContent.trim() === '4K';
        """
        device = wait_for("(() => {" + active_card + r"""
          if (!enabled) {
            const button = card.querySelector('[data-kp-device-settings]');
            if (button?.getAttribute('data-kp-device-settings') !== '/device/settings?id=' + id
                || !button.getClientRects().length || button.disabled) return null;
            button.click();
          }
          return {id, enabled};
        })()""", gesture=True)
        if not device:
            return False
        if device["enabled"]:
            return True

        expected = json.dumps(device["id"])
        if not wait_for(r"""(expected => {
          if (location.origin !== 'https://kino.watch' || location.pathname !== '/device') return false;
          const field = document.querySelector('#settings-form input[type="checkbox"][name="DeviceSettings[support4k]"]');
          const form = field?.form;
          if (!form || field.disabled || !field.getClientRects().length || form.method !== 'post') return false;
          const action = new URL(form.action);
          if (action.origin !== location.origin || action.pathname !== '/device/settings'
              || action.searchParams.get('id') !== expected) return false;
          const submit = form.querySelector('button[type="submit"]');
          if (!submit || submit.disabled || !submit.getClientRects().length) return false;
          if (!field.checked) field.click();
          if (!field.checked) return false;
          submit.click();
          return true;
        })(""" + expected + ")", gesture=True):
            return False

        return bool(wait_for("(() => {" + active_card + "return id === " + expected + " && enabled;})()"))

    def start_playing(self):
        target = self.evaluate(r"""(() => {
          if (location.origin !== 'https://kino.watch') return false;
          if (location.pathname.startsWith('/user/login')) return 'login';
          const p = document.querySelector('media-player');
          const v = p?.querySelector('video');
          if (document.readyState === 'loading' || typeof p?.play !== 'function' || !v) return false;
          if (!v.paused && !v.ended) return true;
          const buttons = [...p.querySelectorAll('button'), ...(p.shadowRoot?.querySelectorAll('button') || [])]
            .filter(b => /^(\u0412\u043e\u0441\u043f\u0440\u043e\u0438\u0437\u0432\u0435\u0441\u0442\u0438|Play|Play\/Pause)$/i.test(b.getAttribute('aria-label') || ''))
            .sort((a,b) => b.offsetWidth * b.offsetHeight - a.offsetWidth * a.offsetHeight);
          for (const button of buttons) {
            if (!button.offsetWidth || !button.offsetHeight) continue;
            button.scrollIntoView({block: 'center'});
            const rect = button.getBoundingClientRect();
            const x = rect.x + rect.width / 2, y = rect.y + rect.height / 2;
            const hit = button.getRootNode().elementFromPoint(x, y);
            if (hit && button.contains(hit)) return {x, y};
          }
          for (const button of buttons) {
            if (!button.offsetWidth || !button.offsetHeight) continue;
            const rect = button.getBoundingClientRect();
            return {x: rect.x + rect.width / 2, y: rect.y + rect.height / 2};
          }
          return false;
        })()""")
        if not isinstance(target, dict):
            return target
        self._cdp_click_point(target["x"], target["y"])
        return True

    def _cdp_click_point(self, x, y):
        self.call("Input.dispatchMouseEvent", type="mouseMoved", x=x, y=y)
        time.sleep(random.uniform(0.03, 0.08))
        for event in ("mousePressed", "mouseReleased"):
            self.call("Input.dispatchMouseEvent", type=event, x=x, y=y,
                      button="left", clickCount=1)

    def _wake_player_controls(self):
        center = self.evaluate(r"""(() => {
          if (location.origin !== 'https://kino.watch') return null;
          const p = document.querySelector('media-player');
          if (!p) return null;
          const r = p.getBoundingClientRect();
          if (!r.width || !r.height) return null;
          return {x: r.x + r.width / 2, y: r.y + r.height / 2};
        })()""")
        if isinstance(center, dict):
            self.call("Input.dispatchMouseEvent", type="mouseMoved", x=center["x"], y=center["y"])
            time.sleep(0.05)

    def readiness(self):
        return self.evaluate(r"""(() => {
          if (location.origin !== 'https://kino.watch') return null;
          const p = document.querySelector('media-player');
          const v = p?.querySelector('video') || p?.shadowRoot?.querySelector('video');
          const alerts = [
            ...document.querySelectorAll('[role=alert], .alert-danger'),
            ...(p?.shadowRoot?.querySelectorAll('[role=alert], [data-media-error]') || [])
          ].filter(node => node.getClientRects().length);
          const text = alerts.map(node => node.textContent).join(' ');
          return {
            player: Boolean(p), video: Boolean(v), paused: v?.paused, ready: v?.readyState,
            network: v?.networkState, width: v?.videoWidth, error: v?.error?.code,
            limit: /лимит|одновременн|превышен|too many|limit/i.test(text),
            access: /доступ|подписк|sign in|permission/i.test(text),
            alerts: alerts.length
          };
        })()""")

    def fullscreen(self):
        return self.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch') return false;
          const p = document.querySelector('media-player');
          if (!p) return false;
          if (document.fullscreenElement === p) return true;
          return p.requestFullscreen().then(() => true, () => false);
        })()""", gesture=True)

    def select_quality(self, max_width, max_height, request=True):
        return self.evaluate(r"""(async (maxWidth, maxHeight, request) => {
          if (location.origin !== 'https://kino.watch') return null;
          const player = document.querySelector('media-player');
          const qualities = player?.qualities;
          const hls = player?.provider?.type === 'hls' ? player.provider.instance : null;
          const variants = Array.from(qualities || []);
          const target = variants.filter(quality => quality.width > 0 && quality.width <= maxWidth
              && quality.height > 0 && quality.height <= maxHeight)
            .sort((a, b) => b.height - a.height || b.width - a.width)[0];
          const height = Number(target?.height) || 0;
          const label = height > 0 ? Math.round(height) + 'p' : null;
          const supported = Boolean(target && (!qualities.readonly || target.selected));
          let clicked = false;
          let engineChanged = false;
          if (request && supported && !qualities.readonly) {
            const settings = player.querySelector('button[aria-label="\u041d\u0430\u0441\u0442\u0440\u043e\u0439\u043a\u0438"]');
            const visibleButton = predicate => [...document.querySelectorAll('button')]
              .find(button => button.getClientRects().length && predicate(button.textContent.trim()));
            const render = () => new Promise(resolve => setTimeout(resolve, 150));
            const findQuality = () => label && visibleButton(text => text === label);
            if (settings) {
              const findVideo = () => visibleButton(text => /^\u0412\u0438\u0434\u0435\u043e/.test(text));
              if (!findVideo() && !findQuality()) {
                settings.click();
                await render();
              }
              const video = findVideo();
              if (video && !findQuality()) {
                video.click();
                await render();
              }
              const option = findQuality();
              if (option) {
                option.click();
                clicked = true;
              }
              else if (video || settings.getAttribute('aria-expanded') === 'true') settings.click();
            }
          }
          const manualMatches = () => hls?.autoLevelEnabled === false
            && hls.levels?.[hls.manualLevel]?.width === target?.width
            && hls.levels?.[hls.manualLevel]?.height === target?.height;
          // Clicking the already playing level can turn Auto off in the menu without
          // propagating the selection to hls.js. Use the same level for future loads.
          if (clicked && Array.isArray(hls?.levels) && target && qualities.auto === false
              && qualities.selected?.width === target.width && qualities.selected?.height === target.height
              && !manualMatches()) {
            const matches = hls.levels.map((level, index) =>
              level.width === target.width && level.height === target.height ? index : -1).filter(index => index >= 0);
            if (matches.length === 1 && 'loadLevel' in hls) {
              hls.loadLevel = matches[0];
              engineChanged = true;
            }
          }
          return {
            available: variants.slice(0, 12).map(quality => [Number(quality.width) || 0, Number(quality.height) || 0]),
            supported,
            label,
            width: Number(target?.width) || 0,
            height,
            selected: Number(qualities?.selected?.width) || 0,
            selectedHeight: Number(qualities?.selected?.height) || 0,
            auto: typeof qualities?.auto === 'boolean' ? qualities.auto : null,
            engineManual: player?.provider?.type === 'hls' ? manualMatches() : null,
            clicked,
            engineChanged
          };
        })(...""" + json.dumps([max_width, max_height, request]) + ")", gesture=request)

    def refresh_selected_quality(self, width, height):
        return self.evaluate(r"""((width, height) => {
          if (location.origin !== 'https://kino.watch') return false;
          const player = document.querySelector('media-player');
          const video = player?.querySelector('video') || player?.shadowRoot?.querySelector('video');
          const selected = player?.qualities?.selected;
          const hls = player?.provider?.type === 'hls' ? player.provider.instance : null;
          if (!video || video.ended || video.error || video.mediaKeys || player.qualities?.auto !== false
              || selected?.width !== width || selected?.height !== height || hls?.autoLevelEnabled !== false
              || !('currentLevel' in hls)) return false;
          const index = hls.manualLevel;
          const level = hls.levels?.[index];
          if (level?.width !== width || level?.height !== height
              || (video.videoWidth === width && video.videoHeight === height && video.readyState >= 2)) return false;
          if (Object.values(hls.inFlightFragments || {}).some(fragment =>
              fragment?.state === 'FRAG_LOADING' || fragment?.state === 'PARSING')) return null;
          hls.currentLevel = index;
          return true;
        })(...""" + json.dumps([width, height]) + ")")

    def retry_buffered_quality_seek(self, width, height):
        return self.evaluate(r"""((width, height) => {
          if (location.origin !== 'https://kino.watch') return false;
          const player = document.querySelector('media-player');
          const video = player?.querySelector('video') || player?.shadowRoot?.querySelector('video');
          const hls = player?.provider?.type === 'hls' ? player.provider.instance : null;
          const level = hls?.levels?.[hls.manualLevel];
          if (!video?.seeking || video.readyState >= 2 || video.ended || video.error || video.mediaKeys
              || hls?.autoLevelEnabled !== false || level?.width !== width || level?.height !== height)
            return false;
          const position = video.currentTime;
          for (let i = 0; i < video.buffered.length; i++) {
            if (position >= video.buffered.start(i) + 0.25 && position <= video.buffered.end(i) - 0.5) {
              video.currentTime = position;
              return true;
            }
          }
          return false;
        })(...""" + json.dumps([width, height]) + ")")

    def quality_readiness(self):
        return self.evaluate(r"""(() => {
          if (location.origin !== 'https://kino.watch') return null;
          const player = document.querySelector('media-player');
          const video = player?.querySelector('video') || player?.shadowRoot?.querySelector('video');
          const hls = player?.provider?.type === 'hls' ? player.provider.instance : null;
          if (!video || !hls) return null;
          const controller = type => {
            const active = hls.inFlightFragments?.[type];
            const frag = active?.frag;
            return {state: active?.state, sequence: Number.isInteger(frag?.sn) ? frag.sn : null,
                    level: frag?.level, loaded: frag?.stats?.loaded, total: frag?.stats?.total};
          };
          return {
            readyState: video.readyState, seeking: video.seeking,
            decoded: [video.videoWidth, video.videoHeight],
            buffered: Array.from({length: Math.min(video.buffered.length, 6)}, (_, i) =>
              [video.buffered.start(i), video.buffered.end(i)]),
            position: video.currentTime, currentLevel: hls.currentLevel, loadLevel: hls.loadLevel,
            manualLevel: hls.manualLevel, video: controller('main'), audio: controller('audio')
          };
        })()""")

    def native_capture_region(self, width, height):
        return self.evaluate("""((width, height) => {
          if (location.origin !== 'https://kino.watch' || devicePixelRatio !== 1) return null;
          const player = document.querySelector('media-player');
          const video = player?.querySelector('video') || player?.shadowRoot?.querySelector('video');
          if (document.fullscreenElement !== player || !video || video.videoWidth !== width || video.videoHeight !== height)
            return null;
          video.style.setProperty('object-fit', 'none', 'important');
          video.style.setProperty('object-position', 'center', 'important');
          const rect = video.getBoundingClientRect();
          const x = Math.round(rect.left + (rect.width - width) / 2);
          const y = Math.round(rect.top + (rect.height - height) / 2);
          if (rect.width < width || rect.height < height || x < 0 || y < 0
              || x + width > innerWidth || y + height > innerHeight) return null;
          return [x, y];
        })(...""" + json.dumps([width, height]) + ")")

    def follow_link(self, paths):
        return self.evaluate(r"""(paths => {
          if (location.origin !== 'https://kino.watch') return false;
          const anchors = [...document.querySelectorAll('a[href]')];
          const link = paths.map(path => anchors.find(a => a.origin === location.origin && a.pathname === path
            && (a.getClientRects().length || [...a.children].some(child => child.getClientRects().length)))).find(Boolean);
          if (!link) return false;
          setTimeout(() => link.click(), 0);
          return true;
        })(""" + json.dumps(paths) + ")", gesture=True)

    def open_episode(self, url):
        target_path = urlsplit(url).path
        if self.follow_link([target_path]):
            return
        # Season tabs (s2+) can hide episode links until the season's first-episode tab is clicked.
        season_match = re.fullmatch(r"(/item/view/[1-9][0-9]{0,8}/s[1-9][0-9]*)e[1-9][0-9]*", target_path)
        if season_match and not target_path.endswith("e1"):
            if self.follow_link([season_match[1] + "e1"]):
                time.sleep(0.4)
                if self.follow_link([target_path]):
                    return
        current_url = None
        try:
            current_url = self.evaluate("location.href")
        except RuntimeError:
            current_url = None
        params = {"url": url}
        if isinstance(current_url, str) and urlsplit(current_url).hostname == "kino.watch":
            params["referrer"] = current_url
        response = self.call("Page.navigate", **params)
        if response.get("errorText"):
            raise RuntimeError("Chrome episode navigation failed")

    def reopen_episode(self, url, wait_for):
        path = urlsplit(url).path
        if not self.on_episode_page(path):
            self.reset_hls_inboxes(new_episode=True)
            self.open_episode(url)
            return True
        if self.find_observed_master(expected_path=path) is not None:
            return False
        self.reset_hls_inboxes(new_episode=True)
        # The site may already have moved to the next episode before the TV reaches EOF.
        # Reload that page so that the new generation sees its own manifest responses.
        previous_document = self.evaluate("performance.timeOrigin")
        self.call("Page.reload")

        def reloaded():
            if not self.on_episode_page(path):
                return False
            try:
                return self.evaluate("performance.timeOrigin") != previous_document
            except RuntimeError:
                return False

        wait_for(reloaded, 10)
        return True

    def is_on_home(self):
        try:
            state = self.evaluate(r"""(() => {
              if (location.origin !== 'https://kino.watch') return '';
              if (location.pathname.startsWith('/user/login')) return 'login';
              if (location.pathname !== '/') return '';
              if (document.readyState !== 'interactive' && document.readyState !== 'complete') return '';
              if (/^50[24]\b/.test(document.title || '')) return 'gateway';
              const password = document.querySelector('input[name="login-form[password]"]');
              if (password && password.getClientRects().length) return 'login';
              const input = [...document.querySelectorAll('input[type="search"],input[placeholder*="Поиск" i]')].find(e => e.getClientRects().length);
              return input ? 'home' : '';
            })()""", call_timeout=1.5)
        except CatalogueRateLimited:
            raise
        except RuntimeError:
            return False
        if state == "login":
            raise LoginRequired("Chrome session needs sign-in")
        return state == "home"

    def navigate_home(self, *, timeout=8.0, stop_event=None):
        resp = self.call("Page.navigate", url="https://kino.watch/", call_timeout=min(8.0, timeout))
        if resp.get("errorText"):
            self.check_catalogue_rate_limit()
            return False
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            if stop_event is not None and stop_event.is_set():
                return False
            if self.is_on_home():
                return True
            if stop_event is not None:
                stop_event.wait(0.15)
            else:
                time.sleep(0.15)
        return False

    def stop_media(self):
        result = self.evaluate(r"""(() => {
          const p = document.querySelector('media-player');
          try { p?.provider?.instance?.destroy?.(); } catch (e) {}
          const v = p?.querySelector('video') || p?.shadowRoot?.querySelector('video') || document.querySelector('video');
          if (!v) return false;
          try { v.pause(); } catch (e) {}
          try { v.removeAttribute('src'); v.load(); } catch (e) {}
          return true;
        })()""", call_timeout=1.5)
        return bool(result)

    def on_episode_page(self, path):
        try:
            actual = self.evaluate("location.origin === 'https://kino.watch' && (location.pathname === '/404' || /^404\\b/.test(document.title || '') ? '__404__' : location.pathname)")
        except CatalogueRateLimited:
            raise
        except RuntimeError:
            return False  # The old document can disappear between polling and evaluation.
        if actual == '__404__':
            raise EpisodeNotFound('Chrome episode not found')
        if isinstance(actual, str) and actual.startswith('/user/login'):
            raise LoginRequired('Chrome session needs sign-in')
        return actual == path

    SEARCH_PAUSE_RANGE = (2.0, 4.0)

    def enter_search(self, title, wait_for):
        reloaded = False
        def search_ready():
            nonlocal reloaded
            try:
                state = self.evaluate(r"""(() => {
              if (location.origin !== 'https://kino.watch') return '';
              if (location.pathname.startsWith('/user/login')) return 'login';
              if (document.readyState === 'loading') return '';
              if (/^50[24]\b/.test(document.title || '')) return 'gateway';
              const password = document.querySelector('input[name="login-form[password]"]');
              if (password?.getClientRects().length) return 'login';
              const input = [...document.querySelectorAll('input[type="search"],input[placeholder*="Поиск" i]')].find(e => e.getClientRects().length);
              if (!input) return '';
              input.click(); input.focus(); input.select(); return document.activeElement === input ? 'search' : '';
                })()""", gesture=True)
            except CatalogueRateLimited:
                raise
            except RuntimeError:
                return False  # A redirect can replace the execution context before the login form appears.
            if state == 'login':
                raise LoginRequired('Chrome session needs sign-in')
            if state == 'gateway' and not reloaded:
                reloaded = True
                self.call('Page.reload', ignoreCache=True)
                return False
            return state == 'search'
        try:
            wait_for(search_ready, 15)
        except (LoginRequired, CatalogueRateLimited):
            raise
        except RuntimeError as error:
            raise RuntimeError('Chrome search field unavailable') from error
        lo, hi = self.SEARCH_PAUSE_RANGE
        if hi > 0:
            time.sleep(random.uniform(lo, hi))
        for ch in title:
            self.call('Input.insertText', text=ch)
            time.sleep(random.uniform(0.03, 0.08))

    def submit_search(self):
        self.call('Input.dispatchKeyEvent', type='keyDown', key='Enter', code='Enter',
                  text='\r', unmodifiedText='\r', windowsVirtualKeyCode=13)
        self.call('Input.dispatchKeyEvent', type='keyUp', key='Enter', code='Enter', windowsVirtualKeyCode=13)

    def find_item_link(self, item, title, wait_for):
        path = f'/item/view/{item}'
        paths = [path, path + '/', path + '/s0e1', path + '/s1e1']
        self.enter_search(title, wait_for)
        entered = time.monotonic()
        enter_delay = random.uniform(0.6, 1.1)
        submitted = False
        def result_ready():
            nonlocal submitted
            if self.follow_link(paths):
                return True
            if not submitted and time.monotonic() - entered >= enter_delay:
                submitted = True
                self.submit_search()
            return False
        try:
            wait_for(result_ready, 8)
        except (LoginRequired, CatalogueRateLimited):
            raise
        except RuntimeError as error:
            self.on_episode_page('/user/login')
            details = self.evaluate(r"""(paths => ({path:location.pathname,
              searchFilled:[...document.querySelectorAll('input[type="search"]')].some(i=>i.value.length>0),
              matching:[...document.querySelectorAll('a[href]')].filter(a=>paths.includes(a.pathname)).length
            }))(""" + json.dumps(paths) + ")")
            raise RuntimeError(f'Chrome search result unavailable: {details}') from error

    def rewind_episode(self):
        return self.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch') return false;
          const v = document.querySelector('media-player video');
          if (!v || v.paused || !Number.isFinite(v.duration)) return false;
          v.currentTime = 0;
          return true;
        })()""")

    def voices(self, *, allow_ac3=False):
        tracks = self.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch') return [];
          const p = document.querySelector('media-player');
          return Array.from(p?.audioTracks || [], ({id,label,language}) => ({id,label,language}));
        })()""")
        out = []
        for t in (tracks or []):
            if not re.fullmatch(r"0|[1-9][0-9]{0,2}|1000", str(t.get("id"))):
                continue
            label = t.get("label")
            if not label:
                continue
            if not allow_ac3 and re.search(r"\b(?:E[ -]?)?AC[ -]?3\b", label, re.I):
                continue
            lang = str(t.get("language", "")).lower().split("-")[0] or "und"
            out.append({"id": int(t["id"]), "name": label[:120], "lang": lang})
        return out[:20]

    def _play_pause_button_state(self):
        return self.evaluate(r"""(() => {
          if (location.origin !== 'https://kino.watch' || location.pathname.startsWith('/user/login')) return null;
          const p = document.querySelector('media-player');
          if (!p || typeof p.play !== 'function') return null;
          const video = p.querySelector('video') || p.shadowRoot?.querySelector('video');
          if (!video) return {paused: Boolean(p.paused), point: null};
          const buttons = [...p.querySelectorAll('button'), ...(p.shadowRoot?.querySelectorAll('button') || [])]
            .filter(b => b.getClientRects().length && (b.hasAttribute('data-media-play-button')
              || /^(\u0412\u043e\u0441\u043f\u0440\u043e\u0438\u0437\u0432\u0435\u0441\u0442\u0438|\u041f\u0430\u0443\u0437\u0430|Play|Pause|Play\/Pause)$/i.test(b.getAttribute('aria-label') || '')))
            .sort((a, b) => b.offsetWidth * b.offsetHeight - a.offsetWidth * a.offsetHeight);
          let point = null;
          for (const btn of buttons) {
            const r = btn.getBoundingClientRect();
            if (!r.width || !r.height) continue;
            const hit = btn.getRootNode().elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
            if (hit && btn.contains(hit)) {
              point = {x: r.x + r.width / 2, y: r.y + r.height / 2};
              break;
            }
          }
          return {paused: Boolean(video.paused), point};
        })()""")

    def flush_hls_and_seek(self, position, *, track=None, playing=True):
        result = self.evaluate("""((position, track, playing) => {
          if (location.origin !== 'https://kino.watch' || location.pathname.startsWith('/user/login')) {
            return {inBuffered: false, flushed: false, sought: false};
          }
          const p = document.querySelector('media-player');
          if (!p || typeof p.play !== 'function') return {inBuffered: false, flushed: false, sought: false};
          const video = p.querySelector('video') || p.shadowRoot?.querySelector('video');
          let inBuffered = false;
          if (video && video.buffered) {
            for (let i = 0; i < video.buffered.length; i++) {
              if (position >= video.buffered.start(i) - 0.5 && position <= video.buffered.end(i) + 0.5) {
                inBuffered = true;
                break;
              }
            }
          }
          const hls = p.provider?.instance;
          let flushed = false;
          if (inBuffered && hls && typeof hls.trigger === 'function') {
            try {
              if (typeof hls.manualLevel === 'number' && hls.manualLevel >= 0) {
                hls.currentLevel = hls.manualLevel;
              }
              const opts = {startOffset: Math.max(0, position - 2), endOffset: position + 30};
              if (track) opts.type = track;
              hls.trigger('hlsBufferFlushing', opts);
              flushed = true;
            } catch (e) { flushed = false; }
          }
          if (!playing) {
            p.pause();
            if (video && !video.paused) video.pause();
          }
          p.currentTime = position;
          if (hls && typeof hls.startLoad === 'function') {
            try { hls.startLoad(position); } catch (e) {}
          }
          if (playing) {
            const player = video?.paused && p.paused === false ? video : p;
            player.play().catch(() => {});
          }
          return {inBuffered, flushed, sought: true};
        })(...""" + json.dumps([float(position), track, bool(playing)]) + ")", gesture=bool(playing))
        return result if isinstance(result, dict) else {"inBuffered": False, "flushed": False, "sought": False}

    def command(self, action, position, playing, voice=None):
        if action in ("pause", "resume"):
            want_paused = (action == "pause")
            state = self._play_pause_button_state()
            if not isinstance(state, dict):
                return False
            if state["paused"] == want_paused:
                return True
            self._wake_player_controls()
            state = self._play_pause_button_state()
            if isinstance(state, dict) and isinstance(state.get("point"), dict):
                self._cdp_click_point(state["point"]["x"], state["point"]["y"])
                time.sleep(0.15)
                after = self._play_pause_button_state()
                if isinstance(after, dict) and after["paused"] == want_paused:
                    return True
        return self.evaluate("""((action, position, playing, voice) => {
          if (location.origin !== 'https://kino.watch' || location.pathname.startsWith('/user/login')) return false;
          const p = document.querySelector('media-player');
          if (!p || typeof p.play !== 'function') return false;
          const video = p.querySelector('video') || p.shadowRoot?.querySelector('video');
          const pause = () => {
            p.pause();
            if (video && !video.paused) video.pause();
          };
          if (action === 'selectAudio') {
            const track = Array.from(p.audioTracks || []).find(t => String(t.id) === String(voice));
            if (!track) return false;
            if (!playing) pause();
            track.selected = true;
          }
          if (action === 'seek') {
            pause();
            if (position !== null) p.currentTime = position;
          } else if (action === 'selectAudio' && position !== null) {
            const tolerance = playing ? 2 : 0.25;
            if (!video || Math.abs(video.currentTime - position) > tolerance) p.currentTime = position;
          } else if (action === 'pause') pause();
          if (action === 'resume' || ((action === 'seek' || action === 'selectAudio') && playing)) {
            // After switching an episode the wrapper can report playing while its video is paused.
            if (action !== 'selectAudio' || !video || video.paused) {
              const player = video?.paused && p.paused === false ? video : p;
              player.play().catch(() => {});
            }
          }
          return true;
        })(...""" + json.dumps([action, position, playing, voice]) + ")", gesture=(playing or action == "resume"))
