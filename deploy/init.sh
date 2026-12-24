#!/bin/sh
# Runs once, when the database is created.
set -eu
psql -U postgres -v "owner_password=$OWNER_SECRET" -v "app_password=$APP_SECRET" -f /srv/init.sql
