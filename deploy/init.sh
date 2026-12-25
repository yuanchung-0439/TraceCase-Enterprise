#!/bin/sh
# Runs once, when the database is created.
set -eu
# The backup service copies the database from another container.
echo 'host replication postgres samenet scram-sha-256' >>"$PGDATA/pg_hba.conf"
psql -U postgres -v "owner_password=$OWNER_SECRET" -v "app_password=$APP_SECRET" -f /srv/init.sql
