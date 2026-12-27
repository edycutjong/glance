#!/usr/bin/env bash
# Record the real GLANCE takes for the demo video. Every take is the game recording itself (FrameRecorder, --record):
# the play window (g-NNNNNN.png) and the second screen (b-NNNNNN.png) on every frame at a fixed 60 fps, so saving frames
# never changes the run; the game's own sound comes from Godot's Movie Maker of the same run. Every game process runs
# inside a macOS sandbox that denies ALL networking (the profile of scripts/verify_offline.sh).
#   main  : the board gets 7 headless sessions of the seeded mixed crowd (H2 soak seed 20261219), then one run of the bot
#           built to miss the lower right (seed 20261227) is played and recorded, with 30 s of attract after it.
#   spam  : one run of the button-masher bot (clicker, seed 20261226) on its own empty board: the UNRELIABLE stamp.
#   crash : the booth watchdog (scripts/booth-run.sh) on main's board. Launch 1, a median-bot run, gets SIGKILL 20 s into
#           play; the watchdog relaunches the game (launch 2, the same bot driver, next seed) and the board reloads from
#           disk. Measured: kill -> the relaunched game's first saved frame (wall clock, this machine, recording on).
# Bots play through the session API (no OS mouse events, no cursor drawn): a stress and demo model, not a human.
# Usage: scripts/record-demo.sh <run-dir> [main|spam|crash|all]     SECOND_SCREEN=0 on a one-monitor Mac (default 1).
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p "$1"; RUN="$(cd "$1" && pwd)"; WHAT="${2:-all}"
GODOT_BIN="$(scripts/godot-bin.sh)"
NO_NET='(version 1)(allow default)(deny network*)'
SS="${SECOND_SCREEN:-1}"
now() { python3 -c 'import time; print(f"{time.time():.3f}")'; }
frames() { find "$1" -name 'g-*.png' 2>/dev/null | wc -l | tr -d ' '; }
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
if sandbox-exec -p "$NO_NET" curl -s --max-time 4 -o /dev/null https://example.com; then echo "FAIL sandbox did not block a network call"; exit 1; fi
echo "sandbox: a sandboxed curl cannot reach the network; every game process below runs in that sandbox"

take_main() {
  local T="$RUN/main"; rm -rf "$T"; mkdir -p "$T/movie" "$T/data"
  sandbox-exec -p "$NO_NET" "$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --soak 7 --demo-seed 20261219 \
    --data-dir "$T/data" >"$T/prepop.log" 2>&1
  echo "main PREPOP saved=$(grep -c '^SAVED' "$T/prepop.log") $(grep '^LOOP' "$T/prepop.log" || true)"
  sandbox-exec -p "$NO_NET" "$GODOT_BIN" --path src/Glance.Game --fixed-fps 60 --resolution 1920x1080 --write-movie "$T/movie/session.avi" -- \
    --bot blind-lower-right --demo-seed 20261227 --sessions 1 --second-screen "$SS" --data-dir "$T/data" --record "$T/rec" --linger 30 >"$T/log.txt" 2>&1
  grep -E '^(STORE|STATE|RUN |SAVED|LOOP|BOARD)' "$T/log.txt" | sed 's/^/main /'
  ffmpeg -v error -y -i "$T/movie/session.avi" -vn -c:a pcm_s16le "$T/movie/session.wav"
  uv run --quiet --with pillow --with numpy python scripts/broll_marks.py "$T"
}

take_spam() {
  local T="$RUN/spam"; rm -rf "$T"; mkdir -p "$T/movie" "$T/data"
  sandbox-exec -p "$NO_NET" "$GODOT_BIN" --path src/Glance.Game --fixed-fps 60 --resolution 1920x1080 --write-movie "$T/movie/session.avi" -- \
    --bot clicker --demo-seed 20261226 --sessions 1 --second-screen "$SS" --data-dir "$T/data" --record "$T/rec" --linger 4 >"$T/log.txt" 2>&1
  grep -E '^(STORE|STATE|RUN |SAVED|LOOP|RECORD mark)' "$T/log.txt" | sed 's/^/spam /'
  ffmpeg -v error -y -i "$T/movie/session.avi" -vn -c:a pcm_s16le "$T/movie/session.wav"
}

take_crash() {
  local T="$RUN/crash" DATA="$RUN/main/data"
  [[ -d "$DATA" ]] || { echo "FAIL crash needs the main take's board ($DATA)"; exit 1; }
  rm -rf "$T"; mkdir -p "$T"
  cp -R "$DATA" "$T/data-before"   # the board as it was before the crash take, to compare after
  cat >"$T/glance-bin.sh" <<EOF
#!/usr/bin/env bash
# called by booth-run.sh as: glance-bin.sh -- --booth <args>
n=\$(( \$(cat "$T/launches" 2>/dev/null || echo 0) + 1 )); echo \$n >"$T/launches"
python3 -c 'import time; print(f"{time.time():.3f}")' >"$T/launch-\$n.t"
exec sandbox-exec -p '$NO_NET' "$GODOT_BIN" --path "$PWD/src/Glance.Game" --fixed-fps 60 --resolution 1920x1080 "\$@" \\
  --bot median --demo-seed \$((20261227 + n)) --sessions 1 --record "$T/rec-\$n"
EOF
  chmod +x "$T/glance-bin.sh"
  GLANCE_BIN="$T/glance-bin.sh" scripts/booth-run.sh --windowed --second-screen "$SS" --data-dir "$DATA" >"$T/booth.out" 2>&1 &
  local booth=$!
  # launch 1: attract 1.5 s + countdown 3 s + 20 s of play = 1,470 frames at 60 fps; kill when the recorder is past that
  until [[ "$(frames "$T/rec-1")" -ge 1470 ]]; do sleep 0.2; kill -0 "$booth" 2>/dev/null || { echo "FAIL watchdog died"; exit 1; }; done
  local pid; pid="$(cat "$DATA/game.pid")"
  local t_kill; t_kill="$(now)"; kill -9 "$pid"
  echo "crash KILL -9 pid=$pid at frame $(frames "$T/rec-1") t=$t_kill"
  until [[ "$(frames "$T/rec-2")" -ge 1 ]]; do sleep 0.02; done
  local t_first; t_first="$(now)"
  echo "crash RELAUNCH first frame saved $(python3 -c "print(f'{$t_first - $t_kill:.2f}')") s after kill -9 (watchdog 1 s sleep + engine boot + first frame; launch 2 started $(python3 -c "print(f'{$(cat "$T/launch-2.t") - $t_kill:.2f}')") s after the kill)"
  until [[ "$(frames "$T/rec-2")" -ge 900 ]]; do sleep 0.2; done   # 15 s of launch 2: attract, countdown, the next run starting
  kill "$booth" 2>/dev/null || true; sleep 0.5; kill -9 "$(cat "$DATA/game.pid")" 2>/dev/null || true; wait "$booth" 2>/dev/null || true
  grep -E 'booth-run (launch|exit)' "$DATA/log.txt" | tail -4 | sed 's/^/crash /'
  grep -E '^STORE' "$DATA/log.txt" | tail -2 | sed 's/^/crash /'
  echo "crash load: $(uptime | sed 's/.*load averages*: //') on $(sysctl -n hw.ncpu) cores"
}

case "$WHAT" in
  main) take_main ;; spam) take_spam ;; crash) take_crash ;;
  all) take_main; take_spam; take_crash ;;
  *) echo "usage: $0 <run-dir> [main|spam|crash|all]"; exit 2 ;;
esac
