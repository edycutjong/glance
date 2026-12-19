#!/usr/bin/env bash
# Runs the release exports headless and checks that the bundled .NET runtime plays a seeded bot session
# identical to the core's (BOT MATCH, score 487 for demo seed 20261226, bench/demo-run.json).
#   macOS  : unzip dist/macos/GLANCE.zip, run the app's binary with PATH reduced and DOTNET_ROOT unset.
#   Linux  : dist/linux in an Ubuntu 24.04 linux/amd64 container (Docker, emulated on Apple silicon) with the
#            packages a desktop install already has (libicu, fontconfig, X11, GL, ALSA). Skipped without Docker.
#   Windows: NOT runnable here. Only the file layout is checked (exe + data folder with coreclr and Glance.*.dll).
# Usage: scripts/verify_export.sh [out-file]   (run scripts/export.sh macOS Windows Linux first)
set -uo pipefail
cd "$(dirname "$0")/.."
OUT="${1:-bench/export-check.txt}"
: > "$OUT"
say() { echo "$@" | tee -a "$OUT"; }
fail=0
say "export check $(date -u +%FT%TZ) commit=$(git rev-parse --short HEAD 2>/dev/null || echo unknown) godot=$("$(scripts/godot-bin.sh)" --version | head -1)"
WANT=$(python3 -c 'import json;print(json.load(open("bench/demo-run.json"))["score"])')

# macOS
T=$(mktemp -d); D=$(mktemp -d)
unzip -q dist/macos/GLANCE.zip -d "$T"
n=$(unzip -l dist/macos/GLANCE.zip | grep -cE 'libcoreclr|libhostfxr|System\.Private\.CoreLib|Glance\.Game\.dll|Glance\.Core\.dll')
say "macOS: zip $(du -h dist/macos/GLANCE.zip | cut -f1), runtime+assembly entries (coreclr/hostfxr/CoreLib/Glance.*): $n"
LOG=$(env -u DOTNET_ROOT PATH=/usr/bin:/bin timeout 180 "$T/GLANCE.app/Contents/MacOS/GLANCE" --headless --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions 1 --data-dir "$D" 2>&1)
if echo "$LOG" | grep -q '^LOOP PASS' && echo "$LOG" | grep -q "score=$WANT "; then say "macOS: PASS exported app ran 1 bot session headless, score=$WANT, BOT MATCH, LOOP PASS (this Mac has the .NET SDK installed; a Mac without it is untested)"; else say "macOS: FAIL"; echo "$LOG" | tail -5 | tee -a "$OUT"; fail=1; fi

# macOS again, WINDOWED: a real window and the renderer, fixed 1/60 s steps (so it finishes in seconds, not in 70 s of real time)
D2=$(mktemp -d)
LOGW=$(env -u DOTNET_ROOT PATH=/usr/bin:/bin timeout 180 "$T/GLANCE.app/Contents/MacOS/GLANCE" --fixed-fps 60 -- --windowed --single --bot blind-lower-right --demo-seed 20261226 --sessions 1 --data-dir "$D2" 2>&1)
if echo "$LOGW" | grep -q '^LOOP PASS' && echo "$LOGW" | grep -q "score=$WANT " && echo "$LOGW" | grep -q 'headless=False'; then say "macOS windowed: PASS exported app opened a real window ($(echo "$LOGW" | grep -o 'OpenGL API[^-]*' | head -1)), 1 bot session at fixed 1/60 s steps, score=$WANT, LOOP PASS (not a human-input run)"; else say "macOS windowed: FAIL"; echo "$LOGW" | tail -5 | tee -a "$OUT"; fail=1; fi

# Windows (layout only)
W=dist/windows/data_Glance.Game_windows_x86_64
if [[ -f dist/windows/GLANCE.exe && -f dist/windows/GLANCE.pck && -f $W/coreclr.dll && -f $W/hostfxr.dll && -f $W/Glance.Game.dll && -f $W/Glance.Core.dll ]]; then
  say "Windows: LAYOUT OK ($(file -b dist/windows/GLANCE.exe | cut -c1-40)); NOT RUN: no Windows machine available to the build"
else say "Windows: LAYOUT FAIL"; fail=1; fi

# Linux (container)
if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
  L=$(docker run --rm --platform linux/amd64 -v "$PWD/dist/linux:/app:ro" ubuntu:24.04 bash -c 'apt-get update -qq >/dev/null 2>&1; apt-get install -y -qq libicu74 libfontconfig1 libx11-6 libxcursor1 libxinerama1 libxi6 libxrandr2 libgl1 libasound2t64 >/dev/null 2>&1; mkdir /data; cd /app && timeout 300 ./GLANCE.x86_64 --headless --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions 1 --data-dir /data 2>&1' 2>&1)
  if echo "$L" | grep -q '^LOOP PASS' && echo "$L" | grep -q "score=$WANT "; then say "Linux: PASS exported x86-64 binary ran 1 bot session headless in an emulated Ubuntu 24.04 container (needs libicu; no display, no GPU), score=$WANT, BOT MATCH, LOOP PASS; real Linux hardware untested"; else say "Linux: FAIL"; echo "$L" | tail -5 | tee -a "$OUT"; fail=1; fi
else say "Linux: SKIPPED (no Docker daemon)"; fi
exit $fail
