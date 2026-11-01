"""Checks the promo portrait converter: the DDS header matches the bundled 220 x 256 portraits byte for byte, Pillow decodes the
result, the bottom fade follows EA's curve, edge colours survive, and EA's own portrait reads as EA-like. Run: python test_make_promo_portrait.py
"""
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

import make_promo_portrait as mpp

HEADS = mpp.INSTALL_DIR
EA_REFERENCE = mpp.ROOT / "ultimateteam" / "panel-assets" / "dynamic" / "p84053744.png"


def synthetic():
    """A red 'player' at the template's size: head at the top right of centre, body below, transparent elsewhere."""
    image = Image.new("RGBA", (880, 1024), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)
    draw.ellipse((386, 8, 654, 330), fill=(200, 30, 30, 255))      # head: x 96-164, from y 2 in game pixels
    draw.rectangle((200, 330, 840, 1024), fill=(200, 30, 30, 255))  # body to the bottom, which the fade must clear
    return image


def main():
    with tempfile.TemporaryDirectory() as folder:
        folder = Path(folder)
        source = folder / "synthetic.png"
        synthetic().save(source)
        dds, png, measured = mpp.convert(source, "999000001", folder)

        data = dds.read_bytes()
        # The header of EA's own portrait (p167984358, Bruno's TOTY art). The other bundled ones were written by ImageMagick
        # (mip count 1, caps 0x1000, its name in the reserved words) and differ only there.
        ea_header = (HEADS / "p167984358.dds").read_bytes()[:128]
        assert data[:128] == ea_header, "DDS header differs from EA's own 220 x 256 portrait"
        # 128-byte header and 55 x 64 blocks of 16 bytes, like the five ImageMagick ones (EA's file adds 8 zero bytes).
        assert len(data) == 128 + 56320
        assert all(reference.stat().st_size in (len(data), len(data) + 8) for reference in HEADS.glob("p*.dds"))

        decoded = np.asarray(Image.open(png))
        assert decoded.shape == (256, 220, 4)
        # The bottom fade follows EA's curve across the body: about half opacity at y 214, almost nothing from y 241.
        assert 90 <= decoded[214, 130, 3] <= 150, decoded[214, 130, 3]
        assert decoded[241:, :, 3].max() < 16 and decoded[248:, :, 3].max() == 0, "the body still shows at the bottom"
        assert decoded[100, 130, 3] == 255 and decoded[100, 130, 0] > 180, "the head lost its colour"
        # Edge texels keep the subject's colour, not black, so no dark fringe.
        edge = decoded[(decoded[..., 3] > 0) & (decoded[..., 3] < 200)]
        assert edge.size and edge[:, 0].mean() > 150, "edges darkened"
        assert measured["top of the hair, y"] <= 3 and 125 <= measured["head centre, x"] <= 135, measured

        # Corner fade: a body that runs off both sides fades out at the edges below row 100, and only there.
        wide = Image.new("RGBA", (880, 1024), (0, 0, 0, 0))
        ImageDraw.Draw(wide).rectangle((0, 0, 879, 1023), fill=(30, 160, 60, 255))
        wide_source = folder / "wide.png"
        wide.save(wide_source)
        _, faded_png, _ = mpp.convert(wide_source, "999000005", folder)
        faded = np.asarray(Image.open(faded_png))[..., 3]
        assert faded[60, 0] == 255, "the corner fade touched the rows above 100"
        assert faded[160, 0] < 16 and faded[160, 219] < 16, "the lower edges did not fade out"
        assert faded[160, 40] == 255 and faded[160, 110] == 255, "the fade reached further in than 28 px"
        # Row 125 is halfway, so its fade is 14 px wide.
        assert faded[125, 0] < faded[125, 8] < 255 and faded[125, 20] == 255, "no gradual fade between rows 100 and 150"
        _, kept_png, _ = mpp.convert(wide_source, "999000006", folder, apply_corner_fade=False)
        assert np.asarray(Image.open(kept_png))[160, 0, 3] == 255, "--no-corner-fade still faded the sides"

        if EA_REFERENCE.exists():
            # EA's own art (485 x 567, the same shape) must read as EA-like.
            _, _, ea = mpp.convert(EA_REFERENCE, "999000002", folder)
            low, high = mpp.EA_RANGES["head centre, x"][:2]
            assert low - 8 <= ea["head centre, x"] <= high + 8, ea
            print("EA reference framing:", {k: round(v) for k, v in ea.items()})
    print("OK: header matches the bundled portraits, the fades follow EA's, edges keep their colour, framing measured")


if __name__ == "__main__":
    main()
