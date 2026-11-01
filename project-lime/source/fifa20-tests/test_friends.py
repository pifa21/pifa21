"""Launcher friends on the FIFA 20 server: mutual friends only, online Friendlies pair them first, Champions' Friends tab."""
import time
import unittest

from _server import S


def session(persona: int, name: str):
    account = S.ONLINE.Account(f"acct-{persona}", persona + 1, persona, name, persona + 2, name + " FC", "ABC", "global", 1000)
    now = int(time.time())
    return S.ONLINE.PlayerSession(f"s{persona}", f"a{persona}", f"f{persona}", f"p{persona}", account, now, now + 600)


class Friends(unittest.TestCase):

    def test_only_mutual_valid_names_count(self):
        S._record_launcher_friends("Kevin", ["kxyn", "Rageed", "kevin", "bad name!", 5])
        S._record_launcher_friends("kxyn", ["KEVIN"])
        self.assertTrue(S._mutual_friends("kevin", "KXYN"))
        self.assertFalse(S._mutual_friends("kevin", "rageed"))          # Rageed does not list kevin
        self.assertNotIn("kevin", S._launcher_friends_of("kevin"))
        S._record_launcher_friends("kxyn", [])                            # every sign-in replaces the list
        self.assertFalse(S._mutual_friends("kevin", "kxyn"))

    def test_friendlies_pair_a_friend_before_an_earlier_stranger(self):
        S._record_launcher_friends("kevin", ["kxyn"])
        S._record_launcher_friends("kxyn", ["kevin"])
        service = S.ONLINE.MatchmakingService(S.COORDINATION_REPOSITORY)
        stranger, friend, me = session(1700000001, "stranger"), session(1700000002, "kxyn"), session(1700000003, "kevin")
        self.assertIsNone(service.join(stranger, "FUT_HouseRules", now=1.0))
        # The stranger and the friend chose different game types, so both are waiting when kevin searches.
        self.assertIsNone(service.join(friend, "FUT_HouseRules", now=2.0, candidate_available=lambda pid: False))
        names = {1700000001: "stranger", 1700000002: "kxyn"}
        game = service.join(me, "FUT_HouseRules", now=3.0, prefer=lambda pid: S._mutual_friends("kevin", names.get(pid, "")))
        self.assertIsNotNone(game)
        self.assertEqual({1700000002, 1700000003}, {p.persona_id for p in game.players})
        # Without a preference the longest waiting player is paired (unchanged behaviour).
        other = S.ONLINE.MatchmakingService(S.COORDINATION_REPOSITORY)
        other.join(session(1700000011, "a1"), "FUT_HouseRules", now=1.0)
        other.join(session(1700000012, "a2"), "FUT_HouseRules", now=2.0, candidate_available=lambda pid: False)
        game = other.join(session(1700000013, "a3"), "FUT_HouseRules", now=3.0)
        self.assertEqual({1700000011, 1700000013}, {p.persona_id for p in game.players})

    def test_play_a_friend_reserves_the_pair(self):
        S._set_play_with("kevin", "kxyn")
        S._set_play_with("kxyn", "Kevin")
        self.assertFalse(S._play_with_allows("kevin", "stranger"))
        self.assertFalse(S._play_with_allows("stranger", "kxyn"))
        self.assertTrue(S._play_with_allows("kxyn", "kevin"))
        names = {1700000021: "kevin", 1700000022: "stranger", 1700000023: "kxyn"}
        service = S.ONLINE.MatchmakingService(S.COORDINATION_REPOSITORY)
        allow = lambda me: (lambda pid: S._play_with_allows(me, names[pid]))
        self.assertIsNone(service.join(session(1700000021, "kevin"), "FUT_HouseRules", now=1.0, candidate_available=allow("kevin")))
        self.assertIsNone(service.join(session(1700000022, "stranger"), "FUT_HouseRules", now=2.0, candidate_available=allow("stranger")))
        game = service.join(session(1700000023, "kxyn"), "FUT_HouseRules", now=3.0, candidate_available=allow("kxyn"))
        self.assertEqual({1700000021, 1700000023}, {p.persona_id for p in game.players})
        S._set_play_with("kevin", "")                                   # cleared: anyone again
        self.assertTrue(S._play_with_allows("kevin", "stranger"))

    def tearDown(self):
        S._LAUNCHER_FRIENDS.clear()
        S._PLAY_WITH.clear()


if __name__ == "__main__":
    unittest.main()
