#!/bin/sh
# Makes a virtual disk (VHD) with one empty, journaled HFS+ partition: make-hfs-disk.sh <out.vhd> [-s for a case-sensitive one]
# Needs hfsprogs, gdisk and qemu-utils.
set -eu
work=$(mktemp -d)
truncate -s 256M "$work/disk"
# A multiple of 8 blocks. The disks made on a Mac (tests/mac) and session_tests.rs have other counts.
sgdisk -n 1:2048:+254M -t 1:AF00 -c 1:Spare "$work/disk" > "$work/log"
first=$(sgdisk -i 1 "$work/disk" | awk '/First sector/{print $3}')
last=$(sgdisk -i 1 "$work/disk" | awk '/Last sector/{print $3}')
truncate -s $(((last - first + 1) * 512)) "$work/part"
mkfs.hfsplus ${2:-} -J -v Spare "$work/part"
python3 -I "$(dirname "$0")/first-mount.py" "$work/part"
fsck.hfsplus -fn "$work/part"
dd if="$work/part" of="$work/disk" bs=1M oflag=seek_bytes seek=$((first * 512)) conv=notrunc status=none
qemu-img convert -f raw -O vpc -o subformat=fixed,force_size "$work/disk" "$1"
rm -r "$work"
