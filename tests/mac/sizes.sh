#!/bin/bash
# Formats disk images from 202 MB to 11.4 TB as APFS with maxie's code, and lets Apple's tools check and use them. Runs on a Mac.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
dotnet build tests/format -c Release --artifacts-path formatter -v q || exit 1
bad=0
for size in 202 1500 5000 20000 250000 1000000 3000000 12000000 202/4096 20000/4096 12000000/4096; do # MiB, with 512-byte sectors or others
    export DISK_SECTOR=512; [[ $size = */* ]] && { DISK_SECTOR=${size#*/}; size=${size%/*}; }
    echo "=== $size MiB, $DISK_SECTOR-byte sectors"
    image=$PWD/size.img; rm -f "$image"; mkfile -n "${size}m" "$image" || { bad=1; continue; }
    formatter/bin/FormatDisk/release/FormatDisk "$image" apfs "Size $size" || { echo "FAILED: format"; bad=1; continue; }
    attach() {
        out=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage -blocksize "$DISK_SECTOR" "$image") || return 1
        disk=$(awk 'NR==1{print $1}' <<< "$out")
        part=$(awk '/Apple_APFS/{print $1}' <<< "$out"); volume=$(awk '/41504653-/{print $1}' <<< "$out")
        [ -n "$part" ] && [ -n "$volume" ]
    }
    step() { "$@" || { echo "FAILED: $*"; bad=1; }; }
    step attach
    step sudo fsck_apfs -n "${part/disk/rdisk}"
    step diskutil mount "$volume"
    v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -)
    step mkdir "$v/Folder"
    step cp -R tests "$v/Folder/"
    step diff -r tests "$v/Folder/tests"
    df -h "$v" | tail -1
    step diskutil unmount "$volume"
    hdiutil detach "$disk" > /dev/null
    step attach
    step sudo fsck_apfs -n "${part/disk/rdisk}"
    hdiutil detach "$disk" > /dev/null
done
rm -f "$image"
[ $bad = 0 ] && echo "PASSED: all sizes"
exit $bad
