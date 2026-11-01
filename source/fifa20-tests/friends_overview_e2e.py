"""Friends, Play a Friend and the FIFA 20 Overview through the real bridge of a RUNNING test host: two accounts sign in
(account code), each writes the bridge-session file the launcher's helper uses, then the helper commands 'friends' and
'overview' run exactly as the launcher runs them. Not a unit test. Usage: python friends_overview_e2e.py --home <test home>"""
import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "fifa20-online"
sys.path[:0] = [str(ROOT), str(ROOT / "runtime-source")]
import anti_revival_fifa20 as helper  # noqa: E402
import online_bridge as client  # noqa: E402


def sign_in(home: Path, name: str, host: str, scratch: Path) -> Path:
    client_home = scratch / name
    runtime = client_home / "bridge"
    runtime.mkdir(parents=True, exist_ok=True)
    pin = helper.ensure_certificate(home / "certs" / "bridge-cert.pem", home / "certs" / "bridge-key.pem", "", [])
    helper._fetch_pinned_certificate(host, helper.BRIDGE_PORT, pin, runtime / "host-ca.pem")
    state = client.BridgeState(host, helper.BRIDGE_PORT, runtime / "host-ca.pem", runtime)
    helper._account_login(client, state, name, (home / "account-token.txt").read_text().strip(), host, [])
    (runtime / "bridge-session.json").write_text(json.dumps({"host": host, "port": helper.BRIDGE_PORT,
                                                             "bridgeSession": state.bridge_session, "account": name}))
    return client_home


def run(*args: str) -> dict:
    done = subprocess.run([sys.executable, str(ROOT / "anti_revival_fifa20.py"), *args], capture_output=True, text=True, timeout=120)
    return json.loads([l for l in done.stdout.splitlines() if l.startswith("{")][-1])


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", required=True)
    ap.add_argument("--host", default="192.168.1.6")
    args = ap.parse_args()
    home = Path(args.home)
    if not helper._hosting(helper.host_paths(home)):
        sys.exit("REFUSED: the host on this PC is not the one from --home")
    scratch = home / "e2e-clients"
    stamp = str(int(time.time()))[-5:]
    a, b = "fa" + stamp, "fb" + stamp
    home_a, home_b = sign_in(home, a, args.host, scratch), sign_in(home, b, args.host, scratch)
    r = run("friends", "--home", str(home_a), "--friends", f"{b},nobody{stamp}", "--play-with", b)
    print("A friends:", r)
    assert r["ok"] and r["playWith"] == b.lower(), r
    rows = {f["name"].lower(): f for f in r["friends"]}
    assert rows[b]["known"] and not rows[b]["mutual"] and not rows[f"nobody{stamp}"]["known"], rows
    r = run("friends", "--home", str(home_b), "--friends", a, "--play-with", a)
    rows = {f["name"].lower(): f for f in r["friends"]}
    print("B friends:", r)
    assert rows[a]["mutual"] and rows[a]["playingWithYou"], rows
    r = run("friends", "--home", str(home_a), "--play-with", "")
    assert r["playWith"] == "", r
    overview = run("overview", "--home", str(home_a))
    names = [acc["name"] for acc in overview["data"]["accounts"]]
    print("overview accounts:", names)
    assert overview["ok"] and a in names and b in names, overview
    print("PASS friends list, mutual status, play-a-friend set/clear and the FIFA 20 Overview through the real bridge")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
