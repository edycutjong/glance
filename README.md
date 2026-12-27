<div align="center">
  <img src="docs/assets/icon.svg" alt="GLANCE icon" width="144">
  <h1>GLANCE 👁️</h1>
  <p><em>Which corner of your screen do you notice least? A 60-second booth game: click when amber flashes at the edge, get a Field Map of every spot you noticed and missed, and chase today's leaderboard on a second monitor that needs no network.</em></p>
  <img src="docs/assets/readme-hero-animated.svg" alt="GLANCE: a 60-second booth game about noticing flares at the edge of the screen; the banner plays one flare, then shows the Field Map of the fixed demo bot run (seed 20261226)." width="100%">

  <br/>

  [![Download](https://img.shields.io/badge/🎮_Download-macOS_·_Windows_·_Linux-ffb020?style=for-the-badge)](https://github.com/edycutjong/glance/releases/latest)
  [![Booth page](https://img.shields.io/badge/👁️_Try_the_edge-in_your_browser-06b6d4?style=for-the-badge)](https://glance.edycu.dev/#try)
  [![Demo video](https://img.shields.io/badge/🎬_Demo-Video-ef4444?style=for-the-badge)](https://youtu.be/A0fsu1faHwk)
  [![dev.to article](https://img.shields.io/badge/dev.to-Article-0A0A0A?style=for-the-badge&logo=devdotto&logoColor=white)](https://dev.to/edycutjong/24-passing-tests-merged-unreviewed-six-minutes-later-the-ais-own-crash-tests-found-two-bugs-5a6)
  [![X post](https://img.shields.io/badge/X-Launch_post-000000?style=for-the-badge&logo=x&logoColor=white)](https://x.com/edycutjong/status/2137129887198745033)
  [![For judges](https://img.shields.io/badge/⏱️_For_judges-30_seconds-f59e0b?style=for-the-badge)](https://glance.edycu.dev/judge/)
  [![Architecture](https://img.shields.io/badge/🏗️_Architecture-as_built-8b5cf6?style=for-the-badge)](https://glance.edycu.dev/architecture.html)
  [![Devpost project](https://img.shields.io/badge/Devpost-Sky's_the_Limit_2026-003e54?style=for-the-badge&logo=devpost&logoColor=white)](https://devpost.com/software/glance-5gtwqd)

  <br/>

  ![Godot](https://img.shields.io/badge/Godot_4.8_.NET-478CBF?style=flat&logo=godotengine&logoColor=white)
  ![C#](https://img.shields.io/badge/C%23_/_.NET_10-512BD4?style=flat&logo=dotnet&logoColor=white)
  [![CI](https://github.com/edycutjong/glance/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/edycutjong/glance/actions/workflows/ci.yml)
  [![CodeQL](https://github.com/edycutjong/glance/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/edycutjong/glance/actions/workflows/codeql.yml)
  [![Release](https://img.shields.io/github/v/release/edycutjong/glance?sort=semver)](https://github.com/edycutjong/glance/releases/latest)
  [![Tests](https://img.shields.io/badge/tests-238_pass-brightgreen?style=flat)](bench/tests-p6.txt)
  [![Offline](https://img.shields.io/badge/offline-capable-informational?style=flat)](bench/offline-proof.txt)
  [![License](https://img.shields.io/badge/License-MIT-yellow)](LICENSE)

  [![Open in GitHub Codespaces](https://img.shields.io/badge/Codespaces-run_the_tests-24292f?style=for-the-badge&logo=github)](https://codespaces.new/edycutjong/glance?quickstart=1)

</div>

---

A booth mini game for Category 3 (Event Mini Game) about the half of play that is not under your crosshair: the edge of the screen and the minimap. Original IP, built in Godot 4 (C#, .NET 10).

## 📸 See it in Action
<p align="center">
  <img src="docs/broll.gif" width="880" alt="Twelve seconds of one real GLANCE session on both screens: amber flares at the edge of the play screen and an amber pulse for each catch; the second screen beside it marking the same run's catches on its map 10 seconds behind; then the Field Map, which names lower right as the least-noticed corner. A bot built to miss the lower right played it (seed 20261227).">
</p>

Twelve seconds of one real session at real speed, on both screens. **Played by a scripted bot built to miss the lower right, not a person** ([how it was recorded](#how-the-b-roll-was-made)).

## 💡 The Problem & Solution

### The Problem
Aim trainers measure what is under the crosshair. In a MOBA or a tactical shooter a player also has to catch what changes away from it, a ping on the minimap or movement at the edge of the screen, while the hand is busy aiming. A booth also has an operator who needs the game to run all day, reset between players, and keep a leaderboard without a network.

### The Solution
A 60-second awareness game. Keep your cursor in a drifting ring, click when amber flashes at the edge of the screen or inside the minimap box, and get a **Field Map** of what you noticed. Beside the play screen, a **second-screen leaderboard runs with no network at all**. It measures edge and minimap awareness on the booth's own screen; it does not claim to train it, and it is not a medical test.

- **One loop, start to finish:** attract screen → 3-2-1 → 60 s run → Field Map result → reset to attract. One input (the mouse), no tutorial.
- **The Field Map:** every spot you noticed (with the briefest flare you caught there, in ms) and every spot you missed, the four corner counts, your edge speed in ms, a reliability panel, and the corner you noticed least, named only when its count clears p < 0.01 against the rest. Most runs therefore end "even field" unless one corner really is weaker: bots with no weak corner still get one named in 5.57% of runs, and a bot built to miss the lower right gets it named in 72.6% (`bench/finding-calibration.md`).
- **Offline second-screen leaderboard:** its own native window on monitor 2 (`--second-screen N`, or the first other screen), set not to take keyboard focus from the game; with one monitor it shows on the play screen between runs once today has a saved run (**F2** hides or shows it; **Ctrl+Shift+2** on a Mac). Same process, same store object: no server, no network.
- **Built for booth conditions (process-kill tested):** each run's trace, log line and snapshot are written with fsync (file data only, not the folder entry) before the result screen is drawn, and a failed save is meant to say "not saved" on the result screen. Tested against process kills, not power cuts. A second launch on the same score folder cannot take the folder lock: it opens, says "leaderboard unavailable" and saves nothing; a watchdog (`scripts/booth-run.sh`, macOS/Linux only; for an export run it with `GLANCE_BIN=/path/to/GLANCE`) relaunches the game after a crash; today's board, daily archive and a CSV export are operator keys. How far each of these was checked: [Honest limits](#honest-limits-10).

> **Status: bot-tested, not yet human-tested.** Seeded bots have played about 1,200 sessions through the real Godot scene (1,000 headless, run again on the final code; 204 windowed over 4 hours) and 1,000 more on the logic core; no outside person has played it yet, and the frame-time criterion failed under load. The proofs name the files that hold their output; the gaps are in [Honest limits](#honest-limits-10) and [Engineering Rigor](#-engineering-rigor).

## 🏗️ Architecture & Tech Stack
<p align="center">
  <a href="https://glance.edycu.dev/architecture.html"><img src="docs/architecture.png" alt="GLANCE architecture as built: one Godot process, two windows, no network. Clicks enter GameView, the Session and Run core score them, LeaderboardStore saves with fsync, LeaderboardView on monitor 2 reads the same store. Numbers are in bench/." width="100%"></a>
</p>

- **The core decides, the shell draws.** Run rules, scoring and the corner finding live in `src/Glance.Core` (no engine, no network, time is passed in); the Godot shell reads the mouse (including the in-ring test), timestamps clicks, picks the seed, saves and draws. So a seeded bot can drive the real scene headless, and its score must equal the same bot run played on the core (`bench/loop-p1f.txt`: 10 of 10 match).
- **No server to reach.** The second screen is a second native window of the same process, reading the same store object. The offline proof was measured on bot sessions on one Mac, from the socket table and a network-denying macOS sandbox (`bench/offline-proof.txt`). An unplugged booth run is still to do: the Mac was online, wired, with Wi-Fi off.
- **Same inputs, same map.** Each finished run is saved with its inputs (seed, refresh rate, clicks, ring samples), and `Run.Replay` rebuilds the exact result from them; that is how the play screen's attract view redraws today's best human run, faintly, behind the title (before the day's first human run it shows an example map from the demo bot instead). All 50 sampled bot soak runs rebuilt exactly (`bench/soak-h1-summary.txt`, M10). The diagram's two maps are the demo bot run as played and as replayed from its serialized trace (`bench/replay-demo.txt`).
- **Part-built by JetBrains Junie:** see [JetBrains Tools](#-jetbrains-tools).

Click the diagram to open it as a page. That page, [`docs/architecture.html`](docs/architecture.html), is self-contained (fonts embedded) and makes no network request; every number in it is a file in `bench/`.

| Layer | Technology |
|---|---|
| Game shell | Godot 4.8 **.NET** edition (input, timing, drawing, sound) |
| Core logic | C# on .NET 10, engine-free (`src/Glance.Core`) |
| Tests | xUnit, including seeded property-style tests (`tests/Glance.Core.Tests`), 238 |
| Storage | local score folder, fsync'd trace + log line + snapshot per run; no database, no network |
| AI tooling | JetBrains Junie CLI on five bounded tasks; the rest by an AI coding agent (Claude Code), see the next section. No Rider or Air session is claimed |

## 🏆 JetBrains Tools
**Junie CLI** (JetBrains) ran non-interactively on five bounded tasks, J1-J4 and J6, and its work changed the product. Its crash-safety tests (J3) found two real defects in the leaderboard store, in code Junie itself had written in J1 and we had merged before review (three failing cases: event lines glued together after a torn tail, and a `1e9999` value in a saved run that made the store throw on open), fixed in `2c0c3d4`. Its read-only booth-reliability audit raised findings we verified, and five were fixed in `0e085a4`. It wrote `LiveMapQueue`, the queue that schedules each run's catches on monitor 2 ten seconds behind the play screen. The per-task log, with every correction we had to make, is [`docs/JUNIE-LOG.md`](docs/JUNIE-LOG.md); its code is in the git history. The story of the bug Junie wrote and then caught is in [`AI_SHOWCASE.md`](AI_SHOWCASE.md).

| Task | What Junie did | What we had to check or fix |
|---|---|---|
| J1 | offline leaderboard store + 24 tests | truncates a torn last line instead of skipping it (right, but not the written rule); merged before any human review |
| J2 | scorer boundary and property tests | found no rule-vs-code disagreement; its task did not cover the throttle, and a throttle bug was found elsewhere that hour |
| J3 | crash-safety tests for the store | 3 of its cases exposed real defects (glued event lines, `1e9999` throwing on open), fixed in `2c0c3d4`; one of its tests used an impossible score |
| J4 | monitor-2 live-map queue + 22 test methods | no correction needed so far; choices on open rules are logged |
| J6 | read-only booth-reliability audit | 5 findings verified and fixed (`0e085a4`), some not fixed (see the log) |

**Scale, stated plainly:** Junie wrote `LiveMapQueue` (163 of the 8,282 lines of C# in `src/`) and the first `LeaderboardStore` (since grown to 600 lines by us), so by size its share of the product code is small; its tests are in `tests/`. The rest of the code was written by an AI coding agent (Claude Code), which is not a JetBrains tool; commits carry the repository owner's name. `scripts/soak_summary.py` (J5) was not given to Junie. **Not claimed:** the event recommends Rider, and no Rider or Air session was run (`glance.sln` is a standard .NET solution, not tried in Rider).

## 📊 Engineering Rigor
Each line names the file that holds its output; the soak, loop, offline, crash, export and test files carry the commit they ran on. The code in `src/` last changed at `f61b572` (soak tools only: two JSON parse calls, so a clean `-warnaserror` build passes on the .NET 10.0.4xx SDK; `ef14b34` later reworded two comments, no code) and before that at `a79845a` (one result-screen string: an unranked run's rank line); a clean `-warnaserror` build and the 238 unit tests pass on `f61b572` (`bench/tests-p6.txt`). The full loop through the Godot scene and the UI self-test ran on `fc11832`, the `src/` before those two changes (`bench/tests-p4.txt`, `bench/loop-p4.txt`, `bench/ui-feedback.txt`); the offline, 12-kill crash, export and second-screen proofs and the headless H2 soak were re-run on `fc11832` too (the `-p4b` files). The other soak runs and the frame-time runs are older (see [Soak](#soak-copied-from-benchsoak-summarymd-which-has-every-amendment-the-full-run-history-and-the-raw-files)). Machine: Apple M1 Max, macOS, Godot 4.8 mono, .NET 10 SDK (`net10.0` target; the .NET runtime Godot loaded was not recorded), **with other jobs running on it** (see the soak file).

<details>
<summary>Which commit each proof ran on, and what changed in <code>src/</code> since</summary>

Each line names the file that holds the output; the proof files carry the commit they were produced at (`573de8e` for the offline and persistence runs, `5684f79` for the export, second-screen, loop and test outputs); `src/` is identical across those two commits (`git diff 573de8e 5684f79 -- src` is empty); `verify_export.sh` and `verify_second_screen.sh` were tightened afterwards. Later commits changed `src/Glance.Game` for the b-roll: the `--record` and `--linger` options, catch feedback (pulse and sound) for bot clicks, and the second screen's animations reading the game's clock instead of the wall clock (the same at a booth; it matters only in a fixed-fps recording). After those, `scripts/loop.sh 3` (3 sessions, session 1 = `bench/demo-run.json`, key self-test) and the 238 unit tests passed again (`bench/loop-p2c.txt`, `bench/tests-p2c.txt`); the other proofs below were not re-run. Then the booth polish changed `src/Glance.Game` again: the second screen's stage layout (live map, just-in map), the attract screen's header strip, the result's corner counts, the AGAIN button's place, and the `--selftest-ui` path with its frame clock; then button presses answering in ink, the board's new row and score landing only when the delayed map finishes, the LEAST NOTICED line, and no ghost map behind the table; then, in `src/Glance.Core`, the even-field sentence giving the range ("every corner caught 5 to 7 of 8 flares"), and in `src/Glance.Game` the board's "not live feedback" line and the room glyph's full-size ring. That sentence change also changed the `finding` text of `bench/demo-run.json`, regenerated with `dotnet run --project src/Glance.Soak -c Release -- --demo --demo-seed 20261226 --bot blind-lower-right --out bench/demo-run.json` (every number unchanged: seed 20261226, score 487). After that, `scripts/loop.sh 3` and the 238 tests passed again on `fc11832` (`bench/loop-p4.txt`, `bench/tests-p4.txt`; `src/` changed twice since, in `a79845a` and `f61b572`, see above), and so did the UI feedback self-test (`bench/ui-feedback.txt`); the offline, crash, export, soak and frame-time proofs were not re-run on it then; the offline, 12-kill crash, export and second-screen proofs and H2 were re-run on it later, on 24 Dec (the `-p4b` files); the 50 staged kills (H4) were not.

</details>

| What | Result | Where |
|---|---|---|
| Unit + property tests | **238** pass on `f61b572` after a clean `-warnaserror` build (and on `fc11832`) | `bench/tests-p6.txt`, `bench/tests-p4.txt`, `tests/` |
| Full loop through the real Godot scene | 10 sessions: attract → run → Field Map → reset, every scene result equals the core's own replay ("BOT MATCH": the bot's run through the Godot scene scores exactly what the engine-free core scores for the same seed), session 1 reproduces the demo run (seed 20261226, score 487) | `bench/loop-p1f.txt` (`scripts/loop.sh 10`), `bench/demo-run.json` |
| Operator keys through Godot's input pipeline | F1, F5, F6, F4 (CSV header + one row per run), F3 once keeps the day, then Ctrl+Shift+3 (the second press) archives it, F2 flips the board (single-screen) or is a no-op when the board is on monitor 2, Ctrl+Shift+Q quits with 0 | `bench/loop-p1f.txt` (headless: F2 no-op), `bench/second-screen-check.txt` (windowed single-screen: F2 flips the board). Chords 1, 3, 5 and Q are the ones exercised |
| Every control answers (real Godot scene) | `--selftest-ui` clicks through the game with mouse events injected into Godot's input pipeline (the pointer is placed in code, and real mouse events are ignored during the test): Start opens the countdown; a click with no flare is classed a false alarm and draws the red tick (60 red px); a click ~300 ms after a flare's onset is classed a hit and draws the amber pulse ring (674 px on the ring); NEW NAME and AGAIN change on hover (8,331 of 8,400 px; 20,171 of 21,280 px) and, on press, dim and ring in ink with no amber (9,589 px; 22,653 px changed against the hover frame); AGAIN starts the next countdown. A pixel script checks each saved frame | `bench/ui-feedback.txt` (`scripts/verify_ui_feedback.sh`) |
| `--second-screen` / `--single` | the board mode each flag really picks, on this Mac (2 screens) | `bench/second-screen-check.txt`; re-run on `fc11832`: all 5 cases PASS, `bench/second-screen-check-p4b.txt` |
| Offline | **On `fc11832` (the game's `src/` before the one-string change in `a79845a`): 150 `lsof` samples over a windowed two-window run of one seeded bot session, 0 with a non-loopback socket; the game also plays and saves 3 of 3 headless bot sessions inside an OS sandbox that denies all networking (OFFLINE PASS).** First run at `573de8e`: 146 samples, 0 non-loopback, sandbox 3 of 3. The Mac was online (wired network) during the sample: the proof is the socket table and the sandbox, not an unplugged run | `bench/offline-proof-p4b.txt`, `bench/offline-proof.txt` |
| Crash safety (process kill) | **On `fc11832`: 12 × `kill -9` at random moments: 429 runs reported saved, 0 missing, 0 half-written lines, store reopens clean; watchdog 3 launches after 2 kills.** First run at `573de8e`: 259 saved, 0 missing. Also 50/50 kills at 7 named write stages (H4, at `cfe2e64`, not re-run). **Process kills only, not a power-cut test.** | `bench/persistence-p4b.txt`, `bench/persistence-p1f.txt`, `bench/crash-injection.txt` |
| Release exports | **27 Dec 2026, on GitHub Actions: the Linux, Windows and macOS exports each played one full bot session on their own system, score 487, BOT MATCH** (virtual machines, headless; [`bench/export-check-ci.txt`](bench/export-check-ci.txt)). Before that, on the build Mac: macOS: the exported app (bundled .NET runtime) plays one bot session headless, and once windowed (score 487, LOOP PASS; the headless run is the BOT MATCH one), on a Mac that has the .NET SDK installed. Linux x86-64: one bot session, headless, inside an emulated Ubuntu 24.04 container. Windows: exported, file layout checked. **Re-exported and re-run on `fc11832`: the same three results (macOS headless + Linux emulated score 487, BOT MATCH, macOS windowed 487, LOOP PASS; Windows layout only).** | `bench/export-check.txt`, `bench/export-check-p4b.txt` |
| Attract-screen cost | `BestToday` (then read every attract frame; since `573de8e` the attract screen caches the day's best) went from 49.3 µs and 94 KB per call to 2.0 µs and 968 B at 1,000 entries | `bench/besttoday-p1f.txt` |

### How the b-roll was made
The GIF at the top is one real session of the bot built to miss the lower right (seed 20261227, score 499), cut to 12 seconds at real speed, on a board that already holds six earlier bot runs. No person played it. The game saved both windows on every frame at a fixed 60 fps (`--record`); [`scripts/record-broll.sh`](scripts/record-broll.sh) records, [`scripts/broll.sh`](scripts/broll.sh) cuts. Why this seed: this bot gets lower right named in 72.6% of its runs (`bench/finding-calibration.md`); the demo seed 20261226 was one of the runs that came out even (it is the map in the banner), and 20261227 is the next seed, the first after it whose run names a corner.

### Soak (copied from `bench/soak-summary.md`, which has every amendment, the full run history and the raw files)
- **H1** 1,000 simulated bot sessions on the logic core (real state machine + real store, simulated time).
- **H2** 1,000 simulated bot sessions on the real Godot scene, headless (nothing drawn): BOT MATCH 961/961 recorded runs (+39 aborted walk-aways).
- **H3** 4.01 hours, 204 sessions in real time, windowed, both windows, 1920×1080, vsync off capped at 120 fps, driven through the session API (not OS mouse events).
- **H4** 50 `kill -9` trials at named write stages: 50/50 recovered. Process-crash safety only.
- Never "1,000 players": the bots are a stress model, not a claim about human behaviour.

The soak runs were made at commit `cfe2e64` (H3 at `ba13e0f`), **before** the booth-reliability fixes and the score-folder lock (`0e085a4`, `573de8e`); H1, H3 and H4 (the 50 staged kills) were not re-run on the final code; **H2 was, on `fc11832`: 1,000 sessions, BOT MATCH 961/961 (+39 aborted walk-aways), M1 (amended)/M2/M3/M4/M9 PASS, 0 errors, reset p95 5.60 ms** (`bench/soak-h2-p4b-summary.txt`). The 12-kill test and the offline, export and second-screen proofs above first ran at `573de8e` / `5684f79` and were re-run on `fc11832` (the `-p4b` files): all PASS.

Verdicts: reset time, RSS, integrity, determinism, ranked integrity and error counts **pass** (H3 reset max 79.98 ms; 0 errors). Heap, object-count and CPU criteria **pass only as amended** after the first measured run, with the original **FAIL beside each** in the summary. **M6 frame work FAILED under load:** H3 p95 13.97 ms against a 12 ms limit (p99 16.10 ms passes; 9 frames over 100 ms; slowest 564.56 ms, cause not attributed), measured while the Mac ran other jobs (load average 5.6–19.8 on 10 cores); an idle-machine re-run is still to do. **M12** (monitor-2 lag) is verified at the queue level only, not from rendered frames. No Windows/Linux soak.

### Honest limits (10)
1. **Windows details:** display scaling, fullscreen, a two-monitor Windows setup, and the Windows score-folder location were not checked. Sound was only checked as computed levels (no speaker test). Display sleep: GLANCE asks the system to keep the display awake while it runs (Godot's keep-screen-on; macOS logs the request on this Mac: `bench/keep-awake.txt`), but that was not checked on Windows or Linux or tried over a booth day, and screensavers were not checked: turn display sleep and screensavers off on a booth machine.
2. **Keys were injected, not typed:** the operator-key check sends key events through Godot's input pipeline and checks game state (the F2 board flag, mute, reduced motion, the CSV file); a physical keyboard, what the screen actually shows after F2/F6, a CSV opened in a spreadsheet, and the OS close button were not checked.
3. **`--booth` fullscreen was never run:** every display proof used `--windowed` or no display.
4. **No outside playtest yet.** The outside playtests, the booth test with the Wi-Fi off, and a real second monitor at a real booth are still to be run by a human.
5. **On Windows and Linux only a bot has played it, headless.** CI plays each export on a GitHub virtual machine ([`bench/export-check-ci.txt`](bench/export-check-ci.txt)). No window, sound, mouse or second monitor was checked there, and no real booth PC was used.
6. **A downloaded copy is untested.** The macOS app ran on the Mac that built it and, headless, on a GitHub macOS machine; both have a .NET SDK installed. Nobody has opened a downloaded copy past Gatekeeper or SmartScreen yet.
7. **A long frame stall is smoothed, not measured.** The ring is sampled once per frame and the 60 Hz ticks that fell inside a stall are filled with the cursor position at the end of the stall (a 565 ms frame, the slowest in the soak, is about 34 of 3,600 ticks). Human input through a real mouse was never driven by the soak.
8. M6 under load and M12 from frames (above). The soak drives the game through its session API, so OS mouse input and display sleep are untested by it.
9. **Lower right shares its corner of the screen with the minimap box.** The minimap inset sits in the lower right of the play screen (its 4 spots belong to no corner and are not in the verdict), so lower right may not be a fair corner for a human eye, and every named-corner image here shows lower right because it comes from the bot built to miss it. The bots do not model that asymmetry: their even-field runs name each corner about equally often (335 · 339 · 325 · 338 named runs, LR · LL · UL · UR, `bench/finding-calibration.md`), and there are no human runs yet to test it.
10. **Three booth paths were checked by hand once or not at all:** the board window not taking keyboard focus (set in code, not checked by hand); the "not saved" result screen after a failed save (not exercised by an automated run); a second launch on the same score folder saying "leaderboard unavailable" (checked by hand once with two processes; no test and no recorded output).

## 🚀 Getting Started
**Booth kit:** the one-page setup guide for a two-screen booth (downloads, setup, operator keys, what it measures) is [glance.edycu.dev](https://glance.edycu.dev/), built from [`docs/index.html`](docs/index.html). No install needed for a taste: its [**Try the edge**](https://glance.edycu.dev/#try) button runs 4 flares in the browser (four flares, not the test; the game itself is a desktop build).

1. **Get it running:** build from source ([below](#prerequisites-and-build)); or download the macOS, Windows or Linux build from the [latest release](https://github.com/edycutjong/glance/releases/latest) (unsigned, see [Running an unsigned build](#running-an-unsigned-build)). On Windows and Linux only a bot has played it, headless, on a virtual machine: please tell us what you see.
2. **Start:** double-click `GLANCE.app` / `GLANCE.exe` (or `godot --path src/Glance.Game`). An export starts as the fullscreen booth kiosk (that fullscreen path has not been run on a real display, see [Honest limits](#honest-limits-10)); for a first look start it from a terminal with `-- --windowed` (the fullscreen path is the default for an export; Godot hands the game only the arguments after `--`). `godot --path src/Glance.Game` opens windowed. Both show the attract screen. Click once to start; the whole game is the mouse.
3. **One monitor:** after the day's first run the leaderboard shows on the same screen between runs by itself (**F2** hides or shows it; **Ctrl+Shift+2** on a Mac); with two monitors it opens on the second by itself (or add `-- --second-screen N`).
4. **Play:** keep the cursor inside the drifting ring, click when amber flashes at the edge or in the minimap box (a flash you miss lowers the score a little and shows on the Field Map; a click when nothing flashed costs 40 points each, 5 or more withhold the score). The first 6 s are a warm-up: four 450 ms flares, one per corner (scored flares start at 150 ms), meant to teach the rule without text (not yet tried on a person); clicks there are free. 60 seconds, then the Field Map.
5. **Quit:** Ctrl+Shift+Q (closing the play window should also quit; not tested).

### Prerequisites and build
**From a release** (macOS, Windows, Linux; unsigned, see [Running an unsigned build](#running-an-unsigned-build)).
**From source:** .NET SDK 10 (`global.json`) and Godot 4.8 **.NET** edition.

```bash
dotnet build glance.sln -warnaserror
dotnet test glance.sln                       # 238 tests
godot --path src/Glance.Game                 # windowed; the board opens on the other monitor if there is one, else between runs on this screen (F2)
scripts/booth-run.sh --second-screen 1       # booth: fullscreen play + fullscreen board on screen 1, auto-relaunch
```
Open `src/Glance.Game/project.godot` in the Godot .NET editor.

### Flags
Game flags go after `--`, because Godot hands the game only what follows it (`godot --path src/Glance.Game -- --single`, `GLANCE.app/Contents/MacOS/GLANCE -- --windowed`; `scripts/booth-run.sh` adds the `--` itself).
`--booth` fullscreen kiosk · `--windowed` · `--single` board on the play screen (F2 toggles) · `--second-screen N` board on screen N (a missing screen falls back to single-screen and says so) · `--data-dir DIR` where scores live.
Developer: `--bot <profile> --demo-seed N --sessions N` plays seeded bot sessions through the real scene; `--selftest-ui DIR` clicks through every control with injected mouse events and saves a frame per state (`scripts/verify_ui_feedback.sh`).

### Operator keys
Each is also on **Ctrl+Shift+1..6**, because a Mac keyboard sends the F-row to the system.
**F1** help + build id + last log lines · **F2** board on/off on the play screen · **F3** twice = archive today (nothing is deleted; it moves to `archive/`) · **F4** today's CSV to the Desktop · **F5** mute · **F6** reduced motion · **Ctrl+Shift+Q** quit (exit code 0: the watchdog stops).
Scores live in the Godot user folder (macOS `~/Library/Application Support/Godot/app_userdata/GLANCE/glance/`; Linux `~/.local/share/godot/app_userdata/GLANCE/glance/` and Windows `%APPDATA%\Godot\app_userdata\GLANCE\glance\` are Godot's standard locations, not checked on those systems) or in `--data-dir`.

### Running an unsigned build
The release binaries **have no developer certificate and are not notarised**; your OS will warn.
- **macOS:** unzip, then from a terminal `xattr -dr com.apple.quarantine GLANCE.app`; or try to open it once and use System Settings → Privacy & Security → *Open Anyway* (right-click → Open works on some macOS versions). Not tested on a downloaded copy.
- **Windows:** right-click the zip → **Extract All** first (started from inside the zip, Windows runs `GLANCE.exe` without its `.pck` and data folder: general Windows behaviour, not tried here). Microsoft Defender SmartScreen then shows "Windows protected your PC": click **More info → Run anyway**. Keep `GLANCE.exe`, `GLANCE.pck` and the `data_Glance.Game_windows_x86_64` folder together.
- **Linux:** `chmod +x GLANCE.x86_64`, keep the `.pck` and the `data_Glance.Game_linuxbsd_x86_64` folder beside it. The .NET runtime is bundled but needs **libicu** (installed on any normal desktop; a bare container needs `apt install libicu`, e.g. `libicu74` on Ubuntu 24.04), plus the usual X11/GL/ALSA libraries.

## 🧪 Testing & CI
```bash
dotnet build glance.sln -warnaserror
dotnet test glance.sln                       # 238 tests, output in bench/tests-p6.txt
scripts/loop.sh 3                            # full loop through the real Godot scene, output in bench/loop-p4.txt
scripts/verify_ui_feedback.sh /tmp/ui        # every control's hover/press/click feedback, output in bench/ui-feedback.txt (the pixel check needs Python 3 with Pillow)
```
**CI:** every push to `main` goes through six stages ([`ci.yml`](.github/workflows/ci.yml)):

| Stage | What must pass |
|---|---|
| 1 Quality | build with compiler, analyzer and style warnings as errors; 238 tests; ShellCheck |
| 2 Security | gitleaks over the full history; no known-vulnerable NuGet package |
| 3 Build | the macOS, Windows and Linux exports, from a checksum-verified Godot |
| 4 Play | a seeded bot plays a full session in each export on its own system, and three from source, with the exact expected score |
| 5 Performance | 1,000 simulated sessions (net heap, leaderboard integrity, exact replay); Lighthouse on the booth page |
| 6 Deploy | the booth page to GitHub Pages, then a check that it answers |

After all six pass, [`release.yml`](.github/workflows/release.yml) works out the semantic version from the commit subjects (`feat:` minor, `fix:` patch, `!` major) and publishes the builds that stage 4 played. **One limit fails there:** on GitHub's Linux machines resident memory grew 6.9 to 8.8 MB over 900 simulated sessions, a ratio of 1.11 to 1.14 against our limit of 1.10 (net heap passes; on the Mac the ratio was within the limit). CI shows it as a warning instead of hiding it.

**Hardening:** CodeQL on the C#, Python, JavaScript and workflow files (`codeql.yml`), `.github/dependabot.yml`, [SECURITY.md](SECURITY.md), [CONTRIBUTING.md](CONTRIBUTING.md), [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) and issue/PR templates. On a fresh clone (`bench/hardening-local.txt`): `dotnet build -warnaserror` 0 warnings / 0 errors, 238/238 tests, no vulnerable packages (`dotnet list package --vulnerable --include-transitive`), and `gitleaks detect --log-opts=--all` found no leaks in the full history (80 commits at that run; re-run over the full history on 27 Dec 2026: no leaks).

## 📁 Project Structure
| Path | What |
|---|---|
| `src/Glance.Core` | pure game logic (no engine, no clock, no files except the store, no network): seeded RNG, the 40-slot schedule, the staircase, the run, scoring, the evidence-gated corner finding, the session state machine, callsigns, the leaderboard store, the live-map queue |
| `src/Glance.Game` | the Godot .NET project: input, timing, drawing (play screen, Field Map, leaderboard), sound |
| `src/Glance.Soak` | headless harnesses: `--calibrate N`, `--demo`, the soak (H1, H4) and the playtest report |
| `tests/Glance.Core.Tests` | xUnit tests |
| `bench/` | measured outputs: the files named above, plus the raw soak data, frame-time, legibility, sound-level and calibration outputs |
| `scripts/` | `loop.sh`, `smoke.sh`, `booth-run.sh`, `export.sh`, `verify_export.sh`, `verify_offline.sh`, `verify_persistence.sh`, `verify_second_screen.sh`, `verify_ui_feedback.sh`, `playtest-build.sh`, soak scripts |

Exporting needs the Godot **4.8 .NET** export templates and `src/Glance.Game/Glance.Game.sln` (Godot's exporter packs no C# assemblies without it; `scripts/verify_export.sh` checks).

## 📄 License
MIT, see [LICENSE](LICENSE). Made for the Cloud9 x JetBrains hackathon. Fonts: Atkinson Hyperlegible, Big Shoulders Display and IBM Plex Mono (SIL OFL 1.1). All sound is generated in code.
