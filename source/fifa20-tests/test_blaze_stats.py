"""Blaze calls FIFA 20 makes at every login that had no answer (live host log): Stats.getPeriodIds and
SponsoredEvents.getEventsUrl, answered as FIFA 21 does."""
import json
import unittest

from _server import S


def packet(component: int, command: int):
    return S.Fire2Packet(0, 0, component, command, 1, 0, b"", b"", b"")


class BlazeStats(unittest.TestCase):
    def test_period_ids_count_from_2010(self):
        payload, label = S._fire2_local_response(packet(7, 20))
        self.assertEqual("Stats.GetPeriodIds", label)
        tree = json.dumps(S._tdf_debug_tree(payload))
        for tag in ("DLY", "WLY", "MLY", "DRET", "WRET", "MRET"):
            self.assertIn(tag, tree)
        now = S._dt.datetime.fromtimestamp(S.now_s(), S._dt.timezone.utc)
        days = (now - S._dt.datetime(2010, 1, 1, tzinfo=S._dt.timezone.utc)).days
        self.assertIn(str(days), tree)
        self.assertIn(str(days // 7), tree)

    def test_sponsored_events_is_known_and_empty(self):
        self.assertEqual((b"", "SponsoredEvents.GetEventsUrl"), S._fire2_local_response(packet(2076, 3)))


if __name__ == "__main__":
    unittest.main()
