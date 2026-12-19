# Booth acceptance checklist: each item and the real run that checks it

Status words: **RUN** = executed against the real Godot scene or the real exported app; **TEST** = automated test of the logic, not the scene; **DOC** = documented, nothing to run; **NOT BUILT**; **NOT VERIFIED**.

| # | Item | Status | Evidence |
|---|---|---|---|
| 1 | Attract → play → results → reset, 10 times in a row | RUN | `scripts/loop.sh 10`: `LOOP PASS sessions=10 mismatches=0 back_in_attract=true live_run=False`; also 1,000 sessions headless on the scene (soak H2) |
| 2 | Idle abort | TEST + RUN | `SessionTests` (10 s idle shows the pulse, 3 more aborts the run unrecorded; moving cancels; no abort after 45 s of play). On the scene: 39 walk-away aborts among 1,000 H2 sessions and 10 among 204 H3 sessions (`bench/soak-summary.md`) |
| 3 | Operator keys F1–F6 (+ Ctrl+Shift+1..6, Ctrl+Shift+Q) | RUN | `scripts/loop.sh`: `KEYS PASS F1_overlay=ok CtrlShift1_overlay_off=ok F6_reduced_motion=ok F5_mute=ok CtrlShift5_unmute=ok F4_csv=ok F3_once_keeps_day=ok F3_twice_archives=ok F2_second_screen_noop=ok`, then Ctrl+Shift+Q exits with 0 |
| 4 | CSV export opens with the right columns | RUN + TEST | F4 on the scene writes a file whose first line equals `Board.CsvHeader` (17 columns) and has one row per run; `BoardTests.Csv_lists_every_run_with_rank_blank_for_stamped_runs` checks every row has 17 fields. **Not opened in a spreadsheet application.** |
| 5 | Callsign reroll, once | TEST | `LeaderboardStoreTests` (reroll changes the name in the board, entries and CSV, survives a restart, retires the old name; unknown run / blank name rejected). The on-screen NEW NAME button is `GameView` code that is **not click-tested by an automated run**; it was seen in the captured result frame |
| 6 | Daily rollover (simulated clock) archives and starts fresh | TEST | `Crossing_midnight_resets_today_and_reopening_does_not_restore_yesterday`, `Archiving_the_current_day_clears_today_but_preserves_the_archive`. The scene's own midnight check is not exercised by a clock-jumping run |
| 7 | Hall of Fame recomputed from archives | NOT BUILT | cut by choice; archives are kept, nothing reads them |
| 8 | Leaderboard recovers from a truncated file | TEST + RUN | `LeaderboardCrashSafetyTests` (torn tail at 4 cut points, garbage lines, damaged snapshot, leftover temp files); 12 × `kill -9` with 0 saved runs missing (`bench/persistence-p1f.txt`); 50/50 kills at 7 write stages (`bench/crash-injection.txt`) |
| 9 | Reduced motion; muted play | RUN (state only) | F6 flips the flag and F5 mutes the audio bus (asserted in `KEYS PASS`). That reduced motion visibly simplifies the screens was **not checked by a frame comparison** |
| 10 | Single-screen F2 toggle | RUN | `scripts/verify_second_screen.sh`: windowed `--single` run, `KEYS PASS ... F2_toggles_board=ok` (`bench/second-screen-check.txt`) |
| 11 | `--second-screen N` | RUN | same script: N present → native second window on that screen; N absent (7 of 2 screens) → single-screen board and a log line saying so; no flag → the other screen |
| 12 | Window close / relaunch keeps scores | RUN | `kill -9` under the watchdog: relaunch max 1.50 s, scores intact (`bench/soak-relaunch.txt`, `bench/persistence-p1f.txt`). Closing the window with the OS close button is not separately tested: the booth runs fullscreen and quits with Ctrl+Shift+Q |
| 13 | The macOS release zip opens | RUN (this Mac only) | `scripts/verify_export.sh`: the exported app, with a reduced PATH and no DOTNET_ROOT, plays a bot session, score 487, BOT MATCH (`bench/export-check.txt`). Gatekeeper on a downloaded copy and a Mac without the .NET SDK: **NOT VERIFIED** |
| 14 | README documents Windows SmartScreen and the macOS quarantine step | DOC | README "Running an unsigned build" |
| 15 | Callsigns never repeat within a day | TEST | `A_day_deck_never_repeats_a_callsign_in_4096_draws`, `Callsigns_already_used_today_are_skipped_after_a_restart`, and the reroll test (a rerolled-away name stays retired) |
| 16 | Windows and Linux exports | Linux RUN (headless, emulated container); Windows NOT VERIFIED | exported; Windows file layout checked only (`bench/export-check.txt`) |
