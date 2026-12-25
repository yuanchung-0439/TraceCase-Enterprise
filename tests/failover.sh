#!/bin/sh
# Starts a separate copy of the whole platform, breaks it on purpose, and removes it afterwards.
# Uses its own project name, port and passwords, so a running platform is not touched.
set -eu
cd "$(dirname "$0")/.."
id=$(openssl rand -hex 3)
export PLATFORM_PROJECT="tracecase-check-$id" PLATFORM_PORT="${PLATFORM_PORT:-8097}" EDITOR_PORT="${EDITOR_PORT:-8099}"
scratch=$(mktemp -d)
export PLATFORM_ENV="$scratch/platform.env"
logs=${SHOTS:-$scratch}/containers.log
finish() {
  code=$?
  [ $code = 0 ] || { deploy/up.sh logs --no-color --tail 80 >"$logs" 2>&1 || true; tail -120 "$logs"; }
  deploy/up.sh down --volumes --timeout 1 >/dev/null 2>&1 || true
  rm -rf "$scratch"
  exit $code
}
trap finish EXIT
trap 'exit 1' INT TERM

deploy/up.sh
# Made by up.sh, for checking signatures here.
export SIGNING_KEYS="$scratch/signing"
export BASE_URL="http://127.0.0.1:$PLATFORM_PORT" EDITOR_URL="http://127.0.0.1:$EDITOR_PORT"
# Each check has its own administrator, so a new duty always waits. This one agrees.
APPROVER_LOGIN=approver APPROVER_PASSWORD=$(openssl rand -hex 12)
export APPROVER_LOGIN APPROVER_PASSWORD
echo "$APPROVER_PASSWORD" | deploy/up.sh run --rm -T migrate admin create "$APPROVER_LOGIN"
# Some of them only: CHECKS="editor collaboration" tests/failover.sh
for check in ${CHECKS:-failover editor spaces collaboration}; do
  ADMIN_LOGIN=$check ADMIN_PASSWORD=$(openssl rand -hex 12)
  export ADMIN_LOGIN ADMIN_PASSWORD
  echo "$ADMIN_PASSWORD" | deploy/up.sh run --rm -T migrate admin create "$check"
  node "tests/$check.cjs"
done
