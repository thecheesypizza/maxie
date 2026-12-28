using System.Numerics;
using Apfs.Diagnostics;
using Apfs.IO;
using Apfs.Util;

namespace Apfs.Hfs;

/// <summary>
/// Checks the structure of an HFS+ volume (Apple TN1150) without changing it. Changes still waiting in the journal are applied in memory first.
/// <list type="bullet">
/// <item>volume header and its copy at the end;</item>
/// <item>the three trees: levels, links, order of the keys, index keys, record and node counts, map of used nodes;</item>
/// <item>catalog: every item has its thread record and its folder, number of items in each folder and on the volume;</item>
/// <item>every block has at most one owner, and the map of used blocks says the same.</item>
/// </list>
/// Not checked: the contents of files, and the order of names that have letters outside ASCII (it needs Apple's own table).
/// </summary>
public static class HfsCheck
{
    /// <param name="partition">The partition with the volume; must not be written to while the check runs.</param>
    /// <param name="progress">Told what is being checked now.</param>
    public static CheckReport Run(IBlockDevice partition, Action<string>? progress = null, CancellationToken cancel = default) =>
        Run(partition, null, progress, cancel);

    /// <param name="fixes">Collects the changes that would correct the errors (see <see cref="HfsRepair"/>); nothing is written here.</param>
    internal static CheckReport Run(IBlockDevice partition, HfsFixes? fixes, Action<string>? progress, CancellationToken cancel)
    {
        var report = new CheckReport();
        try { new Checker(partition, report, fixes, progress ?? (_ => { }), cancel).Run(); }
        catch (ApfsException e) { report.Error($"The check could not be finished: {e.Detail ?? e.Message}"); }
        return report;
    }

    private const uint RootParent = 1, Root = 2, ExtentsId = 3, CatalogId = 4, BadBlocksId = 5, AllocationId = 6, StartupId = 7, AttributesId = 8, FirstUserId = 16;
    private const uint HasFolderCount = 0x10;
    private const byte Data = 0, Resource = 0xFF;

    private readonly record struct Item(uint Parent, int NameHash, bool Folder, uint Valence, ulong Record = 0, ushort Flags = 0, uint Folders = 0);

    private sealed class Checker(IBlockDevice partition, CheckReport r, HfsFixes? fixes, Action<string> progress, CancellationToken cancel)
    {
        private long _offset; // of the volume in the partition
        private HfsFork? _catalogFile;
        private ulong _recordAt; // place of the value of the record being read, in its tree file

        /// <summary>An error whose right value follows from parts of the volume that are whole.</summary>
        private void Mend(string error, Action<HfsFixes> fix)
        {
            r.Error(error);
            if (fixes is null) return;
            fixes.Errors++;
            fix(fixes);
        }

        private void MendHeader(string error, int at, uint value) => Mend(error, f => f.Put(_offset + HfsVolumeHeader.Offset + at, value));

        private void Put(HfsFixes f, HfsFork file, ulong at, ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                var (place, length) = file.Locate(at);
                int n = (int)Math.Min(length, data.Length);
                f.Put(_offset + place, data[..n]);
                at += (ulong)n;
                data = data[n..];
            }
        }

        private void Put(HfsFixes f, HfsFork file, ulong at, uint value)
        {
            Span<byte> b = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, value);
            Put(f, file, at, b);
        }

        private IBlockDevice _volume = null!;
        private HfsVolumeHeader _h = null!;
        private byte[] _used = [];
        private readonly Dictionary<(uint Id, byte Fork), List<(uint Start, HfsExtent[] Extents)>> _overflow = [];
        private readonly Dictionary<uint, Item> _items = [];
        private readonly Dictionary<uint, Item> _threads = [];
        private readonly Dictionary<uint, uint> _children = [], _foldersIn = [];
        private uint _files, _folders, _linkStore;
        private bool _catalogWhole;

        public void Run()
        {
            progress("Volume header");
            var raw = Header();
            if (_h.TotalBlocks > int.MaxValue) throw new ApfsException(ApfsErrorCode.Unsupported, "The volume has too many blocks for this check.");
            _used = new byte[(_h.TotalBlocks + 7) / 8];
            // The first 1.5 KB and the last 1 KB hold the header and its copy
            uint first = _h.BlockSize == 512 ? 3u : _h.BlockSize == 1024 ? 2u : 1u, last = _h.BlockSize == 512 ? 2u : 1u;
            Claim(new HfsExtent(0, first), "the volume header");
            if (_h.TotalBlocks > last) Claim(new HfsExtent(_h.TotalBlocks - last, last), "the copy of the volume header");

            progress("Extents tree");
            // This tree describes the others and has no overflow of its own
            var extents = Fork(ExtentsId, Data, _h.ExtentsFile, "the extents file");
            if (extents is not null) Tree(extents, "extents", 10, ExtentsRecord);

            var allocation = Fork(AllocationId, Data, HfsForkData.Parse(raw, 112), "the allocation file");
            Fork(StartupId, Data, HfsForkData.Parse(raw, 432), "the startup file");
            var catalog = Fork(CatalogId, Data, _h.CatalogFile, "the catalog file");
            var attributes = Fork(AttributesId, Data, _h.AttributesFile, "the attributes file");

            progress("Files and folders");
            if (catalog is not null)
            {
                _catalogFile = catalog;
                Tree(catalog, "catalog", 6, CatalogRecord);
                _catalogWhole = !r.OwnershipIncomplete;
                Catalog(raw);
            }
            progress("Extended attributes");
            if (attributes is { Length: > 0 })
            {
                Tree(attributes, "attributes", 12, AttributeRecord);
                AttributeDone();
            }
            foreach (var ((id, fork), list) in _overflow)
                if (id == BadBlocksId)
                    foreach (var (_, e) in list) foreach (var x in e) Claim(x, "the bad block file");
                else r.Error($"Extent records without a file (item {id}, fork {fork}).");

            progress("Free space");
            if (allocation is not null) Allocation(allocation);
            r.Info.Add($"{_files} files, {_folders} folders, {_h.TotalBlocks} blocks of {_h.BlockSize} bytes");
        }

        // ---- Header ----

        private byte[] Header()
        {
            var raw = new byte[HfsVolumeHeader.Size];
            if (partition.Length < HfsVolumeHeader.Offset + raw.Length) throw ApfsException.Corrupt("The volume is too small.");
            partition.Read(HfsVolumeHeader.Offset, raw);
            long offset = 0, length = partition.Length;
            if (HfsVolumeHeader.IsWrapper(raw))
            {
                (offset, length) = HfsVolumeHeader.EmbeddedVolume(raw);
                if (length < HfsVolumeHeader.Offset + raw.Length || offset > partition.Length - length) throw ApfsException.Corrupt("The HFS wrapper is damaged.");
                partition.Read(offset + HfsVolumeHeader.Offset, raw);
            }
            _offset = offset;
            if (fixes is not null) fixes.VolumeOffset = offset;
            _h = HfsVolumeHeader.Parse(raw, length);
            var source = HfsJournal.Apply(partition, offset, _h, out string journal, out string? warning);
            if (warning is not null) r.Warnings.Add($"Journal: {warning}");
            if (journal == "applied") r.Warnings.Add("The drive was not ejected cleanly. Its last changes are still in the journal; they were taken into account.");
            _volume = offset == 0 && length == source.Length ? source : new OffsetDevice(source, offset, length, ownsInner: false);
            _volume.Read(HfsVolumeHeader.Offset, raw);
            _h = HfsVolumeHeader.Parse(raw, length);
            if ((_h.Attributes & 1u << 11) != 0) Mend("The volume is marked as inconsistent.", _ => { }); // the repair removes the mark at its end

            if ((long)_h.TotalBlocks * _h.BlockSize > length) r.Error("The volume is larger than its partition.");
            else
            {
                var copy = new byte[raw.Length];
                _volume.Read(length - 1024, copy);
                // Only what never changes in use: macOS renews the copy rarely
                if (!HfsVolumeHeader.IsSignature(copy)) Mend("The copy of the volume header at the end of the volume is missing.", f => f.CopyHeaderTo = offset + length - 1024);
                else if (Be.U32(copy, 40) != _h.BlockSize || Be.U32(copy, 44) != _h.TotalBlocks) Mend("The copy of the volume header does not match.", f => f.CopyHeaderTo = offset + length - 1024);
            }
            return raw;
        }

        // ---- Blocks ----

        private void Claim(HfsExtent e, string owner)
        {
            if ((ulong)e.StartBlock + e.BlockCount > _h.TotalBlocks)
            {
                r.Error($"Blocks outside the volume: {owner}, {e.StartBlock}+{e.BlockCount}.");
                return;
            }
            uint twice = 0;
            for (uint b = e.StartBlock, end = b + e.BlockCount; b < end;)
            {
                if ((b & 7) == 0 && end - b >= 8 && _used[b >> 3] == 0) { _used[b >> 3] = 0xFF; b += 8; continue; }
                byte bit = (byte)(0x80 >> (int)(b & 7));
                if ((_used[b >> 3] & bit) != 0) twice++;
                _used[b >> 3] |= bit;
                b++;
            }
            if (twice > 0) r.Error($"{twice} blocks have two owners, one is {owner}.");
        }

        /// <summary>Claims all extents of a fork; null if they do not hold together.</summary>
        private HfsFork? Fork(uint id, byte fork, HfsForkData d, string owner)
        {
            var list = new List<HfsExtent>(d.Extents);
            ulong covered = 0;
            foreach (var e in d.Extents) covered += e.BlockCount;
            if (_overflow.Remove((id, fork), out var more))
                foreach (var (start, extents) in more)
                {
                    if (start != covered) r.Error($"Extent records do not follow each other: {owner}.");
                    foreach (var e in extents) { list.Add(e); covered += e.BlockCount; }
                }
            foreach (var e in list) Claim(e, owner);
            bool good = true;
            if (covered != d.TotalBlocks)
            {
                r.Error($"Wrong number of blocks: {owner} says {d.TotalBlocks}, its extents have {covered}.");
                good = false;
            }
            if (d.LogicalSize > (ulong)d.TotalBlocks * _h.BlockSize)
            {
                r.Error($"Longer than its blocks: {owner}.");
                good = false;
            }
            if (list.Exists(e => (ulong)e.StartBlock + e.BlockCount > _h.TotalBlocks)) good = false;
            if (!good)
            {
                if (id < FirstUserId) r.OwnershipIncomplete = true;
                return null;
            }
            return new HfsFork(_volume, _h, list.ToArray(), d.LogicalSize);
        }

        private void Allocation(HfsFork file)
        {
            if (file.Length < (ulong)_used.Length) { r.Error("The map of used blocks is too short."); return; }
            var buffer = new byte[1 << 20];
            long leaked = 0, unmarked = 0, free = 0, reallyFree = _h.TotalBlocks;
            foreach (byte b in _used) reallyFree -= BitOperations.PopCount(b);
            bool map = fixes is not null && !r.OwnershipIncomplete; // correct the map where it is wrong
            for (int at = 0; at < _used.Length; at += buffer.Length)
            {
                cancel.ThrowIfCancellationRequested();
                var part = buffer.AsSpan(0, Math.Min(buffer.Length, _used.Length - at));
                file.ReadExactly((ulong)at, part);
                byte spare = part[^1]; // its last bits can lie beyond the volume
                if (at + part.Length == _used.Length && (_h.TotalBlocks & 7) is > 0 and var rest) part[^1] &= (byte)(0xFF00 >> (int)rest);
                for (int i = 0; i < part.Length; i++)
                {
                    byte disk = part[i], real = _used[at + i];
                    free += 8 - BitOperations.PopCount(disk);
                    if (disk == real) continue;
                    if (map)
                    {
                        bool end = at + i == _used.Length - 1 && (_h.TotalBlocks & 7) != 0;
                        byte beyond = end ? (byte)(spare & 0xFF >> (int)(_h.TotalBlocks & 7)) : (byte)0;
                        Put(fixes!, file, (ulong)(at + i), [(byte)(real | beyond)]);
                    }
                    leaked += BitOperations.PopCount((uint)(disk & ~real));
                    unmarked += BitOperations.PopCount((uint)(real & ~disk));
                }
            }
            if ((_h.TotalBlocks & 7) is > 0 and var over) free -= 8 - over;
            const string InUse = " blocks are in use but marked as free. New files could overwrite them.";
            if (r.OwnershipIncomplete) // what the damaged part owns is not known
            {
                if (unmarked > 0) r.Error(unmarked + InUse);
                return;
            }
            if (unmarked > 0) Mend(unmarked + InUse, FreeBlocks);
            if (leaked > 0) Mend($"{leaked} blocks are marked as used but belong to nothing.", FreeBlocks);
            if (free != _h.FreeBlocks) Mend($"Wrong number of free blocks: the header says {_h.FreeBlocks}, the map {free}.", FreeBlocks);

            void FreeBlocks(HfsFixes f) => f.Put(_offset + HfsVolumeHeader.Offset + 48, (uint)reallyFree);
        }

        // ---- Trees ----

        private delegate void OnRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

        private void Tree(HfsFork file, string name, int minKey, OnRecord record)
        {
            void Bad(string what) => r.Error($"Tree \"{name}\": {what}.");
            void Wrong(string what, Action<HfsFixes> fix) => Mend($"Tree \"{name}\": {what}.", fix);
            void Field(HfsFixes f, int at, uint value) => Put(f, file, (ulong)(HfsBTree.DescriptorSize + at), value);
            bool before = r.OwnershipIncomplete;
            r.OwnershipIncomplete = true; // until every node was seen
            if (file.Length < 512) { Bad("no header"); return; }
            var head = new byte[HfsBTree.DescriptorSize + 106];
            file.ReadExactly(0, head);
            var h = head.AsSpan(HfsBTree.DescriptorSize);
            int depth = Be.U16(h, 0), size = Be.U16(h, 18), maxKey = Be.U16(h, 20);
            uint root = Be.U32(h, 2), leafRecords = Be.U32(h, 6), firstLeaf = Be.U32(h, 10), lastLeaf = Be.U32(h, 14), total = Be.U32(h, 22), freeNodes = Be.U32(h, 26);
            byte compareType = h[37];
            uint attributes = Be.U32(h, 38);
            if ((sbyte)head[8] != HfsBTree.KindHeader || size is < 512 or > 32768 || !BitOperations.IsPow2(size) || depth > HfsBTree.MaxDepth || (attributes & HfsBTree.AttrBigKeys) == 0)
            {
                Bad("the header is damaged");
                return;
            }
            if (total != file.Length / (uint)size) { Bad($"the header says {total} nodes, the file has {file.Length / (uint)size}"); return; }
            if (total > int.MaxValue) { Bad("too many nodes"); return; }
            int indexKey = (attributes & HfsBTree.AttrVariableIndexKeys) != 0 ? 0 : maxKey;
            var seen = new System.Collections.BitArray((int)total);
            seen[0] = true;

            // Map of used nodes: third record of the header node, then a chain of map nodes
            var map = new List<byte>();
            var pieces = new List<(ulong At, int Length)>(); // where the map is in the file
            var node = new byte[size];
            file.ReadExactly(0, node);
            int mapStart = Be.U16(node, size - 6), mapEnd = Be.U16(node, size - 8);
            if (mapStart < HfsBTree.DescriptorSize || mapEnd > size - 8 || mapEnd <= mapStart) { Bad("the map of used nodes is damaged"); return; }
            map.AddRange(node.AsSpan(mapStart, mapEnd - mapStart));
            pieces.Add(((ulong)mapStart, mapEnd - mapStart));
            for (uint next = Be.U32(node, 0); next != 0; next = Be.U32(node, 0))
            {
                if (next >= total || seen[(int)next]) { Bad("the map of used nodes is damaged"); return; }
                seen[(int)next] = true;
                file.ReadExactly((ulong)next * (uint)size, node);
                int from = Be.U16(node, size - 2), to = Be.U16(node, size - 4);
                if ((sbyte)node[8] != 2 || from < HfsBTree.DescriptorSize || to > size - 4 || to <= from) { Bad("the map of used nodes is damaged"); return; }
                map.AddRange(node.AsSpan(from, to - from));
                pieces.Add(((ulong)next * (uint)size + (ulong)from, to - from));
            }

            long records = 0;
            // Per level: the node visited last and the link it gave to the next one
            var previous = new uint[depth + 1];
            var link = new uint[depth + 1];
            uint leafFirst = 0;
            byte[]? lastKey = null;
            bool whole = true;

            bool Walk(uint number, int height, ReadOnlyMemory<byte> parentKey)
            {
                cancel.ThrowIfCancellationRequested();
                if (number == 0 || number >= total) { Bad($"node {number} does not exist"); return false; }
                if (seen[(int)number]) { Bad($"node {number} is used twice"); return false; }
                seen[(int)number] = true;
                var data = new byte[size];
                file.ReadExactly((ulong)number * (uint)size, data);
                if (HfsBTree.Parse(data, out string problem) is not { } n) { Bad($"node {number} is damaged ({problem})"); return false; }
                if (n.Height != height || n.Kind != (height == 1 ? HfsBTree.KindLeaf : HfsBTree.KindIndex)) { Bad($"node {number} is on the wrong level"); return false; }
                if (n.Previous != previous[height] || previous[height] != 0 && link[height] != number) Bad($"node {number} is linked wrongly");
                previous[height] = number;
                link[height] = n.Next;
                if (height == 1 && leafFirst == 0) leafFirst = number;

                bool ok = true;
                ReadOnlyMemory<byte> last = default;
                for (int i = 0; i < n.Count; i++)
                {
                    if (HfsBTree.Record(n, i, indexKey, out problem) is not { } rec || rec.Key.Length < minKey || rec.Key.Length > maxKey || height > 1 && rec.Value.Length < 4)
                    {
                        Bad($"record {i} of node {number} is damaged");
                        ok = false;
                        continue;
                    }
                    if (i == 0 && !parentKey.IsEmpty && !rec.Key.Span.SequenceEqual(parentKey.Span)) Bad($"node {number} does not begin with the key its parent gives");
                    if (height > 1)
                    {
                        if (!last.IsEmpty && Compare(name, last.Span, rec.Key.Span, compareType) >= 0) Bad($"keys of node {number} are out of order");
                        last = rec.Key;
                        ok &= Walk(Be.U32(rec.Value.Span, 0), height - 1, rec.Key);
                        continue;
                    }
                    if (lastKey is not null && Compare(name, lastKey, rec.Key.Span, compareType) >= 0) Bad($"keys of node {number} are out of order");
                    lastKey = rec.Key.ToArray();
                    records++;
                    _recordAt = (ulong)number * (uint)size + (ulong)(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(rec.Value, out var place) ? place.Offset : 0);
                    record(rec.Key.Span, rec.Value.Span);
                }
                return ok;
            }

            if (depth == 0)
            {
                if (root != 0 || leafRecords != 0) Bad("the header is damaged");
            }
            else whole = Walk(root, depth, default);
            if (!whole) return; // counts would only repeat the damage

            r.OwnershipIncomplete = before;
            for (int level = 1; level <= depth; level++)
                if (link[level] != 0) Bad($"the last node of level {level} has a successor");
            if (records != leafRecords) Wrong($"the header says {leafRecords} records, there are {records}", f => Field(f, 6, (uint)records));
            if (depth > 0 && (firstLeaf != leafFirst || lastLeaf != previous[1])) Wrong("the header names the wrong first or last leaf", f =>
            {
                Field(f, 10, leafFirst);
                Field(f, 14, previous[1]);
            });
            if ((long)map.Count * 8 < total) { Bad("the map of used nodes is too short"); return; }
            uint inUse = 0, wrong = 0, reached = 0;
            bool lost = false;
            for (int i = 0; i < total; i++)
            {
                bool marked = (map[i >> 3] & 0x80 >> (i & 7)) != 0;
                if (marked) inUse++;
                if (seen[i]) reached++;
                if (marked == seen[i]) continue;
                wrong++;
                // A node nothing leads to can hold records of lost files: only an empty one may be given up
                if (marked && !lost)
                {
                    file.ReadExactly((ulong)i * (uint)size, node);
                    lost = node.AsSpan().ContainsAnyExcept((byte)0);
                }
            }
            string count = $"the header says {freeNodes} free nodes, there are {total - inUse}";
            if (lost)
            {
                Bad($"the map of used nodes is wrong for {wrong} nodes, and some of them may hold lost files");
                if (total - inUse != freeNodes) Bad(count);
                return;
            }
            if (wrong > 0) Wrong($"the map of used nodes is wrong for {wrong} nodes", f =>
            {
                int i = 0;
                foreach (var (at, length) in pieces)
                    for (int n = 0; n < length && i < total; n++, i += 8)
                    {
                        byte old = map[i >> 3], right = old;
                        for (int bit = 0; bit < 8 && i + bit < total; bit++)
                            right = (byte)(seen[i + bit] ? right | 0x80 >> bit : right & ~(0x80 >> bit));
                        if (right != old) Put(f, file, at + (ulong)n, [right]);
                    }
                Field(f, 26, total - reached);
            });
            if (total - inUse != freeNodes) Wrong(count, f => Field(f, 26, total - reached));
        }

        /// <summary>Order of two keys as far as it can be told: -1 for names whose order needs Apple's table.</summary>
        private int Compare(string tree, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, byte compareType)
        {
            int c;
            switch (tree)
            {
                case "extents":
                    c = Be.U32(a, 2).CompareTo(Be.U32(b, 2));
                    if (c == 0) c = a[0].CompareTo(b[0]);
                    return c != 0 ? c : Be.U32(a, 6).CompareTo(Be.U32(b, 6));
                case "attributes":
                    c = Be.U32(a, 2).CompareTo(Be.U32(b, 2));
                    if (c == 0) c = Units(a, b, 10, 12, static u => u);
                    return c != 0 ? c : Be.U32(a, 6).CompareTo(Be.U32(b, 6));
                default:
                    c = Be.U32(a, 0).CompareTo(Be.U32(b, 0));
                    if (c != 0) return c;
                    if (_h.IsHfsx && compareType == 0xBC) return Units(a, b, 4, 6, static u => u);
                    return Plain(a) && Plain(b) ? Units(a, b, 4, 6, static u => u is >= 'A' and <= 'Z' ? (ushort)(u + 32) : u) : -1;
            }
        }

        private static int Count(ReadOnlySpan<byte> key, int lengthAt, int at) => Math.Min(Be.U16(key, lengthAt), (key.Length - at) / 2);

        private static bool Plain(ReadOnlySpan<byte> key)
        {
            for (int i = 0, n = Count(key, 4, 6); i < n; i++)
                if (Be.U16(key, 6 + 2 * i) is < 0x20 or > 0x7E) return false;
            return true;
        }

        private static int Units(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int lengthAt, int at, Func<ushort, ushort> fold)
        {
            int na = Count(a, lengthAt, at), nb = Count(b, lengthAt, at);
            for (int i = 0; i < Math.Min(na, nb); i++)
                if (fold(Be.U16(a, at + 2 * i)).CompareTo(fold(Be.U16(b, at + 2 * i))) is var c and not 0) return c;
            return na.CompareTo(nb);
        }

        // ---- Records ----

        private void ExtentsRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            if (value.Length < 64) { r.Error("An extent record is too short."); return; }
            var id = (Be.U32(key, 2), key[0]);
            if (!_overflow.TryGetValue(id, out var list)) _overflow.Add(id, list = []);
            list.Add((Be.U32(key, 6), HfsExtent.ParseRecord(value, 0)));
        }

        private static int NameHash(ReadOnlySpan<byte> s, int at)
        {
            var hash = new HashCode();
            hash.AddBytes(s.Slice(at, Math.Min(s.Length - at, 2 + 2 * Be.U16(s, at))));
            return hash.ToHashCode();
        }

        private void CatalogRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            uint parent = Be.U32(key, 0);
            ushort type = value.Length >= 2 ? Be.U16(value, 0) : (ushort)0;
            int need = type switch { 1 => 88, 2 => 248, 3 or 4 => 10, _ => int.MaxValue };
            if (value.Length < need) { r.Error($"A catalog record in folder {parent} is damaged."); return; }
            if (type is 3 or 4)
            {
                if (Be.U16(key, 4) != 0) r.Error($"The thread record of item {parent} has a name in its key.");
                _threads[parent] = new Item(Be.U32(value, 4), NameHash(value, 8), type == 3, 0);
                return;
            }
            uint id = Be.U32(value, 8);
            bool folder = type == 1;
            if (!_items.TryAdd(id, new Item(parent, NameHash(key, 4), folder, folder ? Be.U32(value, 4) : 0, _recordAt, Be.U16(value, 2), folder ? Be.U32(value, 84) : 0))) r.Error($"Two items have the number {id}.");
            _children[parent] = _children.GetValueOrDefault(parent) + 1;
            // The hidden folder with the content of linked files comes before what is in it. That is no link, and neither is a Finder alias of a folder.
            if (folder && parent == Root && key.Length >= 14 && !key.Slice(6, 8).ContainsAnyExcept((byte)0)) _linkStore = id;
            if (folder || (Be.U16(value, 2) & 0x20) != 0 && value.Slice(48, 8).SequenceEqual("fdrpMACS"u8) && parent != _linkStore)
                _foldersIn[parent] = _foldersIn.GetValueOrDefault(parent) + 1;
            if (folder) { if (id != Root) _folders++; return; }
            _files++;
            Fork(id, Data, HfsCatalog.DataFork(value), $"file {id}");
            Fork(id, Resource, HfsCatalog.ResourceFork(value), $"the resource fork of file {id}");
        }

        private void Catalog(ReadOnlySpan<byte> raw)
        {
            if (!_catalogWhole) return;
            uint nextId = Be.U32(raw, 64);
            bool reused = (_h.Attributes & 1u << 12) != 0;
            if (!_items.TryGetValue(Root, out var root) || !root.Folder || root.Parent != RootParent) r.Error("The root folder is missing.");
            foreach (var (id, item) in _items)
            {
                if (id != Root && (id < FirstUserId || !reused && id >= nextId)) r.Error($"Item {id} has a number that is not allowed.");
                if (id != Root && !(_items.TryGetValue(item.Parent, out var p) && p.Folder)) r.Error($"Item {id} is in folder {item.Parent}, which does not exist.");
                if (!_threads.Remove(id, out var t)) r.Error($"Item {id} has no thread record.");
                else if (t.Folder != item.Folder || t.Parent != item.Parent || t.NameHash != item.NameHash) r.Error($"The thread record of item {id} does not match.");
                if (item.Folder && _children.GetValueOrDefault(id) is var n && n != item.Valence) Mend($"Folder {id} says it has {item.Valence} items, it has {n}.", f => Put(f, _catalogFile!, item.Record + 4, n));
                // Only HX volumes also count the folders in a folder, links to folders included
                if (!item.Folder || raw[1] != (byte)'X') continue;
                uint inside = _foldersIn.GetValueOrDefault(id);
                if ((item.Flags & HasFolderCount) == 0)
                    Mend($"Folder {id} is not marked as counting the folders in it.", f =>
                    {
                        Put(f, _catalogFile!, item.Record, 1u << 16 | item.Flags | HasFolderCount);
                        Put(f, _catalogFile!, item.Record + 84, inside);
                    });
                else if (item.Folders != inside)
                    Mend($"Folder {id} says it has {item.Folders} folders, it has {inside}.", f => Put(f, _catalogFile!, item.Record + 84, inside));
            }
            foreach (uint id in _threads.Keys) r.Error($"A thread record belongs to item {id}, which does not exist.");
            if (_files != _h.FileCount) MendHeader($"The header says {_h.FileCount} files, there are {_files}.", 32, _files);
            if (_folders != _h.FolderCount) MendHeader($"The header says {_h.FolderCount} folders, there are {_folders}.", 36, _folders);
        }

        // Extents of the attribute being read; more of them follow in records with the same name
        private (uint Id, ulong Blocks, ulong Covered)? _attribute;

        private void AttributeRecord(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            uint id = Be.U32(key, 2), start = Be.U32(key, 6);
            uint type = value.Length >= 4 ? Be.U32(value, 0) : 0;
            string owner = $"an attribute of item {id}";
            if (start == 0)
            {
                AttributeDone();
                if (_catalogWhole && !_items.ContainsKey(id)) r.Error($"An attribute belongs to item {id}, which does not exist.");
            }
            switch (type)
            {
                case 0x10 when value.Length >= 16 && Be.U32(value, 12) <= value.Length - 16:
                    break;
                case 0x20 when value.Length >= 8 + HfsForkData.Size:
                    var d = HfsForkData.Parse(value, 8);
                    if (d.LogicalSize > (ulong)d.TotalBlocks * _h.BlockSize) r.Error($"Longer than its blocks: {owner}.");
                    _attribute = (id, d.TotalBlocks, 0);
                    Add(d.Extents);
                    break;
                case 0x30 when value.Length >= 72 && _attribute is { } a && a.Id == id && a.Covered == start:
                    Add(HfsExtent.ParseRecord(value, 8));
                    break;
                default:
                    r.Error($"Damaged record: {owner}.");
                    break;
            }

            void Add(HfsExtent[] extents)
            {
                foreach (var e in extents)
                {
                    Claim(e, owner);
                    _attribute = _attribute!.Value with { Covered = _attribute.Value.Covered + e.BlockCount };
                }
            }
        }

        private void AttributeDone()
        {
            if (_attribute is { } a && a.Covered != a.Blocks) r.Error($"Wrong number of blocks: an attribute of item {a.Id} says {a.Blocks}, its extents have {a.Covered}.");
            _attribute = null;
        }
    }
}
