#!/usr/bin/env bash
# Render real frames of every screen (attract, countdown, play, Field Map bloom, result) from a seeded bot run,
# windowed at 1920x1080. Always rebuilds the game first, so a frame can never come from a stale assembly.
# Usage: scripts/capture.sh <out-dir> <bot-profile> <seed>     e.g. scripts/capture.sh /tmp/frames median 20261226
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="$1"; BOT="$2"; SEED="$3"
if [[ -n "${GODOT:-}" ]]; then GODOT_BIN="$GODOT"
elif command -v godot >/dev/null 2>&1; then GODOT_BIN="$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$(command -v godot)")"
else GODOT_BIN=/Applications/Godot_mono.app/Contents/MacOS/Godot; fi
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
mkdir -p "$OUT"
"$GODOT_BIN" --path src/Glance.Game --fixed-fps 60 --resolution 1920x1080 -- --bot "$BOT" --demo-seed "$SEED" --sessions 1 --capture "$(cd "$OUT" && pwd)" 2>&1 | grep -E '^(RUN|CAPTURE|LOOP)' | sed 's|CAPTURE .*/|CAPTURE |'
