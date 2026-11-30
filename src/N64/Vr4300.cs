using System.Numerics;
using System.Runtime.CompilerServices;

namespace N64;

/// <summary>
/// NEC VR4300 (MIPS III) interpreter: 64-bit integer unit, COP0 with TLB and exceptions, COP1 FPU (Vr4300.Fpu.cs).
/// One instruction costs one cycle; COUNT advances every second cycle as on the hardware. Branch-to-self idle loops
/// (the OS idle thread) are skipped to the next scheduled event instead of being executed.
/// </summary>
public sealed partial class Vr4300
{
    private readonly Machine _m;

    public readonly ulong[] Gpr = new ulong[32];
    public ulong Hi, Lo;

    /// <summary>Address of the next instruction to execute.</summary>
    public uint Pc;
    private uint _next;
    private bool _nextIsDelaySlot;

    // State of the instruction being executed (for exceptions).
    private uint _curPc;
    private bool _inDelaySlot;

    private bool _llBit;

    /// <summary>Instructions executed (excludes skipped idle time).</summary>
    public long Instructions;

    /// <summary>Optional hook called before an instruction at a watched address executes (debugging, patches).
    /// Return true when the hook has handled the call itself (the CPU then returns to RA as if the function ran).</summary>
    public Func<Vr4300, uint, bool>? FunctionHook;
    public HashSet<uint>? HookAddresses;

    public Vr4300(Machine m)
    {
        _m = m;
        InitCop0();
        InitFpu();
    }

    public void ResetForHleBoot(uint entry)
    {
        Array.Clear(Gpr);
        // Register state left by IPL3 (CIC-6105).
        Gpr[6] = 0xFFFFFFFFA4001F0C; Gpr[7] = 0xFFFFFFFFA4001F08; Gpr[8] = 0xC0; Gpr[10] = 0x40;
        Gpr[11] = 0xFFFFFFFFA4000040;
        Gpr[19] = 0; Gpr[20] = 1; Gpr[21] = 0; Gpr[22] = 0x91; Gpr[23] = 0;
        Gpr[29] = 0xFFFFFFFFA4001FF0;
        Gpr[5] = 0xFFFFFFFFDECAAAD1; Gpr[14] = 0x000000000CF85C13; Gpr[24] = 2; Gpr[25] = 0x00000000465E3F72;
        Gpr[31] = 0xFFFFFFFFA4001550;
        Cop0[Status] = 0x34000000;
        Cop0[Config] = 0x0006E463;
        Cop0[Random] = 31;
        Cop0[PRId] = 0x00000B22;
        _countOffset = 0x5000;
        Fcr31 = 0x01000800;
        UpdateFpuMode();
        UpdateIrq();
        RescheduleCompare();
        Pc = entry;
        _next = entry + 4;
        _nextIsDelaySlot = false;
    }

    /// <summary>Placeholder for a decoded-instruction cache: called when DMA overwrites RDRAM.</summary>
    public void InvalidateRange(uint address, uint length) { }

    // ------------------------------------------------------------------ main loop
    public void Run(long until)
    {
        var m = _m;
        var gpr = Gpr;
        while (m.Cycles < m.NextEventTime)
        {
            if (_irqLive)
            {
                _curPc = Pc; _inDelaySlot = _nextIsDelaySlot;
                Exception(ExcInterrupt);
            }

            _curPc = Pc;
            _inDelaySlot = _nextIsDelaySlot;
            _nextIsDelaySlot = false;

            if (HookAddresses != null && HookAddresses.Contains(Pc) && FunctionHook!(this, Pc))
            {
                // The hook replaced the function: return to the caller.
                Pc = (uint)gpr[31];
                _next = Pc + 4;
                m.Cycles++;
                continue;
            }

            uint instr;
            if ((Pc & 0xC0000000) == 0x80000000 && (Pc & 0x1FFFFFFF) < Machine.RdramSize && (Pc & 3) == 0)
                instr = BigEndian.Read32(m.Rdram, Pc & 0x1FFFFFFF);
            else if (!FetchSlow(out instr))
            {
                m.Cycles++;
                continue;
            }

            Pc = _next;
            _next += 4;
            Execute(instr);
            gpr[0] = 0;
            m.Cycles++;
            Instructions++;
        }
    }

    private bool FetchSlow(out uint instr)
    {
        instr = 0;
        if ((Pc & 3) != 0) { AddressError(Pc, load: true); return false; }
        if (!Translate(Pc, write: false, out uint p, isFetch: true)) return false;
        instr = _m.Read32(p);
        return true;
    }

    // ------------------------------------------------------------------ helpers
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SExt32(uint v) => (ulong)(long)(int)v;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SExt16(uint v) => (ulong)(long)(short)v;

    private void Branch(bool taken, uint instr)
    {
        _nextIsDelaySlot = true;
        if (taken)
        {
            uint target = Pc + ((uint)(int)(short)instr << 2);
            _next = target;
            if (target == _curPc) IdleLoop();
        }
    }

    private void BranchLikely(bool taken, uint instr)
    {
        if (taken)
        {
            _nextIsDelaySlot = true;
            uint target = Pc + ((uint)(int)(short)instr << 2);
            _next = target;
            if (target == _curPc) IdleLoop();
        }
        else
        {
            // Not taken: the delay slot is skipped.
            Pc = _next;
            _next += 4;
        }
    }

    private void Jump(uint target)
    {
        _nextIsDelaySlot = true;
        _next = target;
        if (target == _curPc) IdleLoop();
    }

    /// <summary>A jump or branch to itself with a NOP in the delay slot never does anything until an interrupt:
    /// skip straight to the next event.</summary>
    private void IdleLoop()
    {
        if (!TryReadInstruction(Pc, out uint slot) || slot != 0) return;
        long skipTo = _m.NextEventTime - 1;
        if (skipTo > _m.Cycles)
        {
            _m.IdleCyclesSkipped += skipTo - _m.Cycles;
            _m.Cycles = skipTo;
        }
    }

    private bool TryReadInstruction(uint va, out uint instr)
    {
        instr = 0;
        if ((va & 0xC0000000) != 0x80000000) return false;
        uint p = va & 0x1FFFFFFF;
        if (p >= Machine.RdramSize) return false;
        instr = BigEndian.Read32(_m.Rdram, p);
        return true;
    }

    // ------------------------------------------------------------------ memory access
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Addr(uint va, bool write, out uint p)
    {
        if ((va & 0xC0000000) == 0x80000000) { p = va & 0x1FFFFFFF; return true; }
        return Translate(va, write, out p, isFetch: false);
    }

    private bool Load8(uint va, out ulong v, bool signed)
    {
        if (!Addr(va, false, out uint p)) { v = 0; return false; }
        byte b = _m.Read8(p);
        v = signed ? (ulong)(long)(sbyte)b : b;
        return true;
    }

    private bool Load16(uint va, out ulong v, bool signed)
    {
        if ((va & 1) != 0) { AddressError(va, load: true); v = 0; return false; }
        if (!Addr(va, false, out uint p)) { v = 0; return false; }
        ushort h = _m.Read16(p);
        v = signed ? (ulong)(long)(short)h : h;
        return true;
    }

    private bool Load32(uint va, out uint v)
    {
        if ((va & 3) != 0) { AddressError(va, load: true); v = 0; return false; }
        if (!Addr(va, false, out uint p)) { v = 0; return false; }
        v = _m.Read32(p);
        return true;
    }

    private bool Load64(uint va, out ulong v)
    {
        if ((va & 7) != 0) { AddressError(va, load: true); v = 0; return false; }
        if (!Addr(va, false, out uint p)) { v = 0; return false; }
        v = _m.Read64(p);
        return true;
    }

    private void Store8(uint va, byte v) { if (Addr(va, true, out uint p)) _m.Write8(p, v); }

    private void Store16(uint va, ushort v)
    {
        if ((va & 1) != 0) { AddressError(va, load: false); return; }
        if (Addr(va, true, out uint p)) _m.Write16(p, v);
    }

    private void Store32(uint va, uint v)
    {
        if ((va & 3) != 0) { AddressError(va, load: false); return; }
        if (Addr(va, true, out uint p)) _m.Write32(p, v);
    }

    private void Store64(uint va, ulong v)
    {
        if ((va & 7) != 0) { AddressError(va, load: false); return; }
        if (Addr(va, true, out uint p)) _m.Write64(p, v);
    }

    // ------------------------------------------------------------------ execute
    private void Execute(uint instr)
    {
        var gpr = Gpr;
        int rs = (int)(instr >> 21) & 31;
        int rt = (int)(instr >> 16) & 31;
        uint imm = instr & 0xFFFF;
        switch (instr >> 26)
        {
            case 0x00: Special(instr); break;
            case 0x01: RegImm(instr); break;
            case 0x02: Jump((Pc & 0xF0000000) | ((instr & 0x3FFFFFF) << 2)); break;
            case 0x03: gpr[31] = SExt32(_curPc + 8); Jump((Pc & 0xF0000000) | ((instr & 0x3FFFFFF) << 2)); break;
            case 0x04: Branch(gpr[rs] == gpr[rt], instr); break;
            case 0x05: Branch(gpr[rs] != gpr[rt], instr); break;
            case 0x06: Branch((long)gpr[rs] <= 0, instr); break;
            case 0x07: Branch((long)gpr[rs] > 0, instr); break;
            case 0x08: // ADDI
            {
                int a = (int)gpr[rs], b = (short)imm, r = a + b;
                if (((a ^ r) & (b ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rt] = (ulong)(long)r;
                break;
            }
            case 0x09: gpr[rt] = SExt32((uint)gpr[rs] + (uint)(int)(short)imm); break;
            case 0x0A: gpr[rt] = (long)gpr[rs] < (long)(short)imm ? 1UL : 0; break;
            case 0x0B: gpr[rt] = gpr[rs] < (ulong)(long)(short)imm ? 1UL : 0; break;
            case 0x0C: gpr[rt] = gpr[rs] & imm; break;
            case 0x0D: gpr[rt] = gpr[rs] | imm; break;
            case 0x0E: gpr[rt] = gpr[rs] ^ imm; break;
            case 0x0F: gpr[rt] = SExt32(imm << 16); break;
            case 0x10: Cop0Op(instr); break;
            case 0x11: Cop1Op(instr); break;
            case 0x12: CopUnusable(2); break;
            case 0x14: BranchLikely(gpr[rs] == gpr[rt], instr); break;
            case 0x15: BranchLikely(gpr[rs] != gpr[rt], instr); break;
            case 0x16: BranchLikely((long)gpr[rs] <= 0, instr); break;
            case 0x17: BranchLikely((long)gpr[rs] > 0, instr); break;
            case 0x18: // DADDI
            {
                long a = (long)gpr[rs], b = (short)imm, r = a + b;
                if (((a ^ r) & (b ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rt] = (ulong)r;
                break;
            }
            case 0x19: gpr[rt] = gpr[rs] + (ulong)(long)(short)imm; break;
            case 0x1A: Ldl(instr); break;
            case 0x1B: Ldr(instr); break;
            case 0x20: { if (Load8(EffAddr(instr), out ulong v, true)) gpr[rt] = v; break; }
            case 0x21: { if (Load16(EffAddr(instr), out ulong v, true)) gpr[rt] = v; break; }
            case 0x22: Lwl(instr); break;
            case 0x23: { if (Load32(EffAddr(instr), out uint v)) gpr[rt] = SExt32(v); break; }
            case 0x24: { if (Load8(EffAddr(instr), out ulong v, false)) gpr[rt] = v; break; }
            case 0x25: { if (Load16(EffAddr(instr), out ulong v, false)) gpr[rt] = v; break; }
            case 0x26: Lwr(instr); break;
            case 0x27: { if (Load32(EffAddr(instr), out uint v)) gpr[rt] = v; break; }
            case 0x28: Store8(EffAddr(instr), (byte)gpr[rt]); break;
            case 0x29: Store16(EffAddr(instr), (ushort)gpr[rt]); break;
            case 0x2A: Swl(instr); break;
            case 0x2B: Store32(EffAddr(instr), (uint)gpr[rt]); break;
            case 0x2C: Sdl(instr); break;
            case 0x2D: Sdr(instr); break;
            case 0x2E: Swr(instr); break;
            case 0x2F: break; // CACHE: no caches are modelled
            case 0x30: // LL
            {
                uint va = EffAddr(instr);
                if (Load32(va, out uint v)) { gpr[rt] = SExt32(v); _llBit = true; if (Addr(va, false, out uint p)) Cop0[LLAddr] = p >> 4; }
                break;
            }
            case 0x31: Lwc1(instr); break;
            case 0x34: // LLD
            {
                uint va = EffAddr(instr);
                if (Load64(va, out ulong v)) { gpr[rt] = v; _llBit = true; if (Addr(va, false, out uint p)) Cop0[LLAddr] = p >> 4; }
                break;
            }
            case 0x35: Ldc1(instr); break;
            case 0x37: { if (Load64(EffAddr(instr), out ulong v)) gpr[rt] = v; break; }
            case 0x38: // SC
                if (_llBit) Store32(EffAddr(instr), (uint)gpr[rt]);
                gpr[rt] = _llBit ? 1UL : 0;
                break;
            case 0x39: Swc1(instr); break;
            case 0x3C: // SCD
                if (_llBit) Store64(EffAddr(instr), gpr[rt]);
                gpr[rt] = _llBit ? 1UL : 0;
                break;
            case 0x3D: Sdc1(instr); break;
            case 0x3F: Store64(EffAddr(instr), gpr[rt]); break;
            default: Exception(ExcReserved); break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint EffAddr(uint instr) => (uint)(Gpr[(instr >> 21) & 31] + (ulong)(long)(short)instr);

    private void Special(uint instr)
    {
        var gpr = Gpr;
        int rs = (int)(instr >> 21) & 31;
        int rt = (int)(instr >> 16) & 31;
        int rd = (int)(instr >> 11) & 31;
        int sa = (int)(instr >> 6) & 31;
        switch (instr & 0x3F)
        {
            case 0x00: gpr[rd] = SExt32((uint)gpr[rt] << sa); break;
            case 0x02: gpr[rd] = SExt32((uint)gpr[rt] >> sa); break;
            case 0x03: gpr[rd] = (ulong)(long)((long)gpr[rt] >> sa); gpr[rd] = SExt32((uint)gpr[rd]); break;
            case 0x04: gpr[rd] = SExt32((uint)gpr[rt] << (int)(gpr[rs] & 31)); break;
            case 0x06: gpr[rd] = SExt32((uint)gpr[rt] >> (int)(gpr[rs] & 31)); break;
            case 0x07: gpr[rd] = SExt32((uint)(int)((long)gpr[rt] >> (int)(gpr[rs] & 31))); break;
            case 0x08: Jump((uint)gpr[rs]); break;
            case 0x09: { uint t = (uint)gpr[rs]; gpr[rd] = SExt32(_curPc + 8); Jump(t); break; }
            case 0x0C: Exception(ExcSyscall); break;
            case 0x0D: Exception(ExcBreak); break;
            case 0x0F: break; // SYNC
            case 0x10: gpr[rd] = Hi; break;
            case 0x11: Hi = gpr[rs]; break;
            case 0x12: gpr[rd] = Lo; break;
            case 0x13: Lo = gpr[rs]; break;
            case 0x14: gpr[rd] = gpr[rt] << (int)(gpr[rs] & 63); break;
            case 0x16: gpr[rd] = gpr[rt] >> (int)(gpr[rs] & 63); break;
            case 0x17: gpr[rd] = (ulong)((long)gpr[rt] >> (int)(gpr[rs] & 63)); break;
            case 0x18: // MULT
            {
                long r = (long)(int)gpr[rs] * (int)gpr[rt];
                Lo = SExt32((uint)r); Hi = SExt32((uint)(r >> 32));
                break;
            }
            case 0x19: // MULTU
            {
                ulong r = (ulong)(uint)gpr[rs] * (uint)gpr[rt];
                Lo = SExt32((uint)r); Hi = SExt32((uint)(r >> 32));
                break;
            }
            case 0x1A: // DIV
            {
                int a = (int)gpr[rs], b = (int)gpr[rt];
                if (b == 0) { Lo = a >= 0 ? ulong.MaxValue : 1; Hi = SExt32((uint)a); }
                else if (a == int.MinValue && b == -1) { Lo = SExt32((uint)a); Hi = 0; }
                else { Lo = SExt32((uint)(a / b)); Hi = SExt32((uint)(a % b)); }
                break;
            }
            case 0x1B: // DIVU
            {
                uint a = (uint)gpr[rs], b = (uint)gpr[rt];
                if (b == 0) { Lo = ulong.MaxValue; Hi = SExt32(a); }
                else { Lo = SExt32(a / b); Hi = SExt32(a % b); }
                break;
            }
            case 0x1C: // DMULT
            {
                Int128 r = (Int128)(long)gpr[rs] * (long)gpr[rt];
                Lo = (ulong)r; Hi = (ulong)(r >> 64);
                break;
            }
            case 0x1D: // DMULTU
            {
                ulong hi = Math.BigMul(gpr[rs], gpr[rt], out ulong lo);
                Lo = lo; Hi = hi;
                break;
            }
            case 0x1E: // DDIV
            {
                long a = (long)gpr[rs], b = (long)gpr[rt];
                if (b == 0) { Lo = a >= 0 ? ulong.MaxValue : 1; Hi = (ulong)a; }
                else if (a == long.MinValue && b == -1) { Lo = (ulong)a; Hi = 0; }
                else { Lo = (ulong)(a / b); Hi = (ulong)(a % b); }
                break;
            }
            case 0x1F: // DDIVU
            {
                ulong a = gpr[rs], b = gpr[rt];
                if (b == 0) { Lo = ulong.MaxValue; Hi = a; }
                else { Lo = a / b; Hi = a % b; }
                break;
            }
            case 0x20: // ADD
            {
                int a = (int)gpr[rs], b = (int)gpr[rt], r = a + b;
                if (((a ^ r) & (b ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rd] = (ulong)(long)r;
                break;
            }
            case 0x21: gpr[rd] = SExt32((uint)gpr[rs] + (uint)gpr[rt]); break;
            case 0x22: // SUB
            {
                int a = (int)gpr[rs], b = (int)gpr[rt], r = a - b;
                if (((a ^ b) & (a ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rd] = (ulong)(long)r;
                break;
            }
            case 0x23: gpr[rd] = SExt32((uint)gpr[rs] - (uint)gpr[rt]); break;
            case 0x24: gpr[rd] = gpr[rs] & gpr[rt]; break;
            case 0x25: gpr[rd] = gpr[rs] | gpr[rt]; break;
            case 0x26: gpr[rd] = gpr[rs] ^ gpr[rt]; break;
            case 0x27: gpr[rd] = ~(gpr[rs] | gpr[rt]); break;
            case 0x2A: gpr[rd] = (long)gpr[rs] < (long)gpr[rt] ? 1UL : 0; break;
            case 0x2B: gpr[rd] = gpr[rs] < gpr[rt] ? 1UL : 0; break;
            case 0x2C: // DADD
            {
                long a = (long)gpr[rs], b = (long)gpr[rt], r = a + b;
                if (((a ^ r) & (b ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rd] = (ulong)r;
                break;
            }
            case 0x2D: gpr[rd] = gpr[rs] + gpr[rt]; break;
            case 0x2E: // DSUB
            {
                long a = (long)gpr[rs], b = (long)gpr[rt], r = a - b;
                if (((a ^ b) & (a ^ r)) < 0) { Exception(ExcOverflow); break; }
                gpr[rd] = (ulong)r;
                break;
            }
            case 0x2F: gpr[rd] = gpr[rs] - gpr[rt]; break;
            case 0x30: if ((long)gpr[rs] >= (long)gpr[rt]) Exception(ExcTrap); break;
            case 0x31: if (gpr[rs] >= gpr[rt]) Exception(ExcTrap); break;
            case 0x32: if ((long)gpr[rs] < (long)gpr[rt]) Exception(ExcTrap); break;
            case 0x33: if (gpr[rs] < gpr[rt]) Exception(ExcTrap); break;
            case 0x34: if (gpr[rs] == gpr[rt]) Exception(ExcTrap); break;
            case 0x36: if (gpr[rs] != gpr[rt]) Exception(ExcTrap); break;
            case 0x38: gpr[rd] = gpr[rt] << sa; break;
            case 0x3A: gpr[rd] = gpr[rt] >> sa; break;
            case 0x3B: gpr[rd] = (ulong)((long)gpr[rt] >> sa); break;
            case 0x3C: gpr[rd] = gpr[rt] << (sa + 32); break;
            case 0x3E: gpr[rd] = gpr[rt] >> (sa + 32); break;
            case 0x3F: gpr[rd] = (ulong)((long)gpr[rt] >> (sa + 32)); break;
            default: Exception(ExcReserved); break;
        }
    }

    private void RegImm(uint instr)
    {
        var gpr = Gpr;
        int rs = (int)(instr >> 21) & 31;
        long v = (long)gpr[rs];
        long imm = (short)instr;
        switch ((instr >> 16) & 31)
        {
            case 0x00: Branch(v < 0, instr); break;
            case 0x01: Branch(v >= 0, instr); break;
            case 0x02: BranchLikely(v < 0, instr); break;
            case 0x03: BranchLikely(v >= 0, instr); break;
            case 0x08: if (v >= imm) Exception(ExcTrap); break;
            case 0x09: if ((ulong)v >= (ulong)imm) Exception(ExcTrap); break;
            case 0x0A: if (v < imm) Exception(ExcTrap); break;
            case 0x0B: if ((ulong)v < (ulong)imm) Exception(ExcTrap); break;
            case 0x0C: if (v == imm) Exception(ExcTrap); break;
            case 0x0E: if (v != imm) Exception(ExcTrap); break;
            case 0x10: gpr[31] = SExt32(_curPc + 8); Branch(v < 0, instr); break;
            case 0x11: gpr[31] = SExt32(_curPc + 8); Branch(v >= 0, instr); break;
            case 0x12: gpr[31] = SExt32(_curPc + 8); BranchLikely(v < 0, instr); break;
            case 0x13: gpr[31] = SExt32(_curPc + 8); BranchLikely(v >= 0, instr); break;
            default: Exception(ExcReserved); break;
        }
    }

    // Unaligned loads/stores (big-endian). Shift amounts never reach the width, so C#'s masked shifts are safe.
    private void Lwl(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load32(va & ~3u, out uint mem)) return;
        int sh = (int)(va & 3) * 8;
        uint keep = sh == 0 ? 0 : (uint)Gpr[rt] & ((1u << sh) - 1);
        Gpr[rt] = SExt32((mem << sh) | keep);
    }

    private void Lwr(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load32(va & ~3u, out uint mem)) return;
        int sh = (int)(3 - (va & 3)) * 8;
        uint mask = 0xFFFFFFFFu >> sh;
        Gpr[rt] = SExt32(((uint)Gpr[rt] & ~mask) | (mem >> sh));
    }

    private void Swl(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load32(va & ~3u, out uint mem)) return;
        int sh = (int)(va & 3) * 8;
        uint mask = 0xFFFFFFFFu >> sh;
        Store32(va & ~3u, (mem & ~mask) | ((uint)Gpr[rt] >> sh));
    }

    private void Swr(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load32(va & ~3u, out uint mem)) return;
        int sh = (int)(3 - (va & 3)) * 8;
        uint keep = sh == 0 ? 0 : mem & ((1u << sh) - 1);
        Store32(va & ~3u, ((uint)Gpr[rt] << sh) | keep);
    }

    private void Ldl(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load64(va & ~7u, out ulong mem)) return;
        int sh = (int)(va & 7) * 8;
        ulong keep = sh == 0 ? 0 : Gpr[rt] & ((1UL << sh) - 1);
        Gpr[rt] = (mem << sh) | keep;
    }

    private void Ldr(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load64(va & ~7u, out ulong mem)) return;
        int sh = (int)(7 - (va & 7)) * 8;
        ulong mask = ulong.MaxValue >> sh;
        Gpr[rt] = (Gpr[rt] & ~mask) | (mem >> sh);
    }

    private void Sdl(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load64(va & ~7u, out ulong mem)) return;
        int sh = (int)(va & 7) * 8;
        ulong mask = ulong.MaxValue >> sh;
        Store64(va & ~7u, (mem & ~mask) | (Gpr[rt] >> sh));
    }

    private void Sdr(uint instr)
    {
        uint va = EffAddr(instr);
        int rt = (int)(instr >> 16) & 31;
        if (!Load64(va & ~7u, out ulong mem)) return;
        int sh = (int)(7 - (va & 7)) * 8;
        ulong keep = sh == 0 ? 0 : mem & ((1UL << sh) - 1);
        Store64(va & ~7u, (Gpr[rt] << sh) | keep);
    }

    /// <summary>Reads a register as a signed 32-bit value (debugging and hooks).</summary>
    public int R32(int r) => (int)Gpr[r];
}
