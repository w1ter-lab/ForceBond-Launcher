"""List, and optionally extract, the files inside a .NET single-file bundle.

Usage: python tools/bundle_list.py <ForceBond.exe> [extract-dir]

Used to check each bundled file on its own (for example with tools/defender_scan.ps1)
when an antivirus flags a published single-file launcher or updater.
"""
from pathlib import Path
import struct
import sys
import zlib

# SHA-256 of ".net core bundle", which the apphost stores right after the bundle header offset.
SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")
TYPES = {0: "unknown", 1: "assembly", 2: "native", 3: "deps.json", 4: "runtimeconfig.json", 5: "symbols"}


def read_string(data, pos):
    length, shift = 0, 0
    while True:
        b = data[pos]
        pos += 1
        length |= (b & 0x7F) << shift
        if b < 0x80:
            break
        shift += 7
    return data[pos:pos + length].decode("utf-8"), pos + length


def entries(data):
    sig = data.find(SIGNATURE)
    if sig < 8:
        raise SystemExit("not a .NET single-file bundle")
    (header,) = struct.unpack_from("<q", data, sig - 8)
    major, _minor, count = struct.unpack_from("<IIi", data, header)
    _, pos = read_string(data, header + 12)
    if major >= 2:
        pos += 8 * 4 + 8  # deps.json and runtimeconfig.json locations, then flags
    for _ in range(count):
        offset, size = struct.unpack_from("<qq", data, pos)
        pos += 16
        compressed = 0
        if major >= 6:
            (compressed,) = struct.unpack_from("<q", data, pos)
            pos += 8
        kind = data[pos]
        pos += 1
        name, pos = read_string(data, pos)
        yield name, TYPES.get(kind, str(kind)), offset, size, compressed


def extraction_target(root, name):
    parts = name.split("/")
    if any(part in ("", ".", "..") or "\\" in part or ":" in part for part in parts):
        raise ValueError(f"Invalid bundle entry path: {name!r}")
    target = root.joinpath(*parts).resolve()
    if not target.is_relative_to(root):
        raise ValueError(f"Bundle entry resolves outside the destination: {name!r}")
    return target


def main():
    if len(sys.argv) < 2:
        raise SystemExit(__doc__)
    data = open(sys.argv[1], "rb").read()
    out = Path(sys.argv[2]).resolve() if len(sys.argv) > 2 else None
    for name, kind, offset, size, compressed in entries(data):
        print(f"{size:>10} {kind:<18} {name}")
        if out:
            blob = data[offset:offset + (compressed or size)]
            if compressed:
                blob = zlib.decompress(blob, -15)
            target = extraction_target(out, name)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(blob)


if __name__ == "__main__":
    main()
