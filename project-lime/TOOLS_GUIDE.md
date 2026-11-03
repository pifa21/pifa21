# Anti Revival — Tools Guide

Every tool in this project: what it does, how to use it, and why it exists.

Most of them live in one app, **Anti Revival Tools** (`Anti Revival Tools.exe` in the project root). It looks like the
players' launcher: a **FIFA 21 / FIFA 20** switch at the top, that game's tools on the left, and tools for **both games**
underneath. The rest are scripts for the VPS and for building, listed at the end.

**Before you start**

| Needed for | What |
|---|---|
| Everything on the server (accounts, deploys, panels, sign-in) | The VPS key at `%USERPROFILE%\.ssh\antirevival_vps` |
| Cards, designs, Game tools | Python 3.14 with Pillow and NumPy (`py -3.14`) |
| Background removal | `_build-tools\portrait-venv` and its models in `%USERPROFILE%\.rembg\models` |
| Card tests, building the server or the launcher | The .NET 10 SDK in `%USERPROFILE%\.dotnet10` |
| UI art export, data miner, client mod | The Frostbite Modding Tool at `D:\Tools\FrostbiteModdingTool` |

The bottom-left corner of the app shows whether the server is online, the launcher version players have, and whether the
card engine (the Python part that draws cards) is ready.

**Safety rules built into the tools:** every change on the server backs up both databases first; no tool removes a player
from a club; passwords are never shown or stored in plain text; no tool starts FIFA.

---

## Contents

**FIFA 21:** [Cards](#cards) · [Custom Cards](#custom-cards) · [Card designs](#card-designs) · [Game tools](#game-tools) ·
[Accounts](#accounts-fifa-21) · [Server](#server) · [Admin Panel](#admin-panel)

**FIFA 20:** [Accounts](#accounts-fifa-20) · [Server](#server) · [Admin Panel](#admin-panel)

**Both games:** [Launcher activity](#launcher-activity) · [Admin sign-in](#admin-sign-in) · [Launcher updates](#launcher-updates)

**Outside the app:** [Server and build scripts](#server-and-build-scripts) · [Other folders](#other-folders)

---

## FIFA 21

### Cards

**Purpose:** make a new custom card and put it in the game, from a player photo to a live card, in one place.

**What it does:** removes the photo's background, frames the player like every custom card, lets you choose the design,
player, club, rating and every stat, shows the card exactly as FIFA 21 draws it, then adds it, tests it and deploys it.

**How to use it**

1. **Player picture** — *Choose picture…* or drop a PNG / JPG / WebP on the panel.
   - Every background-removal tool cuts the player out, fastest first. Each tile shows its cut-out and the card it makes:
     | Tool | Good for |
     |---|---|
     | BiRefNet Portrait | Best hair and edges (slowest, ~30 s) |
     | ISNet | Sharp outline, keeps shirts well (~5 s) |
     | U²-Net Human | Fast, softer edges (~4 s) |
     | Keep as is | A picture that already has no background |
   - Click the tile that looks best.
   - The picture is framed automatically like the Błaszczykowski card: face size from the face, hair just below the top,
     head on the right.
   - Adjust it if you like: **drag** the picture on the card, **mouse wheel** or the slider to zoom, *Auto frame* to go back,
     *Centre*, *Save PNG…* to save the preview.
   - **Icon look** (checkbox): the green Icon cards' treatment. The kit loses its crest, sponsor and maker's logos below the
     chin (stripes and folds stay) and the picture turns FIFA's warm, darker Icon tone.
2. **Design** — pick from the grid (Anti Revival red / green / teal, imported designs, EA designs); type to search by name
   or number.
3. **Player** — type a name and pick from the suggestions (accents don't matter: "blasz" finds Błaszczykowski). The card
   uses that player's face data, nation and stats. **Club** works the same way and is filled in from the player.
   Set **position** and **rating** (− / + or type it).
4. **Stats** — the six ratings (PAC SHO PAS DRI DEF PHY, or the goalkeeper's six). Change one and the attributes behind it
   move so FIFA's formulas give that rating. *Edit every attribute* shows all 35 attributes; the six ratings follow them.
   Changing the rating moves every attribute. *Reset stats to the player's* starts again.
5. **Add to the game**
   - *Also in the Custom Cards pick*: off means only the Admin Panel can give the card.
   - *Deploy to the server when the tests pass*: off keeps the card in the project only.
   - **ADD, TEST AND DEPLOY**: adds the card (`add_card.py`), builds the server and runs the card tests (about 5 minutes),
     uploads to the server (databases backed up first), checks the card is in the catalogue and its portrait is served,
     and saves it in the project's history (git commit). If the tests fail, the card is removed again and nothing changes.

Players get the card without a launcher update; they see it the next time FIFA 21 starts.

> Players with no detailed stats in the game's data (about 2,000, e.g. Morsy) get their attributes filled in from their
> six ratings, so their cards work like any other.

### Custom Cards

**Purpose:** see and manage every custom card in FIFA 21 — what exists, where it is installed, who owns it.

**What it shows:** all custom cards (196) with their pictures, and four counts: total, live on the server, owned by clubs,
disabled. Filter (all, added here, live, owned by clubs, disabled, not on the server) or search by name, design, club or
id. Select a card to see:

- **In the game** — which picks and SBCs hand it out (Custom Cards pick, Special Designs pick, Custom Icons pick, SBC
  reward, Pro Card Pack, Admin Panel only).
- **On the server** — its catalogue entry, how many clubs own it and how many copies, its portrait file, its migration.
- **Installed in the project** — every file that makes it (data, rules, migration, portrait); *Show* opens the folder.

**Actions**

| Button | What it does |
|---|---|
| **Edit image** | Opens the card on the Cards page in edit mode with its current picture. Move or zoom it, or choose a new photo (background-removal tools and Icon look as usual). **Save picture and sync** uploads the new portrait (the old one is kept in the tools cache). Every club that owns the card sees it the next time FIFA 21 starts. Stats and design stay as they are. |
| **Disable / Enable** | A disabled card is no longer given out by any pick or pack. Clubs keep the copies they own, and the Admin Panel can still give it. The FIFA 21 server restarts once. |
| **Delete** | Removes a card completely — only for a card added here that never reached the server. A live card can't be deleted, because that would take players out of clubs; disable it instead. |

### Card designs

**Purpose:** add a new card design (like the red and green Anti Revival cards) for new cards to use.

**How to use it**

1. *Choose card picture…* — a picture of the whole card design.
2. Drag the four corner dots onto the card's frame.
3. Type a **name** and choose the **text colour** (automatic, white, dark or gold).
4. Check **In the game**: the design with a real card on it.
5. **ADD DESIGN, TEST AND DEPLOY** — makes the card art FIFA downloads, its rarity and pack reveal (`add_design.py`), runs
   the design tests, uploads the art to the server and saves it. Restart the app to use the new design on the Cards page.

### Game tools

**Purpose:** FIFA 21 asset and data tools (from Project-21-V2's `tools` folder, in `tools/fifa21-game-tools`). Pick a tool,
fill in its fields (sensible defaults are filled in), press **RUN**; the log shows the output and *Open output folder*
opens the result. Each tool shows whether it is **Ready** or what it still needs. None of them starts the game.

| Tool | Purpose | How to use it |
|---|---|---|
| **Card art (PNG to DDS)** | Turns a transparent PNG into a FIFA 21 DDS (DXT5, one mip) — the PromoFit v4 converter, rebuilt so it doesn't need `texconv.exe`. | Choose the PNG, optionally the card's resource id (the file becomes `p<id>.dds`), the size (180×180 = PromoFit v4, 220×256 = today's custom portraits), scale and X / Y offsets. The preview shows the DDS exactly as FIFA decodes it. To change a live card's picture, use Custom Cards → Edit image instead. |
| **DDS to PNG previews** | Writes a lossless PNG beside every `p*.dds` portrait in a folder, so you can see what FIFA gets. | Pick the folder (default: this project's custom portraits) and run. |
| **DXT encoder self-test** | Checks the project's DXT encoder (used for every portrait and card art) against an independent decoder. | Run; it should end with `OK`. |
| **Currency artwork** | Adapts the token artwork (SVG or PNG) to FIFA 21's 12 currency textures, with a report. | Needs the native textures exported from the game (UI art export); choose them, the single-diamond and wide artwork, optionally a compact one, and an output folder. |
| **FIFA 21 UI art export** | Read-only export of the game's FUT and shared UI pictures into PNGs, a searchable `index.html` and indexes. | Needs the Frostbite Modding Tool's asset cache and a legacy asset inventory (`legacy-index.json`). *Limit* exports a sample (0 = everything, slow). |
| **FIFA 21 database miner** | Extracts the game's databases and exports every table as JSON (the source of the player catalogue). | Builds against the Frostbite Modding Tool, then reads the game (the first run builds FMT's cache, a few minutes). FMT can't yet read FIFA 21's database files itself, so for full tables give it an already extracted databases folder. |
| **Client mod (captions, currency text and art)** | Builds the one `.fbmod` with the Top 25 captions, the currency text in 21 languages and the currency artwork, checking every change. | FIFA must be closed. *Compile* also builds and verifies the mod data (copies about 40 GB). Its profile only accepts the game build it was made for. |
| **Client mod package (check / prepare)** | Checks or prepares the client-mod hand-off package for a FIFA21.exe. | Needs the extracted hand-off package (with its compiled tool). *Validate only* checks it without touching game data. |
| **Promo groups migration** | Rebuilds the promo-groups migration (076) from the promo CSVs; the same CSVs always give the same file. | Choose the output file and run (it writes only that file). |
| **Repair a portrait from its photo** | Re-frames a portrait from its original photo, keeping the head and extending the lower body (as Dost's was repaired). | Choose the photo, the original `p<id>.dds` and an output folder; inspect the result before installing it. |

### Accounts (FIFA 21)

**Purpose:** see every account on the server from every device, and manage them.

**What it shows:** counts (accounts, clubs, played this week) and every club: its account name, type (*Account*, *No name*
— a device that played without an account — or *Deleted*), when and from which address it last played, sessions, coins,
and when the club was made. Search by name, address or club.

**Actions**

| Action | What it does |
|---|---|
| **Create** (top right) | A new account name every player's launcher offers at its next start. Its club is made the first time someone plays with it. Built-in names are shown as chips; ✕ removes a name added here (its club stays). |
| **Rename…** | The club (coins, players, squads) moves to the new name; the player signs in with the new name from then on. |
| **Name it…** | Gives a no-name club an account name, so that account owns it. |
| **Delete** | Detaches the club from its account; the club is kept and can be restored (tick *Deleted*, then *Restore…*). Signing in with that name again starts a new club. |

Rename, delete and restore back up the databases first and restart the FIFA 21 server once (a few seconds).

### Server

**Purpose:** check and look after the game server on the VPS (one page for FIFA 21, one for FIFA 20).

**What it shows:** whether the server and database are running, the database's migration (FIFA 21) or account count
(FIFA 20), the last backup, VPS uptime and free disk, and the newest log lines. *Refresh* reads them again.

| Button | What it does |
|---|---|
| Back up the databases now | Backs up both games' databases on the VPS. |
| Restart the server | Restarts that game's server (players in a match are disconnected). |
| Upload every portrait and design *(FIFA 21)* | Uploads all custom portraits and card design art. |
| Rebuild and deploy the server *(FIFA 21)* | Builds the server from this project, backs up, uploads and restarts it, then checks the migration. |

### Admin Panel

**Purpose:** open the game's web Admin Panel (players, clubs, packs, SBCs, cards, matches, rules…) safely.

**How to use it:** *OPEN THE PANEL*. The panel never faces the internet: the app opens an encrypted tunnel to it with your
VPS key and keeps it open while the app runs. Sign in with the name and password set under [Admin sign-in](#admin-sign-in)
(until you set one, the built-in `kevin`). FIFA 21's panel is `http://127.0.0.1:18448/panel/`, FIFA 20's
`http://127.0.0.1:18460/`.

---

## FIFA 20

### Accounts (FIFA 20)

Every FIFA 20 account on the server with its persona, status, last sign-in, sessions and creation date. **Rename…**
changes the user and persona name; **Disable** signs the account out and stops it signing in (**Enable** undoes it); both
back up first. The server's own account is shown but can't be changed. New account names are created the same way as for
FIFA 21 (they appear in every launcher).

The [Server](#server) and [Admin Panel](#admin-panel) pages work as for FIFA 21.

---

## Both games

### Launcher activity

**Purpose:** see when players' launchers were opened and by whom.

**What it shows:** for the last 24 hours, 7 or 30 days: launcher starts, players, addresses and when one was last opened,
then every start with its time, the account that address plays (from its FIFA 21 sessions) and the address. An address
that hasn't played FIFA 21 yet shows *not played yet*. Passwords are never shown — player accounts don't have any.

### Admin sign-in

**Purpose:** change the name and password of both Admin Panels at any time.

**How to use it:** type the new name, the new password twice (at least 10 characters), **SAVE ON THE SERVER**. The password
never leaves your PC: only a hash (PBKDF2-SHA256, random salt) is stored on the VPS. Anyone signed in with the old password
is signed out. Nobody can read the password back, so keep it safe; to replace a forgotten one, set a new one here.

### Launcher updates

**Purpose:** update the one launcher every player has.

**What it shows:** the version on the server and its notes; *Copy download link* copies the download page for new players.

**How to use it:** type what changed (players see it), **BUILD AND PUBLISH**. The launcher is built as the next version and
published; every player's launcher installs it at its next start, downloading only the files that changed. New cards and
designs don't need this — they reach players from the server.

---

## Server and build scripts

These run from a terminal in the project root (`py -3.14 …`); the app uses them behind its buttons.

| Script | Purpose |
|---|---|
| `deploy/deploy_fifa21.py` | Deploys the FIFA 21 server and card data to the VPS: build, backup, upload, restart, verify. `--status`, `--backup`, `--skip-build` (data only), `--content` (design art), `--heads p<id>` / `all`, `--card <id>` (verify a card). |
| `deploy/publish_launcher_update.py` | Uploads a built launcher update (only new files) and its version file, last. |
| `deploy/linux/antirevival-accounts.py` | On the VPS as `sudo antirevival-accounts`: `list`, `launches`, `cards`, `rename21` / `delete21`, `rename20` / `delete20` / `restore20`, `launcher-add` / `launcher-remove`. Every change backs up first. |
| `deploy/linux/backup-databases.sh` | The nightly backup of both databases into `/var/backups/antirevival` (kept 14 days); also run before every change as `antirevival-backup`. |
| `deploy/linux/install-*.sh`, `vps-port-map.sh` | One-time VPS setup: services, the launcher download server, the port mapping to the open Azure ports. |
| `source/fifa21-server-src/database-setup/custom-cards/add_card.py` | Adds one custom card (data, rules, portrait, migration); `--remove <id>` undoes the newest. The Cards page uses it. |
| `…/custom-cards/add_design.py` | Adds one card design; `--remove <rarity>` undoes the newest. The Card designs page uses it. |
| `…/tools/custom-cards/make-designs.py` | Regenerates every design's card art, tunables and pack reveal. |
| `…/tools/custom-cards/icon_look.py` | The green Icon picture treatment (shared by the app and `make-design-portraits.py`). |
| `source/Publish-AntiRevival-Launcher.ps1` | Builds the launcher (the Launcher updates page runs it). |
| `tools/Anti Revival Tools/build.ps1` | Builds `Anti Revival Tools.exe`. |

## Other folders

| Folder | What |
|---|---|
| `tools/Anti Revival Tools/` | The app: `app/` (the window and pages, C#), `backend/` (the card engine and the add / test / deploy jobs, Python). |
| `tools/fifa21-game-tools/` | The Game tools and their list (`tools.json`). |
| `tools/scripts/Open Admin Panels (VPS).cmd` | Opens both Admin Panels without the app (closing its window closes the tunnel). |
| `tools/legacy/` | Old host-era tools (remote admin for self-hosted servers, icon repair, add accounts); not needed with the VPS. |
| `tools/portrait-photos/` | Source photos of the custom cards' portraits. |
| `tools/Branding/` | The Anti Revival logo. |
