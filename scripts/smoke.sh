#!/usr/bin/env bash
# Headless boot harness: build the solution, import the Godot project, run N fixed-step frames, assert SMOKE PASS.
# Usage: scripts/smoke.sh [frames]        (GODOT=/path/to/Godot overrides the binary)
set -euo pipefail
cd "$(dirname "$0")/.."
FRAMES="${1:-3600}"

resolve_godot() {
  if [[ -n "${GODOT:-}" ]]; then echo "$GODOT"; return; fi
  # Godot .NET finds GodotSharp/ next to the REAL binary; a symlink on PATH breaks that, so resolve it.
  if command -v godot >/dev/null 2>&1; then
    python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$(command -v godot)"; return
  fi
  local mac=/Applications/Godot_mono.app/Contents/MacOS/Godot
  if [[ -x "$mac" ]]; then echo "$mac"; return; fi
  echo "smoke: no Godot .NET binary (set GODOT=...)" >&2; exit 2
}
GODOT_BIN="$(resolve_godot)"
echo "smoke: godot=$("$GODOT_BIN" --version) frames=$FRAMES"

dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
"$GODOT_BIN" --headless --path src/Glance.Game --import >/dev/null 2>&1

LOG="$(mktemp)"
set +e
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --smoke --frames "$FRAMES" >"$LOG" 2>&1
CODE=$?
set -e
grep -E '^GLANCE|^SMOKE|ERROR|SCRIPT ERROR' "$LOG" || true
if [[ $CODE -ne 0 ]] || ! grep -q '^SMOKE PASS' "$LOG"; then
  echo "smoke: FAIL (exit $CODE)"; tail -40 "$LOG"; exit 1
fi
if grep -qE '^(ERROR|SCRIPT ERROR)' "$LOG"; then
  echo "smoke: FAIL (engine errors in log)"; exit 1
fi
echo "smoke: OK"
