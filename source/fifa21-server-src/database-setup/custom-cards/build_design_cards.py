"""Anti Revival design cards (owner request 2026-10-27): designs.json -> migrations/199-card-designs-picks-totw.sql, the cards'
custom-players.json entries and rules/cards.json customCards.designs / designSbc.

Built like build_custom_cards.py (migration 195): each card is a new FIFA 21 card of a real roster player (resource id =
k x 2^24 + the player's roster id), with the card's rating, position and face stats; its rarity is one of the owner's two
designs (100 red, 101 teal: new rarities whose art tools/custom-cards/make-designs.py adds to futitemraritytunables.json).
Club, league and nation are the base card's. The portrait is the base card's (dynamic_image_resource_id).
Run again after editing designs.json: the output is deterministic, and a card keeps the resource id it was published with.
"""
import json
import re
import sys
import unicodedata
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATION = HERE.parent / "migrations" / "199-card-designs-picks-totw.sql"
UPDATE = HERE.parent / "migrations" / "200-ballon-dor-99-merged-packs.sql"
UPDATE_201 = HERE.parent / "migrations" / "201-mahrez-cheaper-fifa-points-packs.sql"
SOURCE = "designs.json"
REVISION = 1 << 24
DESIGN_NAMES = {100: "AR Red", 101: "AR Teal", 102: "AR Ballon d'Or"}   # new rarities (make-designs.py)
ICON = 12                                    # FIFA 21's own Icon rarity: the Custom Icons
BALLON_DOR = 102
ICONS_PACK, ICONS_PRICE, ICONS_OPTIONS = "Custom Icons", 300000, 5
PICK_PACK, PICK_PRICE, PICK_OPTIONS = "Special Designs Pick", 200000, 5
RED_PACK, RED_PRICE, RED_OPTIONS, RED_MIN = "Red Picks (1 of 5)", 2000000, 5, 84
TOTW_PACK, TOTW_PRICE, TOTW_SIZE = "TOTW Pack", 100000, 5
# Migration 200 (owner, 2026-10-28): the Special Designs Pick joins the Custom Cards pick, the TOTW Pack joins the Red Picks
# (one cheaper "Red & TOTW Picks" pack; ResourcePools.StoreRedPicks holds both kinds).
RED_TOTW_PACK, RED_TOTW_PRICE = "Red & TOTW Picks (1 of 5)", 750000
CUSTOM_PACK = "Custom Cards"
CARD_COLUMNS = set("""face_slot_0 face_slot_1 face_slot_2 face_slot_3 face_slot_4 face_slot_5 acceleration sprint_speed positioning
    finishing shot_power long_shots volleys penalties vision crossing free_kick_accuracy short_passing long_passing curve agility
    balance reactions ball_control dribbling composure interceptions heading_accuracy marking standing_tackle sliding_tackle
    jumping stamina strength aggression gk_diving gk_handling gk_kicking gk_reflexes gk_speed gk_positioning""".split())
GK_OUTFIELD = {"agility": 60, "balance": 50, "jumping": 70, "reactions": 88, "stamina": 45, "strength": 78, "aggression": 30,
               "vision": 65, "composure": 70, "longPassing": 60, "shortPassing": 55, "penalties": 25}
LEAGUE_PACKS = ["Premier League Pack", "LaLiga Pack", "Serie A Pack", "Bundesliga Pack", "Ligue 1 Pack", "Rest of World Pack"]


def norm(text):
    return "".join(c for c in unicodedata.normalize("NFKD", str(text or "")) if not unicodedata.combining(c)).lower().strip()


def snake(name):
    return re.sub(r"([A-Z])", lambda m: "_" + m.group(1).lower(), name)


def sql(value):
    if value is None:
        return "NULL"
    if isinstance(value, (int, float)):
        return str(value)
    return "'" + str(value).replace("'", "''") + "'"


def points(price):
    return max(10, -(-price // 750) * 10)   # migration 192: 75 coins a point, a multiple of 10


players = json.load(open(DATA / "players.json", encoding="utf-8"))
customs_path = DATA / "custom-players.json"
customs = json.load(open(customs_path, encoding="utf-8"))
rules_path = DATA / "rules" / "cards.json"
rules_text = rules_path.read_text(encoding="utf-8")
rules = json.loads(rules_text)
red_revisions = set(json.load(open(DATA / "rules" / "pack_odds.json", encoding="utf-8"))["redRewardRevisions"])
cards = json.load(open(HERE / SOURCE, encoding="utf-8"))["cards"]
nations = {norm(p["nationName"]): p["nation"] for p in players.values() if p.get("nationName")}
previous = {int(k) for k, v in customs.items() if v.get("customCardSource") == SOURCE}
pinned = {v["customCardKey"]: int(k) for k, v in customs.items() if v.get("customCardSource") == SOURCE and "customCardKey" in v}
taken = {int(k) for k in players} | {int(k) for k in customs if int(k) not in previous}
for older in (HERE.parent / "migrations").glob("*.sql"):
    if older != MIGRATION:
        taken |= {int(n) for n in re.findall(r"\b\d{8,10}\b", older.read_text(encoding="utf-8", errors="replace"))}


icon_team = next((p["teamid"], p["leagueId"]) for p in players.values() if p.get("rareflag") == ICON)


def key_of(card):
    return f"{card['player']}|{card['design']}"


def base_card(card):
    if "base" in card:   # a stand-in: a player FIFA 21 does not have shows this roster player's name and face
        return card["base"], players[str(card["base"])]
    want, nation = norm(card["player"]), nations[norm(card["nation"])]
    flags = (0, 1, ICON) if card["design"] == ICON else (0, 1)
    found = [(int(rid), p) for rid, p in players.items()
             if want in {norm(p.get("name")), norm(p.get("commonName")), norm(p.get("lastName")),
                         norm(f"{p.get('firstName')} {p.get('lastName')}")}
             and p.get("nation") == nation and p.get("rareflag") in flags]
    if not found:
        sys.exit(f"no FIFA 21 card for {card['player']} ({card['nation']})")
    return max(found, key=lambda item: (item[1]["rareflag"] == ICON, item[1]["rating"]))


def fit(base, face, keeper):
    """Base attributes moved by each face stat's change, then nudged until FIFA's formulas give exactly `face`."""
    weights = rules["faceAttributeWeights"]["goalkeeper" if keeper else "outfield"]
    groups = [list(formula) for formula in weights] if keeper else rules["outfieldAttributeGroups"]
    camel = {k.lower(): k for k in base["attributes"]}
    attrs = dict(base["attributes"])

    def face_of():
        return [int(sum(attrs[camel[name]] * weight for name, weight in formula.items()) + 0.5) for formula in weights]

    # Unknown (0) attributes the face formulas do not use: an outfielder's goalkeeping ones take 10, as migration 195; a
    # keeper's outfield ones (FIFA's data leaves them out) take a typical top goalkeeper's, so the record is complete.
    for key in [k for k in attrs if attrs[k] <= 0 and k != "gkSpeed"]:
        attrs[key] = GK_OUTFIELD.get(key, 20) if keeper else 10 if key.lower().startswith("gk") else attrs[key]
    for group, old, new in zip(groups, face_of(), face):
        for name in group:
            attrs[camel[name]] = max(1, min(99, attrs[camel[name]] + new - old))
    for _ in range(400):
        current = face_of()
        wrong = [(i, face[i] - current[i]) for i in range(6) if current[i] != face[i]]
        if not wrong:
            return attrs
        for index, gap in wrong:
            step = 1 if gap > 0 else -1
            for name, _weight in sorted(weights[index].items(), key=lambda item: -item[1]):
                if 1 <= attrs[camel[name]] + step <= 99:
                    attrs[camel[name]] += step
                    break
    sys.exit(f"attributes could not reproduce {face}")


rows, entries, used = [], {}, set()
for number, card in enumerate(cards, 1):
    base_rid, base = base_card(card)
    name = base.get("commonName") or base["name"]
    player_id = base_rid % REVISION
    rid = pinned.get(key_of(card)) or next((k * REVISION + player_id for k in range(15, 1, -1) if k not in red_revisions
                                    and (k * REVISION + player_id) not in taken | used | set(pinned.values())), None)
    if rid is None:
        sys.exit(f"{name}: no free resource id for player {player_id}")
    used.add(rid)
    attrs = fit(base, card["face"], card["position"] == "GK")
    label = f"{card['rating']} {card['player']} {DESIGN_NAMES.get(card['design'], 'Icon')}"
    nation = nations[norm(card["nation"])]
    team, league = icon_team if card["design"] == ICON else (base["teamid"], base["leagueId"])
    team_name = base.get("teamName")
    if "club" in card:   # owner, 2026-10-31: the club he plays for on the card (Ribéry: FC Bayern, migration 204)
        team, league, team_name = card["club"]["teamid"], card["club"]["leagueId"], card["club"]["teamName"]
    entry = {k: v for k, v in base.items() if k not in ("attributes", "wefutCard", "rarityName", "rarityClass",
                                                       "dynamicImageResourceId", "version", "resourceId")}
    entry.update({"rating": card["rating"], "preferredPosition": card["position"], "rareflag": card["design"],
                  "nation": nation, "nationName": card["nation"], "teamid": team, "leagueId": league, "teamName": team_name,
                  "special": True, "cardsubtypeid": 0, "tier": "gold", "untradeable": True, "face": card["face"],
                  "attributes": attrs, "dynamicImageResourceId": base_rid, "customCard": label, "customCardSource": SOURCE, "customCardKey": key_of(card)})
    if card["design"] == ICON:
        entry["teamName"] = "Icons"
    entry.pop("leagueName", None)
    entries[str(rid)] = entry
    rows.append({"number": number, "rid": rid, "base": base_rid, "rareflag": card["design"], "rating": card["rating"],
                 "position": card["position"], "label": label, "face": card["face"], "attrs": attrs, "sbc": card.get("sbc", False),
                 "icon": card["design"] == ICON, "added": card.get("added", 199), "shown": card.get("name", card["player"]), "standin": "base" in card, "team": team, "league": league, "team_name": team_name,
                 "nation": nation, "nation_name": card["nation"]})

sbc = [r for r in rows if r["sbc"]]
pick = [r for r in rows if not r["sbc"] and not r["icon"]]
icons = [r for r in rows if r["icon"]]
# Installed hosts gain only new rules keys (RuleRows.FillAsync), never new list items: the Icons added by migration 200
# are listed under their own key, customCards.iconsMore.
icons_more = [r for r in icons if r["added"] >= 200]

# ------------------------------------------------------------------ custom-players.json and rules/cards.json
for rid in previous:
    customs.pop(str(rid), None)
customs.update(entries)
customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")
designs_more = [r for r in pick if r["added"] >= 201]   # installed hosts gain new rules keys only: customCards.designsMore
pick = [r for r in pick if r["added"] < 201]
block = (json.dumps([r["rid"] for r in pick]), json.dumps([r["rid"] for r in sbc]),
         json.dumps([r["rid"] for r in icons if r["added"] < 200]), json.dumps([r["rid"] for r in icons_more]))
designs = (f'"designs": {block[0]}, "designSbc": {block[1]}, "icons": {block[2]}, "iconsMore": {block[3]}, '
           f'"designsMore": {json.dumps([r["rid"] for r in designs_more])}')
match = re.search(r'"customCards": \{[^}]*\}', rules_text)
inner = re.sub(r', "designs": .*$', "}", match.group(0))
rules_text = rules_text.replace(match.group(0), inner[:-1] + ", " + designs + "}")
rules_text = rules_text.replace("sbc: one SBC reward each (named pool custom_card_<id>).\"",
                                "sbc: one SBC reward each (named pool custom_card_<id>). designs / designSbc: the same for the "
                                "card design cards of migration 199 (Special Designs Pick, named pool custom_designs); icons / iconsMore: the Custom Icons pick (named pool custom_icons; iconsMore: the Icons migration 200 added).\"")
# The name each card shows (owner, 2026-10-28): its own player's, not the roster stand-in's (rules key customCardNames).
names = json.dumps({str(r["rid"]): r["shown"] for r in rows}, ensure_ascii=False)
if '"customCardNames": {' in rules_text:
    rules_text = re.sub(r'"customCardNames": \{[^}]*\}', lambda m: '"customCardNames": ' + names, rules_text)
else:
    rules_text = rules_text.replace('"customCards": {', '"customCardNames": ' + names + ',\n  "customCards": {', 1)
rules_path.write_text(rules_text, encoding="utf-8")

# ------------------------------------------------------------------ migration 199
values = ",\n".join(
    "    (" + ", ".join(sql(v) for v in (r["number"], r["rid"], r["base"], r["rareflag"], r["team"], r["league"], r["nation"],
                                         r["rating"], r["position"], r["label"]))
    + ", '" + json.dumps({**{f"face_slot_{i}": f for i, f in enumerate(r["face"])},
                          **{snake(k): v for k, v in r["attrs"].items()}}) + "'::jsonb)"
    for r in rows)


def players(count=11):
    return {"type": "PLAYERS", "attributes": {"min": count, "max": count}}


def rule(kind, **attributes):
    return {"type": kind, "attributes": attributes}


def squad(r, number, name, description, rules_list):
    return {"id": f"AR_CUSTOM_{r['rid']}" + ("_SQUAD" if number == 1 else f"_SQUAD{number}"), "number": number, "order": number,
            "name": name, "difficulty": 5, "formation": "f442", "description": description,
            "rewards": {"entries": []}, "requirements": {"rules": [players()] + rules_list}}


def sbc_definition(r):
    """One SBC set paying the card (reward type PLAYER, as migration 196). A Ballon d'Or card (owner, 2026-10-28: 99 rated,
    difficult) takes three squads: its nation, Team of the Week players, and an elite squad."""
    if r["rareflag"] == BALLON_DOR:
        nation = r["nation_name"]
        challenges = [
            squad(r, 1, f"{nation} Legends", f"At least 4 {nation} players; squad rating 90; chemistry 95.",
                  [rule("NATION_PLAYERS", nationId=r["nation"], selectionName=nation, min=4), rule("RATING", min=90),
                   rule("CHEMISTRY", min=95)]),
            squad(r, 2, "Team of the Week", "At least 3 Team of the Week players; squad rating 91; chemistry 90.",
                  [rule("TOTW", min=3), rule("RATING", min=91), rule("CHEMISTRY", min=90)]),
            squad(r, 3, "Ballon d'Or Elite", "No more than 3 from one club; at least 1 Team of the Week player; squad rating 92; chemistry 85.",
                  [rule("SAME_CLUB", max=3), rule("TOTW", min=1), rule("RATING", min=92), rule("CHEMISTRY", min=85)]),
        ]
        description = "Three squads: " + " ".join(f"{c['name']}: {c['description']}" for c in challenges)
    else:
        rating = {93: 86, 94: 87, 95: 88, 96: 88, 97: 89, 98: 90}[r["rating"]]
        chemistry = 95 if r["rating"] >= 98 else 90
        description = (f"At least 3 {r['nation_name']} players; at least 2 {r['team_name']} players; no more than 3 from one club; "
                       f"squad rating {rating}; chemistry {chemistry}.")
        challenges = [squad(r, 1, r["label"], description, [
            rule("NATION_PLAYERS", nationId=r["nation"], selectionName=r["nation_name"], min=3),
            rule("CLUB_PLAYERS", clubId=r["team"], selectionName=r["team_name"], min=2),
            rule("SAME_CLUB", max=3), rule("RATING", min=rating), rule("CHEMISTRY", min=chemistry)])]
    return {"id": f"AR_CUSTOM_{r['rid']}", "tabId": 8, "name": r["label"], "repeatable": False, "state": "available",
            "description": description + " Reward: the " + r["label"] + " card.",
            "rewards": {"entries": [{"type": "PLAYER", "attributes": {"resourceId": r["rid"]}}]},
            "challenges": challenges}


def sbc_set(r):
    return f"    ({sql('AR_CUSTOM_' + str(r['rid']))}, {sql(json.dumps(sbc_definition(r), ensure_ascii=False))}::jsonb)"


sbc_values = ",\n".join(sbc_set(r) for r in sbc)
NEXT_PACK = """SELECT greatest(
        coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
        coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
        coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;"""
CARD_SQL = f"""-- ---------------------------------------------------------------- 1. the designs
INSERT INTO ultimateteam.native_rarities(native_rareflag, name) VALUES {", ".join(f"({k}, {sql(v)})" for k, v in DESIGN_NAMES.items())}
ON CONFLICT (native_rareflag) DO NOTHING;

CREATE TEMP TABLE design_types ON COMMIT DROP AS
SELECT r.native_rareflag AS rareflag, r.native_rarity_id, r.name AS design_name, t.card_type_id AS source_type,
       nextval(pg_get_serial_sequence('ultimateteam.card_types', 'card_type_id')) AS design_type
FROM ultimateteam.native_rarities r
CROSS JOIN ultimateteam.card_types t
JOIN ultimateteam.native_rarities s ON s.native_rarity_id = t.native_rarity_id AND s.native_rareflag = 52
WHERE r.native_rareflag IN ({", ".join(map(str, DESIGN_NAMES))})
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.card_types x WHERE x.native_rarity_id = r.native_rarity_id);
INSERT INTO ultimateteam.card_types
SELECT (jsonb_populate_record(NULL::ultimateteam.card_types, to_jsonb(t) || jsonb_build_object(
    'card_type_id', x.design_type, 'name', x.design_name, 'is_special', true, 'native_rarity_id', x.native_rarity_id))).*
FROM ultimateteam.card_types t JOIN design_types x ON x.source_type = t.card_type_id;
INSERT INTO ultimateteam.card_type_rarity_group_memberships
SELECT (jsonb_populate_record(NULL::ultimateteam.card_type_rarity_group_memberships, to_jsonb(m) || jsonb_build_object(
    'id', nextval(pg_get_serial_sequence('ultimateteam.card_type_rarity_group_memberships', 'id')), 'card_type_id', x.design_type))).*
FROM ultimateteam.card_type_rarity_group_memberships m JOIN design_types x ON x.source_type = m.card_type_id;

-- ---------------------------------------------------------------- 2. the cards
CREATE TEMP TABLE design_cards(number int, resource_id bigint, base_resource bigint, rareflag bigint, team bigint, league bigint,
    nation bigint, rating int, position text, label text, stats jsonb) ON COMMIT DROP;
INSERT INTO design_cards VALUES
{values};

CREATE TEMP TABLE design_card_rows ON COMMIT DROP AS
SELECT c.*, b.definition_id AS base_definition,
       (SELECT max(definition_id) FROM ultimateteam.item_definitions) + row_number() OVER (ORDER BY c.number) AS card_definition,
       -- the card type most cards of that rarity have (a new design: its copy of Sudamericana's gold type; all cards are gold)
       (SELECT t.card_type_id FROM ultimateteam.card_types t JOIN ultimateteam.native_rarities r ON r.native_rarity_id = t.native_rarity_id
            LEFT JOIN ultimateteam.player_card_definitions p ON p.card_type_id = t.card_type_id
            WHERE r.native_rareflag = c.rareflag GROUP BY t.card_type_id ORDER BY count(p.definition_id) DESC, t.card_level = 'gold' DESC, t.card_type_id LIMIT 1) AS card_type,
       (SELECT team_id FROM ultimateteam.teams WHERE native_team_id = c.team) AS team_id,
       (SELECT league_id FROM ultimateteam.leagues WHERE native_league_id = c.league) AS league_id,
       (SELECT nation_id FROM ultimateteam.nations WHERE native_nation_id = c.nation) AS nation_id
FROM design_cards c
JOIN ultimateteam.item_definitions b ON b.family_id = 1 AND b.native_resource_id = c.base_resource
WHERE NOT EXISTS (SELECT 1 FROM ultimateteam.item_definitions d WHERE d.family_id = 1 AND d.native_resource_id = c.resource_id);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM design_card_rows WHERE card_type IS NULL OR team_id IS NULL OR league_id IS NULL OR nation_id IS NULL) THEN
        RAISE EXCEPTION 'design cards: not in the catalogue: %', (SELECT string_agg(label, '; ') FROM design_card_rows
            WHERE card_type IS NULL OR team_id IS NULL OR league_id IS NULL OR nation_id IS NULL);
    END IF;
END $$;

INSERT INTO ultimateteam.item_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.item_definitions, to_jsonb(d) || jsonb_build_object(
    'definition_id', s.card_definition, 'native_resource_id', s.resource_id,
    'catalog_order', (SELECT o.catalog_order FROM ultimateteam.item_definitions o WHERE o.family_id = 1 AND o.native_resource_id = 251679041)))).*
FROM design_card_rows s JOIN ultimateteam.item_definitions d ON d.definition_id = s.base_definition;

INSERT INTO ultimateteam.player_card_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.player_card_definitions, to_jsonb(p) || jsonb_build_object(
    'definition_id', s.card_definition, 'card_type_id', s.card_type, 'design_override_id', NULL,
    'team_id', s.team_id, 'league_id', s.league_id, 'nation_id', s.nation_id,
    'native_team_id', s.team, 'native_league_id', s.league, 'native_nation_id', s.nation,
    'rating', s.rating, 'position', s.position, 'default_untradeable', true, 'custom_card_label', s.label,
    'replacement_resource_ids', NULL, 'dynamic_image_resource_id', s.base_resource) || s.stats)).*
FROM design_card_rows s JOIN ultimateteam.player_card_definitions p ON p.definition_id = s.base_definition;

INSERT INTO ultimateteam.player_card_traits(definition_id, trait_id, source_native_player_id, source_sha256)
SELECT s.card_definition, t.trait_id, t.source_native_player_id, t.source_sha256
FROM design_card_rows s JOIN ultimateteam.player_card_traits t ON t.definition_id = s.base_definition
ORDER BY s.number, t.trait_id;
SET CONSTRAINTS ALL IMMEDIATE;
-- Dropped here, not only at commit: a fresh database runs migrations 199 and 200 in one transaction, both with these steps.
DROP TABLE design_card_rows, design_cards, design_types;
"""
MIGRATION.write_text(f"""-- Anti Revival (owner request, 2026-10-27), FIFA 21. Generated by database-setup/custom-cards/build_design_cards.py from
-- custom-cards/designs.json.
--
-- 1. The owner's card designs as new rarities 100 (AR Red), 101 (AR Teal) and 102 (AR Ballon d'Or): a native rarity each and
--    card types copied from Sudamericana's (rarity 52, a downloaded single-level design). FIFA 21 draws their art from the
--    card backgrounds the server bundles (contentfifa itemBGs/<guid>, listed in futitemraritytunables.json, with
--    Sudamericana's pack reveal in packopeningsetting.json; tools/custom-cards/make-designs.py).
-- 2. {len(rows)} new player cards, built like migration 195's custom cards: a new item and player card definition copied
--    from the player's FIFA 21 card (resource id = k x 2^24 + roster id), with the card's rating, position, nation and the
--    29 attributes that give its face stats; club and league are the base card's (an Icon's: the Icons club and league);
--    the portrait is the base card's; untradeable; grant-only (rules/cards.json customCards.designs / designSbc / icons).
--    The {len(icons)} Custom Icons have FIFA 21's Icon design (rarity 12). A player FIFA 21 does not have ({", ".join(r["label"] for r in rows if r["standin"])})
--    is a card of the roster player with the closest name (designs.json base): FIFA shows that player's name and face.
-- 3. SBCs for {', '.join(r['label'] for r in sbc)}
--    (tab 8, once per club), each paying its card (reward type PLAYER).
-- 4. Store (Promo section) packs: "{PICK_PACK}" (choose 1 of {PICK_OPTIONS} of the other {len(pick)} design cards, named pool
--    custom_designs, {PICK_PRICE:,} coins); "{ICONS_PACK}" (choose 1 of {ICONS_OPTIONS} of the {len(icons)} Custom Icons, named pool
--    custom_icons, {ICONS_PRICE:,} coins); "{RED_PACK}" (choose 1 of {RED_OPTIONS} FUT Champions red cards rated {RED_MIN}+, named pool
--    store_red_picks, {RED_PRICE:,} coins); "{TOTW_PACK}" ({TOTW_SIZE} Team of the Week players, {TOTW_PRICE:,} coins). Each can also
--    be bought with FIFA Points (migration 192's rate).
-- 5. The league packs of migration 191 leave the Store (store_listed and enabled false, as migration 192 retired packs); copies
--    a club owns still open from My Packs.
-- Nothing a club owns is changed. Every step is replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{CARD_SQL}
-- ---------------------------------------------------------------- 3. the SBCs, paying the card itself (as migration 196)
DO $$
DECLARE
    sbc record;
BEGIN
    FOR sbc IN SELECT * FROM (VALUES
{sbc_values}
    ) AS v(set_key, definition)
    LOOP
        CONTINUE WHEN EXISTS (SELECT 1 FROM ultimateteam.sbc_sets WHERE set_key = sbc.set_key);
        INSERT INTO ultimateteam.sbc_sets(set_key, definition) VALUES (sbc.set_key, sbc.definition);
        INSERT INTO ultimateteam.sbc_live(set_key, enabled) VALUES (sbc.set_key, true) ON CONFLICT (set_key) DO NOTHING;
    END LOOP;
END $$;

-- ---------------------------------------------------------------- 4. store packs
DO $$
DECLARE
    next_id bigint;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = {sql(PICK_PACK)}) THEN
        {NEXT_PACK}
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, player_pick_count,
            include_general_pool, resource_pool, category_chances, store_listed, store_untradeable)
        VALUES (next_id, 'store', true, {sql(PICK_PACK)},
            'A Player Pick: choose one of {PICK_OPTIONS} cards in the new Anti Revival red and teal designs (rated 93 to 95).',
            {PICK_PRICE}, 0, {points(PICK_PRICE)}, 1,
            100, 0, 0, 0, 0, 'special', {PICK_OPTIONS},
            true, 'custom_designs', '{{}}'::jsonb, true, true);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = {sql(ICONS_PACK)}) THEN
        {NEXT_PACK}
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, player_pick_count,
            include_general_pool, resource_pool, category_chances, store_listed, store_untradeable)
        VALUES (next_id, 'store', true, {sql(ICONS_PACK)},
            'A Player Pick: choose one of {ICONS_OPTIONS} Anti Revival Custom Icons (rated 91 to 97).',
            {ICONS_PRICE}, 0, {points(ICONS_PRICE)}, 1,
            100, 0, 0, 0, 0, 'special', {ICONS_OPTIONS},
            true, 'custom_icons', '{{}}'::jsonb, true, true);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = {sql(RED_PACK)}) THEN
        {NEXT_PACK}
        -- pack 60's red pick (migration 051) with five choices, from the store_red_picks pool (every gold red card): the one
        -- store pack that may offer red cards (ResourcePools.StoreRedPicks)
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, store_group, player_picks, store_listed, store_untradeable)
        VALUES (next_id, 'store', true, {sql(RED_PACK)},
            'Red Picks: choose 1 of {RED_OPTIONS} FUT Champions red players rated {RED_MIN} or higher. Untradeable.',
            {RED_PRICE}, 0, {points(RED_PRICE)}, 1, 100, 0, 0, 1, 'special',
            '[{{"count": 1, "min_rating": {RED_MIN}, "choice_count": {RED_OPTIONS}, "rareflags": [18], "resource_pool": "store_red_picks", "label": "1 of {RED_OPTIONS} Red Picks"}}]',
            true, true);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = {sql(TOTW_PACK)}) THEN
        {NEXT_PACK}
        -- every slot a Team of the Week card: the pack odds table (migration 119) all TOTW, from every active TOTW promo
        INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
            gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, include_general_pool,
            category_chances, promo_codes, store_listed)
        VALUES (next_id, 'store', true, {sql(TOTW_PACK)},
            '{TOTW_SIZE} Team of the Week players.',
            {TOTW_PRICE}, 0, {points(TOTW_PRICE)}, {TOTW_SIZE}, 100, 0, 0, {TOTW_SIZE}, 0, 'special', true,
            '{{"totw": 1}}'::jsonb,
            ARRAY(SELECT code FROM ultimateteam.promos WHERE status = 'active' AND odds_category = 'totw' AND code <> 'silver_totw'
                  ORDER BY promo_id),
            true);
    END IF;
END $$;

-- ---------------------------------------------------------------- 5. league packs leave the Store
UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false
WHERE kind = 'store' AND name IN ({", ".join(sql(n) for n in LEAGUE_PACKS)});

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(199);
""", encoding="utf-8")

# ------------------------------------------------------------------ migration 200 (installed hosts already ran 199)
ballon = [r for r in rows if r["rareflag"] == BALLON_DOR]
ballon_sets = ",\n".join(sbc_set(r) for r in ballon)


def card_update(r):
    stats = {**{f"face_slot_{i}": f for i, f in enumerate(r["face"])}, **{snake(k): v for k, v in r["attrs"].items()}}
    unknown = set(stats) - CARD_COLUMNS
    if unknown:
        sys.exit(f"{r['label']}: no column for {sorted(unknown)}")
    sets = ", ".join(f"{k} = {v}" for k, v in sorted(stats.items()))
    return (f"UPDATE ultimateteam.player_card_definitions p SET rating = {r['rating']}, custom_card_label = {sql(r['label'])}, {sets}\n"
            f"FROM ultimateteam.item_definitions d WHERE d.definition_id = p.definition_id AND d.family_id = 1 "
            f"AND d.native_resource_id = {r['rid']};")


UPDATE.write_text(f"""-- Anti Revival (owner request, 2026-10-28), FIFA 21, release 3.0.35. Generated by database-setup/custom-cards/build_design_cards.py.
-- 1. The Ballon d'Or design cards ({", ".join(r["label"] for r in ballon)}) become 99 rated (new face
--    stats and attributes; the cards keep their resource ids, so a copy a club owns shows the new card).
-- 2. Their SBCs become difficult: three squads each (the player's nation, Team of the Week players, an elite squad), the card
--    the set reward. A club that already completed one keeps it completed.
-- 3. One pick for every custom card: the Custom Cards pick (pool custom_cards) now also offers the design cards
--    (ResourcePools.CustomCards), and the Special Designs Pick leaves the Store.
-- 4. The TOTW Pack joins the Red Picks: "{RED_PACK}" becomes "{RED_TOTW_PACK}" (choose 1 of {RED_OPTIONS} FUT Champions red
--    or Team of the Week players rated {RED_MIN}+, pool store_red_picks, {RED_TOTW_PRICE:,} coins) and the TOTW Pack leaves the Store.
-- 5. {len(icons_more)} more Custom Icons (owner request 2026-10-28: {", ".join(r["label"].split(" ", 1)[1].rsplit(" Icon", 1)[0] for r in icons_more)}),
--    in the Custom Icons pick (pool custom_icons; rules key customCards.iconsMore). The card steps of migration 199 run again
--    and add only the cards a catalogue lacks.
-- Packs leave the Store as migration 192 retired packs (store_listed and enabled false); copies a club owns still open.
-- Nothing a club owns is changed. Every step is replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{CARD_SQL}

-- ---------------------------------------------------------------- 1. 99 rated Ballon d'Or cards
{chr(10).join(card_update(r) for r in ballon)}

-- ---------------------------------------------------------------- 2. difficult Ballon d'Or SBCs
UPDATE ultimateteam.sbc_sets s SET definition = v.definition
FROM (VALUES
{ballon_sets}
) AS v(set_key, definition)
WHERE s.set_key = v.set_key;

-- ---------------------------------------------------------------- 3. one Custom Cards pick
UPDATE ultimateteam.store_packs SET bio = 'A Player Pick: choose one of 5 Anti Revival custom cards, the red and teal design cards among them.'
WHERE kind = 'store' AND name = {sql(CUSTOM_PACK)} AND resource_pool = 'custom_cards';
UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false WHERE kind = 'store' AND name = {sql(PICK_PACK)};

-- ---------------------------------------------------------------- 4. Red & TOTW Picks
UPDATE ultimateteam.store_packs SET name = {sql(RED_TOTW_PACK)}, price = {RED_TOTW_PRICE}, store_points_price = {points(RED_TOTW_PRICE)},
    bio = 'Red & TOTW Picks: choose 1 of {RED_OPTIONS} FUT Champions red or Team of the Week players rated {RED_MIN} or higher. Untradeable.',
    player_picks = '[{{"count": 1, "min_rating": {RED_MIN}, "choice_count": {RED_OPTIONS}, "rareflags": [18, 3], "resource_pool": "store_red_picks", "label": "1 of {RED_OPTIONS} Red & TOTW Picks"}}]'
WHERE kind = 'store' AND name IN ({sql(RED_PACK)}, {sql(RED_TOTW_PACK)});
UPDATE ultimateteam.store_packs SET store_listed = false, enabled = false WHERE kind = 'store' AND name = {sql(TOTW_PACK)};

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(200);
""", encoding="utf-8")

UPDATE_201.write_text(f"""-- Anti Revival (owner request, 2026-10-28), FIFA 21, release 3.0.37. Generated by database-setup/custom-cards/build_design_cards.py.
-- 1. {", ".join(r["label"] for r in designs_more)}: a new card in the teal design, in the Custom Cards pick (rules key
--    customCards.designsMore). The card steps of migration 199 run again and add only the cards a catalogue lacks.
-- 2. Store packs cost a quarter of their FIFA Points price (migration 192 priced them at 75 coins a point; now 300, still a
--    multiple of 10 and at least 10). Coin prices are unchanged.
-- Nothing a club owns is changed. Every step is replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{CARD_SQL}
UPDATE ultimateteam.store_packs SET store_points_price = greatest(10, (ceil(store_points_price / 40.0) * 10)::bigint)
WHERE store_points_price > 0;
UPDATE ultimateteam.owned_legacy_pack_definitions SET store_points_price = greatest(10, (ceil(store_points_price / 40.0) * 10)::bigint)
WHERE store_points_price > 0;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(201);
""", encoding="utf-8")
print(f"{len(rows)} cards: {len(sbc)} SBC, {len(pick)} pick; ids {min(used)}..{max(used)}")
for r in rows:
    print(f"  {r['rid']:>10} {r['label']:<32} base {r['base']} {r['team_name']} {'SBC' if r['sbc'] else 'pick'}")
