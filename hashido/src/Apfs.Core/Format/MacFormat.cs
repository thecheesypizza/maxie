using System.Security.Cryptography;
using Apfs.Hfs;
using Apfs.IO;

namespace Apfs.Format;

/// <summary>Makes a whole disk an empty Mac disk: GPT with one volume. The partition map comes last, so a cut-off disk looks empty, not damaged.</summary>
public static class MacFormat
{
    public const string HfsPlus = "hfsplus";

    public static string? DisplayName(string? format) => format == HfsPlus ? "Mac OS Extended (Journaled)" : null;

    /// <summary>Why this disk can't get this format, as a sentence; null if it can. To be asked before anything is erased.</summary>
    public static string? Obstacle(string? format, long diskLength, int sectorSize, string name)
    {
        if (DisplayName(format) is null) return "This format is not offered.";
        // The journal and HFSBridge both count in 512-byte sectors
        if (sectorSize != 512) return "This disk has 4096-byte sectors, which maxie can't format for a Mac yet.";
        long room = Gpt.Usable(diskLength);
        if (room < HfsFormat.MinimumLength) return "This disk is too small.";
        if (room > HfsFormat.MaximumLength) return "This disk is too large for this format (more than 16 TB).";
        try { HfsFormat.VolumeName(name); }
        catch (ArgumentException) { return "This name can't be used. Choose another one."; }
        return null;
    }

    /// <summary>Everything on the disk is lost. No volume of it may be in use.</summary>
    public static void Write(IWritableBlockDevice disk, string format, string name)
    {
        if (Obstacle(format, disk.Length, disk.SectorSize, name) is { } why) throw new ArgumentException(why);
        var (start, length) = Gpt.Place(disk.Length, [0])[0];
        Gpt.Clear(disk);
        using (var partition = new WritableOffsetDevice(disk, start, length, WriteGrant.ForErasing()))
        {
            ulong id;
            do id = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)); while (id == 0);
            var now = DateTime.UtcNow;
            HfsFormat.Write(partition, name, now, TimeZoneInfo.Local.GetUtcOffset(now), id);
            // Read back what the disk has now, before anything finds the volume
            var report = HfsCheck.Run(partition);
            if (report.Errors.Count > 0)
                throw new ApfsException(ApfsErrorCode.Corrupt, $"The disk did not keep what was written to it. {report.Errors[0]}");
        }
        Gpt.Write(disk, [new(Gpt.HfsPlus, name, start, length)], Guid.NewGuid(), Guid.NewGuid);
    }
}
