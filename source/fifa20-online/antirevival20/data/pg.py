"""PostgreSQL for the AntiRevival 20 Server through the libpq that ships with the runtime's PostgreSQL (ctypes, no extra
package). One connection type serves both styles the FIFA 20 code was written in:

* sqlite3 style (club storage, ``State``): ``conn.execute("... ?", params)``, rows read by index or column name,
  ``executescript``, implicit transactions on the first write, ``commit()``;
* psycopg style (coordination, market): ``connect(url, autocommit=False)``, ``conn.cursor()``, ``%s`` placeholders,
  ``conn.transaction()``.

SQLite dialect is translated where the existing code uses it: ``?`` placeholders, ``INSERT OR IGNORE``, ``BEGIN
IMMEDIATE``, ``PRAGMA`` (dropped), and in DDL ``INTEGER`` -> ``BIGINT`` (SQLite integers are 64-bit), ``INTEGER PRIMARY KEY
AUTOINCREMENT`` -> ``BIGSERIAL PRIMARY KEY``, ``REAL`` / ``BLOB``. Values travel as text; PostgreSQL infers parameter types.
"""
from __future__ import annotations

import ctypes
import json
import os
import re
import sys
import threading
from pathlib import Path
from typing import Any, Iterable, Sequence

_LIB: Any = None
_LIB_LOCK = threading.Lock()

# libpq constants
CONNECTION_OK = 0
PGRES_COMMAND_OK, PGRES_TUPLES_OK = 1, 2
PQTRANS_IDLE = 0


class Error(Exception):
    """A PostgreSQL error (``sqlstate`` names the condition)."""

    def __init__(self, message: str, sqlstate: str = ""):
        super().__init__(message)
        self.sqlstate = sqlstate


class IntegrityError(Error):
    pass


class OperationalError(Error):
    pass


def bin_directory() -> Path:
    """The PostgreSQL binaries: ANTIREVIVAL20_POSTGRES_BIN, else the runtime's fifa21-online/postgres/win-x64/bin."""
    override = os.environ.get("ANTIREVIVAL20_POSTGRES_BIN", "").strip()
    if override:
        return Path(override)
    # The one-file server program (AntiRevival20-Server.exe) unpacks to a temp folder: also look beside the program.
    starts = [Path(__file__).resolve()] + ([Path(sys.executable).resolve()] if getattr(sys, "frozen", False) else [])
    for parent in (p for start in starts for p in start.parents):
        candidate = parent / "fifa21-online" / "postgres" / "win-x64" / "bin"
        if (candidate / "libpq.dll").exists():
            return candidate
    raise OperationalError("PostgreSQL binaries were not found (fifa21-online/postgres/win-x64/bin)")


def _lib() -> Any:
    global _LIB
    with _LIB_LOCK:
        if _LIB is None:
            if os.name == "nt":
                directory = bin_directory()
                if hasattr(os, "add_dll_directory"):
                    os.add_dll_directory(str(directory))
                lib = ctypes.CDLL(str(directory / "libpq.dll"))
            else:   # the Linux VPS: the system's libpq (apt package libpq5)
                import ctypes.util
                lib = ctypes.CDLL(ctypes.util.find_library("pq") or "libpq.so.5")
            p, i, s = ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p
            for name, res, args in (
                ("PQconnectdb", p, [s]), ("PQstatus", i, [p]), ("PQerrorMessage", s, [p]), ("PQfinish", None, [p]),
                ("PQexecParams", p, [p, s, i, p, p, p, p, i]), ("PQresultStatus", i, [p]),
                ("PQresultErrorMessage", s, [p]), ("PQresultErrorField", s, [p, i]), ("PQclear", None, [p]),
                ("PQntuples", i, [p]), ("PQnfields", i, [p]), ("PQfname", s, [p, i]), ("PQftype", ctypes.c_uint, [p, i]),
                ("PQgetvalue", p, [p, i, i]), ("PQgetlength", i, [p, i, i]), ("PQgetisnull", i, [p, i, i]),
                ("PQcmdTuples", s, [p]), ("PQtransactionStatus", i, [p]), ("PQexec", p, [p, s]),
                ("PQsetClientEncoding", i, [p, s]),
            ):
                fn = getattr(lib, name)
                fn.restype = res
                fn.argtypes = args
            _LIB = lib
        return _LIB


# ----------------------------------------------------------------------------------------------- SQL translation
_DDL = re.compile(r"^\s*(CREATE|ALTER)\b", re.I)


def _split_statements(script: str) -> list[str]:
    out, buf, quote = [], [], ""
    for ch in script:
        if quote:
            buf.append(ch)
            if ch == quote:
                quote = ""
            continue
        if ch in ("'", '"'):
            quote = ch
            buf.append(ch)
        elif ch == ";":
            out.append("".join(buf))
            buf = []
        else:
            buf.append(ch)
    out.append("".join(buf))
    return [s.strip() for s in out if s.strip()]


def translate(sql: str) -> tuple[str, int]:
    """SQLite/psycopg SQL -> PostgreSQL with $n placeholders. Returns (sql, placeholder count)."""
    text = sql.strip()
    if re.match(r"^PRAGMA\b", text, re.I):
        return "", 0
    text = re.sub(r"^BEGIN\s+(IMMEDIATE|EXCLUSIVE|DEFERRED)\b", "BEGIN", text, flags=re.I)
    ignore = re.match(r"^INSERT\s+OR\s+IGNORE\s+INTO\b", text, re.I)
    if ignore:
        text = "INSERT INTO" + text[ignore.end():]
        text = text.rstrip().rstrip(";") + " ON CONFLICT DO NOTHING"
    if _DDL.match(text):
        text = re.sub(r"\bINTEGER\s+PRIMARY\s+KEY\s+AUTOINCREMENT\b", "BIGSERIAL PRIMARY KEY", text, flags=re.I)
        text = re.sub(r"\bINTEGER\b", "BIGINT", text, flags=re.I)
        text = re.sub(r"\bREAL\b", "DOUBLE PRECISION", text, flags=re.I)
        text = re.sub(r"\bBLOB\b", "BYTEA", text, flags=re.I)
        text = re.sub(r"\s+COLLATE\s+NOCASE\b", "", text, flags=re.I)
    # Placeholders: ? and %s outside quotes become $1..$n.
    out, n, quote, i = [], 0, "", 0
    while i < len(text):
        ch = text[i]
        if quote:
            if ch == "%" and text[i:i + 2] == "%%":     # psycopg unescapes %% inside literals too
                i += 1
            elif ch == quote:
                quote = ""
            out.append(ch)
        elif ch in ("'", '"'):
            quote = ch
            out.append(ch)
        elif ch == "?":
            n += 1
            out.append(f"${n}")
        elif ch == "%" and text[i:i + 2] == "%s":
            n += 1
            out.append(f"${n}")
            i += 1
        elif ch == "%" and text[i:i + 2] == "%%":
            out.append("%")
            i += 1
        else:
            out.append(ch)
        i += 1
    return "".join(out), n


def _param(value: Any) -> bytes | None:
    if value is None:
        return None
    if isinstance(value, bool):
        return b"1" if value else b"0"           # valid for BOOLEAN and integer columns alike
    if isinstance(value, (int, float)):
        return repr(value).encode() if isinstance(value, float) else str(value).encode()
    if isinstance(value, (bytes, bytearray, memoryview)):
        return ("\\x" + bytes(value).hex()).encode()
    if isinstance(value, (list, tuple)):
        def element(v: Any) -> str:
            if v is None:
                return "NULL"
            s = str(int(v)) if isinstance(v, bool) else str(v)
            return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'
        return ("{" + ",".join(element(v) for v in value) + "}").encode("utf-8")
    if isinstance(value, dict):
        return json.dumps(value).encode("utf-8")
    return str(value).encode("utf-8")


_INT_OIDS = {20, 21, 23, 26}
_FLOAT_OIDS = {700, 701, 1700}


def _convert(raw: bytes, oid: int) -> Any:
    if oid in _INT_OIDS:
        return int(raw)
    if oid in _FLOAT_OIDS:
        value = float(raw)
        return int(value) if oid == 1700 and value.is_integer() else value
    if oid == 16:
        return raw == b"t"
    if oid == 17:
        return bytes.fromhex(raw[2:].decode()) if raw.startswith(b"\\x") else raw
    if oid in (1016, 1007):                      # bigint[] / int[]
        inner = raw.decode()[1:-1]
        return [int(v) for v in inner.split(",") if v and v != "NULL"]
    return raw.decode("utf-8")


class Row(tuple):
    """A result row read by index or by column name (like sqlite3.Row)."""

    _names: tuple[str, ...] = ()

    def __new__(cls, values: Iterable[Any], names: tuple[str, ...]):
        row = super().__new__(cls, values)
        row._names = names
        return row

    def __getitem__(self, key: Any) -> Any:  # type: ignore[override]
        if isinstance(key, str):
            try:
                return tuple.__getitem__(self, self._names.index(key))
            except ValueError:
                lowered = key.lower()
                for index, name in enumerate(self._names):
                    if name.lower() == lowered:
                        return tuple.__getitem__(self, index)
                raise IndexError(f"No item with that key: {key}") from None
        return tuple.__getitem__(self, key)

    def keys(self) -> list[str]:
        return list(self._names)


class Cursor:
    def __init__(self, connection: "Connection"):
        self.connection = connection
        self._rows: list[Row] = []
        self._at = 0
        self.rowcount = -1
        self.description: list[tuple] | None = None

    def execute(self, sql: str, params: Sequence[Any] | None = None) -> "Cursor":
        self._rows, self._at, self.rowcount, self.description = self.connection._run(sql, params)
        return self

    def executemany(self, sql: str, seq: Iterable[Sequence[Any]]) -> "Cursor":
        total = 0
        for params in seq:
            self.execute(sql, params)
            total += max(0, self.rowcount)
        self.rowcount = total
        return self

    def executescript(self, script: str) -> "Cursor":
        self.connection.executescript(script)
        return self

    def fetchone(self) -> Row | None:
        if self._at >= len(self._rows):
            return None
        row = self._rows[self._at]
        self._at += 1
        return row

    def fetchall(self) -> list[Row]:
        rows = self._rows[self._at:]
        self._at = len(self._rows)
        return rows

    def fetchmany(self, size: int = 1) -> list[Row]:
        rows = self._rows[self._at:self._at + size]
        self._at += len(rows)
        return rows

    def __iter__(self):
        while True:
            row = self.fetchone()
            if row is None:
                return
            yield row

    def close(self) -> None:
        self._rows = []

    def __enter__(self) -> "Cursor":
        return self

    def __exit__(self, *exc: Any) -> None:
        self.close()


class _Transaction:
    def __init__(self, connection: "Connection"):
        self.connection = connection

    def __enter__(self) -> "Connection":
        self.connection._begin()
        return self.connection

    def __exit__(self, kind: Any, value: Any, trace: Any) -> None:
        if kind is None:
            self.connection.commit()
        else:
            self.connection.rollback()


class Connection:
    """One libpq connection; not thread-safe (callers hold their own lock, as with sqlite3)."""

    def __init__(self, conninfo: str, *, autocommit: bool = False, schema: str | None = None, pool: "Pool | None" = None):
        self._lib = _lib()
        self._pg = self._lib.PQconnectdb(conninfo.encode("utf-8"))
        if not self._pg or self._lib.PQstatus(self._pg) != CONNECTION_OK:
            message = (self._lib.PQerrorMessage(self._pg) or b"").decode("utf-8", "replace") if self._pg else "out of memory"
            if self._pg:
                self._lib.PQfinish(self._pg)
            self._pg = None
            raise OperationalError("PostgreSQL connection failed: " + message.strip())
        self._lib.PQsetClientEncoding(self._pg, b"UTF8")
        self._exec_raw("SET client_min_messages TO warning")
        self.autocommit = autocommit
        self.row_factory = None          # accepted for sqlite3 compatibility; rows always read by index or name
        self.isolation_level = None
        self._pool = pool
        self.schema = schema
        if schema:
            self._run(f'CREATE SCHEMA IF NOT EXISTS "{schema}"', None)
            self._run(f'SET search_path TO "{schema}"', None)

    # -- core
    def _in_transaction(self) -> bool:
        return self._lib.PQtransactionStatus(self._pg) != PQTRANS_IDLE

    def _begin(self) -> None:
        if not self._in_transaction():
            self._exec_raw("BEGIN")

    def _exec_raw(self, sql: str) -> None:
        result = self._lib.PQexec(self._pg, sql.encode("utf-8"))
        try:
            self._check(result, sql)
        finally:
            self._lib.PQclear(result)

    def _check(self, result: Any, sql: str) -> int:
        status = self._lib.PQresultStatus(result) if result else -1
        if status not in (PGRES_COMMAND_OK, PGRES_TUPLES_OK):
            message = (self._lib.PQresultErrorMessage(result) or self._lib.PQerrorMessage(self._pg) or b"").decode("utf-8", "replace")
            state = (self._lib.PQresultErrorField(result, ord("C")) or b"").decode() if result else ""
            if state.startswith("23"):
                raise IntegrityError(message.strip(), state)
            raise Error(f"{message.strip()} [{state}] in: {sql[:200]}", state)
        return status

    def _run(self, sql: str, params: Sequence[Any] | None):
        if self._pg is None:
            raise OperationalError("connection is closed")
        sql = self._replace_to_upsert(sql)
        text, count = translate(sql)
        if not text:
            return [], 0, -1, None
        head = text.lstrip()[:8].upper()
        if head.startswith(("BEGIN", "START")):
            if not self._in_transaction():
                self._exec_raw(text)     # keeps ISOLATION LEVEL ...
            return [], 0, -1, None
        if head.startswith(("COMMIT", "END")):
            self.commit()
            return [], 0, -1, None
        if head.startswith("ROLLBACK"):
            self.rollback()
            return [], 0, -1, None
        if not self.autocommit and not head.startswith("SELECT") and not head.startswith("SET") \
                and not head.startswith("CREATE S"):
            self._begin()                # sqlite3: a write opens a transaction that commit() ends
        values = list(params or ())
        if len(values) != count:
            raise Error(f"{count} placeholders but {len(values)} parameters in: {sql[:200]}")
        encoded = [_param(v) for v in values]
        array = (ctypes.c_char_p * max(1, len(encoded)))(*encoded) if encoded else None
        result = self._lib.PQexecParams(self._pg, text.encode("utf-8"), len(encoded), None,
                                        ctypes.cast(array, ctypes.c_void_p) if array else None, None, None, 0)
        try:
            status = self._check(result, text)
            rows: list[Row] = []
            description = None
            if status == PGRES_TUPLES_OK:
                nfields = self._lib.PQnfields(result)
                names = tuple(self._lib.PQfname(result, j).decode("utf-8") for j in range(nfields))
                oids = [self._lib.PQftype(result, j) for j in range(nfields)]
                description = [(name, oid, None, None, None, None, None) for name, oid in zip(names, oids)]
                for r in range(self._lib.PQntuples(result)):
                    values_out = []
                    for j in range(nfields):
                        if self._lib.PQgetisnull(result, r, j):
                            values_out.append(None)
                        else:
                            length = self._lib.PQgetlength(result, r, j)
                            raw = ctypes.string_at(self._lib.PQgetvalue(result, r, j), length)
                            values_out.append(_convert(raw, oids[j]))
                    rows.append(Row(values_out, names))
                rowcount = len(rows)
            else:
                affected = self._lib.PQcmdTuples(result) or b""
                rowcount = int(affected) if affected else -1
            return rows, 0, rowcount, description
        finally:
            self._lib.PQclear(result)

    _REPLACE = re.compile(r"^\s*INSERT\s+OR\s+REPLACE\s+INTO\s+\"?(\w+)\"?\s*\(([^)]*)\)", re.I)

    def _replace_to_upsert(self, sql: str) -> str:
        """SQLite INSERT OR REPLACE -> INSERT ... ON CONFLICT (primary key) DO UPDATE SET every other column."""
        match = self._REPLACE.match(sql)
        if not match:
            return sql
        table = match.group(1)
        columns = [c.strip().strip('"') for c in match.group(2).split(",")]
        if not hasattr(self, "_primary_keys"):
            self._primary_keys: dict[str, list[str]] = {}
        if table not in self._primary_keys:
            rows, _at, _count, _desc = self._run(
                "SELECT a.attname FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid "
                "AND a.attnum = ANY(i.indkey) WHERE i.indrelid = to_regclass(?) AND i.indisprimary", (table,))
            self._primary_keys[table] = [str(r[0]) for r in rows]
        keys = self._primary_keys[table]
        if not keys:
            raise Error(f"INSERT OR REPLACE into {table}: the table has no primary key")
        updates = [c for c in columns if c not in keys]
        tail = (f" ON CONFLICT ({', '.join(keys)}) DO UPDATE SET " + ", ".join(f"{c}=EXCLUDED.{c}" for c in updates)
                if updates else f" ON CONFLICT ({', '.join(keys)}) DO NOTHING")
        rest = sql[match.end(1):].lstrip('"')          # "(columns) VALUES (...)"
        return f"INSERT INTO {table}" + rest.rstrip().rstrip(";") + tail

    # -- sqlite3 / psycopg API
    def execute(self, sql: str, params: Sequence[Any] | None = None) -> Cursor:
        return Cursor(self).execute(sql, params)

    def executemany(self, sql: str, seq: Iterable[Sequence[Any]]) -> Cursor:
        return Cursor(self).executemany(sql, seq)

    def executescript(self, script: str) -> None:
        for statement in _split_statements(script):
            self._run(statement, None)
        if not self.autocommit:
            self.commit()

    def cursor(self) -> Cursor:
        return Cursor(self)

    def transaction(self) -> _Transaction:
        return _Transaction(self)

    def commit(self) -> None:
        if self._pg is not None and self._in_transaction():
            self._exec_raw("COMMIT")

    def rollback(self) -> None:
        if self._pg is not None and self._in_transaction():
            self._exec_raw("ROLLBACK")

    def close(self) -> None:
        if self._pg is None:
            return
        if self._pool is not None and self._pool.give_back(self):
            return
        self._finish()

    def _finish(self) -> None:
        if self._pg is not None:
            try:
                self.rollback()
            except Error:
                pass
            self._lib.PQfinish(self._pg)
            self._pg = None

    def __enter__(self) -> "Connection":
        return self

    def __exit__(self, kind: Any, value: Any, trace: Any) -> None:
        if kind is None:
            self.commit()
        else:
            self.rollback()

    def __del__(self) -> None:
        try:
            self._finish()
        except Exception:
            pass


class Pool:
    """Idle connections kept for reuse: a new PostgreSQL connection costs a SCRAM handshake."""

    def __init__(self, conninfo: str, schema: str | None = None, size: int = 8):
        self.conninfo, self.schema, self.size = conninfo, schema, size
        self._idle: list[Connection] = []
        self._lock = threading.Lock()

    def connect(self, autocommit: bool = False) -> Connection:
        with self._lock:
            connection = self._idle.pop() if self._idle else None
        if connection is None:
            connection = Connection(self.conninfo, autocommit=autocommit, schema=self.schema, pool=self)
        connection.autocommit = autocommit
        return connection

    def give_back(self, connection: Connection) -> bool:
        try:
            connection.rollback()
        except Error:
            return False
        with self._lock:
            if len(self._idle) < self.size:
                self._idle.append(connection)
                return True
        return False

    def close(self) -> None:
        with self._lock:
            idle, self._idle = self._idle, []
        for connection in idle:
            connection._finish()


# -------------------------------------------------------------------------- psycopg-compatible module surface
_POOLS: dict[tuple[str, str | None], Pool] = {}
_POOLS_LOCK = threading.Lock()


def conninfo_from_url(url: str) -> tuple[str, str | None]:
    """postgresql://user:pass@host:port/db?schema=name -> (libpq conninfo, schema)."""
    from urllib.parse import urlsplit, parse_qs, unquote
    parts = urlsplit(url)
    query = parse_qs(parts.query)
    schema = (query.get("schema") or [None])[0]
    fields = {"host": parts.hostname or "127.0.0.1", "port": str(parts.port or 5432),
              "dbname": (parts.path or "/").lstrip("/") or "postgres",
              "user": unquote(parts.username or ""), "password": unquote(parts.password or ""),
              "connect_timeout": "10"}
    conninfo = " ".join(f"{k}='{v}'" for k, v in fields.items() if v)
    return conninfo, schema


def connect(url_or_conninfo: str, autocommit: bool = False, schema: str | None = None) -> Connection:
    if url_or_conninfo.startswith(("postgresql://", "postgres://")):
        conninfo, url_schema = conninfo_from_url(url_or_conninfo)
        schema = schema or url_schema
    else:
        conninfo = url_or_conninfo
    key = (conninfo, schema)
    with _POOLS_LOCK:
        pool = _POOLS.get(key)
        if pool is None:
            pool = _POOLS[key] = Pool(conninfo, schema)
    return pool.connect(autocommit=autocommit)


def close_all_pools() -> None:
    with _POOLS_LOCK:
        pools = list(_POOLS.values())
        _POOLS.clear()
    for pool in pools:
        pool.close()
