#!/bin/sh
# Builds and starts the platform on http://127.0.0.1:8096.
# With arguments, passes them to docker compose for this platform: deploy/up.sh ps
set -eu
cd "$(dirname "$0")/.."
envfile=${PLATFORM_ENV:-$PWD/data/platform.env}
# The database and storage keep the passwords of their first start, so this file is never replaced.
if [ ! -f "$envfile" ]; then
  (umask 077
   mkdir -p "$(dirname "$envfile")"
   set -C
   for name in ROOT OWNER APP OBJECT ENGINE; do echo "${name}_SECRET=$(openssl rand -hex 24)"; done >"$envfile")
fi
# The company's certificate lies beside the passwords. Without a time-stamping service in the file, this is a trial:
# it signs with certificates made here, which have no legal value, and says so on every page it adds.
export SIGNING_DIR="$(dirname "$envfile")/signing"
trial=
if ! grep -q '^SIGNING_TIMESTAMP_URL=.' "$envfile"; then
  trial=tsa
  deploy/dev-signing.sh "$SIGNING_DIR" >/dev/null
  chmod g+r "$SIGNING_DIR"/*
  export COMPOSE_PROFILES=evaluation SIGNING_TIMESTAMP_URL=http://tsa:8318 SIGNING_NOTICE=測試憑證，不具效力
fi
# The servers read the certificate through the group of its file.
SIGNING_GROUP=$(ls -n "$SIGNING_DIR/company.p12" | awk '{print $4}')
export SIGNING_GROUP
# BuildKit cannot build from a path with Chinese characters, so work from a copy.
stage=$(mktemp -d /tmp/tracecase.XXXXXXXX)
trap 'rm -rf "$stage"' EXIT
tar -cf - --exclude bin --exclude obj --exclude assets --exclude __pycache__ \
  .dockerignore package.json package-lock.json global.json Directory.Build.props \
  src client engine guard ops deploy | tar -xf - -C "$stage"
compose() {
  (cd "$stage" && docker compose -p "${PLATFORM_PROJECT:-tracecase-platform}" --env-file "$envfile" -f deploy/compose.yaml "$@")
}
if [ $# -gt 0 ]; then
  compose "$@"
  exit
fi
compose build --quiet
compose up -d --wait api1 api2 proxy engine preview $trial
echo "TraceCase 已啟動：http://127.0.0.1:${PLATFORM_PORT:-8096}"
