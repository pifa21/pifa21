#!/usr/bin/env python3
"""Anti Revival accounts on the VPS (owner, 2026-11-02), for Anti Revival Tools: every account of both games across every
device, when each was last used and from where, when launchers were opened, and rename / delete / restore.

Installed as /usr/local/sbin/antirevival-accounts (run with sudo). Every command prints one JSON document.
    list                         both games: accounts, clubs, last session, sessions count
    launches [--days 7]          launcher starts (latest.json / accounts.json fetches) with the account that IP last played
    rename21 CLUB_ID NEW_NAME    a FIFA 21 club now belongs to the account NEW_NAME (its club, items and coins move with it)
    delete21-except A,B,...      every club except these accounts' is detached as delete21 does (one backup, one restart)
    delete21 CLUB_ID             detaches a FIFA 21 club from its account (kept, restorable with rename21); the name starts fresh
    rename20 ACCOUNT_ID NEW      FIFA 20: new user name and persona name
    delete20 ACCOUNT_ID          FIFA 20: account disabled and signed out (restore20 enables it again)
    restore20 ACCOUNT_ID
    cards                        FIFA 21 custom cards: in the live catalogue, clubs owning them, portrait served, disabled list
    launcher-add NAME / launcher-remove NAME   the names every launcher offers (downloads/launcher/accounts.json)
Each change backs up both databases first (antirevival-backup). FIFA 21 changes stop ar21-server for a few seconds, since the
server keeps open clubs in memory. Club data itself (items, coins, squads) is never changed or removed.
"""
import hashlib
import json
import re
import subprocess
import sys
import os
import time
from datetime import datetime, timezone

# Overridable for the self-test on a database copy (AR_ACCOUNTS_TEST=1: no backup, no service restart).
STATE = os.environ.get("AR_ACCOUNTS_STATE", "/opt/antirevival/fifa21/runtime/state")
NAMES, TEAMS = f"{STATE}/player-names.json", f"{STATE}/player-teams.json"
LAUNCHER_ACCOUNTS = os.environ.get("AR_ACCOUNTS_LAUNCHER", "/opt/antirevival/downloads/launcher/accounts.json")
DB21, DB20 = os.environ.get("AR_ACCOUNTS_DB21", "ar21"), os.environ.get("AR_ACCOUNTS_DB20", "antirevival20")
TEST = os.environ.get("AR_ACCOUNTS_TEST") == "1"
ACCOUNT = re.compile(r"[A-Za-z0-9_.-]{3,16}")


# ---- the FIFA 21 server's identities (PeerAccounts.IdentityOf, PlayerIdentity.Of)
def identity_of(account):
    number = int.from_bytes(hashlib.sha256(("anti-revival-account:" + account.lower()).encode()).digest()[:8], "big") % 10 ** 17
    return "7" + f"{number:017d}"


def ids_of(identity):
    d = hashlib.sha256(("project21:" + identity).encode("ascii")).digest()
    part = lambda o: 1_000_000_000 + int.from_bytes(d[o:o + 4], "big") % 1_000_000_000
    return part(0), part(4)            # persona, nucleus


def sql(db, query, *params):
    """Rows as dicts (psql json_agg); params are bound by psql variables, never pasted into the query."""
    args = ["sudo", "-u", "postgres", "psql", "-d", db, "-tAX", "-v", "ON_ERROR_STOP=1"]
    for i, p in enumerate(params):
        args += ["-v", f"p{i}={p}"]
    wrapped = f"SELECT coalesce(json_agg(t), '[]') FROM ({query}) t" if query.lstrip().upper().startswith("SELECT") else query
    out = subprocess.run(args, input=wrapped, capture_output=True, text=True)
    if out.returncode != 0:
        raise SystemExit(json.dumps({"ok": False, "error": out.stderr.strip()[-400:]}))
    text = out.stdout.strip()
    return json.loads(text) if text.startswith("[") else text


def read_json(path, default):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return default


def write_json(path, value):
    with open(path, "w", encoding="utf-8") as f:
        json.dump(value, f, indent=2, ensure_ascii=False)
    subprocess.run(["chown", "antirevival:antirevival", path], check=False)


def backup():
    if TEST:
        return
    subprocess.run(["/usr/local/sbin/antirevival-backup"], check=True, capture_output=True)


def iso(value):
    if value in (None, ""):
        return None
    if isinstance(value, (int, float)):
        return datetime.fromtimestamp(value, timezone.utc).isoformat(timespec="seconds")
    return str(value)


# ---- list
def list_accounts():
    names = read_json(NAMES, {})
    by_persona = {ids_of(i)[0]: (i, n) for i, n in names.items()}
    deleted = set()
    clubs = sql(DB21, "SELECT id, persona_id, display_name, created_at, credits FROM ultimateteam.clubs ORDER BY id")
    sessions = {s["discord_id"]: s for s in sql(DB21, """
        SELECT discord_id, max(connected_at) AS last, count(*) AS sessions,
               (array_agg(remote ORDER BY connected_at DESC))[1] AS remote
        FROM ultimateteam.player_sessions GROUP BY discord_id""")}
    session_by_persona = {}
    for identity, s in sessions.items():
        try:
            session_by_persona[ids_of(identity)[0]] = s
        except ValueError:
            pass
    fifa21 = []
    for c in clubs:
        identity, name = by_persona.get(c["persona_id"], (None, None))
        label = c["display_name"] or ""
        if label.startswith("~deleted~"):
            deleted.add(c["id"])
        s = session_by_persona.get(c["persona_id"], {})
        fifa21.append({"club": c["id"], "account": name, "persona": c["persona_id"], "display": label,
                       "kind": "deleted" if c["id"] in deleted else ("account" if name else "device"),
                       "created": iso(c["created_at"]), "lastSeen": iso(s.get("last")), "lastAddress": s.get("remote"),
                       "sessions": s.get("sessions", 0), "coins": c["credits"]})
    fifa20 = sql(DB20, """
        SELECT a.account_id, a.username, a.enabled, a.created_at, p.display_name, p.persona_id,
               (SELECT max(s.created_at) FROM public.sessions s WHERE s.account_id = a.account_id) AS last,
               (SELECT count(*) FROM public.sessions s WHERE s.account_id = a.account_id) AS sessions
        FROM public.accounts a LEFT JOIN public.personas p ON p.account_id = a.account_id ORDER BY a.created_at""")
    for a in fifa20:
        a["created_at"], a["last"] = iso(a["created_at"]), iso(a["last"])
    return {"ok": True, "fifa21": fifa21, "fifa20": fifa20, "launcherAccounts": read_json(LAUNCHER_ACCOUNTS, [])}


# ---- launches
LINE = re.compile(r'^(\S+) \S+ python3?\[\d+\]: (\d+\.\d+\.\d+\.\d+) - - \[[^\]]+\] "GET /launcher/(latest|accounts)\.json')


def launches(days):
    out = subprocess.run(["journalctl", "-u", "ar-downloads", "--since", f"-{days}d", "--no-pager", "-o", "short-iso"],
                         capture_output=True, text=True).stdout
    names = read_json(NAMES, {})
    sessions = sql(DB21, f"""SELECT discord_id, host(remote::inet) AS ip, connected_at FROM ultimateteam.player_sessions
                              WHERE connected_at > now() - interval '{int(days) + 30} days' ORDER BY connected_at""")
    played = {}
    for s in sessions:   # the account each address played last (named accounts only)
        if s["discord_id"] in names and s["ip"]:
            played[s["ip"]] = names[s["discord_id"]]
    rows, last = [], {}
    for line in out.splitlines():
        m = LINE.match(line)
        if not m or "from=tools" in line:   # Anti Revival Tools' own update checks are not launcher starts
            continue
        when, ip, what = m.groups()
        # One launcher start fetches latest.json then accounts.json within seconds: count it once.
        stamp = datetime.fromisoformat(when).timestamp()
        if ip in last and stamp - last[ip] < 120:
            continue
        last[ip] = stamp
        rows.append({"time": when, "address": ip, "account": played.get(ip), "request": what})
    return {"ok": True, "launches": rows[::-1]}


# ---- custom cards
DATA21 = os.environ.get("AR_ACCOUNTS_DATA21", "/opt/antirevival/fifa21/data/ultimateteam21")


def cards():
    rows = sql(DB21, """
        SELECT d.native_resource_id AS id, p.rating, p.custom_card_label AS label,
               (SELECT count(DISTINCT i.club_id) FROM ultimateteam.items i WHERE i.definition_id = d.definition_id) AS clubs,
               (SELECT count(*) FROM ultimateteam.items i WHERE i.definition_id = d.definition_id) AS copies
        FROM ultimateteam.item_definitions d JOIN ultimateteam.player_card_definitions p USING (definition_id)
        WHERE d.family_id = 1 AND p.custom_card_label IS NOT NULL ORDER BY d.native_resource_id""")
    heads = {int(n[1:].split(".")[0]) for n in os.listdir(f"{DATA21}/custom-playerheads") if n.startswith("p") and n.endswith(".dds")}
    rules = read_json(f"{DATA21}/rules/cards.json", {}).get("customCards", {})
    migration = sql(DB21, "SELECT max(version) AS v FROM ultimateteam.schema_migrations")[0]["v"]
    return {"ok": True, "cards": rows, "portraits": sorted(heads), "disabled": rules.get("disabled", []), "migration": migration}


# ---- FIFA 21 changes
def fifa21_change(club_id, target_name, display, managed=True):
    club = sql(DB21, "SELECT id, persona_id, display_name FROM ultimateteam.clubs WHERE id = :'p0'::bigint", club_id)
    if not club:
        raise SystemExit(json.dumps({"ok": False, "error": f"No FIFA 21 club {club_id}."}))
    club = club[0]
    identity = identity_of(target_name)
    persona, nucleus = ids_of(identity)
    if sql(DB21, "SELECT id FROM ultimateteam.clubs WHERE persona_id = :'p0'::bigint", persona):
        raise SystemExit(json.dumps({"ok": False, "error": f'The account "{target_name}" already has a club.'}))
    names = read_json(NAMES, {})
    old_identity = next((i for i in names if ids_of(i)[0] == club["persona_id"]), None)
    old_name = names.get(old_identity) if old_identity else None
    if managed:
        backup()
    if managed and not TEST:
        subprocess.run(["systemctl", "stop", "ar21-server"], check=True)
    try:
        sql(DB21, """BEGIN;
            UPDATE ultimateteam.clubs SET persona_id = :'p1'::bigint, nucleus_id = :'p2'::bigint, display_name = :'p3' WHERE id = :'p0'::bigint;
            UPDATE ultimateteam.panel_edits SET persona_id = :'p1'::bigint WHERE persona_id = :'p4'::bigint;
            COMMIT;""", club_id, persona, nucleus, display, club["persona_id"])
        if old_identity:
            sql(DB21, "UPDATE ultimateteam.player_sessions SET discord_id = :'p1' WHERE discord_id = :'p0'", old_identity, identity)
        teams = read_json(TEAMS, {})
        team = teams.pop(old_identity, None) if old_identity else None
        names.pop(old_identity, None)
        if not display.startswith("~deleted~"):
            names[identity] = target_name
            if team:
                teams[identity] = team
        write_json(NAMES, names)
        write_json(TEAMS, teams)
    finally:
        if managed and not TEST:
            subprocess.run(["systemctl", "start", "ar21-server"], check=True)
    return old_name


def rename21(club_id, new):
    if not ACCOUNT.fullmatch(new):
        raise SystemExit(json.dumps({"ok": False, "error": "Account names are 3-16 letters, digits, _ . or -."}))
    old = fifa21_change(club_id, new, new)
    accounts = read_json(LAUNCHER_ACCOUNTS, [])
    if old and any(a.lower() == old.lower() for a in accounts):
        accounts = [new if a.lower() == old.lower() else a for a in accounts]
    elif not any(a.lower() == new.lower() for a in accounts):
        accounts.append(new)            # every launcher offers the renamed account
    write_json(LAUNCHER_ACCOUNTS, accounts)
    return {"ok": True, "club": int(club_id), "from": old, "to": new}


def delete21(club_id, managed=True):
    hidden = f"~deleted~{club_id}~{int(time.time())}"
    old = fifa21_change(club_id, hidden, "~deleted~ " + (sql(DB21, "SELECT coalesce(display_name,'') AS d FROM ultimateteam.clubs "
                                                              "WHERE id = :'p0'::bigint", club_id) or [{"d": ""}])[0]["d"], managed)
    if old:
        write_json(LAUNCHER_ACCOUNTS, [a for a in read_json(LAUNCHER_ACCOUNTS, []) if a.lower() != old.lower()])
    return {"ok": True, "club": int(club_id), "deleted": old}


def delete21_except(keep_names):
    """Every FIFA 21 club except the named accounts' is detached like delete21 (kept, restorable with rename21): one backup
    and one server restart for all of them."""
    keep = {ids_of(identity_of(n))[0] for n in keep_names}
    clubs = [c for c in sql(DB21, "SELECT id, persona_id, coalesce(display_name, '') AS d FROM ultimateteam.clubs ORDER BY id")
             if c["persona_id"] not in keep and not c["d"].startswith("~deleted~")]
    backup()
    if not TEST:
        subprocess.run(["systemctl", "stop", "ar21-server"], check=True)
    done = []
    try:
        for c in clubs:
            done.append({"club": c["id"], "was": c["d"], "deleted": delete21(c["id"], managed=False)["deleted"]})
    finally:
        if not TEST:
            subprocess.run(["systemctl", "start", "ar21-server"], check=True)
    return {"ok": True, "kept": sorted(keep_names), "deleted": done}


# ---- FIFA 20 changes
def fifa20(account_id, query, *params):
    if not sql(DB20, "SELECT account_id FROM public.accounts WHERE account_id = :'p0'", account_id):
        raise SystemExit(json.dumps({"ok": False, "error": f"No FIFA 20 account {account_id}."}))
    backup()
    sql(DB20, query, account_id, *params)
    return {"ok": True, "account": account_id}


def main(argv):
    command = argv[1] if len(argv) > 1 else "list"
    if command == "list":
        result = list_accounts()
    elif command == "cards":
        result = cards()
    elif command == "launches":
        result = launches(int(argv[argv.index("--days") + 1]) if "--days" in argv else 7)
    elif command == "rename21" and len(argv) == 4 and argv[2].isdigit():
        result = rename21(argv[2], argv[3])
    elif command == "delete21-except" and len(argv) == 3:
        names = [n for n in argv[2].split(",") if ACCOUNT.fullmatch(n)]
        if not names:
            raise SystemExit(json.dumps({"ok": False, "error": "name the accounts to keep"}))
        result = delete21_except(names)
    elif command == "delete21" and len(argv) == 3 and argv[2].isdigit():
        result = delete21(argv[2])
    elif command in ("launcher-add", "launcher-remove") and len(argv) == 3:
        name = argv[2]
        accounts = read_json(LAUNCHER_ACCOUNTS, [])
        if command == "launcher-add":
            if not ACCOUNT.fullmatch(name):
                raise SystemExit(json.dumps({"ok": False, "error": "Account names are 3-16 letters, digits, _ . or -."}))
            if not any(a.lower() == name.lower() for a in accounts):
                accounts.append(name)
        else:
            accounts = [a for a in accounts if a.lower() != name.lower()]
        write_json(LAUNCHER_ACCOUNTS, accounts)
        result = {"ok": True, "launcherAccounts": accounts}
    elif command == "rename20" and len(argv) == 4:
        if not ACCOUNT.fullmatch(argv[3]):
            raise SystemExit(json.dumps({"ok": False, "error": "Account names are 3-16 letters, digits, _ . or -."}))
        result = fifa20(argv[2], """BEGIN; UPDATE public.accounts SET username = lower(:'p1') WHERE account_id = :'p0';
                                   UPDATE public.personas SET display_name = :'p1' WHERE account_id = :'p0'; COMMIT;""", argv[3])
    elif command == "delete20" and len(argv) == 3:
        result = fifa20(argv[2], f"""BEGIN; UPDATE public.accounts SET enabled = false WHERE account_id = :'p0';
                                    UPDATE public.sessions SET revoked_at = {int(time.time())} WHERE account_id = :'p0' AND revoked_at IS NULL; COMMIT;""")
    elif command == "restore20" and len(argv) == 3:
        result = fifa20(argv[2], "UPDATE public.accounts SET enabled = true WHERE account_id = :'p0'")
    else:
        result = {"ok": False, "error": __doc__}
    print(json.dumps(result, default=str))


if __name__ == "__main__":
    main(sys.argv)
