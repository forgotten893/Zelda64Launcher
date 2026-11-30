namespace Zelda64.Rom;

/// <summary>Why <see cref="PatchMatcher.Apply"/> failed.</summary>
public enum PatchMatchFailure
{
    None,
    /// <summary>The patch file itself is damaged.</summary>
    PatchCorrupt,
    /// <summary>The patch was made for a different, known ROM.</summary>
    WrongSourceRom,
    /// <summary>The patch was made for a ROM we cannot name.</summary>
    UnknownSourceRom,
    /// <summary>The source matched but applying failed (corrupt actions, bad target CRC).</summary>
    ApplyFailed,
}

/// <summary>Outcome of matching a clean ROM against a patch and applying it.</summary>
public sealed class PatchMatchResult
{
    public bool Success => Failure == PatchMatchFailure.None;
    public PatchMatchFailure Failure { get; init; }

    /// <summary>The patched ROM, always big-endian. Null on failure.</summary>
    public byte[]? Target { get; init; }

    /// <summary>Byte order of the source the patch was made against (the variant of the clean ROM that matched).</summary>
    public ByteOrder PatchSourceOrder { get; init; } = ByteOrder.Unknown;

    /// <summary>Byte order the patch's output came out in, before conversion to big-endian.</summary>
    public ByteOrder PatchTargetOrder { get; init; } = ByteOrder.Unknown;

    /// <summary>True when the patch produced a non-big-endian image that was converted.</summary>
    public bool TargetConverted => PatchTargetOrder is ByteOrder.ByteSwapped or ByteOrder.LittleEndian;

    /// <summary>The ROM the user supplied, identified.</summary>
    public RomIdentification? Supplied { get; init; }

    /// <summary>The ROM the patch expects, if it is catalogued.</summary>
    public KnownRom? ExpectedSource { get; init; }

    /// <summary>Header of the patched (big-endian) ROM, for display; hacks often rename it.</summary>
    public RomHeader? TargetHeader { get; init; }

    /// <summary>False when the output does not start with an N64 header at all (suspicious, but still produced).</summary>
    public bool TargetLooksLikeN64Rom { get; init; }

    /// <summary>Informational notes for the user (byte-order conversions, renamed header...).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>User-facing failure text; null on success.</summary>
    public string? Error { get; init; }

    /// <summary>The underlying patch exception, if any.</summary>
    public BpsException? Exception { get; init; }
}

/// <summary>
/// Applies a BPS patch to the user's clean ROM regardless of the byte order either side was made in.
/// Patches are distributed against .z64, .v64 or .n64 sources; the user should never need to care.
/// </summary>
public static class PatchMatcher
{
    private static readonly ByteOrder[] Orders = [ByteOrder.BigEndian, ByteOrder.ByteSwapped, ByteOrder.LittleEndian];

    public static PatchMatchResult Apply(byte[] cleanRom, BpsPatch patch)
    {
        ArgumentNullException.ThrowIfNull(cleanRom);
        ArgumentNullException.ThrowIfNull(patch);

        RomIdentification supplied = KnownRoms.Identify(cleanRom);
        var expected = KnownRoms.FindByCrc32AnyOrder(patch.SourceCrc32);

        if (!patch.PatchCrcValid)
            return Fail(PatchMatchFailure.PatchCorrupt, supplied, expected?.Rom,
                $"The patch file is corrupt or incomplete (its CRC32 should be {RomHash.Format(patch.PatchCrc32)} but is {RomHash.Format(patch.ActualPatchCrc32)}). Download it again.");

        // Find the byte-order variant of the clean ROM that the patch was made against.
        byte[]? source = null;
        ByteOrder sourceOrder = ByteOrder.Unknown;
        if (supplied.ByteOrder != ByteOrder.Unknown && cleanRom.Length % 4 == 0 && cleanRom.Length == patch.SourceSize)
        {
            byte[] be = supplied.ByteOrder == ByteOrder.BigEndian ? cleanRom : RomByteOrder.ToBigEndian(cleanRom);
            foreach (var order in Orders)
            {
                byte[] variant = order == ByteOrder.BigEndian ? be : RomByteOrder.Convert(be, ByteOrder.BigEndian, order);
                if (RomHash.Crc32(variant) == patch.SourceCrc32)
                {
                    source = variant;
                    sourceOrder = order;
                    break;
                }
            }
        }
        else if (cleanRom.Length == patch.SourceSize && RomHash.Crc32(cleanRom) == patch.SourceCrc32)
        {
            // Not recognisably an N64 image, but it is exactly what the patch wants; use it untouched.
            source = cleanRom;
            sourceOrder = supplied.ByteOrder;
        }

        if (source is null)
            return MismatchFailure(supplied, expected, patch);

        byte[] raw;
        try
        {
            // The source CRC was just verified; skip re-hashing it.
            raw = patch.Apply(source, BpsChecks.PatchCrc | BpsChecks.TargetCrc);
        }
        catch (BpsException ex)
        {
            return Fail(PatchMatchFailure.ApplyFailed, supplied, expected?.Rom, ex.Message, ex);
        }

        var notes = new List<string>();
        if (sourceOrder is ByteOrder.ByteSwapped or ByteOrder.LittleEndian)
            notes.Add($"This patch expects a {RomByteOrder.Describe(sourceOrder)} copy of the same ROM — handled automatically.");

        ByteOrder targetOrder = RomByteOrder.Detect(raw);
        byte[] target = raw;
        if (targetOrder is ByteOrder.ByteSwapped or ByteOrder.LittleEndian && raw.Length % 4 == 0)
        {
            RomByteOrder.ConvertInPlace(target, targetOrder, ByteOrder.BigEndian);
            notes.Add($"The patch produces a {RomByteOrder.Describe(targetOrder)} ROM; it was converted to big-endian (.z64).");
        }

        bool looksLikeRom = targetOrder != ByteOrder.Unknown;
        RomHeader? header = RomHeader.Read(target);
        if (!looksLikeRom)
            notes.Add("Warning: the patched file does not start with an N64 ROM header.");
        else if (header is not null && supplied.Header is not null)
        {
            // Hacks commonly rename the image or change the region letter; that is fine, just worth showing.
            if (header.InternalName != supplied.Header.InternalName || header.GameCode != supplied.Header.GameCode)
                notes.Add($"The patched ROM's header reads {header} (the original was {supplied.Header}).");
            if (header.GameCode.Length == 4 && supplied.Header.GameCode.Length == 4 &&
                !header.GameCode.AsSpan(1, 2).SequenceEqual(supplied.Header.GameCode.AsSpan(1, 2)))
                notes.Add("Note: the patched ROM identifies itself as a different game than the original.");
        }

        return new PatchMatchResult
        {
            Failure = PatchMatchFailure.None,
            Target = target,
            PatchSourceOrder = sourceOrder,
            PatchTargetOrder = targetOrder,
            Supplied = supplied,
            ExpectedSource = expected?.Rom,
            TargetHeader = header,
            TargetLooksLikeN64Rom = looksLikeRom,
            Notes = notes,
        };
    }

    private static PatchMatchResult MismatchFailure(RomIdentification supplied, (KnownRom Rom, ByteOrder Order)? expected, BpsPatch patch)
    {
        string you = supplied.Rom?.Name ?? supplied.Description;
        if (expected is { } e)
        {
            string orderText = e.Order == ByteOrder.BigEndian ? "" : $" ({RomByteOrder.Describe(e.Order)} copy)";
            return Fail(PatchMatchFailure.WrongSourceRom, supplied, e.Rom,
                $"This patch was made for {e.Rom.Name}{orderText}; you supplied {you}.");
        }
        return Fail(PatchMatchFailure.UnknownSourceRom, supplied, null,
            $"This patch's source ROM is unknown (size {patch.SourceSize} bytes, CRC32 {RomHash.Format(patch.SourceCrc32)}); you supplied {you}. " +
            "Check the patch's readme for which ROM version it needs.");
    }

    private static PatchMatchResult Fail(PatchMatchFailure kind, RomIdentification supplied, KnownRom? expected, string message, BpsException? ex = null) =>
        new()
        {
            Failure = kind,
            Supplied = supplied,
            ExpectedSource = expected,
            Error = message,
            Exception = ex,
        };
}
