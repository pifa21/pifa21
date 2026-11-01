# Anti Revival FIFA 20 Relay Host

This small service forwards FIFA 20 host traffic for players who cannot reach the host through its router. It is a relay endpoint, not a game server: the FIFA 20 Host PC still runs the Anti Revival backend.

## Requirements

- A machine with a public IPv4 address that you control. A PC behind the same closed NAT as the FIFA 20 host cannot act as a public relay.
- Python 3.10 or newer. The relay uses only Python's standard library.
- Inbound access allowed by both the machine firewall and any VPS/provider firewall:
  - TCP 44322 (guest bridge)
  - TCP 44330 (host control and data streams)
  - UDP 44331 (host tunnel)
  - UDP 17502 (QoS probes)
  - UDP 31000–31019 (gameplay relay)

## Start the relay

Copy this whole folder to the public IPv4 machine. Run `run-relay.cmd` on Windows or `sh run-relay.sh` on Linux. The first run creates `relay-token.txt`; keep that file private. The relay stays in the foreground and prints its status. Stop it with Ctrl+C.

If your operating system or hosting provider has a firewall, add the ports above there as well. A successful `RELAY READY` line only proves that the process bound its local ports; a guest connection from a different network is still needed to prove public reachability.

## Connect the FIFA 20 host

1. In the FIFA 20 launcher's **Host → Relay** settings, enter this machine's public IPv4 address (or DNS name) and the contents of `relay-token.txt`, then save.
2. Press **Host & Play**. The launcher starts the host-side relay agent and adds the relay address to the invite code after the relay authenticates the host.
3. Guests on the same ZeroTier network can use the ZeroTier address. Guests outside that network choose **LAN** in their launcher; it tries the public relay address in the code.
4. Test with a second PC on another internet connection. The host's Relay and Invite rows should pass, and the guest's pinned bridge, QoS, sign-in and Blaze checks should pass.

Keep the relay token private; guests do not need it. One relay process supports one FIFA 20 host at a time. Use a separate public IPv4 address for another simultaneous host.
