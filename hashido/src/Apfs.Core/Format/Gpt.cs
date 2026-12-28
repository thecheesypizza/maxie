using System.Buffers.Binary;
using System.Text;
using Apfs.IO;

namespace Apfs.Format;

/// <summary>One partition of a disk that is about to be erased.</summary>
public sealed record NewPartition(Guid Type, string Name, long Start, long Length);

/// <summary>Writes an empty partition map (GPT with its protective MBR), as macOS and Windows both read it.</summary>
public static class Gpt
{
    public static readonly Guid HfsPlus = new("48465300-0000-11AA-AA11-00306543ECAC");
    public static readonly Guid Apfs = new("7C3457EF-0000-11AA-AA11-00306543ECAC");

    /// <summary>Partitions start and end on whole MiB, which suits every sector size and keeps HFS+ writable (32 KiB steps).</summary>
    public const long Align = 1 << 20;
    private const int EntryCount = 128, EntrySize = 128;

    /// <summary>Bytes that partitions can use on a disk of this size.</summary>
    public static long Usable(long diskLength) => Math.Max(0, diskLength / Align * Align - 2 * Align);

    /// <summary>Places partitions one after the other. The last one takes what is left if its size is 0.</summary>
    public static IReadOnlyList<(long Start, long Length)> Place(long diskLength, IReadOnlyList<long> sizes)
    {
        long at = Align, end = Align + Usable(diskLength);
        var placed = new List<(long, long)>();
        for (int i = 0; i < sizes.Count; i++)
        {
            long size = sizes[i] == 0 && i == sizes.Count - 1 ? end - at : sizes[i] / Align * Align;
            if (size <= 0 || size > end - at) throw new ArgumentException("The partitions do not fit on the disk");
            placed.Add((at, size));
            at += size;
        }
        return placed;
    }

    /// <summary>Removes the old partition map at both ends, so that nothing half-written looks like a volume.</summary>
    public static void Clear(IWritableBlockDevice disk)
    {
        disk.Zero(0, Align);
        long tail = disk.Length / disk.SectorSize * disk.SectorSize - Align;
        disk.Zero(tail, Align);
        disk.Flush();
    }

    public static void Write(IWritableBlockDevice disk, IReadOnlyList<NewPartition> partitions, Guid diskId, Func<Guid> newId)
    {
        int sector = disk.SectorSize;
        ulong last = (ulong)(disk.Length / sector) - 1;
        int tableSectors = EntryCount * EntrySize / sector;
        var table = new byte[tableSectors * sector];
        for (int i = 0; i < partitions.Count; i++)
        {
            var p = partitions[i];
            var e = table.AsSpan(i * EntrySize, EntrySize);
            p.Type.TryWriteBytes(e);
            newId().TryWriteBytes(e[16..]);
            BinaryPrimitives.WriteUInt64LittleEndian(e[32..], (ulong)(p.Start / sector));
            BinaryPrimitives.WriteUInt64LittleEndian(e[40..], (ulong)((p.Start + p.Length) / sector) - 1);
            string name = p.Name.Length > 36 ? p.Name[..36] : p.Name;
            Encoding.Unicode.GetBytes(name, e[56..]);
        }
        uint tableCrc = Crc32(table);

        byte[] Header(ulong self, ulong other, ulong tableAt)
        {
            var h = new byte[sector];
            "EFI PART"u8.CopyTo(h);
            void U32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(o), v);
            void U64(int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(o), v);
            U32(8, 0x00010000); U32(12, 92);
            U64(24, self); U64(32, other);
            U64(40, 2 + (ulong)tableSectors); U64(48, last - 1 - (ulong)tableSectors);
            diskId.TryWriteBytes(h.AsSpan(56));
            U64(72, tableAt); U32(80, EntryCount); U32(84, EntrySize); U32(88, tableCrc);
            U32(16, Crc32(h.AsSpan(0, 92)));
            return h;
        }
        // The copy at the end first, the one that systems look for last
        ulong backupTable = last - (ulong)tableSectors;
        disk.Write((long)backupTable * sector, table);
        disk.Write((long)last * sector, Header(last, 1, backupTable));
        disk.Write(2L * sector, table);
        disk.Write(sector, Header(1, last, 2));
        disk.Flush();

        var mbr = new byte[sector];
        mbr[446 + 2] = 2; // first sector as cylinder/head/sector
        mbr[446 + 4] = 0xEE;
        mbr[446 + 5] = mbr[446 + 6] = mbr[446 + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(446 + 12), (uint)Math.Min(last, uint.MaxValue));
        mbr[510] = 0x55; mbr[511] = 0xAA;
        disk.Write(0, mbr);
        disk.Flush();
    }

    /// <summary>Writes zeros in pieces.</summary>
    public static void Zero(this IWritableBlockDevice d, long offset, long length)
    {
        var zeros = new byte[Math.Min(length, 1 << 20)];
        for (long done = 0; done < length; done += zeros.Length)
            d.Write(offset + done, zeros.AsSpan(0, (int)Math.Min(zeros.Length, length - done)));
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = ~0u;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1)));
        }
        return ~crc;
    }
}
