#!/usr/bin/env bash
# Every control answers: run the game with --selftest-ui (injected mouse events through Godot's input pipeline,
# the pointer placed in code), save a frame per state, then compare each control's crop idle vs hover vs press.
# Usage: scripts/verify_ui_feedback.sh <out-dir>     (windowed, 1920x1080; the board goes to screen 1 if present)
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="$(mkdir -p "$1" && cd "$1" && pwd)"
GODOT_BIN="$(scripts/godot-bin.sh)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
echo "commit $(git rev-parse --short HEAD)$(git diff --quiet -- src || echo ' (src modified)')  ·  $(date -u +%Y-%m-%dT%H:%MZ)"
"$GODOT_BIN" --path src/Glance.Game --fixed-fps 60 --resolution 1920x1080 -- --windowed --second-screen 1 \
  --selftest-ui "$OUT" --data-dir "$(mktemp -d)" 2>&1 | grep -E '^UI ' | tee "$OUT/ui-log.txt" || true
python3 scripts/ui_feedback_check.py "$OUT"
