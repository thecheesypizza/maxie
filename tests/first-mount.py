"""Does to a new HFS+ volume what a Mac does when it opens it for the first time.

mkfs.hfsplus leaves two things to the Mac: starting the journal, and noting in the
volume header that a system which knows the journal was the last to use the volume.
HFSBridge rightly refuses to write until both are done. This is a stand-in for a
Mac in the automatic test. Never use it on a real drive.
"""
import struct
import sys

SECTOR = int(sys.argv[2]) if len(sys.argv) > 2 else 512  # of the drive


def checksum(data):
    total = 0
    for byte in data:
        total = ((total << 8) ^ (total + byte)) & 0xFFFFFFFF
    return ~total & 0xFFFFFFFF


def journal_header(size):
    """An empty journal: start and end are both just after the header."""
    fields = [0x4A4E4C78, 0x12345678, SECTOR, SECTOR, size, 32 * 1024, 0, SECTOR]
    layout = "<IIQQQIII"
    fields[6] = checksum(struct.pack(layout, *fields))
    return struct.pack(layout, *fields).ljust(SECTOR, b"\0")


def main(path):
    # A header that HFSBridge's authors read from a drive used by a Mac
    known = struct.pack("<IIQQQIII", 0x4A4E4C78, 0x12345678, 6581760, 6581760, 83886080, 98304, 0, 512)
    assert checksum(known) == 0x08949263

    with open(path, "r+b") as volume:
        end = volume.seek(0, 2)
        volume.seek(1024)
        header = volume.read(512)
        assert header[:2] in (b"H+", b"HX") and header[8:12] == b"10.0", "Not a new HFS+ volume"
        block_size, = struct.unpack_from(">I", header, 40)
        info_block, = struct.unpack_from(">I", header, 12)

        volume.seek(info_block * block_size)
        info = volume.read(52)
        flags, = struct.unpack_from(">I", info)
        start, size = struct.unpack_from(">QQ", info, 36)
        assert flags == 5, "The journal is not waiting for its first use"
        volume.seek(start)
        volume.write(journal_header(size))
        volume.seek(info_block * block_size)
        volume.write(struct.pack(">I", 1))

        for position in (1024, end - 1024):
            volume.seek(position + 8)
            volume.write(b"HFSJ")


main(sys.argv[1])
