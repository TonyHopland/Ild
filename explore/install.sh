#!/bin/sh
# Bombadil and PostgreSQL's binaries, apart from the pnpm workspace so that no other install fetches them.
set -eu
cd "$(dirname "$0")"
pnpm install --ignore-workspace --frozen-lockfile --prefer-offline --ignore-scripts
# The one install script that is needed: it creates the symlinks PostgreSQL's libraries are loaded through.
# It does nothing unless run by its real path, and pnpm's node_modules holds a link to the package.
for script in node_modules/@embedded-postgres/*/scripts/hydrate-symlinks.js; do
  node "$(realpath "$script")"
done
