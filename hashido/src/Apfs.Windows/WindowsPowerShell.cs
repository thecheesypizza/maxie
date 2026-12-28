using System.Diagnostics;
using System.Text;

namespace Apfs.Windows;

/// <summary>Runs a script in the PowerShell that is part of Windows, without a window and without a profile.</summary>
internal static class WindowsPowerShell
{
    /// <returns>What it wrote; null if it did not finish in time and was stopped.</returns>
    public static (string Output, string Errors)? Run(string script, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) info.ArgumentList.Add(a);
        using var p = Process.Start(info) ?? throw new IOException("PowerShell did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout))
        {
            p.Kill(entireProcessTree: true);
            return null;
        }
        return (output.GetAwaiter().GetResult(), errors.GetAwaiter().GetResult());
    }
}
