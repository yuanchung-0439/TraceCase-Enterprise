#!/bin/sh
# Loses a whole platform on purpose and builds it again from its backup. Says how much was lost and how long it took.
# Uses its own project name, port and passwords, and removes only that project.
set -eu
cd "$(dirname "$0")/.."
id=$(openssl rand -hex 3)
export PLATFORM_PROJECT="tracecase-recovery-$id" PLATFORM_PORT="${PLATFORM_PORT:-8101}" ONLINE_EDITING=false
scratch=$(cd "$(mktemp -d)" && pwd -P)
export PLATFORM_ENV="$scratch/platform.env" STATE="$scratch/state.json" SIGNING_KEYS="$scratch/signing"
export BASE_URL="http://127.0.0.1:$PLATFORM_PORT"
folder=$scratch/backup
finish() {
  code=$?
  [ $code = 0 ] || deploy/up.sh logs --no-color --tail 60 2>&1 | tail -150 || true
  deploy/up.sh down --volumes --timeout 1 >/dev/null 2>&1 || true
  # On Linux the files belong to the accounts of the containers.
  docker run --rm --entrypoint sh -v "$scratch:/s" tracecase-platform-postgres:local -c 'rm -rf /s/backup' >/dev/null 2>&1 || true
  rm -rf "$scratch"
  exit $code
}
trap finish EXIT
trap 'exit 1' INT TERM

export BACKUP_DIR="$folder"
deploy/up.sh
ADMIN_LOGIN=recovery ADMIN_PASSWORD=$(openssl rand -hex 12)
export ADMIN_LOGIN ADMIN_PASSWORD
echo "$ADMIN_PASSWORD" | deploy/up.sh run --rm -T migrate admin create recovery
node tests/recovery.cjs before

if deploy/restore.sh "$folder" 2>"$scratch/refused"; then echo "A running platform was overwritten." >&2; exit 1; fi
grep -q "不會覆蓋現有資料" "$scratch/refused"
echo "2 a platform that exists is never overwritten"

deploy/up.sh down --volumes --timeout 1 >/dev/null 2>&1
began=$(date +%s)
unset BACKUP_DIR
deploy/restore.sh "$folder"
RESTORED_IN=$(($(date +%s) - began)) node tests/recovery.cjs after
