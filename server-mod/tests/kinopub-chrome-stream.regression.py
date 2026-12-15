import base64
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import sys
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "docker" / "kp-browser"))
if sys.platform == "win32":
    sys.modules["fcntl"] = Mock()
import capture
from chrome_capture import CatalogueRateLimited, ChromeVideo, LoginRequired
from chrome_catalog import catalogue_match
from chrome_route import load_route, port_for
from local_hls import (ChromePlaylistInbox, HD_SEGMENT_BYTE_LIMIT, HlsRecoverable, ObservedHlsWindow,
                       RollingHls, SEGMENT_BYTE_LIMIT, UHD_SEGMENT_BYTE_LIMIT, Segment,
                       StreamingSegmentInbox, TelemetryRing, decode_chrome_segment,
                       probe_transport_segment, rendition_dimensions_match)


URL = "https://fixture.invalid/video.ts"
PACKET = b"\x47" + bytes(187)
PAYLOAD = PACKET * 3


def encode(body):
    return base64.b64encode(body).decode()


class PreparationStatusTest(unittest.TestCase):
    def test_chrome_route_is_read_for_each_launch_and_absence_is_an_error(self):
        with TemporaryDirectory() as work:
            path = Path(work) / "route.json"
            with self.assertRaises(FileNotFoundError):
                load_route(path)
            path.write_text('{"url":""}', encoding="utf-8")
            with self.assertRaises(ValueError):
                load_route(path)
            path.write_text('{"url":"","mode":"direct","reason":"configured_direct"}', encoding="utf-8")
            self.assertIsNone(load_route(path))
            path.write_text('{"url":"socks5://example.invalid:1080","mode":"direct"}', encoding="utf-8")
            with self.assertRaises(ValueError):
                load_route(path)
            path.write_text('{"url":"","mode":"proxy"}', encoding="utf-8")
            with self.assertRaises(ValueError):
                load_route(path)
            path.write_text('{"url":"socks5://example.invalid:1080","mode":"proxy"}', encoding="utf-8")
            self.assertEqual(port_for(load_route(path)), 1080)
            path.write_text('{"url":"socks5://example.invalid:1080"}', encoding="utf-8")
            self.assertEqual(port_for(load_route(path)), 1080)
            path.write_text('{"url":"https://example.invalid"}', encoding="utf-8")
            self.assertEqual(port_for(load_route(path)), 443)
            path.write_text('{"url":"file:///route.json"}', encoding="utf-8")
            with self.assertRaises(ValueError):
                load_route(path)

    def test_device_sign_in_reports_4k_independently_of_authentication(self):
        worker = capture.ChromeSession("chrome", "/profile")
        worker.tab = Mock(spec=ChromeVideo)
        worker.tab.subscription_days.return_value = 22
        self.assertEqual(worker._active_reply(False), {"state": "active", "subscription_days": 22})
        worker.tab.provision_device_4k.assert_not_called()
        worker.tab.provision_device_4k.return_value = True
        self.assertEqual(worker._active_reply(True)["quality_4k"], "confirmed")
        worker.tab.provision_device_4k.side_effect = RuntimeError("fixture settings unavailable")
        self.assertEqual(worker._active_reply(True),
                         {"state": "active", "subscription_days": 22, "quality_4k": "unconfirmed"})

    def test_device_choice_can_defer_worker_default_4k_until_after_sign_in(self):
        worker = capture.ChromeSession("chrome", "/profile", default_4k=True)
        worker.tab = Mock(spec=ChromeVideo)
        worker.tab.subscription_days.return_value = None
        worker.tab.provision_device_4k.return_value = True
        owner = "a" * 64
        with patch.object(worker, "_open"), patch.object(worker, "_close"), patch.object(worker, "_wait_page", return_value="active"):
            status, reply = worker.handle({"action": "start", "owner": owner, "login": "fixture",
                                           "password": "fixture", "prepare_4k": False})
            self.assertEqual(status, 200)
            self.assertNotIn("quality_4k", reply)
            worker.tab.provision_device_4k.assert_not_called()
            status, reply = worker.handle({"action": "provision_4k", "owner": owner})
            self.assertEqual((status, reply["quality_4k"]), (200, "confirmed"))
            worker.tab.provision_device_4k.assert_called_once_with()

    def test_preparation_does_not_touch_playback_or_expose_other_sessions(self):
        pool = capture.CapturePool()
        current = pool.current = capture.Capture("device", "ticket", web_url=URL)
        touched = current.touched
        self.assertEqual(pool.preparation("device", "ticket"), "browser")
        current.preparation = "season"
        self.assertEqual(pool.preparation("device", "ticket"), "season")
        self.assertIsNone(pool.preparation("other", "ticket"))
        self.assertIsNone(pool.preparation("device", "other"))
        current.cancel.set()
        self.assertIsNone(pool.preparation("device", "ticket"))
        self.assertEqual(current.touched, touched)

    def test_episode_already_open_is_reloaded_before_using_new_manifests(self):
        tab = Mock(spec=ChromeVideo)
        url = "https://kino.watch/item/view/123/s4e1"
        tab.on_episode_page.return_value = True
        tab.find_observed_master.return_value = None
        tab.evaluate.side_effect = [1000, 1000, 1001]

        def wait_until_reloaded(predicate, timeout):
            self.assertEqual(timeout, 10)
            self.assertFalse(predicate())
            self.assertTrue(predicate())

        self.assertTrue(ChromeVideo.reopen_episode(tab, url, wait_until_reloaded))
        tab.call.assert_called_once_with("Page.reload")
        tab.open_episode.assert_not_called()
        tab.reset_mock()
        tab.on_episode_page.return_value = True
        tab.find_observed_master.return_value = ("https://cdn.example/master.m3u8", ())
        self.assertFalse(ChromeVideo.reopen_episode(tab, url, wait_until_reloaded))
        tab.call.assert_not_called()
        tab.reset_mock()
        tab.on_episode_page.return_value = False
        self.assertTrue(ChromeVideo.reopen_episode(tab, url, wait_until_reloaded))
        tab.open_episode.assert_called_once_with(url)
        tab.call.assert_not_called()

    def test_episode_missing_leading_audio_repositions_once_without_changing_the_anchor(self):
        worker = capture.Capture("device", "ticket", web_url=URL)
        worker.command = {"action": "openEpisode", "sequence": 2}
        worker.web = Mock(spec=ChromeVideo)
        worker.native_hls = Mock()
        window = worker.native_window = Mock(spec=ObservedHlsWindow)
        window.publisher = Mock(generation=2, finished=False)
        window.readiness.return_value = {"audio": {"expected": [1, 2], "received": [2]}}
        audio_timeline = Mock()
        audio_timeline.position_of.return_value = 0
        window.vod_timelines = (None, (None, audio_timeline))
        window.requested_position = 7
        worker.update_native_hls = Mock(return_value=(None, set()))
        self.assertFalse(worker.poll_native_hls(2, 7))
        self.assertFalse(worker.poll_native_hls(2, 7))
        worker.web.command.assert_called_once_with("seek", 0, True)
        self.assertEqual(window.requested_position, 7)


class CatalogRefreshTest(unittest.TestCase):
    def test_expired_catalogue_waits_for_its_own_sign_in(self):
        with TemporaryDirectory() as work, patch.object(capture.threading, 'Thread') as thread:
            worker = capture.Catalog('chrome', work)
            session = Mock()
            with patch.object(worker, "find_match", side_effect=LoginRequired("fixture redirect")):
                worker.refresh_match(("discover", 12, False, "Film", 2024), False, "Film", 2024)
            self.assertEqual(worker.session(session, {"action": "status"}), (200, {"state": "login_required"}))
            self.assertEqual(worker.discover(13, False, "Another film", 2024), ({"error": "browser_login"}, 401))
            session.handle.return_value = (202, {"state": "code_required"})
            self.assertEqual(worker.session(session, {"action": "start"})[0], 202)
            with patch.object(worker, "load", return_value=(0, ({"item": {"id": 42}}, 200))):
                self.assertEqual(worker.read(42, False), ({"item": {"id": 42}, "refresh_pending": True}, 200))
            thread.assert_not_called()
            session.handle.return_value = (200, {"state": "active"})
            self.assertEqual(worker.session(session, {"action": "code"})[0], 200)
            self.assertEqual(worker.discover(13, False, "Another film", 2024)[1], 202)
            thread.assert_called_once()
            self.assertEqual(worker.session(session, {"action": "start"}), (409, {"error": "chrome_busy"}))

    def test_browser_rate_limit_pauses_all_catalogue_jobs(self):
        from site_backoff import SITE_BACKOFF
        SITE_BACKOFF.reset()
        tab = object.__new__(ChromeVideo)
        tab.catalogue_retry_at = 0
        response = dict(status=429, url="https://other.invalid/search", headers={"Retry-After": "75"})
        event = dict(method="Network.responseReceived", params=dict(response=response))
        try:
            with patch.object(capture.time, "monotonic", return_value=100), \
                    patch("site_backoff.time.monotonic", return_value=100), \
                    patch("site_backoff.random.uniform", return_value=0.0):
                tab.observe_catalogue_rate_limit(event)
                tab.check_catalogue_rate_limit()
                response["url"] = "https://kino.watch/search"
                tab.observe_catalogue_rate_limit(event)
                with self.assertRaises(CatalogueRateLimited) as error:
                    tab.check_catalogue_rate_limit()
                self.assertEqual(error.exception.retry_after, 75)
                with TemporaryDirectory() as work, patch.object(capture.threading, 'Thread') as thread:
                    catalogue = capture.Catalog('chrome', work)
                    with patch.object(catalogue, "find_match", side_effect=error.exception):
                        catalogue.refresh_match(("discover", 12, False, "Film", 2024), False, "Film", 2024)
                    expected = ({"error": "chrome_catalog_rate_limited", "retry_after": 75}, 429)
                    with patch.object(catalogue, "load", return_value=None):
                        self.assertEqual(catalogue.read(42, False), expected)
                    self.assertEqual(catalogue.discover(13, False, "Another film", 2024), expected)
                    thread.assert_not_called()
                    with patch.object(capture.time, "monotonic", return_value=175), \
                            patch("site_backoff.time.monotonic", return_value=175):
                        self.assertEqual(catalogue.discover(13, False, "Another film", 2024)[1], 202)
                        thread.assert_called_once()
        finally:
            SITE_BACKOFF.reset()

    def test_search_requires_exact_title_year_and_unambiguous_item(self):
        links = [
            ("/item/view/42", ["Семейный фильм", "2024"]),
            ("/item/view/42/s0e1", ["Семейный фильм (2024)"]),
            ("/item/view/43", ["Семейный фильм", "2020"]),
            ("/item/view/44/s0e1", ["Другой семейный фильм", "2024"]),
        ]
        self.assertEqual(catalogue_match(links, "семейный фильм", 2024, False), "/item/view/42/s0e1")
        self.assertIsNone(catalogue_match(links, "Семейный фильм", 2021, False))
        self.assertIsNone(catalogue_match(links + [("/item/view/45", ["Семейный фильм", "2024"])],
                                          "Семейный фильм", 2024, False))
        self.assertIsNone(catalogue_match([links[1]], "Семейный фильм", 2024, True))
        self.assertEqual(catalogue_match([("/item/view/42/Family-Film", ["HD", "ФИЛЬМ", "Семейный фильм",
                                                                       "Family Film", "2024, реж."])],
                                          "Семейный фильм", 2024, False), "/item/view/42/Family-Film")

    def test_discovery_joins_existing_job_and_poll_never_starts_another(self):
        with TemporaryDirectory() as work, patch.object(capture.threading, 'Thread') as thread:
            catalogue = capture.Catalog('chrome', work)
            self.assertEqual(catalogue.discover(21, True, "First", 2024, poll=True),
                             ({"pending": True, "checking": False}, 202))
            for poll in (False, False, True):
                self.assertEqual(catalogue.discover(21, True, "First", 2024, poll=poll),
                                 ({"pending": True, "checking": True}, 202))
            self.assertEqual(catalogue.discover(22, False, "Second", 2024),
                             ({"pending": True, "checking": False}, 202))
            thread.assert_called_once()
            with patch.object(catalogue, "find_match", return_value=("found", 42)):
                catalogue.refresh_match(catalogue.active, True, "First", 2024)
            self.assertEqual(catalogue.discover(21, True, "First", 2024, poll=True), ({"status": "found", "match": 42}, 200))
            self.assertEqual(thread.call_count, 2)

    def test_mapped_start_and_episode_commands_use_the_selected_item(self):
        device, ticket = "p_" + "a" * 24, "b" * 64
        current = capture.Capture(device, ticket, episode="s1e1",
                                  web_url="https://kino.watch/item/view/43/s1e1")
        current.control = Mock(return_value=({}, 200))
        pool = Mock()
        pool.active.return_value = current
        pool.start.return_value = (None, "test_stop", 503)
        catalogue = Mock()
        catalogue.allows_movie.side_effect = lambda item: item == 42
        catalogue.allows_episode.side_effect = lambda item, episode: (item, episode) == (43, "s1e1")

        def call(**payload):
            body = json.dumps(dict(payload, device=device, playback=ticket)).encode()
            handler = object.__new__(capture.Handler)
            handler.path = "/v1/playback"
            handler.headers = {"Content-Length": str(len(body)), "X-Kp-Session-Key": "s" * 32}
            handler.rfile = io.BytesIO(body)
            handler.reply = Mock()
            handler.do_POST()
            return handler.reply.call_args.args[0]

        def start(item, serial, season):
            return call(operation="start", resource="index", item=item, serial=serial, season=season, episode=1, voice=0)

        with patch.multiple(capture, CHROME_ITEM="", MAPPED_CATALOG=True, CATALOG_ONLY=False,
                            session_key="s" * 32, pool=pool, catalog=catalogue):
            self.assertEqual(start(42, False, 0), 503)
            self.assertEqual(start(43, True, 1), 503)
            self.assertEqual(start(42, True, 0), 404)
            self.assertEqual(start(44, False, 1), 404)
            self.assertEqual([entry.args[4] for entry in pool.start.call_args_list],
                             ["https://kino.watch/item/view/42/s0e1", "https://kino.watch/item/view/43/s1e1"])
            self.assertEqual(call(operation="control", sequence=1, action="openEpisode", position=0,
                                  voice=0, episode_target="s401e1"), 400)
            self.assertEqual(call(operation="control", sequence=2, action="openEpisode", position=0,
                                  voice=0, episode_target="s1e2", item=43), 200)

    def test_selected_season_cache_allows_only_confirmed_entries(self):
        with (TemporaryDirectory() as work,
              patch.object(capture.os, 'O_NOFOLLOW', getattr(capture.os, 'O_NOFOLLOW', 0), create=True),
              patch.object(capture.os, 'O_NONBLOCK', getattr(capture.os, 'O_NONBLOCK', 0), create=True)):
            writer = capture.Catalog('chrome', work, work)
            reader = capture.Catalog('chrome', None, work)
            selected = {'id': 42, 'title': 'Fixture', 'seasons': [
                {'number': 3, 'episodes': [{'number': 12, 'title': 'Final'}]},
                {'number': 4, 'episodes': [], 'first_episode': 1},
            ]}
            writer.save((42, True, 3), writer.validate(selected, 42, True, 3))
            writer.save((42, True, 0), writer.validate(selected, 42, True, 0))
            writer.save((43, False, 0), writer.validate({'id': 43, 'title': 'Movie'}, 43, False, 0))
            self.assertTrue(reader.allows_episode(42, 's3e12'))
            self.assertTrue(reader.allows_episode(42, 's4e1'))
            self.assertFalse(reader.allows_episode(42, 's4e2'))
            self.assertFalse(reader.allows_episode(42, 's5e1'))
            self.assertFalse(reader.allows_episode(43, 's4e1'))
            self.assertTrue(reader.allows_movie(43))
            self.assertFalse(reader.allows_movie(42))

    def test_search_distinguishes_login_redirect_from_missing_search_field(self):
        tab = object.__new__(ChromeVideo)
        tab.evaluate = Mock(return_value='login')
        tab.call = Mock()
        with self.assertRaises(LoginRequired):
            tab.find_item_link(2277, 'Sintel', lambda predicate, timeout: predicate())
        tab.call.assert_not_called()

    def test_search_waits_for_login_redirect_during_document_replacement(self):
        tab = object.__new__(ChromeVideo)
        tab.evaluate = Mock(side_effect=[RuntimeError("Chrome command failed"), "login"])
        tab.call = Mock()

        def wait(predicate, _timeout):
            self.assertFalse(predicate())
            predicate()

        with self.assertRaises(LoginRequired):
            tab.enter_search("Sintel", wait)
        tab.call.assert_not_called()

    def test_expired_catalog_keeps_items_visible_without_duplicate_browser_work(self):
        with TemporaryDirectory() as work:
            catalog = capture.Catalog('chrome', work)
            key = (2277, False)
            prior = {'item': {'id': 2277, 'title': 'Sintel'}}
            catalog.cache[key] = (0, (prior, 200))
            with patch.object(capture.threading, 'Thread') as thread:
                for _ in range(2):
                    self.assertEqual(catalog.read(*key, 'Sintel'), ({**prior, 'refresh_pending': True}, 200))
                thread.assert_called_once_with(target=catalog.refresh, args=(key, 'Sintel'), daemon=True)
                thread.return_value.start.assert_called_once()
            with patch.object(catalog, 'scan', side_effect=RuntimeError):
                catalog.refresh(key, 'Sintel')
            self.assertEqual(catalog.read(*key), ({**prior, 'refresh_pending': True}, 200))


class ChromeStreamTest(unittest.TestCase):
    def setUp(self):
        self.inbox = StreamingSegmentInbox(max_body_bytes=len(PAYLOAD))
        self.addCleanup(self.inbox.reset)
        self.inbox.expect([URL])
        self.commands = []

    def send(self, method, **params):
        self.commands.append((method, params))
        return len(self.commands)

    def event(self, name, request_id="video", **params):
        self.inbox.event({"method": "Network." + name, "params": {"requestId": request_id, **params}}, self.send)

    def start(self, length=None):
        headers = {} if length is None else {"Content-Length": str(length)}
        self.event("responseReceived", response={"status": 200, "url": URL, "headers": headers})

    def fallback(self, method, **params):
        self.assertEqual(method, "Network.getResponseBody")
        self.assertEqual(params, {"requestId": "video"})
        return {"body": encode(PAYLOAD), "base64Encoded": True}

    def test_completion_may_precede_stream_reply(self):
        self.start()
        self.assertEqual(self.commands, [("Network.streamResourceContent", {"requestId": "video"})])
        self.event("dataReceived", data=encode(PAYLOAD[188:]))
        self.event("loadingFinished")
        self.assertFalse(self.inbox.ready)
        self.inbox.event({"id": 1, "result": {"bufferedData": encode(PAYLOAD[:188])}})
        result = self.inbox.collect(lambda *args, **kw: self.fail("unexpected fallback"))
        self.assertEqual(result, ({URL: PAYLOAD}, set()))
        self.assertEqual(self.inbox.stored_bytes, 0)

    def test_small_response_is_retained_before_its_window_is_selected(self):
        self.inbox.expect([])
        self.inbox.buffer_unselected = True
        self.start(len(PAYLOAD))
        self.assertEqual(self.commands, [("Network.streamResourceContent", {"requestId": "video"})])
        self.inbox.event({"id": 1, "result": {"bufferedData": encode(PAYLOAD)}})
        self.event("loadingFinished")
        self.assertEqual(self.inbox.collect(self.fallback), ({}, set()))
        self.inbox.expect([URL])
        self.assertEqual(self.inbox.collect(lambda *args, **kw: self.fail("unexpected fallback")),
                         ({URL: PAYLOAD}, set()))

    def test_rejected_stream_uses_fallback(self):
        for size in (len(PAYLOAD), None):
            with self.subTest(size=size):
                self.start(size)
                self.event("loadingFinished")
                self.inbox.event({"id": len(self.commands), "error": {"code": -32000}})
                self.assertEqual(self.inbox.collect(self.fallback), ({URL: PAYLOAD}, set()))

    def test_failure_and_reset_release_resources(self):
        for terminate in (lambda: self.event("loadingFailed"), self.inbox.reset):
            self.inbox.expect([URL])
            self.start()
            self.event("dataReceived", data=encode(PACKET))
            handle = self.inbox.transfers["video"].file
            terminate()
            self.assertTrue(handle.closed)
            self.assertFalse(self.inbox.ready or self.inbox.transfers or self.inbox.commands)
            self.assertEqual(self.inbox.stored_bytes, 0)

    def test_oversize_stream_discards_partial_data(self):
        self.start()
        self.event("dataReceived", data=encode(PAYLOAD + PACKET))
        self.assertFalse(self.inbox.transfers or self.inbox.commands)
        self.event("loadingFinished")
        self.assertEqual(self.commands[-1], ("Network.getResponseBody", {"requestId": "video"}))
        self.inbox.event({"id": len(self.commands), "result": self.fallback(
            "Network.getResponseBody", requestId="video")}, self.send)
        self.assertEqual(self.inbox.collect(lambda *args, **kw: self.fail("unexpected fallback")),
                         ({URL: PAYLOAD}, set()))

    def test_completed_audio_is_collected_when_streaming_is_rejected(self):
        self.inbox.expect([])
        self.inbox.buffer_unselected = True
        self.start(len(PAYLOAD))
        self.event("loadingFinished")
        self.inbox.event({"id": 1, "error": {"code": -32000}}, self.send)
        self.assertEqual(self.commands[-1], ("Network.getResponseBody", {"requestId": "video"}))
        self.inbox.event({"id": 2, "result": {"body": encode(PAYLOAD), "base64Encoded": True}}, self.send)
        self.assertEqual(self.inbox.collect(self.fallback), ({}, set()))
        self.inbox.expect([URL])
        self.assertEqual(self.inbox.collect(lambda *args, **kw: self.fail("unexpected fallback")),
                         ({URL: PAYLOAD}, set()))

    def test_finished_reply_must_match_declared_length(self):
        size = 1024 * 1024
        self.inbox.max_body_bytes = size
        self.start(size)
        self.inbox.event({"id": 1, "result": {"bufferedData": encode(PAYLOAD)}})
        self.event("loadingFinished")
        self.assertEqual(self.inbox.collect(self.fallback), ({}, {URL}))
        self.assertEqual(self.inbox.stored_bytes, 0)

    def test_hd_fallback_accepts_the_observed_segment_size(self):
        body = PACKET * (9_680_120 // len(PACKET))
        response = {"body": encode(body), "base64Encoded": True}
        with self.assertRaises(ValueError):
            decode_chrome_segment(response, max_bytes=8 * 1024 * 1024)
        self.assertEqual(decode_chrome_segment(response, max_bytes=SEGMENT_BYTE_LIMIT), body)
        self.assertEqual(decode_chrome_segment(response, max_bytes=HD_SEGMENT_BYTE_LIMIT), body)

    def test_hd_fallback_accepts_segments_above_the_sd_limit(self):
        body = PACKET * (18 * 1024 * 1024 // len(PACKET))
        response = {"body": encode(body), "base64Encoded": True}
        with self.assertRaises(ValueError):
            decode_chrome_segment(response, max_bytes=SEGMENT_BYTE_LIMIT)
        self.assertEqual(decode_chrome_segment(response, max_bytes=HD_SEGMENT_BYTE_LIMIT), body)

    def test_streaming_keeps_complete_uhd_responses_for_fallback(self):
        chrome = ChromeVideo.__new__(ChromeVideo)
        chrome.call = Mock()
        chrome.enable_segment_inbox(StreamingSegmentInbox(max_body_bytes=UHD_SEGMENT_BYTE_LIMIT))
        encoded_size = 4 * ((UHD_SEGMENT_BYTE_LIMIT + 2) // 3)
        chrome.call.assert_called_once_with("Network.enable", maxTotalBufferSize=2 * encoded_size,
                                            maxResourceBufferSize=encoded_size)

    def test_streaming_hd_keeps_128mb_buffer_floor(self):
        chrome = ChromeVideo.__new__(ChromeVideo)
        chrome.call = Mock()
        chrome.enable_segment_inbox(StreamingSegmentInbox(max_body_bytes=HD_SEGMENT_BYTE_LIMIT))
        encoded_size = 4 * ((HD_SEGMENT_BYTE_LIMIT + 2) // 3)
        chrome.call.assert_called_once_with("Network.enable", maxTotalBufferSize=128 * 1024 * 1024,
                                            maxResourceBufferSize=encoded_size)

    def test_playlist_inbox_eager_capture_avoids_late_eviction(self):
        inbox = ChromePlaylistInbox(max_segments=8)
        sent = []

        def send(method, **params):
            sent.append((method, params))
            return 77

        url = "https://cdn.invalid/video.m3u8"
        inbox.event({"method": "Network.responseReceived",
                     "params": {"requestId": "pl1", "response": {"status": 200, "url": url,
                                "mimeType": "application/vnd.apple.mpegurl"}}}, send)
        inbox.event({"method": "Network.loadingFinished", "params": {"requestId": "pl1"}}, send)
        self.assertEqual(sent, [("Network.getResponseBody", {"requestId": "pl1"})])
        playlist_text = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:6.0,\nseg0.ts\n#EXT-X-ENDLIST\n"
        inbox.event({"id": 77, "result": {"body": playlist_text, "base64Encoded": False}}, send)
        manifests, failures = inbox.collect(Mock(side_effect=RuntimeError("evicted")))
        self.assertEqual(failures, set())
        self.assertEqual(manifests, {url: playlist_text})

    def test_playlist_inbox_falls_back_when_eager_reply_errors(self):
        inbox = ChromePlaylistInbox(max_segments=8)
        url = "https://cdn.invalid/audio.m3u8"
        inbox.event({"method": "Network.responseReceived",
                     "params": {"requestId": "pl2", "response": {"status": 200, "url": url,
                                "mimeType": "application/x-mpegurl"}}}, lambda m, **p: 88)
        inbox.event({"method": "Network.loadingFinished", "params": {"requestId": "pl2"}}, lambda m, **p: 88)
        inbox.event({"id": 88, "error": {"code": -32000, "message": "transient"}}, lambda m, **p: 88)
        playlist_text = "#EXTM3U\n#EXTINF:6.0,\na0.ts\n#EXT-X-ENDLIST\n"
        call = Mock(return_value={"body": playlist_text, "base64Encoded": False})
        manifests, failures = inbox.collect(call)
        call.assert_called_once_with("Network.getResponseBody", requestId="pl2")
        self.assertEqual(failures, set())
        self.assertEqual(manifests, {url: playlist_text})


class StartupPositionTest(unittest.TestCase):
    def test_quality_start_waits_for_a_ready_frame_before_resuming(self):
        worker = capture.Capture("device", "ticket", output="2160p")
        worker.web = Mock()
        worker.web.readiness.return_value = {"alerts": []}
        worker.web.select_quality.return_value = {
            "width": 3600, "height": 2160, "selected": 3600, "selectedHeight": 2160,
            "supported": True, "auto": False, "engineManual": True,
        }
        clock = [0]
        resume_times = []
        worker.web.command.side_effect = lambda *args: resume_times.append(clock[0])

        def wait(predicate, timeout):
            for _ in range(timeout):
                ready = clock[0] >= 5
                worker.web.sample.return_value = dict(
                    width=3600, height=2160, ready=ready, position=1094.4,
                    paused=not resume_times, ended=False,
                )
                if predicate():
                    return
                clock[0] += 1
            self.fail("quality was not confirmed after resuming playback")

        worker.wait_for = wait
        with (patch.object(capture.time, "monotonic", lambda: clock[0]),
              patch.object(capture, "NATIVE_HLS_PILOT", True)):
            worker.apply_web_quality(timeout=20, restore_play=True)
        worker.web.command.assert_called_once_with("resume", None, True)
        self.assertEqual(resume_times, [5])

    def test_quality_start_retries_buffered_seek_only_once(self):
        worker = capture.Capture("device", "ticket", output="2160p")
        worker.web = Mock()
        worker.web.select_quality.return_value = {
            "width": 3600, "height": 2160, "selected": 3600, "selectedHeight": 2160,
            "supported": True, "auto": False, "engineManual": True,
        }
        worker.web.retry_buffered_quality_seek.return_value = True
        worker.web.refresh_selected_quality.return_value = None
        clock = [0]

        def sample():
            ready = clock[0] >= 16
            width, height = (3600, 2160) if ready else (1280, 768)
            return dict(width=width, height=height, ready=ready, position=959.5, paused=False, ended=False)

        def wait(predicate, timeout):
            for _ in range(timeout):
                if predicate():
                    return
                clock[0] += 1
            self.fail("quality was not confirmed after the seek recovery")

        worker.web.sample.side_effect = sample
        worker.wait_for = wait
        with (patch.object(capture.time, "monotonic", lambda: clock[0]),
              patch.object(capture, "NATIVE_HLS_PILOT", True)):
            worker.apply_web_quality(timeout=26)
        worker.web.retry_buffered_quality_seek.assert_called_once_with(3600, 2160)
        self.assertEqual(worker.source_size, (3600, 2160))

    def test_only_small_sd_display_width_variation_is_accepted(self):
        self.assertTrue(rendition_dimensions_match((736, 560), (720, 560)))
        self.assertFalse(rendition_dimensions_match((737, 560), (720, 560)))
        self.assertFalse(rendition_dimensions_match((736, 576), (720, 560)))
        self.assertFalse(rendition_dimensions_match((1936, 1080), (1920, 1080)))

    def test_requires_available_video_and_audio_at_the_new_position(self):
        manifest = ("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n"
                    "#EXTINF:4,\nfirst.ts\n#EXTINF:4,\nsecond.ts\n#EXT-X-ENDLIST\n")
        window = ObservedHlsWindow(None, None, minimum_overlap=2)
        video, audio = window.timelines("https://fixture.invalid/video/index.m3u8", manifest,
                                        "https://fixture.invalid/audio/index.m3u8", manifest, 8)
        window.requested_position = 1
        window.segments = {("video", 1): video.segments[1], ("audio", 1): audio.segments[1]}
        window.timestamps = {video.segments[1].url: 4.0}
        self.assertFalse(window.follow_startup_position(5.0))
        window.timestamps[audio.segments[1].url] = 4.0
        self.assertFalse(window.follow_startup_position(9.0))
        self.assertFalse(window.follow_startup_position(0.0))
        self.assertTrue(window.follow_startup_position(5.0))
        self.assertEqual(window.requested_position, 5.0)
        window.interval = (4.0, 8.0)
        self.assertFalse(window.follow_startup_position(6.0))

    def test_seek_can_reuse_a_published_segment_without_a_new_browser_response(self):
        video = Segment(10, 4, "https://fixture.invalid/video.ts")
        audio = Segment(20, 4, "https://fixture.invalid/audio.ts")
        with TemporaryDirectory() as root:
            previous = RollingHls(Path(root), (1920, 1080), target_duration=4, bandwidth=10000)
            previous.update([video], [audio], {video.url: PAYLOAD, audio.url: PAYLOAD},
                            {video.url: 40.0, audio.url: 40.0}, minimum_overlap=2)
            window = ObservedHlsWindow(None, None, minimum_overlap=2)
            window.previous_publishers = (previous,)
            window.restore_published_segments("video", [video])
            window.restore_published_segments("audio", [Segment(audio.sequence, audio.duration, audio.url + "?other")])
            self.assertEqual(window.payloads, {video.url: PAYLOAD})
            self.assertEqual(window.timestamps, {video.url: 40.0})

    def test_seek_can_start_at_audio_fragment_boundary_but_cannot_skip_a_gap(self):
        manifest = ("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n"
                    "#EXTINF:4,\nfirst.ts\n#EXTINF:4,\nsecond.ts\n#EXT-X-ENDLIST\n")
        for position, accepted in [(3.9, True), (3.5, False)]:
            with self.subTest(position=position), TemporaryDirectory() as root:
                publisher = RollingHls(Path(root), (1920, 1080), target_duration=4, bandwidth=10000)
                window = ObservedHlsWindow(publisher, None, minimum_overlap=2)
                video, audio = window.timelines("https://fixture.invalid/video/index.m3u8", manifest,
                                                "https://fixture.invalid/audio/index.m3u8", manifest, 8)
                window.requested_position = position
                available = {video.segments[0].url: 0.0, video.segments[1].url: 4.0, audio.segments[1].url: 4.0}
                interval, _ = window.update(None, video.segments, audio.segments,
                                            lambda *_: ({url: PAYLOAD for url in available}, available, set()),
                                            timelines=(video, audio))
                self.assertEqual(interval is not None, accepted)
                if accepted:
                    self.assertAlmostEqual(window.start_position + window.start_offset, 4)
                    for filename in publisher.playlists.values():
                        self.assertIn("#EXT-X-START:TIME-OFFSET=0,PRECISE=YES",
                                      (publisher.directory / filename).read_text(encoding="ascii"))


class Stage0TelemetryTest(unittest.TestCase):
    def test_telemetry_ring_aggregates_p95_max_and_cpu(self):
        ring = TelemetryRing(max_recent=3)
        for idx, ms in enumerate([10.0, 20.0, 30.0, 100.0]):
            ring.record("ffprobe:video", ms, ok=(idx != 2), cpu_ms=5.0, rc=(1 if idx == 2 else 0),
                        exc_type=("CalledProcessError" if idx == 2 else None), size_bytes=1880)
        summary = ring.summary()
        self.assertEqual(len(summary["recent"]), 3)
        stat = summary["by_op"]["ffprobe:video"]
        self.assertEqual(stat["count"], 4)
        self.assertEqual(stat["errors"], 1)
        self.assertEqual(stat["max_ms"], 100.0)
        self.assertEqual(stat["cpu_ms"], 20.0)
        self.assertEqual(stat["last_exc"], "CalledProcessError")
        self.assertEqual(stat["last_rc"], 1)
        self.assertGreaterEqual(stat["p95_ms"], 30.0)

    def test_probe_transport_segment_records_ffprobe_failure_without_stderr(self):
        ring = TelemetryRing()
        err = capture.subprocess.CalledProcessError(2, ["ffprobe"], stderr=b"https://signed.cdn.invalid/secret.ts")
        with patch("local_hls.subprocess.run", side_effect=err):
            with self.assertRaises(ValueError):
                probe_transport_segment(PAYLOAD, "video", (1920, 816), telemetry=ring)
        stat = ring.summary()["by_op"]["ffprobe:video"]
        self.assertEqual(stat["count"], 1)
        self.assertEqual(stat["errors"], 1)
        self.assertEqual(stat["last_rc"], 2)
        self.assertEqual(stat["last_exc"], "CalledProcessError")
        self.assertNotIn("signed.cdn.invalid", json.dumps(ring.summary()))

    def test_stage0_telemetry_allowlist_redacts_secrets_and_signed_urls(self):
        worker = capture.Capture("secret-device-id", "a" * 64, web_url="https://kino.watch/item/view/2277/s0e1",
                                 output="1080p", title="Secret Movie Title")
        worker.preparation = "video"
        worker.error = "native_hls_unavailable"
        tab = Mock(spec=ChromeVideo)
        tab.hls_readiness.return_value = {"ready": True, "masters": 1, "media_playlists": 2}
        tab.readiness.return_value = {"player": True, "video": True, "paused": False, "ready": 4}
        tab.select_quality.return_value = {"supported": True, "width": 1920, "height": 816, "selected": 1920,
                                           "selectedHeight": 816, "auto": False, "engineManual": True,
                                           "label": "secret-label-ignored"}
        tab.stage0_telemetry.return_value = {
            "cdp": {"by_op": {"Runtime.evaluate": {"count": 4, "errors": 0, "total_ms": 12.0, "p95_ms": 4.0, "max_ms": 4.0}}, "recent": []},
            "ffprobe": {"by_op": {}, "recent": []},
            "failures": {"playlist": 1, "segment": 2},
        }
        worker.web = tab
        window = Mock(spec=ObservedHlsWindow)
        window.readiness.return_value = {"video": {"expected": [10, 11], "received": [10]},
                                         "audio": {"expected": [20, 21], "received": [20, 21]}}
        worker.native_window = window
        buf = io.StringIO()
        with patch("sys.stdout", buf):
            worker.emit_stage0_telemetry("readiness_timeout", exc=RuntimeError("https://signed.cdn.invalid/seg.ts?token=abc cookie=xyz"))
        line = buf.getvalue()
        self.assertIn("Stage0 readiness_timeout:", line)
        self.assertIn('"exc_type": "RuntimeError"', line)
        self.assertIn('"segment": 2', line)
        for forbidden in ("secret-device-id", "aaaa", "Secret Movie Title", "signed.cdn.invalid",
                          "token=abc", "cookie=xyz", "secret-label-ignored"):
            self.assertNotIn(forbidden, line)


class PhaseP0WorkerTest(unittest.TestCase):
    def test_compose_defaults_enable_native_stream_and_require_session_key(self):
        root = Path(__file__).resolve().parents[2] / "docker" / "kp-browser"
        for name in ("compose.capture-chrome.yml", "compose.capture-triple.yml"):
            text = (root / name).read_text(encoding="utf-8")
            self.assertIn("HOME_KP_NATIVE_HLS_PILOT: ${HOME_KP_NATIVE_HLS_PILOT:-1}", text)
            self.assertIn("HOME_KP_CHROME_STREAM_PILOT: ${HOME_KP_CHROME_STREAM_PILOT:-1}", text)
            self.assertIn("HOME_KP_CAPTURE_SESSION_KEY: ${HOME_KP_CAPTURE_SESSION_KEY:?}", text)

    def test_cdp_and_zero_external_http_invariants(self):
        import ast
        root = Path(__file__).resolve().parents[2] / "docker" / "kp-browser"
        for py in root.glob("*.py"):
            src = py.read_text(encoding="utf-8")
            for forbidden in ("Runtime.enable", "Page.enable", "Emulation.", "Fetch."):
                self.assertNotIn(forbidden, src, f"{py.name} must not call {forbidden}")
            tree = ast.parse(src, filename=py.name)
            for node in ast.walk(tree):
                if isinstance(node, ast.Call) and isinstance(node.func, ast.Attribute) and node.func.attr == "urlopen":
                    rendered = ast.unparse(node.args[0]) if node.args else ""
                    self.assertIn("127.0.0.1", rendered, f"{py.name} urlopen must target localhost only")

    def test_cdp_wall_clock_deadline_enforced_under_event_flood(self):
        chrome = ChromeVideo.__new__(ChromeVideo)
        chrome.counter = 0
        chrome.socket_error = OSError
        chrome.catalogue_network = False
        chrome.segment_inbox = None
        chrome.playlist_inbox = None
        chrome.cdp_telemetry = TelemetryRing(max_recent=4)
        chrome.cdp_error_counts = {}
        clock = [0.0]

        class FloodSocket:
            def __init__(self):
                self.timeouts = []

            def settimeout(self, value):
                self.timeouts.append(value)

            def send(self, _data):
                pass

            def recv(self):
                clock[0] += 4.0
                return json.dumps({"method": "Network.dataReceived", "params": {}})

        chrome.socket = FloodSocket()
        chrome.send = lambda method, **params: 1
        with patch("chrome_capture.time.monotonic", side_effect=lambda: clock[0]), \
             patch("chrome_capture.time.perf_counter", side_effect=lambda: clock[0]):
            with self.assertRaises(OSError):
                chrome.call("Runtime.evaluate", expression="1")
        summary = chrome.cdp_telemetry.summary()["by_op"]["Runtime.evaluate"]
        self.assertEqual(summary["errors"], 1)
        self.assertEqual(summary["last_exc"], "TimeoutError")
        self.assertEqual(chrome.socket.timeouts[0], 25.0)

    def test_publish_native_clears_error_touches_and_arms_held_for_g0(self):
        worker = capture.Capture("device", "ticket", web_url=URL)
        worker.error = "native_hls_unavailable"
        worker.touched = 0.0
        with TemporaryDirectory() as d:
            pub = RollingHls(Path(d), (1920, 1080), target_duration=6, bandwidth=5_000_000, generation=0)
            pub.published = {"video": (0, 1), "audio": (0, 1)}
            (Path(d) / "index.m3u8").write_text("#EXTM3U\n", encoding="ascii")
            worker.publish_native(pub, 538.0, start_offset=1.5)
        self.assertIsNone(worker.error)
        self.assertGreater(worker.touched, 0.0)
        self.assertTrue(worker.held)
        self.assertTrue(worker.ready.is_set())
        worker.done.set()
        worker.sample = {"sequence": 0, "position": 538.0, "duration": 900.0, "paused": True, "ended": False}
        _, code = worker.control(1, "seek", 10.0, True)
        self.assertEqual(code, 504)
        self.assertFalse(worker.held)

    def test_control_resets_held_only_on_valid_command(self):
        worker = capture.Capture("device", "ticket", web_url=URL)
        worker.sample = {"sequence": 0, "position": 100.0, "duration": 900.0, "paused": True, "ended": False}
        worker.held = True
        worker.held_first_media_at = 50.0
        worker.done.set()
        _, code = worker.control(1, "seek", 9999.0, True)
        self.assertEqual(code, 400)
        self.assertTrue(worker.held)
        _, code = worker.control(1, "pause", None, False)
        self.assertEqual(code, 504)
        self.assertFalse(worker.held)
        self.assertIsNone(worker.held_first_media_at)

    def test_hls_recoverable_raised_and_allows_subsequent_seek(self):
        with TemporaryDirectory() as d:
            pdir = Path(d)
            v = [Segment(0, 6.0, "https://cdn.invalid/v0.ts"), Segment(1, 7.2, "https://cdn.invalid/v1.ts")]
            a = [Segment(0, 6.0, "https://cdn.invalid/a0.ts"), Segment(1, 7.2, "https://cdn.invalid/a1.ts")]
            ts = {v[0].url: 0.0, a[0].url: 0.0, v[1].url: 6.0, a[1].url: 6.0}
            pay = {v[0].url: PAYLOAD, a[0].url: PAYLOAD, v[1].url: PAYLOAD, a[1].url: PAYLOAD}
            pub = RollingHls(pdir, (1920, 1080), target_duration=6, bandwidth=5_000_000, generation=0)
            pub.update([v[0]], [a[0]], pay, ts, minimum_overlap=1.0)
            with self.assertRaises(HlsRecoverable):
                pub.update(v, a, pay, ts, minimum_overlap=1.0)

    def test_capture_pool_stop_old_never_cancels_new_session(self):
        pool = capture.CapturePool()
        old = capture.Capture("p_" + "a" * 24, "0" * 64)
        new = capture.Capture("p_" + "a" * 24, "1" * 64)
        pool.current = new
        self.assertTrue(pool.stop("p_" + "a" * 24, "0" * 64))
        self.assertFalse(new.cancel.is_set())
        self.assertIn(("p_" + "a" * 24, "0" * 64), pool.retired)

    def test_session_key_check_enforced_on_chrome_mode(self):
        replies = []
        handler = capture.Handler.__new__(capture.Handler)
        handler.headers = {}
        handler.reply = lambda status, payload=None, **_kw: replies.append((status, payload))
        with patch.object(capture, "CHROME_ITEM", "123"), patch.object(capture, "session_key", ""):
            self.assertFalse(handler.check_session_key())
            self.assertEqual(replies[-1][0], 503)
        with patch.object(capture, "CHROME_ITEM", "123"), patch.object(capture, "session_key", "k" * 32):
            handler.headers = {"X-Kp-Session-Key": "wrong"}
            self.assertFalse(handler.check_session_key())
            self.assertEqual(replies[-1][0], 403)
            handler.headers = {"X-Kp-Session-Key": "k" * 32}
            self.assertTrue(handler.check_session_key())

    def test_open_web_subscribes_before_navigation_and_positions_before_quality(self):
        events = []
        worker = capture.Capture("device", "ticket", episode="s0e1",
                                 web_url="https://kino.watch/item/view/2277/s0e1",
                                 output="1080p", position_ms=538_000, restart=False)
        tab = Mock(spec=ChromeVideo)
        tab.on_episode_page.return_value = True
        tab.subscription_days.return_value = 30
        tab.voices.return_value = [{"id": 0, "name": "Voice"}]
        tab.start_playing.return_value = True
        tab.enable_segment_inbox.side_effect = lambda *_a, **_k: events.append("enable_inbox")
        tab.call.side_effect = lambda method, **_kw: (events.append(f"call:{method}"), {})[1]
        tab.sample.return_value = {
            "path": "/item/view/2277/s0e1", "position": 538.0, "duration": 900.0,
            "paused": False, "width": 1920, "height": 816, "audio": 0,
            "audioLabel": "Voice", "protected": False, "ended": False, "readyState": 4, "ready": True,
        }

        def fake_cmd(action, pos, playing, *args):
            events.append(f"cmd:{action}:{pos}:{playing}")
            tab.sample.return_value = dict(tab.sample.return_value, paused=(not playing))
            return True

        tab.command.side_effect = fake_cmd

        def fake_quality(**_kw):
            events.append("apply_quality")
            worker.source_size = (1920, 816)
            base = dict(tab.sample.return_value, paused=False)
            pos = [538.0, 538.0, 538.4]
            tab.sample.side_effect = lambda: dict(base, position=pos.pop(0) if pos else 538.6)

        with patch.object(capture, "ChromeVideo", return_value=tab) as cv_cls, \
             patch.object(capture, "NATIVE_HLS_PILOT", True), \
             patch.object(worker, "apply_web_quality", side_effect=fake_quality):
            worker.open_web(Path("/tmp/p"))
        cv_cls.assert_called_once_with(Path("/tmp/p"), blank=True)
        self.assertLess(events.index("enable_inbox"), events.index("call:Page.navigate"))
        self.assertLess(events.index("cmd:seek:538.0:False"), events.index("apply_quality"))
        tab.fullscreen.assert_not_called()
        tab.rewind_episode.assert_not_called()

    def test_invalidated_generation_returns_410_for_index_and_segments(self):
        worker = capture.Capture("p_" + "a" * 24, "b" * 64)
        worker.ready.set()
        worker.published_generation = 0
        worker.native_invalidated_generation = 0
        worker.media = Mock(return_value=("application/vnd.apple.mpegurl", b"#EXTM3U\n"))
        pool_mock = Mock()
        pool_mock.active.return_value = worker

        def req(resource, generation):
            replies = []
            body = json.dumps({"device": worker.device, "playback": worker.ticket,
                               "operation": "media", "resource": resource, "generation": generation}).encode()
            h = capture.Handler.__new__(capture.Handler)
            h.path = "/v1/playback"
            h.headers = {"Content-Length": str(len(body))}
            h.rfile = io.BytesIO(body)
            h.client_address = ("127.0.0.1", 1)
            h.reply = lambda status, payload=None, *_a, **_kw: replies.append((status, payload))
            h.do_POST()
            return replies[-1]

        with patch.multiple(capture, pool=pool_mock, CATALOG_ONLY=False, CHROME_ITEM="", MAPPED_CATALOG=False, session_key=""):
            self.assertEqual(req("index", 0), (410, {"error": "playback_generation"}))
            self.assertEqual(req("0" * 32, 0), (410, {"error": "playback_generation"}))


class P1WorkerRegressionTest(unittest.TestCase):
    def test_automation_controlled_flag_present_in_all_launchers(self):
        import chrome_lifecycle
        flag = chrome_lifecycle.AUTOMATION_CONTROLLED_FLAG
        self.assertEqual(flag, "--disable-blink-features=AutomationControlled")
        for filename in ("capture.py", "chrome_session.py", "chrome_catalog.py"):
            src = (Path(__file__).resolve().parents[2] / "docker" / "kp-browser" / filename).read_text(encoding="utf-8")
            self.assertIn("AUTOMATION_CONTROLLED_FLAG", src, filename)

    def test_lifecycle_pid_reuse_and_orphan_cleanup_and_preferences(self):
        import chrome_lifecycle
        with TemporaryDirectory() as tmp:
            profile = Path(tmp) / "prof"
            (profile / "Default").mkdir(parents=True)
            prefs = profile / "Default" / "Preferences"
            prefs.write_text(json.dumps({"profile": {"exit_type": "Crashed", "exited_cleanly": False}}), encoding="utf-8")
            (profile / "DevToolsActivePort").write_text("1234\n", encoding="utf-8")
            (profile / "SingletonLock").write_text("host-1-9999", encoding="utf-8")
            (profile / "SingletonCookie").write_text("1", encoding="utf-8")
            (profile / "SingletonSocket").write_text("1", encoding="utf-8")

            with patch.object(chrome_lifecycle.socket, "gethostname", return_value="host-1"), \
                 patch.object(chrome_lifecycle, "_proc_cmdline_has_profile", return_value=False) as cmd_check, \
                 patch.object(chrome_lifecycle, "_kill_pid_safely") as killer:
                chrome_lifecycle.prepare_profile_for_launch(profile)
            cmd_check.assert_called_once_with(9999, str(profile))
            killer.assert_not_called()
            self.assertFalse((profile / "SingletonLock").exists())
            self.assertFalse((profile / "DevToolsActivePort").exists())
            data = json.loads(prefs.read_text(encoding="utf-8"))
            self.assertEqual(data["profile"]["exit_type"], "Normal")
            self.assertTrue(data["profile"]["exited_cleanly"])

            (profile / "SingletonLock").write_text("host-1-8888", encoding="utf-8")
            with patch.object(chrome_lifecycle.socket, "gethostname", return_value="host-1"), \
                 patch.object(chrome_lifecycle, "_proc_cmdline_has_profile", return_value=True), \
                 patch.object(chrome_lifecycle, "_kill_pid_safely") as killer:
                chrome_lifecycle.prepare_profile_for_launch(profile)
            killer.assert_called_once_with(8888, term_seconds=3.0)
            self.assertFalse((profile / "SingletonLock").exists())

    def test_chrome_route_popen_oserror_does_not_hang_shutdown(self):
        import os
        import chrome_route
        route = chrome_route.urlsplit("socks5://user:pass@127.0.0.1:1080")
        server_mock = Mock()
        server_mock.__enter__ = Mock(return_value=server_mock)
        server_mock.__exit__ = Mock(return_value=False)
        server_mock.server_address = ("127.0.0.1", 19999)
        with patch.object(chrome_route, "load_route", return_value=route), \
             patch.object(chrome_route, "AuthenticatedRoute", return_value=server_mock), \
             patch.object(chrome_route.subprocess, "Popen", side_effect=OSError("no binary")), \
             patch.dict(os.environ, {"HOME_KP_CHROME_ROUTE_FILE": "/tmp/r.json"}):
            with self.assertRaises(OSError):
                chrome_route.main()
        server_mock.shutdown.assert_called_once()

    def test_ffprobe_codecs_hevc_and_ac3(self):
        from local_hls import probe_transport_segment
        ts_payload = b"\x47" + b"\x00" * 187 + b"\x47" + b"\x00" * 187
        hevc_out = json.dumps({"streams": [{"codec_type": "video", "codec_name": "hevc",
                                            "width": 3840, "height": 2160, "start_time": "1.5"}]}).encode()
        ac3_out = json.dumps({"streams": [{"codec_type": "audio", "codec_name": "eac3",
                                           "start_time": "1.5"}]}).encode()
        with patch("local_hls.subprocess.run", return_value=Mock(returncode=0, stdout=hevc_out)):
            self.assertEqual(probe_transport_segment(ts_payload, "video", (3840, 2160)), 1.5)
        with patch("local_hls.subprocess.run", return_value=Mock(returncode=0, stdout=ac3_out)):
            with self.assertRaises(ValueError):
                probe_transport_segment(ts_payload, "audio", allow_ac3=False)
            self.assertEqual(probe_transport_segment(ts_payload, "audio", allow_ac3=True), 1.5)

    def test_selected_renditions_cascade_and_find_observed_master_safefail(self):
        from collections import OrderedDict
        from local_hls import selected_renditions
        master = (
            "#EXTM3U\n"
            '#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a1",NAME="1. Дубляж (AC3)",LANGUAGE="ru",URI="a1.m3u8"\n'
            '#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a2",NAME="Оригинал",LANGUAGE="en",URI="a2.m3u8"\n'
            '#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,AUDIO="a1"\nv1.m3u8\n'
            '#EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,AUDIO="a2"\nv2.m3u8\n'
        )
        pair = selected_renditions("https://cdn.example/m.m3u8", master, (1920, 1080), "Дубляж")
        self.assertEqual(pair.audio, "https://cdn.example/a1.m3u8")

        tab = ChromeVideo.__new__(ChromeVideo)
        tab.observed_playlists = OrderedDict([
            ("https://cdn.example/old/m.m3u8", master),
            ("https://cdn.example/new/m.m3u8", master),
        ])
        tab.observed_redirects = OrderedDict()
        tab.playlist_document = OrderedDict([
            ("https://cdn.example/old/m.m3u8", ("L1", "/item/view/1/s1e1")),
            ("https://cdn.example/new/m.m3u8", ("L2", "/item/view/1/s1e2")),
        ])
        tab.observed_segments = OrderedDict()
        tab.segment_inbox = None
        tab.last_master_miss_reason = None
        tab.collect_observed_playlists = Mock(return_value=set())
        tab.sample = Mock(return_value={"ready": True, "protected": False, "width": 1920, "height": 1080,
                                        "audioLabel": "Дубляж", "audioLang": "ru"})
        tab.observed_renditions = Mock(side_effect=[
            (Mock(video="https://cdn.example/v1.m3u8", audio="https://cdn.example/a1.m3u8"), (1920, 1080),
             [Mock(url="https://cdn.example/1.ts")], [Mock(url="https://cdn.example/a1.ts")]),
        ])
        res = tab.find_observed_master(expected_path="/item/view/1/s1e2")
        self.assertEqual(res[0], "https://cdn.example/new/m.m3u8")

        # Ambiguous >1 masters without confirmed segments -> safe-fail None
        tab.observed_playlists = OrderedDict([
            ("https://cdn.example/m1.m3u8", master),
            ("https://cdn.example/m2.m3u8", master),
        ])
        tab.playlist_document.clear()
        tab.observed_renditions = Mock(side_effect=[
            (Mock(video="https://cdn.example/v1.m3u8", audio="https://cdn.example/a1.m3u8"), (1920, 1080), [], []),
            (Mock(video="https://cdn.example/v2.m3u8", audio="https://cdn.example/a2.m3u8"), (1920, 1080), [], []),
        ])
        self.assertIsNone(tab.find_observed_master())
        self.assertEqual(tab.last_master_miss_reason, "ambiguous_master")

    def test_segment_inbox_retry_and_permanent_cdp_error(self):
        from local_hls import ChromeSegmentInbox, PermanentCdpError
        inbox = ChromeSegmentInbox(max_segments=4)
        inbox.expect(["https://cdn.example/1.ts", "https://cdn.example/2.ts"])
        inbox.ready["https://cdn.example/1.ts"] = "req-1"
        inbox.ready["https://cdn.example/2.ts"] = "req-2"

        def transient_call(_method, requestId=None):
            if requestId == "req-1":
                raise RuntimeError("transient")
            raise PermanentCdpError("evicted")

        payloads, failures = inbox.collect(transient_call)
        self.assertEqual(payloads, {})
        self.assertEqual(failures, {"https://cdn.example/2.ts"})
        self.assertIn("https://cdn.example/1.ts", inbox.ready)
        self.assertNotIn("https://cdn.example/2.ts", inbox.ready)

        payloads2, failures2 = inbox.collect(transient_call)
        self.assertEqual(failures2, {"https://cdn.example/1.ts"})
        self.assertNotIn("https://cdn.example/1.ts", inbox.ready)

    def test_select_live_window_start_with_client_cursor_and_limit_8(self):
        from chrome_capture import select_live_window_start
        from local_hls import VodTimeline
        m3u8 = ("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:1\n"
                + "".join(f"#EXTINF:4.0,\nhttps://cdn.example/{i}.ts\n" for i in range(1, 30))
                + "#EXT-X-ENDLIST\n")
        tl = VodTimeline("https://cdn.example/v.m3u8", m3u8, 29 * 4.0)
        # chrome_seq = 20 (position=76.0 -> seg 20), previous=(10, 22), limit=8 -> floor=14, chrome_start=17
        self.assertEqual(select_live_window_start(tl, 76.0, (10, 22), 8, cursor=16, held=False), 15)
        self.assertEqual(select_live_window_start(tl, 76.0, (10, 22), 8, cursor=12, held=False), 14)
        self.assertEqual(select_live_window_start(tl, 76.0, (10, 22), 8, cursor=16, held=True), 10)

    def test_switch_web_episode_sets_command_error_on_timeout(self):
        worker = capture.Capture("device", "ticket", web_url="https://kino.watch/item/view/1/s1e1")
        worker.web = Mock(spec=ChromeVideo)
        worker.sample = {"sequence": 0}
        worker.command = {"sequence": 3, "action": "openEpisode", "episode": "s1e2", "voice": 1, "position": 0}
        worker.switch_web_episode = Mock(side_effect=RuntimeError("readiness timeout"))
        worker.poll_web()
        self.assertEqual(worker.command_error, (3, "episode_switch_failed", 502))

    def test_p2_site_backoff_429_and_local_hls_event(self):
        from site_backoff import SITE_BACKOFF, SiteRateLimited, parse_retry_after
        from local_hls import ChromeSegmentInbox
        SITE_BACKOFF.reset()
        try:
            self.assertEqual(parse_retry_after("5", jitter_frac=0.0), 30.0)
            self.assertEqual(parse_retry_after("99999", jitter_frac=0.0), 3600.0)
            self.assertAlmostEqual(parse_retry_after("100", jitter_frac=0.10), 110.0)
            inbox = ChromeSegmentInbox(max_segments=4)
            inbox.event({
                "method": "Network.responseReceived",
                "params": {
                    "requestId": "req-429",
                    "response": {"url": "https://cdn.example/1.ts", "status": 429, "headers": {"Retry-After": "45"}},
                },
            })
            self.assertGreater(SITE_BACKOFF.remaining(), 0.0)
            with self.assertRaises(SiteRateLimited):
                SITE_BACKOFF.check()
        finally:
            SITE_BACKOFF.reset()

    def test_p2_catalog_find_match_outcomes_and_negative_cache(self):
        import tempfile
        from chrome_catalog import Catalog, CatalogueTimeout, catalogue_match_outcome
        from site_backoff import SITE_BACKOFF
        SITE_BACKOFF.reset()
        try:
            self.assertEqual(catalogue_match_outcome([("/item/view/10/s0e1", ["Test", "2024"])], "Test", 2024, False), ("found", "/item/view/10/s0e1"))
            self.assertEqual(catalogue_match_outcome([
                ("/item/view/10/s0e1", ["Test", "2024"]),
                ("/item/view/11/s0e1", ["Test", "2024"]),
            ], "Test", 2024, False), ("ambiguous", None))
            self.assertEqual(catalogue_match_outcome([], "Test", 2024, False), ("not_found", None))

            cat = Catalog("chrome", tempfile.mkdtemp(prefix="cat-p2-"))
            cat.find_match = Mock(return_value=("ambiguous", None))
            key_amb = ("discover", 1, False, "Test", 2024)
            cat.refresh_match(key_amb, False, "Test", 2024)
            self.assertNotIn(key_amb, cat.cache)
            # First poll=True delivers one-shot ambiguous (NOT 202); fresh poll=False starts new search
            self.assertEqual(cat.discover(1, False, "Test", 2024, poll=True), ({"status": "ambiguous", "match": None}, 200))

            cat.find_match = Mock(side_effect=CatalogueTimeout("timeout"))
            key_to = ("discover", 2, False, "Test2", 2024)
            cat.refresh_match(key_to, False, "Test2", 2024)
            self.assertNotIn(key_to, cat.cache)
            self.assertEqual(cat.discover(2, False, "Test2", 2024, poll=True), ({"error": "catalogue_timeout"}, 504))
            with patch.object(capture.threading, "Thread"):
                self.assertEqual(cat.discover(2, False, "Test2", 2024, poll=False)[1], 202)

            cat.find_match = Mock(return_value=("confirmed_not_found", None))
            key_nf = ("discover", 3, False, "Missing", 2024)
            cat.refresh_match(key_nf, False, "Missing", 2024)
            self.assertIn(key_nf, cat.cache)
            self.assertEqual(cat.discover(3, False, "Missing", 2024)[0]["status"], "not_found")

            # Negative cache must NOT bypass rate limit or login_required
            SITE_BACKOFF.set_until(40.0)
            self.assertEqual(cat.discover(3, False, "Missing", 2024)[1], 429)
            SITE_BACKOFF.reset()
            cat.auth_state = "login_required"
            self.assertEqual(cat.discover(3, False, "Missing", 2024)[1], 401)
        finally:
            SITE_BACKOFF.reset()

    def test_p2_catalog_fifo_queue_dedup_ttl_and_overflow(self):
        import tempfile
        from chrome_catalog import Catalog, QUEUE_MAX, QUEUE_TTL_S
        from site_backoff import SITE_BACKOFF
        SITE_BACKOFF.reset()
        cat = Catalog("chrome", tempfile.mkdtemp(prefix="cat-q-"))
        cat.active = ("discover", 999, False, "Active", 2024)
        for i in range(QUEUE_MAX):
            payload, st = cat.discover(100 + i, False, f"Movie {i}", 2024)
            self.assertEqual(st, 202)
            self.assertTrue(payload["pending"])
        # Duplicate poll does not overflow
        payload_dup, st_dup = cat.discover(100, False, "Movie 0", 2024, poll=True)
        self.assertEqual(st_dup, 202)
        self.assertEqual(len(cat.queue), QUEUE_MAX)
        # 17th distinct card overflows -> 429
        payload_ov, st_ov = cat.discover(9999, False, "Overflow", 2024)
        self.assertEqual(st_ov, 429)
        self.assertEqual(payload_ov["error"], "catalogue_queue_full")
        # Expired queue entries are pruned
        for entry in cat.queue.values():
            entry["last_poll"] -= QUEUE_TTL_S + 5.0
        payload_after, st_after = cat.discover(9999, False, "Overflow", 2024)
        self.assertEqual(st_after, 202)

    def test_p2_catalog_seasons_new4_and_voices_state_new5(self):
        import tempfile, time
        from chrome_catalog import Catalog
        tab = Mock()
        tab.evaluate.return_value = {
            "path": "/item/view/55/s1e1",
            "title": "Series Test",
            "links": [
                ["/item/view/55/s1e1", "Серия 1 S01E01"],
                ["/item/view/55/s2e3", "Season 2"],
                ["/item/view/55/s3e1", "Сезон 3"],
            ],
        }
        view = Catalog.page(tab, 55, 1, time.monotonic() + 5)
        self.assertEqual(view["seasons"], {1, 2, 3})
        cat = Catalog("chrome", tempfile.mkdtemp(prefix="cat-v-"))
        item_payload = cat.validate({"id": 55, "title": "Series Test", "seasons": [{"number": 1, "episodes": view["episodes"]}]}, 55, True, 1)
        self.assertEqual(item_payload["voices_state"], "pending_playback")
        cat.cache[(55, True, 1)] = (time.monotonic() + 60, ({"item": item_payload}, 200))
        cat.cache_voices(55, True, [{"id": 0, "name": "Original", "lang": "en"}])
        self.assertEqual(cat.cache[(55, True, 1)][1][0]["item"]["voices_state"], "ready")
        self.assertEqual(cat.cache[(55, True, 1)][1][0]["item"]["voices"][0]["lang"], "en")

    def test_p2_voices_allow_ac3_and_en_and_limit_access_and_invariants(self):
        import pathlib
        tab = ChromeVideo.__new__(ChromeVideo)
        tab.evaluate = Mock(return_value=[
            {"id": 0, "label": "Дубляж AC3", "language": "ru-RU"},
            {"id": 1, "label": "Original", "language": "en-US"},
            {"id": 2, "label": "MVO", "language": "ru"},
        ])
        no_ac3 = tab.voices(allow_ac3=False)
        self.assertEqual([v["id"] for v in no_ac3], [1, 2])
        self.assertEqual([v["lang"] for v in no_ac3], ["en", "ru"])
        with_ac3 = tab.voices(allow_ac3=True)
        self.assertEqual([v["id"] for v in with_ac3], [0, 1, 2])

        # Verify §1.3/§1.5 CDP invariants across worker python files
        worker_dir = pathlib.Path(__file__).resolve().parents[2] / "docker/kp-browser"
        for py in worker_dir.glob("*.py"):
            src = py.read_text(encoding="utf-8")
            for forbidden in ("Runtime.enable", "Page.enable", "Emulation.", "Fetch."):
                self.assertNotIn(forbidden, src, f"{forbidden} found in {py.name}")

    def test_shorter_audio_tail_positive_and_negative_bounds(self):
        import tempfile
        from local_hls import ObservedHlsWindow, RollingHls, VodTimeline
        def make_m3u8(total_s, seg_s=5.0, prefix="v"):
            n = int(total_s // seg_s)
            rem = round(total_s - n * seg_s, 3)
            lines = ["#EXTM3U", "#EXT-X-PLAYLIST-TYPE:VOD", "#EXT-X-TARGETDURATION:6", "#EXT-X-MEDIA-SEQUENCE:1"]
            for i in range(1, n + 1):
                lines.append(f"#EXTINF:{seg_s:.3f},\nhttps://cdn.example/{prefix}{i}.ts")
            if rem > 0.001:
                lines.append(f"#EXTINF:{rem:.3f},\nhttps://cdn.example/{prefix}{n+1}.ts")
            lines.append("#EXT-X-ENDLIST")
            return "\n".join(lines) + "\n"

        # Positive: 8739-style 3501.623s video, 3485.492s audio (-16.131s tail) -> allowed
        v_text = make_m3u8(3501.623, 5.0, "v")
        a_text = make_m3u8(3485.492, 5.0, "a")
        pub = RollingHls(Path(tempfile.mkdtemp(prefix="hls-tail-")), (1920, 1080), generation=0, target_duration=6, bandwidth=5_000_000)
        win = ObservedHlsWindow(pub, Mock(), minimum_overlap=2)
        v_tl, a_tl = win.timelines("https://cdn.example/v.m3u8", v_text, "https://cdn.example/a.m3u8", a_text, 3501.623)
        self.assertAlmostEqual(v_tl.duration, 3501.623, places=2)
        self.assertAlmostEqual(a_tl.duration, 3485.492, places=2)

        # Negative 1: video mismatch > 0.5s -> ValueError
        with self.assertRaises(ValueError):
            VodTimeline("https://cdn.example/v.m3u8", make_m3u8(3500.0), 3501.623)
        # Negative 2: audio longer than chrome_dur + 2.0s -> ValueError
        with self.assertRaises(ValueError):
            VodTimeline("https://cdn.example/a.m3u8", make_m3u8(3504.5), 3501.623, duration_tolerance=2, allow_shorter_tail=True)
        # Negative 3: audio shorter beyond 120s limit (for 3501s) -> ValueError
        with self.assertRaises(ValueError):
            VodTimeline("https://cdn.example/a.m3u8", make_m3u8(3350.0), 3501.623, duration_tolerance=2, allow_shorter_tail=True)
        # Negative 4: audio shorter beyond 5% limit on 60s clip (-10s) -> ValueError
        with self.assertRaises(ValueError):
            VodTimeline("https://cdn.example/a.m3u8", make_m3u8(50.0), 60.0, duration_tolerance=2, allow_shorter_tail=True)

    def test_ephemeral_xvfb_cleanup_and_no_headless_in_session_catalog(self):
        import pathlib
        from unittest.mock import patch
        import chrome_lifecycle

        worker_dir = pathlib.Path(__file__).resolve().parents[2] / "docker/kp-browser"
        for name in ("chrome_session.py", "chrome_catalog.py"):
            self.assertNotIn("--headless", (worker_dir / name).read_text(encoding="utf-8"), name)

        fake_proc = Mock()
        fake_proc.pid = 424242
        fake_proc.poll.return_value = None
        fake_proc.stdout.readline.return_value = "99\n"
        with patch.object(chrome_lifecycle.subprocess, "Popen", return_value=fake_proc), \
             patch.object(chrome_lifecycle.select, "select", return_value=([fake_proc.stdout], [], [])), \
             patch.object(chrome_lifecycle.os, "killpg", create=True) as mock_killpg, \
             patch.object(chrome_lifecycle, "_wait_pgid_gone"):
            xvfb, disp = chrome_lifecycle.start_ephemeral_xvfb("1440x1000")
            self.assertEqual(disp, ":99")
            chrome_lifecycle.stop_ephemeral_xvfb(xvfb)
            mock_killpg.assert_called()
            fake_proc.stdout.close.assert_called_once()

        # Timeout on select.select -> cleans up Xvfb and raises RuntimeError
        fake_proc2 = Mock()
        fake_proc2.pid = 434343
        fake_proc2.poll.return_value = None
        with patch.object(chrome_lifecycle.subprocess, "Popen", return_value=fake_proc2), \
             patch.object(chrome_lifecycle.select, "select", return_value=([], [], [])), \
             patch.object(chrome_lifecycle.os, "killpg", create=True) as mock_killpg2, \
             patch.object(chrome_lifecycle, "_wait_pgid_gone"):
            with self.assertRaises(RuntimeError):
                chrome_lifecycle.start_ephemeral_xvfb("1440x1000")
            mock_killpg2.assert_called()

    def test_collect_native_hls_metrics_and_vidstack_cdp_controls(self):
        from types import SimpleNamespace
        from unittest.mock import patch
        worker = capture.Capture("device", "ticket", web_url="https://kino.watch/item/view/8739/s1e1")
        worker.native_master = "https://cdn.example/m.m3u8"
        worker.native_window = SimpleNamespace(
            publisher=SimpleNamespace(dimensions=(1920, 1080)),
            renditions=SimpleNamespace(video="https://cdn.example/v.m3u8", audio="https://cdn.example/a.m3u8"),
        )
        worker.web = SimpleNamespace(
            sample=lambda: {"width": 1920, "height": 1080, "duration": 100.0},
            segment_inbox=SimpleNamespace(expected={"https://cdn.example/1.ts": 1}),
            find_observed_master=lambda: ("https://cdn.example/m.m3u8", (None, (1920, 1080), [SimpleNamespace(duration=10.0)], [SimpleNamespace(duration=9.5)])),
            observed_playlists={"https://cdn.example/v.m3u8": "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-ENDLIST\n", "https://cdn.example/a.m3u8": "#EXTM3U\n#EXT-X-ENDLIST\n"},
        )
        m = worker._collect_native_hls_metrics()
        self.assertEqual(m["inbox_expect_len"], 1)
        self.assertEqual(m["video_dur"], 10.0)
        self.assertEqual(m["audio_dur"], 9.5)
        self.assertTrue(m["video_has_vod_tag"])
        self.assertFalse(m["audio_has_vod_tag"])
        self.assertTrue(m["audio_has_endlist"])

        # Idempotent pause + CDP click + JS fallback
        tab = ChromeVideo.__new__(ChromeVideo)
        tab.call = Mock()
        tab._cdp_click_point = Mock()
        tab._wake_player_controls = Mock()
        tab._play_pause_button_state = Mock(return_value={"paused": True, "point": {"x": 10, "y": 20}})
        self.assertTrue(tab.command("pause", None, False))
        tab._cdp_click_point.assert_not_called()

        tab._play_pause_button_state = Mock(side_effect=[
            {"paused": False, "point": {"x": 10, "y": 20}},
            {"paused": False, "point": {"x": 10, "y": 20}},
            {"paused": True, "point": {"x": 10, "y": 20}},
        ])
        with patch("time.sleep"):
            self.assertTrue(tab.command("pause", None, False))
        tab._cdp_click_point.assert_called_once_with(10, 20)

        # Fallback to JS if state didn't flip
        tab._cdp_click_point.reset_mock()
        tab._play_pause_button_state = Mock(return_value={"paused": False, "point": {"x": 10, "y": 20}})
        tab.evaluate = Mock(return_value=True)
        with patch("time.sleep"):
            self.assertTrue(tab.command("pause", None, False))
        tab.evaluate.assert_called_once()

    def test_p2_shared_catalog_preempt_toctou_and_mtime_invalidation(self):
        import tempfile
        import threading
        import time
        from unittest.mock import patch
        from chrome_catalog import CancelledByPlayback, Catalog

        storage = Path(tempfile.mkdtemp(prefix="cat-shared-"))
        prof = Path(tempfile.mkdtemp(prefix="cat-prof-"))
        (prof / "Local State").write_text("{}", encoding="utf-8")

        # 1) mtime invalidation across two Catalog instances sharing /catalogue
        cat_a = Catalog("chrome", prof, storage=storage)
        cat_b = Catalog("chrome", prof, storage=storage)
        item1 = {"id": 99, "title": "Shared A", "type": "movie", "capture_card": True, "voices_state": "ready", "videos": [{"number": 1}]}
        cat_a.save((99, False, 0), item1)
        res_b = cat_b.cached((99, False, 0))
        self.assertIsNotNone(res_b)
        self.assertEqual(res_b[1][0]["item"]["title"], "Shared A")
        time.sleep(0.02)
        item2 = {**item1, "title": "Shared B Updated"}
        cat_a.save((99, False, 0), item2)
        res_b2 = cat_b.cached((99, False, 0))
        self.assertEqual(res_b2[1][0]["item"]["title"], "Shared B Updated")

        # 2) TOCTOU: playback_busy -> returns disk cache 200 on hit, 409 slot_busy_playback on miss
        busy_flag = [True]
        cat_busy = Catalog("chrome", prof, storage=storage, playback_busy_fn=lambda: busy_flag[0])
        hit_body, hit_code = cat_busy.read(99, False, "Shared", 0)
        self.assertEqual(hit_code, 200)
        self.assertEqual(hit_body["item"]["title"], "Shared B Updated")
        miss_body, miss_code = cat_busy.read(12345, False, "Missing", 0)
        self.assertEqual(miss_code, 409)
        self.assertEqual(miss_body["error"], "slot_busy_playback")
        disc_body, disc_code = cat_busy.discover(555, False, "Missing", 2024)
        self.assertEqual(disc_code, 409)
        self.assertEqual(disc_body["error"], "slot_busy_playback")

        # 3) Preempt cancels active browser_page without writing negative cache and frees _browser_idle
        cat_pre = Catalog("chrome", prof, storage=storage)
        fake_browser = Mock()
        fake_browser.poll.return_value = None
        fake_tab = Mock()
        fake_tab.call.return_value = {}
        entered = threading.Event()
        exited = threading.Event()

        def run_job():
            try:
                with patch("chrome_catalog.acquire_profile_lock", return_value=None), \
                     patch("chrome_catalog.prepare_profile_for_launch"), \
                     patch("chrome_catalog.start_ephemeral_xvfb", return_value=(Mock(), ":77")), \
                     patch("chrome_catalog.stop_ephemeral_xvfb"), \
                     patch("chrome_catalog.terminate_chrome_process"), \
                     patch("chrome_catalog.subprocess.Popen", return_value=fake_browser), \
                     patch("chrome_catalog.ChromeVideo", return_value=fake_tab):
                    with cat_pre.browser_page("https://kino.watch/") as (_, _, wait_for):
                        entered.set()
                        wait_for(lambda: False, 5.0)
            except CancelledByPlayback:
                exited.set()

        t = threading.Thread(target=run_job, daemon=True)
        t.start()
        self.assertTrue(entered.wait(2.0))
        self.assertTrue(cat_pre.preempt(5.0))
        self.assertTrue(exited.wait(2.0))
        self.assertEqual(cat_pre.cache, {})
        cat_pre.release_preempt()

        # 4) CancelledByPlayback in refresh_match records 409 slot_busy_playback (NOT 200 not_found) for poll=True
        cat_race = Catalog("chrome", prof, storage=storage)
        with patch.object(cat_race, "find_match", side_effect=CancelledByPlayback("preempted")):
            cat_race.refresh_match(("discover", 777, False, "Race", 2024), False, "Race", 2024)
        poll_body, poll_code = cat_race.discover(777, False, "Race", 2024, poll=True)
        self.assertEqual(poll_code, 409)
        self.assertEqual(poll_body["error"], "slot_busy_playback")

        # 5) preempt(0.05) timeout -> False does not leave _preempt_event stuck
        cat_timeout = Catalog("chrome", prof, storage=storage)
        cat_timeout._browser_idle.clear()
        self.assertFalse(cat_timeout.preempt(0.05))
        self.assertFalse(cat_timeout._preempt_event.is_set())
        self.assertEqual(cat_timeout._preempt_count, 0)

    def test_catalog_dom_quality_and_audio_tab_parsing(self):
        import time
        from chrome_catalog import Catalog
        self.assertEqual(Catalog._parse_max_height("Качество 480p, 720p, 1080p, 4K"), 2160)
        self.assertEqual(Catalog._parse_max_height("480p, 720p, 1080p"), 1080)
        self.assertIsNone(Catalog._parse_max_height(""))

        voices = Catalog._parse_dom_voices([
            "1. Русский. Дубляж. Rezka 18+. AAC",
            "Английский. Оригинал. AAC",
            "Украинский. Дубляж. AAC",
        ])
        self.assertEqual(voices[0], {"id": 1, "name": "Русский. Дубляж. Rezka 18+. AAC", "lang": "ru"})
        self.assertEqual(voices[1], {"id": 2, "name": "Английский. Оригинал. AAC", "lang": "en"})
        self.assertEqual(voices[2], {"id": 3, "name": "Украинский. Дубляж. AAC", "lang": "uk"})

        responses = [
            {
                "path": "/item/view/99268/s1e1",
                "title": "Сёгун",
                "links": [["/item/view/99268/s1e1", "Эпизод 1 S01E01"]],
            },
            "Качество\n480p, 720p, 1080p, 4K",
            True,
            ["Русский. Авторский. Ю. Сербин. AAC", "Английский. Оригинал. AAC"],
        ]
        tab = Mock()
        tab.evaluate = Mock(side_effect=responses)
        view = Catalog.page(tab, 99268, 1, time.monotonic() + 10)
        self.assertEqual(view["max_height"], 2160)
        self.assertEqual(len(view["voices"]), 2)
        self.assertEqual(view["voices"][0]["lang"], "ru")

    def test_catalog_play_over_dom_priority(self):
        import tempfile
        from chrome_catalog import Catalog
        with tempfile.TemporaryDirectory(prefix="cat_prio_") as tmp:
            storage = Path(tmp)
            prof = storage / "prof"
            prof.mkdir()
            cat = Catalog("chrome", prof, storage=storage)
            key = (99268, True, 0)
            play_payload = cat.validate({
                "id": 99268,
                "title": "Сёгун",
                "max_height": 1080,
                "quality_source": "play",
                "voices": [{"id": 1, "name": "Play Voice", "lang": "ru"}],
                "voices_source": "play",
                "voices_state": "ready",
                "seasons": [{"number": 1, "episodes": [{"number": 1, "title": "Ep 1"}]}],
            }, *key)
            cat.save(key, play_payload)

            dom_payload = cat.validate({
                "id": 99268,
                "title": "Сёгун",
                "max_height": 2160,
                "quality_source": "dom",
                "voices": [{"id": 1, "name": "DOM Voice", "lang": "ru"}],
                "voices_source": "dom",
                "voices_state": "ready",
                "seasons": [{"number": 1, "episodes": [{"number": 1, "title": "Ep 1"}]}],
            }, *key)
            cat.save(key, dom_payload)

            _, (loaded, status) = cat.load(key)
            self.assertEqual(status, 200)
            self.assertEqual(loaded["item"]["max_height"], 1080)
            self.assertEqual(loaded["item"]["quality_source"], "play")
            self.assertEqual(loaded["item"]["voices"][0]["name"], "Play Voice")
            self.assertEqual(loaded["item"]["voices_source"], "play")

    def test_catalog_cache_voices_persists_to_disk(self):
        import tempfile
        from chrome_catalog import Catalog
        with tempfile.TemporaryDirectory(prefix="cat_disk_") as tmp:
            storage = Path(tmp)
            prof = storage / "prof"
            prof.mkdir()
            cat = Catalog("chrome", prof, storage=storage)
            key = (99268, True, 0)
            dom_payload = cat.validate({
                "id": 99268,
                "title": "Сёгун",
                "max_height": 2160,
                "quality_source": "dom",
                "voices_state": "pending_playback",
                "seasons": [{"number": 1, "episodes": [{"number": 1, "title": "Ep 1"}]}],
            }, *key)
            cat.save(key, dom_payload)

            cat.cache_voices(99268, True, [{"id": 2, "name": "Real Playback Voice", "lang": "ru"}], max_height=1080)
            cat2 = Catalog("chrome", prof, storage=storage)
            _, (loaded, status) = cat2.load(key)
            self.assertEqual(status, 200)
            self.assertEqual(loaded["item"]["voices_source"], "play")
            self.assertEqual(loaded["item"]["voices_state"], "ready")
            self.assertEqual(loaded["item"]["voices"][0]["name"], "Real Playback Voice")
            self.assertEqual(loaded["item"]["max_height"], 1080)
            self.assertEqual(loaded["item"]["quality_source"], "play")

    def test_catalog_refresh_preempt_409_drains_active(self):
        import tempfile
        from chrome_catalog import Catalog, CancelledByPlayback
        with tempfile.TemporaryDirectory(prefix="cat_409_") as tmp:
            storage = Path(tmp)
            prof = storage / "prof"
            prof.mkdir()
            cat = Catalog("chrome", prof, storage=storage)
            key = (99268, True, 0)
            cat.active = key
            with patch.object(cat, "scan", side_effect=CancelledByPlayback("preempted")):
                cat.refresh(key)
            self.assertIsNone(cat.active)
            self.assertNotIn(key, cat.cache)

    def test_catalog_warm_browser_reused_preempt_and_error(self):
        import tempfile
        import chrome_catalog
        from chrome_catalog import Catalog
        with tempfile.TemporaryDirectory(prefix="cat_warm_") as tmp:
            prof = Path(tmp) / "prof"
            prof.mkdir()
            (prof / "Local State").write_text("{}")
            cat = Catalog("chrome", prof, storage=Path(tmp) / "store")

            fake_browser = Mock()
            fake_browser.poll.return_value = None
            fake_tab = Mock()
            fake_tab.call.return_value = {}

            with patch.object(chrome_catalog, "WARM_IDLE_SECONDS", 30), \
                 patch("chrome_catalog.acquire_profile_lock", return_value=None) as lock_mock, \
                 patch("chrome_catalog.prepare_profile_for_launch"), \
                 patch("chrome_catalog.start_ephemeral_xvfb", return_value=(Mock(), ":78")), \
                 patch("chrome_catalog.stop_ephemeral_xvfb") as stop_xvfb, \
                 patch("chrome_catalog.terminate_chrome_process") as term_chrome, \
                 patch("chrome_catalog.subprocess.Popen", return_value=fake_browser) as popen_mock, \
                 patch("chrome_catalog.ChromeVideo", return_value=fake_tab):
                with cat.browser_page("https://kino.watch/item/view/1/s0e1"):
                    pass
                self.assertEqual(popen_mock.call_count, 1)
                self.assertEqual(term_chrome.call_count, 0)
                fake_tab.call.assert_any_call("Page.navigate", url="about:blank")

                with cat.browser_page("https://kino.watch/item/view/2/s0e1"):
                    pass
                self.assertEqual(popen_mock.call_count, 1)
                self.assertEqual(lock_mock.call_count, 1)

                self.assertTrue(cat.preempt(2.0))
                self.assertEqual(term_chrome.call_count, 1)
                self.assertEqual(stop_xvfb.call_count, 1)
                cat.release_preempt()

                with self.assertRaises(RuntimeError):
                    with cat.browser_page("https://kino.watch/item/view/3/s0e1"):
                        raise RuntimeError("boom")
                self.assertEqual(term_chrome.call_count, 2)
                self.assertIsNone(cat._warm)

    def test_warm_playback_atomic_pop_park_and_preempt(self):
        import tempfile
        import capture
        import chrome_catalog
        import warm_pool
        from chrome_catalog import Catalog
        with tempfile.TemporaryDirectory(prefix="warm_pb_") as tmp:
            p = capture.CapturePool()
            p.warm_pool.idle_seconds = 60
            fake_browser = Mock()
            fake_browser.poll.return_value = None
            fake_weston = Mock()
            fake_weston.poll.return_value = None
            fake_tab = Mock()
            rt = Path(tmp) / "rt1"
            rt.mkdir()

            with patch.object(warm_pool, "terminate_chrome_process") as term_mock:
                entry = {
                    "browser": fake_browser,
                    "processes": [fake_weston, fake_browser],
                    "fd": None,
                    "tab": fake_tab,
                    "runtime_dir": rt,
                    "output": "2160p",
                    "use_weston": True,
                    "profile": Path(tmp),
                }
                self.assertTrue(p.park_warm_playback(entry))
                # Second park rejected while occupied
                self.assertFalse(p.park_warm_playback(entry))
                # Atomic pop returns entry once; second pop gets None
                got = p.pop_warm_playback("2160p", True)
                self.assertIs(got, entry)
                self.assertIsNone(p.pop_warm_playback("2160p", True))

                # Re-park and test mismatch output -> destroys warm
                self.assertTrue(p.park_warm_playback(entry))
                self.assertIsNone(p.pop_warm_playback("1080p", True))
                self.assertEqual(term_mock.call_count, 2)

                # Re-park and test Catalog before_lock preempts warm playback
                rt2 = Path(tmp) / "rt2"
                rt2.mkdir()
                entry2 = dict(entry, runtime_dir=rt2)
                self.assertTrue(p.park_warm_playback(entry2))
                prof = Path(tmp) / "prof"
                prof.mkdir()
                (prof / "Local State").write_text("{}")
                cat = Catalog("chrome", prof, storage=Path(tmp) / "st")
                cat.set_before_lock(p.close_warm_playback)
                with patch.object(chrome_catalog, "WARM_IDLE_SECONDS", 0), \
                     patch("chrome_catalog.acquire_profile_lock", return_value=None), \
                     patch("chrome_catalog.prepare_profile_for_launch"), \
                     patch("chrome_catalog.start_ephemeral_xvfb", return_value=(Mock(), ":79")), \
                     patch("chrome_catalog.stop_ephemeral_xvfb"), \
                     patch("chrome_catalog.terminate_chrome_process"), \
                     patch("chrome_catalog.subprocess.Popen", return_value=fake_browser), \
                     patch("chrome_catalog.ChromeVideo", return_value=fake_tab):
                    fake_tab.call.return_value = {}
                    with cat.browser_page("https://kino.watch/"):
                        pass
                self.assertEqual(term_mock.call_count, 3)
                self.assertIsNone(p.warm_pool._entry)

    def test_shared_warm_browser_races_and_handoff(self):
        import threading
        import tempfile
        import warm_pool
        import chrome_catalog
        from chrome_catalog import Catalog, CancelledByPlayback
        from warm_pool import SharedWarmBrowser

        with tempfile.TemporaryDirectory(prefix="shared_warm_") as tmp:
            pool = SharedWarmBrowser(idle_seconds=300)
            fake_browser = Mock()
            fake_browser.poll.return_value = None
            fake_tab = Mock()
            fake_tab.call.return_value = {}
            fake_tab.is_on_home.return_value = True
            fake_tab.navigate_home.return_value = True

            # 1. destroy_entry runs terminate_chrome_process OUTSIDE _lock
            lock_states = []
            with patch.object(warm_pool, "terminate_chrome_process",
                              side_effect=lambda *a, **kw: lock_states.append(pool._lock.locked())):
                pool.begin_session()
                entry = {"browser": fake_browser, "processes": [fake_browser], "fd": None,
                         "tab": fake_tab, "runtime_dir": None, "profile": Path(tmp)}
                # park during active session -> rejected & destroyed
                self.assertFalse(pool.park(entry))
                pool.end_session()
                self.assertEqual(lock_states, [False])

                # park during closing -> rejected & destroyed
                pool.shutdown()
                self.assertFalse(pool.park(entry))
                self.assertEqual(lock_states, [False, False])

            # 2. acquire with preempt_event during _warming returns None without cancelling warm
            pool2 = SharedWarmBrowser(idle_seconds=300)
            warm_started = threading.Event()
            warm_release = threading.Event()
            preempt_ev = threading.Event()
            preempt_ev.set()

            def slow_launch(cancel_ev):
                warm_started.set()
                warm_release.wait(2.0)
                return {"browser": fake_browser, "processes": [fake_browser], "fd": None,
                        "tab": fake_tab, "runtime_dir": None, "profile": Path(tmp)}

            with patch.object(warm_pool, "terminate_chrome_process"):
                res = pool2.trigger_warm(slow_launch, lambda: False)
                self.assertEqual(res["status"], "warming")
                self.assertTrue(warm_started.wait(1.0))
                self.assertIsNone(pool2.acquire(wait_warming_s=0.1, preempt_event=preempt_ev))
                self.assertFalse(pool2._warm_cancel.is_set())
                warm_release.set()
                pool2.close(cancel_warming=True)

            # 3. Catalog CancelledByPlayback handoff parks entry in SharedWarmBrowser instead of destroying
            pool3 = SharedWarmBrowser(idle_seconds=300)
            prof = Path(tmp) / "prof3"
            prof.mkdir()
            (prof / "Local State").write_text("{}")
            cat = Catalog("chrome", prof, storage=Path(tmp) / "st3")
            cat.set_warm_pool(pool3, capture_size="1920x1200", use_weston=True, skip_pulse=True)
            entry3 = {"browser": fake_browser, "processes": [fake_browser], "fd": None,
                      "tab": fake_tab, "runtime_dir": None, "capture_size": "1920x1200",
                      "use_weston": True, "profile": prof, "at_home": True}
            self.assertTrue(pool3.park(entry3))
            with patch.object(warm_pool, "terminate_chrome_process") as term_mock:
                with self.assertRaises(CancelledByPlayback):
                    with cat.browser_page("https://kino.watch/"):
                        cat._preempt_event.set()
                        raise CancelledByPlayback("preempted")
                self.assertEqual(term_mock.call_count, 0)
                handoff = pool3.acquire()
                self.assertIs(handoff, entry3)
                self.assertFalse(handoff["at_home"])
                pool3.destroy_entry(handoff)

    def test_is_on_home_and_prepare_for_reuse(self):
        from chrome_capture import ChromeVideo, LoginRequired

        tab = ChromeVideo.__new__(ChromeVideo)
        tab.segment_inbox = Mock()
        tab.playlist_inbox = Mock()
        tab.seek_anchor_urls = {"a"}
        tab.observed_playlists = {"u": "p"}
        tab.observed_redirects = {"a": "b"}
        tab.playlist_document = {"a": (1, "/")}
        tab.observed_segments = [("s", 1, b"x")]
        tab.observed_segment_bytes = 1
        tab.failed_playlist_urls = {"f"}
        tab.last_master_miss_reason = "x"
        tab.catalogue_network = True
        tab.catalogue_retry_at = 999
        tab.cdp_error_counts = {"e": 1}
        tab.prepare_for_reuse()
        self.assertIsNone(tab.segment_inbox)
        self.assertIsNone(tab.playlist_inbox)
        self.assertFalse(tab.catalogue_network)
        self.assertEqual(tab.catalogue_retry_at, 0)

        tab.check_catalogue_rate_limit = Mock()
        tab.evaluate = Mock(return_value="login")
        with self.assertRaises(LoginRequired):
            tab.is_on_home()
        tab.evaluate = Mock(return_value="")
        self.assertFalse(tab.is_on_home())
        tab.evaluate = Mock(return_value="home")
        self.assertTrue(tab.is_on_home())

    def test_streaming_inbox_three_tier_eviction(self):
        from tempfile import TemporaryFile
        from local_hls import SegmentTransfer, StreamingSegmentInbox

        inbox = StreamingSegmentInbox(max_segments=16, buffer_unselected=True, max_body_bytes=10 * 1024 * 1024, storage_limit=6 * 1024 * 1024)
        try:
            inbox.expect({"https://cdn/v1.ts", "https://cdn/a1.ts"}, audio_urls={"https://cdn/a1.ts"})
            # Add incomplete transfer (must NEVER be evicted), small audio in expected, and non-expected video
            inc = SegmentTransfer(TemporaryFile(), 1024, size=0, url="https://cdn/v_inc.ts")
            a1 = SegmentTransfer(TemporaryFile(), 100 * 1024, size=100 * 1024, prefix=b"a", finished={"ok": True}, url="https://cdn/a1.ts")
            v_old = SegmentTransfer(TemporaryFile(), 3 * 1024 * 1024, size=3 * 1024 * 1024, prefix=b"v", finished={"ok": True}, url="https://cdn/v_old.ts")
            v1 = SegmentTransfer(TemporaryFile(), 3 * 1024 * 1024, size=3 * 1024 * 1024, prefix=b"v", finished={"ok": True}, url="https://cdn/v1.ts")
            inbox.transfers["inc"] = inc
            inbox.transfers["a1"] = a1
            inbox.transfers["v_old"] = v_old
            inbox.transfers["v1"] = v1
            inbox.stored_bytes = a1.size + v_old.size + v1.size

            # Appending 2 MB triggers Tier 1 eviction of v_old (not in expected), keeping a1 and inc
            v2 = SegmentTransfer(TemporaryFile(), 2 * 1024 * 1024, url="https://cdn/v2.ts")
            inbox.transfers["v2"] = v2
            inbox.append(v2, b"x" * (2 * 1024 * 1024), prefix=False)
            self.assertNotIn("v_old", inbox.transfers)
            self.assertIn("a1", inbox.transfers)
            self.assertIn("inc", inbox.transfers)

            # Appending another 2 MB triggers Tier 2 eviction of v1 (large video), STILL protecting a1 (audio) and inc
            v3 = SegmentTransfer(TemporaryFile(), 2 * 1024 * 1024, url="https://cdn/v3.ts")
            inbox.transfers["v3"] = v3
            inbox.append(v3, b"y" * (2 * 1024 * 1024), prefix=False)
            self.assertNotIn("v1", inbox.transfers)
            self.assertIn("a1", inbox.transfers)
            self.assertIn("inc", inbox.transfers)
        finally:
            inbox.reset()

    def test_observed_window_startup_gate_and_missing_prefix(self):
        import tempfile
        from local_hls import ObservedHlsWindow, Renditions, RollingHls, Segment

        with tempfile.TemporaryDirectory(prefix="obs_gate_") as tmp:
            pub = RollingHls(Path(tmp), (3840, 2160), target_duration=10, bandwidth=20000000, max_segments=8)
            rend = Renditions(video="https://cdn/v.m3u8", audio="https://cdn/a.m3u8", bandwidth=20000000)
            win = ObservedHlsWindow(pub, rend, minimum_overlap=2, initial_min_segments=2, initial_min_ahead=12.0)
            win.requested_position = 650.0
            v_segs = [Segment(64 + i, 10.0, f"https://cdn/v{64+i}.ts") for i in range(4)]
            a_segs = [Segment(65 + i, 10.0, f"https://cdn/a{65+i}.ts") for i in range(4)]
            v_text = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:64\n" + "".join(
                f"#EXTINF:10.0,\nhttps://cdn/v{64+i}.ts\n" for i in range(4)
            ) + "#EXT-X-ENDLIST\n"
            a_text = "#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:65\n" + "".join(
                f"#EXTINF:10.0,\nhttps://cdn/a{65+i}.ts\n" for i in range(4)
            ) + "#EXT-X-ENDLIST\n"
            # Build timelines with duration = 700s (so 650 is not near end)
            # Fake VodTimeline by patching position_of/duration or using full 70-segment playlist? Easier: use seq 0..3 with pos 0s!
            v_segs = [Segment(i, 10.0, f"https://cdn/v{i}.ts") for i in range(4)]
            a_segs = [Segment(i, 10.0, f"https://cdn/a{i}.ts") for i in range(4)]
            v_text = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:0\n" + "".join(
                f"#EXTINF:10.0,\nhttps://cdn/v{i}.ts\n" for i in range(4)
            ) + "#EXT-X-ENDLIST\n"
            a_text = "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:0\n" + "".join(
                f"#EXTINF:10.0,\nhttps://cdn/a{i}.ts\n" for i in range(4)
            ) + "#EXT-X-ENDLIST\n"
            tls = win.timelines("https://cdn/v.m3u8", v_text, "https://cdn/a.m3u8", a_text, 40.0)
            win.requested_position = 0.0

            ts_pkt = (b"G" + b"\x00" * 187) * 2
            # Audio segment 1 is missing (only audio 0, 2, 3 arrived) -> must NOT publish!
            def collect_with_hole(_v, _a):
                payloads = {s.url: ts_pkt for s in v_segs}
                for idx in (0, 2, 3):
                    payloads[a_segs[idx].url] = ts_pkt
                ts = {s.url: s.sequence * 10.0 for s in v_segs}
                for idx in (0, 2, 3):
                    ts[a_segs[idx].url] = idx * 10.0
                return payloads, ts, set()

            interval, _ = win.update(rend, v_segs, a_segs, collect_with_hole, timelines=tls)
            self.assertIsNone(interval)
            self.assertEqual(win.missing_prefix_target(), ("audio", 1, 10.0))
            self.assertFalse(win.follow_startup_position(10.0))

            # Once audio 1 arrives -> publishes with >=2 segments and >=12s ahead
            def collect_complete(_v, _a):
                payloads = {s.url: ts_pkt for s in (*v_segs, *a_segs)}
                ts = {s.url: s.sequence * 10.0 for s in (*v_segs, *a_segs)}
                return payloads, ts, set()

            interval, _ = win.update(rend, v_segs, a_segs, collect_complete, timelines=tls)
            self.assertIsNotNone(interval)
            self.assertIsNone(win.missing_prefix_target())

    def test_live_stall_seek_escalation_and_active_isolation(self):
        import capture
        from local_hls import HlsRecoverable, RollingHls, Segment, VodTimeline

        cap = capture.Capture.__new__(capture.Capture)
        cap.control_lock = __import__("threading").Lock()
        cap.command = None
        cap.held = False
        cap.source_size = None
        cap.native_hls_reason = None
        cap.native_hls_metrics = None
        cap.hls_min_target_duration = 1
        cap.native_start_drift_at = None
        cap.native_start_quality_retry = False
        cap.native_episode_audio_retry = None
        cap.native_previous = None
        cap.native_pending_since = {}
        cap.native_pending_retry = set()
        cap.live_stall_state = {}
        cap.unexpected_pause_state = {}
        cap.start_wall = 100.0
        cap.last_window_advance_at = 100.0
        cap.touched = 100.0

        pub = Mock(spec=RollingHls)
        pub.generation = 0
        pub.finished = False
        pub.target_duration = 10
        pub.published = {"video": (0, 3), "audio": (0, 1)}  # audio stalled at 1 while video at 3!
        cap.native_hls = pub

        win = Mock()
        win.publisher = pub
        win.interval = (0.0, 20.0)
        v_tl = Mock(spec=VodTimeline)
        v_tl.segments = [Segment(i, 10.0, f"v{i}") for i in range(6)]
        v_tl.position_of.side_effect = lambda s: s * 10.0
        a_tl = Mock(spec=VodTimeline)
        a_tl.segments = [Segment(i, 10.0, f"a{i}") for i in range(6)]
        a_tl.position_of.side_effect = lambda s: s * 10.0
        win.vod_timelines = (None, (v_tl, a_tl))
        cap.native_window = win
        cap.native_master = "https://cdn/m.m3u8"

        cap.web = Mock()
        cap.web.sample.return_value = {"ready": True, "paused": False, "ended": False, "position": 20.0}
        cap.update_native_hls = Mock(return_value=(None, set()))

        fake_now = [115.0]  # 15s >= staleness_limit (14s), even if touched == 114.9!
        cap.touched = 114.9
        with patch.object(capture.time, "monotonic", side_effect=lambda: fake_now[0]):
            cap.poll_native_hls(0, 0.0)
            cap.web.flush_hls_and_seek.assert_called_once_with(20.0, track="audio", playing=True)

            fake_now[0] = 123.5  # +8.5s -> L2
            cap.poll_native_hls(0, 0.0)
            self.assertEqual(cap.web.flush_hls_and_seek.call_count, 2)
            self.assertEqual(cap.web.flush_hls_and_seek.call_args.args[0], 19.0)

            fake_now[0] = 134.0  # +10.5s -> L3 HlsRecoverable
            with self.assertRaises(HlsRecoverable):
                cap.poll_native_hls(0, 0.0)

            # user_paused (both pause and seek with playing=False) resets state and does not tick or auto-resume
            cap.command = {"action": "seek", "sequence": 1, "playing": False}
            cap.web.sample.return_value = {"ready": True, "paused": True, "ended": False, "position": 20.0}
            cap.poll_native_hls(0, 0.0)
            self.assertNotIn(0, cap.live_stall_state)
            cap.web.command.assert_not_called()

    def test_mapped_episode_validation_and_404_fast_fail(self):
        import capture
        from chrome_capture import ChromeVideo, EpisodeNotFound

        self.assertTrue(capture.valid_mapped_episode("s2e8"))
        self.assertTrue(capture.valid_mapped_episode("s400e5000"))
        self.assertFalse(capture.valid_mapped_episode("s0e1"))
        self.assertFalse(capture.valid_mapped_episode("s401e1"))
        self.assertFalse(capture.valid_mapped_episode("s1e5001"))
        self.assertFalse(capture.valid_mapped_episode("bad"))

        tab = ChromeVideo.__new__(ChromeVideo)
        tab.evaluate = Mock(return_value="__404__")
        with self.assertRaises(EpisodeNotFound):
            tab.on_episode_page("/item/view/1/s2e8")

    def test_enter_search_pause_range_and_interactive(self):
        import chrome_capture
        from chrome_capture import ChromeVideo
        tab = ChromeVideo.__new__(ChromeVideo)
        tab.evaluate = Mock(return_value="search")
        tab.call = Mock(return_value={})
        sleeps = []
        with patch.object(chrome_capture.time, "sleep", side_effect=lambda s: sleeps.append(s)):
            tab.enter_search("Hi", lambda fn, t: fn())
        self.assertGreaterEqual(len(sleeps), 3)
        self.assertTrue(2.0 <= sleeps[0] <= 4.0, f"expected 2..4s pause, got {sleeps[0]}")
        self.assertTrue(0.03 <= sleeps[1] <= 0.08, f"expected 0.03..0.08s typing, got {sleeps[1]}")
        eval_js = tab.evaluate.call_args[0][0]
        self.assertIn("document.readyState === 'loading'", eval_js)


if __name__ == "__main__":
    unittest.main()
