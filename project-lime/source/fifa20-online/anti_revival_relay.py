"""Anti Revival relay fallback for FIFA 20 Online (optional public infrastructure).

When a Host cannot accept connections from the internet (no UPnP, carrier-grade NAT, strict
router), it connects *out* to a relay that runs on any machine with a public IPv4 address and
reachable ports. The relay then exposes the Host's existing FIFA 20 ports to Guests:

    TCP 44322            Online Client bridge  (pinned TLS end to end: Guest <-> Host; the relay sees ciphertext)
    UDP 17502            QoS probes
    UDP 31000-31019      gameplay relay ports allocated by the Host's backend

Nothing about the FIFA 20 protocol changes: the relay is just another Host address in the
join code. Guests tell the Host which address they dialed (relayHost), so the Host advertises
the relay as their gameplay address.

  python anti_revival_relay.py serve --token-file relay-token.txt [--bind 0.0.0.0]
  python anti_revival_relay.py agent --relay RELAY_IP --token-file relay-token.txt --target HOST_LAN_IP

Control and data connections use TCP 44330, the UDP tunnel uses UDP 44331 (open both on the relay).
The Host authenticates with an HMAC challenge over a shared token; the token is never sent.
One Host per relay process.
"""
from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import secrets
import socket
import sys
import threading
import time
from pathlib import Path

CONTROL_PORT = 44330
TUNNEL_PORT = 44331
TCP_PORTS = [44322]
UDP_PORTS = [17502] + list(range(31000, 31020))
MAGIC_DATA = b"ARD1"
MAGIC_KEEPALIVE = b"ARKA"


def log(message: str) -> None:
    print(time.strftime("%Y-%m-%d %H:%M:%S ") + message, flush=True)


def read_line(sock: socket.socket, limit: int = 4096) -> dict:
    data = b""
    while not data.endswith(b"\n"):
        block = sock.recv(1)
        if not block:
            raise ConnectionError("connection closed")
        data += block
        if len(data) > limit:
            raise ConnectionError("line too long")
    return json.loads(data)


def send_line(sock: socket.socket, value: dict) -> None:
    sock.sendall(json.dumps(value).encode("utf-8") + b"\n")


def mac(token: bytes, *parts: str) -> str:
    return hmac.new(token, "|".join(parts).encode("utf-8"), hashlib.sha256).hexdigest()


def splice(a: socket.socket, b: socket.socket) -> None:
    def pump(src: socket.socket, dst: socket.socket) -> None:
        try:
            while True:
                data = src.recv(65536)
                if not data:
                    break
                dst.sendall(data)
        except OSError:
            pass
        finally:
            for s in (src, dst):
                try:
                    s.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
    t = threading.Thread(target=pump, args=(b, a), daemon=True)
    t.start()
    pump(a, b)
    t.join(5)
    a.close()
    b.close()


def load_token(path: str) -> bytes:
    token = Path(path).read_text(encoding="utf-8").strip()
    if len(token) < 24:
        raise SystemExit("the relay token must be at least 24 characters")
    return token.encode("utf-8")


# ----------------------------------------------------------------------------- relay server
class Relay:
    def __init__(self, token: bytes, bind: str):
        self.token = token
        self.bind = bind
        self.lock = threading.Lock()
        self.control: socket.socket | None = None
        self.session = b""
        self.agent_udp: tuple[str, int] | None = None
        self.pending: dict[str, socket.socket] = {}
        self.udp_sockets: dict[int, socket.socket] = {}
        self.tunnel = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.tunnel.bind((bind, TUNNEL_PORT))
        self.stats = {"tcp": 0, "udp_in": 0, "udp_out": 0}

    def serve(self) -> None:
        control = socket.create_server((self.bind, CONTROL_PORT))
        threading.Thread(target=self._accept_control, args=(control,), daemon=True).start()
        for port in TCP_PORTS:
            listener = socket.create_server((self.bind, port))
            threading.Thread(target=self._accept_guest, args=(listener, port), daemon=True).start()
        for port in UDP_PORTS:
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            sock.bind((self.bind, port))
            self.udp_sockets[port] = sock
            threading.Thread(target=self._udp_from_guests, args=(sock, port), daemon=True).start()
        threading.Thread(target=self._udp_from_agent, daemon=True).start()
        log(f"RELAY READY control tcp/{CONTROL_PORT} tunnel udp/{TUNNEL_PORT} guests tcp/{TCP_PORTS} udp/17502,31000-31019 on {self.bind}")
        while True:
            time.sleep(30)
            with self.lock:
                log(f"status host={'connected' if self.control else 'none'} tcp_sessions={self.stats['tcp']} "
                    f"udp_in={self.stats['udp_in']} udp_out={self.stats['udp_out']}")

    def _accept_control(self, server: socket.socket) -> None:
        while True:
            conn, addr = server.accept()
            threading.Thread(target=self._control_or_data, args=(conn, addr), daemon=True).start()

    def _control_or_data(self, conn: socket.socket, addr) -> None:
        try:
            conn.settimeout(15)
            nonce = secrets.token_hex(16)
            send_line(conn, {"op": "challenge", "nonce": nonce})
            hello = read_line(conn)
            if hello.get("op") == "data":
                stream = str(hello.get("id", ""))
                if not hmac.compare_digest(str(hello.get("mac", "")), mac(self.token, "data", nonce, stream)):
                    raise PermissionError("bad data mac")
                with self.lock:
                    guest = self.pending.pop(stream, None)
                if guest is None:
                    raise ConnectionError("unknown stream")
                conn.settimeout(None)
                guest.settimeout(None)
                splice(guest, conn)
                return
            if hello.get("op") != "host" or not hmac.compare_digest(str(hello.get("mac", "")), mac(self.token, "host", nonce)):
                raise PermissionError("host authentication failed")
            session = secrets.token_bytes(16)
            with self.lock:
                if self.control is not None:
                    try:
                        self.control.close()
                    except OSError:
                        pass
                self.control, self.session, self.agent_udp = conn, session, None
            send_line(conn, {"op": "ready", "session": session.hex(), "tunnel": TUNNEL_PORT})
            log(f"host connected from {addr[0]}")
            conn.settimeout(None)
            while conn.recv(64):   # keep-alive pings; closes when the host goes away
                pass
        except Exception as exc:
            log(f"control {addr[0]}: {exc}")
        finally:
            with self.lock:
                if self.control is conn:
                    self.control, self.session, self.agent_udp = None, b"", None
                    log("host disconnected")
            try:
                conn.close()
            except OSError:
                pass

    def _accept_guest(self, server: socket.socket, port: int) -> None:
        while True:
            guest, addr = server.accept()
            with self.lock:
                control = self.control
                stream = secrets.token_hex(8)
                if control is not None:
                    self.pending[stream] = guest
                    self.stats["tcp"] += 1
            if control is None:
                guest.close()
                continue
            try:
                send_line(control, {"op": "open", "id": stream, "port": port, "guest": addr[0]})
            except OSError:
                guest.close()
                continue

            def expire(stream_id: str = stream) -> None:
                time.sleep(15)
                with self.lock:
                    stale = self.pending.pop(stream_id, None)
                if stale is not None:
                    stale.close()
            threading.Thread(target=expire, daemon=True).start()

    def _udp_from_guests(self, sock: socket.socket, port: int) -> None:
        while True:
            data, (ip, guest_port) = sock.recvfrom(65535)
            with self.lock:
                agent = self.agent_udp
                self.stats["udp_in"] += 1
            if agent is None:
                continue
            frame = MAGIC_DATA + port.to_bytes(2, "big") + socket.inet_aton(ip) + guest_port.to_bytes(2, "big") + data
            self.tunnel.sendto(frame, agent)

    def _udp_from_agent(self) -> None:
        while True:
            data, addr = self.tunnel.recvfrom(65535)
            with self.lock:
                session = self.session
            if not session or len(data) < 20 or not hmac.compare_digest(data[4:20], session):
                continue
            if data[:4] == MAGIC_KEEPALIVE:
                with self.lock:
                    self.agent_udp = addr
                continue
            if data[:4] != MAGIC_DATA or len(data) < 28:
                continue
            port = int.from_bytes(data[20:22], "big")
            guest = (socket.inet_ntoa(data[22:26]), int.from_bytes(data[26:28], "big"))
            sock = self.udp_sockets.get(port)
            if sock is not None:
                sock.sendto(data[28:], guest)
                with self.lock:
                    self.stats["udp_out"] += 1


# ----------------------------------------------------------------------------- host agent
class Agent:
    """Runs on the Host: keeps an outbound connection to the relay and forwards Guest traffic
    to the Host's own services on its LAN address (so the backend sees a normal, non-loopback peer)."""

    def __init__(self, relay: str, token: bytes, target: str, status: Path | None):
        self.relay, self.token, self.target, self.status = relay, token, target, status
        self.session = b""
        self.udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.udp.bind(("0.0.0.0", 0))
        self.flows: dict[tuple[int, str, int], socket.socket] = {}
        self.lock = threading.Lock()
        self.counters = {"tcp": 0, "udp": 0}

    def write_status(self, state: str, detail: str) -> None:
        log(f"agent {state}: {detail}")
        if self.status:
            self.status.write_text(json.dumps({"state": state, "detail": detail, "relay": self.relay,
                                               "time": time.time(), **self.counters}), encoding="utf-8")

    def run(self) -> None:
        threading.Thread(target=self._udp_from_relay, daemon=True).start()
        threading.Thread(target=self._keepalive, daemon=True).start()
        while True:
            try:
                self._control_session()
            except Exception as exc:
                self.session = b""
                self.write_status("reconnecting", f"{type(exc).__name__}: {exc}")
                time.sleep(3)

    def _control_session(self) -> None:
        with socket.create_connection((self.relay, CONTROL_PORT), timeout=10) as control:
            nonce = str(read_line(control).get("nonce", ""))
            send_line(control, {"op": "host", "mac": mac(self.token, "host", nonce)})
            ready = read_line(control)
            if ready.get("op") != "ready":
                raise PermissionError("the relay refused this host (wrong token?)")
            self.session = bytes.fromhex(ready["session"])
            self.write_status("connected", f"relay {self.relay} accepts guests for this host")
            control.settimeout(20)
            last_ping = time.time()
            buffer = b""
            while True:
                if time.time() - last_ping > 10:
                    control.sendall(b"\n")
                    last_ping = time.time()
                try:
                    block = control.recv(4096)
                except socket.timeout:
                    continue
                if not block:
                    raise ConnectionError("relay closed the control connection")
                buffer += block
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    if line.strip():
                        message = json.loads(line)
                        if message.get("op") == "open":
                            threading.Thread(target=self._open_stream, args=(message,), daemon=True).start()

    def _open_stream(self, message: dict) -> None:
        stream, port = str(message["id"]), int(message["port"])
        try:
            relay = socket.create_connection((self.relay, CONTROL_PORT), timeout=10)
            nonce = str(read_line(relay).get("nonce", ""))
            send_line(relay, {"op": "data", "id": stream, "mac": mac(self.token, "data", nonce, stream)})
            local = socket.create_connection((self.target, port), timeout=10)
            relay.settimeout(None)
            local.settimeout(None)
            with self.lock:
                self.counters["tcp"] += 1
            splice(relay, local)
        except Exception as exc:
            log(f"stream {stream} for guest {message.get('guest')}: {exc}")

    def _keepalive(self) -> None:
        while True:
            if self.session:
                try:
                    self.udp.sendto(MAGIC_KEEPALIVE + self.session, (self.relay, TUNNEL_PORT))
                except OSError:
                    pass
            time.sleep(5)

    def _udp_from_relay(self) -> None:
        while True:
            try:
                data, addr = self.udp.recvfrom(65535)
            except OSError:
                time.sleep(1)
                continue
            if addr[0] != self.relay or data[:4] != MAGIC_DATA or len(data) < 12:
                continue   # only the relay may feed this tunnel
            port = int.from_bytes(data[4:6], "big")
            guest_ip, guest_port = socket.inet_ntoa(data[6:10]), int.from_bytes(data[10:12], "big")
            key = (port, guest_ip, guest_port)
            with self.lock:
                flow = self.flows.get(key)
                if flow is None:
                    flow = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                    flow.bind((self.target, 0))   # the backend sees the Host's LAN address as the guest's source
                    self.flows[key] = flow
                    threading.Thread(target=self._udp_replies, args=(flow, key), daemon=True).start()
                self.counters["udp"] += 1
            flow.sendto(data[12:], (self.target, port))

    def _udp_replies(self, flow: socket.socket, key: tuple[int, str, int]) -> None:
        port, guest_ip, guest_port = key
        header = port.to_bytes(2, "big") + socket.inet_aton(guest_ip) + guest_port.to_bytes(2, "big")
        flow.settimeout(300)
        while True:
            try:
                data, _ = flow.recvfrom(65535)
            except OSError:
                break
            if self.session:
                self.udp.sendto(MAGIC_DATA + self.session + header + data, (self.relay, TUNNEL_PORT))
        with self.lock:
            self.flows.pop(key, None)
        flow.close()


def main() -> int:
    parser = argparse.ArgumentParser(description="Anti Revival FIFA 20 relay fallback")
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("serve"); p.add_argument("--token-file", required=True); p.add_argument("--bind", default="0.0.0.0")
    p = sub.add_parser("agent"); p.add_argument("--relay", required=True); p.add_argument("--token-file", required=True)
    p.add_argument("--target", required=True); p.add_argument("--status", default="")
    p = sub.add_parser("new-token"); p.add_argument("--out", required=True)
    args = parser.parse_args()
    if args.command == "new-token":
        Path(args.out).write_text(secrets.token_urlsafe(32), encoding="utf-8")
        print(f"token written to {args.out}; copy the same file to the relay and to the host")
        return 0
    token = load_token(args.token_file)
    if args.command == "serve":
        Relay(token, args.bind).serve()
    else:
        Agent(socket.gethostbyname(args.relay), token, args.target, Path(args.status) if args.status else None).run()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
