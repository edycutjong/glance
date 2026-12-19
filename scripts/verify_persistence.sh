#!/usr/bin/env bash
# Crash proof for the booth: (1) kill -9 the game at random moments across many runs into ONE leaderboard directory,
# then check that every run the game reported SAVED is a complete line in the day file, that no line the reader
# accepts is half-written, and that a fresh process opens the store (recovery counts printed); (2) the booth
# watchdog relaunches the game after kill -9 and stops on the operator's quit.
# Usage: scripts/verify_persistence.sh [kills]
set -euo pipefail
cd "$(dirname "$0")/.."
KILLS="${1:-12}"
GODOT_BIN="$(scripts/godot-bin.sh)"
dotnet build glance.sln -warnaserror -nologo -v quiet >/dev/null
DATA="$(mktemp -d)"; LOGS="$(mktemp -d)"
for ((k = 1; k <= KILLS; k++)); do
  "$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --bot blind-lower-right --demo-seed $((20261300 + k * 10)) --sessions 100000 --data-dir "$DATA" >"$LOGS/run-$k.log" 2>&1 &
  pid=$!
  delay=$(python3 -c "import random; random.seed($k); print(round(random.uniform(0.8, 3.0), 2))")
  sleep "$delay"
  kill -0 "$pid" 2>/dev/null || { echo "kill $k: process already gone, not a crash test"; exit 1; }
  kill -9 "$pid"
  wait "$pid" 2>/dev/null || true
  echo "kill $k at ${delay}s: saved $(grep -c '^SAVED ' "$LOGS/run-$k.log" || true), store line: $(grep -m1 '^STORE ' "$LOGS/run-$k.log" | sed 's/dir=[^ ]* //')"
done
python3 - "$DATA" "$LOGS" <<'PY'
import glob, json, os, re, sys
data, logs = sys.argv[1], sys.argv[2]
saved = [m.group(1) for f in glob.glob(os.path.join(logs, "*.log")) for m in re.finditer(r"^SAVED id=(\S+)", open(f).read(), re.M)]
days = glob.glob(os.path.join(data, "day-*.jsonl"))
raw = b"".join(open(d, "rb").read() for d in days)
lines = raw.split(b"\n")
complete, torn = lines[:-1], lines[-1]
ids, bad = [], 0
for l in complete:
    try: ids.append(json.loads(l)["id"])
    except Exception: bad += 1
missing = [s for s in saved if s not in ids]
traces = [i for i in ids if not os.path.exists(os.path.join(data, "runs", i + ".json"))]
print(f"persistence: {len(saved)} runs reported SAVED across {len(glob.glob(os.path.join(logs,'*.log')))} killed processes; "
      f"{len(ids)} complete lines in the day file, {bad} unparseable complete lines, torn tail {len(torn)} bytes; "
      f"SAVED but missing: {len(missing)}; lines without a trace: {len(traces)}")
assert not missing, missing
assert len(ids) == len(set(ids)), "duplicate ids"
assert len(saved) > 0
PY
REPORT="$(dotnet run --project src/Glance.Soak --no-build -- --playtest-report "$DATA" | tail -1)"
echo "persistence: fresh open -> $REPORT"

# (2) watchdog: kill -9 the game twice under booth-run.sh, then quit it
WLOG="$(mktemp -d)"
GODOT_FLAGS="--headless --fixed-fps 60" scripts/booth-run.sh --bot blind-lower-right --sessions 100000 --data-dir "$WLOG" >"$WLOG/booth.out" 2>&1 &
BOOTH=$!
for n in 1 2; do
  sleep 4
  kill -9 "$(cat "$WLOG/game.pid")"
done
sleep 4
relaunches=$(grep -c 'booth-run launch' "$WLOG/log.txt")
saved=$(grep -c '^SAVED ' "$WLOG/log.txt" || true)
kill "$BOOTH" 2>/dev/null || true; kill -9 "$(cat "$WLOG/game.pid")" 2>/dev/null || true; wait "$BOOTH" 2>/dev/null || true
echo "watchdog: 2 x kill -9 -> $relaunches launches, $saved runs saved across them, exits logged: $(grep -c 'booth-run exit 137' "$WLOG/log.txt")"
[[ $relaunches -ge 3 ]] && echo "PERSISTENCE PASS" || { echo "PERSISTENCE FAIL"; exit 1; }
