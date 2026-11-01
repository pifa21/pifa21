# Anti Revival — Project Lime

One launcher for **FIFA 20 and FIFA 21 Ultimate Team**, with every club, match and admin action on one central server
(an Azure Ubuntu VPS). Players press **Play**; nobody hosts and players never connect to each other: both game servers
refuse a match without their own relay.

| Folder | What |
|---|---|
| `source/launcher` | The Windows launcher: choose FIFA 21/20 and an account, press Play (no updater; new versions are new exes) |
| `source/fifa21-server-src` | FIFA 21 server (C#, .NET 10), Admin Panel (React), database migrations 001-217 |
| `source/fifa20-online` | FIFA 20 server (Python), FIFA 20 Admin Panel |
| `deploy/linux` | VPS service, backup and install scripts |
| `tools` | Owner tools |

**Download the launcher:** the latest release of this repository.
**Run, build, deploy and operate:** [DEPLOY-VPS.md](DEPLOY-VPS.md).
