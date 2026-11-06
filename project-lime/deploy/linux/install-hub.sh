#!/usr/bin/env bash
# Anti Grind hub on the VPS (owner, 2026-11-06): Discord sign-in, dashboard, friends, tournaments, scheduling, match
# notifications. It takes over the download server's unit (ar-downloads, HTTP 80): /launcher/* is served exactly as before
# (same files, same journal line format, which antirevival-accounts "launches" reads) and /api/* is new.
#
#   sudo bash install-hub.sh <folder with hub.py, store.py, bracket.py, games.py, discord.py>
#
# Secrets live only in /etc/antirevival/hub.env (root:antirevival 640). Set them without them ever reaching a command line:
#   printf '%s' "<client secret>" | sudo antigrind-hub set-secret DISCORD_CLIENT_SECRET
#   printf '%s' "<bot token>"     | sudo antigrind-hub set-secret DISCORD_BOT_TOKEN
#   sudo antigrind-hub set DISCORD_GUILD_ID 123... ; sudo antigrind-hub set DISCORD_INVITE https://discord.gg/...
# Admin requests (Anti Revival Tools runs these over SSH): sudo antigrind-hub admin GET /admin/status
set -euo pipefail
SRC=${1:?folder with the hub files}
PRIVATE_IP=${PRIVATE_IP:-$(ip -4 route get 1.1.1.1 | awk '{for (i = 1; i < NF; i++) if ($i == "src") print $(i + 1)}')}
install -d -o root -g antirevival -m 755 /opt/antirevival/hub
install -d -o antirevival -g antirevival -m 750 /var/lib/antigrind-hub
for f in hub.py store.py bracket.py games.py discord.py; do
  install -m 644 -o root -g antirevival "$SRC/$f" "/opt/antirevival/hub/$f"
done
ENV=/etc/antirevival/hub.env
if [ ! -f "$ENV" ]; then
  umask 027
  cat > "$ENV" <<EOF
DISCORD_CLIENT_ID=1554984399089701005
DISCORD_REDIRECT_URI=http://127.0.0.1:47613/callback
HUB_ADMIN_TOKEN=$(head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40)
HUB_DB=/var/lib/antigrind-hub/hub.sqlite3
HUB_DOWNLOADS=/opt/antirevival/downloads
PUBLIC_BIND=$PRIVATE_IP
EOF
fi
chown root:antirevival "$ENV"
chmod 640 "$ENV"

cat > /usr/local/sbin/antigrind-hub <<'EOF'
#!/usr/bin/env bash
# antigrind-hub admin METHOD PATH [JSON] | set NAME VALUE | set-secret NAME (value on stdin) | status
set -euo pipefail
ENV=/etc/antirevival/hub.env
case "${1:-}" in
  admin)
    shift
    set -a; . "$ENV"; set +a
    exec python3 /opt/antirevival/hub/hub.py admin "$@" ;;
  set|set-secret)
    NAME=${2:?name}
    [[ "$NAME" =~ ^(DISCORD_CLIENT_ID|DISCORD_CLIENT_SECRET|DISCORD_REDIRECT_URI|DISCORD_BOT_TOKEN|DISCORD_GUILD_ID|DISCORD_INVITE)$ ]] \
      || { echo '{"ok": false, "error": "unknown setting"}'; exit 2; }
    if [ "$1" = set-secret ]; then VALUE=$(cat); else VALUE=${3-}; fi
    [[ "$VALUE" =~ ^[A-Za-z0-9_.:/+=-]*$ ]] || { echo '{"ok": false, "error": "unexpected characters"}'; exit 2; }
    TMP=$(mktemp "$ENV.XXXX")
    grep -v "^$NAME=" "$ENV" > "$TMP" || true
    [ -n "$VALUE" ] && printf '%s=%s\n' "$NAME" "$VALUE" >> "$TMP"
    chown root:antirevival "$TMP"; chmod 640 "$TMP"; mv "$TMP" "$ENV"
    systemctl restart ar-downloads
    echo "{\"ok\": true, \"set\": \"$NAME\"}" ;;
  status)
    set -a; . "$ENV"; set +a
    exec python3 /opt/antirevival/hub/hub.py admin GET /admin/status ;;
  *) echo "usage: antigrind-hub admin|set|set-secret|status"; exit 2 ;;
esac
EOF
chmod 750 /usr/local/sbin/antigrind-hub

cat > /etc/systemd/system/ar-downloads.service <<EOF
[Unit]
Description=Anti Grind hub: launcher downloads, Discord sign-in, tournaments (HTTP 80)
After=network-online.target postgresql.service

[Service]
User=antirevival
EnvironmentFile=$ENV
AmbientCapabilities=CAP_NET_BIND_SERVICE
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
ReadOnlyPaths=/opt/antirevival/downloads /opt/antirevival/hub
ReadWritePaths=/var/lib/antigrind-hub
ExecStart=/usr/bin/python3 /opt/antirevival/hub/hub.py serve
Restart=always
RestartSec=2

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable ar-downloads >/dev/null
systemctl restart ar-downloads
for i in $(seq 1 20); do
  curl -fsS "http://$PRIVATE_IP/api/health" >/dev/null 2>&1 && break
  sleep 0.5
done
curl -fsS "http://$PRIVATE_IP/api/health"; echo
curl -fsS -o /dev/null -w "launcher/latest.json %{http_code}\n" "http://$PRIVATE_IP/launcher/latest.json?from=tools"
systemctl is-active ar-downloads
