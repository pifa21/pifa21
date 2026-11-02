#!/usr/bin/env bash
# Installs the Anti Revival FIFA 21 server and its TLS redirector as systemd services (start at boot, restart on failure).
# Run as azureuser (sudo). Expects /opt/antirevival/fifa21/{bin,data,certs,config} and /etc/antirevival/fifa21.env.
set -euo pipefail
PRIVATE_IP="${PRIVATE_IP:-$(ip -4 -o addr show eth0 | awk '{print $4}' | cut -d/ -f1)}"
PUBLIC_IP="${PUBLIC_IP:?set PUBLIC_IP to the VPS public address}"
ROOT=/opt/antirevival/fifa21

id antirevival >/dev/null 2>&1 || sudo useradd --system --home /opt/antirevival --shell /usr/sbin/nologin antirevival
sudo chown -R antirevival:antirevival /opt/antirevival
sudo chown root:antirevival /etc/antirevival/fifa21.env
sudo chmod 640 /etc/antirevival/fifa21.env

ARGS="serve --host $PRIVATE_IP --lsx-mode off --player-identity-mode peer-ip --gameplay-relay on --gameplay-relay-bind $PRIVATE_IP --gameplay-relay-advertised $PUBLIC_IP --gameplay-relay-port-start 31000 --gameplay-relay-port-end 31019 --panel-api-port 18448 --panel-admins $ROOT/config/panel-admins.json"

unit() {   # name description exec-arguments [requires-postgres]
  local after="network-online.target" requires=""
  if [ "${4:-}" = pg ]; then after="$after postgresql.service"; requires="Requires=postgresql.service"; fi
  sudo tee "/etc/systemd/system/$1.service" >/dev/null <<EOF
[Unit]
Description=$2
After=$after
Wants=network-online.target
$requires

[Service]
User=antirevival
Group=antirevival
WorkingDirectory=$ROOT
EnvironmentFile=/etc/antirevival/fifa21.env
ExecStart=$ROOT/bin/AntiRevival21-UltimateTeam-Server $3
Restart=always
RestartSec=5
LimitNOFILE=65536
NoNewPrivileges=true
ProtectSystem=full
PrivateTmp=true

[Install]
WantedBy=multi-user.target
EOF
}
unit ar21-server "Anti Revival FIFA 21 server (Blaze, FUT, relay, Admin Panel)" "$ARGS" pg
unit ar21-redirector "Anti Revival FIFA 21 TLS redirector (port 42230)" "redirector"
sudo systemctl daemon-reload
sudo systemctl enable --now ar21-redirector ar21-server
sleep 5
systemctl is-active ar21-redirector ar21-server
