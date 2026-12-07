using System.Security.Cryptography;
using System.Text;

namespace FrogPlug.Core;

public static class DirectProfile
{
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("frogplug:vless:direct:v1");

    public static Guid UserUuid(Guid regularUuid)
    {
        Span<byte> input = stackalloc byte[16 + Purpose.Length];
        regularUuid.TryWriteBytes(input[..16]);
        Purpose.CopyTo(input[16..]);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        // Guid(ReadOnlySpan<byte>) reads the first three UUID fields as little-endian.
        // The version nibble rendered in the third UUID group therefore lives in byte 7,
        // not byte 6. Setting byte 6 produced version-0 UUIDs that some clients reject.
        hash[7] = (byte)((hash[7] & 0x0f) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash[..16]);
    }

    public static string UserEmail(int userId) => $"u{userId}-direct";
}
