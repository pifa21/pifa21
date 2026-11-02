"""Re-frames existing custom portraits (p<id>.dds/.png in custom-playerheads) like FUT Birthday Reus (p134406078).

Owner, 2026-11-02: every custom card is framed like pifa21's Błaszczykowski fix (45c6f1bf): top of the hair at y 2, head
69 px wide 30 px below it, face centre x 139. Each portrait's own head is measured, the whole picture is scaled and moved
to that framing on the template's 880 x 1024 canvas, and make_promo_portrait.convert() adds EA's bottom and corner fades
and writes the DDS and its preview. Originals are copied to --backup first.

With --faces (face-box.ps1 output for the originals upscaled 4x) a portrait is framed by its face instead, so a hand or
arm raised above the head cannot be mistaken for the crown. The face target is the median face of the head-framed set
(which matches Błaszczykowski's own 59 px face): 58 px wide, top at y 17.5, centre x 139.5.

    py -3.14 reframe_heads.py --backup <folder> [--faces faces.tsv] [--only p123,p456] [--skip p16942210]
"""
import argparse
import shutil
import sys
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import make_promo_portrait as kit  # noqa: E402

TOP, HEAD_WIDTH, CENTRE_X = 2, 69, 139
FACE_WIDTH, FACE_TOP, FACE_CENTRE_X = 58, 17.5, 139.5
SCALE = 4  # the template canvas is four times the game size
MIN_SCALE, MAX_SCALE = 0.5, 1.6


def run_around(row, x):
    """The contiguous visible run of a row that contains (or is nearest to) column x, as (left, right)."""
    xs = np.nonzero(row)[0]
    if xs.size == 0:
        return None
    breaks = np.nonzero(np.diff(xs) > 1)[0]
    starts = np.concatenate(([xs[0]], xs[breaks + 1]))
    ends = np.concatenate((xs[breaks], [xs[-1]]))
    best = min(range(len(starts)), key=lambda i: 0 if starts[i] <= x <= ends[i] else min(abs(starts[i] - x), abs(ends[i] - x)))
    return int(starts[best]), int(ends[best])


def head(alpha):
    """(crown y, centre x, width 30 px below the crown) of the head, ignoring stray hair strands and raised arms."""
    visible = alpha > 0.5
    widths = visible.sum(axis=1)
    rows = np.nonzero(widths >= 15)[0]
    if rows.size == 0:
        return None
    crown = int(rows[0])
    centres = []
    x = float(np.median(np.nonzero(visible[crown])[0]))
    for y in range(crown + 5, min(crown + 45, alpha.shape[0])):
        run = run_around(visible[y], x)
        if run:
            centres.append((run[0] + run[1]) / 2)
            x = centres[-1]
    centre = float(np.median(centres)) if centres else x
    run = run_around(visible[min(crown + 30, alpha.shape[0] - 1)], centre)
    return crown, centre, (run[1] - run[0]) if run else None


def reframe(png, out_dir, scratch, face=None):
    image = Image.open(png).convert("RGBA")
    measured = head(np.asarray(image, dtype=np.float64)[..., 3] / 255)
    if measured is None or not measured[2]:
        return None, "no head found"
    crown, centre, width = measured
    scale = HEAD_WIDTH / width
    note = ""
    if face:
        # The face box (game px): scale the face to the target width and put it where the target face is.
        x, y, w = face
        scale = FACE_WIDTH / w
        centre, crown = x + w / 2 - (FACE_CENTRE_X - CENTRE_X) / scale, y - (FACE_TOP - TOP) / scale
        note = "face"
    if not MIN_SCALE <= scale <= MAX_SCALE:
        note = f"scale {scale:.2f} clamped"
        scale = min(max(scale, MIN_SCALE), MAX_SCALE)
    size = (round(image.width * scale * SCALE), round(image.height * scale * SCALE))
    big = image.resize(size, Image.LANCZOS)
    canvas = Image.new("RGBA", (kit.WIDTH * SCALE, kit.HEIGHT * SCALE), (0, 0, 0, 0))
    # A plain copy onto the empty canvas (no blending), so edge colours and alpha stay exact; offsets may be negative.
    canvas.paste(big, (round((CENTRE_X - centre * scale) * SCALE), round((TOP - crown * scale) * SCALE)))
    staged = scratch / png.name
    canvas.save(staged)
    kit.convert(staged, png.stem[1:], out_dir)
    after = head(np.asarray(Image.open(out_dir / png.name).convert("RGBA"), dtype=np.float64)[..., 3] / 255)
    return (measured, after, scale), note


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--backup", type=Path, required=True, help="folder that receives a copy of every original first")
    parser.add_argument("--only", default="", help="comma-separated p<id> names to re-frame (default: all)")
    parser.add_argument("--skip", default="", help="comma-separated p<id> names to leave alone")
    parser.add_argument("--faces", type=Path, help="face-box.ps1 output for the originals upscaled 4x (<name>.png<TAB>x y w h)")
    args = parser.parse_args()
    faces = {}
    if args.faces:
        for line in args.faces.read_text(encoding="utf-8-sig").splitlines():
            name, _, box = line.partition("	")
            if box.strip():
                x, y, w, _h = (float(v) / 4 for v in box.split())
                faces[Path(name).stem] = (x, y, w)
    only = {n for n in args.only.split(",") if n}
    skip = {n for n in args.skip.split(",") if n}
    args.backup.mkdir(parents=True, exist_ok=True)
    scratch = args.backup / "staged"
    scratch.mkdir(exist_ok=True)
    for png in sorted(kit.INSTALL_DIR.glob("p*.png")):
        if (only and png.stem not in only) or png.stem in skip:
            continue
        for suffix in (".png", ".dds"):
            source = png.with_suffix(suffix)
            if source.exists() and not (args.backup / source.name).exists():
                shutil.copy2(source, args.backup / source.name)
        result, note = reframe(args.backup / png.name, kit.INSTALL_DIR, scratch, faces.get(png.stem))
        if result is None:
            print(f"{png.stem}: skipped ({note})")
            continue
        (b_crown, b_centre, b_width), after, scale = result
        print(f"{png.stem}: crown {b_crown}->{after[0]}, centre {b_centre:.0f}->{after[1]:.0f}, width {b_width}->{after[2]} "
              f"(x{scale:.2f}) {note}")


if __name__ == "__main__":
    main()
