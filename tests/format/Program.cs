// Formats a disk image with maxie's own code: FormatDisk <image> <hfs|apfs|secret>:<name>[:<MiB>] ...
// The password of an encrypted volume comes from DISK_PASSWORD.
using Apfs.Format;
using Apfs.IO;

using var disk = new FileImageWriter(args[0], WriteGrant.ForErasing());
var wanted = args[1..].Select(a => a.Split(':')).ToList();
var places = Gpt.Place(disk.Length, wanted.Select(w => w.Length > 2 ? long.Parse(w[2]) << 20 : 0).ToList());
Gpt.Clear(disk);
var map = new List<NewPartition>();
for (int i = 0; i < wanted.Count; i++)
{
    var (start, length) = places[i];
    using var part = new WritableOffsetDevice(disk, start, length, WriteGrant.ForErasing());
    HfsFormat.Write(part, wanted[i][1], DateTime.UtcNow, TimeSpan.FromHours(-8), (ulong)Random.Shared.NextInt64(1, long.MaxValue));
    map.Add(new(Gpt.HfsPlus, wanted[i][1], start, length));
    Console.WriteLine($"{start} {length}");
}
Gpt.Write(disk, map, Guid.NewGuid(), Guid.NewGuid);
