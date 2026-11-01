"""FIFA 20 packs and SBCs through the real FUT routes on a fresh club: buy a store pack, open an earned reward pack,
refuse a reward pack the club does not own, complete an SBC (squad saved, card consumed, reward pack granted) and never
pay a challenge twice. Run: python -m unittest discover -s fifa20-tests"""
from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from _server import S  # noqa: E402


def call(method: str, path: str, body: dict | None = None) -> dict:
    status, _headers, raw = S.route_fut(method, path, {}, json.dumps(body).encode() if body is not None else b"")
    assert status == 200, (method, path, status, raw[:200])
    return json.loads(raw)


def players_of(reply: dict) -> list[dict]:
    items = reply.get("itemList") or reply.get("itemData") or reply.get("items") or []
    return [i for i in items if isinstance(i, dict) and str(i.get("itemType", "player")).lower() == "player"]


class Packs(unittest.TestCase):
    def test_store_pack_costs_coins_and_gives_items(self):
        groups = call("GET", "/ut/game/fifa20/store/purchasegroup/all")
        articles = groups["purchase"]   # store/purchasegroup/all: one row per store pack
        coin_pack = next((a for a in articles if int(a.get("coins", 0) or 0) > 0), None)
        self.assertIsNotNone(coin_pack, "the store sells at least one coin pack")
        S.STATE.add_credits(1_000_000)
        before = S.STATE.credits()
        reply = call("POST", "/ut/game/fifa20/purchased/items", {"packId": int(coin_pack["id"]), "currency": "COINS"})
        self.assertTrue(reply.get("itemList") or reply.get("itemData") or reply.get("items"), reply)
        self.assertEqual(before - int(coin_pack["coins"]), S.STATE.credits())

    def test_earned_reward_pack_opens_once(self):
        S.STATE.grant_unopened_pack(1003)   # Gold Players reward pack, as an SBC or Rivals reward grants it
        count = S.STATE.unopened_pack_counts().get(1003, 0)
        reply = call("POST", "/ut/game/fifa20/purchased/items", {"packId": 1003})
        self.assertTrue(players_of(reply))
        self.assertEqual(count - 1, S.STATE.unopened_pack_counts().get(1003, 0))

    def test_reward_pack_not_owned_is_refused(self):
        while S.STATE.unopened_pack_counts().get(1008, 0):
            S.STATE.consume_unopened_pack(1008)
        before = len(S.STATE.list_items())
        reply = call("POST", "/ut/game/fifa20/purchased/items", {"packId": 1008})
        self.assertFalse(players_of(reply))
        self.assertEqual(before, len(S.STATE.list_items()))


class Sbc(unittest.TestCase):
    def test_first_exchange_pays_once(self):
        bronze = next(rid for rid, meta in S.PLAYER_DB.items() if 0 < int(meta.get("rating", 0) or 0) < 65)
        item = S.STATE.make_player_item(int(bronze), "club")
        sets = call("GET", "/ut/game/fifa20/sbs/sets")
        self.assertTrue(any(s["setId"] == 1 for c in sets["categories"] for s in c["sets"]))
        self.assertEqual(101, call("GET", "/ut/game/fifa20/sbs/setId/1/challenges")["challenges"][0]["challengeId"])
        call("PUT", "/ut/game/fifa20/sbs/challenge/101/squad", {"players": [{"index": 0, "itemData": {"id": item["id"]}}]})
        packs = sum(S.STATE.unopened_pack_counts().values())
        done = call("PUT", "/ut/game/fifa20/sbs/challenge/101?skipUserSquadValidation=false")
        self.assertTrue(done["success"], done)
        self.assertIsNone(S.STATE.get_item(int(item["id"])), "the exchanged card is consumed")
        self.assertEqual(packs + 1, sum(S.STATE.unopened_pack_counts().values()), "the reward pack arrives")
        again = call("PUT", "/ut/game/fifa20/sbs/challenge/101?skipUserSquadValidation=false")
        self.assertTrue(again.get("alreadyCompleted"))
        self.assertEqual(packs + 1, sum(S.STATE.unopened_pack_counts().values()), "never paid twice")


if __name__ == "__main__":
    unittest.main()
