"""Interactive sign-in for the Chrome profile assigned to this playback worker."""

import json
import os
import re
import secrets
import subprocess
import threading
import time
from pathlib import Path

from chrome_capture import ChromeVideo
from chrome_lifecycle import (
    AUTOMATION_CONTROLLED_FLAG,
    acquire_profile_lock,
    prepare_profile_for_launch,
    start_ephemeral_xvfb,
    stop_ephemeral_xvfb,
    terminate_chrome_process,
)


class ChromeSession:
    def __init__(self, browser, profile, default_4k=False):
        self.browser = browser
        self.profile = Path(profile)
        self.default_4k = default_4k
        self.lock = threading.Lock()
        self.process = self.tab = self.profile_lock = self.timer = self.xvfb = None
        self.owner = self.challenge = None
        self.deadline = 0
        self.attempts = 0
        self.last_submit = float('-inf')

    def _close(self):
        if self.timer:
            self.timer.cancel()
            self.timer = None
        terminate_chrome_process(self.process, tab=self.tab, profile=self.profile)
        self.tab = None
        self.process = None
        stop_ephemeral_xvfb(self.xvfb)
        self.xvfb = None
        if self.profile_lock is not None:
            os.close(self.profile_lock)
            self.profile_lock = None
        self.owner = self.challenge = None
        self.deadline = 0

    def _expire(self, challenge):
        with self.lock:
            if self.challenge == challenge:
                self._close()

    def _open(self, blank=False):
        self.profile_lock = acquire_profile_lock(self.profile, wait_seconds=1.0)
        prepare_profile_for_launch(self.profile)
        self.xvfb, display = start_ephemeral_xvfb('1440x1000')
        env = dict(os.environ, DISPLAY=display)
        self.process = subprocess.Popen([self.browser, '--no-sandbox', '--disable-dev-shm-usage',
                                         '--no-first-run', '--password-store=basic', '--window-size=1440,1000', '--remote-debugging-port=0',
                                         AUTOMATION_CONTROLLED_FLAG,
                                         f'--user-data-dir={self.profile}',
                                         'about:blank' if blank else 'https://kino.watch/'],
                                        env=env, start_new_session=True,
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(60):
            if self.process.poll() is not None:
                break
            try:
                self.tab = ChromeVideo(self.profile, blank=blank)
                return
            except (OSError, RuntimeError, IndexError, ValueError):
                time.sleep(.2)
        raise RuntimeError('browser_unavailable')

    def _page(self):
        return self.tab.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch' || document.readyState === 'loading') return '';
          const visible = name => [...document.querySelectorAll('input')].some(e => e.name === name && e.getClientRects().length);
          if (visible('login-form[formcode]')) return 'code';
          if (visible('login-form[login]') && visible('login-form[password]')) return 'password';
          const library = new Set([...document.querySelectorAll('a')].map(e => e.textContent.trim()));
          if (!location.pathname.startsWith('/user/login') && library.has('Я смотрю') && library.has('Закладки')) return 'active';
          return '';
        })()""")

    def _wait_page(self, previous=''):
        deadline = time.monotonic() + 18
        state = ''
        for _ in range(75):
            try:
                state = self._page()
                if state and state != previous:
                    return state
            except RuntimeError:
                pass  # The form can replace the execution context while navigating.
            if time.monotonic() >= deadline:
                break
            time.sleep(.25)
        if state:
            return state
        raise RuntimeError('login_confirmation_unavailable')

    def _submit(self, fields):
        for name, value in fields.items():
            focused = self.tab.evaluate("""(() => {
              if (location.origin !== 'https://kino.watch') return false;
              const field = [...document.querySelectorAll('input')].find(e => e.name === %s && e.getClientRects().length);
              if (!field) return false;
              field.focus(); field.select(); return document.activeElement === field;
            })()""" % json.dumps(name))
            if not focused:
                raise RuntimeError('login_form_changed')
            self.tab.call('Input.insertText', text=value)
        submitted = self.tab.evaluate("""(() => {
          if (location.origin !== 'https://kino.watch') return false;
          const form = document.activeElement?.form;
          const button = form?.querySelector('button[type="submit"]:not([name="login-form[resend]"])');
          if (!button) return false;
          setTimeout(() => button.click(), 0);
          return true;
        })()""", gesture=True)
        if not submitted:
            raise RuntimeError('login_form_changed')

    def _active_reply(self, prepare_4k):
        reply = {'state': 'active', 'subscription_days': self.tab.subscription_days()}
        if prepare_4k:
            try:
                configured = self.tab.provision_device_4k()
            except (OSError, RuntimeError):
                configured = False
            reply['quality_4k'] = 'confirmed' if configured else 'unconfirmed'
        return reply

    def handle(self, body):
        owner, action = body.get('owner'), body.get('action')
        prepare_4k = body.get('prepare_4k', self.default_4k) is True
        if not isinstance(owner, str) or not re.fullmatch(r'[0-9a-f]{64}', owner):
            return 400, {'error': 'bad_owner'}
        with self.lock:
            if self.challenge and time.monotonic() >= self.deadline:
                self._close()
            if action == 'pending':
                if self.owner == owner and self.challenge:
                    return 202, {'state': 'code_required', 'challenge': self.challenge}
                return 200, {'state': 'no_challenge'}
            if action == 'provision_4k':
                if self.challenge:
                    return 409, {'error': 'chrome_busy'}
                try:
                    self._open()
                    if self._wait_page() != 'active':
                        return 401, {'state': 'login_required', 'error': 'browser_login'}
                    return 200, self._active_reply(True)
                except BlockingIOError:
                    return 409, {'error': 'chrome_busy'}
                except (OSError, RuntimeError):
                    return 502, {'error': 'browser_unavailable'}
                finally:
                    self._close()
            if action == 'reset':
                self._close()
                try:
                    self._open(blank=True)
                    for cookie in self.tab.call('Storage.getCookies')['cookies']:
                        host = cookie['domain'].lstrip('.').lower()
                        if host == 'kino.watch' or host.endswith('.kino.watch'):
                            key = {name: cookie[name] for name in ('name', 'domain', 'path', 'partitionKey') if name in cookie}
                            self.tab.call('Network.deleteCookies', **key)
                    self.tab.call('Storage.clearDataForOrigin', origin='https://kino.watch', storageTypes='all')
                    return 200, {'state': 'login_required'}
                except BlockingIOError:
                    return 409, {'error': 'chrome_busy'}
                except (OSError, RuntimeError):
                    return 502, {'error': 'browser_unavailable'}
                finally:
                    self._close()
            if action == 'start':
                login, password = body.get('login'), body.get('password')
                if not all(isinstance(value, str) and 0 < len(value) <= 256 for value in (login, password)):
                    return 400, {'error': 'bad_credentials'}
                if self.challenge:
                    if self.owner == owner:
                        return 202, {'state': 'code_required', 'challenge': self.challenge}
                    return 409, {'error': 'chrome_busy'}
                if time.monotonic() - self.last_submit < 60:
                    return 429, {'error': 'login_limit'}
                self._close()
                try:
                    self._open()
                    state = self._wait_page()
                    submitted = state == 'password'
                    if submitted:
                        self.last_submit = time.monotonic()
                        self._submit({'login-form[login]': login, 'login-form[password]': password})
                        state = self._wait_page(previous='password')
                    if state == 'active':
                        return 200, {**self._active_reply(prepare_4k), 'submitted': submitted}
                    if state != 'code':
                        return 422, {'error': 'login_rejected', 'submitted': submitted}
                    self.owner, self.challenge = owner, secrets.token_hex(24)
                    self.attempts = 0
                    self.deadline = time.monotonic() + 180
                    self.timer = threading.Timer(180, self._expire, (self.challenge,))
                    self.timer.daemon = True
                    self.timer.start()
                    return 202, {'state': 'code_required', 'challenge': self.challenge, 'submitted': submitted}
                except BlockingIOError:
                    return 409, {'error': 'chrome_busy'}
                except (OSError, RuntimeError):
                    return 502, {'error': 'browser_unavailable'}
                finally:
                    if self.challenge is None:
                        self._close()
            if action not in ('code', 'cancel'):
                return 400, {'error': 'bad_operation'}
            if self.owner != owner or not self.challenge or self.challenge != body.get('challenge'):
                return 410, {'error': 'challenge_expired'}
            if action == 'cancel':
                self._close()
                return 200, {'state': 'login_required'}
            code = body.get('code')
            if not isinstance(code, str) or not re.fullmatch(r'[0-9]{6}', code):
                return 400, {'error': 'bad_code', 'can_retry': True}
            self.attempts += 1
            try:
                self._submit({'login-form[formcode]': code})
                state = self._wait_page(previous='code')
                if state == 'active':
                    reply = self._active_reply(prepare_4k)
                    self._close()
                    return 200, reply
                retry = state == 'code' and self.attempts < 3
                if not retry:
                    self._close()
                return 422, {'error': 'code_rejected', 'can_retry': retry}
            except (OSError, RuntimeError):
                self._close()
                return 502, {'error': 'browser_unavailable'}
