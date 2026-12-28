using Apfs.Format;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    private readonly Lock _eraseLock = new();

    /// <summary>
    /// Erases a Mac disk and formats it for Windows. Only a disk of the list can be erased, never the one Windows runs from. If anything is
    /// not as expected before the first change (disk swapped, files in use), nothing is erased and the disk is opened again.
    /// </summary>
    public UnlockResponse Erase(string diskKey, string? format, bool force)
    {
        if (WindowsFormatter.FileSystem(format) is not { } fileSystem) return new UnlockResponse(false, "This format is not offered.");
        return Erase(diskKey, null, force, fileSystem, (number, length, _) => WindowsFormatter.Run(number, length, fileSystem, TimeSpan.FromMinutes(15)));
    }

    /// <summary>
    /// Disks that can be formatted for a Mac: the Mac disks of the list, and external disks that Windows uses or that are empty.
    /// </summary>
    public FormatDisksResponse FormatDisks()
    {
        if (_imageSources is not null) return new FormatDisksResponse([]);
        if (MacFormatter.Find(TimeSpan.FromMinutes(1)) is not { } external) return new FormatDisksResponse(null);
        var list = new List<FormatDisk>();
        foreach (var d in Status(0).Disks)
        {
            if ((BridgeDisk(d.Id) ?? SourceOpener.ParsePhysicalDrive(d.Id)) is not { } number) continue;
            if (EjectTargetOf($"PhysicalDrive{number}")?.DiskInstanceId is { } instance)
                list.Add(new FormatDisk(d.Id, d.Description, [.. d.Volumes.Where(v => v.State != VolumeStatus.Hidden).Select(v => $"\"{v.Name}\"").Distinct()], instance));
            external = [.. external.Where(e => e.Number != number)];
        }
        foreach (var e in external)
        {
            List<string> set;
            lock (_gate) set = [.. RaidOn($"PhysicalDrive{e.Number}")?.Volumes.Select(v => $"\"{v.Name}\" (Apple RAID)") ?? []];
            if (EjectTargetOf($"PhysicalDrive{e.Number}")?.DiskInstanceId is { } instance)
                list.Add(new FormatDisk($"PhysicalDrive{e.Number}", PipeProtocol.ClampDiskDescription(DescribeDisk($"PhysicalDrive{e.Number}", e.Length, e.Model)), [.. set.Concat(e.Volumes).Take(8)], instance));
        }
        return new FormatDisksResponse(list);
    }

    /// <summary>Erases a disk of <see cref="FormatDisks"/> and formats it for a Mac.</summary>
    /// <param name="instance">The device that the person chose; if another one has its number by now, nothing is erased.</param>
    public UnlockResponse FormatForMac(string diskKey, string? format, IReadOnlyList<MacPartition> partitions, string? password, string? hint, string? instance, bool force)
    {
        if (MacFormat.DisplayName(format) is not { } display) return new UnlockResponse(false, "This format is not offered.");
        if (string.IsNullOrEmpty(instance)) return new UnlockResponse(false, WinText.U("Disk.Gone"));
        return Erase(diskKey, instance, force, display, (number, length, same) => MacFormatter.Run(number, length, format!, partitions, password, hint, same),
            (length, sector) => MacFormat.Obstacle(format, length, sector, partitions) ?? MacFormat.SecretObstacle(format, password, hint));
    }

    /// <param name="chosen">Null: only a Mac disk of the list. Otherwise also an external disk, if it is still this device.</param>
    /// <param name="obstacle">Size and sector size of the disk → why it can't be formatted this way.</param>
    private UnlockResponse Erase(string diskKey, string? chosen, bool force, string fileSystem,
        Func<int, long, Func<bool>, WindowsFormatter.Result> format, Func<long, int, string?>? obstacle = null)
    {
        if (_imageSources is not null) return new UnlockResponse(false, "Only a real disk can be erased.");
        if (!_eraseLock.TryEnter()) return new UnlockResponse(false, "Another disk is being erased. Try again when it has finished.");
        try { return EraseCore(diskKey, chosen, fileSystem, force, format, obstacle); }
        finally { _eraseLock.Exit(); }
    }

    private UnlockResponse EraseCore(string diskKey, string? chosen, string fileSystem, bool force,
        Func<int, long, Func<bool>, WindowsFormatter.Result> format, Func<long, int, string?>? obstacle)
    {
        int? bridge = BridgeDisk(diskKey);
        if ((bridge ?? SourceOpener.ParsePhysicalDrive(diskKey)) is not { } number) return new UnlockResponse(false, "Only a real disk can be erased.");
        string key = $"PhysicalDrive{number}", title;
        TrackedDisk? disk = null;
        // A disk that is not a Mac disk: Windows must count it as external right now
        var external = chosen is null || bridge is not null ? null : MacFormatter.Find(TimeSpan.FromMinutes(1))?.FirstOrDefault(e => e.Number == number);
        bool listed;
        TrackedDisk? raid;
        lock (_gate)
        {
            raid = RaidOn(key);
            listed = bridge is not null ? _bridge?.Volumes.Any(v => v.Disk == number) == true : _disks.TryGetValue(key, out disk);
            if (!listed && (external is null || _bridge?.Volumes.Any(v => v.Disk == number) == true)) return new UnlockResponse(false, WinText.U("Disk.Gone"));
            if (IsRecovering(key)) return new UnlockResponse(false, "Files are being recovered from this disk. Stop that first.");
            title = disk?.Description ?? (listed ? BridgeTitle(number) : DescribeDisk(key, external!.Length, external.Model));
        }
        // Which device this is, to notice if another one takes its number before the first change
        if (EjectTargetOf(key)?.DiskInstanceId is not { } instance) return new UnlockResponse(false, WinText.U("Disk.Gone"));
        if (chosen is not null && chosen != instance) return new UnlockResponse(false, "Another disk is connected in its place. Nothing was erased.");
        if (obstacle is not null)
        {
            try
            {
                using var device = new RawDiskDevice(number);
                if (obstacle(device.Length, device.SectorSize) is { } why) return new UnlockResponse(false, $"{why} Nothing was erased.");
            }
            catch (ApfsException e) { return new UnlockResponse(false, $"Nothing was erased. {Sentence(e.Message)}"); }
        }

        bool released = false;
        try
        {
            if (bridge is not null)
            {
                try { AskBridge($"close {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
                {
                    // Open files are never closed by force there: the person closes them and tries again
                    ServiceLog.Write($"HFSBridge close {number}: {e.Message}");
                    return new UnlockResponse(false, $"Nothing was erased. {Sentence(e.Message)}");
                }
            }
            else if (listed)
            {
                if (!force && BusyAfterSecondLook(disk!) is { Count: > 0 } busy)
                    return new UnlockResponse(false, $"Files are open or being copied: {string.Join(", ", busy)}. Nothing was erased.", Busy: true);
                if (!ReleaseDisk(key, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk))
                    return new UnlockResponse(false, WinText.U("Disk.Gone"));
            }
            else if (raid is not null)
            {
                if (!force && BusyAfterSecondLook(raid) is { Count: > 0 } busy)
                    return new UnlockResponse(false, $"This disk is part of {raid.Description}. Files are open or being copied there: {string.Join(", ", busy)}. Nothing was erased.", Busy: true);
                lock (_gate) _released.Add(key); // no scan may open the drive for the set again until this is over
                ReleaseDisk(raid.Key, "", rememberReleased: false, notify: false, closeKind: "eject", expected: raid);
            }
            released = true;

            long length;
            using (var device = new RawDiskDevice(number))
            {
                var survey = PartitionLocator.Survey(device);
                if (listed && survey.Apfs.Count == 0 && survey.Hfs.Count == 0) return new UnlockResponse(false, "This is not a Mac disk any more. Nothing was erased.");
                length = device.Length;
            }
            bool Same() => EjectTargetOf(key)?.DiskInstanceId == instance;
            if (!Same()) return new UnlockResponse(false, "Another disk is connected in its place. Nothing was erased.");

            ServiceLog.Write($"{key} ({title}): erasing, {fileSystem}");
            var r = format(number, length, Same);
            ServiceLog.Write($"{key}: {(r.Ok ? $"formatted as {fileSystem}{(r.Letter is { } at ? $", drive {at}" : "")}" : $"not formatted (begun: {r.Begun}): {r.Error}")}");
            if (r.Ok) return new UnlockResponse(true, $"{title} is empty and formatted as {fileSystem}{(r.Letter is { } l ? $". It is drive {l}:." : chosen is null ? ". Windows gave it no drive letter." : ". It can take a moment to appear.")}");
            return new UnlockResponse(false, r.Begun
                ? $"The disk was erased, but formatting did not finish: {Sentence(r.Error!)} {(chosen is null ? "Windows' Disk Management can format it." : "It is empty now. Try to format it again.")}"
                : $"Nothing was erased. {Sentence(r.Error!)}");
        }
        catch (Exception e) when (e is ApfsException or IOException or System.ComponentModel.Win32Exception)
        {
            ServiceLog.Write($"{key}: erase: {e.Message}");
            return new UnlockResponse(false, $"The disk could not be formatted. {Sentence(e.Message)}");
        }
        finally
        {
            // Look at the disk again: it is no Mac disk any more, or it was left alone and is opened again. HFSBridge looks at a disk only
            // once, so it must forget one that was not its own before as well, or the new HFS+ volume would be opened here, read-only.
            if (released)
                try { AskBridge($"forget {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException) { ServiceLog.Write($"HFSBridge forget {number}: {e.Message}"); }
            lock (_gate)
            {
                _released.Remove(key);
                _bridgeTitles.Remove(number);
            }
            if (released)
            {
                try { PollBridgeNow(); } catch (OperationCanceledException) { }
                QueueRescan();
            }
        }
    }
}
