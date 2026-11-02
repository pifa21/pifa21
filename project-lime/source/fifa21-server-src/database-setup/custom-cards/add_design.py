"""Imports a new card design (owner tools, 2026-11-02), as the AR Red, Teal and Ballon d'Or designs were made.

From a picture of the card (like tools/custom-cards/designs/red.webp) and the box of its frame in that picture:
  1. tools/custom-cards/designs/<file> and an entry in designs/extra-designs.json (rarity, name, a new guid, the art box
     inside the frame, border and text colours);
  2. tools/custom-cards/make-designs.py: the four card art sizes FIFA downloads (contentfifa/.../itemBGs/<guid>/), their
     CRCs in futitemraritytunables.json and the pack reveal (packopeningsetting.json), for every design;
  3. migrations/<next>-design-<rarity>.sql: the rarity and its card type (as migration 199 made rarities 100-102), and
     its registration (RelationalCatalogMetadataMigration + the Core csproj).
Cards then use it with add_card.py --design <rarity> (the Card Maker lists it). Deploy with deploy/deploy_fifa21.py --content.

    py -3.14 add_design.py --image card.png --name "AR Purple" --frame 85,32,859,1269 [--text FFFFFF] [--border 176,36,28]
    py -3.14 add_design.py --remove 103        (only the newest migration)
Prints one JSON line: {rarity, name, guid, migration, version}.
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
import uuid
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
SERVER = HERE.parents[1]
MIGRATIONS = HERE.parent / "migrations"
DESIGN_TOOLS = SERVER / "tools" / "custom-cards"
DESIGNS_DIR = DESIGN_TOOLS / "designs"
EXTRA = DESIGNS_DIR / "extra-designs.json"
sys.path.insert(0, str(HERE))
import add_card  # noqa: E402  (register / migration helpers)

# Where the artwork sits inside the frame, measured on the owner's AR Red card: (left, top, right, bottom) insets as
# fractions of the frame's width and height.
ART_INSETS = (0.043, 0.031, 0.048, 0.072)


def extras():
    return json.loads(EXTRA.read_text(encoding="utf-8")) if EXTRA.exists() else []


def taken_rarities():
    tunables = json.loads((add_card.DATA / "contentfifa" / "fut" / "items" / "images" / "backgrounds" / "itemBGs" /
                           "futitemraritytunables.json").read_text(encoding="utf-8"))
    return {r["id"] for r in tunables["rarities"]} | {100, 101, 102} | {d["rarity"] for d in extras()}


def auto_colours(image, frame):
    """Border: the frame's own colour (a thin strip just inside it); text: white on dark art, dark on light art."""
    x0, y0, x1, y1 = frame
    strip = image.convert("RGB").crop((x0, y0 + (y1 - y0) // 4, x0 + max(3, (x1 - x0) // 60), y1 - (y1 - y0) // 4))
    border = tuple(int(c) for c in strip.resize((1, 1), Image.LANCZOS).getpixel((0, 0)))
    middle = image.convert("L").crop((x0 + (x1 - x0) // 4, y0 + (y1 - y0) // 2, x1 - (x1 - x0) // 4, y1 - (y1 - y0) // 8))
    light = middle.resize((1, 1), Image.LANCZOS).getpixel((0, 0)) > 150
    return border, (0x2B2B2B if light else 0xFFFFFF)


def outline(image, frame):
    """The card's own outline inside its frame box, which make-designs.py cuts the card with (designs/frame_<image>.png):
    the picture's transparency when it has one, else FIFA's card shape (designs/shape_j.png) fitted to the box."""
    x0, y0, x1, y1 = frame
    if image.mode in ("RGBA", "LA") and image.getchannel("A").crop(frame).getextrema()[0] < 128:
        return image.getchannel("A").crop(frame)
    shape = Image.open(DESIGNS_DIR / "shape_j.png").convert("L")
    box = shape.point(lambda a: 255 if a > 128 else 0).getbbox()
    return shape.crop(box).resize((x1 - x0, y1 - y0), Image.LANCZOS)


def regenerate():
    result = subprocess.run([sys.executable, str(DESIGN_TOOLS / "make-designs.py")], capture_output=True, text=True,
                            encoding="utf-8", errors="replace")
    if result.returncode != 0:
        raise SystemExit("make-designs.py failed:\n" + result.stdout[-1500:] + result.stderr[-1500:])


def remove(rarity):
    designs = extras()
    design = next((d for d in designs if d["rarity"] == rarity), None)
    migration = next(MIGRATIONS.glob(f"[0-9][0-9][0-9]-design-{rarity}.sql"), None)
    newest = sorted(MIGRATIONS.glob("[0-9][0-9][0-9]-*.sql"))[-1]
    if design is None or migration is None or migration != newest:
        raise SystemExit(f"Design {rarity} was not imported by this tool, or its migration is not the newest.")
    EXTRA.write_text(json.dumps([d for d in designs if d["rarity"] != rarity], indent=2) + "\n", encoding="utf-8")
    version = int(migration.name[:3])
    metadata = next(SERVER.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs"))
    text = metadata.read_text(encoding="utf-8").replace(f"CurrentVersion = {version};", f"CurrentVersion = {version - 1};")
    metadata.write_text(text.replace(f'\n        "{migration.name}",', ""), encoding="utf-8")
    project = next(SERVER.glob("src/*.UltimateTeam.Core/*.UltimateTeam.Core.csproj"))
    project.write_text(re.sub(rf'    <EmbeddedResource Include="../../database-setup/migrations/{re.escape(migration.name)}"[^\n]*\n', "",
                              project.read_text(encoding="utf-8")), encoding="utf-8")
    migration.unlink()
    for name in (design["image"], f"frame_{design['image'].rsplit('.', 1)[0]}.png"):
        (DESIGNS_DIR / name).unlink(missing_ok=True)
    # Its art stays out of the tunables once regenerated; the folder of its files is removed.
    folder = add_card.DATA / "contentfifa" / "fut" / "items" / "images" / "backgrounds" / "itemBGs" / design["guid"]
    shutil.rmtree(folder, ignore_errors=True)
    tunables_path = folder.parent / "futitemraritytunables.json"
    tunables = json.loads(tunables_path.read_text(encoding="utf-8"))
    tunables["rarities"] = [r for r in tunables["rarities"] if r["id"] != rarity]
    tunables_path.write_bytes((json.dumps(tunables, indent=2, ensure_ascii=False).replace("\u0085", "\\u0085") + "\n").encode("utf-8"))
    regenerate()
    print(json.dumps({"removed": rarity, "migration": migration.name}))


def main():
    if "--remove" in sys.argv:
        remove(int(sys.argv[sys.argv.index("--remove") + 1]))
        return
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--image", type=Path, required=True, help="the card picture (PNG, WebP or JPG)")
    parser.add_argument("--name", required=True, help='e.g. "AR Purple"')
    parser.add_argument("--frame", required=True, help="x0,y0,x1,y1 of the card's frame in the picture")
    parser.add_argument("--text", help="text colour as hex (default: white on dark art, dark on light art)")
    parser.add_argument("--border", help="r,g,b of the frame (default: measured)")
    parser.add_argument("--rarity", type=int, help="default: the first free number from 103")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9' .\-]{2,30}", args.name):
        raise SystemExit("The name must be 2-30 letters, digits, spaces, ' . or -.")
    image = Image.open(args.image)
    frame = tuple(int(v) for v in args.frame.split(","))
    if len(frame) != 4 or not (0 <= frame[0] < frame[2] <= image.width and 0 <= frame[1] < frame[3] <= image.height):
        raise SystemExit(f"The frame {frame} is not inside the {image.width} x {image.height} picture.")
    if (frame[3] - frame[1]) < 1.15 * (frame[2] - frame[0]):
        raise SystemExit("The frame must be a card: clearly taller than wide.")
    rarity = args.rarity or next(r for r in range(103, 250) if r not in taken_rarities())
    if rarity in taken_rarities():
        raise SystemExit(f"Rarity {rarity} is already a design.")
    border, text = auto_colours(image, frame)
    if args.border:
        border = tuple(int(v) for v in args.border.split(","))
    if args.text:
        text = int(args.text.lstrip("#"), 16)
    w, h = frame[2] - frame[0], frame[3] - frame[1]
    art = (round(frame[0] + w * ART_INSETS[0]), round(frame[1] + h * ART_INSETS[1]),
           round(frame[2] - w * ART_INSETS[2]), round(frame[3] - h * ART_INSETS[3]))
    versions = sorted(int(p.name[:3]) for p in MIGRATIONS.glob("[0-9][0-9][0-9]-*.sql"))
    version = versions[-1] + 1
    migration = f"{version}-design-{rarity}.sql"
    file = f"design-{rarity}{args.image.suffix.lower()}"
    entry = {"rarity": rarity, "name": args.name, "guid": str(uuid.uuid4()), "image": file, "art": list(art),
             "border": list(border), "text": text, "frame": list(frame)}
    summary = {"rarity": rarity, "name": args.name, "guid": entry["guid"], "migration": migration, "version": version,
               "text": f"{text:06X}", "border": list(border)}
    if args.dry_run:
        print(json.dumps(summary))
        return
    shutil.copyfile(args.image, DESIGNS_DIR / file)
    outline(image, frame).save(DESIGNS_DIR / f"frame_design-{rarity}.png")
    EXTRA.write_text(json.dumps(extras() + [entry], indent=2) + "\n", encoding="utf-8")
    regenerate()
    name_sql = args.name.replace("'", "''")
    (MIGRATIONS / migration).write_text(f"""-- Anti Revival, FIFA 21: the card design "{args.name}" (rarity {rarity}), imported with
-- database-setup/custom-cards/add_design.py. Its art is contentfifa/.../itemBGs/{entry['guid']}/ (make-designs.py). As migration
-- 199 made rarities 100-102: the rarity, and a card type copied from Sudamericana's (52). Nothing a club owns is changed.
SET CONSTRAINTS ALL DEFERRED;
SELECT set_config('ultimateteam.content_publish', 'on', true);
INSERT INTO ultimateteam.native_rarities(native_rareflag, name) VALUES ({rarity}, '{name_sql}') ON CONFLICT (native_rareflag) DO NOTHING;

CREATE TEMP TABLE design_types ON COMMIT DROP AS
SELECT r.native_rareflag AS rareflag, r.native_rarity_id, r.name AS design_name, t.card_type_id AS source_type,
       nextval(pg_get_serial_sequence('ultimateteam.card_types', 'card_type_id')) AS design_type
FROM ultimateteam.native_rarities r
CROSS JOIN ultimateteam.card_types t
JOIN ultimateteam.native_rarities s ON s.native_rarity_id = t.native_rarity_id AND s.native_rareflag = 52
WHERE r.native_rareflag = {rarity}
  AND NOT EXISTS (SELECT 1 FROM ultimateteam.card_types x WHERE x.native_rarity_id = r.native_rarity_id);
INSERT INTO ultimateteam.card_types
SELECT (jsonb_populate_record(NULL::ultimateteam.card_types, to_jsonb(t) || jsonb_build_object(
    'card_type_id', x.design_type, 'name', x.design_name, 'is_special', true, 'native_rarity_id', x.native_rarity_id))).*
FROM ultimateteam.card_types t JOIN design_types x ON x.source_type = t.card_type_id;
INSERT INTO ultimateteam.card_type_rarity_group_memberships
SELECT (jsonb_populate_record(NULL::ultimateteam.card_type_rarity_group_memberships, to_jsonb(m) || jsonb_build_object(
    'id', nextval(pg_get_serial_sequence('ultimateteam.card_type_rarity_group_memberships', 'id')), 'card_type_id', x.design_type))).*
FROM ultimateteam.card_type_rarity_group_memberships m JOIN design_types x ON x.source_type = m.card_type_id;
DROP TABLE design_types;

SELECT set_config('ultimateteam.content_publish', '', true);
INSERT INTO ultimateteam.schema_migrations(version) VALUES({version});
""", encoding="utf-8")
    add_card.register(version, migration)
    print(json.dumps(summary))


if __name__ == "__main__":
    main()
