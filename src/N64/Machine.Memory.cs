namespace N64;

/// <summary>Physical address map (the CPU translates virtual addresses first; see <see cref="Vr4300"/>).</summary>
public sealed partial class Machine
{
    /// <summary>Unmapped PI-bus reads return the low address half twice (open bus), like the hardware.</summary>
    private static uint OpenBus(uint p) => (p & 0xFFFF) | (p << 16);

    public uint Read32(uint p)
    {
        p &= 0x1FFFFFFC;
        if (p < RdramSize) return BigEndian.Read32(Rdram, p);
        if (p < 0x03F00000) return 0;
        if (p < 0x04000000) return 0; // RDRAM registers: nothing to configure after an HLE boot
        if (p < 0x04040000) return BigEndian.Read32((p & 0x1000) != 0 ? Imem : Dmem, p & 0xFFC);
        if (p < 0x04100000) return ReadSp(p);
        if (p < 0x04200000) return ReadDp(p);
        if (p < 0x04300000) return 0; // DP span registers
        if (p < 0x04400000) return ReadMi(p);
        if (p < 0x04500000) return ReadVi(p);
        if (p < 0x04600000) return ReadAi(p);
        if (p < 0x04700000) return ReadPi(p);
        if (p < 0x04800000) return ReadRi(p);
        if (p < 0x04900000) return ReadSi(p);
        if (p < 0x05000000) return 0;
        if (p < 0x08000000) return OpenBus(p); // 64DD registers and IPL ROM: no disk drive attached
        if (p < 0x10000000) return Cart.ReadSave32(p - 0x08000000);
        if (p < 0x1FC00000)
        {
            uint o = p - 0x10000000;
            return o + 3 < Cart.Rom.Length ? BigEndian.Read32(Cart.Rom, o) : OpenBus(p);
        }
        if (p < 0x1FC007C0) return 0; // PIF boot ROM: not needed, the boot is done at a high level
        if (p < 0x1FC00800) return BigEndian.Read32(PifRam, p & 0x3C);
        return OpenBus(p);
    }

    public void Write32(uint p, uint v)
    {
        p &= 0x1FFFFFFC;
        if (p < RdramSize) { BigEndian.Write32(Rdram, p, v); return; }
        if (p < 0x04000000) return;
        if (p < 0x04040000) { BigEndian.Write32((p & 0x1000) != 0 ? Imem : Dmem, p & 0xFFC, v); return; }
        if (p < 0x04100000) { WriteSp(p, v); return; }
        if (p < 0x04200000) { WriteDp(p, v); return; }
        if (p < 0x04300000) return;
        if (p < 0x04400000) { WriteMi(p, v); return; }
        if (p < 0x04500000) { WriteVi(p, v); return; }
        if (p < 0x04600000) { WriteAi(p, v); return; }
        if (p < 0x04700000) { WritePi(p, v); return; }
        if (p < 0x04800000) { WriteRi(p, v); return; }
        if (p < 0x04900000) { WriteSi(p, v); return; }
        if (p < 0x08000000) return;
        if (p < 0x10000000) { Cart.WriteSave32(p - 0x08000000, v); return; }
        if (p < 0x1FC007C0) return;
        if (p < 0x1FC00800) { BigEndian.Write32(PifRam, p & 0x3C, v); OnPifRamWrittenByCpu(); }
    }

    // Narrow accesses. RDRAM and SP memory are byte addressable; anything else is done as a word access, which is
    // what the bus does (a byte write to a register writes the shifted value).
    public byte Read8(uint p)
    {
        p &= 0x1FFFFFFF;
        if (p < RdramSize) return Rdram[p];
        uint w = Read32(p & ~3u);
        return (byte)(w >> (int)(24 - (p & 3) * 8));
    }

    public ushort Read16(uint p)
    {
        p &= 0x1FFFFFFE;
        if (p < RdramSize) return BigEndian.Read16(Rdram, p);
        uint w = Read32(p & ~3u);
        return (ushort)(w >> (int)(16 - (p & 2) * 8));
    }

    public ulong Read64(uint p)
    {
        p &= 0x1FFFFFF8;
        if (p < RdramSize) return BigEndian.Read64(Rdram, p);
        return ((ulong)Read32(p) << 32) | Read32(p + 4);
    }

    public void Write8(uint p, byte v)
    {
        p &= 0x1FFFFFFF;
        if (p < RdramSize) { Rdram[p] = v; return; }
        if (p is >= 0x04000000 and < 0x04040000) { ((p & 0x1000) != 0 ? Imem : Dmem)[p & 0xFFF] = v; return; }
        if (p is >= 0x1FC007C0 and < 0x1FC00800) { PifRam[p & 0x3F] = v; OnPifRamWrittenByCpu(); return; }
        if (p is >= 0x08000000 and < 0x10000000) { Cart.WriteSave8(p - 0x08000000, v); return; }
        Write32(p & ~3u, (uint)v << (int)(24 - (p & 3) * 8));
    }

    public void Write16(uint p, ushort v)
    {
        p &= 0x1FFFFFFE;
        if (p < RdramSize) { BigEndian.Write16(Rdram, p, v); return; }
        if (p is >= 0x04000000 and < 0x04040000) { BigEndian.Write16((p & 0x1000) != 0 ? Imem : Dmem, p & 0xFFE, v); return; }
        Write32(p & ~3u, (uint)v << (int)(16 - (p & 2) * 8));
    }

    public void Write64(uint p, ulong v)
    {
        p &= 0x1FFFFFF8;
        if (p < RdramSize) { BigEndian.Write64(Rdram, p, v); return; }
        Write32(p, (uint)(v >> 32));
        Write32(p + 4, (uint)v);
    }
}
