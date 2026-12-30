#!/bin/bash
# Apple's own checks on the disks of make.sh. Runs on a Mac.
# check.sh fsck <kind> <raw disk>            only the file system check
# check.sh all <kind> <raw disk> <folder>    also compares all files, then works on the disk and checks again
set -uo pipefail
what=$1 kind=$2 image=$3
here=$(cd "$(dirname "$0")" && pwd); bad=0
fail() { echo "FAILED: $*"; bad=1; }

attach() {
    local out; out=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage -blocksize "${DISK_SECTOR:-512}" "$image") || { echo "Cannot attach"; exit 1; }
    echo "$out"; disk=$(awk 'NR==1{print $1}' <<< "$out")
    if [[ $kind = hfs* ]]; then part=$(awk '/Apple_HFS/{print $1}' <<< "$out"); volume=$part
    else part=$(awk '/Apple_APFS/{print $1}' <<< "$out"); volume=$(awk '/41504653-/{print $1}' <<< "$out"); fi
    diskutil info "$disk" | grep "Block Size" | grep -q " ${DISK_SECTOR:-512} " || { diskutil info "$disk"; fail "sector size"; }
    [ -n "$part" ] && [ -n "$volume" ] || { echo "No Mac volume found"; diskutil list; exit 1; }
}
fsck() {
    if [[ $kind = hfs* ]]; then sudo fsck_hfs -fn "${part/disk/rdisk}" || fail "fsck_hfs $1"; return; fi
    # GitHub's Macs cannot check an encrypted container by its partition ("failed to enable crypto I/O mode").
    # Unlocked and by its volume they can, and that check covers the container as well.
    if [[ $kind != secret* ]]; then sudo fsck_apfs -n "${part/disk/rdisk}" || fail "fsck_apfs $1"
    else
        printf %s "$DISK_PASSWORD" | diskutil apfs unlockVolume "$volume" -nomount -stdinpassphrase || fail "unlock $1"
        diskutil verifyVolume "$volume" || fail "verifyVolume $1"
    fi
}

attach; fsck "before mounting"
if [ "$what" = all ]; then
    diskutil mount "$volume" || fail "mount"
    v=$(diskutil info -plist "$volume" | plutil -extract MountPoint raw -); echo "Mounted at $v"
    f="$v/From Mac"
    if [[ $kind = *new ]]; then # formatted by maxie: nothing on it is from a Mac
        diskutil info "$volume" | grep -E 'Volume Name|Personality|Owners'
        diskutil list "$disk"
    fi
    python3 "$here/compare.py" "$4" "$v" || fail "files differ"
    if [[ $kind != *new ]]; then
    [ "$(xattr -p com.example.note "$f/report.txt")" = "keep me" ] || fail "attribute of an edited file"
    [ "$(xattr -px com.example.large "$f/untouched.bin" | tr -d ' \n' | wc -c | tr -d ' ')" = 40000 ] || fail "large attribute"
    [[ $kind = hfs || $kind = hfscase ]] || [ "$f/one.txt" -ef "$f/two.txt" ] || fail "hard link"
    [ "$(readlink "$f/link")" = report.txt ] || fail "symbolic link"
    [[ $kind = hfs || $kind = hfscase ]] || ls -lO "$f/compressed.txt"
    fi

    # The Mac goes on working with what Windows wrote
    mkdir "$v/Mac again" && for i in $(seq 1 200); do echo "again $i" > "$v/Mac again/$i.txt"; done
    head -c 9000000 /dev/urandom > "$v/Mac again/big.bin" || fail "write"
    if [[ $kind != *new ]]; then
        echo "from the Mac" >> "$v/From Windows/hello.txt" || fail "append"
        rm -r "$v/From Windows/Small" || fail "delete"
    fi
    sync; diskutil unmount "$volume" || fail "unmount"
    hdiutil detach "$disk"; attach; fsck "after more work on the Mac"
fi
hdiutil detach "$disk"
[ $bad = 0 ] && echo "PASSED: $what $kind"
exit $bad
