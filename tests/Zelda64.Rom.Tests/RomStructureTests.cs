using System.Diagnostics;

namespace Zelda64.Rom.Tests;

public class RomStructureTests(ITestOutputHelper output)
{
    [Fact]
    public void Yaz0_DecodesHandBuiltStream()
    {
        // "abc" as literals, then a back-reference: distance 3, length 7 (nibble 5) -> "abcabcabca".
        byte[] stream =
        [
            .."Yaz0"u8, 0, 0, 0, 10, 0, 0, 0, 0, 0, 0, 0, 0,
            0b1110_0000, (byte)'a', (byte)'b', (byte)'c', 0x50, 0x02,
        ];
        Assert.Equal("abcabcabca"u8.ToArray(), Yaz0.Decompress(stream));

        // Long form: nibble 0 + third byte => length = byte + 0x12.
        byte[] longForm = [.."Yaz0"u8, 0, 0, 0, 0x13, 0, 0, 0, 0, 0, 0, 0, 0, 0b1000_0000, (byte)'z', 0x00, 0x00, 0x00];
        Assert.Equal(Enumerable.Repeat((byte)'z', 0x13).ToArray(), Yaz0.Decompress(longForm));
    }

    [Fact]
    public void Yaz0_CorruptInputThrowsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => Yaz0.Decompress("Yaz1............"u8));
        Assert.Throws<InvalidDataException>(() => Yaz0.Decompress("Yaz0"u8));
        // Back-reference before the start of output.
        Assert.Throws<InvalidDataException>(() => Yaz0.Decompress([.."Yaz0"u8, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x50, 0x02]));
        // Truncated literal stream.
        Assert.Throws<InvalidDataException>(() => Yaz0.Decompress([.."Yaz0"u8, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 1, 2]));
        // Implausible size.
        Assert.Throws<InvalidDataException>(() => Yaz0.Decompress([.."Yaz0"u8, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0]));

        var rng = new Random(3);
        for (int i = 0; i < 300; i++)
        {
            byte[] junk = new byte[rng.Next(16, 200)];
            rng.NextBytes(junk);
            "Yaz0"u8.CopyTo(junk);
            junk[4] = 0; junk[5] = 0; junk[6] = (byte)rng.Next(4);
            try { Yaz0.Decompress(junk); }
            catch (InvalidDataException) { }
        }
    }

    [Theory]
    [InlineData(@"F:\Rom Hacks\_base\Legend of Zelda, The - Ocarina of Time (USA).z64", 0x7430, 1510)]
    [InlineData(@"F:\Rom Hacks\_base\Legend of Zelda, The - Majora's Mask (USA).z64", 0x1A500, 1552)]
    public void DmaTable_ParsesBaseRoms_AndAllCompressedFilesDecompress(string path, int offset, int count)
    {
        byte[] rom = TestData.LoadOrSkip(path);
        var table = DmaTable.Find(rom);
        Assert.NotNull(table);
        Assert.Equal(offset, table.Offset);
        Assert.Equal(count, table.Entries.Count);
        Assert.Equal(new DmaEntry(0, 0, 0x1060, 0, 0), table.Entries[0]);

        var sw = Stopwatch.StartNew();
        int compressed = 0;
        long bytes = 0;
        foreach (var entry in table.Entries.Where(e => !e.IsAbsent))
        {
            byte[] file = DmaTable.ReadFile(rom, entry);
            Assert.Equal((int)entry.Size, file.Length);
            if (entry.IsCompressed) compressed++;
            bytes += file.Length;
        }
        output.WriteLine($"{Path.GetFileName(path)}: table at 0x{table.Offset:x}, {table.Entries.Count} entries, " +
                         $"{compressed} compressed, {table.Entries.Count(e => e.IsAbsent)} absent, {bytes:N0} bytes read in {sw.ElapsedMilliseconds} ms");
        Assert.True(compressed > 100);
    }

    [Theory]
    [InlineData(@"F:\Rom Hacks\_base\Legend of Zelda, The - Ocarina of Time (USA).z64", "RSP Gfx ucode F3DZEX.NoN  fifo 2.06H")]
    [InlineData(@"F:\Rom Hacks\_base\Legend of Zelda, The - Majora's Mask (USA).z64", "RSP Gfx ucode F3DZEX.NoN  fifo 2.08")]
    public void Microcode_FoundInBaseRoms(string path, string expectedPrefix)
    {
        byte[] rom = TestData.LoadOrSkip(path);
        var sw = Stopwatch.StartNew();
        var found = MicrocodeScanner.Scan(rom);
        sw.Stop();
        foreach (var f in found) output.WriteLine(f);
        output.WriteLine($"scan took {sw.ElapsedMilliseconds} ms");
        Assert.Contains(found, f => f.StartsWith(expectedPrefix, StringComparison.Ordinal));
        Assert.Equal("F3DZEX", MicrocodeScanner.ScanDetailed(rom)[0].Family);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"scan took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Microcode_F3dex3StringIsRecognised()
    {
        byte[] data = new byte[256];
        "F3DEX3_BrZ_B by Sauraen & Yoshitaka Yasumoto/Nintendo\n"u8.CopyTo(data.AsSpan(40));
        var found = new List<MicrocodeInfo>();
        MicrocodeScanner.ScanBuffer(data, found);
        Assert.Equal([new MicrocodeInfo("F3DEX3", "F3DEX3_BrZ_B by Sauraen & Yoshitaka Yasumoto/Nintendo", true)], found);
    }

    [Fact]
    public void DmaTable_FoundInHackWithNonStandardMakerom()
    {
        // Don't Leave Us was built from the decomp with a 0x1070-byte makerom, so the canonical signature misses it.
        byte[] rom = TestData.ReadOrSkip(@"F:\Rom Hacks\Zelda\Ocarina of Time\Don't Leave Us\Don't Leave Us.z64");
        var table = DmaTable.Find(rom);
        Assert.NotNull(table);
        Assert.Equal(0x1070u, table.Entries[0].VromEnd);
        Assert.Equal((uint)table.Offset, table.Entries[2].VromStart);
        output.WriteLine($"table at 0x{table.Offset:x}, {table.Entries.Count} entries");
    }

    [Fact]
    public void DmaTable_UnsupportedCompressionIsReported()
    {
        // The Spaceworld '97 hack stores its files LZO-compressed ("LZO0") instead of Yaz0.
        byte[] rom = TestData.ReadOrSkip(@"F:\Rom Hacks\Zelda\Ocarina of Time\Spaceworld 97 Beta Experience\Spaceworld 97 Beta Experience.z64");
        var table = DmaTable.Find(rom);
        Assert.NotNull(table);
        var entry = table.Entries.First(e => e.IsCompressed);
        var ex = Assert.Throws<InvalidDataException>(() => DmaTable.ReadFile(rom, entry));
        Assert.Contains("LZO0", ex.Message);
    }

    /// <summary>Report the microcodes of every pre-patched hack (logged only; hacks vary).</summary>
    [Fact]
    public void Microcode_ReportPrePatchedHacks()
    {
        Assert.SkipUnless(Directory.Exists(TestData.PrePatchedDir), $"{TestData.PrePatchedDir} not present");
        foreach (var path in Directory.EnumerateFiles(TestData.PrePatchedDir, "*.z64", SearchOption.AllDirectories).Order())
        {
            byte[] rom = File.ReadAllBytes(path);
            if (RomByteOrder.Detect(rom) != ByteOrder.BigEndian)
                rom = RomByteOrder.ToBigEndian(rom);
            var sw = Stopwatch.StartNew();
            var found = MicrocodeScanner.Scan(rom);
            var table = DmaTable.Find(rom);
            output.WriteLine($"{Path.GetFileName(path)} [{RomHeader.Read(rom)}; dma {(table is null ? "none" : $"0x{table.Offset:x}/{table.Entries.Count}")}; {sw.ElapsedMilliseconds} ms]: " +
                             (found.Count == 0 ? "(none found)" : string.Join(" | ", found)));
        }
    }
}
