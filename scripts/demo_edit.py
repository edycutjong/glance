#!/usr/bin/env python3
"""GLANCE demo video edit: the game's own recorded frames (scripts/record-demo.sh) plus type, cut to the voiceover.

  uv run --with pillow --with numpy --with scipy python scripts/demo_edit.py <raw-dir> <demo-dir> <out-dir> frames|stills|audio [t ...]

- Footage is never redrawn: every play-screen and second-screen pixel is a frame the game saved (g-/b-NNNNNN.png, 60 fps),
  shown at real speed (2 recorded frames per 30 fps output frame). The edit frames, holds, pushes in (a crop of the saved
  frame), dissolves, and sets type over or beside it. Every bot take carries a BOT RUN tag on every frame.
- Numbers on cards are read from the bench files and logs at render time where a file states them, and printed with the
  file name; card text that is a sentence is checked against the files named beside it (see SOURCES below).
- Scene lengths come from the voiceover clips' measured durations (<demo-dir>/audio/voNN_*.mp3).
- frames: <out>/frames/%05d.png (1920x1080, 30 fps) + <out>/scenes.json; stills: <out>/stills/t<sec>.png for the given
  times; audio: <out>/mix.wav (game sound + the game's own cues + VO + bed, before loudness normalisation).
"""
from __future__ import annotations

import json
import math
import re
import subprocess
import sys
import wave
from functools import lru_cache
from multiprocessing import Pool
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ROOT = Path(__file__).resolve().parent.parent
FONTS = ROOT / "src/Glance.Game/assets/fonts"
W, H, FPS, SRC = 1920, 1080, 30, 60
BG = (0x0E, 0x10, 0x0F)
INK = (0xEC, 0xE7, 0xD6)
MUTED = (0x8E, 0x90, 0x87)
RULE = (0x26, 0x2A, 0x27)
AMBER = (0xFF, 0xB0, 0x20)
ALERT = (0xE5, 0x48, 0x4D)
FINE = tuple(round(i * 0.8 + g * 0.2) for i, g in zip(INK, BG))
FULL = (173, 20, 1574, 885)            # one screen at 0.82, caption band below
SPLIT_PLAY = (64, 200, 691, 389)       # two monitors, tops aligned
SPLIT_BOARD = (783, 200, 1073, 604)
OFF_LEFT = (-760, 200, 691, 389)
BAND_Y, FOOT_Y = 958, 1046
XF = 0.25                               # dissolve between scenes (s)
LEAD, TAIL = 0.2, 0.35                  # VO starts LEAD after its scene starts; TAIL of air after it ends
# phrase starts inside each VO clip (s): ffmpeg silencedetect (noise -38 dB) on the final clips, word starts cross-checked
# with Whisper word timestamps (assets/demo/work/words.py, kitchen)
CUE = dict(
    minimap=8.42, corners=9.58, screen_end=4.98,                                 # vo01
    ring=2.73, amber=4.73, warmup=7.25, after=10.93,                             # vo02
    every=3.06, missed=6.82, built=9.12, names=13.06,                            # vo03
    screen2=1.90, over3000=5.39, pct72=9.40, nobias=13.20, pct557=16.90,         # vo04
    stamped=2.20, every3000=5.05,                                                # vo05
    paints=2.50, today=7.35, windows=10.25, recorded=13.96,                      # vo06
    h1=2.41, h2=5.22, h3=7.53, amended=11.24, fail=14.16,                        # vo08
    j3=2.94, j3bugs=4.62, j3code=6.04, j6=10.21, j4=13.74, claude=17.56,         # vo09
)
SEED_MAIN, SEED_SPAM = 20261227, 20261226

RAW = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(".")
DEMO = Path(sys.argv[2]) if len(sys.argv) > 2 else Path(".")


# ------------------------------------------------------------------ easing
def clamp(u):
    return 0.0 if u < 0 else 1.0 if u > 1 else u


def smooth(u):
    u = clamp(u)
    return u * u * (3 - 2 * u)


def ease_io(u):
    u = clamp(u)
    return 4 * u ** 3 if u < 0.5 else 1 - (-2 * u + 2) ** 3 / 2


def ease_out_back(u, k=1.3):
    u = clamp(u)
    return 1 + (k + 1) * (u - 1) ** 3 + k * (u - 1) ** 2


def spring(tau, f=2.2, z=0.78):
    """closed-form damped spring step (0 -> 1), a pure function of time"""
    if tau <= 0:
        return 0.0
    w = 2 * math.pi * f
    wd = w * math.sqrt(1 - z * z)
    return 1 - math.exp(-z * w * tau) * (math.cos(wd * tau) + (z * w / wd) * math.sin(wd * tau))


def lerp(a, b, u):
    return a + (b - a) * u


def lerp_rect(a, b, u):
    return tuple(lerp(x, y, u) for x, y in zip(a, b))


# ------------------------------------------------------------------ fonts
@lru_cache(maxsize=None)
def font(face: str, size: int) -> ImageFont.FreeTypeFont:
    files = {"disp": "BigShouldersDisplay-VF.ttf", "mono": "IBMPlexMono-Medium.ttf", "monor": "IBMPlexMono-Regular.ttf",
             "body": "AtkinsonHyperlegible-Regular.ttf", "bodyb": "AtkinsonHyperlegible-Bold.ttf"}
    f = ImageFont.truetype(str(FONTS / files[face]), size)
    if face == "disp":
        try:
            f.set_variation_by_axes([800])
        except (OSError, ValueError):
            pass
    return f


# ------------------------------------------------------------------ sources
class Rec:
    def __init__(self, rec: Path, log: Path | None):
        self.rec = rec
        self.marks: dict[str, list[int]] = {}
        if log is not None and log.exists():
            for s, n in re.findall(r"^RECORD mark (\w+) frame=(\d+)", log.read_text(errors="replace"), re.M):
                self.marks.setdefault(s, []).append(int(n))
        g = sorted(rec.glob("g-*.png"))
        self.first = int(g[0].stem[2:]) if g else 0
        self.last = int(g[-1].stem[2:]) if g else 0

    def mark(self, state: str, i: int = 0) -> int:
        return self.marks[state][i]

    @lru_cache(maxsize=48)
    def frame(self, kind: str, n: int) -> Image.Image | None:
        n = max(self.first, min(self.last, n))
        p = self.rec / f"{kind}-{n:06d}.png"
        while not p.exists() and n > self.first:     # the frame being written when a process was killed may be absent
            n -= 1
            p = self.rec / f"{kind}-{n:06d}.png"
        try:
            return Image.open(p).convert("RGB")
        except OSError:
            return None


@lru_cache(maxsize=1)
def recs():
    main = Rec(RAW / "main/rec", RAW / "main/log.txt")
    spam = Rec(RAW / "spam/rec", RAW / "spam/log.txt")
    c1 = Rec(RAW / "crash/rec-1", None)
    c2 = Rec(RAW / "crash/rec-2", None)
    return main, spam, c1, c2


@lru_cache(maxsize=1)
def main_marks() -> dict:
    return json.loads((RAW / "main/rec/marks.json").read_text())


def vo_dur(slug: str) -> float:
    p = DEMO / "audio" / f"{slug}.mp3"
    if not p.exists():
        print(f"WARN {p.name} missing: 11.0 s placeholder", file=sys.stderr)
        return 11.0
    out = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", str(p)],
                         capture_output=True, text=True).stdout.strip()
    return float(out)


@lru_cache(maxsize=1)
def crash_facts() -> dict:
    out = (RAW / "crash.out").read_text(errors="replace") if (RAW / "crash.out").exists() else ""
    m = re.search(r"crash RELAUNCH first frame saved ([\d.]+) s after kill -9", out)
    k = re.search(r"crash KILL -9 pid=(\d+) at frame (\d+)", out)
    booth = (RAW / "crash/booth.out").read_text(errors="replace") if (RAW / "crash/booth.out").exists() else ""
    exited = next((ln for ln in booth.splitlines() if "game exited with" in ln), "booth-run: game exited with 137, relaunching in 1 s")
    log = (RAW / "main/data/log.txt").read_text(errors="replace") if (RAW / "main/data/log.txt").exists() else ""
    stores = re.findall(r"^STORE .*$", log, re.M)
    store = stores[-1] if stores else ""
    store = re.sub(r"dir=\S+", "dir=<board>", store)
    return dict(relaunch=float(m.group(1)) if m else 0.0, pid=k.group(1) if k else "?", exited=exited.strip(), store=store)


# ------------------------------------------------------------------ hook marks: every flare in the opening clip, found in the frames
HOOK_T0, HOOK_FREEZE = 33.6, 9.0   # the opening clip starts 33.6 s into the bot's run (its hardest stretch); frozen 9.0 s in
HOOK_Q, HOOK_MARKS, HOOK_STEP = 0.1, 1.4, 0.16    # after the freeze: question at +0.1, marks from +1.4, one per 0.16 s
HOOK_COUNT = 1.5                    # "7 FLARES IN 9 SECONDS."
REPLAY_SLOW, REPLAY_PAD, REPLAY_HOLD = 4, 6, 0.3  # replays of the two missed flares: quarter speed, 6 recorded frames either side
REPLAY_ZOOM = {"brief": 2.2, "mini": 2.6}
HOOK_MISS, HOOK_FF_DUR = 1.8, 2.4   # "THE BOT MISSED BOTH.", then the same run's Field Map
HOOK_PUSH = 0.04                    # a slow push on the live clip, held through the freeze
VISIBLE_DELTA = 16                  # a flare is on screen while its centre differs from the background by more than this (0-255)
# Constants.cs: MinResponseMs = 120, MaxResponseMs = 1_000, MinimapLeft = 1580, MinimapTop = 740 (checked in hook_flares)
RESP_MS, MINIMAP_XY = (120, 1000), (1580, 740)


def hook_start() -> int:
    return main_marks()["playing"] + int(round(HOOK_T0 * SRC))


def flare_frames(e: dict) -> int:
    """recorded frames at full brightness"""
    return e["last"] - e["first"] + 1


def seen_frames(e: dict) -> int:
    """recorded frames the flare is on screen at all, its 30 ms fade-in and fade-out included"""
    return e["seen_last"] - e["seen_first"] + 1


def replay_span(e: dict) -> int:
    return seen_frames(e) + 2 * REPLAY_PAD


@lru_cache(maxsize=1)
def hook_cast() -> tuple[int, int, frozenset]:
    """(the minimap flare, the shortest flare, the missed flares): the captions say the bot missed exactly those two"""
    ev = hook_flares()
    mini = [i for i, e in enumerate(ev) if e["minimap"]]
    short = min(range(len(ev)), key=lambda i: flare_frames(ev[i]))
    assert short == min(range(len(ev)), key=lambda i: seen_frames(ev[i])), "shortest by both counts"
    missed = frozenset(i for i, e in enumerate(ev) if not e["caught"])
    assert len(mini) == 1 and missed == {mini[0], short}, (mini, short, missed)
    # the short one sits right of and below the ring's whole drift box: the lower-right corner, the one this bot is built to miss
    assert ev[short]["x"] > 960 and ev[short]["y"] > 540 + 90 and not ev[short]["minimap"]
    return mini[0], short, missed


def hook_times() -> dict:
    ev = hook_flares()
    mini, short, _ = hook_cast()
    t = HOOK_FREEZE + HOOK_MARKS + len(ev) * HOOK_STEP + 0.3
    out = {"reveal": t}
    t += HOOK_COUNT
    for k, i in (("brief", short), ("mini", mini)):
        out[k] = t
        t += replay_span(ev[i]) * REPLAY_SLOW / SRC + REPLAY_HOLD
    out["miss"] = t
    out["ff"] = t + HOOK_MISS
    out["end"] = out["ff"] + HOOK_FF_DUR
    return {k: round(v, 3) for k, v in out.items()}


@lru_cache(maxsize=1)
def hook_flares() -> list[dict]:
    """every flare in the opening clip, found in the recorded frames; caught = one of the bot's run-log clicks lands in
    that flare's response window (the game's 120-1000 ms, one recorded frame of slack each side)"""
    consts = (ROOT / "src/Glance.Core/Constants.cs").read_text()
    for needle in ("MinResponseMs = 120;", "MaxResponseMs = 1_000;", "MinimapLeft = 1580, MinimapTop = 740"):
        assert needle in consts, needle
    start = hook_start()
    cache = RAW / f"main/hook-flares-{start}.json"
    if cache.exists():
        events = json.loads(cache.read_text())
    else:
        from scipy import ndimage
        main = recs()[0]
        end = start + int(HOOK_FREEZE * SRC)
        events = []
        for n in range(start, end + 1):
            im = main.frame("g", n)
            a = np.asarray(im.reduce(2)).astype(np.int16)
            d = np.abs(a - np.array(AMBER, dtype=np.int16)).sum(axis=2)
            lab, k = ndimage.label(d < 90)
            for i in range(1, k + 1):
                ys, xs = np.nonzero(lab == i)
                if len(xs) < 70:          # a solid flare disc; catch rings and text are thin
                    continue
                cx, cy = xs.mean() * 2, ys.mean() * 2
                ev = next((e for e in events if n - e["last"] <= 4 and math.hypot(e["x"] - cx, e["y"] - cy) < 50), None)
                if ev is None:
                    events.append(dict(first=n, last=n, x=cx, y=cy, area=int(len(xs) * 4)))
                else:
                    ev["last"] = n
                    ev["area"] = max(ev["area"], int(len(xs) * 4))
        for e in events:
            e["t"] = round((e["first"] - start) / SRC, 3)
            e["x"], e["y"] = round(e["x"], 1), round(e["y"], 1)
        cache.write_text(json.dumps(events, indent=1) + "\n")
    if any("seen_first" not in e for e in events):   # the visible span: outward from the full-brightness frames while it differs
        main = recs()[0]
        for e in events:
            x, y = int(round(e["x"])), int(round(e["y"]))

            def centre(n):
                return np.asarray(main.frame("g", n).convert("RGB").crop((x - 3, y - 3, x + 4, y + 4))).astype(np.int16).reshape(-1, 3).mean(axis=0)
            bg = centre(e["first"] - 10)

            def on(n):
                return float(np.abs(centre(n) - bg).max()) > VISIBLE_DELTA
            n0, n1 = e["first"], e["last"]
            while n0 - 1 >= e["first"] - 5 and on(n0 - 1):
                n0 -= 1
            while n1 + 1 <= e["last"] + 5 and on(n1 + 1):
                n1 += 1
            e["seen_first"], e["seen_last"] = n0, n1
        cache.write_text(json.dumps(events, indent=1) + "\n")
    lo, hi = RESP_MS[0] * SRC / 1000 - 1, RESP_MS[1] * SRC / 1000 + 1
    for e in events:
        e["minimap"] = e["x"] >= MINIMAP_XY[0] and e["y"] >= MINIMAP_XY[1]
        e["caught"] = any(lo <= k - e["first"] <= hi for k in main_clicks())
    return events


# ------------------------------------------------------------------ drawing helpers
def paste(canvas: Image.Image, im: Image.Image | None, rect, border=True, zoom=None, dim=1.0):
    if im is None:
        return
    x, y, w, h = rect
    if x >= W or y >= H or x + w <= 0 or y + h <= 0:
        return
    iw, ih = max(2, int(round(w))), max(2, int(round(h)))
    if zoom is not None:
        cx, cy, z = zoom
        cw, ch = 1920 / z, 1080 / z
        l = min(max(0, cx - cw / 2), 1920 - cw)
        t = min(max(0, cy - ch / 2), 1080 - ch)
        im = im.resize((iw, ih), Image.LANCZOS, box=(l, t, l + cw, t + ch))
    else:
        im = im if im.size == (iw, ih) else im.resize((iw, ih), Image.LANCZOS)
    if dim < 1.0:
        im = Image.blend(Image.new("RGB", im.size, BG), im, dim)
    canvas.paste(im, (int(round(x)), int(round(y))))
    if border:
        ImageDraw.Draw(canvas).rectangle([round(x) - 1, round(y) - 1, round(x) + iw, round(y) + ih], outline=RULE, width=1)


def layer():
    return Image.new("RGBA", (W, H), (0, 0, 0, 0))


def over(canvas: Image.Image, lay: Image.Image):
    canvas.paste(lay, (0, 0), lay)


def words_line(canvas, words: list[str], t: float, t0: float, t1: float, y=BAND_Y, size=66, static=False, x_center=W / 2):
    """caption: by word, 3-frame stagger, 8-frame ease-out-back rise; '*' amber, '^' alert red"""
    if t < t0 or t > t1:
        return
    f = font("disp", size)
    clean = [w.rstrip("*^") for w in words]
    widths = [f.getlength(w) for w in clean]
    space = f.getlength(" ")
    x = x_center - (sum(widths) + space * (len(words) - 1)) / 2
    out_u = smooth((t - (t1 - 0.2)) / 0.2)
    lay = layer()
    d = ImageDraw.Draw(lay)
    for i, (w, cw) in enumerate(zip(words, widths)):
        u = 1.0 if static else (t - (t0 + i * 3 / FPS)) / (8 / FPS)
        if u > 0:
            a = smooth(u) * (1 - out_u)
            dy = 16 * (1 - ease_out_back(u))
            col = AMBER if w.endswith("*") else ALERT if w.endswith("^") else INK
            d.text((x, y + dy), clean[i], font=f, fill=col + (int(255 * a),), anchor="lm")
        x += cw + space
    over(canvas, lay)


def text(canvas, xy, s, face="mono", size=24, fill=INK, alpha=1.0, anchor="ls"):
    if alpha <= 0:
        return
    lay = layer()
    ImageDraw.Draw(lay).text(xy, s, font=font(face, size), fill=fill + (int(255 * clamp(alpha)),), anchor=anchor)
    over(canvas, lay)


def footer(canvas, line: str, tag="BOT RUN"):
    d = ImageDraw.Draw(canvas)
    tf, ff = font("mono", 28), font("monor", 26)
    tw, gap, fw = tf.getlength(tag), 20, ff.getlength(line)
    x0 = (W - (tw + 22 + gap + fw)) / 2
    d.rectangle([x0, FOOT_Y - 29, x0 + tw + 22, FOOT_Y + 8], outline=INK, width=2)
    d.text((x0 + 11, FOOT_Y), tag, font=tf, fill=INK, anchor="ls")
    d.text((x0 + tw + 22 + gap, FOOT_Y), line, font=ff, fill=FINE, anchor="ls")


FOOT_MAIN = "built to miss the lower right · recorded by the game, network blocked · real speed"
FOOT_SPAM = "staged: a button-masher bot · recorded by the game · real speed"
FOOT_CRASH = "booth watchdog take · median bot · recorded by the game, network blocked"
FOOT_BOARD = "every row is a bot run · recorded by the game, network blocked · real speed"


# ------------------------------------------------------------------ the bot's real clicks (its run log), shown in the left margin
@lru_cache(maxsize=1)
def main_clicks() -> list[int]:
    """recorded-frame numbers of the main bot's clicks: clicks_ms in its run log is ms from the start of Playing"""
    runs = sorted((RAW / "main/data/runs").glob("*.json"))
    pl = main_marks()["playing"]
    for p in runs:
        t = json.loads(p.read_text())
        if t.get("seed") == SEED_MAIN:
            return [pl + round(ms * SRC / 1000) for ms in t["clicks_ms"]]
    return []


@lru_cache(maxsize=1)
def main_day_row() -> dict:
    rows = [json.loads(ln) for p in sorted((RAW / "main/data").glob("day-*.jsonl")) for ln in p.read_text().splitlines()]
    row = next(r for r in rows if r.get("seed") == SEED_MAIN)
    assert row["fa"] == 0 and row["catch_fa"] == 0, row   # every click in the run caught a flare: the HUD may call them catches
    return row


def click_hud(c, n: int, alpha: float = 1.0, extra: tuple[int, ...] = (), since: int = 0):
    """a mouse in the left margin: the button lights and a ring spreads at each click the bot's run log records;
    the run's day-file row has 0 false alarms, so every counted click is a catch"""
    if alpha <= 0:
        return
    main_day_row()
    past = [k for k in main_clicks() if since <= k <= n]                  # clicks during the run (the count)
    flashes = [k for k in tuple(main_clicks()) + extra if since <= k <= n]  # plus the click that started it (lights, not counted)
    age = (n - max(flashes)) / SRC if flashes else 9.0
    cx, cy, mw, mh = 86, 452, 62, 96
    lay = layer()
    d = ImageDraw.Draw(lay)
    a255 = int(255 * alpha)
    hot = clamp(1 - age / 0.28)
    if hot > 0:
        d.rounded_rectangle([cx - mw / 2, cy - mh / 2, cx, cy - mh / 2 + 40], radius=14, fill=AMBER + (int(a255 * hot),))
        r = 37 + 34 * smooth(age / 0.45)
        d.ellipse([cx - r, cy - r, cx + r, cy + r], outline=AMBER + (int(a255 * 0.8 * clamp(1 - age / 0.45)),), width=3)
    d.rounded_rectangle([cx - mw / 2, cy - mh / 2, cx + mw / 2, cy + mh / 2], radius=28, outline=INK + (a255,), width=3)
    d.line([(cx - mw / 2, cy - mh / 2 + 40), (cx + mw / 2, cy - mh / 2 + 40)], fill=INK + (a255,), width=2)
    d.line([(cx, cy - mh / 2), (cx, cy - mh / 2 + 40)], fill=INK + (a255,), width=2)
    d.text((cx, cy - mh / 2 - 40), "BOT", font=font("mono", 20), fill=MUTED + (a255,), anchor="ms")
    d.text((cx, cy - mh / 2 - 16), "CATCHES", font=font("mono", 20), fill=MUTED + (a255,), anchor="ms")
    d.text((cx, cy + mh / 2 + 64), str(len(past)), font=font("disp", 64), fill=(AMBER if hot > 0 else INK) + (a255,), anchor="ms")
    d.text((cx, cy + mh / 2 + 98), "from its", font=font("monor", 20), fill=FINE + (a255,), anchor="ms")
    d.text((cx, cy + mh / 2 + 122), "run log", font=font("monor", 20), fill=FINE + (a255,), anchor="ms")
    over(c, lay)


def bracket(d: ImageDraw.ImageDraw, box, col, a, arm=26, w=4):
    x0, y0, x1, y1 = box
    c = col + (int(255 * a),)
    for (px, py, sx, sy) in ((x0, y0, 1, 1), (x1, y0, -1, 1), (x0, y1, 1, -1), (x1, y1, -1, -1)):
        d.line([(px, py), (px + sx * arm, py)], fill=c, width=w)
        d.line([(px, py), (px, py + sy * arm)], fill=c, width=w)


def to_stage(x, y, zoom=None):
    """recorded-frame pixel -> stage position on the FULL rect under paste()'s zoom crop"""
    if zoom is None:
        return to_full(x, y)
    cx, cy, z = zoom
    cw, ch = 1920 / z, 1080 / z
    l, t = min(max(0, cx - cw / 2), 1920 - cw), min(max(0, cy - ch / 2), 1080 - ch)
    return FULL[0] + (x - l) * FULL[2] / cw, FULL[1] + (y - t) * FULL[3] / ch


def to_full(x, y):
    """recorded-frame pixel -> position on the FULL-rect stage"""
    return FULL[0] + x * FULL[2] / 1920, FULL[1] + y * FULL[3] / 1080


def push(c, z, cx=W / 2, cy=H / 2):
    """scale the stage about (cx, cy): a slow push on a card"""
    if z <= 1.0005:
        return
    w, h = W / z, H / z
    l, t = min(max(0, cx - w / 2), W - w), min(max(0, cy - h / 2), H - h)
    c.paste(c.resize((W, H), Image.BICUBIC, box=(l, t, l + w, t + h)))


def count_up(v: float, u: float, decimals: int) -> str:
    return f"{v * clamp(u):,.{decimals}f}"


# ------------------------------------------------------------------ scenes (lt = seconds into the scene)
def pill(c, s: str, alpha: float, y=60, size=27):
    """a small label over footage, top centre"""
    if alpha <= 0:
        return
    f = font("monor", size)
    w = f.getlength(s)
    a = int(255 * clamp(alpha))
    lay = layer()
    d = ImageDraw.Draw(lay)
    d.rounded_rectangle([W / 2 - w / 2 - 24, y - 25, W / 2 + w / 2 + 24, y + 23], radius=24, fill=BG + (int(a * 0.92),), outline=INK + (a,), width=2)
    d.text((W / 2, y), s, font=f, fill=INK + (a,), anchor="mm")
    over(c, lay)


def beat(lt, t0, t1, rise=0.3, fall=0.25):
    """0 -> 1 -> 0 envelope of one beat"""
    return smooth((lt - t0) / rise) * (1 - smooth((lt - t1) / fall))


def s_hook(c, lt):
    main = recs()[0]
    start = hook_start()
    ht = hook_times()
    ev = hook_flares()
    mini, short, missed = hook_cast()
    corner = (FULL[0] + FULL[2] - 8, FULL[1] + FULL[3] - 12)
    a = smooth(lt / 0.4)                              # what this is, from the first frame
    text(c, (86, 96), "GLANCE", "disp", 46, INK, a, anchor="ms")
    text(c, (86, 124), "booth game", "monor", 19, MUTED, a, anchor="ms")
    if lt >= ht["ff"]:
        # flash-forward: the same run after its 60 seconds, its Field Map pushing in to the map (the full map scene comes later)
        u = lt - ht["ff"]
        s = 0.94 + 0.06 * smooth(u / 0.5)              # the map arrives (grows into place; no crop, nothing sliced)
        z = ease_io(clamp((u - 0.2) / 1.5))
        rect = (FULL[0] + FULL[2] * (1 - s) / 2, FULL[1] + FULL[3] * (1 - s) / 2, FULL[2] * s, FULL[3] * s)
        paste(c, main.frame("g", result_settled()), rect, zoom=(lerp(960, 712, z), lerp(540, 528, z), 1 + 0.371 * z))
        if u < 0.16:                                  # a dip across the time jump
            c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.85 * (1 - u / 0.16)))
        words_line(c, ["WHICH", "CORNER", "DO", "YOU", "MISS?"], lt, ht["ff"] + 0.12, 99)
        footer(c, "the same bot run's Field Map, after its 60 seconds · recorded by the game, network blocked")
        return
    for key, i in (("brief", short), ("mini", mini)):  # the two missed flares again, from the recorded frames, at quarter speed
        e = ev[i]
        t0 = ht[key]
        t1 = t0 + replay_span(e) * REPLAY_SLOW / SRC + REPLAY_HOLD
        if not t0 <= lt < t1:
            continue
        n = e["seen_first"] - REPLAY_PAD + min(replay_span(e) - 1, int((lt - t0) * SRC / REPLAY_SLOW))
        u = ease_io(clamp((lt - t0) / 0.4))
        zoom = (lerp(960, e["x"], u), lerp(540, e["y"], u), lerp(1.0, REPLAY_ZOOM[key], u))
        paste(c, main.frame("g", n), FULL, zoom=zoom)
        if lt - t0 < 0.12:                            # a dip into the replay
            c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.8 * (1 - (lt - t0) / 0.12)))
        x, y = to_stage(e["x"], e["y"], zoom)
        r = (16 if e["minimap"] else 30) * zoom[2] * FULL[2] / 1920 + 16
        lay = layer()
        d = ImageDraw.Draw(lay)
        d.ellipse([x - r, y - r, x + r, y + r], outline=AMBER + (int(200 * u),), width=3)
        k = seen_frames(e)
        label = (f"FRAME {n - e['seen_first'] + 1} OF {k}" if e["seen_first"] <= n <= e["seen_last"]
                 else f"GONE AFTER {k} FRAMES" if n > e["seen_last"] else "")
        if label:
            d.text((x, y + r + 40), label, font=font("mono", 32), fill=AMBER + (255,), anchor="ms")
        over(c, lay)
        pill(c, "REPLAY · 1/4 SPEED · THE RECORDED FRAMES", smooth((lt - t0) / 0.15))
        if key == "brief":
            words_line(c, ["ONE", "WAS", "ON", "SCREEN", f"{k / SRC:.2f}*", "SECONDS.*"], lt, t0 + 0.1, t1 - 0.05, static=True)
            note = f"flare {i + 1}: on screen in {k} recorded frames (60 fps), {flare_frames(e)} of them at full brightness"
        else:
            words_line(c, ["ONE", "WAS", "ON", "THE", "MINIMAP.*"], lt, t0 + 0.1, t1 - 0.05, static=True)
            note = f"flare {i + 1}: on the minimap, the inset at the lower right"
        text(c, corner, note, "monor", 24, FINE, smooth((lt - t0 - 0.1) / 0.2), anchor="rs")
        footer(c, FOOT_MAIN)
        return
    frozen = lt >= HOOK_FREEZE
    zoom = (960, 540, 1 + HOOK_PUSH * smooth(min(lt, HOOK_FREEZE) / HOOK_FREEZE))
    n = start + int(round(min(lt, HOOK_FREEZE) * SRC))
    dim = 1.0 - 0.45 * smooth((lt - HOOK_FREEZE) / 0.35) if frozen else 1.0
    paste(c, main.frame("g", n), FULL, dim=dim, zoom=zoom)
    if ht["miss"] <= lt < ht["miss"] + 0.12:         # a dip out of the replays
        c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.8 * (1 - (lt - ht["miss"]) / 0.12)))
    # the catch count hides while the viewer counts, and comes back beside the answer
    hud = dim * (1 - smooth((lt - HOOK_FREEZE) / 0.3)) if lt < ht["miss"] else dim * smooth((lt - ht["miss"]) / 0.3)
    click_hud(c, n, alpha=hud, since=start)           # catches inside this clip only
    if frozen:
        red = beat(lt, ht["miss"], 99)
        lay = layer()
        d = ImageDraw.Draw(lay)
        for i, e in enumerate(ev):
            u = (lt - HOOK_FREEZE - HOOK_MARKS - i * HOOK_STEP) / 0.18
            if u <= 0:
                continue
            x, y = to_stage(e["x"], e["y"], zoom)
            m = red if i in missed else 0.0
            r = 30 * (0.6 + 0.4 * ease_out_back(u)) + 16 * m
            a = smooth(u) * (1 - 0.65 * (0.0 if i in missed else red))
            col = tuple(round(lerp(p, q, m)) for p, q in zip(AMBER, ALERT))
            d.ellipse([x - r, y - r, x + r, y + r], outline=col + (int(255 * a),), width=6 if m > 0.5 else 4)
            d.text((x + r + 6, y - r + 4), str(i + 1), font=font("mono", 28), fill=col + (int(255 * a),), anchor="lt")
        over(c, lay)
        words_line(c, ["HOW", "MANY", "DID", "YOU", "COUNT?"], lt, HOOK_FREEZE + HOOK_Q, ht["reveal"] - 0.05)
        words_line(c, [f"{len(ev)}*", "FLARES*", "IN", "9", "SECONDS."], lt, ht["reveal"], ht["brief"] - 0.05, static=True)
        words_line(c, ["THE", "BOT", "MISSED", "BOTH.^"], lt, ht["miss"], 99, static=True)
        if lt < ht["brief"]:
            text(c, corner, "marks: every flare found in the recorded frames", "monor", 24, FINE,
                 beat(lt, HOOK_FREEZE + HOOK_MARKS, ht["brief"], 0.25, 0.15), anchor="rs")
        else:
            text(c, corner, f"flares {' and '.join(str(i + 1) for i in sorted(missed))}: no click in the bot's run log · "
                            f"flare {short + 1} is in the corner this bot is built to miss", "monor", 24, FINE,
                 smooth((lt - ht["miss"]) / 0.25), anchor="rs")
    else:
        words_line(c, ["60-SECOND", "GAME:", "CLICK", "EACH", "AMBER*", "FLASH."], lt, 0.0, 3.1, static=True)
        words_line(c, ["EYES", "ON", "THE", "RING.", "COUNT", "FLASHES."], lt, 3.2, HOOK_FREEZE - 0.05)
    footer(c, FOOT_MAIN)


PREMISE_T0, BOARD_T0, CLAUDE_T0 = 46.4, 52.5, 24.0   # stretches of the run used once each (the hook has 33.6-42.6 s)


def s_premise(c, lt, dur):
    main = recs()[0]
    mk = main_marks()
    title_end = LEAD + 2.8                           # the title, then the attract screen while the line finishes
    if lt < title_end + 0.3:
        a = smooth(lt / 0.35) * (1 - smooth((lt - title_end) / 0.3))
        rise = 22 * (1 - spring(lt, 2.0, 0.8))
        text(c, (W / 2, 560 + rise), "GLANCE", "disp", 300, INK, a, anchor="ms")
        text(c, (W / 2, 640 + rise * 0.6), "a 60-second booth game for the edge of your screen", "monor", 34, MUTED,
             smooth((lt - 0.35) / 0.35) * (1 - smooth((lt - title_end) / 0.3)), anchor="ms")
        if lt < title_end:
            return
    # the play screen in attract (after the recorded run), the minimap and the corners pointed out
    u = lt - title_end
    t_mm, t_corner = LEAD + CUE["minimap"], LEAD + CUE["corners"]
    t_sw = LEAD + CUE["screen_end"] + 0.3            # to the play screen as "the part a player has to keep checking" starts
    za = (960, 540, 1 + 0.05 * smooth(u / max(0.5, t_sw - title_end)))   # a slow push on the attract screen
    attract = main.frame("g", mk["back_in_attract"] + 6 * SRC + int(round(u * SRC)))
    play = main.frame("g", mk["playing"] + int(round(PREMISE_T0 * SRC)) + int(round(max(0.0, lt - t_sw) * SRC)))
    if lt < t_sw:
        paste(c, attract, FULL, dim=0.35 + 0.65 * smooth(u / 0.4), zoom=za)
    else:
        paste(c, play, FULL)
        if lt < t_sw + 0.3:
            c2 = Image.new("RGB", (W, H), BG)
            paste(c2, attract, FULL, zoom=za)
            c.paste(Image.blend(c2, c, smooth((lt - t_sw) / 0.3)))
    lay = layer()
    d = ImageDraw.Draw(lay)
    if lt > t_mm:
        a = smooth((lt - t_mm) / 0.25)
        x0, y0 = to_full(1578, 738)
        x1, y1 = to_full(1882, 1042)
        bracket(d, (x0, y0, x1, y1), AMBER, a)
    if lt > t_corner:
        a = smooth((lt - t_corner) / 0.25)
        m = 40
        for (bx, by) in ((FULL[0] + m, FULL[1] + m), (FULL[0] + FULL[2] - m, FULL[1] + m), (FULL[0] + m, FULL[1] + FULL[3] - m)):
            sx = 1 if bx < W / 2 else -1
            sy = 1 if by < H / 2 else -1
            c2 = AMBER + (int(255 * a),)
            d.line([(bx, by), (bx + sx * 60, by)], fill=c2, width=5)
            d.line([(bx, by), (bx, by + sy * 60)], fill=c2, width=5)
    over(c, lay)
    words_line(c, ["THE", "MINIMAP.", "THE", "CORNERS."], lt, t_mm, 99)
    footer(c, FOOT_MAIN)


def s_play(c, lt, dur):
    main = recs()[0]
    mk = main_marks()
    cd, pl = mk["countdown"], mk["playing"]
    n = cd - 30 + int(round(lt * SRC))              # attract 0.5 s before the click, the 3 s countdown, the 4 warm-ups, the first scored flares
    t_pl = (pl - (cd - 30)) / SRC
    paste(c, main.frame("g", n), FULL)
    click_hud(c, n, extra=(cd,))                   # the countdown starts on the bot's click: it lights, the run's count starts at 0
    words_line(c, ["ONE", "INPUT.", "NO", "TUTORIAL."], lt, 0.15, t_pl - 0.1)
    words_line(c, ["STAY", "IN", "THE", "RING."], lt, t_pl + 0.1, LEAD + CUE["amber"] - 0.05)
    words_line(c, ["CLICK", "WHEN", "AMBER*", "FLASHES."], lt, LEAD + CUE["amber"], LEAD + CUE["warmup"] - 0.1)
    words_line(c, ["4", "WARM-UPS,", "THEN", "IT", "COUNTS."], lt, LEAD + CUE["warmup"], LEAD + CUE["after"] - 0.1)
    words_line(c, ["CATCHES:", "BRIEFER.", "MISSES:", "LONGER."], lt, LEAD + CUE["after"], dur + 1)
    if lt < t_pl:
        text(c, (FULL[0] + FULL[2] - 10, FULL[1] + 40), "the bot's one click starts the run", "monor", 24, FINE, smooth((lt - 0.5) / 0.2), anchor="rs")
    footer(c, FOOT_MAIN)


def result_settled() -> int:
    return main_marks()["result"] + int(12.0 * SRC)


def map_zoom(lt, dur):
    """a slow drift while the map prints, the move onto the map box at "built", then a slow drift again"""
    t_push = LEAD + CUE["built"]
    u = ease_io((lt - t_push) / 1.6)
    drift = 0.05 * clamp(lt / t_push) + 0.06 * clamp((lt - t_push - 1.6) / max(0.1, dur - t_push - 1.6))
    return lerp(960, 712, u), lerp(540, 528, u), 1 + 0.371 * u + drift   # ends on the map box alone


def s_map(c, lt, dur):
    main = recs()[0]
    res = main_marks()["result"]
    n = min(res - 30 + int(round(lt * SRC)), result_settled())
    t_push = LEAD + CUE["built"]                     # "This run is a bot we built to miss the lower right."
    paste(c, main.frame("g", n), FULL, zoom=map_zoom(lt, dur))
    words_line(c, ["AFTER", "60", "SECONDS:", "THE", "FIELD", "MAP."], lt, LEAD + 0.05, LEAD + CUE["every"] - 0.05)
    words_line(c, ["EVERY", "SPOT", "CAUGHT:", "ITS", "BRIEFEST*", "FLARE.*"], lt, LEAD + CUE["every"], LEAD + CUE["missed"] - 0.05)
    words_line(c, ["AND", "EVERY", "SPOT", "NEVER", "CAUGHT."], lt, LEAD + CUE["missed"], t_push + 0.15)
    words_line(c, ["BUILT", "TO", "MISS", "THE", "LOWER^", "RIGHT.^"], lt, t_push + 0.2, LEAD + CUE["names"] - 0.05)
    words_line(c, ["THE", "MAP:", "LOWER^", "RIGHT,^", "3", "OF", "8."], lt, LEAD + CUE["names"], dur + 1)
    footer(c, FOOT_MAIN)


def calib_numbers() -> dict:
    txt = (ROOT / "bench/finding-calibration.md").read_text()
    hit = re.search(r"`blind-lower-right` names lower right in >= 60% \| ([\d.]+)%", txt).group(1)
    false = re.search(r"\*\*finding\.false_rate\*\* \(pooled over the 8 even-field profiles, ([\d,]+) runs\): ([\d.]+)%", txt)
    clicker = re.search(r"`clicker`: unranked, score withheld, in >= 95% \| ([\d.]+)% \(Unreliable (\d+)\)", txt)
    return dict(hit=float(hit), false_runs=false.group(1), false=float(false.group(2)), clicker=float(clicker.group(1)),
                clicker_n=int(clicker.group(2)))


EVEN_FIELD = ("novice", "median", "strong", "fatigue", "learning", "lapse", "hesitant", "double-clicker")
DOT_BASE = (0x4A, 0x4E, 0x48)


@lru_cache(maxsize=1)
def calib_rows() -> dict:
    """per-profile counts from the calibration table (runs; named / even / too few; named per corner LR LL UL UR),
    checked against the two headline numbers so a grid can never disagree with the figure printed above it"""
    txt = (ROOT / "bench/finding-calibration.md").read_text()
    rows: dict[str, dict] = {}
    for m in re.finditer(r"^\| `([a-z-]+)` \| ([\d,]+) \|(?:[^|]*\|){4} (\d+) / (\d+) / (\d+) \| ([\d ·]+)", txt, re.M):
        rows.setdefault(m.group(1), dict(runs=int(m.group(2).replace(",", "")), named=int(m.group(3)), even=int(m.group(4)),
                                         few=int(m.group(5)), corners=[int(x) for x in m.group(6).split("·")]))
    k = calib_numbers()
    blind = rows["blind-lower-right"]
    assert round(100 * blind["corners"][0] / blind["runs"], 2) == k["hit"], "grid and the hit rate disagree"
    named, runs = sum(rows[p]["named"] for p in EVEN_FIELD), sum(rows[p]["runs"] for p in EVEN_FIELD)
    assert f"{runs:,}" == k["false_runs"] and round(100 * named / runs, 2) == k["false"], "grids and the false rate disagree"
    return rows


@lru_cache(maxsize=1)
def calib_orders() -> list[np.ndarray]:
    rng = np.random.default_rng(SEED_MAIN)
    return [rng.permutation(3000) for _ in range(1 + len(EVEN_FIELD))]


def dot_grid(n: int, cols: int, pitch: int, dot: int, layers: list, alpha: float) -> Image.Image:
    """one square dot per run, row-major; later layers (cell indices, colour) paint over earlier ones"""
    rows = -(-n // cols)
    idx = np.zeros(rows * cols, np.uint8)
    idx[:n] = 1
    for j, (cells, _) in enumerate(layers):
        if len(cells):
            idx[cells] = 2 + j
    pal = np.array([(0, 0, 0, 0), DOT_BASE + (255,)] + [col + (255,) for _, col in layers], np.uint8)
    big = np.repeat(np.repeat(pal[idx].reshape(rows, cols, 4), pitch, 0), pitch, 1)
    cell = np.zeros((pitch, pitch), bool)
    cell[:dot, :dot] = True
    big[~np.tile(cell, (rows, cols))] = 0
    big[..., 3] = (big[..., 3].astype(np.float32) * clamp(alpha)).astype(np.uint8)
    return Image.fromarray(big, "RGBA")


@lru_cache(maxsize=1)
def blurred_map() -> Image.Image:
    im = recs()[0].frame("g", result_settled())
    return im.reduce(4).filter(ImageFilter.GaussianBlur(3)).resize((1920, 1080), Image.BILINEAR)


def held_map_bg(c, dim=0.32, zoom=None, sharp=0.0):
    paste(c, blurred_map(), FULL, dim=dim, zoom=zoom, border=False)
    if sharp > 0:                                    # the sharp map the viewer just saw, going soft
        c2 = c.copy()
        paste(c2, recs()[0].frame("g", result_settled()), FULL, dim=max(dim, sharp), zoom=zoom, border=False)
        c.paste(Image.blend(c, c2, sharp))


FOOT_CALIB = "chart of bench/finding-calibration.md · 3,000 runs per bot profile"


def s_calib(c, lt, dur):
    md = next(x["dur"] for x in timeline() if x["id"] == "map")
    mx, my, mz = map_zoom(md, md)                    # start where the map scene ended, then soften, re-centre and keep pushing
    u0 = smooth(lt / 0.6)
    held_map_bg(c, dim=0.2, zoom=(lerp(mx, 960, u0), lerp(my, 540, u0), lerp(mz, 1.0, u0) + 0.15 * lt / dur), sharp=1 - u0)
    k, rows, orders = calib_numbers(), calib_rows(), calib_orders()
    words_line(c, ["A", "CORNER", "IS", "NAMED", "ONLY", "WHEN"], lt, 0.45, 99, y=150, size=62)
    words_line(c, ["IT", "CLEARS", "A", "STATISTICAL", "SCREEN."], lt, LEAD + CUE["screen2"], 99, y=222, size=62)
    t1, t2 = LEAD + CUE["pct72"], LEAD + CUE["pct557"]   # "seventy-two point six" / "five point five seven"
    g1, g2 = LEAD + CUE["over3000"], LEAD + CUE["nobias"]  # "over three thousand runs" / "bots with no blind spot"
    f1 = ease_io(clamp((lt - g1 - 0.3) / max(0.5, t1 - g1 - 0.3)))   # the dots fill as the count runs, landing on the spoken number
    f2 = ease_io(clamp((lt - g2 - 0.3) / max(0.5, t2 - g2 - 0.3)))
    for (tx, val, dec, col, l1, l2, t_on, f) in (
            (560, k["hit"], 1, AMBER, "blind corner named", "bot built to miss the lower right · 3,000 runs", g1, f1),
            (1340, k["false"], 2, ALERT, "false call", f"8 bots with no blind spot · {k['false_runs']} runs", g2, f2)):
        u = (lt - t_on) / 0.35
        if u <= 0:
            continue
        a = smooth(u)
        rise = 18 * (1 - ease_out_back(u))
        text(c, (tx, 380 + rise), count_up(val, f, dec) + "%", "disp", 150, col, a, anchor="ms")
        text(c, (tx, 430 + rise), l1, "mono", 28, INK, a, anchor="ms")
        text(c, (tx, 466 + rise), l2, "monor", 22, MUTED, a, anchor="ms")
    # left: the blind bot, 3,000 runs, one dot each
    blind = rows["blind-lower-right"]
    hit, wrong = blind["corners"][0], blind["named"] - blind["corners"][0]
    a = smooth((lt - g1) / 0.4)
    if a > 0:
        o = orders[0]
        lay = [(o[:round(hit * f1)], AMBER)] + ([(o[hit:hit + wrong], ALERT)] if f1 >= 0.999 else [])
        im = dot_grid(blind["runs"], 60, 6, 4, lay, a)
        c.paste(im, (560 - im.width // 2, 505), im)
        text(c, (560, 842), f"1 dot = 1 run · amber: lower right named ({hit:,})", "monor", 26, MUTED, a, anchor="ms")
        text(c, (560, 872), f"grey: no corner named ({blind['even']:,}) · red: a wrong corner ({wrong})", "monor", 26, MUTED, a, anchor="ms")
    # right: the eight bots with no blind spot, 3,000 runs each
    a = smooth((lt - (t1 + 1.3)) / 0.4)
    if a > 0:
        x0 = 1340 - (4 * 180 + 3 * 14) // 2
        for j, prof in enumerate(EVEN_FIELD):
            r = rows[prof]
            gx, gy = x0 + (j % 4) * 194, 505 + (j // 4) * 182
            im = dot_grid(r["runs"], 60, 3, 2, [(orders[1 + j][:round(r["named"] * f2)], ALERT)], a)
            c.paste(im, (gx, gy), im)
        named = sum(rows[p]["named"] for p in EVEN_FIELD)
        text(c, (1340, 906), f"1 dot = 1 run · red: a corner named anyway ({named:,})", "monor", 26, MUTED, a, anchor="ms")
    footer(c, FOOT_CALIB, tag="BOT RUNS")


def s_spam(c, lt, dur):
    spam = recs()[1]
    res = spam.mark("Result")
    n = res + 72 - int(round((LEAD + CUE["stamped"] + 0.2) * SRC)) + int(round(lt * SRC))
    t_st = LEAD + CUE["stamped"] + 0.3
    zp = 1 + 0.03 * ease_io(clamp((lt - t_st) / max(0.5, dur - t_st)))
    paste(c, spam.frame("g", n), FULL, zoom=(960, 540, zp) if zp > 1.0005 else None)
    k = calib_numbers()
    t_all = LEAD + CUE["every3000"]                  # "Every one of three thousand button-masher runs was."
    words_line(c, ["STAMPED,", "NOT", "RANKED."], lt, LEAD + CUE["stamped"] + 0.5, t_all - 0.05)
    words_line(c, ["ALL", f"{k['clicker_n']:,}*", "MASHER", "RUNS:", "STAMPED."], lt, t_all, dur + 1)
    if lt < t_all:
        footer(c, FOOT_SPAM)
    else:
        footer(c, f"bench/finding-calibration.md: clicker bot, {k['clicker_n']:,} runs, {k['clicker']:.2f}% unranked", tag="BOT RUNS")


def s_board(c, lt, dur):
    main = recs()[0]
    mk = main_marks()
    pl, just_in = mk["playing"], mk["just_in"]
    t_grow = LEAD + CUE["today"] - 0.6
    if lt < t_grow + 0.5:
        n = pl + int(round(BOARD_T0 * SRC)) + int(round(lt * SRC))
        u = ease_io((lt - t_grow) / 0.5)
        prect = lerp_rect(SPLIT_PLAY, OFF_LEFT, u)
        brect = lerp_rect(SPLIT_BOARD, FULL, u)
        paste(c, main.frame("g", n), prect)
        paste(c, main.frame("b", n), brect)
        a = smooth(lt / 0.3) * (1 - smooth((lt - (t_grow - 0.2)) / 0.2))
        text(c, (SPLIT_PLAY[0], SPLIT_PLAY[1] - 18), "PLAY SCREEN", "mono", 22, MUTED, a)
        text(c, (SPLIT_BOARD[0], SPLIT_BOARD[1] - 18), "SECOND SCREEN · SAME PROCESS · NO NETWORK", "mono", 22, MUTED, a)
        push(c, 1 + 0.035 * smooth(lt / max(0.5, t_grow)) * (1 - u), 960, 500)
        words_line(c, ["FOR", "THE", "LINE:", "BEAT", f"{board_top()}.*"], lt, LEAD + 0.1, LEAD + CUE["paints"] - 0.1)
        words_line(c, ["PAINTED", "10", "SECONDS", "LATE."], lt, LEAD + CUE["paints"], t_grow - 0.1)
    else:
        # the finished run held on the second screen (JUST IN), then the row on today's board
        n = just_in - 30 + int(round((lt - t_grow - 0.5) * SRC))
        paste(c, main.frame("b", n), FULL)
        if lt < t_grow + 0.75:
            a = 1 - smooth((lt - t_grow - 0.5) / 0.25)
            c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.6 * a))
        a = smooth((lt - t_grow - 0.8) / 0.3)         # the play window at the same moment: its result, then its auto-reset to attract
        if a > 0:
            pr = (FULL[0] + 24, 640, 384, 216)                 # under row 7, above the board's own footer line
            paste(c, main.frame("g", n), pr, dim=a)
            text(c, (pr[0], pr[1] - 12), "PLAY SCREEN, SAME MOMENT · AUTO-RESET TO ATTRACT", "mono", 20, MUTED, a)
        words_line(c, ["TWO", "WINDOWS.", "ONE", "PROCESS."], lt, LEAD + CUE["windows"], LEAD + CUE["recorded"] - 0.05)
        words_line(c, ["RECORDED", "WITH", "NETWORKING", "BLOCKED."], lt, LEAD + CUE["recorded"], dur + 1)
    footer(c, FOOT_BOARD)


@lru_cache(maxsize=1)
def board_top() -> int:
    """today's best on the recorded board: the highest ranked score in the take's day file"""
    best = 0
    for p in sorted((RAW / "main/data").glob("day-*.jsonl")):
        for ln in p.read_text().splitlines():
            e = json.loads(ln)
            if e.get("ranked", True):
                best = max(best, int(e["score"]))
    return best


def crash_layout(t_kill, gap):
    return t_kill, t_kill + gap


def s_crash(c, lt, dur):
    _, _, c1, c2 = recs()
    f = crash_facts()
    t_kill = 3.0
    gap = max(0.4, f["relaunch"])
    t_back = t_kill + gap
    if lt < t_kill:
        n = c1.last - int(round((t_kill - lt) * SRC))
        paste(c, c1.frame("g", n), SPLIT_PLAY)
        paste(c, c1.frame("b", n), SPLIT_BOARD)
        text(c, (SPLIT_PLAY[0], SPLIT_PLAY[1] - 18), "PLAY SCREEN · MID-RUN", "mono", 22, MUTED, 1)
        text(c, (SPLIT_BOARD[0], SPLIT_BOARD[1] - 18), "SECOND SCREEN · TODAY'S BOARD", "mono", 22, MUTED, 1)
    elif lt >= t_back:
        n = c2.first + int(round((lt - t_back) * SRC))
        paste(c, c2.frame("g", n), SPLIT_PLAY)
        paste(c, c2.frame("b", n), SPLIT_BOARD)
        text(c, (SPLIT_PLAY[0], SPLIT_PLAY[1] - 18), "RELAUNCHED BY THE WATCHDOG", "mono", 22, AMBER, 1)
        text(c, (SPLIT_BOARD[0], SPLIT_BOARD[1] - 18), "SECOND SCREEN · RELOADED FROM DISK", "mono", 22, MUTED, 1)
    else:                                            # both windows went with the process: their outlines, and what is happening
        d = ImageDraw.Draw(c)
        for (x, y, w, h) in (SPLIT_PLAY, SPLIT_BOARD):
            d.rectangle([x - 1, y - 1, x + w, y + h], outline=RULE, width=2)
        a = smooth((lt - t_kill) / 0.15)
        dots = "." * (1 + int((lt - t_kill) * 2) % 3)
        text(c, (SPLIT_PLAY[0] + SPLIT_PLAY[2] / 2, SPLIT_PLAY[1] + SPLIT_PLAY[3] / 2 + 18), "PROCESS KILLED", "disp", 58, ALERT, a, anchor="ms")
        text(c, (SPLIT_BOARD[0] + SPLIT_BOARD[2] / 2, SPLIT_BOARD[1] + SPLIT_BOARD[3] / 2 + 18), "WATCHDOG RELAUNCHING" + dots, "disp", 58, AMBER, a, anchor="ms")
        text(c, (SPLIT_PLAY[0], SPLIT_PLAY[1] - 18), "PLAY SCREEN · GONE", "mono", 22, MUTED, 1)
        text(c, (SPLIT_BOARD[0], SPLIT_BOARD[1] - 18), "SECOND SCREEN · GONE WITH IT (ONE PROCESS)", "mono", 22, MUTED, 1)
    # the terminal: what was typed and what the watchdog and the store printed (verbatim from this take's logs)
    tx, ty = 64, 860
    lines = [(t_kill - 0.6, f"$ kill -9 {f['pid']}", INK), (t_kill + 0.05, f["exited"], AMBER)]
    if f["store"]:
        lines.append((t_back + 0.4, f["store"][:118], MUTED))
    d = ImageDraw.Draw(c)
    d.rectangle([tx - 16, ty - 44, W - 48, ty + 92], fill=(0x0A, 0x0B, 0x0A), outline=RULE, width=1)
    for i, (t_on, s, col) in enumerate(lines):
        if lt < t_on:
            continue
        shown = s[: max(1, int((lt - t_on) * 90))] if i == 0 else s
        text(c, (tx, ty + i * 40), shown, "mono", 25, col, smooth((lt - t_on) / 0.12))
    if t_kill <= lt:
        timer = min(lt - t_kill, gap)
        col = AMBER if lt >= t_back else INK
        text(c, (W - 70, ty - 6), f"{timer:4.2f} s", "mono", 40, col, 1, anchor="rs")
        text(c, (W - 70, ty + 34), "kill -9 → first frame saved", "monor", 21, FINE, 1, anchor="rs")
    words_line(c, ["BACK", "IN", f"{f['relaunch']:.2f}*", "SECONDS.", "BOARD", "INTACT."], lt, t_back + 0.6, dur + 1, y=120)
    footer(c, FOOT_CRASH)


def soak_numbers() -> dict:
    s = (ROOT / "bench/soak-summary.md").read_text()
    h3 = re.search(r"\*\*H3\*\*: ([\d.]+) hours, (\d+) sessions", s)
    m6 = re.search(r"M6 frame work \| \*\*FAIL \(H3: p95 ([\d.]+) ms > (\d+)", s)
    h2 = (ROOT / "bench/soak-h2-p4b-summary.txt").read_text()
    match = re.search(r"BOT MATCH (\d+) / MISMATCH (\d+)", h2)
    walk = re.search(r"\((\d+) recorded runs \+ (\d+) aborted walk-aways\)", h2)
    assert walk.group(1) == match.group(1) and match.group(2) == "0", "every recorded run must match"
    return dict(h3_hours=h3.group(1), h3_sessions=h3.group(2), m6_p95=m6.group(1), m6_limit=m6.group(2),
                h2_match=match.group(1), h2_mismatch=match.group(2), h2_walk=walk.group(2))


def s_numbers(c, lt, dur):
    k = soak_numbers()
    text(c, (160, 170), "THE NUMBERS ARE IN THE REPO", "disp", 72, INK, smooth(lt / 0.4))
    text(c, (160, 214), "bench/ · every session was played by a bot · amended criteria are shown beside the original verdicts",
         "monor", 24, MUTED, smooth((lt - 0.2) / 0.4))
    hours = k["h3_hours"]
    rows = [  # (on, value to count to or None, decimals, suffix, label if no count, description, source, colour)
        (LEAD + CUE["h1"], 1000, 0, "", None, "bot sessions on the logic core", "bench/soak-h1-summary.txt · run on cfe2e64, before the booth fixes", INK),
        (LEAD + CUE["h2"], 1000, 0, "", None, f"sessions on the real scene, headless · all {k['h2_match']} finished runs match the core",
         f"bench/soak-h2-p4b-summary.txt · re-run on fc11832 · the other {k['h2_walk']} were walk-aways", INK),
        (LEAD + CUE["h3"], float(hours), len(hours.split(".")[1]) if "." in hours else 0, " h", None,
         f"real time, both windows · {k['h3_sessions']} sessions", "bench/soak-h3-summary.txt · run on ba13e0f, before the booth fixes", INK),
        (LEAD + CUE["amended"], 3, 0, "", None, "metrics amended after the first run (M1, M3, M5)", "bench/soak-summary.md", MUTED),
        (LEAD + CUE["fail"], None, 0, "", "FAIL", f"frame work under load · p95 {k['m6_p95']} ms, limit {k['m6_limit']} ms, not amended",
         "bench/soak-summary.md", ALERT),
    ]
    for i, (t_on, val, dec, suf, label, desc, src, col) in enumerate(rows):
        u = (lt - t_on) / 0.3
        if u <= 0:                                   # waiting for its line: a ghost of the row
            g = 0.2 * smooth((lt - 0.4 - i * 0.08) / 0.3)
            y = 350 + i * 118
            text(c, (160, y + 50), "—", "disp", 96, MUTED, g)
            text(c, (520, y + 16), desc, "body", 36, INK, g)
            text(c, (520, y + 56), src, "monor", 22, MUTED, g)
            ImageDraw.Draw(c).line([(160, y + 78), (W - 160, y + 78)], fill=RULE, width=1)
            continue
        a = smooth(u)
        y = 350 + i * 118
        dx = 30 * (1 - ease_out_back(u))
        big = label if val is None else count_up(val, ease_io((lt - t_on) / 0.7), dec) + suf
        text(c, (160 + dx, y + 50), big, "disp", 96, col, a)
        text(c, (520 + dx, y + 16), desc, "body", 36, INK if col != ALERT else ALERT, a)
        text(c, (520 + dx, y + 56), src, "monor", 22, MUTED, a)
        ImageDraw.Draw(c).line([(160, y + 78), (W - 160, y + 78)], fill=RULE, width=1)
    push(c, 1 + 0.04 * lt / dur, 960, 560)


def j3_diff() -> list[str]:
    out = subprocess.run(["git", "-C", str(ROOT), "show", "2c0c3d4", "--", "src/Glance.Core/LeaderboardStore.cs"],
                         capture_output=True, text=True).stdout.splitlines()
    hunk, lines = False, []
    for ln in out:
        if ln.startswith("@@"):
            if hunk:
                break
            hunk = True
            continue
        if hunk and (ln.startswith("+") or ln.startswith("-")):
            lines.append(ln[0] + " " + ln[1:][8:] if ln[1:9] == " " * 8 else ln)
    return lines[:9]


J3_PICK = (  # (sign in the diff, text that must be on that diff line, sign shown, text shown); "…" rows: lines skipped here
    ("-", "using var stream = new FileStream(path, FileMode.Append,", "-", "using var stream = new FileStream(path, FileMode.Append, …)"),
    ("+", "using var stream = new FileStream(path, FileMode.OpenOrCreate,", "+", "using var stream = new FileStream(path, FileMode.OpenOrCreate, …)"),
    ("+", "// a crash can leave an unterminated tail; end it first so the new line never glues onto it", "+",
     "// a crash can leave an unterminated tail; end it first"),
    ("+", "end it first so the new line never glues onto it", " ", "//    so the new line never glues onto it"),
    ("…", None, " ", "… {n} lines not shown"),
    ("+", "needsNewline = stream.ReadByte() != '\\n';", "+", "    needsNewline = stream.ReadByte() != '\\n';"),
    ("…", None, " ", "… {n} lines not shown"),
    ("+", "if (needsNewline) { stream.WriteByte((byte)'\\n'); }", "+", "if (needsNewline) { stream.WriteByte((byte)'\\n'); }"))


@lru_cache(maxsize=1)
def j3_excerpt() -> list[str]:
    """the real 2c0c3d4 diff: each picked line must exist in it with that sign; a "…" row says how many diff lines it skips"""
    diff = j3_diff_all()
    idx = []
    for sign, needle, _, _ in J3_PICK:
        if sign == "…":
            idx.append(None)
            continue
        hits = [i for i, ln in enumerate(diff) if ln.startswith(sign) and needle in ln]
        assert hits, f"not in 2c0c3d4: {needle}"
        idx.append(hits[0])
    out = []
    for j, (sign, _, shown_sign, shown) in enumerate(J3_PICK):
        if sign == "…":
            n = idx[j + 1] - idx[j - 1] - 1
            assert n > 0, "nothing skipped"
            shown = shown.format(n=n)
        out.append(f"{shown_sign} {shown}")
    return out


def j3_findings() -> list[str]:
    """the three J3 tests' own finding text, from the Skip reasons that 2c0c3d4 removed"""
    out = subprocess.run(["git", "-C", str(ROOT), "show", "2c0c3d4", "--", "tests/Glance.Core.Tests/LeaderboardCrashSafetyTests.cs"],
                         capture_output=True, text=True).stdout
    found = re.findall(r'^-\s*\[Fact\(Skip = "J3 finding: (.+?)"\)\]', out, re.M)
    assert len(found) == 3, found
    return found


def j3_diff_all() -> list[str]:
    out = subprocess.run(["git", "-C", str(ROOT), "show", "2c0c3d4", "--", "src/Glance.Core/LeaderboardStore.cs"],
                         capture_output=True, text=True).stdout.splitlines()
    return [ln for ln in out if ln[:1] in "+-" and not ln.startswith(("+++", "---"))]


def j6_fixes() -> list[str]:
    subj = subprocess.run(["git", "-C", str(ROOT), "log", "-1", "--format=%s", "0e085a4"], capture_output=True, text=True).stdout.strip()
    return [x.strip() for x in subj.split(":", 2)[-1].split(",") if x.strip()][:5]


def s_junie(c, lt, dur):
    main = recs()[0]
    pa, pb, pc, pd = 0.35, LEAD + CUE["j6"], LEAD + CUE["j4"], LEAD + CUE["claude"]
    out = 1 - smooth((lt - pd) / 0.3)
    text(c, (120, 172), "JETBRAINS", "disp", 64, MUTED, smooth(lt / 0.3) * out)
    text(c, (120, 318), "JUNIE", "disp", 132, INK, smooth((lt - 0.08) / 0.3) * out)
    text(c, (120, 362), "Junie CLI 26.11.4 · 5 real tasks", "monor", 24, MUTED, smooth((lt - 0.2) / 0.3) * out)
    x0 = 640

    def panel_alpha(t0, t1):
        return smooth((lt - t0) / 0.12) * (1 - smooth((lt - (t1 - 0.12)) / 0.12))

    a = panel_alpha(pa, pb)
    if a > 0:
        text(c, (x0, 196), "JUNIE'S TESTS CAUGHT JUNIE'S BUGS", "disp", 76, INK, a)
        text(c, (x0, 244), "J3 · crash-safety tests for the store Junie wrote in J1", "monor", 26, MUTED, a)
        t_n, t_b, t_c = LEAD + CUE["j3"], LEAD + CUE["j3bugs"], LEAD + CUE["j3code"]   # "Three of its" / "exposed bugs" / "in store code"
        text(c, (x0, 284), "31 cases: 28 passed, 3 failed on 2 store bugs · fixed in 2c0c3d4", "mono", 27, AMBER, a * smooth((lt - t_n) / 0.25))
        text(c, (x0, 336), "the 3 tests Junie wrote that failed, skipped as findings, switched back on in 2c0c3d4:", "monor", 22, MUTED,
             a * smooth((lt - t_b) / 0.25))
        for i, fnd in enumerate(j3_findings()):
            text(c, (x0, 382 + i * 42), "·  " + fnd, "body", 27, INK, a * smooth((lt - t_b - 0.2 - i * 0.3) / 0.25))
        rows = j3_excerpt()
        ab = a * smooth((lt - t_c) / 0.25)
        if ab > 0:
            bh = 46 + len(rows) * 40 + 12
            box = Image.new("RGB", (W - 80 - (x0 - 24), bh), (0x0A, 0x0B, 0x0A))
            c.paste(Image.blend(c.crop((x0 - 24, 504, W - 80, 504 + bh)), box, ab), (x0 - 24, 504))
            ImageDraw.Draw(c).rectangle([x0 - 24, 504, W - 80, 504 + bh], outline=RULE)
            text(c, (x0, 536), "LeaderboardStore.cs · append after a torn tail (excerpt of 2c0c3d4)", "monor", 22, MUTED, ab)
            for i, ln in enumerate(rows):
                col = ALERT if ln.startswith("-") else MUTED if ln.lstrip().startswith("…") else (0x7F, 0xC8, 0x8E)
                text(c, (x0, 580 + i * 40), ln, "monor", 26, col, ab * smooth((lt - t_c - 0.2 - i * 0.1) / 0.2))
    a = panel_alpha(pb, pc)
    if a > 0:
        text(c, (x0, 190), "J6 · read-only audit for booth hazards", "mono", 30, INK, a)
        text(c, (x0, 232), "each finding checked against the code · 5 fixes in 0e085a4", "monor", 25, AMBER, a)
        w1 = font("disp", 150).getlength("49.3 µs")
        text(c, (x0, 420), "49.3 µs", "disp", 150, MUTED, a)
        d = ImageDraw.Draw(c)
        ax = x0 + w1 + 34
        d.line([(ax, 368), (ax + 70, 368)], fill=AMBER, width=6)
        d.polygon([(ax + 86, 368), (ax + 62, 352), (ax + 62, 384)], fill=AMBER)
        text(c, (ax + 120, 420), "2.0 µs", "disp", 150, INK, a)
        text(c, (x0, 470), "BestToday per call at 1,000 entries, as fixed in 0e085a4 · bench/besttoday-p1f.txt", "monor", 22, MUTED, a)
        for i, fx in enumerate(j6_fixes()):
            text(c, (x0, 560 + i * 46), "·  " + fx, "body", 30, INK, a * smooth((lt - pb - 0.4 - i * 0.25) / 0.25))
    a = panel_alpha(pc, pd)
    if a > 0:
        text(c, (x0, 190), "J4 · LiveMapQueue: 10 s delay, 8 s hold", "mono", 30, INK, a)
        text(c, (x0, 232), "163-line class · 22 test methods · times the second screen's live map", "monor", 25, AMBER, a)
        mk = main_marks()
        n = mk["playing"] + 34 * SRC + int(round((lt - pc) * SRC))
        im = main.frame("b", n)
        if im is not None:
            paste(c, im, (x0, 280, 1040, 585), dim=a)
            text(c, (x0, 900), f"inset: the second screen of the bot run (seed {SEED_MAIN})", "monor", 21, FINE, a)
    a = smooth((lt - pd) / 0.3)
    if a > 0:                                        # over the game: most of the code came from a tool that is not JetBrains'
        n = main_marks()["playing"] + int(round((CLAUDE_T0 + lt - pd) * SRC))
        paste(c, main.frame("g", n), FULL, dim=0.55 * a)
        lay = layer()
        ImageDraw.Draw(lay).rectangle([FULL[0], 700, FULL[0] + FULL[2], 905], fill=BG + (int(225 * a),))
        over(c, lay)
        text(c, (FULL[0] + 48, 790), "MOST OF THE CODE: CLAUDE CODE", "disp", 84, INK, a)
        text(c, (FULL[0] + 48, 840), "not a JetBrains tool", "mono", 28, AMBER, a)
        text(c, (FULL[0] + 48, 880), "docs/JUNIE-LOG.md: each task, and where Junie was wrong", "monor", 25, MUTED, a)
    push(c, 1 + 0.03 * lt / dur, 960, 540)
    if a > 0:
        footer(c, FOOT_MAIN)


def s_end(c, lt, dur):
    main = recs()[0]
    im = main.frame("g", result_settled())
    paste(c, im, (64, 190, 1040, 585), dim=smooth(lt / 0.5))
    text(c, (64, 172), f"FIELD MAP · BOT RUN · SEED {SEED_MAIN}", "mono", 20, MUTED, smooth(lt / 0.5))
    x = 1200
    text(c, (x, 350), "GLANCE", "disp", 190, INK, smooth((lt - 0.15) / 0.4))
    text(c, (x, 404), "60 seconds · one input · booth game", "mono", 26, AMBER, smooth((lt - 0.25) / 0.4))
    text(c, (x, 470), "Which corner do you", "body", 44, INK, smooth((lt - 0.35) / 0.4))
    text(c, (x, 522), "notice least?", "body", 44, INK, smooth((lt - 0.45) / 0.4))
    text(c, (x, 610), "github.com/edycutjong/glance", "mono", 30, INK, smooth((lt - 0.8) / 0.4))
    text(c, (x, 662), "try the edge: 4 flares in your browser", "monor", 24, MUTED, smooth((lt - 0.9) / 0.4))
    text(c, (x, 700), "edycutjong.github.io/glance", "mono", 30, INK, smooth((lt - 0.95) / 0.4))
    text(c, (x, 774), "Godot 4 · C# · offline · MIT", "monor", 24, MUTED, smooth((lt - 1.0) / 0.4))
    text(c, (W / 2, 960), "made for the Cloud9 x JetBrains hackathon", "monor", 24, FINE, smooth((lt - 1.2) / 0.4), anchor="ms")
    if lt > dur - 0.8:
        c.paste(Image.blend(c, Image.new("RGB", c.size, BG), smooth((lt - (dur - 0.8)) / 0.8)))


# ------------------------------------------------------------------ the cut
@lru_cache(maxsize=1)
def timeline() -> list[dict]:
    """scene order, lengths from the VO clips; VO starts LEAD after the scene starts"""
    f = crash_facts()
    scenes = [dict(id="hook", dur=round(hook_times()["end"], 3), vo=None, fn=s_hook)]
    plan = [("premise", "vo01_premise", s_premise, 0.0), ("play", "vo02_play", s_play, 0.0), ("map", "vo03_map", s_map, 0.0),
            ("calib", "vo04_screen", s_calib, 0.0), ("spam", "vo05_spam", s_spam, 0.0), ("board", "vo06_board", s_board, 0.0),
            ("crash", "vo07_crash", s_crash, 0.0), ("numbers", "vo08_evidence", s_numbers, 0.0), ("junie", "vo09_junie", s_junie, 0.0),
            ("end", "vo10_end", s_end, 0.0)]
    for sid, slug, fn, extra_lead in plan:
        d = vo_dur(slug)
        dur = extra_lead + LEAD + d + TAIL
        if sid == "crash":
            dur = max(dur, 3.0 + max(0.4, f["relaunch"]) + 5.0)
        if sid == "end":
            dur = max(dur, 5.5)
        scenes.append(dict(id=sid, dur=round(dur, 3), vo=[slug, round(extra_lead + LEAD, 3)], fn=fn))
    t = 0.0
    for s in scenes:
        s["t0"] = round(t, 3)
        t += s["dur"]
        s["t1"] = round(t, 3)
    return scenes


def scene_frame(s: dict, lt: float) -> Image.Image:
    c = Image.new("RGB", (W, H), BG)
    if s["fn"] is s_hook:
        s_hook(c, max(0.0, lt))
    else:
        s["fn"](c, max(0.0, lt), s["dur"])
    return c


def frame_at(t: float, scenes: list[dict]) -> Image.Image:
    i = next((k for k, s in enumerate(scenes) if s["t0"] <= t < s["t1"]), len(scenes) - 1)
    s = scenes[i]
    im = scene_frame(s, t - s["t0"])
    if i + 1 < len(scenes) and t > s["t1"] - XF:
        nxt = scene_frame(scenes[i + 1], 0.0)
        u = (t - (s["t1"] - XF)) / XF
        if s["id"] == "spam":                        # a dip to black between the staged masher and the real board
            bg = Image.new("RGB", im.size, BG)
            im = Image.blend(im, bg, smooth(u * 2)) if u < 0.5 else Image.blend(bg, nxt, smooth(u * 2 - 1))
        else:
            im = Image.blend(im, nxt, smooth(u))
    return im


def _render(args):
    n, out = args
    scenes = timeline()
    try:
        im = frame_at(n / FPS, scenes)
    except (KeyError, IndexError, OSError) as e:   # a take still being recorded: left for the next pass
        print(f"skip frame {n}: {type(e).__name__} {e}", file=sys.stderr)
        return -1
    im.save(out / f"{n:05d}.png", compress_level=1)
    return n


def main():
    out = Path(sys.argv[3])
    mode = sys.argv[4]
    out.mkdir(parents=True, exist_ok=True)
    scenes = timeline()
    total = scenes[-1]["t1"]
    (out / "scenes.json").write_text(json.dumps([dict(id=s["id"], dur=s["dur"], vo=s["vo"]) for s in scenes], indent=1) + "\n")
    (out / "timeline.json").write_text(json.dumps([{k: v for k, v in s.items() if k != "fn"} for s in scenes], indent=1) + "\n")
    print("SCENES " + " ".join(f"{s['id']}@{s['t0']:.2f}+{s['dur']:.2f}" for s in scenes) + f" TOTAL {total:.2f} s")
    print(f"HOOK flares={len(hook_flares())} " + " ".join(f"{e['t']}s({e['x']:.0f},{e['y']:.0f})" for e in hook_flares()))
    if mode == "stills":
        (out / "stills").mkdir(exist_ok=True)
        for t in map(float, sys.argv[5:]):
            frame_at(t, scenes).save(out / "stills" / f"t{t:06.2f}.png")
        return
    if mode == "frames":
        fr = out / "frames"
        fr.mkdir(exist_ok=True)
        n_total = int(math.ceil(total * FPS))
        todo = [(n, fr) for n in range(n_total) if not (fr / f"{n:05d}.png").exists()]
        with Pool(int(sys.argv[5]) if len(sys.argv) > 5 else 6) as pool:
            for k, _ in enumerate(pool.imap_unordered(_render, todo, chunksize=8)):
                if k % 600 == 0:
                    print(f"frames {k}/{len(todo)}", flush=True)
        print(f"FRAMES {n_total} ({total:.2f} s at {FPS} fps) in {fr}")
        return
    if mode == "audio":
        mix_audio(scenes, out)


# ------------------------------------------------------------------ audio
SR = 48000


def read_wav(p: Path) -> np.ndarray:
    with wave.open(str(p)) as w:
        ch, sw, sr = w.getnchannels(), w.getsampwidth(), w.getframerate()
        raw = w.readframes(w.getnframes())
    a = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768
    a = a.reshape(-1, ch)
    if ch == 1:
        a = np.repeat(a, 2, axis=1)
    if sr != SR:
        idx = np.arange(0, len(a), sr / SR)
        a = np.stack([np.interp(idx, np.arange(len(a)), a[:, k]) for k in range(2)], axis=1).astype(np.float32)
    return a


def decode(p: Path) -> np.ndarray:
    tmp = p.with_suffix(".dec.wav")
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(p), "-ar", str(SR), "-ac", "2", "-c:a", "pcm_s16le", str(tmp)], check=True)
    a = read_wav(tmp)
    tmp.unlink()
    return a


def place(dst, src, t, gain=1.0, fade_in=0.0, fade_out=0.0):
    i0 = int(round(t * SR))
    if i0 >= len(dst):
        return
    s = src[: len(dst) - i0].copy() * gain
    n = len(s)
    if fade_in > 0:
        k = min(n, int(fade_in * SR))
        s[:k] *= np.linspace(0, 1, k)[:, None]
    if fade_out > 0:
        k = min(n, int(fade_out * SR))
        s[n - k:] *= np.linspace(1, 0, k)[:, None]
    dst[i0:i0 + n] += s


def game_clip(take: str, src_frame: float, seconds: float) -> np.ndarray:
    """the game's own sound for recorded frame src_frame onward (offset = Movie Maker frame - recorder frame)"""
    a = read_wav_cached(take)
    off = main_marks()["offset"] if take == "main" else spam_offset()
    i0 = int(round((src_frame + off) / SRC * SR))
    i0 = max(0, i0)
    return a[i0:i0 + int(seconds * SR)]


@lru_cache(maxsize=4)
def read_wav_cached(take: str) -> np.ndarray:
    return read_wav(RAW / take / "movie/session.wav")


@lru_cache(maxsize=1)
def spam_offset() -> int:
    sys.path.insert(0, str(ROOT / "scripts"))
    from broll_marks import offset_at  # measured the same way as the main take's offset
    spam = recs()[1]
    # frames that change from one to the next: the countdown digits and the stamp landing (a static frame matches any offset)
    pts = [spam.mark("Countdown") + 58, spam.mark("Countdown") + 118, spam.mark("Result") + 70]
    res = [offset_at(spam.rec, RAW / "spam/movie/session.avi", n) for n in pts]
    print("SPAM offset checks " + " ".join(f"{o} (margin x{r:.1f})" for o, r in res), file=sys.stderr)
    offs = [o for o, _ in res]
    if len(set(offs)) != 1:
        sys.exit(f"spam offset checks disagree: {offs}")
    return offs[0]


def mix_audio(scenes, out: Path):
    total = scenes[-1]["t1"]
    n = int(math.ceil(total * SR)) + SR
    game = np.zeros((n, 2), np.float32)
    vo = np.zeros((n, 2), np.float32)
    S = {s["id"]: s for s in scenes}
    mk = main_marks()
    # the game's own sound under its own footage
    h = S["hook"]
    place(game, game_clip("main", hook_start(), HOOK_FREEZE + 0.6), h["t0"], 1.0, 0.05, 0.6)
    p = S["play"]
    place(game, game_clip("main", mk["countdown"] - 30, p["dur"]), p["t0"], 0.9, 0.2, 0.3)
    m = S["map"]
    place(game, game_clip("main", mk["result"] - 30, min(m["dur"], 12.5)), m["t0"], 0.9, 0.1, 0.6)
    sp = S["spam"]
    s0 = recs()[1].mark("Result") + 72 - int(round((LEAD + CUE["stamped"] + 0.2) * SRC))
    t_dots = LEAD + CUE["stamped"] + 0.9               # after the stamp the print-head's dot cues would sit on the words
    place(game, game_clip("spam", s0, t_dots + 0.2), sp["t0"], 0.9, 0.1, 0.2)
    place(game, game_clip("spam", s0 + t_dots * SRC, sp["dur"] - t_dots), sp["t0"] + t_dots, 0.2, 0.2, 0.4)
    b = S["board"]
    place(game, game_clip("main", mk["playing"] + int(round(BOARD_T0 * SRC)), 7.3), b["t0"], 0.6, 0.15, 0.4)
    # the game's own cue set (--dump-sfx) for edit moments: one soft tick per hook mark
    cues = DEMO / "work/sfx"
    if (cues / "Dot00.wav").exists():
        for i, _ in enumerate(hook_flares()):          # the Field Map's own dot cues, one per mark, rising like a count
            place(game, read_wav(cues / f"Dot{i % 12:02d}.wav"), h["t0"] + HOOK_FREEZE + HOOK_MARKS + i * HOOK_STEP, 0.5)
        ht = hook_times()
        place(game, read_wav(cues / "Dot05.wav"), h["t0"] + ht["brief"], 0.5)          # into the replays
        place(game, read_wav(cues / "Dot08.wav"), h["t0"] + ht["mini"], 0.5)
        place(game, read_wav(cues / "RingLost.wav"), h["t0"] + ht["miss"], 0.35)       # the bot missed both
        place(game, read_wav(cues / "RunEnd.wav"), h["t0"] + ht["ff"], 0.55)           # the jump to the run's end
        c = S["calib"]                                 # the stamp cue as each calibration number lands
        for cue in ("pct72", "pct557"):
            place(game, read_wav(cues / "Stamp.wav"), c["t0"] + LEAD + CUE[cue] - 0.05, 0.45)
        nb = S["numbers"]                              # a count cue per evidence row
        for cue in ("h1", "h2", "h3", "amended", "fail"):
            place(game, read_wav(cues / "Count.wav"), nb["t0"] + LEAD + CUE[cue], 0.3)
    for s in scenes:
        if s["vo"]:
            slug, off = s["vo"]
            place(vo, decode(DEMO / "audio" / f"{slug}.mp3"), s["t0"] + off, 1.0)
    # the voice leads: a side-chain from the VO envelope ducks the game's sound by half and the bed by 55 %
    env = np.abs(vo).max(axis=1)
    k = int(0.25 * SR)
    voice = np.clip(np.convolve(env, np.ones(k) / k, mode="same") / 0.05, 0, 1)
    game *= (1 - 0.5 * voice)[:, None]
    # bed: our own earlier Suno generation, entering softly on the hook's hold (no dead air), ducked under the voice
    bed = np.zeros((n, 2), np.float32)
    bp = DEMO / "audio/background.mp3"
    if bp.exists():
        src = decode(bp)
        t_bed = S["hook"]["t0"]                       # from the first frame: under the live clip at half, full from the freeze
        reps = int(math.ceil((n - t_bed * SR) / len(src))) + 1
        place(bed, np.concatenate([src] * reps), t_bed, 0.16, 1.5, 2.5)
        k0, k1 = int(HOOK_FREEZE * SR), int((HOOK_FREEZE + 0.6) * SR)
        g = np.ones(n, np.float32)
        g[:k0], g[k0:k1] = 0.5, np.linspace(0.5, 1.0, k1 - k0)
        bed *= g[:, None]
        bed *= (1 - 0.55 * voice)[:, None]
    mix = game + vo + bed
    pk = float(np.abs(mix).max())
    if pk > 0.98:
        mix *= 0.98 / pk
    with wave.open(str(out / "mix.wav"), "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(SR)
        w.writeframes((np.clip(mix[: int(math.ceil(total * SR))], -1, 1) * 32767).astype(np.int16).tobytes())
    print(f"AUDIO {out / 'mix.wav'} {total:.2f} s peak {pk:.3f}")


if __name__ == "__main__":
    main()
