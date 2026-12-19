#!/usr/bin/env bash
# Prints the REAL Godot .NET binary (sourced by the other scripts). A symlink such as ~/homebrew/bin/godot makes
# Godot .NET look for GodotSharp/ next to the link and crash, so the link is resolved. GODOT=/path overrides.
if [[ -n "${GODOT:-}" ]]; then echo "$GODOT"
elif command -v godot >/dev/null 2>&1; then python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' "$(command -v godot)"
else echo /Applications/Godot_mono.app/Contents/MacOS/Godot; fi
