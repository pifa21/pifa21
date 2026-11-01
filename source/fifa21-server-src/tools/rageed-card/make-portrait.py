"""Builds the RAGEED Icon card portrait, custom-playerheads/p251679041.dds, from the owner's photo.

Inputs (source/): rageed-original.webp, the photo the owner supplied (1500x2000, unchanged), and
rageed-cutout.png, the same photo with its background removed (rembg 2.x, model u2net_human_seg).

Composition (owner's request: the ball and as much of the player as the photo holds): the whole photo, scaled
to the 256 px height of FIFA's dynamic head and placed against the right edge, so the face sits right of centre
at the custom heads' size (custom-playerheads/README.txt: about 70 px wide, eye line near y 60) and the ball,
held in the hand, sits lower left. The shirt fades out at the bottom (transparent by y 252). The cut-out's
background residue (alpha below 60) becomes fully transparent; its soft edge is kept.

Output: the 220x256 DXT5 DDS FIFA 21 downloads as /fut/playerheads/g4/single/p251679041.dds (header taken
from an existing head), its exact RGBA decode as the panel PNG, a 3x preview for review, and a review sheet.

Offline asset tool (Pillow + NumPy), not a server dependency:
    python tools/rageed-card/make-portrait.py
"""
from pathlib import Path

import numpy as np
from PIL import Image, ImageEnhance, ImageFilter

import bcn

HERE = Path(__file__).resolve().parent
HEADS = HERE.parents[2] / "fifa21-online/runtime-source/ultimateteam21/custom-playerheads"
RESOURCE_ID = 251679041          # 15 x 2^24 + 20801: FIFA needs a roster player id for the name and portrait (migration 187)
WIDTH, HEIGHT = 220, 256
TEMPLATE = HEADS / "p167983460.dds"   # an existing 220x256 DXT5 head: its 128-byte header is reused

SCALE = HEIGHT / 2000            # the photo's full height fills the head's height
LEFT = WIDTH - 1500 * SCALE      # right-aligned
ALPHA_FLOOR = 60                 # background residue from the cut-out
BOTTOM_FADE = (200, 252)         # card y: opaque above, transparent below
TOP_FADE = (0, 10)               # card y: the photo's own top edge (it clips the hair) dissolves instead of showing a line
# Icon grade (FIFA 21 Icon art: warm, softly desaturated, lifted highlights, a golden rim of light around the figure).
SATURATION = 0.72
WARM = (1.07, 1.0, 0.86)          # per-channel gain towards the Icon card's gold
RIM_COLOUR, RIM_STRENGTH = (246, 214, 140), 0.28
FENCE = (130, 1040)              # source: the fence behind the hand (left of x, below y) is removed


def smoothstep(edge0, edge1, x):
    t = np.clip((x - edge0) / (edge1 - edge0), 0, 1)
    return t * t * (3 - 2 * t)


def icon_grade(image):
    """The Icon look: brighter night photo, softly desaturated and warmed towards gold, highlights lifted, and a golden
    rim of light just outside the figure's edge (blurred alpha, behind the figure)."""
    alpha = image.getchannel("A")
    rgb = ImageEnhance.Contrast(ImageEnhance.Brightness(image.convert("RGB")).enhance(1.16)).enhance(1.06)
    rgb = ImageEnhance.Color(rgb).enhance(SATURATION)
    px = np.asarray(rgb).astype(float) / 255
    px = (px * np.array(WARM)).clip(0, 1)
    px = 1 - (1 - px) ** 1.12                              # lift highlights and mid-tones gently
    graded = Image.fromarray((px.clip(0, 1) * 255).astype(np.uint8), "RGB")
    figure = Image.merge("RGBA", (*graded.split(), alpha))
    # Rim light: a soft gold halo from the blurred silhouette, kept outside the figure.
    halo_alpha = np.asarray(alpha.filter(ImageFilter.GaussianBlur(radius=max(4, image.width // 120)))).astype(float)
    halo_alpha = (halo_alpha * RIM_STRENGTH).clip(0, 255).astype(np.uint8)
    halo = Image.new("RGBA", image.size, RIM_COLOUR + (0,))
    halo.putalpha(Image.fromarray(halo_alpha))
    halo.alpha_composite(figure)
    return halo


def build(k=1):
    """The portrait at k times the in-game size (k=1: the DDS; k=3: the review preview)."""
    cut = Image.open(HERE / "source/rageed-cutout.png").convert("RGBA")
    rgba = np.asarray(cut).astype(float)
    alpha = rgba[:, :, 3]
    alpha = np.clip((alpha - ALPHA_FLOOR) / (235 - ALPHA_FLOOR), 0, 1) * 255
    ys, xs = np.mgrid[0:cut.height, 0:cut.width]
    alpha *= 1 - (1 - smoothstep(FENCE[0] - 50, FENCE[0], xs)) * smoothstep(FENCE[1], FENCE[1] + 60, ys)
    rgba[:, :, 3] = alpha
    faded = Image.fromarray(rgba.clip(0, 255).astype(np.uint8), "RGBA")
    faded = icon_grade(faded)

    scaled = faded.resize((round(cut.width * SCALE * k), HEIGHT * k), Image.LANCZOS)
    canvas = Image.new("RGBA", (WIDTH * k, HEIGHT * k), (0, 0, 0, 0))
    canvas.alpha_composite(scaled, (round(LEFT * k), 0))

    pixels = np.asarray(canvas).astype(float)
    rows = np.arange(HEIGHT * k)[:, None] / k
    pixels[:, :, 3] *= 1 - smoothstep(BOTTOM_FADE[0], BOTTOM_FADE[1], rows)
    pixels[:, :, 3] *= smoothstep(TOP_FADE[0], TOP_FADE[1], rows)
    cols = np.arange(WIDTH * k)[None, :] / k
    pixels[:, :, 3] *= smoothstep(LEFT, LEFT + 10, cols)    # the photo's own left edge dissolves too
    pixels[pixels[:, :, 3] < 2] = 0          # fully transparent texels carry no colour
    return Image.fromarray(pixels.clip(0, 255).astype(np.uint8), "RGBA")


def main():
    portrait = build()
    header = TEMPLATE.read_bytes()[:128]
    assert header[:4] == b"DDS " and header[84:88] == b"DXT5", "template is not a DXT5 DDS"
    data = bcn.encode(portrait, b"DXT5")
    assert len(data) == (WIDTH // 4) * (HEIGHT // 4) * 16
    dds = HEADS / f"p{RESOURCE_ID}.dds"
    dds.write_bytes(header + data)
    with Image.open(dds) as decoded:                # what FIFA and the panel will actually show
        decoded = decoded.convert("RGBA")
        decoded.save(dds.with_suffix(".png"))
    build(3).save(HERE / "review-portrait-3x.png")
    sheet = Image.new("RGBA", (WIDTH * 3 + 40, HEIGHT + 20), (40, 40, 40, 255))
    for i, background in enumerate([(236, 222, 176, 255), (255, 255, 255, 255), (20, 20, 20, 255)]):
        tile = Image.new("RGBA", (WIDTH, HEIGHT), background)
        tile.alpha_composite(decoded)
        sheet.paste(tile, (10 + i * (WIDTH + 10), 10))
    sheet.save(HERE / "review-portrait.png")
    print(f"{dds.name}: {dds.stat().st_size} bytes, {decoded.width}x{decoded.height}; preview {dds.with_suffix('.png').name}")


if __name__ == "__main__":
    main()
