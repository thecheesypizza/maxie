#!/bin/bash
# How macOS records changes to an APFS volume that has snapshots. Uses only Apple's own commands to make them.
sw_vers
fill() { python3 - "$M/$1" $2 $3 <<'P'
import sys
open(sys.argv[1],'wb').write(bytes([int(sys.argv[3])])*int(sys.argv[2]))
P
}
dev() { diskutil list | awk -v n="$1" '$0 ~ "APFS Volume "n" "{print "/dev/"$NF}' | tail -1; }
count() { diskutil apfs listSnapshots $1 | grep -c 'Name:'; }
last() { diskutil apfs listSnapshots $1 | awk '/Name:/{print $NF}' | tail -1; }
own() { sudo diskutil enableOwnership $1; sudo chown $(id -u):$(id -g) $2; sudo mdutil -i off $2 >/dev/null 2>&1; }
tm() { # device, mount point: a snapshot by Time Machine; true if there is one more afterwards
  local n=$(count $1); sync; sleep 1; sudo tmutil isexcluded $2; sudo tmutil removeexclusion -v $2 2>&1
  sudo tmutil localsnapshot $2; sleep 1; diskutil apfs listSnapshots $1
  [ "$(count $1)" -gt "$n" ] && return 0
  sudo log show --last 1m --style compact --predicate 'process == "backupd" OR process == "tmutil" OR (process == "kernel" AND eventMessage CONTAINS "snapshot")' 2>/dev/null | tail -25 | cut -c1-220
  return 1
}
first_files() {
  mkdir $M/dir $M/many; fill keep 200000 65; fill change 400000 66; fill gone 100000 67; fill shared 120000 68; cp -c $M/shared $M/clone; fill shrink 300000 69
  for i in $(seq 1 600); do echo "file $i" > "$M/many/a-rather-long-file-name-to-fill-the-tree-$i"; done
  ln $M/keep $M/dir/hard; ln -s keep $M/link; xattr -w user.test value $M/keep
}
first_changes() {
  python3 - $M <<'P'
import sys,os
m=sys.argv[1]
f=open(m+'/change','r+b'); f.seek(100000); f.write(b'x'*50000); f.close()
os.truncate(m+'/shrink',100000)
P
  rm $M/gone $M/clone; cp -c $M/keep $M/keepclone; fill new 150000 70; mv $M/dir/hard $M/dir/renamed
  find $M/many -name '*[02468]' -delete
}
second_changes() { rm $M/keepclone $M/new; rm -r $M/many; fill last 90000 71; fill change 10000 72; }
attach() { D=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage mac.img | awk 'NR==1{print $1}'); sleep 2; }
stage() { # name: unmount, check, print, attach again
  sync; diskutil unmount $V; sudo fsck_apfs -n $D 2>&1 | tail -25
  hdiutil detach $D || hdiutil detach -force $D
  python3 dump.py mac.img $1; attach; V=$(dev Snap); diskutil mount $V; M=$(diskutil info $V | sed -n 's/.*Mount Point: *//p'); echo "$V on $M"
}
python3 -c "open('mac.img','wb').truncate(48*1048576)"; attach
sudo newfs_apfs -v Snap $D; sleep 3; V=$(dev Snap); diskutil mount $V; M=/Volumes/Snap; own $V $M
B=system/com.apple.backupd; sudo launchctl print $B 2>&1 | grep -E 'state|path|not find' | head -4; sudo launchctl print-disabled system | grep -i backup
ls /System/Library/LaunchDaemons | grep -i backup
for d in com.apple.backupd com.apple.backupd-helper; do sudo launchctl enable system/$d; sudo launchctl bootstrap system /System/Library/LaunchDaemons/$d.plist; done; sleep 2; sudo launchctl print $B 2>&1 | grep -E 'state|not find' | head -3
echo "=== route 1: Time Machine's command on the image itself"
if tm $V $M; then
  echo "ROUTE 1 WORKS"; first_files; tm $V $M; stage snap1
  first_changes; stage changed1
  tm $V $M; second_changes; stage changed2
else
  echo "=== route 2: snapshots on a volume beside the system's, copied to the image with asr"
  C=$(diskutil info -plist / | plutil -extract APFSContainerReference raw -); IMG=$V
  sudo diskutil apfs addVolume $C APFS SnapSource; V=$(dev SnapSource); M=/Volumes/SnapSource; own $V $M; SRC=$V
  first_files
  if tm $V $M; then
    A=$(last $SRC); echo "ROUTE 2 HAS A SNAPSHOT: $A"
    sudo asr restore --source $SRC --target $IMG --toSnapshot "$A" --erase --noprompt
    first_changes; tm $SRC $M; B=$(last $SRC); echo "second snapshot: $B"
    diskutil list | tail -12; V=$(diskutil list $D | awk '/APFS Container Scheme|Physical/{next}1' >/dev/null; diskutil list | awk '/APFS Volume SnapSource/{print "/dev/"$NF}' | grep -v "^$SRC$" | tail -1); echo "copy: $V"
    if [ -n "$V" ]; then
      sudo diskutil rename $V Snap; diskutil apfs listSnapshots $V
      stage snap1
      diskutil unmount $V; sudo asr restore --source $SRC --target $V --fromSnapshot "$A" --toSnapshot "$B" --erase --noprompt; sleep 2
      V=$(diskutil list | awk '/APFS Volume (Snap|SnapSource) /{print "/dev/"$NF}' | grep -v "^$SRC$" | tail -1); sudo diskutil rename $V Snap; diskutil apfs listSnapshots $V
      stage snap2; own $V $M; second_changes; stage changed2
    fi
  else echo "ROUTE 2 HAS NO SNAPSHOT"; fi
  sudo diskutil apfs deleteVolume $SRC
fi
diskutil apfs listSnapshots $V; hdiutil detach $D || hdiutil detach -force $D
