#!/usr/bin/env bash
# Installs the Anti Revival FIFA 20 server as a systemd service (start at boot, restart on failure).
# Expects /opt/antirevival/fifa20/{venv,fifa20-online,home} (host-prepare done) and /etc/antirevival/fifa20.env
# (AR20_DATABASE_URL=postgresql://antirevival20:<password>@127.0.0.1:5432/antirevival20).
set -euo pipefail
ROOT=/opt/antirevival/fifa20
id antirevival >/dev/null 2>&1 || sudo useradd --system --home /opt/antirevival --shell /usr/sbin/nologin antirevival
sudo chown -R antirevival:antirevival "$ROOT"
sudo chown root:antirevival /etc/antirevival/fifa20.env
sudo chmod 640 /etc/antirevival/fifa20.env
sudo tee /etc/systemd/system/ar20-server.service >/dev/null <<EOF
[Unit]
Description=Anti Revival FIFA 20 server (bridge, Blaze, FUT, relay, Admin Panel)
After=network-online.target postgresql.service
Wants=network-online.target
Requires=postgresql.service

[Service]
User=antirevival
Group=antirevival
WorkingDirectory=$ROOT/fifa20-online
EnvironmentFile=/etc/antirevival/fifa20.env
Environment=PYTHONUNBUFFERED=1
ExecStart=$ROOT/venv/bin/python anti_revival_fifa20.py host-serve --home $ROOT/home
Restart=always
RestartSec=5
LimitNOFILE=65536
NoNewPrivileges=true
ProtectSystem=full
PrivateTmp=true

[Install]
WantedBy=multi-user.target
EOF
sudo systemctl daemon-reload
sudo systemctl enable --now ar20-server
sleep 5
systemctl is-active ar20-server
