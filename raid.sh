#!/bin/bash
# How macOS lays out Apple software RAID sets. Uses only Apple's own commands on disk images.
sw_vers; diskutil appleRAID 2>&1 | head -40
detach() { for d in "$@"; do hdiutil detach $d || hdiutil detach -force $d; done; }
make() { # name, level, file system, sizes in MB
  local name=$1 level=$2 fs=$3 n=0 disks=(); shift 3
  echo "=== $name: $level $fs $*"
  for mb in "$@"; do n=$((n+1)); python3 -c "import sys;open(sys.argv[1],'wb').truncate(int(sys.argv[2])*1048576)" $name-$n.img $mb
    disks+=($(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage $name-$n.img | awk 'NR==1{print $1}')); done
  sleep 1; diskutil appleRAID create $level $name "$fs" "${disks[@]}"; sleep 2
  diskutil appleRAID list; diskutil list
  local r=$(diskutil appleRAID list | awk '/Device Node:/{print $NF}' | tail -1)
  if [ ! -d /Volumes/$name ]; then echo "no volume: $r"; sudo newfs_apfs -v $name /dev/$r || sudo newfs_apfs -v $name /dev/r$r; sleep 3; diskutil list; diskutil mount $name; fi
  local M=/Volumes/$name; sudo diskutil enableOwnership $M; sudo chown $(id -u) $M; sudo mdutil -i off $M >/dev/null 2>&1; mount | grep $name
  python3 - $M <<'P'
import sys,os
m=sys.argv[1]
for n,c in (('small',1000),('medium',100000),('large',3000000)):
    open(m+'/'+n,'wb').write(b''.join(b'%s %08d\n'%(n.encode(),i) for i in range(c//10))[:c])
os.mkdir(m+'/folder'); open(m+'/folder/inside','w').write('inside\n')
P
  sync; (cd $M && find . -type f -not -path './.*' -exec shasum -a 256 {} +)
  diskutil unmount $M; diskutil list | grep -i raid; sudo diskutil eject /dev/$r; detach "${disks[@]}"
  local i; for i in $(seq 1 $n); do python3 dump.py $name-$i.img $name-$i; done
}
make StripeHfs stripe JHFS+ 40 40
make MirrorApfs mirror APFS 40 40
make ConcatHfs concat JHFS+ 30 40 50
make StripeApfs stripe APFS 40 40 40
