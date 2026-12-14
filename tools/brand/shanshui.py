#!/usr/bin/env python3
"""Draw the workbench backdrops: one shan-shui landscape per solar term (节气).

Deterministic and dependency-free. For each of the 24 terms it writes
web/brand/terms/<key>-day.svg, <key>-night.svg (the page) and <key>-rail.svg
(the project rail). Run from the repository root:

    python3 tools/brand/shanshui.py           # write all files
    python3 tools/brand/shanshui.py --check   # fail if any file is stale

The Host picks the term from the local date (web/shell.js, solarTerm) and keeps
the order of TERMS below.
"""
from __future__ import annotations

import math
import random
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "web/brand/terms"

# key, name, season, features. Order matches the calendar from 小寒 (early January).
TERMS = [
    ("xiaohan", "小寒", "winter", {"tree": "plum", "caps": 0.5, "snow": 40, "ice": True}),
    ("dahan", "大寒", "winter", {"tree": "snowpine", "caps": 0.9, "snow": 140, "ice": True}),
    ("lichun", "立春", "spring", {"tree": "willow", "caps": 0.2, "early": True}),
    ("yushui", "雨水", "spring", {"tree": "willow", "rain": 160, "mist": 1.3}),
    ("jingzhe", "惊蛰", "spring", {"tree": "peach", "storm": True, "rain": 60}),
    ("chunfen", "春分", "spring", {"tree": "peach", "birds": "swallows"}),
    ("qingming", "清明", "spring", {"tree": "pear", "rain": 90, "birds": "swallows", "mist": 1.2}),
    ("guyu", "谷雨", "spring", {"tree": "peony", "rain": 70, "late": True}),
    ("lixia", "立夏", "summer", {"tree": "leaves", "lotus": 0.3}),
    ("xiaoman", "小满", "summer", {"tree": "leaves", "field": "wheat"}),
    ("mangzhong", "芒种", "summer", {"tree": "leaves", "field": "rice", "rain": 40}),
    ("xiazhi", "夏至", "summer", {"tree": "leaves", "lotus": 1.0, "high": True}),
    ("xiaoshu", "小暑", "summer", {"tree": "leaves", "lotus": 0.8, "fireflies": True}),
    ("dashu", "大暑", "summer", {"tree": "leaves", "lotus": 0.9, "heat": True}),
    ("liqiu", "立秋", "autumn", {"tree": "paulownia", "early": True, "falling": "#c9a43c"}),
    ("chushu", "处暑", "autumn", {"tree": "leaves_gold", "clouds": 2.0}),
    ("bailu", "白露", "autumn", {"tree": "bare", "mist": 1.6, "birds": "geese", "dew": True}),
    ("qiufen", "秋分", "autumn", {"tree": "osmanthus", "birds": "geese", "fullmoon": True}),
    ("hanlu", "寒露", "autumn", {"tree": "leaves_gold", "flowers": "chrysanthemum", "birds": "geese"}),
    ("shuangjiang", "霜降", "autumn", {"tree": "maple", "frost": True, "falling": "#b53a22", "late": True}),
    ("lidong", "立冬", "winter", {"tree": "bare", "frost": True, "early": True}),
    ("xiaoxue", "小雪", "winter", {"tree": "bare", "caps": 0.45, "snow": 70}),
    ("daxue", "大雪", "winter", {"tree": "snowpine", "caps": 1.0, "snow": 170}),
    ("dongzhi", "冬至", "winter", {"tree": "plum", "caps": 0.7, "lowsun": True}),
]

SEASONS = {
    "spring": {
        "sky": ("#e7e6dc", "#f3f1e7", "#f2e6d6"), "haze": "#eeeadf",
        "ranges": ["#d0d4cf", "#bac7c0", "#a4baae", "#8fae96", "#73987e", "#55735f", "#34433a"],
        "texture": ["#93a69a", "#77937f", "#5d7a66", "#3f5a48", "#2a3a30"],
        "mist": "#f8f6ef", "water": ("#e3e5da", "#d7dccf", "#c9d0c3"), "ripple": "#93a093",
        "orb": ("#cf4a30", "#e06a4c", "#efae8c"), "ink": "#1f2622", "moss": "#263229",
    },
    "summer": {
        "sky": ("#d9e5e6", "#edf2ec", "#f3ead7"), "haze": "#e9eee6",
        "ranges": ["#bccacd", "#a5bdbd", "#8bb0a7", "#6c9c88", "#517f69", "#395f4b", "#203429"],
        "texture": ["#7f9d98", "#5f8b79", "#477460", "#2f5440", "#1c3326"],
        "mist": "#f4f7f1", "water": ("#d6e2de", "#c6d7d1", "#b4c9c1"), "ripple": "#7e9a92",
        "orb": ("#d2462a", "#e2603e", "#f0a57c"), "ink": "#17241d", "moss": "#16261c",
    },
    "autumn": {
        "sky": ("#eee1cd", "#f6ecdb", "#f1dbbd"), "haze": "#f1e3cb",
        "ranges": ["#d8cbc2", "#c9b6a8", "#b9a089", "#a88e68", "#8d7150", "#674f37", "#382b20"],
        "texture": ["#a39282", "#8f7a5f", "#76603f", "#55432c", "#33281b"],
        "mist": "#faf3e8", "water": ("#ebdfca", "#dfd0b7", "#d1bfa3"), "ripple": "#a8957a",
        "orb": ("#c8442a", "#da6245", "#eca57e"), "ink": "#241c15", "moss": "#2c2218",
    },
    "winter": {
        "sky": ("#e1e4e8", "#eef0f2", "#ece6e0"), "haze": "#eceef0",
        "ranges": ["#d6dae0", "#c4cad2", "#aeb7c1", "#98a3ae", "#7c8994", "#59656f", "#343c43"],
        "texture": ["#9aa4b0", "#808d99", "#66737f", "#4a5560", "#2f363d"],
        "mist": "#f6f7f9", "water": ("#e1e5ea", "#d4dae0", "#c6ced6"), "ripple": "#98a2ad",
        "orb": ("#c43a2c", "#d65a48", "#e9a08e"), "ink": "#1d2125", "moss": "#232a30",
    },
}

SEAL = "#b5281c"
NIGHT = "#0b0a0e"
SERIF = "Songti SC,STSong,Noto Serif CJK SC,Source Han Serif SC,SimSun,serif"


def hex_rgb(c):
    c = c.lstrip("#")
    return tuple(int(c[i:i + 2], 16) for i in (0, 2, 4))


def mix(a, b, t):
    ra, rb = hex_rgb(a), hex_rgb(b)
    return "#" + "".join(f"{round(x + (y - x) * t):02x}" for x, y in zip(ra, rb))


def f(v: float) -> str:
    """Whole pixels for coordinates; one decimal for small values such as radii."""
    if abs(v) >= 10:
        return str(round(v))
    s = f"{v:.1f}"
    return s[:-2] if s.endswith(".0") else s


def palette(season, cfg, night):
    p = {k: (list(v) if isinstance(v, (list, tuple)) else v) for k, v in SEASONS[season].items()}
    if cfg.get("early"):  # the season has only just begun: lean towards the previous one
        prev = {"spring": "winter", "summer": "spring", "autumn": "summer", "winter": "autumn"}[season]
        q = SEASONS[prev]
        p["ranges"] = [mix(a, b, 0.35) for a, b in zip(p["ranges"], q["ranges"])]
        p["texture"] = [mix(a, b, 0.35) for a, b in zip(p["texture"], q["texture"])]
    if cfg.get("late"):
        p["ranges"] = [mix(c, "#9a6a3a", 0.08) for c in p["ranges"]]
    if cfg.get("heat"):
        p["sky"] = [mix(c, "#f1d2a8", 0.35) for c in p["sky"]]
    if cfg.get("storm"):
        p["sky"] = [mix(c, "#7d8590", 0.3) for c in p["sky"]]
    if cfg.get("lowsun"):
        p["sky"] = [mix(c, "#efc8a8", 0.3) for c in p["sky"]]
    p["night"] = night
    if night:
        p["sky"] = ["#0a0a0e", "#14121a", mix("#2b201f", p["ranges"][4], 0.25)]
        p["haze"] = mix(NIGHT, p["haze"], 0.12)
        p["ranges"] = [mix(c, NIGHT, 0.62 + i * 0.045) for i, c in enumerate(p["ranges"])]
        p["texture"] = [mix(c, NIGHT, 0.45) for c in p["texture"]]
        p["mist"] = mix(p["mist"], "#3a3446", 0.82)
        p["water"] = [mix(c, NIGHT, 0.86) for c in p["water"]]
        p["ripple"] = mix(p["ripple"], NIGHT, 0.45)
        p["orb"] = ["#f3ead8", "#e9dcc2", "#bfa985"]
        p["ink"] = mix(p["ink"], "#000000", 0.6)
        p["moss"] = mix(p["moss"], "#000000", 0.6)
    return p


class Noise:
    """1D value noise with octaves."""

    def __init__(self, rng, size=512):
        self.v = [rng.random() * 2 - 1 for _ in range(size)]
        self.n = size

    def at(self, x):
        i = math.floor(x)
        t = x - i
        a, b = self.v[i % self.n], self.v[(i + 1) % self.n]
        t = (1 - math.cos(t * math.pi)) / 2
        return a * (1 - t) + b * t

    def fbm(self, x, octaves=5):
        total, amp, freq, norm = 0.0, 1.0, 1.0, 0.0
        for _ in range(octaves):
            total += self.at(x * freq) * amp
            norm += amp
            amp *= 0.5
            freq *= 2.07
        return total / norm


def ridge(rng, width, base, peaks, detail, scale, step=10):
    """A range: a few leaning summits with shoulders, plus fractal detail."""
    noise = Noise(rng)
    shaped = []
    for px, ph, pw in peaks:
        shaped.append((px, ph, pw, rng.uniform(0.7, 1.4)))
        for _ in range(rng.randint(2, 4)):
            side = rng.choice((-1, 1))
            shaped.append((px + side * pw * rng.uniform(0.5, 1.6), ph * rng.uniform(0.25, 0.6),
                           pw * rng.uniform(0.35, 0.7), rng.uniform(0.7, 1.4)))
    out = []
    for x in range(-60, width + 61, step):
        y = base
        for px, ph, pw, lean in shaped:
            d = (x - px) / pw * (lean if x > px else 1 / lean)
            y -= ph / (1 + d * d) ** 1.25
        y -= noise.fbm(x / scale) * detail
        y -= abs(noise.fbm(x / (scale * 0.23) + 40)) * detail * 0.35
        out.append((x, y))
    return out


def smooth(p):
    """Catmull-Rom through the points, as cubic Bezier commands."""
    d = [f"M{f(p[0][0])} {f(p[0][1])}"]
    for i in range(len(p) - 1):
        p0 = p[i - 1] if i else p[i]
        p1, p2 = p[i], p[i + 1]
        p3 = p[i + 2] if i + 2 < len(p) else p2
        c1 = (p1[0] + (p2[0] - p0[0]) / 6, p1[1] + (p2[1] - p0[1]) / 6)
        c2 = (p2[0] - (p3[0] - p1[0]) / 6, p2[1] - (p3[1] - p1[1]) / 6)
        d.append(f"C{f(c1[0])} {f(c1[1])} {f(c2[0])} {f(c2[1])} {f(p2[0])} {f(p2[1])}")
    return "".join(d)


def height_at(points, x):
    lo, hi = 0, len(points) - 2
    while lo < hi:
        mid = (lo + hi + 1) // 2
        if points[mid][0] <= x:
            lo = mid
        else:
            hi = mid - 1
    (x0, y0), (x1, y1) = points[lo], points[lo + 1]
    t = min(1.0, max(0.0, (x - x0) / (x1 - x0)))
    return y0 + (y1 - y0) * t


def cun(rng, points, count, length, slant, floor, width):
    """Hemp-fibre strokes falling from the ridge, following its slope."""
    paths = []
    left, right = max(0, points[0][0]), min(width, points[-1][0])
    for _ in range(count):
        x = rng.uniform(left, right)
        y = height_at(points, x) + rng.uniform(3, 26)
        slope = max(-1.2, min(1.2, (height_at(points, x + 6) - height_at(points, x - 6)) / 12))
        n = rng.uniform(0.35, 1.0) * length
        dx = -slope * n * slant + rng.uniform(-6, 6)
        ey = min(y + n, floor)
        if ey - y < 8:
            continue
        cx = x + dx * 0.35 + rng.uniform(-5, 5)
        paths.append(f"M{f(x)} {f(y)}Q{f(cx)} {f((y + ey) / 2)} {f(x + dx)} {f(ey)}")
    return "".join(paths)


def caps(rng, points, depth):
    """Snow lying along a ridge: a band below the crest with a ragged lower edge."""
    noise = Noise(rng)
    points = points[::2]
    bottom = [(x, y + depth * (0.45 + 0.55 * abs(noise.fbm(x / 23))) * (1 + max(0, -noise.fbm(x / 140)) * 1.6))
              for x, y in reversed(points)]
    return smooth(points) + "L" + smooth(bottom)[1:] + "Z"


def moss(rng, points, count, spread, width):
    dots = []
    for _ in range(count):
        x = rng.uniform(0, width)
        y = height_at(points, x) + abs(rng.gauss(0, spread)) + 1.5
        dots.append(f"M{f(x)} {f(y)}h{f(rng.uniform(1.5, 4.5))}")
    return "".join(dots)


def pines(rng, points, count, size, start, end):
    trees = []
    for _ in range(count):
        x = rng.uniform(start, end)
        base = height_at(points, x) + rng.uniform(4, 16)
        h = size * rng.uniform(0.6, 1.25)
        tiers = rng.randint(3, 5)
        trees.append(f"M{f(x)} {f(base)}v{f(-h)}")
        for t in range(tiers):
            ty = base - h + (t + 0.6) * h / (tiers + 0.6)
            span, droop = h * (0.16 + 0.12 * t), h * 0.08
            trees.append(f"M{f(x - span)} {f(ty + droop)}Q{f(x)} {f(ty - droop)} {f(x + span)} {f(ty + droop)}")
    return "".join(trees)


FOLIAGE = {
    "plum": ("blossom", "#c8343a", "#f3d6d4"),
    "peach": ("blossom", "#e58aa0", "#fbe2e8"),
    "pear": ("blossom", "#f7f3ea", "#c9d8bd"),
    "peony": ("bloom", "#d2486a", "#f4c4cf"),
    "osmanthus": ("leafdot", "#3f5a3a", "#e6b23c"),
    "leaves": ("leaves", "#4f7a4c", "#7fa063"),
    "leaves_gold": ("leaves", "#a4863a", "#c9a64a"),
    "paulownia": ("leaves", "#7b8f45", "#c2ac4c"),
    "maple": ("leaves", "#b23a22", "#d8643a"),
    "willow": ("willow", "#9cbf6a", "#c9dc92"),
    "snowpine": ("needles", None, None),
    "bare": ("bare", None, None),
}


def tree(rng, kind, x, y, scale, ink, night):
    """A foreground tree on the rock: trunk and limbs, then the term's foliage."""
    style, main, second = FOLIAGE.get(kind, ("needles", None, None))
    if night and main:
        main, second = mix(main, NIGHT, 0.35), mix(second, NIGHT, 0.4)
    trunk, out = [], []
    pts, cx, cy = [(x, y)], x, y
    for _ in range(7):
        cx += rng.uniform(-4, 26) * scale
        cy -= rng.uniform(34, 52) * scale
        pts.append((cx, cy))
    trunk.append(smooth(pts))
    tips = []
    for i in range(2, 8):
        bx, by = pts[i]
        side = -1 if i % 2 else 1
        length = rng.uniform(70, 150) * scale * (1.1 - i / 12)
        ex, ey = bx + side * length, by - rng.uniform(-10, 26) * scale
        trunk.append(f"M{f(bx)} {f(by)}Q{f((bx + ex) / 2)} {f(by + 14 * scale)} {f(ex)} {f(ey)}")
        for _ in range(3):  # twigs
            t = rng.uniform(0.4, 1.0)
            tx, ty = bx + (ex - bx) * t, by + (ey - by) * t
            tx2, ty2 = tx + side * rng.uniform(10, 34) * scale, ty - rng.uniform(8, 30) * scale
            trunk.append(f"M{f(tx)} {f(ty)}L{f(tx2)} {f(ty2)}")
            tips.append((tx2, ty2))
        tips.append((ex, ey))
    out.append(f'<path d="{"".join(trunk)}" fill="none" stroke="{ink}" stroke-width="{f(10 * scale)}" '
               f'stroke-linecap="round" stroke-linejoin="round"/>')
    if style == "needles":
        needles, snow = [], []
        for tx, ty in tips[::2]:
            r = rng.uniform(20, 34) * scale
            for k in range(13):
                a = math.pi * (1.05 + k / 12 * 0.9)
                needles.append(f"M{f(tx)} {f(ty)}l{f(math.cos(a) * r)} {f(math.sin(a) * r * 0.55)}")
            snow.append(f'<ellipse cx="{f(tx)}" cy="{f(ty - r * 0.5)}" rx="{f(r * 0.95)}" ry="{f(r * 0.22)}"/>')
        out.append(f'<path d="{"".join(needles)}" fill="none" stroke="{ink}" stroke-width="{f(2 * scale)}" '
                   f'stroke-linecap="round"/>')
        if kind == "snowpine":
            out.append(f'<g fill="{"#cfd6df" if night else "#ffffff"}" opacity=".92">{"".join(snow)}</g>')
    elif style in ("blossom", "bloom"):
        petals, hearts = [], []
        size = 5.5 if style == "blossom" else 11
        for tx, ty in tips:
            for _ in range(rng.randint(2, 5) if style == "blossom" else 1):
                px, py = tx + rng.uniform(-14, 14) * scale, ty + rng.uniform(-12, 12) * scale
                r = size * scale * rng.uniform(0.7, 1.2)
                petals.append(f'<circle cx="{f(px)}" cy="{f(py)}" r="{f(r)}"/>')
                hearts.append(f'<circle cx="{f(px)}" cy="{f(py)}" r="{f(r * 0.35)}"/>')
        out.append(f'<g fill="{main}">{"".join(petals)}</g><g fill="{second}" opacity=".85">{"".join(hearts)}</g>')
    elif style in ("leaves", "leafdot"):
        leaves = []
        for tx, ty in tips:
            for _ in range(rng.randint(4, 8)):
                px, py = tx + rng.uniform(-22, 22) * scale, ty + rng.uniform(-16, 12) * scale
                a = rng.uniform(0, 180)
                col = main if rng.random() < 0.6 else second
                leaves.append(f'<ellipse cx="{f(px)}" cy="{f(py)}" rx="{f(9 * scale)}" ry="{f(4 * scale)}" '
                              f'transform="rotate({f(a)} {f(px)} {f(py)})" fill="{col}"/>')
        out.append(f'<g opacity=".92">{"".join(leaves)}</g>')
        if style == "leafdot":
            dots = "".join(f'<circle cx="{f(tx + rng.uniform(-18, 18) * scale)}" '
                           f'cy="{f(ty + rng.uniform(-12, 10) * scale)}" r="{f(2.2 * scale)}"/>'
                           for tx, ty in tips for _ in range(6))
            out.append(f'<g fill="{second}">{dots}</g>')
    elif style == "willow":
        strands = []
        for tx, ty in tips:
            for _ in range(3):
                length = rng.uniform(80, 200) * scale
                sway = rng.uniform(-18, 18) * scale
                strands.append(f"M{f(tx)} {f(ty)}q{f(sway)} {f(length * 0.5)} {f(sway * 0.4)} {f(length)}")
        out.append(f'<path d="{"".join(strands)}" fill="none" stroke="{main}" stroke-width="{f(2.2 * scale)}" '
                   f'stroke-linecap="round" opacity=".9"/>')
        buds = "".join(f'<circle cx="{f(tx)}" cy="{f(ty)}" r="{f(3 * scale)}"/>' for tx, ty in tips)
        out.append(f'<g fill="{second}">{buds}</g>')
    return "".join(out)


def falling(rng, width, height, count, color, kind):
    out = []
    for _ in range(count):
        x, y = rng.uniform(0, width), rng.uniform(0, height)
        if kind == "snow":
            out.append(f"M{f(x)} {f(y)}h.1")
        elif kind == "rain":
            out.append(f"M{f(x)} {f(y)}l-9 {f(rng.uniform(28, 46))}")
        else:
            a = rng.uniform(0, 180)
            out.append(f'<ellipse cx="{f(x)}" cy="{f(y)}" rx="7" ry="3.2" transform="rotate({f(a)} {f(x)} {f(y)})"/>')
    if kind == "snow":
        return (f'<path d="{"".join(out)}" stroke="{color}" stroke-width="5" stroke-linecap="round" opacity=".85"/>'
                f'<path d="{"".join(out[: len(out) // 2])}" stroke="{color}" stroke-width="9" '
                f'stroke-linecap="round" opacity=".45" transform="translate(37 53)"/>')
    if kind == "rain":
        return f'<path d="{"".join(out)}" stroke="{color}" stroke-width="1.2" stroke-linecap="round" opacity=".45"/>'
    return f'<g fill="{color}" opacity=".85">{"".join(out)}</g>'


def birds(rng, x, y, count, color, kind):
    out = []
    for i in range(count):
        if kind == "swallows":
            gx, gy = x + rng.uniform(-160, 160), y + rng.uniform(-70, 70)
            w = rng.uniform(9, 14)
            out.append(f"M{f(gx - w)} {f(gy - 4)}q{f(w * 0.6)} 2 {f(w)} 4q{f(w * 0.4)} -8 {f(w)} -6")
        else:
            gx = x + i * 26 + rng.uniform(-4, 4)
            gy = y + abs(i - count // 2) * 11 + rng.uniform(-3, 3)
            w = rng.uniform(6, 9)
            out.append(f"M{f(gx - w)} {f(gy - 2)}q{f(w * 0.5)} -3 {f(w)} 2q{f(w * 0.5)} -5 {f(w)} -2")
    return (f'<path d="{"".join(out)}" fill="none" stroke="{color}" stroke-width="2.2" '
            f'stroke-linecap="round" opacity=".75"/>')


def defs(p, uid):
    s0, s1, s2 = p["sky"]
    o0, o1, o2 = p["orb"]
    glow = 0.32 if p["night"] else 0.45
    out = ["<defs>",
           f'<linearGradient id="sky" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{s0}"/>'
           f'<stop offset=".55" stop-color="{s1}"/><stop offset=".8" stop-color="{s2}"/></linearGradient>',
           f'<radialGradient id="orb"><stop offset="0" stop-color="{o0}"/><stop offset=".82" stop-color="{o1}"/>'
           f'<stop offset="1" stop-color="{o2}"/></radialGradient>',
           f'<radialGradient id="glow"><stop offset="0" stop-color="{o1}" stop-opacity="{glow}"/>'
           f'<stop offset=".4" stop-color="{o2}" stop-opacity="{f(glow * 0.35)}"/>'
           f'<stop offset="1" stop-color="{o2}" stop-opacity="0"/></radialGradient>']
    for i, c in enumerate(p["ranges"]):
        out.append(f'<linearGradient id="r{i}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{c}"/>'
                   f'<stop offset="{f(0.55 + i * 0.06)}" stop-color="{c}" stop-opacity="{f(0.9 - i * 0.04)}"/>'
                   f'<stop offset="1" stop-color="{p["haze"]}" stop-opacity="{f(0.25 + i * 0.1)}"/></linearGradient>')
    w0, w1, w2 = p["water"]
    out += [f'<linearGradient id="water" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{w0}"/>'
            f'<stop offset=".45" stop-color="{w1}"/><stop offset="1" stop-color="{w2}"/></linearGradient>',
            '<filter id="soft" x="-20%" y="-50%" width="140%" height="200%"><feGaussianBlur stdDeviation="28"/></filter>',
            '<filter id="halo" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="6"/></filter>',
            '<filter id="grain" x="0" y="0" width="100%" height="100%"><feTurbulence type="fractalNoise" '
            f'baseFrequency=".85" numOctaves="2" seed="{uid}"/><feColorMatrix values="0 0 0 0 .2 0 0 0 0 .14 '
            '0 0 0 0 .1 0 0 0 -1.4 1.1"/></filter>',
            '<linearGradient id="reflect" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff" '
            'stop-opacity=".5"/><stop offset=".6" stop-color="#fff" stop-opacity="0"/></linearGradient>',
            '<mask id="fade"><rect width="100%" height="100%" fill="url(#reflect)"/></mask>',
            f'<linearGradient id="rock" x1="0" y1="0" x2=".4" y2="1"><stop offset="0" stop-color="{p["ranges"][5]}"/>'
            f'<stop offset=".45" stop-color="{p["ink"]}"/></linearGradient>',
            "</defs>"]
    return out


def water_features(rng, out, p, cfg, width, shore, height):
    if cfg.get("ice"):
        plates = []
        for _ in range(int(width / 60)):
            x, y = rng.uniform(0, width), shore + 10 + rng.random() ** 1.4 * (height - shore - 20)
            rx = rng.uniform(40, 160) * (0.5 + (y - shore) / 300)
            plates.append(f'<ellipse cx="{f(x)}" cy="{f(y)}" rx="{f(rx)}" ry="{f(rx * 0.12)}"/>')
        out.append(f'<g fill="{"#8a93a3" if p["night"] else "#ffffff"}" opacity=".55">{"".join(plates)}</g>')
    lotus = cfg.get("lotus", 0)
    if lotus:
        leaf, flower = ("#2f5b3f", "#e48aa2") if not p["night"] else ("#13241a", "#8a5a66")
        pads, blooms = [], []
        for _ in range(int(width / 18 * lotus)):
            y = shore + 18 + rng.random() ** 1.2 * (height - shore - 30)
            x = rng.uniform(0, width)
            r = rng.uniform(14, 30) * (0.45 + (y - shore) / 260)
            pads.append(f'<ellipse cx="{f(x)}" cy="{f(y)}" rx="{f(r)}" ry="{f(r * 0.32)}"/>')
            if rng.random() < 0.18 * lotus:
                s = r * 0.5
                blooms.append(f"M{f(x - s)} {f(y - s * 0.6)}Q{f(x)} {f(y - s * 2.2)} {f(x + s)} {f(y - s * 0.6)}"
                              f"Q{f(x)} {f(y + s * 0.1)} {f(x - s)} {f(y - s * 0.6)}Z")
        out.append(f'<g fill="{leaf}" opacity=".85">{"".join(pads)}</g>')
        out.append(f'<path d="{"".join(blooms)}" fill="{flower}"/>')
    field = cfg.get("field")
    if field:
        col = {"wheat": "#c9a74a", "rice": "#7fae5a"}[field]
        if p["night"]:
            col = mix(col, NIGHT, 0.6)
        rows = []
        for r in range(14):
            y = shore + 10 + r * 9 + r * r * 0.6
            for _ in range(int(width / 30)):
                rows.append(f"M{f(rng.uniform(width * 0.35, width))} {f(y)}l{f(rng.uniform(-2, 2))} {f(-6 - r * 0.6)}")
        out.append(f'<path d="{"".join(rows)}" stroke="{col}" stroke-width="2.2" stroke-linecap="round" opacity=".8"/>')


def weather(rng, out, cfg, width, height, night, scale=1.0):
    if cfg.get("falling"):
        out.append(falling(rng, width, height, int(34 * scale), cfg["falling"] if not night
                           else mix(cfg["falling"], NIGHT, 0.4), "leaves"))
    if cfg.get("snow"):
        out.append(falling(rng, width, height, int(cfg["snow"] * 2 * scale), "#d9dee8" if night else "#ffffff", "snow"))
    if cfg.get("rain"):
        out.append(falling(rng, width, height, int(cfg["rain"] * 3 * scale), "#8b92a0" if night else "#6d7a80", "rain"))


def landscape(key, season, cfg, night):
    W, H, SHORE = 2400, 1350, 1085
    p = palette(season, cfg, night)
    rng = random.Random(f"{key}:land")
    out = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" preserveAspectRatio="xMidYMax slice">',
           "<!-- Generated by tools/brand/shanshui.py. Edit the script, not this file. -->"]
    out += defs(p, sum(map(ord, key)) % 97)
    out.append(f'<rect width="{W}" height="{H}" fill="url(#sky)"/>')
    if night:
        sky = random.Random(f"{key}:stars")
        dots = "".join(f"M{f(sky.uniform(0, W))} {f(sky.uniform(0, 620) ** 1.08)}h.1" for _ in range(110))
        out.append(f'<path d="{dots}" stroke="#f3e6cf" stroke-width="2.2" stroke-linecap="round" opacity=".55"/>')
    ox, oy, orad = 1720, 300, 92
    if cfg.get("high"):
        oy = 200
    if cfg.get("lowsun") and not night:
        oy, orad = 560, 118
    if cfg.get("fullmoon") and night:
        orad = 120
    if cfg.get("heat") and not night:
        orad = 110
    shown = not cfg.get("storm") or night
    if shown:
        glow_r = orad * (7 if cfg.get("heat") and not night else 5)
        out.append(f'<circle cx="{ox}" cy="{oy}" r="{glow_r}" fill="url(#glow)"/>')
        out.append(f'<circle cx="{ox}" cy="{oy}" r="{orad}" fill="url(#orb)"/>')
    clouds = "".join(f'<ellipse cx="{f(rng.uniform(-100, W + 100))}" cy="{f(rng.uniform(120, 560))}" '
                     f'rx="{f(rng.uniform(180, 460))}" ry="{f(rng.uniform(8, 26))}"/>'
                     for _ in range(int(9 * cfg.get("clouds", 1) + (8 if cfg.get("storm") else 0))))
    cloud_col = "#6e7480" if cfg.get("storm") and not night else p["mist"]
    out.append(f'<g fill="{cloud_col}" opacity=".6" filter="url(#soft)">{clouds}</g>')
    if cfg.get("birds"):
        bird_col = mix(p["ink"], p["sky"][1], 0.25)
        out.append(birds(rng, 1330, 430, 7, bird_col, "geese") if cfg["birds"] == "geese"
                   else birds(rng, 1100, 520, 9, bird_col, "swallows"))

    layers = [
        (700, [(260, 260, 120), (980, 190, 140), (1900, 300, 110), (2260, 160, 120)], 40, 150),
        (780, [(520, 300, 90), (1320, 220, 120), (2080, 250, 95)], 46, 130),
        (860, [(140, 250, 80), (760, 330, 78), (1560, 260, 90), (2350, 230, 85)], 52, 110),
        (940, [(380, 310, 70), (1120, 220, 85), (1820, 360, 66)], 50, 95),
        (1010, [(60, 300, 60), (700, 220, 70), (1400, 180, 80), (2200, 310, 60)], 44, 85),
        (1060, [(1640, 260, 55), (2020, 180, 70), (420, 150, 90)], 36, 70),
    ]
    shape_rng = random.Random(20261214)  # one range for every term, so the season is what changes
    mist_alpha = min(0.85, (0.38 if night else 0.62) * cfg.get("mist", 1))
    snow_col = "#c9d0da" if night else "#ffffff"
    ridges = []
    for i, (base, peaks, detail, scale) in enumerate(layers):
        pts = ridge(shape_rng, W, base, peaks, detail, scale)
        ridges.append(pts)
        out.append(f'<path d="{smooth(pts)}L{W + 60} {SHORE + 4}L-60 {SHORE + 4}Z" fill="url(#r{i})"/>')
        if cfg.get("caps"):
            out.append(f'<path d="{caps(rng, pts, (14 + i * 6) * cfg["caps"])}" fill="{snow_col}" '
                       f'opacity="{f(0.55 + i * 0.06)}"/>')
        if i >= 1:
            count = [0, 160, 260, 320, 380, 320][i]
            length = [0, 70, 110, 150, 170, 150][i]
            out.append(f'<path d="{cun(rng, pts, count, length, 0.45, SHORE, W)}" fill="none" '
                       f'stroke="{p["texture"][min(i - 1, 4)]}" stroke-width="{f(0.7 + i * 0.18)}" '
                       f'stroke-linecap="round" opacity="{f(0.22 + i * 0.05)}"/>')
        if i >= 3:
            dot_col = snow_col if cfg.get("frost") and i == 3 else p["moss"]
            out.append(f'<path d="{moss(rng, pts, 140 + i * 40, 10 + i * 3, W)}" fill="none" stroke="{dot_col}" '
                       f'stroke-width="{f(1.6 + i * 0.35)}" stroke-linecap="round" opacity="{f(0.28 + i * 0.06)}"/>')
        if i == 4:
            out.append(f'<path d="{pines(rng, pts, 80, 26, 0, W)}" fill="none" stroke="{p["moss"]}" '
                       f'stroke-width="2" stroke-linecap="round" opacity=".55"/>')
        if i == 5:
            out.append(f'<path d="{pines(rng, pts, 60, 40, 1450, 2300)}" fill="none" stroke="{p["ink"]}" '
                       f'stroke-width="2.6" stroke-linecap="round" opacity=".7"/>')
        if i < len(layers) - 1:
            out.append(f'<ellipse cx="{f(rng.uniform(600, 1800))}" cy="{base + 40}" rx="{f(rng.uniform(900, 1400))}" '
                       f'ry="46" fill="{p["mist"]}" opacity="{f(mist_alpha)}" filter="url(#soft)"/>')

    near = ridges[5]
    px, s = 1585, 1.15
    py = height_at(near, px) + 10
    roof = (f"M{f(px - 26 * s)} {f(py - 30 * s)}Q{f(px - 14 * s)} {f(py - 33 * s)} {f(px)} {f(py - 50 * s)}"
            f"Q{f(px + 14 * s)} {f(py - 33 * s)} {f(px + 26 * s)} {f(py - 30 * s)}"
            f"Q{f(px + 18 * s)} {f(py - 30 * s)} {f(px + 15 * s)} {f(py - 27 * s)}H{f(px - 15 * s)}"
            f"Q{f(px - 18 * s)} {f(py - 30 * s)} {f(px - 26 * s)} {f(py - 30 * s)}Z")
    posts = "".join(f"M{f(px + dx * s)} {f(py - 27 * s)}v{f(24 * s)}" for dx in (-14, -5, 5, 14))
    out.append(f'<path d="{roof}" fill="{p["ink"]}"/>')
    out.append(f'<path d="{posts}M{f(px - 19 * s)} {f(py - 3 * s)}h{f(38 * s)}" fill="none" stroke="{p["ink"]}" '
               f'stroke-width="2.4" stroke-linecap="round"/>')
    if night:
        out.append(f'<circle cx="{px}" cy="{f(py - 16)}" r="22" fill="#f2a15a" opacity=".35" filter="url(#halo)"/>')
        out.append(f'<circle cx="{px}" cy="{f(py - 16)}" r="3.2" fill="#f2a15a"/>')

    out.append(f'<rect x="0" y="{SHORE}" width="{W}" height="{H - SHORE}" fill="url(#water)"/>')
    out.append(f'<g transform="translate(0 {2 * SHORE}) scale(1 -1)" opacity=".22" mask="url(#fade)">'
               f'<path d="{smooth(near)}L{W + 60} {SHORE}L-60 {SHORE}Z" fill="{p["ranges"][5]}"/></g>')
    ripples = []
    for _ in range(200):
        y = SHORE + 6 + (rng.random() ** 1.7) * (H - SHORE - 10)
        ripples.append(f"M{f(rng.uniform(-40, W))} {f(y)}h{f(rng.uniform(20, 140) * (0.4 + (y - SHORE) / 300))}")
    out.append(f'<path d="{"".join(ripples)}" stroke="{p["ripple"]}" stroke-width="1.3" '
               f'stroke-linecap="round" opacity=".35"/>')
    if shown:
        glints = []
        for k in range(34):
            w = (orad * 1.4) * (1 - k / 40) * rng.uniform(0.4, 1.0)
            glints.append(f"M{f(ox - w / 2 + rng.uniform(-14, 14))} {f(SHORE + 8 + k * 7.5)}h{f(w)}")
        out.append(f'<path d="{"".join(glints)}" stroke="{"#e9d6ae" if night else p["orb"][0]}" stroke-width="2.6" '
                   f'stroke-linecap="round" opacity=".5"/>')
    water_features(rng, out, p, cfg, W, SHORE, H)
    bx, by, bs = 880, SHORE + 92, 1.6
    out.append(f'<path d="M{f(bx - 34 * bs)} {f(by - 4 * bs)}Q{bx} {f(by + 7 * bs)} {f(bx + 38 * bs)} {f(by - 6 * bs)}'
               f'Q{bx} {f(by + bs)} {f(bx - 34 * bs)} {f(by - 4 * bs)}Z'
               f'M{f(bx - 2 * bs)} {f(by - 16 * bs)}q{f(6 * bs)} {f(-7 * bs)} {f(13 * bs)} 0z" fill="{p["ink"]}"/>')
    out.append(f'<path d="M{f(bx + 6 * bs)} {f(by - 2 * bs)}l{f(-2 * bs)} {f(-13 * bs)}M{f(bx + 8 * bs)} {f(by - 9 * bs)}'
               f'l{f(34 * bs)} {f(-22 * bs)}" stroke="{p["ink"]}" stroke-width="2" stroke-linecap="round"/>')

    rock = [(-80, H), (-80, 1040), (40, 990), (150, 1000), (250, 1050), (330, 1120), (420, 1210), (520, H)]
    out.append(f'<path d="{smooth(rock)}Z" fill="url(#rock)"/>')
    out.append(f'<path d="{cun(rng, rock[1:], 120, 120, 0.35, H, W)}" fill="none" stroke="{p["texture"][2]}" '
               f'stroke-width="1.4" stroke-linecap="round" opacity=".35"/>')
    if cfg.get("caps") or cfg.get("snow"):
        out.append(f'<path d="{caps(rng, rock[1:-1], 18)}" fill="{snow_col}" opacity=".85"/>')
    out.append(tree(rng, cfg["tree"], 140, 1000, 1.25, p["ink"], night))
    reeds = "".join(f"M{f(x)} {f(H - 80 + rng.uniform(0, 14))}q{f(lean * 0.3)} {f(-h * 0.6)} {f(lean)} {f(-h)}"
                    for x, h, lean in ((rng.uniform(2000, 2400), rng.uniform(40, 120), rng.uniform(-18, 30))
                                       for _ in range(70)))
    reed_col = mix(p["ink"], "#c9a74a", 0.35) if season == "autumn" else p["ink"]
    out.append(f'<path d="{reeds}" fill="none" stroke="{reed_col}" stroke-width="1.8" stroke-linecap="round" opacity=".75"/>')
    if cfg.get("flowers") == "chrysanthemum":
        heads = "".join(f'<circle cx="{f(rng.uniform(1960, 2380))}" cy="{f(H - rng.uniform(70, 150))}" '
                        f'r="{f(rng.uniform(6, 11))}"/>' for _ in range(26))
        out.append(f'<g fill="{"#7a6420" if night else "#e2b22e"}">{heads}</g>')
    if cfg.get("dew"):
        dew = "".join(f'<circle cx="{f(rng.uniform(1990, 2400))}" cy="{f(H - rng.uniform(80, 190))}" r="2.4"/>'
                      for _ in range(40))
        out.append(f'<g fill="#ffffff" opacity=".8">{dew}</g>')
    if cfg.get("fireflies") and night:
        flies = "".join(f'<circle cx="{f(rng.uniform(300, 2300))}" cy="{f(rng.uniform(880, 1300))}" r="2.6"/>'
                        for _ in range(60))
        out.append(f'<g fill="#e8f08a" opacity=".85" filter="url(#halo)">{flies}</g><g fill="#f4f8c0">{flies}</g>')
    weather(rng, out, cfg, W, H, night)
    out.append(f'<rect width="{W}" height="{H}" filter="url(#grain)" opacity="{".09" if night else ".07"}"/>')
    out.append("</svg>")
    return "\n".join(out) + "\n"


def rail(key, name, season, cfg):
    """The project rail: a tall close-up of the same season, plus the term's seal."""
    W, H, SHORE = 600, 1800, 1560
    p = palette(season, cfg, False)
    rng = random.Random(f"{key}:rail")
    out = [f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" preserveAspectRatio="xMidYMax slice">',
           "<!-- Generated by tools/brand/shanshui.py. Edit the script, not this file. -->"]
    out += defs(p, sum(map(ord, key)) % 89)
    out.append(f'<rect width="{W}" height="{H}" fill="url(#sky)"/>')
    shape_rng = random.Random(f"{key}:railshape")
    ranges = [(1160, [(140, 300, 70), (470, 380, 60)], 40, 90),
              (1300, [(60, 260, 60), (380, 300, 55)], 40, 70),
              (1440, [(300, 220, 70), (560, 160, 50)], 32, 60)]
    for i, (base, peaks, detail, scale) in enumerate(ranges):
        pts = ridge(shape_rng, W, base, peaks, detail, scale)
        out.append(f'<path d="{smooth(pts)}L{W + 60} {SHORE + 4}L-60 {SHORE + 4}Z" fill="url(#r{3 + i})"/>')
        if cfg.get("caps"):
            out.append(f'<path d="{caps(rng, pts, (16 + i * 6) * cfg["caps"])}" fill="#ffffff" opacity=".8"/>')
        out.append(f'<path d="{cun(rng, pts, 90 + i * 30, 120, 0.45, SHORE, W)}" fill="none" '
                   f'stroke="{p["texture"][2 + i // 2]}" stroke-width="{f(1 + i * 0.3)}" stroke-linecap="round" opacity=".3"/>')
        out.append(f'<ellipse cx="300" cy="{base + 50}" rx="420" ry="40" fill="{p["mist"]}" '
                   f'opacity="{f(min(0.85, 0.6 * cfg.get("mist", 1)))}" filter="url(#soft)"/>')
    out.append(f'<rect x="0" y="{SHORE}" width="{W}" height="{H - SHORE}" fill="url(#water)"/>')
    water_features(rng, out, p, cfg, W, SHORE, H)
    # A tree leaning in from the left edge, as on a fan.
    out.append(tree(rng, cfg["tree"], -30, 1700, 1.55, p["ink"], False))
    weather(rng, out, cfg, W, H, False, 0.4)
    sx, sy = 480, 1240
    glyphs = "".join(f'<text x="{sx + 34}" y="{sy + 56 + 50 * k}" text-anchor="middle" font-size="40" fill="#fffaf5" '
                     f'font-family="{SERIF}" font-weight="700">{ch}</text>' for k, ch in enumerate(name))
    out.append(f'<g transform="rotate(-3 {sx + 34} {sy + 64})"><rect x="{sx}" y="{sy}" width="68" height="128" rx="6" '
               f'fill="{SEAL}" opacity=".9"/><rect x="{sx + 5}" y="{sy + 5}" width="58" height="118" rx="3" fill="none" '
               f'stroke="#fbe8e4" stroke-width="1.5" opacity=".7"/>{glyphs}</g>')
    out.append(f'<rect width="{W}" height="{H}" filter="url(#grain)" opacity=".07"/>')
    out.append("</svg>")
    return "\n".join(out) + "\n"


def outputs():
    for key, name, season, cfg in TERMS:
        yield f"{key}-day.svg", lambda k=key, s=season, c=cfg: landscape(k, s, c, False)
        yield f"{key}-night.svg", lambda k=key, s=season, c=cfg: landscape(k, s, c, True)
        yield f"{key}-rail.svg", lambda k=key, n=name, s=season, c=cfg: rail(k, n, s, c)


def main(argv):
    check = "--check" in argv
    stale, total = [], 0
    OUT.mkdir(parents=True, exist_ok=True)
    for name, make in outputs():
        svg = make()
        total += len(svg.encode())
        path = OUT / name
        if check:
            if not path.exists() or path.read_text() != svg:
                stale.append(name)
        else:
            path.write_text(svg)
    if stale:
        print("Stale: " + ", ".join(stale), file=sys.stderr)
        return 1
    print(f"{len(TERMS) * 3} files, {total // 1024} KiB")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
