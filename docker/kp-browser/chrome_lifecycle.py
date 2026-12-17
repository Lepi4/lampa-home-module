"""Shared Chrome profile locking, orphan cleanup, and process termination helpers."""

import json
import os
import select
import signal
import socket
import stat
import subprocess
import time
from pathlib import Path

try:
    import fcntl
except ImportError:  # pragma: no cover - Windows test host
    fcntl = None

AUTOMATION_CONTROLLED_FLAG = "--disable-blink-features=AutomationControlled"
_SINGLETON_NAMES = ("SingletonSocket", "SingletonCookie", "SingletonLock")


def _unlink_singleton_files(profile):
    for name in _SINGLETON_NAMES:
        (profile / name).unlink(missing_ok=True)


def _proc_cmdline_has_profile(pid, profile_str):
    try:
        raw = Path(f"/proc/{pid}/cmdline").read_bytes()
    except OSError:
        return False
    target = f"--user-data-dir={profile_str}"
    return target in raw.decode("utf-8", errors="replace").split("\x00")


def _kill_pid_safely(pid, term_seconds=3.0):
    try:
        os.kill(pid, signal.SIGTERM)
    except OSError:
        return
    deadline = time.monotonic() + max(0.0, term_seconds)
    while time.monotonic() < deadline:
        try:
            os.kill(pid, 0)
        except OSError:
            return
        time.sleep(0.1)
    try:
        os.kill(pid, signal.SIGKILL)
    except OSError:
        return
    kill_deadline = time.monotonic() + 1.0
    while time.monotonic() < kill_deadline:
        try:
            os.kill(pid, 0)
        except OSError:
            return
        time.sleep(0.05)


def _sweep_profile_processes(profile_str, term_seconds=2.0):
    self_pid = os.getpid()
    pids = []
    try:
        entries = list(Path("/proc").iterdir())
    except OSError:
        return
    for entry in entries:
        if not entry.name.isdigit():
            continue
        pid = int(entry.name)
        if pid == self_pid:
            continue
        if _proc_cmdline_has_profile(pid, profile_str):
            pids.append(pid)
    if not pids:
        return
    for pid in pids:
        try:
            os.kill(pid, signal.SIGTERM)
        except OSError:
            pass
    deadline = time.monotonic() + max(0.0, term_seconds)
    alive = list(pids)
    while alive and time.monotonic() < deadline:
        next_alive = []
        for pid in alive:
            try:
                os.kill(pid, 0)
                next_alive.append(pid)
            except OSError:
                pass
        alive = next_alive
        if alive:
            time.sleep(0.1)
    for pid in alive:
        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass
    if alive:
        kill_deadline = time.monotonic() + 1.0
        while alive and time.monotonic() < kill_deadline:
            next_alive = []
            for pid in alive:
                try:
                    os.kill(pid, 0)
                    next_alive.append(pid)
                except OSError:
                    pass
            alive = next_alive
            if alive:
                time.sleep(0.05)


def acquire_profile_lock(profile, wait_seconds=10.0, cancel=None):
    """Acquire an exclusive flock on .lampa-profile.lock with bounded polling."""
    if fcntl is None:
        raise RuntimeError("fcntl_unavailable")
    profile = Path(profile)
    fd = os.open(profile / ".lampa-profile.lock", os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    deadline = time.monotonic() + max(0.0, wait_seconds)
    try:
        while True:
            try:
                fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                return fd
            except BlockingIOError:
                if (cancel is not None and cancel.is_set()) or time.monotonic() >= deadline:
                    raise
                time.sleep(min(0.1, max(0.01, deadline - time.monotonic())))
    except Exception:
        os.close(fd)
        raise


def _read_singleton_target(lock_path):
    try:
        return os.readlink(lock_path)
    except OSError:
        try:
            return lock_path.read_text(encoding="utf-8", errors="replace").strip()
        except OSError:
            return ""


def _reset_preferences_exit_type(profile):
    prefs = profile / "Default" / "Preferences"
    if not prefs.is_file():
        return
    tmp = None
    try:
        st_mode = prefs.stat().st_mode
        data = json.loads(prefs.read_text(encoding="utf-8"))
        if not isinstance(data, dict):
            return
        prof = data.get("profile")
        if prof is None:
            prof = {}
            data["profile"] = prof
        if not isinstance(prof, dict):
            return
        if prof.get("exit_type") == "Normal" and prof.get("exited_cleanly") is True:
            return
        prof["exit_type"] = "Normal"
        prof["exited_cleanly"] = True
        tmp = prefs.with_name(f".Preferences.tmp.{os.getpid()}")
        tmp.write_text(json.dumps(data, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
        os.chmod(tmp, stat.S_IMODE(st_mode))
        os.replace(tmp, prefs)
        tmp = None
    except Exception as exc:
        print("Chrome preferences reset:", type(exc).__name__, flush=True)
    finally:
        if tmp is not None:
            tmp.unlink(missing_ok=True)


def prepare_profile_for_launch(profile):
    """Clean stale DevTools/Singleton locks, kill live profile orphans, and reset exit_type.

    Must be called while holding the exclusive profile lock.
    """
    profile = Path(profile)
    (profile / "DevToolsActivePort").unlink(missing_ok=True)
    singleton_lock = profile / "SingletonLock"
    target = _read_singleton_target(singleton_lock)
    if target and "-" in target:
        host, pid_str = target.rsplit("-", 1)
        if host == socket.gethostname() and pid_str.isdigit():
            pid = int(pid_str)
            if pid != os.getpid() and _proc_cmdline_has_profile(pid, str(profile)):
                _kill_pid_safely(pid, term_seconds=3.0)
    _unlink_singleton_files(profile)
    _reset_preferences_exit_type(profile)


def _wait_pgid_gone(pgid, timeout_seconds=2.0):
    deadline = time.monotonic() + max(0.0, timeout_seconds)
    while time.monotonic() < deadline:
        try:
            os.killpg(pgid, 0)
        except ProcessLookupError:
            return
        except OSError:
            return
        time.sleep(0.1)


def terminate_chrome_process(process, tab=None, profile=None, *, grace_seconds=10.0, term_seconds=5.0):
    """Gracefully close Chrome via CDP, then escalate to SIGTERM/SIGKILL pgid and /proc sweep."""
    grace_sent = False
    if tab is not None:
        try:
            grace_sent = bool(tab.shutdown())
        except (OSError, RuntimeError):
            grace_sent = False

    if process is not None:
        if grace_sent:
            try:
                process.wait(timeout=grace_seconds)
            except subprocess.TimeoutExpired:
                pass
        if process.poll() is None:
            kill_sig = getattr(signal, "SIGKILL", signal.SIGTERM)
            for sig, wait_timeout in ((signal.SIGTERM, term_seconds), (kill_sig, term_seconds)):
                try:
                    os.killpg(process.pid, sig)
                except (ProcessLookupError, PermissionError, AttributeError):
                    try:
                        if sig == signal.SIGTERM:
                            process.terminate()
                        else:
                            process.kill()
                    except OSError:
                        pass
                try:
                    process.wait(timeout=wait_timeout)
                    break
                except subprocess.TimeoutExpired:
                    continue
        if process.poll() is None:
            try:
                process.wait(timeout=1.0)
            except subprocess.TimeoutExpired:
                pass
        try:
            _wait_pgid_gone(process.pid, timeout_seconds=2.0)
        except AttributeError:
            pass

    if profile is not None:
        profile_path = Path(profile)
        _sweep_profile_processes(str(profile_path), term_seconds=2.0)
        _unlink_singleton_files(profile_path)


def start_ephemeral_xvfb(size="1440x1000"):
    """Launch an ephemeral Xvfb display for one browser job; caller must stop it in finally."""
    xvfb = subprocess.Popen(
        ["Xvfb", "-displayfd", "1", "-nolisten", "tcp", "-screen", "0", f"{size}x24"],
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
        text=True,
        start_new_session=True,
    )
    try:
        ready, _, _ = select.select([xvfb.stdout], [], [], 5.0)
        if not ready:
            raise RuntimeError("ephemeral Xvfb display timeout")
        display = xvfb.stdout.readline().strip() if xvfb.stdout is not None else ""
        if not display.isdigit():
            raise RuntimeError("ephemeral Xvfb display unavailable")
        return xvfb, f":{display}"
    except Exception:
        stop_ephemeral_xvfb(xvfb)
        raise


def stop_ephemeral_xvfb(xvfb, *, term_seconds=3.0):
    """Terminate an ephemeral Xvfb process group without leaving orphans."""
    if xvfb is None:
        return
    try:
        if xvfb.stdout is not None:
            xvfb.stdout.close()
    except OSError:
        pass
    if xvfb.poll() is None:
        kill_sig = getattr(signal, "SIGKILL", signal.SIGTERM)
        for sig, wait_timeout in ((signal.SIGTERM, term_seconds), (kill_sig, 2.0)):
            try:
                os.killpg(xvfb.pid, sig)
            except (ProcessLookupError, PermissionError, AttributeError):
                try:
                    if sig == signal.SIGTERM:
                        xvfb.terminate()
                    else:
                        xvfb.kill()
                except OSError:
                    pass
            try:
                xvfb.wait(timeout=wait_timeout)
                break
            except subprocess.TimeoutExpired:
                continue
    try:
        _wait_pgid_gone(xvfb.pid, timeout_seconds=1.5)
    except AttributeError:
        pass
