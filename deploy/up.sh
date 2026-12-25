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
# The authorities whose personal cards are accepted. Empty until somebody adds them, and then nobody can sign with a card.
[ -e "$SIGNING_DIR/people.pem" ] || { mkdir -p "$SIGNING_DIR"; : >"$SIGNING_DIR/people.pem"; chmod 640 "$SIGNING_DIR/people.pem"; }
# Online editing starts by itself in a trial. For production, set ONLINE_EDITING=true once the editor is licensed.
setting() { sed -n "s/^$1=//p" "$envfile" | tail -1; }
online=${ONLINE_EDITING:-$(setting ONLINE_EDITING)}
if [ "${online:-${trial:+true}}" = true ]; then
  export COMPOSE_PROFILES="${COMPOSE_PROFILES:+$COMPOSE_PROFILES,}editing" EDITING_URL=http://gate:8082
  EDITING_PARENT=${PUBLIC_URL:-$(setting PUBLIC_URL)}
  EDITING_PUBLIC_URL=${EDITING_PUBLIC_URL:-$(setting EDITING_PUBLIC_URL)}
  export EDITING_PARENT="${EDITING_PARENT:-http://127.0.0.1:${PLATFORM_PORT:-8096}}"
  export EDITING_PUBLIC_URL="${EDITING_PUBLIC_URL:-http://127.0.0.1:${EDITOR_PORT:-8098}}"
  export EDITING_HOST="${EDITING_PUBLIC_URL#*://}"
  case $EDITING_PUBLIC_URL in https:*) export EDITING_TLS=true ;; esac
  trial="$trial gate"
fi
# ClamAV needs about 2 GB of memory, so a trial does without it.
if [ "${REQUIRE_ANTIVIRUS:-$(setting REQUIRE_ANTIVIRUS)}" = true ]; then
  export COMPOSE_PROFILES="${COMPOSE_PROFILES:+$COMPOSE_PROFILES,}antivirus" CLAMD_SOCKET=/run/clamav/clamd.sock
  trial="$trial antivirus"
fi
# Backups go to a folder outside Docker, best on another disk or computer.
backups=
BACKUP_DIR=${BACKUP_DIR:-$(setting BACKUP_DIR)}
if [ -n "$BACKUP_DIR" ]; then
  case $BACKUP_DIR in /*) ;; *) echo "BACKUP_DIR 要寫完整路徑：$BACKUP_DIR" >&2; exit 1 ;; esac
  mkdir -p "$BACKUP_DIR"
  export BACKUP_DIR COMPOSE_PROFILES="${COMPOSE_PROFILES:+$COMPOSE_PROFILES,}backup" BACKUPS="${BACKUPS:-on}"
  if [ "$BACKUPS" = on ]; then
    export BACKUPS_EXPECTED=true
    backups="base backup"
  fi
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
compose up -d --wait api1 api2 proxy engine preview $trial $backups
echo "TraceCase 已啟動：http://127.0.0.1:${PLATFORM_PORT:-8096}"
