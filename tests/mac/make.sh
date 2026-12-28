#!/bin/bash
# Makes virtual disks as Disk Utility does and puts files on them, for write.ps1. Runs on a Mac.
# make.sh <empty folder>: <kind>.vhd and <kind>/ (the files that must be readable) for apfs, secret (encrypted APFS) and hfs
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); mkdir -p "$1"; cd "$1"
sw_vers

for kind in apfs secret hfs; do
    echo "=== $kind"
    mkfile -n 512m "$kind.vhd"
    disk=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage "$kind.vhd" | awk 'NR==1{print $1}')
    name="Mac $kind"
    if [ "$kind" = hfs ]; then
        diskutil partitionDisk "$disk" GPT JHFS+ "$name" 100%
    else
        diskutil partitionDisk "$disk" GPT %7C3457EF-0000-11AA-AA11-00306543ECAC% %noformat% 100%
        part=$(diskutil list "$disk" | awk '/Apple_APFS/{print $NF}')
        diskutil apfs createContainer "$part"
        container=$(diskutil info -plist "$part" | plutil -extract APFSContainerReference raw -)
        if [ "$kind" = secret ]; then
            printf %s "$DISK_PASSWORD" | diskutil apfs addVolume "$container" APFS "$name" -stdinpassphrase
        else
            diskutil apfs addVolume "$container" APFS "$name"
        fi
    fi
    v="/Volumes/$name"; [ -d "$v" ]
    mdutil -i off "$v" || true

    f="$v/From Mac"
    mkdir -p "$f/Many" "$f/Größe & Maße" "$f/Old folder/Inner"
    echo "written on the Mac" > "$f/report.txt"; xattr -w com.example.note "keep me" "$f/report.txt"
    head -c 3000000 /dev/urandom > "$f/untouched.bin"; xattr -wx com.example.large "$(head -c 20000 /dev/urandom | xxd -p | tr -d '\n')" "$f/untouched.bin"
    head -c 9000000 /dev/urandom > "$f/edit.bin"
    head -c 5000000 /dev/urandom > "$f/shorten.bin"
    head -c 30000000 /dev/urandom > "$f/old.bin"
    echo umlauts > "$f/Größe & Maße/ä ö ü ß é.txt"; echo tokyo > "$f/Größe & Maße/東京.txt"
    for i in $(seq 1 500); do echo "note $i" > "$f/Many/note $i.txt"; done
    for i in $(seq 1 20); do echo "old $i" > "$f/Old folder/Inner/old $i.txt"; done
    seq 1 200000 > /tmp/plain.txt; ditto --hfsCompression /tmp/plain.txt "$f/compressed.txt"
    echo hard > "$f/one.txt"; ln "$f/one.txt" "$f/two.txt"
    ln -s report.txt "$f/link"

    mkdir "$kind"
    (cd "$v" && find "From Mac" -type d -print0) | (cd "$kind" && xargs -0 mkdir -p)
    (cd "$v" && find "From Mac" -type f -print0) | while IFS= read -r -d '' file; do cat "$v/$file" > "$kind/$file"; done
    find "$kind" -type f | wc -l

    sync; hdiutil detach "$disk"
    # The disk must be healthy before Windows gets it
    bash "$here/check.sh" fsck "$kind" "$kind.vhd"
    python3 "$here/vhd.py" add "$kind.vhd"
done
