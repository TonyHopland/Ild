#!/bin/sh
# usage: postgres.sh <state dir> <listen address> <port>
# A throwaway PostgreSQL with the two databases of the `seeded` preview profile.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
state=$1 host=$2 port=$3
data=$state/postgres
bin=$(echo "$here"/node_modules/@embedded-postgres/*/native/bin)

# New at every start. The services read it from the pgpass file their connection strings name.
password=$(od -An -N24 -tx1 /dev/urandom | tr -d ' \n')
(umask 077 && echo "*:*:*:ild:$password" > "$state/pgpass" && echo "$password" > "$state/pwfile")

# Data is only there already when this service alone is restarted.
if [ ! -f "$data/PG_VERSION" ]; then
  "$bin/initdb" -D "$data" -U ild --pwfile="$state/pwfile" --auth=scram-sha-256 \
    --encoding=UTF8 --locale-provider=builtin --locale=C.UTF-8 --no-sync
  # The package has no psql, so the databases are created by a single-user server.
  printf 'CREATE DATABASE "IldCore";\nCREATE DATABASE "IldWorkitems";\n' |
    "$bin/postgres" --single -D "$data" -c exit_on_error=true postgres > /dev/null
fi
echo "ALTER ROLE ild PASSWORD '$password';" |
  "$bin/postgres" --single -D "$data" -c exit_on_error=true postgres > /dev/null
rm "$state/pwfile"

exec "$bin/postgres" -D "$data" -h "$host" -p "$port" -c unix_socket_directories= -c fsync=off
