#!/usr/bin/env bash
# Nightly backup of both Anti Revival databases (FIFA 21: ar21, FIFA 20: antirevival20) into /var/backups/antirevival,
# custom-format pg_dump (restore with pg_restore), keeping the last 14 days. Installed as /etc/cron.d/antirevival-backup.
set -euo pipefail
DIR=/var/backups/antirevival
mkdir -p "$DIR"
chmod 700 "$DIR"
STAMP=$(date +%Y%m%d-%H%M%S)
for db in ar21 antirevival20; do
  sudo -u postgres pg_dump --format=custom "$db" > "$DIR/$db-$STAMP.dump.tmp"   # root writes the file; the folder is root-only
  mv "$DIR/$db-$STAMP.dump.tmp" "$DIR/$db-$STAMP.dump"
done
find "$DIR" -name '*.dump' -mtime +14 -delete
echo "backup $STAMP done: $(ls "$DIR" | wc -l) files in $DIR"
