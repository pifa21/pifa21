"""Turn a compiled names ModData into the launcher's small payload (fifa21-online/client-mods/names).
usage: make-payload.py <game dir> <compiled ModData> <payload dir>

FMT copies all game data into ModData and changes only a few files (rewritten tocs, CAS files with bytes appended).
The payload keeps just those: whole replacements for the tocs and the appended tails for the CAS files, each tied to
the exact original file (sha256), so the launcher builds ModData from the player's own game files."""
import hashlib, json, os, shutil, sys
from pathlib import Path

game, mod, out = (Path(a) for a in sys.argv[1:4])


def sha(path, size=None):
    h, left = hashlib.sha256(), size if size is not None else path.stat().st_size
    with open(path, "rb") as f:
        while left > 0:
            block = f.read(min(left, 1 << 22))
            h.update(block)
            left -= len(block)
    return h.hexdigest()


if out.exists():
    shutil.rmtree(out)
(out / "files").mkdir(parents=True)
entries = []
for path in sorted(p for p in mod.rglob("*") if p.is_file()):
    rel = path.relative_to(mod).as_posix()
    if rel == "FIFA21.exe":
        continue
    orig = game / rel
    if not orig.is_file():
        raise SystemExit(f"new file not supported: {rel}")
    osize, nsize = orig.stat().st_size, path.stat().st_size
    if osize == nsize and os.path.getmtime(orig) == os.path.getmtime(path):
        continue   # untouched copy (FMT keeps the original timestamps)
    name = rel.replace("/", "_")
    entry = {"path": rel, "sourceSize": osize, "sourceSha256": sha(orig), "resultSize": nsize, "resultSha256": sha(path), "data": name}
    if nsize > osize and sha(path, osize) == entry["sourceSha256"]:
        entry["kind"] = "append"
        with open(path, "rb") as f:
            f.seek(osize)
            (out / "files" / name).write_bytes(f.read())
    else:
        entry["kind"] = "replace"
        shutil.copyfile(path, out / "files" / name)
    entries.append(entry)
    print(entry["kind"], rel, osize, "->", nsize)
revision = hashlib.sha256(json.dumps(entries, sort_keys=True).encode()).hexdigest()
(out / "manifest.json").write_text(json.dumps({"schema": 1, "revision": revision, "files": entries}, indent=1), encoding="utf-8")
print("revision", revision)
