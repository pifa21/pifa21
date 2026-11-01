"""Best-effort, asynchronous GameManager observation; never part of game logic."""

from __future__ import annotations

import datetime as dt
import itertools
import json
import logging
import os
import queue
import threading
from pathlib import Path
from typing import Any, Callable


log = logging.getLogger("localfut20")


class GameManagerTrace:
    def __init__(
        self, directory: Path, decode: Callable[[bytes], Any],
        *, per_game: bool = False, experiment_id: str = "BASELINE",
    ) -> None:
        self.path = directory / f"gamemanager-events-{os.getpid()}.jsonl"
        self.directory = directory
        self.decode = decode
        self.per_game = per_game
        self.experiment_id = experiment_id
        self._games: dict[int, dict[str, Any]] = {}
        self._pending_search: dict[int, list[dict[str, Any]]] = {}
        self.events: queue.Queue[tuple[dict[str, Any], bytes] | threading.Event] = queue.Queue(maxsize=65536)
        self.sequence = itertools.count(1)
        self._start_lock = threading.Lock()
        self._started = False
        self.dropped = 0

    @staticmethod
    def timestamp() -> str:
        return dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds")

    def next_id(self) -> str:
        return f"{os.getpid()}-{next(self.sequence)}"

    def submit(self, record: dict[str, Any], payload: bytes) -> None:
        try:
            if not self._started:
                with self._start_lock:
                    if not self._started:
                        threading.Thread(
                            target=self._write_loop, name="GameManagerTrace", daemon=True
                        ).start()
                        self._started = True
            self.events.put_nowait((record, payload))
        except Exception:
            self.dropped += 1
            log.exception("GameManager trace enqueue failed dropped=%d", self.dropped)

    def observe_relay(self, event: dict[str, Any]) -> None:
        if not self.per_game:
            return
        now = self.timestamp()
        self.submit({
            "eventId": self.next_id(), "phase": "observation",
            "timestamp": now, "epochMilliseconds": int(dt.datetime.now(dt.timezone.utc).timestamp() * 1000),
            "direction": "relay", "component": None, "command": None,
            "packetGameId": event.get("gameId"), "relayEvent": event,
        }, b"")

    def observe_pairing(
        self, game_id: int, persona_ids: list[int], host_persona_id: int
    ) -> None:
        """Record the assignment boundary outside the FIRE2 payload path."""
        if not self.per_game:
            return
        now = self.timestamp()
        self.submit({
            "eventId": self.next_id(), "phase": "observation",
            "timestamp": now,
            "epochMilliseconds": int(dt.datetime.now(dt.timezone.utc).timestamp() * 1000),
            "direction": "server", "component": 4, "command": None,
            "packetGameId": int(game_id), "lifecycleEvent": "paired",
            "personaIds": sorted(int(value) for value in persona_ids),
            "hostPersonaId": int(host_persona_id),
        }, b"")

    def _write_loop(self) -> None:
        while True:
            item = self.events.get()
            try:
                if isinstance(item, threading.Event):
                    item.set()
                    continue
                record, payload = item
                try:
                    record["decodedTdf"] = self.decode(payload)
                except Exception as exc:
                    record["decodeError"] = repr(exc)
                with self.path.open("a", encoding="utf-8") as output:
                    output.write(json.dumps(record, separators=(",", ":"), sort_keys=True) + "\n")
                if self.per_game:
                    self._record_game_event(record)
            except Exception:
                self.dropped += 1
                log.exception("GameManager trace write failed dropped=%d", self.dropped)
            finally:
                self.events.task_done()

    @staticmethod
    def _field(fields: Any, tag: str) -> Any:
        if not isinstance(fields, list):
            return None
        for field in fields:
            if isinstance(field, dict) and field.get("tag") == tag:
                return field.get("value")
        return None

    @staticmethod
    def _redact(value: Any) -> Any:
        """Keep GameManager diagnostics free of credential-shaped fields."""
        if isinstance(value, list):
            return [GameManagerTrace._redact(item) for item in value]
        if isinstance(value, dict):
            name = str(value.get("tag", value.get("key", ""))).upper()
            if any(secret in name for secret in ("TOKEN", "PASS", "ENCR", "SECRET")):
                return {**value, "value": "[redacted]"}
            return {key: GameManagerTrace._redact(item) for key, item in value.items()}
        return value

    def _record_game_event(self, record: dict[str, Any]) -> None:
        persona = record.get("personaId")
        command = record.get("command")
        if command == 16 and persona is not None:
            recent = self._pending_search.setdefault(int(persona), [])
            recent.append(record)
            del recent[:-2]
        game_id = (
            record.get("packetGameId")
            or (record.get("after") or {}).get("gameId")
            or (record.get("before") or {}).get("gameId")
        )
        if game_id is None:
            return
        game_id = int(game_id)
        game = self._games.get(game_id)
        if game is None:
            game = {
                "version": "FIFA20_MATCHMAKING_DIAGNOSTIC_1.0.36",
                "experimentId": self.experiment_id,
                "gameId": game_id,
                "events": [],
                "gameSetupByPersona": {},
                "leaveRequests": [],
                "pendingRequestedState": None,
                "stateRequests": [],
                "notifications": [],
            }
            self._games[game_id] = game
            cutoff = int(record.get("epochMilliseconds", 0)) - 120000
            for recent in self._pending_search.values():
                for search in recent:
                    if int(search.get("epochMilliseconds", 0)) >= cutoff:
                        game["events"].append(self._redact(search))
        if not any(
            item.get("eventId") == record.get("eventId") and item.get("phase") == record.get("phase")
            for item in game["events"][-5:]
        ):
            game["events"].append(self._redact(record))
        snapshot = record.get("after") or record.get("before") or {}
        if record.get("lifecycleEvent") == "paired":
            game.setdefault("pairedAt", record.get("timestamp"))
            game["personaIds"] = record.get("personaIds", [])
            game["hostPersonaId"] = record.get("hostPersonaId")
        if record.get("direction") == "relay":
            relay_event = record.get("relayEvent") or {}
            relay_name = relay_event.get("event")
            if relay_name == "allocated":
                game["relayAllocation"] = self._redact({
                    **relay_event, "timestamp": record.get("timestamp")
                })
            elif relay_name == "endpoint-learned":
                learned = game.setdefault("learnedEndpoints", {})
                learned[str(relay_event.get("personaId"))] = self._redact({
                    **relay_event, "timestamp": record.get("timestamp")
                })
            elif relay_name == "first-forward":
                forwarded = game.setdefault("firstForwardByDirection", {})
                key = f"{relay_event.get('sourcePersonaId')}->{relay_event.get('destinationPersonaId')}"
                forwarded.setdefault(key, self._redact({
                    **relay_event, "timestamp": record.get("timestamp")
                }))
            if relay_event.get("event") == "released":
                game["relay"] = {key: relay_event.get(key) for key in ("rx", "tx", "drop", "bytesForwarded")}
        else:
            if "preCleanupSnapshot" not in game:
                game["serverGameState"] = snapshot.get("gameState")
                game["meshState"] = {
                    "endpointInit": snapshot.get("meshEndpointInit", []),
                    "directedEdges": snapshot.get("meshDirectedEdges", []),
                }
            game["relay"] = snapshot.get("relay", game.get("relay"))
        if command == 3 and record.get("direction") == "client-to-server":
            game["pendingRequestedState"] = self._field(record.get("decodedTdf"), "GSTA")
            if record.get("phase") == "before":
                game["stateRequests"].append({
                    "personaId": persona,
                    "timestamp": record.get("timestamp"),
                    "requestedState": game["pendingRequestedState"],
                    "serverStateBefore": snapshot.get("gameState"),
                })
        if command == 20 and record.get("direction") == "server-to-client" and record.get("phase") == "before":
            game["gameSetupByPersona"][str(persona)] = self._redact(record.get("decodedTdf"))
        if command == 20 and record.get("direction") == "server-to-client" and record.get("phase") == "after":
            sent = game.setdefault("gameSetupSentAtByPersona", {})
            sent[str(persona)] = {
                "timestamp": record.get("timestamp"),
                "rawPacketFile": record.get("rawPacketFile"),
                "outcome": record.get("outcome"),
            }
        if (
            record.get("direction") == "server-to-client"
            and record.get("phase") == "before"
            and command is not None
        ):
            game["notifications"].append({
                "timestamp": record.get("timestamp"),
                "personaId": persona,
                "command": command,
                "label": record.get("label"),
                "decodedTdf": self._redact(record.get("decodedTdf")),
            })
        endpoints = set(snapshot.get("meshEndpointInit", []))
        edges = {tuple(edge) for edge in snapshot.get("meshDirectedEdges", [])}
        roster = set(game.get("personaIds", []))
        if not roster and len(endpoints) == 2:
            roster = endpoints
        required_edges = {
            (source, target) for source in roster for target in roster if source != target
        }
        if (
            roster
            and roster.issubset(endpoints)
            and required_edges.issubset(edges)
            and "fullMeshAt" not in game
        ):
            game["fullMeshAt"] = record.get("timestamp")
            game["fullMeshSnapshot"] = self._redact(snapshot)
        if command == 22 and record.get("direction") == "client-to-server" and record.get("phase") == "before":
            game["lastStateBeforeLeave"] = snapshot.get("gameState")
            game["preCleanupSnapshot"] = self._redact(snapshot)
            game["leaveRequests"].append({
                "personaId": persona,
                "timestamp": record.get("timestamp"),
                "decodedTdf": self._redact(record.get("decodedTdf")),
            })
        # The stream JSONL keeps every telemetry frame. Rewriting a large
        # per-game JSON file for each high-frequency c4/k171 is unnecessary.
        if command == 171:
            return
        game["updatedAt"] = self.timestamp()
        target = self.directory / f"match-trace-{game_id}.json"
        temporary = target.with_name(f".{target.name}.{os.getpid()}.tmp")
        with temporary.open("w", encoding="utf-8") as output:
            json.dump(game, output, separators=(",", ":"), sort_keys=True)
        os.replace(temporary, target)

    def flush(self, timeout: float = 2.0) -> bool:
        if not self._started:
            return True
        marker = threading.Event()
        try:
            self.events.put_nowait(marker)
        except queue.Full:
            log.error("GameManager trace flush queue full dropped=%d", self.dropped)
            return False
        return marker.wait(timeout)
