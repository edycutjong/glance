#!/usr/bin/env bash
# Offline proof (architecture.md "no network endpoints"): runs real sessions with both windows open and samples
# `lsof -nP -i -a -p <pid>` every 0.5 s for the whole run. PASS = zero non-loopback internet sockets in every sample.
# Second proof (macOS): the same game, headless, inside a sandbox that denies ALL networking (sandbox-exec deny
# network*): it must still play full sessions and save every run. Sampling can miss a short connection; this cannot.
# Usage: scripts/verify_offline.sh [sessions] [--human]
#   default: a seeded bot plays in real time (1 session ~ 70 s); --human: you play, sampling runs until you quit.
set -euo pipefail
cd "$(dirname "$0")/.."
SESSIONS="${1:-1}"
GODOT_BIN="$(scripts/godot-bin.sh)"
dotnet build src/Glance.Game/Glance.Game.csproj -warnaserror -nologo -v quiet
DATA="$(mktemp -d)"; LOG="$(mktemp)"; SAMPLES="$(mktemp)"
if [[ "${2:-}" == "--human" ]]; then
  "$GODOT_BIN" --path src/Glance.Game -- --data-dir "$DATA" >"$LOG" 2>&1 &
else
  "$GODOT_BIN" --path src/Glance.Game -- --bot blind-lower-right --demo-seed 20261226 --sessions "$SESSIONS" --data-dir "$DATA" >"$LOG" 2>&1 &
fi
PID=$!
n=0; seen=0; bad=0
while kill -0 "$PID" 2>/dev/null; do
  out="$(lsof -nP -i -a -p "$PID" 2>/dev/null | tail -n +2 || true)"
  n=$((n + 1))
  if [[ -n "$out" ]]; then
    seen=$((seen + 1))
    echo "$out" >>"$SAMPLES"
    if echo "$out" | grep -vqE '(127\.0\.0\.1|\[::1\]|localhost)'; then bad=$((bad + 1)); fi
  fi
  sleep 0.5
done
wait "$PID" || true
saved=$(grep -c '^SAVED ' "$LOG" || true)
board=$(grep -m1 '^BOARD ' "$LOG" || echo "BOARD ?")
echo "offline: $n lsof samples over the run(s), $seen with any internet socket, $bad with a non-loopback socket"
echo "offline: $board"
echo "offline: runs saved $saved; $(grep -c . "$DATA"/day-*.jsonl 2>/dev/null || echo 0) lines in the day file"
if [[ -s "$SAMPLES" ]]; then echo "offline: sockets seen:"; sort -u "$SAMPLES" | head -20; fi
[[ $n -gt 10 && $bad -eq 0 && $saved -ge 1 ]] || { echo "OFFLINE FAIL"; tail -20 "$LOG"; exit 1; }
if command -v sandbox-exec >/dev/null 2>&1; then
  NO_NET='(version 1)(allow default)(deny network*)'
  if sandbox-exec -p "$NO_NET" curl -s --max-time 4 -o /dev/null https://example.com; then echo "OFFLINE FAIL (sandbox did not block a network call)"; exit 1; fi
  SLOG="$(mktemp)"; SDATA="$(mktemp -d)"
  sandbox-exec -p "$NO_NET" "$GODOT_BIN" --headless --path src/Glance.Game --fixed-fps 60 -- --bot blind-lower-right --demo-seed 20261226 --sessions 3 --data-dir "$SDATA" >"$SLOG" 2>&1 || { echo "OFFLINE FAIL (game failed with networking denied)"; tail -20 "$SLOG"; exit 1; }
  ssaved=$(grep -c '^SAVED ' "$SLOG" || true)
  grep -q '^LOOP PASS' "$SLOG" && [[ $ssaved -eq 3 ]] || { echo "OFFLINE FAIL (networking denied: $ssaved of 3 saved)"; exit 1; }
  echo "offline: networking denied by the OS sandbox (a sandboxed curl cannot even resolve a host): 3 of 3 sessions played and saved, LOOP PASS"
else
  echo "offline: sandbox-exec not available on this OS; sampling proof only"
fi
echo "OFFLINE PASS"
