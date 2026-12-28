using System.Globalization;
using Apfs.Format;
using Apfs.IO;

namespace Apfs.Windows;

/// <summary>A disk as Windows sees it, that can be formatted for a Mac.</summary>
/// <param name="Volumes">What Windows shows of it, for example <c>E: "PHOTOS" (exFAT)</c>.</param>
public sealed record ExternalDisk(int Number, long Length, int SectorSize, string Model, IReadOnlyList<string> Volumes);

/// <summary>Formats a whole disk for a Mac. Windows only clears it; the volumes themselves are written by <see cref="MacFormat"/>.</summary>
public static class MacFormatter
{
    /// <summary>External disks and attached virtual disks. Never the disk that Windows runs from, and no built-in disk.</summary>
    /// <returns>Null if Windows gave no answer.</returns>
    public static IReadOnlyList<ExternalDisk>? Find(TimeSpan timeout) =>
        WindowsPowerShell.Run(FindScript, timeout) is { } r ? ParseDisks(r.Output) : null;

    public static IReadOnlyList<ExternalDisk>? ParseDisks(string output)
    {
        var disks = new List<ExternalDisk>();
        bool complete = false;
        foreach (string line in output.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line == "END") complete = true;
            else if (line.Split('\t') is ["DISK", var n, var size, var sector, var model]
                && int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length) && length > 0
                && int.TryParse(sector, NumberStyles.None, CultureInfo.InvariantCulture, out int bytes))
                disks.Add(new(number, length, bytes, model.Trim(), new List<string>()));
            else if (line.Split('\t') is ["VOLUME", var letter, var label, var fileSystem] && disks.Count > 0)
            {
                string text = string.Join(" ", new[] { letter.Length > 0 ? $"{letter}:" : "", label.Length > 0 ? $"\"{label}\"" : "",
                    fileSystem.Length > 0 ? $"({fileSystem})" : "" }.Where(t => t.Length > 0));
                if (text.Length > 0) ((List<string>)disks[^1].Volumes).Add(text);
            }
        }
        return complete ? disks : null;
    }

    /// <param name="length">The size of the disk that is meant. Another size: another disk, nothing is done.</param>
    /// <param name="stillThere">Asked right before the first own write: is it still the same device?</param>
    public static WindowsFormatter.Result Run(int disk, long length, string format, IReadOnlyList<MacPartition> partitions,
        string? password, string? hint, Func<bool> stillThere)
    {
        var cleared = WindowsPowerShell.Run(ClearScript(disk, length), TimeSpan.FromMinutes(3)) is { } r
            ? WindowsFormatter.Parse(r.Output, r.Errors) : new WindowsFormatter.Result(false, null, "Windows did not finish in time.", true);
        if (!cleared.Ok) return cleared;
        try
        {
            using (var device = new RawDiskWriter(disk, WriteGrant.ForErasing()))
            {
                if (device.Length != length || !stillThere()) return new(false, null, "Another disk is connected in its place.", true);
                MacFormat.Write(device, format, partitions, password, hint);
            }
        }
        catch (Exception e) when (e is ApfsException or IOException or ArgumentException)
        {
            return new(false, null, (e as ApfsException)?.Detail ?? e.Message, true);
        }
        // Windows still remembers an empty disk
        WindowsPowerShell.Run($"Update-Disk -Number {disk} -ErrorAction SilentlyContinue", TimeSpan.FromMinutes(1));
        return new(true, null, null, true);
    }

    private const string FindScript = """
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        function Clean($text) { "$text" -replace '\s+', ' ' }
        foreach ($d in Get-Disk) {
            if ($d.IsBoot -or $d.IsSystem -or $d.Size -eq 0) { continue }
            if ("$($d.BusType)" -notin 'USB', 'SD', 'MMC', '1394', 'File Backed Virtual') { continue }
            "DISK`t$($d.Number)`t$($d.Size)`t$($d.LogicalSectorSize)`t$(Clean $d.FriendlyName)"
            foreach ($p in Get-Partition -DiskNumber $d.Number -ErrorAction SilentlyContinue) {
                $v = $p | Get-Volume -ErrorAction SilentlyContinue
                if ($v) { "VOLUME`t$("$($p.DriveLetter)".Trim([char]0))`t$(Clean $v.FileSystemLabel)`t$(Clean $v.FileSystem)" }
            }
        }
        'END'
        """;

    private static string ClearScript(int disk, long length) => $$"""
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
            $d = Get-Disk -Number {{disk}}
            if ($d.IsBoot -or $d.IsSystem) { throw 'Windows runs from this disk.' }
            if ([uint64]$d.Size -ne {{length}}) { throw 'Another disk is connected in its place.' }
            if ($d.IsOffline) { Set-Disk -Number {{disk}} -IsOffline $false }
            if ($d.IsReadOnly) { Set-Disk -Number {{disk}} -IsReadOnly $false }
            'BEGUN'
            if ((Get-Disk -Number {{disk}}).PartitionStyle -ne 'RAW') { Clear-Disk -Number {{disk}} -RemoveData -RemoveOEM -Confirm:$false }
            'DONE'
        } catch { "FAILED $($_.Exception.Message -replace '\s+', ' ')" }
        """;
}
