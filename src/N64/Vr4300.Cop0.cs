namespace N64;

/// <summary>COP0: system control (status, exceptions, COUNT/COMPARE timer) and the 32-entry TLB.</summary>
public sealed partial class Vr4300
{
    public const int Index = 0, Random = 1, EntryLo0 = 2, EntryLo1 = 3, Context = 4, PageMask = 5, Wired = 6,
        BadVAddr = 8, Count = 9, EntryHi = 10, Compare = 11, Status = 12, Cause = 13, Epc = 14, PRId = 15,
        Config = 16, LLAddr = 17, WatchLo = 18, WatchHi = 19, XContext = 20, TagLo = 28, TagHi = 29, ErrorEpc = 30;

    private const int ExcInterrupt = 0, ExcTlbMod = 1, ExcTlbLoad = 2, ExcTlbStore = 3, ExcAddrLoad = 4,
        ExcAddrStore = 5, ExcSyscall = 8, ExcBreak = 9, ExcReserved = 10, ExcCopUnusable = 11, ExcOverflow = 12,
        ExcTrap = 13, ExcFpe = 15;

    public readonly ulong[] Cop0 = new ulong[32];
    private long _countOffset;
    private bool _irqLive;

    /// <summary>Exceptions taken, by exception code (debugging).</summary>
    public readonly long[] ExceptionCounts = new long[32];

    private struct TlbEntry
    {
        public uint PageMask, EntryHi, Lo0, Lo1;
        public bool Global => (Lo0 & Lo1 & 1) != 0;
    }

    private readonly TlbEntry[] _tlb = new TlbEntry[32];

    private void InitCop0()
    {
        Cop0[Status] = 0x34000000;
        Cop0[PRId] = 0xB22;
        Cop0[Config] = 0x0006E463;
    }

    private uint CountNow => (uint)((_m.Cycles >> 1) + _countOffset);

    /// <summary>Raises or clears a hardware interrupt line (IP2 = RCP, IP7 = timer).</summary>
    internal void SetInterruptPending(int line, bool on)
    {
        if (on) Cop0[Cause] |= 1UL << (8 + line);
        else Cop0[Cause] &= ~(1UL << (8 + line));
        UpdateIrq();
    }

    private void UpdateIrq()
    {
        ulong s = Cop0[Status];
        _irqLive = (s & 1) != 0 && (s & 6) == 0 && (Cop0[Cause] & s & 0xFF00) != 0;
        if (_irqLive && _m.NextEventTime > _m.Cycles)
        {
            // Make the run loop notice the interrupt right away.
        }
    }

    internal void OnCompareEvent()
    {
        SetInterruptPending(7, true);
        RescheduleCompare();
    }

    private void RescheduleCompare()
    {
        uint delta = (uint)Cop0[Compare] - CountNow;
        if (delta == 0) delta = uint.MaxValue;
        _m.Schedule(Machine.Event.Compare, _m.Cycles + (long)delta * 2);
    }

    private ulong ReadCop0(int r) => r switch
    {
        Count => CountNow,
        Random => (ulong)RandomIndex(),
        _ => Cop0[r],
    };

    private int RandomIndex()
    {
        int wired = (int)(Cop0[Wired] & 31);
        int span = 32 - wired;
        if (span <= 0) return 31;
        return 31 - (int)((ulong)Instructions % (ulong)span);
    }

    private void WriteCop0(int r, ulong v)
    {
        switch (r)
        {
            case Count:
                _countOffset = (long)(uint)v - (_m.Cycles >> 1);
                RescheduleCompare();
                break;
            case Compare:
                Cop0[Compare] = (uint)v;
                SetInterruptPending(7, false);
                RescheduleCompare();
                break;
            case Status:
                Cop0[Status] = (uint)v;
                UpdateFpuMode();
                UpdateIrq();
                break;
            case Cause:
                // Only the two software interrupt bits are writable.
                Cop0[Cause] = (Cop0[Cause] & ~0x300UL) | (v & 0x300);
                UpdateIrq();
                break;
            case Index: Cop0[Index] = v & 0x8000003F; break;
            case EntryLo0: case EntryLo1: Cop0[r] = v & 0x3FFFFFFF; break;
            case PageMask: Cop0[PageMask] = v & 0x01FFE000; break;
            case Wired: Cop0[Wired] = v & 31; break;
            case EntryHi: Cop0[EntryHi] = v & 0xC00000FFFFFFE0FFUL; break;
            case Context: Cop0[Context] = (Cop0[Context] & 0x7FFFF0) | (v & ~0x7FFFF0UL); break;
            case PRId: case BadVAddr: break; // read only
            default: Cop0[r] = v; break;
        }
    }

    private void Cop0Op(uint instr)
    {
        if (!Cop0Usable()) { CopUnusable(0); return; }
        int rt = (int)(instr >> 16) & 31;
        int rd = (int)(instr >> 11) & 31;
        switch ((instr >> 21) & 31)
        {
            case 0x00: Gpr[rt] = SExt32((uint)ReadCop0(rd)); break; // MFC0
            case 0x01: Gpr[rt] = ReadCop0(rd); break;               // DMFC0
            case 0x04: WriteCop0(rd, SExt32((uint)Gpr[rt])); break; // MTC0
            case 0x05: WriteCop0(rd, Gpr[rt]); break;               // DMTC0
            default:
                if ((instr & (1u << 25)) == 0) { Exception(ExcReserved); break; }
                switch (instr & 0x3F)
                {
                    case 0x01: TlbRead(); break;
                    case 0x02: TlbWrite((int)(Cop0[Index] & 31)); break;
                    case 0x06: TlbWrite(RandomIndex()); break;
                    case 0x08: TlbProbe(); break;
                    case 0x18: Eret(); break;
                    default: Exception(ExcReserved); break;
                }
                break;
        }
    }

    private bool Cop0Usable()
    {
        ulong s = Cop0[Status];
        // Kernel mode (KSU = 0, or EXL/ERL set) or CU0.
        return (s & 0x10000000) != 0 || (s & 0x18) == 0 || (s & 6) != 0;
    }

    private void Eret()
    {
        ulong s = Cop0[Status];
        if ((s & 4) != 0) { Pc = (uint)Cop0[ErrorEpc]; Cop0[Status] = s & ~4UL; }
        else { Pc = (uint)Cop0[Epc]; Cop0[Status] = s & ~2UL; }
        _next = Pc + 4;
        _nextIsDelaySlot = false;
        _llBit = false;
        UpdateIrq();
    }

    // ------------------------------------------------------------------ exceptions
    private void Exception(int code, int copUnit = 0) => Exception(code, copUnit, tlbRefill: false);

    private void Exception(int code, int copUnit, bool tlbRefill)
    {
        ExceptionCounts[code]++;
        ulong status = Cop0[Status];
        bool exl = (status & 2) != 0;
        if (!exl)
        {
            Cop0[Epc] = SExt32(_inDelaySlot ? _curPc - 4 : _curPc);
            if (_inDelaySlot) Cop0[Cause] |= 0x80000000UL; else Cop0[Cause] &= ~0x80000000UL;
        }
        Cop0[Cause] = (Cop0[Cause] & ~0x3000007CUL) | ((ulong)code << 2) | ((ulong)copUnit << 28);
        Cop0[Status] = status | 2;
        uint vectorBase = (status & 0x400000) != 0 ? 0xBFC00200u : 0x80000000u;
        uint offset = tlbRefill && !exl ? 0x000u : 0x180u;
        Pc = vectorBase + offset;
        _next = Pc + 4;
        _nextIsDelaySlot = false;
        UpdateIrq();
    }

    private void CopUnusable(int unit) => Exception(ExcCopUnusable, unit);

    private void AddressError(uint va, bool load)
    {
        Cop0[BadVAddr] = SExt32(va);
        Exception(load ? ExcAddrLoad : ExcAddrStore);
    }

    // ------------------------------------------------------------------ TLB
    private bool Translate(uint va, bool write, out uint p, bool isFetch)
    {
        // kseg0 / kseg1: unmapped.
        if ((va & 0xC0000000) == 0x80000000) { p = va & 0x1FFFFFFF; return true; }
        uint asid = (uint)Cop0[EntryHi] & 0xFF;
        for (int i = 0; i < 32; i++)
        {
            ref var e = ref _tlb[i];
            uint mask = e.PageMask | 0x1FFF;
            if ((va & ~mask) != (e.EntryHi & ~mask & 0xFFFFE000)) continue;
            if (!e.Global && (e.EntryHi & 0xFF) != asid) continue;
            uint half = (mask + 1) >> 1;
            uint lo = (va & half) != 0 ? e.Lo1 : e.Lo0;
            if ((lo & 2) == 0) { TlbException(va, write, refill: false); p = 0; return false; }
            if (write && (lo & 4) == 0) { TlbFill(va); Exception(ExcTlbMod); p = 0; return false; }
            p = ((lo >> 6) << 12) + (va & (half - 1));
            p &= 0x1FFFFFFF;
            return true;
        }
        TlbException(va, write, refill: true);
        p = 0;
        return false;
    }

    private void TlbFill(uint va)
    {
        Cop0[BadVAddr] = SExt32(va);
        Cop0[Context] = (Cop0[Context] & ~0x7FFFF0UL) | ((va >> 9) & 0x7FFFF0);
        Cop0[XContext] = (Cop0[XContext] & ~0x1FFFFFFF0UL) | ((va >> 9) & 0x7FFFFFF0);
        Cop0[EntryHi] = (Cop0[EntryHi] & 0xFF) | SExt32(va & 0xFFFFE000);
    }

    private void TlbException(uint va, bool write, bool refill)
    {
        TlbFill(va);
        Exception(write ? ExcTlbStore : ExcTlbLoad, 0, tlbRefill: refill);
    }

    private void TlbRead()
    {
        ref var e = ref _tlb[(int)(Cop0[Index] & 31)];
        Cop0[PageMask] = e.PageMask;
        Cop0[EntryHi] = SExt32(e.EntryHi & ~(e.PageMask & 0x1FFE000u));
        bool g = e.Global;
        Cop0[EntryLo0] = (e.Lo0 & ~1u) | (g ? 1u : 0);
        Cop0[EntryLo1] = (e.Lo1 & ~1u) | (g ? 1u : 0);
    }

    private void TlbWrite(int i)
    {
        ref var e = ref _tlb[i];
        e.PageMask = (uint)Cop0[PageMask] & 0x01FFE000;
        e.EntryHi = (uint)Cop0[EntryHi] & ~e.PageMask;
        bool g = (Cop0[EntryLo0] & Cop0[EntryLo1] & 1) != 0;
        e.Lo0 = ((uint)Cop0[EntryLo0] & 0x3FFFFFFE) | (g ? 1u : 0);
        e.Lo1 = ((uint)Cop0[EntryLo1] & 0x3FFFFFFE) | (g ? 1u : 0);
    }

    private void TlbProbe()
    {
        uint hi = (uint)Cop0[EntryHi];
        uint asid = hi & 0xFF;
        for (int i = 0; i < 32; i++)
        {
            ref var e = ref _tlb[i];
            uint mask = e.PageMask | 0x1FFF;
            if ((hi & ~mask) != (e.EntryHi & ~mask)) continue;
            if (!e.Global && (e.EntryHi & 0xFF) != asid) continue;
            Cop0[Index] = (ulong)i;
            return;
        }
        Cop0[Index] = 0x80000000;
    }
}
