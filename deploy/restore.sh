#!/bin/sh
# Builds the platform again from a backup, on a computer that does not have it: deploy/restore.sh BACKUP_FOLDER
# Needs the same platform.env and signing folder as before. They are not in the backup, because they hold the passwords.
set -eu
cd "$(dirname "$0")/.."
[ $# = 1 ] && [ -d "$1" ] || { echo "用法：deploy/restore.sh 備份資料夾" >&2; exit 2; }
folder=$(cd "$1" && pwd)
envfile=${PLATFORM_ENV:-$PWD/data/platform.env}
[ -f "$envfile" ] || { echo "找不到 $envfile。請先放回原本的 platform.env 和 signing 資料夾。" >&2; exit 1; }
project=${PLATFORM_PROJECT:-tracecase-platform}
for volume in database objects; do
  if docker volume inspect "${project}_$volume" >/dev/null 2>&1; then
    echo "這台電腦已經有 ${project}_$volume。復原只能用在全新的環境，不會覆蓋現有資料。" >&2
    exit 1
  fi
done
# The restored database must not write into the backup that it comes from.
export BACKUP_DIR="$folder" BACKUPS=off
deploy/up.sh build --quiet
# Only the platform's own accounts may read the backup, so a container looks.
point=$(deploy/up.sh run --rm --no-deps -T --entrypoint sed postgres -n 's/.*"point":"\([^"]*\)".*/\1/p' /backup/objects/last.json) || true
[ -n "$point" ] || { echo "這個資料夾沒有完成過的備份。" >&2; exit 1; }
trap '[ $? = 0 ] || echo "復原沒有完成。要重新執行時，請先刪除這次建立的 ${project}_database 和 ${project}_objects 資料卷。備份資料夾沒有改變。" >&2' EXIT
deploy/up.sh run --rm --no-deps --entrypoint sh postgres /srv/restore-database.sh "$point"
deploy/up.sh up -d --wait postgres objects
echo "正在重播資料庫紀錄……"
until [ "$(deploy/up.sh exec -T postgres psql -U postgres -d tracecase -Atc 'select pg_is_in_recovery()' 2>/dev/null)" = f ]; do
  [ -n "$(deploy/up.sh ps -q --status running postgres)" ] || { deploy/up.sh logs --tail 30 postgres >&2; exit 1; }
  sleep 1
done
deploy/up.sh run --rm migrate
echo "正在放回檔案……"
deploy/up.sh run --rm --no-deps backup restore-objects /backup
sound=0
deploy/up.sh run --rm --no-deps backup check-storage || sound=1
deploy/up.sh run --rm --no-deps backup verify-audit || sound=1
unset BACKUP_DIR
trap - EXIT
deploy/up.sh
[ "$sound" = 0 ] || echo "平台已啟動，但核對發現上面列出的問題，請先處理再開放使用。" >&2
exit "$sound"
