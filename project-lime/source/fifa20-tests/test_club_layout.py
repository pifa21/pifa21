"""FIFA 21's club layout on the FIFA 20 server (3.0.21): an old per-club SQLite file moves into the shared club tables
when it is opened, nothing is lost, and every write lands in FIFA 21's tables keyed by the club."""
import json
import os
import sqlite3
import tempfile
import unittest
from pathlib import Path

from _server import S

import club_layout as L  # noqa: E402

OLD = """
CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE match_settlements(event_key TEXT PRIMARY KEY, mode TEXT NOT NULL, result TEXT NOT NULL,
    coin_award INTEGER NOT NULL, recorded_at INTEGER NOT NULL);
CREATE TABLE items(id INTEGER PRIMARY KEY, resource_id INTEGER NOT NULL, pile TEXT NOT NULL DEFAULT 'club', data TEXT NOT NULL);
CREATE TABLE squads(id INTEGER PRIMARY KEY, name TEXT NOT NULL, active INTEGER NOT NULL DEFAULT 0, data TEXT NOT NULL);
CREATE TABLE unopened_packs(id INTEGER PRIMARY KEY AUTOINCREMENT, pack_id INTEGER NOT NULL, data TEXT NOT NULL);
CREATE TABLE draft_runs(id INTEGER PRIMARY KEY, data TEXT NOT NULL);
CREATE TABLE sbc_completions(challenge_id INTEGER PRIMARY KEY, times_completed INTEGER NOT NULL DEFAULT 0,
    completed_at INTEGER NOT NULL DEFAULT 0);
"""


@unittest.skipIf(os.environ.get("AR20_TEST_STORAGE") == "postgres", "SQLite club files only")
class OldClubFile(unittest.TestCase):
    def test_old_file_moves_on_open_and_keeps_everything(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            path = Path(tmp) / "persona-1234567.sqlite3"
            db = sqlite3.connect(path)
            db.executescript(OLD)
            kv = {"credits": 4321, "next_item_id": 900000000050, "sid": "LOCAL20-OLD", "token": "TOKEN-OLD",
                  "established": 1700000000, "nucleus_id": 55, "club_name": "Old FC", "persona_id": 1234567}
            db.executemany("INSERT INTO kv VALUES(?,?)", [(k, json.dumps(v)) for k, v in kv.items()])
            card = {"id": 900000000001, "resourceId": 158023, "itemType": "player", "timestamp": 5, "owners": 2}
            db.execute("INSERT INTO items VALUES(?,?,?,?)", (900000000001, 158023, "club", json.dumps(card)))
            db.execute("INSERT INTO squads VALUES(1,'Main',1,?)", (json.dumps({"formation": "f433", "players": []}),))
            db.executemany("INSERT INTO unopened_packs(pack_id,data) VALUES(?,?)", [(38, "{}"), (39, '{"source":"SBC"}')])
            db.execute("INSERT INTO match_settlements VALUES('rivals:1','rivals','WIN',800,1700000001)")
            db.execute("INSERT INTO draft_runs VALUES(1,?)", (json.dumps({"mode": "ONLINE", "wins": 2}),))
            db.execute("INSERT INTO sbc_completions VALUES(7,1,1700000002)")
            db.commit()
            db.close()

            state = S.State(path)
            try:
                self.assertEqual(state.club_id, 1234567)
                self.assertEqual(state.credits(), 4321)
                self.assertEqual(state.sid(), "LOCAL20-OLD")
                self.assertEqual(state.get("club_name"), "Old FC")
                self.assertEqual(state.get_item(900000000001)["owners"], 2)
                self.assertEqual(state.unopened_pack_counts().get(38), 1)
                self.assertEqual(state.draft_run("ONLINE")["wins"], 2)
                self.assertGreater(state.next_item_id(), 900000000050)
                tables = {r[0] for r in state.conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
                self.assertTrue({"fifa20_items", "fifa20_kv", "legacy_kv", "clubs", "items", "item_extensions"} <= tables)
                self.assertEqual(state.conn.execute("SELECT credits FROM main.clubs WHERE id=1234567").fetchone()[0], 4321)
            finally:
                state.close()
            state = S.State(path)                                  # opening again does not move it twice
            try:
                self.assertEqual(state.credits(), 4321)
                self.assertEqual(state.conn.execute("SELECT COUNT(*) FROM main.clubs").fetchone()[0], 1)
            finally:
                state.close()


class ClubTables(unittest.TestCase):
    def test_writes_land_in_fifa21_tables_for_this_club_only(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            a = S.State(Path(tmp) / "persona-1990000001.sqlite3")
            b = S.State(Path(tmp) / "persona-1990000002.sqlite3")
            try:
                a.add_credits(250)
                before_b = b.credits()
                item = a.make_player_item(158023, "unassigned")
                a.update_item_pile(int(item["id"]), "club")
                self.assertEqual(a.get_item(int(item["id"]))["pile"], "club")
                self.assertIsNone(b.get_item(int(item["id"])))
                self.assertEqual(b.credits(), before_b)
                a.set("custom_key", {"x": 1})
                self.assertEqual(a.get("custom_key"), {"x": 1})
                self.assertIsNone(b.get("custom_key"))
                rows = a.conn.execute(f"SELECT pile, family_id FROM {a.T}items WHERE club_id=? AND native_item_id=?",
                                      (a.club_id, int(item["id"]))).fetchall()
                self.assertEqual([tuple(r) for r in rows], [("club", 1)])
                self.assertTrue(a.delete_item(int(item["id"])))
                self.assertIsNone(a.get_item(int(item["id"])))
                left = a.conn.execute(f"SELECT COUNT(*) FROM {a.T}item_extensions e LEFT JOIN {a.T}items i ON i.id=e.item_id "
                                      "WHERE i.id IS NULL").fetchone()[0]
                self.assertEqual(left, 0)                          # the card's extension went with it
            finally:
                a.close()
                b.close()


if __name__ == "__main__":
    unittest.main()
