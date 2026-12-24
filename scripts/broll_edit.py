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
ALERT = (0xE5, 0x48, 0x4D)                        # --alert: the game's red ink for the least-noticed corner

# stage: the footage never sits under a caption; captions live in the band below it, inside a ~10% safe margin
FULL = (173, 20, 1574, 885)                       # play screen, 0.82 scale
SPLIT_PLAY = (64, 170, 691, 389)                  # two monitors, tops aligned: the play screen at 0.36
SPLIT_BOARD = (783, 170, 1073, 604)               # the second screen, the subject of the shot, at 0.56
OFF_RIGHT = (1990, 170, 1073, 604)
OFF_LEFT = (-760, 170, 691, 389)
BOARD_FULL = FULL
BAND_Y = 958                                      # caption middle line
FOOT_Y = 1046                                     # fine-print baseline
RING_ATTRACT = (970, 700)                         # the attract screen's ring centre (measured on the frames)
TAG = "BOT RUN"
FOOTER = "built to miss the lower right · seed {seed} · real frames at real speed, cut together"
FINE_INK = tuple(round(i * 0.8 + g * 0.2) for i, g in zip((0xEC, 0xE7, 0xD6), (0x0E, 0x10, 0x0F)))  # --ink at 80%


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
    busy = marks["busy"]                   # a flare fully drawn, inside the busiest 3.5 s from 32 s into the run
    land = marks["result"]                 # Result begins: the run is saved and lands on the board
    hold = marks["just_in"]                # the second screen holds the finished run (JUST IN)
    back = marks["back_in_attract"]        # reset to attract for the next player
    gif = {
        "length": 12.0,
        "takes": [
            # T0 the poster: the settled Field Map, lower right named in red (the loop also ends here)
            dict(name="poster", t0=0.0, t1=1.5, play0=land + f(4.4), board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.0, fade_out=0.25),
            # T1 how it got there: real-time play opening on a flare; the second screen slides in at the same instant
            dict(name="play", t0=1.42, t1=7.5, play0=busy, board0=None,
                 layout=[(0, FULL, OFF_RIGHT), (2.9, FULL, OFF_RIGHT), (3.4, SPLIT_PLAY, SPLIT_BOARD)],
                 fade_in=0.2, fade_out=0.3),
            # T2 the run ends: it has landed on the board; the map takes the stage, blooms and names the corner
            dict(name="result", t0=7.2, t1=12.0, play0=land + f(1.0), board0=None,
                 layout=[(0, SPLIT_PLAY, SPLIT_BOARD), (0.6, SPLIT_PLAY, SPLIT_BOARD), (1.1, FULL, OFF_RIGHT)],
                 fade_in=0.3, fade_out=0.0),
        ],
        "loop_into": "poster",
        "captions": [
            dict(t0=0.0, t1=1.3, words=["WHICH", "CORNER", "DO", "YOU", "NOTICE", "LEAST?"], static=True),
            dict(t0=1.6, t1=2.9, words=["STAY", "IN", "THE", "RING."]),
            dict(t0=3.0, t1=4.4, words=["CLICK", "WHEN", "AMBER*", "FLASHES."]),
            dict(t0=4.9, t1=7.2, words=["SECOND", "SCREEN,", "10", "SECONDS", "BEHIND."]),
            dict(t0=8.0, t1=9.75, words=["WHICH", "CORNER", "DID", "IT", "NOTICE", "LEAST?"]),
            dict(t0=9.85, t1=11.85, words=["THIS", "BOT", "RUN:", "LOWER^", "RIGHT.^"]),
            # the opening question fades back in over the last frames, so the caption loops as cleanly as the picture
            dict(t0=11.85, t1=99.0, words=["WHICH", "CORNER", "DO", "YOU", "NOTICE", "LEAST?"], static=True, fade=0.15),
        ],
        "labels": [dict(t0=4.85, t1=7.25)],
    }
    x = {
        "length": 17.0,
        "takes": [
            # cold open: the finished Field Map, lower right named in red, score counted up (frame 0 = the poster, so
            # no number on it is mid-animation); held still, uncropped
            dict(name="cold", t0=0.0, t1=3.0, play0=land + f(4.3), board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.0, fade_out=0.25),
            # real-time play opening on a flare; the second screen slides in at the same instant, then grows to the
            # stage (the same screen carries across the cut to the board take)
            dict(name="play", t0=2.85, t1=11.0, play0=busy, board0=None,
                 layout=[(0, FULL, OFF_RIGHT), (4.0, FULL, OFF_RIGHT), (4.5, SPLIT_PLAY, SPLIT_BOARD),
                         (7.5, SPLIT_PLAY, SPLIT_BOARD), (8.0, OFF_LEFT, BOARD_FULL)],
                 fade_in=0.25, fade_out=0.15),
            # the saved run on the second screen after its JUST IN card settled: ranked row, finished map, finding
            dict(name="board", t0=10.85, t1=14.3, play0=hold + f(7.6), board0=None,
                 layout=[(0, OFF_LEFT, BOARD_FULL)], fade_in=0.2, fade_out=0.25),
            # and the play screen back in attract for the next player
            dict(name="attract", t0=14.22, t1=17.0, play0=back + f(6.0), board0=None,
                 layout=[(0, FULL, OFF_RIGHT)], fade_in=0.25, fade_out=0.0),
        ],
        "loop_into": None,
        "captions": [
            dict(t0=0.0, t1=2.75, words=["WHICH", "CORNER", "DO", "YOU", "NOTICE", "LEAST?"], static=True),
            dict(t0=3.15, t1=4.85, words=["STAY", "IN", "THE", "RING."]),
            dict(t0=4.95, t1=6.95, words=["CLICK", "WHEN", "AMBER*", "FLASHES."]),
            dict(t0=7.5, t1=8.95, words=["SECOND", "SCREEN,", "10", "SECONDS", "BEHIND,"]),
            dict(t0=9.0, t1=10.3, words=["PAINTED", "LATE", "ON", "PURPOSE."]),
            dict(t0=11.1, t1=14.0, words=["SAVED.", "LEAST", "NOTICED:", "LOWER^", "RIGHT.^"]),
            dict(t0=14.5, t1=16.8, words=["READY", "FOR", "THE", "NEXT", "PLAYER."]),
        ],
        "labels": [dict(t0=7.4, t1=10.3)],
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
    mono = ImageFont.truetype(str(FONTS / "IBMPlexMono-Medium.ttf"), 22)
    fine = ImageFont.truetype(str(FONTS / "IBMPlexMono-Regular.ttf"), 25)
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
    if take.get("push_to"):
        cx, cy, zmax = take["push_to"]
        zoom = (cx, cy, 1 + (zmax - 1) * ease_io(lt / (take["t1"] - take["t0"])))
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
    clean = [w.rstrip("*^") for w in words]
    widths = [disp.getlength(w) for w in clean]
    total = sum(widths) + space * (len(words) - 1)
    x = (W - total) / 2
    out_u = smooth((t - (cap["t1"] - 0.2)) / 0.2)
    in_a = smooth((t - cap["t0"]) / cap["fade"]) if cap.get("fade") else 1.0
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    d = ImageDraw.Draw(layer)
    for i, (w, cw) in enumerate(zip(words, widths)):
        start = cap["t0"] + i * (3 / FPS)
        u = 1.0 if cap.get("static") else (t - start) / (8 / FPS)
        if u <= 0:
            x += cw + space
            continue
        a = smooth(u) * (1 - out_u) * in_a
        dy = 16 * (1 - ease_out_back(u))
        col = AMBER if w.endswith("*") else ALERT if w.endswith("^") else INK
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
    y = SPLIT_PLAY[1] - 18
    d.text((SPLIT_PLAY[0], y), "PLAY SCREEN", font=mono, fill=MUTED + (int(255 * a),), anchor="ls")
    d.text((SPLIT_BOARD[0], y), "SECOND SCREEN · SAME PROCESS · NO NETWORK", font=mono, fill=MUTED + (int(255 * a),), anchor="ls")
    canvas.paste(layer, (0, 0), layer)


def draw_footer(canvas: Image.Image):
    _, _, fine = fonts()
    d = ImageDraw.Draw(canvas)
    _, mono, _ = fonts()
    tag = ImageFont.truetype(str(FONTS / "IBMPlexMono-Medium.ttf"), 30)
    tw, gap = tag.getlength(TAG), 22
    fw = fine.getlength(FOOTER)
    x0 = (W - (tw + 24 + gap + fw)) / 2
    d.rectangle([x0, FOOT_Y - 31, x0 + tw + 24, FOOT_Y + 9], outline=INK, width=2)
    d.text((x0 + 12, FOOT_Y), TAG, font=tag, fill=INK, anchor="ls")
    d.text((x0 + tw + 24 + gap, FOOT_Y), FOOTER, font=fine, fill=FINE_INK, anchor="ls")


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
    global FOOTER
    FOOTER = FOOTER.format(seed=marks["seed"])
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
