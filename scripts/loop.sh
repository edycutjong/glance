#!/usr/bin/env bash
# Headless loop proof: a seeded bot plays N full sessions through the real Godot scene
# (attract -> 3-2-1 -> 60 s run -> Field Map -> reset to attract) at fixed 1/60 s steps.
# Asserts: every shell result equals the bot's own Glance.Core run (BOT MATCH), the loop ends back in
# attract with no live run (LOOP PASS), and session 1 reproduces bench/demo-run.json exactly.
# Usage: scripts/loop.sh [sessions]       (GODOT=/path/to/Godot overrides the binary)
set -euo pipefail
cd "$(dirname "$0")/.."
SESSIONS="${1:-3}"
if [[ -n "${GODOT:-}" ]]; then GODOT_BIN="$GODOT"
elif command -v godot >/dev/null 2>&1; then GODOT_BIN="$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$(command -v godot)")"
else GODOT_BIN=/Applications/Godot_mono.app/Contents/MacOS/Godot; fi

dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
"$GODOT_BIN" --headless --path src/Glance.Game --import >/dev/null 2>&1
LOG="$(mktemp)"
set +e
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions "$SESSIONS" >"$LOG" 2>&1
CODE=$?
set -e
grep -E '^(STATE|RUN|BOT|LOOP)' "$LOG" || true
fail() { echo "loop: FAIL ($1)"; tail -30 "$LOG"; exit 1; }
[[ $CODE -eq 0 ]] || fail "exit $CODE"
grep -q '^LOOP PASS' "$LOG" || fail "no LOOP PASS"
[[ "$(grep -c '^BOT MATCH' "$LOG")" -eq "$SESSIONS" ]] || fail "not every session matched"
! grep -qE '^(ERROR|SCRIPT ERROR)|Unhandled exception' "$LOG" || fail "engine errors in log"
python3 - "$LOG" <<'PY' || fail "session 1 differs from bench/demo-run.json"
import json, re, sys
demo = json.load(open("bench/demo-run.json"))
line = next(l for l in open(sys.argv[1]) if l.startswith("RUN "))
got = dict(re.findall(r'(\w+)=("[^"]*"|\S+)', line))
for key, want in [("seed", demo["seed"]), ("score", demo["score"]), ("fa", demo["fa"]), ("edge_ms", demo["edge_ms"]), ("ring_losses", demo["ring_losses"])]:
    assert int(got[key]) == want, (key, got[key], want)
assert got["finding"].strip('"') == demo["finding"], (got["finding"], demo["finding"])
print(f"loop: session 1 == bench/demo-run.json (seed {demo['seed']}, score {demo['score']})")
PY
echo "loop: OK ($SESSIONS sessions)"
