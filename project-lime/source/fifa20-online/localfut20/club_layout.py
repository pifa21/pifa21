"""FIFA 21's club data layout for the FIFA 20 server (AntiRevival 3.0.20+).

FIFA 21 keeps every club in one ``ultimateteam`` schema: shared tables keyed by ``club_id`` - ``clubs`` (coins, next item
id, session ids), ``items`` + ``item_extensions`` (each card; game-specific fields in the extension's JSON payload),
``squads`` + ``squad_extensions``, ``unopened_packs``, ``match_settlements``, ``sbc_completed`` and ``legacy_kv``.
FIFA 20 used one schema (or SQLite file) per club with a JSON blob per row. This module stores FIFA 20 clubs in FIFA 21's
tables with FIFA 21's columns; FIFA 20 data that FIFA 21 has no table for (draft runs, SBC squads, the club's own
transfer list, player picks) gets a table in the same schema, keyed by ``club_id`` like the rest.

The server reads through per-connection TEMP views named after the old tables (``items``, ``squads``, ``kv``, ...) that
present one club's rows in the old shape, so FIFA 20's read queries are unchanged; every write goes to the tables
here (``State`` and the modules that share its connection). The same "logical club" (the old row shapes) is used to
upgrade old clubs, to move SQLite clubs into PostgreSQL and back, and to verify each move.
"""
from __future__ import annotations

import json
import zlib
from typing import Any

LAYOUT = "fifa21-ultimateteam-1"
SCHEMA = "ultimateteam"
PAYLOAD_REVISION = 20          # item/squad extension payloads hold FIFA 20's own item/squad JSON
OLD_PREFIX = "fifa20_"          # an upgraded SQLite file keeps its old tables under this prefix

# FIFA 21 keeps these per-club values as columns of ultimateteam.clubs, not as key/value rows.
CLUB_COLUMNS = {"credits": "credits", "next_item_id": "next_item_id", "sid": "sid", "token": "token",
                "established": "established", "nucleus_id": "nucleus_id"}
_INT_COLUMNS = {"credits", "next_item_id", "established", "nucleus_id"}

# FIFA 21 item families (item_definitions.family_id): 1 player, 2 manager, 3 consumable, 4 club cosmetic, 5 other.
_FAMILIES = {"player": 1, "manager": 2, "development": 3, "training": 3, "health": 3, "contract": 3, "fitness": 3,
             "kit": 4, "badge": 4, "custom": 4, "ball": 4, "stadium": 4, "clubitem": 4, "tifo": 4, "celebration": 4}

# The old per-club tables and their columns: the "logical club" every move and check works with.
LOGICAL: dict[str, tuple[str, ...]] = {
    "kv": ("key", "value"),
    "match_settlements": ("event_key", "mode", "result", "coin_award", "recorded_at"),
    "items": ("id", "resource_id", "pile", "data"),
    "squads": ("id", "name", "active", "data"),
    "unopened_packs": ("id", "pack_id", "data"),
    "draft_runs": ("id", "data"),
    "draft_runs_v2": ("mode", "run_id", "active", "data", "updated_at"),
    "sbc_squads": ("challenge_id", "data", "updated_at"),
    "sbc_completions": ("challenge_id", "times_completed", "completed_at"),
    "sbc_set_completions": ("set_id", "times_completed", "completed_at"),
    "auctions": ("trade_id", "item_id", "resource_id", "seller_type", "seller_name", "starting_bid", "current_bid",
                 "buy_now_price", "highest_bidder", "expires_at", "duration", "status", "created_at", "item_data",
                 "coins_claimed", "item_delivered", "watched"),
    "player_pick_tokens": ("token_id", "pool_key", "title", "option_count", "token_json", "pool_json", "status",
                           "created_at", "redeemed_at", "resolved_at"),
    "player_pick_sessions": ("token_id", "status", "created_at", "resolved_at", "selected_candidate_id",
                             "selected_resource_id"),
    "player_pick_candidates": ("candidate_id", "token_id", "ordinal", "resource_id", "owned", "item_json"),
    "player_pick_receipts": ("token_id", "candidate_id", "resource_id", "item_json", "selected_at"),
}
_PICK_TABLES = ("player_pick_tokens", "player_pick_sessions", "player_pick_candidates", "player_pick_receipts")


def club_id_for(stem: str, main: bool, main_persona: int) -> int:
    """The club id (= persona id, so clubs from different files and databases never clash)."""
    if main:
        return int(main_persona)
    if stem.startswith("persona-") and stem[8:].isdigit():
        return int(stem[8:])
    return 3_000_000_000_000 + zlib.crc32(stem.encode("utf-8"))      # other test/tool files: stable and out of range


def family_of(item: dict[str, Any]) -> int:
    return _FAMILIES.get(str(item.get("itemType", "player") or "player").lower(), 5)


def _int(value: Any, default: int = 0) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


# ------------------------------------------------------------------------------------------------------------- DDL
def ddl(dialect: str) -> str:
    """FIFA 21's club tables (pg: schema ultimateteam; sqlite: the club file's main schema)."""
    pg = dialect == "pg"
    t = f"{SCHEMA}." if pg else ""
    ident = "bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY" if pg else "INTEGER PRIMARY KEY AUTOINCREMENT"
    big, js, boolean = ("bigint", "json", "boolean") if pg else ("INTEGER", "TEXT", "INTEGER")
    false, now = ("false", "now()") if pg else ("0", "CURRENT_TIMESTAMP")
    stamp = "timestamptz" if pg else "TEXT"
    head = f"CREATE SCHEMA IF NOT EXISTS {SCHEMA};" if pg else "PRAGMA foreign_keys=ON;"
    return head + f"""
CREATE TABLE IF NOT EXISTS {t}clubs(
    id {big} PRIMARY KEY, persona_id {big} NOT NULL UNIQUE, nucleus_id {big} NOT NULL DEFAULT 0, display_name text,
    credits {big} NOT NULL DEFAULT 0, fifa_points {big} NOT NULL DEFAULT 0, next_item_id {big} NOT NULL DEFAULT 900000000000,
    sid text NOT NULL DEFAULT '', token text NOT NULL DEFAULT '', established {big} NOT NULL DEFAULT 0,
    selected_stadium_id {big}, last_purchase_transaction_id {big} NOT NULL DEFAULT 0, daily_drop_day text,
    last_match_create_is_draft {boolean} NOT NULL DEFAULT {false}, last_draft_slot smallint NOT NULL DEFAULT 0,
    created_at {stamp} NOT NULL DEFAULT {now});
CREATE TABLE IF NOT EXISTS {t}legacy_kv(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, key text NOT NULL, value text NOT NULL,
    UNIQUE(club_id, key));
CREATE TABLE IF NOT EXISTS {t}items(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, native_item_id {big} NOT NULL,
    definition_id {big} NOT NULL, family_id smallint NOT NULL, timestamp {big} NOT NULL, pile text, item_state text,
    untradeable {boolean} NOT NULL, owners {big} NOT NULL, last_sale_price {big} NOT NULL, reward_source text,
    UNIQUE(club_id, native_item_id));
CREATE INDEX IF NOT EXISTS ut_items_club_pile ON {t}items(club_id, pile);
CREATE TABLE IF NOT EXISTS {t}item_extensions(
    item_id {big} PRIMARY KEY REFERENCES {t}items(id) ON DELETE CASCADE, schema_revision {big} NOT NULL,
    payload {js} NOT NULL, wire_representation {js}, source_id {big});
CREATE TABLE IF NOT EXISTS {t}squads(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, native_squad_id {big} NOT NULL,
    name text NOT NULL, active {boolean} NOT NULL, formation text NOT NULL, UNIQUE(club_id, native_squad_id));
CREATE TABLE IF NOT EXISTS {t}squad_extensions(
    squad_id {big} PRIMARY KEY REFERENCES {t}squads(id) ON DELETE CASCADE, schema_revision {big} NOT NULL,
    payload {js} NOT NULL, wire_representation {js});
CREATE TABLE IF NOT EXISTS {t}unopened_packs(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, pack_id {big} NOT NULL,
    source text NOT NULL, created {big} NOT NULL, untradeable {boolean} NOT NULL DEFAULT {false}, contents {js});
CREATE TABLE IF NOT EXISTS {t}match_settlements(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, match_key text NOT NULL,
    response {js}, settled_at {stamp} NOT NULL DEFAULT {now}, UNIQUE(club_id, match_key));
CREATE TABLE IF NOT EXISTS {t}sbc_completed(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, challenge_key text NOT NULL,
    times_completed {big} NOT NULL DEFAULT 1, completed_at {big} NOT NULL DEFAULT 0, UNIQUE(club_id, challenge_key));
CREATE TABLE IF NOT EXISTS {t}sbc_squads(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, challenge_id {big} NOT NULL, payload {js} NOT NULL,
    updated_at {big} NOT NULL, PRIMARY KEY(club_id, challenge_id));
CREATE TABLE IF NOT EXISTS {t}draft_runs(
    id {ident}, club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, mode text NOT NULL, run_id text NOT NULL,
    active {boolean} NOT NULL, payload {js} NOT NULL, updated_at {big} NOT NULL, UNIQUE(club_id, mode, run_id));
CREATE TABLE IF NOT EXISTS {t}club_auctions(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, trade_id {big} NOT NULL, item_id {big} NOT NULL DEFAULT 0,
    resource_id {big} NOT NULL, seller_type text NOT NULL, seller_name text NOT NULL, starting_bid {big} NOT NULL,
    current_bid {big} NOT NULL DEFAULT 0, buy_now_price {big} NOT NULL, highest_bidder text NOT NULL DEFAULT '',
    expires_at {big} NOT NULL, duration {big} NOT NULL, status text NOT NULL DEFAULT 'active', created_at {big} NOT NULL,
    item_data text NOT NULL, coins_claimed {big} NOT NULL DEFAULT 0, item_delivered {big} NOT NULL DEFAULT 0,
    watched {big} NOT NULL DEFAULT 0, PRIMARY KEY(club_id, trade_id));
CREATE TABLE IF NOT EXISTS {t}player_pick_tokens(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, token_id {big} NOT NULL, pool_key text NOT NULL,
    title text NOT NULL, option_count {big} NOT NULL, token_json text NOT NULL, pool_json text NOT NULL,
    status text NOT NULL DEFAULT 'available', created_at {big} NOT NULL, redeemed_at {big}, resolved_at {big},
    PRIMARY KEY(club_id, token_id));
CREATE TABLE IF NOT EXISTS {t}player_pick_sessions(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, token_id {big} NOT NULL,
    status text NOT NULL DEFAULT 'pending', created_at {big} NOT NULL, resolved_at {big}, selected_candidate_id {big},
    selected_resource_id {big}, PRIMARY KEY(club_id, token_id));
CREATE TABLE IF NOT EXISTS {t}player_pick_candidates(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, candidate_id {big} NOT NULL, token_id {big} NOT NULL,
    ordinal {big} NOT NULL, resource_id {big} NOT NULL, owned {big} NOT NULL DEFAULT 0, item_json text NOT NULL,
    PRIMARY KEY(club_id, candidate_id));
CREATE TABLE IF NOT EXISTS {t}player_pick_receipts(
    club_id {big} NOT NULL REFERENCES {t}clubs(id) ON DELETE CASCADE, token_id {big} NOT NULL, candidate_id {big} NOT NULL,
    resource_id {big} NOT NULL, item_json text NOT NULL, selected_at {big} NOT NULL, PRIMARY KEY(club_id, token_id));
"""


# ------------------------------------------------------------------------------------------- the old shape (views)
def logical_selects(dialect: str, club_id: int, prefix: str) -> dict[str, str]:
    """SELECTs that return one club's rows in the old per-club table shapes (``prefix``: the tables' schema)."""
    c, t, pg = int(club_id), prefix, dialect == "pg"
    jfield = (lambda col, name: f"({col}::json->>'{name}')") if pg else (lambda col, name: f"json_extract({col},'$.{name}')")
    quote = (lambda col: f"to_json({col})::text") if pg else (lambda col: f"json_quote({col})")
    flag = lambda col: f"CASE WHEN CAST({col} AS text) IN ('1', 'true') THEN 1 ELSE 0 END"   # boolean or integer
    num = "bigint" if pg else "INTEGER"
    picks = {name: f"SELECT {', '.join(LOGICAL[name])} FROM {t}{name} WHERE club_id={c}" for name in _PICK_TABLES}
    return {
        "kv": (f"SELECT key, value FROM {t}legacy_kv WHERE club_id={c}"
               + "".join(f" UNION ALL SELECT '{key}', CAST({col} AS text) FROM {t}clubs WHERE id={c}"
                         for key, col in CLUB_COLUMNS.items() if col in _INT_COLUMNS)
               + f" UNION ALL SELECT 'sid', {quote('sid')} FROM {t}clubs WHERE id={c}"
               + f" UNION ALL SELECT 'token', {quote('token')} FROM {t}clubs WHERE id={c}"),
        "match_settlements": (f"SELECT match_key AS event_key, {jfield('response', 'mode')} AS mode, "
                              f"{jfield('response', 'result')} AS result, "
                              f"CAST({jfield('response', 'coinAward')} AS {num}) AS coin_award, "
                              f"CAST({jfield('response', 'recordedAt')} AS {num}) AS recorded_at "
                              f"FROM {t}match_settlements WHERE club_id={c}"),
        "items": (f"SELECT i.native_item_id AS id, i.definition_id AS resource_id, i.pile AS pile, e.payload AS data "
                  f"FROM {t}items i JOIN {t}item_extensions e ON e.item_id=i.id WHERE i.club_id={c}"),
        "squads": (f"SELECT s.native_squad_id AS id, s.name AS name, {flag('s.active')} AS active, e.payload AS data "
                   f"FROM {t}squads s JOIN {t}squad_extensions e ON e.squad_id=s.id WHERE s.club_id={c}"),
        "unopened_packs": f"SELECT id, pack_id, contents AS data FROM {t}unopened_packs WHERE club_id={c}",
        "draft_runs": f"SELECT CAST(NULL AS {num}) AS id, CAST(NULL AS text) AS data FROM {t}clubs WHERE 1=0",
        "draft_runs_v2": (f"SELECT mode, run_id, {flag('active')} AS active, payload AS data, updated_at "
                          f"FROM {t}draft_runs WHERE club_id={c}"),
        "sbc_squads": f"SELECT challenge_id, payload AS data, updated_at FROM {t}sbc_squads WHERE club_id={c}",
        "sbc_completions": (f"SELECT CAST(substr(challenge_key, 3) AS {num}) AS challenge_id, times_completed, completed_at "
                            f"FROM {t}sbc_completed WHERE club_id={c} AND challenge_key LIKE 'c:%'"),
        "sbc_set_completions": (f"SELECT CAST(substr(challenge_key, 5) AS {num}) AS set_id, times_completed, completed_at "
                                f"FROM {t}sbc_completed WHERE club_id={c} AND challenge_key LIKE 'set:%'"),
        "auctions": f"SELECT {', '.join(LOGICAL['auctions'])} FROM {t}club_auctions WHERE club_id={c}",
        **picks,
    }


def create_views(conn: Any, dialect: str, club_id: int) -> None:
    """Per-connection TEMP views in the old shape; base tables are always written schema-qualified."""
    prefix = f"{SCHEMA}." if dialect == "pg" else "main."
    temp = "pg_temp" if dialect == "pg" else "temp"
    for name, select in logical_selects(dialect, club_id, prefix).items():
        conn.execute(f"DROP VIEW IF EXISTS {temp}.{name}")
        conn.execute(f"CREATE TEMP VIEW {name} AS {select}")


# ------------------------------------------------------------------------------------------ read / write one club
def _table_exists(conn: Any, dialect: str, prefix: str, name: str) -> bool:
    if dialect == "pg":
        schema = prefix.rstrip(".").strip('"')
        return conn.execute("SELECT 1 FROM information_schema.tables WHERE table_schema=? AND table_name=?",
                            (schema, name)).fetchone() is not None
    schema = prefix.rstrip(".") or "main"
    return conn.execute(f"SELECT 1 FROM {schema}.sqlite_master WHERE type='table' AND name=?", (name,)).fetchone() is not None


def is_legacy(conn: Any, dialect: str, prefix: str, items_table: str = "items") -> bool:
    """True when the old per-club tables are there (items with a JSON ``data`` column)."""
    if not _table_exists(conn, dialect, prefix, items_table):
        return False
    if dialect == "pg":
        schema = prefix.rstrip(".").strip('"')
        return conn.execute("SELECT 1 FROM information_schema.columns WHERE table_schema=? AND table_name=? AND column_name='data'",
                            (schema, items_table)).fetchone() is not None
    schema = prefix.rstrip(".") or "main"
    return any(row[1] == "data" for row in conn.execute(f'PRAGMA {schema}.table_info("{items_table}")'))


def read_legacy(conn: Any, dialect: str, prefix: str, rename: str = "") -> dict[str, list[tuple]]:
    """One club from the old per-club tables (``rename``: a prefix the old tables were renamed with)."""
    out: dict[str, list[tuple]] = {}
    for name, columns in LOGICAL.items():
        table = rename + name
        if not _table_exists(conn, dialect, prefix, table):
            out[name] = []
            continue
        have = {row[0] for row in conn.execute(
            "SELECT column_name FROM information_schema.columns WHERE table_schema=? AND table_name=?",
            (prefix.rstrip(".").strip('"'), table))} if dialect == "pg" else {
            row[1] for row in conn.execute(f'PRAGMA {(prefix.rstrip(".") or "main")}.table_info("{table}")')}
        cols = ", ".join(col if col in have else "NULL" for col in columns)
        out[name] = [tuple(row) for row in conn.execute(f"SELECT {cols} FROM {prefix}{table}").fetchall()]
    return out


def read_club(conn: Any, dialect: str, club_id: int, prefix: str | None = None) -> dict[str, list[tuple]]:
    """One club from FIFA 21's tables, in the old shapes."""
    base = prefix if prefix is not None else (f"{SCHEMA}." if dialect == "pg" else "main.")
    return {name: [tuple(row) for row in conn.execute(select).fetchall()]
            for name, select in logical_selects(dialect, club_id, base).items()}


def item_columns(item_id: int, resource_id: int, pile: Any, data: dict[str, Any]) -> tuple:
    """FIFA 21's item columns, from FIFA 20's item JSON (the JSON itself goes to item_extensions.payload)."""
    return (int(item_id), int(resource_id), family_of(data), _int(data.get("timestamp")), pile,
            str(data.get("itemState") or "free"), bool(data.get("untradeable", False)),
            max(1, _int(data.get("owners"), 1)), _int(data.get("lastSalePrice")))


def _json_value(text: Any, default: int = 0) -> int:
    try:
        return _int(json.loads(text), default)
    except (TypeError, ValueError):
        return default


def _json_obj(text: Any) -> dict[str, Any]:
    try:
        value = json.loads(text) if isinstance(text, str) else text
    except (TypeError, ValueError):
        return {}
    return value if isinstance(value, dict) else {}


def write_club(conn: Any, dialect: str, club_id: int, club: dict[str, list[tuple]], prefix: str | None = None,
               main_persona: int = 0) -> None:
    """Insert one logical club into FIFA 21's tables (inside the caller's transaction)."""
    t = prefix if prefix is not None else (f"{SCHEMA}." if dialect == "pg" else "main.")
    c = int(club_id)
    kv = {str(k): v for k, v in club.get("kv", [])}
    columns = {}
    for key, column in CLUB_COLUMNS.items():
        raw = kv.pop(key, None)
        if raw is None:
            continue
        try:
            value = json.loads(raw)
        except (TypeError, ValueError):
            value = raw
        columns[column] = _int(value) if column in _INT_COLUMNS else str(value)
    names = ["id", "persona_id", *columns]
    update = ", ".join(f"{name}=excluded.{name}" for name in columns)
    conn.execute(f"INSERT INTO {t}clubs({', '.join(names)}) VALUES({', '.join('?' * len(names))}) "
                 f"ON CONFLICT(id) DO {'UPDATE SET ' + update if update else 'NOTHING'}", (c, c, *columns.values()))
    for key, value in kv.items():
        conn.execute(f"INSERT INTO {t}legacy_kv(club_id, key, value) VALUES(?,?,?)", (c, key, str(value)))
    for event_key, mode, result, coin_award, recorded_at in club.get("match_settlements", []):
        response = json.dumps({"mode": mode, "result": result, "coinAward": coin_award, "recordedAt": recorded_at})
        conn.execute(f"INSERT INTO {t}match_settlements(club_id, match_key, response) VALUES(?,?,?)", (c, event_key, response))
    for item_id, resource_id, pile, data in sorted(club.get("items", []), key=lambda r: int(r[0])):
        insert_item(conn, t, c, item_id, resource_id, pile, data)
    for squad_id, name, active, data in sorted(club.get("squads", []), key=lambda r: int(r[0])):
        insert_squad(conn, t, c, squad_id, name, active, data)
    for _row_id, pack_id, data in sorted(club.get("unopened_packs", []), key=lambda r: int(r[0])):
        insert_pack(conn, t, c, pack_id, data)
    drafts = list(club.get("draft_runs_v2", []))
    legacy_draft = next((row for row in club.get("draft_runs", []) if _int(row[0]) == 1), None)
    if not drafts and legacy_draft is not None:          # State._migrate_draft_runs_v2: the old singleton, kept active
        data = _json_obj(legacy_draft[1])
        if data:
            mode = "ONLINE" if str(data.get("mode") or "").upper() == "ONLINE" else "SINGLE_PLAYER"
            data["mode"] = mode
            data.setdefault("runId", f"legacy-{mode.lower()}-1")
            data.setdefault("personaId", _json_value(kv.get("persona_id"), main_persona))
            drafts = [(mode, str(data["runId"]), 1, json.dumps(data), 0)]
    for mode, run_id, active, data, updated_at in drafts:
        conn.execute(f"INSERT INTO {t}draft_runs(club_id, mode, run_id, active, payload, updated_at) VALUES(?,?,?,?,?,?)",
                     (c, mode, run_id, bool(active), data, _int(updated_at)))
    for challenge_id, data, updated_at in club.get("sbc_squads", []):
        conn.execute(f"INSERT INTO {t}sbc_squads(club_id, challenge_id, payload, updated_at) VALUES(?,?,?,?)",
                     (c, int(challenge_id), data, _int(updated_at)))
    for challenge_id, times, completed_at in club.get("sbc_completions", []):
        conn.execute(f"INSERT INTO {t}sbc_completed(club_id, challenge_key, times_completed, completed_at) VALUES(?,?,?,?)",
                     (c, f"c:{int(challenge_id)}", _int(times), _int(completed_at)))
    for set_id, times, completed_at in club.get("sbc_set_completions", []):
        conn.execute(f"INSERT INTO {t}sbc_completed(club_id, challenge_key, times_completed, completed_at) VALUES(?,?,?,?)",
                     (c, f"set:{int(set_id)}", _int(times), _int(completed_at)))
    for name in ("auctions", *_PICK_TABLES):
        table = "club_auctions" if name == "auctions" else name
        cols = LOGICAL[name]
        for row in club.get(name, []):
            conn.execute(f"INSERT INTO {t}{table}(club_id, {', '.join(cols)}) VALUES(?, {', '.join('?' * len(cols))})",
                         (c, *row))


# Where each part of the logical club lives (portable clubs replace a club's parts in place).
_BASE = {"kv": "legacy_kv", "match_settlements": "match_settlements", "items": "items", "squads": "squads",
         "unopened_packs": "unopened_packs", "draft_runs": "draft_runs", "draft_runs_v2": "draft_runs",
         "sbc_squads": "sbc_squads", "sbc_completions": "sbc_completed", "sbc_set_completions": "sbc_completed",
         "auctions": "club_auctions", **{name: name for name in _PICK_TABLES}}
_PART = {"sbc_completions": " AND challenge_key LIKE 'c:%'", "sbc_set_completions": " AND challenge_key LIKE 'set:%'"}


def replace_club(conn: Any, dialect: str, club_id: int, club: dict[str, list[tuple]], keep_keys: Any = ()) -> None:
    """Replace the parts of an existing club that ``club`` holds (kv keys in ``keep_keys`` stay), inside the caller's
    transaction. Coins and the item id counter come from the club's kv like any other value."""
    t = f"{SCHEMA}." if dialect == "pg" else "main."
    c, keep = int(club_id), sorted(keep_keys)
    for name in club:
        if name == "kv":
            marks = ",".join("?" * len(keep)) or "NULL"
            conn.execute(f"DELETE FROM {t}legacy_kv WHERE club_id=? AND key NOT IN ({marks})", (c, *keep))
        else:
            conn.execute(f"DELETE FROM {t}{_BASE[name]} WHERE club_id=?{_PART.get(name, '')}", (c,))
    write_club(conn, dialect, c, club, t)

def insert_item(conn: Any, t: str, club_id: int, item_id: Any, resource_id: Any, pile: Any, data: Any,
                ignore: bool = False) -> bool:
    """One card: FIFA 21's item row + its extension (FIFA 20's item JSON, text kept exactly)."""
    text = data if isinstance(data, str) else json.dumps(data)
    columns = item_columns(int(item_id), int(resource_id), pile, _json_obj(text))
    conflict = " ON CONFLICT(club_id, native_item_id) DO NOTHING" if ignore else ""
    row = conn.execute(
        f"INSERT INTO {t}items(club_id, native_item_id, definition_id, family_id, timestamp, pile, item_state, "
        f"untradeable, owners, last_sale_price) VALUES(?,?,?,?,?,?,?,?,?,?){conflict} RETURNING id",
        (int(club_id), *columns)).fetchone()
    if row is None:
        return False
    conn.execute(f"INSERT INTO {t}item_extensions(item_id, schema_revision, payload) VALUES(?,?,?)",
                 (int(row[0]), PAYLOAD_REVISION, text))
    return True


def insert_squad(conn: Any, t: str, club_id: int, squad_id: Any, name: Any, active: Any, data: Any) -> None:
    text = data if isinstance(data, str) else json.dumps(data)
    formation = str(_json_obj(text).get("formation") or "")
    row = conn.execute(
        f"INSERT INTO {t}squads(club_id, native_squad_id, name, active, formation) VALUES(?,?,?,?,?) RETURNING id",
        (int(club_id), int(squad_id), str(name), bool(_int(active)), formation)).fetchone()
    conn.execute(f"INSERT INTO {t}squad_extensions(squad_id, schema_revision, payload) VALUES(?,?,?)",
                 (int(row[0]), PAYLOAD_REVISION, text))


def insert_pack(conn: Any, t: str, club_id: int, pack_id: Any, data: Any) -> None:
    text = data if isinstance(data, str) else json.dumps(data)
    meta = _json_obj(text)
    conn.execute(f"INSERT INTO {t}unopened_packs(club_id, pack_id, source, created, untradeable, contents) "
                 f"VALUES(?,?,?,?,?,?)",
                 (int(club_id), int(pack_id), str(meta.get("source") or ""), _int(meta.get("grantedAt") or meta.get("created")),
                  bool(meta.get("untradeable", False)), text))


# ------------------------------------------------------------------------------------------------------ checking
def _comparable(club: dict[str, list[tuple]]) -> dict[str, list[tuple]]:
    """What must be identical before and after a move: everything, packs by content and order (row ids may change)."""
    out = {}
    for name, rows in club.items():
        if name == "draft_runs":
            continue                    # the old singleton became a draft_runs_v2 row (checked through drafts)
        normal = [tuple("N" if v is None else (int(v) if isinstance(v, bool) else v) for v in row) for row in rows]
        if name == "unopened_packs":
            normal = [row[1:] for row in sorted(normal, key=lambda r: _int(r[0]))]
        elif name == "draft_runs_v2":
            normal = sorted((row[0], row[1], _int(row[2]), row[3], _int(row[4])) for row in normal)
        else:
            normal = sorted(tuple(str(v) for v in row) for row in normal)
        out[name] = normal
    return out


def differences(before: dict[str, list[tuple]], after: dict[str, list[tuple]]) -> list[str]:
    a, b = _comparable(before), _comparable(after)
    problems = []
    if not before.get("draft_runs_v2") and any(_int(r[0]) == 1 for r in before.get("draft_runs", [])):
        a["draft_runs_v2"] = b.get("draft_runs_v2", [])         # converted singleton: compared by presence below
        if not b.get("draft_runs_v2"):
            problems.append("draft_runs: the saved Draft run was not carried over")
    for name in LOGICAL:
        if name == "draft_runs":
            continue
        if a.get(name, []) != b.get(name, []):
            problems.append(f"{name}: {len(a.get(name, []))} rows before, {len(b.get(name, []))} after or content differs")
    return problems


# ------------------------------------------------------------------------------------- upgrade a SQLite club file
def upgrade_sqlite(conn: Any, club_id: int) -> dict[str, int] | None:
    """Move an old SQLite club file into FIFA 21's tables in place (one transaction, verified). The old tables stay in
    the file as ``fifa20_<name>`` (nothing deleted; ``legacy_kv`` is FIFA 21's own table). Returns row counts, or None when the file was already upgraded."""
    if not is_legacy(conn, "sqlite", "main."):
        conn.executescript(ddl("sqlite"))
        return None
    before = read_legacy(conn, "sqlite", "main.")
    conn.commit()
    conn.execute("BEGIN IMMEDIATE")
    try:
        for name in LOGICAL:
            if _table_exists(conn, "sqlite", "main.", name):
                conn.execute(f'ALTER TABLE "{name}" RENAME TO "{OLD_PREFIX}{name}"')
        for statement in ddl("sqlite").split(";"):
            if statement.strip() and not statement.strip().upper().startswith("PRAGMA"):
                conn.execute(statement)
        write_club(conn, "sqlite", club_id, before, "main.")
        after = read_club(conn, "sqlite", club_id, "main.")
        problems = differences(before, after)
        if problems:
            raise RuntimeError("FIFA 21 layout check failed: " + "; ".join(problems[:6]))
        conn.execute("COMMIT")
    except BaseException:
        conn.execute("ROLLBACK")
        raise
    return {name: len(rows) for name, rows in before.items()}


# ---------------------------------------------------------------------------------------- upgrade PostgreSQL clubs
def _schema_club_id(conn: Any, schema: str, main_persona: int) -> int:
    if schema == "club_main":
        return int(main_persona)
    if schema[5:].isdigit():
        return int(schema[5:])
    return club_id_for(schema[5:], False, main_persona)


def upgrade_postgres(conn: Any, main_persona: int, log: Any = print) -> dict[str, Any]:
    """Move every per-club schema (club_main, club_<persona>) into FIFA 21's ultimateteam tables, verified club by
    club, in one transaction. Each moved schema is kept, renamed ``<schema>__legacy`` (the way back)."""
    conn.executescript(ddl("pg"))
    conn.commit()
    schemas = [row[0] for row in conn.execute(
        "SELECT schema_name FROM information_schema.schemata WHERE schema_name LIKE 'club!_%' ESCAPE '!' "
        "AND schema_name NOT LIKE '%!_!_legacy' ESCAPE '!' ORDER BY 1")]
    report: dict[str, Any] = {}
    if not schemas:
        return report
    conn.execute("BEGIN")
    try:
        for schema in schemas:
            prefix = f"{schema}."
            if is_legacy(conn, "pg", prefix):
                club_id = _schema_club_id(conn, schema, main_persona)
                before = read_legacy(conn, "pg", prefix)
            elif _table_exists(conn, "pg", prefix, "clubs"):     # a club file already in this layout, copied as is
                row = conn.execute(f"SELECT id FROM {prefix}clubs ORDER BY id LIMIT 1").fetchone()
                if row is None:
                    continue
                club_id = int(row[0])
                before = read_club(conn, "pg", club_id, prefix)
            else:
                continue
            if conn.execute(f"SELECT 1 FROM {SCHEMA}.clubs WHERE id=?", (club_id,)).fetchone():
                raise RuntimeError(f"club {club_id} is already in {SCHEMA}; {schema} was not moved twice")
            write_club(conn, "pg", club_id, before, f"{SCHEMA}.", main_persona)
            problems = differences(before, read_club(conn, "pg", club_id))
            if problems:
                raise RuntimeError(f"{schema}: FIFA 21 layout check failed: " + "; ".join(problems[:6]))
            conn.execute(f'ALTER SCHEMA "{schema}" RENAME TO "{schema}__legacy"')
            report[schema] = {"clubId": club_id, "rows": {name: len(rows) for name, rows in before.items()}}
            log(f"moved {schema} into {SCHEMA} (club {club_id}, {sum(report[schema]['rows'].values())} rows, verified)")
        conn.commit()
    except BaseException:
        conn.rollback()
        raise
    return report
