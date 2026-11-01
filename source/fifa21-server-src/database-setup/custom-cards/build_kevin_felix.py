"""Owner request, 2026-10-31 (release 3.1.11): a 99 João Félix in the red design (rarity 100), grant-only (no pack, pick, SBC or
Draft offers it; the server grants it to Kevin's club), and every Icon card at the rating the owner chose.
Writes migrations/211-kevin-felix-prime-icons.sql and updates custom-players.json and rules/cards.json.
Run once (the card's resource id is pinned from custom-players.json when run again):  python build_kevin_felix.py
"""
import json
import re
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATIONS = HERE.parent / "migrations"
REVISION = 1 << 24
BASE = 201569036            # João Félix's 93 Path to Glory card: his attributes and traits are the starting point (as 3.1.11 shipped)
STATS = BASE
KEY = "João Félix|100|Kevin"
# Owner, 2026-10-31: every Icon card's rating, chosen card by card (Baby, Mid, Prime).
RATINGS = {"Agüero": (89, 93, 95), "Beckham": (90, 93, 96), "Xavi": (93, 95, 97), "Robben": (89, 92, 94),
           "Hazard": (89, 94, 97), "Iniesta": (92, 95, 97), "Buffon": (93, 94, 97), "Ibrahimović": (90, 93, 95),
           "Rooney": (91, 93, 95), "Guillermo Ochoa": (87, 90, 93), "Javier Hernández": (88, 92, 94), "Bale": (90, 93, 96)}
VERSIONS = ("Baby", "Mid", "Prime")
SNAKE = {"sprintSpeed": "sprint_speed", "ballControl": "ball_control", "freeKickAccuracy": "free_kick_accuracy",
         "headingAccuracy": "heading_accuracy", "longPassing": "long_passing", "longShots": "long_shots",
         "shortPassing": "short_passing", "shotPower": "shot_power", "slidingTackle": "sliding_tackle",
         "standingTackle": "standing_tackle", "gkDiving": "gk_diving", "gkHandling": "gk_handling", "gkKicking": "gk_kicking",
         "gkReflexes": "gk_reflexes", "gkSpeed": "gk_speed", "gkPositioning": "gk_positioning"}
GK = {"gkDiving", "gkHandling", "gkKicking", "gkReflexes", "gkSpeed", "gkPositioning"}


def raised(attributes, drop, keeper):
    """Every attribute of the card's own kind (outfield or goalkeeping) moved by `drop`, within 1..99."""
    return {k: (max(1, min(99, v + drop)) if v > 0 and (k in GK) == keeper else v) for k, v in attributes.items()}


def stats(face, attributes):
    out = {f"face_slot_{i}": v for i, v in enumerate(face)}
    out.update({SNAKE.get(k, k): v for k, v in attributes.items()})
    return out


players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
customs_path = DATA / "custom-players.json"
customs = json.loads(customs_path.read_text(encoding="utf-8"))
taken = {int(k) for k in players} | {int(k) for k in customs}

# 1. The 99 João Félix (Barcelona, as the owner's picture), every attribute +6 over his 93.
base = players[str(STATS)]
rid = next((int(k) for k, v in customs.items() if v.get("customCardKey") == KEY), None) or next(
    k * REVISION + BASE % REVISION for k in range(14, 1, -1) if k * REVISION + BASE % REVISION not in taken)
face = [min(99, v + 6) for v in base["face"]]
attributes = raised(base["attributes"], 6, False)
entry = {k: base[k] for k in ("name", "firstName", "lastName", "commonName", "preferredPosition", "preferredFoot", "workRateAttack",
                              "workRateDefense", "weakFoot", "skillMoves", "dateOfBirth", "height", "weight", "nation", "nationName",
                              "assetId")}
entry.update({"rating": 99, "leagueId": 53, "teamid": 241, "teamName": "FC Barcelona", "cardsubtypeid": 0, "rareflag": 100,
              "tier": "gold", "special": True, "face": face, "untradeable": True, "attributes": attributes,
              "dynamicImageResourceId": BASE, "customCard": "99 João Félix AR Red", "customCardSource": "owner (Kevin)",
              "customCardKey": KEY})
customs[str(rid)] = entry
card_row = (f"    (1, {rid}, {BASE}, 100, 241, 53, 38, 99, 'CF', '99 João Félix AR Red', "
            f"'{json.dumps(stats(face, attributes), ensure_ascii=False)}'::jsonb)")

# 2. Every Icon card at the owner's rating: face and attributes move by the same step.
rules_path = DATA / "rules" / "cards.json"
rules = json.loads(rules_path.read_text(encoding="utf-8"))
updates = []
for icon_rid in rules["customCards"]["iconVersions"]:
    icon = customs[str(icon_rid)]
    name, _, version = icon["customCardKey"].split("|")
    target = RATINGS[name][VERSIONS.index(version)]
    if icon["rating"] == target:
        continue
    drop = target - icon["rating"]
    keeper = icon["preferredPosition"] == "GK"
    icon.update({"rating": target, "face": [max(1, min(99, v + drop)) for v in icon["face"]],
                 "attributes": raised(icon["attributes"], drop, keeper), "customCard": f"{target} {name} Icon {version}"})
    columns = ", ".join(f"{k} = {v}" for k, v in stats(icon["face"], icon["attributes"]).items())
    updates.append(f"""UPDATE ultimateteam.player_card_definitions p SET rating = {target}, custom_card_label = '{icon["customCard"]}',
    {columns}
FROM ultimateteam.item_definitions d
WHERE d.definition_id = p.definition_id AND d.family_id = 1 AND d.native_resource_id = {icon_rid} AND p.rating <> {target};""")
customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")

# rules/cards.json: grant-only (the file a new host starts from; installed hosts get the row in the migration).
text = rules_path.read_text(encoding="utf-8")
if str(rid) not in re.search(r'"grantOnlyResourceIds": \[[^\]]*\]', text).group(0):
    text = re.sub(r'("grantOnlyResourceIds": \[)', rf"\g<1>{rid}, ", text, count=1)
    rules_path.write_text(text, encoding="utf-8")

m201 = (MIGRATIONS / "201-mahrez-cheaper-fifa-points-packs.sql").read_text(encoding="utf-8")
card_sql = m201[m201.index("-- ---------------------------------------------------------------- 2. the cards"):
                m201.index("DROP TABLE design_card_rows, design_cards, design_types;")]
card_sql = re.sub(r"INSERT INTO design_cards VALUES\n.*?;\n\n", lambda _: "INSERT INTO design_cards VALUES\n" + card_row + ";\n\n",
                  card_sql, flags=re.S)
(MIGRATIONS / "211-kevin-felix-prime-icons.sql").write_text(f"""-- Anti Revival (owner request, 2026-10-31), FIFA 21, release 3.1.11. Generated by database-setup/custom-cards/build_kevin_felix.py.
-- 1. A 99 João Félix in the red design (rarity 100), grant-only: no pack, pick, SBC, Draft or concept search offers it
--    (rules grantOnlyResourceIds). The owner grants it to Kevin's club (server grant-card).
-- 2. Every Icon card (Baby, Mid, Prime) at the rating the owner chose card by card; face and attributes move by the same
--    step. Owned copies change with the card. Replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{card_sql}SET CONSTRAINTS ALL DEFERRED;
DROP TABLE design_card_rows, design_cards;

DO $$
DECLARE last_item record;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.content_rules WHERE file = 'cards' AND path->>0 = 'grantOnlyResourceIds' AND value = '{rid}'::jsonb) THEN
        RETURN;
    END IF;
    SELECT (path->>1)::integer AS position, ordinal INTO last_item FROM ultimateteam.content_rules
    WHERE file = 'cards' AND jsonb_array_length(path) = 2 AND path->>0 = 'grantOnlyResourceIds'
    ORDER BY ordinal DESC LIMIT 1;
    IF last_item IS NULL THEN
        RETURN;
    END IF;
    UPDATE ultimateteam.content_rules SET ordinal = ordinal + 1 WHERE file = 'cards' AND ordinal > last_item.ordinal;
    INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
    VALUES ('cards', jsonb_build_array('grantOnlyResourceIds', last_item.position + 1), '{rid}'::jsonb, last_item.ordinal + 1);
END $$;

{chr(10).join(updates)}

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(211);
""", encoding="utf-8")
print("João Félix", rid, "| Icon cards changed:", len(updates))
