"""Owner request, 2026-10-31 ("add more Icons wherever possible, similar to the current custom Icons"; release 3.1.12): Baby, Mid
and Prime AR Icon cards (green design, rarity 101) for FIFA 21's own Icons from his reference sheet that FIFA 21 has: Puskás,
Čech, Vidić, Ashley Cole and Fernando Torres (Totti, Cafu, Gerd Müller, McManaman and Yaya Touré are FIFA 22 Icons: no FIFA 21
player row, so no name in game). Each card is built on FIFA's own card of that version (its rating, position and stats), so the
game shows the player's own name. The Custom Icons pick sells them (rules customCards.iconVersions).
Writes migrations/212-more-icons.sql and their custom-players.json entries and rules/cards.json iconVersions.
Run once (resource ids are pinned from custom-players.json when run again):  python build_more_icons.py
"""
import json
import re
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATIONS = HERE.parent / "migrations"
REVISION = 1 << 24
# FIFA 21's own Icon cards per version: (Baby, Mid, Prime) resource ids.
ICONS = {"Puskás": (17033229, 256014, 254642), "Čech": (17033647, 256432, 48940), "Vidić": (17032973, 255758, 140601),
         "Cole": (17032570, 255355, 34079), "Fernando Torres": (17034086, 256869, 49369)}
VERSIONS = ("Baby", "Mid", "Prime")
SNAKE = {"sprintSpeed": "sprint_speed", "ballControl": "ball_control", "freeKickAccuracy": "free_kick_accuracy",
         "headingAccuracy": "heading_accuracy", "longPassing": "long_passing", "longShots": "long_shots",
         "shortPassing": "short_passing", "shotPower": "shot_power", "slidingTackle": "sliding_tackle",
         "standingTackle": "standing_tackle", "gkDiving": "gk_diving", "gkHandling": "gk_handling", "gkKicking": "gk_kicking",
         "gkReflexes": "gk_reflexes", "gkSpeed": "gk_speed", "gkPositioning": "gk_positioning"}


def sql(value):
    return str(value) if isinstance(value, int) else "'" + str(value).replace("'", "''") + "'"


players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
customs_path = DATA / "custom-players.json"
customs = json.loads(customs_path.read_text(encoding="utf-8"))
taken = {int(k) for k in players} | {int(k) for k in customs}
pinned = {v["customCardKey"]: int(k) for k, v in customs.items() if v.get("customCardKey", "").count("|") == 2}
template = next(v for v in customs.values() if v.get("customCardKey") == "Xavi|101|Baby")   # an AR Icon entry's shape

rows = []
for name, bases in ICONS.items():
    for version, base_rid in zip(VERSIONS, bases):
        base = players[str(base_rid)]
        key = f"{name}|101|{version}"
        rid = pinned.get(key) or next(k * REVISION + base_rid % REVISION for k in range(14, 1, -1)
                                      if k * REVISION + base_rid % REVISION not in taken)
        taken.add(rid)
        label = f"{base['rating']} {name} Icon {version}"
        entry = {k: base[k] for k in template if k in base}
        entry.update({"rareflag": 101, "special": True, "untradeable": True, "face": base["face"], "attributes": base["attributes"],
                      "dynamicImageResourceId": base_rid, "customCard": label,
                      "customCardSource": "FIFA 21 Icon", "customCardKey": key})
        customs[str(rid)] = entry
        stats = {f"face_slot_{i}": v for i, v in enumerate(base["face"])}
        stats.update({SNAKE.get(k, k): v for k, v in base["attributes"].items()})
        rows.append(f"    ({len(rows) + 1}, {rid}, {base_rid}, 101, 112658, 2118, {base['nation']}, {base['rating']}, "
                    f"{sql(base['preferredPosition'])}, {sql(label)}, {sql(json.dumps(stats, ensure_ascii=False))}::jsonb)")
        print(rid, label)
customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")
ids = [int(r.split(",")[1]) for r in rows]

rules_path = DATA / "rules" / "cards.json"
text = rules_path.read_text(encoding="utf-8")
current = json.loads(re.search(r'"iconVersions": (\[[^\]]*\])', text).group(1))
merged = current + [i for i in ids if i not in current]
text = re.sub(r'"iconVersions": \[[^\]]*\]', '"iconVersions": ' + json.dumps(merged), text, count=1)
rules_path.write_text(text, encoding="utf-8")

m201 = (MIGRATIONS / "201-mahrez-cheaper-fifa-points-packs.sql").read_text(encoding="utf-8")
card_sql = m201[m201.index("-- ---------------------------------------------------------------- 2. the cards"):
                m201.index("DROP TABLE design_card_rows, design_cards, design_types;")]
card_sql = re.sub(r"INSERT INTO design_cards VALUES\n.*?;\n\n", lambda _: "INSERT INTO design_cards VALUES\n" + ",\n".join(rows) + ";\n\n",
                  card_sql, flags=re.S)
appends = "\n".join(f"""    PERFORM pg_temp.add_icon_version({i});""" for i in ids)
(MIGRATIONS / "212-more-icons.sql").write_text(f"""-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.1.12. Generated by database-setup/custom-cards/build_more_icons.py.
-- Baby, Mid and Prime AR Icon cards (green design, rarity 101) for Puskás, Čech, Vidić, Ashley Cole and Fernando Torres, each
-- built on FIFA 21's own Icon card of that version (rating, position, stats, the player's own name). The Custom Icons pick sells
-- them (rules customCards.iconVersions). Nothing a club owns changes. Replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{card_sql}SET CONSTRAINTS ALL DEFERRED;
DROP TABLE design_card_rows, design_cards;

-- Appended after the last customCards.iconVersions item; later rows of the file move down one ordinal to make room.
CREATE FUNCTION pg_temp.add_icon_version(resource bigint) RETURNS void LANGUAGE plpgsql AS $$
DECLARE last_item record;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.content_rules WHERE file = 'cards' AND path->>0 = 'customCards'
               AND path->>1 = 'iconVersions' AND value = to_jsonb(resource)) THEN
        RETURN;
    END IF;
    SELECT (path->>2)::integer AS position, ordinal INTO last_item FROM ultimateteam.content_rules
    WHERE file = 'cards' AND jsonb_array_length(path) = 3 AND path->>0 = 'customCards' AND path->>1 = 'iconVersions'
    ORDER BY ordinal DESC LIMIT 1;
    IF last_item IS NULL THEN
        RETURN;
    END IF;
    UPDATE ultimateteam.content_rules SET ordinal = ordinal + 1 WHERE file = 'cards' AND ordinal > last_item.ordinal;
    INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
    VALUES ('cards', jsonb_build_array('customCards', 'iconVersions', last_item.position + 1), to_jsonb(resource), last_item.ordinal + 1);
END $$;
DO $$
BEGIN
{appends}
END $$;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(212);
""", encoding="utf-8")
print(len(rows), "cards; iconVersions", len(merged))
