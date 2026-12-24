#!/usr/bin/env python3
"""Cut a recorded GLANCE session (scripts/record-broll.sh) into the README b-roll GIF frames and the X video master.

Every pixel of the two screens comes from the recording: g-NNNNNN.png (play window) and b-NNNNNN.png (second
screen), saved by the game on every frame at a fixed 60 fps. The edit only frames them (scale, place, dissolve
between takes), adds captions in the game's own fonts, and plays every take at real speed: 2 recorded frames per
output frame at 30 fps. The sound is the game's own, from the Movie Maker recording of the same run, mixed with the
same envelopes as the pictures.

  uv run --with pillow --with numpy python scripts/broll_edit.py <rec-dir> <cut: gif|x> <out-dir> [--only 1.5,6]

<out-dir>/frames/NNNNN.png (1920x1080, 30 fps) and, for the x cut, <out-dir>/audio.wav. Frame numbers and the
recorder-to-Movie-Maker offset come from <rec-dir>/marks.json (scripts/broll_marks.py).
"""
from __future__ import annotations

import argparse
import json
import math
import sys
import wave
from functools import lru_cache
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent.parent
FONTS = ROOT / "src/Glance.Game/assets/fonts"
W, H = 1920, 1080
FPS = 30
SRC_FPS = 60
BG = (0x0E, 0x10, 0x0F)
INK = (0xEC, 0xE7, 0xD6)
MUTED = (0x8E, 0x90, 0x87)
RULE = (0x26, 0x2A, 0x27)
AMBER = (0xFF, 0xB0, 0x20)

# stage: the footage never sits under a caption; captions live in the band below it
FULL = (144, 18, 1632, 918)                       # play screen, 0.85 scale
SPLIT_PLAY = (24, 155, 730, 410)                  # two monitors, tops aligned: the play screen at 0.38 scale
SPLIT_BOARD = (778, 155, 1114, 627)               # the second screen, the subject of the shot, at 0.58
OFF_RIGHT = (1990, 155, 1114, 627)
OFF_LEFT = (-780, 155, 730, 410)
BOARD_FULL = FULL
BAND_Y = 990                                      # caption middle line
RING_ATTRACT = (970, 700)                         # the attract screen's ring centre (measured on the frames)


def ease_io(u: float) -> float:
    u = min(1.0, max(0.0, u))
    return 4 * u * u * u if u < 0.5 else 1 - (-2 * u + 2) ** 3 / 2


def ease_out_back(u: float, k: float = 1.3) -> float:
    u = min(1.0, max(0.0, u))
    return 1 + (k + 1) * (u - 1) ** 3 + k * (u - 1) ** 2


def smooth(u: float) -> float:
    u = min(1.0, max(0.0, u))
    return u * u * (3 - 2 * u)


def lerp_rect(a, b, u):
    return tuple(x + (y - x) * u for x, y in zip(a, b))


# ---------------------------------------------------------------- the cuts
# A take = one continuous stretch of the recording. play0 = recorder frame at the take's local t=0; board0 likewise
# (default: the same instant). layout = [(local_s, play_rect, board_rect)] keyframes, morphed with ease_io over
# `morph` seconds ending at each keyframe time. Takes overlap where they dissolve (fade_in / fade_out seconds).
# Frame numbers come from the run's STATE log lines (see marks.json written by record-broll.sh).

def cuts(marks: dict) -> dict:
    f = lambda s: int(round(s * SRC_FPS))
    play_start = marks["playing"]          # recorder frame where Playing begins
    result = marks["result"]               # recorder frame where Result begins
    attract0 = marks["back_in_attract"] + f(2.0)  # the attract screen after the reset (the pre-run one lasts 1.5 s)
    busy = marks["busy"]                   # start of the busiest 3.5 s of flares and catches (analyze.py)
    land = result                           # the run lands on the second screen when Result begins
    gif = {
        "length": 12.0,
        "takes": [
            # T1 attract (after a reset): GLANCE, the ring, today's best map behind; pushes into the ring at the end
            dict(name="attract", t0=-0.5, t1=1.45, play0=attract0, board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.5, fade_out=0.35, push_out=0.45),
            # T2 play: real time; the second screen slides in beside it at the same instant
            dict(name="play", t0=1.10, t1=6.95, play0=busy, board0=None,
                 layout=[(0, FULL, OFF_RIGHT), (3.25, FULL, OFF_RIGHT), (3.75, SPLIT_PLAY, SPLIT_BOARD)],
                 fade_in=0.35, fade_out=0.3, push_in=0.35),
            # T3 result: the run has landed on the board while the Field Map blooms; then the map takes the stage
            dict(name="result", t0=6.65, t1=11.75, play0=land + f(0.3), board0=None,
                 layout=[(0, SPLIT_PLAY, SPLIT_BOARD), (0.95, SPLIT_PLAY, SPLIT_BOARD), (1.45, FULL, OFF_RIGHT)],
                 fade_in=0.3, fade_out=0.35),
        ],
        # the seam: the map dips to the background, then the attract take's own frames before t=0 rise (seamless loop)
        "loop_into": "attract",
        "captions": [
            dict(t0=1.55, t1=3.05, words=["STAY", "ON", "THE", "RING."]),
            dict(t0=3.15, t1=4.75, words=["CLICK", "WHEN", "AMBER*", "FLASHES."]),
            dict(t0=4.95, t1=6.75, words=["THE", "SECOND", "SCREEN", "PAINTS", "IT", "LIVE."]),
            dict(t0=8.25, t1=10.25, words=["WHICH", "CORNER", "DID", "YOU", "NOTICE", "LEAST?"]),
        ],
        "labels": [dict(t0=4.75, t1=7.95)],
    }
    x = {
        "length": 25.5,
        "takes": [
            # cold open: the Field Map blooming (its own notes play), the frame a scroller stops on
            dict(name="cold", t0=0.0, t1=2.75, play0=land + f(1.0), board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.0, fade_out=0.3),
            # how it got there: real-time play, then the second screen slides in at the same instant
            dict(name="play", t0=2.55, t1=12.9, play0=busy - f(2.5), board0=None,
                 layout=[(0, FULL, OFF_RIGHT), (5.4, FULL, OFF_RIGHT), (5.9, SPLIT_PLAY, SPLIT_BOARD)],
                 fade_in=0.3, fade_out=0.3),
            # the run ends: it has landed on the board (row highlighted) as the map takes the stage
            dict(name="result", t0=12.6, t1=17.9, play0=land + f(1.2), board0=None,
                 layout=[(0, SPLIT_PLAY, SPLIT_BOARD), (0.1, SPLIT_PLAY, SPLIT_BOARD), (0.6, FULL, OFF_RIGHT)],
                 fade_in=0.3, fade_out=0.3),
            dict(name="board", t0=17.6, t1=21.9, play0=land + f(7.0), board0=None,
                 layout=[(0, OFF_LEFT, BOARD_FULL)], fade_in=0.3, fade_out=0.3),
            dict(name="attract", t0=21.6, t1=25.5, play0=marks["back_in_attract"] + f(1.0), board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.3, fade_out=0.0),
        ],
        "loop_into": None,
        "captions": [
            dict(t0=0.15, t1=2.45, words=["WHICH", "CORNER", "DO", "YOU", "NOTICE", "LEAST?"]),
            dict(t0=2.95, t1=4.95, words=["STAY", "ON", "THE", "RING."]),
            dict(t0=5.1, t1=7.6, words=["CLICK", "WHEN", "AMBER*", "FLASHES."]),
            dict(t0=8.05, t1=10.3, words=["THE", "SECOND", "SCREEN", "PAINTS", "IT", "LIVE,"]),
            dict(t0=10.45, t1=12.55, words=["10", "SECONDS", "LATE:", "NO", "HINTS."]),
            dict(t0=13.0, t1=15.3, words=["60", "SECONDS.", "THEN", "YOUR", "FIELD*", "MAP.*"]),
            dict(t0=15.5, t1=17.6, words=["NO", "WEAK", "CORNER?", "IT", "SAYS", "SO."]),
            dict(t0=18.0, t1=21.5, words=["SAVED", "AND", "RANKED.", "NO", "NETWORK."]),
            dict(t0=22.0, t1=25.1, words=["READY", "FOR", "THE", "NEXT", "PLAYER."]),
        ],
        "labels": [dict(t0=7.75, t1=13.0)],
    }
    return {"gif": gif, "x": x}


# ---------------------------------------------------------------- drawing
@lru_cache(maxsize=1)
def fonts():
    disp = ImageFont.truetype(str(FONTS / "BigShouldersDisplay-VF.ttf"), 66)
    try:
        disp.set_variation_by_axes([800])
    except (OSError, ValueError):
        pass
    mono = ImageFont.truetype(str(FONTS / "IBMPlexMono-Medium.ttf"), 21)
    fine = ImageFont.truetype(str(FONTS / "IBMPlexMono-Regular.ttf"), 21)
    return disp, mono, fine


class Source:
    def __init__(self, rec: Path):
        self.rec = rec

    @lru_cache(maxsize=96)
    def frame(self, kind: str, n: int) -> Image.Image | None:
        p = self.rec / f"{kind}-{n:06d}.png"
        if not p.exists():
            return None
        return Image.open(p).convert("RGB")

    @lru_cache(maxsize=192)
    def scaled(self, kind: str, n: int, w: int, h: int) -> Image.Image | None:
        im = self.frame(kind, n)
        if im is None:
            return None
        return im if (w, h) == im.size else im.resize((w, h), Image.LANCZOS)


def layout_at(take: dict, lt: float):
    keys = take["layout"]
    play, board = keys[0][1], keys[0][2]
    prev_t = keys[0][0]
    for t, p, b in keys[1:]:
        if lt >= t:
            play, board, prev_t = p, b, t
            continue
        span = t - prev_t
        morph = min(0.5, span)
        u = ease_io((lt - (t - morph)) / morph) if lt > t - morph else 0.0
        return lerp_rect(play, p, u), lerp_rect(board, b, u)
    return play, board


def put(canvas: Image.Image, src: Source, kind: str, n: int, rect, border: bool, zoom: tuple | None = None):
    x, y, w, h = rect
    if x >= W or y >= H or x + w <= 0 or y + h <= 0:
        return
    iw, ih = max(2, int(round(w))), max(2, int(round(h)))
    if zoom is not None:
        # push: crop around (cx, cy) by factor z, then scale back to the rect (a camera move on the frame, no new pixels)
        cx, cy, z = zoom
        im = src.frame(kind, n)
        if im is None:
            return
        cw, ch = 1920 / z, 1080 / z
        l = min(max(0, cx - cw / 2), 1920 - cw)
        t = min(max(0, cy - ch / 2), 1080 - ch)
        im = im.resize((iw, ih), Image.LANCZOS, box=(l, t, l + cw, t + ch))
    else:
        im = src.scaled(kind, n, iw, ih)
        if im is None:
            return
    canvas.paste(im, (int(round(x)), int(round(y))))
    if border:
        d = ImageDraw.Draw(canvas)
        d.rectangle([round(x) - 1, round(y) - 1, round(x) + iw, round(y) + ih], outline=RULE, width=1)


def render_take(src: Source, take: dict, lt: float) -> Image.Image:
    canvas = Image.new("RGB", (W, H), BG)
    n_play = take["play0"] + int(round(lt * SRC_FPS))
    b0 = take["board0"] if take["board0"] is not None else take["play0"]
    n_board = b0 + int(round(lt * SRC_FPS))
    prect, brect = layout_at(take, lt)
    zoom = None
    # push-out: the take's last push_out seconds dive toward the attract ring (its centre measured on the frames)
    if take.get("push_out"):
        u = (lt - (take["t1"] - take["t0"] - take["push_out"])) / take["push_out"]
        if u > 0:
            zoom = (*RING_ATTRACT, 1 + 0.9 * ease_io(u) ** 2)
    if take.get("push_in"):
        u = lt / take["push_in"]
        if u < 1:
            zoom = (960, 540, 1.10 - 0.10 * ease_io(u))
    put(canvas, src, "g", n_play, prect, border=True, zoom=zoom)
    put(canvas, src, "b", n_board, brect, border=True)
    return canvas


def draw_caption(canvas: Image.Image, cap: dict, t: float):
    if t < cap["t0"] or t > cap["t1"]:
        return
    disp, _, _ = fonts()
    words = cap["words"]
    space = disp.getlength(" ")
    clean = [w.rstrip("*") for w in words]
    widths = [disp.getlength(w) for w in clean]
    total = sum(widths) + space * (len(words) - 1)
    x = (W - total) / 2
    out_u = smooth((t - (cap["t1"] - 0.2)) / 0.2)
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    for i, (w, cw) in enumerate(zip(words, widths)):
        start = cap["t0"] + i * (3 / FPS)
        u = (t - start) / (8 / FPS)
        if u <= 0:
            x += cw + space
            continue
        a = smooth(u) * (1 - out_u)
        dy = 16 * (1 - ease_out_back(u))
        col = AMBER if w.endswith("*") else INK
        d.text((x, BAND_Y + dy), clean[i], font=disp, fill=col + (int(255 * a),), anchor="lm")
        x += cw + space
    canvas.alpha_composite(layer) if canvas.mode == "RGBA" else canvas.paste(layer, (0, 0), layer)


def draw_labels(canvas: Image.Image, lab: dict, t: float):
    if t < lab["t0"] or t > lab["t1"]:
        return
    _, mono, _ = fonts()
    a = smooth((t - lab["t0"]) / 0.3) * (1 - smooth((t - (lab["t1"] - 0.25)) / 0.25))
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    y = SPLIT_PLAY[1] - 26
    d.text((SPLIT_PLAY[0], y), "PLAY SCREEN", font=mono, fill=MUTED + (int(255 * a),), anchor="ls")
    d.text((SPLIT_BOARD[0], y), "SECOND SCREEN · SAME PROCESS · NO NETWORK", font=mono, fill=MUTED + (int(255 * a),), anchor="ls")
    canvas.paste(layer, (0, 0), layer)


def draw_footer(canvas: Image.Image):
    _, _, fine = fonts()
    d = ImageDraw.Draw(canvas)
    d.text((FULL[0], 1058), "bot run (seed 20261226) · real frames at real speed, cut together", font=fine, fill=MUTED, anchor="ls")
    d.text((FULL[0] + FULL[2], 1058), "GLANCE · made for the Cloud9 x JetBrains hackathon", font=fine, fill=MUTED, anchor="rs")


def take_alpha(take: dict, t: float) -> float:
    if t < take["t0"] or t > take["t1"]:
        return 0.0
    a = 1.0
    if take["fade_in"] > 0:
        a *= smooth((t - take["t0"]) / take["fade_in"])
    if take["fade_out"] > 0:
        a *= 1 - smooth((t - (take["t1"] - take["fade_out"])) / take["fade_out"])
    return a


def frame_at(src: Source, cut: dict, t: float) -> Image.Image:
    out = Image.new("RGB", (W, H), BG)
    takes = cut["takes"]
    for take in takes:
        a = take_alpha(take, t)
        if a <= 0.001:
            continue
        im = render_take(src, take, t - take["t0"])
        out = im if a >= 0.999 else Image.blend(out, im, a)
    if cut.get("loop_into"):
        # seamless loop: dissolve into the first take as it looks at the very start of the cut
        first = next(tk for tk in takes if tk["name"] == cut["loop_into"])
        seam = 0.38
        u = (t - (cut["length"] - seam)) / seam
        if u > 0:
            lt = (t - cut["length"]) - first["t0"]   # same local time the first take shows at t - length (< 0 side)
            out = Image.blend(out, render_take(src, first, lt), smooth(u))
    for lab in cut["labels"]:
        draw_labels(out, lab, t)
    for cap in cut["captions"]:
        draw_caption(out, cap, t)
    draw_footer(out)
    return out


# ---------------------------------------------------------------- sound
def mix_audio(wav_path: Path, cut: dict, offset: int, out: Path):
    with wave.open(str(wav_path)) as w:
        rate, ch, sw = w.getframerate(), w.getnchannels(), w.getsampwidth()
        raw = w.readframes(w.getnframes())
    if sw != 2:
        sys.exit(f"expected 16-bit audio, got {sw * 8}-bit")
    data = np.frombuffer(raw, dtype=np.int16).reshape(-1, ch).astype(np.float32) / 32768
    n_out = int(round(cut["length"] * rate))
    mix = np.zeros((n_out, ch), np.float32)
    t = np.arange(n_out) / rate
    for take in cut["takes"]:
        alpha = np.array([take_alpha(take, x) for x in t[:: rate // 1000]], np.float32)
        alpha = np.repeat(alpha, rate // 1000)[:n_out]
        if alpha.max() <= 0:
            continue
        # sample index in the recording: movie frame (recorder frame + offset) at 60 fps
        lt = t - take["t0"]
        src_idx = ((take["play0"] + offset) / SRC_FPS + lt) * rate
        idx = np.clip(np.round(src_idx).astype(np.int64), 0, len(data) - 1)
        valid = (src_idx >= 0) & (src_idx < len(data))
        mix += data[idx] * (alpha * valid)[:, None]
    with wave.open(str(out), "wb") as w:
        w.setnchannels(ch)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes((np.clip(mix, -1, 1) * 32767).astype(np.int16).tobytes())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rec", type=Path)
    ap.add_argument("cut", choices=["gif", "x"])
    ap.add_argument("out", type=Path)
    ap.add_argument("--only", type=str, default=None, help="comma list of output seconds to render (preview)")
    a = ap.parse_args()
    marks = json.loads((a.rec / "marks.json").read_text())
    cut = cuts(marks)[a.cut]
    src = Source(a.rec)
    frames = a.out / "frames"
    frames.mkdir(parents=True, exist_ok=True)
    n = int(round(cut["length"] * FPS))
    todo = range(n) if a.only is None else [int(round(float(s) * FPS)) for s in a.only.split(",")]
    for i in todo:
        frame_at(src, cut, i / FPS).save(frames / f"{i:05d}.png", compress_level=1)
    if a.cut == "x" and a.only is None:
        mix_audio(a.rec.parent / "movie" / "session.wav", cut, marks["offset"], a.out / "audio.wav")
    print(f"BROLL cut={a.cut} frames={len(todo)} length_s={cut['length']} out={a.out}")


if __name__ == "__main__":
    main()
