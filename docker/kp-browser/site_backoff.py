"""Shared 429 / Retry-After backoff state for KinoPub worker components (K-H1)."""
from email.utils import parsedate_to_datetime
import math
import random
import re
import threading
import time
from urllib.parse import urlsplit


MIN_BACKOFF_S = 30.0
MAX_BACKOFF_S = 3600.0
DEFAULT_BACKOFF_S = 60.0
MAX_JITTER_FRAC = 0.15


def is_kinopub_url(url: str) -> bool:
    if not url:
        return False
    parts = urlsplit(url)
    host = (parts.hostname or "").lower()
    return parts.scheme == "https" and (host == "kino.watch" or host.endswith(".kino.watch"))


def parse_retry_after(raw, now_wall: float | None = None, jitter_frac: float | None = None) -> float:
    """Parse HTTP Retry-After (delta-seconds or HTTP-date), clamp to [30, 3600]s, and add 0..15% jitter."""
    text = "" if raw is None else str(raw).strip()
    seconds = DEFAULT_BACKOFF_S
    if text:
        if re.fullmatch(r"[0-9]{1,10}(?:\.[0-9]+)?", text):
            try:
                seconds = float(text)
            except ValueError:
                seconds = DEFAULT_BACKOFF_S
        else:
            try:
                dt = parsedate_to_datetime(text)
                wall = time.time() if now_wall is None else now_wall
                seconds = dt.timestamp() - wall
            except (ValueError, TypeError, OverflowError, OSError):
                seconds = DEFAULT_BACKOFF_S
    clamped = max(MIN_BACKOFF_S, min(MAX_BACKOFF_S, seconds))
    jitter = random.uniform(0.0, MAX_JITTER_FRAC) if jitter_frac is None else max(0.0, min(MAX_JITTER_FRAC, float(jitter_frac)))
    return clamped * (1.0 + jitter)


class SiteRateLimited(RuntimeError):
    """Raised when KinoPub backoff is active."""

    def __init__(self, retry_after: float):
        self.retry_after = max(1.0, float(retry_after))
        super().__init__(f"rate limited for {math.ceil(self.retry_after)}s")


class SiteBackoff:
    """Thread-safe shared 429 / Retry-After backoff tracker."""

    def __init__(self):
        self._lock = threading.Lock()
        self._until = 0.0

    def observe(self, status: int | None, headers: dict | None = None, *,
                now: float | None = None, now_wall: float | None = None, jitter_frac: float | None = None) -> float:
        if status != 429:
            return 0.0
        raw = ""
        if headers:
            raw = next((str(v).strip() for k, v in headers.items() if str(k).lower() == "retry-after"), "")
        delay = parse_retry_after(raw, now_wall=now_wall, jitter_frac=jitter_frac)
        t = time.monotonic() if now is None else now
        with self._lock:
            self._until = max(self._until, t + delay)
            return max(0.0, self._until - t)

    def set_until(self, delay_seconds: float, *, now: float | None = None) -> float:
        t = time.monotonic() if now is None else now
        clamped = max(MIN_BACKOFF_S, min(MAX_BACKOFF_S * (1.0 + MAX_JITTER_FRAC), float(delay_seconds)))
        with self._lock:
            self._until = max(self._until, t + clamped)
            return max(0.0, self._until - t)

    def remaining(self, *, now: float | None = None) -> float:
        t = time.monotonic() if now is None else now
        with self._lock:
            return max(0.0, self._until - t)

    def check(self, *, now: float | None = None) -> None:
        rem = self.remaining(now=now)
        if rem > 0:
            raise SiteRateLimited(rem)

    def retry_after_header(self, *, now: float | None = None) -> dict[str, str]:
        rem = self.remaining(now=now)
        if rem <= 0:
            return {}
        return {"Retry-After": str(max(1, math.ceil(rem)))}

    def reset(self) -> None:
        with self._lock:
            self._until = 0.0


SITE_BACKOFF = SiteBackoff()
