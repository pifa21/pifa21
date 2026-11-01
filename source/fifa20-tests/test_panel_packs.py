"""3.1.0: the Admin Panel's Packs page (on sale / price per Store pack, data/pack-overrides.json) as FIFA 21's panel has,
and the per-match time of day the bridge writes into CardsDLL (cardsdll_match_time.py)."""
import json
import struct
import sys
import unittest
from pathlib import Path

from _server import S

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "localfut20"))
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "runtime-source"))
import admin_panel as P  # noqa: E402


class PanelPacks(unittest.TestCase):
    def setUp(self):
        self.ctx = type("Ctx", (), {"data_dir": S.DATA, "packs": S.load_pack_settings()["packs"]})()

    def tearDown(self):
        (S.DATA / "pack-overrides.json").unlink(missing_ok=True)

    def test_owner_takes_a_pack_off_sale_and_reprices_another(self):
        row = P._save_pack(self.ctx, 47, {"enabled": False})
        self.assertFalse(row["store"])
        self.assertEqual(9900, P._save_pack(self.ctx, 3, {"price": 9900})["price"])
        packs = S.load_pack_settings()["packs"]
        self.assertFalse(packs["47"]["enabled"])
        self.assertEqual(9900, packs["3"]["price"])
        self.assertTrue(packs["47"]["name"] == "Managers Pack" and packs["44"]["enabled"])   # others untouched
        P._save_pack(self.ctx, 47, {"enabled": True})
        self.assertTrue(S.load_pack_settings()["packs"]["47"]["enabled"])

    def test_reward_packs_and_bad_prices_are_refused(self):
        with self.assertRaises(ValueError):
            P._save_pack(self.ctx, 1052, {"enabled": True})   # Prime Icon Pick: an SBC reward
        with self.assertRaises(ValueError):
            P._save_pack(self.ctx, 3, {"price": -5})


class MatchTimeCave(unittest.TestCase):
    def test_cave_keeps_the_replaced_instructions_and_reads_its_slot(self):
        import cardsdll_match_time as T
        cave, site = 0x7FF600000000, 0x7FF6001AA5A8
        code = T.make_cave(cave, site + len(T.ORIGINAL))
        self.assertEqual(T.SLOT_OFFSET, len(code))
        self.assertEqual(cave + T.SLOT_OFFSET, cave + 6 + struct.unpack("<i", code[2:6])[0])   # mov eax,[rip+slot]
        self.assertIn(T.ORIGINAL, code)                                                    # mov [rsi+0x18c8],ebx ; mov rbx,..
        self.assertEqual(site + len(T.ORIGINAL), struct.unpack("<Q", code[0x1E:0x26])[0])   # jumps back after the site


if __name__ == "__main__":
    unittest.main()
