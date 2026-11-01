"""Leavers (leavers.py, FIFA 21's rules): early leaves count, two in an hour bar online searches 1 h, then 24 h, then until
lifted; minute 0 and late leaves never count; lifting ends the ban and earlier leaves never count again. Both storages."""
import unittest

from _server import S

L = S.LEAVERS
REPO = S.COORDINATION_REPOSITORY


class Leavers(unittest.TestCase):
    base = 1_500_000_000

    def leave(self, who, game, minute, at):
        return L.record_leave(REPO, who, 42, game, "rivals", minute, now=at)

    def test_ladder_lift_and_what_never_counts(self):
        who, t = 1_910_000_001, self.base
        self.assertFalse(self.leave(who, 1, 0, t)["early"])            # minute 0: dead link before kickoff
        self.assertFalse(self.leave(who, 2, 50, t + 10)["early"])      # late leave: logged, not early
        self.assertEqual(0, self.leave(who, 3, 4, t + 20)["offence"])  # first early leave
        self.assertEqual(0, self.leave(who, 3, 4, t + 21)["offence"])  # same game twice: logged once
        first = self.leave(who, 4, 6, t + 30)
        self.assertEqual((1, t + 30 + 3600), (first["offence"], first["until"]))
        self.assertEqual(t + 3630, L.barred_until(REPO, who, now=t + 100))
        self.assertIsNone(L.barred_until(REPO, who, now=t + 4000))
        self.assertEqual(0, self.leave(who, 5, 3, t + 5000)["offence"])   # leaves before the penalty never count again
        second = self.leave(who, 6, 3, t + 5100)
        self.assertEqual((2, t + 5100 + 86400), (second["offence"], second["until"]))
        self.leave(who, 7, 2, t + 100_000)
        third = self.leave(who, 8, 2, t + 100_100)
        self.assertEqual((3, None), (third["offence"], third["until"]))     # after the ladder: until lifted
        self.assertEqual(0, L.barred_until(REPO, who, now=t + 10**7))
        self.assertEqual(1, L.lift(REPO, who, now=t + 10**7))
        self.assertIsNone(L.barred_until(REPO, who, now=t + 10**7 + 1))
        leaves, penalties = L.recent(REPO)
        self.assertIn(who, {row["leaver"] for row in leaves})
        self.assertEqual(3, len([p for p in penalties if p["personaId"] == who]))

    def test_barred_players_are_never_paired(self):
        who = 1_910_000_002
        import time
        now = int(time.time())
        self.leave(who, 11, 2, now - 60)
        self.leave(who, 12, 3, now - 30)
        self.assertIsNotNone(S._search_barred(who))
        self.assertIsNone(S._search_barred(1_910_000_099))

    def test_every_opponent_left_outcome_reveals_the_leaver(self):
        net = S.ONLINE.NetworkInfo()
        game = S.ONLINE.GameSession(9, 9, (S.ONLINE.GamePlayer(1, "a", 0, net), S.ONLINE.GamePlayer(2, "b", 1, net)), 1, "FUT_Rivals")
        game.state = S.ONLINE.GameState.POST_GAME
        game.f20_report_endgame_confirmed = True
        game.f20_pending_endgame_leave_personas = {2}
        wide = ("DNF_WIN", "DNF_DRAW", "DNF_LOSS", "NO_CONTEST")
        self.assertEqual(set(), S._fifa20_survivor_abort_departures(game, 1, "DNF_WIN"))    # lifecycle: unchanged
        for reason in wide:
            self.assertEqual({2}, S._fifa20_survivor_abort_departures(game, 1, reason, wide), reason)
        self.assertEqual(set(), S._fifa20_survivor_abort_departures(game, 2, "DNF_WIN", wide))  # the leaver's own end


if __name__ == "__main__":
    unittest.main()
