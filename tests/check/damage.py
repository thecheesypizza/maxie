# Damages an HFS+ volume in different ways and expects maxie's check to find each: damage.py <image of a sound volume> <CheckHfs>
# The volume must be as mkfs.hfsplus makes it: journaled, empty, with a catalog of one level.
import os, struct, subprocess, sys, tempfile
src, tool = sys.argv[1:3]
raw = open(src, 'rb').read()
u=lambda o:struct.unpack_from('>I',raw,o)[0]
V=1024; bs=u(V+40)
alloc=u(V+112+16)*bs; ext=u(V+192+16)*bs; cat=u(V+272+16)*bs
ns=struct.unpack_from('>H',raw,cat+14+18)[0]; root=u(cat+16); leaf=cat+root*ns
def rec(i): return leaf+struct.unpack_from('>H',raw,leaf+ns-2*(i+1))[0]
def valueat(i):
    o=rec(i); k=struct.unpack_from('>H',raw,o)[0]; return o+2+k+(k&1)
v0=valueat(0)
W=lambda o,x:(o,struct.pack('>I',x))
tests={
 'free count':[W(V+48,u(V+48)-5)],
 'file count':[W(V+32,99)],
 'folder count':[W(V+36,7)],
 'leaked block':[(alloc+2000,bytes([raw[alloc+2000]|0x10]))],
 'used block marked free':[(alloc,b'\x7f')],
 'root valence':[W(v0+4,55)],
 'thread missing match':[W(valueat(1)+4,77)],
 'root node kind':[(leaf+8,b'\x00')],
 'node offsets':[(leaf+ns-4,b'\x00\x03')],
 'leaf records':[W(cat+20,3)],
 'free nodes':[W(cat+14+26,1)],
 'node map':[(cat+248,b'\xf0')],
 'alt header':[(len(raw)-1024,b'\0'*512)],
 'overlap':[W(V+352+16,u(V+272+16))],
 'extent outside':[W(V+272+16,0x7fffffff)],
}
def errors(image):
    r = subprocess.run([tool, image], capture_output=True, text=True)
    if r.returncode not in (0, 1): sys.exit(f'the check crashed: {r.stdout}{r.stderr}')
    return [l for l in r.stdout.splitlines() if l.startswith('error')]
if errors(src): sys.exit(f'errors on the sound volume: {errors(src)}')
missed = 0
with tempfile.TemporaryDirectory() as t:
    image = os.path.join(t, 'damaged')
    for name, changes in tests.items():
        d = bytearray(raw)
        for at, b in changes: d[at:at + len(b)] = b
        with open(image, 'wb') as f: f.write(d)
        found = errors(image)
        print(f'{name:24} {found[0] if found else "NOT FOUND"}')
        missed += not found
sys.exit(1 if missed else 0)
