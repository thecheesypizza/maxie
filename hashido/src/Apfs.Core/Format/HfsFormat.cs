using System.Buffers.Binary;
using System.Text;
using Apfs.IO;

namespace Apfs.Format;

/// <summary>
/// Makes an empty "Mac OS Extended (Journaled)" volume, laid out as Apple's Technical Note TN1150 describes and as
/// a Mac leaves it after ejecting: journal started and empty, marked as unmounted.
/// </summary>
public static class HfsFormat
{
    private const int Block = 4096;
    public const long MinimumLength = 32L << 20;
    /// <summary>Block numbers have 32 bits.</summary>
    public const long MaximumLength = (long)uint.MaxValue / 8 * 8 * Block;

    private const int CatalogNode = 8192, ExtentsNode = 4096, AttributesNode = 8192;

    /// <param name="volume">The partition. Its length must be a multiple of 32 KiB, or HFSBridge will not write to it.</param>
    /// <param name="now">Time in UTC.</param>
    public static void Write(IWritableBlockDevice volume, string name, DateTime now, TimeSpan localOffset, ulong volumeId)
    {
        if (volume.Length % (8 * Block) != 0 || volume.Length is < MinimumLength or > MaximumLength)
            throw new ArgumentException("This size is not possible for an HFS+ volume");
        if (volume.SectorSize is not (512 or Block)) throw new ArgumentException("This sector size is not possible");
        if (volumeId == 0) throw new ArgumentException("The volume id must not be 0");
        string label = VolumeName(name);
        uint total = (uint)(volume.Length / Block);
        uint time = MacTime(now);

        // Sizes of the trees, close to what macOS picks. Each tree's node map fits into its header node.
        long mib = volume.Length >> 20;
        long catalog = Math.Clamp(mib / 128, 1, 256), extents = Math.Clamp(mib / 1024, 1, 32), attributes = Math.Clamp(mib / 128, 1, 256);
        long journalMib = mib < 1024 ? 2 : Math.Clamp(mib / (100 * 1024) * 8, 8, 512);

        uint next = 1;
        (uint Start, uint Count) Take(long bytes)
        {
            uint count = checked((uint)((bytes + Block - 1) / Block));
            var run = (next, count);
            next += count;
            return run;
        }
        var bitmap = Take((total + 7) / 8);
        var info = Take(Block);
        var journal = Take(journalMib << 20);
        var ext = Take(extents << 20);
        var attr = Take(attributes << 20);
        var cat = Take(catalog << 20);
        if (next >= total - 1) throw new ArgumentException("This size is not possible for an HFS+ volume");

        // Everything up to the end of the trees becomes zero first. An old journal left behind could be replayed,
        // and the volume promises that unused tree nodes are empty.
        volume.Zero(0, (long)next * Block);
        volume.Zero((long)(total - 1) * Block, Block);
        volume.Flush();

        WriteBitmap(volume, bitmap.Start, next, total);
        WriteJournal(volume, info.Start, journal);

        volume.Write((long)ext.Start * Block, HeaderNode(ExtentsNode, 10, extents << 20, 0x2, 0, 0));
        volume.Write((long)attr.Start * Block, HeaderNode(AttributesNode, 266, attributes << 20, 0x6, 0, 0));
        var leaf = CatalogLeaf(label, time, info, journal, out ushort records);
        volume.Write((long)cat.Start * Block, HeaderNode(CatalogNode, 516, catalog << 20, 0x6, 1, records));
        volume.Write((long)cat.Start * Block + CatalogNode, leaf);

        var h = new byte[512];
        var b = new BigEndian(h);
        "H+"u8.CopyTo(h);
        b.U16(2, 4);
        b.U32(4, 0x80002100); // journaled, unmounted cleanly, unused nodes are zero
        "HFSJ"u8.CopyTo(h.AsSpan(8));
        b.U32(12, info.Start);
        b.U32(16, MacTime(now + localOffset)); // the only date in local time
        b.U32(20, time); b.U32(28, time);
        b.U32(32, 2); // the journal's two files
        b.U32(40, Block); b.U32(44, total); b.U32(48, total - next - 1);
        b.U32(52, next);
        b.U32(56, 65536); b.U32(60, 65536);
        b.U32(64, 18); // next file id
        b.U32(68, 1);
        b.U64(72, 1); // MacRoman
        b.U64(104, volumeId);
        b.Fork(112, bitmap, (long)bitmap.Count * Block, Block);
        b.Fork(192, ext, extents << 20, extents << 20);
        b.Fork(272, cat, catalog << 20, catalog << 20);
        b.Fork(352, attr, attributes << 20, attributes << 20);
        volume.Flush();

        // The copy, then the header that makes this a volume
        var end = new byte[Block];
        h.CopyTo(end, Block - 1024);
        volume.Write(volume.Length - Block, end);
        volume.Flush();
        var first = new byte[Block];
        h.CopyTo(first, 1024);
        volume.Write(0, first);
        volume.Flush();
    }

    /// <summary>A name as HFS+ stores it: decomposed, at most 255 units. A slash is stored as the Mac does, as a colon.</summary>
    public static string VolumeName(string name)
    {
        string s = name.Trim().Normalize(NormalizationForm.FormD).Replace(':', '-').Replace('/', ':');
        if (s.Length is 0 or > 255 || s.Any(char.IsControl)) throw new ArgumentException("This name is not possible");
        return s;
    }

    private static uint MacTime(DateTime t) => (uint)Math.Clamp((long)(t - new DateTime(1904, 1, 1)).TotalSeconds, 0, uint.MaxValue);

    private static void WriteBitmap(IWritableBlockDevice volume, uint at, uint used, uint total)
    {
        // Only the beginning and the last byte are not zero
        var map = new byte[(used / 8 / Block + 1) * Block];
        map.AsSpan(0, (int)(used / 8)).Fill(0xFF);
        if (used % 8 != 0) map[used / 8] = (byte)(0xFF00 >> (int)(used % 8));
        volume.Write((long)at * Block, map);
        uint last = (total - 1) / 8;
        var tail = new byte[Block];
        long tailAt = (long)at * Block + last / Block * Block;
        volume.Read(tailAt, tail);
        tail[last % Block] |= (byte)(0x80 >> (int)((total - 1) % 8));
        volume.Write(tailAt, tail);
    }

    private static void WriteJournal(IWritableBlockDevice volume, uint infoAt, (uint Start, uint Count) journal)
    {
        long size = (long)journal.Count * Block;
        var info = new byte[Block];
        var b = new BigEndian(info);
        b.U32(0, 1); // in this volume, already started
        b.U64(36, (ulong)journal.Start * Block);
        b.U64(44, (ulong)size);
        volume.Write((long)infoAt * Block, info);

        uint sector = (uint)volume.SectorSize;
        // The journal itself has the byte order of the Mac that uses it
        var head = new byte[Block];
        void U32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(o), v);
        void U64(int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(o), v);
        U32(0, 0x4A4E4C78); U32(4, 0x12345678);
        U64(8, sector); U64(16, sector); // begin and end: empty
        U64(24, (ulong)size);
        U32(32, (uint)(Math.Clamp(size / 32, 128 << 10, 3 << 20) / 32 / sector * sector)); // block list of one transaction, in whole sectors
        U32(40, sector); // the journal counts in sectors of the drive
        uint sum = 0;
        for (int i = 0; i < 44; i++) sum = (sum << 8) ^ (sum + head[i]);
        U32(36, ~sum);
        volume.Write((long)journal.Start * Block, head);
    }

    private static byte[] HeaderNode(int size, ushort maxKey, long bytes, uint attributes, ushort depth, uint records)
    {
        var node = new byte[size];
        var b = new BigEndian(node);
        uint total = (uint)(bytes / size), used = 1u + depth;
        node[8] = 1; b.U16(10, 3);
        b.U16(14, depth);
        b.U32(16, depth); // root, first and last leaf are the same node, number 1
        b.U32(20, records);
        b.U32(24, depth); b.U32(28, depth);
        b.U16(32, (ushort)size); b.U16(34, maxKey);
        b.U32(36, total); b.U32(40, total - used);
        b.U32(46, (uint)bytes);
        b.U32(52, attributes);
        node[248] = depth == 0 ? (byte)0x80 : (byte)0xC0; // map of used nodes
        if (total > (size - 256) * 8) throw new ArgumentException("Tree too large for one map");
        b.U16(size - 2, 14); b.U16(size - 4, 120); b.U16(size - 6, 248); b.U16(size - 8, (ushort)(size - 8));
        return node;
    }

    private static byte[] CatalogLeaf(string label, uint time, (uint Start, uint Count) info, (uint Start, uint Count) journal, out ushort count)
    {
        var records = new List<byte[]>();
        void Add(uint parent, string name, byte[] data)
        {
            var r = new byte[8 + name.Length * 2 + data.Length];
            var b = new BigEndian(r);
            b.U16(0, (ushort)(6 + name.Length * 2));
            b.U32(2, parent);
            b.U16(6, (ushort)name.Length);
            b.Text(8, name);
            data.CopyTo(r, 8 + name.Length * 2);
            records.Add(r);
        }
        byte[] Thread(ushort type, uint parent, string name)
        {
            var r = new byte[10 + name.Length * 2];
            var b = new BigEndian(r);
            b.U16(0, type); b.U32(4, parent); b.U16(8, (ushort)name.Length); b.Text(10, name);
            return r;
        }
        byte[] Common(int size, ushort type, uint id, ushort mode)
        {
            var r = new byte[size];
            var b = new BigEndian(r);
            b.U16(0, type); b.U32(8, id);
            for (int o = 12; o < 28; o += 4) b.U32(o, time);
            b.U16(42, mode);
            return r;
        }
        byte[] Hidden(uint id, (uint Start, uint Count) run)
        {
            var r = Common(248, 2, id, 0x8000);
            var b = new BigEndian(r);
            b.U16(2, 2); // has a thread record
            b.U32(44, 1); // one link
            "jrnlhfs+"u8.CopyTo(r.AsSpan(48));
            b.U16(56, 0x5000); // invisible, name locked
            b.Fork(88, run, (long)run.Count * Block, 0);
            return r;
        }
        var root = Common(88, 1, 2, 0x41FF); // a folder that everyone may use, as on every external disk
        var rootBytes = new BigEndian(root);
        rootBytes.U32(4, 2);
        rootBytes.U32(32, 99); rootBytes.U32(36, 99); // "unknown" owner: the Mac takes whoever connects the disk
        Add(1, label, root);
        Add(2, "", Thread(3, 1, label));
        Add(2, ".journal", Hidden(17, journal));
        Add(2, ".journal_info_block", Hidden(16, info));
        Add(16, "", Thread(4, 2, ".journal_info_block"));
        Add(17, "", Thread(4, 2, ".journal"));

        var node = new byte[CatalogNode];
        var n = new BigEndian(node);
        node[8] = 0xFF; node[9] = 1;
        count = (ushort)records.Count;
        n.U16(10, count);
        int at = 14, slot = CatalogNode;
        foreach (var r in records)
        {
            r.CopyTo(node, at);
            n.U16(slot -= 2, (ushort)at);
            at += r.Length;
        }
        n.U16(slot - 2, (ushort)at);
        return node;
    }

    private readonly struct BigEndian(byte[] b)
    {
        public void U16(int o, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), v);
        public void U32(int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);
        public void U64(int o, ulong v) => BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(o), v);
        public void Text(int o, string s) => Encoding.BigEndianUnicode.GetBytes(s, b.AsSpan(o));
        public void Fork(int o, (uint Start, uint Count) run, long size, long clump)
        {
            U64(o, (ulong)size); U32(o + 8, (uint)clump); U32(o + 12, run.Count);
            U32(o + 16, run.Start); U32(o + 20, run.Count);
        }
    }
}
