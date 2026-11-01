"""Launcher Overview for FIFA 20 (host side): every account with its record and latest matches, in the FIFA 21 Overview
shape the launcher renders; friends status for the friends panel."""
import time
import unittest

from _server import S


class Overview(unittest.TestCase):
    def test_overview_lists_records_and_matches(self):
        name = "ov" + str(time.time_ns())[-8:]
        with S.COORDINATION_REPOSITORY.transaction() as conn:    # test config's own ids sit at the counters' start
            conn.execute("UPDATE counters SET value=value+500 WHERE name IN ('account','nucleus','persona','club')")
        account = S.COORDINATION_REPOSITORY.create_account("account-" + name, "x", name, "global")
        (S.DATA / "players").mkdir(parents=True, exist_ok=True)
        state = S._new_player_state(S.DATA / "players" / f"persona-{account.persona_id}.sqlite3", account)
        state.record_global_match("WIN", f"rivals:{name}", score="3-1")
        state.record_global_match("DRAW", f"squad_battles:{name}", score="2-2")
        state.record_global_match("LOSS", f"champion:{name}", score="0-1")
        data = S._overview_json()
        self.assertEqual("fifa20", data["game"])
        row = next(a for a in data["accounts"] if a["name"] == name)
        self.assertEqual({"won": 1, "draw": 1, "loss": 1}, row["record"])
        self.assertEqual((3, 5, 4), (row["history"]["played"], row["history"]["goalsFor"], row["history"]["goalsAgainst"]))
        self.assertEqual({"rivals", "squad_battles", "weekend_league"}, set(row["byMode"]))
        mine = [m for m in data["matches"] if m["clubId"] == account.persona_id]
        self.assertEqual(["loss", "draw", "win"], [m["outcome"] for m in mine])   # newest first
        self.assertNotIn(int(S.CFG["persona_id"]), [a["clubId"] for a in data["accounts"]])
        state.close()

    def test_friends_status_marks_unknown_and_mutual(self):
        S._record_launcher_friends("kevin", ["nobodyhere", "kxyn"])
        S._record_launcher_friends("kxyn", ["kevin"])
        S._set_play_with("kxyn", "kevin")
        rows = {r["name"].lower(): r for r in S._friends_status("kevin")}
        self.assertFalse(rows["nobodyhere"]["known"])
        self.assertTrue(rows["kxyn"]["mutual"])
        self.assertTrue(rows["kxyn"]["playingWithYou"])
        self.assertFalse(rows["kxyn"]["online"])
        S._LAUNCHER_FRIENDS.clear()
        S._PLAY_WITH.clear()


if __name__ == "__main__":
    unittest.main()
