using System.Security.Cryptography;
using System.Text;
using Apfs.Container;
using Apfs.IO;
using Apfs.Volume;
using Apfs.Write;

/// <summary>
/// Random changes to an APFS image whose snapshots macOS made. The snapshots must stay as they are, and the volume must hold what was
/// written. The image is changed; next to it, live.txt lists the files of the volume as `shasum -a 256` does.
/// </summary>
internal static class MacDisk
{
    public static int Run(string image, int seed)
    {
        using var disk = new FileImageWriter(image, WriteGrant.ForErasing());
        var random = new Random(seed);
        var start = Contents(disk);
        if (start.Count < 2) return Fail("this disk has no snapshot");
        var live = start[""];
        int changes = 0;
        for (int round = 0; round < 10; round++)
        {
            var gate = WriteGate.Evaluate(ApfsContainer.Open(disk));
            if (!gate.Allowed) return Fail($"round {round}: not writable: {Why(gate)}");
            using (var session = WriteSession.Open(disk, gate.Grant!))
            {
                var v = session.Volume(0);
                for (int i = 0; i < 25; i++) if (Change(v, live, random)) changes++;
                session.Close();
            }
            var now = Contents(disk);
            foreach (var (name, files) in start)
            {
                var want = name.Length == 0 ? live : files;
                if (now[name].FirstOrDefault(f => !want.TryGetValue(f.Key, out var c) || !c.AsSpan().SequenceEqual(f.Value)).Key is { } wrong) return Fail($"round {round}: '{wrong}' in '{name}' is different");
                if (now[name].Count != want.Count) return Fail($"round {round}: files are missing in '{name}'");
            }
        }
        var last = WriteGate.Evaluate(ApfsContainer.Open(disk));
        if (!last.Allowed) return Fail($"at the end: {Why(last)}");
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(image))!, "live.txt"),
            live.Where(f => !f.Key.EndsWith('/')).Select(f => $"{Convert.ToHexStringLower(SHA256.HashData(f.Value))}  .{f.Key}"), new UTF8Encoding(false));
        Console.WriteLine($"{changes} changes, {start.Count - 1} snapshots of macOS unchanged");
        return 0;
    }

    private static bool Change(VolumeWriter v, SortedDictionary<string, byte[]> live, Random random)
    {
        // Hard links share their content, which this list doesn't know: they are left alone
        var files = live.Keys.Where(f => !f.EndsWith('/') && !f.StartsWith("/keep") && !f.StartsWith("/dir/")).ToList();
        int kind = files.Count < 5 ? 0 : random.Next(4);
        var data = new byte[random.Next(1, 90_000)];
        random.NextBytes(data);
        if (kind == 0)
        {
            string name = $"new {random.Next(1_000_000)}";
            if (live.ContainsKey("/" + name)) return false;
            v.CreateFile(Inode.RootDirId, name);
            v.Write(v.FindEntry(Inode.RootDirId, name)!.FileId, 0, data);
            live["/" + name] = data;
            return true;
        }
        string path = files[random.Next(files.Count)];
        var parts = path.Split('/');
        ulong folder = Inode.RootDirId;
        foreach (string part in parts[1..^1]) folder = v.FindEntry(folder, part)!.FileId;
        if (kind == 1)
        {
            v.Delete(folder, parts[^1]);
            live.Remove(path);
        }
        else if (kind == 2)
        {
            string name = $"moved {random.Next(1_000_000)}";
            if (live.ContainsKey("/" + name)) return false;
            v.Rename(folder, parts[^1], Inode.RootDirId, name, replace: false);
            live.Remove(path, out var content);
            live["/" + name] = content!;
        }
        else
        {
            int at = random.Next(live[path].Length + 1);
            v.Write(v.FindEntry(folder, parts[^1])!.FileId, (ulong)at, data);
            var changed = new byte[Math.Max(live[path].Length, at + data.Length)];
            live[path].CopyTo(changed, 0);
            data.CopyTo(changed, at);
            live[path] = changed;
        }
        return true;
    }

    /// <summary>All files of the volume (key: empty) and of every snapshot. Folders end with a slash; links and hidden items at the top are left out.</summary>
    private static Dictionary<string, SortedDictionary<string, byte[]>> Contents(IWritableBlockDevice disk)
    {
        using var container = ApfsContainer.Open(disk);
        var result = container.OpenVolumes().Single();
        using var volume = result.Volume ?? throw result.Error!;
        var all = new Dictionary<string, SortedDictionary<string, byte[]>> { [""] = Walk(volume) };
        foreach (var s in volume.Snapshots) all[s.Name] = Walk(volume.OpenSnapshot(s));
        return all;
    }

    private static SortedDictionary<string, byte[]> Walk(ApfsVolume v)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var folders = new Stack<(ulong Id, string Path)>([(Inode.RootDirId, "/")]);
        while (folders.TryPop(out var folder))
            foreach (var e in v.GetDirectory(folder.Id).Entries)
            {
                if (folder.Path == "/" && e.Name.StartsWith('.')) continue;
                var inode = v.GetInode(e.FileId);
                string path = folder.Path + e.Name;
                if ((inode.Mode & 0xF000) == 0x4000) { files[path + "/"] = []; folders.Push((e.FileId, path + "/")); }
                else if ((inode.Mode & 0xF000) == 0x8000)
                {
                    var reader = v.OpenFile(inode);
                    var content = new byte[reader.Length];
                    for (int at = 0, n; at < content.Length; at += n)
                        if ((n = reader.Read((ulong)at, content.AsSpan(at))) <= 0) throw new EndOfStreamException(path);
                    files[path] = content;
                }
            }
        return files;
    }

    private static string Why(GateResult g) => string.Join("; ", [.. g.Reasons, .. g.Report?.Errors.Take(5) ?? [], .. g.Report?.WriteBlockers.Take(5) ?? []]);
    private static int Fail(string what) { Console.WriteLine($"FAILED: {what}"); return 1; }
}
