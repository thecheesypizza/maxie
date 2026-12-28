using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <summary>
    /// Checks the HFS+ volumes of a disk for damage; only reads. A disk that can be written is closed meanwhile, so that nothing changes
    /// under the check, and is opened again afterwards.
    /// </summary>
    public UnlockResponse Check(string diskKey, CancellationToken cancel)
    {
        int? bridge = BridgeDisk(diskKey);
        if (_imageSources is not null || (bridge ?? SourceOpener.ParsePhysicalDrive(diskKey)) is not { } number)
            return new UnlockResponse(false, "Only a real disk can be checked.");
        if (!_eraseLock.TryEnter()) return new UnlockResponse(false, "A disk is being checked or erased. Try again when that has finished.");
        bool closed = false;
        string key = $"PhysicalDrive{number}";
        try
        {
            lock (_gate)
            {
                bool listed = bridge is not null ? _bridge?.Volumes.Any(v => v.Disk == number) == true : _disks.ContainsKey(key);
                if (!listed) return new UnlockResponse(false, WinText.U("Disk.Gone"));
            }
            if (bridge is not null)
            {
                try { AskBridge($"close {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
                {
                    return new UnlockResponse(false, $"The disk was not checked. {Sentence(e.Message)}");
                }
                closed = true;
            }
            using var device = new RawDiskDevice(number);
            var partitions = PartitionLocator.Survey(device).Hfs;
            if (partitions.Count == 0) return new UnlockResponse(false, "This disk has no HFS+ volume to check.");
            var text = new List<string>();
            int errors = 0;
            string? obstacle = null;
            foreach (var p in partitions)
            {
                var plan = HfsRepair.Plan(new OffsetDevice(device, p.Offset, p.Length), cancel: cancel);
                var r = plan.Report;
                obstacle ??= plan.Obstacle;
                int found = r.Errors.Count + r.SuppressedErrors;
                errors += found;
                ServiceLog.Write($"{key}: check of partition {p.Index}: {found} errors, {r.Warnings.Count} warnings. {string.Join(" ", r.Info)} {string.Join(" ", r.Errors.Take(20))}");
                if (partitions.Count > 1) text.Add($"{p.Description}:");
                text.AddRange(r.Info);
                text.AddRange(r.Warnings);
                text.AddRange(r.Errors.Take(10));
                if (found > 10) text.Add($"… and {found - 10} more problems.");
            }
            text.Insert(0, errors == 0
                ? "No problems found. The check covers the drive's structure, not what is inside the files.\n"
                : "This drive has problems. Copy your files to another drive before you do anything else with it. Nothing was changed.\n");
            if (obstacle is not null) text.Add($"\nmaxie can't repair this drive. {obstacle} Disk Utility on a Mac may be able to.");
            return new UnlockResponse(true, string.Join('\n', text), Code: errors > 0 && obstacle is null ? UnlockResponse.Repairable : null);
        }
        catch (Exception e) when (e is ApfsException or IOException or System.ComponentModel.Win32Exception)
        {
            ServiceLog.Write($"{key}: check: {e.Message}");
            return new UnlockResponse(false, $"The check could not be finished. {Sentence(e.Message)}");
        }
        finally
        {
            if (closed)
            {
                try { AskBridge($"forget {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException) { ServiceLog.Write($"HFSBridge forget {number}: {e.Message}"); }
                try { PollBridgeNow(); } catch (OperationCanceledException) { }
                QueueRescan();
            }
            _eraseLock.Exit();
        }
    }
}
