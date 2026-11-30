using System.Numerics;
using System.Text;

namespace N64.Video;

/// <summary>
/// High-level RSP for both Zelda games: graphics tasks (F3DZEX 2.0x, the F3DEX2 GBI) are walked in C# and recorded
/// into a <see cref="DrawFrame"/>; audio and JPEG tasks are passed to optional handlers. Vertices stay in object
/// space with the matrices that transform them so the renderer can interpolate (see DrawList.cs).
/// </summary>
public sealed partial class GfxHle : IRspHle
{
    /// <summary>Called when a graphics task has been recorded (the frame is reused: copy what you keep).</summary>
    public event Action<DrawFrame>? FrameRecorded;

    /// <summary>Audio task handler (the OSTask is in DMEM); null = complete silently.</summary>
    public Func<Machine, int>? AudioTask;

    /// <summary>JPEG / other task handler; null = complete immediately.</summary>
    public Func<Machine, uint, int>? OtherTask;

    /// <summary>Optional interpolation tagging: called for every matrix load with the RDRAM address of the matrix
    /// and whether it is a projection; returns a key (0 = let the renderer match it).</summary>
    public Func<uint, bool, ulong>? MatrixKey;

    /// <summary>Last microcode identification string per ucode address (for logs / unsupported detection).</summary>
    public readonly Dictionary<uint, string> MicrocodeNames = [];

    /// <summary>Graphics tasks whose microcode isn't F3DEX2-compatible (counted, then skipped).</summary>
    public long UnsupportedTasks;
    public string? UnsupportedMicrocode;

    public readonly DrawFrame Frame = new();
    public long TaskNumber;

    private Machine _m = null!;
    private byte[] _ram = null!;

    public RspTaskResult RunTask(Machine m)
    {
        _m = m;
        _ram = m.Rdram;
        uint type = BigEndian(m.Dmem, 0xFC0);
        switch (type)
        {
            case 1:
            {
                uint ucode = BigEndian(m.Dmem, 0xFD0) & 0x7FFFFF;
                uint ucodeData = BigEndian(m.Dmem, 0xFD8) & 0x7FFFFF;
                uint ucodeDataSize = BigEndian(m.Dmem, 0xFDC);
                string name = IdentifyMicrocode(ucode, ucodeData, ucodeDataSize);
                if (!name.Contains("F3DZEX") && !name.Contains("F3DEX2") && !name.Contains("F3DEX") )
                {
                    UnsupportedTasks++;
                    UnsupportedMicrocode = name;
                    return new RspTaskResult(RaiseDp: true, Cycles: 2000);
                }
                uint dl = BigEndian(m.Dmem, 0xFF0);
                RunDisplayList(dl);
                return new RspTaskResult(RaiseDp: true, Cycles: 20000);
            }
            case 2:
                return new RspTaskResult(RaiseDp: false, Cycles: AudioTask?.Invoke(m) ?? 5000);
            case 4: // njpgdsp: Ocarina of Time's pre-rendered backgrounds
                return new RspTaskResult(RaiseDp: false, Cycles: JpegHle.Run(m));
            default:
                return new RspTaskResult(RaiseDp: false, Cycles: OtherTask?.Invoke(m, type) ?? 5000);
        }
    }

    public void ProcessRdpCommands(Machine machine, uint start, uint end, bool xbus)
    {
        // CPU-driven RDP lists are not used by these games' gameplay; recorded for completeness.
        _m = machine;
        _ram = machine.Rdram;
        byte[] mem = xbus ? machine.Dmem : machine.Rdram;
        uint mask = xbus ? 0xFFFu : 0x7FFFFFu;
        for (uint a = start; a + 8 <= end; a += 8)
        {
            uint w0 = BigEndian(mem, a & mask), w1 = BigEndian(mem, (a + 4) & mask);
            if ((w0 >> 24) is >= 0xE4 and <= 0xFF) RdpCommand(w0, w1, () => (BigEndian(mem, (a += 8) & mask), BigEndian(mem, (a + 4) & mask)));
        }
    }

    private static uint BigEndian(byte[] mem, uint a) => (uint)(mem[a] << 24 | mem[a + 1] << 16 | mem[a + 2] << 8 | mem[a + 3]);

    /// <summary>Identifies a microcode by the ID string in its data section (cached per text address).</summary>
    internal string IdentifyMicrocode(uint ucode, uint data, uint size)
    {
        if (MicrocodeNames.TryGetValue(ucode, out var known)) return known;
        string found = "unknown";
        int len = (int)Math.Min(size == 0 ? 0x800 : size, 0x1000);
        if (data + len <= _ram.Length)
        {
            var text = Encoding.ASCII.GetString(_ram, (int)data, len);
            int i = text.IndexOf("RSP Gfx ucode ", StringComparison.Ordinal);
            if (i < 0) i = text.IndexOf("F3DEX3", StringComparison.Ordinal);
            if (i < 0) i = text.IndexOf("S2DEX", StringComparison.Ordinal);
            if (i >= 0)
            {
                int e = i;
                while (e < text.Length && text[e] >= 0x20 && text[e] < 0x7F) e++;
                found = text[i..e].Trim();
            }
        }
        MicrocodeNames[ucode] = found;
        return found;
    }
}
