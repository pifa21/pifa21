"""FIFA 21 content ported to FIFA 20 (3.0.7): league, Flashback, club customisation and Consumables packs, the Prime Icon
and Pro picks, and the account SBCs. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _server import S  # noqa: E402


def buy(pack_id: int) -> list[dict]:
    S.STATE.add_credits(500_000)
    status, _h, raw = S.route_fut("POST", "/ut/game/fifa20/purchased/items", {},
                                  json.dumps({"packId": pack_id, "currency": "COINS"}).encode())
    assert status == 200, raw[:200]
    reply = json.loads(raw)
    return reply.get("itemList") or reply.get("itemData") or reply.get("items") or []


class Packs(unittest.TestCase):
    def test_league_packs_hold_only_that_league(self):
        # Off the Store since 3.0.40 (FIFA 21 migration 199); a copy a club owns still opens.
        for pack_id, league in ((32, 13), (33, 53), (34, 31), (35, 19), (36, 16)):
            items = S.STATE.create_pack(pack_id)["itemList"]
            self.assertEqual(10, len(items), pack_id)
            self.assertEqual({league}, {S.player_meta(int(i["resourceId"])).get("leagueId") for i in items}, pack_id)
        rest = {S.player_meta(int(i["resourceId"])).get("leagueId") for i in S.STATE.create_pack(37)["itemList"]}
        self.assertFalse(rest & {13, 53, 31, 19, 16, 2118})

    def test_club_item_packs_hold_their_kind(self):
        badges = S.STATE.create_pack(40)["itemList"]
        self.assertEqual(20, len(badges))
        self.assertEqual(len(badges), len({i["resourceId"] for i in badges}), "no duplicates in one pack")
        self.assertEqual({"badges"}, {S.CLUB_ITEM_DB.get(int(i["resourceId"]), {}).get("family") for i in badges})
        self.assertEqual(30, len(buy(43)))
        self.assertEqual(30, len(buy(44)))

    def test_pick_pools(self):
        flash = S._generate_player_pick_resources("flashback", 5)
        self.assertEqual(5, len(flash))
        self.assertTrue(all(S.player_meta(r).get("rareflag") == 51 for r in flash))
        icons = S._generate_player_pick_resources("icon", 3, 90)
        self.assertTrue(icons and all(S.player_meta(r).get("rareflag") == 12 and S.player_meta(r)["rating"] >= 90 for r in icons))
        pro = S._generate_player_pick_resources("promo", 3, 95)
        self.assertTrue(pro and all(S.player_meta(r)["rating"] >= 95 for r in pro))


class Store340(unittest.TestCase):
    """3.0.40: FIFA 20's Store follows FIFA 21's (league and single-kind club packs retired; Managers Pack; Red & TOTW pick)."""

    def test_store_lists_fifa21s_packs(self):
        cfg = S.load_pack_settings()["packs"]
        for retired in ("32", "33", "34", "35", "36", "37", "39", "40", "41", "42"):
            self.assertFalse(cfg[retired]["enabled"], retired)
        self.assertEqual("Managers Pack", cfg["47"]["name"])
        self.assertEqual("Red & TOTW Picks (1 of 5)", cfg["46"]["name"])

    def test_managers_pack_holds_thirty_different_managers(self):
        items = buy(47)
        self.assertEqual(30, len(items))
        self.assertEqual({"manager"}, {str(i.get("itemType")).lower() for i in items})
        self.assertEqual(30, len({i["resourceId"] for i in items}))

    def test_totw_pick_offers_team_of_the_week_players(self):
        picks = S._generate_player_pick_resources("totw", 5, 84)
        self.assertEqual(5, len(picks))
        self.assertTrue(all(S.player_meta(r).get("rareflag") == 3 and S.player_meta(r)["rating"] >= 84 for r in picks))


class AccountSbc(unittest.TestCase):
    def test_kevin_sbc_pays_a_prime_icon_pick(self):
        db = S.PLAYER_DB
        def pick(pred, n, used):
            out = [rid for rid, m in sorted(db.items(), key=lambda kv: -kv[1].get("rating", 0))
                   if pred(m) and rid not in used and m.get("rating", 0) >= 86][:n]
            used.update(out)
            return out
        used: set = set()
        squad = (pick(lambda m: m.get("nation") == 111, 1, used) + pick(lambda m: m.get("teamid") == 5, 4, used)
                 + pick(lambda m: m.get("teamid") == 9, 3, used)
                 + pick(lambda m: m.get("teamid") not in (5, 9) and m.get("rating", 0) >= 90, 3, used))
        self.assertEqual(11, len(squad))
        items = [S.STATE.make_player_item(int(rid), "club") for rid in squad]
        S.route_fut("PUT", "/ut/game/fifa20/sbs/challenge/900101/squad", {},
                    json.dumps({"players": [{"index": i, "itemData": {"id": it["id"]}} for i, it in enumerate(items)],
                                "chemistry": 100}).encode())
        before = S.STATE.unopened_pack_counts().get(1052, 0)
        status, _h, raw = S.route_fut("PUT", "/ut/game/fifa20/sbs/challenge/900101?skipUserSquadValidation=false", {}, b"")
        reply = json.loads(raw)
        self.assertTrue(reply.get("success"), reply.get("validation"))
        self.assertEqual(before + 1, S.STATE.unopened_pack_counts().get(1052, 0))

    def test_account_sets_are_listed(self):
        status, _h, raw = S.route_fut("GET", "/ut/game/fifa20/sbs/sets", {}, b"")
        names = {s["name"] for c in json.loads(raw)["categories"] for s in c["sets"]}
        self.assertTrue({"kevin", "kxyn", "Rageed", "Pro Player"} <= names)


if __name__ == "__main__":
    unittest.main()


class DailySbc(unittest.TestCase):
    def test_reset_is_1900_london(self):
        import datetime as dt
        utc = lambda *a: int(dt.datetime(*a, tzinfo=dt.timezone.utc).timestamp())
        self.assertEqual(utc(2026, 7, 1, 18), S._sbc_daily_reset_at(utc(2026, 7, 1, 20)))     # BST: 19:00 = 18:00 UTC
        self.assertEqual(utc(2026, 6, 30, 18), S._sbc_daily_reset_at(utc(2026, 7, 1, 17)))
        self.assertEqual(utc(2026, 12, 1, 19), S._sbc_daily_reset_at(utc(2026, 12, 1, 23)))   # GMT

    def test_once_a_day(self):
        silver = [rid for rid, m in S.PLAYER_DB.items() if 70 <= m.get("rating", 0) <= 74 and m.get("nativeDatabase")][:11]
        def run():
            items = [S.STATE.make_player_item(int(r), "club") for r in silver]
            S.route_fut("PUT", "/ut/game/fifa20/sbs/challenge/910201/squad", {},
                        json.dumps({"players": [{"index": i, "itemData": {"id": it["id"]}} for i, it in enumerate(items)]}).encode())
            return json.loads(S.route_fut("PUT", "/ut/game/fifa20/sbs/challenge/910201?skipUserSquadValidation=false", {}, b"")[2])
        self.assertEqual(11, len(silver))
        first = run()
        self.assertTrue(first.get("success"), first.get("validation"))
        self.assertTrue(run().get("alreadyCompleted"))
        today = S.STATE.get("sbc_daily_completed")
        today["resetAt"] -= 86400                                       # the next content day
        S.STATE.set("sbc_daily_completed", today)
        self.assertTrue(run().get("success"))
