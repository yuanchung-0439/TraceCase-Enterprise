#!/bin/sh
# Keep BuildKit's session key ASCII even when the checkout path contains CJK characters.
set -eu
cd "$(dirname "$0")/.."
umask 077
mkdir -p data
if [ ! -f data/stack.env ]; then
  (set -C
   printf 'PG_SECRET=%s\nOBJECT_SECRET=%s\n' "$(openssl rand -hex 24)" "$(openssl rand -hex 24)" > data/stack.env)
fi
for var in METRICS_SECRET DASHBOARD_SECRET; do
  if ! grep -q "^$var=" data/stack.env; then
    printf '%s=%s\n' "$var" "$(openssl rand -hex 24)" >> data/stack.env
  fi
done
umask 022
stage=$(mktemp -d /tmp/tracecase.XXXXXXXX)
trap 'rm -rf "$stage"' EXIT
cp Dockerfile .dockerignore compose.yaml requirements.txt "$stage/"
mkdir -p "$stage/engine" "$stage/enterprise" "$stage/web" "$stage/guard"
cp guard/*.py guard/requirements.txt guard/Dockerfile "$stage/guard/"
cp engine/*.py "$stage/engine/"
cp enterprise/*.py enterprise/*requirements.txt "$stage/enterprise/"
cp -R ops "$stage/"
cp -R enterprise/static "$stage/enterprise/"
cp web/canvas.mjs "$stage/web/"
envfile="$PWD/data/stack.env"
if [ -f "$PWD/data/protected.env" ]; then
  cp compose.protected.yaml "$stage/"
  export TRACECASE_DETECTORS="$PWD/data/protection/models"
  protected="$PWD/data/protected.env"
  cd "$stage"
  docker compose -p "${COMPOSE_PROJECT_NAME:-tracecase}" --env-file "$envfile" --env-file "$protected" -f compose.yaml -f compose.protected.yaml "$@"
  exit
fi
cd "$stage"
docker compose -p "${COMPOSE_PROJECT_NAME:-tracecase}" --env-file "$envfile" "$@"
