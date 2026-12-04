"""Compute Vector's file fingerprint (strategy "checksum", the default) for files, the way the agent would.

Vector keys its checkpoints by this number, not by path, so an agent that wants to read the
checkpoint of a file must compute it. Usage: python fingerprint.py <file>... [--lines N] [--skip B]
"""
import sys

POLY = 0x42F0E1EBA9EA3693  # CRC-64/ECMA-182: init 0, no reflection, xorout 0
MASK = (1 << 64) - 1
TABLE = []
for i in range(256):
    c = i << 56
    for _ in range(8):
        c = ((c << 1) ^ POLY) & MASK if c & (1 << 63) else (c << 1) & MASK
    TABLE.append(c)


def crc64(data: bytes) -> int:
    crc = 0
    for b in data:
        crc = TABLE[((crc >> 56) ^ b) & 0xFF] ^ ((crc << 8) & MASK)
    return crc


def first_lines(path, lines=1, skip=0):
    """The first `lines` lines (newline included) after `skip` bytes; None if not complete yet."""
    with open(path, "rb") as f:
        f.seek(skip)
        out = b""
        for _ in range(lines):
            line = f.readline()
            if not line.endswith(b"\n"):
                return None
            out += line
        return out


if __name__ == "__main__":
    args = sys.argv[1:]
    lines = int(args[args.index("--lines") + 1]) if "--lines" in args else 1
    skip = int(args[args.index("--skip") + 1]) if "--skip" in args else 0
    files = [a for a in args if not a.startswith("--") and not a.isdigit()]
    for p in files:
        buf = first_lines(p, lines, skip)
        print(p, None if buf is None else crc64(buf), None if buf is None else crc64(buf.rstrip(b"\n")))
