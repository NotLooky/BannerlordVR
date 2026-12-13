"""Draws the Quest 3 (Touch) button glyphs that replace the game's Xbox key icons.

    python tools/make_vr_glyphs.py            -> module/GUI/VrGlyphs/*.png + preview.png

120x120 like the vanilla General\\InputKeys cells, drawn at 4x and downsampled.
Vanilla palette: dark plate, parchment rim and ink (the tips text colour #F4E1C4).
"""
import math
import os
import sys

from PIL import Image, ImageDraw, ImageFilter, ImageFont

S = 4                      # supersample
N = 120 * S                # canvas
C = N // 2
OUT = os.path.join(os.path.dirname(__file__), "..", "module", "GUI", "VrGlyphs")

PLATE = (30, 23, 17, 238)
RIM_DARK = (120, 92, 56, 255)
RIM = (214, 186, 136, 255)
INK = (244, 225, 196, 255)
DIM = (244, 225, 196, 150)
FONT = r"C:\Windows\Fonts\georgiab.ttf"


def font(px):
    return ImageFont.truetype(FONT, px * S)


def canvas():
    return Image.new("RGBA", (N, N), (0, 0, 0, 0))


def shadow(img, shape):
    """Soft drop shadow under the plate, so the glyph reads on bright UI too."""
    sh = canvas()
    shape(ImageDraw.Draw(sh), (0, 0, 0, 150), 3 * S)
    sh = sh.filter(ImageFilter.GaussianBlur(4 * S))
    img.alpha_composite(sh)


def plate_circle(img, r=52, cx=C, cy=C):
    r *= S
    box = lambda o: (cx - r + o, cy - r + o, cx + r - o, cy + r - o)
    shadow(img, lambda d, col, off: d.ellipse(tuple(v + off for v in box(0)), fill=col))
    d = ImageDraw.Draw(img)
    d.ellipse(box(0), fill=RIM_DARK)
    d.ellipse(box(2 * S), fill=RIM)
    d.ellipse(box(6 * S), fill=PLATE)
    # faint inner highlight along the top, like the vanilla bevel
    d.arc(box(9 * S), 200, 340, fill=(244, 225, 196, 45), width=2 * S)


def plate_round(img, w=104, h=104, rad=22):
    w, h, rad = w * S, h * S, rad * S
    x0, y0 = C - w // 2, C - h // 2
    box = lambda o: (x0 + o, y0 + o, x0 + w - o, y0 + h - o)
    shadow(img, lambda d, col, off: d.rounded_rectangle(tuple(v + off for v in box(0)), rad, fill=col))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle(box(0), rad, fill=RIM_DARK)
    d.rounded_rectangle(box(2 * S), rad - 2 * S, fill=RIM)
    d.rounded_rectangle(box(6 * S), rad - 6 * S, fill=PLATE)
    d.arc((x0 + 9 * S, y0 + 9 * S, x0 + 9 * S + 2 * rad, y0 + 9 * S + 2 * rad), 190, 260, fill=(244, 225, 196, 45), width=2 * S)


def text(img, s, px, cx=C, cy=C, fill=INK):
    d = ImageDraw.Draw(img)
    d.text((cx, cy), s, font=font(px), fill=fill, anchor="mm")


def side_tag(img, side, corner="br"):
    """Small L / R in a corner: the hand the button is on."""
    x = C + 29 * S if corner[1] == "r" else C - 29 * S
    y = C + 27 * S if corner[0] == "b" else C - 27 * S
    text(img, side, 30, x, y)


def face(letter, side=None):
    """A round face button. side: Index has A / B on both controllers - a small L / R."""
    img = canvas()
    plate_circle(img)
    if side is None:
        text(img, letter, 54, C, C + 2 * S)
    else:
        text(img, letter, 48, C - 6 * S, C - 2 * S)
        text(img, side, 22, C + 22 * S, C + 22 * S)
    return img


def menu():
    img = canvas()
    plate_circle(img)
    d = ImageDraw.Draw(img)
    for dy in (-15, 0, 15):
        y = C + dy * S
        d.rounded_rectangle((C - 22 * S, y - 4 * S, C + 22 * S, y + 4 * S), 4 * S, fill=INK)
    return img


def trigger(side):
    """Index trigger: LT / RT on the rounded plate (owner's call - lettering, not a drawing)."""
    img = canvas()
    plate_round(img)
    text(img, side + "T", 46, C, C + 2 * S)
    return img


def grip(side):
    """Side grip: L-Grip / R-Grip on the rounded plate, like LT / RT."""
    img = canvas()
    plate_round(img)
    text(img, side + "-Grip", 26, C, C + 2 * S)
    return img


def stick_cap(img, cx, cy, r, side=None, ring=True):
    d = ImageDraw.Draw(img)
    if ring:
        d.ellipse((cx - r, cy - r, cx + r, cy + r), outline=DIM, width=3 * S)
    rc = int(r * 0.62)
    d.ellipse((cx - rc, cy - rc, cx + rc, cy + rc), fill=INK)
    ri = int(rc * 0.78)
    d.ellipse((cx - ri, cy - ri, cx + ri, cy + ri), outline=PLATE, width=2 * S)
    if side:
        text(img, side, max(12, int(rc * 1.25) // S), cx, cy + S, fill=PLATE)


def stick(side, click=False):
    img = canvas()
    plate_circle(img)
    if click:
        stick_cap(img, C, C + 8 * S, 36 * S, side)
        press_mark(img, C, C - 33 * S, 9 * S)
    else:
        stick_cap(img, C, C, 40 * S, side)
    return img


def press_mark(img, cx, cy, s):
    """Downward chevron: 'press in'."""
    d = ImageDraw.Draw(img)
    d.polygon([(cx - s * 1.4, cy - s * 0.6), (cx + s * 1.4, cy - s * 0.6), (cx, cy + s * 0.9)], fill=INK)


def arrow(img, cx, cy, direction, length, width):
    d = ImageDraw.Draw(img)
    ang = {"up": -90, "down": 90, "left": 180, "right": 0}[direction]
    a = math.radians(ang)
    ux, uy = math.cos(a), math.sin(a)
    px, py = -uy, ux
    tip = (cx + ux * length, cy + uy * length)
    base = (cx + ux * (length - width * 2.2), cy + uy * (length - width * 2.2))
    d.line([(cx + ux * length * 0.15, cy + uy * length * 0.15), base], fill=INK, width=int(width))
    d.polygon([tip,
               (base[0] + px * width * 1.6, base[1] + py * width * 1.6),
               (base[0] - px * width * 1.6, base[1] - py * width * 1.6)], fill=INK)


def dpad(direction):
    """Hold the left stick in + push the right stick: the D-pad chord."""
    img = canvas()
    plate_round(img, 116, 116, 24)
    # left to right: [L pressed] + [R with the direction], filling the whole cell
    lx, ly = C - 31 * S, C + 7 * S
    stick_cap(img, lx, ly, 32 * S, "L", ring=False)
    press_mark(img, lx, ly - 30 * S, 7 * S)
    text(img, "+", 22, C, C + 5 * S, fill=INK)
    rx, ry = C + 30 * S, C + 6 * S
    d = ImageDraw.Draw(img)
    r = 20 * S
    d.ellipse((rx - r, ry - r, rx + r, ry + r), outline=INK, width=5 * S)
    arrow(img, rx, ry, direction, 15 * S, 6 * S)
    return img


GLYPHS = {
    "a": lambda: face("A"), "b": lambda: face("B"), "x": lambda: face("X"), "y": lambda: face("Y"),
    "a_l": lambda: face("A", "L"), "b_l": lambda: face("B", "L"), "a_r": lambda: face("A", "R"), "b_r": lambda: face("B", "R"),
    "menu": menu,
    "trigger_l": lambda: trigger("L"), "trigger_r": lambda: trigger("R"),
    "grip_l": lambda: grip("L"), "grip_r": lambda: grip("R"),
    "stick_l": lambda: stick("L"), "stick_r": lambda: stick("R"),
    "stick_l_click": lambda: stick("L", True), "stick_r_click": lambda: stick("R", True),
    "dpad_up": lambda: dpad("up"), "dpad_down": lambda: dpad("down"),
    "dpad_left": lambda: dpad("left"), "dpad_right": lambda: dpad("right"),
}


def main():
    os.makedirs(OUT, exist_ok=True)
    tiles = []
    for name, make in GLYPHS.items():
        img = make().resize((120, 120), Image.LANCZOS)
        img.save(os.path.join(OUT, name + ".png"))
        tiles.append(img)
    # preview sheet (not shipped): every glyph at full size and at ~HUD size, on a UI-ish backdrop
    cols = 6
    rows = (len(tiles) + cols - 1) // cols
    sheet = Image.new("RGBA", (cols * 130, rows * 130 + rows * 50), (92, 78, 60, 255))
    for i, t in enumerate(tiles):
        x, y = (i % cols) * 130 + 5, (i // cols) * 180 + 5
        sheet.alpha_composite(t, (x, y))
        sheet.alpha_composite(t.resize((40, 40), Image.LANCZOS), (x + 40, y + 128))
    preview = sys.argv[1] if len(sys.argv) > 1 else os.path.join(OUT, "..", "..", "..", "build", "vr_glyphs_preview.png")
    os.makedirs(os.path.dirname(os.path.abspath(preview)), exist_ok=True)
    sheet.save(preview)
    print(len(tiles), "glyphs ->", os.path.abspath(OUT), "| preview", os.path.abspath(preview))


if __name__ == "__main__":
    main()
