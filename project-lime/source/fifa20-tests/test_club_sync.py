"""Portable clubs (club_sync.py) on real FIFA 20 State stores: one club carried between two hosts."""
import tempfile
import unittest
from pathlib import Path

from _server import S

import club_sync as CS  # noqa: E402  (localfut20 is on the path through _server)


def account(persona: int, name: str = "kevin"):
    return S.ONLINE.Account(f"acct-{persona}", persona + 1, persona, name, persona + 2, name + " FC", "KEV", "global", 1000)


class ClubSync(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        root = Path(self.tmp.name)
        self.backups = root / "club-backups"
        base = 1800000000 + (id(self) % 100000) * 10
        # Two hosts: each has its own store (own persona id) for the same account name.
        self.host_a = S._new_player_state(root / f"persona-{base}.sqlite3", account(base))
        self.host_b = S._new_player_state(root / f"persona-{base + 1}.sqlite3", account(base + 1))

    def tearDown(self):
        for state in (self.host_a, self.host_b):
            state.close()
        self.tmp.cleanup()

    def decide(self, state, mode, mine=None, known=None, listed=0):
        with state.lock:
            return CS.decide(state, "kevin", mode, mine, known, self.backups, listed_here=listed, log=lambda _m: None)

    def test_club_travels_between_hosts(self):
        a, b = self.host_a, self.host_b
        self.assertEqual(self.decide(a, "auto")["action"], "none")          # new everywhere: nothing to carry yet
        a.add_credits(5000)
        saved = self.decide(a, "save")
        self.assertEqual(saved["action"], "saved")
        club = saved["club"]
        self.assertEqual(club["sync"]["generation"], 1)
        self.assertEqual(club["summary"]["coins"], a.credits())

        b_persona = b.get("persona_id")
        imported = self.decide(b, "auto", club)                              # host B never played: loads the player's copy
        self.assertEqual(imported["action"], "imported")
        self.assertEqual(b.credits(), a.credits())
        self.assertEqual(b.get("persona_id"), b_persona)                     # B's identity of the persona is kept
        self.assertEqual(self.decide(b, "auto", club)["action"], "same")

        b.add_credits(700)                                                   # play on B
        later = self.decide(b, "save", known=club["sync"]["version"])
        self.assertEqual(later["club"]["sync"]["generation"], 2)
        back = self.decide(a, "auto", later["club"])                         # A unchanged since its sync: newer copy loads
        self.assertEqual(back["action"], "imported")
        self.assertEqual(a.credits(), b.credits())
        self.assertTrue(any(self.backups.glob("kevin-*-newer-from-player.json")))  # A's replaced copy was kept

    def test_both_changed_is_a_conflict_and_choice_applies(self):
        a, b = self.host_a, self.host_b
        a.add_credits(100)
        club = self.decide(a, "save")["club"]
        self.decide(b, "auto", club)
        a.add_credits(1)
        b.add_credits(2)
        other = self.decide(a, "save")["club"]
        conflict = self.decide(b, "auto", other)
        self.assertEqual(conflict["action"], "conflict")
        self.assertIn("coins", conflict["mine"])
        kept = self.decide(b, "useHost", other)
        self.assertEqual(kept["action"], "host-newer")
        self.assertGreater(kept["club"]["sync"]["generation"], other["sync"]["generation"])
        mine = self.decide(b, "useMine", other)
        self.assertEqual(mine["action"], "imported")
        self.assertEqual(b.credits(), a.credits())

    def test_cards_on_this_hosts_market_block_replacing(self):
        a, b = self.host_a, self.host_b
        a.add_credits(10)
        club = self.decide(a, "save")["club"]
        b.add_credits(3)                                                     # B's own played copy, never synced
        with self.assertRaises(CS.InvalidClub):
            self.decide(b, "useMine", club, listed=2)
        self.assertNotEqual(b.credits(), a.credits())                        # nothing changed

    def test_bad_document_is_refused_without_change(self):
        before = self.host_b.credits()
        with self.assertRaises(CS.InvalidClub):
            self.decide(self.host_b, "useMine", {"format": "something-else", "tables": {}})
        self.assertEqual(self.host_b.credits(), before)


if __name__ == "__main__":
    unittest.main()
