#!/usr/bin/env bash
# Record one real GLANCE session for the b-roll: both windows on every frame (the game's own --record), plus the play
# window and the game's own sound through Godot's Movie Maker. Fixed 60 fps, so saving frames never changes the run.
# The board first gets 7 headless sessions of the seeded mixed crowd (the H2 soak seed 20261219; 6 saved runs and 1
# walk-away), like a booth mid-day; then one run of the bot built to miss the lower right (blind-lower-right) is played
# and recorded. SEED defaults to 20261227: the first seed after the demo seed (20261226, an "even field" run) whose run
# names a corner, as this bot's runs do in 72.6% of cases (bench/finding-calibration.md).
# Usage: scripts/record-broll.sh <run-dir>     SECOND_SCREEN=0 on a one-monitor Mac (default 1). About 16 min, ~2 GB.
# Then: scripts/broll.sh <run-dir> <out-dir>
set -euo pipefail
cd "$(dirname "$0")/.."
RUN="$1"
GODOT_BIN="$(scripts/godot-bin.sh)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
rm -rf "$RUN"; mkdir -p "$RUN/movie" "$RUN/data"
"$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --soak 7 --demo-seed 20261219 --data-dir "$RUN/data" >"$RUN/prepop.log" 2>&1
echo "PREPOP saved=$(grep -c '^SAVED' "$RUN/prepop.log") $(grep '^LOOP' "$RUN/prepop.log")"
"$GODOT_BIN" --path src/Glance.Game --fixed-fps 60 --resolution 1920x1080 --write-movie "$RUN/movie/session.avi" -- \
  --bot blind-lower-right --demo-seed "${SEED:-20261227}" --sessions 1 --second-screen "${SECOND_SCREEN:-1}" \
  --data-dir "$RUN/data" --record "$RUN/rec" --linger 30 >"$RUN/log.txt" 2>&1
grep -E '^(RUN |LOOP|RECORD frames|BOARD mode)' "$RUN/log.txt"
[[ -n "$(ls "$RUN/rec" | grep -m1 '^b-')" ]] || { echo "FAIL no second-screen frames (board window not opened)"; exit 1; }
ffmpeg -v error -y -i "$RUN/movie/session.avi" -vn -c:a pcm_s16le "$RUN/movie/session.wav"
uv run --quiet --with pillow --with numpy python scripts/broll_marks.py "$RUN"
