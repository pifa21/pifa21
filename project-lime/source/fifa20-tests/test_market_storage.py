"""Transfer market writes on the storage under test (SQLite, or AR20_TEST_STORAGE=postgres): list a card, find it,
another club buys it now (escrow, ledger, wallets), a second card expires, is relisted and cleared."""
import json
import unittest

from _server import S


def call(method, path, body=None):
    status, _h, raw = S.route_fut(method, path, {}, json.dumps(body).encode() if body is not None else b"")
    return status, json.loads(raw or b"{}")


def tradeable_player():
    for item in S.STATE.list_items():
        if S._market_item_kind(item) == "player" and not item.get("untradeable") and item.get("pile", "club") == "club" \
                and S.MARKET.get(0) is None:
            if not any(int(l.get("current_item_id") or 0) == int(item["id"]) for l in S.MARKET.by_seller(int(S.CFG["persona_id"]))):
                return item
    raise AssertionError("no tradeable player in the test club")


class Market(unittest.TestCase):
    def test_list_find_buy_expire_relist_clear(self):
        seller = int(S.CFG["persona_id"])
        item = tradeable_player()
        S.STATE.update_item_fields(int(item["id"]), {"untradeable": False})
        status, listed = call("POST", "/ut/game/fifa20/auctionhouse",
                              {"itemData": {"id": int(item["id"])}, "startingBid": 1000, "buyNowPrice": 5000, "duration": 3600})
        self.assertEqual(200, status, listed)
        trade_id = int(listed["id"])
        self.assertIn(trade_id, [int(l["trade_id"]) for l in S.MARKET.by_seller(seller)])

        buyer = 1_600_000_001
        S.MARKET.ensure_wallet(buyer, 0)
        S.MARKET.set_wallet_observed(buyer, 20_000)
        sold = S.MARKET.offer(buyer, trade_id, 5000, "buyer-account")
        self.assertEqual("sold", sold["status"])
        self.assertEqual(15_000, S.MARKET.wallet(buyer))

        second = tradeable_player()
        S.STATE.update_item_fields(int(second["id"]), {"untradeable": False})
        status, listed = call("POST", "/ut/game/fifa20/auctionhouse",
                              {"itemData": {"id": int(second["id"])}, "startingBid": 200, "buyNowPrice": 400, "duration": 3600})
        self.assertEqual(200, status, listed)
        other = int(listed["id"])
        S.MARKET.expire_due(now=S.now_s() + 4000)
        self.assertEqual("expired", S.MARKET.get(other)["status"])
        relisted = S.MARKET.relist(seller, other, 3600)
        self.assertEqual("active", relisted["status"])
        S.MARKET.expire_due(now=S.now_s() + 8000)
        self.assertIsNotNone(S.MARKET.clear(seller, other))


if __name__ == "__main__":
    unittest.main()
