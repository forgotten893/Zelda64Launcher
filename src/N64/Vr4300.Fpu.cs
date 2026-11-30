namespace N64;

/// <summary>COP1: the floating-point unit. Registers are 64 bits; with Status.FR = 0 they pair up (odd singles live
/// in the high half of the even register), with FR = 1 there are 32 independent registers.</summary>
public sealed partial class Vr4300
{
    public readonly ulong[] Fpr = new ulong[32];
    public uint Fcr31;
    private bool _fr;

    private void InitFpu() => Fcr31 = 0x01000800;

    private void UpdateFpuMode() => _fr = (Cop0[Status] & 0x04000000) != 0;

    private bool FpuUsable() => (Cop0[Status] & 0x20000000) != 0;

    private uint GetW(int r) => _fr ? (uint)Fpr[r] : (r & 1) != 0 ? (uint)(Fpr[r & ~1] >> 32) : (uint)Fpr[r];

    private void SetW(int r, uint v)
    {
        if (!_fr && (r & 1) != 0) { int e = r & ~1; Fpr[e] = (Fpr[e] & 0xFFFFFFFFUL) | ((ulong)v << 32); }
        else Fpr[r] = (Fpr[r] & 0xFFFFFFFF00000000UL) | v;
    }

    private ulong GetL(int r) => _fr ? Fpr[r] : Fpr[r & ~1];
    private void SetL(int r, ulong v) { if (_fr) Fpr[r] = v; else Fpr[r & ~1] = v; }

    private float GetS(int r) => BitConverter.UInt32BitsToSingle(GetW(r));
    private void SetS(int r, float v) => SetW(r, BitConverter.SingleToUInt32Bits(v));
    private double GetD(int r) => BitConverter.UInt64BitsToDouble(GetL(r));
    private void SetD(int r, double v) => SetL(r, BitConverter.DoubleToUInt64Bits(v));

    private void Lwc1(uint instr)
    {
        if (!FpuUsable()) { CopUnusable(1); return; }
        if (Load32(EffAddr(instr), out uint v)) SetW((int)(instr >> 16) & 31, v);
    }

    private void Ldc1(uint instr)
    {
        if (!FpuUsable()) { CopUnusable(1); return; }
        if (Load64(EffAddr(instr), out ulong v)) SetL((int)(instr >> 16) & 31, v);
    }

    private void Swc1(uint instr)
    {
        if (!FpuUsable()) { CopUnusable(1); return; }
        Store32(EffAddr(instr), GetW((int)(instr >> 16) & 31));
    }

    private void Sdc1(uint instr)
    {
        if (!FpuUsable()) { CopUnusable(1); return; }
        Store64(EffAddr(instr), GetL((int)(instr >> 16) & 31));
    }

    private void Cop1Op(uint instr)
    {
        if (!FpuUsable()) { CopUnusable(1); return; }
        int fmt = (int)(instr >> 21) & 31;
        int ft = (int)(instr >> 16) & 31;
        int fs = (int)(instr >> 11) & 31;
        int fd = (int)(instr >> 6) & 31;
        switch (fmt)
        {
            case 0x00: Gpr[ft] = SExt32(GetW(fs)); return;                // MFC1
            case 0x01: Gpr[ft] = GetL(fs); return;                        // DMFC1
            case 0x02: Gpr[ft] = SExt32(fs == 31 ? Fcr31 : fs == 0 ? 0xA00u : 0); return; // CFC1
            case 0x04: SetW(fs, (uint)Gpr[ft]); return;                   // MTC1
            case 0x05: SetL(fs, Gpr[ft]); return;                         // DMTC1
            case 0x06: if (fs == 31) Fcr31 = (uint)Gpr[ft] & 0x0183FFFF; return; // CTC1
            case 0x08: // BC1F / BC1T / BC1FL / BC1TL
            {
                bool c = (Fcr31 & 0x00800000) != 0;
                bool tf = (instr & 0x10000) != 0;
                bool likely = (instr & 0x20000) != 0;
                if (likely) BranchLikely(c == tf, instr); else Branch(c == tf, instr);
                return;
            }
            case 0x10: SingleOp(instr, fs, ft, fd); return;
            case 0x11: DoubleOp(instr, fs, ft, fd); return;
            case 0x14: // W
                switch (instr & 0x3F)
                {
                    case 0x20: SetS(fd, (int)GetW(fs)); return;
                    case 0x21: SetD(fd, (int)GetW(fs)); return;
                }
                break;
            case 0x15: // L
                switch (instr & 0x3F)
                {
                    case 0x20: SetS(fd, (long)GetL(fs)); return;
                    case 0x21: SetD(fd, (long)GetL(fs)); return;
                }
                break;
        }
        Exception(ExcReserved);
    }

    private void SingleOp(uint instr, int fs, int ft, int fd)
    {
        float a = GetS(fs), b = GetS(ft);
        switch (instr & 0x3F)
        {
            case 0x00: SetS(fd, a + b); return;
            case 0x01: SetS(fd, a - b); return;
            case 0x02: SetS(fd, a * b); return;
            case 0x03: SetS(fd, a / b); return;
            case 0x04: SetS(fd, MathF.Sqrt(a)); return;
            case 0x05: SetS(fd, MathF.Abs(a)); return;
            case 0x06: SetW(fd, GetW(fs)); return;
            case 0x07: SetS(fd, -a); return;
            case 0x08: SetL(fd, (ulong)(long)Math.Round(a, MidpointRounding.ToEven)); return;
            case 0x09: SetL(fd, (ulong)(long)MathF.Truncate(a)); return;
            case 0x0A: SetL(fd, (ulong)(long)MathF.Ceiling(a)); return;
            case 0x0B: SetL(fd, (ulong)(long)MathF.Floor(a)); return;
            case 0x0C: SetW(fd, (uint)(int)MathF.Round(a, MidpointRounding.ToEven)); return;
            case 0x0D: SetW(fd, (uint)(int)MathF.Truncate(a)); return;
            case 0x0E: SetW(fd, (uint)(int)MathF.Ceiling(a)); return;
            case 0x0F: SetW(fd, (uint)(int)MathF.Floor(a)); return;
            case 0x21: SetD(fd, a); return;
            case 0x24: SetW(fd, (uint)(int)RoundByMode(a)); return;
            case 0x25: SetL(fd, (ulong)(long)RoundByMode(a)); return;
        }
        if ((instr & 0x30) == 0x30) { FpCompare(a, b, (int)instr & 0xF); return; }
        Exception(ExcReserved);
    }

    private void DoubleOp(uint instr, int fs, int ft, int fd)
    {
        double a = GetD(fs), b = GetD(ft);
        switch (instr & 0x3F)
        {
            case 0x00: SetD(fd, a + b); return;
            case 0x01: SetD(fd, a - b); return;
            case 0x02: SetD(fd, a * b); return;
            case 0x03: SetD(fd, a / b); return;
            case 0x04: SetD(fd, Math.Sqrt(a)); return;
            case 0x05: SetD(fd, Math.Abs(a)); return;
            case 0x06: SetL(fd, GetL(fs)); return;
            case 0x07: SetD(fd, -a); return;
            case 0x08: SetL(fd, (ulong)(long)Math.Round(a, MidpointRounding.ToEven)); return;
            case 0x09: SetL(fd, (ulong)(long)Math.Truncate(a)); return;
            case 0x0A: SetL(fd, (ulong)(long)Math.Ceiling(a)); return;
            case 0x0B: SetL(fd, (ulong)(long)Math.Floor(a)); return;
            case 0x0C: SetW(fd, (uint)(int)Math.Round(a, MidpointRounding.ToEven)); return;
            case 0x0D: SetW(fd, (uint)(int)Math.Truncate(a)); return;
            case 0x0E: SetW(fd, (uint)(int)Math.Ceiling(a)); return;
            case 0x0F: SetW(fd, (uint)(int)Math.Floor(a)); return;
            case 0x20: SetS(fd, (float)a); return;
            case 0x24: SetW(fd, (uint)(int)RoundByMode(a)); return;
            case 0x25: SetL(fd, (ulong)(long)RoundByMode(a)); return;
        }
        if ((instr & 0x30) == 0x30) { FpCompare(a, b, (int)instr & 0xF); return; }
        Exception(ExcReserved);
    }

    /// <summary>CVT.W / CVT.L use the rounding mode in FCR31 (RM bits).</summary>
    private double RoundByMode(double v) => (Fcr31 & 3) switch
    {
        0 => Math.Round(v, MidpointRounding.ToEven),
        1 => Math.Truncate(v),
        2 => Math.Ceiling(v),
        _ => Math.Floor(v),
    };

    private void FpCompare(double a, double b, int cond)
    {
        bool unordered = double.IsNaN(a) || double.IsNaN(b);
        bool r = ((cond & 1) != 0 && unordered) || ((cond & 2) != 0 && !unordered && a == b) || ((cond & 4) != 0 && !unordered && a < b);
        if (r) Fcr31 |= 0x00800000; else Fcr31 &= ~0x00800000u;
    }
}
