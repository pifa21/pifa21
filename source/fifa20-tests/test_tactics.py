"""Custom tactics (FUT squad > Custom Tactics): saved per squad and game plan, read back in the squad (CardsDLL squad
parser 0x1802c9070 reads 'tactics')."""
import json
import unittest

from _server import S


def call(method, path, body=None):
    status, _h, raw = S.route_fut(method, path, {}, json.dumps(body).encode() if body is not None else b"")
    return status, json.loads(raw or b"{}")


class Tactics(unittest.TestCase):
    def test_saved_tactics_come_back_in_the_squad(self):
        status, reply = call("PUT", "/ut/game/fifa20/tactics?squadId=1", {"tactics": [
            {"tactic": "ATTACKING", "defensiveStyle": "PRESS_AFTER_POSSESSION_LOSS", "width": 7, "depth": 8},
            {"tactic": "balanced", "width": 5, "depth": 5},
            {"tactic": "NOT_A_PLAN", "width": 1},
        ]})
        self.assertEqual((200, {}), (status, reply))
        _status, squad = call("GET", "/ut/game/fifa20/squad/1")
        tactics = squad.get("tactics", squad.get("squad", {}).get("tactics"))
        self.assertEqual(["BALANCED", "ATTACKING"], [t["tactic"].upper() for t in tactics])
        self.assertEqual(8, tactics[1]["depth"])
        # A later save of one plan replaces only that plan.
        call("PUT", "/ut/game/fifa20/tactics?squadId=1", {"tactics": [{"tactic": "ATTACKING", "width": 3, "depth": 4}]})
        tactics = S._squad_tactics(1)
        self.assertEqual((5, 3), (tactics[0]["width"], tactics[1]["width"]))
        self.assertEqual([], S._squad_tactics(99))


if __name__ == "__main__":
    unittest.main()
