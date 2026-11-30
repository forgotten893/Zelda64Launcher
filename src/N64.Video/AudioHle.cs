namespace N64.Video;

/// <summary>
/// High-level version of the audio microcode both Zelda games use (the "NEAD" alist ABI). The game's synthesis
/// thread builds a command list (decomp: include/ultra64/abi.h, src/audio/internal/synthesis.c); the RSP decodes
/// VADPCM samples, resamples them, mixes them into dry/wet stereo buffers with volume envelopes, runs the reverb, and
/// writes interleaved 16-bit stereo for the AI. This class does the same in C#, working in its own 4 KB DMEM.
/// Resampling uses Catmull-Rom interpolation instead of the microcode's coefficient table.
/// </summary>
public sealed class AudioHle
{
    private readonly byte[] _dmem = new byte[0x1000];
    private byte[] _ram = null!;
    private readonly short[] _book = new short[16 * 16 * 2];
    private uint _loop;
    private ushort _in, _out, _count;
    private readonly ushort[] _envValues = new ushort[3], _envSteps = new ushort[3];
    private int _filterCount;
    private uint _filterLut;

    public long TasksRun;

    public int Run(Machine m)
    {
        _ram = m.Rdram;
        TasksRun++;
        uint data = R32(m.Dmem, 0xFF0) & 0x7FFFFF;
        uint size = R32(m.Dmem, 0xFF4);
        uint end = Math.Min(data + size, (uint)_ram.Length);
        for (uint a = data; a + 8 <= end; a += 8)
        {
            uint w0 = R32(_ram, a), w1 = R32(_ram, a + 4);
            Command(w0, w1);
        }
        return 30000;
    }

    private void Command(uint w0, uint w1)
    {
        switch (w0 >> 24)
        {
            case 0: break; // SPNOOP
            case 1: Adpcm((int)((w0 >> 16) & 0xFF), w1 & 0x7FFFFF); break;
            case 2: Clear((int)(w0 & 0xFFFFFF), (int)(w1 & 0xFFFF)); break;
            case 4: AddMix((int)(((w0 >> 16) & 0xFF) << 4), (int)(w1 >> 16), (int)(w1 & 0xFFFF)); break;
            case 5: Resample((int)((w0 >> 16) & 0xFF), (int)(w0 & 0xFFFF), w1 & 0x7FFFFF); break;
            case 6: ResampleZoh((int)(w0 & 0xFFFF), (int)(w1 & 0xFFFF)); break;
            case 7: Filter((int)((w0 >> 16) & 0xFF), (int)(w0 & 0xFFFF), w1 & 0x7FFFFF); break;
            case 8: _in = (ushort)w0; _out = (ushort)(w1 >> 16); _count = (ushort)w1; break; // SETBUFF
            case 9: Duplicate((int)((w0 >> 16) & 0xFF), (int)(w0 & 0xFFFF), (int)(w1 >> 16)); break;
            case 10: Move((int)(w1 >> 16), (int)(w0 & 0xFFFFFF), (int)(w1 & 0xFFFF)); break;
            case 11: LoadAdpcmBook((int)(w0 & 0xFFFFFF), w1 & 0x7FFFFF); break;
            case 12: Mix((int)(((w0 >> 16) & 0xFF) << 4), (short)w0, (int)(w1 >> 16), (int)(w1 & 0xFFFF)); break;
            case 13: Interleave((int)(w0 & 0xFFFF), (int)(w1 >> 16), (int)(w1 & 0xFFFF), (int)(((w0 >> 16) & 0xFF) << 4)); break;
            case 14: HiLoGain((sbyte)(w0 >> 16), (int)(w0 & 0xFFFF), (int)(w1 >> 16)); break;
            case 15: _loop = w1 & 0x7FFFFF; break; // SETLOOP
            case 17: Interl((int)(w1 >> 16), (int)(w1 & 0xFFFF), (int)(w0 & 0xFFFF)); break;
            case 18: // ENVSETUP1: wet volume, wet ramp, left ramp, right ramp
                _envValues[2] = (ushort)(((w0 >> 16) & 0xFF) << 8);
                _envSteps[2] = (ushort)w0;
                _envSteps[0] = (ushort)(w1 >> 16);
                _envSteps[1] = (ushort)w1;
                break;
            case 19: EnvMixer(w0, w1); break;
            case 20: Load((int)(w0 & 0xFFFF), w1 & 0x7FFFFF, (int)(((w0 >> 16) & 0xFF) << 4)); break;
            case 21: Save((int)(w0 & 0xFFFF), w1 & 0x7FFFFF, (int)(((w0 >> 16) & 0xFF) << 4)); break;
            case 22: _envValues[0] = (ushort)(w1 >> 16); _envValues[1] = (ushort)w1; break; // ENVSETUP2
            case 23: S8Dec((int)((w0 >> 16) & 0xFF), w1 & 0x7FFFFF); break;
        }
    }

    // ---------------------------------------------------------------- DMEM helpers (big-endian samples)
    private short S(int a) => (short)(_dmem[a & 0xFFF] << 8 | _dmem[(a + 1) & 0xFFF]);
    private void W(int a, int v) { _dmem[a & 0xFFF] = (byte)(v >> 8); _dmem[(a + 1) & 0xFFF] = (byte)v; }
    private static short Clamp(int v) => (short)Math.Clamp(v, short.MinValue, short.MaxValue);
    private short RamS(uint a) => (short)(_ram[a & 0x7FFFFF] << 8 | _ram[(a + 1) & 0x7FFFFF]);
    private void RamW(uint a, int v) { _ram[a & 0x7FFFFF] = (byte)(v >> 8); _ram[(a + 1) & 0x7FFFFF] = (byte)v; }

    private void Clear(int dmem, int count) { for (int i = 0; i < ((count + 15) & ~15); i++) _dmem[(dmem + i) & 0xFFF] = 0; }

    private void Load(int dmem, uint addr, int count) { for (int i = 0; i < count; i++) _dmem[(dmem + i) & 0xFFF] = _ram[(addr + i) & 0x7FFFFF]; }

    private void Save(int dmem, uint addr, int count) { for (int i = 0; i < count; i++) _ram[(addr + i) & 0x7FFFFF] = _dmem[(dmem + i) & 0xFFF]; }

    private void Move(int dmemo, int dmemi, int count)
    {
        count = (count + 3) & ~3;
        var tmp = new byte[count];
        for (int i = 0; i < count; i++) tmp[i] = _dmem[(dmemi + i) & 0xFFF];
        for (int i = 0; i < count; i++) _dmem[(dmemo + i) & 0xFFF] = tmp[i];
    }

    private void Duplicate(int copies, int dmemi, int dmemo)
    {
        var block = new byte[128];
        for (int i = 0; i < 128; i++) block[i] = _dmem[(dmemi + i) & 0xFFF];
        for (int c = 0; c < copies; c++)
            for (int i = 0; i < 128; i++) _dmem[(dmemo + c * 128 + i) & 0xFFF] = block[i];
    }

    private void LoadAdpcmBook(int bytes, uint addr)
    {
        int n = Math.Min(bytes / 2, _book.Length);
        for (int i = 0; i < n; i++) _book[i] = RamS(addr + (uint)(i * 2));
    }

    private void Mix(int count, short gain, int dmemi, int dmemo)
    {
        for (int i = 0; i < count; i += 2) W(dmemo + i, Clamp(S(dmemo + i) + ((S(dmemi + i) * gain) >> 15)));
    }

    private void AddMix(int count, int dmemi, int dmemo)
    {
        for (int i = 0; i < count; i += 2) W(dmemo + i, Clamp(S(dmemo + i) + S(dmemi + i)));
    }

    private void HiLoGain(sbyte gain, int count, int dmem)
    {
        for (int i = 0; i < count; i += 2) W(dmem + i, Clamp((S(dmem + i) * gain) >> 4));
    }

    private void Interleave(int dmemo, int left, int right, int count)
    {
        // count: bytes of one channel. Output alternates L, R.
        int samples = count / 2;
        var tmp = new short[samples * 2];
        for (int i = 0; i < samples; i++) { tmp[i * 2] = S(left + i * 2); tmp[i * 2 + 1] = S(right + i * 2); }
        for (int i = 0; i < tmp.Length; i++) W(dmemo + i * 2, tmp[i]);
    }

    private void Interl(int dmemi, int dmemo, int count)
    {
        for (int i = 0; i < count; i++) W(dmemo + i * 2, S(dmemi + i * 4));
    }

    // ---------------------------------------------------------------- VADPCM
    private void Adpcm(int flags, uint stateAddr)
    {
        bool init = (flags & 1) != 0, loop = (flags & 2) != 0, twoBit = (flags & 4) != 0;
        int dmemi = _in, dmemo = _out;
        int count = (_count + 0x1F) & ~0x1F;
        Span<short> last = stackalloc short[16];
        if (!init)
        {
            uint src = loop ? _loop : stateAddr;
            for (int i = 0; i < 16; i++) last[i] = RamS(src + (uint)(i * 2));
        }
        for (int i = 0; i < 16; i++, dmemo += 2) W(dmemo, last[i]);
        Span<short> frame = stackalloc short[16];
        while (count > 0)
        {
            byte code = _dmem[dmemi++ & 0xFFF];
            int scale = code >> 4;
            int book = (code & 0xF) << 4;
            if (twoBit)
            {
                int rshift = scale < 14 ? 14 - scale : 0;
                for (int i = 0; i < 4; i++)
                {
                    byte b = _dmem[dmemi++ & 0xFFF];
                    frame[i * 4] = (short)((short)((b & 0xC0) << 8) >> rshift);
                    frame[i * 4 + 1] = (short)((short)((b & 0x30) << 10) >> rshift);
                    frame[i * 4 + 2] = (short)((short)((b & 0x0C) << 12) >> rshift);
                    frame[i * 4 + 3] = (short)((short)((b & 0x03) << 14) >> rshift);
                }
            }
            else
            {
                int rshift = scale < 12 ? 12 - scale : 0;
                for (int i = 0; i < 8; i++)
                {
                    byte b = _dmem[dmemi++ & 0xFFF];
                    frame[i * 2] = (short)((short)((b & 0xF0) << 8) >> rshift);
                    frame[i * 2 + 1] = (short)((short)((b & 0x0F) << 12) >> rshift);
                }
            }
            Residuals(last, 0, frame, 0, book, last[14], last[15]);
            Residuals(last, 8, frame, 8, book, last[6], last[7]);
            for (int i = 0; i < 16; i++, dmemo += 2) W(dmemo, last[i]);
            count -= 32;
        }
        for (int i = 0; i < 16; i++) RamW(stateAddr + (uint)(i * 2), last[i]);
    }

    private void Residuals(Span<short> dst, int dOff, Span<short> src, int sOff, int book, short l1, short l2)
    {
        for (int i = 0; i < 8; i++)
        {
            int accu = src[sOff + i] << 11;
            accu += _book[(book + i) & 0x1FF] * l1 + _book[(book + 8 + i) & 0x1FF] * l2;
            for (int j = 0; j < i; j++) accu += _book[(book + 8 + j) & 0x1FF] * src[sOff + i - 1 - j];
            dst[dOff + i] = Clamp(accu >> 11);
        }
    }

    private void S8Dec(int flags, uint stateAddr)
    {
        bool init = (flags & 1) != 0, loop = (flags & 2) != 0;
        int dmemi = _in, dmemo = _out;
        int count = (_count + 0x1F) & ~0x1F;
        Span<short> last = stackalloc short[16];
        if (!init) { uint src = loop ? _loop : stateAddr; for (int i = 0; i < 16; i++) last[i] = RamS(src + (uint)(i * 2)); }
        for (int i = 0; i < 16; i++, dmemo += 2) W(dmemo, last[i]);
        while (count > 0)
        {
            for (int i = 0; i < 16; i++) { last[i] = (short)((sbyte)_dmem[dmemi++ & 0xFFF] << 8); W(dmemo, last[i]); dmemo += 2; }
            count -= 32;
        }
        for (int i = 0; i < 16; i++) RamW(stateAddr + (uint)(i * 2), last[i]);
    }

    // ---------------------------------------------------------------- resampling
    private void Resample(int flags, int pitch, uint stateAddr)
    {
        bool init = (flags & 1) != 0;
        int dmemi = _in, dmemo = _out;
        int count = (_count + 0xF) & ~0xF;
        int ipos = dmemi - 8; // four history samples sit before the input
        uint accu = 0;
        if (init) for (int i = 0; i < 4; i++) W(ipos + i * 2, 0);
        else
        {
            for (int i = 0; i < 4; i++) W(ipos + i * 2, RamS(stateAddr + (uint)(i * 2)));
            accu = (uint)(ushort)RamS(stateAddr + 10);
        }
        uint step = (uint)pitch << 1; // Q1.15 -> Q16
        for (int i = 0; i < count; i += 2)
        {
            float t = (accu & 0xFFFF) / 65536f;
            float p0 = S(ipos), p1 = S(ipos + 2), p2 = S(ipos + 4), p3 = S(ipos + 6);
            float v = p1 + 0.5f * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
            W(dmemo + i, Clamp((int)MathF.Round(v)));
            accu += step;
            ipos += (int)(accu >> 16) * 2;
            accu &= 0xFFFF;
        }
        for (int i = 0; i < 4; i++) RamW(stateAddr + (uint)(i * 2), S(ipos + i * 2));
        RamW(stateAddr + 10, (int)accu);
    }

    private void ResampleZoh(int pitch, int pitchAccu)
    {
        int dmemi = _in, dmemo = _out, count = _count;
        uint accu = (uint)pitchAccu << 1, step = (uint)pitch << 1;
        int ipos = 0;
        for (int i = 0; i < count; i += 2)
        {
            W(dmemo + i, S(dmemi + ipos * 2));
            accu += step;
            ipos += (int)(accu >> 16);
            accu &= 0xFFFF;
        }
    }

    // ---------------------------------------------------------------- envelope mixer
    private void EnvMixer(uint w0, uint w1)
    {
        int dmemi = (int)((w0 >> 16) & 0xFF) << 4;
        int count = (int)((w0 >> 8) & 0xFF);
        bool swapWet = ((w0 >> 4) & 1) != 0;
        int dl = (int)((w1 >> 24) & 0xFF) << 4, dr = (int)((w1 >> 16) & 0xFF) << 4;
        int wl = (int)((w1 >> 8) & 0xFF) << 4, wr = (int)(w1 & 0xFF) << 4;
        // Phase inversions (stereo/headset effects): XOR with all ones flips the sample.
        short x2 = (short)-((w0 >> 3) & 1), x3 = (short)-((w0 >> 2) & 1), x0 = (short)-((w0 >> 1) & 1), x1 = (short)-(w0 & 1);
        if (swapWet) (wl, wr) = (wr, wl);
        count = (count + 7) & ~7;
        for (int n = 0; n < count; n += 8)
        {
            for (int i = 0; i < 8; i++)
            {
                int o = (n + i) * 2;
                int s = S(dmemi + o);
                short l = (short)((short)((s * _envValues[0]) >> 16) ^ x0);
                short r = (short)((short)((s * _envValues[1]) >> 16) ^ x1);
                short l2 = (short)((short)((l * _envValues[2]) >> 16) ^ x2);
                short r2 = (short)((short)((r * _envValues[2]) >> 16) ^ x3);
                W(dl + o, Clamp(S(dl + o) + l));
                W(dr + o, Clamp(S(dr + o) + r));
                W(wl + o, Clamp(S(wl + o) + l2));
                W(wr + o, Clamp(S(wr + o) + r2));
            }
            _envValues[0] += _envSteps[0];
            _envValues[1] += _envSteps[1];
            _envValues[2] += _envSteps[2];
        }
    }

    // ---------------------------------------------------------------- reverb filter
    private void Filter(int flags, int countOrBuf, uint addr)
    {
        if (flags > 1) { _filterCount = countOrBuf; _filterLut = addr; return; }
        // 8-tap FIR over the buffer with the coefficient table set by the previous FILTER(2, ...) command.
        int dmem = countOrBuf, count = _filterCount;
        Span<short> c = stackalloc short[8];
        for (int k = 0; k < 8; k++) c[k] = RamS(_filterLut + (uint)(k * 2));
        Span<short> hist = stackalloc short[8];
        if ((flags & 1) == 0) for (int k = 0; k < 8; k++) hist[k] = RamS(addr + (uint)(k * 2));
        var input = new short[count / 2];
        for (int i = 0; i < input.Length; i++) input[i] = S(dmem + i * 2);
        for (int i = 0; i < input.Length; i++)
        {
            int acc = 0;
            for (int k = 0; k < 8; k++)
            {
                int idx = i - k;
                short x = idx >= 0 ? input[idx] : hist[8 + idx];
                acc += x * c[k];
            }
            W(dmem + i * 2, Clamp(acc >> 15));
        }
        for (int k = 0; k < 8; k++) RamW(addr + (uint)(k * 2), input.Length - 8 + k >= 0 ? input[input.Length - 8 + k] : 0);
    }

    private static uint R32(byte[] mem, uint a) => (uint)(mem[a] << 24 | mem[a + 1] << 16 | mem[a + 2] << 8 | mem[a + 3]);
}
