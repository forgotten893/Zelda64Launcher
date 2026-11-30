using System.Buffers.Binary;
using System.Text;

namespace Zelda64.Rom;

/// <summary>Which integrity checks <see cref="BpsPatch.Apply(ReadOnlySpan{byte}, BpsChecks)"/> performs.
/// Sizes and bounds are always checked; only the CRCs can be skipped (useful for diagnostics and fuzzing).</summary>
[Flags]
public enum BpsChecks
{
    None = 0,
    PatchCrc = 1,
    SourceCrc = 2,
    TargetCrc = 4,
    All = PatchCrc | SourceCrc | TargetCrc,
}

/// <summary>
/// A parsed BPS patch (byuu/near's format). Layout:
/// "BPS1", varint source-size, varint target-size, varint metadata-size, metadata, actions...,
/// then a 12-byte footer of little-endian CRC-32s: source, target, and the patch itself (over all prior bytes).
/// </summary>
public sealed class BpsPatch
{
    private const int FooterSize = 12;

    /// <summary>Upper bound on declared sizes. N64 images top out at 64 MB; the generous cap keeps a corrupt
    /// header from making us allocate gigabytes before the actions prove the size wrong.</summary>
    public const long MaxSize = 512L * 1024 * 1024;

    private static ReadOnlySpan<byte> Magic => "BPS1"u8;

    private readonly byte[] _data;
    private readonly int _actionsStart;

    private BpsPatch(byte[] data, int actionsStart, long sourceSize, long targetSize, string metadata)
    {
        _data = data;
        _actionsStart = actionsStart;
        SourceSize = sourceSize;
        TargetSize = targetSize;
        Metadata = metadata;

        int footer = data.Length - FooterSize;
        SourceCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(footer));
        TargetCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(footer + 4));
        PatchCrc32 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(footer + 8));
        ActualPatchCrc32 = RomHash.Crc32(data.AsSpan(0, data.Length - 4));
    }

    public long SourceSize { get; }
    public long TargetSize { get; }
    /// <summary>Metadata text (usually empty or XML), decoded as UTF-8.</summary>
    public string Metadata { get; }
    /// <summary>CRC-32 of the source the patch was made against (from the footer).</summary>
    public uint SourceCrc32 { get; }
    /// <summary>CRC-32 the patched output must have (from the footer).</summary>
    public uint TargetCrc32 { get; }
    /// <summary>CRC-32 of the patch file as recorded in its footer.</summary>
    public uint PatchCrc32 { get; }
    /// <summary>CRC-32 actually computed over the patch file (everything but the last 4 bytes).</summary>
    public uint ActualPatchCrc32 { get; }
    /// <summary>True when the patch file is intact.</summary>
    public bool PatchCrcValid => PatchCrc32 == ActualPatchCrc32;
    /// <summary>Total size of the patch file.</summary>
    public int Length => _data.Length;

    /// <summary>Parses the header and footer. Actions are decoded (and validated) by <see cref="Apply(ReadOnlySpan{byte}, BpsChecks)"/>.</summary>
    /// <exception cref="BpsException">Not a BPS file, or the header is truncated or invalid.</exception>
    public static BpsPatch Parse(byte[] patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.Length < Magic.Length || !patch.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new BpsException(BpsError.NotBps, "This file is not a BPS patch (it does not start with \"BPS1\").");

        // Smallest possible patch: magic + three one-byte varints + footer.
        if (patch.Length < Magic.Length + 3 + FooterSize)
            throw new BpsException(BpsError.Truncated, $"The BPS patch is truncated ({patch.Length} bytes is too short to hold a header and footer).");

        int end = patch.Length - FooterSize;
        int pos = Magic.Length;
        ulong sourceSize = ReadHeaderNumber(patch, ref pos, end, "source size");
        ulong targetSize = ReadHeaderNumber(patch, ref pos, end, "target size");
        ulong metadataSize = ReadHeaderNumber(patch, ref pos, end, "metadata size");

        if (sourceSize > MaxSize || targetSize > MaxSize)
            throw new BpsException(BpsError.PatchCorrupt, $"The BPS header declares an implausible size (source {sourceSize} bytes, target {targetSize} bytes); the patch is corrupt.");
        if (metadataSize > (ulong)(end - pos))
            throw new BpsException(BpsError.Truncated, $"The BPS metadata ({metadataSize} bytes) runs past the end of the patch; the file is truncated or corrupt.");

        string metadata = Encoding.UTF8.GetString(patch, pos, (int)metadataSize);
        pos += (int)metadataSize;
        return new BpsPatch(patch, pos, (long)sourceSize, (long)targetSize, metadata);
    }

    /// <summary>Reads and parses a patch file.</summary>
    public static BpsPatch Load(string path) => Parse(File.ReadAllBytes(path));

    /// <summary>Applies the patch, verifying every requested checksum and bounds-checking every action.</summary>
    /// <exception cref="BpsException">Any integrity or structural failure; the message names expected vs actual values.</exception>
    public byte[] Apply(ReadOnlySpan<byte> source, BpsChecks checks = BpsChecks.All)
    {
        if ((checks & BpsChecks.PatchCrc) != 0 && !PatchCrcValid)
            throw new BpsException(BpsError.PatchCorrupt,
                $"The BPS patch file is corrupt or incomplete: its CRC-32 should be {Hex(PatchCrc32)} but is {Hex(ActualPatchCrc32)}. Download it again.");

        if (source.Length != SourceSize)
            throw new BpsException(BpsError.SourceSizeMismatch,
                $"The ROM is the wrong size for this patch: expected {SourceSize} bytes (0x{SourceSize:x}), got {source.Length} bytes (0x{source.Length:x}).");

        if ((checks & BpsChecks.SourceCrc) != 0)
        {
            uint actual = RomHash.Crc32(source);
            if (actual != SourceCrc32)
                throw new BpsException(BpsError.SourceCrcMismatch,
                    $"The ROM is not the one this patch was made for: expected CRC-32 {Hex(SourceCrc32)}, got {Hex(actual)}.");
        }

        byte[] target = new byte[TargetSize];
        ReadOnlySpan<byte> patch = _data;
        int end = _data.Length - FooterSize;
        int pos = _actionsStart;
        long output = 0, sourceRel = 0, targetRel = 0;

        while (pos < end)
        {
            ulong action = ReadActionNumber(patch, ref pos, end);
            int command = (int)(action & 3);
            ulong lengthU = (action >> 2) + 1;
            if (lengthU > (ulong)(TargetSize - output))
                throw OutOfBounds($"an action writes {lengthU} bytes at target offset 0x{output:x}, past the declared target size 0x{TargetSize:x}");
            int length = (int)lengthU;

            switch (command)
            {
                case 0: // SourceRead: copy from the source at the current output offset.
                    if (output + length > source.Length)
                        throw OutOfBounds($"SourceRead of {length} bytes at 0x{output:x} runs past the end of the source (0x{source.Length:x})");
                    source.Slice((int)output, length).CopyTo(target.AsSpan((int)output));
                    break;

                case 1: // TargetRead: literal bytes stored in the patch.
                    if (length > end - pos)
                        throw new BpsException(BpsError.Truncated, $"The BPS patch is truncated or corrupt: a TargetRead of {length} bytes runs past the end of the patch data.");
                    patch.Slice(pos, length).CopyTo(target.AsSpan((int)output));
                    pos += length;
                    break;

                case 2: // SourceCopy: copy from anywhere in the source, cursor moved by a signed delta.
                    sourceRel += ReadSignedOffset(patch, ref pos, end);
                    if (sourceRel < 0 || sourceRel + length > source.Length)
                        throw OutOfBounds($"SourceCopy of {length} bytes from source offset {sourceRel} is outside the source (0x{source.Length:x} bytes)");
                    source.Slice((int)sourceRel, length).CopyTo(target.AsSpan((int)output));
                    sourceRel += length;
                    break;

                default: // TargetCopy: copy already-produced output; may overlap itself (run-length style).
                    targetRel += ReadSignedOffset(patch, ref pos, end);
                    if (targetRel < 0 || targetRel >= output)
                        throw OutOfBounds($"TargetCopy reads from target offset {targetRel}, which has not been written yet (output is at 0x{output:x})");
                    TargetCopy(target, (int)targetRel, (int)output, length);
                    targetRel += length;
                    break;
            }
            output += length;
        }

        if (output != TargetSize)
            throw new BpsException(BpsError.TargetSizeMismatch,
                $"The BPS patch produced {output} bytes (0x{output:x}) but declares a target of {TargetSize} bytes (0x{TargetSize:x}); the patch is corrupt.");

        if ((checks & BpsChecks.TargetCrc) != 0)
        {
            uint actual = RomHash.Crc32(target);
            if (actual != TargetCrc32)
                throw new BpsException(BpsError.TargetCrcMismatch,
                    $"The patched ROM failed verification: expected CRC-32 {Hex(TargetCrc32)}, got {Hex(actual)}.");
        }
        return target;
    }

    /// <summary>
    /// Creates a BPS patch turning <paramref name="source"/> into <paramref name="target"/>. A simple linear
    /// encoder: SourceRead for runs that match at the same offset, overlapping TargetCopy for runs of a repeated
    /// byte, TargetRead for everything else. Not size-optimal, but always correct.
    /// </summary>
    public static byte[] Create(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target, string metadata = "")
    {
        const int MinSourceRun = 4;   // shorter matches cost more as separate actions than as literals
        const int MinRepeatRun = 8;

        var writer = new BpsWriter(source.Length, target.Length, metadata);
        int i = 0, literalStart = -1;

        void FlushLiteral(BpsWriter w, ReadOnlySpan<byte> t, int upTo)
        {
            if (literalStart >= 0)
            {
                w.TargetRead(t[literalStart..upTo]);
                literalStart = -1;
            }
        }

        while (i < target.Length)
        {
            if (i < source.Length)
            {
                int match = source[i..].CommonPrefixLength(target[i..]);
                if (match >= MinSourceRun)
                {
                    FlushLiteral(writer, target, i);
                    writer.SourceRead(match);
                    i += match;
                    continue;
                }
            }

            if (i > 0)
            {
                // Count how far the previous byte keeps repeating; copying from i-1 overlaps the output.
                int rest = target[i..].IndexOfAnyExcept(target[i - 1]);
                int repeat = rest < 0 ? target.Length - i : rest;
                if (repeat >= MinRepeatRun)
                {
                    FlushLiteral(writer, target, i);
                    writer.TargetCopy(i - 1, repeat);
                    i += repeat;
                    continue;
                }
            }

            if (literalStart < 0) literalStart = i;
            i++;
        }
        FlushLiteral(writer, target, i);
        return writer.Finish(RomHash.Crc32(source), RomHash.Crc32(target));
    }

    private static void TargetCopy(byte[] target, int from, int to, int length)
    {
        // Byte-by-byte semantics, done in chunks no longer than the distance so each block copy never overlaps
        // itself; this repeats patterns exactly like the naive loop but runs at memcpy speed.
        int distance = to - from;
        while (length > 0)
        {
            int chunk = Math.Min(length, distance);
            Buffer.BlockCopy(target, from, target, to, chunk);
            from += chunk;
            to += chunk;
            length -= chunk;
        }
    }

    private static ulong ReadHeaderNumber(byte[] patch, ref int pos, int end, string what)
    {
        if (!TryReadNumber(patch, ref pos, end, out ulong value, out bool overflow))
            throw overflow
                ? new BpsException(BpsError.PatchCorrupt, $"The BPS header's {what} is not a valid number; the patch is corrupt.")
                : new BpsException(BpsError.Truncated, $"The BPS patch is truncated: it ends inside the header ({what}).");
        return value;
    }

    private static ulong ReadActionNumber(ReadOnlySpan<byte> patch, ref int pos, int end)
    {
        if (!TryReadNumber(patch, ref pos, end, out ulong value, out bool overflow))
            throw overflow
                ? new BpsException(BpsError.PatchCorrupt, "The BPS patch contains an invalid number in its action stream; the patch is corrupt.")
                : new BpsException(BpsError.Truncated, "The BPS patch is truncated or corrupt: an action runs past the end of the patch data.");
        return value;
    }

    private static long ReadSignedOffset(ReadOnlySpan<byte> patch, ref int pos, int end)
    {
        ulong raw = ReadActionNumber(patch, ref pos, end);
        // Low bit is the sign; any magnitude beyond MaxSize is necessarily out of bounds, and capping it here
        // keeps the cursor arithmetic far away from long overflow.
        ulong magnitude = Math.Min(raw >> 1, (ulong)MaxSize * 2);
        return (raw & 1) != 0 ? -(long)magnitude : (long)magnitude;
    }

    /// <summary>BPS varint: 7 bits per byte, high bit terminates, and each continuation adds the shift
    /// (so encodings are unique). Returns false on truncation or on values that cannot fit in 64 bits.</summary>
    private static bool TryReadNumber(ReadOnlySpan<byte> data, ref int pos, int end, out ulong value, out bool overflow)
    {
        ulong result = 0, shift = 1;
        overflow = false;
        for (int n = 0; ; n++)
        {
            if (pos >= end)
            {
                value = 0;
                return false;
            }
            if (n >= 9) // 9 * 7 = 63 bits; anything longer is not a value a real patch could contain
            {
                overflow = true;
                value = 0;
                return false;
            }
            byte x = data[pos++];
            result += (ulong)(x & 0x7f) * shift;
            if ((x & 0x80) != 0)
                break;
            shift <<= 7;
            result += shift;
        }
        value = result;
        return true;
    }

    private static BpsException OutOfBounds(string detail) =>
        new(BpsError.OutOfBounds, $"The BPS patch is corrupt: {detail}.");

    private static string Hex(uint value) => "0x" + RomHash.Format(value);
}

/// <summary>Low-level BPS encoder: append actions, then <see cref="Finish"/> writes the footer.
/// Offsets passed to the copy actions are absolute; the writer converts them to BPS's signed relative deltas.</summary>
public sealed class BpsWriter
{
    private readonly MemoryStream _stream;
    private long _sourceRel, _targetRel, _output;
    private readonly long _targetSize;
    private bool _finished;

    public BpsWriter(long sourceSize, long targetSize, string metadata = "")
    {
        _stream = new MemoryStream();
        _targetSize = targetSize;
        _stream.Write("BPS1"u8);
        byte[] meta = Encoding.UTF8.GetBytes(metadata ?? "");
        WriteNumber((ulong)sourceSize);
        WriteNumber((ulong)targetSize);
        WriteNumber((ulong)meta.Length);
        _stream.Write(meta);
    }

    /// <summary>Bytes of output produced so far.</summary>
    public long OutputOffset => _output;

    /// <summary>Copies <paramref name="length"/> source bytes at the current output offset.</summary>
    public void SourceRead(int length)
    {
        WriteAction(0, length);
        _output += length;
    }

    /// <summary>Stores literal bytes in the patch.</summary>
    public void TargetRead(ReadOnlySpan<byte> bytes)
    {
        WriteAction(1, bytes.Length);
        _stream.Write(bytes);
        _output += bytes.Length;
    }

    /// <summary>Copies <paramref name="length"/> bytes from absolute source offset <paramref name="sourceOffset"/>.</summary>
    public void SourceCopy(long sourceOffset, int length)
    {
        WriteAction(2, length);
        WriteSigned(sourceOffset - _sourceRel);
        _sourceRel = sourceOffset + length;
        _output += length;
    }

    /// <summary>Copies <paramref name="length"/> bytes from absolute target offset <paramref name="targetOffset"/>
    /// (must be before the current output offset; the ranges may overlap).</summary>
    public void TargetCopy(long targetOffset, int length)
    {
        WriteAction(3, length);
        WriteSigned(targetOffset - _targetRel);
        _targetRel = targetOffset + length;
        _output += length;
    }

    /// <summary>Writes the footer and returns the complete patch.</summary>
    public byte[] Finish(uint sourceCrc, uint targetCrc)
    {
        EnsureOpen();
        if (_output != _targetSize)
            throw new InvalidOperationException($"The actions produce {_output} bytes but the target size is {_targetSize}.");
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crc, sourceCrc);
        _stream.Write(crc);
        BinaryPrimitives.WriteUInt32LittleEndian(crc, targetCrc);
        _stream.Write(crc);
        uint patchCrc = RomHash.Crc32(_stream.GetBuffer().AsSpan(0, (int)_stream.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(crc, patchCrc);
        _stream.Write(crc);
        _finished = true;
        return _stream.ToArray();
    }

    private void EnsureOpen()
    {
        if (_finished)
            throw new InvalidOperationException("The patch has already been finished.");
    }

    private void WriteAction(int command, int length)
    {
        EnsureOpen();
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        WriteNumber(((ulong)(length - 1) << 2) | (uint)command);
    }

    private void WriteSigned(long delta) =>
        WriteNumber(((ulong)Math.Abs(delta) << 1) | (delta < 0 ? 1UL : 0UL));

    private void WriteNumber(ulong value)
    {
        while (true)
        {
            byte x = (byte)(value & 0x7f);
            value >>= 7;
            if (value == 0)
            {
                _stream.WriteByte((byte)(0x80 | x));
                return;
            }
            _stream.WriteByte(x);
            value--;
        }
    }
}
