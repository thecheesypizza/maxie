using Apfs.IO;

namespace Apfs.Raid;

/// <summary>
/// An Apple software RAID set, put together from the members that are connected. It reads like one disk and can't write. A mirror needs
/// one up-to-date member, the other levels need all of them.
/// </summary>
public sealed class RaidSet
{
    private RaidSet(IReadOnlyList<RaidMember> all, RaidMember?[] active)
    {
        (All, Active) = (all, active);
        Current = active.First(m => m is not null)!;
    }

    /// <summary>Every member that was found, also spares and outdated ones.</summary>
    public IReadOnlyList<RaidMember> All { get; }
    /// <summary>The members in the order of the set; null where one is missing or outdated.</summary>
    public IReadOnlyList<RaidMember?> Active { get; }
    private RaidMember Current { get; }

    public Guid Id => Current.Set;
    public string Name => Current.Name;
    public RaidLevel Level => Current.Level;
    public int Missing => Active.Count(m => m is null);
    public bool Usable => Level == RaidLevel.Mirror || Missing == 0;

    /// <summary>
    /// The sets of these members. The newest header decides, because macOS raises the sequence number of the members that are left when
    /// one fails: a member with a lower number has old data. A set can be a member of another set (a stripe of mirrors, for example);
    /// then only the outer one is returned.
    /// </summary>
    public static IReadOnlyList<RaidSet> Assemble(IEnumerable<RaidMember> found)
    {
        var result = new List<RaidSet>();
        var members = found.ToList();
        for (int depth = 0; members.Count > 0 && depth < 4; depth++)
        {
            var inner = new List<RaidMember>();
            foreach (var group in members.GroupBy(m => m.Set))
            {
                if (Build([.. group]) is not { } set) continue;
                if (set.Usable && RaidMember.TryRead(set.Open()) is { } outer && outer.Set != set.Id) inner.Add(outer);
                else result.Add(set);
            }
            members = inner;
        }
        return result;
    }

    private static RaidSet? Build(List<RaidMember> all)
    {
        var usable = all.Where(m => !m.Spare).ToList();
        if (usable.Count == 0) return null;
        uint newest = usable.Max(m => m.Sequence);
        usable.RemoveAll(m => m.Sequence != newest);
        var first = usable[0];
        var active = new RaidMember?[first.Members.Count];
        foreach (var m in usable)
        {
            if (m.Level != first.Level || m.ChunkSize != first.ChunkSize || !m.Members.SequenceEqual(first.Members)
                || (m.Level != RaidLevel.Concat && m.ChunkCount != first.ChunkCount))
                throw new ApfsException(ApfsErrorCode.Corrupt, "RAID: members contradict each other");
            // The list of the set decides on the order. Two disks with the same member are a copy: which one is right can't be told
            int at = first.Members.ToList().IndexOf(m.Member);
            if (at < 0) continue;
            if (active[at] is not null) throw new ApfsException(ApfsErrorCode.Corrupt, "RAID: the same member is connected twice");
            active[at] = m;
        }
        return active.All(m => m is null) ? null : new RaidSet(all, active);
    }

    /// <summary>The set as one disk. It doesn't own the devices of its members.</summary>
    public IBlockDevice Open()
    {
        if (!Usable) throw new ApfsException(ApfsErrorCode.NotFound, $"RAID: {Missing} of {Active.Count} members missing");
        return new RaidDevice(Level, [.. Active.Where(m => m is not null).Select(m => m!)]);
    }

    private sealed class RaidDevice : IBlockDevice
    {
        private readonly RaidLevel _level;
        private readonly RaidMember[] _members;
        private readonly long _chunk;

        public RaidDevice(RaidLevel level, RaidMember[] members)
        {
            (_level, _members, _chunk) = (level, members, members[0].ChunkSize);
            Length = level == RaidLevel.Mirror ? members[0].DataLength : members.Sum(m => m.DataLength);
            SectorSize = members.Max(m => m.Device.SectorSize);
        }

        public long Length { get; }
        public int SectorSize { get; }
        public void Dispose() { }

        public void Read(long offset, Span<byte> buffer)
        {
            if (offset < 0 || offset > Length - buffer.Length)
                throw ApfsException.Corrupt(CoreText.T("Io.ReadOutsidePartition", offset, buffer.Length));
            switch (_level)
            {
                case RaidLevel.Mirror: ReadMirror(offset, buffer); break;
                case RaidLevel.Concat: ReadConcat(offset, buffer); break;
                default: ReadStripe(offset, buffer); break;
            }
        }

        private void ReadMirror(long offset, Span<byte> buffer)
        {
            for (int i = 0; ; i++)
            {
                try { _members[i].Device.Read(offset, buffer); return; }
                catch (Exception e) when (i < _members.Length - 1 && e is IOException or ApfsException { Code: ApfsErrorCode.IoError or ApfsErrorCode.NotFound }) { }
            }
        }

        private void ReadConcat(long offset, Span<byte> buffer)
        {
            foreach (var m in _members)
            {
                if (buffer.IsEmpty) return;
                if (offset >= m.DataLength) { offset -= m.DataLength; continue; }
                int n = (int)Math.Min(buffer.Length, m.DataLength - offset);
                m.Device.Read(offset, buffer[..n]);
                buffer = buffer[n..];
                offset = 0;
            }
        }

        private void ReadStripe(long offset, Span<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                long chunk = offset / _chunk, within = offset % _chunk;
                int n = (int)Math.Min(buffer.Length, _chunk - within);
                _members[chunk % _members.Length].Device.Read(chunk / _members.Length * _chunk + within, buffer[..n]);
                buffer = buffer[n..];
                offset += n;
            }
        }
    }
}
