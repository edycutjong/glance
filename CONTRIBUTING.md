# Contributing

Thanks for looking. GLANCE is a hackathon entry (Cloud9 x JetBrains), so changes are reviewed in small steps.

## Setup
- Godot **4.8 .NET** (mono) and the .NET SDK pinned in `global.json`.
- `dotnet build glance.sln -warnaserror` and `dotnet test glance.sln` must pass.
- `scripts/loop.sh 3` runs the bot through the real Godot scene; run it when you touch gameplay, timing or scoring.

## Rules
- Game logic belongs in `src/Glance.Core` (no engine, clock or network; file I/O only in `LeaderboardStore`). Add an xUnit test with it.
- Every number in docs or the README must match a file in `bench/`. Do not add unmeasured claims.
- Never commit data files, extracts, caches, `.env` files or keys (`.gitignore` blocks the common ones). The licensed GRID data must never enter this repository.
- Commit subjects set the version: `feat:` minor, `fix:` or `perf:` patch, `feat!:` major; `docs:`, `ci:`, `test:` and `chore:` release nothing.
- Small commits with real messages. No `git add -A` of generated output.

## Pull requests
Fill in the PR template. CI builds with warnings as errors, runs the tests and the headless loop.
