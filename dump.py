# Prints every block of an image that is not empty, compressed and in base64 (test disks without private data).
import sys,zlib,base64,os
p,n=sys.argv[1:3]; out=bytearray(os.path.getsize(p).to_bytes(8,'little')); f=open(p,'rb'); i=0
while b:=f.read(4096):
    if b.count(0)!=len(b): out+=i.to_bytes(8,'little')+b
    i+=1
s=base64.b64encode(zlib.compress(bytes(out),9)).decode()
print(f'IMAGE {n} {len(out)} {len(s)}')
for k in range(0,len(s),8000): print(f'B {n} {s[k:k+8000]}')
