"""Multi-user coordination primitives for FIFA 20 AntiRevival.

This module deliberately contains no guessed Blaze/GameManager packet layouts.
It owns authenticated identities, sessions, connection registration,
matchmaking, game lifecycle and idempotent results.  ``server.py`` remains the
FIFA protocol adapter and may only emit a GameManager packet after its exact
FIFA 20 shape has been captured and verified.
"""
from __future__ import annotations

import contextlib
import contextvars
import hashlib
import hmac
import ipaddress
import json
import os
import secrets
import sqlite3
import threading
import time
from dataclasses import asdict, dataclass, field
from enum import Enum
from pathlib import Path
from typing import Any, Callable, Iterator, Mapping, MutableMapping, Protocol


def _now() -> int:
    return int(time.time())


def _token(prefix: str) -> str:
    return prefix + secrets.token_urlsafe(32)


def _digest(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def hash_password(password: str, salt: bytes | None = None) -> str:
    if len(password) < 10:
        raise ValueError("password must contain at least 10 characters")
    salt = salt or secrets.token_bytes(16)
    derived = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, 240_000)
    return f"pbkdf2_sha256$240000${salt.hex()}${derived.hex()}"


def verify_password(password: str, encoded: str) -> bool:
    try:
        algorithm, rounds, salt_hex, expected_hex = encoded.split("$", 3)
        if algorithm != "pbkdf2_sha256":
            return False
        actual = hashlib.pbkdf2_hmac(
            "sha256", password.encode("utf-8"), bytes.fromhex(salt_hex), int(rounds)
        )
        return hmac.compare_digest(actual.hex(), expected_hex)
    except (TypeError, ValueError):
        return False


@dataclass(frozen=True)
class Account:
    account_id: str
    nucleus_id: int
    persona_id: int
    display_name: str
    club_id: int
    club_name: str
    club_abbr: str
    region: str = "global"
    skill_rating: int = 1000

    def config_overlay(self) -> dict[str, Any]:
        return {
            "test_account_id": self.account_id,
            "nucleus_id": self.nucleus_id,
            "persona_id": self.persona_id,
            "display_name": self.display_name,
            "club_id": self.club_id,
            "club_name": self.club_name,
            "club_abbr": self.club_abbr,
        }


@dataclass
class NetworkInfo:
    external_ip: str = ""
    external_port: int = 0
    internal_ip: str = ""
    internal_port: int = 0
    # Public TLS transport address observed by the bridge. Diagnostic only: it
    # is never accepted as identity and is not assumed to be a gameplay/NAT
    # endpoint because FIFA supplies no mapped port in the current capture.
    observed_bridge_ip: str = ""
    nat_type: int = 0
    qos_latency_ms: int = 0
    raw_tdf_hex: str = ""

    def validate(self) -> None:
        for value in (self.external_ip, self.internal_ip, self.observed_bridge_ip):
            if value:
                ipaddress.ip_address(value)
        for value in (self.external_port, self.internal_port):
            if not 0 <= int(value) <= 65535:
                raise ValueError("network port is outside 0..65535")

    def gameplay_external_endpoint(self) -> tuple[str, int] | None:
        """Return only an endpoint FIFA actually reported as externally usable.

        The authenticated bridge peer is transport evidence, not a DirtySDK
        gameplay endpoint: the bridge carries no mapped UDP port.  Keeping this
        distinction prevents one player's public TLS address from being
        advertised as another protocol's peer address.
        """
        if not self.external_ip or not self.external_port:
            return None
        address = ipaddress.ip_address(self.external_ip)
        if address.is_unspecified:
            return None
        return str(address), int(self.external_port)


@dataclass
class PlayerSession:
    session_id: str
    access_token: str
    fut_sid: str
    phishing_token: str
    account: Account
    created_at: int
    expires_at: int
    online: bool = True
    network: NetworkInfo = field(default_factory=NetworkInfo)
    game_id: int | None = None
    matchmaking_state: str = "IDLE"

    @property
    def persona_id(self) -> int:
        return self.account.persona_id


@dataclass
class BlazeConnectionContext:
    session: PlayerSession
    peer_ip: str
    peer_port: int
    socket: Any
    connected_at: int = field(default_factory=_now)
    send_lock: threading.RLock = field(default_factory=threading.RLock, repr=False)

    def send(self, data: bytes) -> None:
        with self.send_lock:
            self.socket.sendall(data)


_CURRENT_SESSION: contextvars.ContextVar[PlayerSession | None] = contextvars.ContextVar(
    "localfut20_player_session", default=None
)


def current_session() -> PlayerSession | None:
    return _CURRENT_SESSION.get()


@contextlib.contextmanager
def player_context(session: PlayerSession | None) -> Iterator[None]:
    marker = _CURRENT_SESSION.set(session)
    try:
        yield
    finally:
        _CURRENT_SESSION.reset(marker)


class SessionScopedConfig(MutableMapping[str, Any]):
    """Read-only-ish mapping which overlays only authenticated identity keys."""

    def __init__(self, base: dict[str, Any]):
        self.base = base

    def __getitem__(self, key: str) -> Any:
        session = current_session()
        if session is not None:
            overlay = session.account.config_overlay()
            if key in overlay:
                return overlay[key]
        return self.base[key]

    def __setitem__(self, key: str, value: Any) -> None:
        self.base[key] = value

    def __delitem__(self, key: str) -> None:
        del self.base[key]

    def __iter__(self):
        return iter(self.base)

    def __len__(self) -> int:
        return len(self.base)


class StateProxy:
    """Delegate every State operation to the current authenticated player."""

    def __init__(self, default_state: Any, resolver: Callable[[PlayerSession], Any]):
        object.__setattr__(self, "_default_state", default_state)
        object.__setattr__(self, "_resolver", resolver)

    def _target(self) -> Any:
        session = current_session()
        return self._default_state if session is None else self._resolver(session)

    def __getattr__(self, name: str) -> Any:
        return getattr(self._target(), name)

    def __setattr__(self, name: str, value: Any) -> None:
        setattr(self._target(), name, value)


class CoordinationRepository(Protocol):
    def ensure_local_account(self, account: Account, password_hash: str = "") -> None: ...
    def create_account(self, username: str, password_hash: str, display_name: str, region: str,
                       club_name: str | None = None, club_abbr: str | None = None) -> Account: ...
    def authenticate(self, username: str, password: str) -> Account | None: ...
    def find_account_by_username(self, username: str) -> Account | None: ...
    def accounts_by_display_name(self, display_name: str, include_disabled: bool = False) -> list[Account]: ...
    def enable_account(self, account_id: str) -> None: ...
    def save_session(self, session: PlayerSession) -> None: ...
    def resolve_session(self, credential: str) -> PlayerSession | None: ...
    def revoke_session(self, session_id: str) -> None: ...
    def allocate_ids(self) -> tuple[int, int]: ...
    def save_matchmaking(self, entry: "MatchmakingEntry") -> None: ...
    def remove_matchmaking(self, *persona_ids: int) -> None: ...
    def save_game(self, game: "GameSession") -> None: ...
    def save_result_once(self, result: "MatchResult") -> bool: ...


class SQLiteCoordinationRepository:
    """Transactional coordination database; player FUT databases stay intact."""

    def __init__(self, path: str | os.PathLike[str]):
        self.path = Path(path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.lock = threading.RLock()
        self._init()

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(self.path, timeout=30, isolation_level=None)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA busy_timeout=30000")
        return conn

    @contextlib.contextmanager
    def transaction(self) -> Iterator[sqlite3.Connection]:
        with self.lock:
            conn = self._connect()
            try:
                conn.execute("BEGIN IMMEDIATE")
                yield conn
                conn.commit()
            except Exception:
                conn.rollback()
                raise
            finally:
                conn.close()

    def _init(self) -> None:
        with self.transaction() as conn:
            conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS accounts(
                    account_id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE,
                    password_hash TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1,
                    created_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS personas(
                    persona_id INTEGER PRIMARY KEY, account_id TEXT NOT NULL UNIQUE,
                    nucleus_id INTEGER NOT NULL UNIQUE, display_name TEXT NOT NULL UNIQUE,
                    region TEXT NOT NULL DEFAULT 'global', skill_rating INTEGER NOT NULL DEFAULT 1000,
                    FOREIGN KEY(account_id) REFERENCES accounts(account_id)
                );
                CREATE TABLE IF NOT EXISTS clubs(
                    club_id INTEGER PRIMARY KEY, persona_id INTEGER NOT NULL UNIQUE,
                    club_name TEXT NOT NULL, club_abbr TEXT NOT NULL,
                    FOREIGN KEY(persona_id) REFERENCES personas(persona_id)
                );
                CREATE TABLE IF NOT EXISTS sessions(
                    session_id TEXT PRIMARY KEY, account_id TEXT NOT NULL,
                    persona_id INTEGER NOT NULL, access_token_hash TEXT NOT NULL UNIQUE,
                    fut_sid_hash TEXT NOT NULL UNIQUE, phishing_token_hash TEXT NOT NULL UNIQUE,
                    access_token TEXT NOT NULL, fut_sid TEXT NOT NULL, phishing_token TEXT NOT NULL,
                    created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL,
                    revoked_at INTEGER, network_json TEXT NOT NULL DEFAULT '{}',
                    FOREIGN KEY(account_id) REFERENCES accounts(account_id)
                );
                CREATE INDEX IF NOT EXISTS sessions_persona_active
                    ON sessions(persona_id, expires_at, revoked_at);
                CREATE TABLE IF NOT EXISTS matchmaking_entries(
                    persona_id INTEGER PRIMARY KEY, session_id TEXT NOT NULL,
                    mode TEXT NOT NULL, region TEXT NOT NULL, skill_rating INTEGER NOT NULL,
                    joined_at INTEGER NOT NULL, network_json TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS game_sessions(
                    game_id INTEGER PRIMARY KEY, reporting_id INTEGER NOT NULL UNIQUE,
                    mode TEXT NOT NULL, state TEXT NOT NULL, host_persona_id INTEGER NOT NULL,
                    created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS game_players(
                    game_id INTEGER NOT NULL, persona_id INTEGER NOT NULL, slot INTEGER NOT NULL,
                    connection_status TEXT NOT NULL, network_json TEXT NOT NULL,
                    PRIMARY KEY(game_id, persona_id), UNIQUE(game_id, slot),
                    FOREIGN KEY(game_id) REFERENCES game_sessions(game_id)
                );
                CREATE TABLE IF NOT EXISTS match_results(
                    game_id INTEGER PRIMARY KEY, reporting_id INTEGER NOT NULL UNIQUE,
                    player_a INTEGER NOT NULL, player_b INTEGER NOT NULL,
                    score_a INTEGER NOT NULL, score_b INTEGER NOT NULL,
                    dnf_persona_id INTEGER, submitted_by INTEGER NOT NULL,
                    completed_at INTEGER NOT NULL,
                    FOREIGN KEY(game_id) REFERENCES game_sessions(game_id)
                );
                CREATE TABLE IF NOT EXISTS counters(name TEXT PRIMARY KEY, value INTEGER NOT NULL);
                INSERT OR IGNORE INTO counters(name,value) VALUES('account',1000);
                INSERT OR IGNORE INTO counters(name,value) VALUES('nucleus',1000000000);
                INSERT OR IGNORE INTO counters(name,value) VALUES('persona',1000000000);
                INSERT OR IGNORE INTO counters(name,value) VALUES('club',1000);
                INSERT OR IGNORE INTO counters(name,value) VALUES('game',2000000000);
                INSERT OR IGNORE INTO counters(name,value) VALUES('reporting',3000000000);
                """
            )

    @staticmethod
    def _account_from_row(row: sqlite3.Row) -> Account:
        return Account(
            account_id=str(row["account_id"]), nucleus_id=int(row["nucleus_id"]),
            persona_id=int(row["persona_id"]), display_name=str(row["display_name"]),
            club_id=int(row["club_id"]), club_name=str(row["club_name"]),
            club_abbr=str(row["club_abbr"]), region=str(row["region"]),
            skill_rating=int(row["skill_rating"]),
        )

    def _account_query(self) -> str:
        return (
            "SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,"
            "c.club_id,c.club_name,c.club_abbr,a.password_hash FROM accounts a "
            "JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id "
        )

    def ensure_local_account(self, account: Account, password_hash: str = "") -> None:
        with self.transaction() as conn:
            conn.execute(
                "INSERT OR IGNORE INTO accounts(account_id,username,password_hash,created_at) VALUES(?,?,?,?)",
                (account.account_id, account.account_id.lower(), password_hash, _now()),
            )
            conn.execute(
                "INSERT OR IGNORE INTO personas(persona_id,account_id,nucleus_id,display_name,region,skill_rating) "
                "VALUES(?,?,?,?,?,?)",
                (account.persona_id, account.account_id, account.nucleus_id, account.display_name,
                 account.region, account.skill_rating),
            )
            conn.execute(
                "INSERT OR IGNORE INTO clubs(club_id,persona_id,club_name,club_abbr) VALUES(?,?,?,?)",
                (account.club_id, account.persona_id, account.club_name, account.club_abbr),
            )

    @staticmethod
    def _next(conn: sqlite3.Connection, name: str) -> int:
        row = conn.execute("SELECT value FROM counters WHERE name=?", (name,)).fetchone()
        value = int(row[0]) + 1
        conn.execute("UPDATE counters SET value=? WHERE name=?", (value, name))
        return value

    def create_account(self, username: str, password_hash: str, display_name: str, region: str,
                       club_name: str | None = None, club_abbr: str | None = None) -> Account:
        username = username.strip().lower()
        display_name = display_name.strip()
        if not (3 <= len(username) <= 64 and 3 <= len(display_name) <= 32):
            raise ValueError("username/display name length is invalid")
        club_name = (club_name if club_name is not None else f"{display_name} FC").strip()
        club_abbr = (club_abbr if club_abbr is not None else "".join(ch for ch in display_name.upper() if ch.isalnum())[:3].ljust(3, "X")).strip().upper()
        if not (3 <= len(club_name) <= 32 and 2 <= len(club_abbr) <= 5):
            raise ValueError("club name/short name length is invalid")
        with self.transaction() as conn:
            account_num = self._next(conn, "account")
            nucleus = self._next(conn, "nucleus")
            persona = self._next(conn, "persona")
            club = self._next(conn, "club")
            account_id = f"lf20-{account_num}"
            conn.execute(
                "INSERT INTO accounts(account_id,username,password_hash,created_at) VALUES(?,?,?,?)",
                (account_id, username, password_hash, _now()),
            )
            conn.execute(
                "INSERT INTO personas(persona_id,account_id,nucleus_id,display_name,region,skill_rating) "
                "VALUES(?,?,?,?,?,1000)", (persona, account_id, nucleus, display_name, region or "global"),
            )
            conn.execute(
                "INSERT INTO clubs(club_id,persona_id,club_name,club_abbr) VALUES(?,?,?,?)",
                (club, persona, club_name, club_abbr),
            )
        return Account(account_id, nucleus, persona, display_name, club, club_name, club_abbr,
                       region or "global", 1000)

    def authenticate(self, username: str, password: str) -> Account | None:
        conn = self._connect()
        try:
            row = conn.execute(
                self._account_query() + "WHERE a.username=? AND a.enabled=1", (username.strip().lower(),)
            ).fetchone()
            if row is None or not verify_password(password, str(row["password_hash"])):
                return None
            return self._account_from_row(row)
        finally:
            conn.close()

    def find_account_by_username(self, username: str) -> Account | None:
        conn = self._connect()
        try:
            row = conn.execute(
                self._account_query() + "WHERE a.username=? AND a.enabled=1",
                (username.strip().lower(),),
            ).fetchone()
            return self._account_from_row(row) if row else None
        finally:
            conn.close()

    def accounts_by_display_name(self, display_name: str, include_disabled: bool = False) -> list[Account]:
        """Anti Revival: every account whose persona has this name (case-insensitive), enabled first, then oldest.
        Disabled ones (old revoked guest passes) only with include_disabled: the name is still theirs."""
        conn = self._connect()
        try:
            rows = conn.execute(
                self._account_query() + "WHERE p.display_name=? COLLATE NOCASE" + ("" if include_disabled else " AND a.enabled=1")
                + " ORDER BY a.enabled DESC, a.created_at, a.account_id",
                (display_name.strip(),),
            ).fetchall()
            return [self._account_from_row(row) for row in rows]
        finally:
            conn.close()

    def enable_account(self, account_id: str) -> None:
        with self.transaction() as conn:
            conn.execute("UPDATE accounts SET enabled=1 WHERE account_id=?", (account_id,))

    def save_session(self, session: PlayerSession) -> None:
        with self.transaction() as conn:
            conn.execute(
                "INSERT INTO sessions(session_id,account_id,persona_id,access_token_hash,fut_sid_hash,"
                "phishing_token_hash,access_token,fut_sid,phishing_token,created_at,expires_at,network_json) "
                "VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
                (session.session_id, session.account.account_id, session.persona_id,
                 _digest(session.access_token), _digest(session.fut_sid), _digest(session.phishing_token),
                 session.access_token, session.fut_sid, session.phishing_token,
                 session.created_at, session.expires_at, json.dumps(asdict(session.network))),
            )

    def resolve_session(self, credential: str) -> PlayerSession | None:
        if not credential:
            return None
        hashed = _digest(credential)
        conn = self._connect()
        try:
            row = conn.execute(
                "SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,"
                "c.club_id,c.club_name,c.club_abbr,a.password_hash,s.session_id,s.access_token,"
                "s.fut_sid,s.phishing_token,s.created_at,s.expires_at,s.network_json FROM accounts a "
                "JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id "
                "JOIN sessions s ON s.account_id=a.account_id WHERE "
                "(s.session_id=? OR s.access_token_hash=? OR s.fut_sid_hash=? OR s.phishing_token_hash=?) "
                "AND s.revoked_at IS NULL AND s.expires_at>? ORDER BY s.created_at DESC LIMIT 1",
                (credential, hashed, hashed, hashed, _now()),
            ).fetchone()
            if row is None:
                return None
            account = self._account_from_row(row)
            network_raw = json.loads(row["network_json"] or "{}")
            return PlayerSession(
                str(row["session_id"]), str(row["access_token"]), str(row["fut_sid"]),
                str(row["phishing_token"]), account, int(row["created_at"]), int(row["expires_at"]),
                network=NetworkInfo(**{k: v for k, v in network_raw.items() if k in NetworkInfo.__annotations__}),
            )
        finally:
            conn.close()

    def revoke_session(self, session_id: str) -> None:
        with self.transaction() as conn:
            conn.execute("UPDATE sessions SET revoked_at=? WHERE session_id=?", (_now(), session_id))

    def update_network(self, session: PlayerSession) -> None:
        session.network.validate()
        with self.transaction() as conn:
            conn.execute(
                "UPDATE sessions SET network_json=? WHERE session_id=?",
                (json.dumps(asdict(session.network), separators=(",", ":")), session.session_id),
            )

    def allocate_ids(self) -> tuple[int, int]:
        with self.transaction() as conn:
            return self._next(conn, "game"), self._next(conn, "reporting")

    def save_matchmaking(self, entry: "MatchmakingEntry") -> None:
        with self.transaction() as conn:
            conn.execute(
                "INSERT INTO matchmaking_entries(persona_id,session_id,mode,region,skill_rating,joined_at,network_json) "
                "VALUES(?,?,?,?,?,?,?) ON CONFLICT(persona_id) DO UPDATE SET session_id=excluded.session_id,"
                "mode=excluded.mode,region=excluded.region,skill_rating=excluded.skill_rating,"
                "joined_at=excluded.joined_at,network_json=excluded.network_json",
                (entry.session.persona_id, entry.session.session_id, entry.mode, entry.region,
                 entry.rating, entry.joined_at_epoch * 1000, json.dumps(asdict(entry.session.network))),
            )

    def remove_matchmaking(self, *persona_ids: int) -> None:
        if not persona_ids:
            return
        with self.transaction() as conn:
            conn.executemany("DELETE FROM matchmaking_entries WHERE persona_id=?",
                             [(int(persona_id),) for persona_id in persona_ids])

    def save_game(self, game: "GameSession") -> None:
        with self.transaction() as conn:
            conn.execute(
                "INSERT INTO game_sessions(game_id,reporting_id,mode,state,host_persona_id,created_at,updated_at) "
                "VALUES(?,?,?,?,?,?,?) ON CONFLICT(game_id) DO UPDATE SET state=excluded.state,updated_at=excluded.updated_at",
                (game.game_id, game.reporting_id, game.mode, game.state.value,
                 game.host_persona_id, game.created_at, game.updated_at),
            )
            for player in game.players:
                conn.execute(
                    "INSERT INTO game_players(game_id,persona_id,slot,connection_status,network_json) "
                    "VALUES(?,?,?,?,?) ON CONFLICT(game_id,persona_id) DO UPDATE SET "
                    "connection_status=excluded.connection_status,network_json=excluded.network_json",
                    (game.game_id, player.persona_id, player.slot, player.connection_status,
                     json.dumps(asdict(player.network), separators=(",", ":"))),
                )

    def save_result_once(self, result: "MatchResult") -> bool:
        with self.transaction() as conn:
            cur = conn.execute(
                "INSERT OR IGNORE INTO match_results(game_id,reporting_id,player_a,player_b,score_a,score_b,"
                "dnf_persona_id,submitted_by,completed_at) VALUES(?,?,?,?,?,?,?,?,?)",
                (result.game_id, result.reporting_id, result.player_a, result.player_b,
                 result.score_a, result.score_b, result.dnf_persona_id,
                 result.submitted_by, result.completed_at),
            )
            return cur.rowcount == 1


class PostgreSQLCoordinationRepository:
    """PostgreSQL implementation loaded only when a PostgreSQL URL is used."""

    def __init__(self, database_url: str):
        from pgdriver import driver  # AntiRevival 20 Server: bundled libpq, psycopg-compatible
        self.psycopg = driver
        self.database_url = database_url
        self.lock = threading.RLock()
        self._init()

    def _connect(self):
        return self.psycopg.connect(self.database_url, autocommit=False)

    @contextlib.contextmanager
    def transaction(self):
        conn = self._connect()
        try:
            with conn.transaction():
                yield conn
        finally:
            conn.close()

    def _init(self) -> None:
        # Keep the production schema explicit and portable; JSON is stored as
        # text because packet capture data is opaque and need not be indexed.
        statements = SQLiteCoordinationRepository.__dict__.get("_POSTGRES_SCHEMA")
        if statements is None:
            statements = (
                "CREATE TABLE IF NOT EXISTS accounts(account_id TEXT PRIMARY KEY,username TEXT UNIQUE NOT NULL,password_hash TEXT NOT NULL,enabled BOOLEAN NOT NULL DEFAULT TRUE,created_at BIGINT NOT NULL);",
                "CREATE TABLE IF NOT EXISTS personas(persona_id BIGINT PRIMARY KEY,account_id TEXT UNIQUE NOT NULL REFERENCES accounts(account_id),nucleus_id BIGINT UNIQUE NOT NULL,display_name TEXT UNIQUE NOT NULL,region TEXT NOT NULL DEFAULT 'global',skill_rating INTEGER NOT NULL DEFAULT 1000);",
                "CREATE TABLE IF NOT EXISTS clubs(club_id BIGINT PRIMARY KEY,persona_id BIGINT UNIQUE NOT NULL REFERENCES personas(persona_id),club_name TEXT NOT NULL,club_abbr TEXT NOT NULL);",
                "CREATE TABLE IF NOT EXISTS sessions(session_id TEXT PRIMARY KEY,account_id TEXT NOT NULL REFERENCES accounts(account_id),persona_id BIGINT NOT NULL,access_token_hash TEXT UNIQUE NOT NULL,fut_sid_hash TEXT UNIQUE NOT NULL,phishing_token_hash TEXT UNIQUE NOT NULL,access_token TEXT NOT NULL,fut_sid TEXT NOT NULL,phishing_token TEXT NOT NULL,created_at BIGINT NOT NULL,expires_at BIGINT NOT NULL,revoked_at BIGINT,network_json TEXT NOT NULL DEFAULT '{}');",
                "CREATE TABLE IF NOT EXISTS matchmaking_entries(persona_id BIGINT PRIMARY KEY,session_id TEXT NOT NULL,mode TEXT NOT NULL,region TEXT NOT NULL,skill_rating INTEGER NOT NULL,joined_at BIGINT NOT NULL,network_json TEXT NOT NULL);",
                "CREATE TABLE IF NOT EXISTS game_sessions(game_id BIGINT PRIMARY KEY,reporting_id BIGINT UNIQUE NOT NULL,mode TEXT NOT NULL,state TEXT NOT NULL,host_persona_id BIGINT NOT NULL,created_at BIGINT NOT NULL,updated_at BIGINT NOT NULL);",
                "CREATE TABLE IF NOT EXISTS game_players(game_id BIGINT NOT NULL REFERENCES game_sessions(game_id),persona_id BIGINT NOT NULL,slot INTEGER NOT NULL,connection_status TEXT NOT NULL,network_json TEXT NOT NULL,PRIMARY KEY(game_id,persona_id),UNIQUE(game_id,slot));",
                "CREATE TABLE IF NOT EXISTS match_results(game_id BIGINT PRIMARY KEY REFERENCES game_sessions(game_id),reporting_id BIGINT UNIQUE NOT NULL,player_a BIGINT NOT NULL,player_b BIGINT NOT NULL,score_a INTEGER NOT NULL,score_b INTEGER NOT NULL,dnf_persona_id BIGINT,submitted_by BIGINT NOT NULL,completed_at BIGINT NOT NULL);",
                "CREATE TABLE IF NOT EXISTS counters(name TEXT PRIMARY KEY,value BIGINT NOT NULL);",
            )
        with self.transaction() as conn:
            with conn.cursor() as cur:
                for statement in statements:
                    cur.execute(statement)
                for name, value in (("account",1000),("nucleus",1000000000),("persona",1000000000),("club",1000),("game",2000000000),("reporting",3000000000)):
                    cur.execute("INSERT INTO counters(name,value) VALUES(%s,%s) ON CONFLICT(name) DO NOTHING", (name, value))

    # The SQL operations are intentionally shared through a small compatibility
    # facade. PostgreSQL deployments exercise the same public repository API.
    def _not_implemented_message(self) -> RuntimeError:
        return RuntimeError("PostgreSQL coordination operations require psycopg deployment integration tests")

    def ensure_local_account(self, account: Account, password_hash: str = "") -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("INSERT INTO accounts(account_id,username,password_hash,created_at) VALUES(%s,%s,%s,%s) ON CONFLICT(account_id) DO NOTHING", (account.account_id, account.account_id.lower(), password_hash, _now()))
                cur.execute("INSERT INTO personas(persona_id,account_id,nucleus_id,display_name,region,skill_rating) VALUES(%s,%s,%s,%s,%s,%s) ON CONFLICT(persona_id) DO NOTHING", (account.persona_id, account.account_id, account.nucleus_id, account.display_name, account.region, account.skill_rating))
                cur.execute("INSERT INTO clubs(club_id,persona_id,club_name,club_abbr) VALUES(%s,%s,%s,%s) ON CONFLICT(club_id) DO NOTHING", (account.club_id, account.persona_id, account.club_name, account.club_abbr))

    # Production CRUD below uses PostgreSQL row dictionaries. It is kept
    # separate from SQLite so placeholder translation can never corrupt SQL.
    def _account_from_tuple(self, row: tuple[Any, ...]) -> Account:
        return Account(str(row[0]), int(row[1]), int(row[2]), str(row[3]), int(row[6]), str(row[7]), str(row[8]), str(row[4]), int(row[5]))

    @staticmethod
    def _next(cur: Any, name: str) -> int:
        cur.execute("UPDATE counters SET value=value+1 WHERE name=%s RETURNING value", (name,))
        return int(cur.fetchone()[0])

    def create_account(self, username: str, password_hash: str, display_name: str, region: str,
                       club_name: str | None = None, club_abbr: str | None = None) -> Account:
        username, display_name = username.strip().lower(), display_name.strip()
        if not (3 <= len(username) <= 64 and 3 <= len(display_name) <= 32):
            raise ValueError("username/display name length is invalid")
        club_name = (club_name if club_name is not None else f"{display_name} FC").strip()
        club_abbr = (club_abbr if club_abbr is not None else "".join(ch for ch in display_name.upper() if ch.isalnum())[:3].ljust(3, "X")).strip().upper()
        if not (3 <= len(club_name) <= 32 and 2 <= len(club_abbr) <= 5):
            raise ValueError("club name/short name length is invalid")
        with self.transaction() as conn:
            with conn.cursor() as cur:
                account_num, nucleus, persona, club = (self._next(cur, x) for x in ("account","nucleus","persona","club"))
                account_id = f"lf20-{account_num}"
                cur.execute("INSERT INTO accounts(account_id,username,password_hash,created_at) VALUES(%s,%s,%s,%s)", (account_id, username, password_hash, _now()))
                cur.execute("INSERT INTO personas(persona_id,account_id,nucleus_id,display_name,region,skill_rating) VALUES(%s,%s,%s,%s,%s,1000)", (persona, account_id, nucleus, display_name, region or "global"))
                cur.execute("INSERT INTO clubs(club_id,persona_id,club_name,club_abbr) VALUES(%s,%s,%s,%s)", (club, persona, club_name, club_abbr))
        return Account(account_id, nucleus, persona, display_name, club, club_name, club_abbr, region or "global", 1000)

    def authenticate(self, username: str, password: str) -> Account | None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,c.club_id,c.club_name,c.club_abbr,a.password_hash FROM accounts a JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id WHERE a.username=%s AND a.enabled=TRUE", (username.strip().lower(),))
                row = cur.fetchone()
        return self._account_from_tuple(row) if row and verify_password(password, str(row[9])) else None

    def find_account_by_username(self, username: str) -> Account | None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,c.club_id,c.club_name,c.club_abbr FROM accounts a JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id WHERE a.username=%s AND a.enabled=TRUE", (username.strip().lower(),))
                row = cur.fetchone()
        return self._account_from_tuple(row) if row else None

    def accounts_by_display_name(self, display_name: str, include_disabled: bool = False) -> list[Account]:
        """Anti Revival: every account whose persona has this name (case-insensitive), enabled first, then oldest."""
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,c.club_id,c.club_name,c.club_abbr FROM accounts a JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id WHERE lower(p.display_name)=lower(%s)" + ("" if include_disabled else " AND a.enabled=TRUE") + " ORDER BY a.enabled DESC, a.created_at, a.account_id", (display_name.strip(),))
                rows = cur.fetchall()
        return [self._account_from_tuple(row) for row in rows]

    def enable_account(self, account_id: str) -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("UPDATE accounts SET enabled=TRUE WHERE account_id=%s", (account_id,))

    def save_session(self, session: PlayerSession) -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("INSERT INTO sessions(session_id,account_id,persona_id,access_token_hash,fut_sid_hash,phishing_token_hash,access_token,fut_sid,phishing_token,created_at,expires_at,network_json) VALUES(%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s,%s)", (session.session_id, session.account.account_id, session.persona_id, _digest(session.access_token), _digest(session.fut_sid), _digest(session.phishing_token), session.access_token, session.fut_sid, session.phishing_token, session.created_at, session.expires_at, json.dumps(asdict(session.network))))

    def resolve_session(self, credential: str) -> PlayerSession | None:
        if not credential: return None
        hashed = _digest(credential)
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("SELECT a.account_id,p.nucleus_id,p.persona_id,p.display_name,p.region,p.skill_rating,c.club_id,c.club_name,c.club_abbr,a.password_hash,s.session_id,s.access_token,s.fut_sid,s.phishing_token,s.created_at,s.expires_at,s.network_json FROM accounts a JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id JOIN sessions s ON s.account_id=a.account_id WHERE (s.session_id=%s OR s.access_token_hash=%s OR s.fut_sid_hash=%s OR s.phishing_token_hash=%s) AND s.revoked_at IS NULL AND s.expires_at>%s ORDER BY s.created_at DESC LIMIT 1", (credential,hashed,hashed,hashed,_now()))
                row = cur.fetchone()
        if not row: return None
        account = self._account_from_tuple(row)
        network_raw = json.loads(row[16] or "{}")
        # Keep rolling upgrades tolerant of fields written by a newer server,
        # matching the SQLite implementation's additive-schema behaviour.
        network = NetworkInfo(**{
            key: value for key, value in network_raw.items()
            if key in NetworkInfo.__annotations__
        })
        return PlayerSession(str(row[10]),str(row[11]),str(row[12]),str(row[13]),account,int(row[14]),int(row[15]),network=network)

    def revoke_session(self, session_id: str) -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur: cur.execute("UPDATE sessions SET revoked_at=%s WHERE session_id=%s", (_now(),session_id))

    def update_network(self, session: PlayerSession) -> None:
        session.network.validate()
        with self.transaction() as conn:
            with conn.cursor() as cur: cur.execute("UPDATE sessions SET network_json=%s WHERE session_id=%s", (json.dumps(asdict(session.network)),session.session_id))

    def allocate_ids(self) -> tuple[int, int]:
        with self.transaction() as conn:
            with conn.cursor() as cur: return self._next(cur,"game"),self._next(cur,"reporting")

    def save_matchmaking(self, entry: "MatchmakingEntry") -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("INSERT INTO matchmaking_entries(persona_id,session_id,mode,region,skill_rating,joined_at,network_json) VALUES(%s,%s,%s,%s,%s,%s,%s) ON CONFLICT(persona_id) DO UPDATE SET session_id=EXCLUDED.session_id,mode=EXCLUDED.mode,region=EXCLUDED.region,skill_rating=EXCLUDED.skill_rating,joined_at=EXCLUDED.joined_at,network_json=EXCLUDED.network_json", (entry.session.persona_id,entry.session.session_id,entry.mode,entry.region,entry.rating,entry.joined_at_epoch*1000,json.dumps(asdict(entry.session.network))))

    def remove_matchmaking(self, *persona_ids: int) -> None:
        if not persona_ids: return
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("DELETE FROM matchmaking_entries WHERE persona_id=ANY(%s)", (list(map(int,persona_ids)),))

    def save_game(self, game: "GameSession") -> None:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("INSERT INTO game_sessions(game_id,reporting_id,mode,state,host_persona_id,created_at,updated_at) VALUES(%s,%s,%s,%s,%s,%s,%s) ON CONFLICT(game_id) DO UPDATE SET state=EXCLUDED.state,updated_at=EXCLUDED.updated_at", (game.game_id,game.reporting_id,game.mode,game.state.value,game.host_persona_id,game.created_at,game.updated_at))
                for p in game.players: cur.execute("INSERT INTO game_players(game_id,persona_id,slot,connection_status,network_json) VALUES(%s,%s,%s,%s,%s) ON CONFLICT(game_id,persona_id) DO UPDATE SET connection_status=EXCLUDED.connection_status,network_json=EXCLUDED.network_json", (game.game_id,p.persona_id,p.slot,p.connection_status,json.dumps(asdict(p.network))))

    def save_result_once(self, result: "MatchResult") -> bool:
        with self.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute("INSERT INTO match_results(game_id,reporting_id,player_a,player_b,score_a,score_b,dnf_persona_id,submitted_by,completed_at) VALUES(%s,%s,%s,%s,%s,%s,%s,%s,%s) ON CONFLICT(game_id) DO NOTHING", (result.game_id,result.reporting_id,result.player_a,result.player_b,result.score_a,result.score_b,result.dnf_persona_id,result.submitted_by,result.completed_at))
                return cur.rowcount == 1


def create_repository(database_url: str, sqlite_path: Path) -> CoordinationRepository:
    url = str(database_url or "").strip()
    if url.startswith(("postgresql://", "postgres://")):
        return PostgreSQLCoordinationRepository(url)
    if url.startswith("sqlite:///"):
        return SQLiteCoordinationRepository(url[len("sqlite:///"):])
    return SQLiteCoordinationRepository(sqlite_path)


class SessionManager:
    def __init__(self, repository: CoordinationRepository, lifetime_seconds: int = 3600):
        self.repository = repository
        self.lifetime_seconds = max(60, int(lifetime_seconds))
        self.lock = threading.RLock()
        self._live: dict[str, PlayerSession] = {}
        self._by_persona: dict[int, set[str]] = {}

    def create(self, account: Account) -> PlayerSession:
        now = _now()
        session = PlayerSession(
            _token("f20."), _token("f20-access."), _token("ut."), _token("f20-phish."),
            account, now, now + self.lifetime_seconds,
        )
        self.repository.save_session(session)
        with self.lock:
            self._live[session.session_id] = session
            self._by_persona.setdefault(account.persona_id, set()).add(session.session_id)
        return session

    def login(self, username: str, password: str) -> PlayerSession | None:
        account = self.repository.authenticate(username, password)
        return self.create(account) if account else None

    def resolve(self, credential: str) -> PlayerSession | None:
        if not credential:
            return None
        with self.lock:
            session = next((s for s in self._live.values() if credential in (
                s.session_id, s.access_token, s.fut_sid, s.phishing_token
            )), None)
        if session is None:
            session = self.repository.resolve_session(credential)
            if session:
                with self.lock:
                    self._live[session.session_id] = session
                    self._by_persona.setdefault(session.persona_id, set()).add(session.session_id)
        if session and session.expires_at > _now() and session.online:
            return session
        return None

    def resolve_headers(self, headers: Mapping[str, str]) -> PlayerSession | None:
        lowered = {str(k).lower(): str(v).strip() for k, v in headers.items()}
        credentials: list[str] = []
        auth = lowered.get("authorization", "")
        if auth.lower().startswith("bearer "):
            credentials.append(auth[7:].strip())
        for name in ("x-localfut-token", "x-ut-sid", "x-ut-phishing-token", "easw-session"):
            if lowered.get(name):
                credentials.append(lowered[name])
        for credential in credentials:
            session = self.resolve(credential)
            if session:
                return session
        return None

    def disconnect(self, session: PlayerSession) -> None:
        session.online = False
        with self.lock:
            self._live.pop(session.session_id, None)
            ids = self._by_persona.get(session.persona_id)
            if ids:
                ids.discard(session.session_id)
                if not ids: self._by_persona.pop(session.persona_id, None)
        self.repository.revoke_session(session.session_id)

    def revoke(self, session: PlayerSession) -> None:
        self.disconnect(session)

    def online_count(self) -> int:
        with self.lock:
            return sum(1 for s in self._live.values() if s.online and s.expires_at > _now())


@dataclass
class ClientBridgeBinding:
    session: PlayerSession
    created_at: int
    expires_at: int
    client_action: str = "launcher authentication"


@dataclass(frozen=True)
class PendingClubSetup:
    discord_id: str
    discord_name: str
    expires_at: int


class PendingClubSetupRegistry:
    """One-time setup capabilities kept only in server memory."""

    def __init__(self, lifetime_seconds: int = 600):
        self.lifetime_seconds = max(60, int(lifetime_seconds))
        self.lock = threading.RLock()
        self._pending: dict[str, PendingClubSetup] = {}

    def issue(self, discord_id: str, discord_name: str) -> tuple[str, PendingClubSetup]:
        token = _token("clubsetup.")
        pending = PendingClubSetup(discord_id, discord_name, _now() + self.lifetime_seconds)
        with self.lock:
            self._pending = {key: value for key, value in self._pending.items()
                             if value.expires_at > _now()}
            self._pending[_digest(token)] = pending
        return token, pending

    def resolve(self, token: str) -> PendingClubSetup | None:
        if not token.startswith("clubsetup."):
            return None
        with self.lock:
            pending = self._pending.get(_digest(token))
            if pending is not None and pending.expires_at > _now():
                return pending
            self._pending.pop(_digest(token), None)
        return None

    def consume(self, token: str) -> None:
        with self.lock:
            self._pending.pop(_digest(token), None)


class ClientBridgeRegistry:
    """Short-lived, memory-only credentials for the certificate-pinned PC bridge.

    Only SHA-256 digests are retained. Bridge credentials are separate from FUT
    access tokens and are never accepted by public FUT or Blaze authentication.
    """

    def __init__(self, lifetime_seconds: int = 7200):
        self.lifetime_seconds = max(300, int(lifetime_seconds))
        self.lock = threading.RLock()
        self._bindings: dict[str, ClientBridgeBinding] = {}
        self._by_persona: dict[int, set[str]] = {}

    def _purge_locked(self) -> None:
        now = _now()
        expired = [key for key, value in self._bindings.items()
                   if value.expires_at <= now or not value.session.online]
        for key in expired:
            binding = self._bindings.pop(key)
            keys = self._by_persona.get(binding.session.persona_id)
            if keys:
                keys.discard(key)
                if not keys:
                    self._by_persona.pop(binding.session.persona_id, None)

    def create(self, session: PlayerSession) -> tuple[str, ClientBridgeBinding]:
        credential = _token("lfb2.")
        key = _digest(credential)
        now = _now()
        binding = ClientBridgeBinding(
            session=session,
            created_at=now,
            expires_at=min(session.expires_at, now + self.lifetime_seconds),
        )
        with self.lock:
            self._purge_locked()
            self._bindings[key] = binding
            self._by_persona.setdefault(session.persona_id, set()).add(key)
        return credential, binding

    def resolve(self, credential: str) -> ClientBridgeBinding | None:
        if not credential:
            return None
        key = _digest(credential)
        with self.lock:
            self._purge_locked()
            return self._bindings.get(key)

    def set_action(self, credential: str, action: str) -> bool:
        cleaned = " ".join(str(action).split())[:160]
        if not cleaned:
            return False
        with self.lock:
            self._purge_locked()
            binding = self._bindings.get(_digest(credential))
            if binding is None:
                return False
            binding.client_action = cleaned
            return True

    def action_for_persona(self, persona_id: int) -> str:
        with self.lock:
            self._purge_locked()
            for key in self._by_persona.get(int(persona_id), set()):
                binding = self._bindings.get(key)
                if binding is not None:
                    return binding.client_action
        return "unknown; set with Set-CaptureAction before the FIFA menu action"

    def revoke(self, credential: str) -> None:
        key = _digest(credential)
        with self.lock:
            binding = self._bindings.pop(key, None)
            if binding is None:
                return
            keys = self._by_persona.get(binding.session.persona_id)
            if keys:
                keys.discard(key)
                if not keys:
                    self._by_persona.pop(binding.session.persona_id, None)


class BlazeConnectionRegistry:
    def __init__(self):
        self.lock = threading.RLock()
        self._connections: dict[int, BlazeConnectionContext] = {}

    def register(self, connection: BlazeConnectionContext) -> None:
        with self.lock:
            self._connections[connection.session.persona_id] = connection

    def unregister(self, connection: BlazeConnectionContext) -> None:
        with self.lock:
            if self._connections.get(connection.session.persona_id) is connection:
                self._connections.pop(connection.session.persona_id, None)

    def get(self, persona_id: int) -> BlazeConnectionContext | None:
        with self.lock:
            return self._connections.get(int(persona_id))

    def count(self) -> int:
        with self.lock:
            return len(self._connections)

    def is_connected(self, persona_id: int) -> bool:
        with self.lock:
            return int(persona_id) in self._connections

    def send_to_persona(self, persona_id: int, data: bytes) -> bool:
        """Route one already-serialized frame to exactly one live persona.

        Packet construction intentionally remains outside this registry.  This
        is the connection-safe primitive later verified GameManager
        notifications will use.
        """
        with self.lock:
            connection = self._connections.get(int(persona_id))
        if connection is None:
            return False
        connection.send(data)
        return True


class PlayerStateRegistry:
    def __init__(self, default_persona_id: int, default_state: Any, root: Path,
                 factory: Callable[[Path, Account], Any]):
        self.default_persona_id = int(default_persona_id)
        self.default_state = default_state
        self.root = root
        self.factory = factory
        self.lock = threading.RLock()
        self._states: dict[int, Any] = {self.default_persona_id: default_state}

    def for_session(self, session: PlayerSession) -> Any:
        pid = session.persona_id
        with self.lock:
            if pid not in self._states:
                self.root.mkdir(parents=True, exist_ok=True)
                self._states[pid] = self.factory(self.root / f"persona-{pid}.sqlite3", session.account)
            return self._states[pid]

    def get_loaded(self, persona_id: int) -> Any | None:
        """Return an already-open shard without manufacturing an identity."""
        with self.lock:
            return self._states.get(int(persona_id))

    def close_all(self) -> None:
        with self.lock:
            states = list({id(state): state for state in self._states.values()}.values())
            self._states.clear()
        for state in states:
            close = getattr(state, "close", None)
            if callable(close):
                close()


class GameState(str, Enum):
    CREATED = "CREATED"
    MATCHED = "MATCHED"
    CONNECTING = "CONNECTING"
    PRE_GAME = "PRE_GAME"
    IN_GAME = "IN_GAME"
    POST_GAME = "POST_GAME"
    DESTROYED = "DESTROYED"


_TRANSITIONS = {
    GameState.CREATED: {GameState.MATCHED, GameState.DESTROYED},
    GameState.MATCHED: {GameState.CONNECTING, GameState.DESTROYED},
    GameState.CONNECTING: {GameState.PRE_GAME, GameState.IN_GAME, GameState.DESTROYED},
    GameState.PRE_GAME: {GameState.IN_GAME, GameState.DESTROYED},
    GameState.IN_GAME: {GameState.POST_GAME, GameState.DESTROYED},
    GameState.POST_GAME: {GameState.DESTROYED},
    GameState.DESTROYED: set(),
}


@dataclass
class GamePlayer:
    persona_id: int
    session_id: str
    slot: int
    network: NetworkInfo
    connection_status: str = "CONNECTING"


@dataclass
class GameSession:
    game_id: int
    reporting_id: int
    players: tuple[GamePlayer, GamePlayer]
    host_persona_id: int
    mode: str
    network_topology: str = "P2P_FULL_MESH"
    state: GameState = GameState.CREATED
    created_at: int = field(default_factory=_now)
    updated_at: int = field(default_factory=_now)
    final_result: dict[str, Any] | None = None
    # In-memory delivery guard for the controlled post-pair GameSetup probe.
    # It is intentionally not part of the persistent coordination schema.
    postpair_setup_sent: bool = False
    # Optional payload-transparent public UDP relay allocation.  This is
    # intentionally ephemeral and never changes the persistent FUT/database
    # schema; a server restart requires the native clients to matchmake again.
    gameplay_relay: Any | None = field(default=None, repr=False)
    # FIFA 21 reference-flow state. These fields are deliberately ephemeral:
    # persistent player/FUT data and the coordination schema remain unchanged.
    reference_mesh_personas: set[int] = field(default_factory=set, repr=False)
    reference_mesh_edges: set[tuple[int, int]] = field(default_factory=set, repr=False)
    reference_session_update_personas: set[int] = field(default_factory=set, repr=False)
    reference_connection_validated_personas: set[int] = field(default_factory=set, repr=False)
    reference_roster_lifecycle_sent: bool = False
    # Guard for the FIFA 20 c4/k30-only experiment.  Keep this separate from
    # the broad FIFA 21 lifecycle guard so the two paths cannot imply that the
    # other path ran.
    f20_join_completed_sent: bool = False
    f20_house_rule_type: int | None = None   # online Friendlies: the agreed FUTFriendlyType
    # Authoritative FIFA 20 peer-hosted lifecycle.  These values are
    # intentionally ephemeral: they describe one live Blaze game and must not
    # be reconstructed from persistent FUT/account state after a restart.
    f20_lifecycle_lock: threading.RLock = field(
        default_factory=threading.RLock, repr=False, compare=False
    )
    f20_host_finalized: bool = False
    f20_finalize_payload: bytes | None = field(default=None, repr=False)
    f20_platform_host_initialized_sent: bool = False
    # Delivery ledgers make the lifecycle retryable without replaying a
    # notification that a recipient has already accepted.  Every mutation of
    # these sets is serialized by f20_lifecycle_lock.
    f20_platform_host_initialized_personas: set[int] = field(default_factory=set, repr=False)
    f20_connection_validated_personas: set[int] = field(default_factory=set, repr=False)
    f20_pending_game_state: int | None = None
    f20_roster_activated: bool = False
    f20_player_state_notifications: set[tuple[int, int]] = field(default_factory=set, repr=False)
    f20_join_notifications: set[tuple[int, int]] = field(default_factory=set, repr=False)
    f20_pregame_sent: bool = False
    # Set while the host's real c4/k3 GSTA=130 request is waiting for its RPC
    # acknowledgement.  Full-mesh fallback must yield to that request so the
    # acknowledgement always remains ahead of the resulting notification.
    f20_pregame_request_inflight: bool = False
    f20_game_state_notifications: set[tuple[int, int]] = field(default_factory=set, repr=False)
    # ConnectionTelemetry is the client's post-PRE_GAME readiness heartbeat.
    # Keep a per-game epoch so repeated k171 requests cannot retrigger the
    # IN_GAME edge after it has already been delivered.
    f20_ingame_telemetry_personas: set[int] = field(default_factory=set, repr=False)
    # FIFA 21 reference-aligned PRE_GAME ready latch. Each participant's
    # c4/k3 GSTA=131 marks only that participant ready; IN_GAME is committed
    # only after both roster members have sent the request.
    f20_ready_state_personas: set[int] = field(default_factory=set, repr=False)
    # V21: one-shot PRE_GAME c10/k5 opponent-presentation delivery per viewer.
    f20_c10k5_presentation_personas: set[int] = field(default_factory=set, repr=False)
    # V30: explicit lineup/presentation state. Older revisions created these
    # attributes dynamically which made reconnects and test snapshots fragile.
    f20_pregame_squad_personas: set[int] = field(default_factory=set, repr=False)
    f20_http_ready_personas: set[int] = field(default_factory=set, repr=False)
    f20_req2_personas: set[int] = field(default_factory=set, repr=False)
    f20_session_update_payload: bytes | None = field(default=None, repr=False)
    f20_session_update_sent: bool = False
    f20_session_update_personas: set[int] = field(default_factory=set, repr=False)
    # OSDK PRE_GAME state mirrored from c4/k4 SetGameSettings and c4/k7
    # SetGameAttributes.  These are ephemeral per-game values and delivery
    # ledgers; they must not leak into persistent FUT/account data.
    f20_osdk_game_settings: int | None = None
    f20_osdk_game_attributes: dict[str, str] = field(default_factory=dict, repr=False)
    f20_osdk_delivery_ledger: dict[str, set[int]] = field(default_factory=dict, repr=False)
    reference_session_update_sent: bool = False
    reference_pregame_sent: bool = False

    def transition(self, target: GameState) -> None:
        if target not in _TRANSITIONS[self.state]:
            raise ValueError(f"invalid game transition {self.state.value}->{target.value}")
        self.state = target
        self.updated_at = _now()

    def contains(self, persona_id: int) -> bool:
        return any(p.persona_id == int(persona_id) for p in self.players)


@dataclass
class MatchmakingEntry:
    session: PlayerSession
    mode: str
    region: str
    rating: int
    joined_at: float
    joined_at_epoch: int = field(default_factory=_now)


@dataclass(frozen=True)
class MatchResult:
    game_id: int
    reporting_id: int
    player_a: int
    player_b: int
    score_a: int
    score_b: int
    dnf_persona_id: int | None
    submitted_by: int
    completed_at: int


class MatchmakingService:
    """One-lock assignment core; no network I/O occurs while it is held."""

    def __init__(self, repository: CoordinationRepository, rating_windows: tuple[int, int, int] = (100, 250, 10000),
                 widen_seconds: tuple[int, int] = (10, 20)):
        self.repository = repository
        self.rating_windows = rating_windows
        self.widen_seconds = widen_seconds
        self.lock = threading.RLock()
        self.queue: dict[int, MatchmakingEntry] = {}
        self.games: dict[int, GameSession] = {}
        self.sessions: dict[int, PlayerSession] = {}
        self.completed_games = 0

    def _window(self, waited: float) -> int:
        return self.rating_windows[0] if waited < self.widen_seconds[0] else (
            self.rating_windows[1] if waited < self.widen_seconds[1] else self.rating_windows[2]
        )

    def join(
        self,
        session: PlayerSession,
        mode: str = "FUT_1V1",
        now: float | None = None,
        candidate_available: Callable[[int], bool] | None = None,
        reconnect_grace_seconds: float = 30.0,
        prefer: Callable[[int], bool] | None = None,
    ) -> GameSession | None:
        stamp = time.monotonic() if now is None else float(now)
        with self.lock:
            if not session.online:
                raise ValueError("disconnected session cannot matchmake")
            # A bridge reconnect can resolve a fresh PlayerSession instance.
            # Reattach it to an existing assignment by authenticated persona;
            # never manufacture a second game.
            assigned = next(
                (game for game in self.games.values() if game.contains(session.persona_id)
                 and game.state not in (GameState.POST_GAME, GameState.DESTROYED)),
                None,
            )
            if assigned is not None:
                session.game_id = assigned.game_id
                session.matchmaking_state = assigned.state.value
                self.sessions[session.persona_id] = session
                return assigned
            if session.game_id is not None:
                existing = self.games.get(int(session.game_id))
                if existing is not None and existing.contains(session.persona_id):
                    # Native clients can retransmit StartMatchmaking after a
                    # delayed reply. Return the same assignment; never allocate
                    # a second game or insert the persona into the queue again.
                    return existing
                raise ValueError("player is already assigned to an unknown game")
            queued = self.queue.get(session.persona_id)
            if queued is not None:
                # Preserve queue age/order but replace stale connection/session
                # state so a retransmit after reconnect remains idempotent.
                queued.session = session
                queued.region = session.account.region
                queued.rating = session.account.skill_rating
                session.matchmaking_state = "SEARCHING"
                self.sessions[session.persona_id] = session
                self.repository.save_matchmaking(queued)
                return None
            self.sessions[session.persona_id] = session
            entry = MatchmakingEntry(session, mode, session.account.region,
                                     session.account.skill_rating, stamp)
            # prefer (online Friendlies): the player's mutual launcher friends first, then the longest waiting.
            candidates = sorted(self.queue.values(), key=lambda item: (
                not (prefer is not None and prefer(item.session.persona_id)), item.joined_at, item.session.persona_id))
            for other in candidates:
                if other.session.persona_id == session.persona_id or not other.session.online:
                    continue
                if candidate_available is not None and not candidate_available(other.session.persona_id):
                    # Allow a short bridge reconnect, but never pair a real
                    # client against an indefinitely persisted ghost row.
                    if stamp - other.joined_at >= max(0.0, float(reconnect_grace_seconds)):
                        self.queue.pop(other.session.persona_id, None)
                        self.sessions.pop(other.session.persona_id, None)
                        self.repository.remove_matchmaking(other.session.persona_id)
                    continue
                if other.mode != mode or other.session.game_id is not None:
                    continue
                waited = max(stamp - other.joined_at, stamp - entry.joined_at)
                if waited < self.widen_seconds[0] and other.region != entry.region:
                    continue
                if abs(other.rating - entry.rating) > self._window(waited):
                    continue
                self.queue.pop(other.session.persona_id, None)
                self.repository.remove_matchmaking(other.session.persona_id, session.persona_id)
                game_id, reporting_id = self.repository.allocate_ids()
                players = (
                    GamePlayer(other.session.persona_id, other.session.session_id, 0, other.session.network),
                    GamePlayer(session.persona_id, session.session_id, 1, session.network),
                )
                game = GameSession(game_id, reporting_id, players, other.session.persona_id, mode)
                game.transition(GameState.MATCHED)
                other.session.game_id = session.game_id = game_id
                other.session.matchmaking_state = session.matchmaking_state = "MATCHED"
                self.games[game_id] = game
                self.repository.save_game(game)
                return game
            self.queue[session.persona_id] = entry
            self.repository.save_matchmaking(entry)
            session.matchmaking_state = "SEARCHING"
            return None

    def cancel(self, session: PlayerSession) -> bool:
        # Historical queue-only API retained for callers/tests which need to
        # distinguish a queued cancellation from an already paired game.
        with self.lock:
            removed = self.queue.pop(session.persona_id, None) is not None
            if removed: self.repository.remove_matchmaking(session.persona_id)
            if removed:
                session.matchmaking_state = "IDLE"
                self.sessions.pop(session.persona_id, None)
            return removed

    def cancel_scenario(self, session: PlayerSession) -> tuple[bool, int | None]:
        """Cancel FIFA's active matchmaking scenario safely.

        c4/k17 can arrive after the two players have already been paired.  A
        queue-only cancellation would leave a ghost active game forever.  This
        method clears either state while preserving accounts, FUT databases and
        authenticated sessions.
        """
        with self.lock:
            queued = self.queue.pop(session.persona_id, None) is not None
            if queued:
                self.repository.remove_matchmaking(session.persona_id)
                session.game_id = None
                session.matchmaking_state = "IDLE"
                self.sessions[session.persona_id] = session
                return True, None

            game: GameSession | None = None
            if session.game_id is not None:
                candidate = self.games.get(int(session.game_id))
                if candidate is not None and candidate.contains(session.persona_id):
                    game = candidate
            if game is None:
                game = next(
                    (candidate for candidate in self.games.values()
                     if candidate.contains(session.persona_id)
                     and candidate.state not in (GameState.POST_GAME, GameState.DESTROYED)),
                    None,
                )
            if game is None:
                session.game_id = None
                session.matchmaking_state = "IDLE"
                self.sessions[session.persona_id] = session
                return False, None

            if game.state != GameState.DESTROYED:
                game.transition(GameState.DESTROYED)
                self.repository.save_game(game)
            self.repository.remove_matchmaking(*(player.persona_id for player in game.players))
            for player in game.players:
                linked = self.sessions.get(player.persona_id)
                if linked is not None:
                    linked.game_id = None
                    linked.matchmaking_state = "IDLE"
            session.game_id = None
            session.matchmaking_state = "IDLE"
            self.sessions[session.persona_id] = session
            return True, game.game_id

    def claim_postpair_setup(self, game_id: int) -> bool:
        """Atomically reserve one GameSetup delivery attempt for a matched game."""
        with self.lock:
            game = self.games.get(int(game_id))
            if game is None or game.state != GameState.MATCHED or game.postpair_setup_sent:
                return False
            game.postpair_setup_sent = True
            return True

    def reset_postpair_setup_claim(self, game_id: int) -> None:
        """Allow a retry if routing failed before both clients received setup."""
        with self.lock:
            game = self.games.get(int(game_id))
            if game is not None and game.state == GameState.MATCHED:
                game.postpair_setup_sent = False

    def disconnect(self, session: PlayerSession) -> None:
        with self.lock:
            self.queue.pop(session.persona_id, None)
            self.repository.remove_matchmaking(session.persona_id)
            if session.game_id in self.games:
                game = self.games[int(session.game_id)]
                if game.state != GameState.DESTROYED:
                    game.transition(GameState.DESTROYED)
                    self.repository.save_game(game)
                for player in game.players:
                    linked = self.sessions.get(player.persona_id)
                    if linked is not None:
                        linked.game_id = None
                        linked.matchmaking_state = "IDLE"
                    self.sessions.pop(player.persona_id, None)
            session.game_id = None
            session.matchmaking_state = "DISCONNECTED"
            self.sessions.pop(session.persona_id, None)

    def transition(self, session: PlayerSession, game_id: int, target: GameState) -> GameSession:
        with self.lock:
            game = self.games.get(int(game_id))
            if game is None or not game.contains(session.persona_id):
                raise PermissionError("game does not belong to authenticated session")
            game.transition(target)
            self.repository.save_game(game)
            return game

    def submit_result(self, session: PlayerSession, game_id: int, score_a: int, score_b: int,
                      dnf_persona_id: int | None = None) -> bool:
        with self.lock:
            game = self.games.get(int(game_id))
            if game is None or not game.contains(session.persona_id):
                raise PermissionError("result does not belong to authenticated session")
            if dnf_persona_id is not None and not game.contains(dnf_persona_id):
                raise ValueError("DNF persona is not a game player")
            p0, p1 = game.players
            result = MatchResult(game.game_id, game.reporting_id, p0.persona_id, p1.persona_id,
                                 max(0, int(score_a)), max(0, int(score_b)), dnf_persona_id,
                                 session.persona_id, _now())
            inserted = self.repository.save_result_once(result)
            if inserted:
                while game.state not in (GameState.POST_GAME, GameState.DESTROYED):
                    if game.state == GameState.CREATED: game.transition(GameState.MATCHED)
                    elif game.state == GameState.MATCHED: game.transition(GameState.CONNECTING)
                    elif game.state == GameState.CONNECTING: game.transition(GameState.IN_GAME)
                    elif game.state == GameState.PRE_GAME: game.transition(GameState.IN_GAME)
                    elif game.state == GameState.IN_GAME: game.transition(GameState.POST_GAME)
                game.final_result = asdict(result)
                self.repository.save_game(game)
                self.completed_games += 1
                for player in game.players:
                    linked = self.sessions.get(player.persona_id)
                    if linked is not None:
                        linked.game_id = None
                        linked.matchmaking_state = "IDLE"
                    self.sessions.pop(player.persona_id, None)
            return inserted

    def metrics(self) -> dict[str, int]:
        with self.lock:
            active = sum(1 for g in self.games.values() if g.state not in (GameState.POST_GAME, GameState.DESTROYED))
            return {"searching": len(self.queue), "active_games": active, "completed_games": self.completed_games}


class SlidingWindowRateLimiter:
    def __init__(self, limit: int, window_seconds: int):
        self.limit, self.window = max(1, int(limit)), max(1, int(window_seconds))
        self.lock = threading.RLock()
        self.events: dict[str, list[float]] = {}

    def allow(self, key: str) -> bool:
        now = time.monotonic()
        with self.lock:
            recent = [stamp for stamp in self.events.get(key, []) if now - stamp < self.window]
            if len(recent) >= self.limit:
                self.events[key] = recent
                return False
            recent.append(now)
            self.events[key] = recent
            return True
