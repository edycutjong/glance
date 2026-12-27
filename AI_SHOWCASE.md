# AI showcase: Junie wrote the bug, then Junie wrote the test that caught it

This is GLANCE's write-up for **Best AI-Powered Workflow Story**. It covers what JetBrains Junie did, where it was wrong, and what we changed because of it. If our records do not show something, it is not here.

GLANCE is a 60-second booth game about noticing things at the edge of your screen ([website](https://glance.edycu.dev/), [video](https://youtu.be/A0fsu1faHwk), [the article version of this story](https://dev.to/edycutjong/24-passing-tests-merged-unreviewed-six-minutes-later-the-ais-own-crash-tests-found-two-bugs-5a6)). A booth game has one job above all others: when somebody finishes a run, their score must be there afterwards. So the story is about the save files.

## The story in one minute

All times are commit times on 19 December 2026 (WIB).

| Time | What happened | Commit |
|---|---|---|
| 18:51 | Junie writes the offline leaderboard store, with 24 tests. Build clean, everything passes. | [`931d125`](https://github.com/edycutjong/glance/commit/931d125) |
| 19:47 | We merge it before anyone has reviewed it, because the next piece of work needs it. | [`b40ee8f`](https://github.com/edycutjong/glance/commit/b40ee8f) |
| 19:53 | A separate Junie task lands: crash-safety tests for this store, written from our rule and a list of ways it could break. 31 cases, 28 pass. **3 expose real bugs in code Junie itself wrote.** They are committed switched off, with the reason on each. | [`92d26a4`](https://github.com/edycutjong/glance/commit/92d26a4) |
| 19:54 | The fix for both bugs is committed, and the three tests are switched on. | [`2c0c3d4`](https://github.com/edycutjong/glance/commit/2c0c3d4) |

The first 24 tests were good tests. They even checked a half-written last line in the score log. They did not check one in the second file, the event log.

### Bug 1: a crash could damage the next event

The store keeps two logs: one for scores, one for later events such as a changed name. Both save one JSON object per line. Junie had handled a half-written line in the score log, but not in the event log. If the game is killed halfway through a line, the file ends without a newline. Junie's code then added the next event to the end of that broken line, so the two were glued together and the new event was lost too. No score was at risk from this one.

```diff
-using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
+using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
+var needsNewline = false;
+if (stream.Length > 0)
+{
+    stream.Seek(-1, SeekOrigin.End);
+    needsNewline = stream.ReadByte() != '\n';
+}
+stream.Seek(0, SeekOrigin.End);
+if (needsNewline) { stream.WriteByte((byte)'\n'); }
```

### Bug 2: one impossible number could stop the leaderboard from opening

A corrupt line can still be valid JSON. Junie's test put `1e9999` in a saved run. C# reads that as infinity, and the store then threw an error when it opened. At a booth, that is one bad line taking down the whole day's board. The fix rejects infinity and out-of-range values, such as a score above 1000 or a negative count, and counts the line as damaged.

### What we asked it to do with a failure

The prompt told Junie not to change the store. If a test showed the code breaking our written rule, it had to keep the test, mark it skipped, and say why in one line. It did:

```csharp
[Fact(Skip = "J3 finding: AppendEvent glues a new event to an unterminated event tail.")]
```

That made the bugs easy to find and fix. It was not perfect: another of its tests used a score of 9999, which no run can produce (the maximum is 1000). Once out-of-range scores were rejected, that test failed, and we corrected it.

## All five Junie tasks

Junie CLI 26.11.4, run from the command line, one bounded task at a time. J5 was planned but never given to Junie, so it is not counted.

| Task | What Junie did | What we had to check or correct |
|---|---|---|
| **J1** | The offline leaderboard store and 24 tests | The two bugs above. It also cut a half-written last line instead of skipping it. That differs from our written rule, but it was the better choice. |
| **J2** | Boundary and property tests for the scoring rule, including all 6,561 corner count tables | It found no mismatch between rule and code. A separate bug in the input throttle was found the same hour, outside its task. |
| **J3** | 31 crash-safety cases for the store | It found the two bugs. One test used an impossible score. It did not simulate a power cut or a full disk. |
| **J4** | `LiveMapQueue`, which schedules when each run's map appears on the second monitor, 10 seconds late, with 22 test methods | No correction needed so far. It listed the choices it made where our rule was unclear. We merged this one before review too. |
| **J6** | A read-only audit of the game for booth problems | We checked each finding, fixed five ([`0e085a4`](https://github.com/edycutjong/glance/commit/0e085a4)) and left some open. |

The audit was the best value for the least code: Junie changed no files. It noticed that the start screen sorted the whole leaderboard on every frame. With 1,000 saved runs, that lookup went from 49.3 µs to 2.0 µs ([`bench/besttoday-p1f.txt`](bench/besttoday-p1f.txt)). It also found that a failed event write could stop a finished run from being saved.

The full log, with every correction, is in [`docs/JUNIE-LOG.md`](docs/JUNIE-LOG.md).

## What changed in the product

The three tests are switched on, so both bugs stay fixed. They run on every push to `main` and every pull request, as part of the 238 tests in our pipeline.

Separately, we killed the game at random moments, 12 times. It had reported 429 runs as saved, and all 429 were still there ([`bench/persistence-p4b.txt`](bench/persistence-p4b.txt)). None of those kills left a half-written line, so this shows that saving holds up. It does not prove these two fixes; the three tests do that. These are process kills with bots playing, not power cuts and not real players.

## What we would do again, and what we would not

- **Do again: give building and crash-testing separate tasks.** The first prompt asked for the store and its tests. The second gave the rule and a list of cases, and said to test the rule, not whatever the code happens to do. The second one found the bugs.
- **Do again: small tasks with a clear finish line.** Four of the five tasks ended in tests that either passed or failed. For the audit, we checked each finding against the code ourselves.
- **Do again: keep failures visible.** A skipped test with a reason is more useful than a green tick.
- **Not again: merging before review.** We were in a hurry, and we were lucky that the second task finished six minutes later.

## Who did what

- **Junie (JetBrains)** did the five tasks above. By size its share is small: `LiveMapQueue` is 163 of the 8,282 lines of C# in `src/`, plus the first version of the store and its tests.
- **Claude Code (Anthropic)** wrote most of the code, including the game itself. It also wrote Junie's prompts, checked Junie's results and made the fixes. It is not a JetBrains tool.
- **Rider and JetBrains Air:** no session was run. We claim no use of any JetBrains IDE.
- **"We"** in this file means the person who owns the project together with those Claude Code sessions. Commits carry the owner's name.
- **No outside person has played GLANCE yet.** Every result here comes from tests and bots.
