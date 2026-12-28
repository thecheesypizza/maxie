using System.Diagnostics;
using System.Text;

namespace Apfs.Windows;

/// <summary>
/// Erases a whole disk and formats it for Windows. Windows does the work itself (the Storage commands of PowerShell), so that the result is
/// what Disk Management would make: GPT, one partition over the whole disk, a drive letter. Needs administrator rights.
/// </summary>
public static class WindowsFormatter
{
    /// <param name="Begun">The disk was changed, also if it failed afterwards.</param>
    public sealed record Result(bool Ok, char? Letter, string? Error, bool Begun);

    /// <summary>The file system by its Windows name; null if it is not one of the two that are offered.</summary>
    public static string? FileSystem(string? name) => name?.ToLowerInvariant() switch { "exfat" => "exFAT", "ntfs" => "NTFS", _ => null };

    /// <param name="length">The size of the disk that is meant. Another size: another disk, nothing is done.</param>
    public static Result Run(int disk, long length, string fileSystem, TimeSpan timeout)
    {
        if (FileSystem(fileSystem) != fileSystem) throw new ArgumentException(fileSystem, nameof(fileSystem));
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(disk, length, fileSystem))) }) info.ArgumentList.Add(a);
        using var p = Process.Start(info) ?? throw new IOException("PowerShell did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout))
        {
            p.Kill(entireProcessTree: true);
            return new Result(false, null, "Windows did not finish in time.", true);
        }
        return Parse(output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
    }

    public static Result Parse(string output, string errors)
    {
        bool begun = false;
        foreach (string line in output.Split('\n').Select(l => l.Trim()))
        {
            if (line == "BEGUN") begun = true;
            else if (line.StartsWith("DONE", StringComparison.Ordinal))
                return new Result(true, line.Length == 6 && char.IsAsciiLetterUpper(line[5]) ? line[5] : null, null, true);
            else if (line.StartsWith("FAILED ", StringComparison.Ordinal)) return new Result(false, null, line[7..], begun);
        }
        return new Result(false, null, errors.Trim() is { Length: > 0 } e ? e : "Windows gave no answer.", begun);
    }

    // The letter comes last: Explorer would otherwise offer to format the new, still empty partition.
    // A disk with an Apple partition map, or without any, counts as RAW for Windows; Clear-Disk refuses those.
    private static string Script(int disk, long length, string fileSystem) => $$"""
        $ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
            $d = Get-Disk -Number {{disk}}
            if ($d.IsBoot -or $d.IsSystem) { throw 'Windows runs from this disk.' }
            if ([uint64]$d.Size -ne {{length}}) { throw 'Another disk is connected in its place.' }
            if ($d.IsOffline) { Set-Disk -Number {{disk}} -IsOffline $false }
            if ($d.IsReadOnly) { Set-Disk -Number {{disk}} -IsReadOnly $false }
            'BEGUN'
            if ($d.PartitionStyle -ne 'RAW') { Clear-Disk -Number {{disk}} -RemoveData -RemoveOEM -Confirm:$false }
            if ((Get-Disk -Number {{disk}}).PartitionStyle -eq 'RAW') { Initialize-Disk -Number {{disk}} -PartitionStyle GPT }
            $p = New-Partition -DiskNumber {{disk}} -UseMaximumSize
            Format-Volume -Partition $p -FileSystem {{fileSystem}} -Force -Confirm:$false | Out-Null
            $p | Add-PartitionAccessPath -AssignDriveLetter
            "DONE $((Get-Partition -DiskNumber {{disk}} -PartitionNumber $p.PartitionNumber).DriveLetter)"
        } catch { "FAILED $($_.Exception.Message -replace '\s+', ' ')" }
        """;
}
