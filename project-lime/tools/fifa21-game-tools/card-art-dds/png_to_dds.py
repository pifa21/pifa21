"""PNG -> FIFA 21 DDS, as PNG-to-FIFA21-DDS-PromoFit-v4.ps1 does, without texconv (Anti Revival Tools, 2026-11-03).

The visible subject is fitted into the promo-safe box of a 180 x 180 canvas (the same defaults as the v4 script), then
encoded BC3 / DXT5 with one mip level by the project's own encoder (fifa21-currency-art/bcn.py, also used for every
custom portrait). --size 220x256 writes the current custom portrait shape instead (make_promo_portrait's framing is
done by the Cards page; this just fits and encodes).
    py -3.14 png_to_dds.py <in.png> [--id 50527512] [--out DIR] [--scale 100] [--x 2] [--y -10] [--size 180x180]
Writes p<id>.dds (or <name>.dds) and <name>-preview.png (the DDS decoded again); prints one JSON line.
"""
import argparse
import json
import struct
import sys
from pathlib import Path

from PIL import Image

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "fifa21-currency-art"))
import bcn  # noqa: E402

# The v4 script's promo-safe box (180 x 180 canvas): width, height, centre x, bottom y.
FIT_W, FIT_H, FIT_CX, FIT_BOTTOM = 162, 170, 88, 175


def dds_header(width, height):
    """A DXT5 DDS header with one mip level (texconv -f BC3_UNORM -m 1)."""
    header = bytearray(128)
    struct.pack_into("<4sIIIIIII", header, 0, b"DDS ", 124, 0x81007, height, width, max(1, (width + 3) // 4) * max(1, (height + 3) // 4) * 16, 0, 1)
    struct.pack_into("<II4s", header, 76, 32, 0x4, b"DXT5")
    struct.pack_into("<I", header, 108, 0x1000)
    return bytes(header)


def fit(image, size, scale_percent, dx, dy):
    """The visible subject (alpha > 4) fitted into the promo-safe box, aspect kept, bottom-aligned."""
    width, height = size
    k = width / 180, height / 180
    box_w, box_h, box_cx, box_bottom = FIT_W * k[0], FIT_H * k[1], FIT_CX * k[0], FIT_BOTTOM * k[1]
    visible = image.getchannel("A").point(lambda a: 255 if a > 4 else 0).getbbox() or (0, 0, image.width, image.height)
    subject = image.crop(visible)
    scale = min(box_w / subject.width, box_h / subject.height) * scale_percent / 100
    w, h = max(1, round(subject.width * scale)), max(1, round(subject.height * scale))
    left = round(round(box_cx - box_w / 2) + (box_w - w) / 2) + round(dx * k[0])
    top = int(box_bottom - h) + round(dy * k[1])
    canvas = Image.new("RGBA", size, (0, 0, 0, 0))
    resized = subject.resize((w, h), Image.BICUBIC)
    canvas.paste(resized, (left, top), resized)   # an empty canvas: paste = composite, and offsets may go past its edge
    return canvas


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("png", type=Path)
    parser.add_argument("--id", default="", help="custom card resource id: the file is p<id>.dds")
    parser.add_argument("--out", type=Path, help="output folder (default: beside the PNG)")
    parser.add_argument("--scale", type=int, default=100, help="50-130 (v4 ScalePercent)")
    parser.add_argument("--x", type=int, default=2, help="-90..90 (v4 XOffset)")
    parser.add_argument("--y", type=int, default=-10, help="-90..90 (v4 YOffset)")
    parser.add_argument("--size", default="180x180", help="180x180 (v4) or 220x256 (current custom portraits)")
    args = parser.parse_args()
    if args.id and not args.id.isdigit():
        raise SystemExit("The resource id must contain numbers only.")
    if not 50 <= args.scale <= 130 or not -90 <= args.x <= 90 or not -90 <= args.y <= 90:
        raise SystemExit("Scale is 50-130, offsets -90..90.")
    size = tuple(int(v) for v in args.size.lower().split("x"))
    image = Image.open(args.png).convert("RGBA")
    canvas = fit(image, size, args.scale, args.x, args.y)
    out = args.out or args.png.parent
    out.mkdir(parents=True, exist_ok=True)
    base = f"p{args.id}" if args.id else args.png.stem
    dds = out / f"{base}.dds"
    dds.write_bytes(dds_header(*size) + bcn.encode(canvas, b"DXT5"))
    preview = out / f"{base}-preview.png"
    with Image.open(dds) as decoded:   # Pillow's own DXT5 decoder: what FIFA gets
        decoded.convert("RGBA").save(preview)
    print(json.dumps({"dds": str(dds), "preview": str(preview), "size": list(size)}))


if __name__ == "__main__":
    main()
