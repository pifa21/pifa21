# Promo card portraits

Makes the player picture for a custom promo card so it sits on the card the way EA's own promo art does. A card's
picture is one texture, `p<resourceId>.dds`: 220 × 256, DXT5 (BC3) with transparency, one mip. The server serves it for
that card from `ultimateteam/runtime-source/ultimateteam21/custom-playerheads/` (see the README there).

The panel's head upload (Cards → card editor) makes a 180 × 180 head and fits whatever you upload into a centred box,
so a face-only crop and a half-body shot come out at different sizes. This kit keeps the framing you set in Photoshop.

## Where EA puts the player

Measured on 1,284 of EA's FIFA 21 promo portraits (`ultimateteam/panel-assets/dynamic`, 2026-10-30), in game pixels:

| | Median | Middle half |
| --- | --- | --- |
| Top of the hair | y 2 (touching the top edge) | 1–3 |
| Head centre | x 130 (right of the middle, 110) | 126–136 |
| Head width, 30 px below the crown | 67 px | 63–72 |
| Lowest visible pixel | y 241 (the body fades out) | 241 |
| Furthest left in the top 115 rows | x 65 | 9 in 10 stay right of x 37 |

The rating and position sit on the left, so the head is right of centre and the top-left corner stays clear.

## Making one

1. **Template.** In Photoshop, File → Scripts → Browse… and run `PIFA21-Promo-Portrait-Template.jsx`. It opens an
   880 × 1024 canvas (four times the game size) with:
   - guides for the crown line, the head centre, the head width and the fade line;
   - shaded zones: a red keep-clear strip for the rating, an orange shoulders-only zone, and a blue fade band;
   - a faint EA portrait to size against (from `panel-assets/dynamic`, if that folder is present).
2. **Cut-out.** Put the photo on "Your player". Select → Subject, then Select and Mask: refine the hair edge and tick
   Decontaminate Colors, so no halo of the old background is left. Use a sharp, well-lit photo at least as big as the
   canvas; FIFA shows the texture magnified, so blur and noise show.
3. **Framing.** Scale and move the cut-out so the head fills the green box (hair touching the top, about 67 px wide in
   game pixels, centred on the middle guide). Keep the red strip clear. Hide the EA reference when you're done.
4. **Look.** For a consistent set, match EA's style: a clean cut-out, slightly lifted contrast, no background and no
   heavy filters. A Camera Raw preset or an action you reuse for every card keeps them alike. The converter adds the
   fades (see below), so you can leave the body running off the bottom and sides of the canvas. A limb that ends
   inside the canvas, cut off where the original photo stopped, still needs a soft brush on its end, or scale the
   player so it runs off the edge. Erase any leftover strip of the old background too; the fade softens it but does not
   remove it.
5. **Export.** Save the PSD, then run `PIFA21-Promo-Portrait-Export.jsx`. It hides the template layers and saves a
   transparent PNG beside the PSD; your PSD is unchanged.
6. **Convert.** Drag the PNG onto `Drag-PNG-Here.bat` and type the card's resource id. It writes `p<id>.dds` and a
   preview `p<id>.png` into `custom-playerheads`, and prints the framing against EA's numbers. Open the preview: it is
   decoded back from the DDS, so it shows the compression FIFA will show. Or run it by hand:

   ```
   py -3.13 -s tools/promo-portrait/make_promo_portrait.py portrait.png 50527512 --install
   ```

   Without `--install` the files go beside the PNG (or into `--out`).

   The converter adds three fades, all measured on EA's portraits:
   - **Body shade:** from y 130 to 170 the body's RGB colours blend 70% towards a dark tone (`24, 28, 32` by default, or
     `--tint R,G,B` and `--tint-strength S`) and hold below that, matching EA's median body brightness curve (down to
     about a third by y 170, before the alpha fade starts). That way a bright kit or white sponsor logo melts into the
     card instead of staying bright under the stats. `--no-tint` keeps the colours as exported.
   - **Bottom:** the body fades out from y 175 to 248 along EA's own curve. Across the body's middle EA's art is still
     0.96 opaque at y 174, half at y 214 and 0.07 at y 238, so on a card the name sits over an already faded body.
     `--no-fade` keeps the bottom as exported.
   - **Lower corners:** below row 100 the body fades out towards the left and right edges, over a width that grows to
     28 px by row 150. When a scaled cut-out's arm ends inside the canvas, `--corner-fade-width W` widens it and also
     softens the body's cut-out edges; `--corner-fade-width-right W` sets the right side on its own. EA's art is only 4–6%
     opaque at the very edge in the shoulder rows, and nothing of it reaches the sides above row 100, so the head is never
     touched. `--no-corner-fade` keeps the sides as exported.
7. **Ship.** Commit the two files, push to `main` (which deploys), then fully restart FIFA 21: the client caches heads.
   The server log shows `Serving custom player head resource=<id> file=p<id>.dds` when FIFA asks for it.

Needs Pillow and NumPy (`py -m pip install pillow numpy`). These are offline asset tools, not server dependencies.

## Checking the tool

```
cd tools/promo-portrait
py -3.13 -s test_make_promo_portrait.py
```

It checks the DDS header against the bundled portraits byte for byte, that the bottom fade follows EA's curve, that edges keep
their colour, and that EA's own reference portrait measures as EA-like.

Not yet checked in FIFA: that a 220 × 256 portrait made this way sits right on every custom promo design. The bundled
Pro cards use this size and framing, as do EA's promo cards; the first card made with the kit is the real test.
