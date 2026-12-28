// Runs maxie's HFS+ check on the image of a partition: CheckHfs <partition image> [repair]. Exit code 0: no errors (or repaired),
// 1: errors found, 2: errors found that can't be repaired; the image was not changed. With "repair <n>" the drive is lost after n writes: 3.
using Apfs.Hfs;
using Apfs.IO;

using var image = new FileImageWriter(args[0], WriteGrant.ForRepair());
bool repair = args.Length > 1 && args[1] == "repair";
var plan = repair ? HfsRepair.Plan(image) : null;
var report = plan?.Report ?? HfsCheck.Run(image);
foreach (string s in report.Info) Console.WriteLine(s);
foreach (string s in report.Warnings) Console.WriteLine($"warning: {s}");
foreach (string s in report.Errors) Console.WriteLine($"error: {s}");
Console.WriteLine(report.IsClean ? "No errors" : $"{report.Errors.Count + report.SuppressedErrors} errors");
if (plan is { CanRepair: true })
{
    try { HfsRepair.Apply(args.Length > 2 ? new Lost(image, int.Parse(args[2])) : image, plan); }
    catch (Apfs.ApfsException e) when (args.Length > 2)
    {
        Console.WriteLine($"Interrupted: {e.Detail ?? e.Message}");
        return 3;
    }
    Console.WriteLine("Repaired");
    return 0;
}
if (plan?.Obstacle is { } why)
{
    Console.WriteLine($"Not repaired: {why}");
    return 2;
}
return report.IsClean ? 0 : 1;

/// <summary>A drive that is unplugged after some writes.</summary>
internal sealed class Lost(IWritableBlockDevice inner, int writes) : IWritableBlockDevice
{
    private int _left = writes;
    public long Length => inner.Length;
    public int SectorSize => inner.SectorSize;
    public void Read(long offset, Span<byte> buffer) => inner.Read(offset, buffer);
    public void Write(long offset, ReadOnlySpan<byte> data)
    {
        if (_left-- <= 0) throw new Apfs.ApfsException(Apfs.ApfsErrorCode.IoError, "unplugged");
        inner.Write(offset, data);
    }
    public void Flush() { if (_left < 0) throw new Apfs.ApfsException(Apfs.ApfsErrorCode.IoError, "unplugged"); }
    public void Dispose() { }
}
