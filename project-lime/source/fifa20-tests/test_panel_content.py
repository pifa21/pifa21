"""3.1.0: the Admin Panel's content pages, as FIFA 21's panel has them: SBCs, Objectives, Promos and Cards switched off in
data/<name>-overrides.json change what the FIFA 20 server sends, and nothing a club owns."""
import json
import sys
import unittest
from pathlib import Path

from _server import S

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "localfut20"))
import admin_panel as P  # noqa: E402


class PanelContent(unittest.TestCase):
    def setUp(self):
        self.ctx = type("Ctx", (), {"data_dir": S.DATA, "packs": S.load_pack_settings()["packs"], "player_db": S.PLAYER_DB})()

    def tearDown(self):
        for name in ("sbc", "objective", "promo", "card"):
            (S.DATA / f"{name}-overrides.json").unlink(missing_ok=True)

    def test_an_sbc_switched_off_leaves_the_sbc_screen(self):
        sets = lambda: {s["setId"] if "setId" in s else s.get("id") for c in S._sbc_sets_payload()["categories"] for s in c["sets"]}
        self.assertIn(9001, sets())
        P._set_override(self.ctx, "sbc", "9001", "enabled", False)
        self.assertNotIn(9001, sets())
        self.assertFalse(next(r for r in P._sbc_rows(self.ctx) if r["id"] == 9001)["enabled"])

    def test_an_objective_group_switched_off_leaves_the_campaign(self):
        groups = lambda: {g["groupId"] for c in S._scmp_campaign()["categoriesList"] for g in c["groupsList"]}
        self.assertIn(2002, groups())
        P._set_override(self.ctx, "objective", "2002", "enabled", False)
        self.assertNotIn(2002, groups())

    def test_a_promo_switched_off_is_never_drawn(self):
        P._set_override(self.ctx, "promo", "30", "enabled", False)
        packs = S.load_pack_settings()["packs"]
        self.assertTrue(all(p.get("special_weights", {}).get("30", 0) == 0 for p in packs.values() if isinstance(p, dict)))
        self.assertIn(30, [r["rareflag"] for r in P._promo_rows(self.ctx) if not r["enabled"]])

    def test_a_card_kept_out_of_packs(self):
        rid, meta = next((r, m) for r, m in S.PLAYER_DB.items() if not S._player_is_excluded_from_packs(r, m))
        P._set_override(self.ctx, "card", str(S.canonical_player_resource_id(rid)), "packs", False)
        self.assertTrue(S._player_is_excluded_from_packs(rid, meta))
        self.assertTrue(P._card_rows(self.ctx, str(rid)))


if __name__ == "__main__":
    unittest.main()
