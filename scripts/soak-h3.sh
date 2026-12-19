#!/usr/bin/env bash
# H3 (soak.md): windowed, real renderer, REAL TIME, both windows (play 1920x1080 + leaderboard on screen 1), launched through
# booth-run.sh (watchdog active), the seeded mixed bot crowd driving the session API (not OS mouse events). Unattended; use for the
# overnight booth-day proof: scripts/soak-h3.sh 4
# Usage: scripts/soak-h3.sh HOURS [out-dir]   (HOURS may be fractional, e.g. 0.1 for a smoke run)
set -euo pipefail
cd "$(dirname "$0")/.."
HOURS="${1:-4}"; OUT="${2:-bench}"
SECS=$(python3 -c "print(int(float('$HOURS') * 3600))")
DATA="$(mktemp -d)"; CSV="$DATA/frames.csv"
mkdir -p "$OUT"
START=$(date +%s)
LOAD0="$(uptime | sed 's/.*load averages*: //')"
# vsync OFF and capped at 120 fps: with vsync on the probe's "work" absorbs the vsync wait (bench/frametime-p1d-vsync.txt vs -novsync.txt),
# so M6 is only meaningful vsync-off; the cap keeps a 4 h run from pinning the GPU at full tilt
GODOT_FLAGS="--resolution 1920x1080 --disable-vsync --max-fps 120" scripts/booth-run.sh --windowed --second-screen 1 --soak 1000000 --soak-seconds "$SECS" \
  --demo-seed 20261219 --frametimes "$CSV" --data-dir "$DATA" >"$DATA/booth-run.out" 2>&1 || true
WALL=$(( $(date +%s) - START ))
LOAD1="$(uptime | sed 's/.*load averages*: //')"
GODOT_BIN="$(scripts/godot-bin.sh)"
{
  echo "# GLANCE H3 windowed real-time soak — $(date -u +%Y-%m-%dT%H:%MZ), commit $(git rev-parse --short HEAD)$(git diff --quiet HEAD 2>/dev/null || echo -dirty), $(sysctl -n machdep.cpu.brand_string), macOS $(sw_vers -productVersion), $("$GODOT_BIN" --version), dotnet $(dotnet --version)"
  echo "# real time, windowed play 1920x1080 + leaderboard window on screen 1, vsync OFF capped at 120 fps (so work_* excludes the vsync wait; the missed-vsync count below is not meaningful), launched through scripts/booth-run.sh, planned $HOURS h, ran $(python3 -c "print(round($WALL/3600, 2))") h wall; load average at start [$LOAD0], at end [$LOAD1] (this Mac also ran other jobs: frame times are measured under that load, not on an idle machine)"
  echo "# bot-driven (session API, seeded crowd), not OS mouse events; Again and idle-timeout resets alternate"
  grep -E '^FRAMES ' "$DATA/log.txt" | tail -1 | sed 's| csv=.*||' || true
  python3 scripts/soak_eval.py "$DATA/log.txt" "$DATA" "$OUT/soak-h3.csv" H3 "$CSV"
} | tee "$OUT/soak-h3-summary.txt"
python3 - "$CSV" "$OUT/soak-h3-frames.csv" <<'PY'
import csv, math, sys
rows = list(csv.DictReader(open(sys.argv[1])))
def pct(xs, q):
    xs = sorted(xs); return xs[max(0, min(len(xs) - 1, math.ceil(q * len(xs)) - 1))]
with open(sys.argv[2], "w", newline="") as f:
    w = csv.writer(f); w.writerow(["block_of_3600_frames", "frames", "work_p50_ms", "work_p95_ms", "work_p99_ms", "work_max_ms"])
    for i in range(0, len(rows), 3600):
        xs = [float(r["work_ms"]) for r in rows[i:i + 3600]]
        w.writerow([i // 3600, len(xs), f"{pct(xs,.5):.3f}", f"{pct(xs,.95):.3f}", f"{pct(xs,.99):.3f}", f"{max(xs):.3f}"])
PY
cp "$DATA/log.txt" "${TMPDIR:-/tmp}/glance-soak-h3-last.log" 2>/dev/null || true
rm -rf "$DATA"
