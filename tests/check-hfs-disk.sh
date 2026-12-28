#!/bin/sh
# Checks a disk that Windows has written to: check-hfs-disk.sh <disk.vhd> <folder with the expected files> [CheckHfs]
# The file system must be free of errors, and the files must have the same content. Needs hfsprogs, gdisk, 7zip.
set -eu
work=$(mktemp -d)
qemu-img convert -f vpc -O raw "$1" "$work/disk"
first=$(sgdisk -i 1 "$work/disk" | awk '/First sector/{print $3}')
last=$(sgdisk -i 1 "$work/disk" | awk '/Last sector/{print $3}')
dd if="$work/disk" of="$work/part.hfs" bs=512 skip="$first" count=$((last - first + 1)) status=none
fsck.hfsplus -fn "$work/part.hfs"
# maxie's own check must agree
[ -z "${3:-}" ] || "$3" "$work/part.hfs"
7z x -y -o"$work/out" "$work/part.hfs" > "$work/log" || { cat "$work/log"; exit 1; }
find "$work/out" -type f | head -50
(cd "$2" && find . -type f) | while read -r f; do
    found=$(find "$work/out" -type f -path "*/${f#./}")
    [ -n "$found" ] || { echo "Missing: $f"; exit 1; }
    cmp "$2/$f" "$found"
    echo "Same content: $f"
done
rm -r "$work"
