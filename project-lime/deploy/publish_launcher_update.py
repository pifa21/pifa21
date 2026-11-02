"""Publishes a launcher version so every launcher updates itself in place (owner, 2026-11-02).

Uploads to the VPS download point (/opt/antirevival/downloads/launcher, http://<VPS>/launcher/):
  files/<SHA-256>                  every runtime file the server does not have yet (content-addressed, so a file that did
                                   not change is never uploaded or downloaded again)
  runtime/<version>/payload-manifest.json
  Anti-Revival-Launcher.exe        the full launcher (new players, and launchers whose exe is too old: stubApi)
  latest.json                      {version, stubApi, manifest, manifestSha256, files, download, sha256, notes}
Launchers then install only the changed files at their next start (SelfUpdate.InstallRuntimeAsync).

    py -3.14 deploy/publish_launcher_update.py --version 4.0.4 --payload <PayloadOut folder> --exe "<Anti Revival Launcher.exe>" \
        --notes "What changed."
Build both with: Publish-AntiRevival-Launcher.ps1 -Version 4.0.4 -OutputDirectory '...' -PayloadOut '...'
"""
import argparse
import hashlib
import json
import tarfile
import tempfile
from pathlib import Path

import deploy_fifa21 as vps   # the same SSH key, host, VPN bypass and helpers

ROOT = "/opt/antirevival/downloads/launcher"
PUBLIC = f"http://{vps.PUBLIC}/launcher"


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest().upper()


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--version", required=True)
    parser.add_argument("--payload", type=Path, required=True, help="the -PayloadOut folder of the build")
    parser.add_argument("--exe", type=Path, required=True, help="the build's Anti Revival Launcher.exe")
    parser.add_argument("--notes", default="")
    parser.add_argument("--stub-api", type=int, default=1, help="RuntimeStore.StubApi of this build")
    args = parser.parse_args()
    manifest_path = args.payload / "payload-manifest.json"
    manifest_bytes = manifest_path.read_bytes()
    manifest = json.loads(manifest_bytes.decode("utf-8-sig"))
    version = json.loads((args.payload / "version.json").read_text(encoding="utf-8-sig"))["version"]
    if version != args.version:
        raise SystemExit(f"The payload is version {version}, not {args.version}.")
    for entry in manifest[:3]:                       # spot-check that the folder matches its manifest
        if sha256(args.payload / entry["Path"]) != entry["Sha256"].upper():
            raise SystemExit(f"{entry['Path']} does not match the manifest.")

    bind = vps.physical_address()
    vps.ssh(f"sudo install -d -o antirevival -g antirevival {ROOT}/files {ROOT}/runtime/{args.version}", bind)
    have = set(vps.ssh(f"ls {ROOT}/files", bind).split())
    new = {}
    for entry in manifest:
        key = entry["Sha256"].upper()
        if key not in have and key not in new:
            new[key] = args.payload / entry["Path"]
    size = sum(p.stat().st_size for p in new.values())
    vps.log(f"{len(manifest)} files in {args.version}; {len(new)} new on the server ({size / 1048576:.1f} MB).")

    bundle = Path(tempfile.mkdtemp(prefix="ar-update-")) / "update.tar.gz"
    with tarfile.open(bundle, "w:gz", compresslevel=6) as tar:
        for key, path in new.items():
            tar.add(path, arcname=f"files/{key}")
        tar.add(manifest_path, arcname=f"runtime/{args.version}/payload-manifest.json")
    vps.run(["scp", *vps.ssh_args(bind), "-q", str(bundle), f"{vps.HOST}:/tmp/ar-update.tar.gz"])
    vps.run(["scp", *vps.ssh_args(bind), "-q", str(args.exe), f"{vps.HOST}:/tmp/ar-launcher.exe"])
    latest = {
        "version": args.version, "stubApi": args.stub_api,
        "manifest": f"{PUBLIC}/runtime/{args.version}/payload-manifest.json",
        "manifestSha256": hashlib.sha256(manifest_bytes).hexdigest().upper(),
        "files": f"{PUBLIC}/files/",
        "download": f"{PUBLIC}/Anti-Revival-Launcher.exe", "sha256": sha256(args.exe), "notes": args.notes,
    }
    staged = Path(tempfile.mkdtemp(prefix="ar-latest-")) / "latest.json"
    staged.write_text(json.dumps(latest, ensure_ascii=False), encoding="utf-8")
    vps.run(["scp", *vps.ssh_args(bind), "-q", str(staged), f"{vps.HOST}:/tmp/ar-latest.json"])
    # latest.json last: a launcher never sees a version whose files are not there yet.
    vps.ssh(" && ".join([
        f"sudo tar -xzf /tmp/ar-update.tar.gz -C {ROOT} --no-same-owner",
        f"sudo install -m 644 -o antirevival -g antirevival /tmp/ar-launcher.exe {ROOT}/Anti-Revival-Launcher.exe",
        f"sudo install -m 644 -o antirevival -g antirevival /tmp/ar-latest.json {ROOT}/latest.json",
        f"sudo chown -R antirevival:antirevival {ROOT}",
        "rm -f /tmp/ar-update.tar.gz /tmp/ar-launcher.exe /tmp/ar-latest.json"]), bind)
    vps.log(f"Published {args.version}: launchers update in place at their next start.")
    print(json.dumps(latest))


if __name__ == "__main__":
    main()
