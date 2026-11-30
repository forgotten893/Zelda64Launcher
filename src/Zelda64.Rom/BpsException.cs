namespace Zelda64.Rom;

/// <summary>Why a BPS patch could not be parsed or applied.</summary>
public enum BpsError
{
    /// <summary>The file does not start with the "BPS1" magic.</summary>
    NotBps,
    /// <summary>The file ends before its header, actions or footer are complete.</summary>
    Truncated,
    /// <summary>The patch's own CRC-32 does not match, or its contents are structurally invalid.</summary>
    PatchCorrupt,
    /// <summary>The supplied source has a different size than the patch was made for.</summary>
    SourceSizeMismatch,
    /// <summary>The supplied source has a different CRC-32 than the patch was made for.</summary>
    SourceCrcMismatch,
    /// <summary>An action would read or write outside the source, target or patch.</summary>
    OutOfBounds,
    /// <summary>The actions did not produce exactly the declared number of target bytes.</summary>
    TargetSizeMismatch,
    /// <summary>The produced target does not have the CRC-32 recorded in the footer.</summary>
    TargetCrcMismatch,
}

/// <summary>Thrown for every failure while parsing or applying a BPS patch; corrupt input never surfaces as
/// IndexOutOfRangeException or similar, so callers can show <see cref="Exception.Message"/> to the user.</summary>
public sealed class BpsException : Exception
{
    public BpsException(BpsError kind, string message) : base(message) => Kind = kind;

    public BpsError Kind { get; }
}
