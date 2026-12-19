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
DATA="$(mktemp -d)"   # a fresh leaderboard per proof: bot runs never touch the booth's user://glance
set +e
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions "$SESSIONS" --data-dir "$DATA" >"$LOG" 2>&1
CODE=$?
set -e
grep -E '^(STATE|RUN|BOT|LOOP|STORE|SAVED|BOARD)' "$LOG" | sed "s|$DATA|<tmp>|" || true
fail() { echo "loop: FAIL ($1)"; tail -30 "$LOG"; exit 1; }
[[ $CODE -eq 0 ]] || fail "exit $CODE"
grep -q '^LOOP PASS' "$LOG" || fail "no LOOP PASS"
[[ "$(grep -c '^BOT MATCH' "$LOG")" -eq "$SESSIONS" ]] || fail "not every session matched"
[[ "$(grep -c '^SAVED ' "$LOG")" -eq "$SESSIONS" ]] || fail "not every session was saved to the leaderboard"
[[ "$(grep -c . "$DATA"/day-*.jsonl)" -eq "$SESSIONS" ]] || fail "day file does not hold one line per session"
[[ "$(ls "$DATA"/runs/*.json | wc -l | tr -d ' ')" -eq "$SESSIONS" ]] || fail "not one trace per session"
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
# operator keys through Godot's input pipeline: F1/Ctrl+Shift+1 overlay, F6 reduced motion, F5/Ctrl+Shift+5 mute,
# F4 CSV (header + one row per run), F3 once (nothing happens) then Ctrl+Shift+3 (day archived, board empty), F2,
# then Ctrl+Shift+Q must quit with exit code 0
KLOG="$(mktemp)"; KDIR="$(mktemp -d)"
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions 2 --data-dir "$(mktemp -d)" --selftest-keys "$KDIR" >"$KLOG" 2>&1 || { tail -20 "$KLOG"; fail "key self-test exit"; }
grep '^KEYS ' "$KLOG"
grep -q '^KEYS PASS' "$KLOG" || fail "operator keys"
grep -q '^QUIT operator' "$KLOG" || fail "Ctrl+Shift+Q did not quit with exit 0"
echo "loop: OK ($SESSIONS sessions)"
