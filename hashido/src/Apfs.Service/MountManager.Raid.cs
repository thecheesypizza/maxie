using Apfs.IO;
using Apfs.Partitions;
using Apfs.Raid;
using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

/// <summary>
/// Apple software RAID: a set is one disk of the list, under a key of its own, and holds the drives of its members open. Only for reading.
/// </summary>
internal sealed partial class MountManager
{
    private const string RaidPrefix = "AppleRAID ";
    private const string RaidReadOnly = "maxie can only read Apple RAID sets so far. Nothing was changed.";

    /// <summary>The last thing said about a set or a drive (missing members, unreadable header), so that it is said once. Only the scan uses it.</summary>
    private readonly Dictionary<string, string> _raidSaid = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set that was let go with "Safely eject" → its drives (under <see cref="_gate"/>).</summary>
    private readonly Dictionary<string, string[]> _raidReleased = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsRaid(string key) => key.StartsWith(RaidPrefix, StringComparison.Ordinal);

    /// <summary>The set as a disk. Closing it closes its drives.</summary>
    private sealed class RaidDisk(string name, IBlockDevice set, (string Key, IBlockDevice Device)[] drives) : IBlockDevice
    {
        public string Name { get; } = name;
        public IReadOnlyList<(string Key, IBlockDevice Device)> Drives => drives;
        public long Length => set.Length;
        public int SectorSize => set.SectorSize;
        public void Read(long offset, Span<byte> buffer) => set.Read(offset, buffer);
        public void Dispose() { foreach (var d in drives) d.Device.Dispose(); }
    }

    /// <summary>The open set that uses this drive (under <see cref="_gate"/>).</summary>
    private TrackedDisk? RaidOn(string driveKey) => _disks.Values.FirstOrDefault(d => d.Device is RaidDisk r
        && r.Drives.Any(m => m.Key.Equals(driveKey, StringComparison.OrdinalIgnoreCase)));

    private bool DrivePresent(string key) => _imageSources is null ? RawDiskDevice.IsPresent(key) : File.Exists(key);

    /// <summary>
    /// A set that lost a drive is let go. If it is a mirror, the scan that follows opens it again from the drives that are left.
    /// </summary>
    private void CheckRaidDrives()
    {
        List<TrackedDisk> sets;
        lock (_gate) sets = [.. _disks.Values.Where(d => d.Device is RaidDisk)];
        foreach (var d in sets)
            if (((RaidDisk)d.Device).Drives.Any(m => !DrivePresent(m.Key)))
                ReleaseDisk(d.Key, WinText.U("Release.Removed"), rememberReleased: false, expected: d);
    }

    /// <summary>Opens the sets whose members are on these drives. Takes over the devices.</summary>
    private void AttachRaid(List<(string Key, IBlockDevice Device, DiskSurvey Survey)> drives)
    {
        var free = drives.ToDictionary(d => d.Key, d => d.Device, StringComparer.OrdinalIgnoreCase);
        try
        {
            var members = new List<RaidMember>();
            var driveOf = new Dictionary<Guid, string>();
            foreach (var (key, device, survey) in drives)
            {
                try
                {
                    foreach (var m in RaidMember.Find(device, survey))
                    {
                        members.Add(m);
                        driveOf[m.Member] = key;
                    }
                    _raidSaid.Remove(key);
                }
                catch (ApfsException e) { SayRaid(key, $"{key}: {e.Message}", notice: false); }
            }
            IReadOnlyList<RaidSet> sets;
            try { sets = RaidSet.Assemble(members); }
            catch (ApfsException e)
            {
                SayRaid(RaidPrefix, $"The Apple RAID drives can't be put together. {Sentence(e.Message)}", notice: true);
                return;
            }
            _raidSaid.Remove(RaidPrefix);
            foreach (var set in sets)
            {
                string key = RaidPrefix + set.Id.ToString("D").ToUpperInvariant();
                lock (_gate)
                {
                    if (_disposed) return;
                    if (_disks.ContainsKey(key) || _released.Contains(key)) continue;
                }
                if (!set.Usable)
                {
                    SayRaid(key, $"The Apple RAID set \"{set.Name}\" needs {set.Active.Count} drives, and {set.Missing} of them {(set.Missing == 1 ? "is" : "are")} missing or out of date. Connect all of them to open it.", notice: true);
                    continue;
                }
                // The drives under the set: with nested sets those of the inner ones
                string[] used = [.. Leaves(set, members).Select(m => driveOf[m.Member]).Distinct(StringComparer.OrdinalIgnoreCase)];
                if (used.Any(k => !free.ContainsKey(k))) continue; // a second set on the same drive gets its own handle in the next scan
                var disk = new RaidDisk(set.Name, set.Open(), [.. used.Select(k => (k, free[k]))]);
                foreach (var k in used) free.Remove(k);
                try
                {
                    var survey = PartitionLocator.Survey(disk);
                    if (survey.Apfs.Count == 0 && survey.Hfs.Count == 0)
                    {
                        SayRaid(key, $"The Apple RAID set \"{set.Name}\" holds no Mac volume that maxie can open.", notice: true);
                        disk.Dispose();
                        continue;
                    }
                    if (!AttachDisk(key, disk)) { disk.Dispose(); return; }
                    ForgetUnreadable(key);
                    if (set.Missing > 0)
                        SayRaid(key, $"The Apple RAID set \"{set.Name}\" is open, but {set.Missing} of its {set.Active.Count} drives {(set.Missing == 1 ? "is" : "are")} missing or out of date.", notice: true);
                    else _raidSaid.Remove(key);
                }
                catch (Exception e)
                {
                    disk.Dispose();
                    OnDiskUnreadable(key, e, mac: true);
                }
            }
        }
        finally { foreach (var d in free.Values) d.Dispose(); }
    }

    private static IEnumerable<RaidMember> Leaves(RaidSet set, List<RaidMember> found)
    {
        foreach (var m in set.Active)
        {
            if (m is null) continue;
            if (found.Any(f => f.Member == m.Member && f.Set == m.Set)) { yield return m; continue; }
            // A member that is a set itself: its drives are those of every inner set
            foreach (var inner in RaidSet.Assemble(found.Where(f => f.Set == m.Member)))
                foreach (var leaf in Leaves(inner, found)) yield return leaf;
        }
    }

    private void SayRaid(string key, string text, bool notice)
    {
        if (_raidSaid.GetValueOrDefault(key) == text) return;
        _raidSaid[key] = text;
        ServiceLog.Write(text);
        if (notice) AddNotice("uyarı", text);
    }

    /// <summary>Windows is about to remove one of the drives, or it is gone.</summary>
    private void OnRaidDriveEvent(TrackedDisk disk, DeviceNotifications.NotifyAction action)
    {
        switch (action)
        {
            case DeviceNotifications.NotifyAction.QueryRemove:
            case DeviceNotifications.NotifyAction.RemovePending:
            case DeviceNotifications.NotifyAction.RemoveComplete:
                // Not remembered: if Windows can't remove the drive after all, the next scan opens the set again
                ReleaseDisk(disk.Key, WinText.U("Release.Removed"), rememberReleased: false, expected: disk);
                break;
            case DeviceNotifications.NotifyAction.QueryRemoveFailed:
            case DeviceNotifications.NotifyAction.CustomEvent:
                ScanRequested?.Invoke();
                break;
        }
    }

    /// <summary>"Safely eject" for a set: closes it and ejects every drive of it.</summary>
    private UnlockResponse EjectRaid(TrackedDisk disk, bool force)
    {
        string[] drives = [.. ((RaidDisk)disk.Device).Drives.Select(d => d.Key)];
        var targets = drives.Select(EjectTargetOf).ToList();
        if (!force && BusyAfterSecondLook(disk) is { Count: > 0 } busy)
            return new UnlockResponse(false, WinText.U("Eject.Busy", disk.Description, string.Join(", ", busy)), Busy: true);
        lock (_gate) _raidReleased[disk.Key] = drives;
        if (!ReleaseDisk(disk.Key, "", rememberReleased: true, notify: false, closeKind: "eject", expected: disk))
        {
            lock (_gate) _raidReleased.Remove(disk.Key);
            return new UnlockResponse(false, WinText.U("Disk.Gone"));
        }
        string? error = null;
        foreach (var target in targets.Where(t => t is { Removable: true }).DistinctBy(t => t!.EjectInstanceId))
        {
            DiskEjector.Result result = default;
            for (int attempt = 1; attempt <= EjectAttempts; attempt++)
            {
                if (attempt > 1) Thread.Sleep(EjectRetryMs);
                result = _ejector.Eject(target!);
                if (result.Ok) break;
                ServiceLog.Write(WinText.T("Svc.EjectRefused", disk.Key, result.Error));
            }
            if (!result.Ok) error ??= result.Error;
        }
        if (error is not null)
        {
            lock (_gate)
            {
                _released.Remove(disk.Key);
                _raidReleased.Remove(disk.Key);
            }
            QueueRescan();
            return new UnlockResponse(false, WinText.U("Eject.Remounting", error));
        }
        bool all = targets.All(t => t is { Removable: true });
        AddNotice("bilgi", WinText.U(all ? "Notice.Ejected" : "Notice.Detached", disk.Description), requested: true);
        return new UnlockResponse(true, WinText.U(all ? "Eject.Ejected" : "Eject.Detached"));
    }
}
