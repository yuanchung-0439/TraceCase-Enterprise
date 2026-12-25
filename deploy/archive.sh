#!/bin/sh
# PostgreSQL calls this for each finished piece of its log: archive.sh PATH NAME. It never replaces a piece.
set -eu
to=/backup/wal/$2.gz
if [ -e "$to" ]; then
  gunzip -c "$to" | cmp -s - "$1"
  exit
fi
gzip -1 -c "$1" >"$to.partial"
fsync "$to.partial"
mv "$to.partial" "$to"
