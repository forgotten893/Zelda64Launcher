namespace N64.Video;

/// <summary>
/// The RSP half of Ocarina of Time's JPEG decoder (njpgdsp task). The CPU (jpegdecoder.c) has already Huffman-decoded
/// each macroblock into 8x8 coefficient blocks in zigzag order with DC accumulated; the RSP dequantizes, runs the
/// inverse DCT, converts YCbCr to RGB and writes RGBA5551 pixels back over the macroblock, 16 pixels per row.
/// Task data (JpegTaskData): address, mbCount, mode (2 = 4:2:0 16x16, 0 = 4:2:2 16x8), Y/U/V quantization tables.
/// </summary>
public static class JpegHle
{
    private static readonly int[] Zigzag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private static readonly float[,] Cos = BuildCos();

    private static float[,] BuildCos()
    {
        var c = new float[8, 8];
        for (int x = 0; x < 8; x++)
            for (int u = 0; u < 8; u++)
                c[x, u] = (u == 0 ? MathF.Sqrt(0.5f) : 1f) * MathF.Cos((2 * x + 1) * u * MathF.PI / 16) / 2;
        return c;
    }

    /// <summary>Runs the task whose OSTask is in DMEM. Returns a plausible RSP time in CPU cycles.</summary>
    public static int Run(Machine m)
    {
        byte[] ram = m.Rdram;
        uint dataPtr = R32(m.Dmem, 0xFF0) & 0x7FFFFF;
        uint address = R32(ram, dataPtr) & 0x7FFFFF;
        int mbCount = (int)R32(ram, dataPtr + 4);
        int mode = (int)R32(ram, dataPtr + 8);
        uint qy = R32(ram, dataPtr + 12) & 0x7FFFFF, qu = R32(ram, dataPtr + 16) & 0x7FFFFF, qv = R32(ram, dataPtr + 20) & 0x7FFFFF;
        mbCount = Math.Clamp(mbCount, 0, 64);
        int yBlocks = mode == 0 ? 2 : 4;
        int mbBytes = mode == 0 ? 0x200 : 0x300; // 4 or 6 blocks of 64 s16
        Span<float> y = stackalloc float[4 * 64];
        Span<float> cb = stackalloc float[64];
        Span<float> cr = stackalloc float[64];
        for (int mb = 0; mb < mbCount; mb++)
        {
            uint baseAddr = address + (uint)(mb * mbBytes);
            for (int b = 0; b < yBlocks; b++) DecodeBlock(ram, baseAddr + (uint)(b * 128), qy, y.Slice(b * 64, 64));
            DecodeBlock(ram, baseAddr + (uint)(yBlocks * 128), qu, cb);
            DecodeBlock(ram, baseAddr + (uint)((yBlocks + 1) * 128), qv, cr);
            int rows = mode == 0 ? 8 : 16;
            for (int py = 0; py < rows; py++)
                for (int px = 0; px < 16; px++)
                {
                    // Y blocks: top-left, top-right, (bottom-left, bottom-right).
                    int blk = (px >> 3) + (py >> 3) * 2;
                    float lum = y[blk * 64 + (py & 7) * 8 + (px & 7)];
                    int cy = mode == 0 ? py : py >> 1;
                    float u = cb[cy * 8 + (px >> 1)], v = cr[cy * 8 + (px >> 1)];
                    int r = Clamp(lum + 1.402f * v);
                    int g = Clamp(lum - 0.344136f * u - 0.714136f * v);
                    int bl = Clamp(lum + 1.772f * u);
                    ushort pix = (ushort)(((r >> 3) << 11) | ((g >> 3) << 6) | ((bl >> 3) << 1) | 1);
                    uint o = (baseAddr + (uint)((py * 16 + px) * 2)) & 0x7FFFFF;
                    ram[o] = (byte)(pix >> 8);
                    ram[o + 1] = (byte)pix;
                }
        }
        return 20000 + mbCount * 3000;
    }

    private static int Clamp(float v) => Math.Clamp((int)MathF.Round(v + 128), 0, 255);

    private static void DecodeBlock(byte[] ram, uint addr, uint qtable, Span<float> outPixels)
    {
        Span<float> coef = stackalloc float[64];
        for (int k = 0; k < 64; k++)
        {
            short c = (short)(ram[(addr + k * 2) & 0x7FFFFF] << 8 | ram[(addr + k * 2 + 1) & 0x7FFFFF]);
            ushort q = (ushort)(ram[(qtable + k * 2) & 0x7FFFFF] << 8 | ram[(qtable + k * 2 + 1) & 0x7FFFFF]);
            coef[Zigzag[k]] = c * q;
        }
        // Separable 2D inverse DCT.
        Span<float> tmp = stackalloc float[64];
        for (int row = 0; row < 8; row++)
            for (int x = 0; x < 8; x++)
            {
                float s = 0;
                for (int u = 0; u < 8; u++) s += Cos[x, u] * coef[row * 8 + u];
                tmp[row * 8 + x] = s;
            }
        for (int col = 0; col < 8; col++)
            for (int yy = 0; yy < 8; yy++)
            {
                float s = 0;
                for (int v = 0; v < 8; v++) s += Cos[yy, v] * tmp[v * 8 + col];
                outPixels[yy * 8 + col] = s;
            }
    }

    private static uint R32(byte[] mem, uint a) => (uint)(mem[a] << 24 | mem[a + 1] << 16 | mem[a + 2] << 8 | mem[a + 3]);
}
