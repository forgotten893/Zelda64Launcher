using System.Buffers.Binary;

namespace Zelda64.Rom;

/// <summary>Nintendo's Yaz0 LZ77 variant, used for most files in both games' ROMs.</summary>
public static class Yaz0
{
    private const int HeaderSize = 0x10;

    /// <summary>Upper bound on the declared size, so a corrupt header cannot trigger a huge allocation.</summary>
    public const int MaxDecompressedSize = 64 * 1024 * 1024;

    /// <summary>True if the data starts with the "Yaz0" magic.</summary>
    public static bool IsYaz0(ReadOnlySpan<byte> src) => src.Length >= 4 && src[..4].SequenceEqual("Yaz0"u8);

    /// <summary>Uncompressed size from the header (big-endian at +4).</summary>
    public static int GetDecompressedSize(ReadOnlySpan<byte> src)
    {
        if (src.Length < HeaderSize || !IsYaz0(src))
            throw new InvalidDataException("Not Yaz0 data (missing \"Yaz0\" header).");
        uint size = BinaryPrimitives.ReadUInt32BigEndian(src[4..]);
        if (size > MaxDecompressedSize)
            throw new InvalidDataException($"Yaz0 header declares an implausible size ({size} bytes).");
        return (int)size;
    }

    /// <summary>Decompresses a Yaz0 stream. Every read and back-reference is bounds-checked.</summary>
    /// <exception cref="InvalidDataException">Missing header, truncated stream or invalid back-reference.</exception>
    public static byte[] Decompress(ReadOnlySpan<byte> src)
    {
        int size = GetDecompressedSize(src);
        byte[] dst = new byte[size];
        int s = HeaderSize, d = 0;

        while (d < size)
        {
            if (s >= src.Length) throw Truncated();
            byte code = src[s++];

            // Each code byte describes eight chunks, MSB first: 1 = literal byte, 0 = back-reference.
            for (int bit = 7; bit >= 0 && d < size; bit--)
            {
                if ((code & (1 << bit)) != 0)
                {
                    if (s >= src.Length) throw Truncated();
                    dst[d++] = src[s++];
                    continue;
                }

                if (s + 1 >= src.Length) throw Truncated();
                int b1 = src[s++], b2 = src[s++];
                int distance = (((b1 & 0x0F) << 8) | b2) + 1;
                int length = b1 >> 4;
                if (length == 0)
                {
                    // Long form: a third byte extends the length to 0x12..0x111.
                    if (s >= src.Length) throw Truncated();
                    length = src[s++] + 0x12;
                }
                else
                {
                    length += 2;
                }

                int from = d - distance;
                if (from < 0)
                    throw new InvalidDataException($"Corrupt Yaz0 data: back-reference {distance} bytes before output offset 0x{d:x}.");
                if (length > size - d)
                    throw new InvalidDataException($"Corrupt Yaz0 data: back-reference of {length} bytes at 0x{d:x} overruns the declared size 0x{size:x}.");

                // Overlapping copies are how Yaz0 encodes runs, so this must be a forward byte loop.
                for (int i = 0; i < length; i++)
                    dst[d++] = dst[from + i];
            }
        }
        return dst;
    }

    private static InvalidDataException Truncated() => new("Corrupt Yaz0 data: the stream ends before the declared size is reached.");
}
