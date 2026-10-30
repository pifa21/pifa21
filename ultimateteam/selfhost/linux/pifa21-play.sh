#!/usr/bin/env bash
# EXPERIMENTAL: plays a self-hosted PIFA 21 server from Linux by running pifa21-play.exe inside FIFA 21's Wine/Proton
# prefix (see README.md beside this file). The launcher does the Windows work inside the prefix; this wrapper does the one
# Linux-side step: when the launcher prints "[ROUTE] <ip>" it points spring18.gosredirector.ea.com at the server in
# /etc/hosts (Wine resolves names through the host), and removes that entry on "[UNROUTE]", on exit or on Ctrl+C.
#
#   pifa21-play.sh setup --server https://play.example.com --key a21_... --game 'Z:\home\me\Games\FIFA 21\FIFA21.exe'
#   pifa21-play.sh check | status | play
#
# Environment:
#   PIFA21_RUNNER    how to run a Windows program in FIFA's prefix (default "wine"); for Proton, for example
#                      "umu-run" with WINEPREFIX, GAMEID and PROTONPATH set as you start FIFA.
#   WINEPREFIX         the prefix FIFA 21 runs in. The trust patch and auth bridge must share FIFA's wineserver.
#   PIFA21_PLAY_EXE  pifa21-play.exe (default: beside this script).
#   PIFA21_NATIVE_UCRT=0  do not add ucrtbase=n,b to WINEDLLOVERRIDES. With it, the client pack's maths bridge can load
#                      its pinned Microsoft ucrtbase.dll into FIFA (Windows players' maths); without it Wine returns its own
#                      ucrtbase, the bridge fails, and online matches against Windows players may desync (README.md).
#   PIFA21_HOSTS_FILE / PIFA21_SUDO  test overrides (default /etc/hosts and sudo).
set -euo pipefail

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
exe=${PIFA21_PLAY_EXE:-"$script_dir/pifa21-play.exe"}
hosts_file=${PIFA21_HOSTS_FILE:-/etc/hosts}
sudo_cmd=${PIFA21_SUDO-sudo}
read -r -a runner <<< "${PIFA21_RUNNER:-wine}"
redirect_names=(spring18.gosredirector.ea.com spring18.gosredirector.stest.ea.com spring18.gosredirector.scert.ea.com spring18.gosredirector.sdev.ea.com)
begin='# pifa21-selfhost begin (removed when the game closes)'
end='# pifa21-selfhost end'

as_root() { if [[ -n "$sudo_cmd" ]]; then $sudo_cmd "$@"; else "$@"; fi; }

# The hosts file without this script's block.
without_block() { awk -v b="$begin" -v e="$end" '$0 == b { skip = 1; next } $0 == e { skip = 0; next } !skip' "$hosts_file"; }

write_hosts() {
    local content=$1 temporary
    temporary=$(mktemp)
    printf '%s' "$content" > "$temporary"
    # tee keeps the file's owner, mode and inode (a bind-mounted or immutable-by-tool hosts file is not replaced).
    as_root tee "$hosts_file" < "$temporary" > /dev/null
    rm -f "$temporary"
}

route() {
    local address=$1 name others
    [[ $address =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]] || { echo "[FAILED] not an IPv4 address: $address" >&2; return 1; }
    others=$(without_block)
    for name in "${redirect_names[@]}"; do
        # The first line naming a host wins, so an older entry (a "block EA" guide's 0.0.0.0) would win over ours.
        # It is not edited here: the player decides.
        if grep -Eiq "^[^#]*[[:space:]]${name//./\\.}([[:space:]]|$)" <<< "$others"; then
            echo "[FAILED] $hosts_file already names $name; remove that line first" >&2
            return 1
        fi
    done
    write_hosts "$others"$'\n'"$begin"$'\n'"$address ${redirect_names[*]}"$'\n'"$end"$'\n'
    echo "[INFO] $hosts_file: ${redirect_names[0]} -> $address"
}

unroute() {
    [[ -f "$hosts_file" ]] && grep -qxF "$begin" "$hosts_file" || return 0
    write_hosts "$(without_block)"$'\n'
    echo "[INFO] $hosts_file: redirect removed"
}

if [[ "${PIFA21_NATIVE_UCRT:-1}" != 0 && ",${WINEDLLOVERRIDES:-}," != *",ucrtbase="* ]]; then
    export WINEDLLOVERRIDES="${WINEDLLOVERRIDES:+$WINEDLLOVERRIDES;}ucrtbase=n,b"
fi

[[ -f "$exe" ]] || { echo "[FAILED] $exe not found (set PIFA21_PLAY_EXE)" >&2; exit 2; }
command=${1:-help}
if [[ "$command" != play ]]; then
    exec "${runner[@]}" "$exe" "$@"
fi

if [[ -n "$sudo_cmd" ]]; then
    echo "[INFO] sudo is needed once to edit $hosts_file while FIFA runs"
    $sudo_cmd -v
fi
trap unroute EXIT
trap 'exit 130' INT TERM
unroute   # A previous run that was killed may have left its block behind.
status=0
while IFS= read -r line; do
    line=${line%$'\r'}
    case "$line" in
        "[ROUTE] "*) route "${line#\[ROUTE\] }" || status=1 ;;
        "[UNROUTE]"*) unroute ;;
        "[EXIT] "*) [[ "${line#\[EXIT\] }" == 0 ]] || status=${line#\[EXIT\] } ;;
        *) printf '%s\n' "$line" ;;
    esac
done < <(code=0; "${runner[@]}" "$exe" play --wine "${@:2}" || code=$?; echo "[EXIT] $code")
exit "$status"
