"""Anti Grind hub storage (owner, 2026-11-06): Discord users and sessions, friends, tournaments, applications, fixtures,
schedule proposals, notifications and the admin audit log, in one SQLite database (WAL).

Times are UTC epoch seconds everywhere; the launcher shows them in the player's own time zone. Every write runs in one
``BEGIN IMMEDIATE`` transaction, so the scheduler, the launcher API and the admin API never interleave half a change
(SQLite allows one writer; the others wait up to 10 s).
"""
import hashlib
import json
import re
import secrets
import sqlite3
import threading
import time
from contextlib import contextmanager

import bracket

SCHEMA = """
CREATE TABLE IF NOT EXISTS users (
    discord_id TEXT PRIMARY KEY, username TEXT NOT NULL, global_name TEXT, avatar TEXT,
    account TEXT UNIQUE COLLATE NOCASE, created_at INTEGER NOT NULL, last_seen INTEGER, blocked INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS sessions (
    token_hash TEXT PRIMARY KEY, discord_id TEXT NOT NULL REFERENCES users(discord_id), created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL, device TEXT);
CREATE TABLE IF NOT EXISTS friends (
    requester TEXT NOT NULL, addressee TEXT NOT NULL, status TEXT NOT NULL, created_at INTEGER NOT NULL,
    PRIMARY KEY (requester, addressee));
CREATE TABLE IF NOT EXISTS presence (
    discord_id TEXT PRIMARY KEY, game TEXT, state TEXT, detail TEXT, fixture_id INTEGER, updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS tournaments (
    id INTEGER PRIMARY KEY, name TEXT NOT NULL, game TEXT NOT NULL, kind TEXT NOT NULL, house_rule TEXT,
    format TEXT NOT NULL, legs INTEGER NOT NULL DEFAULT 1, group_count INTEGER NOT NULL DEFAULT 2,
    advance INTEGER NOT NULL DEFAULT 2, max_teams INTEGER NOT NULL DEFAULT 16, rules TEXT NOT NULL DEFAULT '',
    prize TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'draft', published INTEGER NOT NULL DEFAULT 0,
    registration_closes_at INTEGER, starts_at INTEGER, round_days INTEGER NOT NULL DEFAULT 2,
    match_window_minutes INTEGER NOT NULL DEFAULT 30, winner INTEGER, created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS applications (
    id INTEGER PRIMARY KEY, tournament_id INTEGER NOT NULL REFERENCES tournaments(id), discord_id TEXT NOT NULL,
    team_name TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending', note TEXT NOT NULL DEFAULT '',
    created_at INTEGER NOT NULL, decided_at INTEGER, eliminated INTEGER NOT NULL DEFAULT 0, group_name TEXT,
    UNIQUE (tournament_id, discord_id));
CREATE TABLE IF NOT EXISTS fixtures (
    id INTEGER PRIMARY KEY, tournament_id INTEGER NOT NULL REFERENCES tournaments(id), stage TEXT NOT NULL,
    round INTEGER NOT NULL, slot INTEGER NOT NULL, leg INTEGER NOT NULL DEFAULT 1, group_name TEXT, label TEXT NOT NULL,
    home INTEGER, away INTEGER, scheduled_at INTEGER, status TEXT NOT NULL DEFAULT 'pending',
    home_goals INTEGER, away_goals INTEGER, winner INTEGER, decided_by TEXT, admin_locked INTEGER NOT NULL DEFAULT 0,
    checkin_home INTEGER, checkin_away INTEGER, match_ref TEXT, note TEXT NOT NULL DEFAULT '',
    updated_at INTEGER NOT NULL, revision INTEGER NOT NULL DEFAULT 0);
CREATE INDEX IF NOT EXISTS fixtures_t ON fixtures (tournament_id, stage, round, slot, leg);
CREATE INDEX IF NOT EXISTS fixtures_due ON fixtures (status, scheduled_at);
CREATE TABLE IF NOT EXISTS proposals (
    id INTEGER PRIMARY KEY, fixture_id INTEGER NOT NULL REFERENCES fixtures(id), proposer TEXT NOT NULL,
    at INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'pending', created_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS notifications (
    id INTEGER PRIMARY KEY, discord_id TEXT NOT NULL, key TEXT NOT NULL, kind TEXT NOT NULL, title TEXT NOT NULL,
    body TEXT NOT NULL, fixture_id INTEGER, sound INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL,
    read_at INTEGER, UNIQUE (discord_id, key));
CREATE TABLE IF NOT EXISTS audit (
    id INTEGER PRIMARY KEY, at INTEGER NOT NULL, actor TEXT NOT NULL, action TEXT NOT NULL, detail TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
"""

FORMATS = ("knockout1", "knockout2", "groups_knockout", "league")
KINDS = ("friendly_competition", "online_friendlies")
GAMES = ("fifa20", "fifa21")
SESSION_DAYS = 30
LIVE_GRACE = 3 * 3600             # a match still being played at the deadline gets this long for its result
CHECKIN_EARLY = 15 * 60           # a player can check in from 15 minutes before the scheduled time
ACCOUNT = re.compile(r"[A-Za-z0-9_.-]{3,16}")
# The owner's existing accounts and their Discord usernames (2026-11-06). Every other account was removed.
DEFAULT_ACCOUNT_LINKS = {"kev___1": "kevin", "yellowbelly98": "Cesar", "kxyn.": "kxyn", "dz.p": "Lime", "rageed_goat": "Rageed"}


DECIDED = ("played", "forfeit", "bye", "void")


def tie_state(legs):
    """(decided, winner) of a knockout tie from its legs. A bye or walkover is decided for its team; a void or double
    forfeit is decided for nobody; a level score needs the administrator's winner (penalties, a ruling)."""
    if any(f["status"] not in DECIDED for f in legs):
        return False, None
    byes = [f for f in legs if f["status"] == "bye"]
    if byes:
        return True, byes[0]["winner"]
    if all(f["status"] == "void" or (f["status"] == "forfeit" and f["winner"] is None) for f in legs):
        return True, None
    if len(legs) == 1:
        return legs[0]["winner"] is not None, legs[0]["winner"]
    scored = [f for f in legs if f["home_goals"] is not None]
    if len(scored) < len(legs):           # one leg a double forfeit or void: the other leg decides
        winners = [f["winner"] for f in scored if f["winner"] is not None]
        return True, winners[-1] if winners else None
    aggregate = bracket.tie_winner(scored)
    if aggregate is not None:
        return True, aggregate
    last = max(legs, key=lambda f: f["leg"])
    return last["winner"] is not None, last["winner"]


class HubError(Exception):
    """A request the hub refuses; the message is shown to the player or the administrator."""

    def __init__(self, message, status=400):
        super().__init__(message)
        self.status = status


def now():
    return int(time.time())


def token_hash(token):
    return hashlib.sha256(token.encode("utf-8")).hexdigest()


def account_name_for(username, taken):
    """A game account name from a Discord username: the characters the games accept, 3-16 long, unique."""
    base = re.sub(r"[^A-Za-z0-9_.-]", "", username or "")[:16]
    if len(base) < 3:
        base = (base + "player")[:16]
    name, n = base, 1
    while name.lower() in taken:
        n += 1
        suffix = str(n)
        name = base[:16 - len(suffix)] + suffix
    return name


class Store:
    def __init__(self, path, clock=now):
        self.path = path
        self.clock = clock
        self._local = threading.local()
        self._db().executescript(SCHEMA)          # its own transaction (executescript commits first)

    def _db(self):
        db = getattr(self._local, "db", None)
        if db is None:
            db = sqlite3.connect(self.path, timeout=10, isolation_level=None, check_same_thread=False)
            db.row_factory = sqlite3.Row
            db.execute("PRAGMA journal_mode=WAL")
            db.execute("PRAGMA foreign_keys=ON")
            db.execute("PRAGMA busy_timeout=10000")
            self._local.db = db
        return db

    @contextmanager
    def tx(self):
        db = self._db()
        if db.in_transaction:          # nested: part of the caller's transaction
            yield db
            return
        db.execute("BEGIN IMMEDIATE")
        try:
            yield db
            db.execute("COMMIT")
        except BaseException:
            db.execute("ROLLBACK")
            raise

    def rows(self, query, *params):
        return [dict(r) for r in self._db().execute(query, params)]

    def row(self, query, *params):
        r = self._db().execute(query, params).fetchone()
        return dict(r) if r else None

    def audit(self, actor, action, **detail):
        with self.tx() as db:
            db.execute("INSERT INTO audit (at, actor, action, detail) VALUES (?, ?, ?, ?)",
                       (self.clock(), actor, action, json.dumps(detail, ensure_ascii=False, default=str)))

    # ---- settings (non-secret: the Discord server invite, the house-rule choices, ...)
    def setting(self, key, default=None):
        r = self.row("SELECT value FROM settings WHERE key = ?", key)
        return json.loads(r["value"]) if r else default

    def set_setting(self, key, value):
        with self.tx() as db:
            db.execute("INSERT INTO settings (key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                       (key, json.dumps(value)))

    # ---- users and sessions
    def account_links(self):
        """Discord username (lower case) -> the existing game account it owns (the owner's list, 2026-11-06; extended in
        Anti Revival Tools)."""
        links = dict(DEFAULT_ACCOUNT_LINKS)
        links.update({k.lower(): v for k, v in (self.setting("account_links") or {}).items()})
        return links

    def sign_in(self, profile, known_accounts=(), device=None):
        """A Discord profile signs in: the user row is created or refreshed and a new session token returned (only its
        hash is stored). The Discord account is the identity: a Discord username in the account links gets its existing
        game account (at every sign-in, unless another Discord user holds it), anyone else a new account named after
        their Discord username. There is no other way to choose an account."""
        t = self.clock()
        with self.tx() as db:
            user = db.execute("SELECT * FROM users WHERE discord_id = ?", (profile["id"],)).fetchone()
            if user and user["blocked"]:
                raise HubError("This Discord account is blocked from Anti Grind.", 403)
            linked_to = self.account_links().get((profile.get("username") or "").lower())
            if linked_to:
                holder = db.execute("SELECT discord_id FROM users WHERE lower(account) = lower(?)", (linked_to,)).fetchone()
                if holder is None or holder[0] == profile["id"]:
                    if user is not None and (user["account"] or "").lower() != linked_to.lower():
                        db.execute("UPDATE users SET account = ? WHERE discord_id = ?", (linked_to, profile["id"]))
                else:
                    linked_to = None
            if user is None:
                linked = {r[0].lower() for r in db.execute("SELECT account FROM users WHERE account IS NOT NULL")}
                reserved = {a.lower() for a in self.account_links().values()}
                account = linked_to or account_name_for(profile.get("username"), linked | reserved | {a.lower() for a in known_accounts})
                db.execute("INSERT INTO users (discord_id, username, global_name, avatar, account, created_at, last_seen) "
                           "VALUES (?, ?, ?, ?, ?, ?, ?)", (profile["id"], profile["username"], profile.get("global_name"),
                                                            profile.get("avatar"), account, t, t))
            else:
                db.execute("UPDATE users SET username = ?, global_name = ?, avatar = ?, last_seen = ? WHERE discord_id = ?",
                           (profile["username"], profile.get("global_name"), profile.get("avatar"), t, profile["id"]))
            token = secrets.token_urlsafe(32)
            db.execute("INSERT INTO sessions (token_hash, discord_id, created_at, expires_at, device) VALUES (?, ?, ?, ?, ?)",
                       (token_hash(token), profile["id"], t, t + SESSION_DAYS * 86400, (device or "")[:80]))
            db.execute("DELETE FROM sessions WHERE expires_at < ?", (t,))
        return token, self.user(profile["id"])

    def session_user(self, token):
        if not token:
            return None
        t = self.clock()
        r = self.row("SELECT u.* FROM sessions s JOIN users u ON u.discord_id = s.discord_id "
                     "WHERE s.token_hash = ? AND s.expires_at > ? AND u.blocked = 0", token_hash(token), t)
        if r and (r["last_seen"] or 0) < t - 60:
            with self.tx() as db:
                db.execute("UPDATE users SET last_seen = ? WHERE discord_id = ?", (t, r["discord_id"]))
                db.execute("UPDATE sessions SET expires_at = ? WHERE token_hash = ?", (t + SESSION_DAYS * 86400, token_hash(token)))
        return r

    def sign_out(self, token):
        with self.tx() as db:
            db.execute("DELETE FROM sessions WHERE token_hash = ?", (token_hash(token),))

    def user(self, discord_id):
        return self.row("SELECT * FROM users WHERE discord_id = ?", discord_id)

    def user_by_name(self, name):
        name = (name or "").strip().lstrip("@")
        return self.row("SELECT * FROM users WHERE lower(username) = lower(?) OR lower(account) = lower(?) "
                        "ORDER BY lower(username) = lower(?) DESC LIMIT 1", name, name, name)

    def link_account(self, discord_id, account, actor):
        """The owner links a Discord user to an existing game account (its clubs in both games come with it)."""
        if not ACCOUNT.fullmatch(account or ""):
            raise HubError("An account name is 3-16 letters, digits, '.', '_' or '-'.")
        with self.tx() as db:
            if not db.execute("SELECT 1 FROM users WHERE discord_id = ?", (discord_id,)).fetchone():
                raise HubError("No such Discord user.", 404)
            other = db.execute("SELECT discord_id FROM users WHERE lower(account) = lower(?) AND discord_id <> ?",
                               (account, discord_id)).fetchone()
            if other:
                db.execute("UPDATE users SET account = NULL WHERE discord_id = ?", (other[0],))
            db.execute("UPDATE users SET account = ? WHERE discord_id = ?", (account, discord_id))
            self.audit(actor, "link", discord=discord_id, account=account, unlinked=other[0] if other else None)

    def set_blocked(self, discord_id, blocked, actor):
        with self.tx() as db:
            db.execute("UPDATE users SET blocked = ? WHERE discord_id = ?", (1 if blocked else 0, discord_id))
            if blocked:
                db.execute("DELETE FROM sessions WHERE discord_id = ?", (discord_id,))
            self.audit(actor, "block" if blocked else "unblock", discord=discord_id)

    # ---- presence (the launcher reports what its player is doing; the game servers' data adds matches)
    def set_presence(self, discord_id, game, state, detail="", fixture_id=None):
        with self.tx() as db:
            db.execute("INSERT INTO presence (discord_id, game, state, detail, fixture_id, updated_at) VALUES (?, ?, ?, ?, ?, ?) "
                       "ON CONFLICT(discord_id) DO UPDATE SET game = excluded.game, state = excluded.state, "
                       "detail = excluded.detail, fixture_id = excluded.fixture_id, updated_at = excluded.updated_at",
                       (discord_id, game, state, (detail or "")[:120], fixture_id, self.clock()))

    def presence(self, discord_id):
        p = self.row("SELECT * FROM presence WHERE discord_id = ?", discord_id)
        if not p or p["updated_at"] < self.clock() - 120:     # the launcher reports every 30 s while it runs
            return {"state": "offline"}
        return p

    # ---- friends (by Discord username; both sides must agree)
    def friend_request(self, me, name):
        other = self.user_by_name(name)
        if not other:
            raise HubError("Nobody with that Discord username has signed in to Anti Grind yet.", 404)
        if other["discord_id"] == me:
            raise HubError("That is you.")
        with self.tx() as db:
            reverse = db.execute("SELECT status FROM friends WHERE requester = ? AND addressee = ?", (other["discord_id"], me)).fetchone()
            if reverse:                                         # they asked first: this accepts
                db.execute("UPDATE friends SET status = 'accepted' WHERE requester = ? AND addressee = ?", (other["discord_id"], me))
                self.notify(other["discord_id"], f"friend-accepted:{me}", "friend", "Friend request accepted",
                            f"{self.user(me)['username']} accepted your friend request.")
                return "accepted"
            if db.execute("SELECT 1 FROM friends WHERE requester = ? AND addressee = ?", (me, other["discord_id"])).fetchone():
                return "pending"
            db.execute("INSERT INTO friends (requester, addressee, status, created_at) VALUES (?, ?, 'pending', ?)",
                       (me, other["discord_id"], self.clock()))
            self.notify(other["discord_id"], f"friend-request:{me}", "friend", "Friend request",
                        f"{self.user(me)['username']} wants to be your friend.")
            return "pending"

    def friend_answer(self, me, other_id, accept):
        with self.tx() as db:
            if accept:
                n = db.execute("UPDATE friends SET status = 'accepted' WHERE requester = ? AND addressee = ? AND status = 'pending'",
                               (other_id, me)).rowcount
                if n:
                    self.notify(other_id, f"friend-accepted:{me}", "friend", "Friend request accepted",
                                f"{self.user(me)['username']} accepted your friend request.")
            else:
                n = db.execute("DELETE FROM friends WHERE (requester = ? AND addressee = ?) OR (requester = ? AND addressee = ?)",
                               (other_id, me, me, other_id)).rowcount
            if not n:
                raise HubError("No such friend request.", 404)

    def friends(self, me):
        out = []
        for r in self.rows("SELECT f.*, u.discord_id AS other, u.username, u.global_name, u.avatar, u.account "
                           "FROM friends f JOIN users u ON u.discord_id = CASE WHEN f.requester = ? THEN f.addressee ELSE f.requester END "
                           "WHERE f.requester = ? OR f.addressee = ? ORDER BY lower(u.username)", me, me, me):
            state = r["status"] if r["status"] == "accepted" else ("outgoing" if r["requester"] == me else "incoming")
            out.append({"discordId": r["other"], "username": r["username"], "globalName": r["global_name"],
                        "avatar": r["avatar"], "account": r["account"], "state": state,
                        "presence": self.presence(r["other"]) if state == "accepted" else None})
        return out

    def friend_accounts(self, me):
        return [f["account"] for f in self.friends(me) if f["state"] == "accepted" and f["account"]]

    # ---- notifications (de-duplicated by key per player: the same event never notifies twice)
    def notify(self, discord_id, key, kind, title, body, fixture_id=None, sound=False):
        with self.tx() as db:
            db.execute("INSERT OR IGNORE INTO notifications (discord_id, key, kind, title, body, fixture_id, sound, created_at) "
                       "VALUES (?, ?, ?, ?, ?, ?, ?, ?)", (discord_id, key, kind, title, body, fixture_id, 1 if sound else 0, self.clock()))

    def notifications(self, me, after=0, limit=50):
        return self.rows("SELECT id, key, kind, title, body, fixture_id AS fixtureId, sound, created_at AS createdAt, read_at AS readAt "
                         "FROM notifications WHERE discord_id = ? AND id > ? ORDER BY id DESC LIMIT ?", me, int(after), int(limit))

    def mark_read(self, me, upto):
        with self.tx() as db:
            db.execute("UPDATE notifications SET read_at = ? WHERE discord_id = ? AND id <= ? AND read_at IS NULL",
                       (self.clock(), me, int(upto)))

    # ---- tournaments
    def create_tournament(self, spec, actor):
        t = self.clock()
        fields = self._tournament_fields(spec, creating=True)
        with self.tx() as db:
            cur = db.execute(f"INSERT INTO tournaments ({', '.join(fields)}, created_at, updated_at) "
                             f"VALUES ({', '.join('?' * len(fields))}, ?, ?)", (*fields.values(), t, t))
            self.audit(actor, "tournament-create", id=cur.lastrowid, **fields)
            return cur.lastrowid

    def update_tournament(self, tid, spec, actor):
        tour = self.tournament(tid)
        fields = self._tournament_fields(spec, creating=False)
        if tour["status"] not in ("draft", "registration") and set(fields) & {"format", "legs", "group_count", "advance", "game"}:
            raise HubError("The format and game cannot change once the draw is made.")
        if not fields:
            return
        with self.tx() as db:
            db.execute(f"UPDATE tournaments SET {', '.join(f'{k} = ?' for k in fields)}, updated_at = ? WHERE id = ?",
                       (*fields.values(), self.clock(), tid))
            self.audit(actor, "tournament-update", id=tid, **fields)

    def _tournament_fields(self, spec, creating):
        allowed = {"name": str, "game": str, "kind": str, "house_rule": str, "format": str, "legs": int, "group_count": int,
                   "advance": int, "max_teams": int, "rules": str, "prize": str, "registration_closes_at": int,
                   "starts_at": int, "round_days": int, "match_window_minutes": int}
        out = {}
        for key, kind in allowed.items():
            if key in spec and spec[key] is not None:
                out[key] = kind(spec[key])
        if creating:
            for key in ("name", "game", "format"):
                if not out.get(key):
                    raise HubError(f"'{key}' is required.")
            out.setdefault("kind", "friendly_competition")
        if "game" in out and out["game"] not in GAMES:
            raise HubError("game is fifa20 or fifa21.")
        if "kind" in out and out["kind"] not in KINDS:
            raise HubError("kind is friendly_competition or online_friendlies.")
        if "format" in out and out["format"] not in FORMATS:
            raise HubError(f"format is one of {', '.join(FORMATS)}.")
        if out.get("format") == "knockout2":
            out["legs"] = 2
        if "legs" in out and out["legs"] not in (1, 2):
            raise HubError("legs is 1 or 2.")
        if "name" in out and not 3 <= len(out["name"].strip()) <= 60:
            raise HubError("The name is 3-60 characters.")
        if "match_window_minutes" in out and not 10 <= out["match_window_minutes"] <= 180:
            raise HubError("The match window is 10-180 minutes.")
        if "max_teams" in out and not 2 <= out["max_teams"] <= 128:
            raise HubError("2-128 teams.")
        return out

    def tournament(self, tid):
        t = self.row("SELECT * FROM tournaments WHERE id = ?", int(tid))
        if not t:
            raise HubError("No such tournament.", 404)
        return t

    def tournaments(self, include_unpublished=False):
        where = "" if include_unpublished else "WHERE published = 1"
        return self.rows(f"SELECT * FROM tournaments {where} ORDER BY CASE status WHEN 'running' THEN 0 WHEN 'registration' "
                         f"THEN 1 WHEN 'draft' THEN 2 ELSE 3 END, id DESC")

    def set_status(self, tid, status, actor):
        allowed = {"draft": {"registration", "cancelled"}, "registration": {"draft", "cancelled"},
                   "running": {"finished", "cancelled"}, "finished": {"running"}, "cancelled": {"draft"}}
        tour = self.tournament(tid)
        if status not in allowed.get(tour["status"], set()):
            raise HubError(f"A {tour['status']} tournament cannot become {status} (the draw starts it).")
        with self.tx() as db:
            db.execute("UPDATE tournaments SET status = ?, published = CASE WHEN ? = 'registration' THEN 1 ELSE published END, "
                       "updated_at = ? WHERE id = ?", (status, status, self.clock(), tid))
            self.audit(actor, "tournament-status", id=tid, status=status)
            if status == "registration":
                for u in db.execute("SELECT discord_id FROM users WHERE blocked = 0").fetchall():
                    self.notify(u[0], f"tournament-open:{tid}", "tournament", "Tournament open",
                                f"{tour['name']}: applications are open.")

    def publish(self, tid, published, actor):
        with self.tx() as db:
            db.execute("UPDATE tournaments SET published = ?, updated_at = ? WHERE id = ?", (1 if published else 0, self.clock(), tid))
            self.audit(actor, "tournament-publish", id=tid, published=bool(published))

    # ---- applications
    def apply(self, tid, me, team_name):
        tour = self.tournament(tid)
        if not tour["published"] or tour["status"] != "registration":
            raise HubError("Applications are closed for this tournament.")
        if tour["registration_closes_at"] and self.clock() > tour["registration_closes_at"]:
            raise HubError("Applications closed.")
        team_name = (team_name or "").strip() or self.user(me)["username"]
        if not 2 <= len(team_name) <= 30:
            raise HubError("The team name is 2-30 characters.")
        with self.tx() as db:
            prior = db.execute("SELECT status FROM applications WHERE tournament_id = ? AND discord_id = ?", (tid, me)).fetchone()
            if prior and prior[0] != "withdrawn":
                raise HubError(f"You already applied (status: {prior[0]}).")
            if prior:
                db.execute("UPDATE applications SET status = 'pending', team_name = ?, created_at = ?, decided_at = NULL "
                           "WHERE tournament_id = ? AND discord_id = ?", (team_name, self.clock(), tid, me))
            else:
                db.execute("INSERT INTO applications (tournament_id, discord_id, team_name, created_at) VALUES (?, ?, ?, ?)",
                           (tid, me, team_name, self.clock()))

    def withdraw(self, tid, me):
        tour = self.tournament(tid)
        if tour["status"] != "registration":
            raise HubError("The draw is made: ask an administrator.")
        with self.tx() as db:
            if not db.execute("UPDATE applications SET status = 'withdrawn' WHERE tournament_id = ? AND discord_id = ?",
                              (tid, me)).rowcount:
                raise HubError("You have not applied.", 404)

    def decide(self, app_id, status, note, actor):
        if status not in ("approved", "rejected", "pending"):
            raise HubError("status is approved, rejected or pending.")
        with self.tx() as db:
            app = db.execute("SELECT a.*, t.name, t.max_teams, t.status AS tstatus FROM applications a "
                             "JOIN tournaments t ON t.id = a.tournament_id WHERE a.id = ?", (app_id,)).fetchone()
            if not app:
                raise HubError("No such application.", 404)
            if app["tstatus"] not in ("draft", "registration"):
                raise HubError("The draw is made: replace the team in its fixtures instead.")
            if status == "approved":
                count = db.execute("SELECT count(*) FROM applications WHERE tournament_id = ? AND status = 'approved' AND id <> ?",
                                   (app["tournament_id"], app_id)).fetchone()[0]
                if count >= app["max_teams"]:
                    raise HubError(f"The tournament is full ({app['max_teams']} teams).")
            db.execute("UPDATE applications SET status = ?, note = ?, decided_at = ? WHERE id = ?",
                       (status, note or "", self.clock(), app_id))
            self.audit(actor, "application", id=app_id, status=status, note=note)
            if status != "pending":
                self.notify(app["discord_id"], f"application:{app_id}:{status}", "tournament",
                            f"Application {status}", f"{app['name']}: your application was {status}."
                            + (f" {note}" if note else ""), sound=status == "approved")

    def applications(self, tid):
        return self.rows("SELECT a.*, u.username, u.global_name, u.avatar, u.account FROM applications a "
                         "JOIN users u ON u.discord_id = a.discord_id WHERE a.tournament_id = ? ORDER BY a.created_at", int(tid))

    def teams(self, tid):
        return {a["id"]: a for a in self.applications(tid) if a["status"] == "approved"}

    def replace_team(self, app_id, new_discord_id, actor):
        """The administrator swaps a team's player (a withdrawal after the draw): fixtures keep the team slot."""
        with self.tx() as db:
            if not db.execute("SELECT 1 FROM users WHERE discord_id = ?", (new_discord_id,)).fetchone():
                raise HubError("No such Discord user.", 404)
            db.execute("UPDATE applications SET discord_id = ? WHERE id = ?", (new_discord_id, app_id))
            self.audit(actor, "team-replace", id=app_id, discord=new_discord_id)

    # ---- the draw
    def draw(self, tid, actor, rng=None):
        """Random draw from the approved teams: every fixture of the format, byes decided, round 1 scheduled when the
        tournament has a start time. The tournament starts running."""
        tour = self.tournament(tid)
        if tour["status"] not in ("draft", "registration"):
            raise HubError("The draw is already made.")
        teams = list(self.teams(tid))
        if len(teams) < 2:
            raise HubError("At least two approved teams are needed.")
        fmt = tour["format"]
        groups = {}
        if fmt in ("knockout1", "knockout2"):
            fixtures = bracket.knockout_fixtures(teams, legs=tour["legs"], rng=rng)
        elif fmt == "league":
            fixtures = bracket.league_fixtures(teams, legs=tour["legs"], rng=rng)
        else:
            count = max(1, min(tour["group_count"], len(teams) // 2))
            if tour["advance"] < 1 or tour["advance"] * count < 2:
                raise HubError("Groups need at least two qualifiers in all.")
            groups, fixtures = bracket.group_fixtures(teams, count, legs=tour["legs"], rng=rng)
        t = self.clock()
        with self.tx() as db:
            for name, members in groups.items():
                for team in members:
                    db.execute("UPDATE applications SET group_name = ? WHERE id = ?", (name, team))
            for f in fixtures:
                db.execute("INSERT INTO fixtures (tournament_id, stage, round, slot, leg, group_name, label, home, away, status, updated_at) "
                           "VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, 'pending', ?)",
                           (tid, f["stage"], f["round"], f["slot"], f["leg"], f["group_name"], f["label"], f["home"], f["away"], t))
            db.execute("UPDATE tournaments SET status = 'running', published = 1, updated_at = ? WHERE id = ?", (t, tid))
            self.audit(actor, "draw", id=tid, teams=len(teams), fixtures=len(fixtures))
            for a in self.teams(tid).values():
                self.notify(a["discord_id"], f"draw:{tid}", "tournament", "The draw is made",
                            f"{tour['name']}: your matches are in the launcher (Tournaments). Agree a time with each opponent there.",
                            sound=True)
            self._advance(db, tid, actor)
            if tour["starts_at"]:
                self._schedule_round(db, tid, tour, tour["starts_at"], actor)
        return self.fixtures(tid)

    def _schedule_round(self, db, tid, tour, start, actor):
        """Every playable fixture of the earliest unscheduled round gets the start time (later legs and rounds a
        round_days apart). The administrator or the two players can move any of them."""
        pending = db.execute("SELECT * FROM fixtures WHERE tournament_id = ? AND status = 'pending' AND scheduled_at IS NULL "
                             "AND home IS NOT NULL AND away IS NOT NULL ORDER BY stage = 'knockout', round, leg", (tid,)).fetchall()
        if not pending:
            return
        first = (pending[0]["stage"], pending[0]["round"])
        for f in pending:
            if (f["stage"], f["round"]) != first:
                break
            at = start + (f["leg"] - 1) * tour["round_days"] * 86400
            self._set_schedule(db, f, at, actor)

    def _set_schedule(self, db, f, at, actor):
        db.execute("UPDATE fixtures SET scheduled_at = ?, status = 'scheduled', checkin_home = NULL, checkin_away = NULL, "
                   "updated_at = ?, revision = revision + 1 WHERE id = ?", (at, self.clock(), f["id"]))
        db.execute("UPDATE proposals SET status = 'superseded' WHERE fixture_id = ? AND status = 'pending'", (f["id"],))
        for player in self._players(db, f):
            self.notify(player, f"scheduled:{f['id']}:{at}", "schedule", "Match scheduled",
                        f"{f['label']}: {self._vs(db, f)}. Time: {{time:{at}}}.", f["id"])

    def schedule(self, fixture_id, at, actor):
        """The administrator sets (or moves) a fixture's time. It is no longer forfeited for the old time."""
        with self.tx() as db:
            f = self._fixture(db, fixture_id)
            if f["status"] not in ("pending", "scheduled", "live"):
                raise HubError("That match is decided: correct its result instead.")
            if f["home"] is None or f["away"] is None:
                raise HubError("Both teams must be known first.")
            self._set_schedule(db, f, int(at), actor)
            self.audit(actor, "schedule", fixture=fixture_id, at=int(at))

    def propose(self, fixture_id, me, at):
        """A player proposes a time; the opponent accepts it (then it is the schedule) or proposes another."""
        at = int(at)
        if at < self.clock() + 5 * 60:
            raise HubError("Propose a time at least 5 minutes from now.")
        with self.tx() as db:
            f = self._fixture(db, fixture_id)
            if me not in self._players(db, f):
                raise HubError("That is not your match.", 403)
            if f["status"] not in ("pending", "scheduled"):
                raise HubError("That match can no longer be rescheduled.")
            db.execute("UPDATE proposals SET status = 'superseded' WHERE fixture_id = ? AND status = 'pending'", (fixture_id,))
            cur = db.execute("INSERT INTO proposals (fixture_id, proposer, at, created_at) VALUES (?, ?, ?, ?)",
                             (fixture_id, me, at, self.clock()))
            for player in self._players(db, f):
                if player != me:
                    self.notify(player, f"proposal:{cur.lastrowid}", "schedule", "New match time proposed",
                                f"{f['label']}: {self.user(me)['username']} proposes {{time:{at}}}.", fixture_id, sound=True)
            return cur.lastrowid

    def answer_proposal(self, proposal_id, me, accept):
        with self.tx() as db:
            p = db.execute("SELECT * FROM proposals WHERE id = ?", (proposal_id,)).fetchone()
            if not p or p["status"] != "pending":
                raise HubError("That proposal is no longer open.", 404)
            f = self._fixture(db, p["fixture_id"])
            if me not in self._players(db, f) or me == p["proposer"]:
                raise HubError("Only the opponent answers a proposal.", 403)
            db.execute("UPDATE proposals SET status = ? WHERE id = ?", ("accepted" if accept else "declined", proposal_id))
            if accept:
                if f["status"] not in ("pending", "scheduled"):
                    raise HubError("That match can no longer be rescheduled.")
                self._set_schedule(db, f, p["at"], f"player {me}")
            else:
                self.notify(p["proposer"], f"proposal-declined:{proposal_id}", "schedule", "Proposal declined",
                            f"{f['label']}: the proposed time was declined.", f["id"])

    def proposals(self, fixture_id):
        return self.rows("SELECT * FROM proposals WHERE fixture_id = ? ORDER BY id DESC", fixture_id)

    # ---- check-in, results, forfeits
    def checkin(self, fixture_id, me):
        """The player is ready to play (pressed Play for this match). Counted for the forfeit decision."""
        with self.tx() as db:
            f = self._fixture(db, fixture_id)
            side = self._side(db, f, me)
            if f["status"] not in ("scheduled", "live"):
                raise HubError("This match is not open for play.")
            t = self.clock()
            window = self._window(db, f)
            if t < f["scheduled_at"] - CHECKIN_EARLY:
                raise HubError("Check-in opens 15 minutes before the match.")
            if t > f["scheduled_at"] + window:
                raise HubError("The match window has closed.")
            db.execute(f"UPDATE fixtures SET checkin_{side} = coalesce(checkin_{side}, ?), updated_at = ? WHERE id = ?", (t, t, fixture_id))
            other = f["away"] if side == "home" else f["home"]
            opponent = self._discord_of(db, other)
            if opponent:
                self.notify(opponent, f"checkin:{fixture_id}:{f['revision']}:{me}", "match", "Your opponent is ready",
                            f"{f['label']}: {self.user(me)['username']} is ready to play. Open the game.", fixture_id, sound=True)

    def record_result(self, fixture_id, home_goals, away_goals, actor, source="admin", match_ref=None, winner=None,
                      expected_revision=None):
        """A result for the fixture: from the game servers (source 'game') or the administrator ('admin', also a
        correction of any earlier result or forfeit). A game result never overwrites an administrator's decision."""
        with self.tx() as db:
            f = self._fixture(db, fixture_id)
            if expected_revision is not None and f["revision"] != expected_revision:
                raise HubError("The match changed meanwhile: reload and try again.", 409)
            # A game result replaces a scheduler forfeit (a real match was played) but never an administrator decision.
            if source == "game" and (f["admin_locked"] or f["status"] in ("played", "void", "bye")
                                     or (f["status"] == "forfeit" and f["decided_by"] != "forfeit")):
                return False
            if f["home"] is None or f["away"] is None:
                raise HubError("Both teams must be known first.")
            home_goals, away_goals = int(home_goals), int(away_goals)
            if not (0 <= home_goals <= 99 and 0 <= away_goals <= 99):
                raise HubError("Goals are 0-99.")
            if winner is not None and winner not in (f["home"], f["away"]):
                raise HubError("The winner must be one of the two teams.")
            if winner is None and home_goals != away_goals:
                winner = f["home"] if home_goals > away_goals else f["away"]
            db.execute("UPDATE fixtures SET home_goals = ?, away_goals = ?, winner = ?, status = 'played', decided_by = ?, "
                       "admin_locked = admin_locked OR ?, match_ref = coalesce(?, match_ref), updated_at = ?, revision = revision + 1 "
                       "WHERE id = ?", (home_goals, away_goals, winner, source, 1 if source == "admin" else 0, match_ref,
                                        self.clock(), fixture_id))
            self.audit(actor, "result", fixture=fixture_id, home=home_goals, away=away_goals, winner=winner, source=source,
                       previous={"status": f["status"], "home": f["home_goals"], "away": f["away_goals"], "winner": f["winner"]})
            for player in self._players(db, f):
                self.notify(player, f"result:{fixture_id}:{f['revision'] + 1}", "result", "Result recorded",
                            f"{f['label']}: {self._vs(db, f)} {home_goals}-{away_goals}.", fixture_id)
            self._advance(db, f["tournament_id"], actor)
            return True

    def set_fixture(self, fixture_id, actor, home=..., away=..., status=None, note=None, lock=None):
        """The administrator assigns or changes the opponents of a fixture, voids or reopens it."""
        with self.tx() as db:
            f = self._fixture(db, fixture_id)
            changes = {}
            if home is not ...:
                changes["home"] = home
            if away is not ...:
                changes["away"] = away
            teams = self.teams(f["tournament_id"])
            for side in ("home", "away"):
                if changes.get(side) is not None and int(changes[side]) not in teams:
                    raise HubError(f"The {side} team is not an approved team of this tournament.")
            if status is not None:
                if status not in ("pending", "scheduled", "void"):
                    raise HubError("status is pending, scheduled (reopen) or void.")
                changes["status"] = status
                if status in ("pending", "scheduled"):
                    changes.update(home_goals=None, away_goals=None, winner=None, decided_by=None)
                    if status == "scheduled" and not f["scheduled_at"]:
                        raise HubError("Set a time first.")
            if note is not None:
                changes["note"] = note
            if lock is not None:
                changes["admin_locked"] = 1 if lock else 0
            if not changes:
                return
            changes["admin_locked"] = changes.get("admin_locked", 1)
            db.execute(f"UPDATE fixtures SET {', '.join(f'{k} = ?' for k in changes)}, updated_at = ?, revision = revision + 1 "
                       f"WHERE id = ?", (*changes.values(), self.clock(), fixture_id))
            self.audit(actor, "fixture", fixture=fixture_id, **changes)
            self._advance(db, f["tournament_id"], actor)

    def set_eliminated(self, app_id, eliminated, actor):
        with self.tx() as db:
            db.execute("UPDATE applications SET eliminated = ? WHERE id = ?", (1 if eliminated else 0, app_id))
            self.audit(actor, "eliminated", id=app_id, eliminated=bool(eliminated))

    def set_winner(self, tid, app_id, actor):
        with self.tx() as db:
            db.execute("UPDATE tournaments SET winner = ?, status = CASE WHEN ? IS NULL THEN status ELSE 'finished' END, "
                       "updated_at = ? WHERE id = ?", (app_id, app_id, self.clock(), tid))
            self.audit(actor, "winner", id=tid, team=app_id)

    def due_work(self, playing=None):
        """The scheduler's pass (every few seconds): reminders before a match, the start notification and the 30-minute
        forfeit. Safe to run any number of times and from a restarted hub: notifications are keyed, and a forfeit is a
        conditional UPDATE that does nothing when a result, a check-out or an administrator change got there first."""
        t = self.clock()
        done = []
        for f in self.rows("SELECT f.*, t.match_window_minutes AS window, t.name AS tname FROM fixtures f "
                           "JOIN tournaments t ON t.id = f.tournament_id WHERE f.status IN ('scheduled', 'live') "
                           "AND t.status = 'running' AND f.scheduled_at <= ?", t + 15 * 60):
            at, window = f["scheduled_at"], f["window"] * 60
            with self.tx() as db:
                players = self._players(db, f)
                if at - 15 * 60 <= t < at:
                    for p in players:
                        self.notify(p, f"soon:{f['id']}:{at}", "match", "Match in 15 minutes",
                                    f"{f['tname']}, {f['label']}: {self._vs(db, f)} at {{time:{at}}}.", f["id"], sound=True)
                if at <= t < at + window:
                    for p in players:
                        self.notify(p, f"due:{f['id']}:{at}", "match", "Your match is due now",
                                    f"{f['tname']}, {f['label']}: {self._vs(db, f)}. Play within {f['window']} minutes "
                                    f"or it is forfeited.", f["id"], sound=True)
                    if t >= at + window - 10 * 60:
                        for p in players:
                            self.notify(p, f"last10:{f['id']}:{at}", "match", "10 minutes left",
                                        f"{f['label']}: play now or the match is forfeited.", f["id"], sound=True)
            if t >= at + window and not f["admin_locked"]:
                # A match the two are playing at the deadline is not forfeited: its result decides (LIVE_GRACE at most).
                if f["status"] == "scheduled" and playing and playing(f):
                    with self.tx() as db:
                        db.execute("UPDATE fixtures SET status = 'live', updated_at = ? WHERE id = ? AND status = 'scheduled'", (t, f["id"]))
                    continue
                if f["status"] == "live" and t < at + window + LIVE_GRACE:
                    continue
                if self._forfeit(f, t):
                    done.append(f["id"])
        return done

    def _forfeit(self, f, t):
        with self.tx() as db:
            cur = db.execute("SELECT * FROM fixtures WHERE id = ?", (f["id"],)).fetchone()
            # Re-checked inside the write transaction: a result, a reschedule or an administrator change wins.
            if (cur["status"] not in ("scheduled", "live") or cur["home_goals"] is not None or cur["admin_locked"]
                    or cur["scheduled_at"] != f["scheduled_at"] or cur["revision"] != f["revision"]):
                return False
            home_in, away_in = cur["checkin_home"] is not None, cur["checkin_away"] is not None
            if home_in and not away_in:
                winner, hg, ag, note = cur["home"], 3, 0, "Forfeit: the away team did not play."
            elif away_in and not home_in:
                winner, hg, ag, note = cur["away"], 0, 3, "Forfeit: the home team did not play."
            else:
                # Both ready but no result reached the hub, or neither showed: no winner by forfeit. Knockout: the
                # administrator decides (both checked in) or nobody advances (neither did).
                winner, hg, ag = None, None, None
                note = ("Both players checked in but no result arrived: an administrator decides." if home_in
                        else "Double forfeit: neither player checked in.")
            status = "review" if (home_in and away_in) else "forfeit"
            db.execute("UPDATE fixtures SET status = ?, winner = ?, home_goals = ?, away_goals = ?, decided_by = 'forfeit', "
                       "note = ?, updated_at = ?, revision = revision + 1 WHERE id = ?",
                       (status, winner, hg, ag, note, t, cur["id"]))
            self.audit("scheduler", "forfeit", fixture=cur["id"], winner=winner, status=status)
            for p in self._players(db, cur):
                self.notify(p, f"forfeit:{cur['id']}:{cur['scheduled_at']}", "result",
                            "Match forfeited" if status == "forfeit" else "Match under review", f"{cur['label']}: {note}",
                            cur["id"], sound=True)
            self._advance(db, cur["tournament_id"], "scheduler")
            return True

    # ---- progression
    def _advance(self, db, tid, actor):
        """Brings the tournament up to date with its decided matches: byes, groups into the knockout, every later knockout
        place from the two ties that feed it (so a corrected result or a late game result re-routes the bracket while the
        next match is not played yet), eliminations, the next round's schedule and the winner. Idempotent."""
        tour = dict(db.execute("SELECT * FROM tournaments WHERE id = ?", (tid,)).fetchone())
        t = self.clock()

        def load():
            return [dict(r) for r in db.execute("SELECT * FROM fixtures WHERE tournament_id = ? ORDER BY stage, round, slot, leg", (tid,))]

        fixtures = load()
        knock = [f for f in fixtures if f["stage"] == "knockout"]
        first = min((f["round"] for f in knock), default=None)
        for f in knock:          # draw byes: a first-round tie with one team
            if f["round"] == first and f["status"] == "pending" and f["home"] is not None and f["away"] is None:
                db.execute("UPDATE fixtures SET status = 'bye', winner = ?, decided_by = 'bye', updated_at = ? WHERE id = ?",
                           (f["home"], t, f["id"]))
        if tour["format"] == "groups_knockout" and not knock:
            group = [f for f in fixtures if f["stage"] == "group"]
            if group and all(f["status"] in DECIDED for f in group):
                apps = self.teams(tid)
                groups = {}
                for team, a in apps.items():
                    groups.setdefault(a["group_name"], []).append(team)
                tables = {g: bracket.table(m, [f for f in group if f["group_name"] == g]) for g, m in groups.items()}
                order = bracket.qualifiers(groups, tables, tour["advance"])
                for team in apps:
                    db.execute("UPDATE applications SET eliminated = ? WHERE id = ?", (0 if team in order else 1, team))
                for f in bracket.knockout_fixtures(order, legs=1, seeded=True):
                    db.execute("INSERT INTO fixtures (tournament_id, stage, round, slot, leg, group_name, label, home, away, status, updated_at) "
                               "VALUES (?, 'knockout', ?, ?, ?, NULL, ?, ?, ?, 'pending', ?)",
                               (tid, f["round"], f["slot"], f["leg"], f["label"], f["home"], f["away"], t))
                return self._advance(db, tid, actor)
        knock = [f for f in load() if f["stage"] == "knockout"]
        if knock:
            ties = {}
            for f in knock:
                ties.setdefault((f["round"], f["slot"]), []).append(f)
            last = max(r for r, _ in ties)
            for r in range(first + 1, last + 1):
                for (rr, slot), legs in sorted(ties.items()):
                    if rr != r or any((f["status"] in DECIDED and f["decided_by"] not in ("walkover",)) or f["status"] == "review"
                                      for f in legs):
                        continue          # already played (or under review): a correction there is the administrator's
                    feeders = [ties.get((r - 1, slot * 2)), ties.get((r - 1, slot * 2 + 1))]
                    states = [tie_state(x) if x else (True, None) for x in feeders]
                    home = states[0][1] if states[0][0] else None
                    away = states[1][1] if states[1][0] else None
                    both_known = states[0][0] and states[1][0]
                    for f in legs:
                        h, a = (home, away) if f["leg"] == 1 else (away, home)
                        if both_known and (home is None) != (away is None):        # one side has nobody: a walkover
                            w = home if home is not None else away
                            new = {"home": w, "away": None, "status": "bye", "winner": w, "decided_by": "walkover"}
                        elif both_known and home is None and away is None:
                            new = {"home": None, "away": None, "status": "void", "winner": None, "decided_by": "walkover"}
                        else:
                            keep = f["status"] if f["status"] in ("pending", "scheduled", "live") else "pending"
                            new = {"home": h, "away": a, "status": keep, "winner": None, "decided_by": None}
                        if any(f[k] != v for k, v in new.items()):
                            moved = (f["home"], f["away"]) != (new["home"], new["away"])
                            if moved and new["status"] in ("scheduled", "live"):
                                new["status"] = "pending"           # different players: the old time no longer stands
                            db.execute("UPDATE fixtures SET home = ?, away = ?, status = ?, winner = ?, decided_by = ?, "
                                       "scheduled_at = CASE WHEN ? THEN NULL ELSE scheduled_at END, checkin_home = CASE WHEN ? "
                                       "THEN NULL ELSE checkin_home END, checkin_away = CASE WHEN ? THEN NULL ELSE checkin_away END, "
                                       "updated_at = ?, revision = revision + 1 WHERE id = ?",
                                       (new["home"], new["away"], new["status"], new["winner"], new["decided_by"], moved, moved, moved,
                                        t, f["id"]))
                            f.update(new)
                            if moved:
                                f["scheduled_at"] = None
                            if moved and new["home"] is not None and new["away"] is not None and f["leg"] == 1:
                                for player in self._players(db, f):
                                    self.notify(player, f"opponent:{f['id']}:{new['home']}:{new['away']}", "tournament",
                                                "Your next opponent", f"{f['label']}: {self._vs(db, f)}. Agree a time in Tournaments.",
                                                f["id"], sound=True)
            # Eliminations follow the decided ties; the final's winner wins the tournament.
            for (r, slot), legs in sorted(ties.items()):
                done, winner = tie_state(legs)
                if not done:
                    continue
                for team in {x for f in legs for x in (f["home"], f["away"]) if x is not None}:
                    db.execute("UPDATE applications SET eliminated = ? WHERE id = ?", (0 if team == winner else 1, team))
                if r == last and winner != tour["winner"]:
                    db.execute("UPDATE tournaments SET winner = ?, status = 'finished', updated_at = ? WHERE id = ?", (winner, t, tid))
                    if winner is not None:
                        teams = self.teams(tid)
                        for a in teams.values():
                            self.notify(a["discord_id"], f"winner:{tid}:{winner}", "tournament", "Tournament finished",
                                        f"{tour['name']}: {teams[winner]['team_name']} won.", sound=a["id"] == winner)
        if tour["format"] == "league":
            league = [f for f in fixtures if f["stage"] == "league"]
            if league and all(f["status"] in DECIDED for f in league):
                standings = bracket.table(list(self.teams(tid)), league)
                if standings and standings[0]["team"] != tour["winner"]:
                    db.execute("UPDATE tournaments SET winner = ?, status = 'finished', updated_at = ? WHERE id = ?",
                               (standings[0]["team"], t, tid))
        # The next round is scheduled when nothing earlier is still open.
        if tour["starts_at"] and tour["status"] == "running":
            open_ = db.execute("SELECT count(*) FROM fixtures WHERE tournament_id = ? AND status IN ('scheduled', 'live', 'review')",
                               (tid,)).fetchone()[0]
            if not open_:
                prev = db.execute("SELECT max(scheduled_at) FROM fixtures WHERE tournament_id = ?", (tid,)).fetchone()[0]
                start = max(tour["starts_at"], prev + tour["round_days"] * 86400, t + 3600) if prev else tour["starts_at"]
                self._schedule_round(db, tid, tour, start, actor)

    # ---- helpers and views
    def _fixture(self, db, fixture_id):
        f = db.execute("SELECT * FROM fixtures WHERE id = ?", (int(fixture_id),)).fetchone()
        if not f:
            raise HubError("No such match.", 404)
        return dict(f)

    def _discord_of(self, db, app_id):
        if app_id is None:
            return None
        r = db.execute("SELECT discord_id FROM applications WHERE id = ?", (app_id,)).fetchone()
        return r[0] if r else None

    def _players(self, db, f):
        return [p for p in (self._discord_of(db, f["home"]), self._discord_of(db, f["away"])) if p]

    def _side(self, db, f, me):
        if self._discord_of(db, f["home"]) == me:
            return "home"
        if self._discord_of(db, f["away"]) == me:
            return "away"
        raise HubError("That is not your match.", 403)

    def _window(self, db, f):
        return db.execute("SELECT match_window_minutes FROM tournaments WHERE id = ?", (f["tournament_id"],)).fetchone()[0] * 60

    def _vs(self, db, f):
        names = []
        for app in (f["home"], f["away"]):
            r = db.execute("SELECT a.team_name, u.username FROM applications a JOIN users u ON u.discord_id = a.discord_id "
                           "WHERE a.id = ?", (app,)).fetchone() if app else None
            names.append(f"{r[0]} (@{r[1]})" if r else "TBD")
        return " vs ".join(names)

    def fixtures(self, tid):
        return self.rows("SELECT * FROM fixtures WHERE tournament_id = ? ORDER BY stage = 'knockout', round, slot, leg", int(tid))

    def fixture(self, fixture_id):
        with self.tx() as db:
            return self._fixture(db, fixture_id)

    def my_fixtures(self, me):
        return self.rows("SELECT f.*, t.name AS tournament, t.game, t.kind, t.house_rule, t.match_window_minutes AS window "
                         "FROM fixtures f JOIN tournaments t ON t.id = f.tournament_id "
                         "JOIN applications a ON a.id IN (f.home, f.away) WHERE a.discord_id = ? AND t.status = 'running' "
                         "AND f.status IN ('pending', 'scheduled', 'live', 'review') ORDER BY f.scheduled_at IS NULL, f.scheduled_at", me)

    def open_fixture_between(self, account_a, account_b, played_at):
        """The tournament fixture two accounts were due to play around ``played_at`` (a finished game's time), if any."""
        for f in self.rows("SELECT f.*, t.match_window_minutes AS window, t.game FROM fixtures f JOIN tournaments t ON t.id = f.tournament_id "
                           "JOIN applications ha ON ha.id = f.home JOIN users hu ON hu.discord_id = ha.discord_id "
                           "JOIN applications aa ON aa.id = f.away JOIN users au ON au.discord_id = aa.discord_id "
                           "WHERE f.status IN ('scheduled', 'live') AND t.status = 'running' AND "
                           "((lower(hu.account) = lower(?) AND lower(au.account) = lower(?)) OR "
                           " (lower(hu.account) = lower(?) AND lower(au.account) = lower(?)))",
                           account_a, account_b, account_b, account_a):
            if f["scheduled_at"] - CHECKIN_EARLY <= played_at <= f["scheduled_at"] + f["window"] * 60 + 3 * 3600:
                return f
        return None

    def standings(self, tid):
        tour = self.tournament(tid)
        teams = self.teams(tid)
        fixtures = self.fixtures(tid)
        if tour["format"] == "league":
            return {"League": bracket.table(list(teams), [f for f in fixtures if f["stage"] == "league"])}
        if tour["format"] == "groups_knockout":
            groups = {}
            for team, a in teams.items():
                groups.setdefault(a["group_name"] or "?", []).append(team)
            return {f"Group {g}": bracket.table(m, [f for f in fixtures if f["group_name"] == g]) for g, m in sorted(groups.items())}
        return {}

    def audit_log(self, limit=200):
        return self.rows("SELECT * FROM audit ORDER BY id DESC LIMIT ?", int(limit))
