using System.Globalization;
using System.Text;

namespace Apfs.Windows;

/// <summary>
/// What Windows knows about a disk: model, connection, health, temperature, hours of use. Only read, nothing on the disk changes.
/// Many USB adapters pass on only a part of it; a value that is missing is left out and never guessed.
/// </summary>
public static class DiskDetails
{
    /// <returns>Lines for a person to read; null if Windows gave no answer.</returns>
    public static string? Read(int disk, TimeSpan timeout) =>
        WindowsPowerShell.Run(Script(disk), timeout) is { } r ? Describe(r.Output) : null;

    /// <summary>The answer of the script ("name=value" lines) as text; null if it has none of the known values.</summary>
    public static string? Describe(string output)
    {
        var values = new Dictionary<string, string>();
        foreach (string line in output.Split('\n'))
            if (line.Split('=', 2) is [var name, var value] && value.Trim() is { Length: > 0 } v) values[name.Trim()] = v;

        var text = new StringBuilder();
        Add("Model", Text("model"));
        Add("Serial number", Text("serial"));
        Add("Firmware", Text("firmware"));
        Add("Type", Text("media") switch { "HDD" => "Hard disk", "SSD" => "SSD", _ => null });
        Add("Connection", Text("bus"));
        Add("Partition map", Text("style") switch { "GPT" => "GPT", "MBR" => "MBR", _ => null });
        Add("Sector size", Number("sector") is > 0 and var s ? $"{s} bytes" : null);
        string? health = Text("health") switch
        {
            "Healthy" => "No problem reported",
            "Warning" => "Warning: copy your files soon",
            "Unhealthy" => "Failing: copy your files now",
            _ => null,
        };
        bool any = text.Length > 0;
        if (!any && health is null) return null;
        text.AppendLine();
        Add("Health", health ?? "Not reported by this disk or its adapter");
        Add("Temperature", Number("temperature") is > 0 and var t ? $"{t} °C" : null);
        Add("Hours in use", Number("hours") is > 0 and var h ? h.ToString("N0", CultureInfo.CurrentCulture) : null);
        Add("Life used (SSD)", Text("media") == "SSD" && Number("wear") is { } w ? $"{w}%" : null);
        Add("Read errors not corrected", Number("readErrors")?.ToString(CultureInfo.CurrentCulture));
        Add("Write errors not corrected", Number("writeErrors")?.ToString(CultureInfo.CurrentCulture));
        return text.ToString().TrimEnd();

        void Add(string label, string? value) { if (value is not null) text.AppendLine($"{label}: {value}"); }
        string? Text(string name) => values.GetValueOrDefault(name);
        long? Number(string name) => long.TryParse(Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : null;
    }

    private static string Script(int disk) => $$"""
        $ErrorActionPreference = 'SilentlyContinue'; $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        function Say($name, $value) { "$name=$("$value" -replace '\s+', ' ')" }
        $d = Get-Disk -Number {{disk}}
        Say model $d.FriendlyName; Say serial $d.SerialNumber; Say firmware $d.FirmwareVersion
        Say bus $d.BusType; Say style $d.PartitionStyle; Say sector $d.LogicalSectorSize
        $p = Get-PhysicalDisk | Where-Object DeviceId -eq '{{disk}}' | Select-Object -First 1
        if ($p) {
            Say media $p.MediaType; Say health $p.HealthStatus
            $c = $p | Get-StorageReliabilityCounter
            Say temperature $c.Temperature; Say hours $c.PowerOnHours; Say wear $c.Wear
            Say readErrors $c.ReadErrorsUncorrected; Say writeErrors $c.WriteErrorsUncorrected
        }
        """;
}
