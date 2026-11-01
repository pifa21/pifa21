"""Admin Panel match settings: time of day reaches the match create with its venue (CardsDLL 0x18025fae0 reads both),
match coins per result (default 5,000), and the player who stayed after an opponent left (DNF_WIN/DRAW/LOSS) is paid."""
import json
import time
import unittest

from _server import S


def settings(**values):
    path = S.DATA / "match-settings.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    S._MATCH_SETTINGS["mtime"] = None


class MatchSettings(unittest.TestCase):
    def tearDown(self):
        settings()

    def test_time_of_day_goes_with_the_venue(self):
        settings(timeOfDay="night")
        self.assertEqual({"championsWeekendLeagueStadiumId": S._DRAFT_STADIUM_ID, "championsWeekendLeagueTimeOfDay": 3},
                         S._match_time_of_day())
        settings(timeOfDay="day")
        self.assertEqual(1, S._match_time_of_day()["championsWeekendLeagueTimeOfDay"])
        settings()
        self.assertEqual({}, S._match_time_of_day())

    def test_night_reaches_the_online_game_attributes(self):
        settings(timeOfDay="night", gameSpeed=2)
        net = S.ONLINE.NetworkInfo()
        game = S.ONLINE.GameSession(7, 7, (S.ONLINE.GamePlayer(1, "a", 0, net), S.ONLINE.GamePlayer(2, "b", 1, net)), 1, "FUT_Rivals")
        attrs = S._fifa20_reference_game_attributes(game)
        self.assertEqual(("3", str(S._DRAFT_STADIUM_ID), "2"), (attrs["fifaTourToD"], attrs["fifaTourStadium"], attrs["fifaGameSpeed"]))
        settings()
        self.assertNotIn("fifaTourToD", S._fifa20_reference_game_attributes(game))

    def test_speed_defaults_to_fast(self):
        settings()
        net = S.ONLINE.NetworkInfo()
        game = S.ONLINE.GameSession(8, 8, (S.ONLINE.GamePlayer(1, "a", 0, net), S.ONLINE.GamePlayer(2, "b", 1, net)), 1, "FUT_Rivals")
        self.assertEqual("2", S._fifa20_reference_game_attributes(game)["fifaGameSpeed"])
        for old in (0, 1, None):                       # an older saved speed no longer counts: always Fast
            settings(gameSpeed=old)
            self.assertEqual("2", S._fifa20_reference_game_attributes(game)["fifaGameSpeed"])

    def test_players_removed_by_the_game_are_paid_a_loss(self):
        settings(coinsLoss=1234)
        self.assertEqual((1234, 1234, 1234), tuple(S._match_coins(r) for r in ("DNF_AFK", "DNF_OG", "DNF_CONSTRAINED")))

    def test_stayer_of_a_quit_match_is_paid_as_a_win(self):
        gid = 3_100_000_000 + time.time_ns() % 1000
        self.assertEqual("LOSS", S._stayer_result({"gid": gid}, "QUIT", "LOSS", 11))
        self.assertEqual("DNF_WIN", S._stayer_result({"gid": gid}, "NO_CONTEST", "NO_CONTEST", 12))
        self.assertEqual("NO_CONTEST", S._stayer_result({"gid": gid + 1}, "NO_CONTEST", "NO_CONTEST", 12))  # nobody quit
        self.assertEqual(5000, S._match_coins("DNF_WIN"))

    def test_coins_per_result(self):
        self.assertEqual((5000, 5000, 5000), (S._match_coins("WIN"), S._match_coins("DRAW"), S._match_coins("LOSS")))
        settings(coinsWin=7000, coinsDraw=3000, coinsLoss=0)
        self.assertEqual((7000, 3000, 0), (S._match_coins("DNF_WIN"), S._match_coins("DNF_DRAW"), S._match_coins("LOSS")))
        self.assertEqual(0, S._match_coins("NO_CONTEST"))

    def test_stayer_of_a_left_match_is_paid_and_recorded(self):
        S._seasonal_set_mode("rivals")
        before, record = S.STATE.credits(), S.STATE.global_match_record()
        S._seasonal_record_match_end("DNF_DRAW", f"rivals:dnf-{time.time_ns()}")
        self.assertEqual(before + 5000, S.STATE.credits())
        self.assertEqual(record["draws"] + 1, S.STATE.global_match_record()["draws"])


if __name__ == "__main__":
    unittest.main()
