#!/bin/sh
# Rehearses the move from the old platform to the new one with made-up documents, in the order of docs/go-live.md.
# Both platforms are temporary: they use their own project names, ports, passwords and image names, and are removed at the end.
set -eu
cd "$(dirname "$0")/.."
id=$(openssl rand -hex 3)
export PLATFORM_PROJECT="tracecase-migration-$id" PLATFORM_PORT="${PLATFORM_PORT:-8103}" OLD_PORT="${OLD_PORT:-8104}" ONLINE_EDITING=false
scratch=$(cd "$(mktemp -d)" && pwd -P)
export PLATFORM_ENV="$scratch/platform.env" STATE="$scratch/state.json"
# A volume, because file owners count there on a Mac too.
PACKAGE="tracecase-moved-$id"
export BASE_URL="http://127.0.0.1:$PLATFORM_PORT" OLD_URL="http://127.0.0.1:$OLD_PORT"
unset BACKUP_DIR || true
(umask 077; for name in PG OBJECT METRICS DASHBOARD; do echo "${name}_SECRET=$(openssl rand -hex 24)"; done >"$scratch/old.env")
# Previews have no part in the move, and the images of a real old platform on this computer keep their names.
cat >"$scratch/old.yaml" <<YAML
services:
  bootstrap: {image: "tracecase-gateway:rehearsal"}
  gateway:
    image: tracecase-gateway:rehearsal
    ports: !override ["127.0.0.1:$OLD_PORT:8093"]
    depends_on: !override
      redis: {condition: service_started}
      postgres: {condition: service_healthy}
      bootstrap: {condition: service_completed_successfully}
YAML
old() { docker compose -p "tracecase-old-$id" --env-file "$scratch/old.env" -f compose.yaml -f "$scratch/old.yaml" "$@"; }
new() { deploy/up.sh run --rm -T --no-deps -v "$PACKAGE:/moved" "$@"; }
finish() {
  code=$?
  [ $code = 0 ] || { old logs --no-color --tail 40 gateway; deploy/up.sh logs --no-color --tail 40 api1 api2 migrate; } 2>&1 | tail -120 || true
  deploy/up.sh down --volumes --timeout 1 >/dev/null 2>&1 || true
  old down --volumes --timeout 1 >/dev/null 2>&1 || true
  docker volume rm "$PACKAGE" >/dev/null 2>&1 || true
  rm -rf "$scratch"
  exit $code
}
trap finish EXIT
trap 'exit 1' INT TERM
as_root() { command=$1; shift; docker run --rm --user 0 --entrypoint "$command" -v "$PACKAGE:/moved" tracecase-gateway:rehearsal "$@"; }
fails() { if "$@" >"$scratch/said" 2>&1; then cat "$scratch/said"; echo "This had to fail: $*" >&2; exit 1; fi; }

old build --quiet bootstrap
(old up -d --wait gateway >"$scratch/old.log" 2>&1 || { cat "$scratch/old.log"; exit 1; }) &
starting=$!
deploy/up.sh
wait "$starting"
ADMIN_LOGIN=mover ADMIN_PASSWORD=$(openssl rand -hex 12)
export ADMIN_LOGIN ADMIN_PASSWORD
echo "$ADMIN_PASSWORD" | deploy/up.sh run --rm -T migrate admin create mover 2>/dev/null
# The settings of a trial are not fit for real documents, and the platform says which.
fails deploy/up.sh run --rm -T --no-deps api1 check-config
grep -q "沒有 HTTPS" "$scratch/said" && grep -q "測試憑證" "$scratch/said" && grep -q "沒有成功的備份" "$scratch/said"
node tests/migration.cjs fill

echo TRACECASE_READ_ONLY=1 >>"$scratch/old.env"
old up -d --wait gateway >/dev/null 2>&1
node tests/migration.cjs frozen

as_root chown 10001:10001 /moved
old run --rm -T --no-deps -v "$PACKAGE:/moved" --entrypoint python gateway \
  -m enterprise.export /moved/package --key data/gateway/signing.key >"$scratch/exported"
digest=$(sed -n 's/^清單摘要.*：//p' "$scratch/exported")
# The new platform runs under another account and says so.
fails new migrate import /moved/package --digest "$digest" --actor mover
grep -q "1654" "$scratch/said"
as_root chown -R 1654:1654 /moved
fails new migrate import /moved/package --digest "$(printf '%064d' 0)" --actor mover
new migrate import /moved/package --digest "$digest" --actor mover --dry-run
[ "$(deploy/up.sh exec -T postgres psql -U postgres -d tracecase -Atc 'select count(*) from documents')" = 0 ]
new migrate import /moved/package --digest "$digest" --actor mover
new migrate import /moved/package --digest "$digest" --actor mover
new migrate import-check /moved/package --digest "$digest" --report /moved/report.json
as_root grep -q '"old": 1' /moved/report.json
echo "3 every version is the same, and nobody sees more than before"

node tests/migration.cjs damage
fails new migrate import-check /moved/package --digest "$digest" --report /moved/damaged.json
node tests/migration.cjs damaged "$scratch/said"
new migrate import-check /moved/package --digest "$digest" --report /moved/report.json 2>/dev/null
new migrate check-storage
new api1 verify-audit

node tests/migration.cjs moved
sed -i.before '/^TRACECASE_READ_ONLY=/d' "$scratch/old.env"
old up -d --wait gateway >/dev/null 2>&1
node tests/migration.cjs back
