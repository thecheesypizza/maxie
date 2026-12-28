using System.Buffers.Binary;
using Apfs.Format;
using Apfs.Container;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Write;

/// <summary>
/// Makes a snapshot the way macOS does, so that tests on any computer have disks with snapshots. The app itself never makes one.
/// </summary>
public sealed partial class VolumeWriter
{
    private string? _snapshotName;

    /// <summary>The next commit ends with a snapshot of the volume.</summary>
    internal void SnapshotForTest(string name)
    {
        _snapshotName = name;
        Touch();
    }

    /// <summary>
    /// The volume superblock is copied, without the trees that stay with the volume; the snapshot takes over the extentref tree and the
    /// volume starts an empty one; snap_meta tree and object map list the snapshot. One object, new with the first snapshot and after the
    /// copy, holds the ID of the newest snapshot.
    /// </summary>
    private void WriteSnapshot(ulong xid)
    {
        int bs = (int)Bs;
        ulong Empty(TreeShape shape, uint flags)
        {
            ulong at = AllocMeta();
            _s.QueueWrite(at, ApfsFormat.Tree(shape, at, xid, flags, []));
            return at;
        }
        var copy = (byte[])_apsb.Clone();
        copy.AsSpan(128, 8).Clear();
        copy.AsSpan(144, 16).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(24), ApfsConstants.ObjPhysical | ApfsConstants.TypeFs);
        ulong super = _s.Spaceman.AllocateBlock();
        _s.QueueWrite(super, _s.SealPhysical(copy, super, xid));

        ulong extra = Bin.U64(_apsb, 1000);
        if (extra == 0) BinaryPrimitives.WriteUInt64LittleEndian(_apsb.AsSpan(1000), extra = _s.NewOid());
        var id = new byte[bs];
        BinaryPrimitives.WriteUInt64LittleEndian(id.AsSpan(8), extra);
        BinaryPrimitives.WriteUInt64LittleEndian(id.AsSpan(16), xid);
        BinaryPrimitives.WriteUInt32LittleEndian(id.AsSpan(24), ApfsConstants.TypeSnapMetaExt);
        BinaryPrimitives.WriteUInt32LittleEndian(id.AsSpan(32), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(id.AsSpan(40), xid);
        Guid.NewGuid().TryWriteBytes(id.AsSpan(48), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64LittleEndian(id, Fletcher64.Compute(id));
        ulong extraAt = AllocMeta();
        _s.QueueWrite(extraAt, id);
        PutOmap(extra, extraAt, 0);

        ulong extents = Bin.U64(_apsb, 144), fresh = Empty(_extRef.Shape, 0x52);
        BinaryPrimitives.WriteUInt64LittleEndian(_apsb.AsSpan(144), fresh);

        var meta = new MutableBTree(new TreeShape(ApfsConstants.TypeSnapMetaTree, ApfsConstants.ObjPhysical, 0, 0, KeyOrder.Fs, bs),
            Bin.U64(_apsb, 152), (paddr, _) => _s.LoadPhysical(paddr, 0), null);
        var text = System.Text.Encoding.UTF8.GetBytes(_snapshotName + "\0");
        var record = new byte[50 + text.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(record, extents);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(8), super);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), NowNs());
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(24), NowNs());
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(32), NextObjId()); // Apple's check refuses a snapshot without a number of its own
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(40), ApfsConstants.ObjPhysical | ApfsConstants.TypeBTree);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(48), (ushort)text.Length);
        text.CopyTo(record, 50);
        meta.Put(Records.Key(xid, JType.SnapMetadata), record);
        var nameKey = new byte[10 + text.Length];
        Records.Key(JKey.ObjIdMask, JType.SnapName).CopyTo(nameKey, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(nameKey.AsSpan(8), (ushort)text.Length);
        text.CopyTo(nameKey, 10);
        var nameValue = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(nameValue, xid);
        meta.Put(nameKey, nameValue);
        BinaryPrimitives.WriteUInt64LittleEndian(_apsb.AsSpan(152), meta.FlushPhysical(xid, AllocMeta, FreeMeta, _s.QueueWrite));

        var listShape = new TreeShape(0x13, ApfsConstants.ObjPhysical, 8, 16, (a, b) => Bin.U64(a.ToArray(), 0).CompareTo(Bin.U64(b.ToArray(), 0)), bs);
        ulong listRoot = Bin.U64(_omapObj, 56);
        var listKey = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(listKey, xid);
        if (listRoot == 0)
        {
            listRoot = AllocMeta();
            _s.QueueWrite(listRoot, ApfsFormat.Tree(listShape, listRoot, xid, 0x12, [(listKey, new byte[16])]));
        }
        else
        {
            var list = new MutableBTree(listShape, listRoot, (paddr, _) => _s.LoadPhysical(paddr, 0), null);
            list.Put(listKey, new byte[16]);
            listRoot = list.FlushPhysical(xid, AllocMeta, FreeMeta, _s.QueueWrite);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(_omapObj.AsSpan(36), Bin.U32(_omapObj, 36) + 1);
        BinaryPrimitives.WriteUInt64LittleEndian(_omapObj.AsSpan(56), listRoot);
        BinaryPrimitives.WriteUInt64LittleEndian(_omapObj.AsSpan(64), xid);
        Counter(216, +1);

        _snapshotName = null;
        _lastSnapshot = xid;
        byte[] root = ApfsFormat.Tree(_extRef.Shape, fresh, xid, 0x52, []);
        _extRef = new MutableBTree(_extRef.Shape, fresh, (paddr, isRoot) => paddr == fresh && isRoot ? root : _s.LoadPhysical(paddr, 0), null);
    }
}
