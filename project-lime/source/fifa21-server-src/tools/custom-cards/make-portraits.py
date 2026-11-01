"""Card portraits (FIFA 21 dynamic heads) for the Anti Revival custom cards (migration 195), from the owner's images.

For every card in database-setup/custom-cards/cards.json: the player is cut out of the card's photo (rembg, model
birefnet-portrait) above the name band, and placed on FIFA's 220x256 dynamic-head canvas exactly where FIFA draws the
canvas on its card (measured in game), so the player keeps the size and place of the original image; a player whose hair
would rise above the canvas moves down just enough. The photo fades out above the name band and towards the card's
sides. Output per card: custom-playerheads/p<resource id>.dds (DXT5, the 128-byte header of an existing head), its exact
decode p<resource id>.png for the panel, and review-portraits.png (each original beside a mock of FIFA's card).

Offline asset tool (its own venv: _build-tools/portrait-venv with numpy, pillow, rembg[cpu]); not a server dependency:
    <venv>/python tools/custom-cards/make-portraits.py [--only FILE ...]
"""
import json
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter
from rembg import new_session, remove

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1]
sys.path.insert(0, str(HERE.parent / "rageed-card"))
import bcn  # noqa: E402

ROOT = SRC.parent
DATA = ROOT / "fifa21-online" / "runtime-source" / "ultimateteam21"
HEADS = DATA / "custom-playerheads"
IMAGES = Path(r"D:\cards")
TEMPLATE = HEADS / "p167983460.dds"          # an existing 220x256 DXT5 head: its header is reused
W, H = 220, 256
PHOTO_BOTTOM = 0.55                          # the name band starts just below on every card design in D:\cards
PHOTO_TOP = 0.03                             # the card's top edge
COLUMN = (0.30, 0.36)                        # card widths: the rating column ends, the photo is whole
# Owner, 2026-10-28 (FIFA's own 94 Salah as the reference): the picture is not cut at the rating column or above the name;
# it runs on behind both, dimmed where FIFA's own text sits so that stays readable.
COLUMN_OPACITY = 0.0                         # owner card images print their own rating / flag / badge there: keep it clear
PHOTO_END = 0.72                             # card heights: the photo is laid down to here (FIFA's stats start below)
NAME_FADE = ((165, 1.0), (175, 0.55), (200, 0.55), (222, 0.0))   # canvas row -> opacity: dimmed behind the name
LIGHT_FADE = ((140, 1.0), (170, 0.0))        # a light card (Icon Moments) with dark text: clear before the name
LIGHT_RAREFLAGS = {12, 84}
# Cards whose head is a photo made by make-design-portraits.py from sources.json "card:<id>" (the 9 in-kit photos the
# owner chose in 3.0.37 and the 2026-10-30 club / national-team kit photos), not a cut-out of the card image. Ronaldo
# Record Breaker (218124609) is his card image again (owner, 2026-10-31: the Al Nassr picture kissing the ball).
# Owner, 2026-10-31 (3.1.8, his picks): these keep a photo (make-design-portraits.py); every other custom card is cut
# from its card image, so its reward matches its SBC tile.
OWNER_CHOSEN_PHOTOS = {84076951, 100854167, 168019987, 184570177, 201484615, 201517463, 235039047, 251699476, 251846785, 251851225,
                       251854104, 251856957, 251858344, 251866910, 251866962, 251870438, 251871071, 251874154,
                       251881929, 251882088, 251889592, 251889683, 251891289, 251909757, 251911244}
SHIRT_FADE = 0.08                            # photo heights: the photo fades out over this above the old name


def largest_part(alpha):
    """Only the biggest connected piece of the mask (the player): flags, badges and frame bits fall away."""
    small = Image.fromarray((alpha > 24).astype(np.uint8) * 255).resize((alpha.shape[1] // 4, alpha.shape[0] // 4))
    grid = np.asarray(small) > 0
    labels = np.zeros(grid.shape, np.int32)
    sizes = [0]
    for start in zip(*np.nonzero(grid)):
        if labels[start]:
            continue
        sizes.append(0)
        stack = [start]
        labels[start] = len(sizes) - 1
        while stack:
            y, x = stack.pop()
            sizes[-1] += 1
            for ny, nx in ((y + 1, x), (y - 1, x), (y, x + 1), (y, x - 1)):
                if 0 <= ny < grid.shape[0] and 0 <= nx < grid.shape[1] and grid[ny, nx] and not labels[ny, nx]:
                    labels[ny, nx] = len(sizes) - 1
                    stack.append((ny, nx))
    if len(sizes) == 1:
        return alpha
    keep = Image.fromarray((labels == int(np.argmax(sizes))).astype(np.uint8) * 255).resize(
        (alpha.shape[1], alpha.shape[0])).filter(ImageFilter.MaxFilter(9))
    return alpha * (np.asarray(keep) > 0)


def cutout(photo, session):
    """The player of one card's photo: BiRefNet-portrait's mask (rembg), its faint residue removed, only its largest piece
    (a stray bit of frame or emblem falls away). The u2net/isnet models of 3.0.26-3.0.31 lost dark hair and shirts on
    these designs (floating heads, missing bodies); BiRefNet keeps them and leaves flags, badges and frames out."""
    cut = remove(photo, session=session)
    alpha = np.clip((np.asarray(cut.getchannel("A")).astype(float) - 40) / (230 - 40), 0, 1) * 255
    # The rating / position / flag / badge column stays clear (FIFA draws its own there; BiRefNet kept a flag or badge
    # touching a shoulder): the photo fades out across COLUMN, as a shoulder runs under FIFA's own column.
    x = np.arange(photo.width) / photo.width
    alpha *= (COLUMN_OPACITY + (1 - COLUMN_OPACITY) * np.clip((x - COLUMN[0]) / (COLUMN[1] - COLUMN[0]), 0, 1))[None, :]
    alpha = largest_part(alpha)
    # Below the original card's name line its own name and stats are printed on the shirt. The photo fades out just above
    # that line, so no second name shows behind FIFA's (owner 2026-10-29: the 3.0.37 shirt continued below it as a blurred
    # block with straight sides and looked cut off; the bust now ends softly, as FIFA's own portraits do).
    rgb = np.asarray(photo.convert("RGB")).astype(float)
    band = round(photo.height * (PHOTO_BOTTOM - PHOTO_TOP) / (PHOTO_END - PHOTO_TOP))
    if band < photo.height:
        edge = max(1, band - round(photo.height * 0.04))       # a row safely above the printed name
        rows = np.arange(photo.height)[:, None]
        alpha *= np.clip((edge - rows) / (photo.height * SHIRT_FADE), 0, 1)
    cut = Image.fromarray(rgb.clip(0, 255).astype(np.uint8)).convert("RGBA")
    cut.putalpha(Image.fromarray(alpha.astype(np.uint8)))
    return cut


def name_fade(head, light):
    """FIFA draws the name over the head: dimmed behind it (dark cards, light text), clear before it (light cards)."""
    pixels = np.asarray(head).astype(float)
    rows, levels = zip(*(LIGHT_FADE if light else NAME_FADE))
    pixels[..., 3] *= np.interp(np.arange(H), rows, levels)[:, None]
    return Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")


# Where FIFA draws the 220x256 head canvas on a card, measured in game (2026-10-26, Zaha: the shipped head matched the
# screenshot at 1.30 screen px per canvas px, the original card image at 0.289 screen px per card px): canvas = 0.2223 x
# card px, its left edge at card x 139 and its top at card y 228 (of 1287x1800). Each portrait keeps its card's own
# composition through this mapping, its player's size and place as on the original image; only a player whose hair
# would rise above the canvas (FIFA cuts it flat there) moves down, by just enough for TOP_MARGIN.
CARD_W = 1287
CANVAS_SCALE, CANVAS_LEFT, CANVAS_TOP = 0.2223, 139.0, 228.0
TOP_MARGIN = 6
FADE = 30                                   # px: the photo fades out above its cut (the card's name band)


EDGE = 18                                   # px: the photo fades out towards the card's sides


def frame(cut, top, size):
    """The cut-out (photo rows from `top` of a card of `size`) fitted to the canvas, faded out above the photo's bottom
    edge and towards the photo's other edges (the card's sides) so no straight cut shows."""
    k = size[0] / CARD_W
    alpha = np.asarray(cut.getchannel("A"))
    htop = int(np.argmax((alpha > 128).sum(1) > 12 * k))
    s = CANVAS_SCALE / k                                    # canvas px per image px
    x0, y0 = CANVAS_LEFT * k, min(CANVAS_TOP * k, top + htop - TOP_MARGIN / s)
    layer = Image.new("RGBA", (size[0] * 2, size[1] * 2), (0, 0, 0, 0))   # room when the box leaves the image
    off = size[0] // 2
    layer.paste(cut, (off, off + top))
    box = (x0 + off, y0 + off, x0 + off + W / s, y0 + off + H / s)
    canvas = layer.crop(tuple(round(v) for v in box)).resize((W, H), Image.LANCZOS)
    bottom = (top + cut.height - y0) * s                    # the photo's last row on the canvas
    pixels = np.asarray(canvas).astype(float)
    rows = np.arange(H)[:, None]
    pixels[:, :, 3] *= np.clip((min(bottom, H - 2) - rows) / FADE, 0, 1)
    usable = Image.new("L", layer.size, 0)
    usable.paste(Image.new("L", cut.size, 255), (off, off + top))
    usable = usable.crop(tuple(round(v) for v in box)).resize((W, H), Image.BILINEAR)
    # Distance into the usable photo, in canvas px, from a box blur: the alpha ramps up over EDGE px from each edge.
    near = np.asarray(usable.filter(ImageFilter.BoxBlur(EDGE))).astype(float) / 255
    sides = np.asarray(usable).astype(float) / 255 * np.clip((near - 0.5) * 2, 0, 1)
    pixels[:, :, 3] *= sides
    return Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")


def decode_dxt5(data):
    """The exact RGBA FIFA decodes (for the panel PNG and the review)."""
    out = np.zeros((H, W, 4), np.uint8)
    blocks = np.frombuffer(data, np.uint8).reshape(-1, 16)
    i = 0
    for by in range(0, H, 4):
        for bx in range(0, W, 4):
            b = blocks[i]; i += 1
            a0, a1 = int(b[0]), int(b[1])
            avals = [a0, a1] + ([((6 - k) * a0 + (k + 1) * a1) // 7 for k in range(6)] if a0 > a1
                                else [((4 - k) * a0 + (k + 1) * a1) // 5 for k in range(4)] + [0, 255])
            abits = int.from_bytes(bytes(b[2:8]), "little")
            c0, c1 = int(b[8]) | int(b[9]) << 8, int(b[10]) | int(b[11]) << 8
            def rgb(c): return [((c >> 11) & 31) * 255 // 31, ((c >> 5) & 63) * 255 // 63, (c & 31) * 255 // 31]
            p0, p1 = rgb(c0), rgb(c1)
            cols = [p0, p1, [(2 * p0[k] + p1[k]) // 3 for k in range(3)], [(p0[k] + 2 * p1[k]) // 3 for k in range(3)]]
            cbits = int.from_bytes(bytes(b[12:16]), "little")
            for p in range(16):
                y, x = by + p // 4, bx + p % 4
                out[y, x, :3] = cols[(cbits >> (2 * p)) & 3]
                out[y, x, 3] = avals[(abits >> (3 * p)) & 7]
    return Image.fromarray(out, "RGBA")


def finish(head):
    """Owner, 2026-10-31 ("some full-size images look pixelated ... clean, like Messi's"): before FIFA's 220x256 DXT5
    texture, the cut-out edge is softened (no stair-steps) and photo noise / JPEG blocks are smoothed, keeping detail."""
    rgb = head.convert("RGB")
    smooth = rgb.filter(ImageFilter.GaussianBlur(0.7))
    rgb = Image.blend(rgb, smooth, 0.45).filter(ImageFilter.UnsharpMask(radius=1.2, percent=40, threshold=3))
    alpha = head.getchannel("A").filter(ImageFilter.GaussianBlur(0.8))
    out = rgb.convert("RGBA")
    out.putalpha(alpha)
    return out


def main():
    only = set(sys.argv[sys.argv.index("--only") + 1:]) if "--only" in sys.argv else None
    customs = json.load(open(DATA / "custom-players.json", encoding="utf-8"))
    by_image = {v["customCardImage"]: int(k) for k, v in customs.items() if v.get("customCardSource") == "D:\\cards"}
    header = TEMPLATE.read_bytes()[:128]
    assert header[:4] == b"DDS " and header[84:88] == b"DXT5"
    session = new_session("birefnet-portrait")
    review = []
    for file, rid in sorted(by_image.items()):
        if only and file not in only:
            continue
        if rid in OWNER_CHOSEN_PHOTOS and not only:
            continue   # the owner's chosen in-kit photo (3.0.37), made by make-design-portraits.py, stays
        image = Image.open(IMAGES / file).convert("RGBA")
        top = int(image.height * PHOTO_TOP)
        photo = image.crop((0, top, image.width, int(image.height * PHOTO_END)))
        portrait = name_fade(frame(cutout(photo, session), top, image.size), customs[str(rid)]["rareflag"] in LIGHT_RAREFLAGS)
        data = bcn.encode(finish(portrait), b"DXT5")
        (HEADS / f"p{rid}.dds").write_bytes(header + data)
        decoded = decode_dxt5(data)
        decoded.save(HEADS / f"p{rid}.png")
        review.append((file, rid, decoded))
        print(f"p{rid}.dds  {file}")
    # Review sheet: each card's original image beside a mock of FIFA's card: the card's silhouette, its name band, and the
    # decoded head where FIFA draws the canvas (the mapping above), so a cut, a shift or a stray piece shows as in game.
    cw = round(CARD_W * CANVAS_SCALE)
    ch = round(1800 * CANVAS_SCALE)
    cols = 6
    tile_w = cw * 2 + 12
    sheet = Image.new("RGB", (cols * (tile_w + 10), ((len(review) + cols - 1) // cols) * (ch + 24)), (20, 20, 28))
    draw = ImageDraw.Draw(sheet)
    for n, (file, rid, head_png) in enumerate(review):
        x, y = (n % cols) * (tile_w + 10), (n // cols) * (ch + 24)
        original = Image.open(IMAGES / file).convert("RGBA").resize((cw, ch))
        mock = Image.new("RGBA", (cw, ch), (0, 0, 0, 0))
        mock.paste(Image.new("RGBA", (cw, ch), (70, 80, 120, 255)), (0, 0), original.getchannel("A"))
        mock.alpha_composite(head_png, (round(-CANVAS_LEFT * CANVAS_SCALE) * -1, round(CANVAS_TOP * CANVAS_SCALE)))
        mock.paste(Image.new("RGBA", (cw, 2), (255, 255, 255, 255)), (0, round(1800 * PHOTO_BOTTOM * CANVAS_SCALE)))
        sheet.paste(original.convert("RGB"), (x, y), original)
        sheet.paste(mock.convert("RGB"), (x + cw + 12, y), mock)
        draw.text((x + 2, y + ch + 6), file[:40], fill=(230, 230, 230))
    sheet.save(HERE / "review-portraits.png")

if __name__ == "__main__":
    main()
