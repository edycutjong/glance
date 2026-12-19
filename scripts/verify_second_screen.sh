#!/usr/bin/env bash
# Windowed (needs a desktop session): which board mode each --second-screen / --single flag really picks.
# Each case starts the game with a bot, waits for the BOARD line, then stops it. Out: bench/second-screen-check.txt
# Expectations: --single and an absent screen index -> single-screen board (F2 toggles it); a present index -> a native
# unfocusable window on that screen; no flag -> the first screen that is not the play screen when >= 2 screens exist.
set -uo pipefail
cd "$(dirname "$0")/.."
GB="$(scripts/godot-bin.sh)"
OUT="${1:-bench/second-screen-check.txt}"
: > "$OUT"
echo "second-screen check $(date -u +%FT%TZ) commit=$(git rev-parse --short HEAD 2>/dev/null || echo unknown)" | tee -a "$OUT"
fail=0
run_case() { # name expect-regex args...
  local name="$1" want="$2"; shift 2
  local d log; d=$(mktemp -d); log=$(mktemp)
  "$GB" --path src/Glance.Game --fixed-fps 60 -- --windowed --bot median --sessions 1 --data-dir "$d" "$@" >"$log" 2>&1 &
  local pid=$!
  for _ in $(seq 1 60); do grep -q '^BOARD mode=' "$log" && break; sleep 0.5; done
  kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
  local line; line=$(grep -E '^BOARD (mode|second)' "$log" | tr '\n' '|' | cut -c1-220)
  if [[ "$line" =~ $want ]]; then echo "PASS $name: $line" | tee -a "$OUT"; else echo "FAIL $name: $line" | tee -a "$OUT"; fail=1; fi
}
run_case "--single"            'mode=single-screen'                       --single
run_case "--second-screen 7"   'not present.*single-screen'               --second-screen 7
SCREENS=$(grep -o "screens=[0-9]*" "$OUT" | head -1 | cut -d= -f2); SCREENS=${SCREENS:-1}
if (( SCREENS >= 2 )); then WANT1='mode=second-window screen=1'; else WANT1='single-screen'; fi
run_case "--second-screen 1"   "$WANT1" --second-screen 1
run_case "(no flag, auto)"     'mode=(second-window|single-screen)'
# F2 in single-screen mode really flips the board (key self-test through Godot's input pipeline, windowed)
K=$(mktemp -d); KL=$(mktemp)
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
timeout 120 "$GB" --path src/Glance.Game --fixed-fps 60 -- --windowed --single --bot blind-lower-right --demo-seed 20261226 --sessions 2 --data-dir "$(mktemp -d)" --selftest-keys "$K" >"$KL" 2>&1
line=$(grep '^KEYS ' "$KL" | cut -c1-260)
if echo "$line" | grep -q 'KEYS PASS.*F2_toggles_board=ok'; then echo "PASS F2 single-screen toggle: $line" | tee -a "$OUT"; else echo "FAIL F2 single-screen toggle: $line" | tee -a "$OUT"; fail=1; fi
exit $fail
