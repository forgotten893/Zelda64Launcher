using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Zelda64.Rom;

/// <summary>On-disk byte order of an N64 ROM image, named after the usual file extensions.</summary>
public enum ByteOrder
{
    /// <summary>Native cartridge order (.z64): first word 80 37 12 40.</summary>
    BigEndian,
    /// <summary>Every 16-bit halfword swapped (.v64, Doctor V64 dumps): 37 80 40 12.</summary>
    ByteSwapped,
    /// <summary>Every 32-bit word reversed (.n64): 40 12 37 80.</summary>
    LittleEndian,
    /// <summary>The first word is not a recognised N64 PI header.</summary>
    Unknown,
}

/// <summary>Detects and converts between the three N64 ROM byte orders.</summary>
public static class RomByteOrder
{
    /// <summary>
    /// Detects the byte order from the first four bytes (the PI BSD domain configuration word, 0x80371240 on
    /// virtually every retail cartridge). Falls back to the position of the 0x80 byte, because a few dumps and
    /// homebrew images use other PI timing values but always keep 0x80 as the most significant byte.
    /// </summary>
    public static ByteOrder Detect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
            return ByteOrder.Unknown;

        uint w = BinaryPrimitives.ReadUInt32BigEndian(data);
        switch (w)
        {
            case 0x80371240: return ByteOrder.BigEndian;
            case 0x37804012: return ByteOrder.ByteSwapped;
            case 0x40123780: return ByteOrder.LittleEndian;
        }

        // Fallback heuristic: exactly one of the candidate positions holds the 0x80 marker.
        bool be = data[0] == 0x80, v64 = data[1] == 0x80, n64 = data[3] == 0x80;
        if (be && !v64 && !n64) return ByteOrder.BigEndian;
        if (v64 && !be && !n64) return ByteOrder.ByteSwapped;
        if (n64 && !be && !v64) return ByteOrder.LittleEndian;
        return ByteOrder.Unknown;
    }

    /// <summary>Returns a new big-endian (.z64) copy of <paramref name="data"/>, whatever its current order.</summary>
    /// <exception cref="ArgumentException">The byte order is unknown, or the length is not word aligned.</exception>
    public static byte[] ToBigEndian(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ByteOrder order = Detect(data);
        if (order == ByteOrder.Unknown)
            throw new ArgumentException("The data does not start with a recognised N64 ROM header, so its byte order cannot be determined.", nameof(data));
        return Convert(data, order, ByteOrder.BigEndian);
    }

    /// <summary>Returns a new array holding <paramref name="data"/> converted from one byte order to another.</summary>
    /// <exception cref="ArgumentException">An order is Unknown, or the length is not a multiple of the word size.</exception>
    public static byte[] Convert(byte[] data, ByteOrder from, ByteOrder to)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] copy = (byte[])data.Clone();
        ConvertInPlace(copy, from, to);
        return copy;
    }

    /// <summary>Converts <paramref name="data"/> in place. Real ROMs are always a multiple of 4 bytes, so a ragged
    /// tail is rejected rather than padded: silently padding would change the image's size and checksum.</summary>
    public static void ConvertInPlace(Span<byte> data, ByteOrder from, ByteOrder to)
    {
        if (from == ByteOrder.Unknown || to == ByteOrder.Unknown)
            throw new ArgumentException("Cannot convert from or to an unknown byte order.");
        if (from == to)
            return;

        // Both swaps are their own inverse, and v64 <-> n64 is the composition of the two, so every
        // conversion is expressed as "to big-endian" followed by "from big-endian".
        bool needsWord = from == ByteOrder.LittleEndian || to == ByteOrder.LittleEndian;
        int unit = needsWord ? 4 : 2;
        if (data.Length % unit != 0)
            throw new ArgumentException($"Cannot convert {from} to {to}: the data length ({data.Length} bytes) is not a multiple of {unit}. A valid N64 ROM is always word aligned; the file is probably truncated or not a ROM.");

        SwapFromBigEndian(data, from);  // from -> big-endian (each swap is an involution)
        SwapFromBigEndian(data, to);    // big-endian -> to
    }

    /// <summary>Usual file extension (with dot) for a byte order.</summary>
    public static string Extension(ByteOrder order) => order switch
    {
        ByteOrder.BigEndian => ".z64",
        ByteOrder.ByteSwapped => ".v64",
        ByteOrder.LittleEndian => ".n64",
        _ => ".bin",
    };

    /// <summary>Human-readable description used in user-facing messages.</summary>
    public static string Describe(ByteOrder order) => order switch
    {
        ByteOrder.BigEndian => "big-endian (.z64)",
        ByteOrder.ByteSwapped => "byte-swapped (.v64)",
        ByteOrder.LittleEndian => "little-endian (.n64)",
        _ => "unknown byte order",
    };

    private static void SwapFromBigEndian(Span<byte> data, ByteOrder order)
    {
        // BinaryPrimitives.ReverseEndianness over spans is vectorised, which keeps a 64 MB image well under 50 ms.
        switch (order)
        {
            case ByteOrder.ByteSwapped:
                var halves = MemoryMarshal.Cast<byte, ushort>(data);
                BinaryPrimitives.ReverseEndianness(halves, halves);
                break;
            case ByteOrder.LittleEndian:
                var words = MemoryMarshal.Cast<byte, uint>(data);
                BinaryPrimitives.ReverseEndianness(words, words);
                break;
        }
    }
}
