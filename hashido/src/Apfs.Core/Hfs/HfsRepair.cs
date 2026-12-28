using System.Buffers.Binary;
using Apfs.Diagnostics;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Hfs;

/// <summary>
/// Repairs an HFS+ volume, but only what follows with certainty from parts that are whole: counts, the maps of used blocks and nodes, the copy
/// of the volume header and the mark "inconsistent". If anything else is damaged, nothing is changed at all, because a repair would have to
/// guess which files are right.
/// <list type="number">
/// <item><see cref="Plan"/> only reads: it works out the changes and runs the whole check again on the volume as it would be afterwards.</item>
/// <item><see cref="Apply"/> marks the volume as inconsistent, writes, removes the mark and checks again. After a power failure in between the
/// mark is still there, and the same repair can be run again. If something goes wrong, the old contents are written back.</item>
/// </list>
/// </summary>
public static class HfsRepair
{
    /// <summary>More changed places than this are no small damage, and the old contents are kept in memory.</summary>
    private const int MaxPages = 65536;

    private const uint Unmounted = 1u << 8, Inconsistent = 1u << 11;

    /// <param name="partition">The partition with the volume; must not be written to by anyone else until <see cref="Apply"/> has finished.</param>
    public static HfsRepairPlan Plan(IBlockDevice partition, Action<string>? progress = null, CancellationToken cancel = default)
    {
        var fixes = new HfsFixes(partition, MaxPages);
        CheckReport report;
        try { report = HfsCheck.Run(partition, fixes, progress, cancel); }
        catch (HfsFixes.TooManyException) { return new HfsRepairPlan(HfsCheck.Run(partition, progress, cancel), null, "Too much of the drive's structure is damaged."); }
        if (report.IsClean) return new HfsRepairPlan(report, null, null);
        if (report.Errors.Count + report.SuppressedErrors != fixes.Errors)
            return new HfsRepairPlan(report, null, "Some of the damage can't be repaired without guessing, which could cost files.");
        if (JournalProblem(partition, fixes.VolumeOffset) is { } problem) return new HfsRepairPlan(report, null, problem);

        long attributes = fixes.VolumeOffset + HfsVolumeHeader.Offset + 4;
        Span<byte> now = stackalloc byte[4];
        partition.Read(attributes, now);
        fixes.Put(attributes, Be.U32(now, 0) & ~Inconsistent | Unmounted);
        if (fixes.CopyHeaderTo is { } copy)
        {
            var header = new byte[HfsVolumeHeader.Size];
            fixes.Read(fixes.VolumeOffset + HfsVolumeHeader.Offset, header);
            fixes.Put(copy, header);
        }
        var after = HfsCheck.Run(fixes, progress, cancel);
        return after.IsClean ? new HfsRepairPlan(report, fixes, null) : new HfsRepairPlan(report, null, $"A trial of the repair left an error: {after.Errors[0]}");
    }

    /// <summary>Changes that still wait in the journal would later be written over the repair, so it must be empty.</summary>
    private static string? JournalProblem(IBlockDevice partition, long offset)
    {
        var raw = new byte[HfsVolumeHeader.Size];
        partition.Read(offset + HfsVolumeHeader.Offset, raw);
        var header = HfsVolumeHeader.Parse(raw, partition.Length - offset);
        HfsJournal.Apply(partition, offset, header, trustMounter: false, out string status, out _, out bool cutShort);
        return status is "none" or "clean" && !cutShort ? null
            : "The drive's journal still holds changes, or can't be read. A Mac completes them when the drive is connected to it.";
    }

    /// <exception cref="ApfsException">The repair failed. The message says whether the old state is back.</exception>
    public static void Apply(IWritableBlockDevice partition, HfsRepairPlan plan)
    {
        var fixes = plan.Fixes ?? throw new InvalidOperationException("Nothing to repair");
        var old = new SortedDictionary<long, byte[]>();
        foreach (var (at, page) in fixes.Pages)
        {
            var b = new byte[page.Length];
            partition.Read(at, b);
            if (!b.AsSpan().SequenceEqual(fixes.Original(at))) throw new ApfsException(ApfsErrorCode.IoError, "The drive has changed since it was checked. Nothing was changed.");
            old.Add(at, b);
        }
        long attributes = fixes.VolumeOffset + HfsVolumeHeader.Offset + 4, headerAt = attributes / HfsFixes.PageSize * HfsFixes.PageSize;
        var marked = (byte[])old[headerAt].Clone();
        var field = marked.AsSpan((int)(attributes - headerAt), 4);
        BinaryPrimitives.WriteUInt32BigEndian(field, Be.U32(field, 0) | Inconsistent);
        try
        {
            Write(partition, fixes.Pages, headerAt, marked);
            var left = HfsCheck.Run(partition);
            if (!left.IsClean) throw new ApfsException(ApfsErrorCode.IoError, $"The drive does not hold what was written: {left.Errors[0]}");
        }
        catch (Exception e) when (e is ApfsException or IOException)
        {
            string why = (e as ApfsException)?.Detail ?? e.Message;
            try { Write(partition, old, headerAt, marked); }
            catch (Exception again) when (again is ApfsException or IOException)
            {
                throw new ApfsException(ApfsErrorCode.IoError, $"{why} The old state could not be written back either, so the repair is incomplete.", again);
            }
            throw new ApfsException(ApfsErrorCode.IoError, $"{why} The drive is as it was before.", e);
        }
    }

    private static void Write(IWritableBlockDevice partition, IEnumerable<KeyValuePair<long, byte[]>> pages, long headerAt, byte[] marked)
    {
        partition.Write(headerAt, marked);
        partition.Flush();
        byte[]? header = null;
        foreach (var (at, page) in pages)
            if (at == headerAt) header = page;
            else partition.Write(at, page);
        partition.Flush();
        partition.Write(headerAt, header!);
        partition.Flush();
    }
}

/// <param name="Report">The damage that was found.</param>
/// <param name="Obstacle">Why the damage can't be repaired; null if it can, or if there is none.</param>
public sealed record HfsRepairPlan(CheckReport Report, HfsFixes? Fixes, string? Obstacle)
{
    public bool CanRepair => Fixes is not null;
}

/// <summary>The partition as it would be after the repair: changed pages in memory, everything else from the drive.</summary>
public sealed class HfsFixes : IBlockDevice
{
    internal const int PageSize = 4096;

    internal sealed class TooManyException : Exception;

    private readonly IBlockDevice _inner;
    private readonly int _maxPages;
    private readonly SortedDictionary<long, byte[]> _pages = [];
    private readonly Dictionary<long, byte[]> _original = [];

    internal HfsFixes(IBlockDevice inner, int maxPages)
    {
        _inner = inner;
        _maxPages = maxPages;
    }

    /// <summary>Errors for which a change was worked out.</summary>
    internal int Errors { get; set; }
    internal long VolumeOffset { get; set; }
    internal long? CopyHeaderTo { get; set; }
    internal SortedDictionary<long, byte[]> Pages => _pages;
    internal ReadOnlySpan<byte> Original(long at) => _original[at];

    public long Length => _inner.Length;
    public int SectorSize => _inner.SectorSize;

    internal void Put(long offset, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        Put(offset, b);
    }

    internal void Put(long offset, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            long start = offset / PageSize * PageSize;
            if (!_pages.TryGetValue(start, out var page))
            {
                if (_pages.Count == _maxPages) throw new TooManyException();
                page = new byte[(int)Math.Min(PageSize, Length - start)];
                _inner.Read(start, page);
                _original.Add(start, (byte[])page.Clone());
                _pages.Add(start, page);
            }
            int within = (int)(offset - start), n = Math.Min(data.Length, page.Length - within);
            data[..n].CopyTo(page.AsSpan(within));
            data = data[n..];
            offset += n;
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        _inner.Read(offset, buffer);
        if (buffer.IsEmpty || _pages.Count == 0) return;
        for (long start = offset / PageSize * PageSize; start < offset + buffer.Length; start += PageSize)
        {
            if (!_pages.TryGetValue(start, out var page)) continue;
            long from = Math.Max(start, offset), to = Math.Min(start + page.Length, offset + buffer.Length);
            page.AsSpan((int)(from - start), (int)(to - from)).CopyTo(buffer[(int)(from - offset)..]);
        }
    }

    public void Dispose() { }
}
