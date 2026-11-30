using Zelda64.Rom;

namespace Zelda64.Game;

/// <summary>Result of checking a user's ROM file.</summary>
public sealed record RomCheck(bool Ok, string Message, byte[]? BigEndianRom, string? Sha1);

/// <summary>Loads and verifies the user's ROM and, for a romhack, applies its .bps in memory.</summary>
public static class RomLoader
{
    /// <summary>Reads a ROM in any byte order and checks it is the exact version the game needs (SHA-1).</summary>
    public static RomCheck Verify(GameInfo game, string path)
    {
        if (!File.Exists(path)) return new RomCheck(false, $"File not found: {path}", null, null);
        byte[] raw;
        try { raw = File.ReadAllBytes(path); }
        catch (Exception e) { return new RomCheck(false, $"Can't read the file: {e.Message}", null, null); }
        var order = RomByteOrder.Detect(raw);
        if (order == ByteOrder.Unknown)
            return new RomCheck(false, "This is not an N64 ROM (unknown header). Use a .z64, .n64 or .v64 dump.", null, null);
        byte[] be;
        try { be = RomByteOrder.ToBigEndian(raw); }
        catch (Exception e) { return new RomCheck(false, e.Message, null, null); }
        string sha1 = RomHash.Sha1(be);
        if (sha1 == game.Sha1)
            return new RomCheck(true, $"{game.ShortName} verified ({RomByteOrder.Describe(order)}).", be, sha1);
        var id = KnownRoms.Identify(raw);
        string what = id.Rom != null ? id.Rom.Name : id.Description;
        return new RomCheck(false,
            $"Wrong ROM: this is {what}. {game.ShortName} needs the USA version with SHA-1 {game.Sha1}.", null, sha1);
    }

    /// <summary>Loads the verified ROM for a game, re-checking the hash when the file changed since it was verified.</summary>
    public static RomCheck LoadVerified(GameInfo game, Settings settings, string? overridePath = null)
    {
        string? path = overridePath ?? (settings.Roms.TryGetValue(game.Id, out var v) ? v.Path : null);
        if (path == null) return new RomCheck(false, $"No ROM selected for {game.ShortName}.", null, null);
        var check = Verify(game, path);
        if (check.Ok)
        {
            var fi = new FileInfo(path);
            settings.Roms[game.Id] = new VerifiedRom { Path = Path.GetFullPath(path), Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc, Sha1 = check.Sha1! };
        }
        return check;
    }

    /// <summary>Applies a romhack's .bps to the clean ROM (in memory only). The result is big-endian.</summary>
    public static (byte[]? Rom, string Message) ApplyHack(byte[] cleanBigEndian, string bpsPath)
    {
        BpsPatch patch;
        try { patch = BpsPatch.Load(bpsPath); }
        catch (BpsException e) { return (null, $"The patch file is damaged or not a BPS patch: {e.Message}"); }
        catch (Exception e) { return (null, $"Can't read the patch: {e.Message}"); }
        var r = PatchMatcher.Apply(cleanBigEndian, patch);
        if (!r.Success || r.Target == null) return (null, r.Error ?? "The patch could not be applied.");
        return (r.Target, string.Join(" ", r.Notes));
    }
}
