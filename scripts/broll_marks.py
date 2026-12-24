#!/usr/bin/env python3
"""Marks for the b-roll edit, measured on a recorded session (scripts/record-broll.sh writes <run>/log.txt, rec/, movie/).

  uv run --with pillow --with numpy python scripts/broll_marks.py <run-dir>     -> <run>/rec/marks.json + a summary

- State marks: the recorder's "RECORD mark <state> frame=N" log lines (frame = the recorder's frame number).
- busy: the 3.5 s stretch of play with the most amber on the play screen (flares + catch pulses), searched from 32 s
  into the run (so the second screen's live map, 10 s behind, already holds dots) to where the X cut still fits; then
  moved to the first frame of that stretch where a flare is fully drawn, so a take can open on a flare.
- just_in: the frame where the second screen holds the finished run (the log's "LIVE hold ... t=<game ms>" line).
- offset: Movie Maker frame index minus recorder frame number. Found by matching recorder play frames against the
  Movie Maker video (1280x720 MJPEG) at three points; the three must agree, else this exits 1.
"""
from __future__ import annotations

import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image

SRC_FPS = 60


def amber(path: Path) -> int:
    x = np.asarray(Image.open(path).convert("RGB").reduce(4)).astype(np.int16)
    r, g, b = x[..., 0], x[..., 1], x[..., 2]
    return int(((r > 150) & (g > 90) & (g < r - 30) & (b < g - 40)).sum())


def gray_small(im: Image.Image) -> np.ndarray:
    return np.asarray(im.convert("L").resize((640, 360), Image.BILINEAR)).astype(np.float32)


def movie_frames(avi: Path, first: int, last: int) -> dict[int, np.ndarray]:
    with tempfile.TemporaryDirectory() as tmp:
        subprocess.run(["ffmpeg", "-v", "error", "-i", str(avi), "-vf", f"select='between(n\\,{first}\\,{last})'",
                        "-fps_mode", "passthrough", "-start_number", str(first), f"{tmp}/m-%06d.png"], check=True)
        return {int(p.stem[2:]): gray_small(Image.open(p)) for p in sorted(Path(tmp).glob("m-*.png"))}


def offset_at(rec: Path, avi: Path, n: int, span: int = 8) -> tuple[int, float]:
    probe = gray_small(Image.open(rec / f"g-{n:06d}.png"))
    frames = movie_frames(avi, max(0, n - span), n + span)
    errs = {m - n: float(np.mean((f - probe) ** 2)) for m, f in frames.items()}
    best = min(errs, key=errs.get)
    second = sorted(errs.values())[1] if len(errs) > 1 else float("inf")
    return best, (second / errs[best]) if errs[best] > 0 else float("inf")


def main():
    run = Path(sys.argv[1])
    rec = run / "rec"
    log = (run / "log.txt").read_text(errors="replace")
    marks_raw = [(m.group(1), int(m.group(2))) for m in re.finditer(r"^RECORD mark (\w+) frame=(\d+)", log, re.M)]
    if not marks_raw:
        sys.exit("no RECORD mark lines in log.txt (recorded with an older build?)")
    first = {}
    for state, frame in marks_raw:
        first.setdefault(state, frame)
    countdown, playing, result = first["Countdown"], first["Playing"], first["Result"]
    back = next(f for s, f in marks_raw if s == "Attract" and f > result)

    # busiest 3.5 s of play from 32 s in, keeping 8.5 s after the window start for the X cut
    lo, hi = playing + 32 * SRC_FPS, result - int(8.5 * SRC_FPS)
    amb = {n: amber(rec / f"g-{n:06d}.png") for n in range(lo, result)}
    win = int(3.5 * SRC_FPS)
    best_n, best_score = lo, -1
    for n in range(lo, hi, 6):
        s = sum(v for k, v in amb.items() if n <= k < n + win)
        if s > best_score:
            best_n, best_score = n, s
    # open on a flare: the first frame in the window with a full flare (a solid disc is ~200 amber px at 1/4 scale)
    flare = next((k for k in range(best_n, best_n + win) if amb.get(k, 0) >= 150), best_n)
    busy = flare + 3

    t_playing = int(re.search(r"STATE Countdown->Playing t=(\d+)", log).group(1))
    hold = re.search(r"^LIVE hold run=\S+ t=(\d+)", log, re.M)
    just_in = playing + round((int(hold.group(1)) - t_playing) * SRC_FPS / 1000) if hold else None

    avi = run / "movie" / "session.avi"
    checks = [offset_at(rec, avi, n) for n in (playing + 5 * SRC_FPS, busy + SRC_FPS, result - 2 * SRC_FPS)]
    offs = {o for o, _ in checks}
    seed = int(re.search(r"^RUN seed=(\d+)", log, re.M).group(1))
    marks = dict(seed=seed, countdown=countdown, attract_end=countdown, playing=playing, result=result, back_in_attract=back,
                 just_in=just_in, busy=busy, busy_amber=best_score, offset=checks[0][0],
                 # margin = second-best match error / best match error at that point (higher = less ambiguous)
                 offset_checks=[{"at_frame": n, "offset": o, "margin": round(r, 2)}
                                for n, (o, r) in zip((playing + 5 * SRC_FPS, busy + SRC_FPS, result - 2 * SRC_FPS), checks)])
    (rec / "marks.json").write_text(json.dumps(marks, indent=2) + "\n")
    print("MARKS " + " ".join(f"{k}={v}" for k, v in marks.items() if k != "offset_checks"))
    print("OFFSET checks " + " ".join(f"{o} (margin x{r:.1f})" for o, r in checks))
    if len(offs) != 1:
        sys.exit("OFFSET checks disagree: the movie and the recorder frames do not line up")


if __name__ == "__main__":
    main()
