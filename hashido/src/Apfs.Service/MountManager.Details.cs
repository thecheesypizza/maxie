using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <summary>What is known about a disk of the list and the space on its mounted volumes, as text for a person.</summary>
    public UnlockResponse Details(string diskKey)
    {
        if (_imageSources is not null || (BridgeDisk(diskKey) ?? SourceOpener.ParsePhysicalDrive(diskKey)) is not { } number)
            return new UnlockResponse(false, "Only a real disk has details.");
        var volumes = Status(0).Disks.FirstOrDefault(d => d.Id == diskKey)?.Volumes;
        if (volumes is null) return new UnlockResponse(false, WinText.U("Disk.Gone"));

        string? device = null;
        try { device = DiskDetails.Read(number, TimeSpan.FromSeconds(30)); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { ServiceLog.Write($"PhysicalDrive{number}: details: {e.Message}"); }

        var parts = new List<string>();
        foreach (var v in volumes.Where(v => v.State != VolumeStatus.Hidden))
        {
            string kind = v.Format == VolumeStatus.HfsPlus ? "HFS+" : "APFS";
            string space = "";
            if (v.MountPoint is [var letter, ':', ..])
                try
                {
                    var drive = new DriveInfo(letter.ToString());
                    space = $", {SizeText.Format(drive.TotalFreeSpace, ServiceLanguage.Format)} free of {SizeText.Format(drive.TotalSize, ServiceLanguage.Format)}";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // ejected in the meantime
            parts.Add($"{v.Name}: {kind}{space}{(v.State == VolumeStatus.Mounted ? v.Writable ? ", can be written" : ", read-only" : "")}");
        }
        parts.Add("");
        parts.Add(device ?? "Windows gave no details about this disk.");
        return new UnlockResponse(true, string.Join('\n', parts).Trim().ReplaceLineEndings("\n"));
    }
}
