"""Turns a promo portrait PNG into the FIFA 21 texture for one card: p<resourceId>.dds, 220 x 256, DXT5 (BC3), one mip.

Usage:
    python make_promo_portrait.py portrait.png 50527512 [--out FOLDER] [--install] [--tint R,G,B] [--tint-strength S]
                                                        [--corner-fade-width W] [--no-tint] [--no-fade] [--no-corner-fade]

The PNG is the one PIFA21-Promo-Portrait-Export.jsx saves: transparent, any size with the shape of 220 x 256 (the template
is 880 x 1024). Unlike the panel's head upload, nothing is re-centred or re-scaled to fit a box: the framing you set
in Photoshop is the framing FIFA shows. The converter only
  - resizes to 220 x 256 with premultiplied alpha, so edges keep their colour;
  - darkens/tints the body's colours from y 130 to 170 along EA's median brightness curve (70% towards a dark card tone by
    y 170 and holding below that), so a bright kit or sponsor logo melts into the card before going transparent, unless --no-tint;
  - fades the body out from y 175 to 248 along EA's own curve (half opacity by about y 214), so the card's name sits over
    a faded body, unless --no-fade;
  - fades it out towards the left and right edges below row 100, over up to 28 px, as EA's art does, so an arm cut off
    where the photo ended has no hard edge, unless --no-corner-fade;
  - spreads edge colours into the transparent pixels, so compression and the game's magnification add no dark fringes;
  - encodes with the art tools' BC3 encoder (tools/fifa21-currency-art/bcn.py) and writes the 128-byte DDS header of EA's own
    220 x 256 portrait in ultimateteam/runtime-source/ultimateteam21/custom-playerheads (p167984358); the other portraits
    there were written by ImageMagick and differ only in the mip count, caps and reserved words;
  - writes p<resourceId>.png beside it, decoded back from the DDS by Pillow, so the preview shows the compression;
  - reports the framing against the ranges measured on 1,284 of EA's promo portraits (see PIFA21-Promo-Portrait-Template.jsx).

--install writes both files into custom-playerheads, where the server serves them for that card. Then commit, deploy and
fully restart FIFA 21 (it caches heads). Requires Pillow and NumPy. An offline asset tool, not a server dependency.
"""
import argparse
import struct
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageFilter

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools" / "fifa21-currency-art"))
import bcn  # noqa: E402  (the shared offline BC2/BC3 encoder)

WIDTH, HEIGHT = 220, 256
INSTALL_DIR = ROOT / "ultimateteam" / "runtime-source" / "ultimateteam21" / "custom-playerheads"
# EA's 1,284 promo portraits, mean opacity across the body's middle (x 90-170): 0.96 at row 174, 0.78 at 198, 0.50 at
# 214, 0.19 at 230, 0.07 at 238, 0.01 at 246. A smoothstep from 175 to 248 follows that within about 0.05.
FADE_START, FADE_END = 175, 248
CORNER_FADE_FROM, CORNER_FADE_FULL, CORNER_FADE_WIDTH = 100, 150, 28
# EA's 1,284 promo portraits, median body brightness (x 100-160) relative to rows 120-135: 0.99 at row 130, 0.89 at 140,
# 0.71 at 150, 0.44 at 160, 0.32 at 170-180. Blending RGB 70% towards a dark tone along a smoothstep from 130 to 170 matches that.
TINT_START, TINT_END, TINT_STRENGTH = 130, 170, 0.70
DEFAULT_TINT = (24, 28, 32)

# EA's promo portraits, middle half of 1,284 (and the median), in game pixels.
EA_RANGES = {
    "top of the hair, y": (1, 3, 2),
    "head centre, x": (126, 136, 130),
    "head width 30 px below the crown": (63, 72, 67),
}
# How far a portrait may be from that middle half before the report flags it.
SLACK = {"top of the hair, y": 4, "head centre, x": 8, "head width 30 px below the crown": 8}


def dds_header(width, height):
    """EA's own portrait header (p167984358): flags 0x81007, linear size, no mip count, DXT5 pixel format, caps 0x1002."""
    linear = ((width + 3) // 4) * ((height + 3) // 4) * 16
    fields = [124, 0x81007, height, width, linear, 0, 0] + [0] * 11 + [32, 0x4] + [0] * 5 + [0x1002, 0, 0, 0, 0]
    header = b"DDS " + struct.pack("<18I", *fields[:18]) + struct.pack("<2I", *fields[18:20]) + b"DXT5" + struct.pack("<10I", *fields[20:])
    assert len(header) == 128
    return header


def resize_premultiplied(image):
    """Resizes with premultiplied alpha, so transparent pixels' colours never bleed into the edge."""
    rgba = np.asarray(image.convert("RGBA"), dtype=np.float64) / 255
    alpha = rgba[..., 3:4]
    premultiplied = np.concatenate((rgba[..., :3] * alpha, alpha), axis=-1)
    channels = [Image.fromarray(premultiplied[..., c].astype(np.float32), mode="F").resize((WIDTH, HEIGHT), Image.LANCZOS)
                for c in range(4)]
    out = np.clip(np.stack([np.asarray(c) for c in channels], axis=-1), 0, 1)
    a = out[..., 3:4]
    rgb = np.where(a > 1e-6, out[..., :3] / np.maximum(a, 1e-6), 0)
    return np.concatenate((np.clip(rgb, 0, 1), a), axis=-1)


def body_tint(rgba, tint=DEFAULT_TINT, strength=TINT_STRENGTH):
    """Blends the body's RGB towards a dark or card-matched tone from TINT_START to TINT_END and holds below that."""
    y = np.arange(HEIGHT, dtype=np.float64)
    t = np.clip((y - TINT_START) / (TINT_END - TINT_START), 0, 1)
    blend = np.clip(strength, 0, 1) * t * t * (3 - 2 * t)
    target = np.asarray(tint, dtype=np.float64) / 255
    rgba[..., :3] = rgba[..., :3] * (1 - blend[:, None, None]) + target[None, None, :] * blend[:, None, None]
    return rgba


def fade(rgba):
    """Fades the body out from FADE_START to FADE_END along EA's own curve, so a card's name sits over a faded body."""
    y = np.arange(HEIGHT, dtype=np.float64)
    t = np.clip((y - FADE_START) / (FADE_END - FADE_START), 0, 1)
    keep = 1 - t * t * (3 - 2 * t)  # smoothstep from 1 to 0
    rgba[..., 3] *= keep[:, None]
    return rgba


def feather_body_edges(rgba, radius=3.5, start_y=105.0, span_y=12.0):
    """Softens jagged cut-out edges on the lower body/arms below start_y without touching the head or hair."""
    y = np.arange(HEIGHT, dtype=np.float64)
    a_u8 = np.clip(np.rint(rgba[..., 3] * 255), 0, 255).astype(np.uint8)
    eroded = Image.fromarray(a_u8, mode="L").filter(ImageFilter.MinFilter(3))
    blurred = eroded.filter(ImageFilter.GaussianBlur(radius=radius))
    a_feathered = np.minimum(rgba[..., 3], np.asarray(blurred, dtype=np.float64) / 255.0)
    a_feathered = np.clip(a_feathered / 0.96, 0, 1)
    below_head = np.clip((y - start_y) / span_y, 0, 1)[:, None]
    rgba[..., 3] = rgba[..., 3] * (1.0 - below_head) + a_feathered * below_head
    return rgba


def corner_fade_keep(distance, max_width):
    """How much of each pixel one side's fade keeps, by row and by its distance from that edge."""
    y = np.arange(HEIGHT, dtype=np.float64)
    if max_width > CORNER_FADE_WIDTH:
        u_y = np.clip((y - 110.0) / (175.0 - 110.0), 0, 1)
        width = max_width * (u_y * u_y * (3.0 - 2.0 * u_y))
    else:
        width = max_width * np.clip((y - CORNER_FADE_FROM) / (CORNER_FADE_FULL - CORNER_FADE_FROM), 0, 1)
    t = np.clip(distance[None, :] / np.maximum(width[:, None], 1e-6), 0, 1)
    return np.where(width[:, None] > 0, t * t * (3 - 2 * t), 1)


def corner_fade(rgba, max_width=CORNER_FADE_WIDTH, right_width=None):
    """Fades the body out towards the left and right edges in the lower part, as EA's art does.

    Measured on EA's 1,284 promo portraits: in the shoulder rows (120-180) the average opacity is only 4-6% at the very
    edge and rises over about 30 px, and above row 100 nothing reaches the sides. So the fade is off above row
    CORNER_FADE_FROM, widens to max_width px by row CORNER_FADE_FULL (or 175 for wider arm fades) and stays at that width
    below. An arm cut off where the original photo ended then fades out instead of ending in a hard edge; the head is never
    touched. right_width sets the right side on its own; None uses max_width for both.
    """
    x = np.arange(WIDTH, dtype=np.float64)
    rgba[..., 3] *= corner_fade_keep(x + 0.5, max_width)
    rgba[..., 3] *= corner_fade_keep(WIDTH - 1 - x + 0.5, max_width if right_width is None else right_width)
    return rgba


def bleed_edges(rgba, passes=12):
    """Copies the colour of visible pixels into their transparent neighbours, a few pixels deep."""
    rgb = rgba[..., :3].copy()
    known = rgba[..., 3] > 0.02
    for _ in range(passes):
        if known.all():
            break
        total = np.zeros_like(rgb)
        count = np.zeros(known.shape)
        for dy, dx in ((-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1)):
            shifted_known = np.roll(np.roll(known, dy, axis=0), dx, axis=1)
            shifted_rgb = np.roll(np.roll(rgb, dy, axis=0), dx, axis=1)
            total += shifted_rgb * shifted_known[..., None]
            count += shifted_known
        grow = ~known & (count > 0)
        rgb[grow] = total[grow] / count[grow][:, None]
        known = known | grow
    out = rgba.copy()
    out[..., :3] = rgb
    return out


def framing(alpha):
    """The same three measurements the template's numbers come from (alpha above half)."""
    visible = alpha > 0.5
    rows = np.where(visible.any(axis=1))[0]
    if rows.size == 0:
        return None
    top = int(rows[0])
    band = visible[top + 15:min(top + 45, HEIGHT)]
    xs = np.nonzero(band)[1]
    row = np.nonzero(visible[min(top + 30, HEIGHT - 1)])[0]
    return {
        "top of the hair, y": top,
        "head centre, x": float(xs.mean()) if xs.size else None,
        "head width 30 px below the crown": int(row[-1] - row[0]) if row.size else None,
    }


def parse_tint(value):
    parts = [p.strip() for p in value.split(",")]
    if len(parts) != 3 or not all(p.isdigit() and 0 <= int(p) <= 255 for p in parts):
        raise argparse.ArgumentTypeError(f"Expected R,G,B in 0..255 (e.g. 24,28,32), got {value!r}.")
    return tuple(int(p) for p in parts)


def convert(source, resource_id, out_dir, apply_fade=True, apply_corner_fade=True, apply_tint=True,
            tint=DEFAULT_TINT, tint_strength=TINT_STRENGTH, corner_fade_width=CORNER_FADE_WIDTH, corner_fade_width_right=None):
    image = Image.open(source)
    ratio = image.width / image.height
    if abs(ratio - WIDTH / HEIGHT) > 0.01 * WIDTH / HEIGHT:
        raise SystemExit(f"{source} is {image.width} x {image.height}; a promo portrait has the shape of 220 x 256 (the template's "
                         "880 x 1024). Export it from the Photoshop template.")
    rgba = resize_premultiplied(image)
    if apply_corner_fade and corner_fade_width > CORNER_FADE_WIDTH:
        rgba = feather_body_edges(rgba)
    if apply_tint and tint is not None and tint_strength > 0:
        rgba = body_tint(rgba, tint=tint, strength=tint_strength)
    if apply_fade:
        rgba = fade(rgba)
    if apply_corner_fade:
        rgba = corner_fade(rgba, max_width=corner_fade_width, right_width=corner_fade_width_right)
    rgba = bleed_edges(rgba)
    pixels = np.clip(np.rint(rgba * 255), 0, 255).astype(np.uint8)
    payload = bcn.encode(Image.fromarray(pixels, mode="RGBA"), b"DXT5")

    out_dir.mkdir(parents=True, exist_ok=True)
    dds = out_dir / f"p{resource_id}.dds"
    dds.write_bytes(dds_header(WIDTH, HEIGHT) + payload)
    with Image.open(dds) as decoded:  # Pillow's own DXT5 decoder: the preview shows what FIFA gets
        preview = decoded.convert("RGBA")
    png = out_dir / f"p{resource_id}.png"
    preview.save(png)
    return dds, png, framing(np.asarray(preview, dtype=np.float64)[..., 3] / 255)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("png", type=Path, help="the PNG exported from the Photoshop template")
    parser.add_argument("resource_id", help="the card's resource id (digits), e.g. 50527512")
    parser.add_argument("--out", type=Path, help="folder for p<id>.dds and p<id>.png (default: beside the PNG)")
    parser.add_argument("--install", action="store_true", help="write into the server's custom-playerheads folder")
    parser.add_argument("--tint", type=parse_tint, default=DEFAULT_TINT,
                        help="target R,G,B colour for the lower-body shade ramp (default: %(default)s)")
    parser.add_argument("--tint-strength", type=float, default=TINT_STRENGTH,
                        help="blend strength at y >= 170 in 0..1 (default: %(default)s)")
    parser.add_argument("--corner-fade-width", type=float, default=CORNER_FADE_WIDTH,
                        help="side fade width in game px for lower corners/arms (default: %(default)s)")
    parser.add_argument("--corner-fade-width-right", type=float,
                        help="the right side's fade width, if it differs from --corner-fade-width")
    parser.add_argument("--no-tint", action="store_true", help="keep the body's RGB colours untinted")
    parser.add_argument("--no-fade", action="store_true", help="keep the bottom as exported (no fade out by y 241)")
    parser.add_argument("--no-corner-fade", action="store_true", help="keep the sides as exported (no fade towards the lower corners)")
    args = parser.parse_args()
    if not args.resource_id.isdigit():
        raise SystemExit(f"The resource id must be digits only, not {args.resource_id!r}.")
    out_dir = INSTALL_DIR if args.install else (args.out or args.png.resolve().parent)
    dds, png, measured = convert(args.png, args.resource_id, out_dir, apply_fade=not args.no_fade,
                                 apply_corner_fade=not args.no_corner_fade, apply_tint=not args.no_tint,
                                 tint=args.tint, tint_strength=args.tint_strength,
                                 corner_fade_width=args.corner_fade_width,
                                 corner_fade_width_right=args.corner_fade_width_right)
    print(f"Wrote {dds} ({dds.stat().st_size} bytes, 220 x 256 DXT5) and its preview {png.name}")
    if measured is None:
        print("WARNING: the portrait has no visible pixels.")
        return
    print("Framing, against EA's promo portraits (middle half, median):")
    off = 0
    for name, value in measured.items():
        low, high, median = EA_RANGES[name]
        if value is None:
            print(f"  {name}: not found")
            continue
        flag = ""
        if value < low - SLACK[name] or value > high + SLACK[name]:
            flag = "  <- far from EA's"
            off += 1
        print(f"  {name}: {value:.0f} (EA {low}-{high}, median {median}){flag}")
    if off:
        print("Check the flagged lines in Photoshop against the template's guides before using it.")
    if args.install:
        print("Installed. Commit the two files, deploy, then fully restart FIFA 21 (it caches heads).")


if __name__ == "__main__":
    main()
