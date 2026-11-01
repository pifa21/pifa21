"""SQLite -> PostgreSQL migration of a FIFA 20 host's data, and the rollback (PostgreSQL -> SQLite).

Layout on PostgreSQL (one database):
* ``club_main``            <- data/localfut20.sqlite3 (the host's own club)
* ``club_<persona id>``    <- data/players/persona-<id>.sqlite3 (one schema per club)
  The server then moves every club into FIFA 21's ``ultimateteam`` tables (club_layout, verified) and keeps each schema
  as ``club_<...>__legacy``; the rollback writes clubs from ``ultimateteam``.
* ``public``               <- data/online-coordination.sqlite3 (accounts, sessions, games, results, transfer market)
* ``ar20_meta``            migration journal and the original SQLite DDL (used by the rollback)

The migration never writes to the SQLite files: it copies them to a backup folder first, copies every table, and
verifies row counts and a content checksum per table before it reports success. The rollback exports PostgreSQL to a
staging folder, verifies it the same way, then moves the old SQLite files to a backup folder and puts the export in place.
"""
from __future__ import annotations

import hashlib
import json
import shutil
import sqlite3
import sys
import time
from pathlib import Path
from typing import Any, Callable

from . import pg

COORDINATION_FILE = "online-coordination.sqlite3"
MAIN_FILE = "localfut20.sqlite3"
HOST_PERSONA = 900000002          # the host's own club (anti_revival_fifa20.host_settings persona_id)
_BOOL_COLUMNS = {("accounts", "enabled"), ("market_listings", "coins_settled")}


class MigrationError(RuntimeError):
    pass


def _sqlite_ro(path: Path) -> sqlite3.Connection:
    return sqlite3.connect(f"file:{path.as_posix()}?mode=ro", uri=True, timeout=30)


def _sources(data_dir: Path) -> list[tuple[str, Path]]:
    out = []
    if (data_dir / MAIN_FILE).exists():
        out.append(("club_main", data_dir / MAIN_FILE))
    for shard in sorted((data_dir / "players").glob("persona-*.sqlite3")):
        suffix = shard.stem.split("-", 1)[1]
        if suffix.isdigit():
            out.append(("club_" + suffix, shard))
    if (data_dir / COORDINATION_FILE).exists():
        out.append(("public", data_dir / COORDINATION_FILE))
    return out


def backup_sqlite(data_dir: Path, backup_dir: Path) -> list[Path]:
    """Consistent copies (SQLite backup API, works while the server runs) of every database file."""
    copied = []
    for _, path in _sources(data_dir):
        target = backup_dir / path.relative_to(data_dir)
        target.parent.mkdir(parents=True, exist_ok=True)
        src, dst = _sqlite_ro(path), sqlite3.connect(target)
        try:
            src.backup(dst)
        finally:
            src.close()
            dst.close()
        copied.append(target)
    return copied


def _norm(value: Any) -> str:
    if isinstance(value, bool):
        return str(int(value))
    if isinstance(value, float):
        return repr(int(value)) if value.is_integer() else repr(value)
    if isinstance(value, (bytes, bytearray, memoryview)):
        return "x" + bytes(value).hex()
    return "N" if value is None else str(value)


def _digest(rows: list[tuple]) -> str:
    h = hashlib.sha256()
    for row in sorted("\x1f".join(_norm(v) for v in r) for r in rows):
        h.update(row.encode("utf-8"))
        h.update(b"\x1e")
    return h.hexdigest()


def _sqlite_tables(conn: sqlite3.Connection) -> list[tuple[str, str]]:
    return [(n, s) for n, s in conn.execute(
        "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY rowid")]   # creation order: FK targets first


def _columns(conn: sqlite3.Connection, table: str) -> list[str]:
    return [row[1] for row in conn.execute(f'PRAGMA table_info("{table}")')]


def _pg_columns(conn: pg.Connection, schema: str, table: str) -> list[str]:
    return [r[0] for r in conn.execute(
        "SELECT column_name FROM information_schema.columns WHERE table_schema=? AND table_name=? ORDER BY ordinal_position",
        (schema, table))]


def _ensure_meta(conn: pg.Connection) -> None:
    conn.executescript("""
        CREATE SCHEMA IF NOT EXISTS ar20_meta;
        CREATE TABLE IF NOT EXISTS ar20_meta.migrations(id BIGSERIAL PRIMARY KEY, kind TEXT NOT NULL, at BIGINT NOT NULL,
            source TEXT NOT NULL, report TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS ar20_meta.sqlite_ddl(scope TEXT NOT NULL, name TEXT NOT NULL, type TEXT NOT NULL,
            sql TEXT NOT NULL, PRIMARY KEY(scope, name));
    """)


def _create_coordination(url: str) -> None:
    """The coordination and market tables with their PostgreSQL types (booleans), made by the server's own code."""
    localfut = str(Path(__file__).resolve().parents[2] / "localfut20")
    if localfut not in sys.path:
        sys.path.append(localfut)
    import online, shared_market  # noqa: E401
    online.PostgreSQLCoordinationRepository(url)
    shared_market.SharedMarket(url, Path("unused.sqlite3"))


def migrate(data_dir: Path, url: str, backup_dir: Path, log: Callable[[str], None] = print) -> dict[str, Any]:
    data_dir = Path(data_dir)
    sources = _sources(data_dir)
    if not sources:
        raise MigrationError(f"no FIFA 20 databases in {data_dir}")
    conninfo, _ = pg.conninfo_from_url(url)
    admin = pg.Connection(conninfo, autocommit=True)
    try:
        _ensure_meta(admin)
        if admin.execute("SELECT 1 FROM ar20_meta.migrations WHERE kind='sqlite-to-postgres'").fetchone():
            raise MigrationError("this database already holds migrated clubs; roll back first or use a new database")
        existing = [r[0] for r in admin.execute(
            "SELECT schema_name FROM information_schema.schemata WHERE schema_name LIKE 'club!_%' ESCAPE '!'")]
        if existing:
            raise MigrationError(f"club schemas already exist ({', '.join(existing[:5])}); refusing to mix data")
    finally:
        admin._finish()

    copies = backup_sqlite(data_dir, backup_dir)
    log(f"backed up {len(copies)} databases to {backup_dir}")
    _create_coordination(url)
    report: dict[str, Any] = {"backup": str(backup_dir), "schemas": {}}
    conn = pg.Connection(conninfo)
    try:
        conn.execute("SET session_replication_role = replica")   # rows arrive in any order; FKs hold in the source
        conn.execute("BEGIN")                                       # CREATE SCHEMA included: all or nothing
        for schema, path in sources:
            src = _sqlite_ro(path)
            tables: dict[str, dict[str, Any]] = {}
            try:
                if schema != "public":
                    conn.execute(f'CREATE SCHEMA "{schema}"')
                for table, ddl in _sqlite_tables(src):
                    columns = _columns(src, table)
                    if schema == "public":
                        if not _pg_columns(conn, "public", table):
                            conn.execute(_qualify(ddl, "public"))
                        missing = set(columns) - set(_pg_columns(conn, "public", table))
                        if missing:
                            raise MigrationError(f"public.{table} lacks columns {sorted(missing)}")
                        conn.execute(f'DELETE FROM public."{table}"')   # seed rows (counters) give way to the source's
                    else:
                        conn.execute(_qualify(ddl, schema))
                    rows = src.execute(f'SELECT {", ".join(chr(34) + c + chr(34) for c in columns)} FROM "{table}"').fetchall()
                    marks = ",".join("?" * len(columns))
                    insert = f'INSERT INTO "{schema}"."{table}" ({", ".join(chr(34) + c + chr(34) for c in columns)}) VALUES ({marks})'
                    for row in rows:
                        conn.execute(insert, row)
                    tables[table] = {"rows": len(rows), "sha256": _digest(rows), "columns": columns}
                if schema != "public":
                    for name, ddl in src.execute(
                            "SELECT name, sql FROM sqlite_master WHERE type='index' AND sql IS NOT NULL"):
                        conn.execute(_qualify(ddl, schema, index=True))
                    if schema == "club_main" or not conn.execute(
                            "SELECT 1 FROM ar20_meta.sqlite_ddl WHERE scope='club' LIMIT 1").fetchone():
                        for name, kind, ddl in src.execute(
                                "SELECT name, type, sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%'"):
                            conn.execute("INSERT INTO ar20_meta.sqlite_ddl VALUES(?,?,?,?) ON CONFLICT (scope, name) DO UPDATE "
                                         "SET type=excluded.type, sql=excluded.sql", ("club", name, kind, ddl))
                else:
                    for name, kind, ddl in src.execute(
                            "SELECT name, type, sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%'"):
                        conn.execute("INSERT INTO ar20_meta.sqlite_ddl VALUES(?,?,?,?) ON CONFLICT (scope, name) DO UPDATE "
                                     "SET type=excluded.type, sql=excluded.sql", ("coordination", name, kind, ddl))
                _reset_sequences(conn, schema)
            finally:
                src.close()
            report["schemas"][schema] = {"source": str(path), "tables": tables}
            log(f"copied {path.name} -> {schema} ({sum(t['rows'] for t in tables.values())} rows)")
        conn.execute("SET session_replication_role = origin")
        problems = verify(conn, report)
        if problems:
            conn.rollback()
            raise MigrationError("verification failed, nothing was kept: " + "; ".join(problems[:10]))
        conn.execute("INSERT INTO ar20_meta.migrations(kind, at, source, report) VALUES(?,?,?,?)",
                     ("sqlite-to-postgres", int(time.time()), str(data_dir), json.dumps(report)))
        conn.commit()                    # one transaction: a failure anywhere above leaves PostgreSQL untouched
    except BaseException:
        conn.rollback()
        raise
    finally:
        conn._finish()
    log("verified every table (row counts and checksums)")
    return report


def _qualify(ddl: str, schema: str, index: bool = False) -> str:
    """SQLite CREATE TABLE/INDEX -> PostgreSQL, in the given schema."""
    import re
    text = pg.translate(ddl)[0]
    if index:
        return re.sub(r'\bON\s+"?(\w+)"?', lambda m: f'ON "{schema}"."{m.group(1)}"', text, count=1, flags=re.I)
    text = re.sub(r'\bREFERENCES\s+"?(\w+)"?\s*\(', lambda m: f'REFERENCES "{schema}"."{m.group(1)}"(', text, flags=re.I)
    return re.sub(r'^(CREATE\s+TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?)"?(\w+)"?', lambda m: f'{m.group(1)}"{schema}"."{m.group(2)}"',
                  text, count=1, flags=re.I)


def _reset_sequences(conn: pg.Connection, schema: str) -> None:
    for table, column in conn.execute(
            "SELECT table_name, column_name FROM information_schema.columns WHERE table_schema=? "
            "AND column_default LIKE 'nextval(%%'", (schema,)).fetchall():
        conn.execute(f"SELECT setval(pg_get_serial_sequence('\"{schema}\".\"{table}\"', '{column}'), "
                     f'COALESCE((SELECT MAX("{column}") FROM "{schema}"."{table}"), 0) + 1, false)')


def verify(conn: pg.Connection, report: dict[str, Any]) -> list[str]:
    problems = []
    for schema, entry in report["schemas"].items():
        for table, expected in entry["tables"].items():
            columns = ", ".join(f'"{c}"' for c in expected["columns"])
            rows = [tuple(r) for r in conn.execute(f'SELECT {columns} FROM "{schema}"."{table}"').fetchall()]
            if len(rows) != expected["rows"]:
                problems.append(f"{schema}.{table}: {len(rows)} rows, expected {expected['rows']}")
            elif _digest(rows) != expected["sha256"]:
                problems.append(f"{schema}.{table}: content differs")
    return problems


# --------------------------------------------------------------------------------------------- rollback / export
def _club_layout():
    localfut = str(Path(__file__).resolve().parents[2] / "localfut20")
    if localfut not in sys.path:
        sys.path.append(localfut)
    import club_layout  # noqa: E402
    return club_layout


def export_sqlite(url: str, out_dir: Path, log: Callable[[str], None] = print,
                  main_persona: int = HOST_PERSONA) -> dict[str, Any]:
    """Write every PostgreSQL club and the coordination data as FIFA 20 SQLite files under out_dir (must be empty).
    Clubs live in FIFA 21's ``ultimateteam`` tables (3.0.21+); each becomes a SQLite file in that same layout."""
    out_dir = Path(out_dir)
    if out_dir.exists() and any(out_dir.iterdir()):
        raise MigrationError(f"{out_dir} is not empty")
    (out_dir / "players").mkdir(parents=True, exist_ok=True)
    layout = _club_layout()
    conninfo, _ = pg.conninfo_from_url(url)
    conn = pg.Connection(conninfo)
    report: dict[str, Any] = {"schemas": {}}
    try:
        ddl = [(n, k, s) for n, k, s in conn.execute(
            "SELECT name, type, sql FROM ar20_meta.sqlite_ddl WHERE scope='coordination' ORDER BY type DESC, name")]
        if not ddl:
            raise MigrationError("no SQLite layout recorded (this database was not made by the migration)")
        layout.upgrade_postgres(conn, main_persona, log)       # clubs not opened since the migration move first (verified)
        conn.execute("BEGIN ISOLATION LEVEL REPEATABLE READ")      # one consistent snapshot of every club
        for (club_id,) in conn.execute(f"SELECT id FROM {layout.SCHEMA}.clubs ORDER BY id").fetchall():
            club_id = int(club_id)
            if club_id == int(main_persona):
                target = out_dir / MAIN_FILE
            elif club_id < 3_000_000_000_000:
                target = out_dir / "players" / f"persona-{club_id}.sqlite3"
            else:
                continue                                           # test/tool clubs have no file of their own
            club = layout.read_club(conn, "pg", club_id)
            dst = sqlite3.connect(target)
            try:
                dst.executescript(layout.ddl("sqlite"))
                layout.write_club(dst, "sqlite", club_id, club, "main.")
                dst.commit()
                problems = layout.differences(club, layout.read_club(dst, "sqlite", club_id, "main."))
                if problems:
                    raise MigrationError(f"export check failed for {target.name}: " + "; ".join(problems[:5]))
            finally:
                dst.close()
            report["schemas"][f"club {club_id}"] = {"target": str(target), "tables": {t: len(r) for t, r in club.items()}}
            log(f"exported club {club_id} -> {target.name} ({sum(len(r) for r in club.values())} rows)")
        target = out_dir / COORDINATION_FILE
        dst = sqlite3.connect(target)
        tables: dict[str, Any] = {}
        try:
            for name, kind, sql in ddl:
                if kind == "table":
                    dst.execute(sql)
            for name, kind, sql in ddl:
                if kind != "table":
                    dst.execute(sql)
            for (table,) in dst.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchall():
                columns = _columns(dst, table)
                have = set(_pg_columns(conn, "public", table))
                if not have:
                    tables[table] = {"rows": 0, "sha256": _digest([]), "columns": columns}
                    continue
                if set(columns) - have:
                    raise MigrationError(f"public.{table} lacks columns {sorted(set(columns) - have)}")
                names = ", ".join(f'"{c}"' for c in columns)
                rows = [tuple(int(v) if isinstance(v, bool) else v for v in r)
                        for r in conn.execute(f'SELECT {names} FROM "public"."{table}"').fetchall()]
                dst.executemany(f'INSERT INTO "{table}" ({names}) VALUES ({",".join("?" * len(columns))})', rows)
                tables[table] = {"rows": len(rows), "sha256": _digest(rows), "columns": columns}
            dst.commit()
            for table, expected in tables.items():
                names = ", ".join(f'"{c}"' for c in expected["columns"])
                back = dst.execute(f'SELECT {names} FROM "{table}"').fetchall()
                if len(back) != expected["rows"] or _digest(back) != expected["sha256"]:
                    raise MigrationError(f"export check failed for {target.name}:{table}")
        finally:
            dst.close()
        report["schemas"]["public"] = {"target": str(target), "tables": {t: v["rows"] for t, v in tables.items()}}
        log(f"exported public -> {target.name} ({sum(report['schemas']['public']['tables'].values())} rows)")
        conn.rollback()
    finally:
        conn._finish()
    return report

def rollback(url: str, data_dir: Path, backup_root: Path, log: Callable[[str], None] = print) -> dict[str, Any]:
    """Back to SQLite with everything played on PostgreSQL: export, verify, then swap the files (old ones kept)."""
    stamp = time.strftime("%Y%m%d-%H%M%S")
    staging = Path(str(data_dir) + f".rollback-{stamp}")
    report = export_sqlite(url, staging, log)
    kept = backup_root / f"pre-rollback-{stamp}"
    for _, path in _sources(Path(data_dir)):
        for suffix in ("", "-wal", "-shm"):
            old = Path(str(path) + suffix)
            if old.exists():
                target = kept / old.relative_to(data_dir)
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.move(str(old), str(target))
    for exported in [*staging.glob("*.sqlite3"), *(staging / "players").glob("*.sqlite3")]:
        target = Path(data_dir) / exported.relative_to(staging)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.move(str(exported), str(target))
    for leftover in (staging / "players", staging):
        try:
            leftover.rmdir()
        except OSError:
            pass
    report["previousSqlite"] = str(kept)
    log(f"SQLite files restored from PostgreSQL; the previous files are in {kept}")
    return report
