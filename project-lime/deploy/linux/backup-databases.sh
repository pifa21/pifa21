#!/usr/bin/env bash
# Nightly backup of both Anti Revival databases (FIFA 21: ar21, FIFA 20: antirevival20) and the hub into /var/backups/antirevival,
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
# The Anti Grind hub (Discord users, friends, tournaments): SQLite online backup, consistent while the hub runs.
if [ -f /var/lib/antigrind-hub/hub.sqlite3 ]; then
  python3 -c "import sqlite3,sys; s=sqlite3.connect(sys.argv[1]); d=sqlite3.connect(sys.argv[2]); s.backup(d); d.close()"     /var/lib/antigrind-hub/hub.sqlite3 "$DIR/hub-$STAMP.sqlite3"
fi
find "$DIR" \( -name '*.dump' -o -name 'hub-*.sqlite3' \) -mtime +14 -delete
echo "backup $STAMP done: $(ls "$DIR" | wc -l) files in $DIR"
