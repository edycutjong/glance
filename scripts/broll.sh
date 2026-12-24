#!/usr/bin/env bash
# Cut a recorded session (scripts/record-broll.sh) into docs/broll.gif (README, seamless loop, no sound) and an MP4
# master with the game's own sound (for the X post: the kitchen converts it with x_video.py).
# Usage: scripts/broll.sh <run-dir> <out-dir> [gif|x|both]
set -euo pipefail
cd "$(dirname "$0")/.."
RUN="$1"; OUT="$2"; WHAT="${3:-both}"
edit() { uv run --quiet --with pillow --with numpy python scripts/broll_edit.py "$RUN/rec" "$1" "$OUT/$1"; }
if [[ "$WHAT" != x ]]; then
  rm -rf "$OUT/gif"; edit gif
  gifski --quiet --fps 30 --width 1280 --quality 100 -o docs/broll.gif "$OUT"/gif/frames/*.png
  echo "GIF docs/broll.gif $(stat -f %z docs/broll.gif) bytes"
fi
if [[ "$WHAT" != gif ]]; then
  rm -rf "$OUT/x"; edit x
  # loudness: two-pass loudnorm in linear mode (one gain for the whole clip, no compression) to -16 LUFS, -2 dBTP
  # (2 dB of headroom: the AAC encode for X overshoots a -1.5 dBTP master to about -0.9)
  LN="I=-16:TP=-2:LRA=20"
  M="$(ffmpeg -hide_banner -i "$OUT/x/audio.wav" -af "loudnorm=$LN:print_format=json" -f null - 2>&1 | sed -n '/^{/,/^}/p')"
  v() { python3 -c 'import json,sys; print(json.loads(sys.argv[1])[sys.argv[2]])' "$M" "$1"; }
  ffmpeg -v error -y -i "$OUT/x/audio.wav" -af "loudnorm=$LN:linear=true:measured_I=$(v input_i):measured_TP=$(v input_tp):measured_LRA=$(v input_lra):measured_thresh=$(v input_thresh):offset=$(v target_offset)" \
    -ar 48000 "$OUT/x/audio-norm.wav"
  ffmpeg -v error -y -framerate 30 -i "$OUT/x/frames/%05d.png" -i "$OUT/x/audio-norm.wav" -c:v libx264 -preset slow -crf 12 \
    -pix_fmt yuv420p -c:a pcm_s16le -shortest "$OUT/broll-x-master.mov"
  echo "MASTER $OUT/broll-x-master.mov"
fi
