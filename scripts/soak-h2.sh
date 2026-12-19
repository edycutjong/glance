#!/usr/bin/env bash
# H2 (soak.md): the real Godot scene tree driven by the seeded mixed crowd, headless, fixed 1/60 s steps, real store + reset path.
# Usage: scripts/soak-h2.sh [sessions] [out-dir]   (default 1000, bench/)
set -euo pipefail
cd "$(dirname "$0")/.."
N="${1:-1000}"; OUT="${2:-bench}"
GODOT_BIN="$(scripts/godot-bin.sh)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
"$GODOT_BIN" --headless --path src/Glance.Game --import >/dev/null 2>&1 || true
LOG="$(mktemp)"; DATA="$(mktemp -d)"
START=$(date +%s)
set +e
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --soak "$N" --demo-seed 20261219 --data-dir "$DATA" >"$LOG" 2>&1
CODE=$?
set -e
WALL=$(( $(date +%s) - START ))
mkdir -p "$OUT"
{
  echo "# GLANCE H2 scene soak — $(date -u +%Y-%m-%dT%H:%MZ), commit $(git rev-parse --short HEAD)$(git diff --quiet HEAD 2>/dev/null || echo -dirty), $(sysctl -n machdep.cpu.brand_string), macOS $(sw_vers -productVersion), $("$GODOT_BIN" --version), dotnet $(dotnet --version)"
  echo "# headless (dummy renderer: nothing is drawn), fixed 1/60 s steps, $N sessions (the H1 profile proportions, own seeded draw: median/novice/strong/blind/clicker/rhythm/walk-away/hesitant/noisy; Again and idle-timeout resets alternate), exit code $CODE, wall $WALL s"
  python3 scripts/soak_eval.py "$LOG" "$DATA" "$OUT/soak-h2.csv" H2
} | tee "$OUT/soak-h2-summary.txt"
rm -rf "$DATA" "$LOG"
