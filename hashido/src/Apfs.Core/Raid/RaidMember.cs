using System.Globalization;
using System.Text;
using System.Xml;
using Apfs.IO;
using Apfs.Partitions;

namespace Apfs.Raid;

public enum RaidLevel { Stripe, Mirror, Concat }

/// <summary>
/// One partition of an Apple software RAID set, as its header describes it. The header is the last whole 4 KiB of the partition:
/// a signature, the UUIDs of the set and of this member, the bytes used for data, and an XML dictionary. The format is the one of
/// AppleRAID (header version 2, since Mac OS X 10.4).
/// </summary>
public sealed record RaidMember(IBlockDevice Device, Guid Set, Guid Member, string Name, RaidLevel Level, IReadOnlyList<Guid> Members, int Index,
    bool Spare, uint Sequence, long ChunkSize, long ChunkCount)
{
    public const int HeaderSize = 4096;
    private const int TextStart = 152;
    private static readonly byte[] Signature = "AppleRAIDHeader\0"u8.ToArray();

    /// <summary>Bytes of the set that this member holds.</summary>
    public long DataLength => ChunkSize * ChunkCount;

    /// <summary>All members on a disk.</summary>
    public static IEnumerable<RaidMember> Find(IBlockDevice disk, DiskSurvey survey)
    {
        foreach (var p in survey.Raid)
            if (TryRead(new OffsetDevice(disk, p.Offset, p.Length)) is { } member) yield return member;
    }

    /// <summary>The member on this partition, or null if it has no header. A header that makes no sense throws.</summary>
    public static RaidMember? TryRead(IBlockDevice partition)
    {
        long at = partition.Length / HeaderSize * HeaderSize - HeaderSize;
        if (at <= 0) return null;
        var header = new byte[HeaderSize];
        partition.Read(at, header);
        if (!header.AsSpan(0, Signature.Length).SequenceEqual(Signature)) return null;

        var text = header.AsSpan(TextStart);
        int end = text.IndexOf((byte)0);
        var d = Dictionary(text[..(end < 0 ? text.Length : end)].ToArray());
        var level = Text(d, "LevelName").ToLowerInvariant() switch
        {
            "stripe" => RaidLevel.Stripe,
            "mirror" => RaidLevel.Mirror,
            "concat" => RaidLevel.Concat,
            var other => throw new ApfsException(ApfsErrorCode.Unsupported, $"RAID level {other}"),
        };
        var members = d.GetValueOrDefault("AppleRAID-Members") is List<object> list ? list.Select(m => Uuid(m as string)).ToList() : throw Bad("Members");
        var member = new RaidMember(partition, Uuid(Text(d, "SetUUID")), Uuid(Text(d, "MemberUUID")), Text(d, "SetName"), level, members,
            (int)Math.Clamp(Number(d, "MemberIndex", -1), -1, int.MaxValue), Text(d, "MemberType") == "AppleRAID-Spares",
            (uint)Number(d, "SequenceNumber"), Number(d, "ChunkSize"), Number(d, "ChunkCount"));
        if (member.ChunkSize is < 512 or > 1L << 30 || member.ChunkSize % 512 != 0) throw Bad("ChunkSize");
        if (member.ChunkCount <= 0 || member.ChunkCount > at / member.ChunkSize) throw Bad("ChunkCount");
        if (members.Count is 0 or > 256) throw Bad("Members");
        return member;
    }

    private static string Text(Dictionary<string, object> d, string key) => d.GetValueOrDefault("AppleRAID-" + key) as string ?? throw Bad(key);
    private static long Number(Dictionary<string, object> d, string key, long? missing = null) =>
        d.TryGetValue("AppleRAID-" + key, out var v) && v is long n ? n : missing ?? throw Bad(key);
    private static Guid Uuid(string? s) => Guid.TryParse(s, out var g) ? g : throw Bad("UUID");
    private static ApfsException Bad(string what, Exception? inner = null) => new(ApfsErrorCode.Corrupt, $"RAID header: {what}", inner);

    /// <summary>The kernel's own XML: no plist element, numbers in hexadecimal, and repeated values as a reference to the first one.</summary>
    private static Dictionary<string, object> Dictionary(byte[] xml)
    {
        var known = new Dictionary<string, object>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true, IgnoreComments = true };
        try
        {
            using var reader = XmlReader.Create(new StringReader(Encoding.UTF8.GetString(xml)), settings);
            reader.MoveToContent();
            return Value(reader, known, 0) as Dictionary<string, object> ?? throw Bad("dict");
        }
        catch (Exception e) when (e is XmlException or FormatException or OverflowException or InvalidOperationException) { throw Bad(e.Message, e); }
    }

    private static object Value(XmlReader reader, Dictionary<string, object> known, int depth)
    {
        if (reader.NodeType != XmlNodeType.Element || depth > 8) throw Bad("content");
        string name = reader.Name;
        if (name == "reference")
        {
            var target = known.GetValueOrDefault(reader.GetAttribute("IDREF") ?? "") ?? throw Bad("reference");
            reader.Skip();
            return target;
        }
        string? id = reader.GetAttribute("ID");
        object value;
        if (name is "dict" or "array")
        {
            var dictionary = new Dictionary<string, object>(StringComparer.Ordinal);
            var array = new List<object>();
            value = name == "dict" ? dictionary : array;
            if (id is not null) known[id] = value;
            bool empty = reader.IsEmptyElement;
            reader.Read();
            while (!empty && reader.NodeType != XmlNodeType.EndElement)
            {
                if (name == "array") { array.Add(Value(reader, known, depth + 1)); continue; }
                if (reader.Name != "key") throw Bad("key");
                string key = reader.ReadElementContentAsString();
                dictionary[key] = Value(reader, known, depth + 1);
            }
            if (!empty) reader.ReadEndElement();
            return value;
        }
        if (name is "true" or "false") { reader.Skip(); value = name == "true"; }
        else
        {
            string text = reader.ReadElementContentAsString();
            value = name != "integer" ? text : text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) : long.Parse(text, CultureInfo.InvariantCulture);
        }
        if (id is not null) known[id] = value;
        return value;
    }
}
