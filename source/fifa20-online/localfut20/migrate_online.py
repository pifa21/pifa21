"""Initialize additive online coordination storage without altering a FUT save."""
from __future__ import annotations

import json
import os
import sqlite3
import time
from pathlib import Path

try:
    from .config_loader import PROJECT_ROOT, load_config
    from .online import Account, create_repository, hash_password
    from .shared_market import MarketError, SharedMarket
except ImportError:
    from config_loader import PROJECT_ROOT, load_config
    from online import Account, create_repository, hash_password
    from shared_market import MarketError, SharedMarket


def main() -> int:
    cfg = load_config(PROJECT_ROOT)
    runtime = Path(str(cfg["runtime_root"]))
    database_url = str(cfg.get("database_url", "") or os.environ.get("LOCALFUT20_DATABASE_URL", ""))
    repository = create_repository(database_url, runtime / "data" / "online-coordination.sqlite3")
    local = Account(
        str(cfg.get("test_account_id", "local-test-account-001")),
        int(cfg["nucleus_id"]), int(cfg["persona_id"]), str(cfg["display_name"]),
        int(cfg["club_id"]), str(cfg["club_name"]), str(cfg["club_abbr"]),
        str(cfg.get("default_region", "global")), int(cfg.get("default_skill_rating", 1000)),
    )
    repository.ensure_local_account(local)
    market = SharedMarket(database_url, runtime / "data" / "online-coordination.sqlite3")
    player_databases = [Path(str(cfg["database_path"]))]
    player_databases.extend(sorted((runtime / "data" / "players").glob("persona-*.sqlite3")))
    imported_user_listings = 0
    for path in player_databases:
        if not path.exists():
            continue
        persona_id = int(cfg["persona_id"])
        if path.name.startswith("persona-"):
            try:
                persona_id = int(path.stem.split("-", 1)[1])
            except ValueError:
                continue
        conn = sqlite3.connect(path)
        conn.row_factory = sqlite3.Row
        try:
            try:
                rows = conn.execute(
                    "SELECT * FROM auctions WHERE lower(seller_type)='user'"
                ).fetchall()
            except sqlite3.OperationalError:
                rows = []
            for row in rows:
                try:
                    item = json.loads(row["item_data"] or "{}")
                    remaining = max(60, int(row["expires_at"]) - int(time.time()))
                    listing = market.list_item(
                        seller_persona_id=persona_id,
                        seller_account_id=f"legacy-persona:{persona_id}",
                        seller_session_id="legacy-migration",
                        seller_name=str(row["seller_name"]),
                        source_item_id=int(row["item_id"]), item=item,
                        starting_bid=int(row["starting_bid"]),
                        buy_now_price=int(row["buy_now_price"]), duration=remaining,
                    )
                    imported_user_listings += 1
                    if str(row["status"]) != "active" or int(row["expires_at"]) <= int(time.time()):
                        market.expire_due(now=int(listing["expires_at"]) + 1)
                except (MarketError, ValueError, TypeError, json.JSONDecodeError):
                    # Restart-safe duplicate or malformed metadata: preserve
                    # the original legacy row and continue.
                    continue
        finally:
            conn.close()
    removed_synthetic_listings = market.remove_legacy_synthetic_rows(player_databases)
    created = None
    username = os.environ.get("LOCALFUT20_BOOTSTRAP_USERNAME", "").strip()
    password = os.environ.get("LOCALFUT20_BOOTSTRAP_PASSWORD", "")
    display_name = os.environ.get("LOCALFUT20_BOOTSTRAP_DISPLAY_NAME", username).strip()
    if username and password and display_name:
        created = repository.create_account(
            username, hash_password(password), display_name,
            os.environ.get("LOCALFUT20_BOOTSTRAP_REGION", str(cfg.get("default_region", "global"))),
        )
    print(json.dumps({
        "ok": True,
        "coordinationDatabase": database_url or str(runtime / "data" / "online-coordination.sqlite3"),
        "existingFutDatabase": str(cfg["database_path"]),
        "existingFutDatabaseDeleted": False,
        "legacyUserListingsImported": imported_user_listings,
        "syntheticListingsRemoved": removed_synthetic_listings,
        "bootstrapPersonaId": created.persona_id if created else None,
    }, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
