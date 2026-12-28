using System.Security.Cryptography;
using Apfs.Container;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Raid;
using Apfs.Volume;

// Puts Apple RAID sets together from images of their drives and lists the files as `shasum -a 256` does: ReadRaid <image>...
// Ends with 1 if a set can't be opened.
var members = new List<RaidMember>();
foreach (string path in args)
{
    var disk = new FileImageDevice(path);
    foreach (var m in RaidMember.Find(disk, PartitionLocator.Survey(disk)))
    {
        Console.Error.WriteLine($"{Path.GetFileName(path)}: \"{m.Name}\" {m.Level}, member {m.Members.ToList().IndexOf(m.Member) + 1} of {m.Members.Count}, sequence {m.Sequence}, {m.ChunkCount} chunks of {m.ChunkSize}{(m.Spare ? ", spare" : "")}");
        members.Add(m);
    }
}
bool good = members.Count > 0;
foreach (var set in RaidSet.Assemble(members))
{
    Console.Error.WriteLine($"set \"{set.Name}\" {set.Level}: {set.Missing} of {set.Active.Count} missing, usable {set.Usable}");
    if (!set.Usable) { good = false; continue; }
    using var disk = set.Open();
    var survey = PartitionLocator.Survey(disk);
    foreach (var p in survey.Apfs)
        foreach (var v in ApfsContainer.Open(new OffsetDevice(disk, p.Offset, p.Length)).OpenVolumes()) List(v.Volume!, Inode.RootDirId, ".");
    foreach (var p in survey.Hfs)
        List(HfsVolume.Open(new OffsetDevice(disk, p.Offset, p.Length)), Inode.RootDirId, ".");
    if (survey.Apfs.Count + survey.Hfs.Count == 0) { Console.Error.WriteLine("  no Mac volume"); good = false; }
}
return good ? 0 : 1;

static void List(IFileVolume volume, ulong folder, string path)
{
    foreach (var e in volume.GetDirectory(folder).Entries.Where(e => !e.Name.StartsWith('.') && !e.Name.Contains('\0')))
    {
        var inode = volume.GetInode(e, folder);
        if (inode.IsDirectory) { List(volume, e.FileId, $"{path}/{e.Name}"); continue; }
        var data = new byte[volume.GetFileSize(inode)];
        var reader = volume.OpenFile(inode);
        for (int at = 0; at < data.Length;)
        {
            int n = reader.Read((ulong)at, data.AsSpan(at));
            if (n <= 0) throw new IOException($"{path}/{e.Name} ends early");
            at += n;
        }
        Console.WriteLine($"{Convert.ToHexStringLower(SHA256.HashData(data))}  {path}/{e.Name}");
    }
}
