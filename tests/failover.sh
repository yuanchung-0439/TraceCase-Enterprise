#!/bin/sh
# Starts a separate copy of the whole platform, breaks it on purpose, and removes it afterwards.
# Uses its own project name, port and passwords, so a running platform is not touched.
set -eu
cd "$(dirname "$0")/.."
id=$(openssl rand -hex 3)
export PLATFORM_PROJECT="tracecase-check-$id" PLATFORM_PORT="${PLATFORM_PORT:-8097}"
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
for login in failover spaces; do
  openssl rand -hex 12 >"$scratch/$login"
  deploy/up.sh run --rm -T migrate admin create "$login" <"$scratch/$login"
done
export BASE_URL="http://127.0.0.1:$PLATFORM_PORT"
ADMIN_LOGIN=failover ADMIN_PASSWORD=$(cat "$scratch/failover") node tests/failover.cjs
ADMIN_LOGIN=spaces ADMIN_PASSWORD=$(cat "$scratch/spaces") node tests/spaces.cjs
