#!/bin/bash
# How macOS lays out an empty APFS volume that is encrypted from its start. The password is only for this test.
sw_vers
python3 -c "open('mac.img','wb').truncate(256*1048576)"
D=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage mac.img | awk 'NR==1{print $1}')
sudo newfs_apfs -C $D 2>&1 || true; sleep 3
C=$(diskutil list | awk '/APFS Container Scheme/{print $NF}' | tail -1); C=$(diskutil info -plist $D | plutil -extract APFSContainerReference raw - 2>/dev/null || echo $C); echo "container $C"
diskutil list | tail -15
take() { hdiutil detach $D || hdiutil detach -force $D; python3 dump.py mac.img $1; D=$(hdiutil attach -nomount -imagekey diskimage-class=CRawDiskImage mac.img | awk 'NR==1{print $1}'); sleep 2; }
C=$(diskutil list | awk '/APFS Container Scheme/{c=1} /synthesized/{print $1}' | tail -1 | sed 's#/dev/##'); echo "container $C"
printf test-only | diskutil apfs addVolume $C APFS Secret -stdinpassphrase -passphraseHint "a hint" -nomount || printf test-only | diskutil apfs addVolume $C APFS Secret -stdinpassphrase -nomount
diskutil apfs list $C; V=$(diskutil list $C | awk '/APFS Volume Secret/{print "/dev/"$NF}')
take enc1
V=$(diskutil list | awk '/APFS Volume Secret/{print "/dev/"$NF}' | tail -1); diskutil apfs listCryptoUsers $V
printf test-only | diskutil apfs unlockVolume $V -stdinpassphrase; mount | grep Secret; sudo mdutil -i off /Volumes/Secret
echo "hello from the Mac" > /Volumes/Secret/hello.txt; sync; diskutil unmount $V
diskutil verifyVolume $V
take enc2
hdiutil detach $D || hdiutil detach -force $D
