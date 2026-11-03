"""The card logic of Anti Revival Tools (owner, 2026-11-02), shared by backend.py (the app's live previews) and
pipelines.py (add, test, deploy): players and clubs, designs, the portrait framing every custom card uses, stats and the
card exactly as FIFA 21 draws it (make-designs.py render()).
"""
import difflib
import hashlib
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unicodedata
from pathlib import Path

import numpy as np
from PIL import Image

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("ANTIREVIVAL_PROJECT", HERE.parents[2]))
SOURCE = ROOT / "source"
SERVER = SOURCE / "fifa21-server-src"
DATA = SOURCE / "fifa21-online" / "runtime-source" / "ultimateteam21"
CUSTOM_CARDS = SERVER / "database-setup" / "custom-cards"
DESIGN_TOOLS = SERVER / "tools" / "custom-cards"
PORTRAIT_KIT = SERVER / "tools" / "promo-portrait"
PANEL_ASSETS = [ROOT.parent / "pifa21" / "ultimateteam" / "panel-assets"]   # club badges and nation flags (pifa21)
EA_DESIGNS = [p / "cards" / "hd" for p in PANEL_ASSETS]
VENV = ROOT / "_build-tools" / "portrait-venv" / "Scripts" / "python.exe"
FACE_BOX = DESIGN_TOOLS / "face-box.ps1"
CACHE = Path(os.environ.get("LOCALAPPDATA", tempfile.gettempdir())) / "AntiRevival" / "tools-cache"
sys.path[:0] = [str(CUSTOM_CARDS), str(PORTRAIT_KIT), str(DESIGN_TOOLS)]
import make_promo_portrait as kit  # noqa: E402

CANVAS_W, CANVAS_H = 880, 1024                            # the promo-portrait template: four times FIFA's 220 x 256
FACE_W, FACE_TOP = 58 * 4, 17.5 * 4                       # every custom card's face size and line (reframe_heads.py)
HAIR_TOP, HEAD_CX = 8, 600                                 # the Błaszczykowski card: hair 8 px from the top, head at x 600
POSITIONS = ["GK", "RB", "RWB", "CB", "LB", "LWB", "CDM", "CM", "CAM", "RM", "LM", "RW", "LW", "CF", "RF", "LF", "ST"]
GROUPS = ["Pace", "Shooting", "Passing", "Dribbling", "Defending", "Physical"]
GK_GROUPS = ["Diving", "Handling", "Kicking", "Reflexes", "Speed", "Positioning"]
# Background removal models (rembg, in _build-tools/portrait-venv); the first is the one the custom portraits were made with.
MODELS = [("birefnet-portrait", "BiRefNet Portrait", "Best hair and edges; slowest"),
          ("isnet-general-use", "ISNet", "Sharp outline, keeps shirts well"),
          ("u2net_human_seg", "U²-Net Human", "Fast; softer edges")]
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def plain(text):
    """Lower case without accents, so "Blaszczykowski" finds "Błaszczykowski"."""
    text = text.replace("ł", "l").replace("Ł", "L").replace("ø", "o").replace("Ø", "O").replace("ß", "ss")
    return "".join(c for c in unicodedata.normalize("NFKD", text) if not unicodedata.combining(c)).lower().strip()


def run_hidden(command, **kwargs):
    # stdin is never the backend's own pipe: a pending read on it blocks a child that inherits it (Windows).
    return subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", creationflags=NO_WINDOW,
                          stdin=subprocess.DEVNULL, **kwargs)


def model_available(model):
    return (Path.home() / ".rembg" / "models" / model / f"{model}.onnx").exists() or (Path.home() / ".u2net" / f"{model}.onnx").exists()


class Kit:
    def __init__(self):
        self.players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
        self.rules = json.loads((DATA / "rules" / "cards.json").read_text(encoding="utf-8"))
        self.player_index = self._player_index()
        clubs = sorted({(v.get("teamName", ""), v.get("teamid"), v.get("leagueId")) for v in self.players.values() if v.get("teamName")})
        self.club_index = [(plain(n), n, t, l) for n, t, l in clubs]
        self.club_by_team = {t: (n, t, l) for n, t, l in clubs}
        self.md = self._designs_module()
        self.designs = self._designs()

    # ---- data
    def _player_index(self):
        rows = []
        for rid, p in self.players.items():
            if int(rid) >= (1 << 24):
                continue
            label = p.get("commonName") or f"{p.get('firstName', '')} {p.get('lastName', '')}".strip() or p.get("name", "")
            names = {plain(n) for n in (p.get("commonName"), p.get("name"), p.get("lastName"),
                                        f"{p.get('firstName', '')} {p.get('lastName', '')}") if n and n.strip()}
            rows.append((names, label, rid, p.get("rating", 0)))
        return rows

    def label(self, rid):
        p = self.players[rid]
        return p.get("commonName") or f"{p.get('firstName', '')} {p.get('lastName', '')}".strip()

    def player_matches(self, query):
        q = plain(query)
        if not q:
            return []
        hits = []
        for names, label, rid, rating in self.player_index:
            if any(n.startswith(q) or f" {q}" in f" {n}" for n in names):
                hits.append((0 if any(n.startswith(q) for n in names) else 1, -rating, label, rid))
        if len(hits) < 3 and len(q) >= 4:
            pool = {n: (label, rid, rating) for names, label, rid, rating in self.player_index for n in names}
            for name in difflib.get_close_matches(q, list(pool), n=8, cutoff=0.72):
                label, rid, rating = pool[name]
                if all(rid != h[3] for h in hits):
                    hits.append((2, -rating, label, rid))
        hits.sort()
        return [{"rid": rid, "label": label, "detail": f"{self.players[rid].get('rating')} {self.players[rid].get('preferredPosition')}  ·  "
                                                       f"{self.players[rid].get('teamName', '?')}  ·  {self.players[rid].get('nationName', '')}"}
                for _, _, label, rid in hits[:12]]

    def club_matches(self, query):
        q = plain(query)
        hits = sorted((0 if name.startswith(q) else 1, label, team, league) for name, label, team, league in self.club_index if q and q in name)
        return [{"name": label, "team": team, "league": league} for _, label, team, league in hits[:12]]

    # ---- designs
    @staticmethod
    def _designs_module():
        """tools/custom-cards/make-designs.py: the card art and render() FIFA's layout is measured from; card art cached."""
        spec = importlib.util.spec_from_file_location("make_designs", DESIGN_TOOLS / "make-designs.py")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        original, cache = module.card, {}

        def card(design, size):
            key = (design.get("guid") or design.get("_art") or design["name"], size)
            if key not in cache:
                if design.get("_art"):   # an EA design: its own art, on the full-size card canvas
                    art = Image.open(design["_art"]).convert("RGBA")
                    art.thumbnail((1287, 1800), Image.LANCZOS)
                    canvas = Image.new("RGBA", (1287, 1800), (0, 0, 0, 0))
                    canvas.alpha_composite(art, ((1287 - art.width) // 2, (1800 - art.height) // 2))
                    cache[key] = canvas
                else:
                    cache[key] = original(design, size)
            return cache[key].copy()

        module.card = card
        return module

    def _designs(self):
        """{rareflag: (name, design dict, group)}: Anti Revival's designs (with imported ones), then EA's."""
        found = {}
        for d in self.md.DESIGNS:
            label = {100: "AR Red", 101: "AR Green (Icon)", 102: "AR Teal (Ballon d'Or)"}.get(d["rarity"], d["name"])
            found[d["rarity"]] = (label, d, "Anti Revival")
        for folder in EA_DESIGNS:
            if not folder.is_dir():
                continue
            for png in sorted(folder.glob("*.png"), key=lambda p: int(p.stem.split("_")[0]) if p.stem.split("_")[0].isdigit() else 999):
                flag, _, name = png.stem.partition("_")
                if flag.isdigit() and int(flag) not in found and int(flag) > 3:
                    light = np.asarray(Image.open(png).convert("L").resize((40, 60)))[25:55, 8:32].mean() > 150
                    pretty = name.replace("_", " ").upper() if len(name) <= 4 else name.replace("_", " ").title()
                    found[int(flag)] = (pretty, {"rarity": int(flag), "name": pretty, "_art": str(png),
                                                 "text": 0x2B2B2B if light else 0xFFFFFF}, "EA")
        return found

    def design_thumb(self, flag):
        """A small picture of the empty design for the design picker (cached)."""
        CACHE.mkdir(parents=True, exist_ok=True)
        name, design, _ = self.designs[flag]
        key = hashlib.sha1(str(design.get("guid") or design.get("_art") or name).encode()).hexdigest()[:10]
        out = CACHE / f"design-{flag}-{key}.png"
        if not out.exists():
            card = self.md.card(design, "hd")
            box = card.getchannel("A").getbbox()
            card = card.crop(box) if box else card
            card.thumbnail((120, 170), Image.LANCZOS)
            card.save(out)
        return out

    # ---- the card
    def render(self, entry, design, head_png):
        """The card as FIFA 21 draws it (make-designs.py render()), with the real club badge and nation flag."""
        assets = Path(tempfile.mkdtemp(prefix="ar-assets-"))
        try:
            (assets / "flags").mkdir()
            (assets / "badges").mkdir()
            shutil.copyfile(DESIGN_TOOLS / "designs" / "boot.png", assets / "boot.png")
            for root in PANEL_ASSETS:
                flag = root / "nations" / f"{entry.get('nation')}.png"
                badge = root / "clubs" / f"{entry.get('teamid')}.png"
                if flag.exists():
                    shutil.copyfile(flag, assets / "flags" / f"{entry['nationName']}.png")
                if badge.exists():
                    shutil.copyfile(badge, assets / "badges" / f"{entry['teamid']}.png")
            for kind, name in (("flags", f"{entry.get('nationName')}.png"), ("badges", f"{entry.get('teamid')}.png")):
                local = DESIGN_TOOLS / "designs" / kind / name
                if local.exists() and not (assets / kind / name).exists():
                    shutil.copyfile(local, assets / kind / name)
            self.md.ASSETS = assets
            return self.md.render(entry, design, head_png)
        finally:
            shutil.rmtree(assets, ignore_errors=True)

    def head_scale(self, design, card_width):
        """Template px per px of the rendered card picture, in the head box (dragging the picture on the card)."""
        layout = self.md.layout_box(design, self.md.card(design, "hd").getchannel("A"))
        head_px = self.md.HEAD_BOX[2] * (layout[2] - layout[0]) * card_width / self.md.card(design, "hd").width
        return CANVAS_W / head_px if head_px else 1.0

    def entry(self, spec, faces):
        p = self.players.get(str(spec.get("rid") or ""), {})
        team = spec.get("team") or p.get("teamid")
        return {"rating": int(spec.get("rating") or 0), "preferredPosition": spec.get("position") or p.get("preferredPosition", ""),
                "nationName": p.get("nationName", ""), "nation": p.get("nation"), "teamid": team, "face": faces,
                "commonName": spec.get("name") or p.get("commonName") or p.get("lastName") or "PLAYER", "customCard": "0 Player AR"}

    # ---- stats: the attributes are the truth; the six face ratings follow FIFA's formulas
    def formulas(self, keeper):
        return self.rules["faceAttributeWeights"]["goalkeeper" if keeper else "outfield"]

    def faces(self, attrs, keeper):
        lower = {k.lower(): v for k, v in attrs.items()}
        return [int(sum(lower.get(n, 0) * w for n, w in f.items()) + 0.5) for f in self.formulas(keeper)]

    def base_attrs(self, rid, rating, keeper):
        """The base player's attributes moved to the rating (as add_card.py does); outfield GK attributes 10."""
        import add_card
        p = self.players[str(rid)]
        attrs = add_card.moved(add_card.own_attributes(p, keeper), int(rating) - p["rating"], keeper)
        if not keeper:
            for n in ("gkDiving", "gkHandling", "gkKicking", "gkReflexes", "gkPositioning"):
                if not attrs.get(n):
                    attrs[n] = 10
        return attrs

    def stats(self, req):
        """One stats change: reset (player/position), rating (every attribute moves), face (the attributes behind that
        rating move until it shows the target), attr (one attribute). Returns attributes, faces and their groups."""
        import add_card
        keeper = req.get("position") == "GK"
        op, attrs = req.get("op"), dict(req.get("attrs") or {})
        if op == "reset" or not attrs:
            attrs = self.base_attrs(req["rid"], req["rating"], keeper)
        elif op == "rating":
            attrs = add_card.moved(attrs, int(req["rating"]) - int(req["previous"]), keeper)
        elif op == "face":
            n, target = int(req["n"]), int(req["target"])
            names = {k.lower(): k for k in attrs}
            for _ in range(4):
                delta = target - self.faces(attrs, keeper)[n]
                if delta == 0:
                    break
                for name in self.formulas(keeper)[n]:
                    if names.get(name):
                        attrs[names[name]] = max(1, min(99, attrs[names[name]] + delta))
        elif op == "attr":
            attrs[req["key"]] = max(1, min(99, int(req["value"])))
        names = {k.lower(): k for k in attrs}
        labels = GK_GROUPS if keeper else GROUPS
        groups, grouped = [], set()
        for label, formula in zip(labels, self.formulas(keeper)):
            keys = [names[n] for n in formula if names.get(n)]
            grouped.update(keys)
            groups.append({"label": label, "keys": keys})
        others = [k for k in attrs if k not in grouped and (keeper or not k.startswith("gk"))]
        if others:
            groups.append({"label": "Other", "keys": others})
        return {"attrs": attrs, "faces": self.faces(attrs, keeper), "labels": [l[:3].upper() for l in labels], "groups": groups}


# ---- the custom cards installed in this project (Custom Cards page)
# Where each rules list puts a card in the game (rules/cards.json customCards, ResourcePools).
WHERE = {"pick": "Custom Cards pick", "designs": "Custom Cards pick · Special Designs pick", "designsMore": "Custom Cards pick · Special Designs pick",
         "sbc": "SBC reward", "designSbc": "SBC reward", "icons": "Custom Icon (SBC / Admin Panel)", "iconsMore": "Custom Icon (SBC / Admin Panel)",
         "iconVersions": "Custom Icons pick"}
MIGRATIONS = SERVER / "database-setup" / "migrations"


def custom_cards(kit):
    """Every custom card: its data, the picks and SBCs that hand it out, the files that install it."""
    customs = json.loads((DATA / "custom-players.json").read_text(encoding="utf-8"))
    rules = json.loads((DATA / "rules" / "cards.json").read_text(encoding="utf-8"))["customCards"]
    texts = [(m.name, m.read_text(encoding="utf-8", errors="replace")) for m in sorted(MIGRATIONS.glob("[0-9][0-9][0-9]-*.sql"))]
    disabled = set(rules.get("disabled", []))
    newest = texts[-1][0] if texts else ""
    out = []
    for rid, c in customs.items():
        lists = [k for k, v in rules.items() if isinstance(v, list) and int(rid) in v and k != "disabled"]
        where = sorted({WHERE[k] for k in lists if k in WHERE}) or (["Pro Card Pack · Admin Panel"] if "Pro" in c.get("customCard", "") else ["Admin Panel only"])
        own = next((n for n, _ in texts if n.endswith(f"-card-{rid}.sql")), None)
        migration = own or next((n for n, t in texts if rid in t), None)
        design = kit.designs.get(c.get("rareflag"), (f"Design {c.get('rareflag')}",))[0]
        club = kit.club_by_team.get(c.get("teamid"))
        head = DATA / "custom-playerheads" / f"p{rid}.png"
        out.append({"id": int(rid), "label": c.get("customCard") or c.get("commonName") or c.get("lastName"),
                    "name": c.get("commonName") or c.get("lastName") or c.get("name"), "rating": c.get("rating"),
                    "position": c.get("preferredPosition"), "design": design, "rareflag": c.get("rareflag"),
                    "club": club[0] if club else "", "lists": lists, "where": where, "disabled": int(rid) in disabled,
                    "migration": migration, "addedByTools": bool(own), "newest": own == newest,
                    "files": [str(DATA / "custom-players.json"), str(DATA / "rules" / "cards.json"), str(MIGRATIONS / migration) if migration else "",
                              str(DATA / "custom-playerheads" / f"p{rid}.dds"), str(head)]})
    return sorted(out, key=lambda r: (-r["id"] if r["addedByTools"] else 0, -(r["rating"] or 0)))


def card_info(kit, rid):
    """An installed card, for editing its picture: what render() needs, and a copy of its current portrait."""
    c = json.loads((DATA / "custom-players.json").read_text(encoding="utf-8"))[str(rid)]
    head = DATA / "custom-playerheads" / f"p{rid}.png"
    current = None
    if head.exists():
        current = Path(tempfile.mkdtemp(prefix="ar-head-")) / f"p{rid}.png"
        shutil.copyfile(head, current)
    club = kit.club_by_team.get(c.get("teamid"))
    return {"card": int(rid), "label": c.get("customCard", ""), "rid": str(c.get("assetId")), "name": c.get("commonName") or c.get("lastName") or c.get("name"),
            "rating": c["rating"], "position": c["preferredPosition"], "flag": c.get("rareflag"), "attrs": c.get("attributes", {}),
            "club": {"name": club[0], "team": club[1], "league": club[2]} if club else None, "current": str(current) if current else None,
            "design": kit.designs.get(c.get("rareflag"), ("",))[0]}


def card_thumb(kit, rid):
    """A small picture of an installed card, as FIFA draws it (cached by its data)."""
    customs = json.loads((DATA / "custom-players.json").read_text(encoding="utf-8"))
    c = customs[str(rid)]
    head = DATA / "custom-playerheads" / f"p{rid}.png"
    key = hashlib.sha1((json.dumps(c, sort_keys=True) + str(head.stat().st_mtime if head.exists() else 0)).encode()).hexdigest()[:12]
    CACHE.mkdir(parents=True, exist_ok=True)
    out = CACHE / f"card320-{rid}-{key}.png"
    if not out.exists():
        design = kit.designs.get(c.get("rareflag"), kit.designs[100])[1]
        entry = {"rating": c["rating"], "preferredPosition": c["preferredPosition"], "nationName": kit.players.get(str(c.get("assetId")), {}).get("nationName", ""),
                 "nation": c.get("nation"), "teamid": c.get("teamid"), "face": c.get("face") or [0] * 6,
                 "commonName": c.get("commonName") or c.get("lastName") or c.get("name"), "customCard": c.get("customCard", "")}
        card = kit.render(entry, design, head if head.exists() else None)
        box = card.getchannel("A").getbbox()
        card = card.crop(box) if box else card
        card.thumbnail((320, 450), Image.LANCZOS)
        card.save(out)
    return out


# ---- the picture
def cut_out(photo, model, out):
    """The player cut out of the photo with one model (or kept, when it already is a cut-out)."""
    if model == "none" or not VENV.exists():
        Image.open(photo).convert("RGBA").save(out)
        return
    result = run_hidden([str(VENV), str(HERE / "remove_bg.py"), str(photo), str(out), model])
    if result.returncode != 0:
        raise OSError((result.stderr.strip().splitlines() or ["background removal failed"])[-1])


def face_box(image):
    """Windows' face detector (face-box.ps1) on a cut-out over white: (x, y, w, h) in the image's pixels, or None."""
    probe = Path(tempfile.mkdtemp(prefix="ar-face-")) / "face.png"
    white = Image.new("RGBA", image.size, (255, 255, 255, 255))
    white.alpha_composite(image)
    k = 1 if image.height >= 900 else 900 / image.height
    white.convert("RGB").resize((round(image.width * k), round(image.height * k)), Image.LANCZOS).save(probe)
    out = run_hidden(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(FACE_BOX), str(probe)]).stdout.strip()
    shutil.rmtree(probe.parent, ignore_errors=True)
    if "\t" in out and out.split("\t", 1)[1].strip():
        return tuple(float(v) / k for v in out.split("\t", 1)[1].split()[:4])
    return None


def auto_place(cut):
    """Scale and position on the 880 x 1024 template: the face is FACE_W wide, its top at FACE_TOP and its centre at FACE_CX,
    exactly as every custom card (the Błaszczykowski framing). Without a face: the figure fills the height, centred."""
    image = Image.open(cut).convert("RGBA")
    face = face_box(image)
    if face:
        x, y, w, h = face
        s = FACE_W / w
        # The cut-out starts at the top of the hair: keep it inside the card like Błaszczykowski's (HAIR_TOP); a face framed
        # that would cut the head is made smaller around the chin instead.
        if FACE_TOP - y * s < HAIR_TOP:
            chin = FACE_TOP + h * s
            s = (chin - HAIR_TOP) / (y + h)
            return [s, HEAD_CX - (x + w / 2) * s, HAIR_TOP], True
        return [s, HEAD_CX - (x + w / 2) * s, FACE_TOP - y * s], True
    s = CANVAS_H * 1.05 / image.height
    return [s, (CANVAS_W - image.width * s) / 2, 8], False


def icon_look(cut, out):
    """The green Icon cards' look (tools/custom-cards/icon_look.py, as make-design-portraits.py makes the AR Icons): below
    the chin the kit loses its crest, sponsor and maker's logos (stripes and folds stay), and the picture turns FIFA's warm,
    darker Icon monochrome. The face sets where the chin is; without a face only the colour changes."""
    import icon_look as look
    image = Image.open(cut).convert("RGBA")
    rgb = np.asarray(image.convert("RGB"))
    alpha = np.asarray(image.getchannel("A")).astype(float)
    face = face_box(image)
    if face:
        x, y, w, h = face
        top, chin = y - h / 3, y + h
        rgb = look.plain_kit(rgb, alpha, chin, chin - top, x + w / 2, 0.3, median=True)
    styled = Image.fromarray(rgb).convert("RGBA")
    styled.putalpha(image.getchannel("A"))
    look.sepia(styled).save(out)
    return face is not None


def portrait(cut, place, fade=True):
    """The 220 x 256 portrait FIFA gets (EA's fades, make_promo_portrait) and the 880 x 1024 template canvas. fade False: a
    card's installed portrait being moved (its fades are already in it)."""
    image = Image.open(cut).convert("RGBA")
    s, x, y = place
    canvas = Image.new("RGBA", (CANVAS_W, CANVAS_H), (0, 0, 0, 0))
    big = image.resize((max(1, round(image.width * s)), max(1, round(image.height * s))), Image.LANCZOS)
    canvas.paste(big, (round(x), round(y)), big)
    rgba = kit.resize_premultiplied(canvas)
    rgba = kit.corner_fade(kit.fade(rgba)) if fade else rgba
    return Image.fromarray(np.clip(np.rint(rgba * 255), 0, 255).astype(np.uint8), "RGBA"), canvas
