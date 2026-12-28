"""Turns a raw disk into a fixed VHD, which Windows can attach, and back. A VHD is the raw disk plus a footer.

vhd.py add <disk> | vhd.py remove <disk>
"""
import os
import struct
import sys
import uuid


def footer(size):
    sectors = min(size // 512, 65535 * 16 * 255)
    # Geometry as the VHD specification calculates it
    if sectors >= 65535 * 16 * 63:
        per_track, heads, tracks = 255, 16, sectors // 255
    else:
        per_track = 17
        tracks = sectors // per_track
        heads = max((tracks + 1023) // 1024, 4)
        if tracks >= heads * 1024 or heads > 16:
            per_track, heads = 31, 16
            tracks = sectors // per_track
        if tracks >= heads * 1024:
            per_track, heads = 63, 16
            tracks = sectors // per_track
    data = struct.pack(
        ">8sIIQI4sI4sQQHBBII16sB", b"conectix", 2, 0x10000, 2**64 - 1, 0, b"maxi", 0x10000, b"Wi2k",
        size, size, tracks // heads, heads, per_track, 2, 0, uuid.uuid4().bytes, 0)
    data = bytearray(data.ljust(512, b"\0"))
    data[64:68] = struct.pack(">I", ~sum(data) & 0xFFFFFFFF)
    return bytes(data)


def main(action, path):
    size = os.path.getsize(path)
    with open(path, "r+b") as disk:
        if action == "add":
            assert size % (1 << 20) == 0
            disk.seek(size)
            disk.write(footer(size))
        else:
            disk.seek(size - 512)
            assert disk.read(8) == b"conectix", "No VHD"
            disk.truncate(size - 512)


main(*sys.argv[1:])
