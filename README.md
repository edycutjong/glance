# GLANCE

A 60-second booth game about noticing what happens at the edge of the screen: keep your cursor in a drifting
ring, click when amber flashes in the periphery, and get a Field Map of which corner you noticed least.
A second-screen local leaderboard is planned. Original IP, built in Godot 4 with C#.

> **Status: in development.** Built so far: the core (seeded stimulus schedule, shared staircase, scoring,
> the evidence-gated corner finding, the session loop) and a playable single-screen game: attract, 3-2-1, the
> 60-second run, the Field Map result screen, reset. Not built yet: the second-screen leaderboard, the booth
> kit, audio, the 1,000-session soak and the release binaries; nothing below claims them.

## Layout
| Path | What |
|---|---|
| `src/Glance.Core` | pure game logic (no engine, no clock, no files, no network): seeded RNG, the 40-slot schedule, the staircase, the run, scoring, the finding, the session state machine, callsigns, the bot model |
| `src/Glance.Game` | the Godot .NET project: input, timing, drawing (play screen and the Field Map) |
| `src/Glance.Soak` | headless console: `--calibrate N` (bot acceptance bars), `--demo` (the fixed demo bot run) |
| `tests/Glance.Core.Tests` | xUnit tests for the core (128 on main; 12 of them written by JetBrains Junie, see the commit trailers) |
| `bench/` | measured outputs: `finding-calibration.md` (bot calibration of the corner rule), `demo-run.json` |
| `scripts/smoke.sh` | headless boot harness: build, import, run fixed-step frames, assert `SMOKE PASS` |
| `scripts/loop.sh` | headless loop proof: a seeded bot plays full sessions through the real scene and every result must equal the core's |

## Build from source
Requirements: .NET SDK 10 (`global.json`), Godot 4.8 **.NET** edition.

```bash
dotnet build glance.sln -warnaserror
dotnet test glance.sln
scripts/smoke.sh 3600          # set GODOT=/path/to/Godot if godot is not on PATH
scripts/loop.sh 3              # bot plays 3 sessions headless: attract -> run -> Field Map -> reset
dotnet run --project src/Glance.Soak -c Release -- --calibrate 3000   # rewrites the numbers in bench/finding-calibration.md
```

Play it: `godot --path src/Glance.Game` (mouse only; keep the cursor in the ring, click when amber flashes).

Open `glance.sln` in JetBrains Rider (Godot support is built in) or `src/Glance.Game/project.godot` in the Godot .NET editor.

## Licence
MIT — see [LICENSE](LICENSE). Made for the Cloud9 x JetBrains hackathon.
