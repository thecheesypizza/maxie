using System.Security.Cryptography;
using Apfs.Container;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Write;

namespace Apfs.Format;

/// <summary>Makes a whole disk an empty Mac disk: GPT with one volume. The partition map comes last, so a cut-off disk looks empty, not damaged.</summary>
public static class MacFormat
{
    public const string HfsPlus = "hfsplus", Apfs = "apfs";

    public static string? DisplayName(string? format) => format switch { HfsPlus => "Mac OS Extended (Journaled)", Apfs => "APFS", _ => null };

    /// <summary>Why this disk can't get this format, as a sentence; null if it can. To be asked before anything is erased.</summary>
    public static string? Obstacle(string? format, long diskLength, int sectorSize, string name)
    {
        if (DisplayName(format) is null) return "This format is not offered.";
        // The journal and HFSBridge both count in 512-byte sectors
        if (sectorSize != 512) return "This disk has 4096-byte sectors, which maxie can't format for a Mac yet.";
        long room = Gpt.Usable(diskLength);
        bool apfs = format == Apfs;
        if (room < (apfs ? ApfsFormat.MinimumLength : HfsFormat.MinimumLength)) return "This disk is too small.";
        if (room > (apfs ? ApfsFormat.MaximumLength : HfsFormat.MaximumLength))
            return $"This disk is too large for this format (more than {(apfs ? 20 : 16)} TB).";
        try { _ = apfs ? ApfsFormat.VolumeName(name) : HfsFormat.VolumeName(name); }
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
            if (format == Apfs) WriteApfs(partition, name);
            else WriteHfsPlus(partition, name);
        }
        Gpt.Write(disk, [new(format == Apfs ? Gpt.Apfs : Gpt.HfsPlus, name, start, length)], Guid.NewGuid(), Guid.NewGuid);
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
