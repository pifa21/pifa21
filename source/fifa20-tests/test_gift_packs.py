"""Gift packs: FUT Champions and Division Rivals rewards are real packs (pack art via halId), delivered to My Packs,
not the generic placeholder of a 'players' award."""
import json
import unittest

from _server import S


def packs() -> dict[int, int]:
    rows = S.STATE.conn.execute("SELECT pack_id, COUNT(*) FROM unopened_packs GROUP BY pack_id").fetchall()
    return {int(r[0]): int(r[1]) for r in rows}


class GiftPacks(unittest.TestCase):
    def test_champions_rank_one_pays_coins_and_packs(self):
        for tier in S._champion_prize_tiers():
            kinds = [a["awardType"] for a in tier["awards"]]
            self.assertNotIn("players", kinds)
            self.assertIn("pack", kinds)
            self.assertTrue(all(a["halId"] for a in tier["awards"] if a["awardType"] == "pack"))
        S.STATE.set("champion_pending_claim", {"wins": 28, "games": 30, "weekIndex": 1})
        before, coins = packs(), S.STATE.credits()
        reply = S._champion_claim_rewards()
        after = packs()
        self.assertEqual(coins + 65_000, S.STATE.credits())
        for pack_id, count in S._CHAMPION_RANK_PACKS[1]:
            self.assertEqual(before.get(pack_id, 0) + count, after.get(pack_id, 0), pack_id)
        self.assertIn("pack", json.dumps(reply["awards"]))
        self.assertTrue(S._champion_claim_rewards()["alreadyClaimed"])      # paid once

    def test_rivals_reward_route_pays_its_rank_pack(self):
        week = S._seasonal_window()["weekIndex"]
        S.STATE.set("rivals_progress", {**(S.STATE.get("rivals_progress", {}) or {}), "weekIndex": week,
                                        "weeklyGames": 3, "weeklyWins": 1, "weeklyPoints": 900, "rewardsClaimedWeek": -1})
        before = packs()
        reply = S._rivals_claim_rewards()
        self.assertFalse(reply["alreadyClaimed"])
        gained = {k: v - before.get(k, 0) for k, v in packs().items() if v != before.get(k, 0)}
        self.assertEqual({S._RIVALS_RANK_PACKS[5]: 1}, gained)          # 900 points = Rank V
        self.assertNotIn("players", json.dumps(reply["awards"]))


if __name__ == "__main__":
    unittest.main()
