using Apfs.Windows;
using Apfs.Windows.Ipc;

namespace Apfs.Service;

/// <summary>
/// The setting "Open all Mac drives read-only". It lasts until it is turned off again, also after a restart. HFSBridge keeps its own copy,
/// because it can open a drive before this service has started.
/// </summary>
internal sealed partial class MountManager
{
    private const string ReadOnlyRefusal = "All Mac drives are set to read-only. You can change this in the settings.";

    private readonly Lock _readOnlyChange = new(); // one change at a time
    private volatile bool _readOnly = File.Exists(ReadOnlyMark);

    private static string ReadOnlyMark => Path.Combine(Path.GetDirectoryName(ServiceLog.PathName)!, "read.only");

    /// <summary>Turned on only if no drive can be written any more afterwards; otherwise it stays off and the answer says why.</summary>
    public UnlockResponse SetReadOnly(bool enable)
    {
        lock (_readOnlyChange)
        {
            string? problem = enable ? ProtectAll() : null;
            if (problem is null)
                try
                {
                    if (enable) File.WriteAllBytes(ReadOnlyMark, []);
                    else File.Delete(ReadOnlyMark);
                    _readOnly = enable;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problem = Sentence(e.Message); }
            if (problem is not null)
            {
                _readOnly = File.Exists(ReadOnlyMark);
                ServiceLog.Write($"Read-only for all drives: {enable} failed: {problem}");
            }
            else ServiceLog.Write($"Read-only for all drives: {enable}");
            string? bridge = TellBridge();
            if (problem is null && bridge is not null)
                // This service has the setting; HFSBridge gets it as soon as it answers (see KeepBridgeReadOnly)
                problem = enable ? null : bridge;
            return problem is null ? new UnlockResponse(true, "") : new UnlockResponse(false, problem);
        }
    }

    /// <summary>Makes every open drive read-only; the reason if one cannot be. From its first step on nothing is opened for writing.</summary>
    private string? ProtectAll()
    {
        _readOnly = true;
        List<(string Key, int Container, string Name)> open;
        lock (_gate)
            open = [.. _disks.Values.SelectMany(d => d.Writes.Keys.Union(d.Switching).Select(c => (d.Key, c, d.Description)))];
        foreach (var (key, container, name) in open)
        {
            var r = SetWritable(key, container, enable: false, force: false);
            if (!r.Ok) return $"{name}: {r.Message}";
        }
        try { AskBridge("protect on"); }
        catch (HfsBridgeException e) { return Sentence(e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Without HFSBridge nothing can be written on its drives. But if it only did not answer in time, this is not certain.
            lock (_gate) if (_bridge is not null) return Sentence(e.Message);
        }
        return null;
    }

    /// <summary>Gives HFSBridge the setting of this service; the reason if that did not work.</summary>
    private string? TellBridge()
    {
        try { AskBridge(_readOnly ? "protect on" : "protect off"); return null; }
        catch (Exception e) when (e is IOException or HfsBridgeException or UnauthorizedAccessException or OperationCanceledException)
        {
            ServiceLog.Write($"HFSBridge read-only={_readOnly}: {e.Message}");
            return Sentence(e.Message);
        }
    }

    /// <summary>After a poll: HFSBridge missed a change, for example because it was not running.</summary>
    private void KeepBridgeReadOnly(HfsBridgeState? now)
    {
        if (now?.Protected is not { } theirs || theirs == _readOnly || !_readOnlyChange.TryEnter()) return;
        try { if (theirs != _readOnly) TellBridge(); }
        finally { _readOnlyChange.Exit(); }
    }
}
