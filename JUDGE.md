# For judges: GLANCE in 30 seconds

**A 60-second booth game that maps what you notice at the edge of your screen, with a live leaderboard on a second monitor and no network.**

Category 3, Event Mini Game. The same page on the web: [glance.edycu.dev/judge](https://glance.edycu.dev/judge/).

## 30 seconds, nothing to install

1. Open **[Try the edge](https://glance.edycu.dev/#try)** and press the button.
2. Keep your eyes on the ring. Click when amber flashes at the edge. Four flares, then you see which ones you caught.
3. Scroll down for the Field Map and the second screen from a full run.

This is a taste in the browser. The real game is a desktop build. To watch it instead: the [demo video](https://youtu.be/A0fsu1faHwk) (2:49, captions on; every gameplay frame is a labelled bot run).

## 3 minutes, the real game

1. Download the [latest release](https://github.com/edycutjong/glance/releases/latest) for macOS, Windows or Linux and unzip it (on Windows, Extract All first). The builds are unsigned: [how to open them](README.md#running-an-unsigned-build).
2. Start it. It is set to open fullscreen (not yet run on a real display); for a window, start it from a terminal with `-- --windowed`.
3. Click once. Keep the cursor in the ring for 60 seconds and click when amber flashes at the edge or in the minimap box.
4. Read your Field Map. With a second monitor, the leaderboard opens there by itself. Quit with **Ctrl+Shift+Q**.

## What we measured

Every session below was played by a seeded bot, not a person.

| Claim | Result | Where |
|---|---|---|
| The released builds play on their own systems | Linux, Windows and macOS: one full session each, score 487, equal to the core's own | [`bench/export-check-ci.txt`](bench/export-check-ci.txt) |
| It needs no network | 0 of 150 samples with an outside connection; 3 of 3 sessions played with networking blocked | [`bench/offline-proof-p4b.txt`](bench/offline-proof-p4b.txt) |
| A crash does not lose saved runs | 12 kills at random moments: 429 runs saved, 0 missing | [`bench/persistence-p4b.txt`](bench/persistence-p4b.txt) |
| It resets for the next player | 0.51 ms at p95, slowest 79.98 ms, over 4.01 hours and 204 sessions (an earlier build) | [`bench/soak-h3-summary.txt`](bench/soak-h3-summary.txt) |
| It names a weak corner only when the counts support it | wrongly named in 5.57% of runs with no weak corner; correctly named in 72.6% for a bot built to miss it | [`bench/finding-calibration.md`](bench/finding-calibration.md) |

Check it yourself, with the .NET 10 SDK or in [Codespaces](https://codespaces.new/edycutjong/glance?quickstart=1):

```bash
git clone https://github.com/edycutjong/glance && cd glance
dotnet test glance.sln   # 238 tests
dotnet run --project src/Glance.Soak -c Release -- --sessions 1000   # 1,000 bot sessions
```

## Honest limits

- **No outside person has played it yet**, and it has not been run at a real booth.
- **Frame time failed our own limit under load:** 13.97 ms at p95 against 12 ms, on a Mac that was running other jobs.
- Fullscreen on a real display, and opening a downloaded copy past Gatekeeper or SmartScreen, are untested.
- It is a game, not a medical test. All ten limits: [README](README.md#honest-limits-10).

## JetBrains tools

Junie CLI did five bounded tasks. Its crash-safety tests found two real bugs in store code Junie itself had written. It also wrote the queue that drives the second screen, and its audit led to five fixes. Each task, and what we had to correct, is in [`docs/JUNIE-LOG.md`](docs/JUNIE-LOG.md). The rest of the code was written with Claude Code, which is not a JetBrains tool. No Rider or Air session is claimed.

Made with thanks for your time. Tell us which corner you notice least.
