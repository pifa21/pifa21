"""Bounded offline asset-cache prewarmer for VPS maintenance windows."""
from __future__ import annotations

import argparse
import concurrent.futures
import json
from pathlib import Path

from . import server


def main() -> int:
    parser = argparse.ArgumentParser(description="Prewarm persistent FIFA 20 player-head cache")
    parser.add_argument("--resource-id", action="append", type=int, default=[])
    parser.add_argument("--manifest", type=Path, help="JSON array of resource IDs")
    parser.add_argument("--all-bundled", action="store_true", help="verify every bundled player head")
    args = parser.parse_args()
    ids = set(args.resource_id)
    if args.manifest:
        raw = json.loads(args.manifest.read_text(encoding="utf-8"))
        ids.update(int(value) for value in raw)
    if args.all_bundled:
        ids.update(int(path.stem[1:]) for path in server.ROOT.joinpath("playerheads").glob("p*.dds"))
    if not ids:
        # Default maintenance set: configured squads, currently owned cards,
        # live P2P listings and the highest-rated current special cards.
        ids.update(int(value) for value in server.CFG.get("starter_players", []))
        ids.update(int(value) for value in server.CFG.get("reserve_players", []))
        ids.update(
            int(item.get("resourceId", 0)) for item in server.DEFAULT_STATE.list_items()
            if str(item.get("itemType", "player")).lower() == "player"
        )
        ids.update(server.MARKET.active_resource_ids())
        specials = sorted(
            (
                (int(meta.get("rating", 0) or 0), int(resource_id))
                for resource_id, meta in server.PLAYER_DB.items()
                if bool(meta.get("special", False))
            ),
            reverse=True,
        )
        ids.update(resource_id for _rating, resource_id in specials[:250])
        print("selected default set from squads, club, shared market and top specials")

    def warm(resource_id: int) -> tuple[int, bool]:
        return resource_id, bool(server._cached_catalog_player_head(resource_id))

    resolved = 0
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
        for resource_id, ok in pool.map(warm, sorted(ids)):
            print(f"resource={resource_id} cached={str(ok).lower()}")
            resolved += int(ok)
    print(f"prewarm complete resolved={resolved} negative={len(ids) - resolved} total={len(ids)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
