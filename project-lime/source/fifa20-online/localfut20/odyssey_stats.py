"""Odyssey 20 Overview: print the signed-in club's stats as JSON (read-only; never changes the save).

Coins, club name/tag, W/D/L and matches, packs opened, drafts completed and the recent matches
(result, mode, difficulty, score). Run by the launcher with the profile's LOCALFUT20_CONFIG.
"""
from __future__ import annotations

import json
import sqlite3
import sys
from pathlib import Path

from config_loader import load_config


def _kv(conn: sqlite3.Connection, key: str, default):
    row = conn.execute("SELECT value FROM kv WHERE key=?", (key,)).fetchone()
    if not row:
        return default
    try:
        return json.loads(row[0])
    except Exception:
        return default


def main() -> int:
    cfg = load_config()
    out = {
        "clubName": str(cfg.get("club_name", "")), "clubTag": str(cfg.get("club_abbr", "")),
        "coins": 0, "wins": 0, "draws": 0, "losses": 0, "matches": 0,
        "packsOpened": 0, "draftsCompleted": 0, "recentMatches": [],
    }
    db = Path(str(cfg["database_path"]))
    if db.exists():
        conn = sqlite3.connect(f"file:{db.as_posix()}?mode=ro", uri=True)
        try:
            out["coins"] = int(_kv(conn, "credits", 0) or 0)
            record = _kv(conn, "global_match_record", {}) or {}
            for key in ("wins", "draws", "losses"):
                out[key] = int(record.get(key, 0) or 0)
            out["matches"] = out["wins"] + out["draws"] + out["losses"]
            out["packsOpened"] = int(_kv(conn, "odyssey_stat_packs_opened", 0) or 0)
            counted = int(_kv(conn, "odyssey_stat_drafts_completed", 0) or 0)
            try:
                finished = conn.execute("SELECT COUNT(*) FROM draft_runs_v2 WHERE active=0").fetchone()[0]
            except sqlite3.Error:
                finished = 0
            out["draftsCompleted"] = max(counted, int(finished or 0))
            history = _kv(conn, "odyssey_match_history", []) or []
            out["recentMatches"] = history[:10] if isinstance(history, list) else []
        finally:
            conn.close()
    sys.stdout.write("ODYSSEY_STATS " + json.dumps(out) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
