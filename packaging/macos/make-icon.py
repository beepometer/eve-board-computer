from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory


def header(kind, payload):
    return struct.pack(">4sI", kind, len(payload) + 8)


assets, output = map(Path, sys.argv[1:])
sources = sorted((int(path.stem[4:]), path) for path in assets.glob("app-*.png")
                 if path.stem[4:].isdigit())
# ICNS PNG element types for the standard and Retina app icon sizes.
sizes = {b"icp4": 16, b"icp5": 32, b"ic07": 128, b"ic08": 256, b"ic09": 512,
         b"ic11": 32, b"ic12": 64, b"ic13": 256, b"ic14": 512, b"ic10": 1024}
with TemporaryDirectory() as temp:
    images = {}
    for pixels in sorted(set(sizes.values())):
        source = next((path for width, path in sources if width >= pixels), sources[-1][1])
        resized = Path(temp) / f"{pixels}.png"
        subprocess.run(["sips", "-z", str(pixels), str(pixels), source, "--out", resized],
                       check=True, stdout=subprocess.DEVNULL)
        images[pixels] = resized.read_bytes()

entries = [(header(kind, images[pixels]), images[pixels]) for kind, pixels in sizes.items()]
toc = b"".join(tag for tag, _ in entries)
payload = header(b"TOC ", toc) + toc + b"".join(tag + image for tag, image in entries)
output.write_bytes(header(b"icns", payload) + payload)
