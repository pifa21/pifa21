// PIFA 21 promo portrait template for Photoshop (File > Scripts > Browse...).
//
// Makes an 880 x 1024 canvas, four times FIFA 21's 220 x 256 promo portrait, with guides where EA puts the player. The
// numbers were measured on 1,284 of EA's own FIFA 21 promo portraits (ultimateteam/panel-assets/dynamic, 2026-10-30), in
// game pixels:
//   - top of the hair at y 2 (middle half of EA's portraits: 1-3): the head touches the top edge;
//   - head centre at x 130 (126-136), right of the middle, so the rating and position on the left stay clear;
//   - head width about 67 px (63-72), measured 30 px below the crown;
//   - the body fades out: across its middle, full opacity to about y 175, half by y 214, almost none from y 241;
//   - in the top 115 rows the subject reaches no further left than x 65 (median), and past x 37 in only 1 portrait in 10.
// The guides and shaded zones are in the "TEMPLATE" group, which PIFA21-Promo-Portrait-Export.jsx hides when it exports.
#target photoshop

(function () {
    var SCALE = 4;
    var W = 220 * SCALE, H = 256 * SCALE;
    var previousUnits = app.preferences.rulerUnits;
    app.preferences.rulerUnits = Units.PIXELS;
    try {
        var doc = app.documents.add(W, H, 72, "PIFA21 promo portrait", NewDocumentMode.RGB, DocumentFill.TRANSPARENT);

        function px(gamePixels) { return gamePixels * SCALE; }
        function guide(direction, gamePixels) { doc.guides.add(direction, new UnitValue(px(gamePixels), "px")); }
        function colour(r, g, b) { var c = new SolidColor(); c.rgb.red = r; c.rgb.green = g; c.rgb.blue = b; return c; }
        function box(left, top, right, bottom) {
            return [[px(left), px(top)], [px(right), px(top)], [px(right), px(bottom)], [px(left), px(bottom)]];
        }
        function zone(group, name, rect, fill, opacity) {
            var layer = group.artLayers.add();
            layer.name = name;
            doc.selection.select(rect);
            doc.selection.fill(fill);
            doc.selection.deselect();
            layer.opacity = opacity;
            return layer;
        }

        guide(Direction.HORIZONTAL, 2);     // top of the hair
        guide(Direction.HORIZONTAL, 241);   // nothing visible below
        guide(Direction.VERTICAL, 130);     // head centre
        guide(Direction.VERTICAL, 96);      // head width, left
        guide(Direction.VERTICAL, 164);     // head width, right
        guide(Direction.VERTICAL, 37);      // keep clear to the left of this
        guide(Direction.VERTICAL, 65);      // shoulders only to the left of this

        // The player goes on its own layer below the template.
        var player = doc.artLayers.add();
        player.name = "Your player (cut out, then line up with the guides)";

        var template = doc.layerSets.add();
        template.name = "TEMPLATE (hidden on export)";
        zone(template, "Almost nothing visible below y 241", box(0, 241, 220, 256), colour(90, 90, 90), 45);
        zone(template, "Fade zone: the converter fades the body out here (half by y 214)", box(0, 175, 220, 241), colour(60, 120, 230), 18);
        zone(template, "Shoulders only (x 37-64, top 115 rows)", box(37, 0, 65, 115), colour(240, 160, 40), 18);
        zone(template, "Keep clear: rating and position", box(0, 0, 37, 115), colour(230, 40, 40), 35);
        // Only the width is measured; the box's bottom at y 90 is a rough chin line.
        var head = template.artLayers.add();
        head.name = "Head: crown at the top, about 67 px wide, centred on x 130";
        doc.selection.select(box(96, 2, 164, 90));
        doc.selection.stroke(colour(40, 200, 90), px(1), StrokeLocation.INSIDE);
        doc.selection.deselect();
        head.opacity = 70;

        // One of EA's portraits nearest the medians, faint, to size your cut-out against.
        var reference = new File(File($.fileName).parent + "/../../ultimateteam/panel-assets/dynamic/p84053744.png");
        if (reference.exists) {
            var source = app.open(reference);
            source.resizeImage(new UnitValue(W, "px"), new UnitValue(H, "px"), 72, ResampleMethod.BICUBIC);
            var copied = source.activeLayer.duplicate(doc, ElementPlacement.PLACEATEND);
            source.close(SaveOptions.DONOTSAVECHANGES);
            app.activeDocument = doc;
            copied.move(template, ElementPlacement.INSIDE);
            copied.name = "EA reference (p84053744): match its head size, then hide it";
            copied.opacity = 30;
        }

        doc.activeLayer = player;
        alert("PIFA 21 promo portrait template ready.\n\n" +
            "1. Place your photo on \"Your player\" and cut it out (Select > Subject, then Select and Mask).\n" +
            "2. Scale it so the head matches the green box: hair touching the top, face centred on the middle guide.\n" +
            "3. Keep the red strip clear; let the body fade out in the blue band.\n" +
            "4. Save the PSD, then run PIFA21-Promo-Portrait-Export.jsx.");
    } finally {
        app.preferences.rulerUnits = previousUnits;
    }
})();
