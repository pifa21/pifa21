"""Deploys the FIFA 21 server and its card data from this checkout to the Anti Revival VPS.

  1. builds AntiRevival21-UltimateTeam-Server for linux-x64 (single file) from source/fifa21-server-src;
  2. backs up both databases on the VPS (/usr/local/sbin/antirevival-backup);
  3. uploads the binary and the card data (custom-players.json, rules/cards.json and the custom-playerheads given by
     --heads) into /opt/antirevival/fifa21/{bin,data/ultimateteam21}; through the physical network adapter when a VPN
     tunnel would carry the upload (NekoRay made a 200 MB upload take over 10 minutes);
  4. points ar21-server / ar21-redirector at the binary, restarts them and waits for READY;
  5. checks the database is at the build's migration version and, with --card, that the card is in the catalogue and
     its portrait is served.

    py -3.14 deploy/deploy_fifa21.py [--heads all|none|p123,p456] [--card 16942210] [--skip-build]

Uses the owner's SSH key (%USERPROFILE%/.ssh/antirevival_vps). Club data is never touched (migrations only add).
"""
import argparse
import json
import os
import re
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SERVER_SRC = ROOT / "source" / "fifa21-server-src"
DATA = ROOT / "source" / "fifa21-online" / "runtime-source" / "ultimateteam21"
HOST = "azureuser@20.217.82.57"
PUBLIC = "20.217.82.57"
KEY = Path(os.environ.get("USERPROFILE", str(Path.home()))) / ".ssh" / "antirevival_vps"
BINARY = "AntiRevival21-UltimateTeam-Server"
DOTNET = Path(os.environ.get("USERPROFILE", "")) / ".dotnet10" / "dotnet.exe"


def log(message):
    print(message, flush=True)


def run(command, **kwargs):
    result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", **kwargs)
    if result.returncode != 0:
        raise SystemExit(f"Failed ({result.returncode}): {' '.join(map(str, command))}\n{result.stdout[-2000:]}\n{result.stderr[-2000:]}")
    return result.stdout


def physical_address():
    """This PC's address on its physical adapter when a VPN tunnel carries the route to the VPS, else None."""
    script = (f"$r = Find-NetRoute -RemoteIPAddress {PUBLIC} -ErrorAction SilentlyContinue | Select-Object -First 1; "
              "$a = Get-NetAdapter -InterfaceIndex $r.InterfaceIndex -ErrorAction SilentlyContinue; "
              "if ($a.InterfaceDescription -match 'tun|tap|wireguard|wintun|vpn') { "
              "Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.InterfaceDescription -notmatch 'tun|tap|wireguard|wintun|vpn|hyper-v' } "
              "| Select-Object -First 1 -ExpandProperty IPv4Address | Select-Object -ExpandProperty IPAddress }")
    out = subprocess.run(["powershell", "-NoProfile", "-Command", script], capture_output=True, text=True).stdout.strip()
    return out.splitlines()[0] if out else None


def ssh_args(bind):
    args = ["-i", str(KEY), "-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "-o", "ServerAliveInterval=15"]
    return args + (["-o", f"BindAddress={bind}"] if bind else [])


def ssh(command, bind):
    return run(["ssh", *ssh_args(bind), HOST, command])


def send(local, dest, bind):
    """Gets a local file to the VPS through a temporary asset on the GitHub release (the owner's direct uplink to the VPS is
    very slow); the VPS downloads it by a short-lived signed link and checks its SHA-256. The asset is deleted after."""
    import publish_launcher_update as pub     # its helpers; imported here because it imports this module
    try:
        pub.fetch_on_vps(pub.github_signed_url(local), dest, pub.sha256(local), bind)
    finally:
        subprocess.run(["gh", "release", "delete-asset", "launcher", Path(local).name.replace(" ", "."), "--repo", pub.REPO, "--yes"],
                       capture_output=True)


def build():
    out = Path(tempfile.mkdtemp(prefix="ar21-linux-"))
    log("Building the Linux server…")
    run([str(DOTNET) if DOTNET.exists() else "dotnet", "publish", str(SERVER_SRC / "src" / "AntiRevival21.UltimateTeam.Server"),
         "-c", "Release", "-r", "linux-x64", "--self-contained", "-p:PublishSingleFile=true", "-o", str(out), "--nologo"])
    binary = out / BINARY
    if not binary.exists():
        raise SystemExit(f"The build did not produce {binary}.")
    return binary


def current_version():
    source = next(SERVER_SRC.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs")).read_text(encoding="utf-8")
    return int(re.search(r"CurrentVersion = (\d+);", source).group(1))


def data_bundle(heads, content=False):
    """A tar of the card data to upload: paths relative to the data root."""
    files = [DATA / "custom-players.json", DATA / "rules" / "cards.json"]
    if content:   # card designs: the art FIFA downloads, its tunables and the pack reveal (add_design.py / make-designs.py)
        backgrounds = DATA / "contentfifa" / "fut" / "items" / "images" / "backgrounds" / "itemBGs"
        files += sorted(p for p in backgrounds.rglob("*") if p.is_file())
        files += sorted((DATA / "contentfifa" / "fut" / "packs" / "packopening").glob("*.json"))
        files += sorted((DATA / "sbc-art").glob("*.png"))
    folder = DATA / "custom-playerheads"
    if heads == "all":
        files += sorted(folder.glob("p*.dds")) + sorted(folder.glob("p*.png")) + [folder / "README.txt"]
    elif heads != "none":
        for name in heads.split(","):
            files += [folder / f"{name}.dds", folder / f"{name}.png"]
    bundle = Path(tempfile.mkdtemp(prefix="ar21-data-")) / "data.tar"
    with tarfile.open(bundle, "w") as tar:
        for f in files:
            if f.exists():
                tar.add(f, arcname=f.relative_to(DATA).as_posix())
    return bundle, len(files)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--heads", default="none", help="all, none, or comma-separated p<id> names to upload")
    parser.add_argument("--card", type=int, help="a resource id to verify in the catalogue and as a served portrait")
    parser.add_argument("--skip-build", action="store_true", help="upload card data only (no new migration in this deploy)")
    parser.add_argument("--content", action="store_true", help="also upload the card designs' art (after add_design.py)")
    parser.add_argument("--status", action="store_true", help="only print the services, migration, last backup and log tail")
    parser.add_argument("--backup", action="store_true", help="only back up both databases now")
    args = parser.parse_args()
    if args.status or args.backup:
        bind = physical_address()
        if args.backup:
            ssh("sudo /usr/local/sbin/antirevival-backup", bind)
        print(ssh("echo SERVICES; systemctl is-active postgresql ar21-server ar21-redirector ar20-server ar-downloads | paste -sd' '; "
                  "echo MIGRATION; sudo -u postgres psql -d ar21 -tAc 'SELECT max(version) FROM ultimateteam.schema_migrations'; "
                  "echo BACKUP; sudo ls -t /var/backups/antirevival | head -2; echo UPTIME; uptime -p; "
                  "echo LOG; journalctl -u ar21-server -u ar20-server -n 25 --no-pager -o short-iso | cut -c1-220", bind))
        return
    bind = physical_address()
    if bind:
        log(f"A VPN tunnel carries the route to the VPS; uploading from {bind} directly.")
    binary = None if args.skip_build else build()
    version = current_version()
    bundle, count = data_bundle(args.heads, args.content)

    log("Backing up both databases on the VPS…")
    ssh("sudo /usr/local/sbin/antirevival-backup", bind)
    log(f"Uploading {'the server and ' if binary else ''}{count} card data files…")
    if binary:
        send(binary, f"/tmp/{BINARY}", bind)
    send(bundle, "/tmp/ar21-data.tar", bind)
    install = []
    if binary:
        install += [f"sudo install -m 755 -o root -g root /tmp/{BINARY} /opt/antirevival/fifa21/bin/{BINARY}",
                    # The services start the renamed binary (Aurora21-* before 2026-11-02).
                    "sudo sed -i 's#/opt/antirevival/fifa21/bin/[A-Za-z0-9]*21-UltimateTeam-Server#/opt/antirevival/fifa21/bin/"
                    f"{BINARY}#' /etc/systemd/system/ar21-server.service /etc/systemd/system/ar21-redirector.service",
                    "sudo systemctl daemon-reload"]
    install += ["sudo tar -xf /tmp/ar21-data.tar -C /opt/antirevival/fifa21/data/ultimateteam21 --no-same-owner",
                "sudo chown -R antirevival:antirevival /opt/antirevival/fifa21/data/ultimateteam21",
                "rm -f /tmp/ar21-data.tar /tmp/" + BINARY,
                "sudo systemctl restart ar21-redirector ar21-server"]
    ssh(" && ".join(install), bind)

    log("Waiting for the server…")
    for _ in range(60):
        out = ssh("journalctl -u ar21-server --since '-3min' --no-pager | grep -E 'READY|Unhandled|FATAL|failed' | tail -3; "
                  "systemctl is-active ar21-server", bind)
        if "READY" in out:
            break
        if "Unhandled" in out or "FATAL" in out:
            raise SystemExit("The server failed to start:\n" + out)
        time.sleep(5)
    else:
        raise SystemExit("The server did not report READY within 5 minutes.")
    applied = ssh("sudo -u postgres psql -d ar21 -tAc 'SELECT max(version) FROM ultimateteam.schema_migrations'", bind).strip()
    log(f"Server READY; database at migration {applied} (this build: {version}).")
    if int(applied) != version:
        raise SystemExit("The database is not at this build's migration version.")
    result = {"ok": True, "migration": int(applied)}
    if args.card:
        row = ssh("sudo -u postgres psql -d ar21 -tAc \"SELECT p.rating || ' ' || p.custom_card_label FROM ultimateteam.item_definitions d "
                  f"JOIN ultimateteam.player_card_definitions p USING (definition_id) WHERE d.family_id = 1 AND d.native_resource_id = {args.card}\"", bind).strip()
        if not row:
            raise SystemExit(f"Card {args.card} is not in the VPS catalogue.")
        url = f"http://{PUBLIC}:18444/fut/playerheads/g4/single/p{args.card}.dds"
        served = ssh(f"curl -s -o /dev/null -w '%{{http_code}} %{{size_download}}' http://172.16.0.4:8090/fut/playerheads/g4/single/p{args.card}.dds", bind).strip()
        if not served.startswith("200"):
            raise SystemExit(f"The portrait is not served ({served}) at {url}.")
        log(f"Card {args.card} is live: {row}; portrait served ({served.split()[1]} bytes).")
        result.update({"card": args.card, "catalogue": row})
    print(json.dumps(result))


if __name__ == "__main__":
    main()
