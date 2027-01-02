#!/bin/sh
# usage: run.sh <base url>
# Explores a running, seeded Ild with Bombadil. Exits 2 when a property was violated.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$here/traces"
trace=$here/traces/$(date -u +%Y%m%dT%H%M%SZ)-$$.trace

# Bombadil takes google-chrome from PATH; CHROME_PATH names another Chrome, as for the browser tests.
if [ -n "${CHROME_PATH:-}" ]; then
  chrome_dir=$(mktemp -d)
  trap 'rm -rf "$chrome_dir"' EXIT
  ln -s "$CHROME_PATH" "$chrome_dir/google-chrome"
  PATH=$chrome_dir:$PATH
fi

echo "Trace: $trace"
status=0
"$here/node_modules/.bin/bombadil" browser test --headless --no-sandbox --time-limit 10m \
  --output-path "$trace" "$1" "$here/spec.ts" || status=$?
echo "Trace: $trace"
exit "$status"
