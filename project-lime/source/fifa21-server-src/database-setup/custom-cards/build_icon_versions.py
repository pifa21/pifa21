"""Anti Revival Icons (owner request, 2026-10-31): the green (teal, rarity 101) design becomes the Icon design. The 12 Custom
Icons that are real FIFA 21 players (so FIFA shows their own name) get three cards each in it: Baby (-4), Mid (-2) and Prime
(the Custom Icon's rating), like FIFA's own Icon versions. Writes migrations/208-icon-versions.sql, their custom-players.json
entries, rules/cards.json customCards.iconVersions + customCardNames, and their heads (the Custom Icon's head).
The 8 teal design cards move to the red design (rarity 100) in the same migration; the custom card SBCs other than the
Ballon d'Or and 99-rated ones leave the SBC list; the Custom Icons pick sells the new Icons.
Run once (resource ids are pinned from custom-players.json when it is run again):  python build_icon_versions.py
"""
import json
import re
import shutil
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATIONS = HERE.parent / "migrations"
REVISION = 1 << 24
ICONS = ["Agüero", "Beckham", "Xavi", "Robben", "Hazard", "Iniesta", "Buffon", "Ibrahimović", "Rooney", "Guillermo Ochoa",
         "Javier Hernández", "Bale"]
VERSIONS = [("Baby", 4), ("Mid", 2), ("Prime", 0)]
TEAL_TO_RED = [251911244, 251889683, 251871071, 251870862, 251870438, 251891289, 251874154, 251862725]
# SBCs kept (owner: only the Ballon d'Or cards and cards rated 99); every other custom card SBC leaves the list.
SBC_OFF = [100854167, 151234029, 184740247, 201517463, 218124609, 218294679, 235039047, 251659865, 251686370, 251816263,
           251854104, 251863738, 251889987, 251909806, 251910094, 251814856, 251911244]


def sql(value):
    return "NULL" if value is None else str(value) if isinstance(value, int) else "'" + str(value).replace("'", "''") + "'"


players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
customs_path = DATA / "custom-players.json"
customs = json.loads(customs_path.read_text(encoding="utf-8"))
taken = {int(k) for k in players} | {int(k) for k in customs}
m201 = (MIGRATIONS / "201-mahrez-cheaper-fifa-points-packs.sql").read_text(encoding="utf-8")
card_sql = m201[m201.index("-- ---------------------------------------------------------------- 1. the designs"):
                m201.index("DROP TABLE design_card_rows, design_cards, design_types;") + len("DROP TABLE design_card_rows, design_cards, design_types;")]
pinned = {v["customCardKey"]: int(k) for k, v in customs.items() if v.get("customCardKey", "").count("|") == 2}

rows, number = [], 0
for name in ICONS:
    icon_rid, icon = next((int(k), v) for k, v in customs.items() if v.get("customCardKey") == f"{name}|12")
    m = re.search(rf"^\s+\((\d+), {icon_rid}, (\d+), 12, (\d+), (\d+), (\d+), (\d+), '(\w+)', '[^']*', '(\{{.*?\}})'::jsonb\)", m201, re.M)
    base, team, league, nation, rating, position, stats = int(m[2]), int(m[3]), int(m[4]), int(m[5]), int(m[6]), m[7], json.loads(m[8])
    for version, drop in VERSIONS:
        number += 1
        key = f"{name}|101|{version}"
        rid = pinned.get(key) or next(k * REVISION + base % REVISION for k in range(14, 1, -1)
                                      if k * REVISION + base % REVISION not in taken)
        taken.add(rid)
        own = {k: (v if k == "gk_speed" and v == 0 else max(1, v - drop)) for k, v in stats.items()}
        label = f"{rating - drop} {name} Icon {version}"
        entry = dict(icon)
        entry.update({"rating": rating - drop, "rareflag": 101, "face": [max(1, f - drop) for f in icon["face"]],
                      "attributes": {k: (v if v <= 0 else max(1, v - drop)) for k, v in icon["attributes"].items()},
                      "customCard": label, "customCardKey": key})
        customs[str(rid)] = entry
        rows.append((number, rid, base, 101, team, league, nation, rating - drop, position, label, json.dumps(own), icon_rid))

for rid in TEAL_TO_RED:   # the teal design cards are red design cards now
    customs[str(rid)].update({"rareflag": 100, "customCard": customs[str(rid)]["customCard"].replace("AR Teal", "AR Red")})
customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")
heads = DATA / "custom-playerheads"
for r in rows:   # the Custom Icon's head (FIFA's warm monochrome Icon portrait) on each version
    for ext in (".dds", ".png"):
        shutil.copyfile(heads / f"p{r[11]}{ext}", heads / f"p{r[1]}{ext}")

rules_path = DATA / "rules" / "cards.json"
rules_text = rules_path.read_text(encoding="utf-8")
ids = json.dumps([r[1] for r in rows])
rules_text = (re.sub(r'"iconVersions": \[[^\]]*\]', '"iconVersions": ' + ids, rules_text) if '"iconVersions"' in rules_text
              else rules_text.replace('"designsMore": [', '"iconVersions": ' + ids + ', "designsMore": [', 1))
names = {str(r[1]): r[9].split(" ", 1)[1].rsplit(" Icon ", 1)[0] for r in rows}
rules_text = re.sub(r'"customCardNames": \{([^}]*)\}', lambda mm: '"customCardNames": ' + json.dumps(
    {**json.loads("{" + mm.group(1) + "}"), **names}, ensure_ascii=False), rules_text, count=1)
rules_path.write_text(rules_text, encoding="utf-8")

values = ",\n".join("    (" + ", ".join(sql(v) for v in r[:10]) + f", {sql(r[10])}::jsonb)" for r in rows)
card_sql = re.sub(r"INSERT INTO design_cards VALUES\n.*?;\n\n", lambda _: "INSERT INTO design_cards VALUES\n" + values + ";\n\n", card_sql, flags=re.S)
red_type = """(SELECT t.card_type_id FROM ultimateteam.card_types t JOIN ultimateteam.native_rarities r ON r.native_rarity_id = t.native_rarity_id
        LEFT JOIN ultimateteam.player_card_definitions p ON p.card_type_id = t.card_type_id
        WHERE r.native_rareflag = 100 GROUP BY t.card_type_id ORDER BY count(p.definition_id) DESC, t.card_type_id LIMIT 1)"""
(MIGRATIONS / "208-icon-versions.sql").write_text(f"""-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.0.47. Generated by database-setup/custom-cards/build_icon_versions.py.
-- 1. The green (teal, rarity 101) design is the Icon design ("AR Icon"): the 12 Custom Icons that are real FIFA 21 players
--    (their own name shows) get Baby, Mid and Prime cards in it, sold by the Custom Icons pick (rules key
--    customCards.iconVersions); the Custom Icons pick is back in the Store with these 36 cards.
-- 2. The 8 teal design cards become red design cards (rarity 100).
-- 3. The custom card SBCs other than the Ballon d'Or and 99-rated cards leave the SBC list (completions are kept).
-- Nothing a club owns is lost. Replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{card_sql}

UPDATE ultimateteam.native_rarities SET name = 'AR Icon' WHERE native_rareflag = 101 AND name <> 'AR Icon';
UPDATE ultimateteam.card_types SET name = 'AR Icon' WHERE name = 'AR Teal';

UPDATE ultimateteam.player_card_definitions p
SET card_type_id = {red_type},
    custom_card_label = replace(p.custom_card_label, 'AR Teal', 'AR Red')
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id IN ({", ".join(map(str, TEAL_TO_RED))})
  AND p.custom_card_label LIKE '%AR Teal%';

UPDATE ultimateteam.sbc_live SET enabled = false
WHERE set_key IN ({", ".join(sql(f"AR_CUSTOM_{rid}") for rid in SBC_OFF)}) AND enabled;

UPDATE ultimateteam.store_packs SET store_listed = true, enabled = true,
    bio = 'A Player Pick: choose one of 5 Anti Revival Icons (Baby, Mid or Prime).'
WHERE name = 'Custom Icons';

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(208);
""", encoding="utf-8")
print(f"{len(rows)} Icon cards:", ", ".join(f"{r[1]} {r[9]}" for r in rows))
