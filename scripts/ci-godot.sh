#!/usr/bin/env bash
# CI only (Linux x86-64): fetch the official Godot .NET editor, and with --templates its export templates.
# Every download is checked against the release's own SHA512-SUMS.txt. Writes GODOT=<binary> to $GITHUB_ENV.
# Usage: GODOT_VERSION=4.8-stable scripts/ci-godot.sh [--templates]
set -euo pipefail
base="https://github.com/godotengine/godot/releases/download/${GODOT_VERSION}"
dir="${RUNNER_TEMP:?}/godot"; mkdir -p "$dir"; cd "$dir"
get() { curl -fsSL --retry 3 -o "$1" "$base/$1" && grep " $1\$" SHA512-SUMS.txt | sha512sum -c -; }
curl -fsSL --retry 3 -o SHA512-SUMS.txt "$base/SHA512-SUMS.txt"
editor="Godot_v${GODOT_VERSION}_mono_linux_x86_64.zip"
get "$editor"; unzip -q "$editor"; rm "$editor"
bin="$(find "$PWD" -type f -name 'Godot_v*_mono_linux*.x86_64' | head -1)"; chmod +x "$bin"
echo "GODOT=$bin" >> "$GITHUB_ENV"
if [[ "${1:-}" == "--templates" ]]; then
  tpz="Godot_v${GODOT_VERSION}_mono_export_templates.tpz"
  get "$tpz"
  dest="$HOME/.local/share/godot/export_templates/${GODOT_VERSION/-/.}.mono"
  mkdir -p "$dest"; unzip -qj "$tpz" -d "$dest"; rm "$tpz"
fi
