"""Anti Revival Tools backend (owner, 2026-11-02): the app (AntiRevival.Tools.exe) keeps this process running and asks it
for suggestions, stats, cut-outs and card previews, one JSON request per line on stdin, one JSON reply per line on stdout:
    {"id": 7, "cmd": "render", ...}  ->  {"id": 7, "ok": true, ...}   or   {"id": 7, "ok": false, "error": "..."}
Requests run on their own threads (a cut-out takes seconds; a preview must not wait for it); rendering is serialised.
Run with Python 3.14 (Pillow, NumPy). Long jobs (add, test, deploy) are pipelines.py, started by the app on its own.
"""
import json
import sys
import tempfile
import threading
import time
import traceback
import uuid
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8")
sys.stdin.reconfigure(encoding="utf-8")
import cardkit  # noqa: E402

OUT_LOCK, RENDER_LOCK = threading.Lock(), threading.Lock()
WORK = Path(tempfile.mkdtemp(prefix="ar-tools-"))
KIT = None


def reply(message):
    with OUT_LOCK:
        sys.stdout.write(json.dumps(message, ensure_ascii=False) + "\n")
        sys.stdout.flush()


def new_file(suffix=".png"):
    return WORK / f"{uuid.uuid4().hex}{suffix}"


def handle(req):
    cmd = req["cmd"]
    if cmd == "init":
        designs = [{"flag": flag, "name": name, "group": group, "thumb": str(KIT.design_thumb(flag))}
                   for flag, (name, _, group) in KIT.designs.items()]
        models = [{"id": m, "label": label, "note": note, "available": cardkit.model_available(m) and cardkit.VENV.exists()}
                  for m, label, note in cardkit.MODELS]
        return {"designs": designs, "positions": cardkit.POSITIONS, "models": models, "root": str(cardkit.ROOT)}
    if cmd == "players":
        return {"items": KIT.player_matches(req.get("q", ""))}
    if cmd == "clubs":
        return {"items": KIT.club_matches(req.get("q", ""))}
    if cmd == "player":
        rid = str(req["rid"])
        p = KIT.players[rid]
        club = KIT.club_by_team.get(p.get("teamid"))
        return {"rid": rid, "name": KIT.label(rid), "rating": p.get("rating"), "position": p.get("preferredPosition", "ST"),
                "nation": p.get("nationName", ""), "club": {"name": club[0], "team": club[1], "league": club[2]} if club else None}
    if cmd == "stats":
        return KIT.stats(req)
    if cmd == "cutout":
        started = time.time()
        cut = new_file()
        cardkit.cut_out(req["path"], req.get("model", "birefnet-portrait"), cut)
        place, face = cardkit.auto_place(cut)
        return {"cut": str(cut), "place": place, "face": face, "seconds": round(time.time() - started, 1)}
    if cmd == "render":
        flag = int(req["flag"])
        _, design, _ = KIT.designs[flag]
        keeper = req.get("position") == "GK"
        attrs = req.get("attrs") or {}
        faces = KIT.faces(attrs, keeper) if attrs else [0] * 6
        with RENDER_LOCK:
            head = None
            if req.get("cut"):
                head_image, _ = cardkit.portrait(req["cut"], req["place"], req.get("fade", True))
                head = new_file()
                head_image.save(head)
            card = KIT.render(KIT.entry(req, faces), design, head)
            scale = KIT.head_scale(design, card.width)   # before the transparent margin is cut off
            box = card.getchannel("A").getbbox()
            card = card.crop(box) if box else card
            out = Path(req["out"]) if req.get("out") else new_file()
            card.save(out)
            if head:
                head.unlink(missing_ok=True)
            return {"card": str(out), "width": card.width, "height": card.height, "headScale": scale}
    if cmd == "cards":
        return {"cards": cardkit.custom_cards(KIT)}
    if cmd == "iconlook":
        out = new_file()
        logos = cardkit.icon_look(req["cut"], out)
        return {"cut": str(out), "logos": logos}
    if cmd == "cardinfo":
        return cardkit.card_info(KIT, req["card"])
    if cmd == "cardthumb":
        with RENDER_LOCK:
            return {"thumb": str(cardkit.card_thumb(KIT, req["card"]))}
    if cmd == "designbox":
        from PIL import Image
        image = Image.open(req["image"]).convert("RGBA")
        w, h = image.size
        box = image.getchannel("A").point(lambda a: 255 if a > 128 else 0).getbbox()
        frame = list(box) if box and box != (0, 0, w, h) else [round(w * 0.08), round(h * 0.03), round(w * 0.92), round(h * 0.97)]
        return {"frame": frame, "width": w, "height": h}
    if cmd == "designpreview":
        return design_preview(req)
    raise ValueError(f"unknown command {cmd}")


def design_preview(req):
    """The new design with the Błaszczykowski card on it, as it will look in the game."""
    from PIL import Image
    import add_design
    image = Image.open(req["image"]).convert("RGBA")
    x0, x1 = sorted(req["frame"][0::2])
    y0, y1 = sorted(req["frame"][1::2])
    border, text = add_design.auto_colours(image, (x0, y0, x1, y1))
    text = {"white": 0xFFFFFF, "dark": 0x2B2B2B, "gold": 0xF5DFA0}.get(req.get("text", "auto"), text)
    w, h, i = x1 - x0, y1 - y0, add_design.ART_INSETS
    art = (round(x0 + w * i[0]), round(y0 + h * i[1]), round(x1 - w * i[2]), round(y1 - h * i[3]))
    # make-designs.py reads a design's picture and outline from its designs folder: temporary files there.
    key = f"preview-{uuid.uuid4().hex}"
    source, frame_file = cardkit.DESIGN_TOOLS / "designs" / f"{key}.png", cardkit.DESIGN_TOOLS / "designs" / f"frame_{key}.png"
    image.save(source)
    add_design.outline(image, (x0, y0, x1, y1)).save(frame_file)
    design = {"rarity": 199, "name": "preview", "guid": key, "image": source.name, "art": art,
              "frame": (x0, y0, x1, y1), "border": border, "text": text}
    entry = {"rating": 93, "preferredPosition": "RM", "nationName": "Poland", "nation": 37, "teamid": 22,
             "face": [90, 88, 91, 94, 76, 84], "commonName": "Błaszczykowski", "customCard": "93 x AR"}
    head = cardkit.DATA / "custom-playerheads" / "p16942210.png"
    try:
        with RENDER_LOCK:
            card = KIT.render(entry, design, head if head.exists() else None)
    finally:
        source.unlink(missing_ok=True)
        frame_file.unlink(missing_ok=True)
    box = card.getchannel("A").getbbox()
    card = card.crop(box) if box else card
    out = new_file()
    card.save(out)
    return {"card": str(out), "frame": [x0, y0, x1, y1], "border": list(border), "text": f"{text:06X}"}


def serve(req):
    try:
        result = handle(req)
        reply({"id": req.get("id"), "ok": True, **result})
    except Exception as error:   # noqa: BLE001  (every failure goes back to the app as a message)
        reply({"id": req.get("id"), "ok": False, "error": f"{type(error).__name__}: {error}",
               "trace": traceback.format_exc()[-1500:]})


def main():
    global KIT
    KIT = cardkit.Kit()
    reply({"id": 0, "ok": True, "ready": True})
    for line in sys.stdin:
        if line.strip():
            req = json.loads(line)
            if req.get("cmd") == "quit":
                break
            threading.Thread(target=serve, args=(req,), daemon=True).start()


if __name__ == "__main__":
    main()
