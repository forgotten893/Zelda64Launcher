namespace Zelda64.Rom.Tests;

public class PatchMatcherTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(@"spaceworld-97\x\sw97_r1_byteswapped.bps", @"spaceworld-97\x\sw97_r1_big_endian.bps")]
    [InlineData(@"missing-link\x\tml_n64_2_0_little_endian.bps", @"missing-link\x\tml_z64_2_0_big_endian.bps")]
    public void NonBigEndianPatch_MatchesBigEndianResult(string otherOrder, string bigEndian)
    {
        var swapped = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(otherOrder)));
        var native = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(bigEndian)));
        byte[] clean = TestData.LoadOrSkip(TestData.OotUsaPath);

        var a = PatchMatcher.Apply(clean, swapped);
        Assert.True(a.Success, a.Error);
        Assert.NotEqual(ByteOrder.BigEndian, a.PatchSourceOrder);
        foreach (var note in a.Notes) output.WriteLine(note);

        var b = PatchMatcher.Apply(clean, native);
        Assert.True(b.Success, b.Error);
        Assert.Equal(ByteOrder.BigEndian, b.PatchSourceOrder);
        Assert.DoesNotContain(b.Notes, n => n.Contains("handled automatically"));

        Assert.Equal(ByteOrder.BigEndian, RomByteOrder.Detect(a.Target));
        Assert.True(a.Target!.AsSpan().SequenceEqual(b.Target), "byte-order variants produced different ROMs");
    }

    [Fact]
    public void ByteSwappedCleanRom_IsAccepted()
    {
        // The user supplies a .v64 copy; the patch was made against .z64.
        var patch = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(@"oot-redux\x\Ocarina of Time Redux.bps")));
        byte[] clean = TestData.LoadOrSkip(TestData.OotUsaPath);
        byte[] v64 = RomByteOrder.Convert(clean, ByteOrder.BigEndian, ByteOrder.ByteSwapped);

        var result = PatchMatcher.Apply(v64, patch);
        Assert.True(result.Success, result.Error);
        Assert.Equal(ByteOrder.BigEndian, result.PatchSourceOrder);
        Assert.Equal(patch.TargetCrc32, RomHash.Crc32(result.Target!));
    }

    [Fact]
    public void OotPatch_OnMajorasMask_NamesBothRoms()
    {
        var patch = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(@"oot-redux\x\Ocarina of Time Redux.bps")));
        var result = PatchMatcher.Apply(TestData.LoadOrSkip(TestData.MmUsaPath), patch);
        Assert.Equal(PatchMatchFailure.WrongSourceRom, result.Failure);
        Assert.Equal("This patch was made for Ocarina of Time (USA) 1.0; you supplied Majora's Mask (USA).", result.Error);
    }

    [Fact]
    public void UnknownSource_Synthetic()
    {
        byte[] source = new byte[4096];
        source[0] = 0x80; source[1] = 0x37; source[2] = 0x12; source[3] = 0x40;
        byte[] target = (byte[])source.Clone();
        target[100] = 1;
        var patch = BpsPatch.Parse(BpsPatch.Create(source, target));

        byte[] other = (byte[])source.Clone();
        other[200] = 9;
        var result = PatchMatcher.Apply(other, patch);
        Assert.Equal(PatchMatchFailure.UnknownSourceRom, result.Failure);
        Assert.Contains($"size 4096 bytes, CRC32 {RomHash.Format(RomHash.Crc32(source))}", result.Error);

        var ok = PatchMatcher.Apply(source, patch);
        Assert.True(ok.Success);
        Assert.Equal(target, ok.Target);
    }

    [Fact]
    public void LittleEndianTargetPatch_IsConvertedToBigEndian()
    {
        // A patch whose source and target are both .n64 must still yield a .z64 result.
        byte[] be = new byte[4096];
        new Random(5).NextBytes(be);
        be[0] = 0x80; be[1] = 0x37; be[2] = 0x12; be[3] = 0x40;
        byte[] beTarget = (byte[])be.Clone();
        beTarget[0x20] = (byte)'X';
        byte[] n64Source = RomByteOrder.Convert(be, ByteOrder.BigEndian, ByteOrder.LittleEndian);
        byte[] n64Target = RomByteOrder.Convert(beTarget, ByteOrder.BigEndian, ByteOrder.LittleEndian);
        var patch = BpsPatch.Parse(BpsPatch.Create(n64Source, n64Target));

        var result = PatchMatcher.Apply(be, patch);
        Assert.True(result.Success, result.Error);
        Assert.Equal(ByteOrder.LittleEndian, result.PatchSourceOrder);
        Assert.Equal(ByteOrder.LittleEndian, result.PatchTargetOrder);
        Assert.True(result.TargetConverted);
        Assert.Equal(beTarget, result.Target);
    }

    /// <summary>Report (not assert) what PatchMatcher says for every downloaded patch against each base ROM.</summary>
    [Fact]
    public void Report_AllDownloadedPatches()
    {
        Assert.SkipUnless(Directory.Exists(TestData.DownloadsDir), $"{TestData.DownloadsDir} not present");
        var bases = TestData.AvailableBaseRoms().ToList();
        Assert.SkipWhen(bases.Count == 0, "No base ROMs present");

        foreach (var path in Directory.EnumerateFiles(TestData.DownloadsDir, "*.bps", SearchOption.AllDirectories).Order())
        {
            var patch = BpsPatch.Load(path);
            string name = Path.GetRelativePath(TestData.DownloadsDir, path);
            // Pick the base of the same game when the patch names it, otherwise show the OoT attempt.
            var expected = KnownRoms.FindByCrc32AnyOrder(patch.SourceCrc32);
            var (baseName, rom) = bases.FirstOrDefault(b => expected is not null &&
                                                            (expected.Value.Rom.Game == Game.Mm) == b.Name.StartsWith("MM"), bases[0]);
            var r = PatchMatcher.Apply(rom, patch);
            string status = r.Success
                ? $"OK ({RomByteOrder.Extension(r.PatchSourceOrder)} source, {RomByteOrder.Extension(r.PatchTargetOrder)} target) header {r.TargetHeader}"
                : $"FAIL {r.Failure}: {r.Error}";
            output.WriteLine($"{name} [{baseName}] => {status}");
            foreach (var note in r.Notes)
                output.WriteLine($"    note: {note}");
        }
    }
}
