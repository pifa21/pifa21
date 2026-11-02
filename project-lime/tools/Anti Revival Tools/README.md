# Anti Revival Tools

The owner's app, on the launcher's own design (`source/launcher/AntiRevival.Theme.xaml`). Build it with `build.ps1`; it
lands as `Anti Revival Tools.exe` in the project root.

| Folder | What |
|---|---|
| `app/` | The WPF app (C#): pages for FIFA 21 (Cards, Card designs, Accounts, Server, Admin Panel), FIFA 20 (Accounts, Server, Admin Panel) and both games (Launcher activity, Admin sign-in, Launcher updates). |
| `backend/` | The card engine (Python 3.14): `backend.py` (live previews, kept running by the app), `cardkit.py` (players, designs, framing, stats, rendering), `pipelines.py` (add card / add design / publish launcher: add, test, deploy), `remove_bg.py` (rembg, in `_build-tools/portrait-venv`). |

The server side of Accounts and Launcher activity is `deploy/linux/antirevival-accounts.py` (installed on the VPS as
`/usr/local/sbin/antirevival-accounts`). Admin sign-in writes `/etc/antirevival/panel-owner.json` (hash only), read by both
Admin Panels through `ANTIREVIVAL_PANEL_OWNER`.

Needs on the owner's PC: Python 3.14 with Pillow and NumPy (`py -3.14`), `_build-tools/portrait-venv` (rembg models in
`~/.rembg/models`), the .NET 10 SDK (`~/.dotnet10`), the VPS key `~/.ssh/antirevival_vps`.
