namespace Zelda64.Rom.Tests;

public class ByteOrderAndHashTests
{
    [Fact]
    public void Crc32_CheckValue() =>
        Assert.Equal(0xCBF43926u, RomHash.Crc32("123456789"u8));

    [Fact]
    public void Sha1_IsLowercaseHex() =>
        Assert.Equal("a9993e364706816aba3e25717850c26c9cd0d89d", RomHash.Sha1("abc"u8));

    [Theory]
    [InlineData(new byte[] { 0x80, 0x37, 0x12, 0x40 }, ByteOrder.BigEndian)]
    [InlineData(new byte[] { 0x37, 0x80, 0x40, 0x12 }, ByteOrder.ByteSwapped)]
    [InlineData(new byte[] { 0x40, 0x12, 0x37, 0x80 }, ByteOrder.LittleEndian)]
    [InlineData(new byte[] { 0x12, 0x34, 0x56, 0x78 }, ByteOrder.Unknown)]
    [InlineData(new byte[] { 0x80, 0x37 }, ByteOrder.Unknown)]
    public void Detect_FromFirstWord(byte[] header, ByteOrder expected) =>
        Assert.Equal(expected, RomByteOrder.Detect(header));

    [Fact]
    public void Convert_RoundTripsBetweenAllOrders()
    {
        byte[] be = new byte[1024];
        new Random(1).NextBytes(be);
        be[0] = 0x80; be[1] = 0x37; be[2] = 0x12; be[3] = 0x40;

        ByteOrder[] orders = [ByteOrder.BigEndian, ByteOrder.ByteSwapped, ByteOrder.LittleEndian];
        foreach (var a in orders)
        {
            byte[] inA = RomByteOrder.Convert(be, ByteOrder.BigEndian, a);
            Assert.Equal(a, RomByteOrder.Detect(inA));
            Assert.Equal(be, RomByteOrder.ToBigEndian(inA));
            foreach (var b in orders)
            {
                byte[] inB = RomByteOrder.Convert(inA, a, b);
                Assert.Equal(b, RomByteOrder.Detect(inB));
                Assert.Equal(inA, RomByteOrder.Convert(inB, b, a));
            }
        }
    }

    [Fact]
    public void Convert_ExactByteLayout()
    {
        byte[] be = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.Equal([2, 1, 4, 3, 6, 5, 8, 7], RomByteOrder.Convert(be, ByteOrder.BigEndian, ByteOrder.ByteSwapped));
        Assert.Equal([4, 3, 2, 1, 8, 7, 6, 5], RomByteOrder.Convert(be, ByteOrder.BigEndian, ByteOrder.LittleEndian));
        Assert.Equal([3, 4, 1, 2, 7, 8, 5, 6], RomByteOrder.Convert(be, ByteOrder.ByteSwapped, ByteOrder.LittleEndian));
    }

    [Fact]
    public void Convert_RejectsRaggedLengthsAndUnknownOrder()
    {
        Assert.Throws<ArgumentException>(() => RomByteOrder.Convert(new byte[6], ByteOrder.BigEndian, ByteOrder.LittleEndian));
        Assert.Throws<ArgumentException>(() => RomByteOrder.Convert(new byte[5], ByteOrder.BigEndian, ByteOrder.ByteSwapped));
        Assert.Throws<ArgumentException>(() => RomByteOrder.ToBigEndian([0, 0, 0, 0]));
        // Same-order conversion is a no-op copy, so any length is fine.
        Assert.Equal([1, 2, 3], RomByteOrder.Convert([1, 2, 3], ByteOrder.BigEndian, ByteOrder.BigEndian));
    }

    [Theory]
    [InlineData(@"{base}\Legend of Zelda, The - Ocarina of Time (USA).z64", ByteOrder.BigEndian, 0xcd16c529u)]
    [InlineData(@"{base}\Legend of Zelda, The - Majora's Mask (USA).z64", ByteOrder.BigEndian, 0xb428d8a7u)]
    [InlineData(@"{other}\Legend of Zelda, The - Ocarina of Time (Europe) (En,Fr,De).n64", ByteOrder.ByteSwapped, 0x946fd0f7u)]
    [InlineData(@"{other}\Legend of Zelda, The - Ocarina of Time - Master Quest (USA) (Debug) (GameCube).z64", ByteOrder.BigEndian, 0x62f92704u)]
    public void Detect_RealRoms(string path, ByteOrder expected, uint bigEndianCrc)
    {
        byte[] data = TestData.LoadOrSkip(path);
        Assert.Equal(expected, RomByteOrder.Detect(data));
        Assert.Equal(bigEndianCrc, RomHash.Crc32(RomByteOrder.ToBigEndian(data)));
    }
}
