#!/usr/bin/env bash
# Booth kiosk launcher with a watchdog: the play window fullscreen, the leaderboard fullscreen on the second screen
# (or the F2 board on a single screen). If the game process dies for any reason other than the operator's quit
# (Ctrl+Shift+Q, exit code 0), it is relaunched after 1 s; scores survive because every run is fsynced before the
# Field Map appears. Everything is appended to the booth log next to the leaderboard files.
# Usage: scripts/booth-run.sh [--second-screen N] [--windowed] [--single] [--data-dir DIR]
#   GLANCE_BIN=/path/to/exported/GLANCE  runs an exported build instead of the engine + source tree.
#   GODOT_FLAGS="--headless --fixed-fps 60"  engine flags (used by scripts/verify_persistence.sh).
set -uo pipefail
cd "$(dirname "$0")/.."
case "$(uname -s)" in
  Darwin) USERDIR="$HOME/Library/Application Support/Godot/app_userdata/GLANCE" ;;
  *) USERDIR="${XDG_DATA_HOME:-$HOME/.local/share}/godot/app_userdata/GLANCE" ;;
esac
LOGDIR="$USERDIR/glance"
for ((i = 1; i <= $#; i++)); do [[ "${!i}" == "--data-dir" ]] && { j=$((i + 1)); LOGDIR="${!j}"; }; done
mkdir -p "$LOGDIR"
LOG="$LOGDIR/log.txt"
if [[ -n "${GLANCE_BIN:-}" ]]; then
  CMD=("$GLANCE_BIN")
else
  GODOT_BIN="$(scripts/godot-bin.sh)"
  if ! dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet >>"$LOG" 2>&1; then
    # a broken rebuild must not take the booth down: run the last good build if there is one
    if ls src/Glance.Game/.godot/mono/temp/bin/*/Glance.Game.dll >/dev/null 2>&1; then
      echo "booth-run: rebuild FAILED (see $LOG); running the last good build"
    else
      echo "booth-run: build failed and no earlier build exists, see $LOG"; exit 1
    fi
  fi
  # shellcheck disable=SC2206
  CMD=("$GODOT_BIN" ${GODOT_FLAGS:-} --path src/Glance.Game)
fi
echo "booth-run: log $LOG"
launches=0
while true; do
  launches=$((launches + 1))
  echo "$(date '+%Y-%m-%d %H:%M:%S') booth-run launch $launches: ${CMD[*]} -- --booth $*" >>"$LOG"
  "${CMD[@]}" -- --booth "$@" >>"$LOG" 2>&1 &
  pid=$!
  echo "$pid" >"$LOGDIR/game.pid"
  wait "$pid"
  code=$?
  echo "$(date '+%Y-%m-%d %H:%M:%S') booth-run exit $code (pid $pid)" >>"$LOG"
  if [[ $code -eq 0 ]]; then
    echo "booth-run: operator quit after $launches launch(es)"
    break
  fi
  echo "booth-run: game exited with $code, relaunching in 1 s"
  sleep 1
done
