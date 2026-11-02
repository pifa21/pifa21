from __future__ import annotations

import base64
import hashlib
import hmac
import secrets
import html
import json
import logging
import os
import re
import sqlite3
import threading
import time
import urllib.parse
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any, Callable

try:
    from . import leavers as LEAVERS
    from . import objectives as OBJECTIVES
    from .sbc_catalog import SBC_CATALOG
except ImportError:
    import leavers as LEAVERS
    import objectives as OBJECTIVES
    from sbc_catalog import SBC_CATALOG

log = logging.getLogger("localfut20.admin")


@dataclass
class AdminContext:
    token: str
    repository: Any
    state_registry: Any
    data_dir: Path
    player_db: dict[int, dict[str, Any]]
    player_meta: Callable[[int], dict[str, Any]]
    matchmaking: Any
    session_manager: Any
    blaze_registry: Any
    bridge_registry: Any
    default_persona_id: int
    audit_path: Path
    packs: dict[str, Any] = field(default_factory=dict)
    owner: "OwnerSignIn" = field(default_factory=lambda: OwnerSignIn())
    # The host's bridge forwards the owner's signed remote requests with this per-process token (owner_remote.py).
    remote_token: str = field(default_factory=lambda: secrets.token_urlsafe(32))


_ACTOR = threading.local()   # who made the change being audited: the owner here, or "kevin (remote) from <ip>"


def _json_bytes(value: Any) -> bytes:
    return json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode("utf-8")


def _discord_id(username: str) -> str:
    raw = str(username or "")
    return raw[len("discord-"):] if raw.startswith("discord-") else ""


def _discord_name(display_name: str, discord_id: str) -> str:
    value = " ".join(str(display_name or "").split())
    if discord_id and value.endswith(" " + discord_id):
        value = value[: -(len(discord_id) + 1)].rstrip()
    return value


def _is_sqlite(repo: Any) -> bool:
    return repo.__class__.__name__ == "SQLiteCoordinationRepository"


def _coord_rows(ctx: AdminContext) -> list[dict[str, Any]]:
    repo = ctx.repository
    sql = (
        "SELECT a.account_id,a.username,a.enabled,a.created_at,"
        "p.persona_id,p.nucleus_id,p.display_name,p.region,p.skill_rating,"
        "c.club_id,c.club_name,c.club_abbr "
        "FROM accounts a JOIN personas p ON p.account_id=a.account_id "
        "JOIN clubs c ON c.persona_id=p.persona_id ORDER BY a.created_at DESC"
    )
    rows: list[dict[str, Any]] = []
    if _is_sqlite(repo):
        conn = repo._connect()
        try:
            for row in conn.execute(sql).fetchall():
                rows.append(dict(row))
        finally:
            conn.close()
    else:
        with repo.transaction() as conn:
            with conn.cursor() as cur:
                cur.execute(sql)
                names = [d.name if hasattr(d, "name") else d[0] for d in cur.description]
                for row in cur.fetchall():
                    rows.append(dict(zip(names, row)))
    now = int(time.time() * 1000)
    for row in rows:
        username = str(row.get("username") or "")
        did = _discord_id(username)
        row["discord_id"] = did
        row["discord_name"] = _discord_name(str(row.get("display_name") or ""), did)
        row["online"] = bool(ctx.blaze_registry.is_connected(int(row["persona_id"])))
        created = int(row.get("created_at") or now)
        row["created_at_iso"] = time.strftime(   # coordination rows hold seconds; older ones milliseconds
            "%Y-%m-%d %H:%M:%S UTC", time.gmtime(created / 1000 if created > 10_000_000_000 else created)
        )
    return rows


def _find_user(ctx: AdminContext, persona_id: int) -> dict[str, Any] | None:
    pid = int(persona_id)
    for row in _coord_rows(ctx):
        if int(row.get("persona_id") or 0) == pid:
            return row
    return None


def _search_users(ctx: AdminContext, query: str) -> list[dict[str, Any]]:
    q = " ".join(str(query or "").lower().split())
    rows = _coord_rows(ctx)
    if not q:
        return rows[:250]
    out = []
    for row in rows:
        haystack = " ".join(
            str(row.get(key, ""))
            for key in (
                "account_id", "username", "persona_id", "nucleus_id", "display_name",
                "club_id", "club_name", "club_abbr", "discord_id", "discord_name",
            )
        ).lower()
        if q in haystack:
            out.append(row)
    return out[:250]


def _state_for_user(ctx: AdminContext, user: dict[str, Any]) -> Any:
    # By name with disabled accounts too: an old revoked guest pass (kevin, 3.0.0) still owns its club.
    account = next((a for a in ctx.repository.accounts_by_display_name(str(user["display_name"]), include_disabled=True)
                    if str(a.account_id) == str(user["account_id"])), None)
    if account is None:
        raise LookupError("account no longer exists")

    class _SessionView:
        def __init__(self, account: Any):
            self.account = account
            self.persona_id = int(account.persona_id)

    return ctx.state_registry.for_session(_SessionView(account))


def _item_display(item: dict[str, Any]) -> dict[str, Any]:
    return {
        "id": int(item.get("id", 0) or 0),
        "resourceId": int(item.get("resourceId", 0) or 0),
        "assetId": int(item.get("assetId", 0) or 0),
        "name": str(item.get("name") or item.get("commonName") or item.get("commonname") or item.get("lastName") or ""),
        "rating": int(item.get("rating", 0) or 0),
        "position": str(item.get("preferredPosition") or ""),
        "rareflag": int(item.get("rareflag", 0) or 0),
        "pile": str(item.get("pile") or "club"),
        "untradeable": bool(item.get("untradeable", False)),
        "itemType": str(item.get("itemType") or ""),
    }


def _list_player_items(ctx: AdminContext, user: dict[str, Any]) -> list[dict[str, Any]]:
    state = _state_for_user(ctx, user)
    items = []
    for item in state.list_items():
        if str(item.get("itemType", "")).lower() == "player":
            meta = ctx.player_meta(int(item.get("resourceId", 0) or 0)) or {}
            merged = dict(item)
            for key in ("name", "commonName", "commonname", "lastName", "firstName", "rating", "preferredPosition"):
                if not merged.get(key) and meta.get(key) is not None:
                    merged[key] = meta.get(key)
            items.append(_item_display(merged))
    return sorted(items, key=lambda x: (-int(x["rating"]), str(x["name"]).lower(), int(x["id"])))


def _search_players(ctx: AdminContext, query: str, limit: int = 80) -> list[dict[str, Any]]:
    q = " ".join(str(query or "").casefold().split())
    numeric = int(q) if q.isdigit() else None
    out = []
    for resource_id, meta in ctx.player_db.items():
        rid = int(resource_id)
        name = str(meta.get("name") or meta.get("commonName") or meta.get("commonname") or meta.get("lastName") or "").strip()
        rating = int(meta.get("rating", 0) or 0)
        asset_id = int(meta.get("assetId", 0) or 0)
        if q:
            hay = f"{rid} {asset_id} {rating} {name}".casefold()
            if q not in hay and numeric not in (rid, asset_id, rating):
                continue
        out.append({
            "resourceId": rid,
            "assetId": asset_id,
            "name": name or f"Resource {rid}",
            "rating": rating,
            "position": str(meta.get("preferredPosition") or ""),
            "rareflag": int(meta.get("rareflag", 0) or 0),
        })
    out.sort(key=lambda x: (-int(x["rating"]), str(x["name"]).lower(), int(x["resourceId"])))
    return out[: max(1, min(200, int(limit)))]


def _squad_references(state: Any, item_id: int) -> list[dict[str, Any]]:
    target = int(item_id)
    refs: list[dict[str, Any]] = []
    with state.lock:
        rows = state.conn.execute("SELECT id,name,active,data FROM squads ORDER BY id").fetchall()
    for row in rows:
        try:
            squad = json.loads(row["data"])
        except Exception:
            continue
        players = squad.get("players", []) if isinstance(squad, dict) else []
        if not isinstance(players, list):
            continue
        for slot in players:
            if not isinstance(slot, dict):
                continue
            embedded = slot.get("itemData") if isinstance(slot.get("itemData"), dict) else {}
            raw = slot.get("itemId") or embedded.get("id") or slot.get("id") or 0
            try:
                current = int(raw)
            except Exception:
                current = 0
            if current == target:
                refs.append({"id": int(row["id"]), "name": str(row["name"]), "active": bool(row["active"])})
                break
    return refs


def _admin_audit(ctx: AdminContext, action: str, *, user: dict[str, Any] | None = None,
                 item_id: int | None = None, resource_id: int | None = None,
                 result: str = "success", detail: str = "") -> None:
    payload = {
        "timestamp": int(time.time()),
        "actor": getattr(_ACTOR, "name", "") or _OWNER_NAME,
        "action": action,
        "result": result,
        "accountId": str(user.get("account_id")) if user else "",
        "personaId": int(user.get("persona_id", 0) or 0) if user else 0,
        "clubName": str(user.get("club_name")) if user else "",
        "discordId": str(user.get("discord_id")) if user else "",
        "itemId": int(item_id or 0),
        "resourceId": int(resource_id or 0),
        "detail": str(detail)[:500],
    }
    ctx.audit_path.parent.mkdir(parents=True, exist_ok=True)
    with open(ctx.audit_path, "a", encoding="utf-8") as handle:
        handle.write(json.dumps(payload, ensure_ascii=False, separators=(",", ":")) + "\n")


def _persona_busy(ctx: AdminContext, persona_id: int) -> str | None:
    pid = int(persona_id)
    if ctx.blaze_registry.is_connected(pid):
        return "user currently has a live Blaze connection"
    with ctx.bridge_registry.lock:
        ctx.bridge_registry._purge_locked()
        if ctx.bridge_registry._by_persona.get(pid):
            return "user currently has an active authenticated bridge session"
    with ctx.matchmaking.lock:
        if pid in ctx.matchmaking.queue:
            return "user is currently searching for a match"
        for game in ctx.matchmaking.games.values():
            if game.contains(pid) and str(getattr(game.state, "value", game.state)) not in {"POST_GAME", "DESTROYED"}:
                return f"user is currently assigned to active game {game.game_id}"
    return None


_OWNER_NAME = "kevin"
# The server owner's sign-in, shared with the FIFA 21 Admin Panel (PanelAdmins.cs): PBKDF2-SHA256, 210,000 rounds. Only the
# salt and hash ship; the password itself is in no file.
_OWNER_SALT = base64.b64decode("OUNbB0UlugTjGH8Ro+KKdg==")
_OWNER_HASH = base64.b64decode("Rxct86J0f9a/KCEw2uya5JrY8/bW/jnVKgkg6Vd3xdE=")
_OWNER_ROUNDS = 210_000
_COOKIE = "ar20_panel"
_SESSION_SECONDS = 12 * 3600
_LOCK_FAILURES, _LOCK_SECONDS = 5, 60
_MAX_PACK_GRANT = 50
_MAX_COINS = 2_000_000_000


def owner_sign_in_record(path: str | None = None) -> tuple[str, bytes, bytes]:
    """The owner's name, salt and hash: the file named by ANTIREVIVAL_PANEL_OWNER ({"name", "salt", "hash"}, written by Anti
    Revival Tools and shared with the FIFA 21 panel), read at every sign-in; the built-in kevin when it is absent or invalid."""
    path = path if path is not None else os.environ.get("ANTIREVIVAL_PANEL_OWNER", "")
    try:
        if path and os.path.isfile(path):
            data = json.loads(open(path, encoding="utf-8").read())
            name, salt, digest = str(data["name"]), base64.b64decode(data["salt"]), base64.b64decode(data["hash"])
            if re.fullmatch(r"[A-Za-z0-9_.-]{3,32}", name) and len(salt) >= 16 and len(digest) == 32:
                return name, salt, digest
    except (OSError, ValueError, KeyError, TypeError):
        pass
    return _OWNER_NAME, _OWNER_SALT, _OWNER_HASH


class OwnerSignIn:
    """Anti Revival (owner, 2026-10-19): the FIFA 20 Admin Panel signs in only the owner, checked here on the server; the
    name and password can be changed from Anti Revival Tools (owner_sign_in_record). Sessions of an old password end."""

    def __init__(self, owner_file: str | None = None) -> None:
        self.lock = threading.Lock()
        self.sessions: dict[str, tuple[float, bytes]] = {}
        self.failures: list[float] = []
        self.owner_file = owner_file

    def sign_in(self, name: Any, password: Any, now: float) -> tuple[str | None, str, int]:
        with self.lock:
            self.failures = [t for t in self.failures if now - t < _LOCK_SECONDS]
            if len(self.failures) >= _LOCK_FAILURES:
                return None, "Too many failed sign-ins; wait a minute.", 429
        owner, salt, digest = owner_sign_in_record(self.owner_file)
        supplied = hashlib.pbkdf2_hmac("sha256", str(password or "").encode("utf-8"), salt, _OWNER_ROUNDS)
        ok = hmac.compare_digest(supplied, digest) & (str(name or "").strip().lower() == owner.lower()) & (password is not None)
        with self.lock:
            if not ok:
                self.failures.append(now)
                return None, "Wrong administrator name or password.", 401
            token = secrets.token_urlsafe(32)
            self.sessions = {t: v for t, v in self.sessions.items() if v[0] > now}
            self.sessions[token] = (now + _SESSION_SECONDS, digest)
            return token, "", 200

    def valid(self, token: str | None, now: float) -> bool:
        digest = owner_sign_in_record(self.owner_file)[2]
        with self.lock:
            expires, signed_with = self.sessions.get(token or "", (0, b""))
            return bool(token) and expires > now and signed_with == digest

    def sign_out(self, token: str | None) -> None:
        with self.lock:
            self.sessions.pop(token or "", None)


def _progress(state: Any) -> dict[str, Any]:
    """The club's Division Rivals and FUT Champions records as the server keeps them (read only)."""
    def obj(key: str) -> dict[str, Any]:
        value = state.get(key, {}) or {}
        return dict(value) if isinstance(value, dict) else {}
    rivals, champions = obj("rivals_progress"), obj("champion_progress")
    pick = lambda d, *keys: {k: d.get(k) for k in keys if k in d}
    return {
        "rivals": pick(rivals, "division", "skillRating", "weeklyPoints", "weeklyGames", "weeklyWins", "wins", "draws",
                       "losses", "titleWins"),
        "champions": pick(champions, "games", "wins", "draws", "losses", "winStreak", "bestWinStreak",
                          "careerWins", "careerDraws", "careerLosses", "leaguesCompleted"),
        "championRewardWaiting": bool(state.get("champion_pending_claim", {})),
    }


def _pack_overrides_path(ctx: AdminContext) -> Path:
    return ctx.data_dir / "pack-overrides.json"   # server.py _apply_pack_overrides()


def _pack_rows(ctx: AdminContext) -> list[dict[str, Any]]:
    overrides = _read_json_file(_pack_overrides_path(ctx))
    rows = []
    for key, pack in (ctx.packs or {}).items():
        if not isinstance(pack, dict) or not str(key).isdigit():
            continue
        change = overrides.get(str(key)) if isinstance(overrides.get(str(key)), dict) else {}
        enabled = change["enabled"] if isinstance(change.get("enabled"), bool) else bool(pack.get("enabled"))
        price = change["price"] if isinstance(change.get("price"), int) else int(pack.get("price", 0) or 0)
        rows.append({"id": int(key), "name": str(pack.get("name") or f"Pack {key}"),
                     "store": enabled and not bool(pack.get("reward_only")),
                     "reward": bool(pack.get("reward_only")), "price": price, "bio": str(pack.get("bio") or "")})
    return sorted(rows, key=lambda r: (r["reward"], not r["store"], r["name"].lower()))


def _save_pack(ctx: AdminContext, pack_id: int, change: dict[str, Any]) -> dict[str, Any]:
    pack = (ctx.packs or {}).get(str(pack_id))
    if not isinstance(pack, dict) or pack.get("reward_only"):
        raise ValueError("unknown Store pack")
    overrides = _read_json_file(_pack_overrides_path(ctx))
    value = dict(overrides.get(str(pack_id)) or {})
    if "enabled" in change:
        if not isinstance(change["enabled"], bool):
            raise ValueError("enabled is true or false")
        value["enabled"] = change["enabled"]
    if "price" in change:
        price = change["price"]
        if not isinstance(price, int) or isinstance(price, bool) or not 0 <= price <= 100_000_000:
            raise ValueError("price is 0 to 100,000,000 coins")
        value["price"] = price
    overrides[str(pack_id)] = value
    _write_json_file(_pack_overrides_path(ctx), overrides)
    return next(r for r in _pack_rows(ctx) if r["id"] == pack_id)


# ---------------------------------------------------------------- 3.1.0: FIFA 21's content pages (SBCs, Objectives, Promos,
# Cards). Each writes data/<name>-overrides.json, which server.content_overrides() reads.
def _overrides(ctx: AdminContext, name: str) -> dict[str, Any]:
    return _read_json_file(ctx.data_dir / f"{name}-overrides.json")


def _set_override(ctx: AdminContext, name: str, key: str, field_name: str, value: Any) -> None:
    overrides = _overrides(ctx, name)
    entry = dict(overrides.get(key) or {})
    entry[field_name] = value
    overrides[key] = entry
    _write_json_file(ctx.data_dir / f"{name}-overrides.json", overrides)


def _flag(change: dict[str, Any], key: str) -> bool:
    if not isinstance(change.get(key), bool):
        raise ValueError(f"{key} is true or false")
    return change[key]


def _on(overrides: dict[str, Any], key: Any, field_name: str = "enabled") -> bool:
    return (overrides.get(str(key)) or {}).get(field_name) is not False


def _sbc_rows(ctx: AdminContext) -> list[dict[str, Any]]:
    off = _overrides(ctx, "sbc")
    return [{"id": int(e["set_id"]), "name": str(e["name"]), "category": str(e.get("category", "")),
             "challenges": len(e.get("challenges", [])), "enabled": _on(off, e["set_id"])} for e in SBC_CATALOG]


def _objective_rows(ctx: AdminContext) -> list[dict[str, Any]]:
    off = _overrides(ctx, "objective")
    return [{"id": int(g["groupId"]), "name": str(g["title"]), "description": str(g.get("description", "")),
             "objectives": len(g.get("objectives", ())), "enabled": _on(off, g["groupId"])}
            for category in OBJECTIVES.CATEGORIES for g in category["groups"]]


def _promo_rows(ctx: AdminContext) -> list[dict[str, Any]]:
    off = _overrides(ctx, "promo")
    flags: dict[int, list[str]] = {}
    for pack in (ctx.packs or {}).values():
        for rf in (pack.get("special_weights") or {}) if isinstance(pack, dict) else ():
            flags.setdefault(int(rf), [])
    for meta in ctx.player_db.values():
        rf = int(meta.get("rareflag", 0) or 0)
        if rf in flags and len(flags[rf]) < 3:
            flags[rf].append(f"{meta.get('rating', '')} {meta.get('name', '')}".strip())
    return [{"rareflag": rf, "examples": names, "enabled": _on(off, rf)} for rf, names in sorted(flags.items())]


def _card_rows(ctx: AdminContext, query: str) -> list[dict[str, Any]]:
    off = _overrides(ctx, "card")
    q = query.strip().casefold()
    rows = []
    for rid, meta in ctx.player_db.items():
        if q and q not in str(meta.get("name", "")).casefold() and q != str(rid):
            continue
        rows.append({"resourceId": int(rid), "name": str(meta.get("name", "")), "rating": int(meta.get("rating", 0) or 0),
                     "rareflag": int(meta.get("rareflag", 0) or 0), "inPacks": _on(off, rid, "packs")})
        if len(rows) >= 60:
            break
    return sorted(rows, key=lambda r: -r["rating"])


def _audit_tail(ctx: AdminContext, limit: int = 200) -> list[dict[str, Any]]:
    try:
        lines = ctx.audit_path.read_text(encoding="utf-8").splitlines()[-limit:]
    except OSError:
        return []
    rows = []
    for line in reversed(lines):
        try:
            rows.append(json.loads(line))
        except ValueError:
            pass
    return rows


# ---------------------------------------------------------------- 3.0.6: the FIFA 21 panel's essential tools for FIFA 20
_TIMES = ("default", "day", "night", "random")


def _read_json_file(path: Path) -> dict[str, Any]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
        return value if isinstance(value, dict) else {}
    except (OSError, ValueError):
        return {}


def _write_json_file(path: Path, value: dict[str, Any]) -> None:
    """Atomic: the server re-reads these files by modification time while it runs."""
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(value, indent=2, ensure_ascii=False), encoding="utf-8")
    tmp.replace(path)


def _access_path(ctx: AdminContext) -> Path:
    return ctx.data_dir.parent / "access.json"   # server.py _odyssey_access: runtime root


def _access(ctx: AdminContext) -> dict[str, Any]:
    policy = _read_json_file(_access_path(ctx))
    return {"maintenance": bool(policy.get("maintenance")), "maintenanceMessage": str(policy.get("maintenanceMessage") or ""),
            "maxPlayers": int(policy.get("maxPlayers", 0) or 0),
            "blockedNames": sorted({str(n).lower() for n in policy.get("blockedNames") or []}),
            "bypassNames": sorted({str(n).lower() for n in policy.get("bypassNames") or []})}


def _save_access(ctx: AdminContext, change: dict[str, Any]) -> dict[str, Any]:
    policy = _read_json_file(_access_path(ctx))   # keeps keys the panel does not edit (Discord lists)
    if "maintenance" in change:
        policy["maintenance"] = bool(change["maintenance"])
    if "maintenanceMessage" in change:
        policy["maintenanceMessage"] = str(change["maintenanceMessage"] or "")[:200]
    if "maxPlayers" in change:
        cap = int(change["maxPlayers"] or 0)
        if not 0 <= cap <= 1000:
            raise ValueError("the player cap is 0 (no cap) to 1000")
        policy["maxPlayers"] = cap
    for key in ("blockedNames", "bypassNames"):
        if key in change:
            names = change[key]
            if not isinstance(names, list):
                raise ValueError(f"{key} must be a list of account names")
            policy[key] = sorted({str(n).strip().lower() for n in names if str(n).strip()})[:500]
    _write_json_file(_access_path(ctx), policy)
    return _access(ctx)


def _match_settings(ctx: AdminContext) -> dict[str, Any]:
    raw = _read_json_file(ctx.data_dir / "match-settings.json")   # server.py match_settings()
    time_of_day = str(raw.get("timeOfDay") or "default")
    coins = {key: raw[key] if isinstance(raw.get(key), int) and raw[key] >= 0 else 5000   # server.py MATCH_COINS_DEFAULT
             for key in ("coinsWin", "coinsDraw", "coinsLoss")}
    return {"timeOfDay": time_of_day if time_of_day in _TIMES else "default", **coins}


def _save_match_settings(ctx: AdminContext, change: dict[str, Any]) -> dict[str, Any]:
    value = _match_settings(ctx)
    if "timeOfDay" in change:
        if change["timeOfDay"] not in _TIMES:
            raise ValueError("time of day is default, day, night or random")
        value["timeOfDay"] = change["timeOfDay"]
    for key in ("coinsWin", "coinsDraw", "coinsLoss"):
        if key in change:
            amount = change[key]
            if not isinstance(amount, int) or isinstance(amount, bool) or not 0 <= amount <= 1_000_000:
                raise ValueError("match coins are a whole number from 0 to 1,000,000")
            value[key] = amount
    _write_json_file(ctx.data_dir / "match-settings.json", value)
    return value


def _coord_query(ctx: AdminContext, sql: str, params: tuple = ()) -> list[dict[str, Any]]:
    repo = ctx.repository
    if _is_sqlite(repo):
        conn = repo._connect()
        try:
            return [dict(r) for r in conn.execute(sql, params).fetchall()]
        finally:
            conn.close()
    with repo.transaction() as conn:
        with conn.cursor() as cur:
            cur.execute(sql.replace("?", "%s"), params)
            names = [d.name if hasattr(d, "name") else d[0] for d in cur.description]
            return [dict(zip(names, row)) for row in cur.fetchall()]


def _leavers(ctx: AdminContext) -> dict[str, Any]:
    """Leaves and search bans (leavers.py), with names."""
    names = {int(r["persona_id"]): str(r["display_name"]) for r in _coord_query(ctx, "SELECT persona_id, display_name FROM personas")}
    leaves, penalties = LEAVERS.recent(ctx.repository)
    now = int(time.time())
    for row in leaves:
        row["leaverName"], row["stayerName"] = names.get(row["leaver"], str(row["leaver"])), names.get(row["stayer"], str(row["stayer"]))
    for row in penalties:
        row["name"] = names.get(row["personaId"], str(row["personaId"]))
        row["active"] = row["liftedAt"] is None and (row["until"] is None or row["until"] > now)
    return {"leaves": leaves, "penalties": penalties}


def _matches(ctx: AdminContext, limit: int = 200) -> list[dict[str, Any]]:
    names = {int(r["persona_id"]): str(r["display_name"]) for r in _coord_query(ctx, "SELECT persona_id, display_name FROM personas")}
    rows = _coord_query(ctx, "SELECT r.game_id, r.player_a, r.player_b, r.score_a, r.score_b, r.dnf_persona_id, r.completed_at, "
                             "g.mode FROM match_results r LEFT JOIN game_sessions g ON g.game_id=r.game_id "
                             "ORDER BY r.completed_at DESC LIMIT ?", (int(limit),))
    out = []
    for r in rows:
        at = int(r.get("completed_at") or 0)
        at = at // 1000 if at > 10_000_000_000 else at
        out.append({"gameId": int(r["game_id"]), "mode": str(r.get("mode") or ""), "at": at,
                    "home": names.get(int(r["player_a"]), str(r["player_a"])), "away": names.get(int(r["player_b"]), str(r["player_b"])),
                    "score": f"{int(r['score_a'])} - {int(r['score_b'])}",
                    "leaver": names.get(int(r["dnf_persona_id"] or 0), "") if r.get("dnf_persona_id") else ""})
    return out


def _live(ctx: AdminContext) -> dict[str, Any]:
    names = {int(r["persona_id"]): str(r["display_name"]) for r in _coord_query(ctx, "SELECT persona_id, display_name FROM personas")}
    with ctx.matchmaking.lock:
        searching = [names.get(int(pid), str(pid)) for pid in list(ctx.matchmaking.queue)]
        games = [{"gameId": int(g.game_id), "mode": str(getattr(g, "mode", "")),
                  "state": str(getattr(g.state, "value", g.state)),
                  "players": [names.get(int(p.persona_id), str(p.persona_id)) for p in g.players]}
                 for g in ctx.matchmaking.games.values()
                 if str(getattr(g.state, "value", g.state)) not in ("POST_GAME", "DESTROYED")]
    return {"searching": searching, "games": games}


def _dashboard(ctx: AdminContext) -> dict[str, Any]:
    users = _coord_rows(ctx)
    day_ago = int(time.time()) - 86400
    results = _coord_query(ctx, "SELECT completed_at FROM match_results")
    stamps = [int(r["completed_at"] or 0) // (1000 if int(r["completed_at"] or 0) > 10_000_000_000 else 1) for r in results]
    return {"clubs": len(users), "online": [u["display_name"] for u in users if u["online"]],
            "matches": len(stamps), "matchesToday": sum(1 for t in stamps if t >= day_ago),
            "live": _live(ctx), "access": _access(ctx), "matchSettings": _match_settings(ctx),
            "recent": _audit_tail(ctx, 8)}


def _log_tail(ctx: AdminContext, query: str = "", lines: int = 300) -> list[str]:
    path = ctx.audit_path.parent / "localfut20.log"
    try:
        with open(path, "rb") as handle:
            handle.seek(0, 2)
            handle.seek(max(0, handle.tell() - 3_000_000))
            text = handle.read().decode("utf-8", "replace").splitlines()[1:]
    except OSError:
        return []
    q = str(query or "").lower()
    picked = [line for line in text if not q or q in line.lower()]
    return picked[-max(1, min(2000, int(lines))):]


def _backup(ctx: AdminContext) -> dict[str, Any]:
    """A consistent copy of every club and the account database, as SQLite files (safe while the host runs)."""
    folder = ctx.data_dir.parent / "backups" / time.strftime("panel-%Y%m%d-%H%M%S")
    copied = 0
    url = str(getattr(ctx.repository, "database_url", "") or "")
    if url.startswith(("postgresql://", "postgres://")):        # AntiRevival 20 Server: one snapshot of PostgreSQL
        import pgdriver  # noqa: F401  (puts antirevival20 on the path)
        from antirevival20.data import migration
        copied = len(migration.export_sqlite(url, folder, log=lambda _message: None)["schemas"])
    sources = [] if copied else [*sorted(ctx.data_dir.glob("*.sqlite3")), *sorted((ctx.data_dir / "players").glob("*.sqlite3"))]
    for source in sources:
        target = folder / source.relative_to(ctx.data_dir)
        target.parent.mkdir(parents=True, exist_ok=True)
        src = sqlite3.connect(f"file:{source.as_posix()}?mode=ro", uri=True, timeout=10)
        dest = sqlite3.connect(target)
        try:
            src.backup(dest)
            copied += 1
        finally:
            src.close()
            dest.close()
    for source in ctx.data_dir.glob("*.json"):
        target = folder / source.name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(source.read_bytes())
    return {"folder": str(folder), "databases": copied}


def _season_xp(state: Any) -> int | None:
    season = state.get("scmp_campaign_v1")
    return int(season.get("xp", 0) or 0) if isinstance(season, dict) else None


def _grant_season_xp(state: Any, amount: int) -> int:
    if not 1 <= amount <= 100_000:
        raise ValueError("XP must be 1 to 100,000")
    with state.lock:
        season = state.get("scmp_campaign_v1")
        if not isinstance(season, dict):
            raise ValueError("this club has not opened its Season Objectives yet")
        season = dict(season)
        season["xp"] = max(0, int(season.get("xp", 0) or 0)) + amount
        state.set("scmp_campaign_v1", season)
        state.set("scmp_revision", int(state.get("scmp_revision", 0) or 0) + 1)   # FIFA re-reads the season
        return int(season["xp"])


def _set_rivals(state: Any, change: dict[str, Any]) -> dict[str, Any]:
    with state.lock:
        progress = state.get("rivals_progress", {}) or {}
        progress = dict(progress) if isinstance(progress, dict) else {}
        if "division" in change:
            division = int(change["division"])
            if not 1 <= division <= 10:
                raise ValueError("the division is 1 (best) to 10")
            progress["division"] = division
        if "skillRating" in change:
            skill = int(change["skillRating"])
            if not 0 <= skill <= 5000:
                raise ValueError("the skill rating is 0 to 5000")
            progress["skillRating"] = skill
        state.set("rivals_progress", progress)
        return progress


_ADMIN_HTML = r'''<!doctype html>
<html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>AntiRevival Admin 20</title>
<style>
:root{color-scheme:dark;--bg:#0b1018;--panel:#121a26;--line:#243044;--soft:#1a2433;--accent:#4dd8ec;--accent2:#1fa3b8;--text:#eef3f8;--muted:#8fa0b5;--ok:#4ade80;--bad:#f87171;--warn:#facc15}
*{box-sizing:border-box}body{margin:0;background:var(--bg);font:14px/1.45 "Segoe UI",Inter,Arial;color:var(--text)}
header{height:62px;border-bottom:1px solid var(--line);display:flex;align-items:center;gap:18px;padding:0 22px;background:#0e1520;position:sticky;top:0;z-index:5}
.brand{font-weight:800;font-size:19px}.brand b{color:var(--accent)}.grow{flex:1}
nav{display:flex;gap:4px;align-items:center;background:var(--soft);border:1px solid var(--line);border-radius:12px;padding:4px}
nav button{background:none;color:var(--muted);padding:8px 14px;border-radius:9px}nav button.on{color:#fff;background:#24324a;box-shadow:inset 0 0 0 1px #3a4d6b}
.drop{position:relative}.menu{position:absolute;top:42px;left:0;background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:6px;min-width:200px;display:none;z-index:9}
.drop.open .menu{display:block}.menu button{display:block;width:100%;text-align:left}
input,select,button,textarea{font:inherit}input,select,textarea{background:#0b121c;color:#fff;border:1px solid #2c3a52;border-radius:8px;padding:9px 11px;outline:none}
input:focus,select:focus,textarea:focus{border-color:var(--accent)}button{border:0;border-radius:8px;padding:9px 13px;background:#22304a;color:#fff;font-weight:600;cursor:pointer}
button.primary{background:var(--accent2)}button.danger{background:#5b1d26}button:disabled{opacity:.45;cursor:not-allowed}
main{padding:18px;max-width:1400px;margin:0 auto}.panel{background:var(--panel);border:1px solid var(--line);border-radius:12px}
.pad{padding:16px}.row{display:flex;gap:8px;align-items:center;flex-wrap:wrap}.muted{color:var(--muted)}h2{margin:0 0 4px}h3{margin:0 0 10px;font-size:15px}
.grid{display:grid;grid-template-columns:repeat(4,minmax(150px,1fr));gap:12px}.stat{background:var(--soft);border:1px solid var(--line);border-radius:12px;padding:14px}.stat b{display:block;font-size:24px;margin-top:2px}
.two{display:grid;grid-template-columns:1fr 1fr;gap:14px;margin-top:14px}.shell{display:grid;grid-template-columns:330px 1fr;gap:14px}
.users{max-height:calc(100vh - 170px);overflow:auto;border-top:1px solid var(--line);margin-top:12px}.user{padding:11px 13px;border-bottom:1px solid #1d2838;cursor:pointer}
.user:hover,.user.active{background:#1a2638}.uhead{display:flex;justify-content:space-between;gap:8px;font-weight:600}
.tag{font-size:11px;padding:2px 8px;border-radius:999px;background:#22304a;color:#c8d4e4}.tag.on{background:#123322;color:var(--ok)}.tag.bad{background:#3a141a;color:#fca5a5}
.section{margin-top:18px;border-top:1px solid var(--line);padding-top:14px}.kv{display:grid;grid-template-columns:repeat(3,1fr);gap:8px}.kv div{background:var(--soft);border:1px solid var(--line);border-radius:8px;padding:8px 10px}.kv span{display:block;color:var(--muted);font-size:12px}
.tablewrap{overflow:auto;max-height:520px;border:1px solid var(--line);border-radius:10px}table{width:100%;border-collapse:collapse}
th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #1d2838}th{position:sticky;top:0;background:#162132;color:#a9b8cc;font-size:12px}
.msg{padding:10px 12px;border-radius:8px;margin-bottom:12px;display:none}.msg.show{display:block}.msg.ok{background:#102b1c;color:var(--ok)}.msg.err{background:#3a141a;color:#fca5a5}
.modal{position:fixed;inset:0;background:#000b;display:none;align-items:center;justify-content:center;z-index:20}.modal.show{display:flex}
.box{width:min(560px,92vw);background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:18px}.results{max-height:280px;overflow:auto;margin-top:10px;border:1px solid var(--line);border-radius:8px}
.result{display:flex;justify-content:space-between;gap:10px;align-items:center;padding:8px 10px;border-bottom:1px solid #1d2838}.empty{padding:28px;text-align:center;color:var(--muted)}
.login{max-width:360px;margin:12vh auto;padding:24px}.seg{display:flex;gap:6px;flex-wrap:wrap}.seg button.on{background:var(--accent2)}
pre{white-space:pre-wrap;word-break:break-all;font:12px/1.4 Consolas,monospace;margin:0;max-height:70vh;overflow:auto}
@media(max-width:900px){.shell,.two{grid-template-columns:1fr}.grid,.kv{grid-template-columns:repeat(2,1fr)}header{flex-wrap:wrap;height:auto;padding:10px}}
</style></head><body>
<header><div class="brand">Anti<b>Revival</b> <span class="muted" style="font-weight:500;font-size:13px">FIFA 20 Admin</span></div>
<nav id="nav" style="display:none"><button data-page="dashboard">Dashboard</button><button data-page="clubs">Players / Clubs</button><button data-page="matches">Matches</button>
<div class="drop" id="opsDrop"><button id="opsBtn" onclick="document.getElementById('opsDrop').classList.toggle('open')">Operations &#9662;</button><div class="menu">
<button data-page="packs">Packs</button><button data-page="sbcs">SBCs</button><button data-page="objectives">Objectives</button><button data-page="promos">Promos</button><button data-page="cards">Cards</button><button data-page="settings">Match settings</button><button data-page="access">Access &amp; maintenance</button><button data-page="logs">Logs</button><button data-page="audit">Admin log</button></div></div></nav>
<div class="grow"></div><span id="who" class="muted"></span><button id="out" style="display:none" onclick="signOut()">Sign out</button></header>
<div id="login" class="panel login" style="display:none"><h2>Sign in</h2><p class="muted">Only the server owner's administrator account can sign in.</p>
<input id="lname" placeholder="Name" style="width:100%;margin-bottom:8px"><input id="lpass" type="password" placeholder="Password" style="width:100%;margin-bottom:12px">
<button class="primary" style="width:100%" onclick="signIn()">Sign in</button><div id="lerr" class="msg err" style="margin:10px 0 0"></div></div>
<main id="main" style="display:none"><div id="flash" class="msg"></div><div id="view"></div></main>
<div id="addModal" class="modal"><div class="box"><h2>Add player card</h2><div class="row"><input id="playerSearch" class="grow" placeholder="Name / resource ID / rating"><button class="primary" onclick="searchPlayers()">Search</button></div>
<label class="row" style="margin-top:10px"><input id="untradeable" type="checkbox" style="width:auto"> Untradeable</label><div id="playerResults" class="results"></div><div class="row" style="justify-content:flex-end;margin-top:12px"><button onclick="closeAdd()">Close</button></div></div></div>
<script>
let page='dashboard',selected=null,packs=[];
const $=id=>document.getElementById(id);
async function api(path,opt={}){opt.headers=Object.assign({},opt.headers||{});if(opt.body&&typeof opt.body!=='string'){opt.headers['Content-Type']='application/json';opt.body=JSON.stringify(opt.body)}opt.credentials='same-origin';const r=await fetch(path,opt);let d={};try{d=await r.json()}catch{}if(r.status===401&&path!=='/api/login'){showLogin();throw new Error('Sign in first.')}if(!r.ok)throw new Error(d.error||('HTTP '+r.status));return d}
const post=(p,b)=>api(p,{method:'POST',body:b||{}});
function esc(v){return String(v??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))}
function num(v){return (v===undefined||v===null)?'-':Number(v).toLocaleString()}
function when(t){return t?new Date(t*1000).toLocaleString():''}
function flash(t,ok=true){const e=$('flash');e.className='msg show '+(ok?'ok':'err');e.textContent=t;clearTimeout(flash.t);flash.t=setTimeout(()=>e.className='msg',6000)}
async function act(fn,done){try{const m=await fn();if(m)flash(m);if(done)await done()}catch(e){flash(e.message,false)}}
function showLogin(){$('main').style.display='none';$('nav').style.display='none';$('out').style.display='none';$('login').style.display='block';$('who').textContent=''}
function showApp(name){$('login').style.display='none';$('nav').style.display='';$('out').style.display='';$('main').style.display='';$('who').textContent=name;go(location.hash.slice(1)||'dashboard')}
async function signIn(){const e=$('lerr');e.className='msg err';try{const d=await post('/api/login',{name:$('lname').value,password:$('lpass').value});$('lpass').value='';await boot();showApp(d.name)}catch(x){e.textContent=x.message;e.className='msg err show'}}
async function signOut(){try{await post('/api/logout')}catch{}showLogin()}
document.querySelectorAll('[data-page]').forEach(b=>b.onclick=()=>{$('opsDrop').classList.remove('open');go(b.dataset.page)});
function go(p){page=p;location.hash=p;document.querySelectorAll('nav [data-page]').forEach(b=>b.classList.toggle('on',b.dataset.page===p));$('opsBtn').classList.toggle('on',['packs','sbcs','objectives','promos','cards','settings','access','logs','audit'].includes(p));
 ({dashboard,clubs,matches,packs:packsPage,sbcs:sbcsPage,objectives:objectivesPage,promos:promosPage,cards:cardsPage,settings,access,logs,audit}[p]||dashboard)().catch(e=>flash(e.message,false))}
async function boot(){try{packs=(await api('/api/packs')).packs}catch{}}
const TIMES=[['default','Game default'],['day','Day'],['night','Night'],['random','Random (changes hourly)']];
const label=(list,v)=>(list.find(x=>x[0]===v)||list[0])[1];
async function dashboard(){const d=await api('/api/dashboard');const L=d.live;
$('view').innerHTML=`<div class="grid"><div class="stat">Clubs<b>${num(d.clubs)}</b></div><div class="stat">Online now<b>${num(d.online.length)}</b></div><div class="stat">Matches today<b>${num(d.matchesToday)}</b></div><div class="stat">Matches played<b>${num(d.matches)}</b></div></div>
<div class="two"><div class="panel pad"><h3>Live</h3><p class="muted">Online: ${d.online.map(esc).join(', ')||'nobody'}</p><p class="muted">Searching: ${L.searching.map(esc).join(', ')||'nobody'}</p>
${L.games.length?`<div class="tablewrap"><table><thead><tr><th>Game</th><th>Mode</th><th>State</th><th>Players</th></tr></thead><tbody>${L.games.map(g=>`<tr><td>${g.gameId}</td><td>${esc(g.mode)}</td><td>${esc(g.state)}</td><td>${g.players.map(esc).join(' vs ')}</td></tr>`).join('')}</tbody></table></div>`:'<p class="muted">No match in progress.</p>'}</div>
<div class="panel pad"><h3>Server</h3><div class="kv"><div><span>Status</span>${d.access.maintenance?'<span class="tag bad">Maintenance</span>':'<span class="tag on">Open</span>'}</div><div><span>Match speed</span>Fast</div><div><span>Time of day</span>${label(TIMES,d.matchSettings.timeOfDay)}</div><div><span>Player cap</span>${d.access.maxPlayers||'none'}</div><div><span>Blocked</span>${d.access.blockedNames.length}</div></div>
<h3 style="margin-top:16px">Recent admin actions</h3>${auditTable(d.recent)}</div></div>`}
async function clubs(){$('view').innerHTML=`<div class="shell"><aside class="panel pad"><div class="row"><input id="userSearch" class="grow" placeholder="Search name / club / persona"><button onclick="loadUsers()">Search</button></div><div id="users" class="users"></div></aside><section class="panel"><div id="detail" class="empty">Select a player.</div></section></div>`;
$('userSearch').addEventListener('keydown',e=>{if(e.key==='Enter')loadUsers()});await loadUsers();if(selected)await selectUser(selected)}
async function loadUsers(){const d=await api('/api/users?q='+encodeURIComponent($('userSearch').value||''));const root=$('users');root.innerHTML='';for(const u of d.users){const el=document.createElement('div');el.className='user'+(selected===u.persona_id?' active':'');el.innerHTML=`<div class="uhead"><span>${esc(u.display_name)}</span><span class="tag ${u.online?'on':''}">${u.online?'online':'offline'}</span></div><div class="muted">${esc(u.club_name)} · persona ${u.persona_id}${u.blocked?' · <span class="tag bad">blocked</span>':''}</div>`;el.onclick=()=>selectUser(u.persona_id);root.appendChild(el)}}
async function selectUser(pid){selected=pid;try{await loadUsers();const d=await api('/api/users/'+pid);const u=d.user,p=d.progress,r=p.rivals,c=p.champions;const det=$('detail');det.className='pad';
det.innerHTML=`<div class="row" style="justify-content:space-between"><div><h2>${esc(u.club_name)} <span class="muted" style="font-size:15px">${esc(u.club_abbr)}</span></h2><div class="muted">${esc(u.display_name)} · persona ${u.persona_id} · ${u.online?'online now':'offline'}</div></div>
<button class="${d.blocked?'':'danger'}" onclick="block(${!d.blocked})">${d.blocked?'Unblock sign-in':'Block sign-in'}</button></div>
<div class="grid" style="margin-top:14px"><div class="stat">Coins<b>${num(d.credits)}</b></div><div class="stat">Player cards<b>${d.players.length}</b></div><div class="stat">Unopened packs<b>${num(d.unopenedPacks)}</b></div><div class="stat">Season XP<b>${d.seasonXp===null?'not started':num(d.seasonXp)}</b></div></div>
<div class="section"><h3>Coins</h3><div class="row"><input id="coinValue" type="number" min="0" placeholder="amount" style="width:180px"><button class="primary" onclick="coins('set')">Set to</button><button onclick="coins('add')">Add</button><button onclick="coins('remove')">Remove</button></div></div>
<div class="section"><h3>Grant pack</h3><div class="row"><select id="packId" style="min-width:280px">${packs.map(k=>`<option value="${k.id}">${esc(k.name)}${k.store?'':k.reward?' (reward)':' (hidden)'}</option>`).join('')}</select><input id="packCount" type="number" min="1" max="50" value="1" style="width:90px"><button class="primary" onclick="grantPack()">Grant</button></div><p class="muted">Packs arrive in the club's unopened packs (Store → My Packs).</p></div>
<div class="section"><h3>Season XP</h3><div class="row"><input id="xpValue" type="number" min="1" placeholder="XP" style="width:160px"><button class="primary" onclick="grantXp()">Add XP</button></div></div>
<div class="section"><h3>Division Rivals</h3><div class="kv">${kv(r,{division:'Division',skillRating:'Skill rating',weeklyPoints:'Weekly points',weeklyGames:'Weekly games',weeklyWins:'Weekly wins',wins:'Wins',draws:'Draws',losses:'Losses'})}</div>
<div class="row" style="margin-top:10px"><label class="muted">Division</label><select id="rivDiv">${[1,2,3,4,5,6,7,8,9,10].map(n=>`<option ${n===(r.division||10)?'selected':''}>${n}</option>`).join('')}</select><label class="muted">Skill rating</label><input id="rivSkill" type="number" min="0" max="5000" value="${r.skillRating??1000}" style="width:110px"><button onclick="setRivals()">Save</button></div></div>
<div class="section"><h3>FUT Champions (Weekend League)</h3><div class="kv">${kv(c,{games:'Games this weekend',wins:'Wins',losses:'Losses',winStreak:'Win streak',bestWinStreak:'Best streak',careerWins:'Career wins',leaguesCompleted:'Leagues completed'})}</div></div>
<div class="section"><div class="row" style="justify-content:space-between"><h3 style="margin:0">Player cards</h3><button class="primary" onclick="openAdd()">Add player card</button></div><div style="margin-top:10px">${playerTable(d.players)}</div></div>`}catch(e){flash(e.message,false)}}
function kv(obj,labels){const keys=Object.keys(labels).filter(k=>obj[k]!==undefined);if(!keys.length)return '<div class="muted" style="grid-column:1/-1;background:none;border:0">No matches played yet.</div>';return keys.map(k=>`<div><span>${labels[k]}</span>${num(obj[k])}</div>`).join('')}
function playerTable(ps){if(!ps.length)return '<div class="empty">No player cards.</div>';return `<div class="tablewrap"><table><thead><tr><th>Name</th><th>Rating</th><th>Pos</th><th>Resource</th><th>Pile</th><th></th></tr></thead><tbody>${ps.map(p=>`<tr><td>${esc(p.name||('Resource '+p.resourceId))}</td><td>${p.rating}</td><td>${esc(p.position)}</td><td>${p.resourceId}</td><td>${esc(p.pile)}${p.untradeable?' · untradeable':''}</td><td><button class="danger" onclick="removePlayer(${p.id},'${esc(p.name).replace(/'/g,'')}')">Remove</button></td></tr>`).join('')}</tbody></table></div>`}
const again=()=>selectUser(selected);
function coins(mode){const v=parseInt($('coinValue').value,10);if(!(v>=0)){flash('Enter a whole number of coins.',false);return}act(async()=>'Coins now '+num((await post('/api/users/'+selected+'/coins',mode==='set'?{set:v}:{delta:mode==='add'?v:-v})).credits),again)}
function grantPack(){const id=parseInt($('packId').value,10),n=parseInt($('packCount').value,10)||1;act(async()=>{const d=await post('/api/users/'+selected+'/packs',{packId:id,count:n});return `Granted ${n} × ${d.pack}`},again)}
function grantXp(){const v=parseInt($('xpValue').value,10);act(async()=>'Season XP now '+num((await post('/api/users/'+selected+'/xp',{add:v})).xp),again)}
function setRivals(){act(async()=>{await post('/api/users/'+selected+'/rivals',{division:parseInt($('rivDiv').value,10),skillRating:parseInt($('rivSkill').value,10)});return 'Rivals saved'},again)}
function block(on){if(on&&!confirm('Block this account from signing in to your host?'))return;act(async()=>{await post('/api/users/'+selected+'/access',{blocked:on});return on?'Blocked: new sign-ins are refused':'Unblocked'},again)}
function openAdd(){$('addModal').classList.add('show');$('playerSearch').focus()}function closeAdd(){$('addModal').classList.remove('show')}
async function searchPlayers(){try{const d=await api('/api/players?q='+encodeURIComponent($('playerSearch').value||''));$('playerResults').innerHTML=d.players.map(p=>`<div class="result"><div><b>${esc(p.name)}</b> <span class="muted">${p.rating} ${esc(p.position)} · ${p.resourceId}</span></div><button class="primary" onclick="addPlayer(${p.resourceId})">Add</button></div>`).join('')||'<div class="empty">No players found.</div>'}catch(e){flash(e.message,false)}}
function addPlayer(rid){act(async()=>{const d=await post('/api/users/'+selected+'/players',{resourceId:rid,untradeable:$('untradeable').checked});closeAdd();return 'Player added: '+(d.player.name||d.player.resourceId)},again)}
function removePlayer(iid,name){if(!confirm('Remove '+name+' from this club?'))return;act(async()=>{await api('/api/users/'+selected+'/players/'+iid,{method:'DELETE'});return 'Player removed'},again)}
async function matches(){const d=await api('/api/matches');$('view').innerHTML=`<div class="panel pad"><h2>Matches</h2><p class="muted">Online matches played on this host, newest first.</p>${d.matches.length?`<div class="tablewrap" style="max-height:none"><table><thead><tr><th>Time</th><th>Mode</th><th>Home</th><th>Score</th><th>Away</th><th>Left early</th><th>Game</th></tr></thead><tbody>${d.matches.map(m=>`<tr><td>${when(m.at)}</td><td>${esc(m.mode)}</td><td>${esc(m.home)}</td><td><b>${esc(m.score)}</b></td><td>${esc(m.away)}</td><td>${esc(m.leaver)}</td><td>${m.gameId}</td></tr>`).join('')}</tbody></table></div>`:'<div class="empty">No online matches yet.</div>'}</div>`
+`<div class="panel pad"><h2>Leavers</h2><p class="muted">Players who left an online match. Two early leaves (minute 1-9) within an hour bar online searches for 1 hour, then 24 hours, then until you lift it.</p>${d.penalties.length?`<div class="tablewrap" style="max-height:none"><table><thead><tr><th>Player</th><th>Offence</th><th>Since</th><th>Until</th><th></th></tr></thead><tbody>${d.penalties.map(p=>`<tr><td>${esc(p.name)}</td><td>${p.offence}</td><td>${when(p.startedAt)}</td><td>${p.liftedAt?'lifted':p.until?when(p.until):'until lifted'}</td><td>${p.active?`<button class="btn" onclick="liftBan(${p.personaId})">Lift</button>`:''}</td></tr>`).join('')}</tbody></table></div>`:'<div class="empty">No search bans.</div>'}${d.leaves.length?`<div class="tablewrap" style="max-height:none;margin-top:12px"><table><thead><tr><th>Time</th><th>Left</th><th>Opponent</th><th>Mode</th><th>Minute</th><th>Early</th></tr></thead><tbody>${d.leaves.map(l=>`<tr><td>${when(l.at)}</td><td>${esc(l.leaverName)}</td><td>${esc(l.stayerName)}</td><td>${esc(l.mode)}</td><td>${l.minute}'</td><td>${l.early?'yes':''}</td></tr>`).join('')}</tbody></table></div>`:'<div class="empty">No leaves recorded.</div>'}</div>`}
async function liftBan(pid){if(!confirm('Lift this player\'s search ban?'))return;await post('/api/leavers/'+pid+'/lift',{});matches()}
async function packsPage(){await boot();const store=packs.filter(k=>!k.reward);
$('view').innerHTML=`<div class="panel pad"><h2>Packs</h2><p class="muted">The FIFA 20 Store, as FIFA 21's panel sets it: which packs are on sale and their price in coins. A pack taken off sale still opens from a club's My Packs. Reward packs (SBCs, Rivals, FUT Champions) are granted from Players / Clubs.</p>
<div class="tablewrap" style="max-height:none"><table><thead><tr><th>Pack</th><th>On sale</th><th>Price (coins)</th><th></th></tr></thead><tbody>${store.map(k=>`<tr><td><b>${esc(k.name)}</b><div class="muted">${esc(k.bio)}</div></td>
<td><input type="checkbox" style="width:auto" id="on${k.id}" ${k.store?'checked':''}></td><td><input id="pr${k.id}" type="number" min="0" step="100" value="${k.price}" style="width:130px"></td>
<td><button onclick="savePack(${k.id})">Save</button></td></tr>`).join('')}</tbody></table></div></div>`}
function savePack(id){act(async()=>{const d=await post('/api/packs/'+id,{enabled:$('on'+id).checked,price:parseInt($('pr'+id).value,10)||0});return `${d.pack.name}: ${d.pack.store?'on sale':'off sale'}, ${num(d.pack.price)} coins`},packsPage)}
function toggleTable(title,intro,rows,cols,kind,field,idKey='id'){
$('view').innerHTML=`<div class="panel pad"><h2>${title}</h2><p class="muted">${intro}</p><div class="tablewrap" style="max-height:none"><table><thead><tr>${cols.map(c=>`<th>${c[0]}</th>`).join('')}<th>${field==='inPacks'?'In packs':'On'}</th></tr></thead><tbody>${rows.map(r=>`<tr>${cols.map(c=>`<td>${esc(c[1](r))}</td>`).join('')}<td><input type="checkbox" style="width:auto" ${r[field]?'checked':''} onchange="setContent('${kind}',${r[idKey]},'${field}',this.checked)"></td></tr>`).join('')}</tbody></table></div></div>`}
function setContent(kind,id,field,on){act(async()=>{await post('/api/content/'+kind+'/'+id,{[field]:on});return `Saved: ${on?'on':'off'}`})}
async function sbcsPage(){const d=await api('/api/content/sbcs');toggleTable('SBCs','Which Squad Building Challenges FIFA 20 shows, as FIFA 21\'s panel sets them. A set switched off leaves the SBC screen; completions are kept.',d.rows,[['SBC',r=>r.name],['Category',r=>r.category],['Challenges',r=>r.challenges]],'sbcs','enabled')}
async function objectivesPage(){const d=await api('/api/content/objectives');toggleTable('Objectives','Which Season Objective groups FIFA 20 shows. A group switched off leaves the Objectives screen; progress and claims are kept.',d.rows,[['Group',r=>r.name],['About',r=>r.description],['Objectives',r=>r.objectives]],'objectives','enabled')}
async function promosPage(){const d=await api('/api/content/promos');toggleTable('Promos','Which promo families packs can draw (by rarity). A family switched off is never drawn from a pack; cards clubs own are kept.',d.rows,[['Rarity',r=>r.rareflag],['Cards, for example',r=>r.examples.join(' · ')]],'promos','enabled','rareflag')}
async function cardsPage(){$('view').innerHTML=`<div class="panel pad"><div class="row"><input id="cardQ" class="grow" placeholder="Card name or resource ID"><button class="primary" onclick="cardsSearch()">Search</button></div><p class="muted">Keep a card out of every pack and pick (it stays in clubs that own it).</p><div id="cardRows"></div></div>`;$('cardQ').addEventListener('keydown',e=>{if(e.key==='Enter')cardsSearch()})}
async function cardsSearch(){const q=$('cardQ').value||'';const d=await api('/api/content/cards?q='+encodeURIComponent(q));toggleTable('Cards','Keep a card out of every pack and pick (it stays in clubs that own it).',d.rows,[['Card',r=>r.name],['Rating',r=>r.rating],['Rarity',r=>r.rareflag],['Resource',r=>r.resourceId]],'cards','inPacks','resourceId');$('view').insertAdjacentHTML('afterbegin',`<div class="panel pad"><div class="row"><input id="cardQ" class="grow" value="${esc(q)}" placeholder="Card name or resource ID"><button class="primary" onclick="cardsSearch()">Search</button></div></div>`);$('cardQ').addEventListener('keydown',e=>{if(e.key==='Enter')cardsSearch()})}
async function settings(){const s=await api('/api/match-settings');const seg=(id,list,cur)=>`<div class="seg" id="${id}">${list.map(([v,l])=>`<button class="${v===cur?'on':''}" data-v='${JSON.stringify(v)}'>${l}</button>`).join('')}</div>`;
$('view').innerHTML=`<div class="panel pad"><h2>Match settings</h2><p class="muted">Applies to the next online matches on this host (Division Rivals, FUT Champions and Friendlies). Both players get the same setting. Match speed is always Fast.</p>
<div class="section"><h3>Time of day</h3><p class="muted">Every online FUT match (Rivals, FUT Champions, Friendlies); each player's Anti Revival applies it to FIFA 20 at every match.</p>${seg('tod',TIMES,s.timeOfDay)}</div>
<div class="section"><h3>Match coins</h3><p class="muted">Paid to each player after every online match (Rivals, FUT Champions, Friendlies), also when the opponent left.</p><div class="row">${[['coinsWin','Win'],['coinsDraw','Draw'],['coinsLoss','Loss']].map(([k,l])=>`<label>${l} <input id="${k}" type="number" min="0" max="1000000" step="100" value="${s[k]}" style="width:110px"></label>`).join(' ')} <button class="btn" id="saveCoins">Save coins</button></div></div></div>`;
$('saveCoins').onclick=()=>act(async()=>{const b={};for(const k of ['coinsWin','coinsDraw','coinsLoss'])b[k]=parseInt($(k).value,10)||0;await post('/api/match-settings',b);return 'Match coins saved'},settings);
for(const [id,key] of [['tod','timeOfDay']])$(id).querySelectorAll('button').forEach(b=>b.onclick=()=>act(async()=>{await post('/api/match-settings',{[key]:JSON.parse(b.dataset.v)});return 'Saved: '+b.textContent},settings))}
async function access(){const a=await api('/api/access');$('view').innerHTML=`<div class="two" style="margin-top:0"><div class="panel pad"><h2>Maintenance</h2><p class="muted">While on, only accounts on the bypass list can sign in (your own game on this PC always can).</p>
<label class="row"><input id="mOn" type="checkbox" style="width:auto" ${a.maintenance?'checked':''}> Maintenance on</label><textarea id="mMsg" rows="2" style="width:100%;margin-top:8px" placeholder="Message players see">${esc(a.maintenanceMessage)}</textarea>
<div class="row" style="margin-top:8px"><label class="muted">Player cap (0 = none)</label><input id="mCap" type="number" min="0" max="1000" value="${a.maxPlayers}" style="width:100px"></div>
<h3 style="margin-top:14px">Bypass list</h3><textarea id="mBypass" rows="3" style="width:100%" placeholder="account names, one per line">${esc(a.bypassNames.join('\n'))}</textarea>
<h3 style="margin-top:14px">Blocked accounts</h3><textarea id="mBlocked" rows="3" style="width:100%" placeholder="account names, one per line">${esc(a.blockedNames.join('\n'))}</textarea>
<div class="row" style="margin-top:10px"><button class="primary" onclick="saveAccess()">Save</button></div></div>
<div class="panel pad"><h2>Backup</h2><p class="muted">A consistent copy of every club and the account database, safe while the host runs. Saved under the host's runtime\\backups folder.</p><button class="primary" onclick="backup()">Back up now</button><p id="bkOut" class="muted"></p></div></div>`}
const lines=id=>$(id).value.split(/\n|,/).map(s=>s.trim()).filter(Boolean);
function saveAccess(){act(async()=>{await post('/api/access',{maintenance:$('mOn').checked,maintenanceMessage:$('mMsg').value,maxPlayers:parseInt($('mCap').value,10)||0,bypassNames:lines('mBypass'),blockedNames:lines('mBlocked')});return 'Access saved'},access)}
function backup(){act(async()=>{const d=await post('/api/backup');$('bkOut').textContent=`${d.databases} databases copied to ${d.folder}`;return 'Backup done'})}
async function logs(){$('view').innerHTML=`<div class="panel pad"><div class="row"><h2 class="grow">Host log</h2><input id="logQ" placeholder="filter (e.g. ERROR, a name, a path)" style="width:320px"><button onclick="loadLogs()">Refresh</button></div><pre id="logOut" class="muted" style="margin-top:12px"></pre></div>`;$('logQ').addEventListener('keydown',e=>{if(e.key==='Enter')loadLogs()});await loadLogs()}
async function loadLogs(){const d=await api('/api/logs?n=400&q='+encodeURIComponent($('logQ').value||''));$('logOut').textContent=d.lines.join('\n')||'Nothing matches.';$('logOut').scrollTop=1e9}
function auditTable(rows){return rows.length?`<div class="tablewrap"><table><thead><tr><th>Time</th><th>By</th><th>Action</th><th>Player</th><th>Result</th><th>Detail</th></tr></thead><tbody>${rows.map(r=>`<tr><td>${when(r.timestamp)}</td><td>${esc(r.actor||'kevin')}</td><td>${esc(r.action)}</td><td>${esc(r.clubName||(r.personaId||''))}</td><td>${esc(r.result||'ok')}</td><td>${esc(r.detail||'')}</td></tr>`).join('')}</tbody></table></div>`:'<div class="empty">No activity yet.</div>'}
async function audit(){const d=await api('/api/audit');$('view').innerHTML=`<div class="panel pad"><h2>Admin log</h2><p class="muted">Every change and sign-in, newest first.</p>${auditTable(d.rows)}</div>`}
for(const [id,fn] of [['playerSearch',searchPlayers],['lpass',signIn]])$(id).addEventListener('keydown',e=>{if(e.key==='Enter')fn()});
document.addEventListener('click',e=>{if(!$('opsDrop').contains(e.target))$('opsDrop').classList.remove('open')});
(async()=>{try{const d=await api('/api/session');await boot();showApp(d.name)}catch{showLogin()}})();
</script></body></html>'''


class AdminHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = "AntiRevivalAdmin20/1.0"

    @property
    def ctx(self) -> AdminContext:
        return self.server.admin_context  # type: ignore[attr-defined]

    def log_message(self, fmt: str, *args: Any) -> None:
        log.info("ADMIN %s - %s", self.client_address[0], fmt % args)

    def _cookie(self) -> str | None:
        for part in str(self.headers.get("Cookie", "")).split(";"):
            name, _, value = part.strip().partition("=")
            if name == _COOKIE:
                return value
        return None

    def _remote(self) -> bool:
        supplied = str(self.headers.get("X-AR-Remote-Admin", ""))
        return bool(supplied) and hmac.compare_digest(supplied.encode(), self.ctx.remote_token.encode())

    def _authorized(self) -> bool:
        if self._remote():
            return True
        if self.ctx.owner.valid(self._cookie(), time.time()):
            return True
        # The legacy bearer token (REFUT_ADMIN_TOKEN), when one was configured.
        expected = self.ctx.token.encode("utf-8")
        raw = str(self.headers.get("Authorization", ""))
        supplied = raw[7:].strip().encode("utf-8") if raw.lower().startswith("bearer ") else b""
        return bool(expected and supplied and hmac.compare_digest(expected, supplied))

    def _refusal(self) -> str | None:
        """Loopback only, a loopback Host (DNS rebinding) and same-origin writes (cross-site requests)."""
        if not str(self.client_address[0]) in ("127.0.0.1", "::1", "::ffff:127.0.0.1"):
            return "Private loopback connection required."
        host = str(self.headers.get("Host", "")).rsplit(":", 1)[0].strip("[]").lower()
        if host not in ("127.0.0.1", "localhost", "::1"):
            return "Unexpected Host header."
        site = str(self.headers.get("Sec-Fetch-Site", ""))
        if site and site not in ("same-origin", "none"):
            return "Cross-site request refused."
        origin = str(self.headers.get("Origin", ""))
        if origin and urllib.parse.urlsplit(origin).netloc.lower() != str(self.headers.get("Host", "")).lower():
            return "Cross-origin request refused."
        return None

    def _send(self, status: int, body: bytes, content_type: str = "application/json; charset=utf-8",
              extra: dict[str, str] | None = None) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("X-Frame-Options", "DENY")
        self.send_header("Content-Security-Policy", "default-src 'self'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'")
        for name, value in (extra or {}).items():
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(body)

    def _json(self, status: int, value: Any, extra: dict[str, str] | None = None) -> None:
        self._send(status, _json_bytes(value), extra=extra)

    def _read_json(self) -> dict[str, Any]:
        try:
            length = int(self.headers.get("Content-Length", "0") or 0)
        except ValueError:
            raise ValueError("invalid Content-Length")
        if length < 0 or length > 64 * 1024:
            raise ValueError("request body too large")
        raw = self.rfile.read(length) if length else b"{}"
        try:
            value = json.loads(raw.decode("utf-8"))
        except Exception as exc:
            raise ValueError("invalid JSON") from exc
        if not isinstance(value, dict):
            raise ValueError("JSON object required")
        return value

    def _user_or_404(self, pid: int) -> dict[str, Any] | None:
        user = _find_user(self.ctx, pid)
        if user is None:
            self._json(404, {"error": "player not found"})
        return user

    def _route(self) -> None:
        _ACTOR.name = ("kevin (remote) from " + str(self.headers.get("X-AR-Remote-Sender", ""))[:45]) if self._remote() else ""
        parsed = urllib.parse.urlsplit(self.path)
        path = parsed.path.rstrip("/") or "/"
        refused = self._refusal()
        if refused:
            self._json(403, {"error": refused})
            return
        if path == "/" and self.command == "GET":
            self._send(200, _ADMIN_HTML.encode("utf-8"), "text/html; charset=utf-8")
            return
        if path == "/api/health":
            self._json(200, {"ok": True, "service": "AntiRevival FIFA 20 Admin"})
            return
        if not path.startswith("/api/"):
            self._json(404, {"error": "not found"})
            return
        if self.command == "POST" and path == "/api/login":
            try:
                body = self._read_json()
            except ValueError as exc:
                self._json(400, {"error": str(exc)})
                return
            name = body.get("name") or body.get("username")
            token, error, status = self.ctx.owner.sign_in(name, body.get("password"), time.time())
            if token is None:
                _admin_audit(self.ctx, "SIGN_IN", result="refused", detail=f"name={str(name or '')[:40]}")
                self._json(status, {"error": error})
                return
            _admin_audit(self.ctx, "SIGN_IN", detail=_OWNER_NAME)
            self._json(200, {"ok": True, "name": _OWNER_NAME}, {
                "Set-Cookie": f"{_COOKIE}={token}; Path=/; HttpOnly; SameSite=Strict; Max-Age={_SESSION_SECONDS}"})
            return
        if self.command == "POST" and path == "/api/logout":
            self.ctx.owner.sign_out(self._cookie())
            self._json(200, {"ok": True}, {"Set-Cookie": f"{_COOKIE}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0"})
            return
        if not self._authorized():
            self._json(401, {"error": "Sign in first."})
            return
        if self.command not in ("GET", "HEAD") and not str(self.headers.get("Content-Type", "")).lower().startswith("application/json") \
                and self.command != "DELETE":
            self._json(400, {"error": "Send Content-Type: application/json."})
            return

        try:
            if self.command == "GET" and path == "/api/session":
                self._json(200, {"ok": True, "name": _OWNER_NAME})
                return
            if self.command == "GET" and path == "/api/users":
                q = urllib.parse.parse_qs(parsed.query).get("q", [""])[0]
                blocked = set(_access(self.ctx)["blockedNames"])
                users = _search_users(self.ctx, q)
                for row in users:
                    row["blocked"] = str(row.get("display_name") or "").lower() in blocked
                self._json(200, {"users": users})
                return
            if self.command == "GET" and path == "/api/dashboard":
                self._json(200, _dashboard(self.ctx))
                return
            if self.command == "GET" and path == "/api/matches":
                self._json(200, {"matches": _matches(self.ctx), **_leavers(self.ctx)})
                return
            m = re.fullmatch(r"/api/leavers/(\d+)/lift", path)
            if m and self.command == "POST":
                lifted = LEAVERS.lift(self.ctx.repository, int(m.group(1)))
                _admin_audit(self.ctx, "LIFT_LEAVER_BAN", detail=f"persona={m.group(1)} lifted={lifted}")
                self._json(200, {"ok": True, "lifted": lifted})
                return
            if path == "/api/access":
                if self.command == "POST":
                    value = _save_access(self.ctx, self._read_json())
                    _admin_audit(self.ctx, "ACCESS", detail=f"maintenance={value['maintenance']} cap={value['maxPlayers']} "
                                                            f"blocked={len(value['blockedNames'])} bypass={len(value['bypassNames'])}")
                    self._json(200, value)
                else:
                    self._json(200, _access(self.ctx))
                return
            if path == "/api/match-settings":
                if self.command == "POST":
                    value = _save_match_settings(self.ctx, self._read_json())
                    _admin_audit(self.ctx, "MATCH_SETTINGS", detail=f"timeOfDay={value['timeOfDay']}")
                    self._json(200, value)
                else:
                    self._json(200, _match_settings(self.ctx))
                return
            if self.command == "POST" and path == "/api/backup":
                result = _backup(self.ctx)
                _admin_audit(self.ctx, "BACKUP", detail=result["folder"])
                self._json(200, result)
                return
            if self.command == "GET" and path == "/api/logs":
                qs = urllib.parse.parse_qs(parsed.query)
                self._json(200, {"lines": _log_tail(self.ctx, qs.get("q", [""])[0], int(qs.get("n", ["300"])[0] or 300))})
                return
            if self.command == "GET" and path == "/api/packs":
                self._json(200, {"packs": _pack_rows(self.ctx)})
                return
            m = re.fullmatch(r"/api/content/(sbcs|objectives|promos|cards)(?:/(\d+))?", path)
            if m:
                kind, key = m.group(1), m.group(2)
                name = {"sbcs": "sbc", "objectives": "objective", "promos": "promo", "cards": "card"}[kind]
                if self.command == "POST" and key:
                    change = self._read_json()
                    field_name, value = ("packs", _flag(change, "inPacks")) if kind == "cards" else ("enabled", _flag(change, "enabled"))
                    _set_override(self.ctx, name, key, field_name, value)
                    _admin_audit(self.ctx, "CONTENT", detail=f"{kind} {key}: {field_name}={value}")
                    self._json(200, {"id": int(key), field_name: value})
                    return
                if self.command == "GET" and not key:
                    qs = urllib.parse.parse_qs(parsed.query)
                    rows = {"sbcs": lambda: _sbc_rows(self.ctx), "objectives": lambda: _objective_rows(self.ctx),
                            "promos": lambda: _promo_rows(self.ctx),
                            "cards": lambda: _card_rows(self.ctx, qs.get("q", [""])[0])}[kind]()
                    self._json(200, {"rows": rows})
                    return
            m = re.fullmatch(r"/api/packs/(\d+)", path)
            if m and self.command == "POST":
                row = _save_pack(self.ctx, int(m.group(1)), self._read_json())
                _admin_audit(self.ctx, "PACK", detail=f"{row['name']}: {'on sale' if row['store'] else 'off sale'}, {row['price']} coins")
                self._json(200, {"pack": row})
                return
            if self.command == "GET" and path == "/api/audit":
                self._json(200, {"rows": _audit_tail(self.ctx)})
                return

            m = re.fullmatch(r"/api/users/(\d+)", path)
            if m and self.command == "GET":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                state = _state_for_user(self.ctx, user)
                counts = state.unopened_pack_counts() if hasattr(state, "unopened_pack_counts") else {}
                self._json(200, {"user": user, "credits": int(state.credits()), "players": _list_player_items(self.ctx, user),
                                 "unopenedPacks": int(sum(counts.values())), "progress": _progress(state),
                                 "seasonXp": _season_xp(state),
                                 "blocked": str(user["display_name"]).lower() in _access(self.ctx)["blockedNames"]})
                return

            m = re.fullmatch(r"/api/users/(\d+)/(access|xp|rivals)", path)
            if m and self.command == "POST":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                body = self._read_json()
                name = str(user["display_name"]).lower()
                if m.group(2) == "access":
                    blocked = set(_access(self.ctx)["blockedNames"])
                    (blocked.add if bool(body.get("blocked")) else blocked.discard)(name)
                    _save_access(self.ctx, {"blockedNames": sorted(blocked)})
                    _admin_audit(self.ctx, "BLOCKED" if body.get("blocked") else "UNBLOCKED", user=user)
                    self._json(200, {"ok": True, "blocked": name in blocked})
                    return
                state = _state_for_user(self.ctx, user)
                if m.group(2) == "xp":
                    xp = _grant_season_xp(state, int(body.get("add", 0) or 0))
                    _admin_audit(self.ctx, "SEASON_XP", user=user, detail=f"+{int(body.get('add', 0))} -> {xp}")
                    self._json(200, {"ok": True, "xp": xp})
                    return
                progress = _set_rivals(state, body)
                _admin_audit(self.ctx, "RIVALS", user=user,
                             detail=f"division={progress.get('division')} skill={progress.get('skillRating')}")
                self._json(200, {"ok": True, "rivals": progress})
                return

            if self.command == "GET" and path == "/api/players":
                qs = urllib.parse.parse_qs(parsed.query)
                q = qs.get("q", [""])[0]
                limit = max(1, min(200, int(qs.get("limit", ["80"])[0] or 80)))
                self._json(200, {"players": _search_players(self.ctx, q, limit)})
                return

            m = re.fullmatch(r"/api/users/(\d+)/coins", path)
            if m and self.command == "POST":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                body = self._read_json()
                state = _state_for_user(self.ctx, user)
                before = int(state.credits())
                if "set" in body:
                    target = int(body["set"])
                    if not 0 <= target <= _MAX_COINS:
                        raise ValueError(f"coins must be 0 to {_MAX_COINS:,}")
                    after = int(state.add_credits(target - before))
                elif "delta" in body:
                    delta = int(body["delta"])
                    if abs(delta) > _MAX_COINS or before + delta > _MAX_COINS:
                        raise ValueError(f"coins must stay within 0 to {_MAX_COINS:,}")
                    after = int(state.add_credits(delta))
                else:
                    raise ValueError("send set or delta")
                _admin_audit(self.ctx, "COINS", user=user, detail=f"{before} -> {after}")
                self._json(200, {"ok": True, "credits": after})
                return

            m = re.fullmatch(r"/api/users/(\d+)/packs", path)
            if m and self.command == "POST":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                body = self._read_json()
                pack_id, count = int(body.get("packId", 0) or 0), int(body.get("count", 1) or 1)
                pack = next((p for p in _pack_rows(self.ctx) if p["id"] == pack_id), None)
                if pack is None:
                    raise ValueError("unknown pack")
                if not 1 <= count <= _MAX_PACK_GRANT:
                    raise ValueError(f"count must be 1 to {_MAX_PACK_GRANT}")
                state = _state_for_user(self.ctx, user)
                for _ in range(count):
                    state.grant_unopened_pack(pack_id)
                _admin_audit(self.ctx, "PACK_GRANTED", user=user, detail=f"{count} x {pack['name']} ({pack_id})")
                self._json(200, {"ok": True, "pack": pack["name"], "count": count})
                return

            m = re.fullmatch(r"/api/users/(\d+)/players", path)
            if m and self.command == "POST":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                body = self._read_json()
                rid = int(body.get("resourceId", 0) or 0)
                if rid <= 0 or not self.ctx.player_meta(rid):
                    self._json(400, {"error": "unknown FIFA 20 player resource ID"})
                    return
                state = _state_for_user(self.ctx, user)
                item = state.make_player_item(rid, "club")
                if bool(body.get("untradeable", False)):
                    updated = state.update_item_fields(int(item["id"]), {"untradeable": True})
                    if updated:
                        item = updated
                meta = self.ctx.player_meta(rid) or {}
                merged = dict(item)
                if not merged.get("name"):
                    merged["name"] = meta.get("name") or meta.get("commonName") or ""
                _admin_audit(self.ctx, "PLAYER_ADDED", user=user, item_id=int(item["id"]), resource_id=rid)
                self._json(201, {"ok": True, "player": _item_display(merged)})
                return

            m = re.fullmatch(r"/api/users/(\d+)/players/(\d+)", path)
            if m and self.command == "DELETE":
                user = self._user_or_404(int(m.group(1)))
                if user is None:
                    return
                item_id = int(m.group(2))
                state = _state_for_user(self.ctx, user)
                item = state.get_item(item_id)
                if item is None or str(item.get("itemType", "")).lower() != "player":
                    self._json(404, {"error": "owned player item not found"})
                    return
                refs = _squad_references(state, item_id)
                if refs:
                    names = ", ".join(str(r["name"]) for r in refs[:5])
                    _admin_audit(self.ctx, "PLAYER_REMOVED", user=user, item_id=item_id,
                                 resource_id=int(item.get("resourceId", 0) or 0), result="blocked",
                                 detail=f"referenced by squad(s): {names}")
                    self._json(409, {"error": f"player is currently used in squad(s): {names}", "squads": refs})
                    return
                if not state.delete_item(item_id):
                    self._json(404, {"error": "owned player item not found"})
                    return
                _admin_audit(self.ctx, "PLAYER_REMOVED", user=user, item_id=item_id,
                             resource_id=int(item.get("resourceId", 0) or 0))
                self._json(200, {"ok": True})
                return

            # Club reset and account deletion are not offered (owner, 2026-10-15: clubs are never reset or deleted).
            self._json(404, {"error": "not found"})
        except (ValueError, TypeError) as exc:
            self._json(400, {"error": str(exc)})
        except LookupError as exc:
            self._json(404, {"error": str(exc)})
        except Exception:
            log.exception("Admin request failed method=%s path=%s", self.command, path)
            self._json(500, {"error": "admin operation failed; check the server log"})

    do_GET = _route
    do_POST = _route
    do_DELETE = _route


class AdminHTTPServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = False

    def __init__(self, address: tuple[str, int], ctx: AdminContext):
        super().__init__(address, AdminHandler)
        self.admin_context = ctx


def create_admin_server(*, bind_host: str, port: int, token: str = "", repository: Any,
                        state_registry: Any, data_dir: Path, player_db: dict[int, dict[str, Any]],
                        player_meta: Callable[[int], dict[str, Any]], matchmaking: Any,
                        session_manager: Any, blaze_registry: Any, bridge_registry: Any,
                        default_persona_id: int, audit_path: Path, packs: dict[str, Any] | None = None) -> AdminHTTPServer:
    cleaned_token = str(token or "").strip()
    if cleaned_token and len(cleaned_token) < 24:
        raise ValueError("REFUT_ADMIN_TOKEN must contain at least 24 characters")
    if str(bind_host) not in {"127.0.0.1", "::1", "localhost"}:
        raise ValueError("The FIFA 20 Admin Panel binds to loopback only")
    ctx = AdminContext(
        token=cleaned_token,
        repository=repository,
        state_registry=state_registry,
        data_dir=Path(data_dir),
        player_db=player_db,
        player_meta=player_meta,
        matchmaking=matchmaking,
        session_manager=session_manager,
        blaze_registry=blaze_registry,
        bridge_registry=bridge_registry,
        default_persona_id=int(default_persona_id),
        audit_path=Path(audit_path),
        packs=dict(packs or {}),
    )
    return AdminHTTPServer((str(bind_host), int(port)), ctx)
