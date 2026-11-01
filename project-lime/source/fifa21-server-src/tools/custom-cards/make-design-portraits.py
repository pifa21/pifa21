"""Portraits (FIFA 21 dynamic heads) for the migration 199 design cards (red, teal, Ballon d'Or) and Custom Icons, from
player photos, made the way make-portraits.py made the custom cards' heads (owner, 2026-10-28: "use the same tool").

Each photo is cut out (rembg birefnet-portrait, largest piece) and laid on a virtual 1287x1800 card with its face where
the custom cards' faces are (FACE_H, FACE_TOP, FACE_CX: measured on the shipped custom heads); from there make-portraits.py
takes over exactly as for an owner card image: the rating column fades (COLUMN), the photo stops above the name band
(PHOTO_BOTTOM) and is fitted to FIFA's canvas with frame(). The photo's own left, right and bottom edges fade too, so a
photo cut at the shoulders shows no box. Icons: FIFA 21's warm monochrome, and below the chin the kit keeps only its
broad colour and shading (no crest, sponsor or maker's logo). A photo already showing the player with the Ballon d'Or
(sources.json "holding") is laid smaller, so the trophy sits above the name band.

Photos: <photos>/sources.json {player: {file, source, holding?, zoom?, dx?, dy?, neck?, cutout?}} (zoom scales the player,
dx/dy move it in canvas px, neck 0 repaints an Icon's collar too, cutout: the file is already cut out, e.g. an older head
re-fitted); each face's box from Windows' face detector: <photos>/faces/boxes.txt (face-box.ps1 on faces/<stem>.png,
each photo resized to 1024 px). Output per card: custom-playerheads/p<resource id>.dds (220x256 DXT5) and .png (its exact
decode, for the panel); review-design-portraits.png (each head on a mock of its card, name band marked). Offline tool:
    <venv>/python tools/custom-cards/make-design-portraits.py <photos folder> [player ...]
"""
import importlib.util
import json
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter
from rembg import new_session, remove

HERE = Path(__file__).resolve().parent


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, HERE / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


portraits = load("portraits", "make-portraits.py")
designs = load("designs", "make-designs.py")
DATA, HEADS, bcn = portraits.DATA, portraits.HEADS, portraits.bcn
W, H = portraits.W, portraits.H
CARD = (portraits.CARD_W, 1800)
# Where the custom cards' players' faces sit (owner, 2026-10-28: the same sizes as Pedri, Messi, Neymar, Ibrahimović): the
# medians of Windows' face box (face-box.ps1, the same detector as for the photos) over the 60 shipped custom heads
# (make-portraits.py, measured 4x upscaled): 65 canvas px tall, its top at canvas row 22, centred at canvas x 137. In card
# px through make-portraits.py's canvas mapping, so frame() then fits each photo exactly as it fitted the owner's cards.
# Owner, 2026-10-28 (FIFA's own 94 Salah as the reference): bigger and uncropped, as EA's heads: the face 88 canvas px tall,
# its top at row 14; the photo runs on behind the name at reduced opacity instead of stopping above it (NAME_FADE).
FACE_H = 88 / portraits.CANVAS_SCALE
FACE_TOP = portraits.CANVAS_TOP + 14 / portraits.CANVAS_SCALE
FACE_CX = portraits.CANVAS_LEFT + 140 / portraits.CANVAS_SCALE
PHOTO_END = 0.72             # card heights: the photo is laid down to here (FIFA's name line is at 0.632)
NAME_FADE = ((165, 1.0), (175, 0.5), (200, 0.5), (222, 0.0))   # canvas row -> opacity: dimmed behind the name, gone below it
COLUMN_OPACITY = 0.8         # under the rating / flag / badge column the photo stays, slightly dimmed
HOLDING_HEAD = 1.0           # owner, 2026-10-31: SBC cards full-sized (Ballon d'Or players at the same size as every card)
DESIGN_ZOOM = {}             # owner, 2026-10-31: the 1.2x teal / Ballon d'Or size of 3.0.41 is undone (pictures as before)
EDGE = 170                   # card px (about 40 canvas px): a tightly cropped photo's own edges fade out softly, no box
ICON = 12


def sepia(rgba):
    """FIFA 21's Icon portraits: a warm monochrome photo."""
    pixels = np.asarray(rgba).astype(float)
    grey = pixels[..., :3] @ np.array([0.299, 0.587, 0.114])
    pixels[..., 0], pixels[..., 1], pixels[..., 2] = grey * 1.06 + 8, grey * 0.98 + 4, grey * 0.84
    return Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")


def plain_kit(rgb, alpha, chin, head, cx, neck_width=0.3, median=False):
    """From the chin down, all but the neck keeps only the kit's broad colour and shading: a blur weighted by the player's
    mask (no background bleeds in), wide enough that no crest, sponsor or maker's logo survives. median: a median filter
    instead (the colour AR Icons, owner 2026-10-31): crests and sponsors go, stripes, collars and folds stay sharp."""
    if median:
        blurred = np.asarray(Image.fromarray(rgb).filter(ImageFilter.MedianFilter(int(head * 0.22) | 1))).astype(float)
    else:
        radius = max(6, head / 3)
        a = alpha / 255
        weight = np.asarray(Image.fromarray((a * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(radius))).astype(float) / 255
        blurred = np.stack([np.asarray(Image.fromarray((rgb[..., c] * a).astype(np.uint8)).filter(
            ImageFilter.GaussianBlur(radius))).astype(float) for c in range(3)], axis=-1) / np.maximum(weight, 1e-3)[..., None]
    rows = np.arange(rgb.shape[0])[:, None]
    cols = np.arange(rgb.shape[1])[None, :]
    below = np.clip((rows - (chin - head * 0.05)) / max(2, head * 0.06), 0, 1)
    reach = np.clip((chin + head * 0.33 - rows) / (head * 0.33), 0, 1)          # the neck narrows to nothing
    neck = np.clip((head * neck_width * reach - np.abs(cols - cx)) / max(2, head * 0.05), 0, 1)
    blend = (below * (1 - neck))[..., None]
    return (rgb * (1 - blend) + blurred * blend).clip(0, 255).astype(np.uint8)


def edge_ramp(width, height):
    """1 inside the photo, falling to 0 over EDGE px towards its left, right and bottom edges (the top stays: hair)."""
    x = np.arange(width)[None, :]
    y = np.arange(height)[:, None]
    return np.clip(np.minimum(np.minimum(x, width - 1 - x), height - 1 - y) / EDGE, 0, 1)


def portrait(photo, session, face, entry, icon, zoom=1.0, plain=False):
    if entry.get("cutout"):   # already cut out (an older head, re-fitted): its own transparency is the mask
        photo = photo.convert("RGBA")
        photo.thumbnail((1024, 1024), Image.LANCZOS)
        alpha = np.asarray(photo.getchannel("A")).astype(float)
        photo = photo.convert("RGB")
    else:
        photo = photo.convert("RGB")
        photo.thumbnail((1024, 1024), Image.LANCZOS)   # the size face-box.ps1 measured; plenty for a 220x256 head
        cut = remove(photo, session=session)
        alpha = np.asarray(cut.getchannel("A")).astype(float)
        alpha = portraits.largest_part(np.clip((alpha - 40) / (230 - 40), 0, 1) * 255)
    rgb = np.asarray(photo)
    x, y, w, h = face                              # Windows' face box: crown about a third of a face above, chin at its bottom
    top, chin, cx = y - h / 3, y + h, x + w / 2
    if icon or plain:   # plain: the AR Icons in colour, kit without crest or sponsor (owner, 2026-10-31: no club badges)
        rgb = plain_kit(rgb, alpha, chin, chin - top, cx, entry.get("neck", 0.3), median=plain)   # "neck": 0 blurs a mark on the collar too
    held = entry.get("holding", False)
    scale = FACE_H * (HOLDING_HEAD if held else 1) * entry.get("zoom", 1) * zoom / max(1, h)
    rgba = Image.fromarray(rgb).convert("RGBA")
    rgba.putalpha(Image.fromarray(alpha.astype(np.uint8)))
    big = rgba.resize((round(rgba.width * scale), round(rgba.height * scale)), Image.LANCZOS)
    pixels = np.asarray(big).astype(float)
    pixels[..., 3] *= edge_ramp(big.width, big.height)
    big = Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")
    card = Image.new("RGBA", CARD, (0, 0, 0, 0))
    left = FACE_CX + entry.get("dx", 0) / portraits.CANVAS_SCALE - cx * scale
    upper = FACE_TOP + entry.get("dy", 0) / portraits.CANVAS_SCALE - y * scale
    card.alpha_composite(big, (round(left), round(upper)))
    # Hair that would rise above FIFA's canvas (cut flat there) moves the player down, as make-portraits.py does, but here
    # before the photo is cut at the name band, so the shirt still ends above the name (frame() would move the cut too).
    rows = np.nonzero((np.asarray(card.getchannel("A")) > 128).sum(1) > 12)[0]
    lowest = portraits.CANVAS_TOP + portraits.TOP_MARGIN / portraits.CANVAS_SCALE
    if len(rows) and rows[0] < lowest:
        moved = Image.new("RGBA", CARD, (0, 0, 0, 0))
        moved.alpha_composite(card, (0, round(lowest - rows[0])))
        card = moved
    # From here on as an owner card image in make-portraits.py: the rating column fades, the photo ends at the name band.
    ptop = int(CARD[1] * portraits.PHOTO_TOP)
    strip = card.crop((0, ptop, CARD[0], int(CARD[1] * PHOTO_END)))
    a = np.asarray(strip.getchannel("A")).astype(float)
    xs = np.arange(CARD[0]) / CARD[0]
    column = np.clip((xs - portraits.COLUMN[0]) / (portraits.COLUMN[1] - portraits.COLUMN[0]), 0, 1)
    opacity = entry.get("column", COLUMN_OPACITY)   # "column": a raised arm over the rating fades further
    a *= (opacity + (1 - opacity) * column)[None, :]
    strip.putalpha(Image.fromarray(a.astype(np.uint8)))
    head = portraits.frame(strip, ptop, CARD)
    pixels = np.asarray(head).astype(float)
    rows, levels = zip(*(portraits.LIGHT_FADE if icon else NAME_FADE))   # Icons: the name on clean white, as FIFA's
    pixels[..., 3] *= np.interp(np.arange(H), rows, levels)[:, None]
    head = Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")
    # The same canvas at the photo's own resolution (the virtual card's pixels), for the SBC card image: FIFA's head is only
    # 220x256, too soft for a full-size card picture like the owner's (D:\cards).
    k = portraits.CANVAS_SCALE
    hd = Image.new("RGBA", CARD, (0, 0, 0, 0))
    hd.paste(strip, (0, ptop))
    hd = hd.crop(tuple(round(v) for v in (portraits.CANVAS_LEFT, portraits.CANVAS_TOP,
                                          portraits.CANVAS_LEFT + W / k, portraits.CANVAS_TOP + H / k)))
    pixels = np.asarray(hd).astype(float)
    pixels[..., 3] *= np.interp(np.arange(hd.height) * H / hd.height, rows, levels)[:, None]
    hd = Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")
    return (sepia(head), sepia(hd)) if icon or plain else (head, hd)   # owner, 2026-10-31: AR Icons in FIFA's Icon colour too


MASKS = {}


def inside_card(head, rareflag):
    """A design card's head, cut to the inside of the card's frame (make-designs.head_mask)."""
    design = next((d for d in designs.DESIGNS if d["rarity"] == rareflag), None)
    if design is None:
        return head
    if (rareflag, head.size) not in MASKS:
        MASKS[rareflag, head.size] = np.asarray(designs.head_mask(design, head.size)).astype(float) / 255
    pixels = np.asarray(head).astype(float)
    pixels[..., 3] *= MASKS[rareflag, head.size]
    return Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")


def mock(rareflag, head):
    """The head where FIFA draws it on its card (make-portraits.py's mapping), with the name band's top marked."""
    cw, ch = round(CARD[0] * portraits.CANVAS_SCALE), round(CARD[1] * portraits.CANVAS_SCALE)
    design = next((d for d in designs.DESIGNS if d["rarity"] == rareflag), None)
    light = rareflag == ICON   # FIFA's Icon card is light; other designs here are dark
    face = designs.card(design, "j").resize((cw, ch)) if design else Image.new(
        "RGBA", (cw, ch), (236, 232, 222, 255) if light else (40, 46, 70, 255))
    face.alpha_composite(head, (round(portraits.CANVAS_LEFT * portraits.CANVAS_SCALE),
                                round(portraits.CANVAS_TOP * portraits.CANVAS_SCALE)))
    draw = ImageDraw.Draw(face)
    colour = "#{:06x}".format(design["text"]) if design else ("#6b5a2e" if light else "#ffffff")
    draw.text((cw / 2, ch * 0.585), "PLAYERNAME", font=designs.font(ch * 0.075), fill=colour, anchor="mm")
    draw.line((cw * 0.15, ch * 0.632, cw * 0.85, ch * 0.632), fill=colour, width=1)
    return face


def main():
    photos = Path(sys.argv[1])
    sources = json.loads((photos / "sources.json").read_text(encoding="utf-8"))
    customs = json.loads((DATA / "custom-players.json").read_text(encoding="utf-8"))
    rules = json.loads((DATA / "rules" / "cards.json").read_text(encoding="utf-8"))["customCards"]
    wanted = {rid for key in ("icons", "iconsMore", "designSbc", "designs", "designsMore") for rid in rules.get(key, [])}
    # An owner custom card (migration 195, make-portraits.py) whose head from its card image is off size (owner, 2026-10-28:
    # De Bruyne and the other Nation Player close-ups; Ronaldo Record Breaker too small) takes a photo here instead:
    # sources.json "card:<resource id>".
    custom_keys = {int(key.split(":", 1)[1]): key for key in sources if key.startswith("card:")}
    wanted |= set(custom_keys)
    header = portraits.TEMPLATE.read_bytes()[:128]
    boxes = {}
    for line in (photos / "faces" / "boxes.txt").read_text(encoding="utf-8-sig").splitlines():
        name, _, box = line.partition("\t")
        if box.strip():
            boxes[name.rsplit(".", 1)[0]] = tuple(int(v) for v in box.split())
    session = new_session("birefnet-portrait")
    (HERE / "tile-heads").mkdir(exist_ok=True)
    review = []
    only = set(sys.argv[2:])
    for rid in sorted(wanted):
        if rid in custom_keys:
            key = player = custom_keys[rid]
        else:
            player, design = customs[str(rid)]["customCardKey"].split("|")
            key = f"{player}|{design}" if f"{player}|{design}" in sources else player
        if only and player not in only and key not in only:
            continue
        if key not in sources:
            sys.exit(f"no photo for {key}")
        entry = sources[key]
        stem = entry["file"].rsplit(".", 1)[0]
        if stem not in boxes:
            sys.exit(f"no face box for {entry['file']} (run face-box.ps1)")
        rareflag = customs[str(rid)]["rareflag"]
        head, hd = portrait(Image.open(photos / entry["file"]), session, boxes[stem], entry, rareflag == ICON,   # owner, 2026-10-31 (3.1.8): AR Icons (101) in colour, plain kit
                              DESIGN_ZOOM.get(rareflag, 1.0), plain=rareflag == 101)
        head, hd = inside_card(head, rareflag), inside_card(hd, rareflag)
        hd.save(HERE / "tile-heads" / f"p{rid}.png")   # full resolution, for the SBC card image (make-designs.py)
        data = bcn.encode(portraits.finish(head), b"DXT5")
        (HEADS / f"p{rid}.dds").write_bytes(header + data)
        decoded = portraits.decode_dxt5(data)
        decoded.save(HEADS / f"p{rid}.png")
        review.append((customs[str(rid)].get("customCard", key), mock(rareflag, decoded)))
        print(f"p{rid}.dds  {key}  ({entry['source']})")
    if not review:
        return
    cw, ch = review[0][1].size
    cols = 8
    sheet = Image.new("RGB", (cols * (cw + 8), ((len(review) + cols - 1) // cols) * (ch + 20)), (20, 20, 28))
    draw = ImageDraw.Draw(sheet)
    for n, (key, face) in enumerate(review):
        x, y = (n % cols) * (cw + 8), (n // cols) * (ch + 20)
        sheet.paste(face.convert("RGB"), (x, y), face)
        draw.text((x + 2, y + ch + 4), key[:30], fill=(230, 230, 230))
    sheet.save(HERE / ("review-design-portraits.png" if not only else "review-design-portraits-subset.png"))


if __name__ == "__main__":
    main()
