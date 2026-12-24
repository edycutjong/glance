"""Compare the --selftest-ui frames: each control's crop must change on hover and on press, and the press must
flash amber (#FFB020) where the spec says it does. Prints one PASS/FAIL line per check; exit 1 on any FAIL."""
import re
import sys
from pathlib import Path
from PIL import Image, ImageChops

d = Path(sys.argv[1])
AMBER = (0xFF, 0xB0, 0x20)
RIGHT = 1428  # GameView.RightColumnX
REROLL = (RIGHT + 250, 126, RIGHT + 450, 168)
AGAIN = (RIGHT, 966, RIGHT + 280, 1042)


def img(name):
    p = d / f"{name}.png"
    return Image.open(p).convert("RGB") if p.exists() else None


def changed(a, b, box):
    diff = ImageChops.difference(a.crop(box), b.crop(box))
    return sum(1 for px in diff.getdata() if max(px) > 24)


def amber(a, box):
    return sum(1 for px in a.crop(box).getdata() if all(abs(px[i] - AMBER[i]) <= 40 for i in range(3)))


fails = 0


def check(name, ok, evidence):
    global fails
    fails += 0 if ok else 1
    print(f"{'PASS' if ok else 'FAIL'}  {name}  ·  {evidence}")


idle, rh, rp, ah, ap = (img(n) for n in ("ui-05-result-idle", "ui-06-reroll-hover", "ui-07-reroll-press", "ui-08-again-hover", "ui-09-again-press"))
att, cd, fa, catch = (img(n) for n in ("ui-01-attract", "ui-02-countdown", "ui-03-false-alarm", "ui-04-catch"))
missing = [n for n, v in (("attract", att), ("countdown", cd), ("false-alarm", fa), ("catch", catch), ("result-idle", idle), ("reroll-hover", rh), ("reroll-press", rp), ("again-hover", ah), ("again-press", ap)) if v is None]
check("all 9 frames saved", not missing, "missing: " + (", ".join(missing) or "none"))
if att and cd:
    check("start click: attract -> countdown frame", changed(att, cd, (0, 0, 1920, 1080)) > 10000, f"{changed(att, cd, (0, 0, 1920, 1080))} px changed")
if fa:
    red = sum(1 for px in fa.crop((760, 300, 1160, 800)).getdata() if px[0] > 180 and px[1] < 110 and px[2] < 120)
    check("false alarm: red tick near the ring", red > 20, f"{red} red-ink px in the ring area")
log = (d / "ui-log.txt").read_text() if (d / "ui-log.txt").exists() else ""
m = re.search(r"^UI false alarm click -> (\w*)", log, re.M)
check("false alarm: the game classed the click as a false alarm", bool(m) and m.group(1) in ("FalseAlarm", "CatchFalseAlarm"),
      f"outcome {m.group(1) or 'none' if m else 'not logged'}")
m = re.search(r"^UI catch click -> (\w*) pulse at (-?\d+),(-?\d+) r (\d+)", log, re.M)
check("catch: the game classed the click as a hit", bool(m) and m.group(1) == "Hit", f"outcome {m.group(1) or 'none' if m else 'not logged'}")
if catch and m and m.group(1) == "Hit":
    # the pulse ring (amber, fading) at the radius the game drew it, about 200 ms after the click
    cx, cy, pr = int(m.group(2)), int(m.group(3)), int(m.group(4))
    lo, hi = max(0, pr - 5), pr + 5
    px = catch.load()
    ring = 0
    for y in range(max(0, cy - hi), min(1080, cy + hi + 1)):
        for x in range(max(0, cx - hi), min(1920, cx + hi + 1)):
            if lo * lo <= (x - cx) ** 2 + (y - cy) ** 2 <= hi * hi:
                r, g, b = px[x, y]
                ring += r > 110 and 0.55 <= g / r <= 0.8 and b <= 0.3 * r
    check("catch: the amber pulse ring grows around the caught spot", ring > 150, f"{ring} amber px {lo}-{hi} px from ({cx},{cy})")
if idle and rh:
    n = changed(idle, rh, REROLL)
    check("NEW NAME hover changes the button", n > 500, f"{n} px of {(REROLL[2]-REROLL[0])*(REROLL[3]-REROLL[1])} changed")
if rp:
    check("NEW NAME press flashes amber", amber(rp, REROLL) > 500, f"{amber(rp, REROLL)} amber px in the button")
if idle and ah:
    n = changed(idle, ah, AGAIN)
    check("AGAIN hover changes the button", n > 2000, f"{n} px of {(AGAIN[2]-AGAIN[0])*(AGAIN[3]-AGAIN[1])} changed")
if ap:
    check("AGAIN press flashes amber (on the countdown's first frame)", amber(ap, (AGAIN[0], AGAIN[1] - 4, AGAIN[2], AGAIN[3] + 4)) > 2000, f"{amber(ap, AGAIN)} amber px in the button")
print(f"{'ALL PASS' if fails == 0 else f'{fails} FAIL'}")
sys.exit(1 if fails else 0)
