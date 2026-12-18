import pathlib
import sys
import threading
import time
import types
import unittest

KP_BROWSER_DIR = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(KP_BROWSER_DIR))

# Stub chrome_capture & site_backoff if running outside container without full deps
if "chrome_capture" not in sys.modules:
    cc = types.ModuleType("chrome_capture")
    cc.AUTOMATION_CONTROLLED_FLAG = "--disable-blink-features=AutomationControlled"
    class _LoginRequired(RuntimeError): pass
    class _CatalogueRateLimited(RuntimeError):
        def __init__(self, retry_after=60): self.retry_after = retry_after
    cc.LoginRequired = _LoginRequired
    cc.CatalogueRateLimited = _CatalogueRateLimited
    cc.ChromeVideo = object
    cc.acquire_profile_lock = lambda *a, **kw: None
    cc.prepare_profile_for_launch = lambda *a, **kw: None
    cc.start_ephemeral_xvfb = lambda *a, **kw: (None, ":99")
    cc.stop_ephemeral_xvfb = lambda *a, **kw: None
    cc.terminate_chrome_process = lambda *a, **kw: None
    sys.modules["chrome_capture"] = cc

import chrome_catalog as mod


class _FakeTab:
    def __init__(self, responses, rate_limit_on=None):
        self.responses = list(responses)
        self.rate_limit_on = rate_limit_on
        self.calls = []

    def call(self, method, **kwargs):
        self.calls.append((method, kwargs))
        idx = len(self.calls) - 1
        val = self.responses[idx] if idx < len(self.responses) else self.responses[-1]
        if isinstance(val, BaseException):
            raise val
        return val

    def check_catalogue_rate_limit(self):
        if self.rate_limit_on is not None and len(self.calls) >= self.rate_limit_on:
            raise mod.CatalogueRateLimited(60)


class _FakeBrowser:
    def __init__(self, exit_after=None):
        self.exit_after = exit_after
        self.polls = 0

    def poll(self):
        self.polls += 1
        if self.exit_after is not None and self.polls >= self.exit_after:
            return 1
        return None


class _PreemptStub:
    def __init__(self, is_set=False, wait_result=False):
        self._set = is_set
        self._wait_result = wait_result
        self.waited = []

    def is_set(self):
        return self._set

    def wait(self, sec):
        self.waited.append(sec)
        return self._wait_result


class ChromeCatalogRetryTests(unittest.TestCase):
    def _make_catalog(self, preempt=None):
        c = object.__new__(mod.Catalog)
        c._preempt_event = preempt or _PreemptStub()
        return c

    def test_transient_error_retries_once_and_succeeds(self):
        mod.SITE_BACKOFF._until = 0
        c = self._make_catalog()
        tab = _FakeTab([{"errorText": "net::ERR_CONNECTION_RESET"}, {}])
        browser = _FakeBrowser()
        c._navigate_with_retry(tab, browser, "https://kino.watch/item/view/1", time.monotonic() + 90)
        self.assertEqual(len(tab.calls), 2)
        self.assertLessEqual(tab.calls[0][1]["call_timeout"], 45.0)
        self.assertEqual(c._preempt_event.waited, [2.5])

    def test_two_failures_raise_unavailable_without_extra_retry(self):
        mod.SITE_BACKOFF._until = 0
        c = self._make_catalog()
        tab = _FakeTab([{"errorText": "net::ERR_TIMED_OUT"}, {"errorText": "net::ERR_TIMED_OUT"}])
        browser = _FakeBrowser()
        with self.assertRaises(RuntimeError) as ctx:
            c._navigate_with_retry(tab, browser, "https://kino.watch/item/view/1", time.monotonic() + 90)
        self.assertIn("catalogue page unavailable: net::ERR_TIMED_OUT", str(ctx.exception))
        self.assertEqual(len(tab.calls), 2)

    def test_rate_limited_does_not_retry(self):
        mod.SITE_BACKOFF._until = 0
        c = self._make_catalog()
        tab = _FakeTab([{"errorText": "net::ERR_ABORTED"}], rate_limit_on=1)
        browser = _FakeBrowser()
        with self.assertRaises(mod.CatalogueRateLimited):
            c._navigate_with_retry(tab, browser, "https://kino.watch/item/view/1", time.monotonic() + 90)
        self.assertEqual(len(tab.calls), 1)
        self.assertEqual(c._preempt_event.waited, [])

    def test_preempt_during_wait_aborts_without_second_attempt(self):
        mod.SITE_BACKOFF._until = 0
        c = self._make_catalog(preempt=_PreemptStub(is_set=False, wait_result=True))
        tab = _FakeTab([{"errorText": "net::ERR_CONNECTION_RESET"}, {}])
        browser = _FakeBrowser()
        with self.assertRaises(mod.CancelledByPlayback):
            c._navigate_with_retry(tab, browser, "https://kino.watch/item/view/1", time.monotonic() + 90)
        self.assertEqual(len(tab.calls), 1)

    def test_browser_exit_does_not_retry(self):
        mod.SITE_BACKOFF._until = 0
        c = self._make_catalog()
        tab = _FakeTab([{"errorText": "net::ERR_FAILED"}, {}])
        browser = _FakeBrowser(exit_after=2)
        with self.assertRaises(RuntimeError):
            c._navigate_with_retry(tab, browser, "https://kino.watch/item/view/1", time.monotonic() + 90)
        self.assertEqual(len(tab.calls), 1)


if __name__ == "__main__":
    unittest.main()
