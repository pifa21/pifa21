"""Anti Revival custom cards (owner request 2026-10-26): cards.json (read from the images in D:\\cards) ->
   migrations/195-custom-cards.sql, the cards' custom-players.json entries and rules/cards.json customCards.

Each card is a new FIFA 21 card of a real roster player: resource id = k x 2^24 + the player's roster id (FIFA takes the
name and portrait from its own roster by that part, migration 187), rarity = the FIFA 21 rarity whose art FIFA draws for
the image's design, and the image's rating, position, nation, club and six face stats. The 29 outfield attributes start
from the player's FIFA 21 base card, moved by each face stat's change, then fitted until FIFA's face formulas
(rules/cards.json faceAttributeWeights) give exactly the card's face stats, so the server sends them to matches (a record
off by more than faceAttributeTolerance is replaced by FIFA's own estimate of the base player).
Run again after editing cards.json: the output is deterministic.
"""
import json
import re
import sys
import unicodedata
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATION = HERE.parent / "migrations" / "195-custom-cards.sql"
REVISION = 1 << 24
SBC_FROM = 96
PICK_PACK, PICK_PRICE, PICK_OPTIONS = "Custom Cards", 150000, 5

STYLES = {  # the image's design -> FIFA 21 rarity (rareflag) with the closest card art
    "Team of the Week": 3, "Team of the Year": 5, "Record Breaker": 6, "FUTTIES": 9, "Team of the Season": 11,
    "Ones to Watch": 21, "Rulebreakers": 22, "FUT Birthday": 30, "FUT Freeze": 32, "Bundesliga POTM": 42,
    "UEL Road to the Knockouts": 46, "Champions League": 48, "UCL Road to the Knockouts": 50, "Flashback": 51,
    "Showdown": 58, "Path to Glory": 60, "Nation Player": 62, "Future Stars": 71, "Ligue 1 POTM": 79,
    "What If Upgraded": 81, "Icon Moments": 84, "Headliners": 96,
}
BASE_OVERRIDES = {"Álvarez.png": 17023407}   # Julián Álvarez is in FIFA 21 only as a Libertadores card (River Plate)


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


players = json.load(open(DATA / "players.json", encoding="utf-8"))
customs_path = DATA / "custom-players.json"
customs = json.load(open(customs_path, encoding="utf-8"))
rules_path = DATA / "rules" / "cards.json"
rules_text = rules_path.read_text(encoding="utf-8")
rules = json.loads(rules_text)
red_revisions = set(json.load(open(DATA / "rules" / "pack_odds.json", encoding="utf-8"))["redRewardRevisions"])
cards = json.load(open(HERE / "cards.json", encoding="utf-8"))["cards"]
weights = rules["faceAttributeWeights"]["outfield"]

nations = {norm(p["nationName"]): (p["nation"], p["nationName"]) for p in players.values() if p.get("nationName")}
teams = {}
for p in players.values():
    if p.get("teamName"):
        teams.setdefault(norm(p["teamName"]), (p["teamid"], p["leagueId"], p["teamName"]))
style_reference = {}
for rid, p in sorted(players.items(), key=lambda item: int(item[0])):
    style_reference.setdefault(p.get("rareflag"), int(rid))
previous = {int(k) for k, v in customs.items() if v.get("customCardSource") == "D:\\cards"}
# A card keeps the resource id it was published with (clubs own copies of it): ids are pinned to the image.
pinned = {v["customCardImage"]: int(k) for k, v in customs.items() if v.get("customCardSource") == "D:\\cards"}
taken = {int(k) for k in players} | {int(k) for k in customs if int(k) not in previous}
# Ids earlier migrations created, removed or check for (e.g. 066's removed Pro shells), whether or not a file still has them.
for older in (HERE.parent / "migrations").glob("*.sql"):
    if older != MIGRATION:
        taken |= {int(n) for n in re.findall(r"\b\d{8,10}\b", older.read_text(encoding="utf-8", errors="replace"))}


def base_card(card):
    if card["file"] in BASE_OVERRIDES:
        rid = BASE_OVERRIDES[card["file"]]
        return rid, players[str(rid)]
    want, nation = norm(card["player"]), nations[norm(card["nation"])][0]
    icon = card["club"] == "Icons"
    found = [(int(rid), p) for rid, p in players.items()
             if want in {norm(p.get("name")), norm(p.get("commonName")), norm(p.get("lastName")),
                         norm(f"{p.get('firstName')} {p.get('lastName')}")}
             and p.get("nation") == nation and ((p.get("rareflag") == 12) if icon else p.get("rareflag") in (0, 1))]
    if not found:
        sys.exit(f"{card['file']}: no FIFA 21 card for {card['player']} ({card['nation']})")
    return max(found, key=lambda item: item[1]["rating"])


def face_of(attrs):
    lower = {k.lower(): v for k, v in attrs.items()}
    return [int(sum(lower[name] * weight for name, weight in formula.items()) + 0.5) for formula in weights]


def fit(base, face):
    """Base attributes moved by each face stat's change, then nudged until FIFA's formulas give exactly `face`."""
    camel = {k.lower(): k for k in base["attributes"]}
    attrs = dict(base["attributes"])
    # The record is complete (versioned, used in matches) only with every in-game value known: an outfielder's unknown (0)
    # goalkeeping attributes take 10, a typical outfielder's value; the face formulas do not use them.
    for key in [k for k in attrs if k.lower().startswith("gk") and attrs[k] <= 0]:
        attrs[key] = 10
    for group, old, new in zip(rules["outfieldAttributeGroups"], base["face"], face):
        for name in group:
            attrs[camel[name]] = max(1, min(99, attrs[camel[name]] + new - old))
    for _ in range(400):
        current = face_of(attrs)
        wrong = [(i, face[i] - current[i]) for i in range(6) if current[i] != face[i]]
        if not wrong:
            return attrs
        for index, gap in wrong:
            step = 1 if gap > 0 else -1
            for name, _weight in sorted(weights[index].items(), key=lambda item: -item[1]):
                key = camel[name]
                if 1 <= attrs[key] + step <= 99:
                    attrs[key] += step
                    break
    sys.exit(f"attributes could not reproduce {face}")


rows, entries, used = [], {}, set()
for number, card in enumerate(cards, 1):
    base_rid, base = base_card(card)
    player_id = base_rid % REVISION
    revision = next((k for k in range(15, 1, -1) if k not in red_revisions
                     and (k * REVISION + player_id) not in taken | used | set(pinned.values())), None)
    if card["file"] not in pinned and revision is None:
        sys.exit(f"{card['file']}: no free resource id for player {player_id}")
    rid = pinned.get(card["file"]) or revision * REVISION + player_id
    used.add(rid)
    nation_id, nation_name = nations[norm(card["nation"])]
    if card["club"] in (None, "Icons"):
        team_id, league_id, team_name = base["teamid"], base["leagueId"], base.get("teamName")
    else:
        team_id, league_id, team_name = teams[norm(card["club"])]
    rareflag = STYLES[card["style"]]
    attrs = fit(base, card["face"])
    assert face_of(attrs) == card["face"], card["file"]
    label = f"{card['rating']} {base.get('commonName') or base['name']} {card['style']}"
    entry = {k: v for k, v in base.items() if k not in ("attributes", "wefutCard", "rarityName", "rarityClass",
                                                       "dynamicImageResourceId", "version", "resourceId")}
    entry.update({"rating": card["rating"], "preferredPosition": card["position"], "leagueId": league_id,
                  "teamid": team_id, "teamName": team_name, "nation": nation_id, "nationName": nation_name,
                  "assetId": base["assetId"], "rareflag": rareflag, "special": True, "cardsubtypeid": 0, "tier": "gold",
                  "untradeable": True, "face": card["face"], "attributes": attrs, "customCard": label,
                  "customCardSource": "D:\\cards", "customCardImage": card["file"]})
    entry.pop("leagueName", None)
    entries[str(rid)] = entry
    rows.append({"number": number, "rid": rid, "base": base_rid, "style_ref": rareflag, "team": team_id,
                 "league": league_id, "nation": nation_id, "rating": card["rating"], "position": card["position"],
                 "label": label, "face": card["face"], "attrs": attrs, "card": card, "name": base.get("commonName") or base["name"],
                 "team_name": team_name, "nation_name": nation_name, "icon": card["club"] == "Icons",
                 "national": card["club"] is None})

sbc = [r for r in rows if r["rating"] >= SBC_FROM]
pick = [r for r in rows if r["rating"] < SBC_FROM]

# ------------------------------------------------------------------ custom-players.json and rules/cards.json
for rid in previous:
    customs.pop(str(rid), None)
customs.update(entries)
customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")
block = json.dumps({"pick": [r["rid"] for r in pick], "sbc": [r["rid"] for r in sbc]})
comment = ('"_customCardsComment": "Anti Revival custom cards (migration 195, database-setup/custom-cards): grant-only. '
           'pick: the Custom Cards player pick (named pool custom_cards); sbc: one SBC reward each (named pool custom_card_<id>).",\n  ')
if '"customCards"' in rules_text:
    # Only pick and sbc: the object's other keys (designs, designSbc: build_design_cards.py) stay.
    rules_text = re.sub(r'"customCards": \{"pick": \[[^\]]*\], "sbc": \[[^\]]*\]', lambda _: '"customCards": ' + block[:-1], rules_text)
else:
    rules_text = rules_text.replace('"grantOnlyResourceIds"', comment + '"customCards": ' + block + ',\n  "grantOnlyResourceIds"', 1)
rules_path.write_text(rules_text, encoding="utf-8")

# ------------------------------------------------------------------ migration 195
attribute_names = sorted(rows[0]["attrs"])
values = ",\n".join(
    "    (" + ", ".join(sql(v) for v in (r["number"], r["rid"], r["base"], r["style_ref"], r["team"], r["league"], r["nation"],
                                         r["rating"], r["position"], r["label"]))
    + ", '" + json.dumps({**{f"face_slot_{i}": f for i, f in enumerate(r["face"])},
                          **{snake(k): v for k, v in r["attrs"].items()}}) + "'::jsonb)"
    for r in rows)


def sbc_set(r):
    rating, chemistry = {96: 88, 97: 89, 98: 90, 99: 91}[r["rating"]], 90 if r["rating"] <= 97 else 95
    rules_sql = ["jsonb_build_object('type', 'PLAYERS', 'attributes', jsonb_build_object('min', 11, 'max', 11))"]
    text = []
    nation_min = 4 if r["icon"] or r["national"] else 3
    rules_sql.append(f"jsonb_build_object('type', 'NATION_PLAYERS', 'attributes', jsonb_build_object('nationId', {r['nation']}, "
                     f"'selectionName', {sql(r['nation_name'])}, 'min', {nation_min}))")
    text.append(f"at least {nation_min} {r['nation_name']} players")
    if not (r["icon"] or r["national"]):
        rules_sql.append(f"jsonb_build_object('type', 'CLUB_PLAYERS', 'attributes', jsonb_build_object('clubId', {r['team']}, "
                         f"'selectionName', {sql(r['team_name'])}, 'min', 2))")
        text.append(f"at least 2 {r['team_name']} players")
    rules_sql.append("jsonb_build_object('type', 'SAME_CLUB', 'attributes', jsonb_build_object('max', 3))")
    rules_sql.append(f"jsonb_build_object('type', 'RATING', 'attributes', jsonb_build_object('min', {rating}))")
    rules_sql.append(f"jsonb_build_object('type', 'CHEMISTRY', 'attributes', jsonb_build_object('min', {chemistry}))")
    text += ["no more than 3 from one club", f"squad rating {rating}", f"chemistry {chemistry}"]
    key = f"AR_CUSTOM_{r['rid']}"
    description = "; ".join(text).capitalize() + "."
    return (f"    ({sql(key)}, {r['rid']}, {sql(r['label'])}, {sql(description)},\n"
            f"     jsonb_build_array(\n         " + ",\n         ".join(rules_sql) + "))")


sbc_values = ",\n".join(sbc_set(r) for r in sbc)
MIGRATION.write_text(f"""-- Anti Revival custom cards (owner request, 2026-10-26), FIFA 21. Generated by database-setup/custom-cards/build_custom_cards.py
-- from custom-cards/cards.json, which holds what the {len(rows)} images in D:\\cards show: rating, position, nation, club, the six
-- face stats and the card design.
--
-- 1. {len(rows)} new player cards, each built like the Rageed Icon (migration 183): a new item definition and player card definition
--    copied from the player's own FIFA 21 base card and changed, so no existing card is touched. Resource id = k x 2^24 + the
--    player's roster id (FIFA names the card and draws its portrait from its roster by that part, migration 187); the card
--    type is that of a real FIFA 21 card of the rarity whose art matches the image's design (Team of the Year, Team of the
--    Season, FUT Freeze, Flashback, Icon Moments, ...); team, league and nation are the image's (a national-team or Icon
--    image keeps the player's own club); untradeable. The 29 outfield attributes reproduce the six face stats exactly with
--    FIFA's face formulas, so matches use them. Traits are the base card's. custom-players.json holds the same cards.
--    FIFA 21 cannot show the images themselves: the game draws its own card art for the rarity.
-- 2. Every card is grant-only (rules/cards.json customCards): no ordinary pack, pick, Draft, onboarding draw or SBC fodder
--    offers it.
-- 3. The {len(sbc)} cards rated {SBC_FROM} or more are SBC rewards: one set each (tab 8, with the account SBCs of migration 182), once
--    per club, rewarding a one-card pack of that card (named pool custom_card_<id>, never sold). Requirements are hard and
--    within FIFA 21's six visible lines: 11 players, players of the card's nation (3; 4 for an Icon or national-team card)
--    and club (2), no more than 3 from one club, squad rating 88-91 and chemistry 90-95 by the card's rating.
-- 4. Store pack "{PICK_PACK}" (Promo section): a Player Pick of {PICK_OPTIONS} different cards from the other {len(pick)} (named pool
--    custom_cards), {PICK_PRICE:,} coins (or FIFA Points at migration 192's rate).
-- Nothing a club owns is changed. Every step is replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

-- ---------------------------------------------------------------- 1. the cards
CREATE TEMP TABLE custom_cards(number int, resource_id bigint, base_resource bigint, rareflag bigint, team bigint,
    league bigint, nation bigint, rating int, position text, label text, stats jsonb) ON COMMIT DROP;
INSERT INTO custom_cards VALUES
{values};

CREATE TEMP TABLE custom_card_rows ON COMMIT DROP AS
SELECT c.*, b.definition_id AS base_definition,
       (SELECT max(definition_id) FROM ultimateteam.item_definitions) + row_number() OVER (ORDER BY c.number) AS card_definition,
       -- the card type most FIFA 21 cards of that rarity have
       (SELECT p.card_type_id FROM ultimateteam.player_card_definitions p JOIN ultimateteam.card_types t USING (card_type_id)
            JOIN ultimateteam.native_rarities r ON r.native_rarity_id = t.native_rarity_id
            WHERE r.native_rareflag = c.rareflag GROUP BY p.card_type_id ORDER BY count(*) DESC, p.card_type_id LIMIT 1) AS card_type,
       (SELECT team_id FROM ultimateteam.teams WHERE native_team_id = c.team) AS team_id,
       (SELECT league_id FROM ultimateteam.leagues WHERE native_league_id = c.league) AS league_id,
       (SELECT nation_id FROM ultimateteam.nations WHERE native_nation_id = c.nation) AS nation_id
FROM custom_cards c
JOIN ultimateteam.item_definitions b ON b.family_id = 1 AND b.native_resource_id = c.base_resource
WHERE NOT EXISTS (SELECT 1 FROM ultimateteam.item_definitions d WHERE d.family_id = 1 AND d.native_resource_id = c.resource_id);

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM custom_card_rows WHERE card_type IS NULL OR team_id IS NULL OR league_id IS NULL OR nation_id IS NULL) THEN
        RAISE EXCEPTION 'custom cards: not in the catalogue: %', (SELECT string_agg(format('%s (type %s team %s league %s nation %s)',
            label, card_type IS NOT NULL, team_id IS NOT NULL, league_id IS NOT NULL, nation_id IS NOT NULL), '; ')
            FROM custom_card_rows WHERE card_type IS NULL OR team_id IS NULL OR league_id IS NULL OR nation_id IS NULL);
    END IF;
END $$;

INSERT INTO ultimateteam.item_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.item_definitions, to_jsonb(d) || jsonb_build_object(
    'definition_id', s.card_definition, 'native_resource_id', s.resource_id,
    -- custom-players.json order: after the other custom cards (the Rageed Icon shares the Pro cards' place, migration 183)
    'catalog_order', (SELECT o.catalog_order FROM ultimateteam.item_definitions o WHERE o.family_id = 1 AND o.native_resource_id = 251679041)))).*
FROM custom_card_rows s JOIN ultimateteam.item_definitions d ON d.definition_id = s.base_definition;

INSERT INTO ultimateteam.player_card_definitions
SELECT (jsonb_populate_record(NULL::ultimateteam.player_card_definitions, to_jsonb(p) || jsonb_build_object(
    'definition_id', s.card_definition, 'card_type_id', s.card_type, 'design_override_id', NULL,
    'team_id', s.team_id, 'league_id', s.league_id, 'nation_id', s.nation_id,
    'native_team_id', s.team, 'native_league_id', s.league, 'native_nation_id', s.nation,
    'rating', s.rating, 'position', s.position, 'default_untradeable', true, 'custom_card_label', s.label,
    'replacement_resource_ids', NULL, 'dynamic_image_resource_id', NULL) || s.stats)).*
FROM custom_card_rows s JOIN ultimateteam.player_card_definitions p ON p.definition_id = s.base_definition;

INSERT INTO ultimateteam.player_card_traits(definition_id, trait_id, source_native_player_id, source_sha256)
SELECT s.card_definition, t.trait_id, t.source_native_player_id, t.source_sha256
FROM custom_card_rows s JOIN ultimateteam.player_card_traits t ON t.definition_id = s.base_definition
ORDER BY s.number, t.trait_id;
SET CONSTRAINTS ALL IMMEDIATE;

-- ---------------------------------------------------------------- 3. the SBCs and their reward packs
DO $$
DECLARE
    sbc record;
    pack bigint;
BEGIN
    FOR sbc IN SELECT * FROM (VALUES
{sbc_values}
    ) AS v(set_key, resource_id, label, description, rules)
    LOOP
        CONTINUE WHEN EXISTS (SELECT 1 FROM ultimateteam.sbc_sets WHERE set_key = sbc.set_key);
        SELECT pack_id INTO pack FROM ultimateteam.store_packs WHERE resource_pool = 'custom_card_' || sbc.resource_id ORDER BY pack_id LIMIT 1;
        IF pack IS NULL THEN
            SELECT greatest(
                coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
                coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
                coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO pack;
            INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, size,
                gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, admin_only,
                include_general_pool, resource_pool, category_chances)
            VALUES (pack, 'store', false, sbc.label, 'The ' || sbc.label || ' custom card.', 0, 0, 1,
                100, 0, 0, 1, 0, 'special', true,
                false, 'custom_card_' || sbc.resource_id, '{{}}'::jsonb);
        END IF;
        INSERT INTO ultimateteam.sbc_sets(set_key, definition) VALUES (sbc.set_key, jsonb_build_object(
            'id', sbc.set_key, 'tabId', 8, 'name', sbc.label, 'repeatable', false, 'state', 'available',
            'description', sbc.description || ' Reward: the ' || sbc.label || ' card.',
            'rewards', jsonb_build_object('entries', jsonb_build_array(jsonb_build_object('type', 'PACK',
                'attributes', jsonb_build_object('packId', pack, 'name', sbc.label, 'count', 1)))),
            'challenges', jsonb_build_array(jsonb_build_object(
                'id', sbc.set_key || '_SQUAD', 'number', 1, 'order', 1, 'name', sbc.label, 'difficulty', 5, 'formation', 'f442',
                'description', sbc.description,
                'rewards', jsonb_build_object('entries', jsonb_build_array()),
                'requirements', jsonb_build_object('rules', sbc.rules)))));
        INSERT INTO ultimateteam.sbc_live(set_key, enabled) VALUES (sbc.set_key, true) ON CONFLICT (set_key) DO NOTHING;
    END LOOP;
END $$;

-- ---------------------------------------------------------------- 4. the Custom Cards player pick
DO $$
DECLARE
    next_id bigint;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.store_packs WHERE name = {sql(PICK_PACK)}) THEN RETURN; END IF;
    SELECT greatest(
        coalesce((SELECT max(pack_id) FROM ultimateteam.store_packs), 0),
        coalesce((SELECT max(pack_id) FROM ultimateteam.owned_legacy_pack_definitions), 0),
        coalesce((SELECT max(offer_id) FROM ultimateteam.token_store_listings), 0)) + 1 INTO next_id;
    INSERT INTO ultimateteam.store_packs(pack_id, kind, enabled, name, bio, price, points_price, store_points_price, size,
        gold_weight, silver_weight, bronze_weight, rare_slots, min_rating, store_group, player_pick_count,
        include_general_pool, resource_pool, category_chances, store_listed, store_untradeable)
    VALUES (next_id, 'store', true, {sql(PICK_PACK)},
        'A Player Pick: choose one of {PICK_OPTIONS} Anti Revival custom cards (rated 85 to 95).',
        {PICK_PRICE}, 0, {max(10, -(-PICK_PRICE // 750) * 10)}, 1,
        100, 0, 0, 0, 0, 'special', {PICK_OPTIONS},
        true, 'custom_cards', '{{}}'::jsonb, true, true);
END $$;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES(195);
""", encoding="utf-8")

print(f"{len(rows)} cards: {len(sbc)} SBC, {len(pick)} pick; ids {min(used)}..{max(used)}")
for r in rows:
    print(f"  {r['rid']:>10} {r['label']:<42} base {r['base']} team {r['team_name']} {'SBC' if r['rating'] >= SBC_FROM else 'pick'}")
