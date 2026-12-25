#!/bin/sh
# Runs inside the PostgreSQL image on an empty data folder: restore-database.sh POINT
set -eu
[ -z "$(ls -A "$PGDATA")" ] || { echo "資料庫資料夾不是空的，不會覆蓋。" >&2; exit 1; }
point=$1
# tracecase-20261225T010203456Z -> 20261225T010203
moment=${point#tracecase-}
moment=${moment%???Z}
copy=
for name in $(cd /backup/base && ls -d 2*Z); do
  [ "$(printf '%s\n%s\n' "${name%Z}" "$moment" | sort | head -1)" = "${name%Z}" ] && copy=$name
done
[ -n "$copy" ] || { echo "沒有早於 $point 的資料庫完整備份。" >&2; exit 1; }
echo "使用 $copy 的完整備份，復原到 $point。"
tar -xzf "/backup/base/$copy/base.tar.gz" -C "$PGDATA"
tar -xzf "/backup/base/$copy/pg_wal.tar.gz" -C "$PGDATA/pg_wal"
cat >>"$PGDATA/postgresql.auto.conf" <<CONF
restore_command = 'gunzip -c /backup/wal/%f.gz > %p'
recovery_target_name = '$point'
recovery_target_action = 'promote'
CONF
touch "$PGDATA/recovery.signal"
chown -R postgres:postgres "$PGDATA"
chmod 700 "$PGDATA"
