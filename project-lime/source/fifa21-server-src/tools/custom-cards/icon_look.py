"""The green Icon cards' picture look (AR Icons, owner 2026-10-31), shared by make-design-portraits.py and Anti Revival Tools'
Icon look option: below the chin the kit keeps only its colour, stripes and folds (no crest, sponsor or maker's logo), and the
photo turns FIFA 21's warm, darker Icon monochrome.
"""
import numpy as np
from PIL import Image, ImageFilter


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
