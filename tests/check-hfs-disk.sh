#!/bin/sh
# Checks a disk that Windows has written to: check-hfs-disk.sh <disk.vhd or .img> <folder with the expected files> [CheckHfs] [partition]
# The file system must be free of errors, and the files must have the same content. Needs hfsprogs, gdisk, 7zip.
set -eu
work=$(mktemp -d)
case $1 in
*.img) # with 4096-byte sectors
    loop=$(sudo losetup --find --show --read-only --sector-size 4096 "$1")
    first=$(sudo sgdisk -i "${4:-1}" "$loop" | awk '/First sector/{print $3}')
    last=$(sudo sgdisk -i "${4:-1}" "$loop" | awk '/Last sector/{print $3}')
    sudo losetup --detach "$loop"
    dd if="$1" of="$work/part.hfs" bs=4096 skip="$first" count=$((last - first + 1)) status=none ;;
*)
    qemu-img convert -f vpc -O raw "$1" "$work/disk"
    first=$(sgdisk -i "${4:-1}" "$work/disk" | awk '/First sector/{print $3}')
    last=$(sgdisk -i "${4:-1}" "$work/disk" | awk '/Last sector/{print $3}')
    dd if="$work/disk" of="$work/part.hfs" bs=512 skip="$first" count=$((last - first + 1)) status=none ;;
esac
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
