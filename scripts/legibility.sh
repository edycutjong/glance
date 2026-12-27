#!/usr/bin/env bash
# YouTube legibility proxy for the flares (build-plan P1d): render 10 s of REAL play with Godot's movie maker
# (fixed 60 fps, PNG frames, seeded bot), then encode it the way a viewer receives it and count, per encode, how many
# frames still show each flare and how bright it stays. A flare = amber pixels (R - B high) away from the ring.
# This is a proxy: the binding check is a human watching on a phone and a laptop (still to do), and the rendered edit in P6.
# Usage: scripts/legibility.sh [out.txt]   (default bench/legibility-p1d.txt)
set -euo pipefail
cd "$(dirname "$0")/.."
OUT="${1:-bench/legibility-p1d.txt}"
GODOT_BIN="${GODOT:-$(python3 -c 'import os,shutil; print(os.path.realpath(shutil.which("godot") or "/Applications/Godot_mono.app/Contents/MacOS/Godot"))')}"
W="$(mktemp -d)"; mkdir -p "$W/png"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >/dev/null
# attract ~1 s + countdown 3 s + play: frames 1500..2099 = run time ~21..31 s
"$GODOT_BIN" --path src/Glance.Game --resolution 1920x1080 --fixed-fps 60 --write-movie "$W/png/f.png" --quit-after 2160 \
  -- --windowed --single --bot median --demo-seed 20261226 --sessions 1 --data-dir "$(mktemp -d)" >/dev/null 2>&1 || true
ffmpeg -v error -y -framerate 60 -start_number 1500 -i "$W/png/f%08d.png" -frames:v 600 -c:v libx264 -crf 10 -preset slow -pix_fmt yuv420p "$W/source.mp4"
# delivery-like encodes: 1080p60 ~6 Mbps (desktop), 720p60 ~3 Mbps, 480p30 ~1 Mbps (phone on a weak connection)
ffmpeg -v error -y -i "$W/source.mp4" -c:v libx264 -b:v 6M -maxrate 6M -bufsize 12M -preset medium -pix_fmt yuv420p "$W/e1080.mp4"
ffmpeg -v error -y -i "$W/source.mp4" -vf scale=1280:720 -c:v libx264 -b:v 3M -maxrate 3M -bufsize 6M -preset medium -pix_fmt yuv420p "$W/e720.mp4"
ffmpeg -v error -y -i "$W/source.mp4" -vf scale=854:480,fps=30 -c:v libx264 -b:v 1M -maxrate 1M -bufsize 2M -preset medium -pix_fmt yuv420p "$W/e480.mp4"
for v in source e1080 e720 e480; do mkdir -p "$W/$v"; ffmpeg -v error -i "$W/$v.mp4" -vf scale=480:270 "$W/$v/%05d.png"; done
python3 - "$W" > "$OUT.tmp" <<'PY'
import sys, glob, os
import numpy as np
from PIL import Image
w = sys.argv[1]
def stats(name):
    files = sorted(glob.glob(os.path.join(w, name, "*.png")))
    fps = 30 if name == "e480" else 60
    peaks = []
    for f in files:
        a = np.asarray(Image.open(f).convert("RGB")).astype(int)
        d = a[..., 0] - a[..., 2]                            # amber = high red, low blue; ink/grey/background ~0
        m = d >= 60
        ok = False
        if m.sum() >= 12:
            ys, xs = np.nonzero(m)
            cy, cx = int(ys.mean()), int(xs.mean())
            ok = bool(m[cy, cx])                             # a flare is a filled disc; a hit-pulse ring is hollow
        peaks.append(int(d[m].max()) if ok else 0)
    peaks = np.array(peaks)
    on = peaks > 0                                           # "a flare is on screen" in this frame
    runs, i = [], 0
    while i < len(on):
        if on[i]:
            j = i
            while j < len(on) and on[j]:
                j += 1
            runs.append((j - i, int(peaks[i:j].max())))
            i = j
        else:
            i += 1
    return fps, len(files), runs
src = stats("source")
print("# encode | fps | frames | flares seen | frames per flare (min/median) | ms per flare (min) | peak R-B (median of flare peaks; source amber = %d)" % 223)
for name in ["source", "e1080", "e720", "e480"]:
    fps, n, runs = stats(name)
    if runs:
        lens = sorted(r[0] for r in runs); pk = sorted(r[1] for r in runs)
        print(f"{name} | {fps} | {n} | {len(runs)} | {lens[0]}/{lens[len(lens)//2]} | {lens[0]*1000/fps:.0f} | {pk[len(pk)//2]}")
    else:
        print(f"{name} | {fps} | {n} | 0 | - | - | -")
PY
{
  echo "# GLANCE flare legibility proxy — $(date -u +%Y-%m-%dT%H:%MZ), commit $(git rev-parse --short HEAD); 10 s of real play (run time ~21-31 s, seed 20261226, bot median), movie maker 60 fps PNG -> x264"
  echo "# encodes: source (crf 10), e1080 = 1080p60 6 Mbps, e720 = 720p60 3 Mbps, e480 = 480p30 1 Mbps; analysed at 480x270; a frame 'shows a flare' when >= 12 px have R-B >= 60 and the blob's centroid is itself amber (filled disc, not the hollow hit-pulse ring)"
  cat "$OUT.tmp"
} > "$OUT"
rm -f "$OUT.tmp"
cat "$OUT"
