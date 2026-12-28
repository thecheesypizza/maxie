#!/bin/sh
# Makes the content of a disk with 4096-byte sectors and one empty, journaled HFS+ partition: make-hfs-4k-disk.sh <out.img>
# large-sectors.ps1 puts it on a virtual disk in Windows. Needs hfsprogs, gdisk and root rights.
set -eu
truncate -s 256M "$1"
loop=$(sudo losetup --find --show --sector-size 4096 "$1")
sudo sgdisk -n 1:256:+254M -t 1:AF00 -c 1:Spare "$loop"
sudo losetup --detach "$loop"
part=$(mktemp)
truncate -s 254M "$part"
mkfs.hfsplus -J -v Spare "$part"
python3 -I "$(dirname "$0")/first-mount.py" "$part" 4096
fsck.hfsplus -fn "$part"
dd if="$part" of="$1" bs=1M seek=1 conv=notrunc status=none
rm "$part"
