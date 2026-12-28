#!/bin/bash
# How macOS records changes to an APFS volume that has snapshots.
sw_vers; csrutil status; id -u
T=/System/Library/Filesystems/apfs.fs/Contents/Resources; ls $T; $T/apfs_systemsnapshot 2>&1 | head -20
make() { # name encrypted
  rm -f $1.img; python3 -c "open('$1.img','wb').truncate(48*1048576)"
  D=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage $1.img | awk 'NR==1{print $1}')
  sudo newfs_apfs -v Snap $D; sleep 3; diskutil list | tail -20
  V=$(diskutil list | awk '/APFS Volume Snap/{print "/dev/"$NF}' | tail -1); M=/Volumes/Snap; echo "volume $V"; diskutil mount $V; mount | grep Snap || { echo "not mounted"; exit 1; }
  if [ "$2" = yes ]; then diskutil apfs list | tail -20; fi
  sudo mdutil -i off $M; sudo diskutil enableOwnership $V
}
snap() { # label
  echo "--- snapshot $1"; sync
  sudo $T/apfs_systemsnapshot -v $M -s $1 2>&1 | head -5
  if ! diskutil apfs listSnapshots $V | grep -q "$1"; then
    if [ -x ./mksnap ]; then sudo ./mksnap $M $1; fi
    diskutil apfs listSnapshots $V | grep -q "$1" || sudo tmutil localsnapshot $M
  fi
  diskutil apfs listSnapshots $V
}
fill() { python3 - "$M/$1" $2 $3 <<'P'
import sys
open(sys.argv[1],'wb').write(bytes([int(sys.argv[3])])*int(sys.argv[2]))
P
}
cat > mksnap.c <<'C'
#include <sys/attr.h>
#include <sys/snapshot.h>
#include <fcntl.h>
#include <stdio.h>
int main(int c,char**v){int d=open(v[1],O_RDONLY);int r=fs_snapshot_create(d,v[2],0);perror("fs_snapshot_create");return r!=0;}
C
cat > ent.plist <<'P'
<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"><plist version="1.0"><dict><key>com.apple.developer.vfs.snapshot</key><true/><key>com.apple.private.vfs.snapshot</key><true/></dict></plist>
P
clang -o mksnap mksnap.c && codesign -s - --entitlements ent.plist -f mksnap
stage() { # name: detach, check, dump, attach again
  sync; diskutil unmount $M; sudo fsck_apfs -n $D 2>&1 | tail -25 || true
  hdiutil detach $D || hdiutil detach -force $D
  python3 dump.py mac.img $1
  D=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage mac.img | awk 'NR==1{print $1}'); sleep 2
  V=$(diskutil list | awk '/APFS Volume Snap/{print "/dev/"$NF}' | tail -1); diskutil mount $V; mount | grep Snap
}
make mac no
mkdir $M/dir $M/many; fill keep 200000 65; fill change 400000 66; fill gone 100000 67; fill shared 120000 68; cp -c $M/shared $M/clone; fill shrink 300000 69
for i in $(seq 1 600); do echo "file $i" > "$M/many/a-rather-long-file-name-to-fill-the-tree-$i"; done
ln $M/keep $M/dir/hard; ln -s keep $M/link; xattr -w user.test value $M/keep
snap first; stage snap1
python3 - $M <<'P'
import sys,os
m=sys.argv[1]
f=open(m+'/change','r+b'); f.seek(100000); f.write(b'x'*50000); f.close()
os.truncate(m+'/shrink',100000)
P
rm $M/gone $M/clone; cp -c $M/keep $M/keepclone; fill new 150000 70; mv $M/dir/hard $M/dir/renamed
find $M/many -name '*[02468]' -delete
stage changed1
snap second; rm $M/keepclone $M/new; rm -r $M/many; fill last 90000 71; fill change 10000 72
stage changed2
diskutil apfs listSnapshots $V; hdiutil detach $D || hdiutil detach -force $D
