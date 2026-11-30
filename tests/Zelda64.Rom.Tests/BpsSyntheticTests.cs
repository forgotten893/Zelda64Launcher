using System.Text;

namespace Zelda64.Rom.Tests;

public class BpsSyntheticTests
{
    private static byte[] RandomBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>A target that exercises every encoder path: same-offset matches, edits, runs, growth.</summary>
    private static (byte[] Source, byte[] Target) SampleData(int seed = 7)
    {
        var rng = new Random(seed);
        byte[] source = RandomBytes(8192, seed);
        var target = new List<byte>(source);
        for (int i = 0; i < 40; i++)
            target[rng.Next(target.Count)] ^= (byte)rng.Next(1, 256);
        target.RemoveRange(1000, 50);              // shifts the rest, so most is literal afterwards
        target.InsertRange(3000, Enumerable.Repeat((byte)0xAA, 300)); // a run -> overlapping TargetCopy
        target.AddRange(Enumerable.Repeat((byte)0, 1000));            // growth past the source end
        return (source, target.ToArray());
    }

    [Fact]
    public void Create_Apply_RoundTrip()
    {
        var (source, target) = SampleData();
        byte[] patchBytes = BpsPatch.Create(source, target, "<test/>");
        var patch = BpsPatch.Parse(patchBytes);

        Assert.True(patch.PatchCrcValid);
        Assert.Equal(source.Length, patch.SourceSize);
        Assert.Equal(target.Length, patch.TargetSize);
        Assert.Equal("<test/>", patch.Metadata);
        Assert.Equal(RomHash.Crc32(source), patch.SourceCrc32);
        Assert.Equal(RomHash.Crc32(target), patch.TargetCrc32);
        Assert.Equal(target, patch.Apply(source));
        Assert.Equal(target, ReferenceApply(patchBytes, source));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(1, 1)]
    [InlineData(5000, 5000)]
    public void Create_Apply_EdgeSizes(int sourceLength, int targetLength)
    {
        byte[] source = RandomBytes(sourceLength, 1);
        byte[] target = RandomBytes(targetLength, 2);
        if (targetLength > 0 && sourceLength > 0)
            source.AsSpan(0, Math.Min(sourceLength, targetLength) / 2).CopyTo(target);
        byte[] patch = BpsPatch.Create(source, target);
        Assert.Equal(target, BpsPatch.Parse(patch).Apply(source));
    }

    [Fact]
    public void Create_IdenticalFiles_IsTiny()
    {
        byte[] data = RandomBytes(1 << 20, 3);
        byte[] patch = BpsPatch.Create(data, data);
        Assert.True(patch.Length < 32, $"patch is {patch.Length} bytes");
        Assert.Equal(data, BpsPatch.Parse(patch).Apply(data));
    }

    [Fact]
    public void HandBuilt_AllFourActions()
    {
        byte[] source = Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        var expected = new List<byte>();

        var w = new BpsWriter(source.Length, 4 + 3 + 5 + 6 + 5 + 3 + 2, "meta");
        w.SourceRead(4);                       // ABCD
        expected.AddRange("ABCD"u8.ToArray());
        w.TargetRead("xyz"u8);                 // xyz
        expected.AddRange("xyz"u8.ToArray());
        w.SourceCopy(10, 5);                   // KLMNO (forward delta)
        expected.AddRange("KLMNO"u8.ToArray());
        w.TargetCopy(0, 6);                    // ABCDxy
        expected.AddRange("ABCDxy"u8.ToArray());
        int last = expected.Count - 1;
        w.TargetCopy(last, 5);                 // overlapping: repeats 'y' five times
        expected.AddRange(Enumerable.Repeat((byte)'y', 5));
        w.SourceCopy(2, 3);                    // CDE (negative delta from 15)
        expected.AddRange("CDE"u8.ToArray());
        w.TargetCopy(4, 2);                    // xy (negative delta)
        expected.AddRange("xy"u8.ToArray());

        byte[] target = expected.ToArray();
        byte[] patchBytes = w.Finish(RomHash.Crc32(source), RomHash.Crc32(target));
        var patch = BpsPatch.Parse(patchBytes);

        Assert.Equal("meta", patch.Metadata);
        Assert.Equal(target, patch.Apply(source));
        Assert.Equal(target, ReferenceApply(patchBytes, source));
    }

    [Fact]
    public void OverlappingTargetCopy_WithPeriodGreaterThanOne()
    {
        // "abc" then copy 10 bytes starting at 0 while writing at 3: must give a repeating "abc" pattern.
        var w = new BpsWriter(0, 13);
        w.TargetRead("abc"u8);
        w.TargetCopy(0, 10);
        byte[] target = "abcabcabcabca"u8.ToArray();
        byte[] patch = w.Finish(RomHash.Crc32([]), RomHash.Crc32(target));
        Assert.Equal(target, BpsPatch.Parse(patch).Apply([]));
    }

    [Fact]
    public void Apply_WrongSource_ReportsExpectedAndActual()
    {
        var (source, target) = SampleData();
        var patch = BpsPatch.Parse(BpsPatch.Create(source, target));

        var sizeEx = Assert.Throws<BpsException>(() => patch.Apply(source.AsSpan(1)));
        Assert.Equal(BpsError.SourceSizeMismatch, sizeEx.Kind);
        Assert.Contains("8192", sizeEx.Message);
        Assert.Contains("8191", sizeEx.Message);

        byte[] other = (byte[])source.Clone();
        other[5] ^= 1;
        var crcEx = Assert.Throws<BpsException>(() => patch.Apply(other));
        Assert.Equal(BpsError.SourceCrcMismatch, crcEx.Kind);
        Assert.Contains(RomHash.Format(RomHash.Crc32(source)), crcEx.Message);
        Assert.Contains(RomHash.Format(RomHash.Crc32(other)), crcEx.Message);
    }

    [Fact]
    public void Parse_Garbage_IsNotBps()
    {
        Assert.Equal(BpsError.NotBps, Assert.Throws<BpsException>(() => BpsPatch.Parse(RandomBytes(1000, 9))).Kind);
        Assert.Equal(BpsError.NotBps, Assert.Throws<BpsException>(() => BpsPatch.Parse([])).Kind);
        Assert.Equal(BpsError.NotBps, Assert.Throws<BpsException>(() => BpsPatch.Parse("UPS1xxxxxxxxxxxxxxxxxxx"u8.ToArray())).Kind);
    }

    [Fact]
    public void Parse_Truncated()
    {
        var (source, target) = SampleData();
        byte[] patch = BpsPatch.Create(source, target);
        Assert.Equal(BpsError.Truncated, Assert.Throws<BpsException>(() => BpsPatch.Parse(patch[..10])).Kind);
        var kind = ApplyKind(patch[..(patch.Length / 2)], source);
        Assert.True(kind is BpsError.Truncated or BpsError.PatchCorrupt, kind.ToString());
    }

    [Fact]
    public void Apply_TargetCrcMismatch_WhenFooterLies()
    {
        var (source, target) = SampleData();
        var w = new BpsWriter(source.Length, target.Length);
        w.TargetRead(target);
        byte[] patch = w.Finish(RomHash.Crc32(source), RomHash.Crc32(target) ^ 1);
        Assert.Equal(BpsError.TargetCrcMismatch, ApplyKind(patch, source));
    }

    [Fact]
    public void Apply_StructuralErrors()
    {
        byte[] source = RandomBytes(16, 4);

        // TargetCopy from data not yet written.
        var w1 = new BpsWriter(16, 4);
        w1.TargetCopy(0, 4);
        Assert.Equal(BpsError.OutOfBounds, ApplyKind(w1.Finish(RomHash.Crc32(source), 0), source));

        // SourceCopy past the end of the source.
        var w2 = new BpsWriter(16, 8);
        w2.SourceCopy(12, 8);
        Assert.Equal(BpsError.OutOfBounds, ApplyKind(w2.Finish(RomHash.Crc32(source), 0), source));

        // Declared target shorter than the actions write.
        var w3 = new BpsWriter(16, 16);
        w3.SourceRead(16);
        byte[] p3 = w3.Finish(RomHash.Crc32(source), RomHash.Crc32(source));
        byte[] smaller = Rebuild(p3, targetSize: 8);
        Assert.Equal(BpsError.OutOfBounds, ApplyKind(smaller, source));

        // Declared target longer than the actions write.
        byte[] larger = Rebuild(p3, targetSize: 20);
        Assert.Equal(BpsError.TargetSizeMismatch, ApplyKind(larger, source));
    }

    [Fact]
    public void Fuzz_MutationsOnlyEverThrowBpsException()
    {
        var (source, target) = SampleData(11);
        byte[] good = BpsPatch.Create(source, target);

        // Also fuzz a hand-built patch so the copy actions' offsets get mutated.
        var w = new BpsWriter(source.Length, 64);
        w.SourceCopy(100, 16);
        w.TargetRead(target.AsSpan(0, 16));
        w.TargetCopy(3, 16);
        w.SourceCopy(50, 16);
        byte[] handTarget = [.. source.AsSpan(100, 16), .. target.AsSpan(0, 16), .. source.AsSpan(103, 13), .. target.AsSpan(0, 3), .. source.AsSpan(50, 16)];
        byte[] hand = w.Finish(RomHash.Crc32(source), RomHash.Crc32(handTarget));
        Assert.Equal(handTarget, BpsPatch.Parse(hand).Apply(source));

        var rng = new Random(1234);
        int bpsErrors = 0;
        for (int iteration = 0; iteration < 600; iteration++)
        {
            byte[] baseline = iteration % 2 == 0 ? good : hand;
            byte[] mutated = Mutate(baseline, rng);
            // Checking CRCs would reject nearly every mutation up front; skip them half the time so the
            // action decoder's bounds checks are what gets exercised.
            var checks = iteration % 4 < 2 ? BpsChecks.None : BpsChecks.All;
            try
            {
                BpsPatch.Parse(mutated).Apply(source, checks);
            }
            catch (BpsException)
            {
                bpsErrors++;
            }
            // Any other exception type propagates and fails the test.
        }
        Assert.True(bpsErrors > 100, $"only {bpsErrors} mutations were rejected");
    }

    private static byte[] Mutate(byte[] patch, Random rng)
    {
        var data = new List<byte>(patch);
        int edits = rng.Next(1, 4);
        for (int e = 0; e < edits && data.Count > 0; e++)
        {
            switch (rng.Next(5))
            {
                case 0: data[rng.Next(data.Count)] = (byte)rng.Next(256); break;
                case 1: data[rng.Next(data.Count)] ^= (byte)(1 << rng.Next(8)); break;
                case 2: data.RemoveAt(rng.Next(data.Count)); break;
                case 3: data.Insert(rng.Next(data.Count), (byte)rng.Next(256)); break;
                default: TruncateTail(data, rng); break;
            }
        }
        return data.ToArray();
    }

    private static void TruncateTail(List<byte> data, Random rng)
    {
        int cut = Math.Min(data.Count, rng.Next(1, 40));
        data.RemoveRange(data.Count - cut, cut);
    }

    private static BpsError ApplyKind(byte[] patch, byte[] source)
    {
        var ex = Assert.Throws<BpsException>(() => BpsPatch.Parse(patch).Apply(source));
        return ex.Kind;
    }

    /// <summary>Rewrites a patch's declared target size and fixes the patch CRC, keeping the actions.</summary>
    private static byte[] Rebuild(byte[] patch, int targetSize)
    {
        var parsed = BpsPatch.Parse(patch);
        int pos = 4;
        ReadVarint(patch, ref pos);
        ReadVarint(patch, ref pos);
        int afterTarget = pos;
        var output = new List<byte>("BPS1"u8.ToArray());
        output.AddRange(EncodeVarint((ulong)parsed.SourceSize));
        output.AddRange(EncodeVarint((ulong)targetSize));
        output.AddRange(patch[afterTarget..^4]);
        uint crc = RomHash.Crc32(output.ToArray());
        output.AddRange(BitConverter.GetBytes(crc));
        return output.ToArray();
    }

    // --- An independent, deliberately naive BPS implementation used as an oracle. ---

    private static byte[] ReferenceApply(byte[] patch, byte[] source)
    {
        int pos = 4;
        ulong sourceSize = ReadVarint(patch, ref pos);
        ulong targetSize = ReadVarint(patch, ref pos);
        ulong metaSize = ReadVarint(patch, ref pos);
        Assert.Equal((ulong)source.Length, sourceSize);
        pos += (int)metaSize;
        var target = new byte[targetSize];
        int output = 0, sourceRel = 0, targetRel = 0;
        while (pos < patch.Length - 12)
        {
            ulong data = ReadVarint(patch, ref pos);
            int command = (int)(data & 3), length = (int)(data >> 2) + 1;
            switch (command)
            {
                case 0:
                    while (length-- > 0) { target[output] = source[output]; output++; }
                    break;
                case 1:
                    while (length-- > 0) target[output++] = patch[pos++];
                    break;
                case 2:
                {
                    ulong d = ReadVarint(patch, ref pos);
                    sourceRel += ((d & 1) != 0 ? -1 : 1) * (int)(d >> 1);
                    while (length-- > 0) target[output++] = source[sourceRel++];
                    break;
                }
                default:
                {
                    ulong d = ReadVarint(patch, ref pos);
                    targetRel += ((d & 1) != 0 ? -1 : 1) * (int)(d >> 1);
                    while (length-- > 0) target[output++] = target[targetRel++];
                    break;
                }
            }
        }
        return target;
    }

    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong result = 0, shift = 1;
        while (true)
        {
            byte x = data[pos++];
            result += (ulong)(x & 0x7f) * shift;
            if ((x & 0x80) != 0) break;
            shift <<= 7;
            result += shift;
        }
        return result;
    }

    private static byte[] EncodeVarint(ulong value)
    {
        var bytes = new List<byte>();
        while (true)
        {
            byte x = (byte)(value & 0x7f);
            value >>= 7;
            if (value == 0) { bytes.Add((byte)(0x80 | x)); break; }
            bytes.Add(x);
            value--;
        }
        return bytes.ToArray();
    }
}
