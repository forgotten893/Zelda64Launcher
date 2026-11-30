using System.Diagnostics;

namespace Zelda64.Rom.Tests;

/// <summary>Applies the real hack patches on this PC. Outputs stay in memory; nothing is written to disk.</summary>
public class BpsRealPatchTests(ITestOutputHelper output)
{
    public static TheoryData<string> KnownPairs =>
    [
        @"oot-redux\x\Ocarina of Time Redux.bps",
        @"mm-redux\x\Majora's Mask Redux.bps",
        @"masked-quest\x\MajoraP.bps",
        @"missing-link\x\tml_z64_2_0_big_endian.bps",
        @"pumkin-tower\x\PumkinPatch1.1.1.bps",
        @"spaceworld-97\x\sw97_r1_big_endian.bps",
        @"ultimate-trial\ultimate_trial_v1.2.3_n64.bps",
        @"dont-leave-us\Don't_Leave_Us.bps",
        @"child-quest\x\Child Quest v3.0.1\Child Quest v3.0.1.bps",
        @"sealed-palace\x\The Sealed Palace (U) (V1.3).bps",
        @"new-master-quest\x\New Master Quest\oot-nmq-v3.0.1-normal-eng.bps",
        @"master-of-time-revisited\x\Master of Time Revisited v1.4.2.bps",
        @"dawn-dusk\x\DawnDusk_v2_U_1.0.bps",
    ];

    [Theory]
    [MemberData(nameof(KnownPairs))]
    public void KnownPatch_MatchesPrePatchedRom(string relative)
    {
        var patch = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(relative)));
        Assert.True(patch.PatchCrcValid);
        byte[]? clean = TestData.BaseRomWithCrc(patch.SourceCrc32);
        Assert.SkipWhen(clean is null, $"No local base ROM has CRC32 {RomHash.Format(patch.SourceCrc32)}");

        var sw = Stopwatch.StartNew();
        byte[] target = patch.Apply(clean);
        sw.Stop();
        output.WriteLine($"{relative}: {patch.Length:N0}-byte patch -> {target.Length:N0} bytes in {sw.ElapsedMilliseconds} ms");

        Assert.Equal(patch.TargetSize, target.Length);
        Assert.Equal(patch.TargetCrc32, RomHash.Crc32(target));

        string? prePatched = TestData.FindPrePatched(patch.TargetCrc32);
        Assert.SkipWhen(prePatched is null && TestData.AllPrePatched.Count == 0, "No pre-patched ROMs present to compare against.");
        Assert.NotNull(prePatched);
        output.WriteLine($"  matches pre-patched {prePatched}");
        Assert.True(File.ReadAllBytes(prePatched).AsSpan().SequenceEqual(target), "patched output differs from the pre-patched ROM");
    }

    [Fact]
    public void EveryDownloadedPatch_ProducesItsFooterCrc()
    {
        Assert.SkipUnless(Directory.Exists(TestData.DownloadsDir), $"{TestData.DownloadsDir} not present");
        int applied = 0;
        foreach (var path in Directory.EnumerateFiles(TestData.DownloadsDir, "*.bps", SearchOption.AllDirectories).Order())
        {
            string name = Path.GetRelativePath(TestData.DownloadsDir, path);
            var patch = BpsPatch.Parse(File.ReadAllBytes(path));
            Assert.True(patch.PatchCrcValid, $"{name}: patch CRC invalid");
            // Patches made against a .v64/.n64 copy of a base ROM are applied through PatchMatcher.
            var expected = KnownRoms.FindByCrc32AnyOrder(patch.SourceCrc32);
            byte[]? clean = expected is { } e ? TestData.BaseRomWithCrc(e.Rom.Crc32) : null;
            if (clean is null)
            {
                output.WriteLine($"SKIP  {name}: source CRC32 {RomHash.Format(patch.SourceCrc32)} ({expected?.Rom.Name ?? "unknown"}) not available locally");
                continue;
            }
            byte[] target;
            if (expected!.Value.Order == ByteOrder.BigEndian)
            {
                target = patch.Apply(clean); // throws on any mismatch, including the target CRC
                Assert.Equal(patch.TargetCrc32, RomHash.Crc32(target));
            }
            else
            {
                var result = PatchMatcher.Apply(clean, patch);
                Assert.True(result.Success, $"{name}: {result.Error}");
                target = result.Target!;
            }
            string? pre = TestData.FindPrePatched(patch.TargetCrc32) ?? TestData.FindPrePatched(RomHash.Crc32(target));
            output.WriteLine($"OK    {name}: {RomByteOrder.Extension(expected.Value.Order)} source -> {target.Length / (1024 * 1024)} MB, CRC32 {RomHash.Format(patch.TargetCrc32)}{(pre is null ? "" : " = " + Path.GetFileName(pre))}");
            if (pre is not null && expected.Value.Order != ByteOrder.BigEndian)
                Assert.True(RomByteOrder.ToBigEndian(File.ReadAllBytes(pre)).AsSpan().SequenceEqual(target), $"{name}: differs from {pre}");
            applied++;
        }
        Assert.SkipWhen(applied == 0 && !TestData.AvailableBaseRoms().Any(), "No base ROMs present");
        Assert.True(applied > 0, "no patch matched a local base ROM");
    }

    [Fact]
    public void Apply_32MBPatch_IsFast()
    {
        var patch = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(@"ultimate-trial\ultimate_trial_v1.2.3_n64.bps")));
        byte[]? clean = TestData.BaseRomWithCrc(patch.SourceCrc32);
        Assert.SkipWhen(clean is null, "Base ROM not present");
        patch.Apply(clean); // warm up
        var sw = Stopwatch.StartNew();
        patch.Apply(clean);
        sw.Stop();
        output.WriteLine($"{patch.Length:N0}-byte patch applied in {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void WrongRom_DawnDuskJapan11_OnUsa()
    {
        var patch = BpsPatch.Parse(TestData.ReadOrSkip(TestData.Downloads(@"dawn-dusk\x\DawnDusk_v2_J_1.1.bps")));
        byte[] usa = TestData.LoadOrSkip(TestData.OotUsaPath);

        var ex = Assert.Throws<BpsException>(() => patch.Apply(usa));
        Assert.Equal(BpsError.SourceCrcMismatch, ex.Kind);
        Assert.Contains("26e73887", ex.Message);

        var result = PatchMatcher.Apply(usa, patch);
        Assert.False(result.Success);
        Assert.Equal(PatchMatchFailure.WrongSourceRom, result.Failure);
        Assert.Equal("This patch was made for Ocarina of Time (Japan) 1.1; you supplied Ocarina of Time (USA) 1.0.", result.Error);
        output.WriteLine(result.Error!);
    }

    [Fact]
    public void RealPatch_FlippedByte_IsCorrupt()
    {
        byte[] bytes = TestData.ReadOrSkip(TestData.Downloads(@"mm-redux\x\Majora's Mask Redux.bps"));
        bytes[bytes.Length / 2] ^= 0x10;
        var patch = BpsPatch.Parse(bytes);
        Assert.False(patch.PatchCrcValid);
        var ex = Assert.Throws<BpsException>(() => patch.Apply([]));
        Assert.Equal(BpsError.PatchCorrupt, ex.Kind);
        output.WriteLine(ex.Message);
    }

    [Fact]
    public void RealPatch_Truncated()
    {
        byte[] bytes = TestData.ReadOrSkip(TestData.Downloads(@"mm-redux\x\Majora's Mask Redux.bps"));
        foreach (int length in new[] { 3, 8, 100, bytes.Length / 3, bytes.Length - 1 })
        {
            var ex = Assert.Throws<BpsException>(() => BpsPatch.Parse(bytes[..length]).Apply(new byte[32 * 1024 * 1024]));
            Assert.True(ex.Kind is BpsError.Truncated or BpsError.PatchCorrupt or BpsError.NotBps, $"{length}: {ex.Kind}");
            Assert.Equal(length < 4 ? BpsError.NotBps : ex.Kind, ex.Kind);
        }
    }
}
