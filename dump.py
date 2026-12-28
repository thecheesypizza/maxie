# Prints every block of a sparse image that is not zero, as compressed base64 lines
import base64, os, sys, zlib
f = os.open(sys.argv[1], os.O_RDONLY); size = os.fstat(f).st_size; out = []; at = 0
while at < size:
    try: at = os.lseek(f, at, os.SEEK_DATA)
    except OSError: break
    end = min(os.lseek(f, at, os.SEEK_HOLE), size); at = at // 4096 * 4096
    while at < end:
        b = os.pread(f, 4096, at)
        if any(b): out.append((at // 4096).to_bytes(8, "little") + b)
        at += 4096
text = base64.b64encode(zlib.compress(b"".join(out), 9)).decode()
print(f"DUMP {sys.argv[2]} {size} {len(out)}")
for i in range(0, len(text), 4000): print("D " + text[i:i + 4000])
print("END")
