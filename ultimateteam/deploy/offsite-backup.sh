#!/bin/sh
# Copies each finished database dump to Azure Blob Storage. Runs in the `offsite` service (the curlimages/curl image,
# so POSIX sh and BusyBox), which mounts the backup folder read-only at /backups.
#   offsite-backup.sh loop   every BACKUP_OFFSITE_INTERVAL seconds (default 300), upload the dumps not yet copied
#   offsite-backup.sh once   one pass now
# BACKUP_OFFSITE_URL is the Azure container, and how this VM may write to it:
#   https://<account>.blob.core.windows.net/<container>
#       the VM's managed identity, holding a role with only blobs/add/action on that container; no secret on the VPS
#   https://<account>.blob.core.windows.net/<container>?sv=...&sp=c&...&sig=...
#       a SAS token that may only create blobs (permission "c")
# With create-only access this VM can add copies but never read, replace or delete them, so retention is an Azure
# lifecycle rule. pg-backup.sh names a dump *.dump only after pg_restore has read it, so only readable archives leave.
# Tokens are never logged or put on a command line; lines name the blob and the HTTP status.
set -u
umask 077

dir=${BACKUP_OFFSITE_DIR:-/backups}
interval=${BACKUP_OFFSITE_INTERVAL:-300}
url=${BACKUP_OFFSITE_URL:-}
done_list=${BACKUP_OFFSITE_STATE:-/tmp/offsite-uploaded}
# Azure's instance metadata service, which hands the VM's managed identity a storage token.
imds='http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F'

log() { echo "offsite: $(date -u +%FT%TZ) $*"; }

# A storage token for the VM's managed identity, written to the header file $auth for curl's -H @file.
fetch_token() {
    token=$(curl -sS --max-time 30 --retry 2 -H 'Metadata: true' "$imds" | sed -n 's/.*"access_token" *: *"\([^"]*\)".*/\1/p')
    if [ -z "$token" ]; then
        log "FAILED: no storage token from the VM's managed identity; is it on, with the backup role on the container?"
        return 1
    fi
    printf 'Authorization: Bearer %s\n' "$token" > "$auth"
    token=
}

# Azure returns the MD5 it stored, base64-encoded; compare it with the local file as hex.
local_md5() { md5sum -- "$1" | cut -c1-32; }
remote_md5() { printf '%s' "$1" | base64 -d 2>/dev/null | od -An -tx1 | tr -d ' \n'; }

upload() {
    file=$1
    name=${file##*/}
    headers=$(mktemp)
    if [ -n "$sas" ]; then set -- "$base/$name?$sas"; else set -- -H "@$auth" "$base/$name"; fi
    status=$(curl -sS -o /dev/null -D "$headers" -w '%{http_code}' --max-time 600 --retry 2 \
        -X PUT -H 'x-ms-blob-type: BlockBlob' -H 'x-ms-version: 2021-08-06' -H 'If-None-Match: *' \
        -H 'Content-Type: application/octet-stream' --data-binary "@$file" "$@") || status=000
    md5=$(sed -n 's/^[Cc]ontent-[Mm][Dd]5: *\([A-Za-z0-9+/=]*\).*/\1/p' "$headers" | tail -n 1)
    error=$(sed -n 's/^[Xx]-[Mm][Ss]-[Ee]rror-[Cc]ode: *\([A-Za-z]*\).*/\1/p' "$headers" | tail -n 1)
    rm -f -- "$headers"
    # The managed identity's role may add but not overwrite, so a blob that is already there is refused with 403
    # UnauthorizedBlobOverwrite (observed 2026-10-29) where a SAS token gets 409.
    [ "$status:$error" = 403:UnauthorizedBlobOverwrite ] && status=409
    case $status in
        201)
            if [ "$(remote_md5 "$md5")" = "$(local_md5 "$file")" ]; then
                log "copied $name"
            else
                # Create-only access cannot replace the blob; name the mismatch so the operator removes it in Azure.
                log "FAILED: $name arrived with a different MD5; delete that blob in Azure so it is copied again"
                return 1
            fi ;;
        409)
            log "$name is already in Azure" ;;
        *)
            log "FAILED: $name was not copied (HTTP $status)"
            return 1 ;;
    esac
    echo "$name" >> "$done_list"
}

pass() {
    failed=0
    touch "$done_list"
    for file in "$dir"/*.dump; do
        [ -f "$file" ] || continue
        grep -qxF -- "${file##*/}" "$done_list" && continue
        # One token per pass, fetched only when there is something to copy.
        if [ -z "$sas" ] && [ ! -s "$auth" ] && ! fetch_token; then
            failed=1
            break
        fi
        upload "$file" || failed=1
    done
    [ -n "$sas" ] || : > "$auth"
    # Forget dumps that retention has removed locally.
    keep=$(mktemp)
    while read -r name; do [ -f "$dir/$name" ] && echo "$name"; done < "$done_list" > "$keep"
    mv -f -- "$keep" "$done_list"
}

case $interval in ''|*[!0-9]*|0) log "FAILED: BACKUP_OFFSITE_INTERVAL must be a positive number of seconds"; exit 2 ;; esac

if [ -z "$url" ]; then
    log "off; set BACKUP_OFFSITE_URL in .env to copy dumps to Azure Blob Storage"
    [ "${1:-loop}" = loop ] || exit 0
    trap 'exit 0' TERM INT
    while :; do sleep 3600 & wait $!; done
fi

case $url in
    *\?*) base=${url%%\?*}; sas=${url#*\?}; how="a SAS token" ;;
    *) base=$url; sas=; how="the VM's managed identity" ;;
esac
if ! printf '%s' "$base" | grep -Eq '^https://[a-z0-9]{3,24}\.blob\.core\.windows\.net/[a-z0-9]([a-z0-9-]{1,61}[a-z0-9])?$' \
    || { [ "$base" != "$url" ] && [ -z "$sas" ]; }; then
    log "FAILED: BACKUP_OFFSITE_URL must be https://<account>.blob.core.windows.net/<container>, optionally ?<SAS token>"
    exit 2
fi
[ -d "$dir" ] || { log "FAILED: $dir is not a folder"; exit 2; }
if [ -z "$sas" ]; then
    auth=$(mktemp)
    trap 'rm -f -- "$auth"' EXIT
fi

case ${1:-loop} in
    once)
        pass
        exit "$failed" ;;
    loop)
        trap 'log "stopping"; exit 0' TERM INT
        log "copying dumps to ${base#https://} every ${interval}s with $how"
        while :; do
            pass
            sleep "$interval" & wait $!
        done ;;
    *)
        echo "usage: offsite-backup.sh loop | once" >&2; exit 2 ;;
esac
