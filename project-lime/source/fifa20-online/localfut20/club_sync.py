"""Portable clubs for FIFA 20 (port of FIFA 21's AntiRevivalClubSync, 3.0.2): every player keeps one main club, carried
by their launcher between hosts, so an account is the same club whether its player hosts or joins.

A club document is the club's State tables in their old per-club shapes (the views club_layout gives every club, SQLite or
PostgreSQL alike) minus this host's identity keys; the decision
rules are FIFA 21's (``decide``): a stamp {id lineage, generation, version}; equal versions = the same copy; this host's copy
"changed" when its content differs from the fingerprint taken at its last sync; both changed -> the player chooses.
A copy that is replaced is first written to runtime/club-backups. The import is one transaction.
"""
from __future__ import annotations

import hashlib
import json
import time
import uuid
from pathlib import Path
from typing import Any, Callable

try:
    from . import club_layout as CLUB_LAYOUT
except ImportError:
    import club_layout as CLUB_LAYOUT

FORMAT = "antirevival20-club"
SCHEMA = 1
TABLES = ("kv", "match_settlements", "items", "squads", "unopened_packs", "draft_runs", "draft_runs_v2", "sbc_squads",
          "sbc_completions", "sbc_set_completions", "player_pick_tokens", "player_pick_sessions",
          "player_pick_candidates", "player_pick_receipts")
# This host's identity of the persona (and sync bookkeeping) never travels with the club.
HOST_KEYS = {"sid", "token", "account_id", "nucleus_id", "persona_id", "club_id", "club_name", "club_abbr", "established",
             "entitlements", "club_sync", "club_pristine"}


class InvalidClub(ValueError):
    pass


def _rows(state: Any, table: str) -> tuple[list[str], list[list[Any]]]:
    cur = state.conn.execute(f"SELECT * FROM {table} ORDER BY 1")
    names = [d[0] for d in cur.description]
    rows = [list(r) for r in cur.fetchall()]
    if table == "kv":
        rows = [r for r in rows if r[0] not in HOST_KEYS]
    return names, rows


def export(state: Any, account: str) -> dict[str, Any]:
    with state.lock:
        tables = {}
        for table in TABLES:
            try:
                names, rows = _rows(state, table)
            except Exception:          # a table this host's version does not have
                continue
            tables[table] = {"columns": names, "rows": rows}
    document = {"format": FORMAT, "schema": SCHEMA, "account": account, "tables": tables}
    return {"document": document, "fingerprint": fingerprint(document), "summary": summarize(document)}


def fingerprint(document: dict[str, Any]) -> str:
    return hashlib.sha256(json.dumps(document.get("tables", {}), sort_keys=True, default=str).encode()).hexdigest()


def summarize(document: dict[str, Any]) -> dict[str, int]:
    tables = document.get("tables", {})
    kv = {r[0]: r[1] for r in tables.get("kv", {}).get("rows", [])}
    try:
        coins = int(json.loads(kv.get("credits", "0")))
    except (TypeError, ValueError):
        coins = 0
    players = 0
    item_table = tables.get("items", {})
    data_at = item_table.get("columns", []).index("data") if "data" in item_table.get("columns", []) else -1
    for row in item_table.get("rows", []):
        try:
            players += str(json.loads(row[data_at]).get("itemType", "player")).lower() == "player"
        except (ValueError, TypeError, AttributeError, IndexError):
            pass
    try:
        record = json.loads(kv.get("global_match_record", "{}"))
    except (TypeError, ValueError):
        record = {}
    record = record if isinstance(record, dict) else {}
    return {"coins": coins, "players": players, "matches": len(tables.get("match_settlements", {}).get("rows", [])),
            "won": int(record.get("wins") or 0), "drawn": int(record.get("draws") or 0), "lost": int(record.get("losses") or 0)}


def _sync_state(state: Any) -> dict[str, Any] | None:
    value = state.get("club_sync", None)
    return value if isinstance(value, dict) and value.get("id") else None


def mark_pristine(state: Any, account: str) -> None:
    """A club this host just created: until it changes, a player's copy replaces it without asking."""
    state.set("club_pristine", export(state, account)["fingerprint"])


def import_document(state: Any, document: dict[str, Any]) -> dict[str, int]:
    if document.get("format") != FORMAT or not isinstance(document.get("tables"), dict):
        raise InvalidClub("not an AntiRevival 20 club file")
    if int(document.get("schema") or 0) > SCHEMA:
        raise InvalidClub("this club file is from a newer AntiRevival; update this host")
    logical: dict[str, list[tuple]] = {}
    for table in TABLES:
        entry = document["tables"].get(table)
        if entry is None:
            continue
        columns = list(entry.get("columns", []))
        at = [columns.index(c) if c in columns else None for c in CLUB_LAYOUT.LOGICAL[table]]
        rows = []
        for row in entry.get("rows", []):
            values = [row[i] if i is not None else None for i in at]
            if table == "kv" and values[0] in HOST_KEYS:
                continue
            if table == "items":
                values[3] = _unlisted(values[3])
            rows.append(tuple(values))
        logical[table] = rows
    with state.lock:
        conn = state.conn
        conn.execute("BEGIN IMMEDIATE")
        try:
            CLUB_LAYOUT.replace_club(conn, state.dialect, state.club_id, logical, HOST_KEYS)
            conn.commit()
        except Exception:
            conn.rollback()
            raise
    return {table: len(rows) for table, rows in logical.items()}

def _unlisted(data: Any) -> Any:
    """A card that was for sale on another host's transfer market arrives here unlisted (its listing stayed there)."""
    try:
        item = json.loads(data)
    except (TypeError, ValueError):
        return data
    if isinstance(item, dict) and item.get("itemState") == "forSale":
        item["itemState"] = "free"
        return json.dumps(item)
    return data


def _new_id() -> str:
    return uuid.uuid4().hex


def _backup(document: dict[str, Any], account: str, reason: str, folder: Path) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    safe = "".join(c if c.isalnum() or c in "_.-" else "_" for c in account)
    (folder / f"{safe}-{time.strftime('%Y%m%d-%H%M%S')}-{reason}.json").write_text(json.dumps(document), encoding="utf-8")


def decide(state: Any, account: str, mode: str, mine: dict[str, Any] | None, known_version: str | None,
           backups: Path, *, listed_here: int = 0, log: Callable[[str], None] = print) -> dict[str, Any]:
    """FIFA 21 DecideAsync, for one club (the caller holds no other lock on it)."""
    host = export(state, account)
    sync = _sync_state(state)
    pristine = state.get("club_pristine", None) == host["fingerprint"] and sync is None
    changed = sync is not None and sync.get("fingerprint") != host["fingerprint"]
    host_stamp = None if sync is None else {"id": sync["id"], "generation": int(sync.get("generation") or 0), "version": str(sync.get("version") or "")}
    mine_sync = (mine or {}).get("sync") if isinstance(mine, dict) else None
    mine_stamp = ({"id": str(mine_sync["id"]), "generation": int(mine_sync.get("generation") or 0), "version": str(mine_sync.get("version") or "")}
                  if isinstance(mine_sync, dict) and mine_sync.get("id") else None)

    def set_sync(stamp: dict[str, Any], fp: str) -> None:
        state.set("club_sync", {**stamp, "fingerprint": fp, "at": int(time.time())})

    def reply(action: str, stamp: dict[str, Any] | None, with_club: bool, message: str, summary: dict[str, int]) -> dict[str, Any]:
        out = {"ok": True, "action": action, "message": message, "sync": stamp, "host": summary}
        if with_club and stamp is not None:
            out["club"] = {**host["document"], "sync": stamp, "summary": summary}
        return out

    def send_host(stamp: dict[str, Any], action: str, message: str) -> dict[str, Any]:
        set_sync(stamp, host["fingerprint"])
        return reply(action, stamp, True, message, host["summary"])

    def next_version(generation: int) -> dict[str, Any]:
        return {"id": (host_stamp or mine_stamp or {}).get("id") or _new_id(), "generation": generation, "version": _new_id()}

    def do_import(stamp: dict[str, Any], reason: str) -> dict[str, Any]:
        if listed_here:
            raise InvalidClub(f"this club has {listed_here} card(s) on this host's transfer market; let them sell or "
                              "take them off the market here before loading another copy")
        if not pristine:
            _backup(host["document"], account, reason, backups)
        written = import_document(state, mine)  # type: ignore[arg-type]
        after = export(state, account)
        set_sync(stamp, after["fingerprint"])
        log(f"[CLUB-SYNC] {account}: loaded the player's copy (generation {stamp['generation']}); rows {sum(written.values())}")
        return reply("imported", stamp, False, "Your club was loaded on this host.", after["summary"])

    def conflict(why: str) -> dict[str, Any]:
        return {"ok": True, "action": "conflict", "message": why, "host": host["summary"], "mine": summarize(mine or {})}

    if mode == "useMine":
        if mine is None:
            raise InvalidClub("club_required")
        return do_import(mine_stamp or {"id": _new_id(), "generation": 1, "version": _new_id()}, "replaced-by-player-choice")
    if mode == "useHost":
        return send_host({"id": (host_stamp or {}).get("id") or _new_id(),
                          "generation": max((mine_stamp or {}).get("generation", 0), (host_stamp or {}).get("generation", 0)) + 1,
                          "version": _new_id()}, "host-newer", "This host's copy is now your main club.")
    if mode == "save":
        if pristine and host_stamp is None:
            return reply("none", None, False, "Nothing to save yet.", host["summary"])
        stamp = {"id": _new_id(), "generation": 1, "version": _new_id()} if host_stamp is None \
            else next_version(host_stamp["generation"] + 1) if changed else host_stamp
        if host_stamp is None or changed:
            set_sync(stamp, host["fingerprint"])
        return reply("saved", stamp, known_version != stamp["version"], "Saved.", host["summary"])
    if mode != "auto":
        raise InvalidClub("bad_mode")

    if mine is None:
        if pristine:
            return reply("none", None, False, "A new club: it is created when the game starts.", host["summary"])
        if host_stamp is None:
            return send_host({"id": _new_id(), "generation": 1, "version": _new_id()}, "adopted", "This host's copy is now your main club.")
        return send_host(next_version(host_stamp["generation"] + 1) if changed else host_stamp, "host-newer",
                         "Your club from this host was saved to your PC.")
    if mine_stamp is None:
        raise InvalidClub("The club file has no sync information.")
    if pristine:
        return do_import(mine_stamp, "new-here")
    if host_stamp is None:
        return conflict("This host has a different club for this account that was never synced.")
    if host_stamp["id"] != mine_stamp["id"]:
        return conflict("This host's club and yours are different copies of this account.")
    if host_stamp["version"] == mine_stamp["version"]:
        return send_host(next_version(host_stamp["generation"] + 1), "host-newer", "This host had newer progress; it was saved to your PC.") \
            if changed else reply("same", host_stamp, False, "Your club is up to date on this host.", host["summary"])
    if not changed and mine_stamp["generation"] > host_stamp["generation"]:
        return do_import(mine_stamp, "newer-from-player")
    if not changed and mine_stamp["generation"] < host_stamp["generation"]:
        return send_host(host_stamp, "host-newer", "This host had a newer copy of your club; it was saved to your PC.")
    return conflict("Your club changed on another host and this host's copy changed too." if changed
                    else "This host and your PC hold two different versions of your club.")
