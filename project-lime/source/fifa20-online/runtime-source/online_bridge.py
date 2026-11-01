from __future__ import annotations

import argparse
import getpass
import hashlib
import ipaddress
import json
import logging
import os
import re
import select
import socket
import socketserver
import os
import time
import ssl
import sys
import threading
import time
from pathlib import Path
from typing import Any


MAGIC = b"LFB2"
MAX_HANDSHAKE = 16 * 1024
MAX_HTTP = 2 * 1024 * 1024
MAX_HTTP_RESPONSE = 64 * 1024 * 1024
MAX_HTTP_RESPONSE_HEADERS = 256 * 1024
ROOT = Path(__file__).resolve().parent
PROJECT_ROOT = ROOT.parent


def recv_exact(sock: socket.socket, size: int) -> bytes:
    out = bytearray()
    while len(out) < size:
        chunk = sock.recv(size - len(out))
        if not chunk:
            raise ConnectionError("connection closed during framed read")
        out.extend(chunk)
    return bytes(out)


def send_json(sock: socket.socket, value: dict[str, Any]) -> None:
    raw = json.dumps(value, separators=(",", ":")).encode("utf-8")
    sock.sendall(MAGIC + len(raw).to_bytes(4, "big") + raw)


def recv_json(sock: socket.socket) -> dict[str, Any]:
    header = recv_exact(sock, 8)
    if header[:4] != MAGIC:
        raise ValueError("invalid bridge response")
    size = int.from_bytes(header[4:8], "big")
    if size <= 0 or size > MAX_HANDSHAKE:
        raise ValueError("invalid bridge response length")
    value = json.loads(recv_exact(sock, size).decode("utf-8"))
    if not isinstance(value, dict):
        raise ValueError("invalid bridge response object")
    return value


def relay(left: socket.socket, right: socket.socket) -> None:
    sockets = (left, right)
    while True:
        readable, _, exceptional = select.select(sockets, [], sockets, 30)
        if exceptional:
            return
        for source in readable:
            data = source.recv(65536)
            if not data:
                return
            (right if source is left else left).sendall(data)


def read_one_http_request(sock: socket.socket) -> bytes:
    data = bytearray()
    while b"\r\n\r\n" not in data:
        block = sock.recv(min(65536, MAX_HTTP + 1 - len(data)))
        if not block:
            raise ConnectionError("local HTTP request ended before headers")
        data.extend(block)
        if len(data) > MAX_HTTP:
            raise ValueError("local HTTP headers exceed limit")
    head, delimiter, body = bytes(data).partition(b"\r\n\r\n")
    length = 0
    for line in head.decode("iso-8859-1", "replace").split("\r\n")[1:]:
        if ":" in line and line.split(":", 1)[0].strip().lower() == "content-length":
            length = int(line.split(":", 1)[1].strip() or "0")
    if length < 0 or length > MAX_HTTP:
        raise ValueError("local HTTP body exceeds limit")
    body_buffer = bytearray(body)
    while len(body_buffer) < length:
        block = sock.recv(min(65536, length - len(body_buffer)))
        if not block:
            raise ConnectionError("local HTTP request ended during body")
        body_buffer.extend(block)
    return head + delimiter + bytes(body_buffer[:length])


def _request_method(request: bytes) -> str:
    try:
        return request.split(b" ", 1)[0].decode("ascii", "strict").upper()
    except Exception:
        return "GET"


def _parse_http_response_head(head: bytes) -> tuple[int, dict[str, str]]:
    lines = head.decode("iso-8859-1", "replace").split("\r\n")
    status = 0
    if lines:
        parts = lines[0].split(" ", 2)
        if len(parts) >= 2:
            try:
                status = int(parts[1])
            except ValueError:
                status = 0
    headers: dict[str, str] = {}
    for line in lines[1:]:
        if ":" not in line:
            continue
        name, value = line.split(":", 1)
        key = name.strip().lower()
        value = value.strip()
        if key in headers:
            headers[key] = headers[key] + "," + value
        else:
            headers[key] = value
    return status, headers


def _chunked_message_end(body: bytes) -> int | None:
    """Return the byte offset just after a complete chunked body, if present."""
    pos = 0
    total = len(body)
    while True:
        line_end = body.find(b"\r\n", pos)
        if line_end < 0:
            return None
        size_field = body[pos:line_end].split(b";", 1)[0].strip()
        try:
            size = int(size_field, 16)
        except ValueError as exc:
            raise ValueError("invalid chunked HTTP response") from exc
        pos = line_end + 2
        if size == 0:
            # Empty trailer section is just CRLF.  Otherwise trailers terminate
            # with CRLF CRLF.
            if total >= pos + 2 and body[pos:pos + 2] == b"\r\n":
                return pos + 2
            trailer_end = body.find(b"\r\n\r\n", pos)
            return None if trailer_end < 0 else trailer_end + 4
        if size < 0 or size > MAX_HTTP_RESPONSE:
            raise ValueError("chunked HTTP response exceeds limit")
        if total < pos + size + 2:
            return None
        if body[pos + size:pos + size + 2] != b"\r\n":
            raise ValueError("invalid chunk terminator")
        pos += size + 2


def forward_one_http_response(
    upstream: socket.socket,
    downstream: socket.socket,
    request: bytes,
    *,
    capture: bool,
    started: float,
) -> tuple[bytes, int, str, float]:
    """Forward exactly one HTTP response without waiting for socket close.

    The VPS' legacy V2 attach path can keep its outer TLS socket alive after
    the complete HTTP message has already arrived.  Waiting for EOF therefore
    created the measured ~10.3 second menu stalls.  This routine stops at the
    HTTP message boundary (Content-Length/chunked/no-body) and only falls back
    to EOF when the response has no explicit boundary.
    """
    method = _request_method(request)
    wire = bytearray()
    sent = 0
    first_byte_ms = 0.0

    # Read enough to parse the response headers before deciding the body
    # boundary.  Do not forward a partial header to FIFA.
    while b"\r\n\r\n" not in wire:
        block = upstream.recv(131072)
        if block and first_byte_ms == 0.0:
            first_byte_ms = (time.perf_counter() - started) * 1000.0
        if not block:
            if wire:
                downstream.sendall(wire)
                sent += len(wire)
                return (bytes(wire) if capture else b""), sent, "eof-before-header", first_byte_ms
            raise ConnectionError("upstream HTTP response ended before headers")
        wire.extend(block)
        if len(wire) > MAX_HTTP_RESPONSE_HEADERS:
            raise ValueError("upstream HTTP response headers exceed limit")

    head, delimiter, initial_body = bytes(wire).partition(b"\r\n\r\n")
    status, headers = _parse_http_response_head(head)
    prefix = head + delimiter

    no_body = method == "HEAD" or 100 <= status < 200 or status in (204, 304)
    transfer_encoding = headers.get("transfer-encoding", "").lower()
    content_length_raw = headers.get("content-length")

    if no_body:
        downstream.sendall(prefix)
        sent += len(prefix)
        captured = prefix if capture else b""
        return captured, sent, "no-body", first_byte_ms

    if "chunked" in transfer_encoding:
        body = bytearray(initial_body)
        while True:
            end = _chunked_message_end(bytes(body))
            if end is not None:
                payload = prefix + bytes(body[:end])
                downstream.sendall(payload)
                sent += len(payload)
                return (payload if capture else b""), sent, "chunked", first_byte_ms
            if len(body) > MAX_HTTP_RESPONSE:
                raise ValueError("upstream HTTP response exceeds limit")
            block = upstream.recv(131072)
            if not block:
                raise ConnectionError("upstream closed during chunked HTTP response")
            body.extend(block)

    if content_length_raw is not None:
        try:
            content_length = int(content_length_raw.strip())
        except ValueError as exc:
            raise ValueError("invalid HTTP Content-Length") from exc
        if content_length < 0 or content_length > MAX_HTTP_RESPONSE:
            raise ValueError("upstream HTTP response exceeds limit")
        body = bytearray(initial_body)
        while len(body) < content_length:
            block = upstream.recv(min(131072, content_length - len(body)))
            if not block:
                raise ConnectionError("upstream closed during HTTP response body")
            body.extend(block)
        payload = prefix + bytes(body[:content_length])
        downstream.sendall(payload)
        sent += len(payload)
        return (payload if capture else b""), sent, "content-length", first_byte_ms

    # Compatibility fallback for uncommon HTTP/1.0/close-delimited responses.
    # This path is not used by the normal FUT service, which always emits
    # Content-Length, but preserves old behavior for unexpected endpoints.
    downstream.sendall(wire)
    sent += len(wire)
    captured = bytearray(wire) if capture else bytearray()
    while True:
        block = upstream.recv(131072)
        if not block:
            break
        downstream.sendall(block)
        sent += len(block)
        if capture:
            captured.extend(block)
            if len(captured) > MAX_HTTP_RESPONSE:
                raise ValueError("upstream HTTP response exceeds limit")
    return bytes(captured), sent, "eof", first_byte_ms


class BridgeState:
    def __init__(self, server_ip: str, server_port: int, certificate: Path, runtime: Path):
        address = ipaddress.ip_address(server_ip)
        if address.is_loopback or address.is_unspecified:
            raise ValueError("bridge server must be a non-loopback address")
        self.server_ip = str(address)
        self.server_port = int(server_port)
        self.certificate = certificate
        self.runtime = runtime
        self.bridge_session = ""
        self.persona_id = 0
        self.display_name = ""
        self.log = logging.getLogger("online-bridge")
        # Reuse one TLS context for the lifetime of the launcher so TLS 1.3
        # session tickets can be reused across FIFA's many short HTTP sockets.
        self.context = ssl.create_default_context(ssl.Purpose.SERVER_AUTH, cafile=str(self.certificate))
        self.context.minimum_version = ssl.TLSVersion.TLSv1_2
        local_appdata = os.environ.get("LOCALAPPDATA", "").strip()
        if local_appdata:
            self.http_cache = Path(local_appdata) / "FIFA20LocalFUT" / "http-cache-v3"
        else:
            self.http_cache = self.runtime / "http-cache-v3"
        self.http_cache.mkdir(parents=True, exist_ok=True)
        self.http_cache_max_bytes = 1024 * 1024 * 1024
        self.http_cache_max_files = 20000
        self.negative_static_ttl_seconds = 3600
        self._cache_lock = threading.RLock()
        self._native_ping_lock = threading.RLock()
        self._native_ping_armed_pids: set[int] = set()

    def connect_timed(self) -> tuple[ssl.SSLSocket, float, float]:
        started = time.perf_counter()
        raw = socket.create_connection((self.server_ip, self.server_port), timeout=4)
        tcp_done = time.perf_counter()
        raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        try:
            raw.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
        except OSError:
            pass
        try:
            secured = self.context.wrap_socket(raw, server_hostname=self.server_ip)
            secured.settimeout(15)
            tls_done = time.perf_counter()
            return secured, (tcp_done-started)*1000.0, (tls_done-tcp_done)*1000.0
        except Exception:
            raw.close()
            raise

    def connect(self) -> ssl.SSLSocket:
        sock, _tcp_ms, _tls_ms = self.connect_timed()
        return sock

    def login(self, username: str, password: str) -> None:
        with self.connect() as sock:
            send_json(sock, {
                "operation": "login", "version": 2,
                "username": username, "password": password,
            })
            reply = recv_json(sock)
        password = ""
        if not reply.get("ok"):
            raise PermissionError(str(reply.get("error", "bridge login failed")))
        credential = str(reply.get("bridgeSession", ""))
        if not credential.startswith("lfb2."):
            raise ValueError("server did not return a valid bridge session")
        self.bridge_session = credential
        self.persona_id = int(reply.get("personaId", 0))
        self.display_name = str(reply.get("displayName", ""))

    def attach(self, target: str) -> ssl.SSLSocket:
        sock = self.connect()
        try:
            send_json(sock, {
                "operation": "attach", "version": 2,
                "bridgeSession": self.bridge_session, "target": target,
            })
            reply = recv_json(sock)
            if not reply.get("ok"):
                raise PermissionError(str(reply.get("error", "bridge attach failed")))
            return sock
        except Exception:
            sock.close()
            raise

    def attach_http(self, target: str, request: bytes) -> tuple[ssl.SSLSocket, dict[str, float]]:
        """Legacy V2 attach with the HTTP request pipelined before ACK.

        This deliberately keeps the proven UT-compatible V2 wire path.  It
        does not create idle preconnected sockets and does not use V3 framed
        sessions.
        """
        total_started = time.perf_counter()
        sock, tcp_ms, tls_ms = self.connect_timed()
        try:
            send_started = time.perf_counter()
            send_json(sock, {
                "operation": "attach", "version": 2,
                "bridgeSession": self.bridge_session, "target": target,
            })
            sock.sendall(request)
            send_done = time.perf_counter()
            reply = recv_json(sock)
            ack_done = time.perf_counter()
            if not reply.get("ok"):
                raise PermissionError(str(reply.get("error", "bridge attach failed")))
            return sock, {
                "tcp_ms": tcp_ms,
                "tls_ms": tls_ms,
                "send_ms": (send_done-send_started)*1000.0,
                "ack_ms": (ack_done-send_done)*1000.0,
                "acquire_ms": (ack_done-total_started)*1000.0,
            }
        except Exception:
            sock.close()
            raise


    def cached_response(self, cache_file: Path | None) -> bytes:
        if cache_file is None:
            return b""
        try:
            cached = cache_file.read_bytes()
            age = max(0.0, time.time() - cache_file.stat().st_mtime)
        except OSError:
            return b""
        if cached.startswith((b"HTTP/1.1 200", b"HTTP/1.0 200")):
            return cached
        if age <= self.negative_static_ttl_seconds and cached.startswith((b"HTTP/1.1 404", b"HTTP/1.0 404")):
            return cached
        return b""

    def cache_key(self, request: bytes) -> Path | None:
        try:
            first = request.split(b"\r\n", 1)[0].decode("ascii", "strict")
            method, path, _ = first.split(" ", 2)
        except Exception:
            return None
        if method.upper() != "GET":
            return None
        lower = path.split("?", 1)[0].lower()
        static_prefixes = (
            "/fut/playerheads/", "/fut/items/images/", "/fut/sbc/",
            "/fut/packs/packopening/",
        )
        if not lower.startswith(static_prefixes):
            return None
        digest = hashlib.sha256(lower.encode("utf-8")).hexdigest()
        return self.http_cache / (digest + ".http")

    def prune_http_cache(self) -> None:
        """Bound disk usage using oldest-accessed static responses first."""
        with self._cache_lock:
            try:
                entries = [p for p in self.http_cache.glob("*.http") if p.is_file()]
                details = [(p.stat().st_atime, p.stat().st_size, p) for p in entries]
            except OSError:
                return
            total = sum(size for _stamp, size, _path in details)
            overflow_files = max(0, len(details) - self.http_cache_max_files)
            for _stamp, size, path in sorted(details):
                if overflow_files <= 0 and total <= self.http_cache_max_bytes:
                    break
                try:
                    path.unlink()
                except OSError:
                    continue
                total -= size
                overflow_files -= 1

    def publish_action(self, action: str) -> None:
        with self.connect() as sock:
            send_json(sock, {
                "operation": "action", "version": 2,
                "bridgeSession": self.bridge_session, "action": action,
            })
            reply = recv_json(sock)
            if not reply.get("ok"):
                raise PermissionError("server rejected capture action")


class ReusableThreadingTCPServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    allow_reuse_address = True
    daemon_threads = True
    request_queue_size = 128


class LocalTLSServer(ReusableThreadingTCPServer):
    def __init__(self, address: tuple[str, int], handler: Any, context: ssl.SSLContext):
        self.context = context
        super().__init__(address, handler)

    def get_request(self) -> tuple[socket.socket, Any]:
        raw, address = super().get_request()
        try:
            return self.context.wrap_socket(raw, server_side=True), address
        except Exception:
            raw.close()
            raise


class TunnelHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        state: BridgeState = self.server.bridge_state  # type: ignore[attr-defined]
        target: str = self.server.bridge_target  # type: ignore[attr-defined]
        try:
            if target != "blaze":
                self.request.settimeout(6)
            # FIFA opens speculative HTTP sockets that may sit idle or close
            # without ever sending a request. Do not create an authenticated
            # Internet/TLS bridge attachment until a complete local HTTP
            # request actually exists. This removes idle 44322 tunnels and the
            # repeated server-side "rejected: timed out" churn seen in menus.
            request = None if target == "blaze" else read_one_http_request(self.request)
            if target == "blaze":
                upstream = state.attach(target)
                try:
                    relay(self.request, upstream)
                finally:
                    upstream.close()
                return

            # The exact-build CardsDLL parser hung on the scalar match/end
            # object after peer Alt+Tab. Arm the observed in-memory guard
            # before FIFA receives this response, never during gameplay.
            first_line = (request or b"").split(b"\r\n", 1)[0].lower()
            # CardsDLL is guaranteed to be present once FIFA itself requests
            # FUT settings. Enable its native SHOW_PING_VALUE flag before the
            # settings response reaches the game. No persistent module poll.
            if target == "fut" and b"/game/fifa20/settings" in first_line:
                if (state.runtime / "disable-native-kit-ping.flag").exists():
                    state.log.info("[NATIVE-PING] Disabled by local rollback switch")
                else:
                    try:
                        from cardsdll_native_ping_guard import change, fifa_pids
                        current_pids = fifa_pids()
                        try:
                            marker = json.loads((state.runtime / "game-pid.json").read_text(encoding="ascii"))
                            marked_pid = int(marker["pid"])
                        except (OSError, ValueError, KeyError, TypeError):
                            marked_pid = None
                        if marked_pid in current_pids:
                            pid = marked_pid
                        elif len(current_pids) == 1:
                            pid = current_pids[0]
                            state.log.warning("[NATIVE-PING] Stale game PID %s; using current FIFA20 PID %s", marked_pid, pid)
                        else:
                            raise RuntimeError(f"Expected one current FIFA20.exe process, found {current_pids}; no write")
                        with state._native_ping_lock:
                            if pid not in state._native_ping_armed_pids:
                                state.log.info("[NATIVE-PING] %s", change(pid))
                                state._native_ping_armed_pids.add(pid)
                    except Exception as exc:
                        state.log.error("[NATIVE-PING] Not armed: %s", exc)
            if target == "fut" and b"/game/fifa20/match/end" in first_line:
                if (state.runtime / "disable-match-end-guard.flag").exists():
                    state.log.warning("[MATCH-END-GUARD] Disabled by local rollback switch")
                else:
                    try:
                        from cardsdll_match_end_guard import change
                        marker = json.loads((state.runtime / "game-pid.json").read_text(encoding="ascii"))
                        pid = int(marker["pid"])
                        state.log.info("[MATCH-END-GUARD] %s", change(pid))
                    except Exception as exc:
                        state.log.error("[MATCH-END-GUARD] Not armed: %s", exc)

            started = time.perf_counter()
            cache_file = state.cache_key(request or b"")
            cached = state.cached_response(cache_file)
            if cached:
                self.request.sendall(cached)
                state.log.info(
                    "[BRIDGE-PERF] side=client target=%s cache=hit total_ms=%.2f bytes=%d",
                    target, (time.perf_counter()-started)*1000.0, len(cached),
                )
                return

            # FUT match create/kickoff: the host's reply names the Admin Panel's time of day (cardsdll_match_time.py).
            match_reply = target == "fut" and re.search(rb"^(post|put) /ut/game/fifa20/match(\?| )", bytes(first_line)) is not None
            upstream, timing = state.attach_http(target, request or b"")
            # Forward exactly one HTTP message by its protocol boundary rather
            # than by socket EOF.  Read directly from SSLSocket instead of
            # select(): TLS may already have decrypted response bytes buffered
            # even when the underlying OS socket is no longer readable.
            first_byte_ms = 0.0
            try:
                response, response_bytes, boundary, first_byte_ms = forward_one_http_response(
                    upstream,
                    self.request,
                    request or b"",
                    capture=cache_file is not None or match_reply,
                    started=started,
                )
            finally:
                # Closing immediately after the complete HTTP message is
                # intentional.  It prevents the legacy V2 bridge from making
                # FIFA wait for the VPS-side keep-alive/timeout.
                upstream.close()
            if match_reply:
                apply_match_time(state, response)
            cacheable = response.startswith((
                b"HTTP/1.1 200", b"HTTP/1.0 200",
                b"HTTP/1.1 404", b"HTTP/1.0 404",
            ))
            if cache_file is not None and cacheable and len(response) <= 8 * 1024 * 1024:
                try:
                    tmp = cache_file.with_suffix(".tmp")
                    tmp.write_bytes(bytes(response))
                    tmp.replace(cache_file)
                    state.prune_http_cache()
                except OSError:
                    pass
            state.log.info(
                "[BRIDGE-PERF] side=client target=%s cache=miss boundary=%s tcp_ms=%.2f tls_ms=%.2f "
                "ack_ms=%.2f first_byte_ms=%.2f total_ms=%.2f bytes=%d",
                target, boundary, timing.get("tcp_ms", 0.0), timing.get("tls_ms", 0.0),
                timing.get("ack_ms", 0.0), first_byte_ms,
                (time.perf_counter()-started)*1000.0, response_bytes,
            )
        except socket.timeout:
            # FIFA opens speculative localhost sockets that never send a full
            # request.  This is normal and must not spam the user-visible log.
            state.log.debug("%s idle local socket expired", target)
        except (ConnectionResetError, BrokenPipeError, ConnectionAbortedError) as exc:
            state.log.debug("%s local socket closed: %s", target, exc)
        except Exception as exc:
            state.log.error("%s tunnel failed visibly: %s", target, exc)


def apply_match_time(state: "BridgeState", response: bytes) -> None:
    """Sets this PC's FIFA 20 to the time of day in the host's FUT match reply (absent = the player's own setting)."""
    found = re.search(rb'"championsWeekendLeagueTimeOfDay"\s*:\s*(\d+)', response)
    value = int(found.group(1)) if found else -1
    try:
        from cardsdll_match_time import set_time
        marker = json.loads((state.runtime / "game-pid.json").read_text(encoding="ascii"))
        state.log.info("[MATCH-TIME] %s", set_time(int(marker["pid"]), value))
    except Exception as exc:
        state.log.error("[MATCH-TIME] Not set: %s", exc)


class RedirectorHandler(socketserver.BaseRequestHandler):
    def handle(self) -> None:
        state: BridgeState = self.server.bridge_state  # type: ignore[attr-defined]
        try:
            self.request.settimeout(10)
            request = bytearray()
            while b"\r\n\r\n" not in request and len(request) < 65536:
                block = self.request.recv(4096)
                if not block:
                    break
                request.extend(block)
            xml = (
                '<?xml version="1.0" encoding="UTF-8"?>'
                '<serverinstanceinfo><address member="0"><valu>'
                '<hostname>127.0.0.1</hostname><ip>2130706433</ip><port>44321</port>'
                '</valu></address><secure>0</secure></serverinstanceinfo>'
            ).encode("utf-8")
            response = (
                b"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\n"
                + f"Content-Length: {len(xml)}\r\nConnection: close\r\n\r\n".encode("ascii")
                + xml
            )
            self.request.sendall(response)
            state.log.info("Local redirector returned the authenticated bridge endpoint")
        except Exception as exc:
            state.log.error("local redirector failed: %s", exc)


def make_server(
    state: BridgeState, port: int, target: str, tls_context: ssl.SSLContext | None = None
) -> ReusableThreadingTCPServer:
    cls = LocalTLSServer if tls_context is not None else ReusableThreadingTCPServer
    if tls_context is not None:
        server = cls(("127.0.0.1", port), TunnelHandler, tls_context)  # type: ignore[call-arg]
    else:
        server = cls(("127.0.0.1", port), TunnelHandler)
    server.bridge_state = state  # type: ignore[attr-defined]
    server.bridge_target = target  # type: ignore[attr-defined]
    return server


def action_watcher(state: BridgeState, stop: threading.Event) -> None:
    path = state.runtime / "client-action.txt"
    previous = ""
    while not stop.wait(0.5):
        try:
            action = path.read_text(encoding="utf-8").strip()[:160]
        except OSError:
            continue
        if action and action != previous:
            try:
                state.publish_action(action)
                state.log.info("Capture action updated: %s", action)
                previous = action
            except Exception as exc:
                state.log.error("Could not publish capture action: %s", exc)


def read_credentials() -> tuple[str, str]:
    if not sys.stdin.isatty():
        raw = sys.stdin.readline(MAX_HANDSHAKE)
        # Some Windows PowerShell/Python launcher combinations prefix redirected
        # stdin with a UTF-8 BOM. json.loads() rejects U+FEFF at column 1.
        raw = raw.lstrip("\ufeff")
        value = json.loads(raw)
        return str(value.get("username", "")), str(value.get("password", ""))
    return input("AntiRevival username: ").strip(), getpass.getpass("AntiRevival password: ")


def main() -> int:
    parser = argparse.ArgumentParser(description="Authenticated Windows-to-VPS FIFA 20 bridge")
    # Anti Revival: no built-in server. The old project hardcoded its VPS (95.111.241.3) here.
    parser.add_argument("--server", required=True)
    parser.add_argument("--port", type=int, default=44322)
    parser.add_argument("--runtime", type=Path, default=PROJECT_ROOT / "runtime" / "online-bridge")
    args = parser.parse_args()
    args.runtime.mkdir(parents=True, exist_ok=True)

    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s %(levelname)s %(message)s",
        handlers=[
            logging.StreamHandler(),
            logging.FileHandler(args.runtime / "client-bridge.log", encoding="utf-8"),
        ],
    )
    state = BridgeState(
        args.server, args.port, ROOT / "certs" / "bridge-server-cert.pem", args.runtime
    )
    try:
        username, password = read_credentials()
        state.login(username, password)
        password = ""
    except Exception as exc:
        (args.runtime / "bridge-error.log").write_text(str(exc), encoding="utf-8")
        logging.error("Bridge authentication failed: %s", exc)
        return 2

    local_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    local_context.load_cert_chain(
        str(ROOT / "certs" / "spring18-cert.pem"),
        str(ROOT / "certs" / "spring18-key.pem"),
    )
    servers: list[ReusableThreadingTCPServer] = []
    try:
        blaze = make_server(state, 44321, "blaze")
        fut_tls = make_server(state, 443, "fut", local_context)
        fut_http = make_server(state, 8080, "fut")
        qos = make_server(state, 17502, "qos")
        easw = make_server(state, 42232, "easw")
        redirector = LocalTLSServer(("127.0.0.1", 42230), RedirectorHandler, local_context)
        redirector.bridge_state = state  # type: ignore[attr-defined]
        servers.extend((blaze, fut_tls, fut_http, qos, easw, redirector))
    except OSError as exc:
        logging.error("Could not bind a required local bridge port: %s", exc)
        for server in servers:
            server.server_close()
        return 3

    stop = threading.Event()
    for server in servers:
        threading.Thread(target=server.serve_forever, daemon=True).start()
    threading.Thread(target=action_watcher, args=(state, stop), daemon=True).start()
    ready = {
        "ready": True, "pid": os.getpid(), "server": state.server_ip,
        "bridgePort": state.server_port, "personaId": state.persona_id,
        "displayName": state.display_name,
        "localPorts": [42230, 44321, 443, 8080, 17502, 42232],
    }
    (args.runtime / "bridge-ready.json").write_text(json.dumps(ready, indent=2), encoding="utf-8")
    (args.runtime / "bridge.pid").write_text(str(os.getpid()), encoding="ascii")
    logging.info(
        "ONLINE BRIDGE READY persona=%d display=%s server=%s:%d",
        state.persona_id, state.display_name, state.server_ip, state.server_port,
    )
    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        return 0
    finally:
        stop.set()
        for server in servers:
            server.shutdown()
            server.server_close()


if __name__ == "__main__":
    raise SystemExit(main())
