#!/usr/bin/env python3
"""
Atmosphere Sync mark generator - single source of truth for the plugin logo.

The mark ("Orbit", picked by Didier on 2026-12-09 from round 1 of the logo study):
a warm planet with one ring on a night-blue rounded tile. The two cream dots on the
ring are your films, songs and books travelling round to your account.
Geometry is frozen: it is the exact drawing from the approved study
(~/Hermes/Agents/dev/atmosphere-sync-logo/round-01/template.html, function orbit).

Run from this folder:
    uv run --with resvg-py python3 generate.py          # write everything
    uv run --with resvg-py python3 generate.py --check  # fail if any output is stale

Writes:
    atmosphere-sync-mark.svg / .png        full colour on its tile (1024 px)
    atmosphere-sync-mark-black.svg / .png  single ink, no tile, for light backgrounds
    atmosphere-sync-mark-white.svg / .png  single ink, no tile, for dark backgrounds
    ../icon.svg                            = atmosphere-sync-mark.svg
    ../Jellyfin.Plugin.AtmosphereSync/thumb.png   catalog image (= the colour PNG)
    the inline mark between <!-- mark:start --> and <!-- mark:end --> in the admin
    page and the Connect page (Web/Configuration.html, Web/connect.html)
"""
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
PLUGIN = os.path.join(REPO, "Jellyfin.Plugin.AtmosphereSync")

# ---- palette (locked with the mark) -------------------------------------------
NIGHT1 = "#1B1F48"  # tile top, and the gap where the ring passes in front of the planet
NIGHT2 = "#2C3A78"  # tile bottom
ROSE = "#F2668B"
AMBER = "#FFA45C"
SKY = "#9ED3FF"
CREAM = "#FFF4E6"

# ---- frozen geometry (240 x 240 design box) --------------------------------------
RX, RY, ROT = 98, 30, -22   # ring
PLANET_R = 50
RING_W, GAP_W = 9, 15
DOTS = [(120 - RX * 0.62, 120 + RY * 0.785, 9), (120 + RX * 0.97, 120 + RY * 0.24, 7)]
FRONT = f"M {120 - RX},120 A {RX} {RY} 0 0 0 {120 + RX},120"


def _n(v):
    return f"{v:.3f}".rstrip("0").rstrip(".")


def mark_color(p="as", size=None):
    """Full colour on the tile. p prefixes every id so several copies can share one page."""
    wh = f' width="{size}" height="{size}"' if size else ""
    dots = "".join(f'<circle cx="{_n(x)}" cy="{_n(y)}" r="{r}" fill="{CREAM}"/>' for x, y, r in DOTS)
    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 240"{wh} role="img" aria-label="Atmosphere Sync">'
        f'<defs>'
        f'<linearGradient id="{p}-bg" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="{NIGHT1}"/><stop offset="1" stop-color="{NIGHT2}"/></linearGradient>'
        f'<clipPath id="{p}-tile"><rect width="240" height="240" rx="54"/></clipPath>'
        f'<linearGradient id="{p}-pl" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="{AMBER}"/><stop offset="1" stop-color="{ROSE}"/></linearGradient>'
        f'<clipPath id="{p}-planet"><circle cx="120" cy="120" r="{PLANET_R}"/></clipPath>'
        f'</defs>'
        f'<rect width="240" height="240" rx="54" fill="url(#{p}-bg)"/>'
        f'<g clip-path="url(#{p}-tile)"><g transform="rotate({ROT} 120 120)">'
        f'<ellipse cx="120" cy="120" rx="{RX}" ry="{RY}" fill="none" stroke="{SKY}" stroke-width="{RING_W}"/>'
        f'<circle cx="120" cy="120" r="{PLANET_R}" fill="url(#{p}-pl)"/>'
        f'<path d="{FRONT}" fill="none" stroke="{NIGHT1}" stroke-width="{GAP_W}" clip-path="url(#{p}-planet)"/>'
        f'<path d="{FRONT}" fill="none" stroke="{SKY}" stroke-width="{RING_W}"/>'
        f'{dots}</g></g></svg>'
    )


def mark_mono(ink, p="asm", size=None):
    """Single ink, no tile: same planet, ring and dots, the gap knocked out (transparent)."""
    wh = f' width="{size}" height="{size}"' if size else ""
    dots = "".join(f'<circle cx="{_n(x)}" cy="{_n(y)}" r="{r}" fill="{ink}"/>' for x, y, r in DOTS)
    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 240"{wh} role="img" aria-label="Atmosphere Sync">'
        f'<defs><clipPath id="{p}-planet"><circle cx="120" cy="120" r="{PLANET_R}"/></clipPath>'
        f'<mask id="{p}-gap" maskUnits="userSpaceOnUse" x="-40" y="-40" width="320" height="320">'
        f'<rect x="-40" y="-40" width="320" height="320" fill="#fff"/>'
        f'<path d="{FRONT}" fill="none" stroke="#000" stroke-width="{GAP_W}" clip-path="url(#{p}-planet)"/></mask></defs>'
        f'<g transform="rotate({ROT} 120 120)">'
        f'<g mask="url(#{p}-gap)">'
        f'<ellipse cx="120" cy="120" rx="{RX}" ry="{RY}" fill="none" stroke="{ink}" stroke-width="{RING_W}"/>'
        f'<circle cx="120" cy="120" r="{PLANET_R}" fill="{ink}"/></g>'
        f'<path d="{FRONT}" fill="none" stroke="{ink}" stroke-width="{RING_W}"/>'
        f'{dots}</g></svg>'
    )


# Inline copies in the two pages: (file, size in px, id prefix)
INLINE = [
    (os.path.join(PLUGIN, "Web", "Configuration.html"), 44, "asAdm"),
    (os.path.join(PLUGIN, "Web", "connect.html"), 40, "asCon"),
]
MARKER = re.compile(r"(<!-- mark:start -->)(.*?)(<!-- mark:end -->)", re.S)


def outputs():
    """path -> bytes for every generated file."""
    from resvg_py import svg_to_bytes

    def png(svg, px):
        sized = svg.replace('viewBox="0 0 240 240"', f'viewBox="0 0 240 240" width="{px}" height="{px}"', 1)
        return bytes(svg_to_bytes(svg_string=sized))

    out = {}
    color = mark_color()
    for name, svg in [("atmosphere-sync-mark", color),
                      ("atmosphere-sync-mark-black", mark_mono("#000000")),
                      ("atmosphere-sync-mark-white", mark_mono("#FFFFFF"))]:
        out[os.path.join(HERE, name + ".svg")] = (svg + "\n").encode()
        out[os.path.join(HERE, name + ".png")] = png(svg, 1024)
    out[os.path.join(REPO, "icon.svg")] = (color + "\n").encode()
    out[os.path.join(PLUGIN, "thumb.png")] = out[os.path.join(HERE, "atmosphere-sync-mark.png")]
    for path, px, prefix in INLINE:
        page = open(path, encoding="utf-8").read()
        if not MARKER.search(page):
            raise SystemExit(f"no <!-- mark:start --> ... <!-- mark:end --> in {path}")
        page = MARKER.sub(lambda m: m.group(1) + mark_color(prefix, px) + m.group(3), page, count=1)
        out[path] = page.encode("utf-8")
    return out


def main():
    check = "--check" in sys.argv
    stale = []
    for path, data in outputs().items():
        old = open(path, "rb").read() if os.path.exists(path) else None
        if old == data:
            continue
        if check:
            stale.append(os.path.relpath(path, REPO))
        else:
            with open(path, "wb") as f:
                f.write(data)
            print("wrote", os.path.relpath(path, REPO))
    if check:
        print("stale:", ", ".join(stale) if stale else "none")
        sys.exit(1 if stale else 0)


if __name__ == "__main__":
    main()
