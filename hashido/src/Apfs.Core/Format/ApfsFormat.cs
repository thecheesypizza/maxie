using System.Buffers.Binary;
using System.Text;
using Apfs.Container;
using Apfs.IO;
using Apfs.Util;
using Apfs.Volume;
using Apfs.Write;

namespace Apfs.Format;

/// <summary>
/// Makes an APFS container with one empty volume, encrypted or not, whose names ignore case, as Disk Utility does. The layout and all
/// values follow disks that Apple's newfs_apfs made: checkpoint 1 is the bare container, checkpoint 2 adds the volume.
/// </summary>
public static class ApfsFormat
{
    private const int Block = 4096;
    /// <summary>Apple uses other sizes for its tables below 200 MiB.</summary>
    public const long MinimumLength = 200L << 20;
    /// <summary>The largest disk whose tables were compared with Apple's.</summary>
    public const long MaximumLength = 20_000_000L << 20;

    private const uint ChunkBlocks = Block * 8, ChunksPerCib = 126, CibsPerCab = 507;
    private const int RingFactor = 16;

    private const ulong SpacemanOid = 0x400, ReaperOid = 0x401, VolumeOid = 0x402, PoolQueueOid = 0x403, RootTreeOid = 0x404, MainQueueOid = 0x405, NextOid = 0x406;

    private static readonly TreeShape
        OmapTree = new(ApfsConstants.TypeOmap, ApfsConstants.ObjPhysical, 16, 16, KeyOrder.Omap, Block),
        QueueTree = new(ApfsConstants.TypeSpacemanFreeQueue, ApfsConstants.ObjEphemeral, 16, 8, KeyOrder.FreeQueue, Block),
        ExtentTree = new(ApfsConstants.TypeBlockRefTree, ApfsConstants.ObjPhysical, 0, 0, KeyOrder.ExtentRef, Block),
        SnapshotTree = new(ApfsConstants.TypeSnapMetaTree, ApfsConstants.ObjPhysical, 0, 0, KeyOrder.Fs, Block),
        FileTree = new(ApfsConstants.TypeFsTree, ApfsConstants.ObjVirtual, 0, 0, KeyOrder.Fs, Block);

    /// <summary>Sizes and places of the container's own tables. Everything lies in one piece at the start.</summary>
    private sealed class Plan
    {
        public readonly ulong Blocks, Chunks;
        public readonly uint Cibs, Cabs, MaxVolumes, DescBlocks, DataBlocks, PoolMapBlocks, RingBlocks, PoolQueueLimit, MainQueueLimit;
        public readonly ulong DescBase = 1, DataBase, RingBase, PoolBase, PoolBlocks, MainBase;
        /// <summary>Offsets of the arrays in the space manager.</summary>
        public readonly int XidArray = 2520, IndexArray, FreeNextArray, AddressArray, Tier2Array, SpacemanBlocks;

        public Plan(long length)
        {
            Blocks = (ulong)length / Block;
            Chunks = Up(Blocks, ChunkBlocks);
            Cibs = (uint)Up(Chunks, ChunksPerCib);
            Cabs = Cibs > CibsPerCab ? (uint)Up(Cibs, CibsPerCab) : 0;
            PoolBlocks = 3 * (Chunks + Cibs + Cabs);
            PoolMapBlocks = (uint)Up(PoolBlocks, ChunkBlocks);
            RingBlocks = RingFactor * PoolMapBlocks;

            int n = (int)PoolMapBlocks;
            IndexArray = XidArray + 8 * n;
            FreeNextArray = (IndexArray + 2 * n + 7) & ~7;
            AddressArray = (FreeNextArray + 2 * (int)RingBlocks + 7) & ~7;
            Tier2Array = AddressArray + 8 * (int)(Cabs > 0 ? Cabs : Cibs);
            SpacemanBlocks = (int)Up((ulong)Tier2Array, Block);

            PoolQueueLimit = RoomForRoot((uint)(3 * (Chunks + 751) / 1127 - 1));
            MainQueueLimit = RoomForRoot(Blocks < 1 << 18 ? (uint)(1 + (Blocks - 1) / 4544)
                : Blocks < 1 << 20 ? (uint)(116 + (Blocks - 261281) / 2272) : 512);
            MaxVolumes = (uint)Math.Clamp(Up((ulong)length, 512 << 20), 1, 100);
            // Room for four checkpoints of the largest possible size
            DataBlocks = 4 * (PoolQueueLimit + MainQueueLimit + 2 * (uint)SpacemanBlocks + 64 * MaxVolumes + 1);
            DescBlocks = 4 * (DataBlocks / 4 / 101 + 2); // maps with 101 objects each, and the superblock

            DataBase = DescBase + DescBlocks;
            RingBase = DataBase + DataBlocks;
            PoolBase = RingBase + RingBlocks;
            MainBase = PoolBase + PoolBlocks;
        }

        private static ulong Up(ulong value, ulong step) => (value + step - 1) / step;
        private static uint RoomForRoot(uint nodes) => nodes == 2 ? 3 : nodes;
    }

    /// <param name="volume">The partition, or a whole disk without partitions. Its length must be a multiple of 4096.</param>
    /// <param name="now">Time in UTC.</param>
    /// <param name="password">Null: not encrypted.</param>
    /// <param name="hint">Shown to anyone who has the disk.</param>
    public static void Write(IWritableBlockDevice volume, string name, DateTime now, Guid containerId, Guid volumeId,
        string? password = null, string? hint = null)
    {
        if (volume.Length % Block != 0 || volume.Length is < MinimumLength or > MaximumLength)
            throw new ArgumentException("This size is not possible for an APFS container");
        string label = VolumeName(name);
        long time = (now - DateTime.UnixEpoch).Ticks * 100;
        var p = new Plan(volume.Length);
        using var keys = password is null ? null : new ApfsKeys(containerId, volumeId, password, hint);

        void Put(ulong block, byte[] data) => volume.Write((long)block * Block, data);

        // No older checkpoint may be left in the two rings
        volume.Zero(0, (long)p.RingBase * Block);
        volume.Flush();

        // ---- Blocks after the pool: the container's object map of checkpoint 1, then what checkpoint 2 adds
        ulong map1 = p.MainBase, tree1 = map1 + 1, volumeMap = map1 + 2, volumeTree = map1 + 3, extents = map1 + 4, snapshots = map1 + 5,
            files = map1 + 6, super = map1 + 7, map2 = map1 + 8, tree2 = map1 + 9, volumeBag = map1 + 10,
            containerBag = map1 + 11, end = map1 + (keys is null ? 10ul : 12);
        Put(map1, ObjectMap(map1, 1, tree1, managed: true));
        Put(tree1, Tree(OmapTree, tree1, 1, 0x12, []));
        Put(volumeMap, ObjectMap(volumeMap, 2, volumeTree, managed: false));
        Put(volumeTree, Tree(OmapTree, volumeTree, 2, 0x12, [MapRecord(RootTreeOid, files, encrypted: keys is not null)]));
        Put(extents, Tree(ExtentTree, extents, 2, 0x52, []));
        Put(snapshots, Tree(SnapshotTree, snapshots, 2, 0x52, []));
        var tree = Tree(FileTree, RootTreeOid, 2, 0x42, RootFolders(time, encrypted: keys is not null));
        if (keys is not null)
        {
            U32(tree, 24, ApfsConstants.ObjEncrypted | Bin.U32(tree, 24));
            using var crypto = keys.Crypto();
            crypto.EncryptBlock(Seal(tree), files); // the checksum is that of the readable block
            Put(volumeBag, keys.VolumeBag(volumeBag, 2));
            Put(containerBag, keys.ContainerBag(containerBag, 2, volumeBag));
        }
        Put(files, tree);
        Put(super, VolumeSuperblock(label, volumeId, time, volumeMap, extents, snapshots, encrypted: keys is not null));
        Put(map2, ObjectMap(map2, 2, tree2, managed: true));
        Put(tree2, Tree(OmapTree, tree2, 2, 0x12, [MapRecord(VolumeOid, super)]));

        // ---- Space of checkpoint 1: address blocks, chunk blocks, then a bitmap for every chunk in use
        ulong next = p.PoolBase;
        var cabs = Take(ref next, p.Cabs);
        var cibs = Take(ref next, p.Cibs);
        var maps = Take(ref next, ChunksFor(map1 + 2));
        var chunkXid = new ulong[maps.Length];
        for (int c = 0; c < maps.Length; c++) { chunkXid[c] = 1; Put(maps[c], Bitmap((ulong)c * ChunkBlocks, map1 + 2)); }
        for (int i = 0; i < cibs.Length; i++) Put(cibs[i], ChunkInfo(p, i, cibs[i], 1, map1 + 2, maps, chunkXid));
        for (int i = 0; i < cabs.Length; i++) Put(cabs[i], AddressBlock(i, cabs[i], 1, cibs));
        int slots = (int)p.PoolMapBlocks;
        for (int i = 0; i < slots; i++) Put(p.RingBase + (ulong)i, Bitmap((ulong)i * ChunkBlocks, next - p.PoolBase));

        var sm = SpaceManager(p, 1, p.Blocks - (map1 + 2), cabs.Length > 0 ? cabs : cibs);
        var slot = new ushort[p.RingBlocks];
        for (int i = 0; i < slot.Length; i++) slot[i] = i < slots || i == slot.Length - 1 ? (ushort)0xFFFF : (ushort)(i + 1);
        WriteRing(sm, p, slot, (ushort)slots, (ushort)(slot.Length - 1), i => ((ulong)1, (ushort)i));
        ulong data = p.DataBase;
        uint size = (uint)sm.Length;
        Put(data, Seal(sm));
        Put(data + (uint)p.SpacemanBlocks, Reaper(1));
        uint used1 = (uint)p.SpacemanBlocks + 1;
        Put(p.DescBase, CheckpointMap(p.DescBase, 1,
            [(ApfsConstants.TypeSpaceman, 0, size, SpacemanOid, data), (ApfsConstants.TypeNxReaper, 0, Block, ReaperOid, data + used1 - 1)]));

        // ---- Checkpoint 2: new copies of what changed. The old ones stay in use and wait in the free queues
        ulong before = next;
        var stale = new List<ulong>();
        int firstChunk = (int)(map1 / ChunkBlocks), lastChunk = (int)((end - 1) / ChunkBlocks);
        int firstCib = firstChunk / (int)ChunksPerCib, lastCib = lastChunk / (int)ChunksPerCib;
        if (cabs.Length > 0)
            for (int i = firstCib / (int)CibsPerCab; i <= lastCib / (int)CibsPerCab; i++) { stale.Add(cabs[i]); cabs[i] = next++; }
        for (int i = firstCib; i <= lastCib; i++) { stale.Add(cibs[i]); cibs[i] = next++; }
        Array.Resize(ref maps, (int)ChunksFor(end));
        Array.Resize(ref chunkXid, maps.Length);
        for (int c = firstChunk; c <= lastChunk; c++)
        {
            if (maps[c] != 0) stale.Add(maps[c]);
            maps[c] = next++;
            chunkXid[c] = 2;
            Put(maps[c], Bitmap((ulong)c * ChunkBlocks, end));
        }
        for (int i = firstCib; i <= lastCib; i++) Put(cibs[i], ChunkInfo(p, i, cibs[i], 2, end, maps, chunkXid));
        if (cabs.Length > 0)
            for (int i = firstCib / (int)CibsPerCab; i <= lastCib / (int)CibsPerCab; i++) Put(cabs[i], AddressBlock(i, cabs[i], 2, cibs));

        // The blocks of the pool's bitmap that changed move to the next free places of the ring
        sm = SpaceManager(p, 2, p.Blocks - end, cabs.Length > 0 ? cabs : cibs);
        int firstMap = (int)((before - p.PoolBase) / ChunkBlocks), lastMap = (int)((next - 1 - p.PoolBase) / ChunkBlocks);
        ushort head = (ushort)slots, tail = (ushort)(slot.Length - 1);
        var place = Enumerable.Range(0, slots).Select(i => (Xid: 1ul, Slot: (ushort)i)).ToArray();
        for (int i = firstMap; i <= lastMap; i++)
        {
            ushort old = place[i].Slot, fresh = head;
            head = slot[fresh];
            slot[fresh] = 0xFFFF;
            slot[tail] = old;
            slot[old] = 0xFFFF;
            tail = old;
            place[i] = (2, fresh);
            Put(p.RingBase + fresh, Bitmap((ulong)i * ChunkBlocks, next - p.PoolBase));
        }
        WriteRing(sm, p, slot, head, tail, i => place[i]);
        var poolQueue = Runs(stale);
        var mainQueue = Runs([map1, tree1]);
        SetQueue(sm, 200, (ulong)stale.Count, PoolQueueOid);
        SetQueue(sm, 240, 2, MainQueueOid);

        data += used1;
        ulong reaper = data + (uint)p.SpacemanBlocks;
        uint used2 = (uint)p.SpacemanBlocks + 3;
        Put(data, Seal(sm));
        Put(reaper, Reaper(2));
        Put(reaper + 1, Tree(QueueTree, PoolQueueOid, 2, 0x0E, poolQueue));
        Put(reaper + 2, Tree(QueueTree, MainQueueOid, 2, 0x0E, mainQueue));
        Put(p.DescBase + 2, CheckpointMap(p.DescBase + 2, 2,
            [(ApfsConstants.TypeSpaceman, 0, size, SpacemanOid, data), (ApfsConstants.TypeNxReaper, 0, Block, ReaperOid, reaper),
             (ApfsConstants.TypeBTree, ApfsConstants.TypeSpacemanFreeQueue, Block, PoolQueueOid, reaper + 1),
             (ApfsConstants.TypeBTree, ApfsConstants.TypeSpacemanFreeQueue, Block, MainQueueOid, reaper + 2)]));
        volume.Flush();

        // ---- The superblocks make it a container, the one at the very start last
        ulong sums1 = 7 + p.Cibs + p.Cabs;                                             // blocks sealed so far, kept as a statistic
        ulong sums2 = sums1 + 12 + (ulong)(lastCib - firstCib + 1) + (p.Cabs > 0 ? 1ul : 0) + (keys is null ? 0ul : 2);
        ulong locker = keys is null ? 0 : containerBag;
        Put(p.DescBase + 1, Superblock(p, 1, containerId, map1, 0, used1, sums1, 0));
        Put(p.DescBase + 3, Superblock(p, 2, containerId, map2, used1, used2, sums2, locker));
        volume.Flush();
        Put(0, Superblock(p, 2, containerId, map2, used1, used2, sums2 + 3, locker));
        volume.Flush();
    }

    /// <summary>A name as the volume stores it: at most 255 bytes. A slash is stored as the Mac does, as a colon.</summary>
    public static string VolumeName(string name)
    {
        string s = name.Trim().Normalize(NormalizationForm.FormC).Replace(':', '-').Replace('/', ':');
        if (s.Length == 0 || Encoding.UTF8.GetByteCount(s) > 255 || s.Any(char.IsControl)) throw new ArgumentException("This name is not possible");
        return s;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Objects

    private static void U16(byte[] b, int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v);
    private static void U32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
    private static void U64(byte[] b, int at, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), v);

    private static byte[] New(ulong oid, ulong xid, uint type, int length = Block)
    {
        var b = new byte[length];
        U64(b, 8, oid); U64(b, 16, xid); U32(b, 24, type);
        return b;
    }

    private static byte[] Seal(byte[] b)
    {
        U64(b, 0, Fletcher64.Compute(b));
        return b;
    }

    private static ulong[] Take(ref ulong next, ulong count)
    {
        var taken = new ulong[count];
        for (int i = 0; i < taken.Length; i++) taken[i] = next++;
        return taken;
    }

    private static ulong ChunksFor(ulong end) => (end + ChunkBlocks - 1) / ChunkBlocks;

    /// <summary>One block of a bitmap that starts at bit <paramref name="first"/>; all bits below <paramref name="end"/> are set.</summary>
    private static byte[] Bitmap(ulong first, ulong end)
    {
        var b = new byte[Block];
        int bits = (int)Math.Min(end > first ? end - first : 0, ChunkBlocks);
        b.AsSpan(0, bits / 8).Fill(0xFF);
        if (bits % 8 != 0) b[bits / 8] = (byte)((1 << bits % 8) - 1);
        return b;
    }

    /// <summary>State of up to 126 chunks. All blocks below <paramref name="end"/> are in use.</summary>
    private static byte[] ChunkInfo(Plan p, int index, ulong at, ulong xid, ulong end, ulong[] maps, ulong[] mapXid)
    {
        var b = New(at, xid, ApfsConstants.ObjPhysical | ApfsConstants.TypeSpacemanCib);
        ulong first = (ulong)index * ChunksPerCib;
        uint count = (uint)Math.Min(p.Chunks - first, ChunksPerCib);
        U32(b, 32, (uint)index); U32(b, 36, count);
        for (uint i = 0; i < count; i++)
        {
            ulong chunk = first + i, start = chunk * ChunkBlocks;
            uint blocks = (uint)Math.Min(p.Blocks - start, ChunkBlocks);
            uint used = (uint)Math.Min(end > start ? end - start : 0, blocks);
            bool mapped = chunk < (ulong)maps.Length;
            int o = 40 + (int)i * 32;
            U64(b, o, mapped ? mapXid[chunk] : 1);
            U64(b, o + 8, start);
            U32(b, o + 16, blocks);
            U32(b, o + 20, blocks - used);
            U64(b, o + 24, mapped ? maps[chunk] : 0);
        }
        return Seal(b);
    }

    private static byte[] AddressBlock(int index, ulong at, ulong xid, ulong[] cibs)
    {
        var b = New(at, xid, ApfsConstants.ObjPhysical | ApfsConstants.TypeSpacemanCab);
        int first = index * (int)CibsPerCab, count = Math.Min(cibs.Length - first, (int)CibsPerCab);
        U32(b, 32, (uint)index); U32(b, 36, (uint)count);
        for (int i = 0; i < count; i++) U64(b, 40 + i * 8, cibs[first + i]);
        return Seal(b);
    }

    private static byte[] SpaceManager(Plan p, ulong xid, ulong free, ulong[] addresses)
    {
        var b = New(SpacemanOid, xid, ApfsConstants.ObjEphemeral | ApfsConstants.TypeSpaceman, p.SpacemanBlocks * Block);
        U32(b, 32, Block); U32(b, 36, ChunkBlocks); U32(b, 40, ChunksPerCib); U32(b, 44, CibsPerCab);
        U64(b, 48, p.Blocks); U64(b, 56, p.Chunks); U32(b, 64, p.Cibs); U32(b, 68, p.Cabs); U64(b, 72, free); U32(b, 80, (uint)p.AddressArray);
        U32(b, 128, (uint)p.Tier2Array); // the second device of a Fusion drive, unused
        U32(b, 144, 1); U32(b, 148, RingFactor);
        U64(b, 152, p.PoolBlocks); U32(b, 160, p.PoolMapBlocks); U32(b, 164, p.RingBlocks); U64(b, 168, p.RingBase); U64(b, 176, p.PoolBase);
        U16(b, 224, (int)p.PoolQueueLimit); U16(b, 264, (int)p.MainQueueLimit);
        U32(b, 324, (uint)p.XidArray); U32(b, 328, (uint)p.IndexArray); U32(b, 332, (uint)p.FreeNextArray);
        U32(b, 336, 1); U32(b, 340, (uint)p.XidArray);
        for (int i = 0; i < addresses.Length; i++) U64(b, p.AddressArray + i * 8, addresses[i]);
        return b;
    }

    /// <summary>Which places of the ring hold the pool's bitmap, and the chain of the free places.</summary>
    private static void WriteRing(byte[] sm, Plan p, ushort[] nextFree, ushort head, ushort tail, Func<int, (ulong Xid, ushort Slot)> place)
    {
        U16(sm, 320, head); U16(sm, 322, tail);
        for (int i = 0; i < p.PoolMapBlocks; i++)
        {
            var (xid, slot) = place(i);
            U64(sm, p.XidArray + i * 8, xid);
            U16(sm, p.IndexArray + i * 2, slot);
        }
        for (int i = 0; i < nextFree.Length; i++) U16(sm, p.FreeNextArray + i * 2, nextFree[i]);
    }

    private static void SetQueue(byte[] sm, int at, ulong blocks, ulong tree)
    {
        U64(sm, at, blocks); U64(sm, at + 8, tree); U64(sm, at + 16, 2);
    }

    /// <summary>Records of a free queue: blocks given up by checkpoint 2, neighbours together.</summary>
    private static List<(byte[], byte[])> Runs(IEnumerable<ulong> blocks)
    {
        var records = new List<(byte[], byte[])>();
        ulong start = 0, count = 0;
        void Add()
        {
            if (count == 0) return;
            var k = new byte[16]; U64(k, 0, 2); U64(k, 8, start);
            var v = new byte[8]; U64(v, 0, count);
            records.Add((k, v));
        }
        foreach (ulong b in blocks.Order())
        {
            if (count > 0 && b == start + count) { count++; continue; }
            Add();
            (start, count) = (b, 1);
        }
        Add();
        return records;
    }

    private static byte[] Reaper(ulong xid)
    {
        var b = New(ReaperOid, xid, ApfsConstants.ObjEphemeral | ApfsConstants.TypeNxReaper);
        U64(b, 32, 1);          // next id
        U32(b, 64, 1);          // flags: nothing to do
        U32(b, 108, Block - 112); // size of the state buffer
        return Seal(b);
    }

    private static byte[] CheckpointMap(ulong at, ulong xid, IReadOnlyList<(uint Type, uint Subtype, uint Size, ulong Oid, ulong At)> objects)
    {
        var b = New(at, xid, ApfsConstants.ObjPhysical | ApfsConstants.TypeCheckpointMap);
        U32(b, 32, 1); // last map of this checkpoint
        U32(b, 36, (uint)objects.Count);
        for (int i = 0; i < objects.Count; i++)
        {
            int o = 40 + i * 40;
            U32(b, o, ApfsConstants.ObjEphemeral | objects[i].Type); U32(b, o + 4, objects[i].Subtype); U32(b, o + 8, objects[i].Size);
            U64(b, o + 24, objects[i].Oid); U64(b, o + 32, objects[i].At);
        }
        return Seal(b);
    }

    private static byte[] Superblock(Plan p, ulong xid, Guid id, ulong objectMap, uint dataIndex, uint dataLength, ulong sums, ulong keyLocker)
    {
        var b = New(1, xid, ApfsConstants.ObjEphemeral | ApfsConstants.TypeNxSuperblock);
        "NXSB"u8.CopyTo(b.AsSpan(32));
        U32(b, 36, Block); U64(b, 40, p.Blocks);
        U64(b, 64, ApfsConstants.NxIncompatVersion2);
        id.TryWriteBytes(b.AsSpan(72), bigEndian: true, out _);
        U64(b, 88, xid == 1 ? VolumeOid : NextOid); U64(b, 96, xid + 1);
        U32(b, 104, p.DescBlocks); U32(b, 108, p.DataBlocks); U64(b, 112, p.DescBase); U64(b, 120, p.DataBase);
        U32(b, 128, (uint)xid * 2); U32(b, 132, dataIndex + dataLength);
        U32(b, 136, (uint)(xid - 1) * 2); U32(b, 140, 2); U32(b, 144, dataIndex); U32(b, 148, dataLength);
        U64(b, 152, SpacemanOid); U64(b, 160, objectMap); U64(b, 168, ReaperOid);
        U32(b, 180, p.MaxVolumes);
        if (xid > 1) U64(b, 184, VolumeOid);
        U64(b, 984, sums);
        if (keyLocker != 0) { U64(b, 1264, ApfsConstants.NxCryptoSw); U64(b, 1296, keyLocker); U64(b, 1304, 1); }
        U64(b, 1312, 8ul << 32 | 4 << 16 | 1); // ephemeral objects: at least 8 blocks, 4 per volume, version 1
        return Seal(b);
    }

    private static byte[] ObjectMap(ulong at, ulong xid, ulong tree, bool managed)
    {
        var b = New(at, xid, ApfsConstants.ObjPhysical | ApfsConstants.TypeOmap);
        U32(b, 32, managed ? 1u : 0); // the container's map takes no snapshots
        U32(b, 40, ApfsConstants.ObjPhysical | ApfsConstants.TypeBTree); U32(b, 44, ApfsConstants.ObjPhysical | ApfsConstants.TypeBTree);
        U64(b, 48, tree);
        return Seal(b);
    }

    private static (byte[], byte[]) MapRecord(ulong oid, ulong at, bool encrypted = false)
    {
        var k = new byte[16]; U64(k, 0, oid); U64(k, 8, 2);
        var v = new byte[16]; if (encrypted) U32(v, 0, ApfsConstants.OmapValEncrypted); U32(v, 4, Block); U64(v, 8, at);
        return (k, v);
    }

    /// <summary>A tree of one node.</summary>
    internal static byte[] Tree(TreeShape shape, ulong oid, ulong xid, uint flags, IReadOnlyList<(byte[] Key, byte[] Value)> records)
    {
        var info = new byte[TreeShape.FooterSize];
        U32(info, 0, flags); U32(info, 4, Block); U32(info, 8, (uint)shape.FixedKeySize); U32(info, 12, (uint)shape.FixedValSize);
        U32(info, 16, (uint)records.Select(r => r.Key.Length).DefaultIfEmpty().Max());
        U32(info, 20, (uint)records.Select(r => r.Value.Length).DefaultIfEmpty().Max());
        U64(info, 24, (ulong)records.Count); U64(info, 32, 1);
        var node = new MNode { Oid = oid, Footer = info };
        foreach (var (key, value) in records) { node.Keys.Add(key); node.Vals.Add(value); }
        return NodeCodec.Serialize(node, shape, isRoot: true, oid, xid);
    }

    /// <summary>The top folder and the hidden folder where a Mac keeps deleted files that are still open.</summary>
    private static List<(byte[], byte[])> RootFolders(long time, bool encrypted)
    {
        const string root = "root", hidden = "private-dir";
        List<(byte[], byte[])> records = // folder entries in the order of their hashes
        [
            (Records.DrecKey(1, hidden, hashed: true, caseInsensitive: true), Records.DrecVal(3, time, DirEntryType.Directory)),
            (Records.DrecKey(1, root, hashed: true, caseInsensitive: true), Records.DrecVal(2, time, DirEntryType.Directory)),
            (Records.Key(2, JType.Inode), Folder(2, 0x41ED, root, time)),
            (Records.Key(3, JType.Inode), Folder(3, 0x41A4, hidden, time)),
        ];
        if (encrypted)
        {
            // All files use the volume's one key, which this record stands for: used once, no key of its own
            var one = new byte[24]; U32(one, 0, 1);
            records.Add((Records.Key(4, JType.CryptoState), one));
        }
        return records;
    }

    private static byte[] Folder(ulong id, ushort mode, string name, long time)
    {
        var fields = Records.EncodeXFields([new XField(Records.XtName, Records.XfDoNotCopy, Records.NameXField(name))]);
        var v = new byte[92 + fields.Length];
        U64(v, 0, 1); U64(v, 8, id);
        for (int i = 0; i < 4; i++) U64(v, 16 + i * 8, (ulong)time);
        U64(v, 48, Records.InodeNoRsrcFork);
        U32(v, 64, 1); // times changed
        U16(v, 80, mode);
        fields.CopyTo(v, 92);
        return v;
    }

    private static byte[] VolumeSuperblock(string name, Guid id, long time, ulong objectMap, ulong extents, ulong snapshots, bool encrypted)
    {
        const uint physicalTree = ApfsConstants.ObjPhysical | ApfsConstants.TypeBTree;
        var b = New(VolumeOid, 2, ApfsConstants.TypeFs);
        "APSB"u8.CopyTo(b.AsSpan(32));
        U64(b, 40, 2); // hard links are kept in their own records
        U64(b, 56, ApfsConstants.ApfsIncompatCaseInsensitive);
        U64(b, 88, 5); // blocks of the volume: object map (2), extents, snapshots, files
        U16(b, 96, 5); U32(b, 104, 6); U32(b, 108, 0x19470156); U16(b, 112, 1); // how metadata would be encrypted; unused
        U32(b, 116, ApfsConstants.TypeBTree); U32(b, 120, physicalTree); U32(b, 124, physicalTree);
        U64(b, 128, objectMap); U64(b, 136, RootTreeOid); U64(b, 144, extents); U64(b, 152, snapshots);
        U64(b, 176, 16); // first number for a file
        id.TryWriteBytes(b.AsSpan(240), bigEndian: true, out _);
        U64(b, 256, (ulong)time); U64(b, 264, encrypted ? ApfsConstants.ApfsFsOneKey : ApfsConstants.ApfsFsUnencrypted);
        "maxie"u8.CopyTo(b.AsSpan(272)); U64(b, 304, (ulong)time); U64(b, 312, 2);
        Encoding.UTF8.GetBytes(name, b.AsSpan(704, 255));
        U32(b, 960, 3); // next document number
        U32(b, 1040, physicalTree); U32(b, 1044, physicalTree);
        // As newfs_apfs of macOS 26 leaves them: no index of document numbers, no second file tree
        U64(b, 1056, 2); U32(b, 1064, 0x10); U32(b, 1068, ApfsConstants.TypeBTree);
        U32(b, 1104, ApfsConstants.TypeBTree); U64(b, 1120, 2); U64(b, 1128, 0x0C);
        return Seal(b);
    }
}
