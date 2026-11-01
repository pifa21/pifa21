"""FIFA 20 online modes on the real server code: Rivals, FUT Champions and online Friendlies (FUT_HouseRules) never pair
with each other, Friendlies pair only on a shared game type and publish it (FUTFriendlyType), the Admin Panel's match
speed reaches the game attributes, a Rivals placement match and an online friendly create run the online flow, and a
friendly settles without coins or Rivals progress. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _server import S  # noqa: E402


def key(scenario: str, **attributes: str) -> str:
    return S._fifa20_matchmaking_key({"scenarioName": scenario, "attributes": {"GAME_MODE": "76", **attributes}})


class Pairing(unittest.TestCase):
    def test_modes_never_cross(self):
        self.assertNotEqual(key("FUT_Rivals"), key("FUT_Champions"))
        self.assertNotEqual(key("FUT_Rivals"), key("FUT_HouseRules"))
        # Friendlies pair on the scenario alone: the chosen game types differ per player.
        self.assertEqual(key("FUT_HouseRules", FUT_HOUSE_RULE_PREF1="3"), key("FUT_HouseRules", GAME_MODE="80"))

    def test_house_rule_agreement(self):
        prefs = S._fifa20_house_rule_preferences
        self.assertEqual([3, 5], prefs({"FUT_HOUSE_RULE_PREF1": "3", "FUT_HOUSE_RULE_PREF2": "5",
                                        "FUT_HOUSE_RULE_PREF3": "abstain"}))
        self.assertEqual((True, 5), S._fifa20_house_rule_agree([5, 3], [3, 5]))
        self.assertEqual((False, None), S._fifa20_house_rule_agree([1], [2]))
        self.assertEqual((True, 4), S._fifa20_house_rule_agree([], [4]))
        self.assertEqual((True, None), S._fifa20_house_rule_agree([], []))

    def test_game_attributes_carry_friendly_type_and_speed(self):
        game = S.ONLINE.GameSession(1, 1, (), 0, "FUT_HouseRules")
        game.f20_house_rule_type = 3
        (S.DATA / "match-settings.json").write_text('{"gameSpeed": 2, "timeOfDay": "night"}', encoding="utf-8")
        attrs = S._fifa20_reference_game_attributes(game)
        self.assertEqual(("3", "2"), (attrs["FUTFriendlyType"], attrs["fifaGameSpeed"]))
        (S.DATA / "match-settings.json").write_text("{}", encoding="utf-8")   # nothing saved: Fast by default
        self.assertEqual("2", S._fifa20_reference_game_attributes(S.ONLINE.GameSession(2, 2, (), 0, "FUT_Rivals"))["fifaGameSpeed"])


class MatchCreate(unittest.TestCase):
    def create(self, subtype: str) -> dict:
        S.CFG["fifa20_rivals_prematch_wait_seconds"] = 0
        status, _h, raw = S.route_fut("POST", "/ut/game/fifa20/match", {},
                                      json.dumps({"type": "ONLINE", "matchSubType": subtype}).encode())
        self.assertEqual(200, status)
        return json.loads(raw)

    def test_placement_match_is_rivals(self):
        reply = self.create("PLACEMENT_MATCH")
        self.assertEqual(("RIVALS_MATCH", "rivals"), (reply["matchSubType"], S._seasonal_mode()))
        self.assertIn("opponentSquad", reply)

    def test_online_friendly_is_its_own_mode(self):
        reply = self.create("HOUSE_RULE")
        self.assertEqual(("HOUSE_RULE", "friendly"), (reply["matchSubType"], S._seasonal_mode()))


class FriendlySettlement(unittest.TestCase):
    def test_match_coins_and_no_rivals_progress(self):
        S._seasonal_set_mode("friendly")
        coins, rivals = S.STATE.credits(), dict(S._rivals_progress())
        before = S._friendly_record()["friendlyWins"]
        result = S._seasonal_record_match_end("WIN", "test-friendly-1")
        self.assertEqual("friendly", result["mode"])
        self.assertEqual(before + 1, S._friendly_record()["friendlyWins"])
        self.assertEqual(coins + S._match_coins("WIN"), S.STATE.credits())     # 3.0.9: every online match pays
        self.assertEqual(rivals["wins"], S._rivals_progress()["wins"])


if __name__ == "__main__":
    unittest.main()
