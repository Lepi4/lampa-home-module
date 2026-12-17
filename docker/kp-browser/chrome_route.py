#!/usr/bin/env python3
"""Launch Chrome using Lampac's current KinoPub route."""

import base64
import ctypes
import json
import os
import re
import signal
import socket
import socketserver
import ssl
import subprocess
import sys
import threading
from pathlib import Path
from urllib.parse import unquote, urlsplit

PR_SET_PDEATHSIG = 1


def exact(peer, size):
    data = b""
    while len(data) < size:
        part = peer.recv(size - len(data))
        if not part:
            raise OSError("proxy connection closed")
        data += part
    return data


def address(peer, kind):
    if kind == 3:
        size = exact(peer, 1)
        name = exact(peer, size[0])
        return size + name, name.decode("ascii")
    if kind in (1, 4):
        raw = exact(peer, 4 if kind == 1 else 16)
        return raw, socket.inet_ntop(socket.AF_INET if kind == 1 else socket.AF_INET6, raw)
    raise ValueError("invalid SOCKS address")


def port_for(route):
    return route.port if route.port is not None else {"http": 80, "https": 443}.get(route.scheme)


class AuthenticatedRoute(socketserver.ThreadingTCPServer):
    daemon_threads = True

    def __init__(self, route):
        self.route = route
        self.username = unquote(route.username or "").encode()
        self.password = unquote(route.password or "").encode()
        if route.scheme == "socks5" and not all(len(x) <= 255 for x in (self.username, self.password)):
            raise ValueError("invalid SOCKS credentials")
        super().__init__(("127.0.0.1", 0), ProxyConnection)

    def connect(self, header, address_bytes, host, port_bytes):
        route = self.route
        upstream = socket.create_connection((route.hostname, port_for(route)), timeout=12)
        try:
            if route.scheme == "socks5":
                upstream.sendall(b"\x05\x01\x02")
                if exact(upstream, 2) != b"\x05\x02":
                    raise OSError("upstream SOCKS authentication unavailable")
                upstream.sendall(b"\x01" + bytes([len(self.username)]) + self.username
                                 + bytes([len(self.password)]) + self.password)
                if exact(upstream, 2) != b"\x01\x00":
                    raise OSError("upstream proxy rejected credentials")
                upstream.sendall(header + address_bytes + port_bytes)
                reply = exact(upstream, 4)
                address(upstream, reply[3])
                exact(upstream, 2)
                if reply[:2] != b"\x05\x00":
                    raise OSError("upstream SOCKS connection failed")
            else:
                if route.scheme == "https":
                    upstream = ssl.create_default_context().wrap_socket(upstream, server_hostname=route.hostname)
                endpoint = f"[{host}]" if ":" in host else host
                endpoint += f":{int.from_bytes(port_bytes, 'big')}"
                authorization = base64.b64encode(self.username + b":" + self.password)
                upstream.sendall(f"CONNECT {endpoint} HTTP/1.1\r\nHost: {endpoint}\r\n".encode()
                                 + b"Proxy-Authorization: Basic " + authorization + b"\r\n\r\n")
                response = bytearray()
                while len(response) < 8192 and not response.endswith(b"\r\n\r\n"):
                    response.extend(exact(upstream, 1))
                if not response.endswith(b"\r\n\r\n") or response.split(b" ", 2)[1:2] != [b"200"]:
                    raise OSError("upstream HTTP CONNECT failed")
            upstream.settimeout(120)
            return upstream
        except Exception:
            upstream.close()
            raise


def copy(source, destination):
    try:
        while chunk := source.recv(65536):
            destination.sendall(chunk)
    except OSError:
        pass
    finally:
        try:
            destination.shutdown(socket.SHUT_WR)
        except OSError:
            pass


class ProxyConnection(socketserver.BaseRequestHandler):
    def handle(self):
        client = self.request
        client.settimeout(12)
        try:
            version, count = exact(client, 2)
            if version != 5 or 0 not in exact(client, count):
                return
            client.sendall(b"\x05\x00")
            cmd = exact(client, 4)
            if cmd[:3] != b"\x05\x01\x00":
                return
            raw, host = address(client, cmd[3])
            if not re.fullmatch(r"[a-zA-Z0-9.:-]+", host):
                return
            port = exact(client, 2)
            with self.server.connect(cmd, raw, host, port) as upstream:
                client.sendall(b"\x05\x00\x00\x01\x00\x00\x00\x00\x00\x00")
                client.settimeout(120)
                threading.Thread(target=copy, args=(client, upstream), daemon=True).start()
                copy(upstream, client)
        except (OSError, ValueError):
            return


def load_route(path):
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    url = data["url"]
    if "mode" in data:
        mode = data["mode"]
        if mode == "direct":
            if url != "":
                raise ValueError("direct route cannot have url")
            return None
        if mode != "proxy":
            raise ValueError("invalid route mode")
    if url == "":
        raise ValueError("empty url requires mode=direct")
    route = urlsplit(url)
    if (route.scheme not in ("http", "https", "socks5") or not route.hostname or not port_for(route)
            or route.path not in ("", "/") or route.query or route.fragment):
        raise ValueError("invalid Lampac proxy")
    return route


def main():
    chrome = "/usr/bin/google-chrome-stable"
    try:
        route = load_route(os.environ["HOME_KP_CHROME_ROUTE_FILE"])
    except (OSError, KeyError, TypeError, ValueError) as error:
        print("Chrome could not read the Lampac KinoPub route:", type(error).__name__, file=sys.stderr)
        return 2
    if route is None:
        os.execv(chrome, [chrome, "--no-proxy-server", *sys.argv[1:]])
    if route.username is None:
        host = f"[{route.hostname}]" if ":" in route.hostname else route.hostname
        os.execv(chrome, [chrome, f"--proxy-server={route.scheme}://{host}:{port_for(route)}", *sys.argv[1:]])
    with AuthenticatedRoute(route) as server:
        relay = threading.Thread(target=server.serve_forever, daemon=True)
        proxy = f"socks5://127.0.0.1:{server.server_address[1]}"
        libc = ctypes.CDLL(None, use_errno=True) if os.name == "posix" else None
        parent_pid = os.getpid()

        def _set_pdeathsig():
            if libc is not None:
                libc.prctl(PR_SET_PDEATHSIG, signal.SIGTERM, 0, 0, 0)
            if os.getppid() != parent_pid:
                os._exit(1)

        child = None
        relay_started = False
        prev_sigterm = signal.getsignal(signal.SIGTERM)
        prev_sigint = signal.getsignal(signal.SIGINT)

        def _forward_signal(signum, _frame):
            if child is not None and child.poll() is None:
                try:
                    child.send_signal(signum)
                except OSError:
                    pass

        try:
            relay.start()
            relay_started = True
            signal.signal(signal.SIGTERM, _forward_signal)
            signal.signal(signal.SIGINT, _forward_signal)
            popen_kwargs = {"preexec_fn": _set_pdeathsig} if os.name == "posix" else {}
            child = subprocess.Popen([chrome, f"--proxy-server={proxy}", *sys.argv[1:]], **popen_kwargs)
            return child.wait()
        finally:
            signal.signal(signal.SIGTERM, prev_sigterm)
            signal.signal(signal.SIGINT, prev_sigint)
            if child is not None and child.poll() is None:
                try:
                    child.terminate()
                    child.wait(timeout=5)
                except (OSError, subprocess.TimeoutExpired):
                    if child.poll() is None:
                        try:
                            child.kill()
                            child.wait(timeout=5)
                        except (OSError, subprocess.TimeoutExpired):
                            pass
            if relay_started:
                server.shutdown()
                relay.join(timeout=2)


if __name__ == "__main__":
    sys.exit(main())
