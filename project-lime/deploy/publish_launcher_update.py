"""Publishes a launcher version so every launcher updates itself in place (owner, 2026-11-02).

Uploads to the VPS download point (/opt/antirevival/downloads/launcher, http://<VPS>/launcher/):
  files/<SHA-256>                  every runtime file the server does not have yet (content-addressed, so a file that did
                                   not change is never uploaded or downloaded again)
  runtime/<version>/payload-manifest.json
  Anti-Grind-Launcher.exe          the full launcher (also as Anti-Revival-Launcher.exe, its earlier name) (new players, and launchers whose exe is too old: stubApi)
  latest.json                      {version, stubApi, manifest, manifestSha256, files, download, sha256, notes}
Launchers then install only the changed files at their next start (SelfUpdate.InstallRuntimeAsync).

    py -3.14 deploy/publish_launcher_update.py --version 4.0.4 --payload <PayloadOut folder> --exe "<Anti Grind Launcher.exe>" \
        --notes "What changed."
Build both with: Publish-AntiRevival-Launcher.ps1 -Version 4.0.4 -OutputDirectory '...' -PayloadOut '...'
"""
import argparse
import hashlib
import json
import subprocess
import urllib.request
import tarfile
import tempfile
import time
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


def remote(command, bind, attempts=6):
    """An idempotent command on the VPS, retried when the connection resets."""
    for attempt in range(1, attempts + 1):
        try:
            return vps.ssh(command, bind)
        except SystemExit as error:
            if attempt == attempts:
                raise
            vps.log(f"ssh attempt {attempt} failed ({str(error).splitlines()[-1][:120]}); retrying.")
            time.sleep(3 * attempt)


CHUNK = 16 << 20
REPO = "kevthedev10/project-lime"


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def github_signed_url(exe):
    """Uploads the exe to the GitHub release 'launcher' (where the pipeline keeps it anyway) and returns the short-lived signed
    download link of that asset. The VPS downloads from GitHub at data-centre speed; the GitHub token never leaves this PC."""
    subprocess.run(["gh", "release", "upload", "launcher", str(exe), "--repo", REPO, "--clobber"], check=True, capture_output=True, text=True)
    name = Path(exe).name.replace(" ", ".")
    assets = json.loads(subprocess.run(["gh", "release", "view", "launcher", "--repo", REPO, "--json", "assets"], check=True,
                                       capture_output=True, text=True).stdout)["assets"]
    asset = next(a for a in assets if a["name"] == name)
    asset_id = asset["apiUrl"].rstrip("/").split("/")[-1]
    token = subprocess.run(["gh", "auth", "token"], check=True, capture_output=True, text=True).stdout.strip()
    request = urllib.request.Request(f"https://api.github.com/repos/{REPO}/releases/assets/{asset_id}",
                                     headers={"Authorization": f"Bearer {token}", "Accept": "application/octet-stream"})
    try:
        urllib.request.build_opener(_NoRedirect).open(request, timeout=30)
    except urllib.error.HTTPError as redirect:
        if redirect.code in (301, 302, 307) and redirect.headers.get("Location"):
            return redirect.headers["Location"]
        raise
    raise SystemExit("GitHub did not give a download link for the launcher.")


def fetch_on_vps(url, dest, want, bind):
    """The VPS downloads a file from a URL (single-quoted, never logged) and keeps it only when its SHA-256 matches."""
    if "'" in url:
        raise SystemExit("unexpected download link")
    remote(f"curl -fsSL --retry 3 -o {dest} '{url}' && sha256sum {dest}", bind)
    if remote(f"sha256sum {dest}", bind).split()[0] != want.lower():
        raise SystemExit("The launcher the VPS downloaded does not match.")


def upload(local, dest, bind, attempts=8):
    """scp with retries: the link to the VPS sometimes resets mid-transfer. The copy counts only when its SHA-256 matches.
    A large file goes in 16 MB parts (a reset repeats one part, not the whole file) joined on the VPS."""
    local = Path(local)
    if local.stat().st_size > CHUNK:
        parts_dir = Path(tempfile.mkdtemp(prefix="ar-parts-"))
        names = []
        with open(local, "rb") as f:
            for i, block in enumerate(iter(lambda: f.read(CHUNK), b"")):
                part = parts_dir / f"part{i:04d}"
                part.write_bytes(block)
                upload(part, f"{dest}.{part.name}", bind, attempts)
                part.unlink()
                names.append(f"{dest}.{part.name}")
        remote(f"cat {' '.join(names)} > {dest}.joined && mv {dest}.joined {dest} && rm -f {' '.join(names)}", bind)
        if remote(f"sha256sum {dest}", bind).split()[0] != sha256(local).lower():
            raise SystemExit(f"{local.name}: the joined upload does not match.")
        return
    want = sha256(local).lower()
    for attempt in range(1, attempts + 1):
        try:
            vps.run(["scp", *vps.ssh_args(bind), "-q", str(local), f"{vps.HOST}:{dest}"])
            if remote(f"sha256sum {dest}", bind).split()[0] == want:
                return
            vps.log(f"{Path(local).name}: checksum differs after attempt {attempt}; retrying.")
        except SystemExit as error:
            vps.log(f"{Path(local).name}: upload attempt {attempt} failed ({str(error).splitlines()[-1][:120]}); retrying.")
        time.sleep(min(30, 3 * attempt))
    raise SystemExit(f"Could not upload {local} after {attempts} attempts.")


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--version", required=True)
    parser.add_argument("--payload", type=Path, required=True, help="the -PayloadOut folder of the build")
    parser.add_argument("--exe", type=Path, required=True, help="the build's Anti Grind Launcher.exe")
    parser.add_argument("--notes", default="")
    parser.add_argument("--stub-api", type=int, default=1, help="RuntimeStore.StubApi of this build")
    parser.add_argument("--exe-via-github", action="store_true",
                        help="upload the exe to the GitHub release and let the VPS download it from there (slow uplinks to the VPS)")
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
    remote(f"sudo install -d -o antirevival -g antirevival {ROOT}/files {ROOT}/runtime/{args.version}", bind)
    have = set(remote(f"ls {ROOT}/files", bind).split())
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
    if args.exe_via_github:
        # The changed files take the same GitHub route; the temporary asset is deleted once the VPS has it.
        staged_bundle = bundle.with_name(f"ar-update-{args.version}.tar.gz")
        bundle.replace(staged_bundle)
        fetch_on_vps(github_signed_url(staged_bundle), "/tmp/ar-update.tar.gz", sha256(staged_bundle), bind)
        subprocess.run(["gh", "release", "delete-asset", "launcher", staged_bundle.name, "--repo", REPO, "--yes"], capture_output=True)
    else:
        upload(bundle, "/tmp/ar-update.tar.gz", bind)
    if args.exe_via_github:
        vps.log("Uploading the launcher to GitHub; the VPS downloads it from there.")
        fetch_on_vps(github_signed_url(args.exe), "/tmp/ar-launcher.exe", sha256(args.exe), bind)
    else:
        upload(args.exe, "/tmp/ar-launcher.exe", bind)
    latest = {
        "version": args.version, "stubApi": args.stub_api,
        "manifest": f"{PUBLIC}/runtime/{args.version}/payload-manifest.json",
        "manifestSha256": hashlib.sha256(manifest_bytes).hexdigest().upper(),
        "files": f"{PUBLIC}/files/",
        "download": f"{PUBLIC}/Anti-Grind-Launcher.exe", "sha256": sha256(args.exe), "notes": args.notes,
    }
    staged = Path(tempfile.mkdtemp(prefix="ar-latest-")) / "latest.json"
    staged.write_text(json.dumps(latest, ensure_ascii=False), encoding="utf-8")
    upload(staged, "/tmp/ar-latest.json", bind)
    # latest.json last: a launcher never sees a version whose files are not there yet.
    remote(" && ".join([
        f"sudo tar -xzf /tmp/ar-update.tar.gz -C {ROOT} --no-same-owner",
        f"sudo install -m 644 -o antirevival -g antirevival /tmp/ar-launcher.exe {ROOT}/Anti-Grind-Launcher.exe",
        # The name before Anti Grind (2026-11-04) stays too: links already shared keep working.
        f"sudo cp -p {ROOT}/Anti-Grind-Launcher.exe {ROOT}/Anti-Revival-Launcher.exe",
        f"sudo install -m 644 -o antirevival -g antirevival /tmp/ar-latest.json {ROOT}/latest.json",
        f"sudo chown -R antirevival:antirevival {ROOT}"]), bind)
    remote("rm -f /tmp/ar-update.tar.gz /tmp/ar-launcher.exe /tmp/ar-latest.json", bind)
    vps.log(f"Published {args.version}: launchers update in place at their next start.")
    print(json.dumps(latest))


if __name__ == "__main__":
    main()
