"""Anti Revival FIFA 20 Online: Host/Guest helper used by the launcher.

The launcher calls this script and reads one JSON object from stdout. It reuses the
upstream community backend (localfut20/server.py) and the upstream FIFA 20 Online
Client (runtime-source/online_bridge.py), both unchanged.

Host commands
  host-prepare  create the host's bridge certificate (host IP as SAN) and settings
  host-serve    run the backend (blocks; the launcher owns the process)
  host-verify   test every service the backend exposes, protocol by protocol
  pass-create / pass-list / pass-revoke   host-issued player passes (upstream `login` accounts)

Guest commands
  guest-probe   bridge health (certificate pinned) + QoS UDP against a host address
  client-join   --role host|guest: sign in with a pass through online_bridge.BridgeState and run its
                local listeners (blocks). Exactly one role runs per PC at a time.
  client-verify --role host|guest: FUT HTTP, club and Blaze round trips through those listeners

Not here, by design: game-memory patches, CardsDLL guards, Origin/EA login emulation,
and any change to TLS, certificate validation or trust. Hosts-file routing and firewall
rules are applied by the launcher with Windows (UAC) consent.
"""
from __future__ import annotations

import argparse
import datetime
import hashlib
import ipaddress
import json
import os
import re
import secrets
import socket
import ssl
import sys
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent
BACKEND = ROOT / "localfut20"
CLIENT = ROOT / "runtime-source"

BRIDGE_PORT = 44322
QOS_PUBLIC_PORT = 17502            # UDP, reached directly by each FIFA client
FUT_ADVERTISED_PORT = 8085         # each player's local listener (Steam often holds 8080)
EASW_ADVERTISED_PORT = 42232
# The backend's own listeners stay on loopback and move off the standard ports
# so the host's own Online Client can use the standard ones on the same PC.
INTERNAL_PORTS = {
    "blaze_port": 45321, "fut_port": 48085, "fut_tls_port": 48443, "legacy_fut_port": 48081,
    "qos_port": 27502, "easw_port": 52232, "redirect_port": 42241, "redirect_debug_port": 42241,
    "control_port": 47230,
}
RELAY_START, RELAY_END = 31000, 31019          # 10 concurrent matches; small enough for router (UPnP) and relay forwarding
CODE_PREFIX = "AR20"
PASS_PREFIX = "ar-"
HOST_ACCOUNT_ID = "anti-revival-host-local"


def emit(value: dict[str, Any], code: int = 0) -> int:
    sys.stdout.write(json.dumps(value) + "\n")
    sys.stdout.flush()
    return code


def fail(message: str, code: int = 2, **extra: Any) -> int:
    return emit({"ok": False, "error": message, **extra}, code)


def ipv4(value: str) -> str:
    address = ipaddress.ip_address(value.strip())
    if address.version != 4 or address.is_unspecified or address.is_multicast:
        raise ValueError(f"{value} is not a usable IPv4 address")
    return str(address)


# --------------------------------------------------------------------- wire (upstream LFB2 framing)
def _frame(value: dict[str, Any]) -> bytes:
    raw = json.dumps(value).encode("utf-8")
    return b"LFB2" + len(raw).to_bytes(4, "big") + raw


def _recv_exact(sock: socket.socket, size: int) -> bytes:
    data = b""
    while len(data) < size:
        block = sock.recv(size - len(data))
        if not block:
            raise ConnectionError("the host closed the connection")
        data += block
    return data


def pinned_call(host: str, port: int, pin: str, hello: dict[str, Any], timeout: float = 8.0,
                allow_unpinned: bool = False) -> tuple[dict[str, Any], dict[str, Any]]:
    """Launcher-side health probe of the host bridge: reads the certificate and compares it
    with the code's pin. The game and the Online Client are not involved."""
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE      # this probe authenticates by the pin below
    started = time.perf_counter()
    raw = socket.create_connection((host, port), timeout=timeout)
    try:
        sock = context.wrap_socket(raw)
    except Exception:
        raw.close()
        raise
    with sock:
        sock.settimeout(timeout)
        der = sock.getpeercert(binary_form=True) or b""
        observed = hashlib.sha256(der).digest()[:10].hex()
        expected = bytes.fromhex(pin) if pin else b""
        if expected and hashlib.sha256(der).digest()[:len(expected)] != expected:
            raise ssl.SSLError(f"the host certificate ({observed}) does not match the code's pin ({pin})")
        if not expected and not allow_unpinned:
            raise ssl.SSLError("no certificate pin was supplied")
        sock.sendall(_frame(hello))
        head = _recv_exact(sock, 8)
        if head[:4] != b"LFB2":
            raise ConnectionError("unexpected bridge protocol reply")
        size = int.from_bytes(head[4:8], "big")
        if size <= 0 or size > 1024 * 1024:
            raise ConnectionError("invalid bridge reply size")
        reply = json.loads(_recv_exact(sock, size))
        return reply, {"pin": observed, "pinned": bool(expected), "total_ms": round((time.perf_counter() - started) * 1000, 1)}


def qos_udp_ping(host: str, port: int, timeout: float = 3.0) -> dict[str, Any]:
    """DirtySDK QoS latency probe (request id 1 / secret 0) as FIFA sends it."""
    probe = (0).to_bytes(4, "big") + (1).to_bytes(4, "big") + (0).to_bytes(4, "big") + secrets.token_bytes(6)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.settimeout(timeout)
        started = time.perf_counter()
        sock.sendto(probe, (host, port))
        data, _ = sock.recvfrom(2048)
        rtt = (time.perf_counter() - started) * 1000
    if len(data) != 30 or data[:18] != probe:
        raise ConnectionError(f"unexpected QoS reply ({len(data)} bytes)")
    return {"rtt_ms": round(rtt, 1), "observed_address": socket.inet_ntoa(data[20:24])}


def http_get(url: str, timeout: float = 10.0) -> tuple[int, bytes]:
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))   # a system proxy would break LAN/ZeroTier
    request = urllib.request.Request(url, headers={"User-Agent": "AntiRevival-FIFA20/1.0", "Connection": "close"})
    try:
        with opener.open(request, timeout=timeout) as response:
            return response.status, response.read(1024 * 1024)
    except urllib.error.HTTPError as exc:
        return exc.code, exc.read(65536)


def tcp_open(host: str, port: int, timeout: float = 2.0) -> bool:
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False


# --------------------------------------------------------------------- host
def host_paths(home: Path) -> dict[str, Path]:
    return {
        "home": home, "settings": home / "host-settings.json", "runtime": home / "runtime",
        "cert": home / "certs" / "bridge-cert.pem", "key": home / "certs" / "bridge-key.pem",
        "db": home / "runtime" / "data" / "online-coordination.sqlite3",
        "account_token": home / "account-token.txt",
    }


ACCOUNT_USER = "~account"   # join-code user part meaning "sign in with an account name and this host's account token"


def _account_token(paths: dict[str, Path]) -> str:
    """This host's account token (created once, kept with the host): launchers holding the host's join code may sign in
    to the host as a named account with it. The server serves exactly one account per name."""
    path = paths["account_token"]
    try:
        token = path.read_text(encoding="ascii").strip()
        if re.fullmatch(r"[0-9a-f]{48}", token):
            return token
    except OSError:
        pass
    token = secrets.token_hex(24)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(token, encoding="ascii")
    return token


def _account_code(addresses: list[str], port: int, pin: str, token: str) -> str:
    return f"{CODE_PREFIX}:{','.join(addresses)}:{port}:{pin}:{ACCOUNT_USER}:{token}"


def _certificate_addresses(cert_path: Path) -> set[str]:
    from cryptography import x509
    try:
        cert = x509.load_pem_x509_certificate(cert_path.read_bytes())
        names = cert.extensions.get_extension_for_class(x509.SubjectAlternativeName).value
        return {str(ip) for ip in names.get_values_for_type(x509.IPAddress)}
    except Exception:
        return set()


def ensure_certificate(cert_path: Path, key_path: Path, common_name: str, addresses: list[str] | str = "") -> str:
    """Host bridge certificate (the upstream VPS installer makes the same kind of certificate).
    It names the host IP so the Online Client's normal CA-file + hostname validation accepts it."""
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import ec
    from cryptography.x509.oid import NameOID

    addresses = [a for a in ([addresses] if isinstance(addresses, str) else addresses) if a]
    stale = bool(addresses) and cert_path.exists() and not set(addresses) <= _certificate_addresses(cert_path)
    if stale or not (cert_path.exists() and key_path.exists()):
        cert_path.parent.mkdir(parents=True, exist_ok=True)
        key = ec.generate_private_key(ec.SECP256R1())
        name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, common_name)])
        now = datetime.datetime.now(datetime.timezone.utc)
        builder = (x509.CertificateBuilder().subject_name(name).issuer_name(name).public_key(key.public_key())
                   .serial_number(x509.random_serial_number())
                   .not_valid_before(now - datetime.timedelta(days=1))
                   .not_valid_after(now + datetime.timedelta(days=3650)))
        if addresses:
            builder = builder.add_extension(
                x509.SubjectAlternativeName([x509.IPAddress(ipaddress.ip_address(a)) for a in addresses]), critical=False)
        cert = builder.sign(key, hashes.SHA256())
        key_path.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                               serialization.NoEncryption()))
        cert_path.write_bytes(cert.public_bytes(serialization.Encoding.PEM))
    cert = x509.load_pem_x509_certificate(cert_path.read_bytes())
    return hashlib.sha256(cert.public_bytes(serialization.Encoding.DER)).digest()[:10].hex()


def host_settings(address: str, addresses: list[str], paths: dict[str, Path], relay_end: int = RELAY_END,
                  bind: str = "0.0.0.0") -> dict[str, Any]:
    base = json.loads((BACKEND / "config.json").read_text(encoding="utf-8"))
    base.update(INTERNAL_PORTS)
    base.update({
        "server_mode": "online",
        "runtime_root": str(paths["runtime"]),
        "database_url": "",
        # The pinned bridge accepts guests on every interface (LAN, router-forwarded public
        # address, relay agent); the protocol services stay on loopback (server.py enforces that).
        # public_ip is the primary address used for QoS and as the default gameplay-relay address.
        "bind_host": "0.0.0.0", "public_host": address, "public_ip": address, "public_domain": "",
        "anti_revival_addresses": addresses,
        "anti_revival_account_token": _account_token(paths),
        "bridge_port": BRIDGE_PORT,
        "bridge_certificate_path": str(paths["cert"]),
        "bridge_certificate_key_path": str(paths["key"]),
        "bridge_session_lifetime_seconds": 43200,
        "session_lifetime_seconds": 43200,
        "advertised_fut_port": FUT_ADVERTISED_PORT,
        "advertised_easw_port": EASW_ADVERTISED_PORT,
        "advertised_qos_port": QOS_PUBLIC_PORT,
        "gameplay_relay_enabled": True,
        # UDP the host answers (QoS probes, gameplay relay) is bound to the LAN card, as FIFA 21 does: bound to
        # 0.0.0.0 a reply follows the default route, and with a VPN adapter as default route (NekoRay TUN, live
        # 2026-10-27) it left through the VPN with another public address, so internet guests never got it.
        "gameplay_relay_bind_host": bind, "qos_udp_bind_host": bind,
        "gameplay_relay_public_ip": address,
        "gameplay_relay_port_start": RELAY_START,
        "gameplay_relay_port_end": relay_end,   # the last port the router forwarded (FIFA 21: --gameplay-relay-port-end)
        "gameplay_relay_enforce_source_ip": True,
        "game_manager_experiment_id": "ANTI-REVIVAL-HOST-1.0",
        "game_manager_f20_lifecycle_enabled": True,
        "game_manager_f20_req2_ready_fallback": True,
        # VPS fix V32.6 (kept through V49-V51.1): a 3-second gate held the c4/k3 reply and FIFA dropped
        # the match with REAS=8 about 0.6 s after k3. The live server ran with 0.
        "game_manager_pregame_mesh_gate_seconds": 0,
        # The game-manager flow the VPS ran with in its full online matches (V49R2/V50/V51 live settings). With
        # cmd16_probe off the host never answered StartMatchmaking and never sent GameSetup, so no AntiRevival FIFA 20
        # online match (Rivals, FUT Champions, Friendlies) could start.
        "game_manager_cmd16_probe": True,
        "game_manager_postpair_gamesetup_probe": True,
        "fifa20_rivals_prematch_wait_seconds": 1.5,
        # Halftime and the post-match screens pause gameplay UDP; the live server's 30 minutes kept the relay through them.
        "gameplay_relay_idle_timeout_seconds": 1800,
        "gameplay_relay_allow_nat_rebind": True,
        "allow_registration": False,
        # The backend's built-in account is outside the online ID sequence and
        # has no password, so nobody can sign in as it.
        "test_account_id": HOST_ACCOUNT_ID, "nucleus_id": 900000001, "persona_id": 900000002,
        "display_name": "Anti Revival Host", "club_name": "Host FC", "club_abbr": "HST",
        "players_path": str(BACKEND / "players.json"),
        "certificate_path": "", "certificate_key_path": "",
        "logging_level": "INFO",
    })
    return base


def _addresses(cfg: dict[str, Any]) -> list[str]:
    return list(cfg.get("anti_revival_addresses") or [cfg["public_ip"]])


def cmd_host_prepare(args: argparse.Namespace) -> int:
    address = ipv4(args.address)
    addresses = list(dict.fromkeys([ipv4(a) for a in args.candidates.split(",") if a.strip()] + [address]))
    paths = host_paths(Path(args.home))
    paths["home"].mkdir(parents=True, exist_ok=True)
    pin = ensure_certificate(paths["cert"], paths["key"], "Anti Revival FIFA 20 Host", addresses)
    temporary = paths["settings"].with_suffix(".tmp")
    relay_end = args.relay_end or RELAY_END
    if not RELAY_START + 1 <= relay_end <= RELAY_END or (relay_end - RELAY_START) % 2 == 0:
        return fail(f"--relay-end must close a two-port pair between {RELAY_START + 1} and {RELAY_END}")
    bind = ipv4(args.bind) if args.bind else "0.0.0.0"
    temporary.write_text(json.dumps(host_settings(address, addresses, paths, relay_end, bind), indent=2), encoding="utf-8")
    temporary.replace(paths["settings"])
    return emit({"ok": True, "address": address, "addresses": addresses, "bridgePort": BRIDGE_PORT, "pin": pin,
                 "code": f"{CODE_PREFIX}:{",".join(addresses)}:{BRIDGE_PORT}:{pin}", "settings": str(paths["settings"]),
                 "accountCode": _account_code(addresses, BRIDGE_PORT, pin, _account_token(paths))})


def cmd_host_serve(args: argparse.Namespace) -> int:
    paths = host_paths(Path(args.home))
    if not paths["settings"].exists():
        print("host settings are missing; run host-prepare first", file=sys.stderr)
        return 2
    os.environ["LOCALFUT20_CONFIG"] = str(paths["settings"])
    os.environ.pop("ODYSSEY_SELFTEST_IDENTITIES", None)   # never accept synthetic identities
    try:
        url = _storage(paths).prepare()      # AntiRevival 20 Server: PostgreSQL (migrates SQLite on the first start)
    except Exception as exc:
        print(f"FAILED REQUIRED AntiRevival 20 database: {exc}", flush=True)
        return 2
    if url:
        os.environ["LOCALFUT20_DATABASE_URL"] = url
    else:
        os.environ.pop("LOCALFUT20_DATABASE_URL", None)
    os.environ.setdefault("PYTHONIOENCODING", "utf-8")
    os.chdir(ROOT)
    sys.path[:0] = [str(BACKEND), str(ROOT)]
    sys.argv = [str(BACKEND / "server.py")]
    import runpy
    runpy.run_path(str(BACKEND / "server.py"), run_name="__main__")
    return 0


def _hosting(paths: dict[str, Path]) -> bool:
    """Whether THIS home's host is serving: the bridge on this PC presents this home's certificate (another home's host,
    e.g. the player's real one next to a test copy, has its own certificate)."""
    if not tcp_open("127.0.0.1", BRIDGE_PORT) or not paths["cert"].exists():
        return False
    from cryptography import x509
    from cryptography.hazmat.primitives import serialization
    mine = x509.load_pem_x509_certificate(paths["cert"].read_bytes()).public_bytes(serialization.Encoding.DER)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE           # only compared with this home's own certificate
    try:
        with socket.create_connection(("127.0.0.1", BRIDGE_PORT), timeout=4) as raw, context.wrap_socket(raw) as sock:
            return sock.getpeercert(binary_form=True) == mine
    except (OSError, ssl.SSLError):
        return True                               # cannot tell: assume it is, never change data under a running host


def _storage(paths: dict[str, Path]):
    if str(ROOT) not in sys.path:
        sys.path.insert(0, str(ROOT))
    from antirevival20.storage import Storage
    return Storage(paths["runtime"], log=lambda message: print(message, flush=True))


def _coordination(paths: dict[str, Path]):
    """The host's accounts store: PostgreSQL once migrated, else the SQLite file."""
    sys.path.insert(0, str(BACKEND))
    import online  # type: ignore
    storage = _storage(paths)
    return online.create_repository(storage.url() if storage.backend() == "postgres" else "", paths["db"])


def cmd_db(args: argparse.Namespace) -> int:
    """AntiRevival 20 Server database: status | stop | migrate | rollback (on this host's runtime)."""
    storage = _storage(host_paths(Path(args.home)))
    if args.action in ("migrate", "rollback") and _hosting(host_paths(Path(args.home))):
        return fail("Stop hosting first: the host is using its clubs.")
    try:
        if args.action == "status":
            return emit({"ok": True, **storage.status()})
        if args.action == "stop":
            return emit({"ok": True, "stopped": storage.stop()})
        if args.action == "migrate":
            storage.migrate()
            return emit({"ok": True, **storage.status()})
        if args.action == "rollback":
            report = storage.rollback()
            storage.stop()
            return emit({"ok": True, "previousSqlite": report["previousSqlite"], **storage.status()})
    except Exception as exc:
        return fail(f"{type(exc).__name__}: {exc}")
    return fail("unknown action")


def cmd_accounts_add(args: argparse.Namespace) -> int:
    """Create launcher accounts by player name before they first join (as their first Join & Play would: account-<name>,
    one per name, case-insensitive). Existing names are left as they are; nothing is removed or reset."""
    paths = host_paths(Path(args.home))
    names = [n.strip() for n in args.names.split(",") if n.strip()]
    bad = [n for n in names if not re.fullmatch(r"[A-Za-z0-9_.-]{3,16}", n)]   # server.py _ANTI_REVIVAL_ACCOUNT_NAME
    if not names or bad:
        return fail(f"Account names are 3-16 letters, numbers, dots, hyphens or underscores: {bad or 'none given'}")
    sys.path.insert(0, str(BACKEND))
    import online  # type: ignore
    hosting = _hosting(paths)
    repo = _coordination(paths)
    result = []
    for name in names:
        existing = repo.accounts_by_display_name(name, include_disabled=True)
        if existing:
            result.append({"name": existing[0].display_name, "personaId": existing[0].persona_id, "created": False})
            continue
        account = repo.create_account("account-" + name.lower(), online.hash_password(secrets.token_urlsafe(24)), name, "global")
        result.append({"name": account.display_name, "personaId": account.persona_id, "created": True})
    if not hosting:
        _storage(paths).stop()   # started only for this; a running host keeps its database
    return emit({"ok": True, "accounts": result})


def cmd_accounts_prune(args: argparse.Namespace) -> int:
    """Remove every account except the named ones (and the host's built-in account), with their clubs. Everything is
    backed up first (runtime/backups/pre-prune-<time>, as SQLite files); the host must be stopped. --dry-run lists only."""
    paths = host_paths(Path(args.home))
    keep = {name.strip().lower() for name in args.keep.split(",") if name.strip()}
    if not keep:
        return fail("Name at least one account to keep.")
    storage = _storage(paths)
    repo = _coordination(paths)
    with repo.transaction() as conn:
        rows = [tuple(r) for r in conn.execute(
            "SELECT a.account_id, a.username, p.persona_id, p.display_name FROM accounts a "
            "JOIN personas p ON p.account_id=a.account_id ORDER BY p.persona_id").fetchall()]
    remove = [r for r in rows if r[0] != HOST_ACCOUNT_ID and str(r[3]).lower() not in keep]
    kept = [str(r[3]) for r in rows if r not in remove]
    listing = [{"name": r[3], "username": r[1], "personaId": int(r[2])} for r in remove]
    if args.dry_run or not remove:
        return emit({"ok": True, "dryRun": bool(args.dry_run), "remove": listing, "keep": kept})
    if _hosting(paths):
        return fail("Stop hosting first: the host is using these accounts.")
    sys.path.insert(0, str(ROOT))
    from antirevival20.data import migration
    backup = paths["runtime"] / "backups" / f"pre-prune-{time.strftime('%Y%m%d-%H%M%S')}"
    postgres = storage.backend() == "postgres"
    if postgres:
        migration.export_sqlite(storage.url(), backup, log=lambda _m: None)
    else:
        migration.backup_sqlite(paths["runtime"] / "data", backup)
    with repo.transaction() as conn:
        for account_id, _username, persona_id, _name in remove:
            conn.execute("DELETE FROM sessions WHERE account_id=?", (account_id,))
            conn.execute("DELETE FROM matchmaking_entries WHERE persona_id=?", (int(persona_id),))
            conn.execute("DELETE FROM clubs WHERE persona_id=?", (int(persona_id),))
            conn.execute("DELETE FROM personas WHERE persona_id=?", (int(persona_id),))
            conn.execute("DELETE FROM accounts WHERE account_id=?", (account_id,))
            conn.execute("DELETE FROM market_wallets WHERE persona_id=?", (int(persona_id),))
    if postgres:
        from antirevival20.data import pg
        admin = pg.connect(storage.url())
        try:
            # export_sqlite above moved every club into FIFA 21's ultimateteam tables; a club's rows go with its row
            for _a, _u, persona_id, _n in remove:
                admin.execute("DELETE FROM ultimateteam.clubs WHERE id=?", (int(persona_id),))
            admin.commit()
        finally:
            admin.close()
    else:
        for _a, _u, persona_id, _n in remove:
            for suffix in ("", "-wal", "-shm"):
                shard = paths["runtime"] / "data" / "players" / f"persona-{int(persona_id)}.sqlite3{suffix}"
                if shard.exists():
                    (backup / "removed-clubs").mkdir(parents=True, exist_ok=True)
                    shard.replace(backup / "removed-clubs" / shard.name)
    return emit({"ok": True, "removed": listing, "keep": kept, "backup": str(backup)})


def cmd_remote_panel(args: argparse.Namespace) -> int:
    """Tools 20: the Admin Panel of another player's FIFA 20 host, through its bridge port, signed with the owner key."""
    sys.path.insert(0, str(BACKEND))
    import remote_panel  # type: ignore
    try:
        return remote_panel.serve(args.host, args.port, args.key, args.listen)
    except (OSError, ConnectionError, ValueError) as exc:
        print(f"Cannot open the remote Admin Panel for {args.host}:{args.port}: {exc}", file=sys.stderr)
        return 2


def cmd_admin_serve(args: argparse.Namespace) -> int:
    """Tools 20: the FIFA 20 Admin Panel alone on this host's data (server.py admin_only_main)."""
    if not host_paths(Path(args.home))["settings"].exists():
        print("This PC has not hosted FIFA 20 yet: host once with Host & Play, then open the Admin Panel.", file=sys.stderr)
        return 2
    os.environ["AR20_ADMIN_ONLY"] = "1"
    return cmd_host_serve(args)


def _load_settings(home: Path) -> dict[str, Any]:
    return json.loads(host_paths(home)["settings"].read_text(encoding="utf-8"))


def cmd_host_verify(args: argparse.Namespace) -> int:
    home = Path(args.home)
    cfg = _load_settings(home)
    address = str(cfg["public_ip"])
    addresses = _addresses(cfg)
    pin = ensure_certificate(host_paths(home)["cert"], host_paths(home)["key"], "Anti Revival FIFA 20 Host", addresses)
    checks: list[dict[str, Any]] = []

    def record(name: str, required: bool, func) -> None:
        try:
            ok, detail = func()
        except Exception as exc:          # every failure is reported, never hidden
            ok, detail = False, f"{type(exc).__name__}: {exc}"
        checks.append({"name": name, "required": required, "ok": bool(ok), "detail": str(detail)})

    def bridge(target: str):
        def run():
            reply, timing = pinned_call(target, int(cfg["bridge_port"]), pin, {"operation": "health"})
            return reply.get("ok") is True and reply.get("service") == "Odyssey20", \
                f"{target}:{cfg['bridge_port']} pinned TLS, backend {reply.get('state')}, players {reply.get('playersOnline')} ({timing['total_ms']} ms)"
        return run

    def blaze():
        return tcp_open("127.0.0.1", int(cfg["blaze_port"])), f"127.0.0.1:{cfg['blaze_port']} (reached only through the bridge)"

    def fut():
        status, _ = http_get(f"http://127.0.0.1:{cfg['fut_port']}/localfut/v1/health", 8)
        return 100 <= status < 600, f"127.0.0.1:{cfg['fut_port']} HTTP {status} (reached only through the bridge)"

    def easw():
        status, body = http_get(f"http://127.0.0.1:{cfg['easw_port']}/routing", 8)
        return status == 200 and b"<routing" in body, f"127.0.0.1:{cfg['easw_port']} routing HTTP {status}"

    def qos_http():
        status, body = http_get(f"http://127.0.0.1:{cfg['qos_port']}/qos/qos?qtyp=1", 8)
        port = re.search(rb"<qosport>(\d+)</qosport>", body)
        return status == 200 and port is not None, f"127.0.0.1:{cfg['qos_port']} advertises UDP {port.group(1).decode() if port else '?'}"

    # Local health is probed on the LAN address: a public (router-forwarded) address usually cannot be
    # reached from inside the same network (no hairpin NAT), so only a guest elsewhere can prove it.
    lan = next((a for a in addresses if ipaddress.ip_address(a).is_private), address)

    def qos_udp():
        result = qos_udp_ping(lan, int(cfg.get("advertised_qos_port") or cfg["qos_port"]))
        return True, f"{lan}:{cfg.get('advertised_qos_port')}/udp rtt={result['rtt_ms']} ms"

    def relay():
        # Like FIFA 21: the server bind-tests the relay's UDP ports at start and logs GAMEPLAY RELAY READY (this session's
        # log, given by the launcher); each match then takes two of them.
        span = f"UDP {cfg['gameplay_relay_port_start']}-{cfg['gameplay_relay_port_end']}"
        if not args.server_log:
            return True, f"{span} on {address}; two ports are allocated per match (start check not read: no server log given)"
        try:
            text = Path(args.server_log).read_text(encoding="utf-8", errors="replace")
        except OSError as exc:
            return False, f"cannot read the server log: {exc}"
        ready = re.findall(r"GAMEPLAY RELAY READY .*capacity=(\d+) games", text)
        if ready:
            return True, f"{span} on {address}; capacity {ready[-1]} simultaneous match(es), two ports per match"
        failed = re.findall(r"GAMEPLAY RELAY NOT READY: (.*)", text)
        return False, failed[-1].strip() if failed else "The server did not log GAMEPLAY RELAY READY"

    for target in addresses:
        private = ipaddress.ip_address(target).is_private
        # Public/relay addresses are reached from outside; checking them from inside depends on
        # the router supporting hairpin NAT, so they are reported but not required here.
        record(f"Bridge via {target}" if len(addresses) > 1 else "Bridge (pinned TLS)", private, bridge(target))
    record("Blaze / Fire2", True, blaze)
    record("FUT HTTP", True, fut)
    record("EASW", True, easw)
    record("QoS HTTP", True, qos_http)
    record("QoS UDP", True, qos_udp)
    record("Gameplay relay", False, relay)

    def database():
        state = _storage(host_paths(home)).status()
        if not str(state["backend"]).startswith("postgres"):
            return True, f"SQLite files ({state['backend']})"
        return bool(state["running"]), f"AntiRevival 20 Server PostgreSQL on 127.0.0.1:{state['port']}" if state["running"]             else "PostgreSQL is not running"
    record("Club database", True, database)
    return emit({"ok": all(c["ok"] for c in checks if c["required"]), "address": address, "addresses": addresses, "pin": pin,
                 "code": f"{CODE_PREFIX}:{",".join(addresses)}:{cfg['bridge_port']}:{pin}", "checks": checks,
                 "accountCode": _account_code(addresses, int(cfg["bridge_port"]), pin, _account_token(host_paths(home)))})


# --------------------------------------------------------------------- player passes
def cmd_pass_create(args: argparse.Namespace) -> int:
    home = Path(args.home)
    cfg = _load_settings(home)
    paths = host_paths(home)
    pin = ensure_certificate(paths["cert"], paths["key"], "Anti Revival FIFA 20 Host", _addresses(cfg))
    name = " ".join(args.name.split())
    if not (3 <= len(name) <= 16) or not re.fullmatch(r"[A-Za-z0-9 _.\-]+", name):
        return fail("Player name must be 3-16 letters, numbers, spaces, dots, hyphens or underscores.")
    club = " ".join((args.club or f"{name} FC").split())[:32]
    abbr = (args.abbr or re.sub(r"[^A-Z0-9]", "", name.upper())[:3]).ljust(3, "X")[:5]
    sys.path.insert(0, str(BACKEND))
    import online  # type: ignore
    repo = _coordination(paths)
    # One account per name: the database compares names case-sensitively, so "Kevin" would otherwise become a second
    # account next to "kevin". Account codes (Join & Play) reach the existing account instead.
    if repo.accounts_by_display_name(name):
        return fail(f"The player name '{name}' is already used on this host.")
    slug = re.sub(r"[^a-z0-9]", "", name.lower())[:12] or "player"
    username = f"{PASS_PREFIX}{slug}-{secrets.token_hex(2)}"
    password = secrets.token_urlsafe(18).replace("-", "x").replace("_", "y")
    try:
        account = repo.create_account(username, online.hash_password(password), name, "global", club, abbr)
    except Exception as exc:
        if "IntegrityError" not in type(exc).__name__:
            raise
        return fail(f"The player name '{name}' is already used on this host.")
    except ValueError as exc:
        return fail(str(exc))
    code = f"{CODE_PREFIX}:{",".join(_addresses(cfg))}:{cfg['bridge_port']}:{pin}:{username}:{password}"
    return emit({"ok": True, "username": username, "displayName": account.display_name, "personaId": account.persona_id,
                 "clubName": account.club_name, "code": code})


def cmd_pass_list(args: argparse.Namespace) -> int:
    paths = host_paths(Path(args.home))
    if not paths["db"].exists() and _storage(paths).backend() != "postgres":
        return emit({"ok": True, "passes": []})
    with _coordination(paths).transaction() as conn:
        rows = conn.execute(
            "SELECT a.username,a.enabled,a.created_at,p.display_name,p.persona_id,c.club_name FROM accounts a "
            "JOIN personas p ON p.account_id=a.account_id JOIN clubs c ON c.persona_id=p.persona_id "
            "WHERE a.username LIKE ? ORDER BY a.created_at", (PASS_PREFIX + "%",)).fetchall()
    return emit({"ok": True, "passes": [
        {"username": r[0], "enabled": bool(r[1]), "createdAt": int(r[2]), "displayName": r[3], "personaId": int(r[4]), "clubName": r[5]}
        for r in rows]})


def cmd_pass_revoke(args: argparse.Namespace) -> int:
    if not args.username.startswith(PASS_PREFIX):
        return fail("Only passes created by this launcher can be revoked here.")
    with _coordination(host_paths(Path(args.home))).transaction() as conn:
        changed = conn.execute("UPDATE accounts SET enabled=? WHERE username=?", (False, args.username)).rowcount
        conn.execute("UPDATE sessions SET revoked_at=? WHERE account_id=(SELECT account_id FROM accounts WHERE username=?) "
                     "AND revoked_at IS NULL", (int(time.time()), args.username))
    return emit({"ok": changed == 1, "username": args.username} if changed else {"ok": False, "error": "Unknown pass."})


# --------------------------------------------------------------------- guest
def cmd_guest_probe(args: argparse.Namespace) -> int:
    host = ipv4(args.host)
    checks: list[dict[str, Any]] = []
    observed_pin, pinned = "", bool(args.pin)
    try:
        reply, timing = pinned_call(host, args.port, args.pin, {"operation": "health"}, allow_unpinned=True)
        observed_pin = timing["pin"]
        ok = reply.get("ok") is True and reply.get("service") == "Odyssey20"
        trust = "certificate matches the code" if pinned else f"certificate NOT verified (fingerprint {observed_pin})"
        checks.append({"name": "Host bridge", "required": True, "ok": ok,
                       "detail": f"TLS ok, {trust}, backend {reply.get('state')}, players online={reply.get('playersOnline')}, "
                                 f"{timing['total_ms']} ms" if ok else f"unexpected reply: {reply}"})
    except ssl.SSLError as exc:
        checks.append({"name": "Host bridge", "required": True, "ok": False, "detail": f"certificate check failed: {exc}"})
    except (OSError, ConnectionError, ValueError) as exc:
        checks.append({"name": "Host bridge", "required": True, "ok": False, "detail": f"{type(exc).__name__}: {exc}"})
    try:
        result = qos_udp_ping(host, args.qos_port)
        checks.append({"name": "QoS UDP", "required": True, "ok": True,
                       "detail": f"{host}:{args.qos_port}/udp rtt={result['rtt_ms']} ms; host sees this PC as {result['observed_address']}"})
    except (OSError, ConnectionError) as exc:
        checks.append({"name": "QoS UDP", "required": True, "ok": False,
                       "detail": f"no DirtySDK QoS reply from {host}:{args.qos_port}/udp ({type(exc).__name__}: {exc})"})
    checks.append({"name": "Gameplay relay", "required": False, "ok": True,
                   "detail": f"UDP {RELAY_START}-{RELAY_END} is allocated by the host only when a match is made; it cannot be tested before matchmaking"})
    return emit({"ok": all(c["ok"] for c in checks if c["required"]), "host": host, "pinned": pinned,
                 "observedPin": observed_pin, "checks": checks})


def _fetch_pinned_certificate(host: str, port: int, pin: str, destination: Path) -> None:
    """Obtains the host certificate for online_bridge's CA file, accepting it only if it matches the pin."""
    if not re.fullmatch(r"[0-9a-f]{20}", pin or ""):
        raise ValueError("a 20-character certificate pin from the join code is required")
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE          # only to read the certificate; accepted by pin below
    with socket.create_connection((host, port), timeout=8) as raw, context.wrap_socket(raw) as sock:
        der = sock.getpeercert(binary_form=True) or b""
    if hashlib.sha256(der).digest()[:10].hex() != pin:
        raise ssl.SSLError("the host certificate does not match the join code's pin")
    destination.write_text(ssl.DER_cert_to_PEM_cert(der), encoding="ascii")


def _account_login(client: Any, state: Any, account: str, token: str, relay_host: str, friends: list[str] | None = None) -> None:
    """BridgeState.login for a named account: the server's account_login operation (one account per name on the host)
    returns the same bridge session the upstream login does, so the rest of online_bridge is unchanged."""
    if not re.fullmatch(r"[A-Za-z0-9_.-]{3,16}", account or ""):
        raise ValueError("account names are 3-16 letters, digits, '_', '.' or '-'")
    with state.connect() as sock:
        client.send_json(sock, {"operation": "account_login", "version": 2, "account": account,
                                "accountToken": token, "relayHost": relay_host, "friends": list(friends or [])[:200]})
        reply = client.recv_json(sock)
    if not reply.get("ok"):
        raise PermissionError(str(reply.get("error", "account sign-in failed")))
    credential = str(reply.get("bridgeSession", ""))
    if not credential.startswith("lfb2."):
        raise ValueError("server did not return a valid bridge session")
    state.bridge_session = credential
    state.persona_id = int(reply.get("personaId", 0))
    state.display_name = str(reply.get("displayName", ""))


# --------------------------------------------------------------------- portable clubs (club_sync.py on the host)
class ClubSyncUnsupported(Exception):
    pass


class PortableClub:
    """The player's main club on this PC (FIFA20Online/clubs/<account>.club.json, FIFA 21's file layout) and its sync with
    the host through the bridge (operation club_sync). Saves go to a temporary file first; replaced copies are kept."""

    def __init__(self, client: Any, state: Any, clubs: Path, account: str, runtime: Path):
        self.client, self.state, self.clubs, self.account, self.runtime = client, state, clubs, account, runtime
        self.path = clubs / (account.lower() + ".club.json")
        self.lock = threading.Lock()

    def load(self) -> dict[str, Any] | None:
        try:
            value = json.loads(self.path.read_text(encoding="utf-8")) if self.path.exists() else None
            return value if isinstance(value, dict) else None
        except (OSError, ValueError):
            return None                      # left in place, not used (as FIFA 21)

    def save(self, document: dict[str, Any], reason: str, keep_backup: bool) -> None:
        self.clubs.mkdir(parents=True, exist_ok=True)
        if self.path.exists():
            if keep_backup:
                backups = self.clubs / "backups"
                backups.mkdir(exist_ok=True)
                target = backups / f"{self.account.lower()}-{time.strftime('%Y%m%d-%H%M%S')}-{reason}.club.json"
            else:
                target = self.clubs / (self.account.lower() + ".club.previous.json")
            target.write_bytes(self.path.read_bytes())
        document = {**document, "savedAt": datetime.datetime.now().astimezone().isoformat()}
        temporary = self.path.with_suffix(".tmp")
        temporary.write_text(json.dumps(document), encoding="utf-8")
        temporary.replace(self.path)

    def call(self, mode: str, club: dict[str, Any] | None = None, known: str | None = None) -> dict[str, Any]:
        with self.state.connect() as sock:
            self.client.send_json(sock, {"operation": "club_sync", "bridgeSession": self.state.bridge_session, "mode": mode,
                                         "hasClub": club is not None, "knownVersion": known})
            if club is not None:
                raw = json.dumps(club).encode("utf-8")
                sock.sendall(len(raw).to_bytes(4, "big") + raw)
            head = self.client.recv_json(sock)
            if not head.get("ok"):
                if "unsupported" in str(head.get("error", "")):
                    raise ClubSyncUnsupported()
                raise RuntimeError(str(head.get("error", "club sync failed")))
            size = int.from_bytes(self.client.recv_exact(sock, 4), "big")
            if size != int(head.get("length", -1)) or size > 64 * 1024 * 1024:
                raise ValueError("invalid club sync reply")
            reply = json.loads(self.client.recv_exact(sock, size).decode("utf-8"))
        if not reply.get("ok"):
            raise RuntimeError(str(reply.get("message") or reply.get("error") or "club sync failed"))
        return reply

    def choose(self, conflict: dict[str, Any], mine: dict[str, Any]) -> str:
        """Both copies changed: the launcher shows both (club-conflict.json) and writes the choice (club-choice.json)."""
        choice_path = self.runtime / "club-choice.json"
        choice_path.unlink(missing_ok=True)
        (self.runtime / "club-conflict.json").write_text(json.dumps({
            "account": self.account, "message": conflict.get("message", ""), "host": conflict.get("host", {}),
            "mine": conflict.get("mine", {}), "mineSavedAt": mine.get("savedAt")}), encoding="utf-8")
        deadline = time.time() + 15 * 60
        try:
            while time.time() < deadline:
                if choice_path.exists():
                    try:
                        return str(json.loads(choice_path.read_text(encoding="utf-8")).get("choice", "cancel"))
                    except ValueError:
                        pass
                time.sleep(0.5)
            return "cancel"
        finally:
            (self.runtime / "club-conflict.json").unlink(missing_ok=True)
            choice_path.unlink(missing_ok=True)

    def sync_on_join(self) -> dict[str, Any]:
        mine = self.load()
        reply = self.call("auto", mine)
        if reply.get("action") == "conflict":
            choice = self.choose(reply, mine or {})
            if choice not in ("mine", "host"):
                return {"action": "cancelled", "message": f"No main club was chosen for '{self.account}'. Nothing was changed."}
            reply = self.call("useMine" if choice == "mine" else "useHost", mine)
            if choice == "host" and isinstance(reply.get("club"), dict):
                self.save(reply["club"], "replaced-by-host-copy", keep_backup=True)
                return {"action": "host-chosen", "message": "You chose the host's copy; your previous copy is kept in clubs\\backups.",
                        "host": reply.get("host")}
        action = reply.get("action")
        if action == "adopted":
            self.save(reply["club"], "adopted", keep_backup=True)
        elif action == "host-newer":
            self.save(reply["club"], "host-newer", keep_backup=False)
        elif action == "imported" and mine is not None and reply.get("sync"):
            self.save({**mine, "sync": reply["sync"]}, "sync", keep_backup=False)
        return {"action": action, "message": reply.get("message", ""), "host": reply.get("host")}

    def save_now(self) -> str:
        with self.lock:
            known = ((self.load() or {}).get("sync") or {}).get("version")
            reply = self.call("save", None, known)
            if isinstance(reply.get("club"), dict):
                self.save(reply["club"], "autosave", keep_backup=False)
                return f"saved generation {reply['club'].get('sync', {}).get('generation')}"
            return str(reply.get("action"))


def _club_saver(club: PortableClub, stop: threading.Event) -> None:
    while not stop.wait(60):
        try:
            club.save_now()
        except Exception as exc:          # retried next minute; the club stays on the host meanwhile
            print(f"[CLUB] save to this PC failed: {exc}", flush=True)


def cmd_club_save(args: argparse.Namespace) -> int:
    """The session's last club save (the launcher runs it before it stops the Online Client)."""
    runtime = Path(args.home) / "bridge"
    try:
        info = json.loads((runtime / "club-session.json").read_text(encoding="utf-8"))
        sys.path[:0] = [str(CLIENT)]
        import online_bridge as client  # type: ignore
        state = client.BridgeState(info["host"], int(info["port"]), runtime / "host-ca.pem", runtime)
        state.bridge_session = info["bridgeSession"]
        detail = PortableClub(client, state, Path(info["clubs"]), info["account"], runtime).save_now()
    except Exception as exc:
        return fail(f"{type(exc).__name__}: {exc}")
    return emit({"ok": True, "detail": detail})


def cmd_overview(args: argparse.Namespace) -> int:
    """The launcher Overview of the FIFA 20 host this client is signed in to (accounts, records, latest matches)."""
    runtime = Path(args.home) / "bridge"
    try:
        info = json.loads((runtime / "bridge-session.json").read_text(encoding="utf-8"))
        sys.path[:0] = [str(CLIENT)]
        import online_bridge as client  # type: ignore
        state = client.BridgeState(info["host"], int(info["port"]), runtime / "host-ca.pem", runtime)
        with state.connect() as sock:
            client.send_json(sock, {"operation": "overview", "bridgeSession": info["bridgeSession"]})
            head = client.recv_json(sock)
            if not head.get("ok"):
                return fail(str(head.get("error", "the host has no Overview (older than 3.0.7)")))
            size = int.from_bytes(client.recv_exact(sock, 4), "big")
            if size != int(head.get("length", -1)) or size > 16 * 1024 * 1024:
                return fail("invalid Overview reply")
            data = json.loads(client.recv_exact(sock, size).decode("utf-8"))
    except FileNotFoundError:
        return fail("Not signed in to a FIFA 20 host.")
    except Exception as exc:
        return fail(f"{type(exc).__name__}: {exc}")
    return emit({"ok": True, "account": info.get("account", ""), "host": info.get("host", ""), "data": data})


def cmd_friends(args: argparse.Namespace) -> int:
    """Launcher friends on the host this client is signed in to: set the list and/or the friend to play, report who is on."""
    runtime = Path(args.home) / "bridge"
    try:
        info = json.loads((runtime / "bridge-session.json").read_text(encoding="utf-8"))
        sys.path[:0] = [str(CLIENT)]
        import online_bridge as client  # type: ignore
        state = client.BridgeState(info["host"], int(info["port"]), runtime / "host-ca.pem", runtime)
        request: dict[str, Any] = {"operation": "friends", "bridgeSession": info["bridgeSession"]}
        if args.friends is not None:
            request["friends"] = [f.strip() for f in args.friends.split(",") if f.strip()][:200]
        if args.play_with is not None:
            request["playWith"] = args.play_with
        with state.connect() as sock:
            client.send_json(sock, request)
            reply = client.recv_json(sock)
    except FileNotFoundError:
        return fail("Not signed in to a FIFA 20 host.")
    except Exception as exc:
        return fail(f"{type(exc).__name__}: {exc}")
    if not reply.get("ok"):
        return fail(str(reply.get("error", "the host does not support friends (older than 3.0.7)")))
    return emit({"ok": True, "account": info.get("account", ""), "playWith": reply.get("playWith", ""),
                 "friends": reply.get("friends", [])})


# --------------------------------------------------------------------- same PC: host + guest (FIFA 21's design)
# Two FIFA 20 games on one PC reach the same 127.0.0.1 ports (the hosts file and the game's ports are PC-wide), so only
# the HOST player's Online Client listens there. A same-PC guest launcher signs in on its own (its own bridge session,
# so its own account and club) and registers each of its game processes in <host client>/bridge/same-pc-guests/<pid>.json;
# the host's Online Client finds the process that owns every local connection (Windows TCP table) and tunnels a
# registered game's connections with that guest's session, the same way FIFA 21's forwarder routes by owner process.
SAME_PC_DIR = "same-pc-guests"


def tcp_owner_pid(client: tuple[str, int], server_port: int) -> int:
    """The process that owns the client side of a local TCP connection to 127.0.0.1:server_port (0 if not found)."""
    import ctypes
    import ctypes.wintypes
    size = ctypes.wintypes.DWORD(0)
    get = ctypes.windll.iphlpapi.GetExtendedTcpTable
    for _ in range(4):
        buffer = ctypes.create_string_buffer(max(size.value, 1 << 16))
        size = ctypes.wintypes.DWORD(ctypes.sizeof(buffer))
        if get(buffer, ctypes.byref(size), False, 2, 5, 0) == 0:     # AF_INET, TCP_TABLE_OWNER_PID_ALL
            break
    else:
        return 0
    raw = buffer.raw
    count = int.from_bytes(raw[0:4], "little")
    want_ip = socket.inet_aton(client[0])
    for i in range(count):
        row = raw[4 + i * 24: 4 + (i + 1) * 24]                     # state, local ip, local port, remote ip, remote port, pid
        local_port = int.from_bytes(row[8:10], "big")
        remote_port = int.from_bytes(row[16:18], "big")
        if row[4:8] == want_ip and local_port == int(client[1]) and remote_port == int(server_port):
            return int.from_bytes(row[20:24], "little")
    return 0


class SamePcRouter:
    """Host side: the guest session for a connection from a registered same-PC guest game, else None."""

    def __init__(self, client: Any, runtime: Path, host: str, port: int, ca: Path):
        self.client, self.directory, self.host, self.port, self.ca = client, runtime / SAME_PC_DIR, host, port, ca
        self.directory.mkdir(parents=True, exist_ok=True)
        self.states: dict[str, Any] = {}
        self.lock = threading.Lock()

    def state_for(self, peer: tuple[str, int], server_port: int, label: str) -> Any | None:
        if not any(self.directory.glob("*.json")):
            return None
        pid = tcp_owner_pid(peer, server_port)
        registration = self.directory / f"{pid}.json"
        if not pid or not registration.exists():
            return None
        try:
            info = json.loads(registration.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None
        session = str(info.get("bridgeSession", ""))
        with self.lock:
            state = self.states.get(session)
            if state is None:
                state = self.client.BridgeState(self.host, self.port, self.ca, Path(info["runtime"]))
                state.bridge_session, state.display_name = session, str(info.get("account", ""))
                self.states[session] = state
        try:   # the guest launcher watches its own game-events file, as with its own Online Client
            with (Path(info["runtime"]) / "game-events.jsonl").open("a", encoding="utf-8") as events:
                events.write(json.dumps({"t": datetime.datetime.now().isoformat(timespec="seconds"), "target": label,
                                         "event": "tcp-connect", "detail": f"same-pc pid {pid}"}) + "\n")
        except OSError:
            pass
        return state


class _ServerView:
    """The handler's server with another bridge session (one connection only)."""

    def __init__(self, server: Any, state: Any):
        self._server, self.bridge_state = server, state

    def __getattr__(self, name: str) -> Any:
        return getattr(self._server, name)


def same_pc_handler(base: Any, router: SamePcRouter | None) -> Any:
    if router is None:
        return base

    class Routed(base):
        def setup(self) -> None:
            state = router.state_for(self.client_address, self.server.server_address[1], getattr(self.server, "label", ""))
            if state is not None:
                self.server = _ServerView(self.server, state)
            super().setup()
    return Routed


class GameObserver:
    """Observation only: records what FIFA 20 does at each local listener (connections, TLS
    handshake outcome) in runtime/game-events.jsonl. The handshake itself is the upstream one."""

    def __init__(self, runtime: Path):
        self.path = runtime / "game-events.jsonl"
        self.lock = threading.Lock()
        self.path.write_text("", encoding="utf-8")

    def event(self, target: str, event: str, detail: str = "") -> None:
        line = json.dumps({"t": datetime.datetime.now().isoformat(timespec="seconds"), "target": target, "event": event, "detail": detail})
        with self.lock, self.path.open("a", encoding="utf-8") as handle:
            handle.write(line + "\n")


def cmd_client_join(args: argparse.Namespace) -> int:
    guest_home = Path(args.home)
    runtime = guest_home / "bridge"
    runtime.mkdir(parents=True, exist_ok=True)
    for stale in ("join-result.json", "bridge-ready.json", "bridge-error.log", "game-pid.json", "club-session.json", "bridge-session.json",
                  "club-conflict.json", "club-choice.json"):
        try:
            (runtime / stale).unlink()
        except OSError:
            pass

    def result(value: dict[str, Any]) -> None:
        (runtime / "join-result.json").write_text(json.dumps(value, indent=2), encoding="utf-8")

    # The upstream FIFA 20 Online Client (runtime-source/online_bridge.py) used as a library,
    # with its own TLS context and validation unchanged (CA file = the pinned host certificate).
    sys.path[:0] = [str(CLIENT)]
    try:
        import online_bridge as client  # type: ignore
        import logging
        credentials = json.loads(sys.stdin.readline(16384) or "{}")
        host = ipv4(args.host)
        host_ca = runtime / "host-ca.pem"
        _fetch_pinned_certificate(host, args.port, args.pin, host_ca)
        logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s",
                            handlers=[logging.StreamHandler(sys.stdout),
                                      logging.FileHandler(runtime / "client-bridge.log", encoding="utf-8")])
        state = client.BridgeState(host, args.port, host_ca, runtime)
        # Tell the host which of its addresses this PC dialed (LAN, router-forwarded or relay) so the
        # gameplay relay address it hands to the game is one this PC can reach. The upstream server
        # already reads this optional "relayHost" hello field; nothing else in the protocol changes.
        original_send = client.send_json

        def send_json_with_relay_host(sock: Any, value: dict[str, Any]) -> None:
            if value.get("operation") in ("attach", "http_session"):
                value = {**value, "relayHost": host}
            original_send(sock, value)
        client.send_json = send_json_with_relay_host
        if str(credentials.get("username", "")) == ACCOUNT_USER:
            _account_login(client, state, str(credentials.get("account", "")), str(credentials.get("password", "")), host,
                           [str(f) for f in credentials.get("friends") or [] if isinstance(f, str)])
        else:
            state.login(str(credentials.get("username", "")), str(credentials.get("password", "")))
        credentials = {}
    except Exception as exc:
        result({"ok": False, "stage": "sign-in", "error": f"{type(exc).__name__}: {exc}"})
        return 4
    # The signed-in bridge session, for the launcher's friends requests (helper "friends") while this client runs.
    (runtime / "bridge-session.json").write_text(json.dumps({
        "host": host, "port": args.port, "bridgeSession": state.bridge_session, "account": state.display_name}), encoding="utf-8")
    club_report: dict[str, Any] = {"action": "off"}
    if args.clubs and state.display_name:
        club = PortableClub(client, state, Path(args.clubs), state.display_name, runtime)
        try:
            club_report = club.sync_on_join()
        except ClubSyncUnsupported:
            club_report = {"action": "unsupported", "message": "This host is older than 3.0.7 and cannot load your main club; "
                                                               "you play this host's own copy. Ask the host to update."}
        except Exception as exc:
            club_report = {"action": "failed", "message": f"Your main club could not be loaded: {exc}"}
        if club_report["action"] == "cancelled":
            result({"ok": False, "stage": "club", "error": club_report["message"]})
            return 4
        if club_report["action"] not in ("unsupported", "failed"):
            (runtime / "club-session.json").write_text(json.dumps({
                "host": host, "port": args.port, "bridgeSession": state.bridge_session, "account": state.display_name,
                "clubs": str(args.clubs)}), encoding="utf-8")
            threading.Thread(target=_club_saver, args=(club, threading.Event()), name="club-saver", daemon=True).start()
    result({"ok": True, "stage": "signed-in", "role": args.role, "personaId": state.persona_id, "displayName": state.display_name,
            "client": "online_bridge.py", "host": host, "club": club_report})

    # The upstream client arms its in-memory CardsDLL guards on certain FUT requests (V61.8 defaults: armed).
    # Remove switch-off flags left by older Anti Revival builds so the original behaviour applies.
    for flag in ("disable-native-kit-ping.flag", "disable-match-end-guard.flag"):
        try:
            (runtime / flag).unlink()
        except OSError:
            pass
    # The game-facing listeners use the Online Client's own certificate (certs/spring18-*.pem), exactly as
    # online_bridge.main() does: it is issued by the local CA that PATCH_RUNNING_FIFA20_TRUST.py installs.
    local_context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    local_context.load_cert_chain(str(CLIENT / "certs" / "spring18-cert.pem"), str(CLIENT / "certs" / "spring18-key.pem"))
    observer = GameObserver(runtime)

    class ObservedTLSServer(client.LocalTLSServer):
        """Same accept + wrap_socket as client.LocalTLSServer.get_request, plus an event log."""
        label = "tls"

        def get_request(self):  # type: ignore[override]
            raw, address = client.ReusableThreadingTCPServer.get_request(self)
            observer.event(self.label, "tcp-connect", f"{address[0]}:{address[1]}")
            try:
                secured = self.context.wrap_socket(raw, server_side=True)
            except ssl.SSLError as exc:
                observer.event(self.label, "tls-handshake-failed", str(exc.reason or exc))
                raw.close()
                raise
            except Exception as exc:
                observer.event(self.label, "tls-handshake-failed", f"{type(exc).__name__}: {exc}")
                raw.close()
                raise
            observer.event(self.label, "tls-handshake-ok", secured.version() or "")
            return secured, address

    class ObservedTCPServer(client.ReusableThreadingTCPServer):
        label = "tcp"

        def get_request(self):  # type: ignore[override]
            request = super().get_request()
            observer.event(self.label, "tcp-connect", f"{request[1][0]}:{request[1][1]}")
            return request

    if args.same_pc:
        # A same-PC guest: the host's Online Client already listens on this PC's game ports and routes this account's
        # games (registered by the launcher) with this session. Signed in and club loaded: ready, nothing to listen on.
        (runtime / "bridge-ready.json").write_text(json.dumps({
            "ready": True, "pid": os.getpid(), "server": host, "bridgePort": args.port, "personaId": state.persona_id,
            "displayName": state.display_name, "samePc": args.same_pc, "client": "online_bridge.py", "role": args.role}, indent=2),
            encoding="utf-8")
        state.log.info("ANTI REVIVAL SAME-PC GUEST READY persona=%d display=%s host=%s:%d via %s",
                       state.persona_id, state.display_name, host, args.port, args.same_pc)
        try:
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            return 0
    router = SamePcRouter(client, runtime, host, args.port, host_ca) if args.role == "host" else None

    def make(port: int, target: str, label: str, tls: bool):
        handler = same_pc_handler(client.TunnelHandler, router)
        server = (ObservedTLSServer(("127.0.0.1", port), handler, local_context) if tls
                  else ObservedTCPServer(("127.0.0.1", port), handler))
        server.label = label
        server.bridge_state = state
        server.bridge_target = target
        return server

    offset = int(args.local_port_offset)
    ports = {"redirector": 42230, "blaze": 44321, "fut-tls": 443, "fut": args.fut_port, "qos": 17502, "easw": 42232}
    ports = {name: port + offset for name, port in ports.items()}
    servers: list[Any] = []
    try:
        servers.append(make(ports["blaze"], "blaze", "blaze", False))
        servers.append(make(ports["fut-tls"], "fut", "fut-tls", True))
        servers.append(make(ports["fut"], "fut", "fut-http", False))
        servers.append(make(ports["qos"], "qos", "qos-http", False))
        servers.append(make(ports["easw"], "easw", "easw", False))
        redirector = ObservedTLSServer(("127.0.0.1", ports["redirector"]), same_pc_handler(client.RedirectorHandler, router), local_context)
        redirector.label = "redirector"
        redirector.bridge_state = state  # type: ignore[attr-defined]
        servers.append(redirector)
    except OSError as exc:
        (runtime / "bridge-error.log").write_text(f"local port busy: {exc}", encoding="utf-8")
        for server in servers:
            server.server_close()
        return 3
    for server in servers:
        threading.Thread(target=server.serve_forever, daemon=True).start()
    (runtime / "bridge-ready.json").write_text(json.dumps({
        "ready": True, "pid": os.getpid(), "server": host, "bridgePort": args.port, "personaId": state.persona_id,
        "displayName": state.display_name, "localPorts": sorted(ports.values()), "client": "online_bridge.py", "role": args.role}, indent=2), encoding="utf-8")
    state.log.info("ANTI REVIVAL CLIENT READY role=%s persona=%d display=%s host=%s:%d (upstream online_bridge client)",
                   args.role, state.persona_id, state.display_name, host, args.port)
    try:
        while True:
            time.sleep(1)
    except KeyboardInterrupt:
        return 0
    finally:
        for server in servers:
            server.shutdown()
            server.server_close()


def cmd_client_verify(args: argparse.Namespace) -> int:
    port = args.fut_port + args.local_port_offset
    checks = []
    registration = None
    if args.same_pc:
        # Same-PC guest: these checks go through the host's Online Client, registered as this guest's process, so they
        # prove the routing a guest game gets (its own account, club and Blaze session).
        info = json.loads((Path(args.home) / "bridge" / "bridge-session.json").read_text(encoding="utf-8"))
        registration = Path(args.same_pc) / SAME_PC_DIR / f"{os.getpid()}.json"
        registration.parent.mkdir(parents=True, exist_ok=True)
        registration.write_text(json.dumps({"bridgeSession": info["bridgeSession"], "account": info.get("account", ""),
                                            "runtime": str(Path(args.home) / "bridge"), "verify": True}), encoding="utf-8")
    try:
        return _client_verify_checks(args, port, checks)
    finally:
        if registration is not None:
            registration.unlink(missing_ok=True)


def _client_verify_checks(args: argparse.Namespace, port: int, checks: list[dict[str, Any]]) -> int:
    try:
        status, body = http_get(f"http://127.0.0.1:{port}/localfut/v1/me", 20)
        me = json.loads(body) if status == 200 else {}
        ok = status == 200 and int(me.get("personaId", 0) or 0) > 0
        checks.append({"name": "FUT session through bridge", "required": True, "ok": ok,
                       "detail": f"persona {me.get('personaId')} '{me.get('displayName')}'" if ok else f"HTTP {status}: {body[:200]!r}"})
    except Exception as exc:
        checks.append({"name": "FUT session through bridge", "required": True, "ok": False, "detail": f"{type(exc).__name__}: {exc}"})
    try:
        status, body = http_get(f"http://127.0.0.1:{port}/localfut/v1/odyssey/stats", 20)
        stats = json.loads(body) if status == 200 else {}
        checks.append({"name": "Online club on host", "required": True, "ok": status == 200 and bool(stats.get("clubName")),
                       "detail": f"club '{stats.get('clubName')}', {stats.get('coins')} coins" if status == 200 else f"HTTP {status}"})
    except Exception as exc:
        checks.append({"name": "Online club on host", "required": True, "ok": False, "detail": f"{type(exc).__name__}: {exc}"})
    blaze_port = 44321 + args.local_port_offset
    try:
        # Fire2 Util.Ping (component 9, command 2), the same frame layout the backend builds.
        ping = ((0).to_bytes(4, "big") + (0).to_bytes(2, "big") + (9).to_bytes(2, "big") + (2).to_bytes(2, "big")
                + (77).to_bytes(3, "big") + bytes([(4 & 0x07) << 5, 0, 0]))
        with socket.create_connection(("127.0.0.1", blaze_port), timeout=10) as blaze:
            blaze.settimeout(10)
            blaze.sendall(ping)
            head = _recv_exact(blaze, 16)
        component, command = int.from_bytes(head[6:8], "big"), int.from_bytes(head[8:10], "big")
        checks.append({"name": "Blaze through bridge", "required": True, "ok": (component, command) == (9, 2),
                       "detail": f"127.0.0.1:{blaze_port} Fire2 Util.Ping answered by the host (component {component}, command {command})"})
    except Exception as exc:
        checks.append({"name": "Blaze through bridge", "required": True, "ok": False,
                       "detail": f"127.0.0.1:{blaze_port}: {type(exc).__name__}: {exc}"})
    return emit({"ok": all(c["ok"] for c in checks if c["required"]), "role": args.role, "checks": checks})


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = parser.add_subparsers(dest="command", required=True)
    p = sub.add_parser("host-prepare"); p.add_argument("--home", required=True); p.add_argument("--address", required=True)
    p.add_argument("--candidates", default="")
    p.add_argument("--relay-end", dest="relay_end", type=int, default=0, help="last gameplay relay port the router forwarded")
    p.add_argument("--bind", default="", help="this PC's LAN address: the host's UDP (QoS, gameplay relay) is bound to it")
    p.set_defaults(func=cmd_host_prepare)
    p = sub.add_parser("host-serve"); p.add_argument("--home", required=True); p.set_defaults(func=cmd_host_serve)
    p = sub.add_parser("admin-serve"); p.add_argument("--home", required=True); p.set_defaults(func=cmd_admin_serve)
    p = sub.add_parser("remote-panel"); p.add_argument("--host", required=True); p.add_argument("--port", type=int, default=44322)
    p.add_argument("--key", required=True); p.add_argument("--listen", type=int, default=18462); p.set_defaults(func=cmd_remote_panel)
    p = sub.add_parser("db"); p.add_argument("action", choices=["status", "stop", "migrate", "rollback"])
    p.add_argument("--home", required=True); p.set_defaults(func=cmd_db)
    p = sub.add_parser("host-verify"); p.add_argument("--home", required=True); p.add_argument("--server-log", default="")
    p.set_defaults(func=cmd_host_verify)
    p = sub.add_parser("pass-create"); p.add_argument("--home", required=True); p.add_argument("--name", required=True)
    p.add_argument("--club", default=""); p.add_argument("--abbr", default=""); p.set_defaults(func=cmd_pass_create)
    p = sub.add_parser("pass-list"); p.add_argument("--home", required=True); p.set_defaults(func=cmd_pass_list)
    p = sub.add_parser("pass-revoke"); p.add_argument("--home", required=True); p.add_argument("--username", required=True)
    p.set_defaults(func=cmd_pass_revoke)
    p = sub.add_parser("guest-probe"); p.add_argument("--host", required=True); p.add_argument("--port", type=int, default=BRIDGE_PORT)
    p.add_argument("--pin", default=""); p.add_argument("--qos-port", type=int, default=QOS_PUBLIC_PORT); p.set_defaults(func=cmd_guest_probe)
    # client-join / client-verify: the Online Client for exactly one mode (--role host = the host's own player).
    p = sub.add_parser("client-join"); p.add_argument("--role", choices=["host", "guest"], required=True)
    p.add_argument("--home", required=True); p.add_argument("--host", required=True)
    p.add_argument("--port", type=int, default=BRIDGE_PORT); p.add_argument("--pin", required=True)
    p.add_argument("--fut-port", type=int, default=FUT_ADVERTISED_PORT); p.add_argument("--local-port-offset", type=int, default=0)
    p.add_argument("--clubs", default="", help="portable clubs folder (FIFA20Online/clubs); empty = no club sync")
    p.add_argument("--same-pc", dest="same_pc", default="", help="the host player's client bridge folder on this PC (same-PC guest)")
    p.set_defaults(func=cmd_client_join)
    p = sub.add_parser("club-save"); p.add_argument("--home", required=True); p.set_defaults(func=cmd_club_save)
    p = sub.add_parser("accounts-prune"); p.add_argument("--home", required=True); p.add_argument("--keep", required=True)
    p.add_argument("--dry-run", action="store_true"); p.set_defaults(func=cmd_accounts_prune)
    p = sub.add_parser("accounts-add"); p.add_argument("--home", required=True); p.add_argument("--names", required=True)
    p.set_defaults(func=cmd_accounts_add)
    p = sub.add_parser("overview"); p.add_argument("--home", required=True); p.set_defaults(func=cmd_overview)
    p = sub.add_parser("friends"); p.add_argument("--home", required=True); p.add_argument("--friends", default=None)
    p.add_argument("--play-with", dest="play_with", default=None); p.set_defaults(func=cmd_friends)
    p = sub.add_parser("client-verify"); p.add_argument("--role", choices=["host", "guest"], required=True)
    p.add_argument("--fut-port", type=int, default=FUT_ADVERTISED_PORT)
    p.add_argument("--local-port-offset", type=int, default=0)
    p.add_argument("--home", default=""); p.add_argument("--same-pc", dest="same_pc", default=""); p.set_defaults(func=cmd_client_verify)
    args = parser.parse_args(argv)
    try:
        return int(args.func(args) or 0)
    except (ValueError, OSError) as exc:
        return fail(str(exc))


if __name__ == "__main__":
    raise SystemExit(main())
