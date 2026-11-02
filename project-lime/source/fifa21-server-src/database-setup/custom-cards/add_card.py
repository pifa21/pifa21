"""Adds one custom FIFA 21 card in an Anti Revival design: the card, its portrait and the migration that installs it.

Owner, 2026-11-02. Used directly and by the Card Maker tool (tools/Owner Tools/Card Maker). For a player and a design:
  1. custom-players.json: the card (base player's attributes moved to the chosen rating, the design's rarity, the club);
  2. rules/cards.json: customCards.designs (the Special Designs pick) unless --grant-only;
  3. custom-playerheads/p<id>.dds + .png: the portrait from --image, framed like every custom card (reframe_heads.py:
     face 58 px wide, top y 17.5, centre x 139.5; EA's fades) unless --head-ready (already a 220 x 256 portrait);
  4. migrations/<next>-card-<id>.sql (the card rows, as migration 211 makes them, plus the pick rule) and its registration
     (RelationalCatalogMetadataMigration CurrentVersion + file list, the Core csproj EmbeddedResource).

    py -3.14 add_card.py --base 164994 --design 100 --rating 93 --team 22 --league 19 --position RM --image kuba.png \
        [--resource-id 16942210] [--label "93 Błaszczykowski AR Red"] [--grant-only] [--head-ready] [--dry-run]

Prints one JSON line: {resourceId, migration, version, label, head}. Nothing a club owns is changed.
"""
import argparse
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
SERVER = HERE.parents[1]                                   # source/fifa21-server-src
DATA = SERVER.parent / "fifa21-online" / "runtime-source" / "ultimateteam21"
MIGRATIONS = HERE.parent / "migrations"
HEADS = DATA / "custom-playerheads"
PORTRAIT_KIT = SERVER / "tools" / "promo-portrait"
REVISION = 1 << 24
DESIGNS = {100: "Red", 101: "Green", 102: "Teal"}
SNAKE = {"sprintSpeed": "sprint_speed", "ballControl": "ball_control", "freeKickAccuracy": "free_kick_accuracy",
         "headingAccuracy": "heading_accuracy", "longPassing": "long_passing", "longShots": "long_shots",
         "shortPassing": "short_passing", "shotPower": "shot_power", "slidingTackle": "sliding_tackle",
         "standingTackle": "standing_tackle", "gkDiving": "gk_diving", "gkHandling": "gk_handling", "gkKicking": "gk_kicking",
         "gkReflexes": "gk_reflexes", "gkSpeed": "gk_speed", "gkPositioning": "gk_positioning"}
GK = {"gkDiving", "gkHandling", "gkKicking", "gkReflexes", "gkSpeed", "gkPositioning"}


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def moved(attributes, step, keeper):
    """Every attribute of the card's own kind (outfield or goalkeeping) moved by `step`, within 1..99."""
    return {k: (max(1, min(99, v + step)) if v > 0 and (k in GK) == keeper else v) for k, v in attributes.items()}


def own_attributes(base, keeper):
    """The base player's attributes. About 2,000 players.json players have none (all 0, only their six face ratings):
    each attribute then takes the face rating of its group, so FIFA's formulas give back his own face ratings."""
    attributes = dict(base["attributes"])
    if any(v > 0 for k, v in attributes.items() if (k in GK) == keeper):
        return attributes
    names = {k.lower(): k for k in attributes}
    rules = load(DATA / "rules" / "cards.json")
    formulas = rules["faceAttributeWeights"]["goalkeeper" if keeper else "outfield"]
    # The formulas first, then each outfield group's other attributes (e.g. reactions: in dribbling, weight 0).
    groups = list(formulas) + ([] if keeper else rules["outfieldAttributeGroups"])
    for rating, formula in zip((base.get("face") or []) * 2, groups):
        for name in formula:
            if name in names and not attributes[names[name]]:
                attributes[names[name]] = max(1, min(99, int(rating)))
    if keeper:   # a goalkeeper's outfield skills (not in his face formulas): his lowest face rating
        low = max(1, min(int(r) for r in base["face"]))
        attributes = {k: (v or (low if k not in GK else v)) for k, v in attributes.items()}
    return attributes


def check_complete(attributes, face, keeper, rules):
    """The server sends a card's own stats to FIFA only when every in-game attribute is 1-99 and gives back its face
    (Cards.Metadata / FaceMatches); otherwise the card tests fail after minutes of building. Checked here at once."""
    lower = {k.lower(): v for k, v in attributes.items()}
    missing = [n for n in rules["inGameAttributeOrder"] if not 1 <= lower.get(n, 0) <= 99]
    if missing:
        raise SystemExit(f"These attributes are missing or not 1-99: {', '.join(missing)}.")


def sql_text(value):
    return value.replace("'", "''")


def install_head(image, resource_id, ready):
    """The card's portrait in custom-playerheads, framed like every custom card."""
    sys.path.insert(0, str(PORTRAIT_KIT))
    import make_promo_portrait as kit
    import reframe_heads
    if ready:
        kit.convert(Path(image), str(resource_id), HEADS)
        return HEADS / f"p{resource_id}.dds"
    with tempfile.TemporaryDirectory() as scratch:
        scratch = Path(scratch)
        source = scratch / f"p{resource_id}.png"
        from PIL import Image
        picture = Image.open(image).convert("RGBA")
        # Any photo shape: put it on a 220 x 256 canvas first (fitted by height), the framing step then sizes the face.
        scale = 256 / picture.height
        fitted = picture.resize((max(1, round(picture.width * scale)), 256), Image.LANCZOS)
        canvas = Image.new("RGBA", (220, 256), (0, 0, 0, 0))
        canvas.paste(fitted, ((220 - fitted.width) // 2, 0))
        canvas.save(source)
        # Windows' face detector on a 4x copy over white: the face sets the size, so a raised arm cannot.
        face = None
        white = Image.new("RGBA", canvas.size, (255, 255, 255, 255))
        white.alpha_composite(canvas)
        white.convert("RGB").resize((880, 1024), Image.LANCZOS).save(scratch / "big.png")
        boxes = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                                str(SERVER / "tools" / "custom-cards" / "face-box.ps1"), str(scratch / "big.png")],
                               capture_output=True, text=True, check=False)
        line = boxes.stdout.strip().splitlines()[-1] if boxes.stdout.strip() else ""
        if "\t" in line and line.split("\t", 1)[1].strip():
            x, y, w, _h = (float(v) / 4 for v in line.split("\t", 1)[1].split())
            face = (x, y, w)
        result, note = reframe_heads.reframe(source, HEADS, scratch, face)
        if result is None:
            raise SystemExit(f"The picture has no visible player ({note}). Use a PNG with a transparent background.")
    return HEADS / f"p{resource_id}.dds"


def register(version, name):
    """The migration in the server: CurrentVersion, the ordered file list and the Core project's embedded resources."""
    metadata = next(SERVER.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs"))
    text = metadata.read_text(encoding="utf-8")
    current = int(re.search(r"internal const int CurrentVersion = (\d+);", text).group(1))
    if current != version - 1:
        raise SystemExit(f"The server is at migration {current}, expected {version - 1}.")
    text = text.replace(f"internal const int CurrentVersion = {current};", f"internal const int CurrentVersion = {version};")
    last = re.findall(r'"(\d{3}-[^"]+\.sql)",', text)[-1]
    text = text.replace(f'"{last}",', f'"{last}",\n        "{name}",', 1)
    metadata.write_text(text, encoding="utf-8")
    project = next(SERVER.glob("src/*.UltimateTeam.Core/*.UltimateTeam.Core.csproj"))
    xml = project.read_text(encoding="utf-8")
    anchor = re.findall(r'    <EmbeddedResource Include="../../database-setup/migrations/\d{3}-[^"]+" LogicalName="[^"]+" />\n', xml)[-1]
    xml = xml.replace(anchor, anchor + f'    <EmbeddedResource Include="../../database-setup/migrations/{name}" '
                                       f'LogicalName="DatabaseSetup/migrations/{name}" />\n', 1)
    project.write_text(xml, encoding="utf-8")


def remove(rid):
    """Undoes add_card.py for one card: its data, rules entry, portrait, migration and registration (newest only)."""
    migration = next(MIGRATIONS.glob(f"[0-9][0-9][0-9]-card-{rid}.sql"), None)
    newest = sorted(MIGRATIONS.glob("[0-9][0-9][0-9]-*.sql"))[-1]
    if migration is None or migration != newest:
        raise SystemExit(f"Card {rid} has no migration of its own, or it is not the newest; it cannot be undone safely.")
    version = int(migration.name[:3])
    customs_path = DATA / "custom-players.json"
    customs = load(customs_path)
    customs.pop(str(rid), None)
    customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")
    rules_path = DATA / "rules" / "cards.json"
    rules_path.write_text(re.sub(rf"(\"(?:designs|grantOnlyResourceIds)\": \[[^\]]*?){rid}, ", r"\1", rules_path.read_text(encoding="utf-8")),
                          encoding="utf-8")
    metadata = next(SERVER.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs"))
    text = metadata.read_text(encoding="utf-8").replace(f"CurrentVersion = {version};", f"CurrentVersion = {version - 1};")
    metadata.write_text(text.replace(f'\n        "{migration.name}",', ""), encoding="utf-8")
    project = next(SERVER.glob("src/*.UltimateTeam.Core/*.UltimateTeam.Core.csproj"))
    project.write_text(re.sub(rf'    <EmbeddedResource Include="../../database-setup/migrations/{re.escape(migration.name)}"[^\n]*\n', "",
                              project.read_text(encoding="utf-8")), encoding="utf-8")
    migration.unlink()
    for suffix in (".dds", ".png"):
        (HEADS / f"p{rid}{suffix}").unlink(missing_ok=True)
    print(json.dumps({"removed": rid, "migration": migration.name}))


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--base", type=int, required=True, help="the base player's resource id in players.json")
    parser.add_argument("--design", type=int, required=True, help="the design's rarity: 100 red, 101 green, 102 teal, or an EA rarity")
    parser.add_argument("--rating", type=int, required=True)
    parser.add_argument("--team", type=int, help="native team id (default: the base card's)")
    parser.add_argument("--league", type=int, help="native league id (default: the base card's)")
    parser.add_argument("--position", help="default: the base card's")
    parser.add_argument("--image", type=Path, help="the player's PNG (transparent background)")
    parser.add_argument("--head-ready", action="store_true", help="--image is already a framed 220 x 256 portrait")
    parser.add_argument("--resource-id", type=int, help="default: the first free revision of the base")
    parser.add_argument("--label")
    parser.add_argument("--grant-only", action="store_true", help="not in any pick or pack (the Admin Panel grants it)")
    parser.add_argument("--attributes", type=Path, help="JSON file of the card's own attributes (camelCase, as players.json); "
                                                         "the face ratings are computed from them")
    parser.add_argument("--dry-run", action="store_true", help="validate and print, change nothing")
    parser.add_argument("--remove", type=int, help="undo the card with this resource id (only if its migration is the newest)")
    if "--remove" in sys.argv:
        remove(int(sys.argv[sys.argv.index("--remove") + 1]))
        return
    args = parser.parse_args()
    if not 40 <= args.rating <= 99:
        raise SystemExit("The rating must be 40-99.")

    players = load(DATA / "players.json")
    customs_path = DATA / "custom-players.json"
    customs = load(customs_path)
    base = players.get(str(args.base))
    if base is None:
        raise SystemExit(f"Player {args.base} is not in players.json.")
    taken = {int(k) for k in players} | {int(k) for k in customs}
    rid = args.resource_id or next(k * REVISION + args.base % REVISION for k in range(1, 64)
                                   if k * REVISION + args.base % REVISION not in taken)
    if rid in taken:
        raise SystemExit(f"Resource id {rid} is already a card.")
    name = base.get("commonName") or base.get("lastName") or base["name"]
    label = args.label or f"{args.rating} {name} AR {DESIGNS.get(args.design, f'Design {args.design}')}"
    keeper = (args.position or base["preferredPosition"]) == "GK"
    step = args.rating - base["rating"]
    attributes = moved(own_attributes(base, keeper), step, keeper)
    if args.attributes:
        edited = json.loads(args.attributes.read_text(encoding="utf-8"))
        unknown = set(edited) - set(attributes) - {"gkDiving", "gkHandling", "gkKicking", "gkReflexes", "gkPositioning", "gkSpeed"}
        if unknown or any(not isinstance(v, int) or not 0 <= v <= 99 for v in edited.values()):
            raise SystemExit(f"--attributes must hold whole numbers 0-99 for known attributes (unknown: {sorted(unknown)}).")
        attributes.update({k: v for k, v in edited.items() if v > 0})   # 0 = unknown: keep the filled-in value
    # Every in-game attribute must be the card's own for FIFA to use them (Cards.Metadata): an outfield player's missing
    # goalkeeping ones are 10, as on EA's own outfield cards (gkSpeed 0).
    if not keeper:
        for name in ("gkDiving", "gkHandling", "gkKicking", "gkReflexes", "gkPositioning"):
            if not attributes.get(name):
                attributes[name] = 10
        attributes.setdefault("gkSpeed", 0)
    # The six face ratings come from the attributes by FIFA's own formulas (rules faceAttributeWeights), so the server
    # sends the card's own attributes to FIFA (Cards.FaceMatches); moving the face separately breaks when attributes cap at 99.
    rules = load(DATA / "rules" / "cards.json")
    weights = rules["faceAttributeWeights"]["goalkeeper" if keeper else "outfield"]
    lower = {k.lower(): v for k, v in attributes.items()}
    face = [int(sum(lower.get(name, 0) * weight for name, weight in formula.items()) + 0.5) for formula in weights]
    check_complete(attributes, face, keeper, rules)
    team, league = args.team or base["teamid"], args.league or base["leagueId"]
    position = args.position or base["preferredPosition"]

    migration_versions = sorted(int(p.name[:3]) for p in MIGRATIONS.glob("[0-9][0-9][0-9]-*.sql"))
    version = migration_versions[-1] + 1
    migration_name = f"{version}-card-{rid}.sql"
    summary = {"resourceId": rid, "label": label, "migration": migration_name, "version": version, "base": args.base,
               "rating": args.rating, "design": args.design, "team": team, "league": league, "position": position}
    if args.dry_run:
        print(json.dumps(summary, ensure_ascii=False))
        return
    if not args.image or not args.image.exists():
        raise SystemExit("--image is required (the player's PNG).")

    head = install_head(args.image, rid, args.head_ready)
    entry = {k: base[k] for k in ("name", "firstName", "lastName", "commonName", "preferredPosition", "preferredFoot", "workRateAttack",
                                  "workRateDefense", "weakFoot", "skillMoves", "dateOfBirth", "height", "weight", "nation",
                                  "nationName", "assetId") if k in base}
    team_name = next((v.get("teamName") for v in players.values() if v.get("teamid") == team and v.get("teamName")), base.get("teamName", ""))
    entry.update({"rating": args.rating, "leagueId": league, "teamid": team, "teamName": team_name, "preferredPosition": position, "cardsubtypeid": 0,
                  "rareflag": args.design, "tier": "gold", "special": True, "face": face, "untradeable": True,
                  "attributes": attributes, "dynamicImageResourceId": args.base, "customCard": label,
                  "customCardSource": "owner (Card Maker)", "customCardKey": f"{name}|{args.design}|{rid}"})
    customs[str(rid)] = entry
    customs_path.write_text(json.dumps(customs, ensure_ascii=False, indent=4) + "\n", encoding="utf-8")

    rules_key = "grantOnlyResourceIds" if args.grant_only else "designs"
    rules_path = DATA / "rules" / "cards.json"
    text = rules_path.read_text(encoding="utf-8")
    pattern = r'("grantOnlyResourceIds": \[)' if args.grant_only else r'("designs": \[)'
    text = re.sub(pattern, rf"\g<1>{rid}, ", text, count=1)
    rules_path.write_text(text, encoding="utf-8")
    rule_path = "jsonb_build_array('grantOnlyResourceIds'" if args.grant_only else "jsonb_build_array('customCards', 'designs'"
    rule_depth = 2 if args.grant_only else 3
    rule_match = ("path->>0 = 'grantOnlyResourceIds'" if args.grant_only
                  else "path->>0 = 'customCards' AND path->>1 = 'designs'")

    stats = {f"face_slot_{i}": v for i, v in enumerate(face)}
    stats.update({SNAKE.get(k, k): v for k, v in attributes.items()})
    template = (MIGRATIONS / "201-mahrez-cheaper-fifa-points-packs.sql").read_text(encoding="utf-8")
    card_sql = template[template.index("-- ---------------------------------------------------------------- 2. the cards"):
                        template.index("DROP TABLE design_card_rows, design_cards, design_types;")]
    row = (f"    (1, {rid}, {args.base}, {args.design}, {team}, {league}, {base['nation']}, {args.rating}, '{position}', "
           f"'{sql_text(label)}', '{sql_text(json.dumps(stats, ensure_ascii=False))}'::jsonb)")
    card_sql = re.sub(r"INSERT INTO design_cards VALUES\n.*?;\n\n", lambda _: "INSERT INTO design_cards VALUES\n" + row + ";\n\n",
                      card_sql, flags=re.S)
    position_index = "(path->>2)::integer" if rule_depth == 3 else "(path->>1)::integer"
    (MIGRATIONS / migration_name).write_text(f"""-- Anti Revival, FIFA 21: {label} (resource {rid}), base card {args.base}, design rarity {args.design}.
-- Generated by database-setup/custom-cards/add_card.py. Its portrait is custom-playerheads/p{rid}.dds. The card is
-- {'grant-only (the Admin Panel grants it)' if args.grant_only else 'in the Special Designs pick (rules customCards.designs)'}.
-- Nothing a club owns is changed. Replay-safe.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);

{card_sql}SET CONSTRAINTS ALL DEFERRED;
DROP TABLE design_card_rows, design_cards;

DO $$
DECLARE last_item record;
BEGIN
    IF EXISTS (SELECT 1 FROM ultimateteam.content_rules WHERE file = 'cards' AND {rule_match} AND value = '{rid}'::jsonb) THEN
        RETURN;
    END IF;
    SELECT {position_index} AS position, ordinal INTO last_item FROM ultimateteam.content_rules
    WHERE file = 'cards' AND jsonb_array_length(path) = {rule_depth} AND {rule_match}
    ORDER BY ordinal DESC LIMIT 1;
    IF last_item IS NULL THEN
        RETURN;
    END IF;
    UPDATE ultimateteam.content_rules SET ordinal = ordinal + 1 WHERE file = 'cards' AND ordinal > last_item.ordinal;
    INSERT INTO ultimateteam.content_rules(file, path, value, ordinal)
    VALUES ('cards', {rule_path}, last_item.position + 1), '{rid}'::jsonb, last_item.ordinal + 1);
END $$;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES({version});
""", encoding="utf-8")
    register(version, migration_name)
    summary["head"] = str(head)
    print(json.dumps(summary, ensure_ascii=False))


if __name__ == "__main__":
    main()
