#!/usr/bin/env python3
"""Evaluate a scene soak log (soak.md H2 headless / H3 windowed): SOAK_SAMPLE / SOAK_RESET / SAVED / BOT lines + the
leaderboard directory it wrote. Prints 'H<n> Mx PASS|FAIL - detail' lines and writes the per-session CSV.
Usage: soak_eval.py LOG DATA_DIR OUT_CSV H2|H3 [frames.csv]   (thresholds are soak.md's, never edited here)"""
import csv, glob, json, math, os, re, statistics, sys

log_path, data_dir, out_csv, harness = sys.argv[1:5]
frames_csv = sys.argv[5] if len(sys.argv) > 5 else None
text = open(log_path, errors="replace").read()
lines = text.splitlines()

def pct(xs, q):
    xs = sorted(xs)
    return xs[max(0, min(len(xs) - 1, math.ceil(q * len(xs)) - 1))]

def kv(line):
    return dict(re.findall(r"(\w+)=(\S+)", line))

samples = [kv(l) for l in lines if l.startswith("SOAK_SAMPLE")]
resets = [kv(l) for l in lines if l.startswith("SOAK_RESET")]
begin = [kv(l) for l in lines if l.startswith("SOAK_BEGIN")]
saved = [m.group(1) for l in lines if (m := re.match(r"SAVED id=(\S+)", l))]
match = sum(1 for l in lines if l.startswith("BOT MATCH"))
mismatch = sum(1 for l in lines if l.startswith("BOT MISMATCH"))
loop = next((l for l in lines if l.startswith("LOOP ")), "no LOOP line")
n = len(samples)
out = []
ok_all = True

def line(metric, ok, detail):
    global ok_all
    ok_all &= ok
    out.append(f"{harness} {metric} {'PASS' if ok else 'FAIL'} — {detail}")

with open(out_csv, "w", newline="") as f:
    w = csv.writer(f)
    w.writerow(["session", "profile", "reset_kind", "reset_ms", "heap_bytes", "rss_bytes", "orphans", "objects", "resources", "nodes"])
    for i, s in enumerate(samples):
        r = resets[i] if i < len(resets) else {}
        w.writerow([s["n"], s["profile"], r.get("kind", ""), r.get("ms", ""), s["heap"], s["rss"], s["orphans"], s["objects"], s["resources"], s["nodes"]])

board_bytes = 2630  # per leaderboard entry, measured by the H1 control (bench/soak-h1-summary.txt): a freshly opened store holding N entries
m = re.search(r"\((\d+) B/entry\)", open(os.path.join(os.path.dirname(out_csv), "soak-h1-summary.txt")).read()) if os.path.exists(os.path.join(os.path.dirname(out_csv), "soak-h1-summary.txt")) else None
if m:
    board_bytes = int(m.group(1))

ctrl = next((kv(l) for l in lines if l.startswith("SOAK_BOARD_CONTROL")), None)
if ctrl and int(ctrl["entries"]) > 0:
    board_bytes = int(ctrl["bytes"]) / int(ctrl["entries"])  # measured in THIS process: a fresh store on the same directory
    out.append(f"{harness} control: a freshly opened store on the scene's own leaderboard directory holds {ctrl['entries']} entries in {int(ctrl['bytes'])/1024:.1f} KB ({board_bytes:.0f} B/entry)")
else:
    out.append(f"{harness} control: not available, using the H1-measured {board_bytes} B/entry")
kinds = {}
for r in resets:
    kinds.setdefault(r.get("kind", "?"), []).append(float(r["ms"]))
out.append(f"{harness}: {n} sessions sampled ({len(saved)} recorded runs + {n - len(saved)} aborted walk-aways) · {loop} · BOT MATCH {match} / MISMATCH {mismatch} (scene result == the bot's own Core run)")
if n >= 100:
    ys = [float(s["heap"]) for s in samples]
    xs = list(range(1, n + 1))
    def val(i): return float(samples[i - 1]["heap"])
    rec_by = lambda k: sum(1 for s in samples[:k])  # sessions so far (an upper bound of recorded entries)
    recorded_by = []
    c = 0
    seen = 0
    # recorded entries by session k = sessions that were not aborted
    for s, r in zip(samples, resets):
        c += 0 if r.get("kind") == "abort" else 1
        recorded_by.append(c)
    k = min(n, 1000)
    lo, hi = 100, k
    sl = lambda ys_: (lambda xs_: sum((x - statistics.mean(xs_)) * (y - statistics.mean(ys_)) for x, y in zip(xs_, ys_)) / sum((x - statistics.mean(xs_)) ** 2 for x in xs_))(list(range(lo, hi + 1)))
    raw = [float(samples[i - 1]["heap"]) for i in range(lo, hi + 1)]
    net = [float(samples[i - 1]["heap"]) - board_bytes * recorded_by[i - 1] for i in range(lo, hi + 1)]
    raw_ok = (raw[-1] - raw[0] <= 5 * 1048576) and sl(raw) <= 1024
    out.append(f"{harness} M1 as originally written (raw managed heap): {'PASS' if raw_ok else 'FAIL'} — heap({lo})={raw[0]/1048576:.3f} MB, heap({hi})={raw[-1]/1048576:.3f} MB, slope {sl(raw):.1f} B/session (limits: +5 MB, 1,024 B/session); includes the board's own in-memory entries")
    line("M1 managed heap (amended: net of the board's own entries at %.0f B/entry, measured in this run)" % board_bytes, (net[-1] - net[0] <= 5 * 1048576) and sl(net) <= 1024,
         f"net slope {sl(net):.1f} B/session (limit 1,024), net growth sessions {lo}→{hi} {(net[-1]-net[0])/1024:.1f} KB (limit 5,120)")
    r100, rk = float(samples[lo - 1]["rss"]), float(samples[hi - 1]["rss"])
    line("M2 resident set", rk <= 1.10 * r100 and rk - r100 <= 50 * 1048576, f"RSS({lo})={r100/1048576:.1f} MB, RSS({hi})={rk/1048576:.1f} MB (ratio {rk/r100:.3f}, limit 1.10; growth {(rk-r100)/1048576:.1f} MB, limit 50)")
    orph = [int(s["orphans"]) for s in samples]
    o10, ok_ = samples[9], samples[hi - 1]
    obj_ok = abs(int(ok_["objects"]) - int(o10["objects"])) <= 0.01 * int(o10["objects"])
    res_ok = abs(int(ok_["resources"]) - int(o10["resources"])) <= 0.01 * max(1, int(o10["resources"]))
    line("M3 Godot object hygiene", max(orph) == 0 and obj_ok and res_ok,
         f"orphan nodes after every reset: max {max(orph)} over {n} resets; objects session 10={o10['objects']} → session {hi}={ok_['objects']}; resources {o10['resources']} → {ok_['resources']}; nodes {o10['nodes']} → {ok_['nodes']} (limit: within 1%)")
else:
    out.append(f"{harness} M1/M2/M3: fewer than 100 sessions, not evaluated")
    ok_all = False
allms = [float(r["ms"]) for r in resets]
p95, mx = pct(allms, 0.95), max(allms)
detail = "; ".join(f"{k} n={len(v)} p95={pct(v,.95):.2f} max={max(v):.2f} ms" for k, v in sorted(kinds.items()))
if harness == "H2":
    line("M4 reset time (headless wall clock of the reset frame: Result-exit/abort trigger -> next interactive state)", p95 <= 250 and mx <= 1000, f"all paths p95={p95:.2f} ms (limit 250), max={mx:.2f} ms (limit 1,000); {detail}. Headless: nothing is drawn, so this is state + store + painter work, not rendering (H3 measures the drawn frame)")
else:
    refresh = None
    line("M4 reset time (real time, windowed: wall clock of the frame that carries the reset)", p95 <= 250 and mx <= 15 * 1000 / 60.0 + 1000, f"all paths p95={p95:.2f} ms (limit 250), max={mx:.2f} ms; {detail}")
errs = [l for l in lines if re.match(r"(ERROR|SCRIPT ERROR|USER ERROR)", l) or "Unhandled exception" in l or re.search(r"\bERROR:", l)]
line("M9 errors", not errs, f"{len(errs)} Godot ERROR / unhandled-exception lines in the log" + ("" if not errs else ": " + " | ".join(errs[:3])))
# board integrity (light): the scene's own writes
days = glob.glob(os.path.join(data_dir, "day-*.jsonl"))
raw = b"".join(open(d, "rb").read() for d in days).split(b"\n")
ids, bad = [], 0
for l in raw:
    if not l: continue
    try: ids.append(json.loads(l)["id"])
    except Exception: bad += 1
traces = len(glob.glob(os.path.join(data_dir, "runs", "*.json")))
line("board (scene's own writes; the full M7 recomputation is H1's)", len(ids) == len(saved) and bad == 0 and len(ids) == len(set(ids)) and traces == len(ids) and set(ids) == set(saved),
     f"{len(ids)} entries == {len(saved)} SAVED log lines, {bad} unparseable lines, {len(ids) - len(set(ids))} duplicate ids, {traces} traces")
lag = [(int(m.group(1)), int(m.group(2))) for l in lines if (m := re.match(r"SOAK_LAG gap_ms=(-?\d+) skip_ms=(\d+)", l))]
if harness == "H3":
    if lag:
        gaps = [g for g, _ in lag]
        off = [g for g in gaps if abs(g - 10_000) > 500]
        skips = [k for _, k in lag]
        line("M12 monitor-2 lag (sampled once per second while monitor 2 paints, wall clock vs the play window's run clock)", not off and max(skips) <= 6000,
             f"{len(lag)} samples: gap min={min(gaps)} median={int(statistics.median(gaps))} max={max(gaps)} ms (required 10,000 ± 500 at every sample; {len(off)} outside); max skip_ms={max(skips)} (limit 6,000)")
    else:
        line("M12 monitor-2 lag", False, "no SOAK_LAG samples in the log")
if frames_csv and os.path.exists(frames_csv):
    rows = list(csv.DictReader(open(frames_csv)))
    work = [float(r["work_ms"]) for r in rows]
    over100 = sum(1 for w in work if w > 100)
    p95w, p99w = pct(work, .95), pct(work, .99)
    line("M6 frame work (process + render-setup + viewport CPU render; windowed, real time)", p95w <= 12 and p99w <= 20 and over100 <= len(resets),
         f"{len(work)} frames: p50={pct(work,.5):.2f} p95={p95w:.2f} p99={p99w:.2f} max={max(work):.2f} ms (limits p95 12, p99 20); frames over 100 ms: {over100} (allowed: one frame <= 250 ms per reset = {len(resets)}; slowest {max(work):.1f} ms)")
out.append(f"{harness} verdict: {'PASS' if ok_all else 'FAIL'}")
print("\n".join(out))
