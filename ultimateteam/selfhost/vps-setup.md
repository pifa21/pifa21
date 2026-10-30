# PIFA 21 on a VPS, start to finish (self-host signer)

One person's path from an empty Ubuntu VPS and a new domain to "Check passes in `PIFA21Play.exe`". It uses the
self-host signer with player keys; Discord sign-in can be added afterwards ([README.md](README.md#optional-discord-sign-in)).
The reference for every step is [../deploy/README.md](../deploy/README.md) and [README.md](README.md); this page only
puts them in order. Status: written 2026-10-28 from those files; nobody has run it end to end on a real VPS yet.

Throughout, `play.example.com` is your launcher name and `203.0.113.10` is the VPS's IPv4 address. Replace both.

## 0. Before you start

- The helper EXEs rebuilt on Windows (`PIFA21-LocalAuthBridge.exe`, `PIFA21-MathBridge.exe`) are committed and pushed:
  the image copies the tracked files into the client pack players download.
- A VPS: x86-64 (not ARM), Ubuntu 24.04, 2 vCPU, 4 GB RAM, 40 GB disk or more is plenty for a group of friends.

## 1. The domain

At your registrar's (or Cloudflare's) DNS page, add one record:

| Type | Name | Value | Notes |
| --- | --- | --- | --- |
| `A` | `play` | `203.0.113.10` | TTL automatic. On Cloudflare, set it to **DNS only** (grey cloud), not proxied. |

- Do not add an `AAAA` record for that name: the stack is IPv4-only, and Let's Encrypt prefers IPv6 when one exists.
- The game itself never uses the domain (FIFA's hosts entry points at the IP). Only the launcher's HTTPS API does.
- Check it from your PC: `nslookup play.example.com` should print `203.0.113.10`. It can take a few minutes.

## 2. The VPS: user, Docker, swap, firewall

As root. If you log in as another user (Azure's `azureuser`, AWS's `ubuntu`), run `sudo -i` first.

```sh
apt update && apt -y upgrade
curl -fsSL https://get.docker.com | sh                 # Docker Engine + the compose plugin
adduser --disabled-password --gecos '' pifa            # its own primary group "pifa", never "docker"
usermod -aG docker pifa
loginctl enable-linger pifa                           # lets its restart worker run without a login
# Copy the SSH key you logged in with (root's, or the sudo user's after sudo -i).
mkdir -p ~pifa/.ssh && cp "$(getent passwd "${SUDO_USER:-root}" | cut -d: -f6)/.ssh/authorized_keys" ~pifa/.ssh/
chown -R pifa:pifa ~pifa/.ssh && chmod 700 ~pifa/.ssh && chmod 600 ~pifa/.ssh/authorized_keys
install -d -o pifa -g pifa /opt/pifa21

# 2 GB of swap: the first image build is the most memory-hungry step on a 4 GB box.
fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
echo '/swapfile none swap sw 0 0' >> /etc/fstab

ufw allow OpenSSH
ufw allow 80,443/tcp                                   # Caddy: certificate and launcher API
ufw allow 42230/tcp                                    # TLS redirector
ufw allow 18443:18446/tcp                              # FUT/Nucleus, Blaze, EASW, SSF
ufw allow 17502                                        # QoS, TCP and UDP
ufw allow 31000:31099/udp                              # gameplay relay (matches RELAY_PORT_* below)
ufw enable
```

If the provider also has its own firewall (Hetzner Cloud Firewall, AWS security groups, Azure network security
groups), open the same list there. On Azure the network security group is the firewall that matters; see
[On Azure](#on-azure).
Never open 5432, 18447, 18448, 18449 or 18450: they stay on the VPS's loopback.

From here on, work as `pifa` (`ssh pifa@203.0.113.10`).

## 3. The code

```sh
cd /opt/pifa21
git clone -b claude/selfhost-signer-launcher https://github.com/<owner>/<repo>.git .
cd ultimateteam/deploy
```

For a private repository, use a read-only deploy key or a fine-grained token with read access to that one repository.

## 4. `.env`

```sh
cp .env.example .env && chmod 600 .env
openssl rand -hex 32                                   # for POSTGRES_PASSWORD
nano .env
```

Set these and leave the rest as they are:

```ini
POSTGRES_PASSWORD=<the random value>
PUBLIC_IPV4=203.0.113.10
LAUNCHER_DOMAIN=play.example.com
LAUNCH_ISSUER=https://play.example.com/signer
COMPOSE_PROFILES=launcher,signer
PLAYER_MAX_OPEN_CLUBS=50
RELAY_PORT_START=31000
RELAY_PORT_END=31099
PG_MAX_CONNECTIONS=50
PG_SHARED_BUFFERS=1GB
PG_EFFECTIVE_CACHE_SIZE=2GB
PG_WORK_MEM=8MB
PG_MAINTENANCE_WORK_MEM=256MB
```

`LAUNCH_ES256_PUBLIC_KEY` is filled in at step 5. Leave `LAUNCH_HS256_SECRET` and `DISCORD_BOT_TOKEN` empty.

## 5. Build, keys, certificates, start

```sh
bash ./restart-worker.sh install                       # writes RESTART_WORKER_GID into .env
docker compose build                                   # server image and signer; 10-20 minutes the first time
docker compose run --rm --no-deps signer generate-key  # prints one line: the public key
nano .env                                              # LAUNCH_ES256_PUBLIC_KEY=<that line>
docker compose run --rm server generate-certs          # the game server's CA and certificates, once
docker compose up -d
docker compose ps                                      # db healthy; server, redirector, backup, caddy, signer running
```

- `generate-key` and `generate-certs` refuse to replace an existing key or set. Never pass `--force` once players exist:
  a new signer key or server CA locks everyone out.
- Caddy fetches the HTTPS certificate on its first start. If it fails, `docker compose logs caddy` names the reason
  (almost always DNS not pointing here yet, or port 80 closed).

## 6. Open the server

A fresh database starts in maintenance, with upstream's Discord roles as the only play roles. Clear both:

```sh
curl -s -X POST -H 'Content-Type: application/json' \
  -d '{"maintenance":false,"playRoles":"","bypassRoles":""}' \
  http://127.0.0.1:18448/panel/api/maintenance/blaze-access
```

With no play roles, everyone on the signer's player list may launch.

## 7. Add players

```sh
docker compose run --rm --no-deps signer add-player --discord-id <Discord user id> --name <club name>
```

It prints an `a21_...` key once; send it privately. In Discord: Settings → Advanced → Developer Mode, then right-click a
name → Copy User ID. The id becomes the player's club identity, so never reuse one for someone else.

Or use the player list page through a tunnel from your PC, with the server panel in the same tunnel:

```sh
ssh -N -L 18450:127.0.0.1:18450 -L 18448:127.0.0.1:18448 pifa@203.0.113.10
# http://127.0.0.1:18450/admin/  (players)    http://127.0.0.1:18448/panel/  (server panel)
```

If you log in with a key file (Azure's downloaded `.pem`, for example), add it, or the tunnel fails with
`Permission denied (publickey)`: `ssh -N -i <path to key> -L ...`. Keep the window open while you use the pages.

## 8. Check it

- Browser: `https://play.example.com/client/health` returns JSON (no certificate warning).
- On the VPS: `docker compose logs --tail 50 server` shows no repeating errors.

## 9. Play (Windows)

Build the launcher once, from `ultimateteam\selfhost` on the PC:

```powershell
dotnet publish Pifa21.SelfHost.Gui -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

Run `publish\PIFA21Play.exe`: server `https://play.example.com` → Save, Browse to `FIFA21.exe`, **Use a key…**, then
**Check**. Press **Play** only after Check passes. Stop the local launcher (**STOP ALL**) and quit FIFA first: local mode
and hosted mode must not overlap.

The pass is the FUT squad screen. If it fails, keep the launcher's log box and `trust-patch.log` and `auth-bridge.log`
from `%LOCALAPPDATA%\PIFA21\SelfHost\logs\fifa21`.

## On Azure

Everything above applies; these are the Azure-specific choices when creating the VM (portal: Virtual machines → Create).

- **Image:** Ubuntu Server 24.04 LTS, x64 Gen2. **Size:** `B2s` or `B2als_v2` (2 vCPU, 4 GB). B-series VMs are
  burstable: fine for a few players, but sustained CPU above the baseline uses up credits and then slows down.
- **Authentication:** SSH public key; username `azureuser`. **Public inbound ports:** allow SSH (22) only here; add the
  game ports afterwards in the network security group.
- **Disks:** raise the OS disk to 64 GB (Standard SSD is enough).
- **Networking:** a new **Standard** public IP, which is **static** (it must not change: `PUBLIC_IPV4` and the DNS
  record both hold it). Note it in the VM's Overview once created.
- **Management:** make sure **Auto-shutdown** is off, or the server stops every evening.

Then, in the VM's **Networking → Network settings → Create port rule → Inbound**, add (source Any, action Allow):

| Name | Protocol | Ports |
| --- | --- | --- |
| `https` | TCP | `80,443` |
| `game-tcp` | TCP | `42230,18443-18446,17502` |
| `game-udp` | UDP | `17502,31000-31099` |

The UDP range must match `RELAY_PORT_START`-`RELAY_PORT_END` in `.env` (step 4 sets 31000-31099; `.env.example` defaults
to 31999). The relay rotates through its whole range, so with a wider range in `.env` the first 50 matches after each
restart work and later ones lose their gameplay traffic.

Azure's Ubuntu image ships with `ufw` inactive. Either skip the `ufw` lines in step 2 (the security group is then the
only firewall), or run them as written; they allow SSH before enabling, so you do not lock yourself out.

`PUBLIC_IPV4` is the public IP from the Overview, not the VM's private `10.x` address: Azure forwards the public address
to the VM one-to-one, and FIFA and the relay need the public one. That the gameplay relay and QoS work through Azure's
address translation is **inferred, not tested**; the first two-player match is the test.

Outbound data beyond Azure's monthly free allowance is billed per GB. Relayed matches send every player's game traffic
through the VM, so watch Cost Management after the first sessions.

## Afterwards

- **Updates:** `git pull && docker compose build && docker compose up -d` in `ultimateteam/deploy`. Take a dump first:
  `docker compose run --rm --no-deps -T backup once predeploy` (what `remote-deploy.sh` runs).
- **Back up off the VPS:** the database dumps through the `offsite` service (Azure Blob Storage, see
  [Off-VPS copies](../deploy/README.md#off-vps-copies)). The `pifa21_signer-data` and `pifa21_certs` volumes hold
  private keys and are not uploaded; copy them somewhere private yourself once, and again after you regenerate them.
- **Automatic deploys:** see the next section. Until it is set up, do not merge to `main`: the workflow would fail.

## Automatic deploys from `main`

Every push to `main` builds the server and signer images (`ghcr.io/<owner>/pifa21-ultimateteam-server` and
`.../pifa21-selfhost-signer`, both tagged `sha-<7>`), then copies the deploy files to the VPS and runs
`remote-deploy.sh`: a `predeploy` dump, pull, `up`, and a health check (FUT 401, secure redirector, launcher API, and the
signer while `COMPOSE_PROFILES` names it). `.env`, certificates and volumes are never overwritten.

**The short way:** install the GitHub CLI once (`winget install --id GitHub.cli`, then `gh auth login` in a new window),
then from `ultimateteam\selfhost` on the PC that already logs in to the VPS:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Set-AutoDeploy.ps1 -Server 203.0.113.10 -Repository <owner>/<repo>
```

It does steps 1-3 below (environment, deploy key, host key, secrets and variables) and deletes the private key from the
PC afterwards. Then continue at step 4. By hand instead:

1. **A key for GitHub.** On your PC: `ssh-keygen -t ed25519 -f pifa21-deploy -C github-deploy`, and press Enter twice at the passphrase prompts (GitHub cannot type one; Windows PowerShell drops an empty `-N ''` argument). Append
   `pifa21-deploy.pub` to `/home/pifa/.ssh/authorized_keys` on the VPS. The private file `pifa21-deploy` goes to GitHub
   in step 3; delete your copy afterwards.
2. **The host key line.** Print it on the VPS, over the SSH session you already trust:
   `echo "203.0.113.10 $(cut -d' ' -f1,2 /etc/ssh/ssh_host_ed25519_key.pub)"`. (Windows' `ssh-keyscan` can fail with
   `choose_kex: unsupported KEX method`; reading the key on the server needs no fingerprint check either.)
3. **GitHub:** repository Settings → Environments → New environment `production`. Deployment branches: "Selected
   branches and tags", add `main`. Then add:
   - secrets `VPS_SSH_KEY` (the whole private key file) and `VPS_KNOWN_HOSTS` (the `ssh-keyscan` line);
   - variables `VPS_HOST=203.0.113.10`, `VPS_USER=pifa`, and `VPS_DEPLOY_DIR=/opt/pifa21/ultimateteam/deploy` (the
     folder that already holds your `.env`; the default `/opt/pifa21` would have none).
4. **The VPS firewall** must let GitHub's runners reach SSH (port 22 from any address, key login only).
5. **Merge to `main`**, then watch Actions. After the first deploy, put the checkout on `main` so it matches what CI
   copies: `cd /opt/pifa21 && git checkout -- . && git checkout main && git pull` (`.env`, `backups/` and
   `restart-requests/` are ignored by Git and stay).

From then on, deploy by pushing to `main`; `git pull` and `docker compose build` on the VPS are no longer needed. To roll
back, push a revert to `main` (migrations are not undone; the `predeploy` dump is in `backups/`).
