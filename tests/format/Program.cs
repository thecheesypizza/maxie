// Formats a disk image with maxie's own code: FormatDisk <image> <format> <name>[=<MiB>] ...; the last one takes the rest
// The password for apfs-encrypted comes from DISK_PASSWORD, a hint from DISK_HINT.
// DISK_SECTOR=4096 treats the image as a disk with sectors of that size, and refuses anything a real one would refuse.
// "bare-apfs" writes an APFS container without a partition map, as newfs_apfs does
using Apfs.Format;
using Apfs.IO;

string? password = args[1] == MacFormat.EncryptedApfs ? Environment.GetEnvironmentVariable("DISK_PASSWORD") : null;
using IWritableBlockDevice disk = new Sectors(new FileImageWriter(args[0], WriteGrant.ForErasing()), int.Parse(Environment.GetEnvironmentVariable("DISK_SECTOR") ?? "512"));
if (args[1] == "bare-apfs") ApfsFormat.Write(disk, args[2], DateTime.UtcNow, Guid.NewGuid(), Guid.NewGuid());
else MacFormat.Write(disk, args[1], [.. args[2..].Select((a, i) =>
    i < args.Length - 3 && a.LastIndexOf('=') is >= 0 and var at ? new MacPartition(a[..at], long.Parse(a[(at + 1)..]) << 20) : new MacPartition(a))], password, Environment.GetEnvironmentVariable("DISK_HINT"));

/// <summary>A drive only takes whole sectors. Reading is not limited: maxie's reader of real drives rounds by itself.</summary>
internal sealed class Sectors(IWritableBlockDevice inner, int size) : IWritableBlockDevice
{
    public long Length => inner.Length;
    public int SectorSize => size;
    public void Read(long offset, Span<byte> buffer) => inner.Read(offset, buffer);
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (offset % size != 0 || data.Length % size != 0) throw new InvalidOperationException($"Not whole sectors: {data.Length} bytes at {offset}");
        inner.Write(offset, data);
    }
    public void Flush() => inner.Flush();
    public void Dispose() => inner.Dispose();
}
