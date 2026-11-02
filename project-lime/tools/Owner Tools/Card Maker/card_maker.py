"""Anti Revival Card Maker (owner, 2026-11-02): add a FIFA 21 card from a picture in a few steps.

1. Picture  2. Design  3. Player (type: suggestions appear)  4. Rating and club (type: suggestions appear)  5. Add.
"Add, test and deploy" runs database-setup/custom-cards/add_card.py (card, portrait, migration), builds the server and runs
the card tests, deploys it to the VPS (deploy/deploy_fifa21.py: backup, upload, restart, checks the card is in the catalogue
and its portrait is served) and commits it locally (no push). If the build or tests fail, every change is undone.
Run with "Card Maker.cmd" (Python 3.14 with Pillow and NumPy).
"""
import difflib
import json
import os
import queue
import subprocess
import sys
import tempfile
import threading
import tkinter as tk
import unicodedata
from pathlib import Path
from tkinter import filedialog, messagebox, ttk

from PIL import Image, ImageDraw, ImageFont, ImageTk

ROOT = Path(__file__).resolve().parents[3]                       # the project lime checkout
SOURCE = ROOT / "source"
SERVER = SOURCE / "fifa21-server-src"
DATA = SOURCE / "fifa21-online" / "runtime-source" / "ultimateteam21"
CUSTOM_CARDS = SERVER / "database-setup" / "custom-cards"
AR_DESIGNS = SERVER / "tools" / "custom-cards" / "designs"
# EA's card designs with previews (rareflag_name.png), from a pifa21 checkout beside this one when there is one.
EA_DESIGNS = [ROOT.parent / "pifa21" / "ultimateteam" / "panel-assets" / "cards" / "hd",
              SERVER / "src" / "AntiRevival21.UltimateTeam.Server" / "Resources" / "panel-assets" / "cards" / "hd"]
PYTHON = sys.executable
DOTNET = Path(os.environ.get("USERPROFILE", "")) / ".dotnet10" / "dotnet.exe"
POSTGRES = SOURCE / "fifa21-online" / "postgres"
SSH_KEY = Path(os.environ.get("USERPROFILE", "")) / ".ssh" / "antirevival_vps"
sys.path.insert(0, str(CUSTOM_CARDS))

BG, PANEL, FIELD, TEXT, MUTED, ACCENT, GOOD, BAD = "#0e0e13", "#17171e", "#20202a", "#ececf1", "#9a9aa6", "#8b3dff", "#4cc38a", "#ff6f78"


def plain(text):
    """Lower case without accents, so "Blaszczykowski" finds "Błaszczykowski"."""
    text = text.replace("ł", "l").replace("Ł", "L").replace("ø", "o").replace("Ø", "O").replace("ß", "ss")
    return "".join(c for c in unicodedata.normalize("NFKD", text) if not unicodedata.combining(c)).lower().strip()


def designs():
    """(rareflag, name, preview path or None): Anti Revival's own designs first, then EA's."""
    found = [(100, "Anti Revival Red", AR_DESIGNS / "red.webp"), (101, "Anti Revival Green", None),
             (102, "Anti Revival Teal (Ballon d'Or)", AR_DESIGNS / "teal.webp")]
    seen = {100, 101, 102}
    for folder in EA_DESIGNS:
        if not folder.is_dir():
            continue
        for png in sorted(folder.glob("*.png"), key=lambda p: int(p.stem.split("_")[0]) if p.stem.split("_")[0].isdigit() else 999):
            flag, _, name = png.stem.partition("_")
            if flag.isdigit() and int(flag) not in seen and int(flag) > 3:   # 0-3 are the plain bronze/silver/gold cards
                seen.add(int(flag))
                found.append((int(flag), name.replace("_", " ").upper() if len(name) <= 4 else name.replace("_", " ").title(), png))
    return found


class Suggest:
    """An entry that lists matches under itself as you type: click one, or use the arrow keys and Enter."""

    def __init__(self, root, parent, source, on_pick, width=40):
        self.root, self.source, self.on_pick = root, source, on_pick
        self.var = tk.StringVar()
        self.entry = tk.Entry(parent, textvariable=self.var, bg=FIELD, fg=TEXT, insertbackground=TEXT, relief="flat",
                              font=("Segoe UI", 11), width=width, highlightthickness=1, highlightbackground="#2c2c38",
                              highlightcolor=ACCENT)
        self.box = tk.Listbox(root, bg=PANEL, fg=TEXT, selectbackground=ACCENT, selectforeground="white", relief="flat",
                              font=("Segoe UI", 10), activestyle="none", highlightthickness=1, highlightbackground=ACCENT)
        self.values = []
        self.var.trace_add("write", lambda *_: self.refresh())
        self.entry.bind("<Down>", lambda _: self.move(1))
        self.entry.bind("<Up>", lambda _: self.move(-1))
        self.entry.bind("<Return>", lambda _: self.pick())
        self.entry.bind("<Escape>", lambda _: self.hide())
        self.entry.bind("<FocusOut>", lambda _: self.root.after(150, self.hide))
        self.box.bind("<ButtonRelease-1>", lambda _: self.pick())
        self.silent = False

    def set(self, text):
        self.silent = True
        self.var.set(text)
        self.silent = False
        self.hide()

    def refresh(self):
        if self.silent:
            return
        query = self.var.get()
        rows = self.source(query) if plain(query) else []
        self.values = [value for _, value in rows]
        self.box.delete(0, "end")
        for label, _ in rows:
            self.box.insert("end", "  " + label)
        if not rows:
            self.hide()
            return
        self.box.selection_set(0)
        x = self.entry.winfo_rootx() - self.root.winfo_rootx()
        y = self.entry.winfo_rooty() - self.root.winfo_rooty() + self.entry.winfo_height()
        self.box.configure(height=min(len(rows), 10))
        self.box.place(x=x, y=y, width=max(self.entry.winfo_width(), 360))
        self.box.lift()

    def move(self, step):
        if not self.values:
            return "break"
        current = (self.box.curselection() or (0,))[0]
        nxt = max(0, min(len(self.values) - 1, current + step))
        self.box.selection_clear(0, "end")
        self.box.selection_set(nxt)
        self.box.see(nxt)
        return "break"

    def pick(self):
        if not self.values or not self.box.winfo_ismapped():
            return
        value = self.values[(self.box.curselection() or (0,))[0]]
        self.hide()
        self.on_pick(value)

    def hide(self):
        self.box.place_forget()


class CardMaker(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("Anti Revival Card Maker")
        self.geometry("1180x760")
        self.minsize(1080, 700)
        self.configure(bg=BG)
        self.players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
        self.player_index = self._player_index()
        self.clubs = sorted({(v.get("teamName", ""), v.get("teamid"), v.get("leagueId")) for v in self.players.values() if v.get("teamName")})
        self.club_index = [(plain(name), name, team, league) for name, team, league in self.clubs]
        self.designs = designs()
        self.shown_designs = list(self.designs)
        self.image_path = None
        self.framed = None
        self.player = None          # resource id of the chosen player
        self.club = None            # (name, team, league)
        self.events = queue.Queue()
        self.busy = False
        self._build()
        self.after(150, self._drain)

    # ---------------------------------------------------------------- data
    def _player_index(self):
        """One row per player (his base card), with every name he is known by."""
        rows = []
        for rid, p in self.players.items():
            if int(rid) >= (1 << 24):
                continue
            label = p.get("commonName") or f"{p.get('firstName', '')} {p.get('lastName', '')}".strip() or p.get("name", "")
            names = {plain(n) for n in (p.get("commonName"), p.get("name"), p.get("lastName"),
                                        f"{p.get('firstName', '')} {p.get('lastName', '')}") if n and n.strip()}
            rows.append((names, label, rid, p.get("rating", 0)))
        return rows

    def player_matches(self, query):
        q = plain(query)
        hits = []
        for names, label, rid, rating in self.player_index:
            if any(n.startswith(q) or f" {q}" in f" {n}" for n in names):
                rank = 0 if any(n.startswith(q) for n in names) else 1
                hits.append((rank, -rating, label, rid))
        if len(hits) < 3 and len(q) >= 4:   # a misspelling: the closest names
            pool = {n: (label, rid, rating) for names, label, rid, rating in self.player_index for n in names}
            for name in difflib.get_close_matches(q, list(pool), n=8, cutoff=0.72):
                label, rid, rating = pool[name]
                if all(rid != h[3] for h in hits):
                    hits.append((2, -rating, label, rid))
        hits.sort()
        rows = []
        for _, _, label, rid in hits[:12]:
            p = self.players[rid]
            rows.append((f"{label}  ·  {p.get('rating')} {p.get('preferredPosition')}  ·  {p.get('teamName', '?')}", rid))
        return rows

    def club_matches(self, query):
        q = plain(query)
        hits = sorted((0 if name.startswith(q) else 1, label, (label, team, league))
                      for name, label, team, league in self.club_index if q in name)
        return [(label, value) for _, label, value in hits[:12]]

    # ---------------------------------------------------------------- layout
    def _label(self, parent, text, size=10, color=TEXT, bold=False):
        return tk.Label(parent, text=text, bg=parent["bg"], fg=color, font=("Segoe UI", size, "bold" if bold else "normal"),
                        anchor="w", justify="left")

    def _step(self, parent, number, title):
        row = tk.Frame(parent, bg=parent["bg"])
        row.pack(fill="x", pady=(14, 6))
        tk.Label(row, text=str(number), bg=ACCENT, fg="white", font=("Segoe UI", 10, "bold"), width=2).pack(side="left")
        self._label(row, "  " + title, 12, TEXT, True).pack(side="left")
        return row

    def _button(self, parent, text, command, primary=False):
        return tk.Button(parent, text=text, command=command, relief="flat", cursor="hand2", font=("Segoe UI", 10, "bold"),
                         bg=ACCENT if primary else FIELD, fg="white" if primary else TEXT, activebackground="#a463ff",
                         activeforeground="white", padx=14, pady=8 if primary else 5, bd=0)

    def _build(self):
        header = tk.Frame(self, bg=BG)
        header.pack(fill="x", padx=22, pady=(16, 0))
        self._label(header, "ANTI REVIVAL", 16, TEXT, True).pack(side="left")
        self._label(header, "   Card Maker  ·  FIFA 21", 12, MUTED).pack(side="left")

        body = tk.Frame(self, bg=BG)
        body.pack(fill="both", expand=True, padx=22, pady=10)
        left = tk.Frame(body, bg=PANEL, padx=18, pady=6)
        left.place(relx=0, rely=0, relwidth=0.30, relheight=1)
        middle = tk.Frame(body, bg=PANEL, padx=18, pady=6)
        middle.place(relx=0.315, rely=0, relwidth=0.335, relheight=1)
        right = tk.Frame(body, bg=PANEL, padx=18, pady=6)
        right.place(relx=0.665, rely=0, relwidth=0.335, relheight=1)

        # 1. picture, and the card preview
        self._step(left, 1, "Picture")
        self._button(left, "Choose picture…", self.choose_image).pack(anchor="w")
        self.image_label = self._label(left, "A cut-out PNG with a transparent background works best.", 9, MUTED)
        self.image_label.configure(wraplength=300)
        self.image_label.pack(anchor="w", pady=(6, 4))
        self._label(left, "PREVIEW", 9, MUTED, True).pack(anchor="w", pady=(10, 4))
        self.preview = tk.Label(left, bg=PANEL)
        self.preview.pack(anchor="w")
        self.render_preview()

        # 2. design
        self._step(middle, 2, "Design")
        self.design_search = tk.StringVar()
        self.design_search.trace_add("write", lambda *_: self.fill_designs())
        search = tk.Entry(middle, textvariable=self.design_search, bg=FIELD, fg=TEXT, insertbackground=TEXT, relief="flat",
                          font=("Segoe UI", 11), highlightthickness=1, highlightbackground="#2c2c38", highlightcolor=ACCENT)
        search.pack(fill="x", ipady=4)
        self._label(middle, "Type to search (e.g. red, icon, toty) or pick from the list.", 9, MUTED).pack(anchor="w", pady=(3, 6))
        self.design_list = tk.Listbox(middle, height=12, bg=FIELD, fg=TEXT, selectbackground=ACCENT, relief="flat",
                                      font=("Segoe UI", 10), exportselection=False, activestyle="none", highlightthickness=0)
        self.design_list.pack(fill="x")
        self.design_list.bind("<<ListboxSelect>>", lambda _: self.render_preview())
        self.in_pick = tk.BooleanVar(value=True)
        tk.Checkbutton(middle, text="In the Special Designs pick (otherwise only the Admin Panel gives it)", variable=self.in_pick,
                       bg=PANEL, fg=TEXT, selectcolor=FIELD, activebackground=PANEL, activeforeground=TEXT,
                       font=("Segoe UI", 9), wraplength=330, justify="left").pack(anchor="w", pady=(10, 0))
        self.fill_designs()

        # 3. player, 4. rating and club, 5. add
        self._step(right, 3, "Player")
        self.player_box = Suggest(self, right, self.player_matches, self.pick_player)
        self.player_box.entry.pack(fill="x", ipady=4)
        self.player_info = self._label(right, "Start typing the player's name (in English).", 9, MUTED)
        self.player_info.configure(wraplength=330)
        self.player_info.pack(anchor="w", pady=(4, 0))

        self._step(right, 4, "Rating and club")
        row = tk.Frame(right, bg=PANEL)
        row.pack(fill="x")
        self._label(row, "Rating", 10).pack(side="left")
        self.rating = tk.IntVar(value=90)
        self.rating.trace_add("write", lambda *_: self.render_preview())
        tk.Spinbox(row, from_=40, to=99, textvariable=self.rating, width=4, font=("Segoe UI", 12, "bold"), bg=FIELD, fg=TEXT,
                   buttonbackground=FIELD, relief="flat", insertbackground=TEXT).pack(side="left", padx=10)
        self._label(right, "Club", 10).pack(anchor="w", pady=(10, 2))
        self.club_box = Suggest(self, right, self.club_matches, self.pick_club)
        self.club_box.entry.pack(fill="x", ipady=4)

        self._step(right, 5, "Add it everywhere")
        self.go = self._button(right, "ADD, TEST AND DEPLOY", self.start, primary=True)
        self.go.pack(fill="x")
        self.stage = self._label(right, "", 9, MUTED)
        self.stage.pack(anchor="w", pady=(6, 2))
        style = ttk.Style(self)
        style.theme_use("clam")
        style.configure("AR.Horizontal.TProgressbar", troughcolor=FIELD, background=ACCENT, bordercolor=FIELD, lightcolor=ACCENT, darkcolor=ACCENT)
        self.progress = ttk.Progressbar(right, style="AR.Horizontal.TProgressbar", mode="determinate", maximum=4)
        self.progress.pack(fill="x")
        self.log = tk.Text(right, height=9, bg="#0a0a0e", fg=MUTED, wrap="word", font=("Consolas", 8), relief="flat")
        self.log.pack(fill="both", expand=True, pady=(8, 8))

    # ---------------------------------------------------------------- steps
    def choose_image(self):
        path = filedialog.askopenfilename(title="Player picture", filetypes=[("Pictures", "*.png *.webp *.jpg *.jpeg"), ("PNG", "*.png")])
        if not path:
            return
        self.image_path = Path(path)
        self.image_label.configure(text=f"{self.image_path.name}: framing…", fg=MUTED)
        threading.Thread(target=self._prepare_preview, daemon=True).start()

    def _prepare_preview(self):
        import add_card
        with tempfile.TemporaryDirectory() as scratch:
            original = add_card.HEADS
            add_card.HEADS = Path(scratch)
            try:
                add_card.install_head(self.image_path, 1, False)
                self.events.put(("framed", Image.open(Path(scratch) / "p1.png").convert("RGBA").copy()))
            except (SystemExit, OSError, ValueError) as error:
                self.events.put(("error", f"The picture could not be prepared: {error}"))
            finally:
                add_card.HEADS = original

    def fill_designs(self):
        query = plain(self.design_search.get())
        self.shown_designs = [d for d in self.designs if not query or query in plain(d[1]) or query == str(d[0])]
        self.design_list.delete(0, "end")
        for flag, name, _ in self.shown_designs:
            self.design_list.insert("end", f"  {name}   ·   rarity {flag}")
        if self.shown_designs:
            self.design_list.selection_set(0)
        self.render_preview()

    def chosen_design(self):
        selection = self.design_list.curselection()
        return self.shown_designs[selection[0]] if selection and selection[0] < len(self.shown_designs) else None

    def pick_player(self, rid):
        self.player = rid
        p = self.players[rid]
        label = p.get("commonName") or f"{p.get('firstName', '')} {p.get('lastName', '')}".strip()
        self.player_box.set(label)
        self.player_info.configure(text=f"✓  {label}  ·  {p.get('rating')} {p.get('preferredPosition')}  ·  {p.get('teamName', '?')}  "
                                        f"·  {p.get('nationName', '')}  (card {rid})", fg=GOOD)
        self.rating.set(max(p.get("rating", 80), 90))
        club = next((c for c in self.clubs if c[1] == p.get("teamid")), None)
        if club:
            self.pick_club(club)
        self.render_preview()

    def pick_club(self, club):
        self.club = club
        self.club_box.set(club[0])

    def render_preview(self):
        """The card as it will look: the design, the framed portrait, rating and position (an approximation of FIFA's)."""
        if not hasattr(self, "preview"):
            return
        w, h = 240, 330
        card = Image.new("RGBA", (w, h), PANEL)
        design = self.chosen_design() if hasattr(self, "design_list") else None
        if design and design[2] and Path(design[2]).exists():
            art = Image.open(design[2]).convert("RGBA")
            art.thumbnail((w, h))
            card.alpha_composite(art, ((w - art.width) // 2, (h - art.height) // 2))
        else:
            ImageDraw.Draw(card).rounded_rectangle((20, 10, w - 20, h - 10), 18, fill="#2a1838", outline=ACCENT, width=2)
        if self.framed is not None:
            face = self.framed.resize((165, 192), Image.LANCZOS)
            card.alpha_composite(face, ((w - 165) // 2 + 16, 46))
        draw = ImageDraw.Draw(card)
        try:
            big, small = ImageFont.truetype("segoeuib.ttf", 34), ImageFont.truetype("segoeuib.ttf", 15)
        except OSError:
            big = small = ImageFont.load_default()
        try:
            rating = int(self.rating.get()) if hasattr(self, "rating") else 90
        except (tk.TclError, ValueError):
            rating = 90
        position = self.players[self.player].get("preferredPosition", "") if self.player else ""
        draw.text((46, 56), str(rating), font=big, fill="white")
        draw.text((50, 96), position, font=small, fill="white")
        if self.player:
            p = self.players[self.player]
            name = (p.get("commonName") or p.get("lastName") or "").upper()
            draw.text((w // 2, 238), name, font=small, fill="white", anchor="mm")
        self.preview_image = ImageTk.PhotoImage(card)
        self.preview.configure(image=self.preview_image)

    # ---------------------------------------------------------------- add, test, deploy
    def preflight(self):
        problems = []
        if not (POSTGRES / "win-x64" / "bin" / "pg_ctl.exe").exists():
            problems.append(f"PostgreSQL for the tests is missing ({POSTGRES / 'win-x64' / 'bin'}).")
        if not DOTNET.exists():
            problems.append(f"The .NET 10 SDK is missing ({DOTNET}).")
        if not SSH_KEY.exists():
            problems.append(f"The server's SSH key is missing ({SSH_KEY}).")
        return problems

    def start(self):
        if self.busy:
            return
        problems = []
        if not self.image_path or self.framed is None:
            problems.append("choose the player's picture (step 1)")
        if not self.chosen_design():
            problems.append("choose a design (step 2)")
        if not self.player:
            problems.append("type the player's name and pick him from the suggestions (step 3)")
        if self.club_box.var.get().strip() and (self.club is None or self.club[0] != self.club_box.var.get().strip()):
            problems.append("pick the club from the suggestions (step 4)")
        if problems:
            messagebox.showerror("Card Maker", "First " + "; ".join(problems) + ".")
            return
        missing = self.preflight()
        if missing:
            messagebox.showerror("Card Maker", "This PC cannot add cards yet:\n\n" + "\n".join(missing))
            return
        flag, design_name, _ = self.chosen_design()
        rating = int(self.rating.get())
        name = self.player_box.var.get()
        club = self.club
        if not messagebox.askyesno("Card Maker", f"Add {rating} {name} in {design_name} ({club[0] if club else 'his club'}), "
                                                 "test it and deploy it to the Anti Revival server?"):
            return
        self.busy = True
        self.go.configure(state="disabled", text="WORKING…")
        self.progress["value"] = 0
        threading.Thread(target=self._pipeline, args=(int(self.player), flag, rating, club), daemon=True).start()

    def _run(self, command, cwd=None, env=None):
        self.events.put(("log", "> " + " ".join(str(c) for c in command[:6]) + (" …" if len(command) > 6 else "")))
        process = subprocess.Popen(command, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                                   encoding="utf-8", errors="replace", creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        out = []
        for line in process.stdout:
            out.append(line)
            if line.strip():
                self.events.put(("log", line.rstrip()[:300]))
        if process.wait() != 0:
            raise RuntimeError(f"{Path(str(command[1])).name if len(command) > 1 else command[0]} failed")
        return "".join(out)

    def _pipeline(self, base, flag, rating, club):
        before = subprocess.run(["git", "status", "--porcelain"], cwd=ROOT, capture_output=True, text=True).stdout
        added = None
        try:
            self.events.put(("stage", (1, "Adding the card…")))
            command = [PYTHON, str(CUSTOM_CARDS / "add_card.py"), "--base", str(base), "--design", str(flag), "--rating", str(rating),
                       "--image", str(self.image_path)]
            if club:
                command += ["--team", str(club[1]), "--league", str(club[2])]
            if not self.in_pick.get():
                command.append("--grant-only")
            added = json.loads(self._run(command).strip().splitlines()[-1])
            self.events.put(("log", f"Card {added['resourceId']} ({added['label']}) added as migration {added['migration']}."))
            env = dict(os.environ, ULTIMATETEAM_POSTGRES_ROOT=str(POSTGRES), PATH=f"{DOTNET.parent};{os.environ.get('PATH', '')}",
                       DOTNET_ROOT=str(DOTNET.parent))
            self.events.put(("stage", (2, "Building and testing (about 5 minutes)…")))
            self._run([str(DOTNET), "test", str(next(SERVER.glob("tests/*.UltimateTeam.Tests"))), "-c", "Debug", "-p:OutputPath=bin\\cardmaker\\",
                       "--filter", "FullyQualifiedName~CardMigrationsTests|FullyQualifiedName~DesignCardsTests.EveryDesignCard|"
                       "FullyQualifiedName~FullCatalogSnapshotPreserves"], cwd=SERVER, env=env)
        except (RuntimeError, ValueError, KeyError, IndexError, OSError) as error:
            self.events.put(("log", f"FAILED: {error}. Undoing the card…"))
            self._undo(before, added)
            self.events.put(("done", False))
            return
        try:
            self.events.put(("stage", (3, "Deploying to the Anti Revival server…")))
            self._run([PYTHON, str(ROOT / "deploy" / "deploy_fifa21.py"), "--heads", f"p{added['resourceId']}", "--card", str(added["resourceId"])])
            subprocess.run(["git", "add", "-A", "source/fifa21-online/runtime-source/ultimateteam21/custom-players.json",
                            "source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json",
                            f"source/fifa21-server-src/database-setup/migrations/{added['migration']}", "source/fifa21-server-src/src"],
                           cwd=ROOT, check=False)
            subprocess.run(["git", "commit", "-m", f"Card Maker: {added['label']} (migration {added['version']})"], cwd=ROOT, check=False,
                           capture_output=True)
            self.events.put(("stage", (4, f"Done: {added['label']} is live.")))
            self.events.put(("log", f"DONE: {added['label']} is live on the server (catalogue, Admin Panel and portrait checked) "
                                    "and committed locally."))
            self.events.put(("done", True))
        except RuntimeError as error:
            self.events.put(("log", f"DEPLOY FAILED: {error}. The card stays in this checkout; fix the problem and run "
                                    "deploy/deploy_fifa21.py again."))
            self.events.put(("done", False))

    def _undo(self, before, added):
        """Removes the card add_card.py made (its own --remove), or restores its files when it stopped half way."""
        if added:
            subprocess.run([PYTHON, str(CUSTOM_CARDS / "add_card.py"), "--remove", str(added["resourceId"])], check=False,
                           capture_output=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            return
        tracked = ["source/fifa21-online/runtime-source/ultimateteam21/custom-players.json",
                   "source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json"]
        tracked += [str(p.relative_to(ROOT)).replace("\\", "/") for p in SERVER.glob("src/*.UltimateTeam.Core/*.UltimateTeam.Core.csproj")]
        tracked += [str(p.relative_to(ROOT)).replace("\\", "/") for p in SERVER.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs")]
        clean = [f for f in tracked if f not in before]
        if clean:
            subprocess.run(["git", "checkout", "--", *clean], cwd=ROOT, check=False)

    # ---------------------------------------------------------------- events
    def log_line(self, text):
        self.log.insert("end", text + "\n")
        self.log.see("end")

    def _drain(self):
        while not self.events.empty():
            kind, value = self.events.get()
            if kind == "log":
                self.log_line(value)
            elif kind == "stage":
                self.progress["value"], text = value
                self.stage.configure(text=text, fg=GOOD if value[0] == 4 else MUTED)
            elif kind == "error":
                self.image_label.configure(text=value, fg=BAD)
            elif kind == "framed":
                self.framed = value
                self.image_label.configure(text=f"{self.image_path.name}: framed like every custom card.", fg=GOOD)
                self.render_preview()
            elif kind == "done":
                self.busy = False
                self.go.configure(state="normal", text="ADD, TEST AND DEPLOY")
                if not value:
                    self.stage.configure(text="Not added: see the log. Nothing was changed.", fg=BAD)
                (messagebox.showinfo if value else messagebox.showerror)("Card Maker", "The card is live." if value else
                                                                       "The card was not added. See the log.")
        self.after(150, self._drain)


if __name__ == "__main__":
    CardMaker().mainloop()
