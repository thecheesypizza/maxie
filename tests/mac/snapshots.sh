#!/bin/bash
# Apple's checks on APFS disks with snapshots that maxie's code has written to at random. Runs on a Mac.
# The volume and every snapshot must hold what they should. Then macOS works on the disk and deletes snapshots, and the check runs again.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
dotnet build tests/snapshots -c Release -o snapshot-test -v q || exit 1
bad=0; point=$(mktemp -d)
step() { "$@" || { echo "FAILED: $*"; bad=1; }; }
attach() {
    out=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage "$1/disk.img") || return 1
    disk=$(awk 'NR==1{print $1}' <<< "$out"); sleep 2
    container=$(diskutil info -plist "$disk" | plutil -extract APFSContainerReference raw -)
    volume=/dev/${container}s1
    diskutil info "$volume" > /dev/null
}
compare_snapshot() { # name
    step sudo mount_apfs -o ro,nobrowse -s "$1" "$volume" "$point"
    step sudo python3 tests/mac/compare.py "$work/$1" "$point"
    step sudo umount "$point"
}
for run in "101 20 12" "102 40 6" "103 8 12 2"; do # seed, rounds, most snapshots, MB left free
    echo "=== $run"
    read -r seed rounds most free <<< "$run"
    work=$(mktemp -d)
    snapshot-test/Apfs.Tests "$seed" "$rounds" "$most" "${free:-0}" "$work" || { bad=1; continue; }
    attach "$work" || { echo "FAILED: attach"; bad=1; continue; }
    step sudo fsck_apfs -n "${disk/disk/rdisk}"
    step diskutil mount "$volume"
    v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -)
    step python3 tests/mac/compare.py "$work/volume" "$v"
    names=$(cd "$work" && ls -d snap-*)
    listed=$(diskutil apfs listSnapshots "$volume" | awk '/Name:/{print $NF}')
    [ "$(sort <<< "$names")" = "$(sort <<< "$listed")" ] || { echo "FAILED: macOS lists other snapshots: $listed"; bad=1; }
    for name in $names; do compare_snapshot "$name"; done

    # macOS deletes every second snapshot, which frees the blocks that only they held
    left=""; i=0
    for name in $names; do
        i=$((i + 1))
        if [ $((i % 2)) = 1 ]; then step sudo diskutil apfs deleteSnapshot "$volume" -name "$name"; else left="$left $name"; fi
    done
    [ "${free:-0}" != 0 ] || step cp -R tests "$v/from-the-mac"
    sleep 5; sync
    for name in $left; do compare_snapshot "$name"; done
    step diskutil unmount "$volume"
    hdiutil detach "$disk" > /dev/null
    step attach "$work"
    step sudo fsck_apfs -n "${disk/disk/rdisk}"
    hdiutil detach "$disk" > /dev/null
    rm -r "$work"
done
[ $bad = 0 ] && echo "PASSED: snapshots"
exit $bad
