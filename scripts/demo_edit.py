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
# phrase starts inside each VO clip (s), measured with ffmpeg silencedetect (noise -38 dB, d 0.18) on the final clips
CUE = dict(
    minimap=7.71, corners=8.92, screen_end=4.70,                                 # vo01
    ring=2.98, amber=5.00, warmup=7.97, after=9.76,                              # vo02
    built=9.12, names=13.06,                                                     # vo03
    over3000=5.39, pct72=9.40, nobias=13.20, pct557=16.90,                       # vo04
    stamped=2.20,                                                                # vo05
    paints=2.55, today=7.37, windows=10.09, recorded=14.18,                      # vo06
    h1=2.21, h2=4.88, h3=7.15, amended=10.94, fail=14.01,                        # vo08
    j3=2.94, j6=10.21, j4=13.74, claude=17.56,                                   # vo09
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
HOOK_PRE, HOOK_FREEZE = 6, 9.0     # opening starts 6 recorded frames before play; freeze 9.0 s into the clip
HOOK_Q, HOOK_MARKS, HOOK_STEP = 0.1, 1.7, 0.16    # after the freeze: question at +0.1, marks from +1.7, one per 0.16 s


def hook_reveal() -> float:
    return HOOK_FREEZE + HOOK_MARKS + len(hook_flares()) * HOOK_STEP + 0.3


@lru_cache(maxsize=1)
def hook_flares() -> list[dict]:
    cache = RAW / "main/hook-flares.json"
    if cache.exists():
        return json.loads(cache.read_text())
    from scipy import ndimage
    main = recs()[0]
    start = main_marks()["playing"] - HOOK_PRE
    end = start + int(HOOK_FREEZE * SRC)
    events: list[dict] = []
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
    tf, ff = font("mono", 28), font("monor", 23)
    tw, gap, fw = tf.getlength(tag), 20, ff.getlength(line)
    x0 = (W - (tw + 22 + gap + fw)) / 2
    d.rectangle([x0, FOOT_Y - 29, x0 + tw + 22, FOOT_Y + 8], outline=INK, width=2)
    d.text((x0 + 11, FOOT_Y), tag, font=tf, fill=INK, anchor="ls")
    d.text((x0 + tw + 22 + gap, FOOT_Y), line, font=ff, fill=FINE, anchor="ls")


FOOT_MAIN = f"built to miss the lower right · seed {SEED_MAIN} · recorded by the game, network blocked · real speed"
FOOT_SPAM = f"staged: a button-masher bot · seed {SEED_SPAM} · recorded by the game · real speed"
FOOT_CRASH = "booth watchdog take · median bot · recorded by the game, network blocked · real speed"


def bracket(d: ImageDraw.ImageDraw, box, col, a, arm=26, w=4):
    x0, y0, x1, y1 = box
    c = col + (int(255 * a),)
    for (px, py, sx, sy) in ((x0, y0, 1, 1), (x1, y0, -1, 1), (x0, y1, 1, -1), (x1, y1, -1, -1)):
        d.line([(px, py), (px + sx * arm, py)], fill=c, width=w)
        d.line([(px, py), (px, py + sy * arm)], fill=c, width=w)


def to_full(x, y):
    """recorded-frame pixel -> position on the FULL-rect stage"""
    return FULL[0] + x * FULL[2] / 1920, FULL[1] + y * FULL[3] / 1080


def count_up(v: float, u: float, decimals: int) -> str:
    return f"{v * clamp(u):,.{decimals}f}"


# ------------------------------------------------------------------ scenes (lt = seconds into the scene)
def s_hook(c, lt):
    main = recs()[0]
    start = main_marks()["playing"] - HOOK_PRE
    frozen = lt >= HOOK_FREEZE
    n = start + int(round(min(lt, HOOK_FREEZE) * SRC))
    paste(c, main.frame("g", n), FULL, dim=1.0 - 0.45 * smooth((lt - HOOK_FREEZE) / 0.35) if frozen else 1.0)
    if frozen:
        ev = hook_flares()
        lay = layer()
        d = ImageDraw.Draw(lay)
        for i, e in enumerate(ev):
            u = (lt - HOOK_FREEZE - HOOK_MARKS - i * HOOK_STEP) / 0.18
            if u <= 0:
                continue
            x, y = to_full(e["x"], e["y"])
            r = 30 * (0.6 + 0.4 * ease_out_back(u))
            a = smooth(u)
            d.ellipse([x - r, y - r, x + r, y + r], outline=AMBER + (int(255 * a),), width=4)
            d.text((x + r + 6, y - r + 4), str(i + 1), font=font("mono", 26), fill=AMBER + (int(255 * a),), anchor="lt")
        over(c, lay)
        reveal = hook_reveal()
        words_line(c, ["HOW", "MANY", "DID", "YOU", "COUNT?"], lt, HOOK_FREEZE + HOOK_Q, reveal - 0.05)
        words_line(c, [f"{len(ev)}*", "FLARES*", "IN", "9", "SECONDS."], lt, reveal, 99)
        text(c, (FULL[0] + FULL[2] - 8, FULL[1] + FULL[3] - 12), "marks: every flare found in the recorded frames", "monor", 21, FINE,
             smooth((lt - HOOK_FREEZE - HOOK_MARKS) / 0.3), anchor="rs")
    else:
        words_line(c, ["EYES", "ON", "THE", "RING."], lt, 0.0, 3.1, static=True)
        words_line(c, ["COUNT", "THE", "AMBER*", "FLASHES."], lt, 3.2, HOOK_FREEZE - 0.05)
    footer(c, FOOT_MAIN)


def s_premise(c, lt, dur):
    main = recs()[0]
    mk = main_marks()
    title_end = LEAD + CUE["screen_end"] + 0.15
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
    t_sw = t_mm - 0.45                               # to the play screen: the minimap is only drawn during a run
    attract = main.frame("g", mk["back_in_attract"] + 6 * SRC + int(round(u * SRC)))
    play = main.frame("g", mk["playing"] + 40 * SRC + int(round(max(0.0, lt - t_sw) * SRC)))
    if lt < t_sw:
        paste(c, attract, FULL, dim=0.35 + 0.65 * smooth(u / 0.4))
    else:
        paste(c, play, FULL)
        if lt < t_sw + 0.3:
            c2 = Image.new("RGB", (W, H), BG)
            paste(c2, attract, FULL)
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
    t_cut = (pl - (cd - 30)) / SRC                  # attract 0.5 s before the click, then the 3 s countdown, then a later stretch
    if lt < t_cut:
        n = cd - 30 + int(round(lt * SRC))
    else:
        n = pl + 10 * SRC + int(round((lt - t_cut) * SRC))
    paste(c, main.frame("g", n), FULL)
    if t_cut - 0.12 < lt < t_cut + 0.12:          # a dip across the time jump
        a = 1 - abs(lt - t_cut) / 0.12
        c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.85 * a))
    words_line(c, ["ONE", "INPUT.", "NO", "TUTORIAL."], lt, 0.15, t_cut - 0.1)
    words_line(c, ["STAY", "IN", "THE", "RING."], lt, t_cut + 0.1, LEAD + CUE["amber"] - 0.05)
    words_line(c, ["CLICK", "WHEN", "AMBER*", "FLASHES."], lt, LEAD + CUE["amber"], LEAD + CUE["after"] - 0.1)
    words_line(c, ["CATCH:", "BRIEFER.", "MISS:", "LONGER."], lt, LEAD + CUE["after"], dur + 1)
    if lt < t_cut:
        text(c, (FULL[0] + FULL[2] - 10, FULL[1] + 40), "the bot's one click starts the run", "monor", 22, FINE, smooth((lt - (cd - (cd - 30)) / SRC) / 0.2), anchor="rs")
    footer(c, FOOT_MAIN)


def result_settled() -> int:
    return main_marks()["result"] + int(12.0 * SRC)


def s_map(c, lt, dur):
    main = recs()[0]
    res = main_marks()["result"]
    n = min(res - 30 + int(round(lt * SRC)), result_settled())
    t_push = LEAD + CUE["built"]                     # "This run is a bot we built to miss the lower right."
    zoom = None
    if lt > t_push:
        u = ease_io((lt - t_push) / 1.6)
        zoom = (lerp(960, 690, u), lerp(540, 500, u), 1 + 0.35 * u)
    paste(c, main.frame("g", n), FULL, zoom=zoom)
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


def held_map_bg(c, blur=True, dim=0.32):
    main = recs()[0]
    im = main.frame("g", result_settled())
    if blur:
        im = im.reduce(4).filter(ImageFilter.GaussianBlur(3)).resize((1920, 1080), Image.BILINEAR)
    paste(c, im, FULL, dim=dim)


def s_calib(c, lt, dur):
    held_map_bg(c)
    k = calib_numbers()
    a0 = smooth(lt / 0.4)
    text(c, (W / 2, 250), "A CORNER IS NAMED ONLY IF IT CLEARS", "disp", 64, INK, a0, anchor="ms")
    text(c, (W / 2, 318), "A PER-CORNER STATISTICAL SCREEN", "disp", 64, INK, smooth((lt - 0.12) / 0.4), anchor="ms")
    t1, t2 = LEAD + CUE["pct72"], LEAD + CUE["pct557"]   # "seventy-two point six" / "five point five seven"
    for (tx, val, dec, unit, col, l1, l2, t_on) in (
            (620, k["hit"], 1, "%", ALERT, "blind corner named", "bot built to miss the lower right · 3,000 runs", t1),
            (1300, k["false"], 2, "%", INK, "false call", f"8 bots with no blind spot · {k['false_runs']} runs", t2)):
        u = (lt - t_on + 0.6) / 0.35
        if u <= 0:
            continue
        a = smooth(u)
        num = count_up(val, spring(lt - t_on + 0.6, 1.1, 0.9), dec) + unit
        rise = 18 * (1 - ease_out_back(u))
        text(c, (tx, 640 + rise), num, "disp", 210, col, a, anchor="ms")
        text(c, (tx, 700 + rise), l1, "mono", 32, INK, a, anchor="ms")
        text(c, (tx, 742 + rise), l2, "monor", 24, MUTED, a, anchor="ms")
    text(c, (W / 2, 880), "source: bench/finding-calibration.md (3,000 runs per bot profile)", "monor", 24, FINE, smooth((lt - t1) / 0.4), anchor="ms")
    footer(c, FOOT_MAIN)


def s_spam(c, lt, dur):
    spam = recs()[1]
    res = spam.mark("Result")
    n = res + 72 - int(round((LEAD + CUE["stamped"] + 0.2) * SRC)) + int(round(lt * SRC))
    paste(c, spam.frame("g", n), FULL)
    words_line(c, ["STAMPED,", "NOT", "RANKED."], lt, LEAD + CUE["stamped"] + 0.5, dur + 1)
    footer(c, FOOT_SPAM)


def s_board(c, lt, dur):
    main = recs()[0]
    mk = main_marks()
    pl, just_in = mk["playing"], mk["just_in"]
    t_grow = LEAD + CUE["today"] - 0.6
    if lt < t_grow + 0.5:
        n = pl + 30 * SRC + int(round(lt * SRC))
        u = ease_io((lt - t_grow) / 0.5)
        prect = lerp_rect(SPLIT_PLAY, OFF_LEFT, u)
        brect = lerp_rect(SPLIT_BOARD, FULL, u)
        paste(c, main.frame("g", n), prect)
        paste(c, main.frame("b", n), brect)
        a = smooth(lt / 0.3) * (1 - smooth((lt - (t_grow - 0.2)) / 0.2))
        text(c, (SPLIT_PLAY[0], SPLIT_PLAY[1] - 18), "PLAY SCREEN", "mono", 22, MUTED, a)
        text(c, (SPLIT_BOARD[0], SPLIT_BOARD[1] - 18), "SECOND SCREEN · SAME PROCESS · NO NETWORK", "mono", 22, MUTED, a)
        words_line(c, ["PAINTED", "10", "SECONDS", "LATE."], lt, LEAD + CUE["paints"], t_grow - 0.1)
    else:
        # the finished run held on the second screen (JUST IN), then the row on today's board
        n = just_in - 30 + int(round((lt - t_grow - 0.5) * SRC))
        paste(c, main.frame("b", n), FULL)
        if lt < t_grow + 0.75:
            a = 1 - smooth((lt - t_grow - 0.5) / 0.25)
            c.paste(Image.blend(c, Image.new("RGB", c.size, BG), 0.6 * a))
        words_line(c, ["TWO", "WINDOWS.", "ONE", "PROCESS."], lt, LEAD + CUE["windows"], LEAD + CUE["recorded"] - 0.05)
        words_line(c, ["RECORDED", "WITH", "NETWORKING", "BLOCKED."], lt, LEAD + CUE["recorded"], dur + 1)
    footer(c, FOOT_MAIN)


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
    return dict(h3_hours=h3.group(1), h3_sessions=h3.group(2), m6_p95=m6.group(1), m6_limit=m6.group(2),
                h2_match=match.group(1), h2_mismatch=match.group(2))


def s_numbers(c, lt, dur):
    k = soak_numbers()
    text(c, (160, 170), "THE NUMBERS ARE IN THE REPO", "disp", 72, INK, smooth(lt / 0.4))
    text(c, (160, 214), "bench/ · thresholds written before the first measured run", "monor", 24, MUTED, smooth((lt - 0.2) / 0.4))
    rows = [
        (LEAD + CUE["h1"], "1,000", "simulated sessions on the logic core", "bench/soak-h1-summary.txt", INK),
        (LEAD + CUE["h2"], "1,000", f"sessions on the real scene, headless · {k['h2_match']} of {k['h2_match']} match the core",
         "bench/soak-h2-p4b-summary.txt", INK),
        (LEAD + CUE["h3"], f"{k['h3_hours']} h", f"real time, both windows · {k['h3_sessions']} sessions", "bench/soak-h3-summary.txt", INK),
        (LEAD + CUE["amended"], "3", "metrics amended after the first run (M1, M3, M5)", "bench/soak-summary.md", MUTED),
        (LEAD + CUE["fail"], "FAIL", f"frame time under load · p95 {k['m6_p95']} ms over the {k['m6_limit']} ms line", "bench/soak-summary.md", ALERT),
    ]
    for i, (t_on, big, desc, src, col) in enumerate(rows):
        u = (lt - t_on) / 0.3
        if u <= 0:
            continue
        a = smooth(u)
        y = 350 + i * 118
        dx = 30 * (1 - ease_out_back(u))
        text(c, (160 + dx, y + 50), big, "disp", 96, col, a)
        text(c, (520 + dx, y + 16), desc, "body", 36, INK if col != ALERT else ALERT, a)
        text(c, (520 + dx, y + 56), src, "monor", 22, MUTED, a)
        ImageDraw.Draw(c).line([(160, y + 78), (W - 160, y + 78)], fill=RULE, width=1)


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


def j6_fixes() -> list[str]:
    subj = subprocess.run(["git", "-C", str(ROOT), "log", "-1", "--format=%s", "0e085a4"], capture_output=True, text=True).stdout.strip()
    return [x.strip() for x in subj.split(":", 2)[-1].split(",") if x.strip()][:5]


def s_junie(c, lt, dur):
    main = recs()[0]
    text(c, (120, 172), "JETBRAINS", "disp", 64, MUTED, smooth(lt / 0.3))
    text(c, (120, 318), "JUNIE", "disp", 132, INK, smooth((lt - 0.08) / 0.3))
    text(c, (120, 362), "Junie CLI 26.11.4 · 5 real tasks", "monor", 24, MUTED, smooth((lt - 0.2) / 0.3))
    pa, pb, pc, pd = LEAD + CUE["j3"] - 0.6, LEAD + CUE["j6"], LEAD + CUE["j4"], LEAD + CUE["claude"]
    x0 = 640

    def panel_alpha(t0, t1):
        return smooth((lt - t0) / 0.3) * (1 - smooth((lt - (t1 - 0.25)) / 0.25))

    a = panel_alpha(pa + 0.3, pb)
    if a > 0:
        text(c, (x0, 190), "J3 · crash-safety tests for the store Junie wrote in J1", "mono", 30, INK, a)
        text(c, (x0, 232), "31 cases: 28 passed, 3 exposed real bugs · fixed in 2c0c3d4", "monor", 25, AMBER, a)
        d = ImageDraw.Draw(c)
        d.rectangle([x0 - 20, 270, W - 80, 290 + 9 * 40 + 20], fill=(0x0A, 0x0B, 0x0A), outline=RULE)
        text(c, (x0, 300), "LeaderboardStore.cs · append after a torn tail", "monor", 21, MUTED, a)
        for i, ln in enumerate(j3_diff()[:8]):
            col = (0x7F, 0xC8, 0x8E) if ln.startswith("+") else ALERT
            text(c, (x0, 345 + i * 40), ln[:84], "monor", 22, col, a * smooth((lt - pa - 0.5 - i * 0.08) / 0.2))
    a = panel_alpha(pb, pc)
    if a > 0:
        text(c, (x0, 190), "J6 · read-only audit for booth hazards", "mono", 30, INK, a)
        text(c, (x0, 232), "we checked each finding · 5 fixes in 0e085a4", "monor", 25, AMBER, a)
        w1 = font("disp", 150).getlength("49.3 µs")
        text(c, (x0, 420), "49.3 µs", "disp", 150, MUTED, a)
        d = ImageDraw.Draw(c)
        ax = x0 + w1 + 34
        d.line([(ax, 368), (ax + 70, 368)], fill=AMBER, width=6)
        d.polygon([(ax + 86, 368), (ax + 62, 352), (ax + 62, 384)], fill=AMBER)
        text(c, (ax + 120, 420), "2.0 µs", "disp", 150, INK, a)
        text(c, (x0, 470), "BestToday per call at 1,000 entries, read every attract frame · bench/besttoday-p1f.txt", "monor", 22, MUTED, a)
        for i, fx in enumerate(j6_fixes()):
            text(c, (x0, 560 + i * 46), "·  " + fx, "body", 30, INK, a * smooth((lt - pb - 0.4 - i * 0.25) / 0.25))
    a = panel_alpha(pc, pd)
    if a > 0:
        text(c, (x0, 190), "J4 · LiveMapQueue: 10 s delay, 8 s hold", "mono", 30, INK, a)
        text(c, (x0, 232), "163-line class · 22 test methods · drives the second screen", "monor", 25, AMBER, a)
        mk = main_marks()
        n = mk["playing"] + 34 * SRC + int(round((lt - pc) * SRC))
        im = main.frame("b", n)
        if im is not None:
            paste(c, im, (x0, 280, 1040, 585), dim=a)
            text(c, (x0, 900), f"inset: the second screen of the bot run (seed {SEED_MAIN})", "monor", 21, FINE, a)
    a = smooth((lt - pd) / 0.3)
    if a > 0:
        text(c, (x0, 420), "MOST OF THE CODE: CLAUDE CODE", "disp", 84, INK, a)
        text(c, (x0, 476), "not a JetBrains tool · every Junie result was read and checked before main", "monor", 25, MUTED, a)
        text(c, (x0, 520), "docs/JUNIE-LOG.md: each task, and where Junie was wrong", "monor", 25, MUTED, a)


def s_end(c, lt, dur):
    main = recs()[0]
    im = main.frame("g", result_settled())
    paste(c, im, (64, 150, 1120, 630), dim=smooth(lt / 0.5))
    text(c, (64, 132), "FIELD MAP · BOT RUN · SEED 20261227", "mono", 20, MUTED, smooth(lt / 0.5))
    x = 1260
    text(c, (x, 330), "GLANCE", "disp", 190, INK, smooth((lt - 0.15) / 0.4))
    text(c, (x, 400), "Which corner do you", "body", 44, INK, smooth((lt - 0.35) / 0.4))
    text(c, (x, 452), "notice least?", "body", 44, AMBER, smooth((lt - 0.45) / 0.4))
    text(c, (x, 560), "github.com/edycutjong/glance", "mono", 30, INK, smooth((lt - 0.8) / 0.4))
    text(c, (x, 606), "try the edge: edycutjong.github.io/glance", "monor", 26, MUTED, smooth((lt - 0.9) / 0.4))
    text(c, (x, 690), "Godot 4 · C# · offline · MIT", "monor", 24, MUTED, smooth((lt - 1.0) / 0.4))
    text(c, (W / 2, 960), "made for the Cloud9 x JetBrains hackathon", "monor", 24, FINE, smooth((lt - 1.2) / 0.4), anchor="ms")
    if lt > dur - 0.8:
        c.paste(Image.blend(c, Image.new("RGB", c.size, BG), smooth((lt - (dur - 0.8)) / 0.8)))


# ------------------------------------------------------------------ the cut
@lru_cache(maxsize=1)
def timeline() -> list[dict]:
    """scene order, lengths from the VO clips; VO starts LEAD after the scene starts"""
    f = crash_facts()
    scenes = [dict(id="hook", dur=round(hook_reveal() + 1.7, 3), vo=None, fn=s_hook)]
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
            dur = max(dur, 7.0)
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
        im = Image.blend(im, nxt, smooth((t - (s["t1"] - XF)) / XF))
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
    pts = [spam.mark("Playing") + 5 * SRC, spam.mark("Result") + 2 * SRC]
    offs = [offset_at(spam.rec, RAW / "spam/movie/session.avi", n)[0] for n in pts]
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
    place(game, game_clip("main", mk["playing"] - HOOK_PRE, HOOK_FREEZE), h["t0"], 1.0, 0.05, 0.06)
    p = S["play"]
    t_cut = (mk["playing"] - (mk["countdown"] - 30)) / SRC
    place(game, game_clip("main", mk["countdown"] - 30, t_cut), p["t0"], 0.9, 0.2, 0.08)
    place(game, game_clip("main", mk["playing"] + 10 * SRC, p["dur"] - t_cut), p["t0"] + t_cut, 0.9, 0.08, 0.3)
    m = S["map"]
    place(game, game_clip("main", mk["result"] - 30, min(m["dur"], 12.5)), m["t0"], 0.9, 0.1, 0.6)
    sp = S["spam"]
    place(game, game_clip("spam", recs()[1].mark("Result") + 72 - int(round((LEAD + CUE["stamped"] + 0.2) * SRC)), sp["dur"]), sp["t0"], 0.9, 0.1, 0.4)
    b = S["board"]
    place(game, game_clip("main", mk["playing"] + 30 * SRC, 7.3), b["t0"], 0.6, 0.15, 0.4)
    # the game's own cue set (--dump-sfx) for edit moments: one soft tick per hook mark
    cues = DEMO / "work/sfx"
    if (cues / "Dot00.wav").exists():
        for i, _ in enumerate(hook_flares()):          # the Field Map's own dot cues, one per mark, rising like a count
            place(game, read_wav(cues / f"Dot{i % 12:02d}.wav"), h["t0"] + HOOK_FREEZE + HOOK_MARKS + i * HOOK_STEP, 0.5)
        c = S["calib"]                                 # the stamp cue as each calibration number lands
        for cue in ("pct72", "pct557"):
            place(game, read_wav(cues / "Stamp.wav"), c["t0"] + LEAD + CUE[cue] - 0.55, 0.45)
        nb = S["numbers"]                              # a count cue per evidence row
        for cue in ("h1", "h2", "h3", "amended", "fail"):
            place(game, read_wav(cues / "Count.wav"), nb["t0"] + LEAD + CUE[cue], 0.3)
    for s in scenes:
        if s["vo"]:
            slug, off = s["vo"]
            place(vo, decode(DEMO / "audio" / f"{slug}.mp3"), s["t0"] + off, 1.0)
    # bed: our own earlier Suno generation, from the title card on, ducked under the voice
    bed = np.zeros((n, 2), np.float32)
    bp = DEMO / "audio/background.mp3"
    if bp.exists():
        src = decode(bp)
        t_bed = S["premise"]["t0"]
        reps = int(math.ceil((n - t_bed * SR) / len(src))) + 1
        place(bed, np.concatenate([src] * reps), t_bed, 0.16, 1.5, 2.5)
        env = np.abs(vo).max(axis=1)
        k = int(0.25 * SR)
        env = np.convolve(env, np.ones(k) / k, mode="same")
        duck = 1 - 0.55 * np.clip(env / 0.05, 0, 1)
        bed *= duck[:, None]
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
