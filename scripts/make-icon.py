"""
Draws Benchmix's icon and writes it out for the PC app and, where its folder exists, the phone app.

The owner, 2026-10-12: "please give benchmix shortcut a simple graphical icon so i know what i'm
clicking in windows". That first icon was a waveform on a blue tile, which every audio app has.
The owner, 2026-12-17: "please create an easily identifiable icon for the app". So now it is a
letter B on the app's own dark background: the stem is the playhead (orange), the two bowls are
two tracks (the app's blue and teal) with a waveform cut into each at the sizes big enough to show it.

Each Windows size is drawn on its own at eight times the size and scaled down, with its edges put
on whole pixels at 48 px and under, so the small ones stay sharp. The phone gets the same shapes as
an Android vector drawable, so it is sharp at every screen density.

Run it from the repository root:  python scripts/make-icon.py
Writes:
  src/Benchmix.App/Benchmix.ico                                   (16 to 256 px)
  docs/figures/icon-256.png, docs/figures/icon-512.png
  src/Benchmix.Android/Resources/...                              (only if that folder exists)
"""
from pathlib import Path
from PIL import Image, ImageDraw

BG_TOP = (0x26, 0x2B, 0x34)
BG_BOTTOM = (0x14, 0x17, 0x1C)
EDGE = (0x3A, 0x41, 0x4C)
BLUE = (0x4C, 0x8D, 0xFF)     # Accent in Themes/Dark.xaml
TEAL = (0x1F, 0xD1, 0xA6)
ORANGE = (0xFF, 0x6B, 0x3D)   # Playhead in Themes/Dark.xaml
SLOT = (0x14, 0x17, 0x1C)
SUPER = 8

# The glyph on a 256-unit tile.
TOP, BOTTOM = 36.0, 220.0
STEM_X = 57.0
STEM_W = 26.0
GAP = 10.0
TOP_BOWL_RIGHT = 183.0
BOTTOM_BOWL_RIGHT = 199.0
BOWL_CORNER = 6.0
SLOT_HEIGHTS = [0.36, 0.62, 0.46, 0.72, 0.40]
SLOT_W, SLOT_PITCH, SLOT_INSET = 4.0, 11.0, 14.0


def glyph(size: int | None):
    """The glyph's parts in tile units. size is the Windows pixel size (None: the vector)."""
    unit = 256 / size if size else 0.0          # tile units per pixel
    gap = max(GAP, unit) if size else GAP        # never less than one pixel
    stem_w = max(STEM_W, 1.75 * unit) if size else STEM_W

    def snap(v):
        return round(v / unit) * unit if size and size <= 48 else v

    top, bottom = snap(TOP), snap(BOTTOM)
    stem = (snap(STEM_X), top, snap(STEM_X + stem_w), bottom)
    bx = snap(stem[2] + gap)
    mid = (top + bottom) / 2
    bowl1 = (bx, top, snap(TOP_BOWL_RIGHT), snap(mid - gap / 2))
    bowl2 = (bx, snap(mid + gap / 2), snap(BOTTOM_BOWL_RIGHT), bottom)
    slots = []
    if size is None or size >= 64:
        for box in (bowl1, bowl2):
            h = box[3] - box[1]
            cy = (box[1] + box[3]) / 2
            for i, sh in enumerate(SLOT_HEIGHTS):
                x = box[0] + SLOT_INSET + i * SLOT_PITCH
                slots.append((x, cy - h * sh / 2, x + SLOT_W, cy + h * sh / 2))
    return stem, bowl1, bowl2, slots


def tile(size: int) -> Image.Image:
    s = size * SUPER
    k = s / 256
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))

    gradient = Image.new("RGBA", (s, s))
    g = ImageDraw.Draw(gradient)
    for y in range(s):
        t = y / (s - 1)
        g.line([(0, y), (s, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip(BG_TOP, BG_BOTTOM)) + (255,))
    mask = Image.new("L", (s, s), 0)
    radius = round(s * 0.22)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=255)
    img.paste(gradient, (0, 0), mask)
    d = ImageDraw.Draw(img)
    if size >= 32:   # a faint rim, so the tile keeps its outline on a dark taskbar
        w = SUPER
        d.rounded_rectangle([w / 2, w / 2, s - 1 - w / 2, s - 1 - w / 2], radius=radius, outline=EDGE + (255,), width=w)

    stem, bowl1, bowl2, slots = glyph(size)
    d.rounded_rectangle([v * k for v in stem], radius=(stem[2] - stem[0]) / 2 * k, fill=ORANGE + (255,))
    for (x0, y0, x1, y1), colour in ((bowl1, BLUE), (bowl2, TEAL)):
        h = y1 - y0
        d.rounded_rectangle([x0 * k, y0 * k, (x1 - h / 2) * k, y1 * k], radius=min(BOWL_CORNER, h / 4) * k, fill=colour + (255,))
        d.ellipse([(x1 - h) * k, y0 * k, x1 * k, y1 * k], fill=colour + (255,))
    for box in slots:
        d.rounded_rectangle([v * k for v in box], radius=SLOT_W / 2 * k, fill=SLOT + (255,))

    return img.resize((size, size), Image.LANCZOS)


# ---- Android: the same glyph as a vector drawable ------------------------------------------------
# An adaptive icon is 108 dp, of which a launcher shows the middle 72 and never cuts into a 66 dp
# circle. At 0.28 dp a unit the glyph is as tall a share of those 72 dp as of the PC tile, and its
# corners stay inside that circle.
DP = 0.28


def _x(v): return 54 + (v - 128) * DP
def _f(v): return f"{v:.2f}".rstrip("0").rstrip(".")


def _rounded(box, r):
    x0, y0, x1, y1 = (_x(v) for v in box)
    r *= DP
    return (f"M{_f(x0 + r)},{_f(y0)} H{_f(x1 - r)} A{_f(r)},{_f(r)} 0 0 1 {_f(x1)},{_f(y0 + r)} "
            f"V{_f(y1 - r)} A{_f(r)},{_f(r)} 0 0 1 {_f(x1 - r)},{_f(y1)} H{_f(x0 + r)} "
            f"A{_f(r)},{_f(r)} 0 0 1 {_f(x0)},{_f(y1 - r)} V{_f(y0 + r)} A{_f(r)},{_f(r)} 0 0 1 {_f(x0 + r)},{_f(y0)} Z")


def _bowl(box):
    x0, y0, x1, y1 = (_x(v) for v in box)
    h = y1 - y0
    c = BOWL_CORNER * DP
    return (f"M{_f(x0 + c)},{_f(y0)} H{_f(x1 - h / 2)} A{_f(h / 2)},{_f(h / 2)} 0 0 1 {_f(x1 - h / 2)},{_f(y1)} "
            f"H{_f(x0 + c)} A{_f(c)},{_f(c)} 0 0 1 {_f(x0)},{_f(y1 - c)} V{_f(y0 + c)} "
            f"A{_f(c)},{_f(c)} 0 0 1 {_f(x0 + c)},{_f(y0)} Z")


def _hex(c): return "#" + "".join(f"{v:02X}" for v in c)


def android_files(root: Path) -> None:
    stem, bowl1, bowl2, slots = glyph(None)
    slot_path = " ".join(_rounded(b, SLOT_W / 2) for b in slots)
    head = ('<?xml version="1.0" encoding="utf-8"?>\n'
            '<!-- Drawn by scripts/make-icon.py: do not edit by hand. -->\n'
            '<vector xmlns:android="http://schemas.android.com/apk/res/android"\n'
            '        android:width="108dp" android:height="108dp"\n'
            '        android:viewportWidth="108" android:viewportHeight="108">\n')
    fg = (head
          + "  <!-- the B: its stem is the playhead, its bowls two tracks -->\n"
          + f'  <path android:fillColor="{_hex(ORANGE)}" android:pathData="{_rounded(stem, STEM_W / 2)}" />\n'
          + f'  <path android:fillColor="{_hex(BLUE)}" android:pathData="{_bowl(bowl1)}" />\n'
          + f'  <path android:fillColor="{_hex(TEAL)}" android:pathData="{_bowl(bowl2)}" />\n'
          + "  <!-- a waveform cut into each bowl -->\n"
          + f'  <path android:fillColor="{_hex(SLOT)}" android:pathData="{slot_path}" />\n'
          + "</vector>\n")
    mono = (head
            + "  <!-- for themed icons: the B alone, in one colour the launcher picks -->\n"
            + f'  <path android:fillColor="#FFFFFFFF" android:pathData="{_rounded(stem, STEM_W / 2)} {_bowl(bowl1)} {_bowl(bowl2)}" />\n'
            + "</vector>\n")
    res = root / "Resources"
    (res / "drawable" / "ic_launcher_foreground.xml").write_text(fg, encoding="utf-8", newline="\n")
    (res / "drawable" / "ic_launcher_monochrome.xml").write_text(mono, encoding="utf-8", newline="\n")
    (res / "mipmap-anydpi-v26" / "ic_launcher.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">\n'
        '  <background android:drawable="@color/ic_launcher_background" />\n'
        '  <foreground android:drawable="@drawable/ic_launcher_foreground" />\n'
        '  <monochrome android:drawable="@drawable/ic_launcher_monochrome" />\n'
        '</adaptive-icon>\n', encoding="utf-8", newline="\n")
    mid = tuple(round((a + b) / 2) for a, b in zip(BG_TOP, BG_BOTTOM))
    (res / "values" / "colors.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<resources>\n'
        f'  <color name="ic_launcher_background">{_hex(mid)}</color>\n</resources>\n', encoding="utf-8", newline="\n")
    print(f"wrote {res} (adaptive icon)")


def main() -> None:
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = [tile(n) for n in sizes]
    out = Path("src/Benchmix.App/Benchmix.ico")
    images[-1].save(out, format="ICO", sizes=[(n, n) for n in sizes], append_images=images[:-1])
    images[-1].save(Path("docs/figures/icon-256.png"))
    tile(512).save(Path("docs/figures/icon-512.png"))
    print(f"wrote {out} ({', '.join(map(str, sizes))} px)")
    android = Path("src/Benchmix.Android")
    if android.is_dir():
        android_files(android)


if __name__ == "__main__":
    main()
