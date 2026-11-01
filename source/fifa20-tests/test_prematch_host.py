"""Online pairing: the player who searches LATER is HOME and the Blaze host. On one PC the earlier game is in the
background and, as host, never reached the pre-match screen (owner's log 2026-10-19: 5 failed attempts)."""
import unittest

from _server import S


class PrematchHost(unittest.TestCase):
    def tearDown(self):
        for persona in (1_930_000_001, 1_930_000_002):
            S._fifa20_rivals_prematch_clear_pair(persona)

    def test_later_searcher_is_home(self):
        first, later = 1_930_000_001, 1_930_000_002
        waiting = S._fifa20_rivals_prematch_register(first, 1, {"squadId": 1}, wait_seconds=0)
        self.assertEqual(0, waiting["peerPersonaId"])
        paired = S._fifa20_rivals_prematch_register(later, 1, {"squadId": 1}, wait_seconds=0)
        self.assertEqual((first, True), (paired["peerPersonaId"], paired["isHome"]))
        self.assertEqual(later, S._fifa20_rivals_prematch_home_persona(first))
        self.assertEqual(later, S._fifa20_rivals_prematch_home_persona(later))


if __name__ == "__main__":
    unittest.main()
