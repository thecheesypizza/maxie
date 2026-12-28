// Formats a disk image with maxie's own code: FormatDisk <image> <format> <name>[=<MiB>] ...; the last one takes the rest
// "bare-apfs" writes an APFS container without a partition map, as newfs_apfs does
using Apfs.Format;
using Apfs.IO;

using var disk = new FileImageWriter(args[0], WriteGrant.ForErasing());
if (args[1] == "bare-apfs") ApfsFormat.Write(disk, args[2], DateTime.UtcNow, Guid.NewGuid(), Guid.NewGuid());
else MacFormat.Write(disk, args[1], [.. args[2..].Select((a, i) =>
    i < args.Length - 3 && a.LastIndexOf('=') is >= 0 and var at ? new MacPartition(a[..at], long.Parse(a[(at + 1)..]) << 20) : new MacPartition(a))]);
