#!/usr/bin/env bash
# Dump every procedural sound cue to WAV (the game's own synth, --dump-sfx) and measure each with ffmpeg volumedetect.
# Usage: scripts/sfx_levels.sh [out.txt]   (default bench/sfx-levels.txt). Peaks must stay below 0 dBFS (no clipping).
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="${1:-bench/sfx-levels.txt}"
GODOT_BIN="${GODOT:-$(python3 -c 'import os,shutil; print(os.path.realpath(shutil.which("godot") or "/Applications/Godot_mono.app/Contents/MacOS/Godot"))')}"
DIR="$(mktemp -d)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
"$GODOT_BIN" --headless --path src/Glance.Game -- --dump-sfx "$DIR" | grep '^SFX'
{
  echo "# GLANCE procedural sound cues — measured $(date -u +%Y-%m-%dT%H:%MZ) on commit $(git rev-parse --short HEAD)"
  echo "# cue | duration_s | mean_dBFS | peak_dBFS   (16-bit mono 44.1 kHz, synthesised in src/Glance.Game/Sfx.cs; no audio files shipped)"
  worst=-200
  for f in "$DIR"/*.wav; do
    m=$(ffmpeg -hide_banner -nostats -i "$f" -af volumedetect -f null - 2>&1)
    mean=$(grep -oE 'mean_volume: [-0-9.]+' <<<"$m" | awk '{print $2}')
    peak=$(grep -oE 'max_volume: [-0-9.]+' <<<"$m" | awk '{print $2}')
    dur=$(ffprobe -v error -show_entries format=duration -of csv=p=0 "$f")
    printf '%s | %.3f | %s | %s\n' "$(basename "$f" .wav)" "$dur" "$mean" "$peak"
    worst=$(python3 -c "print(max($worst, $peak))")
  done
  echo "# loudest peak: ${worst} dBFS -> $(python3 -c "print('PASS (no clipping)' if $worst < 0 else 'FAIL')")"
} > "$OUT"
tail -1 "$OUT"
