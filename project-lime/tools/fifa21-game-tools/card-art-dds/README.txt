FIFA 21 PNG -> DDS converter (card art / custom portraits)

In Anti Revival Tools: FIFA 21 > Game tools > Card art (PNG to DDS). Choose a transparent PNG, the custom card resource id,
then Scale / X / Y; the preview shows the DDS as FIFA decodes it.

png_to_dds.py (used by the app) does what PNG-to-FIFA21-DDS-PromoFit-v4.ps1 does - the visible subject fitted into the
promo-safe box of a 180x180 canvas, BC3/DXT5, one mip level - with the project's own encoder (fifa21-currency-art/bcn.py),
so texconv.exe is not needed. --size 220x256 writes the shape of today's custom portraits.
    py -3.14 png_to_dds.py <in.png> --id 50527512 [--scale 100 --x 2 --y -10] [--size 180x180|220x256] [--out DIR]

The original drag-and-drop scripts (PNG-to-FIFA21-DDS-PromoFit-v4.ps1, Drag-PNG-Here-PromoFit-v4.bat) are kept; they need
texconv.exe from Microsoft's DirectXTex beside them or on PATH.

Custom card portraits live in source/fifa21-online/runtime-source/ultimateteam21/custom-playerheads/ (p<id>.dds + .png);
to change an existing card's picture use Custom Cards > Edit image (it uploads to the server).
