"""AntiRevival 20 Server (FIFA 20), laid out like FIFA 21's AntiRevival21-UltimateTeam-Server:

    python -m antirevival20 serve     --home <host home>     host services (Blaze, FUT, bridge, relay, Admin Panel)
    python -m antirevival20 admin     --home <host home>     the Admin Panel alone
    python -m antirevival20 postgres  start|stop|status --home <host home>
    python -m antirevival20 migrate   --home <host home>     SQLite -> PostgreSQL (backups first, verified)
    python -m antirevival20 rollback  --home <host home>     PostgreSQL -> SQLite (everything played is kept)

Packages: antirevival20.data (PostgreSQL driver, cluster, migration), antirevival20.storage (which store a host uses);
the protocol services are localfut20/* (server.py, online.py, gameplay_relay.py, admin_panel.py), unchanged in place.
The launcher talks to the same commands through anti_revival_fifa20.py (host-serve, admin-serve, db ...).
"""
from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import anti_revival_fifa20 as helper  # noqa: E402


def main(argv: list[str]) -> int:
    if not argv:
        print(__doc__)
        return 2
    command, rest = argv[0], argv[1:]
    mapped = {"serve": ["host-serve"], "admin": ["admin-serve"], "migrate": ["db", "migrate"], "rollback": ["db", "rollback"]}
    if command == "postgres" and rest and rest[0] in ("stop", "status"):
        return helper.main(["db", rest[0], *rest[1:]])
    if command == "postgres" and rest and rest[0] == "start":
        paths = helper.host_paths(Path(rest[rest.index("--home") + 1]))
        storage = helper._storage(paths)
        storage.url()
        return helper.emit({"ok": True, **storage.status()})
    if command in mapped:
        return helper.main([*mapped[command], *rest])
    print(__doc__)
    return 2


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
