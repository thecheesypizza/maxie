using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Apfs.Crypto;

/// <summary>RFC 3394 AES anahtar açma. Bütünlük değeri (0xA6A6A6A6A6A6A6A6) tutmazsa null döner: yanlış parola veya bozuk veri.</summary>
public static class AesKeyWrap
{
    private const ulong DefaultIv = 0xA6A6A6A6A6A6A6A6;

    /// <summary>RFC 3394 wrapping, the reverse of <see cref="Unwrap"/>.</summary>
    public static byte[] Wrap(ReadOnlySpan<byte> kek, ReadOnlySpan<byte> key)
    {
        if (key.Length < 16 || key.Length % 8 != 0) throw new ArgumentException("The key must be 16, 24, ... bytes", nameof(key));
        int n = key.Length / 8;
        ulong a = DefaultIv;
        var wrapped = new byte[key.Length + 8];
        key.CopyTo(wrapped.AsSpan(8));
        using var aes = Aes.Create();
        aes.Key = kek.ToArray();
        Span<byte> b = stackalloc byte[16];
        for (int j = 0; j < 6; j++)
        {
            for (int i = 1; i <= n; i++)
            {
                BinaryPrimitives.WriteUInt64BigEndian(b, a);
                wrapped.AsSpan(i * 8, 8).CopyTo(b[8..]);
                aes.EncryptEcb(b, b, PaddingMode.None);
                a = BinaryPrimitives.ReadUInt64BigEndian(b) ^ (ulong)(n * j + i);
                b[8..].CopyTo(wrapped.AsSpan(i * 8, 8));
            }
        }
        b.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(wrapped, a);
        return wrapped;
    }

    public static byte[]? Unwrap(ReadOnlySpan<byte> kek, ReadOnlySpan<byte> wrapped)
    {
        if (kek.Length is not (16 or 24 or 32) || wrapped.Length < 24 || wrapped.Length % 8 != 0) return null;
        int n = wrapped.Length / 8 - 1;
        ulong a = BinaryPrimitives.ReadUInt64BigEndian(wrapped);
        var r = wrapped[8..].ToArray();
        using var aes = Aes.Create();
        aes.Key = kek.ToArray();
        Span<byte> b = stackalloc byte[16];
        for (int j = 5; j >= 0; j--)
        {
            for (int i = n; i >= 1; i--)
            {
                ulong t = (ulong)(n * j + i);
                BinaryPrimitives.WriteUInt64BigEndian(b, a ^ t);
                r.AsSpan((i - 1) * 8, 8).CopyTo(b[8..]);
                aes.DecryptEcb(b, b, PaddingMode.None);
                a = BinaryPrimitives.ReadUInt64BigEndian(b);
                b[8..].CopyTo(r.AsSpan((i - 1) * 8, 8));
            }
        }
        b.Clear();
        if (a != DefaultIv)
        {
            CryptographicOperations.ZeroMemory(r);
            return null;
        }
        return r;
    }
}
