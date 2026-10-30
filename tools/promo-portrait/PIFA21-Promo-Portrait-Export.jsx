// Exports the open PIFA 21 promo portrait (made with PIFA21-Promo-Portrait-Template.jsx) as a transparent PNG for
// make_promo_portrait.py. It hides the "TEMPLATE" group and any layer whose name starts with "EA reference", saves a PNG copy
// beside the document (or where you choose), then puts every layer back as it was. The PSD itself is not changed.
#target photoshop

(function () {
    if (app.documents.length === 0) {
        alert("Open your promo portrait document first.");
        return;
    }
    var doc = app.activeDocument;
    var ratio = doc.width.as("px") / doc.height.as("px");
    if (Math.abs(ratio - 220 / 256) > 0.01) {
        alert("This document is " + doc.width.as("px") + " x " + doc.height.as("px") + ". A promo portrait must have the shape " +
            "of 220 x 256 (the template's 880 x 1024). Make it with PIFA21-Promo-Portrait-Template.jsx.");
        return;
    }

    var hidden = [];
    function hide(layer) {
        if (layer.visible) { layer.visible = false; hidden.push(layer); }
    }
    for (var i = 0; i < doc.layerSets.length; i++) {
        if (doc.layerSets[i].name.indexOf("TEMPLATE") === 0) hide(doc.layerSets[i]);
    }
    for (var j = 0; j < doc.artLayers.length; j++) {
        if (doc.artLayers[j].name.indexOf("EA reference") === 0) hide(doc.artLayers[j]);
    }

    try {
        var base = doc.name.replace(/\.[^.]+$/, "");
        var folder;
        try { folder = doc.path; } catch (unsaved) { folder = Folder.desktop; }
        var target = new File(folder + "/" + base + "-export.png").saveDlg("Save the promo portrait PNG", "PNG:*.png");
        if (!target) return;
        var options = new PNGSaveOptions();
        options.compression = 6;
        options.interlaced = false;
        doc.saveAs(target, options, true, Extension.LOWERCASE);
        alert("Saved " + target.fsName + "\n\nDrag it onto Drag-PNG-Here.bat (tools\\promo-portrait) to make the game texture.");
    } finally {
        for (var k = 0; k < hidden.length; k++) hidden[k].visible = true;
    }
})();
