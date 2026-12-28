using System.Security.Cryptography;
using Apfs.Container;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Write;

namespace Apfs.Format;

/// <summary>One Mac volume of a disk that is about to be erased.</summary>
/// <param name="Length">Bytes, rounded down to whole MiB. 0: what is left of the disk (only the last one).</param>
public sealed record MacPartition(string Name, long Length = 0);

/// <summary>Makes a whole disk an empty Mac disk: GPT with one or more volumes of the same format. The partition map comes last, so a cut-off disk looks empty, not damaged.</summary>
public static class MacFormat
{
    public const string HfsPlus = "hfsplus", Apfs = "apfs";
    public const int MaxPartitions = 4;

    public static string? DisplayName(string? format) => format switch { HfsPlus => "Mac OS Extended (Journaled)", Apfs => "APFS", _ => null };

    /// <summary>Why this disk can't get this format, as a sentence; null if it can. To be asked before anything is erased.</summary>
    public static string? Obstacle(string? format, long diskLength, int sectorSize, IReadOnlyList<MacPartition> partitions)
    {
        if (DisplayName(format) is null) return "This format is not offered.";
        // The journal and HFSBridge both count in 512-byte sectors
        if (sectorSize != 512) return "This disk has 4096-byte sectors, which maxie can't format for a Mac yet.";
        if (partitions.Count is < 1 or > MaxPartitions) return $"A disk can get 1 to {MaxPartitions} partitions.";
        bool apfs = format == Apfs, one = partitions.Count == 1;
        long least = apfs ? ApfsFormat.MinimumLength : HfsFormat.MinimumLength;
        if (Gpt.Usable(diskLength) < least) return "This disk is too small.";
        for (int i = 0; i < partitions.Count; i++)
        {
            if (partitions[i].Length < 0 || partitions[i].Length == 0 && i < partitions.Count - 1) return $"Partition {i + 1} needs a size.";
            if (!NameFits(format!, partitions[i].Name)) return one ? "This name can't be used. Choose another one." : $"The name of partition {i + 1} can't be used. Choose another one.";
        }
        IReadOnlyList<(long Start, long Length)> places;
        try { places = Gpt.Place(diskLength, [.. partitions.Select(p => p.Length)]); }
        catch (ArgumentException) { return "The partitions don't fit on this disk."; }
        for (int i = 0; i < places.Count; i++)
        {
            if (places[i].Length < least) return $"Partition {i + 1} is too small. This format needs at least {least >> 20} MiB.";
            if (places[i].Length > (apfs ? ApfsFormat.MaximumLength : HfsFormat.MaximumLength))
                return $"{(one ? "This disk" : $"Partition {i + 1}")} is too large for this format (more than {(apfs ? 20 : 16)} TB).";
        }
        return null;
    }

    public static bool NameFits(string format, string name)
    {
        try { return (format == Apfs ? ApfsFormat.VolumeName(name) : HfsFormat.VolumeName(name)) is not null; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Everything on the disk is lost. No volume of it may be in use.</summary>
    public static void Write(IWritableBlockDevice disk, string format, IReadOnlyList<MacPartition> partitions)
    {
        if (Obstacle(format, disk.Length, disk.SectorSize, partitions) is { } why) throw new ArgumentException(why);
        var places = Gpt.Place(disk.Length, [.. partitions.Select(p => p.Length)]);
        Gpt.Clear(disk);
        for (int i = 0; i < places.Count; i++)
        {
            using var partition = new WritableOffsetDevice(disk, places[i].Start, places[i].Length, WriteGrant.ForErasing());
            if (format == Apfs) WriteApfs(partition, partitions[i].Name);
            else WriteHfsPlus(partition, partitions[i].Name);
        }
        var type = format == Apfs ? Gpt.Apfs : Gpt.HfsPlus;
        Gpt.Write(disk, [.. places.Select((p, i) => new NewPartition(type, partitions[i].Name, p.Start, p.Length))], Guid.NewGuid(), Guid.NewGuid);
    }

    private static void WriteHfsPlus(IWritableBlockDevice partition, string name)
    {
        ulong id;
        do id = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)); while (id == 0);
        var now = DateTime.UtcNow;
        HfsFormat.Write(partition, name, now, TimeZoneInfo.Local.GetUtcOffset(now), id);
        // Read back what the disk has now, before anything finds the volume
        ThrowIfWrong(HfsCheck.Run(partition).Errors);
    }

    private static void WriteApfs(IWritableBlockDevice partition, string name)
    {
        ApfsFormat.Write(partition, name, DateTime.UtcNow, Guid.NewGuid(), Guid.NewGuid());
        // The same question as before every writing: may maxie write to this container?
        using var container = ApfsContainer.Open(partition);
        var gate = WriteGate.Evaluate(container);
        if (!gate.Allowed) ThrowIfWrong(gate.Report is { IsClean: false } r ? r.Errors : [.. gate.Reasons]);
    }

    private static void ThrowIfWrong(IReadOnlyList<string> errors)
    {
        if (errors.Count > 0) throw new ApfsException(ApfsErrorCode.Corrupt, $"The disk did not keep what was written to it. {errors[0]}");
    }
}
