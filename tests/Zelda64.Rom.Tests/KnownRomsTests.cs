namespace Zelda64.Rom.Tests;

public class KnownRomsTests
{
    [Fact]
    public void Catalogue_IsConsistent()
    {
        Assert.Equal(2, KnownRoms.All.Count(r => r.Supported));
        Assert.Equal(KnownRoms.All.Count, KnownRoms.All.Select(r => r.Crc32).Distinct().Count());
        Assert.Equal(KnownRoms.All.Count, KnownRoms.All.Select(r => r.Sha1).Distinct().Count());
        Assert.All(KnownRoms.All, r => Assert.Matches("^[0-9a-f]{40}$", r.Sha1));
    }

    [Theory]
    // Dawn & Dusk ships one patch per version; the CRCs its patches expect agree with the catalogue.
    [InlineData(0xd423e8b0u, "Ocarina of Time (Japan) 1.0")]
    [InlineData(0x26e73887u, "Ocarina of Time (Japan) 1.1")]
    [InlineData(0x2b2721bau, "Ocarina of Time (Japan) 1.2")]
    [InlineData(0x3fd2151eu, "Ocarina of Time (USA) 1.1")]
    [InlineData(0x32120c23u, "Ocarina of Time (USA) 1.2")]
    public void FindByCrc32_CrossCheckedVersions(uint crc, string name) =>
        Assert.Equal(name, KnownRoms.FindByCrc32(crc)?.Name);

    [Fact]
    public void Identify_OotUsa()
    {
        var id = KnownRoms.Identify(TestData.LoadOrSkip(TestData.OotUsaPath));
        Assert.Same(KnownRoms.OotUsa10, id.Rom);
        Assert.True(id.IsSupported);
        Assert.Equal(ByteOrder.BigEndian, id.ByteOrder);
        Assert.Equal("THE LEGEND OF ZELDA", id.Header!.InternalName);
        Assert.Equal("CZLE", id.Header.GameCode);
        Assert.Equal(0, id.Header.Revision);
    }

    [Fact]
    public void Identify_MmUsa()
    {
        var id = KnownRoms.Identify(TestData.LoadOrSkip(TestData.MmUsaPath));
        Assert.Same(KnownRoms.MmUsa, id.Rom);
        Assert.True(id.IsSupported);
        Assert.Equal("NZSE", id.Header!.GameCode);
    }

    [Fact]
    public void Identify_ByteSwappedEurope_IsKnownButUnsupported()
    {
        var id = KnownRoms.Identify(TestData.LoadOrSkip(TestData.OotEuropeV64Path));
        Assert.Equal(ByteOrder.ByteSwapped, id.ByteOrder);
        Assert.Equal("Ocarina of Time (Europe) 1.0", id.Rom?.Name);
        Assert.False(id.IsSupported);
        Assert.Equal(0x946fd0f7u, id.Crc32);
        Assert.Equal("NZLP", id.Header!.GameCode);
    }

    [Fact]
    public void Identify_MqDebug_IsKnownButUnsupported()
    {
        var id = KnownRoms.Identify(TestData.LoadOrSkip(TestData.MqDebugPath));
        Assert.Equal("Ocarina of Time Master Quest (GameCube) (Debug)", id.Rom?.Name);
        Assert.False(id.IsSupported);
    }

    [Fact]
    public void Identify_UnknownImage_DescribesHeader()
    {
        byte[] rom = new byte[0x1000];
        rom[0] = 0x80; rom[1] = 0x37; rom[2] = 0x12; rom[3] = 0x40;
        "MY HACK"u8.CopyTo(rom.AsSpan(0x20));
        "NABE"u8.CopyTo(rom.AsSpan(0x3B));
        rom[0x3F] = 3;

        var id = KnownRoms.Identify(rom);
        Assert.Null(id.Rom);
        Assert.Contains("\"MY HACK\"", id.Description);
        Assert.Contains("NABE rev 3", id.Description);
        Assert.Contains(RomHash.Format(id.Crc32), id.Description);
    }
}
