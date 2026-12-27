#!/usr/bin/env bash
# Runs one exported build headless on the machine it was made for: the seeded demo bot plays one full session through
# the real scene, and the score must equal the core's own (bench/demo-run.json). Works on Linux, macOS and Windows (Git Bash).
# The .NET SDK is hidden from it (DOTNET_ROOT unset), so the runtime inside the export is the one being tested.
# Usage: scripts/run-export.sh <path to the game binary>
set -uo pipefail
cd "$(dirname "$0")/.."
bin="$1"; data="$(mktemp -d)"; log="$(mktemp)"
want=$(grep -oE '"score": *[0-9]+' bench/demo-run.json | head -1 | grep -oE '[0-9]+')
arg_data="$data"; command -v cygpath >/dev/null 2>&1 && arg_data="$(cygpath -m "$data")"
env -u DOTNET_ROOT "$bin" --headless --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions 1 --data-dir "$arg_data" >"$log" 2>&1
code=$?
grep -E '^(RUN|BOT|LOOP|SAVED)' "$log" | sed "s|$arg_data|<tmp>|g"
if [[ $code -eq 0 ]] && grep -q '^LOOP PASS' "$log" && grep -q '^BOT MATCH' "$log" && grep -q "score=$want " "$log"; then
  echo "run-export: PASS on $(uname -sm): 1 bot session, score=$want, BOT MATCH, LOOP PASS (headless, no person, no display)"
else echo "run-export: FAIL (exit $code)"; tail -40 "$log"; exit 1; fi
