#!/bin/bash
# Reads the Apple RAID sets that macOS 15 made (mac-made.tar.xz) and compares every file with what the Mac had: check.sh <ReadRaid>
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); read=$(realpath "$1"); work=$(mktemp -d); trap 'rm -r "$work"' EXIT; cd "$work"
tar -xJf "$here/mac-made.tar.xz"
good() { # what, images
  local what=$1; shift
  "$read" "$@" 2>log > list || { cat log; echo "$what: not opened"; exit 1; }
  sort list | diff - "$here/mac-made.sha256" || { echo "$what: files differ"; exit 1; }
  echo "$what: all files right"
}
bad() { local what=$1; shift; if "$read" "$@" > list 2>&1; then cat list; echo "$what: opened, which is wrong"; exit 1; fi; echo "$what: refused, which is right"; }
for name in StripeHfs MirrorApfs ConcatHfs StripeApfs; do good $name $name-*.img; done
good "Drives in another order" ConcatHfs-3.img ConcatHfs-1.img ConcatHfs-2.img
good "First half of a mirror" MirrorApfs-1.img
good "Second half of a mirror" MirrorApfs-2.img
bad "Stripe without its second drive" StripeApfs-1.img StripeApfs-3.img
bad "The same drive twice" MirrorApfs-1.img MirrorApfs-1.img
# A half that was not connected when the mirror changed: its data is old and must not be used
python3 -I - <<'P'
new = bytearray(open('MirrorApfs-2.img', 'rb').read()); at = new.find(b'>0x1<', new.rfind(b'AppleRAIDHeader'))
new[at:at + 5] = b'>0x2<'; open('new.img', 'wb').write(new)
old = bytearray(open('MirrorApfs-1.img', 'rb').read()); old[1 << 20:30 << 20] = bytes(29 << 20); open('old.img', 'wb').write(old)
P
good "Mirror with an outdated half" old.img new.img
