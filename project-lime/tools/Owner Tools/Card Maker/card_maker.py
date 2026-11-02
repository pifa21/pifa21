"""Anti Revival Card Maker (owner, 2026-11-02): add a FIFA 21 card from a PNG in a few steps.

1. Image  2. Design  3. Player name  4. Pick the player  5. Rating (and club)  6. Add, test and deploy.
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

from PIL import Image, ImageTk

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
sys.path.insert(0, str(CUSTOM_CARDS))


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


class CardMaker(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("Anti Revival Card Maker")
        self.geometry("1040x720")
        self.configure(bg="#111116")
        self.players = json.loads((DATA / "players.json").read_text(encoding="utf-8"))
        self.clubs = sorted({(v.get("teamName", ""), v.get("teamid"), v.get("leagueId")) for v in self.players.values() if v.get("teamName")})
        self.designs = designs()
        self.image_path = None
        self.matches = []
        self.events = queue.Queue()
        self.busy = False
        self._build()
        self.after(150, self._drain)

    # ---------------------------------------------------------------- layout
    def _build(self):
        style = ttk.Style(self)
        style.theme_use("clam")
        for name, opts in {"TFrame": {"background": "#111116"}, "TLabel": {"background": "#111116", "foreground": "#e5e5e8"},
                           "Head.TLabel": {"background": "#111116", "foreground": "#c080ff", "font": ("Segoe UI", 11, "bold")},
                           "TButton": {"padding": 6}, "Accent.TButton": {"padding": 8, "font": ("Segoe UI", 10, "bold")}}.items():
            style.configure(name, **opts)
        left, middle, right = (ttk.Frame(self, padding=12) for _ in range(3))
        left.place(relx=0, rely=0, relwidth=0.30, relheight=1)
        middle.place(relx=0.30, rely=0, relwidth=0.36, relheight=1)
        right.place(relx=0.66, rely=0, relwidth=0.34, relheight=1)

        ttk.Label(left, text="1. Image", style="Head.TLabel").pack(anchor="w")
        ttk.Button(left, text="Choose PNG…", command=self.choose_image).pack(anchor="w", pady=4)
        self.image_label = ttk.Label(left, text="No image yet (a cut-out PNG with a transparent background works best).", wraplength=280)
        self.image_label.pack(anchor="w", pady=4)
        self.preview = tk.Label(left, bg="#2a2440", width=220, height=256)
        self.preview.pack(anchor="w", pady=6)
        ttk.Label(left, text="The portrait is framed automatically like every custom card (face size and position, EA's fades).",
                  wraplength=280).pack(anchor="w")

        ttk.Label(middle, text="2. Card design", style="Head.TLabel").pack(anchor="w")
        self.design_search = tk.StringVar()
        self.design_search.trace_add("write", lambda *_: self.fill_designs())
        ttk.Entry(middle, textvariable=self.design_search).pack(fill="x", pady=4)
        self.design_list = tk.Listbox(middle, height=10, bg="#17171b", fg="#e5e5e8", selectbackground="#7b2fd0", exportselection=False)
        self.design_list.pack(fill="x")
        self.design_list.bind("<<ListboxSelect>>", lambda _: self.show_design())
        self.design_preview = tk.Label(middle, bg="#111116")
        self.design_preview.pack(pady=6)
        self.in_pick = tk.BooleanVar(value=True)
        ttk.Checkbutton(middle, text="In the Special Designs pick (otherwise only the Admin Panel gives it)", variable=self.in_pick).pack(anchor="w")
        self.fill_designs()

        ttk.Label(right, text="3. Player name (English)", style="Head.TLabel").pack(anchor="w")
        row = ttk.Frame(right)
        row.pack(fill="x", pady=4)
        self.name = tk.StringVar()
        entry = ttk.Entry(row, textvariable=self.name)
        entry.pack(side="left", fill="x", expand=True)
        entry.bind("<Return>", lambda _: self.find_player())
        ttk.Button(row, text="Find", command=self.find_player).pack(side="left", padx=4)
        ttk.Label(right, text="4. Pick the player", style="Head.TLabel").pack(anchor="w", pady=(8, 0))
        self.player_list = tk.Listbox(right, height=8, bg="#17171b", fg="#e5e5e8", selectbackground="#7b2fd0", exportselection=False)
        self.player_list.pack(fill="x")
        self.player_list.bind("<<ListboxSelect>>", lambda _: self.pick_player())
        ttk.Label(right, text="5. Rating and club", style="Head.TLabel").pack(anchor="w", pady=(8, 0))
        row = ttk.Frame(right)
        row.pack(fill="x", pady=4)
        ttk.Label(row, text="Rating").pack(side="left")
        self.rating = tk.IntVar(value=90)
        ttk.Spinbox(row, from_=40, to=99, textvariable=self.rating, width=5).pack(side="left", padx=6)
        self.club = tk.StringVar()
        self.club_box = ttk.Combobox(right, textvariable=self.club, values=[c[0] for c in self.clubs])
        self.club_box.pack(fill="x")
        ttk.Label(right, text="6. Add it everywhere", style="Head.TLabel").pack(anchor="w", pady=(10, 0))
        self.go = ttk.Button(right, text="ADD, TEST AND DEPLOY", style="Accent.TButton", command=self.start)
        self.go.pack(fill="x", pady=4)
        self.log = tk.Text(right, height=12, bg="#0b0b0e", fg="#b5b5ba", wrap="word", font=("Consolas", 9))
        self.log.pack(fill="both", expand=True)

    # ---------------------------------------------------------------- steps
    def choose_image(self):
        path = filedialog.askopenfilename(title="Player picture", filetypes=[("PNG", "*.png"), ("Images", "*.png *.webp *.jpg *.jpeg")])
        if not path:
            return
        self.image_path = Path(path)
        self.image_label.configure(text=f"{self.image_path.name} (framing…)")
        threading.Thread(target=self._prepare_preview, daemon=True).start()

    def _prepare_preview(self):
        import add_card
        with tempfile.TemporaryDirectory() as scratch:
            original = add_card.HEADS
            add_card.HEADS = Path(scratch)
            try:
                add_card.install_head(self.image_path, 1, False)
                framed = Image.open(Path(scratch) / "p1.png").convert("RGBA")
                self.events.put(("preview", framed.copy()))
            except (SystemExit, OSError, ValueError) as error:
                self.events.put(("error", f"The picture could not be prepared: {error}"))
            finally:
                add_card.HEADS = original

    def fill_designs(self):
        query = plain(self.design_search.get())
        self.shown_designs = [d for d in self.designs if not query or query in plain(d[1]) or query == str(d[0])]
        self.design_list.delete(0, "end")
        for flag, name, _ in self.shown_designs:
            self.design_list.insert("end", f"{name}  (rarity {flag})")
        if self.shown_designs and query == "":
            self.design_list.selection_set(0)
            self.show_design()

    def show_design(self):
        selection = self.design_list.curselection()
        if not selection:
            return
        _, _, preview = self.shown_designs[selection[0]]
        if preview and Path(preview).exists():
            image = Image.open(preview).convert("RGBA")
            image.thumbnail((180, 240))
            self.design_image = ImageTk.PhotoImage(image)
            self.design_preview.configure(image=self.design_image, text="")
        else:
            self.design_preview.configure(image="", text="(no preview)", fg="#8e8e96")

    def find_player(self):
        query = plain(self.name.get())
        if len(query) < 2:
            messagebox.showerror("Card Maker", "Type the player's name.")
            return
        index = {}
        for rid, p in self.players.items():
            for name in {p.get("commonName") or "", p.get("name") or "", f"{p.get('firstName', '')} {p.get('lastName', '')}".strip(), p.get("lastName") or ""}:
                if name:
                    index.setdefault(plain(name), set()).add(rid)
        exact = index.get(query, set())
        close = set()
        for name in difflib.get_close_matches(query, list(index), n=12, cutoff=0.75):
            close |= index[name]
        close |= {rid for name, rids in index.items() if query in name for rid in rids} if not exact else set()
        # One row per player (his base card first), best known ratings first.
        rows = sorted({rid for rid in (exact or close) if int(rid) < (1 << 24)} or (exact or close),
                      key=lambda r: (-self.players[r].get("rating", 0)))[:25]
        self.matches = rows
        self.player_list.delete(0, "end")
        if not rows:
            messagebox.showerror("Card Maker", f'No player called "{self.name.get()}" is in the game\'s player list.')
            return
        if not exact:
            self.log_line(f'No exact "{self.name.get()}"; similar players are listed. Pick the right one.')
        for rid in rows:
            p = self.players[rid]
            label = p.get("commonName") or f"{p.get('firstName', '')} {p.get('lastName', '')}".strip()
            self.player_list.insert("end", f"{label} — {p.get('rating')} {p.get('preferredPosition')}, {p.get('teamName', '?')}  [{rid}]")
        if len(rows) == 1:
            self.player_list.selection_set(0)
            self.pick_player()

    def pick_player(self):
        selection = self.player_list.curselection()
        if not selection:
            return
        p = self.players[self.matches[selection[0]]]
        self.rating.set(max(p.get("rating", 80), 90))
        self.club.set(p.get("teamName", ""))

    # ---------------------------------------------------------------- add, test, deploy
    def start(self):
        if self.busy:
            return
        problems = []
        if not self.image_path:
            problems.append("choose the player's PNG (step 1)")
        if not self.design_list.curselection():
            problems.append("choose a design (step 2)")
        if not self.player_list.curselection():
            problems.append("find and pick the player (steps 3-4)")
        club = next((c for c in self.clubs if c[0] == self.club.get()), None)
        if self.club.get() and club is None:
            problems.append("choose a club from the list (step 5)")
        if problems:
            messagebox.showerror("Card Maker", "First " + "; ".join(problems) + ".")
            return
        base = int(self.matches[self.player_list.curselection()[0]])
        flag, design_name, _ = self.shown_designs[self.design_list.curselection()[0]]
        rating = int(self.rating.get())
        name = self.player_list.get(self.player_list.curselection()[0]).split(" — ")[0]
        if not messagebox.askyesno("Card Maker", f"Add {rating} {name} in {design_name} ({club[0] if club else 'his club'}), "
                                                 "test it and deploy it to the Anti Revival server?"):
            return
        self.busy = True
        self.go.configure(state="disabled")
        threading.Thread(target=self._pipeline, args=(base, flag, rating, club), daemon=True).start()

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
            dotnet = str(DOTNET) if DOTNET.exists() else "dotnet"
            self.events.put(("log", "Building and testing (about 5 minutes)…"))
            self._run([dotnet, "test", str(next(SERVER.glob("tests/*.UltimateTeam.Tests"))), "-c", "Debug", "-p:OutputPath=bin\\cardmaker\\",
                       "--filter", "FullyQualifiedName~CardMigrationsTests|FullyQualifiedName~DesignCardsTests.EveryDesignCard|"
                       "FullyQualifiedName~FullCatalogSnapshotPreserves"], cwd=SERVER, env=env)
        except (RuntimeError, ValueError, KeyError, IndexError) as error:
            self.events.put(("log", f"FAILED: {error}. Undoing the card…"))
            self._undo(before, added)
            self.events.put(("done", False))
            return
        try:
            self.events.put(("log", "Deploying to the Anti Revival server…"))
            self._run([PYTHON, str(ROOT / "deploy" / "deploy_fifa21.py"), "--heads", f"p{added['resourceId']}", "--card", str(added["resourceId"])])
            subprocess.run(["git", "add", "-A", "source/fifa21-online/runtime-source/ultimateteam21/custom-players.json",
                            "source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json",
                            f"source/fifa21-online/runtime-source/ultimateteam21/custom-playerheads/p{added['resourceId']}.dds",
                            f"source/fifa21-online/runtime-source/ultimateteam21/custom-playerheads/p{added['resourceId']}.png",
                            f"source/fifa21-server-src/database-setup/migrations/{added['migration']}", "source/fifa21-server-src/src"],
                           cwd=ROOT, check=False)
            subprocess.run(["git", "commit", "-m", f"Card Maker: {added['label']} (migration {added['version']})"], cwd=ROOT, check=False,
                           capture_output=True)
            self.events.put(("log", f"DONE: {added['label']} is live on the server (catalogue, Admin Panel and portrait checked) "
                                    "and committed locally."))
            self.events.put(("done", True))
        except RuntimeError as error:
            self.events.put(("log", f"DEPLOY FAILED: {error}. The card stays in this checkout; fix the problem and run "
                                    "deploy/deploy_fifa21.py again."))
            self.events.put(("done", False))

    def _undo(self, before, added):
        """Restores the files add_card.py changed (only when they were clean before) and removes the ones it created."""
        tracked = ["source/fifa21-online/runtime-source/ultimateteam21/custom-players.json",
                   "source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json"]
        tracked += [str(p.relative_to(ROOT)).replace("\\", "/") for p in SERVER.glob("src/*.UltimateTeam.Core/*.UltimateTeam.Core.csproj")]
        tracked += [str(p.relative_to(ROOT)).replace("\\", "/") for p in SERVER.glob("src/*.UltimateTeam.Core/Data/RelationalCatalogMetadataMigration.cs")]
        clean = [f for f in tracked if f not in before]
        if clean:
            subprocess.run(["git", "checkout", "--", *clean], cwd=ROOT, check=False)
        if added:
            for path in (SERVER / "database-setup" / "migrations" / added["migration"],
                         DATA / "custom-playerheads" / f"p{added['resourceId']}.dds", DATA / "custom-playerheads" / f"p{added['resourceId']}.png"):
                path.unlink(missing_ok=True)

    # ---------------------------------------------------------------- events
    def log_line(self, text):
        self.log.insert("end", text + "\n")
        self.log.see("end")

    def _drain(self):
        while not self.events.empty():
            kind, value = self.events.get()
            if kind == "log":
                self.log_line(value)
            elif kind == "error":
                messagebox.showerror("Card Maker", value)
            elif kind == "preview":
                board = Image.new("RGBA", value.size, (42, 36, 64, 255))
                board.alpha_composite(value)
                self.preview_image = ImageTk.PhotoImage(board)
                self.preview.configure(image=self.preview_image, width=220, height=256)
                self.image_label.configure(text=f"{self.image_path.name}: framed like every custom card.")
            elif kind == "done":
                self.busy = False
                self.go.configure(state="normal")
                (messagebox.showinfo if value else messagebox.showerror)("Card Maker", "The card is live." if value else
                                                                       "The card was not added. See the log.")
        self.after(150, self._drain)


if __name__ == "__main__":
    CardMaker().mainloop()
