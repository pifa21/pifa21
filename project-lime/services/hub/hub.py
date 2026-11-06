"""Anti Grind hub (owner, 2026-11-06): the VPS service behind the launcher's Discord sign-in, dashboard, friends, direct-match
overview, tournaments, scheduling and match notifications. Python 3 standard library only.

    python3 hub.py serve      the service (systemd ar-downloads): public HTTP on PUBLIC_BIND:80 and the admin API on 127.0.0.1:18470
    python3 hub.py admin METHOD PATH [JSON]     one admin request (Anti Revival Tools runs this over SSH with sudo)

Public port (same port and access-log format as the old download server: Launcher activity reads these log lines):
    /launcher/*                        the launcher downloads, unchanged
    /api/...                           the launcher (Authorization: Bearer <session token from /api/auth/discord>)
Admin port 127.0.0.1:18470 (X-Admin-Token from hub.env): /admin/...
A scheduler thread sends match reminders, decides 30-minute forfeits and reads tournament results from the game databases.

Environment (/etc/antirevival/hub.env, root:antirevival 640): DISCORD_CLIENT_ID, DISCORD_CLIENT_SECRET, DISCORD_REDIRECT_URI,
DISCORD_BOT_TOKEN, DISCORD_GUILD_ID, DISCORD_INVITE, HUB_ADMIN_TOKEN, HUB_DB, HUB_DOWNLOADS, PUBLIC_BIND.
"""
import hmac
import json
import os
import re
import sys
import threading
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
from http import HTTPStatus
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer, BaseHTTPRequestHandler

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import discord as discord_api   # noqa: E402
import games as games_api       # noqa: E402
import store as store_module  # noqa: E402
from store import HubError, Store  # noqa: E402

MAX_BODY = 64 * 1024
DEFAULT_HOUSE_RULES = ["CLASSIC", "MYSTERY_BALL", "KING_OF_THE_HILL", "SWAPS", "SURVIVAL", "HEADERS_AND_VOLLEYS",
                       "LONG_RANGE", "NO_RULES", "FIRST_TO"]


def iso(epoch):
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(epoch)) if epoch else None


class Hub:
    """Everything the two HTTP servers and the scheduler share."""

    def __init__(self, store, discord, games, clock=time.time):
        self.store, self.discord, self.games, self.clock = store, discord, games, clock

    # ---- views
    def user_view(self, u):
        return {"discordId": u["discord_id"], "username": u["username"], "globalName": u["global_name"],
                "avatar": discord_api.avatar_url(u), "account": u["account"]}

    def team_view(self, app):
        if not app:
            return None
        return {"id": app["id"], "teamName": app["team_name"], "username": app["username"], "account": app["account"],
                "discordId": app["discord_id"], "avatar": discord_api.avatar_url(app), "eliminated": bool(app["eliminated"]),
                "group": app["group_name"]}

    def fixture_view(self, f, teams, me=None):
        home, away = teams.get(f["home"]), teams.get(f["away"])
        window = f.get("window") or self.store.tournament(f["tournament_id"])["match_window_minutes"]
        out = {"id": f["id"], "tournamentId": f["tournament_id"], "stage": f["stage"], "round": f["round"], "slot": f["slot"],
               "leg": f["leg"], "group": f["group_name"], "label": f["label"], "status": f["status"],
               "scheduledAt": f["scheduled_at"], "scheduledAtIso": iso(f["scheduled_at"]),
               "deadline": f["scheduled_at"] + window * 60 if f["scheduled_at"] else None,
               "home": self.team_view(home), "away": self.team_view(away), "homeGoals": f["home_goals"], "awayGoals": f["away_goals"],
               "winner": f["winner"], "decidedBy": f["decided_by"], "note": f["note"], "revision": f["revision"],
               "checkedIn": {"home": f["checkin_home"] is not None, "away": f["checkin_away"] is not None}}
        if me:
            side = "home" if home and home["discord_id"] == me else "away" if away and away["discord_id"] == me else None
            out["mySide"] = side
            opp = away if side == "home" else home if side == "away" else None
            out["opponent"] = self.team_view(opp)
            out["proposals"] = [{"id": p["id"], "at": p["at"], "mine": p["proposer"] == me, "status": p["status"]}
                                for p in self.store.proposals(f["id"]) if p["status"] == "pending"]
        return out

    def tournament_view(self, t, me=None, admin=False):
        apps = self.store.applications(t["id"])
        teams = {a["id"]: a for a in apps}
        approved = [a for a in apps if a["status"] == "approved"]
        out = {"id": t["id"], "name": t["name"], "game": t["game"], "kind": t["kind"], "houseRule": t["house_rule"],
               "format": t["format"], "legs": t["legs"], "groupCount": t["group_count"], "advance": t["advance"],
               "maxTeams": t["max_teams"], "rules": t["rules"], "prize": t["prize"], "status": t["status"],
               "published": bool(t["published"]), "registrationClosesAt": t["registration_closes_at"],
               "startsAt": t["starts_at"], "roundDays": t["round_days"], "matchWindowMinutes": t["match_window_minutes"],
               "winner": self.team_view(teams.get(t["winner"])), "teamCount": len(approved),
               "teams": [self.team_view(a) for a in approved]}
        if me:
            mine = next((a for a in apps if a["discord_id"] == me), None)
            out["myApplication"] = {"id": mine["id"], "status": mine["status"], "teamName": mine["team_name"],
                                    "note": mine["note"], "eliminated": bool(mine["eliminated"])} if mine else None
        if admin:
            out["applications"] = [{**self.team_view(a), "status": a["status"], "note": a["note"], "createdAt": a["created_at"]}
                                   for a in apps]
        if t["status"] in ("running", "finished") or admin:
            out["fixtures"] = [self.fixture_view(f, teams, me) for f in self.store.fixtures(t["id"])]
            out["standings"] = {name: [{**row, "team": self.team_view(teams.get(row["team"]))} for row in rows]
                                for name, rows in self.store.standings(t["id"]).items()}
        return out

    def dashboard(self, u):
        me = u["discord_id"]
        presence = self.store.presence(me)
        games = self.games.profile(u["account"]) if u["account"] else {}
        in_match = any(isinstance(g, dict) and g.get("inMatch") for g in games.values() if g)
        fixtures = self.store.my_fixtures(me)
        next_match = None
        if fixtures:
            f = fixtures[0]
            next_match = self.fixture_view(f, {a["id"]: a for a in self.store.applications(f["tournament_id"])}, me)
            next_match["tournament"] = f["tournament"]
            next_match["game"] = f["game"]
        friends = self.store.friends(me)
        return {"user": self.user_view(u), "presence": presence, "inMatch": in_match, "games": games,
                "nextMatch": next_match, "openMatches": len(fixtures),
                "friends": {"online": sum(1 for f in friends if f["state"] == "accepted" and f["presence"]["state"] != "offline"),
                            "total": sum(1 for f in friends if f["state"] == "accepted"),
                            "requests": sum(1 for f in friends if f["state"] == "incoming")},
                "unread": len([n for n in self.store.notifications(me, 0, 100) if not n["readAt"]]),
                "discord": {"invite": self.discord.invite or self.store.setting("discord_invite")},
                "serverTime": int(self.clock())}

    def play_plan(self, u, game):
        """What the launcher passes to a game server at sign-in: the account, its friends' accounts, and the opponent of a
        tournament match that is open now (the server then pairs Online Friendlies only with that opponent)."""
        me = u["discord_id"]
        plan = {"account": u["account"], "friends": self.store.friend_accounts(me), "playWith": None, "fixture": None}
        t = self.clock()
        for f in self.store.my_fixtures(me):
            if f["game"] != game or not f["scheduled_at"] or f["status"] not in ("scheduled", "live"):
                continue
            if f["scheduled_at"] - 15 * 60 <= t <= f["scheduled_at"] + f["window"] * 60 + (3 * 3600 if f["status"] == "live" else 0):
                view = self.fixture_view(f, {a["id"]: a for a in self.store.applications(f["tournament_id"])}, me)
                if view["opponent"] and view["opponent"]["account"]:
                    plan["playWith"] = view["opponent"]["account"]
                    plan["fixture"] = {"id": f["id"], "label": f["label"], "tournament": f["tournament"],
                                       "houseRule": f["house_rule"] or ("CLASSIC" if f["kind"] == "friendly_competition" else None),
                                       "deadline": view["deadline"]}
                    break
        return plan

    # ---- scheduler
    def scheduler_pass(self):
        """Results from the game databases first (so a played match is never forfeited), then reminders and forfeits."""
        t = int(self.clock())
        for f in self.store.rows("SELECT f.*, t.game FROM fixtures f JOIN tournaments t ON t.id = f.tournament_id "
                                 "WHERE t.status IN ('running', 'finished') AND f.scheduled_at IS NOT NULL AND f.scheduled_at - 900 <= ? "
                                 "AND (f.status IN ('scheduled', 'live', 'review') OR (f.status = 'forfeit' AND f.decided_by = 'forfeit' "
                                 "AND f.updated_at > ?)) AND f.admin_locked = 0", t, t - 6 * 3600):
            home, away = self._accounts(f)
            if not (home and away):
                continue
            try:
                found = self.games.result_between(f["game"], home, away, f["scheduled_at"] - 15 * 60)
            except Exception as error:
                log(f"result lookup failed for fixture {f['id']}: {error}")
                continue
            if found:
                hg, ag, ref = found
                if self.store.record_result(f["id"], hg, ag, "game server", source="game", match_ref=ref):
                    log(f"fixture {f['id']}: result {hg}-{ag} from {ref}")
        forfeits = self.store.due_work(playing=self._playing)
        for fid in forfeits:
            log(f"fixture {fid}: forfeit decided")
        self._discord_dms()

    def _accounts(self, f):
        out = []
        for app in (f["home"], f["away"]):
            r = self.store.row("SELECT u.account FROM applications a JOIN users u ON u.discord_id = a.discord_id WHERE a.id = ?", app) if app else None
            out.append(r["account"] if r else None)
        return out

    def _playing(self, f):
        home, away = self._accounts(f)
        game = self.store.tournament(f["tournament_id"])["game"]
        try:
            return bool(home and away and (self.games.profile(home).get(game) or {}).get("inMatch")
                        and (self.games.profile(away).get(game) or {}).get("inMatch"))
        except Exception:
            return False

    def _discord_dms(self):
        """Match notifications with sound also go to the player's Discord DMs when the bot is configured (once each)."""
        if not self.discord.status()["botToken"]:
            return
        for n in self.store.rows("SELECT n.* FROM notifications n WHERE n.sound = 1 AND n.created_at > ? AND NOT EXISTS "
                                 "(SELECT 1 FROM settings s WHERE s.key = 'dm:' || n.id) ORDER BY n.id LIMIT 20", int(self.clock()) - 3600):
            self.store.set_setting(f"dm:{n['id']}", True)
            text = re.sub(r"\{time:(\d+)\}", lambda m: f"<t:{m.group(1)}:F>", n["body"])
            self.discord.dm(n["discord_id"], f"**{n['title']}**\n{text}")


def log(text):
    print(time.strftime("%Y-%m-%d %H:%M:%S ") + text, file=sys.stderr, flush=True)


# ---- HTTP plumbing
class Router:
    def __init__(self):
        self.routes = []

    def add(self, method, pattern, fn):
        self.routes.append((method, re.compile("^" + pattern + "$"), fn))

    def find(self, method, path):
        allowed = False
        for m, rx, fn in self.routes:
            match = rx.match(path)
            if match:
                if m == method:
                    return fn, match.groups()
                allowed = True
        return (None, "method") if allowed else (None, None)


def build_public(hub):
    r = Router()
    s = hub.store

    def need(ctx):
        if not ctx["user"]:
            raise HubError("Sign in with Discord first.", 401)
        return ctx["user"]

    def body_int(body, key):
        try:
            return int(body[key])
        except (KeyError, TypeError, ValueError):
            raise HubError(f"'{key}' must be a number.") from None

    r.add("GET", "/api/health", lambda ctx: {"ok": True, "time": int(hub.clock()), "online": s.row(
        "SELECT count(*) AS n FROM presence WHERE updated_at > ? AND state <> 'offline'", int(hub.clock()) - 120)["n"]})
    r.add("GET", "/api/auth/config", lambda ctx: hub.discord.public_config())

    def auth(ctx):
        body = ctx["body"]
        code = str(body.get("code") or "")
        if not code or len(code) > 200:
            raise HubError("Missing Discord sign-in code.")
        redirect = str(body.get("redirectUri") or hub.discord.redirect_uri)
        if not re.fullmatch(r"http://127\.0\.0\.1:\d{2,5}/callback", redirect):
            raise HubError("Bad redirect address.")
        try:
            token = hub.discord.exchange(code, redirect, body.get("codeVerifier"))
            profile = hub.discord.me(token["access_token"])
        except discord_api.DiscordError as error:
            raise HubError(str(error), 502) from None
        known = hub.games.known_accounts()
        session, user = s.sign_in(profile, known, str(body.get("device") or ""))
        joined = hub.discord.join_guild(profile["id"], token["access_token"])
        log(f"sign-in discord={profile['id']} account={user['account']} joinedServer={joined}")
        return {"token": session, "user": hub.user_view(user), "joinedServer": joined}

    r.add("POST", "/api/auth/discord", auth)
    r.add("POST", "/api/auth/signout", lambda ctx: (s.sign_out(ctx["token"]), {"ok": True})[1])
    r.add("GET", "/api/me", lambda ctx: hub.dashboard(need(ctx)))
    r.add("GET", "/api/play/(fifa20|fifa21)", lambda ctx, game: hub.play_plan(need(ctx), game))

    def presence(ctx):
        u = need(ctx)
        b = ctx["body"]
        state = str(b.get("state") or "launcher")
        if state not in ("launcher", "in_game", "in_match", "offline"):
            raise HubError("state is launcher, in_game, in_match or offline.")
        game = b.get("game") if b.get("game") in ("fifa20", "fifa21") else None
        s.set_presence(u["discord_id"], game, state, str(b.get("detail") or ""), b.get("fixtureId"))
        return {"ok": True}

    r.add("POST", "/api/presence", presence)

    # friends
    def friends(ctx):
        u = need(ctx)
        out = []
        for f in s.friends(u["discord_id"]):
            f["avatar"] = discord_api.avatar_url({"discord_id": f["discordId"], "avatar": f["avatar"]})
            if f["state"] == "accepted" and f["account"]:
                f["games"] = hub.games.profile(f["account"])
            out.append(f)
        return {"friends": out}

    r.add("GET", "/api/friends", friends)
    r.add("POST", "/api/friends", lambda ctx: {"state": s.friend_request(need(ctx)["discord_id"], str(ctx["body"].get("username") or ""))})
    r.add("POST", r"/api/friends/(\d+)/accept", lambda ctx, other: (s.friend_answer(need(ctx)["discord_id"], other, True), {"ok": True})[1])
    r.add("DELETE", r"/api/friends/(\d+)", lambda ctx, other: (s.friend_answer(need(ctx)["discord_id"], other, False), {"ok": True})[1])

    # direct matches
    r.add("GET", "/api/matches", lambda ctx: {"matches": hub.games.direct_matches(need(ctx)["account"]) if need(ctx)["account"] else []})

    # tournaments
    def tournaments(ctx):
        u = need(ctx)
        return {"tournaments": [hub.tournament_view(t, u["discord_id"]) for t in s.tournaments()]}

    def tournament(ctx, tid):
        u = need(ctx)
        t = s.tournament(tid)
        if not t["published"]:
            raise HubError("No such tournament.", 404)
        return hub.tournament_view(t, u["discord_id"])

    r.add("GET", "/api/tournaments", tournaments)
    r.add("GET", r"/api/tournaments/(\d+)", tournament)
    r.add("POST", r"/api/tournaments/(\d+)/apply",
          lambda ctx, tid: (s.apply(int(tid), need(ctx)["discord_id"], str(ctx["body"].get("teamName") or "")), tournament(ctx, tid))[1])
    r.add("POST", r"/api/tournaments/(\d+)/withdraw",
          lambda ctx, tid: (s.withdraw(int(tid), need(ctx)["discord_id"]), tournament(ctx, tid))[1])

    def my_fixtures(ctx):
        u = need(ctx)
        out = []
        for f in s.my_fixtures(u["discord_id"]):
            view = hub.fixture_view(f, {a["id"]: a for a in s.applications(f["tournament_id"])}, u["discord_id"])
            view.update(tournament=f["tournament"], game=f["game"], kind=f["kind"], houseRule=f["house_rule"])
            out.append(view)
        return {"fixtures": out, "serverTime": int(hub.clock())}

    r.add("GET", "/api/fixtures", my_fixtures)
    r.add("POST", r"/api/fixtures/(\d+)/checkin", lambda ctx, fid: (s.checkin(int(fid), need(ctx)["discord_id"]), {"ok": True})[1])
    r.add("POST", r"/api/fixtures/(\d+)/propose",
          lambda ctx, fid: {"id": s.propose(int(fid), need(ctx)["discord_id"], body_int(ctx["body"], "at"))})
    r.add("POST", r"/api/proposals/(\d+)/accept", lambda ctx, pid: (s.answer_proposal(int(pid), need(ctx)["discord_id"], True), {"ok": True})[1])
    r.add("POST", r"/api/proposals/(\d+)/decline", lambda ctx, pid: (s.answer_proposal(int(pid), need(ctx)["discord_id"], False), {"ok": True})[1])

    # notifications
    def notifications(ctx):
        u = need(ctx)
        after = int((ctx["query"].get("after") or ["0"])[0] or 0)
        return {"notifications": s.notifications(u["discord_id"], after), "serverTime": int(hub.clock())}

    r.add("GET", "/api/notifications", notifications)
    r.add("POST", "/api/notifications/read", lambda ctx: (s.mark_read(need(ctx)["discord_id"], body_int(ctx["body"], "upto")), {"ok": True})[1])
    return r


def build_admin(hub):
    r = Router()
    s = hub.store
    actor = lambda ctx: str(ctx["headers"].get("X-Admin-Actor") or "admin")[:40]

    def status(ctx):
        counts = {k: s.row(f"SELECT count(*) AS n FROM {k}")["n"] for k in ("users", "tournaments", "fixtures", "notifications")}
        return {"discord": hub.discord.status(), "counts": counts, "accountLinks": s.account_links(), "time": int(hub.clock()),
                "houseRules": s.setting("house_rules", DEFAULT_HOUSE_RULES), "invite": s.setting("discord_invite")}

    r.add("GET", "/admin/status", status)

    def settings(ctx):
        b = ctx["body"]
        if "invite" in b:
            invite = str(b["invite"] or "")
            if invite and not re.fullmatch(r"https://(discord\.gg|discord\.com/invite)/[A-Za-z0-9-]{2,40}", invite):
                raise HubError("The invite is a https://discord.gg/... link.")
            s.set_setting("discord_invite", invite or None)
        if "accountLinks" in b:
            links = {str(k).lower(): str(v) for k, v in (b["accountLinks"] or {}).items()}
            if not all(1 < len(k) <= 32 and store_module.ACCOUNT.fullmatch(v) for k, v in links.items()):
                raise HubError("accountLinks maps Discord usernames to account names (3-16 letters, digits, . _ -).")
            s.set_setting("account_links", links)
        if "houseRules" in b:
            s.set_setting("house_rules", [str(x)[:40] for x in b["houseRules"]][:30])
        s.audit(actor(ctx), "settings", **{k: v for k, v in b.items() if k in ("invite", "houseRules", "accountLinks")})
        return status(ctx)

    r.add("POST", "/admin/settings", settings)

    def users(ctx):
        rows = s.rows("SELECT u.*, (SELECT max(created_at) FROM sessions x WHERE x.discord_id = u.discord_id) AS last_session "
                      "FROM users u ORDER BY u.last_seen DESC")
        return {"users": [{**hub.user_view(u), "blocked": bool(u["blocked"]), "createdAt": u["created_at"],
                           "lastSeen": u["last_seen"]} for u in rows]}

    r.add("GET", "/admin/users", users)
    r.add("POST", r"/admin/users/(\d+)/link", lambda ctx, d: (s.link_account(d, str(ctx["body"].get("account") or ""), actor(ctx)), users(ctx))[1])
    r.add("POST", r"/admin/users/(\d+)/block", lambda ctx, d: (s.set_blocked(d, bool(ctx["body"].get("blocked")), actor(ctx)), users(ctx))[1])

    r.add("GET", "/admin/tournaments", lambda ctx: {"tournaments": [hub.tournament_view(t, admin=True) for t in s.tournaments(True)]})
    r.add("GET", r"/admin/tournaments/(\d+)", lambda ctx, tid: hub.tournament_view(s.tournament(tid), admin=True))
    r.add("POST", "/admin/tournaments", lambda ctx: hub.tournament_view(s.tournament(s.create_tournament(ctx["body"], actor(ctx))), admin=True))
    r.add("PATCH", r"/admin/tournaments/(\d+)",
          lambda ctx, tid: (s.update_tournament(int(tid), ctx["body"], actor(ctx)), hub.tournament_view(s.tournament(tid), admin=True))[1])
    r.add("POST", r"/admin/tournaments/(\d+)/status",
          lambda ctx, tid: (s.set_status(int(tid), str(ctx["body"].get("status")), actor(ctx)), hub.tournament_view(s.tournament(tid), admin=True))[1])
    r.add("POST", r"/admin/tournaments/(\d+)/publish",
          lambda ctx, tid: (s.publish(int(tid), bool(ctx["body"].get("published")), actor(ctx)), hub.tournament_view(s.tournament(tid), admin=True))[1])
    r.add("POST", r"/admin/tournaments/(\d+)/draw",
          lambda ctx, tid: (s.draw(int(tid), actor(ctx)), hub.tournament_view(s.tournament(tid), admin=True))[1])
    r.add("POST", r"/admin/tournaments/(\d+)/winner",
          lambda ctx, tid: (s.set_winner(int(tid), ctx["body"].get("team"), actor(ctx)), hub.tournament_view(s.tournament(tid), admin=True))[1])

    def app_tid(app_id):
        a = s.row("SELECT tournament_id FROM applications WHERE id = ?", int(app_id))
        if not a:
            raise HubError("No such application.", 404)
        return a["tournament_id"]

    r.add("POST", r"/admin/applications/(\d+)",
          lambda ctx, aid: (s.decide(int(aid), str(ctx["body"].get("status")), str(ctx["body"].get("note") or ""), actor(ctx)),
                            hub.tournament_view(s.tournament(app_tid(aid)), admin=True))[1])
    r.add("POST", r"/admin/applications/(\d+)/replace",
          lambda ctx, aid: (s.replace_team(int(aid), str(ctx["body"].get("discordId") or ""), actor(ctx)),
                            hub.tournament_view(s.tournament(app_tid(aid)), admin=True))[1])
    r.add("POST", r"/admin/applications/(\d+)/eliminated",
          lambda ctx, aid: (s.set_eliminated(int(aid), bool(ctx["body"].get("eliminated")), actor(ctx)),
                            hub.tournament_view(s.tournament(app_tid(aid)), admin=True))[1])

    def fixture_tid(fid):
        return s.fixture(int(fid))["tournament_id"]

    r.add("POST", r"/admin/fixtures/(\d+)/schedule",
          lambda ctx, fid: (s.schedule(int(fid), int(ctx["body"]["at"]), actor(ctx)), hub.tournament_view(s.tournament(fixture_tid(fid)), admin=True))[1])

    def result(ctx, fid):
        b = ctx["body"]
        s.record_result(int(fid), b.get("homeGoals"), b.get("awayGoals"), actor(ctx), source="admin",
                        winner=int(b["winner"]) if b.get("winner") not in (None, "") else None, expected_revision=b.get("revision"))
        return hub.tournament_view(s.tournament(fixture_tid(fid)), admin=True)

    r.add("POST", r"/admin/fixtures/(\d+)/result", result)

    def fixture_edit(ctx, fid):
        b = ctx["body"]
        team = lambda k: (int(b[k]) if b[k] not in (None, "") else None) if k in b else ...
        s.set_fixture(int(fid), actor(ctx), home=team("home"), away=team("away"), status=b.get("status"), note=b.get("note"),
                      lock=b.get("lock"))
        return hub.tournament_view(s.tournament(fixture_tid(fid)), admin=True)

    r.add("POST", r"/admin/fixtures/(\d+)", fixture_edit)

    def notify_test(ctx):
        d = str(ctx["body"].get("discordId") or "")
        if not s.user(d):
            raise HubError("No such Discord user.", 404)
        s.notify(d, f"test:{int(hub.clock() * 1000)}", "match", "Test notification", "This is how a match notification looks and sounds.",
                 sound=True)
        return {"ok": True}

    r.add("POST", "/admin/notify-test", notify_test)
    r.add("GET", "/admin/audit", lambda ctx: {"audit": s.audit_log(int((ctx["query"].get("limit") or ["200"])[0]))})
    r.add("POST", "/admin/scheduler/run", lambda ctx: (hub.scheduler_pass(), {"ok": True})[1])
    return r


def make_handler(hub, router, downloads=None, admin_token=None):
    base = SimpleHTTPRequestHandler if downloads else BaseHTTPRequestHandler

    class Handler(base):
        server_version = "AntiGrindHub/1.0"
        protocol_version = "HTTP/1.1"

        def __init__(self, *args, **kwargs):
            if downloads:
                kwargs["directory"] = downloads
            super().__init__(*args, **kwargs)

        def _api(self, method):
            url = urllib.parse.urlsplit(self.path)
            fn, groups = router.find(method, url.path)
            if fn is None:
                return self._json(405 if groups == "method" else 404, {"error": "not found" if groups is None else "method not allowed"})
            if admin_token is not None:
                supplied = self.headers.get("X-Admin-Token") or ""
                if not admin_token or not hmac.compare_digest(supplied.encode(), admin_token.encode()):
                    return self._json(401, {"error": "admin token required"})
            length = int(self.headers.get("Content-Length") or 0)
            if length > MAX_BODY:
                return self._json(413, {"error": "request too large"})
            raw = self.rfile.read(length) if length else b""
            try:
                body = json.loads(raw.decode("utf-8")) if raw else {}
                if not isinstance(body, dict):
                    raise ValueError
            except ValueError:
                return self._json(400, {"error": "the body must be a JSON object"})
            auth = self.headers.get("Authorization") or ""
            token = auth[7:].strip() if auth.startswith("Bearer ") else ""
            ctx = {"body": body, "query": urllib.parse.parse_qs(url.query), "headers": self.headers, "token": token,
                   "user": hub.store.session_user(token) if token else None}
            try:
                return self._json(200, fn(ctx, *groups))
            except HubError as error:
                return self._json(error.status, {"error": str(error)})
            except Exception:
                log("error in " + method + " " + url.path + "\n" + traceback.format_exc())
                return self._json(500, {"error": "the server hit an error; try again"})

        def _json(self, status, value):
            data = json.dumps(value, ensure_ascii=False, default=str).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(data)

        def _is_api(self):
            return self.path.startswith("/api/") or self.path.startswith("/admin/") or admin_token is not None

        def do_GET(self):
            if self._is_api():
                return self._api("GET")
            if downloads and self.path.startswith("/launcher/"):
                return super().do_GET()
            return self._json(404, {"error": "not found"})

        def do_HEAD(self):
            if downloads and self.path.startswith("/launcher/"):
                return super().do_HEAD()
            return self._json(404, {"error": "not found"})

        def do_POST(self):
            return self._api("POST") if self._is_api() else self._json(404, {"error": "not found"})

        def do_PATCH(self):
            return self._api("PATCH") if self._is_api() else self._json(404, {"error": "not found"})

        def do_DELETE(self):
            return self._api("DELETE") if self._is_api() else self._json(404, {"error": "not found"})

        def log_message(self, fmt, *args):
            # The old download server's line format: Launcher activity (antirevival-accounts launches) parses it. No
            # query strings or tokens are logged for API calls.
            if not self.path.startswith(("/api/", "/admin/")):
                return super().log_message(fmt, *args)
            path = self.path.split("?")[0]
            sys.stderr.write('%s - - [%s] "%s %s" %s\n' % (self.address_string(), self.log_date_time_string(),
                                                            self.command, path, args[1] if len(args) > 1 else "-"))

    return Handler


def serve():
    env = os.environ
    store = Store(env.get("HUB_DB", "/var/lib/antigrind-hub/hub.sqlite3"))
    hub = Hub(store, discord_api.Discord.from_env(env), games_api.Games.from_env_files())
    public_bind = env.get("PUBLIC_BIND", "0.0.0.0")
    public = ThreadingHTTPServer((public_bind, int(env.get("PUBLIC_PORT", "80"))),
                                 make_handler(hub, build_public(hub), downloads=env.get("HUB_DOWNLOADS", "/opt/antirevival/downloads")))
    admin = ThreadingHTTPServer(("127.0.0.1", int(env.get("ADMIN_PORT", "18470"))),
                                make_handler(hub, build_admin(hub), admin_token=env.get("HUB_ADMIN_TOKEN", "")))
    public.daemon_threads = admin.daemon_threads = True
    threading.Thread(target=admin.serve_forever, daemon=True).start()

    def scheduler():
        while True:
            try:
                hub.scheduler_pass()
            except Exception:
                log("scheduler error\n" + traceback.format_exc())
            time.sleep(15)

    threading.Thread(target=scheduler, daemon=True).start()
    log(f"Anti Grind hub on {public_bind}:{public.server_address[1]} (admin 127.0.0.1:{admin.server_address[1]}); "
        f"Discord sign-in {'ready' if hub.discord.configured else 'NOT configured (client secret missing)'}")
    public.serve_forever()


def admin_call(argv):
    """antigrind-hub admin METHOD PATH [JSON]: one admin request with the token from the environment (sudo)."""
    method, path = argv[0].upper(), argv[1]
    body = argv[2].encode("utf-8") if len(argv) > 2 else (sys.stdin.read().encode("utf-8") if not sys.stdin.isatty() and method != "GET" else None)
    request = urllib.request.Request(f"http://127.0.0.1:{os.environ.get('ADMIN_PORT', '18470')}{path}", data=body or None, method=method,
                                     headers={"X-Admin-Token": os.environ.get("HUB_ADMIN_TOKEN", ""), "Content-Type": "application/json",
                                              "X-Admin-Actor": os.environ.get("HUB_ACTOR", "kevin (Tools)")})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            print(response.read().decode("utf-8"))
    except urllib.error.HTTPError as error:
        print(error.read().decode("utf-8"))
        return 1
    return 0


if __name__ == "__main__":
    command = sys.argv[1] if len(sys.argv) > 1 else "serve"
    if command == "serve":
        serve()
    elif command == "admin":
        sys.exit(admin_call(sys.argv[2:]))
    else:
        sys.exit(__doc__)
