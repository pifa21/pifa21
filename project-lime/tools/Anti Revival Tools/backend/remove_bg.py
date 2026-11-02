"""Cuts the player out of a photo with one rembg model (birefnet-portrait made the custom portraits).

Runs in _build-tools/portrait-venv (rembg, onnxruntime); Anti Revival Tools calls it once per model it compares:
    <venv>/python remove_bg.py <photo> <out.png> [model]
A picture that already has a transparent background is kept as it is.
"""
import sys

from PIL import Image

source, target = sys.argv[1], sys.argv[2]
model = sys.argv[3] if len(sys.argv) > 3 else "birefnet-portrait"
image = Image.open(source)
if image.mode in ("RGBA", "LA", "P") and image.convert("RGBA").getchannel("A").getextrema()[0] < 250:
    image.convert("RGBA").save(target)       # already a cut-out
    sys.exit(0)
image = image.convert("RGB")
if max(image.size) > 1600:                   # the models work at about 1024 px; smaller is much faster on a CPU
    image.thumbnail((1600, 1600), Image.LANCZOS)
from rembg import new_session, remove        # noqa: E402  (slow import; only when needed)
cut = remove(image, session=new_session(model))
box = cut.getchannel("A").point(lambda a: 255 if a > 24 else 0).getbbox()
(cut.crop(box) if box else cut).save(target)
