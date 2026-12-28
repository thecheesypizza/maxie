using Apfs.Windows;
using Apfs.Windows.Ipc;
using Apfs.Windows.Localization;

namespace Apfs.Service;

/// <summary>
/// Plain HFS+ drives belong to the HFSBridge service, which can write them. Each physical drive has exactly one owner: HFSBridge if all
/// its Mac partitions are plain HFS+, this service otherwise (APFS, mixed, case-sensitive HFS+). Here the drives of HFSBridge are kept out
/// of the scan, shown in the disk list, and their buttons are passed on.
/// </summary>
internal sealed partial class MountManager
{
    private static readonly TimeSpan BridgeInterval = TimeSpan.FromSeconds(2);
    /// <summary>So long a new HFS+ drive waits for HFSBridge to claim it; after that it is mounted read-only here.</summary>
    private static readonly TimeSpan BridgeWait = TimeSpan.FromSeconds(15);
    /// <summary>Saving and ejecting: HFSBridge itself gives up after 2 minutes.</summary>
    private static readonly TimeSpan BridgeCommandTimeout = TimeSpan.FromMinutes(3);

    private readonly CancellationTokenSource _bridgeStop = new();
    /// <summary>One poll at a time (the loop and the end of a command).</summary>
    private readonly SemaphoreSlim _bridgePoll = new(1, 1);

    // All below under _gate
    private HfsBridgeState? _bridge; // null: no answer at the last poll
    private readonly Dictionary<string, long> _bridgeWaiting = new(StringComparer.OrdinalIgnoreCase); // drive key → waiting since
    private readonly Dictionary<int, (long Length, string? Model)> _bridgeTitles = [];
    private readonly Dictionary<(int Disk, long Start), (char Letter, string Name)> _bridgeNames = [];
    private readonly HashSet<string> _bridgeLost = [];
    private bool _bridgeErrorLogged;

    private static int? BridgeDisk(string id) => id.StartsWith(DiskStatus.HfsBridgePrefix, StringComparison.Ordinal)
        && int.TryParse(id.AsSpan(DiskStatus.HfsBridgePrefix.Length), out int n) ? n : null;

    /// <summary>true: HFSBridge serves this drive; false: it left the drive to this service; null: not known (yet).</summary>
    private bool? BridgeOwns(string key)
    {
        if (SourceOpener.ParsePhysicalDrive(key) is not { } n) return false;
        lock (_gate) return _bridge?.Disks.TryGetValue(n, out bool mine) == true ? mine : null;
    }

    private Task _bridgeLoop = Task.CompletedTask;

    public void StartBridge()
    {
        if (_imageSources is not null) return;
        using (ExecutionContext.SuppressFlow()) _bridgeLoop = Task.Run(BridgeLoop);
    }

    /// <summary>After the loop has ended, so that it can't set the icons again.</summary>
    private void DropDriveIcons()
    {
        if (_imageSources is not null) return;
        try { _bridgeLoop.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        DriveIcons.Set(new HashSet<char>());
    }

    private async Task BridgeLoop()
    {
        var ct = _bridgeStop.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollBridge(ct);
                HfsBridgeState? now;
                lock (_gate) now = _bridge;
                KeepBridgeReadOnly(now);
                DriveIcons.Set(MountedLetters());
                await Task.Delay(BridgeInterval, ct);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                ServiceLog.Write($"HFSBridge: {e}"); // not expected: the loop goes on, the trace stays
                try { await Task.Delay(BridgeInterval, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>The drive letters of all Mac volumes, from both services.</summary>
    private HashSet<char> MountedLetters()
    {
        lock (_gate)
            return _disks.Values.SelectMany(d => d.Volumes).Select(v => v.Mount?.MountPoint ?? v.WritableMount?.MountPoint)
                .Where(m => m is [_, ':', ..]).Select(m => char.ToUpperInvariant(m![0]))
                .Concat((_bridge?.Volumes ?? []).Where(v => v.IsMounted).Select(v => char.ToUpperInvariant(v.Letter!.Value))).ToHashSet();
    }

    private async Task PollBridge(CancellationToken ct)
    {
        await _bridgePoll.WaitAsync(ct);
        try
        {
            HfsBridgeState? now = null;
            string? error = null;
            try { now = HfsBridgeState.Parse(await HfsBridgeClient.AskAsync("status", TimeSpan.FromSeconds(5), ct)); }
            catch (Exception e) when (e is IOException or HfsBridgeException or InvalidDataException or UnauthorizedAccessException) { error = e.Message; }
            await ApplyBridge(now, error);
        }
        finally { _bridgePoll.Release(); }
    }

    private async Task ApplyBridge(HfsBridgeState? now, string? error)
    {
        // Volume names come from the mounted drive: outside the lock, once per mount
        var names = new Dictionary<(int, long), (char, string)>();
        Dictionary<(int, long), (char Letter, string Name)> known;
        lock (_gate) known = new(_bridgeNames);
        foreach (var v in now?.Volumes ?? [])
            if (v.IsMounted)
                names[(v.Disk, v.Start)] = known.TryGetValue((v.Disk, v.Start), out var old) && old.Letter == v.Letter && old.Name.Length > 0
                    ? old : (v.Letter!.Value, await LabelOf(v.Letter.Value));

        bool logError = false, answersAgain = false, ownersChanged;
        var mounted = new List<(HfsBridgeVolume Volume, string Name)>();
        var lost = new List<char>();
        lock (_gate)
        {
            if (now is null)
            {
                logError = !_bridgeErrorLogged;
                _bridgeErrorLogged = true;
            }
            else
            {
                answersAgain = _bridgeErrorLogged;
                _bridgeErrorLogged = false;
                bool quiet = Environment.TickCount64 < _quietAttachUntil;
                foreach (var v in now.Volumes)
                    if (v.IsMounted && !quiet && !_bridgeNames.ContainsKey((v.Disk, v.Start))) mounted.Add((v, names[(v.Disk, v.Start)].Item2));
                foreach (var (letter, id) in now.Lost)
                    if (_bridgeLost.Add(id)) lost.Add(letter);
                _bridgeLost.IntersectWith(now.Lost.Select(l => l.Id));
                // A volume keeps its name while it is reopened (read-only ↔ writable), so that this is not announced as a new drive
                foreach (var gone in _bridgeNames.Keys.Where(k => !now.Volumes.Any(v => (v.Disk, v.Start) == k)).ToList()) _bridgeNames.Remove(gone);
                foreach (var (k, name) in names) _bridgeNames[k] = name;
                foreach (int gone in _bridgeTitles.Keys.Where(n => !now.Disks.GetValueOrDefault(n)).ToList()) _bridgeTitles.Remove(gone);
            }
            ownersChanged = !SameOwners(_bridge, now);
            _bridge = now;
        }
        if (logError) ServiceLog.Write($"HFSBridge does not answer, HFS+ drives are opened read-only here: {error}");
        if (answersAgain) ServiceLog.Write("HFSBridge answers");
        foreach (char letter in lost)
            AddNotice("uyarı", $"Drive {letter}: was unplugged before it was ejected. Connect it again so that {Branding.ProductName} can finish saving.");
        foreach (var (v, name) in mounted)
            AddNotice("bilgi", v.State == "write" ? $"\"{name}\" was mounted as drive {v.Letter}: and can be written. Use \"Safely eject\" before removing the disk."
                : WinText.U("Notice.Mounted", name, $"{v.Letter}:"));
        if (ownersChanged) ScanRequested?.Invoke();

        static bool SameOwners(HfsBridgeState? a, HfsBridgeState? b) => a is null || b is null ? a is null && b is null
            : a.Disks.Count == b.Disks.Count && a.Disks.All(d => b.Disks.TryGetValue(d.Key, out bool mine) && mine == d.Value);
    }

    /// <summary>The volume's name, empty if Windows does not give it soon.</summary>
    private static async Task<string> LabelOf(char letter)
    {
        try { return await Task.Run(() => new DriveInfo(letter.ToString()).VolumeLabel).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException) { return ""; }
    }

    // ---------------- Scan ----------------

    /// <summary>Lets go of HFS+ drives that were mounted here (HFSBridge did not answer) and that HFSBridge serves now.</summary>
    private void YieldToBridge()
    {
        List<TrackedDisk> plain;
        lock (_gate) plain = [.. _disks.Values.Where(d => d.ApfsCount == 0 && d.Hfs.Count > 0)];
        foreach (var d in plain)
            if (BridgeOwns(d.Key) == true && ReleaseDisk(d.Key, "", rememberReleased: false, notify: false, expected: d))
                ServiceLog.Write($"{d.Key}: handed over to HFSBridge");
    }

    /// <summary>Whether the scan leaves this drive alone without opening it: HFSBridge serves it and its title is known.</summary>
    private bool SkipForBridge(string key)
    {
        if (_imageSources is not null || BridgeOwns(key) != true) return false;
        lock (_gate) return SourceOpener.ParsePhysicalDrive(key) is { } n && _bridgeTitles.ContainsKey(n);
    }

    /// <summary>A drive with only HFS+ partitions: true if it must not be mounted here (now).</summary>
    private bool LeaveToBridge(string key, long length, string? model)
    {
        if (_imageSources is not null || SourceOpener.ParsePhysicalDrive(key) is not { } number) return false;
        bool? owns = BridgeOwns(key);
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (owns is not null) _bridgeWaiting.Remove(key);
            if (owns == true) _bridgeTitles[number] = (length, model);
            if (owns is { } known) return known;
            if (!_bridgeWaiting.TryGetValue(key, out long since)) _bridgeWaiting[key] = since = now;
            if (now - since >= (long)BridgeWait.TotalMilliseconds) return false;
        }
        ScanRequested?.Invoke();
        return true;
    }

    private void ForgetBridgeWait(string key) { lock (_gate) _bridgeWaiting.Remove(key); }

    // ---------------- Status and buttons ----------------

    /// <summary>The drives of HFSBridge as entries of the disk list (under <see cref="_gate"/>).</summary>
    private IEnumerable<DiskStatus> BridgeDisks()
    {
        foreach (var disk in (_bridge?.Volumes ?? []).GroupBy(v => v.Disk).OrderBy(g => g.Key))
        {
            var volumes = new List<VolumeStatus>();
            int container = -1;
            foreach (var v in disk.OrderBy(v => v.Start))
            {
                container++;
                string name = _bridgeNames.TryGetValue((v.Disk, v.Start), out var n) ? n.Name : "";
                if (name.Length == 0) name = v.Letter is { } l ? $"{l}:" : "HFS+";
                if (v.IsMounted)
                    volumes.Add(new VolumeStatus(0, PipeProtocol.ClampVolumeName(name), VolumeStatus.Mounted, $"{v.Letter}:", null, null,
                        Writable: v.State == "write", Container: container, Format: VolumeStatus.HfsPlus,
                        WriteBlockReason: v.State == "read" && v.Enabled && v.Note.Length > 0 ? Sentence(v.Note) : null));
                else if (v.State == "off" && v.Note.Length > 0)
                    volumes.Add(new VolumeStatus(0, PipeProtocol.ClampVolumeName(name), VolumeStatus.Failed, null, null,
                        PipeProtocol.ClampVolumeMessage(Sentence(v.Note)), Container: container, Format: VolumeStatus.HfsPlus));
            }
            if (volumes.Count > 0)
                yield return new DiskStatus(DiskStatus.HfsBridgePrefix + disk.Key, $"PhysicalDrive{disk.Key}", PipeProtocol.ClampDiskDescription(BridgeTitle(disk.Key)),
                    volumes, Writable: volumes.Any(v => v.Writable));
        }
    }

    /// <summary>Why HFSBridge left this HFS+ drive to this service, where it is read-only; null if it did not (under <see cref="_gate"/>).</summary>
    private string? BridgeReason(string key) => SourceOpener.ParsePhysicalDrive(key) is { } n && _bridge?.Left.TryGetValue(n, out var why) == true ? Sentence(why) : null;

    /// <summary>Under <see cref="_gate"/>.</summary>
    private string BridgeTitle(int number)
    {
        var (length, model) = _bridgeTitles.TryGetValue(number, out var t) ? t
            : ((_bridge?.Volumes ?? []).Where(v => v.Disk == number).Sum(v => v.Size), null);
        return DescribeDisk($"PhysicalDrive{number}", length, model);
    }

    private static string Sentence(string s) => s.EndsWith('.') ? s : s + ".";

    private HfsBridgeVolume? BridgeVolume(int number, int container)
    {
        lock (_gate) return _bridge?.Volumes.Where(v => v.Disk == number).OrderBy(v => v.Start).ElementAtOrDefault(container);
    }

    private static string AskBridge(string command) => HfsBridgeClient.AskAsync(command, BridgeCommandTimeout).GetAwaiter().GetResult();

    private void PollBridgeNow() => PollBridge(_bridgeStop.Token).GetAwaiter().GetResult();

    /// <summary>
    /// HFSBridge never closes open files on request, so there is nothing to confirm and force: the answer says that files are open.
    /// </summary>
    private UnlockResponse EjectBridge(int number)
    {
        char? letter;
        string title;
        lock (_gate)
        {
            letter = _bridge?.Volumes.FirstOrDefault(v => v.Disk == number && v.Letter is not null)?.Letter;
            title = BridgeTitle(number);
        }
        if (letter is null) return new UnlockResponse(false, WinText.U("Disk.Gone"));
        try
        {
            bool removed = AskBridge($"eject {letter}").Trim() == "removed";
            AddNotice("bilgi", WinText.U(removed ? "Notice.Ejected" : "Notice.Detached", title), requested: true);
            PollBridgeNow();
            return new UnlockResponse(true, WinText.U(removed ? "Eject.Ejected" : "Eject.Detached"));
        }
        catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
        {
            ServiceLog.Write($"HFSBridge eject {letter}: {e.Message}");
            return new UnlockResponse(false, Sentence(e.Message));
        }
    }

    private UnlockResponse SetWritableBridge(int number, int container, bool enable)
    {
        if (BridgeVolume(number, container) is not { Letter: { } letter } before) return new UnlockResponse(false, WinText.U("Disk.Gone"));
        try
        {
            AskBridge($"{(enable ? "write" : "readonly")} {letter}");
            // The drive is opened again (the first time after a check): wait for the outcome, so that the answer is true
            HfsBridgeVolume? after = null;
            for (long begun = Environment.TickCount64; Environment.TickCount64 - begun < 60_000; Thread.Sleep(300))
            {
                PollBridgeNow();
                lock (_gate) after = _bridge?.Volumes.FirstOrDefault(v => v.Disk == number && v.Start == before.Start);
                if (after is null || after.State != "opening") break;
            }
            if (after is null) return new UnlockResponse(false, WinText.U("Disk.Gone"));
            string name;
            lock (_gate) name = _bridgeNames.TryGetValue((number, before.Start), out var n) && n.Name.Length > 0 ? n.Name : $"{letter}:";
            if (after.State == (enable ? "write" : "read"))
                return new UnlockResponse(true, enable ? WinText.U("Write.Enabled", name, $"{after.Letter}:") : WinText.U("Write.RemountedReadOnly"));
            string why = after.Note.Length > 0 ? Sentence(after.Note) : "The drive is still being opened.";
            return new UnlockResponse(false, enable && after.State == "read" ? WinText.U("Write.EnableFailed", why) : why);
        }
        catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
        {
            ServiceLog.Write($"HFSBridge write={enable} {letter}: {e.Message}");
            return new UnlockResponse(false, Sentence(e.Message));
        }
    }

    /// <summary>"Scan again": volumes that were released, or that could not be opened, are opened again.</summary>
    private void ReopenBridge()
    {
        List<char> letters;
        lock (_gate) letters = [.. (_bridge?.Volumes ?? []).Where(v => v.State == "off").Select(v => v.Letter).OfType<char>()];
        foreach (char letter in letters)
            try { HfsBridgeClient.AskAsync($"open {letter}", TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException) { ServiceLog.Write($"HFSBridge open {letter}: {e.Message}"); }
    }
}
