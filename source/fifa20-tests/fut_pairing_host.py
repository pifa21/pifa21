"""Online pairing end to end against a RUNNING test host (own certificate): two players sign in through the bridge,
search FUT Rivals over FUT HTTP (POST /match) a second apart, then start Blaze matchmaking (captured c4/k16).
Passes when the LATER searcher is HOME in its /match reply and the Blaze game is hosted by it (same-PC fix 3.0.10).
Usage: python fut_pairing_host.py --home <test host home>"""
import argparse
import json
import re
import sys
import threading
import time
from pathlib import Path

import two_player_match as tp


def fut(player: tp.Player, method: str, path: str, body: dict | None = None) -> dict:
    raw = json.dumps(body).encode() if body is not None else b""
    request = (f"{method} {path} HTTP/1.1\r\nHost: utas.mob.v1.fut.ea.com\r\nContent-Type: application/json\r\n"
               f"Content-Length: {len(raw)}\r\nConnection: close\r\n\r\n").encode() + raw
    with player._bridge() as sock:
        player._send(sock, {"operation": "attach", "version": 2, "bridgeSession": player.session, "target": "fut"})
        sock.sendall(request)
        if not player._recv(sock).get("ok"):
            raise RuntimeError("fut attach refused")
        sock.settimeout(30)
        data = b""
        while True:
            try:
                chunk = sock.recv(65536)
            except OSError:
                break
            if not chunk:
                break
            data += chunk
    head, _, rest = data.partition(b"\r\n\r\n")
    return json.loads(rest or b"{}") if head.startswith(b"HTTP/1.1 200") else {"_status": head[:40].decode(errors="replace")}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", required=True)
    ap.add_argument("--port", type=int, default=44322)
    args = ap.parse_args()
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "fifa20-online"))
    import anti_revival_fifa20 as helper
    if not helper._hosting(helper.host_paths(Path(args.home))):
        sys.exit("REFUSED: the host on this PC is not the one from --home (give the test home its own certificate)")
    token = json.loads((Path(args.home) / "host-settings.json").read_text(encoding="utf-8"))["anti_revival_account_token"]
    players = [tp.Player(f"pairtest{n}{int(time.time()) % 10000}", "127.0.0.1", args.port, token) for n in (1, 2)]
    for p in players:   # sign_in_and_attach without losing the bridge session
        with p._bridge() as sock:
            p._send(sock, {"operation": "account_login", "account": p.name, "accountToken": p.token})
            reply = p._recv(sock)
        p.persona, p.session = int(reply["personaId"]), reply["bridgeSession"]
        p.sock = p._bridge()
        p._send(p.sock, {"operation": "attach", "version": 2, "bridgeSession": p.session, "target": "blaze"})
        assert p._recv(p.sock).get("ok")
        p.sock.settimeout(1)
        threading.Thread(target=p._reader, daemon=True).start()
        fut(p, "POST", "/ut/auth", {"isReadOnly": False, "sku": "FFA20PCC", "nucleusPersonaId": p.persona})
        fut(p, "GET", "/ut/game/fifa20/rivals/user/hub")   # Rivals is the online mode of the next /match
    first, later = players
    replies: dict[int, dict] = {}
    body = {"squadId": 1, "type": "ONLINE", "matchSubType": "RIVALS_MATCH", "rivalsEventId": 2963}
    t = threading.Thread(target=lambda: replies.__setitem__(first.persona, fut(first, "POST", "/ut/game/fifa20/match", body)))
    t.start()
    time.sleep(1.0)
    replies[later.persona] = fut(later, "POST", "/ut/game/fifa20/match", body)
    t.join(20)
    home = {pid: r.get("isHomeTeam") for pid, r in replies.items()}
    print("  /match isHomeTeam:", home, "status:", {pid: r.get("_status") for pid, r in replies.items()})
    network = tp.captured_payload("fire2-rx-c30722-k20-*.bin")
    search = tp.captured_payload("fire2-rx-c4-k16-*.bin")
    for i, p in enumerate(players):
        p.send(30722, 20, 10, network)
    time.sleep(0.3)
    for i, p in enumerate(players):
        p.send(4, 16, 20 + i, search.replace(tp.varint(tp.CAPTURED_PERSONA), tp.varint(p.persona)))
        time.sleep(0.3)
    deadline = time.time() + 20
    while time.time() < deadline and not all(any(c == 4 and k == 20 for c, k, _t, _p in p.frames) for p in players):
        time.sleep(0.25)
    setups = [p_ for p in players for c, k, _t, p_ in p.frames if c == 4 and k == 20]
    night = json.loads((Path(args.home) / "runtime" / "data" / "match-settings.json").read_text()).get("timeOfDay") == "night"
    # One player quits, the other gets FIFA's NO_CONTEST: both are settled (owner's game 18 paid only the quitter).
    gid = 3_000_000_000 + int(time.time()) % 1_000_000
    end = {"gid": gid, "matchId": gid, "matchReportId": gid, "secondsPlayed": 0, "items": []}
    ends = {first.persona: fut(first, "PUT", "/ut/game/fifa20/match/end", {**end, "endReason": "QUIT"}),
            later.persona: fut(later, "PUT", "/ut/game/fifa20/match/end", {**end, "endReason": "NO_CONTEST"})}
    time.sleep(0.5)
    log = (Path(args.home) / "runtime" / "logs" / "localfut20.log").read_text(encoding="utf-8", errors="replace")
    paid = dict(re.findall(rf"MATCH-END-SETTLEMENT\] persona=(\d+) .*key=\w+:{gid} displayedReward=(\d+)", log))
    print("  match end settlement:", paid, "statuses:", {k: v.get("_status") for k, v in ends.items()})
    paired = [m for m in re.finditer(r"platform host initialized gameId=\d+ host=(\d+)|\[MATCH\] paired A=(\d+) B=(\d+) gameId=(\d+)", log)]
    hosts = re.findall(rf"\[MATCH-F20-PREMATCH\] aligned Blaze host gameId=(\d+) oldHost=\d+ newHost=({later.persona})", log)
    game_host = re.findall(rf"\[MATCH\] paired A=({first.persona}|{later.persona}) B=({first.persona}|{later.persona}) gameId=(\d+)", log)
    checks = [
        ("both /match searches answered", len(replies) == 2 and all("_status" not in r for r in replies.values())),
        ("the LATER searcher is HOME, the earlier AWAY", home == {later.persona: True, first.persona: False}),
        ("both players got their GameSetup (c4/k20)", all(any(c == 4 and k == 20 for c, k, _t, _p in p.frames) for p in players)),
        ("the Blaze game is hosted by the later searcher",
         bool(hosts) or any(int(a) == later.persona for a, _b, _g in game_host[-1:])),
        ("Night reaches both GameSetups as fifaTourToD=3", night and len(setups) >= 2
         and all(b"fifaTourToD\x00\x02" in s and b"3\x00" in s[s.find(b"fifaTourToD"):s.find(b"fifaTourToD") + 20] for s in setups)),
        ("the quitter and the player who stayed are both paid coins",
         set(paid) == {str(first.persona), str(later.persona)} and all(int(v) > 0 for v in paid.values())),
    ]
    for name, ok in checks:
        print(("PASS " if ok else "FAIL ") + name)
    return 0 if all(ok for _n, ok in checks) else 1


if __name__ == "__main__":
    sys.exit(main())
