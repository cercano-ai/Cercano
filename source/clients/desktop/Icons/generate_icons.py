#!/usr/bin/env python3
"""Regenerate the Cercano desktop icons on macOS (requires Pillow)."""

from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from PIL import Image


HERE = Path(__file__).resolve().parent
SVG = HERE.parents[3] / "website/app/icon.svg"
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
ICNS_FILES = {
    f"icon_{size}x{size}{suffix}.png": size * scale
    for size in (16, 32, 128, 256, 512)
    for suffix, scale in (("", 1), ("@2x", 2))
}
COLORS = ((26, 26, 26), (234, 130, 18), (0, 200, 232))


def run(*args):
    subprocess.run(args, check=True, stdout=subprocess.DEVNULL)


def verify(image, size, label):
    image = image.convert("RGBA")
    if image.size != (size, size):
        raise ValueError(f"{label}: unexpected dimensions {image.size}")
    corners = ((0, 0), (size - 1, 0), (0, size - 1), (size - 1, size - 1))
    if any(image.getpixel(point)[3] != 0 for point in corners):
        raise ValueError(f"{label}: expected transparent corners")
    # At small sizes, the thin strokes may not have a fully covered pixel.
    if size >= 64:
        pixels = {color for _, color in image.getcolors(maxcolors=size * size)}
        for color in COLORS:
            if (*color, 255) not in pixels:
                raise ValueError(f"{label}: missing opaque RGB {color}")


def main():
    with TemporaryDirectory(prefix="cercano-icons-") as tmp:
        work = Path(tmp)
        master_file = work / "master.png"
        run("sips", "-s", "format", "png", "-z", "1024", "1024", SVG, "--out", master_file)
        with Image.open(master_file) as source:
            master = source.convert("RGBA")
        verify(master, 1024, "SVG render")

        def render(size):
            image = master.resize((size, size), Image.Resampling.BOX)
            # Keep corner pixels fully transparent even at the smallest sizes.
            for x in (0, size - 1):
                for y in (0, size - 1):
                    image.putpixel((x, y), (0, 0, 0, 0))
            return image

        png = work / "Cercano.png"
        render(512).save(png)
        with Image.open(png) as image:
            verify(image, 512, png.name)

        ico = work / "Cercano.ico"
        render(256).save(ico, sizes=[(size, size) for size in ICO_SIZES],
                         append_images=[render(size) for size in ICO_SIZES[:-1]])
        with Image.open(ico) as image:
            if image.ico.sizes() != {(size, size) for size in ICO_SIZES}:
                raise ValueError("ICO: unexpected set of frame sizes")
            for size in ICO_SIZES:
                verify(image.ico.getimage((size, size)), size, f"ICO {size}")

        iconset = work / "Cercano.iconset"
        iconset.mkdir()
        for name, size in ICNS_FILES.items():
            render(size).save(iconset / name)
        icns = work / "Cercano.icns"
        run("iconutil", "-c", "icns", iconset, "-o", icns)
        unpacked = work / "verified.iconset"
        run("iconutil", "-c", "iconset", icns, "-o", unpacked)
        for name, size in ICNS_FILES.items():
            with Image.open(unpacked / name) as image:
                verify(image, size, name)

        for asset in (png, ico, icns):
            (HERE / asset.name).write_bytes(asset.read_bytes())
        print("Verified PNG, ICO, and ICNS dimensions, transparent corners, and source colors.")


if __name__ == "__main__":
    main()
