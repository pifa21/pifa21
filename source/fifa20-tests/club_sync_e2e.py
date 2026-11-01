"""Portable clubs end to end against a RUNNING host copy: signs in through the real bridge (account code) with the real
Online Client library and runs the client's PortableClub steps (join sync, save). Not a unit test; release testing runs it.

Usage: python club_sync_e2e.py --home <host home copy> --account <name> --clubs <scratch clubs folder> [--step join|save]"""
import argparse
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "fifa20-online"
sys.path[:0] = [str(ROOT), str(ROOT / "runtime-source")]
import anti_revival_fifa20 as helper  # noqa: E402
import online_bridge as client  # noqa: E402


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", required=True)
    ap.add_argument("--account", required=True)
    ap.add_argument("--clubs", required=True)
    ap.add_argument("--step", default="join")
    ap.add_argument("--host", default="127.0.0.1")
    args = ap.parse_args()
    # Never against the player's real host: the host answering here must be THIS home's (its own certificate).
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online"))
    import anti_revival_fifa20 as _helper
    if not _helper._hosting(_helper.host_paths(Path(args.home))):
        sys.exit("REFUSED: the host on this PC is not the one from --home (give the test home its own certificate)")
    home = Path(args.home)
    runtime = Path(args.clubs).parent / "bridge"
    runtime.mkdir(parents=True, exist_ok=True)
    pin = json.loads(Path(home / "host-settings.json").read_text())  # noqa: F841  (host prepared)
    ca = runtime / "host-ca.pem"
    pin_hex = helper.ensure_certificate(home / "certs" / "bridge-cert.pem", home / "certs" / "bridge-key.pem", "", [])
    helper._fetch_pinned_certificate(args.host, helper.BRIDGE_PORT, pin_hex, ca)
    state = client.BridgeState(args.host, helper.BRIDGE_PORT, ca, runtime)
    helper._account_login(client, state, args.account, (home / "account-token.txt").read_text().strip(), args.host)
    club = helper.PortableClub(client, state, Path(args.clubs), state.display_name, runtime)
    out = club.sync_on_join() if args.step == "join" else {"saved": club.save_now()}
    saved = club.load() or {}
    print(json.dumps({"persona": state.persona_id, "result": out, "file": {
        "exists": club.path.exists(), "sync": saved.get("sync"), "summary": saved.get("summary")}}, default=str))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
