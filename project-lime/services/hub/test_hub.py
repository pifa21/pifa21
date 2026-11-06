"""Anti Grind hub tests: python -m unittest discover -s services/hub (no network, no game databases: Discord and the game
servers are fakes; the clock is controlled)."""
import json
import os
import random
import shutil
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from http.server import ThreadingHTTPServer

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import bracket  # noqa: E402
import hub as hubmod  # noqa: E402
from store import HubError, Store  # noqa: E402

T0 = 1_800_000_000


class Clock:
    def __init__(self, t=T0):
        self.t = t

    def __call__(self):
        return self.t


class FakeDiscord:
    client_id, redirect_uri, invite = "1554984399089701005", "http://127.0.0.1:47613/callback", "https://discord.gg/antigrind"
    configured = True

    def __init__(self):
        self.users = {}
        self.dms = []

    def public_config(self):
        return {"clientId": self.client_id, "redirectUri": self.redirect_uri, "scope": "identify", "invite": self.invite,
                "configured": True}

    def status(self):
        return {"clientSecret": True, "botToken": False}

    def exchange(self, code, redirect=None, verifier=None):
        return {"access_token": "at-" + code}

    def me(self, access_token):
        return self.users[access_token[3:]]

    def join_guild(self, user_id, token):
        return False

    def dm(self, user_id, text):
        self.dms.append((user_id, text))


class FakeGames:
    def __init__(self):
        self.results = {}       # (game, a, b) -> (hg, ag, ref) from a's side
        self.live = set()

    def profile(self, account):
        live = account.lower() in self.live
        return {"fifa21": {"coins": 1000, "inMatch": live, "totals": {"played": 3}}, "fifa20": {"coins": 50, "inMatch": live}}

    def direct_matches(self, account, limit=30):
        return [{"game": "fifa21", "playedAt": T0, "mode": "friendly", "outcome": "win", "goalsFor": 2, "goalsAgainst": 1,
                 "opponent": "someone"}]

    def result_between(self, game, home, away, since):
        if (game, home, away) in self.results:
            return self.results[(game, home, away)]
        if (game, away, home) in self.results:
            ag, hg, ref = self.results[(game, away, home)]
            return hg, ag, ref
        return None

    def known_accounts(self):
        return {"kevin"}


class Base(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp(prefix="hub-test-")
        self.path = os.path.join(self.dir, "hub.sqlite3")
        self.clock = Clock()
        self.store = Store(self.path, clock=self.clock)
        self.games = FakeGames()
        self.discord = FakeDiscord()
        self.hub = hubmod.Hub(self.store, self.discord, self.games, clock=self.clock)

    def tearDown(self):
        shutil.rmtree(self.dir, ignore_errors=True)

    def user(self, n):
        profile = {"id": str(100000000000000000 + n), "username": f"player{n}", "global_name": f"Player {n}", "avatar": None}
        token, u = self.store.sign_in(profile, set())
        return u["discord_id"], token

    def tournament(self, players=4, fmt="knockout1", starts=None, **extra):
        tid = self.store.create_tournament({"name": "Test Cup", "game": "fifa21", "format": fmt, "starts_at": starts,
                                            "max_teams": 64, **extra}, "kevin")
        self.store.set_status(tid, "registration", "kevin")
        ids = []
        for n in range(1, players + 1):
            d, _ = self.user(n)
            self.store.apply(tid, d, f"Team {n}")
            ids.append(d)
        for a in self.store.applications(tid):
            self.store.decide(a["id"], "approved", "", "kevin")
        return tid, ids

    def by_id(self, tid):
        return {f["id"]: f for f in self.store.fixtures(tid)}

    def ko(self, tid, rnd):
        return [f for f in self.store.fixtures(tid) if f["stage"] == "knockout" and f["round"] == rnd]


class BracketTests(unittest.TestCase):
    def test_knockout_sizes_and_byes(self):
        for n in range(2, 17):
            fx = bracket.knockout_fixtures(list(range(n)), rng=random.Random(n))
            first = [f for f in fx if f["round"] == 1]
            teams = [t for f in first for t in (f["home"], f["away"]) if t is not None]
            self.assertEqual(sorted(teams), list(range(n)), n)
            self.assertFalse(any(f["home"] is None and f["away"] is None for f in first), n)
            self.assertEqual(sum(f["away"] is None for f in first), bracket.knockout_size(n) - n)

    def test_round_robin_everyone_meets_once(self):
        for n in (3, 4, 5, 6):
            pairs = [(h, a) for _, h, a in bracket.round_robin(list(range(n)), rng=random.Random(1))]
            self.assertEqual(len(pairs), n * (n - 1) // 2)
            self.assertEqual(len({frozenset(p) for p in pairs}), len(pairs))
            two = bracket.round_robin(list(range(n)), legs=2, rng=random.Random(1))
            self.assertEqual(len(two), n * (n - 1))

    def test_table_order(self):
        rows = bracket.table([1, 2, 3], [{"home": 1, "away": 2, "home_goals": 2, "away_goals": 0},
                                         {"home": 2, "away": 3, "home_goals": 1, "away_goals": 1},
                                         {"home": 3, "away": 1, "home_goals": 0, "away_goals": 3}])
        self.assertEqual([r["team"] for r in rows], [1, 2, 3])   # 2 and 3 level on points: goal difference
        self.assertEqual(rows[0]["points"], 6)

    def test_two_leg_aggregate(self):
        legs = [{"home": 1, "away": 2, "home_goals": 2, "away_goals": 1}, {"home": 2, "away": 1, "home_goals": 1, "away_goals": 0}]
        self.assertIsNone(bracket.tie_winner(legs))
        legs[1]["home_goals"] = 0
        self.assertEqual(bracket.tie_winner(legs), 1)


class FourTeamKnockout(Base):
    """The owner's test: a 4-team single-match knockout from applications to the winner, with notifications."""

    def test_full_workflow(self):
        start = T0 + 3600
        tid, ids = self.tournament(4, starts=start)
        # A fifth, rejected application never reaches the draw.
        extra, _ = self.user(9)
        self.store.apply(tid, extra, "Late Team")
        late = [a for a in self.store.applications(tid) if a["discord_id"] == extra][0]
        self.store.decide(late["id"], "rejected", "Full", "kevin")
        self.assertIn("rejected", self.store.notifications(extra)[0]["title"])

        self.store.draw(tid, "kevin", rng=random.Random(4))
        semis = self.ko(tid, 1)
        final = self.ko(tid, 2)
        self.assertEqual(len(semis), 2)
        self.assertEqual(len(final), 1)
        self.assertTrue(all(f["status"] == "scheduled" and f["scheduled_at"] == start for f in semis))
        self.assertEqual(final[0]["status"], "pending")
        self.assertIsNone(final[0]["home"])

        # 15 minutes before: one reminder each, never twice.
        self.clock.t = start - 10 * 60
        self.store.due_work()
        self.store.due_work()
        for d in ids:
            self.assertEqual(sum(n["key"].startswith("soon:") for n in self.store.notifications(d)), 1)

        # Kick-off: everyone is told the match is due.
        self.clock.t = start
        self.hub.scheduler_pass()
        for d in ids:
            self.assertEqual(sum(n["key"].startswith("due:") for n in self.store.notifications(d)), 1)
        # Semi 1 is played (the result comes from the game server); in semi 2 only one player checks in.
        self.clock.t = start + 20 * 60
        accounts = {a["id"]: a["account"] for a in self.store.applications(tid)}
        s1, s2 = semis
        self.games.results[("fifa21", accounts[s1["home"]], accounts[s1["away"]])] = (2, 1, "fifa21:m1")
        p2_home = self.store.row("SELECT discord_id FROM applications WHERE id = ?", s2["home"])["discord_id"]
        self.store.checkin(s2["id"], p2_home)
        self.hub.scheduler_pass()
        f = self.by_id(tid)
        self.assertEqual((f[s1["id"]]["status"], f[s1["id"]]["home_goals"], f[s1["id"]]["winner"]), ("played", 2, s1["home"]))
        self.assertEqual(f[s2["id"]]["status"], "scheduled")
        for d in ids:
            self.assertEqual(sum(n["key"].startswith("due:") for n in self.store.notifications(d)), 1)

        # 30 minutes: semi 2 forfeited to the player who checked in; the final gets both and is scheduled.
        self.clock.t = start + 30 * 60
        self.hub.scheduler_pass()
        f = self.by_id(tid)
        self.assertEqual((f[s2["id"]]["status"], f[s2["id"]]["winner"]), ("forfeit", s2["home"]))
        fin = f[final[0]["id"]]
        self.assertEqual({fin["home"], fin["away"]}, {s1["home"], s2["home"]})
        self.assertEqual(fin["status"], "scheduled")
        self.assertGreater(fin["scheduled_at"], start)
        losers = {s1["away"], s2["away"]}
        for a in self.store.applications(tid):
            if a["id"] in losers:
                self.assertTrue(a["eliminated"])

        # Final: both check in, the game reports 0-3.
        self.clock.t = fin["scheduled_at"] + 5 * 60
        for side in ("home", "away"):
            d = self.store.row("SELECT discord_id FROM applications WHERE id = ?", fin[side])["discord_id"]
            self.store.checkin(fin["id"], d)
        self.games.results[("fifa21", accounts[fin["home"]], accounts[fin["away"]])] = (0, 3, "fifa21:m2")
        self.hub.scheduler_pass()
        t = self.store.tournament(tid)
        self.assertEqual(t["status"], "finished")
        self.assertEqual(t["winner"], fin["away"])
        view = self.hub.tournament_view(t, ids[0])
        self.assertEqual(view["winner"]["id"], fin["away"])


class Forfeits(Base):
    def setUp(self):
        super().setUp()
        self.start = T0 + 3600
        self.tid, self.ids = self.tournament(4, starts=self.start)
        self.store.draw(self.tid, "kevin", rng=random.Random(1))
        self.semis = self.ko(self.tid, 1)

    def player(self, app):
        return self.store.row("SELECT discord_id FROM applications WHERE id = ?", app)["discord_id"]

    def test_double_forfeit_gives_a_walkover(self):
        s1, s2 = self.semis
        self.clock.t = self.start + 60
        self.store.record_result(s2["id"], 1, 0, "game server", source="game")
        self.clock.t = self.start + 31 * 60
        self.store.due_work()
        f = self.by_id(self.tid)
        self.assertEqual((f[s1["id"]]["status"], f[s1["id"]]["winner"]), ("forfeit", None))
        final = self.ko(self.tid, 2)[0]
        self.assertEqual((final["status"], final["winner"], final["decided_by"]), ("bye", s2["home"], "walkover"))
        self.assertEqual(self.store.tournament(self.tid)["winner"], s2["home"])

    def test_no_forfeit_when_a_result_exists_or_admin_changed(self):
        s1, s2 = self.semis
        self.store.record_result(s1["id"], 0, 0, "kevin", winner=s1["away"])        # admin: penalties
        self.store.set_fixture(s2["id"], "kevin", note="Server issue: replay agreed")   # admin edit locks it
        self.clock.t = self.start + 2 * 3600
        self.assertEqual(self.store.due_work(), [])
        f = self.by_id(self.tid)
        self.assertEqual((f[s1["id"]]["status"], f[s1["id"]]["winner"]), ("played", s1["away"]))
        self.assertEqual(f[s2["id"]]["status"], "scheduled")

    def test_match_in_progress_at_the_deadline_is_not_forfeited(self):
        s1 = self.semis[0]
        accounts = [self.store.row("SELECT u.account FROM applications a JOIN users u USING (discord_id) WHERE a.id = ?", x)["account"]
                    for x in (s1["home"], s1["away"])]
        self.games.live |= {a.lower() for a in accounts}
        self.clock.t = self.start + 31 * 60
        self.hub.scheduler_pass()
        self.assertEqual(self.by_id(self.tid)[s1["id"]]["status"], "live")
        self.games.live.clear()
        self.games.results[("fifa21", accounts[0], accounts[1])] = (4, 4, "fifa21:x")
        self.clock.t = self.start + 50 * 60
        self.hub.scheduler_pass()
        f = self.by_id(self.tid)[s1["id"]]
        self.assertEqual((f["status"], f["home_goals"], f["winner"]), ("played", 4, None))   # a draw: admin decides
        self.store.record_result(s1["id"], 4, 4, "kevin", winner=s1["home"])
        self.assertEqual(self.by_id(self.tid)[s1["id"]]["winner"], s1["home"])

    def test_late_game_result_replaces_a_scheduler_forfeit(self):
        s1 = self.semis[0]
        self.clock.t = self.start + 5 * 60
        self.store.checkin(s1["id"], self.player(s1["away"]))
        self.clock.t = self.start + 31 * 60
        self.store.due_work()
        self.assertEqual(self.by_id(self.tid)[s1["id"]]["winner"], s1["away"])
        accounts = [self.store.row("SELECT u.account FROM applications a JOIN users u USING (discord_id) WHERE a.id = ?", x)["account"]
                    for x in (s1["home"], s1["away"])]
        self.games.results[("fifa21", accounts[0], accounts[1])] = (3, 1, "fifa21:late")
        self.hub.scheduler_pass()
        f = self.by_id(self.tid)[s1["id"]]
        self.assertEqual((f["status"], f["winner"], f["decided_by"]), ("played", s1["home"], "game"))

    def test_both_checked_in_without_result_goes_to_review(self):
        s1 = self.semis[0]
        self.clock.t = self.start
        self.store.checkin(s1["id"], self.player(s1["home"]))
        self.store.checkin(s1["id"], self.player(s1["away"]))
        self.clock.t = self.start + 31 * 60
        self.store.due_work()
        self.assertEqual(self.by_id(self.tid)[s1["id"]]["status"], "review")
        self.assertIsNone(self.ko(self.tid, 2)[0]["home"])

    def test_restart_and_repeat_do_not_duplicate(self):
        self.clock.t = self.start + 31 * 60
        first = self.store.due_work()
        self.assertEqual(len(first), 2)
        before = self.store.row("SELECT count(*) AS n FROM notifications")["n"]
        restarted = Store(self.path, clock=self.clock)          # a restarted hub on the same database
        self.assertEqual(restarted.due_work(), [])
        self.assertEqual(self.store.due_work(), [])
        self.assertEqual(restarted.row("SELECT count(*) AS n FROM notifications")["n"], before)

    def test_concurrent_scheduler_and_results(self):
        s1, s2 = self.semis
        self.clock.t = self.start + 31 * 60
        errors = []

        def work(fn):
            try:
                fn()
            except Exception as e:      # pragma: no cover
                errors.append(e)

        stores = [Store(self.path, clock=self.clock) for _ in range(4)]
        threads = [threading.Thread(target=work, args=(st.due_work,)) for st in stores]
        threads.append(threading.Thread(target=work, args=(lambda: self.store.record_result(s1["id"], 2, 0, "kevin"),)))
        for th in threads:
            th.start()
        for th in threads:
            th.join()
        self.assertEqual(errors, [])
        f = self.by_id(self.tid)
        self.assertEqual(f[s1["id"]]["status"], "played")      # the admin result is never overwritten by a forfeit
        self.assertEqual(f[s2["id"]]["status"], "forfeit")
        forfeits = [json.loads(r["detail"])["fixture"] for r in self.store.rows("SELECT detail FROM audit WHERE action = 'forfeit'")]
        self.assertEqual(len(forfeits), len(set(forfeits)))       # never decided twice, whichever pass got there first
        keys = self.store.rows("SELECT discord_id, key, count(*) AS n FROM notifications GROUP BY discord_id, key HAVING n > 1")
        self.assertEqual(keys, [])

    def test_correction_reroutes_the_final(self):
        s1, s2 = self.semis
        self.store.record_result(s1["id"], 2, 0, "game server", source="game")
        self.store.record_result(s2["id"], 1, 0, "game server", source="game")
        final = self.ko(self.tid, 2)[0]
        self.assertEqual((final["home"], final["away"]), (s1["home"], s2["home"]))
        self.store.record_result(s1["id"], 0, 2, "kevin")          # the administrator corrects semi 1
        final = self.ko(self.tid, 2)[0]
        self.assertEqual(final["home"], s1["away"])
        self.assertEqual((final["checkin_home"], final["checkin_away"]), (None, None))   # new players: check-ins reset
        self.assertEqual(final["status"], "scheduled")
        apps = {a["id"]: a for a in self.store.applications(self.tid)}
        self.assertTrue(apps[s1["home"]]["eliminated"])
        self.assertFalse(apps[s1["away"]]["eliminated"])
        # A game result cannot overwrite the administrator's correction.
        self.assertFalse(self.store.record_result(s1["id"], 5, 0, "game server", source="game"))

    def test_checkin_window(self):
        s1 = self.semis[0]
        self.clock.t = self.start - 20 * 60
        with self.assertRaises(HubError):
            self.store.checkin(s1["id"], self.player(s1["home"]))
        with self.assertRaises(HubError):
            self.store.checkin(s1["id"], self.ids[0] if self.player(s1["home"]) != self.ids[0] and self.player(s1["away"]) != self.ids[0]
                               else "999")

    def test_reschedule_by_agreement(self):
        s1 = self.semis[0]
        home, away = self.player(s1["home"]), self.player(s1["away"])
        new_time = self.start + 86400
        pid = self.store.propose(s1["id"], home, new_time)
        with self.assertRaises(HubError):
            self.store.answer_proposal(pid, home, True)            # the proposer cannot accept their own time
        self.store.answer_proposal(pid, away, True)
        self.assertEqual(self.by_id(self.tid)[s1["id"]]["scheduled_at"], new_time)
        self.clock.t = self.start + 31 * 60
        self.assertNotIn(s1["id"], self.store.due_work())          # the old time no longer forfeits it


class Formats(Base):
    def finish_all(self, tid, rng):
        for _ in range(20):
            open_ = [f for f in self.store.fixtures(tid) if f["status"] in ("pending", "scheduled") and f["home"] and f["away"]]
            if not open_:
                break
            for f in open_:
                h, a = rng.randint(0, 4), rng.randint(0, 4)
                winner = None if h != a or f["stage"] != "knockout" else rng.choice([f["home"], f["away"]])
                self.store.record_result(f["id"], h, a, "kevin", winner=winner)
        return self.store.tournament(tid)

    def test_single_knockout_any_size(self):
        for n in (2, 3, 5, 6, 7, 8, 9):
            tid, _ = self.tournament(n)
            self.store.draw(tid, "kevin", rng=random.Random(n))
            t = self.finish_all(tid, random.Random(n))
            self.assertEqual(t["status"], "finished", n)
            self.assertIsNotNone(t["winner"], n)
            alive = [a for a in self.store.applications(tid) if a["status"] == "approved" and not a["eliminated"]]
            self.assertEqual([a["id"] for a in alive], [t["winner"]], n)

    def test_two_leg_knockout(self):
        tid, _ = self.tournament(4, fmt="knockout2")
        self.store.draw(tid, "kevin", rng=random.Random(2))
        fx = self.store.fixtures(tid)
        self.assertEqual(len(fx), 6)                               # 2 semis x 2 legs + final x 2 legs
        t = self.finish_all(tid, random.Random(3))
        self.assertEqual(t["status"], "finished")

    def test_groups_then_knockout(self):
        tid, _ = self.tournament(8, fmt="groups_knockout", group_count=2, advance=2)
        self.store.draw(tid, "kevin", rng=random.Random(5))
        groups = [f for f in self.store.fixtures(tid) if f["stage"] == "group"]
        self.assertEqual(len(groups), 12)
        self.assertEqual(self.ko(tid, 1), [])
        t = self.finish_all(tid, random.Random(6))
        self.assertEqual(len(self.ko(tid, 1)), 2)
        self.assertEqual(t["status"], "finished")
        self.assertEqual(sorted(self.store.standings(tid)), ["Group A", "Group B"])

    def test_league(self):
        tid, _ = self.tournament(5, fmt="league", legs=2)
        self.store.draw(tid, "kevin", rng=random.Random(7))
        self.assertEqual(len(self.store.fixtures(tid)), 20)
        t = self.finish_all(tid, random.Random(8))
        table = self.store.standings(tid)["League"]
        self.assertEqual(t["winner"], table[0]["team"])

    def test_rules_and_validation(self):
        with self.assertRaises(HubError):
            self.store.create_tournament({"name": "X", "game": "fifa19", "format": "league"}, "kevin")
        tid, ids = self.tournament(2)
        with self.assertRaises(HubError):
            self.store.apply(tid, ids[0], "Again")
        self.store.draw(tid, "kevin")
        with self.assertRaises(HubError):
            self.store.draw(tid, "kevin")
        with self.assertRaises(HubError):
            self.store.update_tournament(tid, {"format": "league"}, "kevin")


class Accounts(Base):
    def test_discord_usernames_get_their_existing_accounts(self):
        sign = lambda i, name: self.store.sign_in({"id": str(i), "username": name, "global_name": None, "avatar": None}, set())[1]
        expected = {"kev___1": "kevin", "yellowbelly98": "Cesar", "kxyn.": "kxyn", "dz.p": "Lime", "rageed_goat": "Rageed"}
        for i, (name, account) in enumerate(expected.items()):
            self.assertEqual(sign(10 + i, name)["account"], account)
        self.assertEqual(sign(10, "kev___1")["account"], "kevin")             # the next sign-in keeps it
        self.assertEqual(sign(30, "kxyn")["account"], "kxyn2")                # not the owner's "kxyn." : a new account
        self.assertNotIn(sign(31, "Lime")["account"].lower(), {"lime"})       # names of linked accounts are reserved
        self.store.link_account("30", "kevin", "kevin")                       # the owner can still move an account
        self.assertEqual(self.store.user("30")["account"], "kevin")
        self.assertIsNone(self.store.user("10")["account"])
        self.assertEqual(sign(10, "kev___1")["account"], None)                # held by another user now: not taken back
        self.store.set_setting("account_links", {"newbie": "Newbie01"})
        self.assertEqual(sign(32, "NewBie")["account"], "Newbie01")

    def test_new_names_avoid_existing_accounts(self):
        profile = {"id": "5", "username": "kevin", "global_name": None, "avatar": None}
        _, u = self.store.sign_in(profile, {"kevin"})
        self.assertEqual(u["account"], "kevin2")
        profile = {"id": "6", "username": "ü", "global_name": None, "avatar": None}
        _, u = self.store.sign_in(profile, set())
        self.assertRegex(u["account"], r"^[A-Za-z0-9_.-]{3,16}$")

    def test_sessions_and_block(self):
        d, token = self.user(1)
        self.assertEqual(self.store.session_user(token)["discord_id"], d)
        self.store.set_blocked(d, True, "kevin")
        self.assertIsNone(self.store.session_user(token))
        self.clock.t += 31 * 86400
        self.store.set_blocked(d, False, "kevin")
        self.assertIsNone(self.store.session_user(token))

    def test_friends(self):
        a, _ = self.user(1)
        b, _ = self.user(2)
        self.assertEqual(self.store.friend_request(a, "player2"), "pending")
        self.assertEqual(self.store.friends(b)[0]["state"], "incoming")
        self.assertEqual(self.store.friend_request(b, "@player1"), "accepted")
        self.assertEqual(self.store.friend_accounts(a), [self.store.user(b)["account"]])
        self.store.friend_answer(a, b, False)
        self.assertEqual(self.store.friends(a), [])
        with self.assertRaises(HubError):
            self.store.friend_request(a, "nobody")


class Http(Base):
    def setUp(self):
        super().setUp()
        self.downloads = os.path.join(self.dir, "downloads")
        os.makedirs(os.path.join(self.downloads, "launcher"))
        with open(os.path.join(self.downloads, "launcher", "latest.json"), "w") as f:
            f.write('{"version": "4.0.6"}')
        self.public = ThreadingHTTPServer(("127.0.0.1", 0), hubmod.make_handler(self.hub, hubmod.build_public(self.hub), downloads=self.downloads))
        self.admin = ThreadingHTTPServer(("127.0.0.1", 0), hubmod.make_handler(self.hub, hubmod.build_admin(self.hub), admin_token="s3cret-token-1234"))
        for server in (self.public, self.admin):
            threading.Thread(target=server.serve_forever, daemon=True).start()
        self.discord.users["c1"] = {"id": "201", "username": "kev___1", "global_name": "Alpha", "avatar": None}
        self.discord.users["c2"] = {"id": "202", "username": "beta", "global_name": None, "avatar": "abc"}

    def tearDown(self):
        for server in (self.public, self.admin):
            server.shutdown()
            server.server_close()
        super().tearDown()

    def call(self, method, path, body=None, token=None, admin=False, admin_token="s3cret-token-1234"):
        server = self.admin if admin else self.public
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = "Bearer " + token
        if admin and admin_token:
            headers["X-Admin-Token"] = admin_token
        req = urllib.request.Request(f"http://127.0.0.1:{server.server_address[1]}{path}", method=method, headers=headers,
                                     data=json.dumps(body).encode() if body is not None else None)
        try:
            with urllib.request.urlopen(req, timeout=10) as r:
                return r.status, json.loads(r.read() or b"null")
        except urllib.error.HTTPError as e:
            return e.code, json.loads(e.read() or b"null")

    def test_launcher_flow(self):
        with urllib.request.urlopen(f"http://127.0.0.1:{self.public.server_address[1]}/launcher/latest.json") as r:
            self.assertEqual(json.loads(r.read())["version"], "4.0.6")
        self.assertEqual(self.call("GET", "/api/me")[0], 401)
        self.assertEqual(self.call("POST", "/api/auth/discord", {"code": "c1", "redirectUri": "http://evil.example/cb"})[0], 400)
        status, a = self.call("POST", "/api/auth/discord", {"code": "c1", "redirectUri": "http://127.0.0.1:47613/callback"})
        self.assertEqual(status, 200, a)
        self.assertEqual(a["user"]["account"], "kevin")
        _, b = self.call("POST", "/api/auth/discord", {"code": "c2"})
        status, me = self.call("GET", "/api/me", token=a["token"])
        self.assertEqual(status, 200)
        self.assertEqual(me["user"]["username"], "kev___1")
        self.assertEqual(me["games"]["fifa21"]["coins"], 1000)
        self.assertEqual(self.call("POST", "/api/friends", {"username": "beta"}, a["token"])[1]["state"], "pending")
        self.assertEqual(self.call("POST", "/api/friends/201/accept", {}, b["token"])[0], 200)
        friends = self.call("GET", "/api/friends", token=a["token"])[1]["friends"]
        self.assertEqual(friends[0]["state"], "accepted")
        self.assertTrue(friends[0]["avatar"].endswith("abc.png?size=128"))
        self.assertEqual(self.call("GET", "/api/play/fifa21", token=a["token"])[1]["friends"], [b["user"]["account"]])
        self.assertEqual(len(self.call("GET", "/api/matches", token=a["token"])[1]["matches"]), 1)
        self.assertEqual(self.call("POST", "/api/presence", {"state": "in_game", "game": "fifa21"}, a["token"])[0], 200)

        # Admin: token required; create, open, approve, draw over the API.
        self.assertEqual(self.call("GET", "/admin/status", admin=True, admin_token="wrong")[0], 401)
        self.assertFalse(self.call("GET", "/admin/status", admin=True)[1]["discord"]["clientSecret"] is None)
        status, t = self.call("POST", "/admin/tournaments", {"name": "Friday Cup", "game": "fifa21", "format": "knockout1",
                                                             "rules": "Classic, 6-minute halves", "starts_at": T0 + 7200}, admin=True)
        self.assertEqual(status, 200, t)
        self.assertEqual(self.call("GET", "/api/tournaments", token=a["token"])[1]["tournaments"], [])     # not published
        self.call("POST", f"/admin/tournaments/{t['id']}/status", {"status": "registration"}, admin=True)
        status, view = self.call("POST", f"/api/tournaments/{t['id']}/apply", {"teamName": "Alpha FC"}, a["token"])
        self.assertEqual(view["myApplication"]["status"], "pending")
        self.call("POST", f"/api/tournaments/{t['id']}/apply", {}, b["token"])
        apps = self.call("GET", f"/admin/tournaments/{t['id']}", admin=True)[1]["applications"]
        for app in apps:
            self.assertEqual(self.call("POST", f"/admin/applications/{app['id']}", {"status": "approved"}, admin=True)[0], 200)
        status, drawn = self.call("POST", f"/admin/tournaments/{t['id']}/draw", {}, admin=True)
        self.assertEqual(drawn["status"], "running")
        fixtures = self.call("GET", "/api/fixtures", token=a["token"])[1]["fixtures"]
        self.assertEqual(len(fixtures), 1)
        self.assertEqual(fixtures[0]["opponent"]["username"], "beta")
        self.clock.t = T0 + 7200 - 60
        plan = self.call("GET", "/api/play/fifa21", token=a["token"])[1]
        self.assertEqual(plan["playWith"], b["user"]["account"])
        self.assertEqual(plan["fixture"]["houseRule"], "CLASSIC")
        self.assertEqual(self.call("POST", f"/api/fixtures/{fixtures[0]['id']}/checkin", {}, a["token"])[0], 200)
        notes = self.call("GET", "/api/notifications", token=b["token"])[1]["notifications"]
        self.assertTrue(any(n["kind"] == "match" and n["sound"] for n in notes))
        status, done = self.call("POST", f"/admin/fixtures/{fixtures[0]['id']}/result", {"homeGoals": 3, "awayGoals": 1}, admin=True)
        self.assertEqual(done["status"], "finished")
        self.assertEqual(self.call("POST", "/api/notifications/read", {"upto": notes[0]["id"]}, b["token"])[0], 200)
        self.assertTrue(self.call("GET", "/admin/audit", admin=True)[1]["audit"])
        self.assertEqual(self.call("POST", "/api/auth/signout", {}, a["token"])[0], 200)
        self.assertEqual(self.call("GET", "/api/me", token=a["token"])[0], 401)


if __name__ == "__main__":
    unittest.main()
