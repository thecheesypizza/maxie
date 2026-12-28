#!/bin/bash
# Apple's checks on every partition of a disk from tests/partitions.ps1. Runs on a Mac.
# check-parts.sh <raw disk> <folder with one folder per partition>
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd); bad=0
fail() { echo "FAILED: $*"; bad=1; }
out=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage -blocksize "${DISK_SECTOR:-512}" "$1") || exit 1
echo "$out"; disk=$(awk 'NR==1{print $1}' <<< "$out")
sudo gpt -r show "$disk"
parts=$(awk '/Apple_HFS|Apple_APFS/{print $1}' <<< "$out")
[ "$(wc -w <<< "$parts")" -eq "$(ls "$2" | wc -l)" ] || fail "number of partitions"
i=0
for part in $parts; do
    i=$((i + 1)); volume=$part; check="sudo fsck_hfs -fn"
    if ! grep -q "^$part .*Apple_HFS" <<< "$out"; then
        check="sudo fsck_apfs -n"
        container=$(diskutil info -plist "$part" | plutil -extract APFSContainerReference raw -)
        volume=$(awk -v c="/dev/${container}s" 'index($1, c) == 1 {print $1}' <<< "$out")
    fi
    echo "--- partition $i: $part, volume $volume"
    $check "${part/disk/rdisk}" || fail "check of partition $i"
    diskutil mount "$volume" || fail "mount of partition $i"
    v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -)
    python3 "$here/compare.py" "$2/$i" "$v" || fail "files of partition $i"
    echo "from the Mac" > "$v/mac.txt" || fail "write to partition $i"
    sync; diskutil unmount "$volume" || fail "unmount of partition $i"
    $check "${part/disk/rdisk}" || fail "check of partition $i after the Mac"
done
hdiutil detach "$disk"
[ $bad = 0 ] && echo "PASSED: $i partitions"
exit $bad
