# Damages an HFS+ volume in different ways: damage.py <image of a sound volume> <CheckHfs>
# maxie's check must find each. maxie's repair must bring back the very bytes that were there, or refuse and change nothing.
# The volume must have an empty journal and a catalog of one level. Needs fsck.hfsplus.
import os, struct, subprocess, sys, tempfile
src, tool = sys.argv[1:3]
raw = open(src, 'rb').read()
u=lambda o:struct.unpack_from('>I',raw,o)[0]
V=1024; bs=u(V+40)
alloc=u(V+112+16)*bs; ext=u(V+192+16)*bs; cat=u(V+272+16)*bs
ns=struct.unpack_from('>H',raw,cat+14+18)[0]; root=u(cat+16); leaf=cat+root*ns
def rec(i): return leaf+struct.unpack_from('>H',raw,leaf+ns-2*(i+1))[0]
def free_node():
    at = cat + struct.unpack_from('>H', raw, cat + ns - 6)[0]
    while raw[at] == 255: at += 1
    bit = 0x80
    while raw[at] & bit: bit >>= 1
    return at, bytes([raw[at] | bit])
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
 'leaf records':[W(cat+20,u(cat+20)+1)],
 'free nodes':[W(cat+14+26,1)],
 'node map':[free_node()],
 'alt header':[(len(raw)-1024,b'\0'*512)],
 'overlap':[W(V+352+16,u(V+272+16))],
 'extent outside':[W(V+272+16,0x7fffffff)],
}
# Everything else can only be repaired by guessing
repairable = ['free count', 'file count', 'folder count', 'leaked block', 'used block marked free', 'root valence', 'leaf records', 'free nodes', 'node map', 'alt header']
if raw[V + 1] == ord('X'): # only these volumes count the folders in each folder
    tests['folders in the root'] = [W(v0 + 84, 5)]
    tests['folders not counted'] = [(v0 + 3, bytes([raw[v0 + 3] & ~0x10]))]
    repairable += ['folders in the root', 'folders not counted']
tests['marked as inconsistent'] = [W(V + 4, u(V + 4) | 1 << 11)]
repairable.append('marked as inconsistent')
tests['all of these at once'] = [c for name in repairable for c in tests[name] if name != 'marked as inconsistent'] + tests['marked as inconsistent']
repairable.append('all of these at once')
tests['repairable and not'] = tests['free count'] + tests['node offsets']
info = u(V + 12) * bs
if not u(info) & 4: # the journal is in use: let it hold one change that was not completed
    def checksum(data):
        total = 0
        for byte in data: total = (total << 8 ^ total + byte) & 0xFFFFFFFF
        return ~total & 0xFFFFFFFF
    at = struct.unpack_from('>Q', raw, info + 36)[0]
    h = bytearray(raw[at:at + 44])
    struct.pack_into('<Q', h, 16, struct.unpack_from('<Q', h, 16)[0] + 512)
    struct.pack_into('<I', h, 36, 0)
    struct.pack_into('<I', h, 36, checksum(h))
    tests['journal not empty'] = tests['free count'] + [(at, bytes(h))]
def run(*args):
    r = subprocess.run([tool, *args], capture_output=True, text=True)
    if r.returncode not in (0, 1, 2, 3) or r.stderr: sys.exit(f'{args} crashed: {r.stdout}{r.stderr}')
    return r.returncode, r.stdout.splitlines()
def errors(image): return [l for l in run(image)[1] if l.startswith('error')]
def bare(data):
    """Without the two marks that a repair sets itself: ejected cleanly, inconsistent."""
    d = bytearray(data)
    for at in V, len(d) - 1024: struct.pack_into('>I', d, at + 4, struct.unpack_from('>I', d, at + 4)[0] & ~(1 << 8 | 1 << 11))
    return d
if errors(src): sys.exit(f'errors on the sound volume: {errors(src)}')
failed = 0
with tempfile.TemporaryDirectory() as t:
    image = os.path.join(t, 'damaged')
    for name, changes in tests.items():
        d = bytearray(raw)
        for at, b in changes: d[at:at + len(b)] = b
        with open(image, 'wb') as f: f.write(d)
        found = errors(image)
        code, said = run(image, 'repair')
        with open(image, 'rb') as f: now = f.read()
        if name in repairable:
            fsck = subprocess.run(['fsck.hfsplus', '-fn', image], capture_output=True, text=True)
            good = code == 0 and said[-1] == 'Repaired' and not errors(image) and bare(now) == bare(raw) and fsck.returncode == 0
            if fsck.returncode: print(fsck.stdout, fsck.stderr)
        else:
            good = code == 2 and now == bytes(d)
        print(f'{"ok    " if found and good else "FAILED"} {name:24} {found[0] if found else "NOT FOUND"} -> {said[-1]}')
        failed += not (found and good)
    # Unplugged after each single write: the drive must say that it is damaged, and a second repair must finish the job
    d = bytearray(raw)
    for at, b in tests['all of these at once']: d[at:at + len(b)] = b
    for writes in range(100):
        with open(image, 'wb') as f: f.write(d)
        code, said = run(image, 'repair', str(writes))
        if code == 0: break
        marked = bool(errors(image))
        again = run(image, 'repair')[0]
        with open(image, 'rb') as f: good = code == 3 and marked and again == 0 and bare(f.read()) == bare(raw)
        print(f'{"ok    " if good else "FAILED"} unplugged after {writes} writes')
        failed += not good
    failed += writes < 5
sys.exit(1 if failed else 0)
