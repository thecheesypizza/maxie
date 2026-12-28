#!/bin/bash
# Time Machine makes snapshots of a disk, maxie's code writes to the disk at random, and Apple's tools check it. Runs on a Mac.
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1
dotnet build tests/snapshots -c Release -o snapshot-test -v q || exit 1
bad=0; work=$(mktemp -d); point=$(mktemp -d); image=$work/disk.img
step() { "$@" || { echo "FAILED: $*"; bad=1; }; }
attach() {
    out=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage "$image") || return 1
    disk=$(awk 'NR==1{print $1}' <<< "$out"); sleep 2
}
find_volume() { volume=/dev/$(diskutil info -plist "$disk" | plutil -extract APFSContainerReference raw -)s1; diskutil info "$volume" > /dev/null; }
names() { diskutil apfs listSnapshots "$volume" | awk '/Name:/{print $NF}'; }
sums() { (cd "$1" && sudo find . -type f -not -path './.*' -exec shasum -a 256 {} + | LC_ALL=C sort -k2); }
snapshot() {
    local before; before=$(names | wc -l); sync; sleep 1
    sudo tmutil localsnapshot "$v"; sleep 1
    [ "$(names | wc -l)" -gt "$before" ] || { echo "FAILED: Time Machine made no snapshot"; exit 1; }
}
sum_snapshots() { # suffix
    for name in $(names); do
        step sudo mount_apfs -o ro,nobrowse -s "$name" "$volume" "$point"
        sums "$point" > "$work/$name.$1"; step sudo umount "$point"
    done
}
sw_vers
for d in backupd backupd-helper; do
    sudo launchctl enable system/com.apple.$d
    sudo launchctl bootstrap system /System/Library/LaunchDaemons/com.apple.$d.plist
done 2>/dev/null
sleep 2

mkfile -n 96m "$image"; attach || exit 1
sudo newfs_apfs -v 'Time Machine' "$disk" || exit 1; sleep 3; find_volume || exit 1
diskutil mount "$volume" || exit 1; v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -)
sudo diskutil enableOwnership "$volume"; sudo chown "$(id -u):$(id -g)" "$v"; sudo mdutil -i off "$v" > /dev/null
# an external disk starts out excluded, and Time Machine then makes its snapshots elsewhere
sudo tmutil removeexclusion -v "$v" || exit 1; sudo tmutil isexcluded "$v"
snapshot
mkdir "$v/dir" "$v/many"
for i in $(seq 1 400); do echo "file $i" > "$v/many/a-rather-long-file-name-to-fill-the-tree-$i"; done
for i in 1 2 3 4 5; do head -c $((i * 90000)) /dev/urandom > "$v/big $i"; done
cp -c "$v/big 3" "$v/clone"; head -c 200000 /dev/urandom > "$v/keep"; ln "$v/keep" "$v/dir/hard"; ln -s keep "$v/link"
snapshot
rm "$v/big 1" "$v/clone" "$v"/many/*[02468]; cp -c "$v/big 4" "$v/clone again"; echo more >> "$v/big 5"
snapshot
rm "$v"/many/*[13]; head -c 70000 /dev/urandom > "$v/last"
sum_snapshots before
cat "$work"/*.before | wc -l | awk '$1 < 600 { print "FAILED: the snapshots look empty"; exit 1 }' || exit 1
sync; step diskutil unmount "$volume"; step hdiutil detach "$disk"
cp "$image" "$work/original.img"

for seed in 1 2 3; do
    echo "=== seed $seed"
    cp "$work/original.img" "$image"
    snapshot-test/Apfs.Tests disk "$image" $seed || { bad=1; continue; }
    attach && find_volume || { echo "FAILED: attach"; bad=1; continue; }
    step sudo fsck_apfs -n "${disk/disk/rdisk}"
    step diskutil mount "$volume"; v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -)
    sums "$v" > "$work/live.now"
    step diff <(LC_ALL=C sort -k2 "$work/live.txt") "$work/live.now"
    sum_snapshots after
    for before in "$work"/*.before; do step diff "$before" "${before%before}after"; done
    # macOS goes on: it writes, and deletes the snapshot in the middle
    step cp -R tests "$v/from-the-mac"
    step sudo diskutil apfs deleteSnapshot "$volume" -name "$(names | sed -n 2p)"
    sleep 3; sync; step diskutil unmount "$volume"; hdiutil detach "$disk" > /dev/null
    step attach; step sudo fsck_apfs -n "${disk/disk/rdisk}"; hdiutil detach "$disk" > /dev/null
    rm -f "${work:?}"/*.after
done
[ $bad = 0 ] && echo "PASSED: snapshots of Time Machine"
exit $bad
