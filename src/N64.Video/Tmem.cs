using System.IO.Hashing;

namespace N64.Video;

/// <summary>An RDP tile descriptor (SetTile / SetTileSize).</summary>
public struct Tile
{
    public int Format, Size, Line, TmemAddr, Palette;
    public int Cms, Cmt, MaskS, MaskT, ShiftS, ShiftT;
    public int Sl, Tl, Sh, Th; // 10.2 fixed point
    /// <summary>When the last load into this tile read from a framebuffer: its address (0 = ordinary texture) and
    /// the texel offset of the loaded image inside that framebuffer.</summary>
    public uint FbAddress;
    public int FbOriginX, FbOriginY, FbWidth;
}

/// <summary>
/// The RDP's 4 KB texture memory and how loads fill it. Odd texture lines are stored with their 32-bit halves
/// swapped (the hardware does this so it can read two lines at once); decoding undoes it. 32-bit RGBA texels are
/// split: red/green in the low half of TMEM, blue/alpha 0x800 bytes higher. Palettes (TLUT) live in the upper half,
/// each 16-bit entry repeated four times.
/// </summary>
public sealed class Tmem
{
    public readonly byte[] Mem = new byte[4096];

    public const int FmtRgba = 0, FmtYuv = 1, FmtCi = 2, FmtIa = 3, FmtI = 4;
    public const int Siz4 = 0, Siz8 = 1, Siz16 = 2, Siz32 = 3;

    public static int BytesPerTexelX2(int size) => size switch { Siz4 => 1, Siz8 => 2, Siz16 => 4, _ => 8 };

    /// <summary>LoadBlock: a run of texels copied as one line, dxt decides where odd lines start.</summary>
    public void LoadBlock(byte[] rdram, uint imgAddr, int imgWidth, int imgSize, in Tile tile, int sl, int tl, int sh, int dxt)
    {
        int texels = sh - sl + 1;
        int bpp2 = BytesPerTexelX2(imgSize);
        int bytes = (texels * bpp2 + 1) / 2;
        uint src = imgAddr + (uint)((tl * imgWidth + sl) * bpp2 / 2);
        int words = (bytes + 7) / 8;
        int tmemBase = tile.TmemAddr * 8;
        if (imgSize == Siz32)
        {
            // RGBA32: each 64-bit source word holds two texels; RG -> low bank, BA -> high bank.
            int counter = 0;
            for (int w = 0; w < words; w++)
            {
                bool odd = ((counter >> 11) & 1) != 0;
                counter += dxt;
                for (int k = 0; k < 2; k++)
                {
                    uint s = (uint)(src + w * 8 + k * 4) & 0x7FFFFF;
                    int t = (tmemBase + w * 4 + k * 2) & 0x7FF;
                    if (odd) t ^= 4;
                    Mem[t & 0x7FF] = rdram[s]; Mem[(t + 1) & 0x7FF] = rdram[(s + 1) & 0x7FFFFF];
                    Mem[0x800 | (t & 0x7FF)] = rdram[(s + 2) & 0x7FFFFF]; Mem[0x800 | ((t + 1) & 0x7FF)] = rdram[(s + 3) & 0x7FFFFF];
                }
            }
            return;
        }
        int ctr = 0;
        for (int w = 0; w < words; w++)
        {
            bool odd = ((ctr >> 11) & 1) != 0;
            ctr += dxt;
            int dst = tmemBase + w * 8;
            for (int b = 0; b < 8; b++)
            {
                int t = (dst + b) & 0xFFF;
                if (odd) t ^= 4;
                Mem[t] = rdram[(src + w * 8 + b) & 0x7FFFFF];
            }
        }
    }

    /// <summary>LoadTile: a rectangle of the texture image, one TMEM line (tile.Line words) per row.</summary>
    public void LoadTile(byte[] rdram, uint imgAddr, int imgWidth, int imgSize, in Tile tile, int sl, int tl, int sh, int th)
    {
        int bpp2 = BytesPerTexelX2(imgSize);
        int lineBytes = tile.Line * 8;
        int w = sh - sl + 1;
        int tmemBase = tile.TmemAddr * 8;
        for (int y = 0; y <= th - tl; y++)
        {
            uint rowSrc = imgAddr + (uint)(((tl + y) * imgWidth + sl) * bpp2 / 2);
            bool odd = (y & 1) != 0;
            if (imgSize == Siz32)
            {
                for (int x = 0; x < w; x++)
                {
                    uint s = (uint)(rowSrc + x * 4) & 0x7FFFFF;
                    int t = (tmemBase + y * lineBytes + x * 2) & 0x7FF;
                    if (odd) t ^= 4;
                    Mem[t] = rdram[s]; Mem[(t + 1) & 0x7FF] = rdram[(s + 1) & 0x7FFFFF];
                    Mem[0x800 | t] = rdram[(s + 2) & 0x7FFFFF]; Mem[0x800 | ((t + 1) & 0x7FF)] = rdram[(s + 3) & 0x7FFFFF];
                }
                continue;
            }
            int rowBytes = (w * bpp2 + 1) / 2;
            for (int b = 0; b < rowBytes; b++)
            {
                int t = (tmemBase + y * lineBytes + b) & 0xFFF;
                if (odd) t ^= 4;
                Mem[t] = rdram[(rowSrc + b) & 0x7FFFFF];
            }
        }
    }

    /// <summary>LoadTLUT: 16-bit palette entries, each stored four times per 64-bit TMEM word.</summary>
    public void LoadTlut(byte[] rdram, uint imgAddr, in Tile tile, int sl, int sh)
    {
        int count = sh - sl + 1;
        uint src = imgAddr + (uint)(sl * 2);
        int dst = tile.TmemAddr * 8;
        for (int i = 0; i < count; i++)
        {
            byte hi = rdram[(src + i * 2) & 0x7FFFFF], lo = rdram[(src + i * 2 + 1) & 0x7FFFFF];
            for (int c = 0; c < 4; c++)
            {
                int t = (dst + i * 8 + c * 2) & 0xFFF;
                Mem[t] = hi; Mem[(t + 1) & 0xFFF] = lo;
            }
        }
    }

    private ushort Tlut(int index) // index 0..255
    {
        int a = 0x800 + index * 8;
        return (ushort)(Mem[a & 0xFFF] << 8 | Mem[(a + 1) & 0xFFF]);
    }

    /// <summary>Decodes a tile into RGBA8 (width x height texels starting at the tile's TMEM address).
    /// tlutType: 0 none, 2 RGBA16, 3 IA16 (other mode H).</summary>
    public DecodedTexture Decode(in Tile tile, int width, int height, int tlutType)
    {
        var rgba = new byte[width * height * 4];
        int lineBytes = Math.Max(1, tile.Line) * 8;
        int baseAddr = tile.TmemAddr * 8;
        int fmt = tile.Format, siz = tile.Size;
        for (int t = 0; t < height; t++)
        {
            int rowXor = (t & 1) != 0 ? 4 : 0;
            for (int s = 0; s < width; s++)
            {
                byte r, g, b, a;
                int o = (t * width + s) * 4;
                switch (siz)
                {
                    case Siz4:
                    {
                        int addr = ((baseAddr + t * lineBytes + (s >> 1)) ^ rowXor) & 0xFFF;
                        int n = (s & 1) == 0 ? Mem[addr] >> 4 : Mem[addr] & 0xF;
                        if (fmt == FmtCi || (tlutType != 0 && fmt != FmtIa && fmt != FmtI))
                        {
                            Palette(Tlut((tile.Palette << 4) | n), tlutType, out r, out g, out b, out a);
                        }
                        else if (fmt == FmtIa)
                        {
                            byte i = (byte)((n >> 1) * 255 / 7);
                            r = g = b = i; a = (byte)((n & 1) != 0 ? 255 : 0);
                        }
                        else { r = g = b = a = (byte)(n * 17); }
                        break;
                    }
                    case Siz8:
                    {
                        int addr = ((baseAddr + t * lineBytes + s) ^ rowXor) & 0xFFF;
                        int v = Mem[addr];
                        if (fmt == FmtCi || (tlutType != 0 && fmt == FmtRgba)) Palette(Tlut(v), tlutType, out r, out g, out b, out a);
                        else if (fmt == FmtIa) { r = g = b = (byte)((v >> 4) * 17); a = (byte)((v & 0xF) * 17); }
                        else { r = g = b = a = (byte)v; }
                        break;
                    }
                    case Siz16:
                    {
                        int addr = ((baseAddr + t * lineBytes + s * 2) ^ rowXor) & 0xFFF;
                        ushort v = (ushort)(Mem[addr] << 8 | Mem[(addr + 1) & 0xFFF]);
                        if (fmt == FmtIa) { r = g = b = (byte)(v >> 8); a = (byte)v; }
                        else if (fmt == FmtCi && tlutType != 0) Palette(Tlut(v & 0xFF), tlutType, out r, out g, out b, out a);
                        else Rgba16(v, out r, out g, out b, out a);
                        break;
                    }
                    default:
                    {
                        int addr = ((baseAddr + t * lineBytes + s * 2) ^ rowXor) & 0x7FF;
                        r = Mem[addr]; g = Mem[(addr + 1) & 0x7FF];
                        b = Mem[0x800 | addr]; a = Mem[0x800 | ((addr + 1) & 0x7FF)];
                        break;
                    }
                }
                rgba[o] = r; rgba[o + 1] = g; rgba[o + 2] = b; rgba[o + 3] = a;
            }
        }
        return new DecodedTexture { Hash = 0, Width = width, Height = height, Rgba = rgba };
    }

    /// <summary>Hash of everything a decode reads, used as the texture cache key.</summary>
    public ulong HashFor(in Tile tile, int width, int height, int tlutType)
    {
        var h = new XxHash64();
        int lineBytes = Math.Max(1, tile.Line) * 8;
        int start = tile.TmemAddr * 8;
        int len = Math.Min(4096, lineBytes * height + 8);
        if (tile.Size == Siz32)
        {
            int s0 = start & 0x7FF;
            int l = Math.Min(0x800, len);
            AppendWrapped(h, s0, l, 0x7FF, 0);
            AppendWrapped(h, s0, l, 0x7FF, 0x800);
        }
        else AppendWrapped(h, start & 0xFFF, len, 0xFFF, 0);
        bool usesTlut = tile.Format == FmtCi || (tlutType != 0 && tile.Size <= Siz8 && tile.Format == FmtRgba);
        if (usesTlut)
        {
            int palStart = 0x800 + (tile.Size == Siz4 ? tile.Palette * 16 * 8 : 0);
            int palLen = tile.Size == Siz4 ? 16 * 8 : 256 * 8;
            h.Append(Mem.AsSpan(palStart, Math.Min(palLen, 4096 - palStart)));
        }
        Span<int> p = [tile.Format, tile.Size, tile.Line, tile.TmemAddr, tile.Palette, width, height, tlutType];
        h.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(p));
        return h.GetCurrentHashAsUInt64();
    }

    private void AppendWrapped(XxHash64 h, int start, int len, int mask, int bank)
    {
        int first = Math.Min(len, mask + 1 - start);
        h.Append(Mem.AsSpan(bank + start, first));
        if (len > first) h.Append(Mem.AsSpan(bank, Math.Min(len - first, mask + 1)));
    }

    private static void Rgba16(ushort v, out byte r, out byte g, out byte b, out byte a)
    {
        int r5 = v >> 11, g5 = (v >> 6) & 31, b5 = (v >> 1) & 31;
        r = (byte)(r5 << 3 | r5 >> 2); g = (byte)(g5 << 3 | g5 >> 2); b = (byte)(b5 << 3 | b5 >> 2);
        a = (byte)((v & 1) != 0 ? 255 : 0);
    }

    private static void Palette(ushort v, int tlutType, out byte r, out byte g, out byte b, out byte a)
    {
        if (tlutType == 3) { r = g = b = (byte)(v >> 8); a = (byte)v; }
        else Rgba16(v, out r, out g, out b, out a);
    }
}
