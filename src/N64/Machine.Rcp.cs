namespace N64;

/// <summary>RCP register interfaces: MI (interrupts), VI (video), AI (audio), PI (cartridge DMA), RI, SI, SP, DP.</summary>
public sealed partial class Machine
{
    // ---------------------------------------------------------------- MI
    [Flags]
    public enum MiIrq : uint { Sp = 1, Si = 2, Ai = 4, Vi = 8, Pi = 16, Dp = 32 }

    private uint _miIntr, _miMask, _miMode;

    /// <summary>Interrupts raised per MI source (bit index), for diagnostics.</summary>
    public readonly long[] MiRaised = new long[6];

    /// <summary>Optional trace sink for diagnostics (register traffic of interest).</summary>
    public Action<string>? Trace;

    public uint MiIntr => _miIntr;
    public uint MiMask => _miMask;

    internal void RaiseMi(MiIrq irq)
    {
        MiRaised[System.Numerics.BitOperations.TrailingZeroCount((uint)irq)]++;
        _miIntr |= (uint)irq;
        UpdateMiLine();
    }
    internal void ClearMi(MiIrq irq) { _miIntr &= ~(uint)irq; UpdateMiLine(); }
    private void UpdateMiLine() => Cpu.SetInterruptPending(2, (_miIntr & _miMask) != 0);

    private uint ReadMi(uint p) => (p & 0xF) switch
    {
        0x0 => _miMode,
        0x4 => 0x02020102, // RCP version
        0x8 => _miIntr,
        _ => _miMask,
    };

    private void WriteMi(uint p, uint v)
    {
        switch (p & 0xF)
        {
            case 0x0:
                _miMode = (_miMode & ~0x7Fu) | (v & 0x7F);
                if ((v & 0x0080) != 0) _miMode &= ~0x80u;
                if ((v & 0x0100) != 0) _miMode |= 0x80;
                if ((v & 0x0200) != 0) _miMode &= ~0x100u;
                if ((v & 0x0400) != 0) _miMode |= 0x100;
                if ((v & 0x0800) != 0) ClearMi(MiIrq.Dp);
                if ((v & 0x1000) != 0) _miMode &= ~0x200u;
                if ((v & 0x2000) != 0) _miMode |= 0x200;
                break;
            case 0xC:
                for (int i = 0; i < 6; i++)
                {
                    if ((v & (1u << (i * 2))) != 0) _miMask &= ~(1u << i);
                    if ((v & (2u << (i * 2))) != 0) _miMask |= 1u << i;
                }
                UpdateMiLine();
                break;
        }
    }

    // ---------------------------------------------------------------- VI
    /// <summary>VI registers (STATUS, ORIGIN, WIDTH, V_INTR, V_CURRENT, BURST, V_SYNC, H_SYNC, LEAP, H_START,
    /// V_START, V_BURST, X_SCALE, Y_SCALE).</summary>
    public readonly uint[] Vi = new uint[14];
    public const int CyclesPerField = CpuHz / 60;
    private long _fieldStart;

    public uint ViOrigin => Vi[1] & 0xFFFFFF;
    public uint ViWidth => Vi[2] & 0xFFF;
    /// <summary>VI pixel format: 0 blank, 2 RGBA5551, 3 RGBA8888.</summary>
    public int ViFormat => (int)(Vi[0] & 3);

    private uint ReadVi(uint p)
    {
        int r = (int)((p & 0xFF) >> 2);
        if (r == 4)
        {
            int lines = Math.Max(2, (int)((Vi[6] & 0x3FF) + 1) / 2);
            long line = (Cycles - _fieldStart) * lines / CyclesPerField;
            return (uint)((line % lines) << 1);
        }
        return r < Vi.Length ? Vi[r] : 0;
    }

    private void WriteVi(uint p, uint v)
    {
        int r = (int)((p & 0xFF) >> 2);
        if (r >= Vi.Length) return;
        if (r == 4) { ClearMi(MiIrq.Vi); return; } // writing V_CURRENT acknowledges the interrupt
        Vi[r] = v;
    }

    private void OnViEvent()
    {
        _fieldStart = Cycles;
        Schedule(Event.Vi, _fieldStart + CyclesPerField);
        Fields++;
        RaiseMi(MiIrq.Vi);
        VerticalInterrupt?.Invoke(this);
    }

    // ---------------------------------------------------------------- AI
    private uint _aiDramAddr, _aiLen, _aiControl, _aiDacRate, _aiBitRate;
    private (uint Addr, uint Len) _aiPlaying, _aiQueued;
    public const int ViClockNtsc = 48_681_812;

    /// <summary>Current audio sample rate requested by the game (Hz).</summary>
    public int AudioFrequency => ViClockNtsc / (int)(_aiDacRate + 1);

    private uint ReadAi(uint p)
    {
        switch (p & 0x1F)
        {
            case 0x04:
                // Remaining length of the playing buffer.
                if (_aiPlaying.Len == 0) return 0;
                long end = _eventTime[(int)Event.AiBuffer];
                if (end == long.MaxValue) return 0;
                long left = end - Cycles;
                long total = BufferCycles(_aiPlaying.Len);
                return total <= 0 ? 0 : (uint)Math.Clamp(_aiPlaying.Len * left / total, 0, _aiPlaying.Len) & ~7u;
            case 0x0C:
                return (_aiQueued.Len != 0 ? 0x80000001u : 0) | (_aiPlaying.Len != 0 ? 0x40000000u : 0) | 0x01100000u;
            default:
                return 0;
        }
    }

    private void WriteAi(uint p, uint v)
    {
        switch (p & 0x1F)
        {
            case 0x00: _aiDramAddr = v & 0xFFFFF8; break;
            case 0x04:
                _aiLen = v & 0x3FFF8;
                if (_aiLen == 0) break;
                if (_aiPlaying.Len == 0) StartAiBuffer((_aiDramAddr, _aiLen));
                else if (_aiQueued.Len == 0) _aiQueued = (_aiDramAddr, _aiLen);
                break;
            case 0x08: _aiControl = v & 1; break;
            case 0x0C: ClearMi(MiIrq.Ai); break;
            case 0x10: _aiDacRate = v & 0x3FFF; break;
            case 0x14: _aiBitRate = v & 0xF; break;
        }
    }

    private long BufferCycles(uint len)
    {
        long samples = len / 4;
        return Math.Max(1, samples * CpuHz / Math.Max(1, AudioFrequency));
    }

    private void StartAiBuffer((uint Addr, uint Len) b)
    {
        _aiPlaying = b;
        Schedule(Event.AiBuffer, Cycles + BufferCycles(b.Len));
        RaiseMi(MiIrq.Ai); // the FIFO has room again: the game may queue the next buffer
        if (AudioBuffer != null && b.Addr + b.Len <= RdramSize)
            AudioBuffer(new ReadOnlyMemory<byte>(Rdram, (int)b.Addr, (int)b.Len), AudioFrequency);
    }

    private void OnAiBufferEvent()
    {
        _aiPlaying = default;
        if (_aiQueued.Len != 0)
        {
            var next = _aiQueued;
            _aiQueued = default;
            StartAiBuffer(next);
        }
    }

    // ---------------------------------------------------------------- PI
    private uint _piDramAddr, _piCartAddr, _piStatus;
    private readonly uint[] _piDom = new uint[8];

    private uint ReadPi(uint p) => (p & 0x3F) switch
    {
        0x00 => _piDramAddr,
        0x04 => _piCartAddr,
        0x10 => _piStatus | ((_miIntr & (uint)MiIrq.Pi) != 0 ? 8u : 0),
        >= 0x14 and <= 0x30 => _piDom[((p & 0x3F) - 0x14) >> 2],
        _ => 0,
    };

    private void WritePi(uint p, uint v)
    {
        switch (p & 0x3F)
        {
            case 0x00: _piDramAddr = v & 0xFFFFFE; break;
            case 0x04: _piCartAddr = v & 0xFFFFFFFE; break;
            case 0x08: PiDma(toRdram: false, (int)(v & 0xFFFFFF) + 1); break;
            case 0x0C: PiDma(toRdram: true, (int)(v & 0xFFFFFF) + 1); break;
            case 0x10:
                if ((v & 2) != 0) ClearMi(MiIrq.Pi);
                if ((v & 1) != 0) _piStatus = 0;
                break;
            default:
                if ((p & 0x3F) is >= 0x14 and <= 0x30) _piDom[((p & 0x3F) - 0x14) >> 2] = v & 0xFF;
                break;
        }
    }

    /// <summary>Bytes the PI moved in the last cartridge-to-RDRAM DMA (for debugging/stats).</summary>
    public long PiBytesRead;

    private void PiDma(bool toRdram, int len)
    {
        uint dram = _piDramAddr & (RdramSize - 1);
        uint cart = _piCartAddr;
        if (toRdram)
        {
            PiBytesRead += len;
            if (cart is >= 0x10000000 and < 0x1FC00000)
            {
                uint o = cart - 0x10000000;
                for (int i = 0; i < len; i++)
                {
                    uint s = o + (uint)i;
                    Rdram[(dram + i) & (RdramSize - 1)] = s < Cart.Rom.Length ? Cart.Rom[s] : (byte)0;
                }
            }
            else if (cart is >= 0x08000000 and < 0x10000000)
                Cart.DmaRead(cart - 0x08000000, Rdram, dram, len);
            Cpu.InvalidateRange(dram, (uint)len);
        }
        else if (cart is >= 0x08000000 and < 0x10000000)
            Cart.DmaWrite(cart - 0x08000000, Rdram, dram, len);

        _piDramAddr = (uint)((_piDramAddr + len + 7) & ~7) & 0xFFFFFF;
        _piCartAddr = (uint)((_piCartAddr + len + 1) & ~1);
        _piStatus |= 1; // DMA busy until the completion event
        Schedule(Event.PiDma, Cycles + 100 + len / 8);
    }

    private void OnPiDmaDone()
    {
        _piStatus &= ~1u;
        RaiseMi(MiIrq.Pi);
    }

    // ---------------------------------------------------------------- RI
    private readonly uint[] _ri = new uint[8];
    private uint ReadRi(uint p) => _ri[(p & 0x1F) >> 2];
    private void WriteRi(uint p, uint v) => _ri[(p & 0x1F) >> 2] = v;

    // ---------------------------------------------------------------- SI
    private uint _siDramAddr, _siStatus;

    private uint ReadSi(uint p) => (p & 0x1F) switch
    {
        0x00 => _siDramAddr,
        0x18 => _siStatus | ((_miIntr & (uint)MiIrq.Si) != 0 ? 0x1000u : 0),
        _ => 0,
    };

    private void WriteSi(uint p, uint v)
    {
        switch (p & 0x1F)
        {
            case 0x00: _siDramAddr = v & 0xFFFFF8; break;
            case 0x04: // PIF -> RDRAM
                ProcessPifCommands();
                Array.Copy(PifRam, 0, Rdram, Math.Min(_siDramAddr & (RdramSize - 8), RdramSize - 64), 64);
                Cpu.InvalidateRange(_siDramAddr, 64);
                StartSiDma();
                break;
            case 0x10: // RDRAM -> PIF
                Array.Copy(Rdram, Math.Min(_siDramAddr & (RdramSize - 8), RdramSize - 64), PifRam, 0, 64);
                StartSiDma();
                break;
            case 0x18: ClearMi(MiIrq.Si); _siStatus &= ~0x1000u; break;
        }
    }

    private void StartSiDma()
    {
        _siStatus |= 1;
        Schedule(Event.SiDma, Cycles + 2000);
    }

    private void OnSiDmaDone()
    {
        _siStatus &= ~1u;
        RaiseMi(MiIrq.Si);
    }

    // ---------------------------------------------------------------- SP
    private uint _spMemAddr, _spDramAddr, _spStatus = 1, _spSemaphore, _spPc;
    private bool _spTaskRunning;
    private RspTaskResult _spPendingResult;

    /// <summary>Number of RSP tasks started, per OSTask type (1 graphics, 2 audio, 4 JPEG, ...).</summary>
    public readonly Dictionary<uint, long> TaskCounts = [];

    private uint ReadSp(uint p)
    {
        if (p >= 0x04080000) return (p & 0xF) == 0 ? _spPc : 0; // SP_PC, SP_IBIST
        return (p & 0x1F) switch
        {
            0x00 => _spMemAddr,
            0x04 => _spDramAddr,
            0x10 => _spStatus,
            0x14 => 0, // DMA full
            0x18 => 0, // DMA busy
            0x1C => ReadSemaphore(),
            _ => 0,
        };
    }

    private uint ReadSemaphore()
    {
        uint v = _spSemaphore;
        _spSemaphore = 1;
        return v;
    }

    private void WriteSp(uint p, uint v)
    {
        if (p >= 0x04080000) { if ((p & 0xF) == 0) _spPc = v & 0xFFC; return; }
        switch (p & 0x1F)
        {
            case 0x00: _spMemAddr = v & 0x1FF8; break;
            case 0x04: _spDramAddr = v & 0xFFFFF8; break;
            case 0x08: SpDma(toSp: true, v); break;
            case 0x0C: SpDma(toSp: false, v); break;
            case 0x10: WriteSpStatus(v); break;
            case 0x1C: _spSemaphore = 0; break;
        }
    }

    private void SpDma(bool toSp, uint v)
    {
        int len = (int)((v & 0xFFF) | 7) + 1;
        int count = (int)((v >> 12) & 0xFF) + 1;
        int skip = (int)((v >> 20) & 0xFFF);
        byte[] mem = (_spMemAddr & 0x1000) != 0 ? Imem : Dmem;
        uint memAddr = _spMemAddr & 0xFF8;
        uint dram = _spDramAddr & (RdramSize - 1);
        for (int c = 0; c < count; c++)
        {
            for (int i = 0; i < len; i++)
            {
                uint m = (uint)(memAddr + i) & 0xFFF;
                uint d = (uint)(dram + i) & (RdramSize - 1);
                if (toSp) mem[m] = Rdram[d]; else Rdram[d] = mem[m];
            }
            memAddr = (uint)(memAddr + len) & 0xFFF;
            dram = (uint)(dram + len + skip) & (RdramSize - 1);
        }
        if (!toSp) Cpu.InvalidateRange(_spDramAddr, (uint)(count * (len + skip)));
        _spMemAddr = (_spMemAddr & 0x1000) | memAddr;
        _spDramAddr = dram;
    }

    // SP_STATUS bits (read): 0 halt, 1 broke, 2 dma busy, 3 dma full, 4 io full, 5 sstep, 6 intr on break, 7.. signals 0-7
    private void WriteSpStatus(uint v)
    {
        Trace?.Invoke($"SP_STATUS write {v:X} (status {_spStatus:X})");
        bool startTask = false;
        if ((v & 0x1) != 0) { if ((_spStatus & 1) != 0) startTask = true; _spStatus &= ~1u; }
        if ((v & 0x2) != 0) _spStatus |= 1;
        if ((v & 0x4) != 0) _spStatus &= ~2u;
        if ((v & 0x8) != 0) ClearMi(MiIrq.Sp);
        if ((v & 0x10) != 0) RaiseMi(MiIrq.Sp);
        if ((v & 0x20) != 0) _spStatus &= ~0x20u;
        if ((v & 0x40) != 0) _spStatus |= 0x20;
        if ((v & 0x80) != 0) _spStatus &= ~0x40u;
        if ((v & 0x100) != 0) _spStatus |= 0x40;
        for (int s = 0; s < 8; s++)
        {
            if ((v & (0x200u << (s * 2))) != 0) _spStatus &= ~(0x80u << s);
            if ((v & (0x400u << (s * 2))) != 0) _spStatus |= 0x80u << s;
        }
        if (startTask && !_spTaskRunning) StartSpTask();
    }

    private void StartSpTask()
    {
        uint type = BigEndian.Read32(Dmem, 0xFC0);
        Trace?.Invoke($"SP task type {type} flags {BigEndian.Read32(Dmem, 0xFC4):X} ucode {BigEndian.Read32(Dmem, 0xFD0):X8} data {BigEndian.Read32(Dmem, 0xFF0):X8} size {BigEndian.Read32(Dmem, 0xFF4):X} at field {Fields} pc {Cpu.Pc:X8}");
        TaskCounts[type] = TaskCounts.GetValueOrDefault(type) + 1;
        _spTaskRunning = true;
        _spPendingResult = Rsp?.RunTask(this) ?? new RspTaskResult(RaiseDp: type == 1, Cycles: 1000);
        Schedule(Event.SpTask, Cycles + Math.Max(100, _spPendingResult.Cycles));
    }

    private void OnSpTaskDone()
    {
        _spTaskRunning = false;
        _spStatus |= 3 | 0x200; // halted + broke + SIG2 (task done), as the microcode sets it when a task ends
        if ((_spStatus & 0x40) != 0) RaiseMi(MiIrq.Sp);
        if (_spPendingResult.RaiseDp) RaiseMi(MiIrq.Dp);
    }

    /// <summary>SP signal bits (SIG0-7), e.g. the yield signals the OS uses for graphics tasks.</summary>
    public uint SpSignals => (_spStatus >> 7) & 0xFF;

    // ---------------------------------------------------------------- DP
    private uint _dpStart, _dpEnd, _dpCurrent, _dpStatus = 0x80;

    private uint ReadDp(uint p) => (p & 0x1F) switch
    {
        0x00 => _dpStart,
        0x04 => _dpEnd,
        0x08 => _dpCurrent,
        0x0C => _dpStatus,
        _ => 0,
    };

    private void WriteDp(uint p, uint v)
    {
        switch (p & 0x1F)
        {
            case 0x00: _dpStart = _dpCurrent = v & 0xFFFFF8; break;
            case 0x04:
                _dpEnd = v & 0xFFFFF8;
                Rsp?.ProcessRdpCommands(this, _dpCurrent, _dpEnd, xbus: (_dpStatus & 1) != 0);
                _dpCurrent = _dpEnd;
                break;
            case 0x0C:
                if ((v & 0x01) != 0) _dpStatus &= ~1u;
                if ((v & 0x02) != 0) _dpStatus |= 1;
                if ((v & 0x04) != 0) _dpStatus &= ~2u;
                if ((v & 0x08) != 0) _dpStatus |= 2;
                if ((v & 0x10) != 0) _dpStatus &= ~4u;
                if ((v & 0x20) != 0) _dpStatus |= 4;
                break;
        }
    }

    private void ResetRcp()
    {
        Vi[0] = 0; Vi[6] = 0x20D; Vi[7] = 0xC15;
        _ri[0] = 0x0E; _ri[1] = 0x40; _ri[3] = 0x14; _ri[4] = 0x00063634;
        _aiDacRate = (uint)(ViClockNtsc / 32000 - 1);
        Schedule(Event.Vi, CyclesPerField);
    }
}

/// <summary>Outcome of a high-level RSP task.</summary>
/// <param name="RaiseDp">The task's display list ended with a full sync: raise the DP interrupt too.</param>
/// <param name="Cycles">CPU cycles the task appears to take (delay before the SP interrupt).</param>
public readonly record struct RspTaskResult(bool RaiseDp, int Cycles);

/// <summary>High-level RSP: graphics, audio and JPEG tasks done in C#.</summary>
public interface IRspHle
{
    /// <summary>Runs the task the CPU just started (OSTask at DMEM 0xFC0).</summary>
    RspTaskResult RunTask(Machine machine);

    /// <summary>RDP commands sent by the CPU through DPC_START/END (rare in these games).</summary>
    void ProcessRdpCommands(Machine machine, uint start, uint end, bool xbus);
}
