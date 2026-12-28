using System.Globalization;
using Apfs.Hfs;
using Apfs.IO;
using Apfs.Partitions;
using Apfs.Util;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

internal sealed partial class MountManager
{
    /// <summary>
    /// Repairs the HFS+ volumes of a disk (see <see cref="HfsRepair"/>). All of them are checked first, and nothing is written if one has damage
    /// that can't be repaired. The disk is closed meanwhile and opened again afterwards.
    /// </summary>
    public UnlockResponse Repair(string diskKey, CancellationToken cancel)
    {
        int? bridge = BridgeDisk(diskKey);
        if (_imageSources is not null || (bridge ?? SourceOpener.ParsePhysicalDrive(diskKey)) is not { } number)
            return new UnlockResponse(false, "Only a real disk can be repaired.");
        if (_readOnly) return new UnlockResponse(false, ReadOnlyRefusal);
        if (!_eraseLock.TryEnter()) return new UnlockResponse(false, "A disk is being checked or erased. Try again when that has finished.");
        bool closed = false;
        string key = $"PhysicalDrive{number}";
        try
        {
            TrackedDisk? disk = null;
            lock (_gate)
            {
                bool listed = bridge is not null ? _bridge?.Volumes.Any(v => v.Disk == number) == true : _disks.TryGetValue(key, out disk);
                if (!listed) return new UnlockResponse(false, WinText.U("Disk.Gone"));
                if (IsRecovering(key)) return new UnlockResponse(false, "Files are being recovered from this disk. Stop that first.");
            }
            // Which device this is, to notice if another one takes its number before the first change
            if (EjectTargetOf(key)?.DiskInstanceId is not { } instance) return new UnlockResponse(false, WinText.U("Disk.Gone"));
            if (bridge is not null)
            {
                try { AskBridge($"close {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
                {
                    return new UnlockResponse(false, $"Nothing was changed. {Sentence(e.Message)}");
                }
            }
            else
            {
                if (BusyAfterSecondLook(disk!) is { Count: > 0 } busy)
                    return new UnlockResponse(false, $"Files are open or being copied: {string.Join(", ", busy)}. Nothing was changed.");
                if (!ReleaseDisk(key, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk))
                    return new UnlockResponse(false, WinText.U("Disk.Gone"));
            }
            closed = true;

            var grant = WriteGrant.ForRepair();
            using var device = new RawDiskWriter(number, grant);
            var plans = new List<(WritableOffsetDevice Partition, HfsRepairPlan Plan)>();
            foreach (var p in PartitionLocator.Survey(device).Hfs)
            {
                var partition = new WritableOffsetDevice(device, p.Offset, p.Length, grant);
                if (UnfinishedSave(partition)) return new UnlockResponse(false, "maxie still has an unfinished save for this drive. Eject it, connect it again and let maxie complete the save first. Nothing was changed.");
                var plan = HfsRepair.Plan(partition, cancel: cancel);
                if (plan.Obstacle is { } why) return new UnlockResponse(false, $"maxie can't repair this drive. {why} Nothing was changed.");
                if (plan.CanRepair) plans.Add((partition, plan));
            }
            if (plans.Count == 0) return new UnlockResponse(true, "There is nothing to repair.");
            if (EjectTargetOf(key)?.DiskInstanceId != instance) return new UnlockResponse(false, "Another disk is connected in its place. Nothing was changed.");
            cancel.ThrowIfCancellationRequested();
            if (_readOnly) return new UnlockResponse(false, ReadOnlyRefusal);
            int errors = 0;
            foreach (var (partition, plan) in plans)
            {
                int found = plan.Report.Errors.Count + plan.Report.SuppressedErrors;
                ServiceLog.Write($"{key}: repairing {found} errors. {string.Join(" ", plan.Report.Errors.Take(20))}");
                HfsRepair.Apply(partition, plan);
                errors += found;
            }
            ServiceLog.Write($"{key}: repaired");
            return new UnlockResponse(true, $"The drive is repaired. {(errors == 1 ? "1 problem was" : $"{errors} problems were")} corrected, and a new check found no others.");
        }
        catch (Exception e) when (e is ApfsException or IOException or System.ComponentModel.Win32Exception)
        {
            ServiceLog.Write($"{key}: repair: {e.Message}");
            return new UnlockResponse(false, $"The drive was not repaired. {Sentence((e as ApfsException)?.Detail ?? e.Message)}");
        }
        finally
        {
            if (closed)
            {
                // HFSBridge decides anew whether it can write to the drive, also if it had left it to this service
                try { AskBridge($"forget {number}"); }
                catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException) { ServiceLog.Write($"HFSBridge forget {number}: {e.Message}"); }
                lock (_gate) _released.Remove(key);
                try { PollBridgeNow(); } catch (OperationCanceledException) { }
                QueueRescan();
            }
            _eraseLock.Exit();
        }
    }

    /// <summary>
    /// HFSBridge has a save for this volume that it could not complete. It would later write it over the repair. Its folder for a volume is
    /// named after the volume's identifier and size (vault_name in service.rs).
    /// </summary>
    private static bool UnfinishedSave(IBlockDevice partition)
    {
        Span<byte> id = stackalloc byte[8];
        partition.Read(1024 + 104, id);
        string name = $"{Convert.ToHexStringLower(id)}-{partition.Length.ToString("x", CultureInfo.InvariantCulture)}";
        return File.Exists(Path.Combine(AppContext.BaseDirectory, "hfsbridge", "data", "volumes", name, "pending.bin"));
    }
}
