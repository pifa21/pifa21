"""Leavers for FIFA 20 online matches (FIFA 21 MatchLeaveRepository + QueueCooldownRules): every opponent-left a staying
player's match end reveals is logged; early leaves (before minute 10, from minute 1) count; two within an hour are an
offence; offences bar online searches 1 hour, then 24 hours, then until the owner lifts them in the Admin Panel. A lifted
penalty never counts again, and leaves before a penalty never count toward the next one.

Works on the coordination repository (SQLite or PostgreSQL): SQL is written once with ? placeholders.
"""
from __future__ import annotations

import time
from typing import Any

EARLY_BEFORE_MINUTE = 10          # FIFA 21 OpponentLeft.WinFromMinute
FROM_MINUTE = 1                   # a minute-0 leave (dead link before kickoff) never counts
EARLY_LEAVES = 2                  # FIFA 21 QueueCooldown.EarlyLeaves
WINDOW_SECONDS = 3600
LADDER_SECONDS = (3600, 86400)    # then a ban until lifted
OFFENCE_MEMORY_DAYS = 30

_SCHEMA = (
    "CREATE TABLE IF NOT EXISTS match_leaves(leaver_persona INTEGER NOT NULL, stayer_persona INTEGER NOT NULL, "
    "game_id INTEGER NOT NULL, mode TEXT NOT NULL, minute INTEGER NOT NULL, early INTEGER NOT NULL, left_at INTEGER NOT NULL, "
    "PRIMARY KEY(leaver_persona, game_id))",
    "CREATE TABLE IF NOT EXISTS leaver_penalties(persona_id INTEGER NOT NULL, offence INTEGER NOT NULL, game_id INTEGER NOT NULL, "
    "started_at INTEGER NOT NULL, until_at INTEGER, lifted_at INTEGER, PRIMARY KEY(persona_id, game_id))",
)
_ready: set[int] = set()


def _ensure(repo: Any) -> None:
    if id(repo) in _ready:
        return
    with repo.transaction() as conn:
        for statement in _SCHEMA:
            conn.execute(statement)
    _ready.add(id(repo))


def record_leave(repo: Any, leaver: int, stayer: int, game_id: int, mode: str, minute: int,
                 now: int | None = None) -> dict[str, Any]:
    """Log one leave (once per leaver and game); returns {early, offence, until} (offence 0 = no new penalty)."""
    _ensure(repo)
    now = int(now if now is not None else time.time())
    early = FROM_MINUTE <= int(minute) < EARLY_BEFORE_MINUTE
    with repo.transaction() as conn:
        inserted = conn.execute(
            "INSERT INTO match_leaves(leaver_persona, stayer_persona, game_id, mode, minute, early, left_at) "
            "VALUES(?,?,?,?,?,?,?) ON CONFLICT (leaver_persona, game_id) DO NOTHING",
            (int(leaver), int(stayer), int(game_id), str(mode), int(minute), 1 if early else 0, now)).rowcount
        if not early or not inserted:
            return {"early": early, "offence": 0, "until": None}
        last = conn.execute("SELECT MAX(CASE WHEN lifted_at IS NULL THEN started_at ELSE lifted_at END) "
                            "FROM leaver_penalties WHERE persona_id=?", (int(leaver),)).fetchone()[0] or 0
        since = max(now - WINDOW_SECONDS, int(last))
        recent = conn.execute("SELECT COUNT(*) FROM match_leaves WHERE leaver_persona=? AND early=1 AND left_at>?",
                              (int(leaver), since)).fetchone()[0]
        if int(recent) < EARLY_LEAVES:
            return {"early": True, "offence": 0, "until": None}
        offences = conn.execute("SELECT COUNT(*) FROM leaver_penalties WHERE persona_id=? AND lifted_at IS NULL AND started_at>?",
                                (int(leaver), now - OFFENCE_MEMORY_DAYS * 86400)).fetchone()[0]
        offence = int(offences) + 1
        until = now + LADDER_SECONDS[offence - 1] if offence <= len(LADDER_SECONDS) else None
        conn.execute("INSERT INTO leaver_penalties(persona_id, offence, game_id, started_at, until_at) VALUES(?,?,?,?,?) "
                     "ON CONFLICT (persona_id, game_id) DO NOTHING", (int(leaver), offence, int(game_id), now, until))
    return {"early": True, "offence": offence, "until": until}


def barred_until(repo: Any, persona_id: int, now: int | None = None) -> int | None:
    """When the persona's search ban ends (unix seconds; 0 = banned until lifted), or None when free to search."""
    _ensure(repo)
    now = int(now if now is not None else time.time())
    with repo.transaction() as conn:
        rows = conn.execute("SELECT until_at FROM leaver_penalties WHERE persona_id=? AND lifted_at IS NULL "
                            "AND (until_at IS NULL OR until_at>?)", (int(persona_id), now)).fetchall()
    if not rows:
        return None
    return 0 if any(r[0] is None for r in rows) else max(int(r[0]) for r in rows)


def lift(repo: Any, persona_id: int, now: int | None = None) -> int:
    _ensure(repo)
    now = int(now if now is not None else time.time())
    with repo.transaction() as conn:
        return conn.execute("UPDATE leaver_penalties SET lifted_at=? WHERE persona_id=? AND lifted_at IS NULL "
                            "AND (until_at IS NULL OR until_at>?)", (now, int(persona_id), now)).rowcount


def recent(repo: Any, limit: int = 200) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    _ensure(repo)
    with repo.transaction() as conn:
        leaves = conn.execute("SELECT leaver_persona, stayer_persona, game_id, mode, minute, early, left_at FROM match_leaves "
                              "ORDER BY left_at DESC LIMIT ?", (int(limit),)).fetchall()
        penalties = conn.execute("SELECT persona_id, offence, started_at, until_at, lifted_at FROM leaver_penalties "
                                 "ORDER BY started_at DESC LIMIT ?", (int(limit),)).fetchall()
    return [{"leaver": int(r[0]), "stayer": int(r[1]), "gameId": int(r[2]), "mode": str(r[3]), "minute": int(r[4]),
             "early": bool(r[5]), "at": int(r[6])} for r in leaves], \
        [{"personaId": int(r[0]), "offence": int(r[1]), "startedAt": int(r[2]),
          "until": None if r[3] is None else int(r[3]), "liftedAt": None if r[4] is None else int(r[4])} for r in penalties]
