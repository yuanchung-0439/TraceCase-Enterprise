#!/bin/sh
# Starts PostgreSQL. Before that, prepares the backup folder and lets the backup service copy the database.
set -eu
chmod 711 /backup
install -d -m 711 -o postgres -g postgres /backup/wal /backup/base
install -d -m 700 -o 1654 -g 1654 /backup/objects /backup/gone
hba=$PGDATA/pg_hba.conf
if [ -f "$hba" ] && ! grep -q '^host replication postgres samenet' "$hba"; then
  echo 'host replication postgres samenet scram-sha-256' >>"$hba"
fi
exec docker-entrypoint.sh "$@"
