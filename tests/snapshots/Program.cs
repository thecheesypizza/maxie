// Writes at random to an APFS disk in memory that has snapshots, and compares the volume and every snapshot with what they must hold.
// After each round the full check behind the write gate must find nothing wrong, also when the power goes out during the last commit.
// Usage: Apfs.Tests [seed] [rounds] [most snapshots] [MB left free] [folder]
// With a folder, the disk is saved there as disk.img, and what the volume and each snapshot must hold as folders (for tests/mac/snapshots.sh).
// Usage: Apfs.Tests disk <image> <seed>: the same on a disk whose snapshots macOS made (see MacDisk.cs).
using Apfs;
using Apfs.Container;
using Apfs.Diagnostics;
using Apfs.Format;
using Apfs.IO;
using Apfs.Volume;
using Apfs.Write;

if (args is ["disk", var image, var number]) return MacDisk.Run(image, int.Parse(number));

int seed = args.Length > 0 ? int.Parse(args[0]) : 1, rounds = args.Length > 1 ? int.Parse(args[1]) : 40;
var random = new Random(seed);
int free = args.Length > 3 ? int.Parse(args[3]) : 0;
using var disk = new MemoryDisk(208L << 20);
ApfsFormat.Write(disk, "Snapshots", DateTime.UtcNow, Guid.NewGuid(), Guid.NewGuid());

var live = new Dictionary<string, byte[]>();
var written = new HashSet<ulong>(); // files with blocks from the open transaction: the app writes those in place, so a test clone may not share them
var snapshots = new Dictionary<string, Dictionary<string, byte[]>>();
int most = args.Length > 2 ? int.Parse(args[2]) : 12, clones = 0, writes = 0, deletes = 0, full = 0;
if (free > 0) // a nearly full disk, so that changes run out of space
{
    using var session = WriteSession.Open(disk, WriteGate.Evaluate(ApfsContainer.Open(disk)).Grant!);
    var v = session.Volume(0);
    v.CreateFile(Inode.RootDirId, "ballast");
    ulong id = v.FindEntry(Inode.RootDirId, "ballast")!.FileId;
    var part = new byte[1 << 20];
    try { for (ulong at = 0; ; at += (ulong)part.Length) v.Write(id, at, part); }
    catch (ApfsException e) when (e.Code == ApfsErrorCode.DiskFull) { }
    ulong size = v.GetSize(id) - ((ulong)free << 20);
    v.SetSize(id, size);
    session.Close();
    live["ballast"] = new byte[size];
}
(Dictionary<string, byte[]> Live, Dictionary<string, Dictionary<string, byte[]>> Snapshots) before = default;
for (int round = 0; round < rounds; round++)
{
    var gate = WriteGate.Evaluate(ApfsContainer.Open(disk));
    if (!gate.Allowed)
        return Fail($"round {round}: not writable (memory {FullCheck.MemoryEstimate(ApfsContainer.Open(disk))}): {Why(gate)}");
    using (var session = WriteSession.Open(disk, gate.Grant!))
    {
        var v = session.Volume(0);
        for (int commit = 0; commit < 3; commit++)
        {
            before = (new(live), new(snapshots));
            disk.Log.Clear();
            for (int i = random.Next(1, 40); i > 0; i--) Change(v);
            if (random.Next(5) == 0 && snapshots.Count < most)
            {
                string name = $"snap-{snapshots.Count}";
                v.SnapshotForTest(name);
                snapshots[name] = new(live);
            }
            session.Commit();
            written.Clear();
        }
        session.Close();
    }
    if (Everything(live, snapshots) is { } wrong) return Fail($"round {round}: {wrong}");

    // The power goes out somewhere in the last commit: the disk must be sound, and as it was either before or after it
    int cut = random.Next(disk.Log.Count);
    disk.Swap(cut);
    var after = WriteGate.Evaluate(ApfsContainer.Open(disk));
    if (!after.Allowed) return Fail($"round {round}, cut after {cut} of {disk.Log.Count} writes: {Why(after)}");
    if (Everything(live, snapshots) is { } now && Everything(before.Live, before.Snapshots) is { } then)
        return Fail($"round {round}, cut after {cut} of {disk.Log.Count} writes: neither the new state ({now}) nor the old one ({then})");
    disk.Swap(cut);
}
var last = WriteGate.Evaluate(ApfsContainer.Open(disk));
if (!last.Allowed) return Fail($"at the end: {Why(last)}");
if (args.Length > 4)
{
    disk.Save(Path.Combine(Directory.CreateDirectory(args[4]).FullName, "disk.img"));
    foreach (var (name, files) in snapshots.Append(new("volume", live)))
    {
        string to = Directory.CreateDirectory(Path.Combine(args[4], name)).FullName;
        foreach (var (file, content) in files) File.WriteAllBytes(Path.Combine(to, file), content);
    }
}
Console.WriteLine($"seed {seed}: {rounds} rounds, {live.Count} files, {snapshots.Count} snapshots, {writes} writes, {deletes} deletes, {clones} clones, disk full {full} times: all right");
return 0;

string? Everything(Dictionary<string, byte[]> files, Dictionary<string, Dictionary<string, byte[]>> old)
{
    using var container = ApfsContainer.Open(disk);
    var result = container.OpenVolumes().Single();
    using var volume = result.Volume ?? throw result.Error!;
    if (Compare(volume, files) is { } wrong) return $"volume: {wrong}";
    if (volume.Snapshots.Count != old.Count) return $"{volume.Snapshots.Count} snapshots, not {old.Count}";
    foreach (var s in volume.Snapshots)
        if (Compare(volume.OpenSnapshot(s), old[s.Name]) is { } lost) return $"{s.Name}: {lost}";
    return null;
}

static string Why(GateResult g) => string.Join("; ", [.. g.Reasons, .. g.Report?.Errors.Take(5) ?? [], .. g.Report?.WriteBlockers.Take(5) ?? []]);

int Fail(string what) { Console.WriteLine($"FAILED seed {seed}, {what}"); return 1; }

void Change(VolumeWriter v)
{
    ulong Id(string name) => v.FindEntry(Inode.RootDirId, name)!.FileId;
    string? some = live.Count == 0 ? null : live.Keys.ElementAt(random.Next(live.Count));
    if (some == "ballast") some = null;
    int kind = random.Next(10);
    try
    {
        if (some is null || (kind < 3 && live.Count < 400))
        {
            string name = $"file {random.Next(1_000_000)} {new string('x', random.Next(60))}";
            if (live.ContainsKey(name)) return;
            v.CreateFile(Inode.RootDirId, name);
            live[name] = [];
            Write(v, Id(name), name, 0, random.Next(60_000));
        }
        else if (kind < 6) Write(v, Id(some), some, random.Next(live[some].Length + 5_000), random.Next(1, 30_000));
        else if (kind == 6)
        {
            int size = random.Next(live[some].Length + 9_000);
            v.SetSize(Id(some), (ulong)size);
            written.Add(Id(some));
            var b = live[some];
            Array.Resize(ref b, size);
            live[some] = b;
        }
        else if (kind == 7)
        {
            string name = $"moved {random.Next(1_000_000)}";
            if (live.ContainsKey(name)) return;
            v.Rename(Inode.RootDirId, some, Inode.RootDirId, name, replace: false);
            live.Remove(some, out var b);
            live[name] = b!;
        }
        else if (kind == 8)
        {
            string name = $"clone {random.Next(1_000_000)}";
            if (live.ContainsKey(name) || written.Contains(Id(some)) || v.CloneForTest(Id(some), Inode.RootDirId, name) == 0) return;
            live[name] = (byte[])live[some].Clone();
            clones++;
        }
        else
        {
            v.Delete(Inode.RootDirId, some);
            live.Remove(some);
            deletes++;
        }
    }
    catch (ApfsException e) when (e.Code == ApfsErrorCode.DiskFull) { full++; } // a refused change must leave everything as it was
}

void Write(VolumeWriter v, ulong id, string name, int at, int count)
{
    if (count == 0) return;
    var data = new byte[count];
    random.NextBytes(data);
    v.Write(id, (ulong)at, data);
    written.Add(id);
    var b = new byte[Math.Max(live[name].Length, at + count)]; // a new array: older states keep the old one
    live[name].CopyTo(b, 0);
    data.CopyTo(b, at);
    live[name] = b;
    writes++;
}

static string? Compare(ApfsVolume v, Dictionary<string, byte[]> expected)
{
    var part = new byte[1 << 20];
    var entries = v.GetDirectory(Inode.RootDirId).Entries;
    if (entries.Count != expected.Count) return $"{entries.Count} files, not {expected.Count}";
    foreach (var e in entries)
    {
        if (!expected.TryGetValue(e.Name, out var want)) return $"unexpected file {e.Name}";
        var reader = v.OpenFile(v.GetInode(e.FileId));
        if (reader.Length != (ulong)want.Length) return $"{e.Name}: {reader.Length} bytes, not {want.Length}";
        for (int at = 0, n; at < want.Length; at += n)
        {
            n = reader.Read((ulong)at, part.AsSpan(0, Math.Min(part.Length, want.Length - at)));
            if (n <= 0) return $"{e.Name}: only {at} of {want.Length} bytes can be read";
            int same = part.AsSpan(0, n).CommonPrefixLength(want.AsSpan(at, n));
            if (same < n) return $"{e.Name}: wrong from byte {at + same} of {want.Length}";
        }
    }
    return null;
}

sealed class MemoryDisk(long length) : IWritableBlockDevice
{
    private readonly byte[] _data = new byte[length];
    /// <summary>The writes since the last Clear, each with what was there before.</summary>
    public List<(int At, byte[] Other)> Log { get; } = [];
    public long Length => length;
    public int SectorSize => 512;
    public void Read(long offset, Span<byte> buffer) => _data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        Log.Add(((int)offset, _data.AsSpan((int)offset, data.Length).ToArray()));
        data.CopyTo(_data.AsSpan((int)offset));
    }
    /// <summary>Takes back all writes after the first <paramref name="keep"/>; a second call brings them back.</summary>
    public void Swap(int keep)
    {
        var order = Enumerable.Range(keep, Log.Count - keep);
        foreach (int i in _undone ? order : order.Reverse())
        {
            var (at, other) = Log[i];
            Log[i] = (at, _data.AsSpan(at, other.Length).ToArray());
            other.CopyTo(_data, at);
        }
        _undone = !_undone;
    }
    private bool _undone;
    public void Save(string path) => File.WriteAllBytes(path, _data);
    public void Flush() { }
    public void Dispose() { }
}
