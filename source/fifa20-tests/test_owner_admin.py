"""FIFA 20 owner tools (3.0.4): the host's own sign-in reuses a disabled account that owns its name, and the Admin Panel
signs in only the owner and changes clubs. Real coordination repository on a temporary SQLite file; no game files.
Run: python -m unittest discover -s fifa20-tests (kept outside fifa20-online: tests are never shipped)"""
from __future__ import annotations

import http.client
import json
import sqlite3
import sys
import tempfile
import threading
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online" / "localfut20"))
import admin_panel  # noqa: E402
import online  # noqa: E402

OWNER_PASSWORD = "kevinadmin"   # test-only; the shipped code holds only its PBKDF2 hash


class FakeState:
    def __init__(self) -> None:
        self.kv = {"credits": 5000, "champion_progress": {"games": 3, "wins": 2, "losses": 1}}
        self.packs: list[int] = []
        self.lock = threading.RLock()

    def set(self, key, value):
        self.kv[key] = value

    def get(self, key, default=None):
        return self.kv.get(key, default)

    def credits(self) -> int:
        return int(self.kv["credits"])

    def add_credits(self, amount: int) -> int:
        self.kv["credits"] = max(0, self.credits() + int(amount))
        return self.credits()

    def grant_unopened_pack(self, pack_id: int, data: str = "{}") -> None:
        self.packs.append(int(pack_id))

    def unopened_pack_counts(self) -> dict[int, int]:
        return {p: self.packs.count(p) for p in set(self.packs)}

    def list_items(self, pile=None):
        return []


class FakeStates:
    def __init__(self) -> None:
        self.states: dict[int, FakeState] = {}
        self.lock = threading.RLock()
        self._states = self.states

    def for_session(self, session) -> FakeState:
        return self.states.setdefault(int(session.persona_id), FakeState())


class NoMatches:
    def __init__(self) -> None:
        self.lock = threading.RLock()
        self.queue: dict = {}
        self.games: dict = {}


class Offline:
    def is_connected(self, persona_id: int) -> bool:
        return False


class HostSignInReusesItsAccount(unittest.TestCase):
    def test_a_disabled_account_keeps_its_name_and_is_reused(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            db = Path(tmp) / "coordination.sqlite3"
            repo = online.SQLiteCoordinationRepository(db)
            kevin = repo.create_account("ar-kevin-1594", "x", "kevin", "global")
            conn = sqlite3.connect(db)   # a revoked 3.0.0 guest pass
            conn.execute("UPDATE accounts SET enabled=0 WHERE account_id=?", (kevin.account_id,))
            conn.commit()
            conn.close()
            self.assertEqual([], repo.accounts_by_display_name("kevin"))
            found = repo.accounts_by_display_name("KEVIN", include_disabled=True)
            self.assertEqual([kevin.account_id], [a.account_id for a in found])
            repo.enable_account(kevin.account_id)
            self.assertEqual([kevin.account_id], [a.account_id for a in repo.accounts_by_display_name("kevin")])
            with self.assertRaises(sqlite3.IntegrityError):   # what the host's sign-in hit before 3.0.4
                repo.create_account("account-kevin", "x", "kevin", "global")


class OwnerAdminPanel(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        root = Path(self.tmp.name) / "data"   # access.json and backups go beside it, in the runtime folder
        root.mkdir()
        self.repo = online.SQLiteCoordinationRepository(root / "coordination.sqlite3")
        self.kevin = self.repo.create_account("ar-kevin-1594", "x", "kevin", "global")
        self.states = FakeStates()
        self.server = admin_panel.create_admin_server(
            bind_host="127.0.0.1", port=0, repository=self.repo, state_registry=self.states, data_dir=root,
            player_db={}, player_meta=lambda rid: {}, matchmaking=NoMatches(), session_manager=None,
            blaze_registry=Offline(), bridge_registry=None, default_persona_id=1, audit_path=root / "audit.jsonl",
            packs={"1": {"enabled": True, "name": "Bronze Pack"}, "1001": {"reward_only": True, "name": "Gold Reward"}})
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.port = self.server.server_address[1]
        self.cookie = ""

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.tmp.cleanup()

    def call(self, method, path, body=None, headers=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        sent = {"Content-Type": "application/json", "Host": f"127.0.0.1:{self.port}", **(headers or {})}
        if self.cookie:
            sent["Cookie"] = self.cookie
        conn.request(method, path, json.dumps(body) if body is not None else None, sent)
        reply = conn.getresponse()
        raw = reply.read()
        cookie = reply.getheader("Set-Cookie") or ""
        if cookie.startswith(admin_panel._COOKIE + "="):
            self.cookie = cookie.split(";")[0]
        conn.close()
        try:
            return reply.status, json.loads(raw)
        except ValueError:
            return reply.status, raw

    def sign_in(self):
        self.assertEqual(200, self.call("POST", "/api/login", {"name": "Kevin", "password": OWNER_PASSWORD})[0])

    def test_only_the_owner_signs_in(self):
        self.assertEqual(401, self.call("GET", "/api/users")[0])
        self.assertEqual(401, self.call("POST", "/api/login", {"name": "kevin", "password": "wrong"})[0])
        self.assertEqual(401, self.call("POST", "/api/login", {"name": "admin", "password": OWNER_PASSWORD})[0])
        self.sign_in()
        self.assertEqual(200, self.call("GET", "/api/users")[0])
        self.assertEqual(403, self.call("POST", "/api/logout", {}, {"Origin": "http://evil.example"})[0])
        self.assertEqual(403, self.call("GET", "/api/users", headers={"Host": "evil.example"})[0])
        self.assertEqual(200, self.call("POST", "/api/logout", {})[0])
        self.assertEqual(401, self.call("GET", "/api/users")[0])

    def test_five_wrong_passwords_lock_sign_in(self):
        for _ in range(5):
            self.call("POST", "/api/login", {"name": "kevin", "password": "wrong"})
        self.assertEqual(429, self.call("POST", "/api/login", {"name": "kevin", "password": OWNER_PASSWORD})[0])

    def test_coins_packs_and_progress(self):
        self.sign_in()
        pid = self.kevin.persona_id
        status, club = self.call("GET", f"/api/users/{pid}")
        self.assertEqual((200, 5000, 2), (status, club["credits"], club["progress"]["champions"]["wins"]))
        self.assertEqual(1_000_000, self.call("POST", f"/api/users/{pid}/coins", {"set": 1_000_000})[1]["credits"])
        self.assertEqual(999_000, self.call("POST", f"/api/users/{pid}/coins", {"delta": -1000})[1]["credits"])
        self.assertEqual(400, self.call("POST", f"/api/users/{pid}/coins", {"set": -1})[0])
        packs = self.call("GET", "/api/packs")[1]["packs"]
        self.assertEqual(["Bronze Pack", "Gold Reward"], [p["name"] for p in packs])
        self.assertEqual(200, self.call("POST", f"/api/users/{pid}/packs", {"packId": 1001, "count": 3})[0])
        self.assertEqual(400, self.call("POST", f"/api/users/{pid}/packs", {"packId": 42, "count": 1})[0])
        self.assertEqual(400, self.call("POST", f"/api/users/{pid}/packs", {"packId": 1, "count": 51})[0])
        self.assertEqual(3, self.call("GET", f"/api/users/{pid}")[1]["unopenedPacks"])
        # Clubs are never reset or deleted from the panel.
        self.assertEqual(404, self.call("POST", f"/api/users/{pid}/reset-club", {"confirm": "RESET"})[0])
        self.assertEqual(404, self.call("DELETE", f"/api/users/{pid}", {"confirm": "DELETE"})[0])
        actions = [row["action"] for row in self.call("GET", "/api/audit")[1]["rows"]]
        self.assertIn("COINS", actions)
        self.assertIn("PACK_GRANTED", actions)

    def test_server_tools(self):
        self.sign_in()
        pid = self.kevin.persona_id
        self.assertEqual(1, self.call("GET", "/api/dashboard")[1]["clubs"])
        # Day/night goes to the file the FIFA 20 server reads (server.match_settings); the speed is always Fast, not a setting.
        self.assertEqual({"timeOfDay": "night", "coinsWin": 5000, "coinsDraw": 5000, "coinsLoss": 5000},
                         self.call("POST", "/api/match-settings", {"gameSpeed": 0, "timeOfDay": "night"})[1])
        saved = json.loads((Path(self.tmp.name) / "data" / "match-settings.json").read_text(encoding="utf-8"))
        self.assertEqual(("night", None), (saved["timeOfDay"], saved.get("gameSpeed")))
        # Maintenance and blocks go to access.json, beside data/ (server._odyssey_access), keeping other keys.
        (Path(self.tmp.name) / "access.json").write_text('{"blockedDiscordIds": ["42"]}', encoding="utf-8")
        self.assertTrue(self.call("POST", "/api/access", {"maintenance": True, "maxPlayers": 8})[1]["maintenance"])
        self.assertTrue(self.call("POST", f"/api/users/{pid}/access", {"blocked": True})[1]["blocked"])
        policy = json.loads((Path(self.tmp.name) / "access.json").read_text(encoding="utf-8"))
        self.assertEqual((["kevin"], ["42"], 8), (policy["blockedNames"], policy["blockedDiscordIds"], policy["maxPlayers"]))
        self.assertTrue(self.call("GET", f"/api/users/{pid}")[1]["blocked"])
        # Season XP needs a started season; Rivals division and skill are checked.
        self.assertEqual(400, self.call("POST", f"/api/users/{pid}/xp", {"add": 100})[0])
        self.states.states[pid].kv["scmp_campaign_v1"] = {"xp": 50, "startTime": 1}
        self.assertEqual(150, self.call("POST", f"/api/users/{pid}/xp", {"add": 100})[1]["xp"])
        self.assertEqual(3, self.call("POST", f"/api/users/{pid}/rivals", {"division": 3, "skillRating": 1100})[1]["rivals"]["division"])
        self.assertEqual(400, self.call("POST", f"/api/users/{pid}/rivals", {"division": 11})[0])
        self.assertEqual(1, self.call("POST", "/api/backup", {})[1]["databases"])   # the coordination database
        self.assertEqual(200, self.call("GET", "/api/logs?q=x")[0])
        self.assertEqual([], self.call("GET", "/api/matches")[1]["matches"])

    def test_the_shipped_panel_holds_only_the_password_hash(self):
        source = (Path(admin_panel.__file__)).read_bytes()
        self.assertNotIn(OWNER_PASSWORD.encode(), source)


if __name__ == "__main__":
    unittest.main()
