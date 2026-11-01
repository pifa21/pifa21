#!/usr/bin/env bash
# The launcher download point on the VPS: http://<public IP>/launcher/ (TCP 80, open in the Azure network security group).
#   latest.json                 {"version": "4.0.2", "download": "http://<ip>/launcher/Anti-Revival-Launcher.exe", "notes": "…"}
#   Anti-Revival-Launcher.exe   the current launcher
# Every launcher reads latest.json at start and from Settings → Check for updates (AntiRevival.UpdateCheck).
# Publish a release:  sudo install -m 644 -o antirevival "Anti Revival Launcher.exe" /opt/antirevival/downloads/launcher/Anti-Revival-Launcher.exe
#                     then write latest.json with the new version.
set -euo pipefail
PRIVATE_IP=${PRIVATE_IP:-$(ip -4 route get 1.1.1.1 | awk '{for (i = 1; i < NF; i++) if ($i == "src") print $(i + 1)}')}
install -d -o antirevival -g antirevival -m 755 /opt/antirevival/downloads /opt/antirevival/downloads/launcher
cat > /etc/systemd/system/ar-downloads.service <<EOF
[Unit]
Description=Anti Revival launcher downloads (HTTP 80)
After=network-online.target

[Service]
User=antirevival
AmbientCapabilities=CAP_NET_BIND_SERVICE
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
ReadOnlyPaths=/opt/antirevival/downloads
ExecStart=/usr/bin/python3 -m http.server 80 --bind $PRIVATE_IP --directory /opt/antirevival/downloads
Restart=always

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload
systemctl enable --now ar-downloads
ufw allow 80/tcp comment 'launcher downloads' >/dev/null
systemctl is-active ar-downloads
