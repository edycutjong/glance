#!/usr/bin/env bash
# Real-time frame-time probe on THIS machine: windowed play screen (1920x1080) + the leaderboard window on screen 1
# (when present), seeded bot driving N full sessions in real time (no --fixed-fps), FrameProbe writing per-frame CSV.
# Usage: scripts/frametime.sh [sessions] [summary-out]   (default 2, bench/frametime-latest.txt)
set -euo pipefail
cd "$(dirname "$0")/.."
N="${1:-2}"; OUT="${2:-bench/frametime-latest.txt}"
GODOT_BIN="${GODOT:-$(python3 -c 'import os,shutil; print(os.path.realpath(shutil.which("godot") or "/Applications/Godot_mono.app/Contents/MacOS/Godot"))')}"
CSV="$(mktemp -d)/frames.csv"; LOG="$(mktemp)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
"$GODOT_BIN" --path src/Glance.Game --resolution 1920x1080 ${GODOT_ARGS:-} -- --windowed --second-screen 1 --bot median --demo-seed 20261226 \
  --sessions "$N" --data-dir "$(mktemp -d)" --frametimes "$CSV" >"$LOG" 2>&1 || true
{
  echo "# GLANCE frame-time probe — $(date -u +%Y-%m-%dT%H:%MZ), commit $(git rev-parse --short HEAD), $(sysctl -n machdep.cpu.brand_string), macOS $(sw_vers -productVersion), $("$GODOT_BIN" --version)"
  echo "# real time, windowed play 1920x1080 + leaderboard window, bot 'median' x $N sessions; work = process + render-setup CPU + viewport CPU render (ms); gpu = measured viewport GPU time"
  grep -E '^(BOARD|LOOP|FRAMES)' "$LOG" | sed 's| csv=.*||'
  python3 - "$CSV" <<'PY'
import csv, sys
rows = list(csv.DictReader(open(sys.argv[1])))
by = {}
for r in rows:
    by.setdefault(r['state'], []).append(float(r['work_ms']))
def p(xs, q):
    xs = sorted(xs); return xs[max(0, min(len(xs) - 1, int(-(-q * len(xs) // 1)) - 1))]
for st, xs in sorted(by.items()):
    print(f"state={st} n={len(xs)} work_p50={p(xs,.5):.2f} work_p95={p(xs,.95):.2f} work_p99={p(xs,.99):.2f} work_max={max(xs):.2f}")
PY
} > "$OUT"
cat "$OUT"
