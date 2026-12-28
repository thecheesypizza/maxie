using Apfs.Container;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Diagnostics;

/// <summary>
/// The parts of the full check that are about snapshots. A snapshot is the volume as of one transaction: a copy of the volume
/// superblock, an extentref tree with what changed since the snapshot before it, and the volume's own object map read as of that
/// transaction. So a block is in use when the live volume or any snapshot can reach it, and that is what is checked here:
/// <list type="bullet">
/// <item>the snapshot tree of the object map and the snapshot records of the volume name the same snapshots;</item>
/// <item>every object map record is reachable from the live tree or from a snapshot, and every node of a snapshot's file system
/// tree has a record;</item>
/// <item>the counts of file blocks, added up over all extentref trees, are those of the live files.</item>
/// </list>
/// The files inside a snapshot are not checked again: the writer never changes them.
/// </summary>
public static partial class FullCheck
{
    private const uint TypeOmapSnapshot = 0x13;

    /// <param name="Meta">Object id of the snapshot's extra information (apfs_snap_meta_ext_oid), 0 when it has none.</param>
    private sealed record SnapshotFacts(ulong Xid, string Name, ulong ExtentRefOid, ulong SuperblockPaddr, ulong FsRootOid, ulong Meta);

    /// <summary>One record of an extentref tree. <paramref name="Update"/>: a change to blocks that an earlier tree owns.</summary>
    private readonly record struct PhysRec(ulong Paddr, ulong Len, int Refcnt, bool Update);

    /// <summary>The snapshot tree of an object map (omap_snapshot_t): its nodes are marked, its transactions returned in order.</summary>
    private static List<ulong> MarkOmapSnapshots(ObjectReader reader, ObjectMap omap, Action<ulong, ulong, string> mark, string what, CheckReport r)
    {
        var xids = new List<ulong>();
        uint count = Bin.U32(omap.Raw, 36);
        ulong treeOid = Bin.U64(omap.Raw, 56), newest = Bin.U64(omap.Raw, 64);
        if (treeOid != 0)
        {
            var tree = new BTree.BTree(reader, treeOid, TypeOmapSnapshot, null);
            foreach (var n in tree.EnumerateNodes()) mark(n.Paddr, 1, CoreText.T("Check.LabelNode", what));
            foreach (var e in tree.Scan(_ => 0))
            {
                if (e.Key.Length < 8 || e.Value.Length < 4) throw ApfsException.Corrupt(CoreText.T("Omap.RecordTooShort"));
                ulong xid = Bin.U64(e.Key, 0);
                if (xids.Count > 0 && xid <= xids[^1]) r.Error(CoreText.T("Check.SnapshotLists", what));
                xids.Add(xid);
                // Deleted or reverted: macOS still has to clean up after it
                if (Bin.U32(e.Value, 0) != 0) r.Blocker(CoreText.T("Check.SnapshotBusy", what), "Check.SnapshotBusy");
            }
        }
        if (count != xids.Count || (xids.Count > 0 && newest != xids[^1])) r.Error(CoreText.T("Check.SnapshotLists", what));
        // Records at or before "newest" are kept as they are: without a snapshot there is nothing they could belong to
        if (xids.Count == 0 && newest != 0) r.Blocker(CoreText.T("Check.SnapshotBusy", what), "Check.SnapshotBusy");
        return xids;
    }

    /// <summary>The snapshot records of a volume (snap_meta tree), checked against the object map's list; superblock copies are marked.</summary>
    private static List<SnapshotFacts> ReadSnapshots(ApfsContainer c, byte[] apsb, List<ulong> omapXids, string label,
        Action<ulong, ulong, string> mark, CheckReport r)
    {
        var list = new List<SnapshotFacts>();
        var names = new Dictionary<string, ulong>(StringComparer.Ordinal);
        ulong treeOid = Bin.U64(apsb, 152);
        if (treeOid != 0)
            foreach (var e in new BTree.BTree(c.Reader, treeOid, ApfsConstants.TypeSnapMetaTree, null).Scan(_ => 0))
            {
                if (JKey.Type(e.Key) == JType.SnapName)
                {
                    if (e.Key.Length < 10 || e.Value.Length < 8) throw ApfsException.Corrupt(CoreText.T("Volume.SnapshotRecordShort"));
                    if (!names.TryAdd(Bin.Utf8NameZ(Bin.Slice(e.Key, 10, Bin.U16(e.Key, 8))), Bin.U64(e.Value, 0)))
                        r.Error(CoreText.T("Check.SnapshotLists", label));
                    continue;
                }
                if (JKey.Type(e.Key) != JType.SnapMetadata) { r.Error(CoreText.T("Check.SnapshotLists", label)); continue; }
                if (e.Value.Length < 50) throw ApfsException.Corrupt(CoreText.T("Volume.SnapshotRecordShort"));
                ulong xid = JKey.ObjId(e.Key), sblock = Bin.U64(e.Value, 8);
                // Any flag: its data is being removed or merged, or it is of a kind not known here
                if (Bin.U32(e.Value, 44) != 0) r.Blocker(CoreText.T("Check.SnapshotBusy", label), "Check.SnapshotBusy");
                var sb = c.Reader.ReadObject(sblock, ApfsConstants.TypeFs, sblock);
                if (Bin.U32(sb, 32) != ApfsConstants.ApfsMagic || Bin.Uuid(sb, 240) != Bin.Uuid(apsb, 240) || Bin.U64(sb, 16) > c.Xid || xid > c.Xid)
                    r.Error(CoreText.T("Check.SnapshotLists", label));
                mark(sblock, 1, CoreText.T("Check.LabelSnapshotSuperblock", label)); // not part of the volume's block count
                list.Add(new SnapshotFacts(xid, Bin.Utf8NameZ(Bin.Slice(e.Value, 50, Bin.U16(e.Value, 48))), Bin.U64(e.Value, 0), sblock,
                    Bin.U64(sb, 136), Bin.U64(sb, 1000)));
            }
        if (!list.Select(s => s.Xid).SequenceEqual(omapXids) || (ulong)list.Count != Bin.U64(apsb, 216) || names.Count != list.Count
            || list.Any(s => !names.TryGetValue(s.Name, out ulong xid) || xid != s.Xid))
            r.Error(CoreText.T("Check.SnapshotLists", label));
        return list;
    }

    /// <summary>
    /// Object map records of a volume with snapshots, by object and oldest first. Each one must be the newest that the live tree or
    /// some snapshot can see; returns the records of the live tree.
    /// </summary>
    private static List<ObjectMap.Record> LiveRecords(List<ObjectMap.Record> records, List<SnapshotFacts> snapshots, ObjectReader reader,
        ulong containerXid, string label, CheckReport r)
    {
        var live = new List<ObjectMap.Record>();
        var xids = snapshots.Select(s => s.Xid).ToList();
        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            bool newest = i + 1 == records.Count || records[i + 1].Oid != rec.Oid;
            bool deleted = (rec.Flags & ApfsConstants.OmapValDeleted) != 0;
            if (newest && !deleted) { live.Add(rec); continue; }
            if (deleted)
            {
                // Ends an older record of the same object
                if (i == 0 || records[i - 1].Oid != rec.Oid || (records[i - 1].Flags & ApfsConstants.OmapValDeleted) != 0)
                    r.Error(CoreText.T("Check.VolOmapDeleted", label, rec.Oid));
                continue;
            }
            // The first snapshot at or after this record sees it, unless the next record is already there
            int at = xids.BinarySearch(rec.Xid);
            if (at < 0) at = ~at;
            if (at == xids.Count || xids[at] >= records[i + 1].Xid)
                r.Error(CoreText.T("Check.OmapRecordUnused", label, rec.Oid), r.Errors.Count == 0 ? UnusedRecordKind(reader, rec, containerXid) : null);
        }
        return live;
    }

    /// <summary>
    /// Walks the file system tree of every snapshot and compares its nodes with the records visible at that transaction. Most nodes are
    /// shared between snapshots: each is read once and remembered by its block.
    /// </summary>
    /// <param name="meta">The volume's own apfs_snap_meta_ext_oid. macOS copies the superblock for the first snapshot before it sets this
    /// number, so that snapshot has the record but not the number.</param>
    private static void CheckSnapshotTrees(ApfsVolume vol, List<ObjectMap.Record> records, List<SnapshotFacts> snapshots, ulong meta, string label, CheckReport r)
    {
        var nodes = new Dictionary<ulong, (int Level, ulong[] Children)>();
        foreach (var s in snapshots)
        {
            var visible = new Dictionary<ulong, ObjectMap.Record>();
            foreach (var rec in records)
                if (rec.Xid <= s.Xid) visible[rec.Oid] = rec;
            var seen = new HashSet<ulong>();
            var stack = new Stack<(ulong Oid, int Level)>();
            stack.Push((s.FsRootOid, -1));
            while (stack.TryPop(out var at))
            {
                if (!visible.TryGetValue(at.Oid, out var rec) || (rec.Flags & ApfsConstants.OmapValDeleted) != 0 || !seen.Add(at.Oid))
                {
                    r.Error(CoreText.T("Check.SnapshotTree", label, s.Xid, at.Oid));
                    break;
                }
                if (!nodes.TryGetValue(rec.Paddr, out var node))
                    nodes[rec.Paddr] = node = vol.FsTree.ReadShape(rec.Paddr, at.Oid, (rec.Flags & ApfsConstants.OmapValEncrypted) != 0, root: at.Level < 0);
                if (at.Level >= 0 && node.Level != at.Level) { r.Error(CoreText.T("Check.SnapshotTree", label, s.Xid, at.Oid)); break; }
                foreach (ulong child in node.Children) stack.Push((child, node.Level - 1));
            }
            foreach (var rec in visible.Values)
                if ((rec.Flags & ApfsConstants.OmapValDeleted) == 0 && !seen.Contains(rec.Oid) && rec.Oid != s.Meta && rec.Oid != meta)
                {
                    r.Error(CoreText.T("Check.SnapshotTree", label, s.Xid, rec.Oid));
                    break;
                }
        }
    }

    /// <summary>
    /// Counts of file blocks over all extentref trees (<paramref name="phys"/>, oldest snapshot first, live tree last): each block has one
    /// NEW record, changes only apply to blocks that have one, and the total is the number of live file extents on the block.
    /// </summary>
    private static void CheckPhysicalTotals(string label, FsTables t, List<PhysRec> phys, ulong blockSize, CheckReport r)
    {
        var events = new List<(ulong Pos, int Total, int New, int Update, int Live)>();
        foreach (var p in phys)
        {
            events.Add((p.Paddr, p.Refcnt, p.Update ? 0 : 1, p.Update ? 1 : 0, 0));
            events.Add((p.Paddr + p.Len, -p.Refcnt, p.Update ? 0 : -1, p.Update ? -1 : 0, 0));
        }
        for (int s = 0; s < t.Streams.Count; s++)
            for (int j = 0, n = t.ExtentCount(s); j < n; j++)
            {
                var x = t.ExtentAt(s, j);
                if (x.Phys == 0) continue;
                events.Add((x.Phys, 0, 0, 0, 1));
                events.Add((x.Phys + x.Len / blockSize, 0, 0, 0, -1));
            }
        events.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        int total = 0, owners = 0, updates = 0, live = 0, errors = 0;
        for (int i = 0; i < events.Count;)
        {
            ulong pos = events[i].Pos;
            for (; i < events.Count && events[i].Pos == pos; i++)
            {
                total += events[i].Total;
                owners += events[i].New;
                updates += events[i].Update;
                live += events[i].Live;
            }
            if (total != live && errors++ < 5) r.Error(CoreText.T("Check.PhysExtentCoverage", label, pos, total, live));
            else if ((live > 0 || updates > 0) && owners != 1 && errors++ < 5) r.Error(CoreText.T("Check.SnapshotBlockOwner", label, pos));
        }
    }
}
