"""What the hub reads from the two game servers' databases (read-only): each account's club, coins and record, whether it
is in a match now, its recent matches against real players, and finished matches between two accounts (tournament results).

FIFA 21 (database ar21, schema ultimateteam): an account's club is the one whose persona the FIFA 21 server derives from
the account name (PeerAccounts.IdentityOf + PlayerIdentity.Of, as antirevival-accounts does); match_history has every
settled match with the opponent's club; match_clock holds the matches being played now.
FIFA 20 (database antirevival20): public.personas.display_name is the account name; ultimateteam.clubs has the coins;
public.match_results the online matches (both personas, both scores); game_sessions/game_players the games in progress.

Queries go through psql with the server's own connection settings (the env files the services use), with values bound as
psql variables, never pasted into SQL.
"""
import hashlib
import json
import os
import re
import subprocess
import time

ONLINE_MODES21 = ("rivals", "weekend_league", "friendly")


def identity_of(account):
    number = int.from_bytes(hashlib.sha256(("anti-revival-account:" + account.lower()).encode()).digest()[:8], "big") % 10 ** 17
    return "7" + f"{number:017d}"


def persona21(account):
    d = hashlib.sha256(("project21:" + identity_of(account)).encode("ascii")).digest()
    return 1_000_000_000 + int.from_bytes(d[0:4], "big") % 1_000_000_000


def read_env(path):
    out = {}
    try:
        with open(path, encoding="utf-8") as f:
            for line in f:
                m = re.match(r'\s*([A-Z0-9_]+)\s*=\s*"?(.*?)"?\s*$', line)
                if m:
                    out[m.group(1)] = m.group(2)
    except OSError:
        pass
    return out


def pg_env_from_npgsql(text):
    parts = dict(p.split("=", 1) for p in text.split(";") if "=" in p)
    low = {k.strip().lower(): v for k, v in parts.items()}
    return {"PGHOST": low.get("host", "127.0.0.1"), "PGPORT": low.get("port", "5432"), "PGUSER": low.get("username", ""),
            "PGPASSWORD": low.get("password", ""), "PGDATABASE": low.get("database", "")}


def pg_env_from_url(url):
    m = re.match(r"postgres(?:ql)?://([^:]+):([^@]*)@([^:/]+):?(\d+)?/(\w+)", url or "")
    if not m:
        return {}
    user, password, host, port, db = m.groups()
    return {"PGHOST": host, "PGPORT": port or "5432", "PGUSER": user, "PGPASSWORD": password, "PGDATABASE": db}


class Psql:
    def __init__(self, env):
        self.env = env

    def __bool__(self):
        return bool(self.env.get("PGDATABASE"))

    def rows(self, query, *params):
        args = ["psql", "-tAX", "-v", "ON_ERROR_STOP=1"]
        for i, p in enumerate(params):
            args += ["-v", f"p{i}={p}"]
        out = subprocess.run(args, input=f"SELECT coalesce(json_agg(t), '[]') FROM ({query}) t", capture_output=True,
                             text=True, timeout=20, env={**os.environ, **self.env})
        if out.returncode != 0:
            raise RuntimeError(out.stderr.strip()[-300:])
        return json.loads(out.stdout.strip() or "[]")


class Games:
    """Reads both games; each method answers {} / [] when that game's database is not reachable."""

    def __init__(self, fifa21=None, fifa20=None, clock=time.time):
        self.db21, self.db20, self.clock = fifa21, fifa20, clock
        self.names21_path = os.environ.get("HUB_FIFA21_NAMES", "/opt/antirevival/fifa21/runtime/state/player-names.json")
        self._cache = {}

    @classmethod
    def from_env_files(cls, fifa21_env="/etc/antirevival/fifa21.env", fifa20_env="/etc/antirevival/fifa20.env"):
        e21, e20 = read_env(fifa21_env), read_env(fifa20_env)
        return cls(Psql(pg_env_from_npgsql(e21.get("ULTIMATETEAM_POSTGRES_CONNECTION", ""))),
                   Psql(pg_env_from_url(e20.get("AR20_DATABASE_URL", ""))))

    def _cached(self, key, seconds, fn):
        hit = self._cache.get(key)
        if hit and hit[0] > self.clock():
            return hit[1]
        try:
            value = fn()
        except Exception as error:            # a game database being down never breaks the launcher's pages
            value = {"error": str(error)[:200]} if not isinstance(hit, tuple) else hit[1]
        self._cache[key] = (self.clock() + seconds, value)
        return value

    # ---- profile: coins, record, in a match
    def profile(self, account):
        return {"fifa21": self._cached(("p21", account.lower()), 15, lambda: self._profile21(account)) if self.db21 else None,
                "fifa20": self._cached(("p20", account.lower()), 15, lambda: self._profile20(account)) if self.db20 else None}

    def _profile21(self, account):
        persona = persona21(account)
        club = self.db21.rows("SELECT id, display_name, credits FROM ultimateteam.clubs WHERE persona_id = :'p0'", persona)
        if not club:
            return {"club": None}
        cid = club[0]["id"]
        modes = self.db21.rows("SELECT mode, count(*) AS played, count(*) FILTER (WHERE outcome = 'win') AS won, "
                               "count(*) FILTER (WHERE outcome = 'draw') AS drawn, count(*) FILTER (WHERE outcome = 'loss') AS lost, "
                               "coalesce(sum(goals_for), 0) AS gf, coalesce(sum(goals_against), 0) AS ga "
                               "FROM ultimateteam.match_history WHERE club_id = :'p0' GROUP BY mode", cid)
        live = self.db21.rows("SELECT kickoff_at, created_at, opponent_player FROM ultimateteam.match_clock WHERE club_id = :'p0' "
                              "AND coalesce(kickoff_at, created_at) > :'p1'", cid, int(self.clock()) - 3 * 3600)
        return {"club": {"id": cid, "name": club[0]["display_name"]}, "coins": club[0]["credits"], "modes": modes,
                "totals": _totals(modes), "inMatch": bool(live),
                "match": {"opponent": live[0]["opponent_player"], "since": live[0]["kickoff_at"] or live[0]["created_at"]} if live else None}

    def _profile20(self, account):
        persona = self.db20.rows("SELECT persona_id FROM public.personas WHERE lower(display_name) = lower(:'p0')", account)
        if not persona:
            return {"club": None}
        pid = persona[0]["persona_id"]
        club = self.db20.rows("SELECT id, display_name, credits FROM ultimateteam.clubs WHERE persona_id = :'p0'", pid)
        results = self.db20.rows("SELECT player_a, player_b, score_a, score_b FROM public.match_results "
                                 "WHERE player_a = :'p0' OR player_b = :'p0'", pid)
        played = len(results)
        won = sum((r["score_a"] > r["score_b"]) == (r["player_a"] == pid) and r["score_a"] != r["score_b"] for r in results)
        drawn = sum(r["score_a"] == r["score_b"] for r in results)
        gf = sum(r["score_a"] if r["player_a"] == pid else r["score_b"] for r in results)
        ga = sum(r["score_b"] if r["player_a"] == pid else r["score_a"] for r in results)
        live = self.db20.rows("SELECT g.mode, g.updated_at FROM public.game_sessions g JOIN public.game_players p ON p.game_id = g.game_id "
                              "WHERE p.persona_id = :'p0' AND g.state IN ('CONNECTING', 'PRE_GAME', 'IN_GAME') "
                              "AND g.updated_at > :'p1' AND NOT EXISTS (SELECT 1 FROM public.match_results r WHERE r.game_id = g.game_id)",
                              pid, int(self.clock()) - 3 * 3600)
        return {"club": {"id": club[0]["id"], "name": club[0]["display_name"]} if club else None,
                "coins": club[0]["credits"] if club else 0,
                "totals": {"played": played, "won": won, "drawn": drawn, "lost": played - won - drawn, "gf": gf, "ga": ga},
                "inMatch": bool(live), "match": {"mode": live[0]["mode"]} if live else None}

    # ---- direct matches (against real players), newest first
    def direct_matches(self, account, limit=30):
        out = []
        if self.db21:
            rows = self._cached(("d21", account.lower()), 30, lambda: self.db21.rows(
                "SELECT h.played_at, h.mode, h.outcome, h.goals_for, h.goals_against, h.opponent_name, h.end_reason "
                "FROM ultimateteam.match_history h JOIN ultimateteam.clubs c ON c.id = h.club_id "
                "WHERE c.persona_id = :'p0' AND h.opponent_persona IS NOT NULL ORDER BY h.played_at DESC LIMIT 60", persona21(account)))
            for r in rows if isinstance(rows, list) else []:
                out.append({"game": "fifa21", "playedAt": r["played_at"], "mode": r["mode"], "outcome": r["outcome"],
                            "goalsFor": r["goals_for"], "goalsAgainst": r["goals_against"], "opponent": r["opponent_name"],
                            "endReason": r["end_reason"]})
        if self.db20:
            rows = self._cached(("d20", account.lower()), 30, lambda: self.db20.rows(
                "SELECT r.completed_at, g.mode, r.player_a, r.player_b, r.score_a, r.score_b, r.dnf_persona_id, "
                "pa.display_name AS name_a, pb.display_name AS name_b FROM public.match_results r "
                "JOIN public.game_sessions g ON g.game_id = r.game_id "
                "LEFT JOIN public.personas pa ON pa.persona_id = r.player_a LEFT JOIN public.personas pb ON pb.persona_id = r.player_b "
                "WHERE lower(pa.display_name) = lower(:'p0') OR lower(pb.display_name) = lower(:'p0') "
                "ORDER BY r.completed_at DESC LIMIT 60", account))
            for r in rows if isinstance(rows, list) else []:
                mine_a = (r["name_a"] or "").lower() == account.lower()
                gf, ga = (r["score_a"], r["score_b"]) if mine_a else (r["score_b"], r["score_a"])
                out.append({"game": "fifa20", "playedAt": r["completed_at"], "mode": _mode20(r["mode"]),
                            "outcome": "win" if gf > ga else "draw" if gf == ga else "loss", "goalsFor": gf, "goalsAgainst": ga,
                            "opponent": r["name_b"] if mine_a else r["name_a"], "endReason": "DNF" if r["dnf_persona_id"] else "FULL_TIME"})
        out.sort(key=lambda m: -(m["playedAt"] or 0))
        return out[:limit]

    # ---- tournament results: a finished match between two accounts since a time
    def result_between(self, game, home_account, away_account, since):
        """(home_goals, away_goals, match_ref) of the first match the two accounts finished against each other at or after
        ``since`` (epoch seconds), else None."""
        if game == "fifa21" and self.db21:
            rows = self.db21.rows(
                "SELECT h.match_key, h.played_at, h.goals_for, h.goals_against FROM ultimateteam.match_history h "
                "JOIN ultimateteam.clubs c ON c.id = h.club_id JOIN ultimateteam.clubs o ON o.id = h.opponent_club_id "
                "WHERE c.persona_id = :'p0' AND o.persona_id = :'p1' AND h.played_at >= :'p2' AND h.mode = 'friendly' "
                "ORDER BY h.played_at LIMIT 1", persona21(home_account), persona21(away_account), int(since))
            if rows:
                return rows[0]["goals_for"], rows[0]["goals_against"], f"fifa21:{rows[0]['match_key']}"
            # Only the away side's history row arrived (the home player's settlement is pending): read it reversed.
            rows = self.db21.rows(
                "SELECT h.match_key, h.goals_for, h.goals_against FROM ultimateteam.match_history h "
                "JOIN ultimateteam.clubs c ON c.id = h.club_id JOIN ultimateteam.clubs o ON o.id = h.opponent_club_id "
                "WHERE c.persona_id = :'p0' AND o.persona_id = :'p1' AND h.played_at >= :'p2' AND h.mode = 'friendly' "
                "ORDER BY h.played_at LIMIT 1", persona21(away_account), persona21(home_account), int(since))
            if rows:
                return rows[0]["goals_against"], rows[0]["goals_for"], f"fifa21:{rows[0]['match_key']}"
        if game == "fifa20" and self.db20:
            rows = self.db20.rows(
                "SELECT r.game_id, r.score_a, r.score_b, lower(pa.display_name) AS a FROM public.match_results r "
                "JOIN public.personas pa ON pa.persona_id = r.player_a JOIN public.personas pb ON pb.persona_id = r.player_b "
                "WHERE ((lower(pa.display_name) = lower(:'p0') AND lower(pb.display_name) = lower(:'p1')) OR "
                "       (lower(pa.display_name) = lower(:'p1') AND lower(pb.display_name) = lower(:'p0'))) "
                "AND r.completed_at >= :'p2' ORDER BY r.completed_at LIMIT 1", home_account, away_account, int(since))
            if rows:
                r = rows[0]
                hg, ag = (r["score_a"], r["score_b"]) if r["a"] == home_account.lower() else (r["score_b"], r["score_a"])
                return hg, ag, f"fifa20:{r['game_id']}"
        return None

    def known_accounts(self):
        """Every account name either game knows (so a new Discord user never takes an existing player's name)."""
        names = set()
        try:      # FIFA 21's named accounts (identity -> account name, written by the server's account claims)
            with open(self.names21_path, encoding="utf-8") as f:
                names |= {str(n).lower() for n in json.load(f).values()}
        except (OSError, ValueError, AttributeError):
            pass
        try:
            if self.db20:
                names |= {r["n"].lower() for r in self.db20.rows("SELECT display_name AS n FROM public.personas")}
        except Exception:
            pass
        return names


def _totals(modes):
    t = {"played": 0, "won": 0, "drawn": 0, "lost": 0, "gf": 0, "ga": 0}
    for m in modes:
        for k in t:
            t[k] += int(m.get(k) or 0)
    return t


def _mode20(mode):
    m = str(mode or "").lower()
    return "friendly" if "house" in m or "friend" in m else "weekend_league" if "champ" in m else "rivals" if "rival" in m else m
