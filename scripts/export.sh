#!/usr/bin/env bash
# Release exports (unsigned) from src/Glance.Game/export_presets.cfg into dist/. Needs the Godot .NET export templates
# for the installed engine version (Godot > Editor > Manage Export Templates); without them it stops and says so.
# Then it lists what the macOS export carries (is the .NET runtime inside the app?) so nobody has to assume it.
# NOTE: Godot's .NET exporter needs src/Glance.Game/Glance.Game.sln next to project.godot (it lists Glance.Game + Glance.Core);
# without it the export 'completes with warnings' but the C# assemblies are NOT packed. Check with scripts/verify_export.sh.
# Usage: scripts/export.sh [macOS|Windows|Linux ...]     (default: macOS)
set -euo pipefail
cd "$(dirname "$0")/.."
GODOT_BIN="$(scripts/godot-bin.sh)"
VERSION="$("$GODOT_BIN" --version | head -1 | sed -E 's/^([0-9]+\.[0-9]+(\.[0-9]+)?)\.([a-z]+)\.mono.*/\1.\3.mono/')"
case "$(uname -s)" in
  Darwin) TPL="$HOME/Library/Application Support/Godot/export_templates/$VERSION" ;;
  *) TPL="${XDG_DATA_HOME:-$HOME/.local/share}/godot/export_templates/$VERSION" ;;
esac
if [[ ! -d "$TPL" ]]; then
  echo "export: no export templates for $VERSION at '$TPL'."
  echo "export: install them once (Godot_mono.app > Editor > Manage Export Templates > Download and Install), then rerun."
  exit 3
fi
dotnet build glance.sln -warnaserror -nologo -v quiet
"$GODOT_BIN" --headless --path src/Glance.Game --import >/dev/null 2>&1 || true
PRESETS=("$@"); [[ ${#PRESETS[@]} -eq 0 ]] && PRESETS=(macOS)
for p in "${PRESETS[@]}"; do
  out=$(grep -A12 "^name=\"$p\"" src/Glance.Game/export_presets.cfg | grep -m1 '^export_path=' | sed -E 's/export_path="\.\.\/\.\.\/(.*)"/\1/')
  mkdir -p "$(dirname "$out")"
  echo "export: $p -> $out"
  "$GODOT_BIN" --headless --path src/Glance.Game --export-release "$p" "$PWD/$out"
  ls -la "$out"
done
if [[ -f dist/macos/GLANCE.zip ]]; then
  echo "export: what the macOS app carries (.NET runtime / assemblies):"
  unzip -l dist/macos/GLANCE.zip | grep -iE 'hostfxr|libcoreclr|System\.Private\.CoreLib|Glance\.(Game|Core)\.dll|GodotSharp\.dll' | awk '{print $4}' | head -20
fi
