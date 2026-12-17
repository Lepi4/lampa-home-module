#!/bin/sh
set -eu
DB="/opt/kp-sync-hub/data/hub.db"
DIR="/opt/kp-sync-hub/backups"
mkdir -p "$DIR"
[ -f "$DB" ] || exit 0
STAMP="$(date -u +%Y%m%d-%H%M%S)"
TMP="$DIR/hub-$STAMP.db"
sqlite3 "$DB" ".backup '$TMP'"
gzip -f "$TMP"
find "$DIR" -name 'hub-*.db.gz' -type f -mtime +14 -delete
