"""A Store player pick end to end (the live 3.0.7 bug: pack 38 failed on PostgreSQL at INSERT OR REPLACE): buy, list the
pending pick, choose a player, and the choice is a club item. Runs on SQLite and on AR20_TEST_STORAGE=postgres."""
import json
import unittest

from _server import S


def call(method, path, body=None):
    status, _h, raw = S.route_fut(method, path, {}, json.dumps(body).encode() if body is not None else b"")
    return status, json.loads(raw or b"{}")


class StorePick(unittest.TestCase):
    def test_flashback_pick_can_be_bought_and_chosen(self):
        S.STATE.add_credits(200_000)
        before = S.STATE.credits()
        status, reply = call("POST", "/ut/game/fifa20/purchased/items", {"packId": 38, "currency": "COINS"})
        self.assertEqual(200, status, reply)
        self.assertEqual(before - 100_000, S.STATE.credits())
        pending = S.PICK_STATE.active(S.STATE)
        if not pending:
            token = next(i for i in S.STATE.list_items() if "pick" in json.dumps(i).lower())
            call("POST", f"/ut/game/fifa20/item/nontargeted?itemId={int(token['id'])}")
            pending = S.PICK_STATE.active(S.STATE)
        items = [i for i in pending.get("items", []) if isinstance(i, dict)]
        self.assertEqual(5, len(items))
        chosen = int(items[0]["id"])
        status, picked = call("POST", f"/ut/game/fifa20/playerpicks/item/{chosen}/select")
        self.assertEqual(200, status, picked)
        self.assertEqual(int(items[0]["resourceId"]), int(picked["resourceId"]))
        self.assertFalse(S.PICK_STATE.active(S.STATE))
        status, again = call("POST", f"/ut/game/fifa20/playerpicks/item/{chosen}/select")   # replay: same receipt
        self.assertEqual((200, picked["resourceId"]), (status, again["resourceId"]))


if __name__ == "__main__":
    unittest.main()
