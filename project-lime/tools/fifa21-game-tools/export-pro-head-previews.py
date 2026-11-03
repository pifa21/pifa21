"""Export lossless panel PNG previews of the bundled DDS portraits (requires Pillow).

Run from any directory: python export-pro-head-previews.py [folder]   (default: this project's custom portraits)
This is an offline asset tool; the C# server reads the resulting PNGs directly.
"""
import sys
from pathlib import Path
from PIL import Image


def main():
    folder = Path(sys.argv[1]) if len(sys.argv) > 1 else         Path(__file__).resolve().parents[2] / "source/fifa21-online/runtime-source/ultimateteam21/custom-playerheads"
    for source in sorted(folder.glob("p*.dds")):
        with Image.open(source) as image:
            target = source.with_suffix(".png")
            image.convert("RGBA").save(target)
            print(f"{source.name} -> {target.name} ({image.width}x{image.height})")


if __name__ == "__main__":
    main()
