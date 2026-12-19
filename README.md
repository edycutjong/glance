# GLANCE

A 60-second booth game that trains peripheral awareness — noticing what happens at the edge of the screen —
with a local live leaderboard on a second screen that needs no network. Original IP, built in Godot 4 with C#.

> **Status: in development.** This repository currently holds the project skeleton: the core library,
> the Godot project boot, tests and CI. The game loop, the leaderboard and the soak results are not built yet;
> nothing below claims them.

## Layout
| Path | What |
|---|---|
| `src/Glance.Core` | pure game logic (no engine, no clock, no files, no network): seeded RNG today, scoring and session state next |
| `src/Glance.Game` | the Godot .NET project (scenes, input, windows) |
| `src/Glance.Soak` | headless logic soak console (entry point only for now) |
| `tests/Glance.Core.Tests` | xUnit tests for the core |
| `scripts/smoke.sh` | headless boot harness: build, import, run fixed-step frames, assert `SMOKE PASS` |

## Build from source
Requirements: .NET SDK 10 (`global.json`), Godot 4.8 **.NET** edition.

```bash
dotnet build glance.sln -warnaserror
dotnet test glance.sln
scripts/smoke.sh 3600          # set GODOT=/path/to/Godot if godot is not on PATH
```

Open `glance.sln` in JetBrains Rider (Godot support is built in) or `src/Glance.Game/project.godot` in the Godot .NET editor.

## Licence
MIT — see [LICENSE](LICENSE). Made for the Cloud9 x JetBrains hackathon.
