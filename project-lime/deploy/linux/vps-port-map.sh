#!/usr/bin/env bash
# Publishes the game services on the ports the Azure network security group lets in (owner's rules, 2026-11-01):
#   TCP 42230, 18443-18446, 17502, 443 and UDP 17502, 31000-31099.
# FIFA 21: 18443 -> Blaze 44321, 18444 -> FUT 8090, 18445 -> EASW 42232, 18446 -> SSF 10853 (launcher: VpsEdition.Fifa21Port).
# FIFA 20: 443 -> bridge 44322 (the launcher's AR20 code says 443); QoS UDP 31099 and relay UDP 31050-31069 are set in
#          host-settings.json (advertised_qos_port, gameplay_relay_port_start/end), so they need no forwarding.
# The rules live in /etc/ufw/before.rules (*nat), so they survive reboots. Safe to run again.
set -euo pipefail
PRIVATE_IP=${PRIVATE_IP:-$(ip -4 route get 1.1.1.1 | awk '{for (i = 1; i < NF; i++) if ($i == "src") print $(i + 1)}')}
RULES=/etc/ufw/before.rules
BEGIN='# BEGIN antirevival port map'
END='# END antirevival port map'
block="$BEGIN
*nat
:PREROUTING ACCEPT [0:0]
-A PREROUTING -d $PRIVATE_IP -p tcp --dport 18443 -j DNAT --to-destination $PRIVATE_IP:44321
-A PREROUTING -d $PRIVATE_IP -p tcp --dport 18444 -j DNAT --to-destination $PRIVATE_IP:8090
-A PREROUTING -d $PRIVATE_IP -p tcp --dport 18445 -j DNAT --to-destination $PRIVATE_IP:42232
-A PREROUTING -d $PRIVATE_IP -p tcp --dport 18446 -j DNAT --to-destination $PRIVATE_IP:10853
-A PREROUTING -d $PRIVATE_IP -p tcp --dport 443 -j DNAT --to-destination $PRIVATE_IP:44322
COMMIT
$END"
cp "$RULES" "$RULES.antirevival-backup"
# Replace an earlier copy of the block, then put it first (the *nat table must come before *filter).
sed -i "/^$BEGIN\$/,/^$END\$/d" "$RULES"
{ printf '%s\n' "$block"; cat "$RULES"; } > "$RULES.new" && mv "$RULES.new" "$RULES"
ufw allow 31050:31069/udp comment 'FIFA 20 relay' >/dev/null
ufw allow 31099/udp comment 'FIFA 20 QoS' >/dev/null
ufw reload >/dev/null
iptables -t nat -S PREROUTING | grep -c DNAT | xargs echo "DNAT rules:"
