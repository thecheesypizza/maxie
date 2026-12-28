using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Apfs.Container;
using Apfs.Crypto;
using Apfs.Util;

namespace Apfs.Format;

/// <summary>
/// The keys of a new encrypted volume, laid out as macOS 15 does: the password opens the key-encryption key (PBKDF2), that one opens the
/// volume key (RFC 3394), and both wrapped keys lie in keybags that are themselves encrypted with the IDs of the container and the volume.
/// </summary>
internal sealed class ApfsKeys : IDisposable
{
    private const int Block = 4096;
    /// <summary>Makes guessing slow. macOS measures its own number (about 150 000 on a test machine) and accepts any.</summary>
    private const int Iterations = 600_000;
    private const int MaxHintBytes = 255;

    private readonly byte[] _volumeKey = RandomNumberGenerator.GetBytes(32);
    private readonly Guid _container, _volume;
    private readonly byte[] _keyRecord, _passwordRecord;
    private readonly byte[]? _hint;

    public ApfsKeys(Guid container, Guid volume, string password, string? hint)
    {
        if (password.Length == 0) throw new ArgumentException("An encrypted volume needs a password");
        (_container, _volume) = (container, volume);
        if (Hint(hint) is { } text) _hint = [.. Encoding.UTF8.GetBytes(text)];
        byte[] salt = RandomNumberGenerator.GetBytes(16), kek = RandomNumberGenerator.GetBytes(32), secret = Encoding.UTF8.GetBytes(password);
        byte[] derived = Rfc2898DeriveBytes.Pbkdf2(secret, salt, Iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            _keyRecord = Blob(1, AesKeyWrap.Wrap(kek, _volumeKey));
            _passwordRecord = Blob(2, AesKeyWrap.Wrap(derived, kek), [.. Der(0x84, Number(Iterations)), .. Der(0x85, salt)]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <returns>Null: no hint.</returns>
    /// <exception cref="ArgumentException">Too long.</exception>
    public static string? Hint(string? hint)
    {
        string s = (hint ?? "").Trim();
        if (Encoding.UTF8.GetByteCount(s) > MaxHintBytes || s.Any(char.IsControl)) throw new ArgumentException("This hint is not possible");
        return s.Length == 0 ? null : s;
    }

    /// <summary>For the blocks of the file tree.</summary>
    public VolumeCrypto Crypto() => new((byte[])_volumeKey.Clone(), Block);

    /// <summary>The container's keybag at block <paramref name="at"/>: the volume key, and where the volume's own keybag is.</summary>
    public byte[] ContainerBag(ulong at, ulong xid, ulong volumeBag)
    {
        var place = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(place, volumeBag);
        BinaryPrimitives.WriteUInt64LittleEndian(place.AsSpan(8), 1);
        return Bag(VolumeKeys.ContainerKeybagType, _container, at, xid, [(VolumeKeys.TagVolumeUnlockRecords, place), (VolumeKeys.TagVolumeKey, _keyRecord)]);
    }

    /// <summary>The volume's keybag at block <paramref name="at"/>: what the password opens, and the hint.</summary>
    public byte[] VolumeBag(ulong at, ulong xid)
    {
        List<(ushort, byte[])> entries = [(VolumeKeys.TagVolumeUnlockRecords, _passwordRecord)];
        if (_hint is not null) entries.Add((VolumeKeys.TagPassphraseHint, _hint));
        return Bag(VolumeKeys.VolumeKeybagType, _volume, at, xid, entries);
    }

    private byte[] Bag(uint type, Guid key, ulong at, ulong xid, IReadOnlyList<(ushort Tag, byte[] Data)> entries)
    {
        var b = new byte[Block];
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), xid);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), type);
        int pos = 48;
        foreach (var (tag, data) in entries)
        {
            _volume.TryWriteBytes(b.AsSpan(pos), bigEndian: true, out _);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(pos + 16), tag);
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(pos + 18), (ushort)data.Length);
            data.CopyTo(b, pos + 24);
            pos += (24 + data.Length + 15) & ~15;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(32), 2); // version
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(34), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(36), (uint)(pos - 32));
        BinaryPrimitives.WriteUInt64LittleEndian(b, Fletcher64.Compute(b));
        var id = key.ToByteArray(bigEndian: true);
        using var xts = new AesXts(id, id);
        xts.EncryptUnits(b, at * (Block / AesXts.UnitSize));
        return b;
    }

    /// <summary>A wrapped key with its checksum: SEQUENCE { version, HMAC, salt, { version, volume, kind, wrapped key, ... } }.</summary>
    private byte[] Blob(byte kind, byte[] wrapped, byte[]? more = null)
    {
        byte[] body = Der(0xA3, [.. Der(0x80, [0]), .. Der(0x81, _volume.ToByteArray(bigEndian: true)),
            .. Der(0x82, [0, 0, 0, 0, kind, 0, 0x33, 0x14]), .. Der(0x83, wrapped), .. more ?? []]);
        byte[] salt = RandomNumberGenerator.GetBytes(8);
        byte[] mac = HMACSHA256.HashData(SHA256.HashData([0x01, 0x16, 0x20, 0x17, 0x15, 0x05, .. salt]), body);
        return Der(0x30, [.. Der(0x80, [0]), .. Der(0x81, mac), .. Der(0x82, salt), .. body]);
    }

    private static byte[] Der(byte tag, byte[] value) => value.Length < 0x80
        ? [tag, (byte)value.Length, .. value]
        : [tag, 0x82, (byte)(value.Length >> 8), (byte)value.Length, .. value];

    /// <summary>Big-endian, as short as possible, and never with the sign bit set.</summary>
    private static byte[] Number(uint value)
    {
        var b = new byte[5];
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), value);
        int first = 0;
        while (first < 4 && b[first] == 0 && b[first + 1] < 0x80) first++;
        return b[first..];
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_volumeKey);
}
