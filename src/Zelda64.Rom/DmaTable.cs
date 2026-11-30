using System.Buffers.Binary;

namespace Zelda64.Rom;

/// <summary>One entry of the "dmadata" file table: where a file lives in virtual ROM space and physically.</summary>
/// <param name="Index">Position in the table.</param>
/// <param name="VromStart">Start in virtual (uncompressed) ROM space.</param>
/// <param name="VromEnd">End (exclusive) in virtual ROM space.</param>
/// <param name="RomStart">Physical start in the ROM, or 0xFFFFFFFF if the file was stripped.</param>
/// <param name="RomEnd">Physical end of the compressed data, or 0 if stored uncompressed.</param>
public readonly record struct DmaEntry(int Index, uint VromStart, uint VromEnd, uint RomStart, uint RomEnd)
{
    /// <summary>Stripped from the ROM (the retail games remove some debug files this way).</summary>
    public bool IsAbsent => RomStart == 0xFFFFFFFF;

    /// <summary>Stored Yaz0-compressed between RomStart and RomEnd.</summary>
    public bool IsCompressed => !IsAbsent && RomEnd != 0;

    /// <summary>Uncompressed size.</summary>
    public uint Size => VromEnd - VromStart;

    /// <summary>Bytes the file occupies physically in the ROM.</summary>
    public uint RomSize => IsAbsent ? 0 : IsCompressed ? RomEnd - RomStart : Size;
}

/// <summary>The OoT/MM file table ("dmadata"), which maps every file in the ROM.</summary>
public sealed class DmaTable
{
    private const int EntrySize = 16;

    /// <summary>The first entry is always makerom (the 0x1060-byte header + IPL3), stored uncompressed at 0.</summary>
    private static ReadOnlySpan<byte> Signature =>
        [0, 0, 0, 0, 0, 0, 0x10, 0x60, 0, 0, 0, 0, 0, 0, 0, 0];

    private DmaTable(int offset, DmaEntry[] entries)
    {
        Offset = offset;
        Entries = entries;
    }

    /// <summary>ROM offset of the table (OoT USA 1.0: 0x7430, MM USA: 0x1A500).</summary>
    public int Offset { get; }

    public IReadOnlyList<DmaEntry> Entries { get; }

    /// <summary>Locates and parses the table in a big-endian ROM, or returns null if none is found.</summary>
    public static DmaTable? Find(byte[] bigEndianRom)
    {
        ArgumentNullException.ThrowIfNull(bigEndianRom);
        return FindCanonical(bigEndianRom) ?? FindGeneric(bigEndianRom);
    }

    /// <summary>Fast path: retail ROMs (and most hacks) keep the 0x1060-byte makerom.</summary>
    private static DmaTable? FindCanonical(byte[] bigEndianRom)
    {
        ReadOnlySpan<byte> rom = bigEndianRom;
        int start = 0;
        while (true)
        {
            int hit = rom[start..].IndexOf(Signature);
            if (hit < 0)
                return null;
            int offset = start + hit;

            // The signature is mostly zeros, so confirm with the second entry: boot starts right after makerom.
            if (offset % 4 == 0 && offset + 2 * EntrySize <= rom.Length &&
                BinaryPrimitives.ReadUInt32BigEndian(rom[(offset + EntrySize)..]) == 0x1060)
            {
                var table = TryParse(bigEndianRom, offset);
                if (table is not null)
                    return table;
            }
            start = offset + 1;
        }
    }

    /// <summary>
    /// Slow path for decomp-built hacks whose makerom/IPL3 has a different size (e.g. 0x1070): look for
    /// makerom {0, X, 0, 0} followed by boot {X, _, X, 0} and a third entry describing the table itself.
    /// </summary>
    private static DmaTable? FindGeneric(byte[] rom)
    {
        uint Word(int o) => BinaryPrimitives.ReadUInt32BigEndian(rom.AsSpan(o));
        for (int offset = 0; offset + 3 * EntrySize <= rom.Length; offset += 4)
        {
            if (Word(offset) != 0 || Word(offset + 8) != 0 || Word(offset + 12) != 0)
                continue;
            uint makeromEnd = Word(offset + 4);
            if (makeromEnd is < 0x1000 or >= 0x10000)
                continue;
            if (Word(offset + 16) != makeromEnd || Word(offset + 24) != makeromEnd)
                continue;
            // Entry 2 is dmadata itself, which both starts and is stored at the table's own offset.
            if (Word(offset + 32) != offset || Word(offset + 40) != offset)
                continue;
            var table = TryParse(rom, offset);
            if (table is not null)
                return table;
        }
        return null;
    }

    /// <summary>Parses the table at a known offset.</summary>
    /// <exception cref="InvalidDataException">The data at that offset is not a plausible table.</exception>
    public static DmaTable Parse(byte[] bigEndianRom, int offset) =>
        TryParse(bigEndianRom, offset) ?? throw new InvalidDataException($"No valid DMA table at offset 0x{offset:x}.");

    private static DmaTable? TryParse(byte[] rom, int offset)
    {
        var entries = new List<DmaEntry>();
        for (int pos = offset; pos + EntrySize <= rom.Length; pos += EntrySize)
        {
            var span = rom.AsSpan(pos, EntrySize);
            uint vs = BinaryPrimitives.ReadUInt32BigEndian(span);
            uint ve = BinaryPrimitives.ReadUInt32BigEndian(span[4..]);
            uint rs = BinaryPrimitives.ReadUInt32BigEndian(span[8..]);
            uint re = BinaryPrimitives.ReadUInt32BigEndian(span[12..]);

            if (vs == 0 && ve == 0 && rs == 0 && re == 0)
                break; // terminator
            if (ve < vs)
                return null; // not a real table (or badly corrupt)
            entries.Add(new DmaEntry(entries.Count, vs, ve, rs, re));
        }
        // A real table has dozens of entries; a lone match is just coincidental bytes.
        return entries.Count >= 2 ? new DmaTable(offset, entries.ToArray()) : null;
    }

    /// <summary>Returns a file's contents, decompressing Yaz0 if needed.</summary>
    /// <exception cref="InvalidOperationException">The file is absent from this ROM.</exception>
    /// <exception cref="InvalidDataException">The entry points outside the ROM or the data is corrupt.</exception>
    public static byte[] ReadFile(byte[] rom, DmaEntry entry)
    {
        ArgumentNullException.ThrowIfNull(rom);
        if (entry.IsAbsent)
            throw new InvalidOperationException($"DMA file {entry.Index} is not present in this ROM.");

        long start = entry.RomStart, length = entry.RomSize;
        if (start + length > rom.Length)
            throw new InvalidDataException($"DMA file {entry.Index} (0x{start:x}..0x{start + length:x}) lies outside the ROM (0x{rom.Length:x} bytes).");

        var data = rom.AsSpan((int)start, (int)length);
        if (!entry.IsCompressed)
            return data.ToArray();
        if (!Yaz0.IsYaz0(data))
            throw new InvalidDataException($"DMA file {entry.Index} uses an unsupported compression format (magic \"{Magic(data)}\"); only Yaz0 is supported.");
        return Yaz0.Decompress(data);
    }

    private static string Magic(ReadOnlySpan<byte> data)
    {
        var chars = new char[Math.Min(4, data.Length)];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = data[i] is >= 0x20 and < 0x7F ? (char)data[i] : '?';
        return new string(chars);
    }
}
