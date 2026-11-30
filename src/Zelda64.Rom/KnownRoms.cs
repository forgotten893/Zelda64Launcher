namespace Zelda64.Rom;

/// <summary>Which game a ROM image belongs to.</summary>
public enum Game
{
    Oot,
    Mm,
}

/// <summary>A catalogued retail (or well-known debug) ROM image.</summary>
/// <param name="Game">Ocarina of Time or Majora's Mask.</param>
/// <param name="Name">Display name, e.g. "Ocarina of Time (USA) 1.0".</param>
/// <param name="Sha1">SHA-1 of the big-endian image, lowercase hex.</param>
/// <param name="Crc32">CRC-32 of the big-endian image.</param>
/// <param name="Size">Image size in bytes.</param>
/// <param name="Supported">True if the players can run this exact image.</param>
/// <param name="GameCode">Header game code at 0x3B (e.g. "CZLE"), or null if not known from a source.</param>
/// <param name="Revision">Header revision byte at 0x3F, or null if not known.</param>
public sealed record KnownRom(Game Game, string Name, string Sha1, uint Crc32, long Size, bool Supported, string? GameCode, byte? Revision)
{
    /// <summary>CRC-32 of the byte-swapped (.v64) image, where we could compute it from a verified dump.
    /// Lets error messages name the ROM a patch expects even when the patch was made against a .v64 copy.</summary>
    public uint? Crc32ByteSwapped { get; init; }

    /// <summary>CRC-32 of the little-endian (.n64) image, where computed from a verified dump.</summary>
    public uint? Crc32LittleEndian { get; init; }

    public override string ToString() => Name;
}

/// <summary>Result of <see cref="KnownRoms.Identify"/>.</summary>
/// <param name="Rom">The catalogue entry, or null if the image is not a known dump.</param>
/// <param name="ByteOrder">Byte order the image was supplied in.</param>
/// <param name="Header">Header of the big-endian image (null if too short).</param>
/// <param name="Crc32">CRC-32 of the big-endian image.</param>
/// <param name="Sha1">SHA-1 of the big-endian image.</param>
/// <param name="Size">Image size in bytes.</param>
/// <param name="Description">Display text: the entry's name, or a description built from the header.</param>
public sealed record RomIdentification(KnownRom? Rom, ByteOrder ByteOrder, RomHeader? Header, uint Crc32, string Sha1, long Size, string Description)
{
    public bool IsKnown => Rom is not null;
    public bool IsSupported => Rom?.Supported == true;
}

/// <summary>
/// Catalogue of known Zelda 64 dumps. Only the two versions the players are built for are Supported; the rest
/// exist so error messages can tell the user exactly which version they have (or a patch wants).
/// </summary>
/// <remarks>
/// Sources (all big-endian .z64 checksums):
/// [N] No-Intro N64 DAT as mirrored by libretro-database (metadat/no-intro/Nintendo - Nintendo 64.dat), which
///     carries CRC32/MD5/SHA1 per image.
/// [O] zeldaret/oot README version table and baseroms/*/checksum*.md5 (MD5s agree with [N] for every OoT entry).
/// [M] zeldaret/mm baseroms (n64-us, n64-jp-1.1; MD5s agree with [N]).
/// [L] Computed on the maintainer's PC from a dump whose SHA-1/MD5 matches [N] or [O].
/// [D] CRC32s that the Dawn &amp; Dusk v2 patches (one per version, named after it) expect as their source;
///     these independently agree with [N] for OoT J1.0/1.1/1.2 and U1.1/1.2.
/// Game codes come from the No-Intro serial field; revision bytes follow the No-Intro "Rev N" naming (the
/// header byte at 0x3F equals N for N64 releases) and are left null for GameCube/iQue builds, where we have no source.
/// </remarks>
public static class KnownRoms
{
    private const long Size32M = 32 * 1024 * 1024;
    private const long Size64M = 64 * 1024 * 1024;

    public static IReadOnlyList<KnownRom> All { get; } =
    [
        // --- Ocarina of Time, N64 cartridges ---
        new(Game.Oot, "Ocarina of Time (USA) 1.0", "ad69c91157f6705e8ab06c79fe08aad47bb57ba7", 0xcd16c529, Size32M, true, "CZLE", 0) // [N][O][L]
        { Crc32ByteSwapped = 0xec95702d, Crc32LittleEndian = 0xeccb4a46 },                                                          // [L]
        new(Game.Oot, "Ocarina of Time (USA) 1.1", "d3ecb253776cd847a5aa63d859d8c89a2f37b364", 0x3fd2151e, Size32M, false, "CZLE", 1), // [N][O][D]
        new(Game.Oot, "Ocarina of Time (USA) 1.2", "41b3bdc48d98c48529219919015a1af22f5057c2", 0x32120c23, Size32M, false, "CZLE", 2), // [N][O][D]
        new(Game.Oot, "Ocarina of Time (Japan) 1.0", "c892bbda3993e66bd0d56a10ecd30b1ee612210f", 0xd423e8b0, Size32M, false, "CZLJ", 0), // [N][O][D]
        new(Game.Oot, "Ocarina of Time (Japan) 1.1", "dbfc81f655187dc6fefd93fa6798face770d579d", 0x26e73887, Size32M, false, "CZLJ", 1), // [N][O][D]
        new(Game.Oot, "Ocarina of Time (Japan) 1.2", "fa5f5942b27480d60243c2d52c0e93e26b9e6b86", 0x2b2721ba, Size32M, false, "CZLJ", 2), // [N][O][D]
        new(Game.Oot, "Ocarina of Time (Europe) 1.0", "328a1f1beba30ce5e178f031662019eb32c5f3b5", 0x946fd0f7, Size32M, false, "NZLP", 0) // [N][O][L]
        { Crc32ByteSwapped = 0x9852a62f, Crc32LittleEndian = 0x34336b85 },                                                            // [L]
        new(Game.Oot, "Ocarina of Time (Europe) 1.1", "cfbb98d392e4a9d39da8285d10cbef3974c2f012", 0xa108f6e3, Size32M, false, "NZLP", 1), // [N][O]

        // --- Ocarina of Time, GameCube releases (N64 images extracted from the discs) ---
        new(Game.Oot, "Ocarina of Time (USA) (GameCube)", "b82710ba2bd3b4c6ee8aa1a7e9acf787dfc72e9b", 0x346de3ae, Size32M, false, "CZLE", null), // [N][O]
        new(Game.Oot, "Ocarina of Time Master Quest (USA) (GameCube)", "8b5d13aac69bfbf989861cfdc50b1d840945fc1d", 0xc744c4db, Size32M, false, "CZLE", null), // [N][O]
        new(Game.Oot, "Ocarina of Time (Japan) (GameCube)", "0769c84615422d60f16925cd859593cdfa597f84", 0x1c6ce8cb, Size32M, false, "CZLJ", null), // [N][O]
        new(Game.Oot, "Ocarina of Time Ura (Master Quest) (Japan) (GameCube)", "dd14e143c4275861fe93ea79d0c02e36ae8c6c2f", 0x122ff261, Size32M, false, "CZLJ", null), // [N][O]
        new(Game.Oot, "Ocarina of Time (Japan) (GameCube Collector's Edition)", "2ce2d1a9f0534c9cd9fa04ea5317b80da21e5e73", 0x8c5b90c1, Size32M, false, "CZLJ", null), // [N][O]
        new(Game.Oot, "Ocarina of Time (Europe) (GameCube)", "0227d7c0074f2d0ac935631990da8ec5914597b4", 0x3fbd519f, Size32M, false, "NZLP", null), // [N][O]
        new(Game.Oot, "Ocarina of Time Master Quest (Europe) (GameCube)", "f46239439f59a2a594ef83cf68ef65043b1bffe2", 0x832d6449, Size32M, false, "NZLP", null), // [N][O]
        new(Game.Oot, "Ocarina of Time (China) (iQue)", "1015d0f3af34b89149bfd773580bbc66466af54e", 0xf45c5532, 29868032, false, null, null), // [N][O]

        // --- Master Quest debug builds (64 MB) ---
        // No-Intro's dump of the PAL MQ debug disc.
        new(Game.Oot, "Ocarina of Time Master Quest (Europe) (GameCube) (Debug)", "cfecfdc58d650e71a200c81f033de4e6d617a9f6", 0xa1d34e08, Size64M, false, "NZLP", null), // [N]
        // The widely circulated debug image used by Ship of Harkinian; its MD5 8ca71e87de4ce5e9f6ec916202a623e9 is
        // one of the four zeldaret/oot accepts for gc-eu-mq-dbg. Header reads NZLE rev 15. [O][L]
        new(Game.Oot, "Ocarina of Time Master Quest (GameCube) (Debug)", "50bebedad9e0f10746a52b07239e47fa6c284d03", 0x62f92704, Size64M, false, "NZLE", 15)
        { Crc32ByteSwapped = 0x2ee3e247, Crc32LittleEndian = 0x0fa436ba },

        // --- Majora's Mask ---
        new(Game.Mm, "Majora's Mask (USA)", "d6133ace5afaa0882cf214cf88daba39e266c078", 0xb428d8a7, Size32M, true, "NZSE", 0) // [N][M][L]
        { Crc32ByteSwapped = 0x3ee3f2d1, Crc32LittleEndian = 0x185fd6b2 },                                                     // [L]
        new(Game.Mm, "Majora's Mask (Japan) 1.0", "5fb2301aacbf85278af30dca3e4194ad48599e36", 0x0d33e1db, Size32M, false, "NZSJ", 0), // [N]
        new(Game.Mm, "Majora's Mask (Japan) 1.1", "41fdb879ab422ec158b4eafea69087f255ea8589", 0x356c2e19, Size32M, false, "NZSJ", 1), // [N][M]
        new(Game.Mm, "Majora's Mask (Europe) 1.0", "c04599cdafee1c84a7af9a71df68f139179ada84", 0x9ead1608, Size32M, false, "NZSP", 0), // [N]
        new(Game.Mm, "Majora's Mask (Europe) 1.1", "bb4e4757d10727c7584c59c1f2e5f44196e9c293", 0xe2e6823d, Size32M, false, "NZSP", 1), // [N]
        new(Game.Mm, "Majora's Mask (USA) (GameCube)", "9743aa026e9269b339eb0e3044cd5830a440c1fd", 0xb008458f, Size32M, false, "NZSE", null), // [N]
        new(Game.Mm, "Majora's Mask (Europe) (GameCube)", "a849a65e56d57d4dd98b550524150f898df90a9f", 0x12836e19, Size32M, false, "NZSP", null), // [N]
        new(Game.Mm, "Majora's Mask (Japan) (GameCube)", "1438fd501e3e5b25461770af88c02ab1e41d3a7e", 0xb9bf76df, Size32M, false, "NZSJ", null), // [N]
    ];

    /// <summary>The supported Ocarina of Time image (USA 1.0).</summary>
    public static KnownRom OotUsa10 => All[0];

    /// <summary>The supported Majora's Mask image (USA).</summary>
    public static KnownRom MmUsa => All.First(r => r.Game == Game.Mm && r.Supported);

    /// <summary>Finds an entry by the CRC-32 of its big-endian image.</summary>
    public static KnownRom? FindByCrc32(uint crc) => All.FirstOrDefault(r => r.Crc32 == crc);

    /// <summary>Finds an entry by SHA-1 (case-insensitive hex) of its big-endian image.</summary>
    public static KnownRom? FindBySha1(string sha1) =>
        All.FirstOrDefault(r => string.Equals(r.Sha1, sha1, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Finds an entry whose image, in any byte order we have a checksum for, has this CRC-32. Used to name the
    /// source a patch expects from its footer alone.
    /// </summary>
    public static (KnownRom Rom, ByteOrder Order)? FindByCrc32AnyOrder(uint crc)
    {
        foreach (var r in All)
        {
            if (r.Crc32 == crc) return (r, ByteOrder.BigEndian);
            if (r.Crc32ByteSwapped == crc) return (r, ByteOrder.ByteSwapped);
            if (r.Crc32LittleEndian == crc) return (r, ByteOrder.LittleEndian);
        }
        return null;
    }

    /// <summary>Identifies an image supplied in any byte order.</summary>
    public static RomIdentification Identify(byte[] anyOrder)
    {
        ArgumentNullException.ThrowIfNull(anyOrder);
        ByteOrder order = RomByteOrder.Detect(anyOrder);

        // Convert only when we can; an unknown or ragged image is hashed as-is so the user still gets numbers.
        byte[] be = anyOrder;
        if (order is ByteOrder.ByteSwapped or ByteOrder.LittleEndian && anyOrder.Length % 4 == 0)
            be = RomByteOrder.Convert(anyOrder, order, ByteOrder.BigEndian);

        uint crc = RomHash.Crc32(be);
        string sha1 = RomHash.Sha1(be);
        RomHeader? header = RomHeader.Read(be);

        // SHA-1 is authoritative; it is checked first so a CRC collision can never misidentify an image.
        KnownRom? rom = FindBySha1(sha1);
        string description = rom?.Name ?? DescribeUnknown(header, be.Length, crc);
        return new RomIdentification(rom, order, header, crc, sha1, be.Length, description);
    }

    /// <summary>Builds a display description for an image that is not in the catalogue.</summary>
    public static string DescribeUnknown(RomHeader? header, long size, uint crc)
    {
        string sizeText = size % (1024 * 1024) == 0 ? $"{size / (1024 * 1024)} MB" : $"{size} bytes";
        if (header is null)
            return $"an unrecognised file ({sizeText}, CRC32 {RomHash.Format(crc)})";
        string name = header.InternalName.Length > 0 ? header.InternalName : "(no name)";
        return $"an unrecognised ROM \"{name}\" ({header.GameCode} rev {header.Revision}, {sizeText}, CRC32 {RomHash.Format(crc)})";
    }
}
