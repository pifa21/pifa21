#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")"

if [ ! -f relay-token.txt ]; then
    python3 anti_revival_relay.py new-token --out relay-token.txt
    chmod 600 relay-token.txt
    echo "Copy the contents of relay-token.txt into the FIFA 20 launcher's Host -> Relay settings."
fi

exec python3 anti_revival_relay.py serve --token-file relay-token.txt --bind 0.0.0.0
