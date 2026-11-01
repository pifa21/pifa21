"""FIFA 20 gameplay relay with real UDP sockets on loopback: datagrams cross between the two players, a player whose UDP
leaves from another address of its network is accepted (FIFA 21 relay rule), a stranger is not, and a released port
pair rests before another game gets it. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import socket
import sys
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "localfut20"))
import gameplay_relay  # noqa: E402

A, B = 1000000001, 1000000002


def udp(address: str = "127.0.0.1") -> socket.socket:
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind((address, 0))
    sock.settimeout(2)
    return sock


class Relay(unittest.TestCase):
    def setUp(self):
        self.relay = gameplay_relay.GameplayRelayManager(
            enabled=True, bind_address="127.0.0.1", advertised_ip="127.0.0.1", port_start=39100, port_end=39109)

    def tearDown(self):
        self.relay.stop()

    def test_start_checks_ports_like_fifa21(self):
        self.assertEqual(self.relay.start(), 5)                      # 10 free ports: 5 matches
        busy = [socket.socket(socket.AF_INET, socket.SOCK_DGRAM) for _ in range(9)]
        try:
            for i, sock in enumerate(busy):
                sock.bind(("127.0.0.1", 39130 + i))
            taken = gameplay_relay.GameplayRelayManager(
                enabled=True, bind_address="127.0.0.1", advertised_ip="127.0.0.1", port_start=39130, port_end=39139)
            with self.assertRaises(gameplay_relay.GameplayRelayError):
                taken.start()                                        # one free port is not a pair
        finally:
            for sock in busy:
                sock.close()

    def test_gameplay_crosses_both_ways(self):
        game = self.relay.allocate(77, {A: "127.0.0.1", B: "127.0.0.1"})
        a, b = udp(), udp()
        a_relay, b_relay = game.endpoint_for(A), game.endpoint_for(B)
        b.sendto(b"hello-from-b", b_relay)          # B's endpoint is learned first
        time.sleep(0.2)
        a.sendto(b"hello-from-a", a_relay)
        self.assertEqual(b"hello-from-a", b.recvfrom(100)[0])
        a.recvfrom(100)                             # B's first datagram, queued until A was known
        for i in range(50):                          # a burst both ways
            a.sendto(b"a%d" % i, a_relay)
            b.sendto(b"b%d" % i, b_relay)
        got_b = {b.recvfrom(100)[0] for _ in range(50)}
        got_a = {a.recvfrom(100)[0] for _ in range(50)}
        self.assertEqual({b"a%d" % i for i in range(50)}, got_b)
        self.assertEqual({b"b%d" % i for i in range(50)}, got_a)
        a.close(); b.close()

    def test_internet_guest_behind_hairpin_nat_keeps_the_public_relay_route(self):
        # The host router rewrites the guest's TCP peer to its own gateway, but
        # the authenticated bridge reports the public address the guest dialed.
        peer_ip = "10.0.0.138"
        public_ip = "149.106.245.194"
        chosen = gameplay_relay.advertised_address_for_player(peer_ip, public_ip, public_ip)
        game = self.relay.allocate(
            82,
            {A: "127.0.0.1", B: peer_ip},
            {A: "127.0.0.1", B: chosen},
        )
        self.assertEqual((public_ip, game.ports[B]), game.endpoint_for(B))

    def test_lan_address_is_used_when_that_is_the_address_the_guest_dialed(self):
        lan_ip = "10.0.0.12"
        self.assertEqual(
            lan_ip,
            gameplay_relay.advertised_address_for_player("10.0.0.25", lan_ip, "149.106.245.194"),
        )

    def test_loopback_host_route_and_missing_route_fallback(self):
        public_ip = "149.106.245.194"
        self.assertEqual(
            "127.0.0.1",
            gameplay_relay.advertised_address_for_player("127.0.0.1", public_ip, public_ip),
        )
        self.assertEqual(
            public_ip,
            gameplay_relay.advertised_address_for_player("10.0.0.138", "", public_ip),
        )

    def test_same_network_source_is_accepted_but_not_a_stranger(self):
        # A's Blaze (TCP) address is 127.0.0.1, its UDP comes from 127.0.0.2 (same /16), as a WARP player's does.
        game = self.relay.allocate(78, {A: "127.0.0.1", B: "127.0.0.3"})
        a, b = udp("127.0.0.2"), udp("127.0.0.3")
        b.sendto(b"b-first", game.endpoint_for(B))
        time.sleep(0.2)
        a.sendto(b"from-warp-address", game.endpoint_for(A))
        self.assertEqual(b"from-warp-address", b.recvfrom(100)[0])
        self.assertIn(A, game.network_sources)
        # Another network is still refused on A's port.
        relay2 = gameplay_relay.GameplayRelayManager(
            enabled=True, bind_address="0.0.0.0", advertised_ip="127.0.0.1", port_start=39120, port_end=39129)
        try:
            game2 = relay2.allocate(79, {A: "10.20.30.40", B: "127.0.0.3"})
            c = udp("127.0.0.5")
            c.sendto(b"stranger", ("127.0.0.1", game2.ports[A]))
            time.sleep(0.3)
            self.assertNotIn(A, game2.endpoints)
            c.close()
        finally:
            relay2.stop()
        a.close(); b.close()

    def test_released_ports_rest_before_reuse(self):
        first = self.relay.allocate(80, {A: "127.0.0.1", B: "127.0.0.1"})
        ports = set(first.ports.values())
        self.relay.release(80, "test")
        second = self.relay.allocate(81, {A: "127.0.0.1", B: "127.0.0.1"})
        self.assertFalse(ports & set(second.ports.values()))


if __name__ == "__main__":
    unittest.main()
