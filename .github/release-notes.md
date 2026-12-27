GLANCE is a 60-second booth game: keep the cursor in a drifting ring, click brief flares at the edge of the screen and in a minimap box, and read your Field Map: 28 spots, the briefest flare you caught at each, and your least-noticed corner only when the counts support it. A second monitor shows today's top 10 and paints the current run 10 seconds behind. No network, no account, no tutorial.

**Run it:** unzip and open `GLANCE.app` (macOS), `GLANCE.exe` (Windows, after Extract All) or `GLANCE.x86_64` (Linux). It starts fullscreen; for a window, start it from a terminal with `-- --windowed`. Quit with Ctrl+Shift+Q. The builds are unsigned, so your system will warn: [how to open them](https://github.com/edycutjong/glance#running-an-unsigned-build).

**What was tested, and what was not**
- These exact files were built by GitHub Actions, and each one then played a full seeded bot session on its own system (Linux, Windows, macOS) with the same score as the core. That was headless, on virtual machines: no display, sound, second monitor or person.
- Opening a downloaded copy past Gatekeeper or SmartScreen is untested, and so is fullscreen on a real display.
- Frame time failed our own limit under load (`bench/soak-summary.md`). No outside person has played it yet.

`SHA256SUMS.txt` lists the checksums.
