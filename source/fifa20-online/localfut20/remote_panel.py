"""The owner's remote FIFA 20 Admin Panel: the same panel page on this PC (127.0.0.1:18462), signed in locally as kevin,
whose every /api/ request is signed with the owner key and run on another player's host through its bridge port
(owner_remote.py). Needs the owner key, which exists only on the owner's PC."""
from __future__ import annotations

import json
import socket
import ssl
import threading
import time
import urllib.parse
from http.server import ThreadingHTTPServer
from typing import Any

try:
    from . import admin_panel as ADMIN
    from . import owner_remote as REMOTE
except ImportError:
    import admin_panel as ADMIN
    import owner_remote as REMOTE

MAGIC = b"LFB2"
MAX_REPLY = 64 * 1024 * 1024


class HostLink:
    """One host's bridge: hello (its server id), then one TLS connection per signed request."""

    def __init__(self, host: str, port: int, key_path: str):
        self.host, self.port = host, int(port)
        self.key = REMOTE.load_private_key(key_path)
        self.server_id = ""
        self.lock = threading.Lock()
        self.context = ssl.create_default_context()
        # The signature authenticates each request; the host's bridge certificate is self-signed per host.
        self.context.check_hostname = False
        self.context.verify_mode = ssl.CERT_NONE

    def _exchange(self, message: dict[str, Any], want_frame: bool) -> tuple[dict[str, Any], bytes]:
        raw = socket.create_connection((self.host, self.port), timeout=15)
        with self.context.wrap_socket(raw, server_hostname=self.host) as sock:
            sock.settimeout(60)
            data = json.dumps(message, separators=(",", ":")).encode("utf-8")
            sock.sendall(MAGIC + len(data).to_bytes(4, "big") + data)
            head = self._exact(sock, 8)
            if head[:4] != MAGIC:
                raise ConnectionError("the host did not answer as an AntiRevival FIFA 20 host")
            reply = json.loads(self._exact(sock, int.from_bytes(head[4:], "big")).decode("utf-8"))
            frame = b""
            if want_frame and reply.get("ok"):
                size = int.from_bytes(self._exact(sock, 4), "big")
                if size > MAX_REPLY:
                    raise ConnectionError("reply too large")
                frame = self._exact(sock, size)
            return reply, frame

    @staticmethod
    def _exact(sock: ssl.SSLSocket, size: int) -> bytes:
        out = bytearray()
        while len(out) < size:
            chunk = sock.recv(size - len(out))
            if not chunk:
                raise ConnectionError("the host closed the connection")
            out.extend(chunk)
        return bytes(out)

    def hello(self) -> dict[str, Any]:
        reply, _ = self._exchange({"operation": "owner_admin_hello"}, False)
        if not reply.get("server"):
            raise ConnectionError("this host has no remote Admin Panel (it needs AntiRevival 3.0.6 or newer)")
        with self.lock:
            self.server_id = str(reply["server"])
        return reply

    def request(self, method: str, path: str, body: bytes) -> tuple[int, bytes]:
        for attempt in range(2):
            if not self.server_id:
                self.hello()
            signed = REMOTE.sign(self.key, self.server_id, method, path, body)
            reply, frame = self._exchange({"operation": "owner_admin", **signed}, True)
            if reply.get("ok"):
                return int(reply.get("status", 200)), frame
            if int(reply.get("status", 0)) == 421 and attempt == 0:   # the host restarted: new server id
                self.server_id = ""
                continue
            return int(reply.get("status", 502)), json.dumps({"error": "host: " + str(reply.get("error"))}).encode()
        return 502, b'{"error":"host unreachable"}'


class RemoteHandler(ADMIN.AdminHandler):
    """The local panel page; sign-in stays here, every other /api/ request runs signed on the host."""

    def _route(self) -> None:
        parsed = urllib.parse.urlsplit(self.path)
        path = parsed.path.rstrip("/") or "/"
        refused = self._refusal()
        if refused:
            self._json(403, {"error": refused})
            return
        if path == "/" or path in ("/api/login", "/api/logout", "/api/session", "/api/health"):
            return super()._route()
        if not path.startswith("/api/"):
            self._json(404, {"error": "not found"})
            return
        if not self.ctx.owner.valid(self._cookie(), time.time()):
            self._json(401, {"error": "Sign in first."})
            return
        try:
            body = self.rfile.read(int(self.headers.get("Content-Length", "0") or 0)) if self.command != "GET" else b""
            target = path + (("?" + parsed.query) if parsed.query else "")
            status, reply = self.server.link.request(self.command, target, body)   # type: ignore[attr-defined]
            self._send(status, reply)
        except (OSError, ConnectionError, ValueError) as exc:
            self._json(502, {"error": f"Cannot reach the host: {exc}"})

    do_GET = _route
    do_POST = _route
    do_DELETE = _route


def serve(host: str, port: int, key_path: str, listen_port: int = 18462) -> int:
    link = HostLink(host, port, key_path)
    hello = link.hello()
    ctx = ADMIN.AdminContext(token="", repository=None, state_registry=None, data_dir=ADMIN.Path("."), player_db={},
                             player_meta=lambda rid: {}, matchmaking=None, session_manager=None, blaze_registry=None,
                             bridge_registry=None, default_persona_id=0,
                             audit_path=ADMIN.Path(key_path).resolve().parent / "remote-panel-signins.jsonl")
    server = ThreadingHTTPServer(("127.0.0.1", int(listen_port)), RemoteHandler)
    server.daemon_threads = True
    server.admin_context = ctx   # type: ignore[attr-defined]
    server.link = link           # type: ignore[attr-defined]
    print(f"Connected to {host}:{port} (panel {'running' if hello.get('panel') else 'NOT running: the host must be hosting'}).")
    print(f"Open http://127.0.0.1:{listen_port}/ and sign in as kevin. Close this window to stop.")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0
