#!/usr/bin/env bash
# Semantic version from commit subjects since the last v* tag: `feat!:` = major, `feat:` = minor, `fix:`/`perf:` = patch.
# Anything else (docs, ci, chore, test) releases nothing. With no tag yet the first release is v1.0.0.
# Prints three words: <last tag or none> <version to build> <major|minor|patch|first|none>. Needs the full history.
set -euo pipefail
last=$(git describe --tags --abbrev=0 --match 'v*' 2>/dev/null || true)
if [[ -z "$last" ]]; then echo "none v1.0.0 first"; exit 0; fi
subjects=$(git log --no-merges --format=%s "$last"..HEAD)
IFS=. read -r major minor patch <<< "${last#v}"
if   grep -qE '^[a-z]+(\([^)]*\))?!: ' <<< "$subjects"; then echo "$last v$((major + 1)).0.0 major"
elif grep -qE '^feat(\([^)]*\))?: ' <<< "$subjects"; then echo "$last v$major.$((minor + 1)).0 minor"
elif grep -qE '^(fix|perf)(\([^)]*\))?: ' <<< "$subjects"; then echo "$last v$major.$minor.$((patch + 1)) patch"
else echo "$last $last none"; fi
