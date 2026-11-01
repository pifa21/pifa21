from __future__ import annotations

import ipaddress
import logging
import socket
import threading
import time
from dataclasses import dataclass, field
from typing import Callable, Mapping

log = logging.getLogger("localfut20")


class GameplayRelayError(RuntimeError):
    pass


class GameplayRelayCapacityError(GameplayRelayError):
    pass


def advertised_address_for_player(peer_ip: str, relay_host: str, fallback_ip: str) -> str:
    """Choose the relay address this player can reach.

    ``relay_host`` is sent by the player's authenticated bridge and records the
    exact host address it dialed. Prefer it over the observed TCP peer address:
    NAT loopback can make an internet guest appear to come from the host's own
    gateway. When an older client omits that field, use the configured public
    relay address instead of keeping a stale per-player path. The host's own
    loopback connection is the one safe exception.
    """
    try:
        peer = ipaddress.ip_address(str(peer_ip or "").strip())
        if isinstance(peer, ipaddress.IPv6Address) and peer.ipv4_mapped is not None:
            peer = peer.ipv4_mapped
        if peer.is_loopback:
            return "127.0.0.1"
    except ValueError:
        pass

    try:
        candidate = ipaddress.ip_address(str(relay_host or "").strip())
        if candidate.version == 4 and not (candidate.is_loopback or candidate.is_unspecified or candidate.is_multicast):
            return str(candidate)
    except ValueError:
        pass

    try:
        fallback = ipaddress.ip_address(str(fallback_ip or "").strip())
        if fallback.version == 4 and not (fallback.is_unspecified or fallback.is_multicast):
            return str(fallback)
    except ValueError:
        pass
    return ""


@dataclass
class GameplayRelayAllocation:
    game_id: int
    player_ids: tuple[int, int]
    expected_ips: dict[int, str]
    advertised_ip: str
    sockets: dict[int, socket.socket]
    ports: dict[int, int]
    created_at: float
    last_activity: float
    endpoints: dict[int, tuple[str, int]] = field(default_factory=dict)
    endpoint_sockets: dict[int, socket.socket] = field(default_factory=dict)
    pending: dict[int, list[tuple[int, bytes, float]]] = field(default_factory=dict)
    pending_bytes: int = 0
    packets_received: int = 0
    packets_forwarded: int = 0
    bytes_forwarded: int = 0
    dropped_packets: int = 0
    closed: bool = False
    first_forwarded_sources: set[int] = field(default_factory=set)
    # Controlled NAT/public mapping rebinding.  A candidate is keyed per
    # authenticated persona and must repeat on that persona's dedicated ingress
    # socket before it can replace the previously verified public endpoint.
    nat_rebind_candidates: dict[int, tuple[str, int, int, float]] = field(default_factory=dict, repr=False)
    nat_rebind_count: int = 0
    lock: threading.RLock = field(default_factory=threading.RLock, repr=False)
    # [ODYSSEY-ONLINE] per-player advertised relay address: the address each player dialed to reach the host.
    advertised_ips: dict[int, str] = field(default_factory=dict)
    # FIFA 21 relay (2026-10-04): a player's UDP may leave from another address of the same network than its TCP.
    last_exact_source: dict[int, float] = field(default_factory=dict)
    network_sources: dict[int, str] = field(default_factory=dict)

    def endpoint_for(self, recipient_persona_id: int) -> tuple[str, int]:
        persona_id = int(recipient_persona_id)
        address = self.advertised_ips.get(persona_id) or self.advertised_ip
        return address, int(self.ports[persona_id])


class GameplayRelayManager:
    """Small payload-transparent two-player UDP relay.

    The relay intentionally does not parse FIFA packets or manufacture Blaze
    readiness.  It only projects a public server endpoint into GameSetup and
    forwards datagrams between the two authenticated players.  Native Blaze
    c4/k65/c4/k29 traffic remains the authority for game-state progression.
    """

    def __init__(
        self,
        *,
        enabled: bool,
        bind_address: str,
        advertised_ip: str,
        port_start: int,
        port_end: int,
        idle_timeout_seconds: float = 180.0,
        maximum_lifetime_seconds: float = 10800.0,
        maximum_pending_packets: int = 64,
        maximum_pending_bytes: int = 262144,
        maximum_packets_per_second: int = 2500,
        maximum_bytes_per_second: int = 8 * 1024 * 1024,
        enforce_source_ip: bool = True,
        allow_nat_rebind: bool = True,
        nat_rebind_confirm_packets: int = 3,
        nat_rebind_confirm_window_seconds: float = 2.0,
        event_observer: Callable[[dict], None] | None = None,
        network_prefix_bits: int = 16,
        exact_source_hold_seconds: float = 10.0,
        port_reuse_delay_seconds: float = 120.0,
    ) -> None:
        self.enabled = bool(enabled)
        self.bind_address = str(bind_address or "0.0.0.0")
        self.advertised_ip = str(advertised_ip or "")
        self.port_start = int(port_start)
        self.port_end = int(port_end)
        self.idle_timeout_seconds = float(idle_timeout_seconds)
        self.maximum_lifetime_seconds = float(maximum_lifetime_seconds)
        self.maximum_pending_packets = int(maximum_pending_packets)
        self.maximum_pending_bytes = int(maximum_pending_bytes)
        self.maximum_packets_per_second = int(maximum_packets_per_second)
        self.maximum_bytes_per_second = int(maximum_bytes_per_second)
        self.enforce_source_ip = bool(enforce_source_ip)
        self.allow_nat_rebind = bool(allow_nat_rebind)
        self.nat_rebind_confirm_packets = max(2, int(nat_rebind_confirm_packets))
        self.nat_rebind_confirm_window_seconds = max(0.25, float(nat_rebind_confirm_window_seconds))
        self.event_observer = event_observer
        # As the FIFA 21 relay: accept a player's datagrams from another address of its /16 while none come from its
        # Blaze address (a Cloudflare WARP or carrier-NAT player's UDP leaves from another address than its TCP; their
        # matches never started), and rest a released port pair before reuse (late datagrams of the old game).
        self.network_prefix_bits = max(8, min(32, int(network_prefix_bits)))
        self.exact_source_hold_seconds = float(exact_source_hold_seconds)
        self.port_reuse_delay_seconds = float(port_reuse_delay_seconds)
        self._resting_ports: dict[int, float] = {}
        self._allocations: dict[int, GameplayRelayAllocation] = {}
        self._used_ports: set[int] = set()
        self._lock = threading.RLock()
        self._stop = threading.Event()
        self._sweeper_started = False
        self._validate()

    def _observe(self, allocation: GameplayRelayAllocation, event: str, **fields: object) -> None:
        observer = self.event_observer
        if observer is None:
            return
        try:
            observer({"gameId": allocation.game_id, "event": event, **fields})
        except Exception:
            log.exception("[MATCH-RELAY] diagnostic observer failed gameId=%d", allocation.game_id)

    @property
    def active(self) -> bool:
        return self.enabled

    def _validate(self) -> None:
        if not self.enabled:
            return
        try:
            bind_ip = ipaddress.ip_address(self.bind_address)
            public_ip = ipaddress.ip_address(self.advertised_ip)
        except ValueError as exc:
            raise GameplayRelayError("gameplay relay addresses must be IPv4 literals") from exc
        if bind_ip.version != 4 or public_ip.version != 4 or public_ip.is_unspecified:
            raise GameplayRelayError("gameplay relay requires usable IPv4 addresses")
        if not (1024 <= self.port_start < self.port_end <= 65535):
            raise GameplayRelayError("invalid gameplay relay UDP port range")
        if self.port_end - self.port_start + 1 < 2:
            raise GameplayRelayError("gameplay relay requires at least two UDP ports")

    def start(self) -> int:
        """With the server, like FIFA 21's GameplayRelay: check the addresses, bind-test every UDP port of the range, start
        the sweeper and log GAMEPLAY RELAY READY. Returns how many matches fit at once (two ports each); raises
        GameplayRelayError when not one pair can be bound (another program holds the ports)."""
        if not self.enabled:
            return 0
        self._validate()
        free = 0
        for port in range(self.port_start, self.port_end + 1):
            sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                sock.bind((self.bind_address, port))
                free += 1
            except OSError:
                pass
            finally:
                sock.close()
        if free < 2:
            raise GameplayRelayError(f"no free UDP pair in {self.port_start}-{self.port_end} on {self.bind_address} "
                                     "(another program is using these ports)")
        if free < self.port_end - self.port_start + 1:
            log.warning("GAMEPLAY RELAY %d of the UDP ports %d-%d are in use by another program",
                        self.port_end - self.port_start + 1 - free, self.port_start, self.port_end)
        self._capacity = free // 2
        self._ensure_sweeper()
        return self._capacity

    def _ensure_sweeper(self) -> None:
        if not self.enabled or self._sweeper_started:
            return
        with self._lock:
            if self._sweeper_started:
                return
            self._sweeper_started = True
            threading.Thread(target=self._sweep_loop, name="FIFA20GameplayRelaySweep", daemon=True).start()
            log.info(
                "GAMEPLAY RELAY READY bind=%s advertised=%s udp=%d-%d capacity=%d games",
                self.bind_address, self.advertised_ip, self.port_start, self.port_end,
                getattr(self, "_capacity", (self.port_end - self.port_start + 1) // 2),
            )

    def allocation(self, game_id: int) -> GameplayRelayAllocation | None:
        with self._lock:
            return self._allocations.get(int(game_id))

    def update_expected_ip(self, game_id: int, persona_id: int, public_ip: str) -> bool:
        """Refresh one live relay identity from an authenticated bridge reconnect.

        V20 server.py already called this API, but gameplay_relay.py did not
        implement it.  That mismatch raised AttributeError inside bridge handler
        threads during live PRE_GAME and could leave the Blaze/relay state
        desynchronised.  The bridge session is authenticated, so it is safe to
        refresh only that persona's expected public IPv4.  If the address
        changed, discard the stale learned UDP endpoint and let the dedicated
        ingress socket relearn it; queued datagrams remain bounded by the
        existing pending limits.
        """
        if not self.enabled:
            return False
        try:
            address = ipaddress.ip_address(str(public_ip or ""))
        except ValueError:
            return False
        if address.version != 4 or address.is_unspecified:
            return False
        gid = int(game_id)
        pid = int(persona_id)
        with self._lock:
            allocation = self._allocations.get(gid)
        if allocation is None:
            return False
        with allocation.lock:
            if allocation.closed or pid not in allocation.player_ids:
                return False
            new_ip = str(address)
            old_ip = str(allocation.expected_ips.get(pid, "") or "")
            old_endpoint = allocation.endpoints.get(pid)
            allocation.expected_ips[pid] = new_ip
            allocation.nat_rebind_candidates.pop(pid, None)
            endpoint_reset = False
            if old_endpoint is not None and old_endpoint[0] != new_ip:
                allocation.endpoints.pop(pid, None)
                allocation.endpoint_sockets.pop(pid, None)
                allocation.first_forwarded_sources.discard(pid)
                endpoint_reset = True
            allocation.last_activity = time.monotonic()
        if old_ip != new_ip or endpoint_reset:
            log.warning(
                "[MATCH-RELAY] expected IP refreshed gameId=%d persona=%d old=%s new=%s staleEndpoint=%s reset=%s",
                gid, pid, old_ip or "<none>", new_ip, old_endpoint, endpoint_reset,
            )
            self._observe(
                allocation, "expected-ip-refreshed", personaId=pid,
                oldExpectedIp=old_ip, newExpectedIp=new_ip,
                oldEndpoint=old_endpoint, endpointReset=endpoint_reset,
            )
        return True

    def allocate(
        self,
        game_id: int,
        player_expected_ips: Mapping[int, str],
        player_advertised_ips: Mapping[int, str] | None = None,
    ) -> GameplayRelayAllocation | None:
        if not self.enabled:
            return None
        self._ensure_sweeper()
        ids = tuple(int(value) for value in player_expected_ips)
        if len(ids) != 2 or ids[0] == ids[1]:
            raise GameplayRelayError("gameplay relay requires exactly two distinct personas")
        expected: dict[int, str] = {}
        for persona_id in ids:
            value = str(player_expected_ips[persona_id] or "")
            if value:
                try:
                    address = ipaddress.ip_address(value)
                except ValueError as exc:
                    raise GameplayRelayError(f"invalid player public IPv4 for {persona_id}") from exc
                if address.version != 4 or address.is_unspecified:
                    raise GameplayRelayError(f"invalid player public IPv4 for {persona_id}")
                expected[persona_id] = str(address)
            else:
                expected[persona_id] = ""

        with self._lock:
            existing = self._allocations.get(int(game_id))
            if existing is not None:
                return existing
            ports_and_sockets: list[tuple[int, socket.socket]] = []
            try:
                rest_now = time.monotonic()
                self._resting_ports = {port: at for port, at in self._resting_ports.items()
                                       if rest_now - at < self.port_reuse_delay_seconds}
                for port in range(self.port_start, self.port_end + 1):
                    if port in self._used_ports or port in self._resting_ports:
                        continue
                    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
                    try:
                        sock.bind((self.bind_address, port))
                    except OSError:
                        sock.close()
                        continue
                    sock.settimeout(1.0)
                    ports_and_sockets.append((port, sock))
                    if len(ports_and_sockets) == 2:
                        break
                if len(ports_and_sockets) != 2:
                    raise GameplayRelayCapacityError(
                        f"no free UDP relay pair in {self.port_start}-{self.port_end}"
                    )
                ports = {ids[i]: ports_and_sockets[i][0] for i in range(2)}
                sockets = {ids[i]: ports_and_sockets[i][1] for i in range(2)}
                now = time.monotonic()
                allocation = GameplayRelayAllocation(
                    game_id=int(game_id),
                    player_ids=(ids[0], ids[1]),
                    expected_ips=expected,
                    advertised_ip=self.advertised_ip,
                    sockets=sockets,
                    ports=ports,
                    created_at=now,
                    last_activity=now,
                    pending={ids[0]: [], ids[1]: []},
                    advertised_ips={
                        persona_id: str((player_advertised_ips or {}).get(persona_id, "") or "")
                        for persona_id in ids
                    },
                )
                self._allocations[int(game_id)] = allocation
                self._used_ports.update(ports.values())
            except Exception:
                for _, sock in ports_and_sockets:
                    try:
                        sock.close()
                    except OSError:
                        pass
                raise

        for persona_id in allocation.player_ids:
            threading.Thread(
                target=self._receive_loop,
                args=(allocation, persona_id),
                name=f"FIFA20Relay-{game_id}-{persona_id}",
                daemon=True,
            ).start()
        log.warning(
            "[MATCH-RELAY] allocated gameId=%d A=%d@%s:%d B=%d@%s:%d expectedPublic=%s",
            allocation.game_id,
            allocation.player_ids[0], *allocation.endpoint_for(allocation.player_ids[0]),
            allocation.player_ids[1], *allocation.endpoint_for(allocation.player_ids[1]),
            allocation.expected_ips,
        )
        self._observe(allocation, "allocated", playerIds=list(allocation.player_ids),
                      advertisedPorts=dict(allocation.ports))
        return allocation

    def release(self, game_id: int, reason: str = "cleanup") -> None:
        with self._lock:
            allocation = self._allocations.pop(int(game_id), None)
            if allocation is None:
                return
            self._used_ports.difference_update(allocation.ports.values())
            released_at = time.monotonic()
            for port in allocation.ports.values():
                self._resting_ports[port] = released_at
        with allocation.lock:
            allocation.closed = True
            for sock in allocation.sockets.values():
                try:
                    sock.close()
                except OSError:
                    pass
        log.info(
            "[MATCH-RELAY] released gameId=%d reason=%s rx=%d tx=%d bytes=%d drop=%d",
            allocation.game_id, reason, allocation.packets_received,
            allocation.packets_forwarded, allocation.bytes_forwarded,
            allocation.dropped_packets,
        )
        self._observe(allocation, "released", reason=reason,
                      rx=allocation.packets_received, tx=allocation.packets_forwarded,
                      drop=allocation.dropped_packets, bytesForwarded=allocation.bytes_forwarded)

    def stop(self) -> None:
        self._stop.set()
        with self._lock:
            ids = list(self._allocations)
        for game_id in ids:
            self.release(game_id, "server-stop")

    def _receive_loop(self, allocation: GameplayRelayAllocation, source_id: int) -> None:
        sock = allocation.sockets[source_id]
        packet_window_started = time.monotonic()
        packet_count = 0
        byte_count = 0
        while not self._stop.is_set():
            try:
                data, endpoint = sock.recvfrom(65535)
            except socket.timeout:
                if allocation.closed:
                    return
                continue
            except OSError:
                return
            now = time.monotonic()
            if now - packet_window_started >= 1.0:
                packet_window_started = now
                packet_count = 0
                byte_count = 0
            packet_count += 1
            byte_count += len(data)
            if packet_count > self.maximum_packets_per_second or byte_count > self.maximum_bytes_per_second:
                with allocation.lock:
                    allocation.dropped_packets += 1
                continue
            actual_source_id = int(source_id)
            expected_ip = allocation.expected_ips.get(actual_source_id, "")
            if expected_ip and endpoint[0] == expected_ip:
                allocation.last_exact_source[actual_source_id] = now
            elif self.enforce_source_ip and expected_ip and self._same_network_source(
                    allocation, actual_source_id, expected_ip, endpoint[0], now):
                expected_ip = endpoint[0]   # accepted as this player's: skip the foreign-source checks below

            if self.enforce_source_ip and expected_ip and endpoint[0] != expected_ip:
                matches = [
                    int(persona_id)
                    for persona_id, public_ip in allocation.expected_ips.items()
                    if public_ip and public_ip == endpoint[0]
                ]

                if len(matches) == 1:
                    # Preserve the existing cross-ingress remap behavior when the
                    # packet unambiguously carries the other authenticated
                    # player's already-known public address.
                    actual_source_id = matches[0]
                    with allocation.lock:
                        first_remap = actual_source_id not in allocation.endpoints
                    if first_remap:
                        log.warning(
                            "[MATCH-RELAY] remapped source gameId=%d ingressPersona=%d actualPersona=%d got=%s:%d ingress=%d",
                            allocation.game_id,
                            source_id,
                            actual_source_id,
                            endpoint[0],
                            endpoint[1],
                            allocation.ports[source_id],
                        )
                else:
                    # FIFA/consumer NATs can legitimately replace an established
                    # public UDP mapping mid-PRE_GAME (and even after a bridge
                    # reconnect).  Do not disable source-IP enforcement: only
                    # accept a new mapping on this persona's dedicated ingress
                    # after the identity was already established and the exact
                    # new ip:port repeats several times inside a short window.
                    accepted_rebind = False
                    old_endpoint: tuple[str, int] | None = None
                    if self.allow_nat_rebind:
                        other_id = next(
                            value for value in allocation.player_ids if value != actual_source_id
                        )
                        with allocation.lock:
                            old_endpoint = allocation.endpoints.get(actual_source_id)
                            other_endpoint = allocation.endpoints.get(other_id)
                            identity_established = (
                                old_endpoint is not None
                                and actual_source_id in allocation.first_forwarded_sources
                            )
                            conflicts_with_peer = (
                                (other_endpoint is not None and endpoint == other_endpoint)
                                or (
                                    allocation.expected_ips.get(other_id, "")
                                    and endpoint[0] == allocation.expected_ips.get(other_id, "")
                                )
                            )
                            candidate = allocation.nat_rebind_candidates.get(actual_source_id)
                            if (identity_established and not conflicts_with_peer):
                                if (candidate is not None
                                        and candidate[0] == endpoint[0]
                                        and candidate[1] == endpoint[1]
                                        and now - candidate[3] <= self.nat_rebind_confirm_window_seconds):
                                    count = candidate[2] + 1
                                    started = candidate[3]
                                else:
                                    count = 1
                                    started = now
                                allocation.nat_rebind_candidates[actual_source_id] = (
                                    endpoint[0], endpoint[1], count, started
                                )
                                if count >= self.nat_rebind_confirm_packets:
                                    allocation.expected_ips[actual_source_id] = endpoint[0]
                                    allocation.nat_rebind_candidates.pop(actual_source_id, None)
                                    allocation.nat_rebind_count += 1
                                    accepted_rebind = True
                            else:
                                allocation.nat_rebind_candidates.pop(actual_source_id, None)

                    if accepted_rebind:
                        log.warning(
                            "[MATCH-RELAY] NAT rebind accepted gameId=%d persona=%d oldExpected=%s oldEndpoint=%s newEndpoint=%s:%d confirmations=%d ingress=%d",
                            allocation.game_id, actual_source_id, expected_ip, old_endpoint,
                            endpoint[0], endpoint[1], self.nat_rebind_confirm_packets,
                            allocation.ports[source_id],
                        )
                        self._observe(
                            allocation, "nat-rebind", personaId=actual_source_id,
                            oldExpectedIp=expected_ip, oldEndpoint=old_endpoint,
                            newEndpoint=endpoint, confirmations=self.nat_rebind_confirm_packets,
                        )
                    else:
                        with allocation.lock:
                            allocation.dropped_packets += 1
                            candidate = allocation.nat_rebind_candidates.get(actual_source_id)
                            confirmations = int(candidate[2]) if candidate is not None else 0
                        log.warning(
                            "[MATCH-RELAY] rebind candidate gameId=%d ingressPersona=%d got=%s:%d expectedIp=%s confirmations=%d/%d",
                            allocation.game_id, source_id, endpoint[0], endpoint[1], expected_ip,
                            confirmations, self.nat_rebind_confirm_packets,
                        )
                        continue

            self._handle_datagram(
                allocation,
                actual_source_id,
                bytes(data),
                endpoint,
                now,
                ingress_socket=sock,
                ingress_port=allocation.ports[source_id],
            )

    def _same_network_source(self, allocation: GameplayRelayAllocation, persona_id: int, expected_ip: str,
                             source_ip: str, now: float) -> bool:
        """A datagram on this player's own relay port from another address of its network: accepted while nothing came
        from its exact address for exact_source_hold_seconds, and never when it is the other player's address."""
        try:
            network = ipaddress.ip_network(f"{expected_ip}/{self.network_prefix_bits}", strict=False)
            if ipaddress.ip_address(source_ip) not in network:
                return False
        except ValueError:
            return False
        if any(ip == source_ip for pid, ip in allocation.expected_ips.items() if pid != persona_id):
            return False
        if now - allocation.last_exact_source.get(persona_id, -1e9) < self.exact_source_hold_seconds:
            return False
        if allocation.network_sources.get(persona_id) != source_ip:
            allocation.network_sources[persona_id] = source_ip
            log.warning("[MATCH-RELAY] same-network source accepted gameId=%d persona=%d blaze=%s udp=%s",
                        allocation.game_id, persona_id, expected_ip, source_ip)
            self._observe(allocation, "same-network-source", personaId=persona_id, expectedIp=expected_ip,
                          sourceIp=source_ip)
        return True

    def _handle_datagram(
        self,
        allocation: GameplayRelayAllocation,
        source_id: int,
        data: bytes,
        endpoint: tuple[str, int],
        now: float,
        *,
        ingress_socket: socket.socket,
        ingress_port: int,
    ) -> None:
        target_id = next(value for value in allocation.player_ids if value != source_id)
        sends: list[tuple[socket.socket, tuple[str, int], bytes, int]] = []
        with allocation.lock:
            if allocation.closed:
                return
            first_endpoint = source_id not in allocation.endpoints
            allocation.endpoints[source_id] = endpoint
            allocation.endpoint_sockets[source_id] = ingress_socket
            allocation.last_activity = now
            allocation.packets_received += 1
            if first_endpoint:
                log.warning(
                    "[MATCH-RELAY] learned endpoint gameId=%d persona=%d endpoint=%s:%d ingress=%d",
                    allocation.game_id, source_id, endpoint[0], endpoint[1], ingress_port,
                )

            pending_for_source = allocation.pending[source_id]
            if pending_for_source:
                for _queued_source, queued_data, _stamp in pending_for_source:
                    send_socket = allocation.endpoint_sockets.get(
                        source_id, allocation.sockets[source_id]
                    )
                    sends.append((send_socket, endpoint, queued_data, _queued_source))
                    allocation.pending_bytes -= len(queued_data)
                pending_for_source.clear()

            target_endpoint = allocation.endpoints.get(target_id)
            if target_endpoint is None:
                target_queue = allocation.pending[target_id]
                if (
                    len(target_queue) >= self.maximum_pending_packets
                    or allocation.pending_bytes + len(data) > self.maximum_pending_bytes
                ):
                    allocation.dropped_packets += 1
                else:
                    target_queue.append((source_id, data, now))
                    allocation.pending_bytes += len(data)
            else:
                send_socket = allocation.endpoint_sockets.get(
                    target_id, allocation.sockets[target_id]
                )
                sends.append((send_socket, target_endpoint, data, source_id))

        if first_endpoint:
            self._observe(allocation, "endpoint-learned", personaId=source_id,
                          ingressPort=ingress_port, endpointPort=endpoint[1])

        for send_socket, target_endpoint, payload, forwarded_source in sends:
            try:
                sent = send_socket.sendto(payload, target_endpoint)
            except OSError:
                with allocation.lock:
                    allocation.dropped_packets += 1
                continue
            with allocation.lock:
                allocation.packets_forwarded += 1
                allocation.bytes_forwarded += sent
                first_forwarded = forwarded_source not in allocation.first_forwarded_sources
                if first_forwarded:
                    allocation.first_forwarded_sources.add(forwarded_source)
                rx, tx, drop = (allocation.packets_received,
                                allocation.packets_forwarded, allocation.dropped_packets)
            if first_forwarded:
                self._observe(allocation, "first-forward", sourcePersonaId=forwarded_source,
                              destinationPersonaId=next(value for value in allocation.player_ids
                                                        if value != forwarded_source),
                              bytes=sent, rx=rx, tx=tx, drop=drop)

    def _sweep_loop(self) -> None:
        while not self._stop.wait(1.0):
            now = time.monotonic()
            with self._lock:
                expired = [
                    (game_id, "idle-timeout" if now - allocation.last_activity >= self.idle_timeout_seconds else "maximum-lifetime")
                    for game_id, allocation in self._allocations.items()
                    if (
                        now - allocation.last_activity >= self.idle_timeout_seconds
                        or now - allocation.created_at >= self.maximum_lifetime_seconds
                    )
                ]
            for game_id, reason in expired:
                self.release(game_id, reason)
