// Runs maxie's HFS+ check on the image of a partition: CheckHfs <partition image>. Exit code 0: no errors, 1: errors found.
using Apfs.Hfs;

using var image = new Image(args[0]);
var report = HfsCheck.Run(image);
foreach (string s in report.Info) Console.WriteLine(s);
foreach (string s in report.Warnings) Console.WriteLine($"warning: {s}");
foreach (string s in report.Errors) Console.WriteLine($"error: {s}");
Console.WriteLine(report.IsClean ? "No errors" : $"{report.Errors.Count + report.SuppressedErrors} errors");
return report.IsClean ? 0 : 1;

internal sealed class Image(string path) : Apfs.IO.IBlockDevice
{
    private readonly FileStream _file = File.OpenRead(path);
    public long Length => _file.Length;
    public int SectorSize => 512;
    public void Read(long offset, Span<byte> buffer) { _file.Position = offset; _file.ReadExactly(buffer); }
    public void Dispose() => _file.Dispose();
}
