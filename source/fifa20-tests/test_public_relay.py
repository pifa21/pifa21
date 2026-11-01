"""Local TCP/UDP integration test for the optional public relay server and host agent.

This verifies the relay protocol on two loopback addresses. It does not prove public-internet
reachability or a FIFA 20 match; those require a public relay and a second PC.
"""
from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path


RELAY_SOURCE = Path(__file__).resolve().parents[1] / "fifa20-online" / "anti_revival_relay.py"


WORKER = r'''import json, pathlib, socket, sys, threading, time
sys.path.insert(0, sys.argv[1])
import anti_revival_relay as ar
ar.log = lambda message: None

def free_port(address, kind, excluded):
    for _ in range(20):
        sock = socket.socket(socket.AF_INET, kind)
        sock.bind((address, 0))
        port = sock.getsockname()[1]
        sock.close()
        if port not in excluded:
            return port
    raise RuntimeError("could not find a free relay test port")

target_tcp = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
target_tcp.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
target_tcp.bind(("127.0.0.1", 0))
target_tcp.listen()
tcp_port = target_tcp.getsockname()[1]
target_udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
target_udp.bind(("127.0.0.1", 0))
udp_port = target_udp.getsockname()[1]
ar.CONTROL_PORT = free_port("127.0.0.2", socket.SOCK_STREAM, {tcp_port})
ar.TUNNEL_PORT = free_port("127.0.0.2", socket.SOCK_DGRAM, {udp_port})
ar.TCP_PORTS = [tcp_port]
ar.UDP_PORTS = [udp_port]

def echo_tcp(conn):
    with conn:
        try:
            conn.sendall(b"host:" + conn.recv(4096))
        except OSError:
            pass

def accept_tcp():
    while True:
        conn, _ = target_tcp.accept()
        threading.Thread(target=echo_tcp, args=(conn,), daemon=True).start()

def echo_udp():
    while True:
        data, peer = target_udp.recvfrom(65535)
        target_udp.sendto(b"host:" + data, peer)

threading.Thread(target=accept_tcp, daemon=True).start()
threading.Thread(target=echo_udp, daemon=True).start()
relay = ar.Relay(b"test-relay-token-at-least-24-characters", "127.0.0.2")
threading.Thread(target=relay.serve, daemon=True).start()
agent = ar.Agent("127.0.0.2", b"test-relay-token-at-least-24-characters", "127.0.0.1", None)
threading.Thread(target=agent.run, daemon=True).start()
deadline = time.time() + 18
while time.time() < deadline:
    with relay.lock:
        ready = relay.control is not None and relay.agent_udp is not None
    if ready:
        pathlib.Path(sys.argv[2]).write_text(json.dumps({
            "tcp": tcp_port, "udp": udp_port, "control": ar.CONTROL_PORT, "tunnel": ar.TUNNEL_PORT
        }), encoding="utf-8")
        break
    time.sleep(0.1)
else:
    raise SystemExit("relay host agent did not become ready")
sys.stdin.readline()
os._exit(0)
'''


class PublicRelayTransportTest(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.temp = tempfile.TemporaryDirectory(prefix="anti-revival-relay-test-")
        root = Path(cls.temp.name)
        worker = root / "relay_worker.py"
        cls.ready_file = root / "ready.json"
        worker.write_text(WORKER, encoding="utf-8")
        cls.process = subprocess.Popen(
            [sys.executable, "-u", str(worker), str(RELAY_SOURCE.parent), str(cls.ready_file)],
            stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", bufsize=1,
        )
        deadline = time.time() + 22
        while time.time() < deadline and not cls.ready_file.exists():
            if cls.process.poll() is not None:
                error = cls.process.stderr.read() if cls.process.stderr else ""
                raise RuntimeError(f"relay worker exited before ready: {error}")
            time.sleep(0.1)
        if not cls.ready_file.exists():
            cls.process.kill()
            raise TimeoutError("relay worker did not become ready")
        cls.ports = json.loads(cls.ready_file.read_text(encoding="utf-8"))

    @classmethod
    def tearDownClass(cls) -> None:
        if cls.process.poll() is None:
            try:
                cls.process.stdin.write("stop\n")
                cls.process.stdin.flush()
                cls.process.wait(timeout=5)
            except (OSError, subprocess.TimeoutExpired):
                cls.process.kill()
                cls.process.wait(timeout=5)
        cls.temp.cleanup()

    def test_tcp_guest_stream_reaches_host_and_returns_data(self) -> None:
        with socket.create_connection(("127.0.0.2", self.ports["tcp"]), timeout=5) as guest:
            guest.settimeout(5)
            guest.sendall(b"fifa20-bridge")
            self.assertEqual(b"host:fifa20-bridge", guest.recv(4096))

    def test_udp_guest_datagram_reaches_host_and_returns_data(self) -> None:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as guest:
            guest.bind(("127.0.0.2", 0))
            guest.settimeout(2)
            message = b"fifa20-gameplay"
            deadline = time.time() + 8
            while True:
                guest.sendto(message, ("127.0.0.2", self.ports["udp"]))
                try:
                    response, _ = guest.recvfrom(4096)
                    break
                except socket.timeout:
                    if time.time() >= deadline:
                        raise
            self.assertEqual(b"host:" + message, response)


if __name__ == "__main__":
    unittest.main(verbosity=2)
