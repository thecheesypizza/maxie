"""compare.py <expected folder> <volume>: the same files with the same content, none missing and none extra."""
import filecmp
import os
import sys
import unicodedata

# What Windows and macOS put on any drive
SYSTEM = {"$RECYCLE.BIN", "System Volume Information"}


def files(root):
    found = {}
    for folder, folders, names in os.walk(root):
        if folder == root:
            folders[:] = [n for n in folders if n not in SYSTEM and not n.startswith(".")]
        for name in names:
            path = os.path.join(folder, name)
            if name.startswith(".") or os.path.islink(path):
                continue
            # The Mac takes both ways to write an accented letter for the same name
            found[unicodedata.normalize("NFC", os.path.relpath(path, root))] = path
    return found


expected, actual = files(sys.argv[1]), files(sys.argv[2])
problems = [f"missing: {n}" for n in expected.keys() - actual.keys()]
problems += [f"extra: {n}" for n in actual.keys() - expected.keys()]
problems += [f"different content: {n}" for n in expected.keys() & actual.keys()
             if not filecmp.cmp(expected[n], actual[n], shallow=False)]
print(f"{len(expected)} files expected, {len(actual)} found, {len(problems)} problems")
print("\n".join(sorted(problems)[:40]))
sys.exit(bool(problems) or not expected)
