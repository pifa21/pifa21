"""FIFA 21 card art for the Anti Revival card designs (owner images, 2026-10-27), as new rarities FIFA downloads.

FIFA 21 draws a rarity's card from itemBGs/<guid>/cards_bg_<s|c|e|j>_1_<rarity>_0.dds when futitemraritytunables.json
lists the rarity and the game does not carry its art (how EA shipped Sudamericana, rarity 52, mid-season). Each file's
CRC in the tunables (smallItemCRC, collapsedItemCRC, largeItemCRC, jumboItemCRC) is FNV-1 32 of the whole DDS (checked
against EA's Sudamericana files). For every design: the artwork inside the owner's frame, cover-fitted to each size,
cut to FIFA 21's card shape (designs/shape_<size>.png, the silhouette of FIFA's own art of that size), with a border in
the frame's colour; then its tunables entry (text colours as Sudamericana's, which also draws light text on dark art).

Offline asset tool (venv _build-tools/portrait-venv: numpy, pillow):
    <venv>/python tools/custom-cards/make-designs.py
"""
import json
import struct
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "rageed-card"))
import bcn  # noqa: E402

ROOT = HERE.parents[2]
BGS = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21" / "contentfifa" / "fut" / "items" / "images" / "backgrounds" / "itemBGs"
TUNABLES = BGS / "futitemraritytunables.json"
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
SBC_ART = DATA / "sbc-art"                   # SBC tiles: AR_CUSTOM_<id>.png, 512x512 (SbcService.SetImage)
FONT = Path("C:/Windows/Fonts/bahnschrift.ttf")
PACK_OPENING = BGS.parents[3] / "packs" / "packopening" / "packopeningsetting.json"   # pack reveal settings per rarity
SIZES = {"s": (172, 200), "c": (164, 380), "e": (288, 400), "j": (516, 720)}
CRC_KEYS = {"s": "smallItemCRC", "c": "collapsedItemCRC", "e": "largeItemCRC", "j": "jumboItemCRC"}
SHOULDER = 0.08       # card heights: where a notched frame's sloped shoulders end (FIFA's own notched cards: 6-8%)
TEMPLATE_RARITY = 52  # Sudamericana: a downloaded, single-level, dark design with light text

DESIGNS = [
    # rarity, guid, owner image, the artwork inside its frame (x0, y0, x1, y1), border colour, main text colour
    {"rarity": 100, "name": "AR Red", "guid": "5b0f1c2e-7a43-4d8e-9c61-2f3a4b5c6d71", "image": "red.webp",
     "art": (118, 70, 822, 1180), "border": (176, 36, 28), "text": 0xFFFFFF,
     "frame": (85, 32, 859, 1269)},   # owner, 2026-10-31 (3.1.7): the card exactly as his image, its own notched frame
    {"rarity": 101, "name": "AR Icon", "guid": "9e2d4c6b-1f38-4a57-8b90-3c4d5e6f7a82", "image": "teal.webp",
     "art": (100, 70, 858, 1200), "border": (204, 190, 150), "text": 0xEDE3C8,
     "frame": (49, 8, 886, 1334), "grow": 0.07, "darken": 0.5},   # owner, 2026-10-31: his Icon card image, its silver frame, larger and dark like FIFA's Icons
    # Ballon d'Or: its divider lines (where FIFA prints its own name and stats) are painted out.
    {"rarity": 102, "name": "AR Ballon d'Or", "guid": "c4a7e2d1-5b39-4f80-a6c2-7d8e9f0a1b24", "image": "gold.webp",
     "art": (172, 78, 918, 1222), "border": (226, 182, 82), "text": 0xF5DFA0,
     "clean": [(185, 895, 905, 970), (505, 940, 585, 1245), (460, 1190, 630, 1250)], "frame": (136, 64, 957, 1377)},
]


def fnv1(data):
    h = 0x811C9DC5
    for byte in data:
        h = (h * 0x01000193) & 0xFFFFFFFF
        h ^= byte
    return h


def dds_header(width, height):
    """The 128-byte DXT5 header of FIFA's own card art (flags 0x81007, linear size, no mipmaps)."""
    header = bytearray(128)
    struct.pack_into("<4sIIIII", header, 0, b"DDS ", 124, 0x81007, height, width, width * height)
    struct.pack_into("<II4s", header, 76, 32, 0x4, b"DXT5")
    struct.pack_into("<I", header, 108, 0x1002)   # texture, complex (as EA wrote it)
    return bytes(header)


def card(design, size):
    # "hd": the full-size card image (1287x1800, as the owner's card images in D:\cards), FIFA's j outline scaled up.
    width, height = (1287, 1800) if size == "hd" else SIZES[size]
    art = Image.open(HERE / "designs" / design["image"]).convert("RGB")
    if "clean" in design:   # glowing lines in these boxes take the colour around them
        pixels = np.asarray(art).copy()
        for x0, y0, x1, y1 in design["clean"]:
            pad = 40
            around = art.crop((x0 - pad, y0 - pad, x1 + pad, y1 + pad)).filter(ImageFilter.MedianFilter(61))
            smooth = np.asarray(around)[pad:pad + y1 - y0, pad:pad + x1 - x0]
            box = pixels[y0:y1, x0:x1]
            glow = box.astype(int).sum(axis=2) > smooth.astype(int).sum(axis=2) + 12
            box[glow] = smooth[glow]
        art = Image.fromarray(pixels)
    shape = np.asarray(Image.open(HERE / "designs" / f"shape_{'j' if size == 'hd' else size}.png").convert("L")
                       .resize((width, height), Image.LANCZOS)).astype(float) / 255
    if "frame" in design:
        # Owner, 2026-10-28: the card keeps its own frame (notched top, edge line, point): the whole card inside its frame
        # box, fitted to the box of FIFA's card outline (both about 0.63 wide per tall, so nothing is visibly stretched).
        x0, y0, x1, y1 = Image.fromarray((shape * 255).astype(np.uint8)).point(lambda a: 255 if a > 128 else 0).getbbox()
        # "grow" (owner, 2026-10-31: the green Icon card too small for its picture and stats): the card drawn this much
        # larger than FIFA's outline; FIFA's layout stays where it is (in the canvas), so everything sits further inside.
        gx, gy = round((x1 - x0) * design.get("grow", 0) / 2), round((y1 - y0) * design.get("grow", 0) / 2)
        x0, y0, x1, y1 = x0 - gx, y0 - gy, x1 + gx, y1 + gy
        fitted = art.crop(design["frame"]).resize((x1 - x0, y1 - y0), Image.LANCZOS)
        canvas = Image.new("RGB", (width, height), (0, 0, 0))
        canvas.paste(fitted, (x0, y0))
        # The card ends at the owner's frame: its own outline (designs/frame_<image>.png, cut from the owner's image).
        outline = Image.new("L", (width, height), 0)
        outline.paste(Image.open(HERE / "designs" / f"frame_{design['image'].rsplit('.', 1)[0]}.png").convert("L")
                      .resize((x1 - x0, y1 - y0), Image.LANCZOS), (x0, y0))
        rgb = np.asarray(canvas).astype(float)
        if "darken" in design:   # inside the frame line only (owner, 2026-10-31: a darker Icon card)
            ring = 2 * round((x1 - x0) * 0.035) + 1
            inside = np.asarray(outline.filter(ImageFilter.MinFilter(ring)).filter(ImageFilter.GaussianBlur(ring / 6))).astype(float) / 255
            rgb *= (1 - (1 - design["darken"]) * inside)[..., None]
        rgba = Image.fromarray(np.dstack([rgb, np.asarray(outline)]).clip(0, 255).astype(np.uint8), "RGBA")
        # Owner, 2026-10-31 (3.1.7 in game: rating on the frame): the frame's sloped shoulders reach 15% down the card,
        # where FIFA prints the rating; FIFA's own notched cards end them at about 6%. The top part is pressed into that.
        rows = (np.asarray(outline)[y0:y1, x0:x1] > 128).sum(1)
        shoulder = int(np.argmax(rows >= 0.95 * rows.max()))
        top = max(1, round(SHOULDER * (y1 - y0)))
        if shoulder > top:
            pressed = rgba.copy()
            pressed.paste(rgba.crop((0, y0, width, y0 + shoulder)).resize((width, top), Image.LANCZOS), (0, y0))
            pressed.paste(rgba.crop((0, y0 + shoulder, width, y1)).resize((width, y1 - y0 - top), Image.LANCZOS), (0, y0 + top))
            rgba = pressed
        return rgba
    art = art.crop(design["art"])
    scale = max(width / art.width, height / art.height)          # cover: fill the card, crop the overflow evenly
    art = art.resize((round(art.width * scale), round(art.height * scale)), Image.LANCZOS)
    left, top = (art.width - width) // 2, (art.height - height) // 2
    art = np.asarray(art.crop((left, top, left + width, top + height))).astype(float)
    # Border (owner, 2026-10-31: "proper borders, like" FIFA's own special cards): a solid band in the design's colour
    # along FIFA's card shape, then a thin lighter line inside it, so the card reads as framed and FIFA's rating, flag
    # and badge sit inside it.
    width_px = max(2, round(width / 42))
    mask = Image.fromarray((shape * 255).astype(np.uint8))
    inner = np.asarray(mask.filter(ImageFilter.MinFilter(2 * width_px + 1))).astype(float) / 255
    line = np.asarray(mask.filter(ImageFilter.MinFilter(2 * (width_px + max(1, width_px // 3)) + 1))).astype(float) / 255
    band = np.clip(shape - inner, 0, 1)[..., None]
    highlight = np.clip(inner - line, 0, 1)[..., None] * 0.85
    colour = np.array(design["border"], float)
    rgb = art * (1 - band) + colour * band
    rgb = rgb * (1 - highlight) + np.minimum(255, colour * 1.45 + 40) * highlight
    rgba = np.dstack([rgb, shape * 255]).clip(0, 255).astype(np.uint8)
    return Image.fromarray(rgba, "RGBA")


LABELS = {False: ["PAC", "SHO", "PAS", "DRI", "DEF", "PHY"], True: ["DIV", "HAN", "KIC", "REF", "SPD", "POS"]}
CARD_IMAGES = HERE / "designs" / "cards"   # finished design SBC cards, the input of make-sbc-art.py
ASSETS = HERE / "designs"          # flags/<nation>.png and badges/<team id>.png (Wikimedia, for the SBC tiles)
# FIFA 21's layout of these cards, measured on its own render of an AR Red card (owner's screenshot, 2026-10-28: 94 Mané),
# as fractions of the card's box (the art's shape bounding box): centre x / top y / height of each element.
LAYOUT = {
    "rating": (0.197, 0.112, 0.095), "position": (0.197, 0.219, 0.045),
    "flag": (0.195, 0.310, 0.056), "badge": (0.200, 0.405, 0.107),
    "name": (0.500, 0.558, 0.062), "name_line": 0.632,
    "stat_rows": (0.671, 0.744, 0.815), "stat_height": 0.044,
    "stat_value_right": (0.200, 0.679), "stat_label_left": (0.242, 0.724),
    "divider": (0.483, 0.668, 0.868), "lines": (0.292, 0.388), "foot_line": 0.891,
}
# Where FIFA draws the 220x256 head canvas on a card (make-portraits.py's in-game measurement, 1287x1800 card box).
# Measured on the owner's in-game 95 Hegazi (2026-11-03, a portrait made by Anti Revival Tools): Windows' face box in game vs
# in the tools' preview, both in this layout box (scaled by the stat rows, centred on the divider), gave 0.768x the canvas
# of the earlier Ansu Fati measurement (2026-10-29: 1.28x, taken on an older, differently framed portrait), lower and right.
HEAD_BOX = (0.1066, 0.1118, 0.7557)   # left, top, width (fractions of the card box)


def font(size, weight="SemiBold Condensed"):
    """FIFA 21's card type is a condensed DIN; Windows' Bahnschrift has the same cut."""
    face = ImageFont.truetype(str(FONT), max(8, round(size)))
    face.set_variation_by_name(weight)
    return face


def text_at(draw, x, top, cap, text, colour, anchor="m"):
    """Text whose capitals span [top, top + cap] (FIFA's layout is measured in cap heights)."""
    probe = font(100).getbbox("H")
    face = font(100 * cap / (probe[3] - probe[1]))
    lift = face.getbbox("H")[1]                    # ascender line to the top of a capital
    draw.text((x, top - lift), text, font=face, fill=colour, anchor={"m": "ma", "r": "ra", "l": "la"}[anchor])


def sbc_tiles():
    """Each design SBC's tile (rules/cards.json customCards.designSbc): the card as FIFA 21 draws it in game: the rarity's
    downloaded art, the player's portrait where FIFA draws the head canvas, and FIFA's layout (LAYOUT) with the real flag
    and club badge."""
    customs = json.loads((DATA / "custom-players.json").read_text(encoding="utf-8"))
    rules = json.loads((DATA / "rules" / "cards.json").read_text(encoding="utf-8"))
    by_rarity = {d["rarity"]: d for d in DESIGNS}
    for rid in rules["customCards"].get("designSbc", []):
        head_file = HERE / "tile-heads" / f"p{rid}.png"     # the portrait before FIFA's DXT5 compression: sharper
        if not head_file.exists():
            head_file = DATA / "custom-playerheads" / f"p{rid}.png"
        CARD_IMAGES.mkdir(exist_ok=True)
        render(customs[str(rid)], by_rarity[customs[str(rid)]["rareflag"]], head_file).save(CARD_IMAGES / f"AR_CUSTOM_{rid}.png")


def layout_box(design, alpha):
    """The box FIFA's layout is measured in (LAYOUT, HEAD_BOX): the card's outline, less a grown card's extra size."""
    x0, y0, x1, y1 = alpha.point(lambda a: 255 if a > 128 else 0).getbbox()
    g = design.get("grow", 0) / (2 * (1 + design.get("grow", 0)))
    return (round(x0 + (x1 - x0) * g), round(y0 + (y1 - y0) * g), round(x1 - (x1 - x0) * g), round(y1 - (y1 - y0) * g))


def head_mask(design, size):
    """The card's inside (within its frame line) where FIFA draws the head canvas (HEAD_BOX), as an alpha mask of `size`:
    FIFA draws the head unclipped, so a raised arm or a team-mate past the frame would show outside the card (owner,
    2026-10-31: Beckham, Bale)."""
    art = card(design, "hd").getchannel("A")
    x0, y0, x1, y1 = layout_box(design, art)
    inside = art.filter(ImageFilter.MinFilter(2 * round((x1 - x0) / 40) + 1)).filter(ImageFilter.GaussianBlur((x1 - x0) / 150))
    left, top, width = HEAD_BOX
    w = width * (x1 - x0)
    box = (x0 + left * (x1 - x0), y0 + top * (y1 - y0))
    return inside.crop((round(box[0]), round(box[1]), round(box[0] + w), round(box[1] + w * 256 / 220))).resize(size, Image.LANCZOS)


# Designs imported with database-setup/custom-cards/add_design.py (owner tools): same keys as DESIGNS, the image in designs/.
EXTRA_DESIGNS = HERE / "designs" / "extra-designs.json"
if EXTRA_DESIGNS.exists():
    DESIGNS += [dict(d, art=tuple(d["art"]), frame=tuple(d["frame"]), border=tuple(d["border"]))
                for d in json.loads(EXTRA_DESIGNS.read_text(encoding="utf-8"))]


def render(entry, design, head_file):
    """The card as FIFA 21 draws it in game: the rarity's downloaded art, the player's portrait where FIFA draws the head
    canvas, and FIFA's layout (LAYOUT) with the real flag and club badge."""
    # The exact art FIFA 21 downloads and draws for this rarity (owner, 2026-10-28: the SBC must show the card as it is
    # in game, his Ansu Fati screenshot), cut to the card's own outline.
    full = card(design, "hd")
    box = full.getchannel("A").point(lambda a: 255 if a > 128 else 0).getbbox()
    layout = layout_box(design, full.getchannel("A"))
    art = full.crop(layout)                        # FIFA's layout box: LAYOUT and HEAD_BOX are fractions of it
    full = full.crop(box)
    face = art.copy()                              # the full-size card, like the owner's card images
    w, h = face.size
    if head_file and Path(head_file).exists():
        left, top, width = HEAD_BOX
        head = Image.open(head_file).convert("RGBA")
        k = width * w / head.width
        head = head.resize((round(head.width * k), round(head.height * k)), Image.LANCZOS)
        face.alpha_composite(head, (round(left * w), round(top * h)))
        face.putalpha(art.resize(face.size).getchannel("A"))
    draw = ImageDraw.Draw(face)
    colour = "#{:06x}".format(design["text"])
    cx, top, cap = LAYOUT["rating"]
    text_at(draw, cx * w, top * h, cap * h, str(entry["rating"]), colour)
    cx, top, cap = LAYOUT["position"]
    text_at(draw, cx * w, top * h, cap * h, entry["preferredPosition"], colour)
    own_lines = False                         # the in-game art has none of its own (make-designs.py paints them out)
    for y in LAYOUT["lines"]:
        draw.line((0.14 * w, y * h, 0.25 * w, y * h), fill=colour, width=1)
    cx, top, height = LAYOUT["flag"]
    flag_file = ASSETS / "flags" / f"{entry['nationName']}.png"
    if flag_file.exists():
        flag = Image.open(flag_file).convert("RGBA")
        fh = round(height * h)
        flag = flag.resize((round(fh * 1.72), fh), Image.LANCZOS)
        face.alpha_composite(flag, (round(cx * w - flag.width / 2), round(top * h)))
    cx, top, height = LAYOUT["badge"]
    badge_file = ASSETS / "badges" / f"{entry['teamid']}.png"
    if badge_file.exists():
        badge = Image.open(badge_file).convert("RGBA")
        badge.thumbnail((round(height * h * 0.95), round(height * h)), Image.LANCZOS)
        pixels = np.asarray(badge).astype(float)
        if (pixels[..., :3].mean(-1)[pixels[..., 3] > 128]).mean() < 90:   # a dark crest (Spurs' navy) on a dark card
            rim = badge.getchannel("A").filter(ImageFilter.MaxFilter(5)).filter(ImageFilter.GaussianBlur(1.5))
            glow = Image.new("RGBA", badge.size, (255, 255, 255, 0))
            glow.putalpha(rim.point(lambda a: a * 0.85))
            badge = Image.alpha_composite(glow, badge)
        face.alpha_composite(badge, (round(cx * w - badge.width / 2), round(top * h + (height * h - badge.height) / 2)))
    name = (entry.get("commonName") or entry["customCard"].split(" ", 1)[1].rsplit(" AR ", 1)[0]).upper()
    cx, top, cap = LAYOUT["name"]
    text_at(draw, cx * w, top * h, cap * h * (1 if len(name) <= 10 else 0.8), name, colour)
    if not own_lines:
        draw.line((0.15 * w, LAYOUT["name_line"] * h, 0.85 * w, LAYOUT["name_line"] * h), fill=colour, width=1)
        x, y0, y1 = LAYOUT["divider"]
        draw.line((x * w, y0 * h, x * w, y1 * h), fill=colour, width=1)
        draw.line((0.41 * w, LAYOUT["foot_line"] * h, 0.56 * w, LAYOUT["foot_line"] * h), fill=colour, width=1)
    labels = LABELS[entry["preferredPosition"] == "GK"]
    cap = LAYOUT["stat_height"] * h
    for n, (value, label) in enumerate(zip(entry["face"], labels)):
        column, row = divmod(n, 3)
        top = LAYOUT["stat_rows"][row] * h
        text_at(draw, LAYOUT["stat_value_right"][column] * w, top, cap, str(value), colour, "r")
        text_at(draw, LAYOUT["stat_label_left"][column] * w, top, cap, label, colour, "l")
    # The finished card image, as the owner's card images in D:\cards; make-sbc-art.py makes its SBC tile from it.
    # The chemistry-style boot at the card's foot, as FIFA and the owner's cards draw it (cut from his Ronaldo (2).png).
    boot = Image.open(ASSETS / "boot.png").convert("L")
    bw = round(0.10 * w)
    boot = boot.resize((bw, round(boot.height * bw / boot.width)), Image.LANCZOS)
    ink = Image.new("RGBA", boot.size, colour)
    ink.putalpha(boot)
    face.alpha_composite(ink, (round(w / 2 - bw / 2), round(0.912 * h)))
    full.paste(face, (layout[0] - box[0], layout[1] - box[1]))   # a grown card's own rim around it
    return full


def main():
    tunables = json.loads(TUNABLES.read_text(encoding="utf-8"))
    rarities = tunables["rarities"]
    template = next(r for r in rarities if r["id"] == TEMPLATE_RARITY)
    previews = []
    for design in DESIGNS:
        folder = BGS / design["guid"]
        folder.mkdir(exist_ok=True)
        entry = {k: v for k, v in template.items()}
        entry.update({"id": design["rarity"], "guid": design["guid"],
                      "colorArray": [design["text"]] + template["colorArray"][1:]})
        for size, (w, h) in SIZES.items():
            image = card(design, size)
            data = dds_header(w, h) + bcn.encode(image, b"DXT5") + bytes(8)   # EA's files end with 8 zero bytes
            (folder / f"cards_bg_{size}_1_{design['rarity']}_0.dds").write_bytes(data)
            entry[CRC_KEYS[size]] = [fnv1(data)]
            previews.append(image)
        rarities[:] = [r for r in rarities if r["id"] != design["rarity"]]
        rarities.insert(next((i for i, r in enumerate(rarities) if r["id"] > design["rarity"]), len(rarities)), entry)
        print(f"rarity {design['rarity']} {design['name']}: {folder.name}")
    text = json.dumps(tunables, indent=2, ensure_ascii=False).replace("\u0085", "\\u0085")   # escaped as EA wrote it
    TUNABLES.write_bytes((text + "\n").encode("utf-8"))
    # The pack reveal (walk-out, colours) of each design: Sudamericana's.
    opening = json.loads(PACK_OPENING.read_text(encoding="utf-8"))
    items = opening["itemList"]
    reveal = next(item for item in items if item["rarity"] == TEMPLATE_RARITY)
    items[:] = [item for item in items if item["rarity"] not in {d["rarity"] for d in DESIGNS}]
    items.extend({**reveal, "rarity": d["rarity"]} for d in DESIGNS)
    PACK_OPENING.write_bytes((json.dumps(opening, indent=2) + "\n").encode("utf-8"))
    sheet = Image.new("RGBA", (sum(p.width + 8 for p in previews), 720), (255, 0, 255, 255))
    x = 0
    for p in previews:
        sheet.alpha_composite(p, (x, 0))
        x += p.width + 8
    sheet.save(HERE / "review-designs.png")
    sbc_tiles()


if __name__ == "__main__":
    sbc_tiles() if sys.argv[1:] == ["--tiles"] else main()
