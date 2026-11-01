"""Two-player FIFA 20 online match test against a RUNNING host (a data copy): two synthetic players sign in through the
host's real bridge (account code), attach Blaze, and replay FIFA 20's own captured UpdateNetworkInfo and
StartMatchmakingScenario frames (root-all-backup captures). Passes when the host pairs them, sends each its game setup,
allocates a gameplay relay, and real UDP datagrams cross the relay both ways.

Usage: python two_player_match.py --home <host home copy> [--scenario FUT_Rivals|FUT_Champions|FUT_HouseRules]
Not a unit test (needs a running host); release testing runs it by hand."""
from __future__ import annotations

import argparse
import glob
import json
import re
import socket
import ssl
import sys
import threading
import time
from pathlib import Path

CAPTURES = Path(r"D:\Anti Revival\Archive\root-all-backup")
MAGIC = b"LFB2"


def frame(component: int, command: int, msg: int, payload: bytes) -> bytes:
    return (len(payload).to_bytes(4, "big") + (0).to_bytes(2, "big") + component.to_bytes(2, "big")
            + command.to_bytes(2, "big") + (msg & 0xFFFFFF).to_bytes(3, "big") + bytes([0, 0, 0]) + payload)


def captured_payload(pattern: str) -> bytes:
    path = sorted(glob.glob(str(CAPTURES / "**" / pattern), recursive=True))[0]
    raw = Path(path).read_bytes()
    size, meta = int.from_bytes(raw[:4], "big"), int.from_bytes(raw[4:6], "big")
    return raw[16 + meta:16 + meta + size]


def varint(value: int) -> bytes:
    """Blaze TDF integer (server.py _tdf_varint)."""
    if value < 0x40:
        return bytes([value])
    out = bytearray([(value & 0x3F) | 0x80])
    value >>= 6
    while value >= 0x80:
        out.append((value & 0x7F) | 0x80)
        value >>= 7
    out.append(value & 0x7F)
    return bytes(out)


CAPTURED_PERSONA = 1000000004   # the player whose real StartMatchmaking request was captured (V32 match)


class Player:
    def __init__(self, name: str, host: str, port: int, token: str):
        self.name, self.host, self.port, self.token = name, host, port, token
        self.ctx = ssl.create_default_context()
        self.ctx.check_hostname = False
        self.ctx.verify_mode = ssl.CERT_NONE
        self.frames: list[tuple[int, int, int, bytes]] = []
        self.persona = 0

    def _bridge(self) -> ssl.SSLSocket:
        return self.ctx.wrap_socket(socket.create_connection((self.host, self.port), timeout=10))

    @staticmethod
    def _send(sock, value):
        data = json.dumps(value).encode()
        sock.sendall(MAGIC + len(data).to_bytes(4, "big") + data)

    @staticmethod
    def _recv(sock):
        head = sock.recv(8)
        size = int.from_bytes(head[4:], "big")
        body = b""
        while len(body) < size:
            body += sock.recv(size - len(body))
        return json.loads(body)

    def sign_in_and_attach(self) -> None:
        with self._bridge() as sock:
            self._send(sock, {"operation": "account_login", "account": self.name, "accountToken": self.token})
            reply = self._recv(sock)
        if not reply.get("ok"):
            raise RuntimeError(f"{self.name} sign-in refused: {reply}")
        self.persona = int(reply.get("personaId", 0))
        self.sock = self._bridge()
        self._send(self.sock, {"operation": "attach", "version": 2, "bridgeSession": reply["bridgeSession"], "target": "blaze"})
        attached = self._recv(self.sock)
        if not attached.get("ok"):
            raise RuntimeError(f"{self.name} Blaze attach refused: {attached}")
        self.sock.settimeout(1)
        threading.Thread(target=self._reader, daemon=True).start()

    def _reader(self) -> None:
        buf = bytearray()
        while True:
            try:
                chunk = self.sock.recv(65536)
            except socket.timeout:
                continue
            except OSError:
                return
            if not chunk:
                return
            buf += chunk
            while len(buf) >= 16:
                size, meta = int.from_bytes(buf[:4], "big"), int.from_bytes(buf[4:6], "big")
                if len(buf) < 16 + meta + size:
                    break
                comp, cmd = int.from_bytes(buf[6:8], "big"), int.from_bytes(buf[8:10], "big")
                mtype = buf[13] >> 5
                self.frames.append((comp, cmd, mtype, bytes(buf[16 + meta:16 + meta + size])))
                del buf[:16 + meta + size]

    def send(self, component: int, command: int, msg: int, payload: bytes) -> None:
        self.sock.sendall(frame(component, command, msg, payload))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", required=True)
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=44322)
    ap.add_argument("--scenario", default="FUT_Rivals")
    args = ap.parse_args()
    # Never against the player's real host: the host answering here must be THIS home's (its own certificate).
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online"))
    import anti_revival_fifa20 as _helper
    if not _helper._hosting(_helper.host_paths(Path(args.home))):
        sys.exit("REFUSED: the host on this PC is not the one from --home (give the test home its own certificate)")
    settings = json.loads((Path(args.home) / "host-settings.json").read_text(encoding="utf-8"))
    token = settings["anti_revival_account_token"]
    network = captured_payload("fire2-rx-c30722-k20-*.bin") if glob.glob(str(CAPTURES / "**" / "fire2-rx-c30722-k20-*.bin"), recursive=True) \
        else Path(sorted(glob.glob(str(Path(args.home) / "runtime" / "logs" / "fire2-rx-c30722-k20-*.bin")))[0]).read_bytes()[16:]
    search = captured_payload("fire2-rx-c4-k16-*.bin")
    if args.scenario != "FUT_Rivals":   # same request, another scenario name (the TDF string keeps its length prefix)
        old = b"FUT_Rivals\x00"
        new = args.scenario.encode() + b"\x00"
        at = search.find(old)
        if at < 1:
            print("FAIL the captured search has no FUT_Rivals scenario name"); return 1
        search = search[:at - 1] + bytes([len(new)]) + new + search[at + len(old):]
    players = [Player(f"mmtest{n}{int(time.time()) % 10000}", args.host, args.port, token) for n in (1, 2)]
    checks: list[tuple[str, bool]] = []
    for p in players:
        p.sign_in_and_attach()
    checks.append((f"two players signed in and attached Blaze (personas {players[0].persona}, {players[1].persona})",
                   all(p.persona for p in players)))
    for p in players:
        p.send(30722, 20, 10, network)
    time.sleep(0.5)
    for i, p in enumerate(players):
        own = varint(p.persona)
        assert len(own) == len(varint(CAPTURED_PERSONA))
        p.send(4, 16, 20 + i, search.replace(varint(CAPTURED_PERSONA), own))   # the request names its own persona
        time.sleep(0.3)
    deadline = time.time() + 25
    while time.time() < deadline and not all(any(c == 4 and k == 20 for c, k, _t, _p in p.frames) for p in players):
        time.sleep(0.25)
    for p in players:
        kinds = sorted({(c, k, t) for c, k, t, _ in p.frames})
        print(f"  {p.name} persona={p.persona} received: {kinds}")
    checks.append(("each player got the StartMatchmaking reply (c4/k16)",
                   all(any(c == 4 and k == 16 for c, k, _t, _p in p.frames) for p in players)))
    checks.append(("each player got its GameSetup notification (c4/k20)",
                   all(any(c == 4 and k == 20 for c, k, _t, _p in p.frames) for p in players)))
    # The relay allocation in the host log: A=persona@ip:port B=persona@ip:port
    log = (Path(args.home) / "runtime" / "logs" / "localfut20.log").read_text(encoding="utf-8", errors="replace")
    alloc = [m for m in re.finditer(r"\[MATCH-RELAY\] allocated gameId=(\d+) A=(\d+)@([\d.]+):(\d+) B=(\d+)@([\d.]+):(\d+)", log)
             if {int(m.group(2)), int(m.group(5))} == {players[0].persona, players[1].persona}]
    checks.append(("the host allocated a gameplay relay for the pair", bool(alloc)))
    if alloc:
        m = alloc[-1]
        port_of = {int(m.group(2)): int(m.group(4)), int(m.group(5)): int(m.group(7))}
        socks = {}
        for p in players:
            s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            s.bind((args.host, 0)); s.settimeout(3)   # from the address the player reached the host with
            socks[p.persona] = s
        a, b = players
        socks[b.persona].sendto(b"udp-from-b", (args.host, port_of[b.persona]))
        time.sleep(0.3)
        socks[a.persona].sendto(b"udp-from-a", (args.host, port_of[a.persona]))
        try:
            got_b = socks[b.persona].recvfrom(100)[0]
            got_a = socks[a.persona].recvfrom(100)[0]
        except socket.timeout:
            got_a = got_b = b""
        checks.append((f"UDP crossed the relay both ways (B got {got_b!r}, A got {got_a!r})",
                       got_b == b"udp-from-a" and got_a == b"udp-from-b"))
    for name, ok in checks:
        print(("PASS " if ok else "FAIL ") + name)
    return 0 if all(ok for _n, ok in checks) else 1


if __name__ == "__main__":
    sys.exit(main())
