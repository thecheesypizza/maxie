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
        if (_imageSources is not null) return new UnlockResponse(false, "Only a real disk can be erased.");
        if (!_eraseLock.TryEnter()) return new UnlockResponse(false, "Another disk is being erased. Try again when it has finished.");
        try { return EraseCore(diskKey, fileSystem, force); }
        finally { _eraseLock.Exit(); }
    }

    private UnlockResponse EraseCore(string diskKey, string fileSystem, bool force)
    {
        int? bridge = BridgeDisk(diskKey);
        if ((bridge ?? SourceOpener.ParsePhysicalDrive(diskKey)) is not { } number) return new UnlockResponse(false, "Only a real disk can be erased.");
        string key = $"PhysicalDrive{number}", title;
        TrackedDisk? disk = null;
        lock (_gate)
        {
            bool listed = bridge is not null ? _bridge?.Volumes.Any(v => v.Disk == number) == true : _disks.TryGetValue(key, out disk);
            if (!listed) return new UnlockResponse(false, WinText.U("Disk.Gone"));
            if (IsRecovering(key)) return new UnlockResponse(false, "Files are being recovered from this disk. Stop that first.");
            title = disk?.Description ?? BridgeTitle(number);
        }
        // Which device this is, to notice if another one takes its number before the first change
        if (EjectTargetOf(key)?.DiskInstanceId is not { } instance) return new UnlockResponse(false, WinText.U("Disk.Gone"));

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
            else
            {
                if (!force && BusyAfterSecondLook(disk!) is { Count: > 0 } busy)
                    return new UnlockResponse(false, $"Files are open or being copied: {string.Join(", ", busy)}. Nothing was erased.", Busy: true);
                if (!ReleaseDisk(key, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk))
                    return new UnlockResponse(false, WinText.U("Disk.Gone"));
            }
            released = true;

            long length;
            using (var device = new RawDiskDevice(number))
            {
                var survey = PartitionLocator.Survey(device);
                if (survey.Apfs.Count == 0 && survey.Hfs.Count == 0) return new UnlockResponse(false, "This is not a Mac disk any more. Nothing was erased.");
                length = device.Length;
            }
            if (EjectTargetOf(key)?.DiskInstanceId != instance) return new UnlockResponse(false, "Another disk is connected in its place. Nothing was erased.");

            ServiceLog.Write($"{key} ({title}): erasing, {fileSystem}");
            var r = WindowsFormatter.Run(number, length, fileSystem, TimeSpan.FromMinutes(15));
            ServiceLog.Write($"{key}: {(r.Ok ? $"formatted as {fileSystem}, drive {r.Letter}" : $"not formatted (begun: {r.Begun}): {r.Error}")}");
            if (r.Ok) return new UnlockResponse(true, $"{title} is empty and formatted as {fileSystem}{(r.Letter is { } l ? $". It is drive {l}:." : ". Windows gave it no drive letter.")}");
            return new UnlockResponse(false, r.Begun
                ? $"The disk was erased, but formatting did not finish: {Sentence(r.Error!)} Windows' Disk Management can format it."
                : $"Nothing was erased. {Sentence(r.Error!)}");
        }
        catch (Exception e) when (e is ApfsException or IOException or System.ComponentModel.Win32Exception)
        {
            ServiceLog.Write($"{key}: erase: {e.Message}");
            return new UnlockResponse(false, $"The disk could not be formatted. {Sentence(e.Message)}");
        }
        finally
        {
            // Look at the disk again: it is no Mac disk any more, or it was left alone and is opened again
            if (released && bridge is not null)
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
