#!/bin/sh
# Copies the whole database once a day, and removes copies and log pieces that are older than BACKUP_DAYS.
set -eu
umask 077
cd /backup/base
export PGHOST=postgres PGUSER=postgres
# The backup command names the moment that its files belong to.
psql -q -d tracecase -c 'grant execute on function pg_create_restore_point(text), pg_switch_wal() to tracecase_owner'
trap 'exit 0' TERM INT
while :; do
  if [ -z "$(find . -name last -mmin -1440)" ]; then
    rm -rf ./*.partial
    if pg_basebackup -D copy.partial -F tar -z -X stream --checkpoint=fast; then
      # Named after the moment when it was complete: it can serve every restore point after that.
      name=$(date -u +%Y%m%dT%H%M%SZ)
      mv copy.partial "$name"
      echo "$name" >last
      find . -maxdepth 1 -name '2*Z' -mmin "+$((BACKUP_DAYS * 1440))" -exec rm -rf {} +
      oldest=$(ls -d 2*Z | head -1)
      needed=$(tar -xzOf "$oldest/base.tar.gz" backup_label | sed -n 's/^START WAL LOCATION: .*(file \(.*\))$/\1/p')
      pg_archivecleanup -x .gz /backup/wal "$needed"
    else
      echo "資料庫完整備份失敗，十分鐘後再試。" >&2
    fi
  fi
  sleep 600 &
  wait $!
done
