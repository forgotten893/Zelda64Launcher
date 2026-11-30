using System.Collections.Concurrent;

namespace Zelda64.Rom.Tests;

/// <summary>
/// Locations of real ROMs and patches on the maintainer's PC. They are never copied into the repository;
/// tests that need them skip when they are missing.
/// </summary>
internal static class TestData
{
    public const string BaseDir = @"F:\Rom Hacks\_base";
    public const string DownloadsDir = @"F:\Rom Hacks\_downloads";
    public const string PrePatchedDir = @"F:\Rom Hacks\Zelda";

    public static readonly string OotUsaPath = Path.Combine(BaseDir, "Legend of Zelda, The - Ocarina of Time (USA).z64");
    public static readonly string MmUsaPath = Path.Combine(BaseDir, "Legend of Zelda, The - Majora's Mask (USA).z64");
    public const string OotEuropeV64Path = @"F:\Users\user\Downloads\Roms\Legend of Zelda, The - Ocarina of Time (Europe) (En,Fr,De).n64";
    public const string MqDebugPath = @"F:\PC Ports\Ships of Harkinian MQ\Legend of Zelda, The - Ocarina of Time - Master Quest (USA) (Debug) (GameCube).z64";

    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();
    private static readonly Lazy<Dictionary<uint, string>> PrePatchedIndex = new(BuildPrePatchedIndex);

    /// <summary>Reads a file (cached, since the base ROMs are used by many tests) or skips the test.</summary>
    public static byte[] LoadOrSkip(string path)
    {
        Assert.SkipUnless(File.Exists(path), $"Test file not present: {path}");
        return Cache.GetOrAdd(path, File.ReadAllBytes);
    }

    /// <summary>Reads a file without caching (for large one-off files) or skips the test.</summary>
    public static byte[] ReadOrSkip(string path)
    {
        Assert.SkipUnless(File.Exists(path), $"Test file not present: {path}");
        return File.ReadAllBytes(path);
    }

    public static string Downloads(string relative) => Path.Combine(DownloadsDir, relative);

    /// <summary>The base ROMs that exist locally, big-endian.</summary>
    public static IEnumerable<(string Name, byte[] Rom)> AvailableBaseRoms()
    {
        if (File.Exists(OotUsaPath)) yield return ("OoT USA 1.0", LoadOrSkip(OotUsaPath));
        if (File.Exists(MmUsaPath)) yield return ("MM USA", LoadOrSkip(MmUsaPath));
    }

    /// <summary>
    /// Finds a pre-patched ROM under <see cref="PrePatchedDir"/> by CRC-32. The folder is scanned once; each ROM is
    /// indexed by the CRC of the file as stored and of its big-endian form, so either kind of patch target matches.
    /// </summary>
    public static string? FindPrePatched(uint crc) => PrePatchedIndex.Value.GetValueOrDefault(crc);

    public static IReadOnlyDictionary<uint, string> AllPrePatched => PrePatchedIndex.Value;

    private static Dictionary<uint, string> BuildPrePatchedIndex()
    {
        var index = new Dictionary<uint, string>();
        if (!Directory.Exists(PrePatchedDir))
            return index;
        foreach (var path in Directory.EnumerateFiles(PrePatchedDir, "*.*", SearchOption.AllDirectories))
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".z64" or ".n64" or ".v64"))
                continue;
            byte[] data = File.ReadAllBytes(path);
            index.TryAdd(RomHash.Crc32(data), path);
            var order = RomByteOrder.Detect(data);
            if (order is ByteOrder.ByteSwapped or ByteOrder.LittleEndian)
                index.TryAdd(RomHash.Crc32(RomByteOrder.ToBigEndian(data)), path);
        }
        return index;
    }

    /// <summary>The local base ROM (big-endian) whose CRC matches, or null.</summary>
    public static byte[]? BaseRomWithCrc(uint crc)
    {
        // The local base files are the verified retail dumps, so their catalogue CRCs can stand in for hashing.
        if (crc == KnownRoms.OotUsa10.Crc32 && File.Exists(OotUsaPath)) return LoadOrSkip(OotUsaPath);
        if (crc == KnownRoms.MmUsa.Crc32 && File.Exists(MmUsaPath)) return LoadOrSkip(MmUsaPath);
        return null;
    }
}
