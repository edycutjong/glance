#!/usr/bin/env bash
# M8, last clause: kill -9 the real game under the booth watchdog and time kill -> the relaunched game back in Attract
# (its "GLANCE game" ready line; the game starts in Attract). Headless engine, so this is process + .NET + scene boot, not window creation.
# Usage: scripts/soak-relaunch.sh [trials] [out-file]
set -euo pipefail
cd "$(dirname "$0")/.."
TRIALS="${1:-5}"; OUT="${2:-bench/soak-relaunch.txt}"
DATA="$(mktemp -d)"
GODOT_FLAGS="--headless" scripts/booth-run.sh --data-dir "$DATA" >"$DATA/wrapper.out" 2>&1 &
WRAP=$!
python3 - "$DATA" "$TRIALS" "$OUT" "$(git rev-parse --short HEAD)" <<'PY'
import os, signal, subprocess, sys, time
data, trials, out, commit = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4]
log, pidf = os.path.join(data, "log.txt"), os.path.join(data, "game.pid")
def ready_count():
    try: return open(log, errors="replace").read().count("GLANCE game refresh_hz=")
    except FileNotFoundError: return 0
t0 = time.time()
while ready_count() < 1:
    if time.time() - t0 > 180: sys.exit("game never became ready")
    time.sleep(0.05)
res = []
for k in range(trials):
    time.sleep(1.5)
    before = ready_count()
    pid = int(open(pidf).read())
    t = time.perf_counter()
    os.kill(pid, signal.SIGKILL)
    while ready_count() <= before:
        if time.perf_counter() - t > 60: sys.exit("no relaunch within 60 s")
        time.sleep(0.01)
    res.append(time.perf_counter() - t)
    while int(open(pidf).read()) == pid: time.sleep(0.01)
lines = [f"# GLANCE relaunch after kill -9 under scripts/booth-run.sh (watchdog sleeps 1 s, then relaunches) — commit {commit}, headless engine, {trials} trials",
         "relaunch_s: " + ", ".join(f"{r:.2f}" for r in res),
         f"max {max(res):.2f} s, median {sorted(res)[len(res)//2]:.2f} s — M8 limit: <= 5 s to Attract",
         f"M8 relaunch {'PASS' if max(res) <= 5 else 'FAIL'}"]
open(out, "w").write("\n".join(lines) + "\n"); print("\n".join(lines))
PY
CODE=$?
pkill -P "$WRAP" 2>/dev/null || true; kill "$WRAP" 2>/dev/null || true
pkill -f "src/Glance.Game.*$DATA" 2>/dev/null || true
rm -rf "$DATA"
exit $CODE
