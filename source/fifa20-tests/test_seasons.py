"""FIFA 20 Weekend League leaderboard and Division Rivals rewards in the shapes FIFA 20's CardsDLL parses (2026-10-19).
Imports the real server on an empty temporary runtime folder. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _server import S  # noqa: E402


def call(path: str, method: str = "GET") -> dict:
    status, _headers, body = S.route_fut(method, path, {}, b"")
    assert status == 200, (path, status)
    return json.loads(body)


class Seasons(unittest.TestCase):
    def test_leaderboard_rows_are_native(self):
        rows = call("/ut/game/fifa20/champion/leaderboard?save=false&period=curr&type=base")["entries"]
        self.assertTrue(rows)
        self.assertEqual({"persona", "rank", "score", "tiebreak", "remainingMatches", "badge", "clubName", "est",
                          "insetUrl"}, set(rows[0]))
        stats = call("/ut/game/fifa20/champion/type/week/period/curr/friends/stats")["stats"]
        self.assertEqual({"persona", "rank", "tierLevel", "score", "gamesPlayed", "remainingMatches"}, set(stats[0]))

    def test_general_leaderboards(self):
        options = call("/ut/game/fifa20/leaderboards/options")
        self.assertEqual({"category": "TOP", "period": "Weekly", "view": "Current"}, options["selection"])
        for group in options["options"]:   # exactly one default per group, as FIFA needs
            self.assertEqual(1, sum(choice["default"] for choice in group[group["id"]]))
        self.assertEqual(4 * 2 * 2, len(options["permutations"]))
        board = call("/ut/game/fifa20/leaderboards" + options["permutations"][0]["url"])
        self.assertTrue(board["entries"])
        details = call("/ut/game/fifa20/leaderboards" + board["entries"][0]["insetUrl"])
        self.assertEqual({"credits", "trophies", "won", "draw", "loss"}, set(details["clubInfo"]))

    def test_friendlies_hub(self):
        rules = call("/ut/game/fifa20/houserules/user/hub")["houseRules"]
        self.assertEqual({"name", "state", "isFavourite"}, set(rules[0]))
        self.assertIn("HEADERS_AND_VOLLEYS", [r["name"] for r in rules])

    def test_panel_match_settings_and_blocks(self):
        (S.DATA / "match-settings.json").write_text('{"gameSpeed": 2, "timeOfDay": "night"}', encoding="utf-8")
        self.assertEqual(3, S._match_time_of_day()["championsWeekendLeagueTimeOfDay"])
        self.assertEqual(2, S.match_settings()["gameSpeed"])
        (S.DATA.parent / "access.json").write_text('{"blockedNames": ["Bad"]}', encoding="utf-8")
        self.assertEqual("ACCESS_BLOCKED", S._odyssey_access_denial("bad", "blockedNames", "bypassNames")[0])
        self.assertIsNone(S._odyssey_access_denial("good", "blockedNames", "bypassNames"))

    def test_rivals_hub_and_one_claim(self):
        hub = call("/ut/game/fifa20/rivals/user/hub")
        self.assertEqual(10, len(hub["divisionsList"]))
        self.assertEqual(6, len(hub["prizes"]["prizeTiers"]))
        self.assertTrue(all(len(t["categoryAwardsList"]) == 3 for t in hub["prizes"]["prizeTiers"]))
        progress = dict(S.STATE.get("rivals_progress", {}) or {})
        progress.update({"weekIndex": S._seasonal_window()["weekIndex"], "weeklyGames": 3, "weeklyPoints": 900,
                         "rewardsClaimedWeek": -1})
        S.STATE.set("rivals_progress", progress)
        coins = S.STATE.credits()
        claimed = call("/ut/game/fifa20/rivals/reward/2", "PUT")   # Rank V, double coins
        self.assertEqual("", claimed["errorType"])
        self.assertEqual(50_000, S.STATE.credits() - coins)
        self.assertEqual("ALREADY_CLAIMED", call("/ut/game/fifa20/rivals/reward/2", "PUT")["errorType"])
        self.assertEqual(50_000, S.STATE.credits() - coins)


if __name__ == "__main__":
    unittest.main()
