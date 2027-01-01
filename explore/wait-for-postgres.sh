#!/bin/sh
# usage: wait-for-postgres.sh <state dir>
# A full start launches every service at once. Line 8 of postmaster.pid reads "ready" once connections are taken.
until [ "$(sed -n '8s/ *$//p' "$1/postgres/postmaster.pid" 2>/dev/null)" = ready ]; do
  sleep 0.2
done
