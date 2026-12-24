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
compose up -d --wait api1 api2 proxy engine preview
echo "TraceCase 已啟動：http://127.0.0.1:${PLATFORM_PORT:-8096}"
