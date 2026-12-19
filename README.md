# GLANCE

A 60-second booth game about noticing what happens at the edge of the screen. Keep your cursor in a drifting ring,
click when amber flashes in the periphery, and get a **Field Map** of which corner you noticed least. Beside the
play screen, a **second-screen leaderboard runs with no network at all**. Original IP, built in Godot 4 (C#, .NET 10).
Made for the Cloud9 x JetBrains hackathon, Category 3 (Event Mini Game).

> **Status: playable, measured, not yet playtested by outside players.** Everything below is checked by a script in
> this repository and the file that holds its output; what has *not* been checked is listed under
> [What is not verified](#what-is-not-verified).

## What you get
- **One loop, start to finish:** attract screen → 3-2-1 → 60 s run → Field Map result → reset to attract. One input (the mouse), no tutorial.
- **The Field Map:** where your catches and misses were, the corner you noticed least (only named when the counts back it up; otherwise an honest "even field"), your edge speed in ms, a reliability panel.
- **Offline second-screen leaderboard:** its own native window on monitor 2 (`--second-screen N`, or the first other screen), unfocusable so the mouse stays with the game; with one monitor, press **F2** to show it between runs. Same process, same files: no server, no network.
- **Booth-proof:** each run is fsynced (trace, then the log line, then the snapshot) before the result screen is drawn; if the disk refuses, the result screen says "not saved" instead. A second launch on the same score folder is refused (one process per folder); a watchdog relaunches the game after a crash; today's board, daily archive and a CSV export are operator keys.

## Play it
**From a release** (GitHub Releases: macOS, Windows, Linux; unsigned, see [Running an unsigned build](#running-an-unsigned-build)).
**From source:** .NET SDK 10 (`global.json`) and Godot 4.8 **.NET** edition.

```bash
dotnet build glance.sln -warnaserror
dotnet test glance.sln                       # 238 tests
godot --path src/Glance.Game                 # windowed, one screen, board between runs (F2)
scripts/booth-run.sh --second-screen 1       # booth: fullscreen play + fullscreen board on screen 1, auto-relaunch
```
Open `glance.sln` in JetBrains Rider (Godot support is built in) or `src/Glance.Game/project.godot` in the Godot .NET editor.

### Flags
`--booth` fullscreen kiosk · `--windowed` · `--single` board on the play screen (F2 toggles) · `--second-screen N` board on screen N (a missing screen falls back to single-screen and says so) · `--data-dir DIR` where scores live.
Developer: `--bot <profile> --demo-seed N --sessions N` plays seeded bot sessions through the real scene.

### Operator keys
Each is also on **Ctrl+Shift+1..6**, because a Mac keyboard sends the F-row to the system.
**F1** help + build id + last log lines · **F2** board on/off on the play screen · **F3** twice = archive today (nothing is deleted; it moves to `archive/`) · **F4** today's CSV to the Desktop · **F5** mute · **F6** reduced motion · **Ctrl+Shift+Q** quit (exit code 0: the watchdog stops).
Scores live in the Godot user folder (macOS `~/Library/Application Support/Godot/app_userdata/GLANCE/glance/`; Linux `~/.local/share/godot/app_userdata/GLANCE/glance/`; Windows `%APPDATA%\Godot\app_userdata\GLANCE\glance\`, Godot's standard location, not checked on Windows) or in `--data-dir`.

## Running an unsigned build
The release binaries are **not signed or notarised**; your OS will warn.
- **macOS:** unzip, then right-click `GLANCE.app` → Open (or System Settings → Privacy & Security → *Open Anyway*). From a terminal: `xattr -dr com.apple.quarantine GLANCE.app`.
- **Windows:** Microsoft Defender SmartScreen shows "Windows protected your PC": click **More info → Run anyway**. Keep `GLANCE.exe`, `GLANCE.pck` and the `data_Glance.Game_windows_x86_64` folder together.
- **Linux:** `chmod +x GLANCE.x86_64`, keep the `.pck` and the `data_Glance.Game_linuxbsd_x86_64` folder beside it. The .NET runtime is bundled but needs **libicu** (installed on any normal desktop; a bare container needs `apt install libicu74`), plus the usual X11/GL/ALSA libraries.

## Measured results
Each line names the file that holds the output. Machine: Apple M1 Max, macOS, Godot 4.8 mono, .NET 10, **with other jobs running on it** (see the soak file).

| What | Result | Where |
|---|---|---|
| Unit + property tests | **238** pass (`-warnaserror`) | `tests/` |
| Full loop through the real Godot scene | 10 sessions: attract → run → Field Map → reset, every scene result equals the core's own replay (BOT MATCH), session 1 reproduces the demo run (seed 20261226, score 487) | `scripts/loop.sh 10`, `bench/demo-run.json` |
| Operator keys through Godot's input pipeline | F1, F5, F6, F4 (CSV header + one row per run), F3 once keeps the day, F3 twice archives it, F2 flips the board (single-screen) or is a no-op when the board is on monitor 2, Ctrl+Shift+Q quits with 0 | `scripts/loop.sh`, `scripts/verify_second_screen.sh`, `bench/second-screen-check.txt` |
| `--second-screen` / `--single` | the board mode each flag really picks, on this Mac (2 screens) | `bench/second-screen-check.txt` |
| Offline | 149 `lsof` samples over a real two-window run: 0 with a non-loopback socket; the game also plays and saves 3 of 3 sessions inside an OS sandbox that denies all networking. The Mac was online (wired network) during the sample: the proof is the socket table and the sandbox, not an unplugged run | `bench/offline-proof.txt` |
| Crash safety (process kill) | 12 × `kill -9` at random moments: 397 runs reported saved, 0 missing, 0 half-written lines, store reopens clean; watchdog relaunch after 2 kills. Also 50/50 kills at 7 named write stages. **Process kills only, not a power-cut test.** | `bench/persistence-p1f.txt`, `bench/crash-injection.txt` |
| Release exports | macOS: the exported app (bundled .NET runtime) plays a full bot session, score 487, BOT MATCH. Linux x86-64: same, headless inside an emulated Ubuntu 24.04 container. Windows: **exported, file layout checked, never run** | `bench/export-check.txt` |
| Attract-screen cost | `BestToday` (read every attract frame) went from 49.3 µs and 94 KB per call to 2.0 µs and 968 B at 1,000 entries | `bench/besttoday-p1f.txt` |

### Soak (copied from `bench/soak-summary.md`, which has every amendment, the full run history and the raw files)
- **H1** 1,000 simulated bot sessions on the logic core (real state machine + real store, simulated time).
- **H2** 1,000 simulated bot sessions on the real Godot scene, headless (nothing drawn): BOT MATCH 961/961 recorded runs (+39 aborted walk-aways).
- **H3** 4.01 hours, 204 sessions in real time, windowed, both windows, 1920×1080, vsync off capped at 120 fps, driven through the session API (not OS mouse events).
- **H4** 50 `kill -9` trials at named write stages: 50/50 recovered. Process-crash safety only.
- Never "1,000 players": the bots are a stress model, not a claim about human behaviour.

Verdicts: reset time, RSS, integrity, determinism, ranked integrity and error counts **pass** (H3 reset max 79.98 ms; 0 errors). Heap, object-count and CPU criteria **pass only as amended** after the first measured run, with the original **FAIL beside each** in the summary. **M6 frame work FAILED under load:** H3 p95 13.97 ms against a 12 ms limit (p99 16.10 ms passes; 9 frames over 100 ms; slowest 564.56 ms, cause not attributed), measured while the Mac ran other jobs (load average 5.6–19.8 on 10 cores); an idle-machine re-run is still to do. **M12** (monitor-2 lag) is verified at the queue level only, not from rendered frames. No Windows/Linux soak.

## What is not verified
- **No outside playtest yet.** The five cold-player playtests, the booth test with the Wi-Fi off, and a real second monitor at a real booth are still to be run by a human.
- **Windows and Linux builds were never run on real hardware** (Linux ran headless in an emulated container; Windows not at all).
- **The macOS app was only run on the machine that built it**, which has the .NET SDK installed; a clean Mac and Gatekeeper on a downloaded copy are untested.
- **A long frame stall is smoothed, not measured.** The ring is sampled once per frame and the 60 Hz ticks that fell inside a stall are filled with the cursor position at the end of the stall (a 565 ms frame, the slowest in the soak, is about 34 of 3,600 ticks). Human input through a real mouse was never driven by the soak.
- M6 under load and M12 from frames (above). The soak drives the game through its session API, so OS mouse input and display sleep are untested by it.

## JetBrains tools: what each did
Junie CLI (JetBrains) was run non-interactively on five bounded tasks. Each task was logged with what Junie got wrong (that log ships with the submission), and each result is in the git history:
a leaderboard store (J1), scorer boundary/property tests (J2), crash-safety tests for the store (J3: found three real defects that were then fixed), the monitor-2 live-map queue (J4), and a read-only booth-reliability audit (J6: four of its findings were verified and fixed, e.g. replay events that were attached to the wrong run, so the replay-gap column was empty). Junie was wrong in places and needed corrections; those are recorded, not smoothed over. Rider and Air sessions are the human's and are evidenced separately: **this README claims none**. The code was otherwise written by Claude Code, which is not a JetBrains tool.

## Layout
| Path | What |
|---|---|
| `src/Glance.Core` | pure game logic (no engine, no clock, no files except the store, no network): seeded RNG, the 40-slot schedule, the staircase, the run, scoring, the evidence-gated corner finding, the session state machine, callsigns, the leaderboard store, the live-map queue |
| `src/Glance.Game` | the Godot .NET project: input, timing, drawing (play screen, Field Map, leaderboard), sound |
| `src/Glance.Soak` | headless harnesses: `--calibrate N`, `--demo`, the soak (H1, H4) and the playtest report |
| `tests/Glance.Core.Tests` | xUnit tests |
| `bench/` | measured outputs (each cited above) |
| `scripts/` | `loop.sh`, `smoke.sh`, `booth-run.sh`, `export.sh`, `verify_export.sh`, `verify_offline.sh`, `verify_persistence.sh`, `verify_second_screen.sh`, `playtest-build.sh`, soak scripts |

Exporting needs the Godot **4.8 .NET** export templates and `src/Glance.Game/Glance.Game.sln` (Godot's exporter packs no C# assemblies without it; `scripts/verify_export.sh` checks).

## Licence
MIT — see [LICENSE](LICENSE). Made for the Cloud9 x JetBrains hackathon. Fonts: Atkinson Hyperlegible, Big Shoulders Display and IBM Plex Mono (SIL OFL 1.1). All sound is generated in code.
