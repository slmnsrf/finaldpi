"""Renders FinalDPI's icons from the "Ayrık" mark geometry (docs/design/mockups/logo.svg).

Mark on a 16-unit grid: left half-disc centre (7, 9) r 6 (x <= 7), right half-disc centre (9, 7) r 6 (x >= 9).
Outputs to src/FinalDPI.App/Assets/:
  FinalDPI.ico                       app icon: ink mark on the yellow key (16..256)
  tray-{light,dark}-{plain,ok,warn,error}.ico   tray icons; mark in taskbar ink, status badge cut out
Usage: python build/make-icons.py
"""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
OUT = ROOT / "src" / "FinalDPI.App" / "Assets"
SS = 16  # supersampling factor per grid unit

INK = {"light": (0x1B, 0x1B, 0x1B, 255), "dark": (0xF3, 0xF3, 0xF3, 255)}
BADGE = {
    "light": {"ok": (0x1A, 0x7A, 0x3A, 255), "warn": (0xA0, 0x4E, 0x00, 255), "error": (0xC0, 0x29, 0x1C, 255)},
    "dark": {"ok": (0x5D, 0xC4, 0x7C, 255), "warn": (0xF2, 0x9B, 0x45, 255), "error": (0xFF, 0x7B, 0x6E, 255)},
}
ACCENT = (0xF5, 0xBD, 0x00, 255)
SIZES = [16, 20, 24, 32, 40, 48, 64, 256]


def mark(draw: ImageDraw.ImageDraw, unit: float, ox: float, oy: float, color):
    """Draws the two offset half-discs. unit = pixels per grid unit."""
    # left half: circle centre (7,9) r6, keep x <= 7 -> pieslice 90..270
    draw.pieslice([ox + (7 - 6) * unit, oy + (9 - 6) * unit, ox + (7 + 6) * unit, oy + (9 + 6) * unit], 90, 270, fill=color)
    # right half: circle centre (9,7) r6, keep x >= 9 -> pieslice 270..90
    draw.pieslice([ox + (9 - 6) * unit, oy + (7 - 6) * unit, ox + (9 + 6) * unit, oy + (7 + 6) * unit], 270, 90, fill=color)


def app_icon(size: int) -> Image.Image:
    big = size * SS
    img = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    radius = big * 0.22
    d.rounded_rectangle([0, 0, big - 1, big - 1], radius=radius, fill=ACCENT)
    unit = big / 16 * 0.70
    off = (big - 16 * unit) / 2
    mark(d, unit, off, off, INK["light"])
    return img.resize((size, size), Image.LANCZOS)


def tray_icon(size: int, theme: str, state: str) -> Image.Image:
    big = size * SS
    unit = big / 16
    glyph = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    mark(ImageDraw.Draw(glyph), unit, 0, 0, INK[theme])
    if state != "plain":
        # cut a 3.75-unit circle out of the mark around the badge (1 unit gap)
        cut = Image.new("L", (big, big), 255)
        ImageDraw.Draw(cut).ellipse([(13 - 3.75) * unit, (13 - 3.75) * unit, (13 + 3.75) * unit, (13 + 3.75) * unit], fill=0)
        alpha = Image.composite(glyph.getchannel("A"), Image.new("L", (big, big), 0), cut)
        glyph.putalpha(alpha)
        d = ImageDraw.Draw(glyph)
        c = BADGE[theme][state]
        if state == "ok":
            d.ellipse([(13 - 2.5) * unit, (13 - 2.5) * unit, (13 + 2.5) * unit, (13 + 2.5) * unit], fill=c)
        elif state == "warn":
            d.polygon([(13 * unit, 10.3 * unit), (15.7 * unit, 15.4 * unit), (10.3 * unit, 15.4 * unit)], fill=c)
        else:
            d.rectangle([10.75 * unit, 10.75 * unit, 15.25 * unit, 15.25 * unit], fill=c)
    return glyph.resize((size, size), Image.LANCZOS)


def save_ico(frames: list[Image.Image], path: Path):
    frames = sorted(frames, key=lambda f: f.size[0])
    frames[-1].save(path, format="ICO", sizes=[f.size for f in frames], append_images=frames[:-1])


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    save_ico([app_icon(s) for s in SIZES], OUT / "FinalDPI.ico")
    app_icon(256).save(OUT / "FinalDPI-256.png")
    for theme in ("light", "dark"):
        for state in ("plain", "ok", "warn", "error"):
            save_ico([tray_icon(s, theme, state) for s in (16, 20, 24, 32, 40, 48)], OUT / f"tray-{theme}-{state}.ico")
    print("icons written to", OUT)


if __name__ == "__main__":
    main()
