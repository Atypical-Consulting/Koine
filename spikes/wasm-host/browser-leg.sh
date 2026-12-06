#!/usr/bin/env bash
# Browser leg: serve a page with no bundler and read what it reports from headless Chrome/Firefox.
# Usage: browser-leg.sh <dist-dir> <scratch-dir> [name-filter, e.g. nocsp]
set -u
DIST=$1; S=$2; FILTER=${3:-}; HERE=$(cd "$(dirname "$0")" && pwd)
CH="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
FF=/Applications/Firefox.app/Contents/MacOS/firefox
mkdir -p "$S/chprof" "$S/ffprof"
run() {
  local name=$1 port=$2 csp=$3; shift 3
  [[ -n "$FILTER" && "$name" != *"$FILTER"* ]] && return
  node "$HERE/serve.mjs" "$DIST" "$port" "$csp" > "$S/br-$name.log" 2>&1 & local sp=$!
  sleep 0.5
  "$@" "http://127.0.0.1:$port/index.html" > "$S/br-$name-browser.log" 2>&1 & local bp=$!
  for _ in $(seq 1 40); do grep -q REPORT "$S/br-$name.log" && break; sleep 1; done
  pkill -P "$bp" 2>/dev/null; kill "$bp" "$sp" 2>/dev/null; wait "$bp" 2>/dev/null
  echo "== $name (csp: ${csp:-none})"
  grep REPORT "$S/br-$name.log" || echo "NO REPORT"
}
STRICT="default-src 'self'; script-src 'self'"
WASM="default-src 'self'; script-src 'self' 'wasm-unsafe-eval'"
run chrome-nocsp 8141 "" "$CH" --headless=new --user-data-dir="$S/chprof" --no-first-run
run chrome-strict 8142 "$STRICT" "$CH" --headless=new --user-data-dir="$S/chprof" --no-first-run
run chrome-wasm 8143 "$WASM" "$CH" --headless=new --user-data-dir="$S/chprof" --no-first-run
run firefox-nocsp 8144 "" "$FF" --headless --no-remote --profile "$S/ffprof"
run firefox-strict 8145 "$STRICT" "$FF" --headless --no-remote --profile "$S/ffprof"
run firefox-wasm 8146 "$WASM" "$FF" --headless --no-remote --profile "$S/ffprof"
