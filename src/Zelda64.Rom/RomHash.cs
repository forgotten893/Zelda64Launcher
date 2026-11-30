using System.Security.Cryptography;

namespace Zelda64.Rom;

/// <summary>Checksums used to identify ROMs and validate patches.</summary>
public static class RomHash
{
    /// <summary>Standard CRC-32 (IEEE 802.3 / zlib / BPS polynomial 0xEDB88320, reflected).</summary>
    public static uint Crc32(ReadOnlySpan<byte> data) => System.IO.Hashing.Crc32.HashToUInt32(data);

    /// <summary>SHA-1 as a lowercase hex string.</summary>
    public static string Sha1(ReadOnlySpan<byte> data) => System.Convert.ToHexStringLower(SHA1.HashData(data));

    /// <summary>Formats a CRC-32 the way it is printed everywhere in messages (8 lowercase hex digits).</summary>
    public static string Format(uint crc) => crc.ToString("x8");
}
