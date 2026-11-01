"""SBC tile art for the Anti Revival custom card SBCs: each SBC (AR_CUSTOM_<resource id>) shows the owner's image of
its card. Writes runtime-source/ultimateteam21/sbc-art/AR_CUSTOM_<id>.png, 512x512 with transparency like the other
tiles (SbcService.SetImage serves the file named after the set key). An image saved on white gets its white surround
cleared. Pillow only:  python tools/custom-cards/make-sbc-art.py
"""
import json
from pathlib import Path

from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
SRC = HERE.parents[1]
DATA = SRC.parent / "fifa21-online" / "runtime-source" / "ultimateteam21"
ART = DATA / "sbc-art"
IMAGES = Path(r"D:\cards")
SIZE, MARGIN = 512, 16


def card_image(path):
    image = Image.open(path).convert("RGBA")
    corner = image.getpixel((2, 2))
    if corner[3] > 200 and min(corner[:3]) > 235:            # saved on white: clear the white around the card
        ImageDraw.floodfill(image, (2, 2), (255, 255, 255, 0), thresh=18)
        ImageDraw.floodfill(image, (image.width - 3, image.height - 3), (255, 255, 255, 0), thresh=18)
    box = image.getchannel("A").point(lambda a: 255 if a > 8 else 0).getbbox()
    return image.crop(box) if box else image


def main():
    customs = json.load(open(DATA / "custom-players.json", encoding="utf-8"))
    sbc = set(json.load(open(DATA / "rules" / "cards.json", encoding="utf-8"))["customCards"]["sbc"])
    designs = HERE / "designs" / "cards"   # the design SBC cards (make-designs.py --tiles writes them)
    sbc |= {int(f.stem.rsplit("_", 1)[1]) for f in designs.glob("AR_CUSTOM_*.png")}
    for rid, card in customs.items():
        if int(rid) not in sbc:
            continue
        source = designs / f"AR_CUSTOM_{rid}.png"
        image = card_image(source if source.exists() else IMAGES / card["customCardImage"])
        scale = min((SIZE - 2 * MARGIN) / image.width, (SIZE - 2 * MARGIN) / image.height)
        image = image.resize((round(image.width * scale), round(image.height * scale)), Image.LANCZOS)
        tile = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
        tile.alpha_composite(image, ((SIZE - image.width) // 2, (SIZE - image.height) // 2))
        tile.save(ART / f"AR_CUSTOM_{rid}.png", optimize=True)
        print(f"AR_CUSTOM_{rid}.png  {card.get('customCardImage') or source.name}")


if __name__ == "__main__":
    main()
