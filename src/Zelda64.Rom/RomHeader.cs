using System.Buffers.Binary;
using System.Text;

namespace Zelda64.Rom;

/// <summary>The interesting fields of the 0x40-byte N64 cartridge header (big-endian image).</summary>
/// <param name="InternalName">Image name at 0x20 (20 bytes, space/NUL padded, trimmed here).</param>
/// <param name="GameCode">Four characters at 0x3B: media type, two-letter game id, region (e.g. "CZLE").</param>
/// <param name="Revision">Version byte at 0x3F.</param>
/// <param name="Crc1">First IPL3 checksum word at 0x10.</param>
/// <param name="Crc2">Second IPL3 checksum word at 0x14.</param>
public sealed record RomHeader(string InternalName, string GameCode, byte Revision, uint Crc1, uint Crc2)
{
    public const int Size = 0x40;

    /// <summary>Reads the header of a big-endian image, or returns null if the data is too short.</summary>
    public static RomHeader? Read(ReadOnlySpan<byte> bigEndian)
    {
        if (bigEndian.Length < Size)
            return null;
        return new RomHeader(
            Ascii(bigEndian.Slice(0x20, 20)),
            Ascii(bigEndian.Slice(0x3B, 4)),
            bigEndian[0x3F],
            BinaryPrimitives.ReadUInt32BigEndian(bigEndian[0x10..]),
            BinaryPrimitives.ReadUInt32BigEndian(bigEndian[0x14..]));
    }

    /// <summary>Region letter (last char of the game code) as a display name.</summary>
    public string RegionName => GameCode.Length == 4 ? GameCode[3] switch
    {
        'E' => "USA",
        'J' => "Japan",
        'P' => "Europe",
        'D' => "Germany",
        'F' => "France",
        'S' => "Spain",
        'I' => "Italy",
        'U' => "Australia",
        'C' => "China",
        _ => $"region '{GameCode[3]}'",
    } : "unknown region";

    public override string ToString() => $"\"{InternalName}\" ({GameCode} rev {Revision})";

    // Headers are nominally ASCII but hacks put anything there; map non-printables to '?' so the
    // result is always safe to show in a UI.
    private static string Ascii(ReadOnlySpan<byte> bytes)
    {
        var sb = new StringBuilder(bytes.Length);
        foreach (byte b in bytes)
            sb.Append(b is >= 0x20 and < 0x7F ? (char)b : b == 0 ? ' ' : '?');
        return sb.ToString().Trim();
    }
}
