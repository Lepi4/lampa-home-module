"""Shared warm browser pool and unified browser launcher for Catalog, Playback, and Warmup."""

import os
import select
import shutil
import signal
import subprocess
import tempfile
import threading
import time
from pathlib import Path

from chrome_capture import CatalogueRateLimited, ChromeVideo, LoginRequired
import gpu_detect
from chrome_lifecycle import (
    AUTOMATION_CONTROLLED_FLAG,
    acquire_profile_lock,
    prepare_profile_for_launch,
    terminate_chrome_process,
)


def _kill_processes(processes):
    remaining = [p for p in (processes or []) if p is not None and p.poll() is None]
    if not remaining:
        return
    kill_sig = getattr(signal, "SIGKILL", signal.SIGTERM)
    for sig in (signal.SIGTERM, kill_sig):
        for proc in reversed(remaining):
            try:
                os.killpg(proc.pid, sig)
            except (ProcessLookupError, PermissionError, AttributeError):
                try:
                    proc.terminate() if sig == signal.SIGTERM else proc.kill()
                except OSError:
                    pass
        if sig == signal.SIGTERM:
            end = time.monotonic() + 2.0
            for proc in remaining:
                try:
                    proc.wait(timeout=max(0.0, end - time.monotonic()))
                except subprocess.TimeoutExpired:
                    break
    for proc in remaining:
        try:
            proc.wait(timeout=1.0)
        except Exception:
            pass


def _wait_for_condition(condition, processes, timeout, cancel_event=None):
    end = time.monotonic() + timeout
    while (cancel_event is None or not cancel_event.is_set()) and time.monotonic() < end:
        if any(p.poll() is not None for p in processes):
            raise RuntimeError("child exited")
        if condition():
            return
        if cancel_event is not None:
            cancel_event.wait(0.1)
        else:
            time.sleep(0.1)
    raise RuntimeError("cancelled" if (cancel_event is not None and cancel_event.is_set()) else "readiness timeout")


def launch_browser_entry(
    profile,
    capture_size,
    *,
    use_weston=False,
    skip_pulse=True,
    browser_bin=None,
    cancel_event=None,
    before_lock_fn=None,
    profile_wait_seconds=10.0,
):
    """Acquire profile lock, launch display/browser with unified flags, and attach CDP tab."""
    profile = Path(profile)
    if not profile.is_absolute() or not (profile / "Local State").is_file():
        raise LoginRequired("Chrome pilot profile unavailable")
    if before_lock_fn is not None:
        before_lock_fn()
    fd = acquire_profile_lock(profile, wait_seconds=profile_wait_seconds, cancel=cancel_event)
    processes = []
    browser = None
    tab = None
    runtime_dir = None
    try:
        if cancel_event is not None and cancel_event.is_set():
            raise RuntimeError("cancelled")
        prepare_profile_for_launch(profile)
        runtime_dir = Path(tempfile.mkdtemp(prefix="kp-rt-"))
        os.chmod(runtime_dir, 0o700)
        env = os.environ.copy()
        env["XDG_RUNTIME_DIR"] = str(runtime_dir)
        if not skip_pulse:
            env.update(PULSE_RUNTIME_PATH=str(runtime_dir / "pulse"), PULSE_SINK="capture")
        if use_weston:
            w_width, w_height = capture_size.split("x", 1)
            wayland_socket = f"wayland-kp-{os.getpid()}-{int(time.monotonic() * 1000)}"
            processes.append(subprocess.Popen(
                ["weston", "--backend=headless-backend.so", f"--width={w_width}", f"--height={w_height}",
                 f"--socket={wayland_socket}", "--idle-time=0"],
                env=env, start_new_session=True,
            ))
            _wait_for_condition(lambda: (runtime_dir / wayland_socket).exists(), processes, 5.0, cancel_event)
            env["WAYLAND_DISPLAY"] = wayland_socket
        else:
            xvfb = subprocess.Popen(
                ["Xvfb", "-displayfd", "1", "-nolisten", "tcp", "-screen", "0", capture_size + "x24"],
                env=env, start_new_session=True, stdout=subprocess.PIPE,
            )
            processes.append(xvfb)
            with xvfb.stdout as display:
                _wait_for_condition(lambda: bool(select.select([display], [], [], 0)[0]), processes, 5.0, cancel_event)
                number = display.readline().decode().strip()
            if not number.isdecimal():
                raise RuntimeError("display unavailable")
            env["DISPLAY"] = ":" + number
        if not skip_pulse:
            processes.append(subprocess.Popen(
                ["pulseaudio", "-n", "--daemonize=no", "--use-pid-file=false", "--exit-idle-time=-1",
                 "--load=module-native-protocol-unix", "--log-level=error",
                 "--load=module-null-sink sink_name=capture rate=48000"],
                env=env, start_new_session=True,
            ))
            _wait_for_condition(
                lambda: subprocess.run(["pactl", "list", "short", "sinks"], env=env,
                                       capture_output=True, timeout=1).stdout.find(b"\tcapture\t") >= 0,
                processes, 5.0, cancel_event,
            )
        if not use_weston:
            processes.append(subprocess.Popen(["openbox"], env=env, start_new_session=True))
        gpu_args = gpu_detect.build_browser_gpu_args(use_weston, env)
        chromium = browser_bin or os.environ.get("CHROMIUM", "chromium")
        browser = subprocess.Popen(
            [chromium, "--no-sandbox", "--disable-dev-shm-usage", "--disable-background-networking",
             "--no-first-run", "--password-store=basic", "--disable-features=Translate", AUTOMATION_CONTROLLED_FLAG, *gpu_args,
             "--kiosk", f"--window-size={capture_size.replace('x', ',')}",
             f"--user-data-dir={profile}", "--remote-debugging-port=0", "about:blank"],
            env=env, start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        processes.append(browser)

        def attach():
            nonlocal tab
            try:
                tab = ChromeVideo(profile, blank=True)
                return True
            except (OSError, RuntimeError, IndexError, ValueError):
                return False

        _wait_for_condition(attach, processes, 8.0, cancel_event)
        return {
            "browser": browser,
            "processes": processes,
            "fd": fd,
            "tab": tab,
            "runtime_dir": runtime_dir,
            "capture_size": capture_size,
            "use_weston": use_weston,
            "profile": profile,
            "env": env,
            "skip_pulse": skip_pulse,
            "at_home": False,
        }
    except Exception:
        terminate_chrome_process(browser, tab=tab, profile=profile)
        _kill_processes(processes)
        try:
            os.close(fd)
        except OSError:
            pass
        if runtime_dir is not None:
            shutil.rmtree(runtime_dir, ignore_errors=True)
        raise


class SharedWarmBrowser:
    """Thread-safe pool holding at most one warm browser across Warmup, Catalog, and Playback."""

    def __init__(self, idle_seconds=300):
        self.idle_seconds = max(0, int(idle_seconds or 0))
        self._lock = threading.Lock()
        self._entry = None
        self._timer = None
        self._warming = False
        self._warm_done = None
        self._warm_cancel = None
        self._session_count = 0
        self._closing = False
        self._in_flight_destroys = set()

    def is_closing(self):
        with self._lock:
            return self._closing

    def mark_closing(self):
        with self._lock:
            self._closing = True

    def begin_session(self):
        with self._lock:
            self._session_count += 1

    def end_session(self):
        with self._lock:
            self._session_count = max(0, self._session_count - 1)

    @staticmethod
    def _entry_alive(entry):
        browser = entry.get("browser")
        if browser is None or browser.poll() is not None:
            return False
        return all(p.poll() is None for p in (entry.get("processes") or []) if p is not None)

    def destroy_entry(self, entry):
        if not entry:
            return
        done_ev = threading.Event()
        with self._lock:
            self._in_flight_destroys.add(done_ev)
        try:
            terminate_chrome_process(entry.get("browser"), tab=entry.get("tab"), profile=entry.get("profile"))
            _kill_processes(entry.get("processes"))
            fd = entry.get("fd")
            if fd is not None:
                try:
                    os.close(fd)
                except OSError:
                    pass
            rt = entry.get("runtime_dir")
            if rt is not None:
                shutil.rmtree(rt, ignore_errors=True)
        finally:
            with self._lock:
                self._in_flight_destroys.discard(done_ev)
            done_ev.set()

    def _reset_timer_locked(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None
        if self.idle_seconds > 0 and self._entry is not None and not self._closing:
            timer = threading.Timer(self.idle_seconds, self._on_timer)
            timer.daemon = True
            self._timer = timer
            timer.start()

    def _on_timer(self):
        with self._lock:
            self._timer = None
            entry = self._entry
            self._entry = None
        if entry is not None:
            self.destroy_entry(entry)

    def acquire(self, *, wait_warming_s=0.0, cancel_warming=False, preempt_event=None):
        with self._lock:
            if self._closing:
                return None
            if self._entry is not None:
                if self._timer is not None:
                    self._timer.cancel()
                    self._timer = None
                entry = self._entry
                self._entry = None
            else:
                entry = None
                if self._warming:
                    if cancel_warming and self._warm_cancel is not None:
                        self._warm_cancel.set()
                    done_ev = self._warm_done
                else:
                    done_ev = None
        if entry is not None:
            if self._entry_alive(entry):
                return entry
            self.destroy_entry(entry)
            return None
        if done_ev is not None and wait_warming_s > 0:
            deadline = time.monotonic() + wait_warming_s
            while not done_ev.is_set() and time.monotonic() < deadline:
                if preempt_event is not None and preempt_event.is_set():
                    return None
                done_ev.wait(min(0.05, max(0.01, deadline - time.monotonic())))
            if not done_ev.is_set() or (preempt_event is not None and preempt_event.is_set()):
                return None
            with self._lock:
                if self._closing or self._entry is None:
                    return None
                if self._timer is not None:
                    self._timer.cancel()
                    self._timer = None
                entry = self._entry
                self._entry = None
            if self._entry_alive(entry):
                return entry
            self.destroy_entry(entry)
        return None

    def park(self, entry):
        if not entry:
            return False
        if self.idle_seconds <= 0 or not self._entry_alive(entry):
            self.destroy_entry(entry)
            return False
        with self._lock:
            if self._closing or self._session_count > 0 or self._entry is not None:
                accepted = False
            else:
                self._entry = entry
                self._reset_timer_locked()
                accepted = True
        if not accepted:
            self.destroy_entry(entry)
            return False
        return True

    def touch(self):
        with self._lock:
            if self._closing:
                return False
            if self._entry is not None:
                self._reset_timer_locked()
                return True
            return self._warming

    def close(self, *, cancel_warming=True):
        with self._lock:
            if self._timer is not None:
                self._timer.cancel()
                self._timer = None
            entry = self._entry
            self._entry = None
            if cancel_warming and self._warm_cancel is not None:
                self._warm_cancel.set()
            done_ev = self._warm_done if (cancel_warming and self._warming) else None
            inflight = list(self._in_flight_destroys)
        if entry is not None:
            self.destroy_entry(entry)
        if done_ev is not None:
            done_ev.wait(10.0)
        for ev in inflight:
            ev.wait(10.0)
        with self._lock:
            extra_entry = self._entry
            self._entry = None
            more_inflight = list(self._in_flight_destroys)
        if extra_entry is not None:
            self.destroy_entry(extra_entry)
        for ev in more_inflight:
            ev.wait(10.0)

    def shutdown(self):
        with self._lock:
            self._closing = True
        self.close(cancel_warming=True)

    def trigger_warm(self, launch_fn, is_busy_fn, *, on_login_required=None):
        if self.idle_seconds <= 0:
            return {"status": "disabled"}
        if is_busy_fn():
            return {"status": "busy"}
        dead_entry = None
        with self._lock:
            if self._closing or self._session_count > 0:
                return {"status": "busy"}
            if self._entry is not None:
                if self._entry_alive(self._entry):
                    self._reset_timer_locked()
                    return {"status": "warmed", "reused": True}
                dead_entry = self._entry
                self._entry = None
                if self._timer is not None:
                    self._timer.cancel()
                    self._timer = None
            if self._warming:
                return {"status": "warming"}
            self._warming = True
            done_ev = self._warm_done = threading.Event()
            cancel_ev = self._warm_cancel = threading.Event()
        if dead_entry is not None:
            self.destroy_entry(dead_entry)

        def worker():
            entry = None
            try:
                if cancel_ev.is_set() or is_busy_fn():
                    return
                entry = launch_fn(cancel_ev)
                if entry is None:
                    return
                if cancel_ev.is_set():
                    self.destroy_entry(entry)
                    entry = None
                    return
                entry["at_home"] = True
                if self.park(entry):
                    entry = None
            except LoginRequired:
                if on_login_required is not None:
                    on_login_required()
            except (CatalogueRateLimited, OSError, RuntimeError, ValueError):
                pass
            finally:
                if entry is not None:
                    self.destroy_entry(entry)
                with self._lock:
                    self._warming = False
                done_ev.set()

        threading.Thread(target=worker, daemon=True).start()
        return {"status": "warming"}
