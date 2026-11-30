namespace N64;

/// <summary>Save states: the complete machine (memories, CPU, RCP registers, pending events, cartridge save).</summary>
public sealed partial class Machine
{
    private const uint StateMagic = 0x5A363453; // "Z64S"
    private const int StateVersion = 1;

    public void SaveState(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(StateMagic); w.Write(StateVersion);
        w.Write(Rdram); w.Write(Dmem); w.Write(Imem); w.Write(PifRam);
        w.Write(Cycles); w.Write(Fields); w.Write(IdleCyclesSkipped);
        foreach (long t in _eventTime) w.Write(t);
        w.Write(_miIntr); w.Write(_miMask); w.Write(_miMode);
        foreach (uint v in Vi) w.Write(v);
        w.Write(_fieldStart);
        w.Write(_aiDramAddr); w.Write(_aiLen); w.Write(_aiControl); w.Write(_aiDacRate); w.Write(_aiBitRate);
        w.Write(_aiPlaying.Addr); w.Write(_aiPlaying.Len); w.Write(_aiQueued.Addr); w.Write(_aiQueued.Len);
        w.Write(_piDramAddr); w.Write(_piCartAddr); w.Write(_piStatus);
        foreach (uint v in _piDom) w.Write(v);
        foreach (uint v in _ri) w.Write(v);
        w.Write(_siDramAddr); w.Write(_siStatus);
        w.Write(_spMemAddr); w.Write(_spDramAddr); w.Write(_spStatus); w.Write(_spSemaphore); w.Write(_spPc);
        w.Write(_spTaskRunning); w.Write(_spPendingResult.RaiseDp); w.Write(_spPendingResult.Cycles);
        w.Write(_dpStart); w.Write(_dpEnd); w.Write(_dpCurrent); w.Write(_dpStatus);
        Cart.WriteState(w);
        Cpu.WriteState(w);
    }

    public void LoadState(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (r.ReadUInt32() != StateMagic) throw new InvalidDataException("not a save state");
        if (r.ReadInt32() != StateVersion) throw new InvalidDataException("save state from a different version");
        r.ReadExactly(Rdram); r.ReadExactly(Dmem); r.ReadExactly(Imem); r.ReadExactly(PifRam);
        Cycles = r.ReadInt64(); Fields = r.ReadInt64(); IdleCyclesSkipped = r.ReadInt64();
        for (int i = 0; i < _eventTime.Length; i++) _eventTime[i] = r.ReadInt64();
        RecomputeNext();
        _miIntr = r.ReadUInt32(); _miMask = r.ReadUInt32(); _miMode = r.ReadUInt32();
        for (int i = 0; i < Vi.Length; i++) Vi[i] = r.ReadUInt32();
        _fieldStart = r.ReadInt64();
        _aiDramAddr = r.ReadUInt32(); _aiLen = r.ReadUInt32(); _aiControl = r.ReadUInt32(); _aiDacRate = r.ReadUInt32(); _aiBitRate = r.ReadUInt32();
        _aiPlaying = (r.ReadUInt32(), r.ReadUInt32()); _aiQueued = (r.ReadUInt32(), r.ReadUInt32());
        _piDramAddr = r.ReadUInt32(); _piCartAddr = r.ReadUInt32(); _piStatus = r.ReadUInt32();
        for (int i = 0; i < _piDom.Length; i++) _piDom[i] = r.ReadUInt32();
        for (int i = 0; i < _ri.Length; i++) _ri[i] = r.ReadUInt32();
        _siDramAddr = r.ReadUInt32(); _siStatus = r.ReadUInt32();
        _spMemAddr = r.ReadUInt32(); _spDramAddr = r.ReadUInt32(); _spStatus = r.ReadUInt32(); _spSemaphore = r.ReadUInt32(); _spPc = r.ReadUInt32();
        _spTaskRunning = r.ReadBoolean();
        _spPendingResult = new RspTaskResult(r.ReadBoolean(), r.ReadInt32());
        _dpStart = r.ReadUInt32(); _dpEnd = r.ReadUInt32(); _dpCurrent = r.ReadUInt32(); _dpStatus = r.ReadUInt32();
        Cart.ReadState(r);
        Cpu.ReadState(r);
        UpdateMiLine();
    }
}

public sealed partial class Vr4300
{
    internal void WriteState(BinaryWriter w)
    {
        foreach (ulong g in Gpr) w.Write(g);
        w.Write(Hi); w.Write(Lo); w.Write(Pc); w.Write(_next); w.Write(_nextIsDelaySlot); w.Write(_llBit);
        foreach (ulong c in Cop0) w.Write(c);
        w.Write(_countOffset);
        foreach (var e in _tlb) { w.Write(e.PageMask); w.Write(e.EntryHi); w.Write(e.Lo0); w.Write(e.Lo1); }
        foreach (ulong f in Fpr) w.Write(f);
        w.Write(Fcr31); w.Write(Instructions);
    }

    internal void ReadState(BinaryReader r)
    {
        for (int i = 0; i < 32; i++) Gpr[i] = r.ReadUInt64();
        Hi = r.ReadUInt64(); Lo = r.ReadUInt64(); Pc = r.ReadUInt32(); _next = r.ReadUInt32();
        _nextIsDelaySlot = r.ReadBoolean(); _llBit = r.ReadBoolean();
        for (int i = 0; i < 32; i++) Cop0[i] = r.ReadUInt64();
        _countOffset = r.ReadInt64();
        for (int i = 0; i < _tlb.Length; i++) { _tlb[i].PageMask = r.ReadUInt32(); _tlb[i].EntryHi = r.ReadUInt32(); _tlb[i].Lo0 = r.ReadUInt32(); _tlb[i].Lo1 = r.ReadUInt32(); }
        for (int i = 0; i < 32; i++) Fpr[i] = r.ReadUInt64();
        Fcr31 = r.ReadUInt32(); Instructions = r.ReadInt64();
        UpdateFpuMode();
        UpdateIrq();
    }
}
