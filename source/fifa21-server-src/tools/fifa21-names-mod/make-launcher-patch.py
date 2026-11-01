"""The launcher's Icon players patch (fifa21-online/client-mods/icon-names/patch.json): the byte differences between the
game's original fifa_ng_db.db and the one the names tool built, grouped per table and found in memory by a 64-byte anchor.
usage: make-launcher-patch.py <original db> <built db> <out patch.json>"""
import hashlib, json, sys
a, b = open(sys.argv[1], "rb").read(), open(sys.argv[2], "rb").read()
assert len(a) == len(b)
runs, i = [], 0
while i < len(a):
    if a[i] != b[i]:
        j = i
        while j < len(a) and a[j] != b[j]:
            j += 1
        runs.append((i, j)); i = j
    else:
        i += 1
# A table's header checksum changes too; loaded tables do not use it, so it is not written.
groups = [[runs[0]]]
for r in runs[1:]:
    (groups[-1].append(r) if r[0] - groups[-1][-1][1] < 0x100000 else groups.append([r]))
groups = [g for g in groups if len(g) > 1]   # the lone checksum
out = {"schema": 1, "sourceSha256": hashlib.sha256(a).hexdigest(), "groups": [
    {"anchor": a[g[0][0] - 64:g[0][0]].hex(), "anchorOffset": g[0][0] - 64,
     "changes": [{"offset": s, "original": a[s:e].hex(), "patched": b[s:e].hex()} for s, e in g]} for g in groups]}
json.dump(out, open(sys.argv[3], "w"), indent=0)
print([(hex(g[0][0]), len(g)) for g in groups])
