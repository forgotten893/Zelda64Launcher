namespace N64;

/// <summary>
/// The Nintendo 64: VR4300 CPU (interpreted), RDRAM, and the RCP's register interfaces (MI, VI, AI, PI, SI, SP, DP,
/// RI) plus the PIF and the cartridge. The RSP's work is done at a high level by an <see cref="IRspHle"/>: graphics,
/// audio and JPEG tasks are recognised when the CPU starts the RSP and handed to C# implementations.
/// Partial class split by component (Machine.Memory.cs, Machine.Rcp.cs, Machine.Pif.cs, Machine.Boot.cs).
/// </summary>
public sealed partial class Machine
{
    public const int CpuHz = 93_750_000;

    /// <summary>RDRAM size: 8 MB (Expansion Pak). Majora's Mask requires it; Ocarina of Time uses it if present.</summary>
    public const int RdramSize = 8 * 1024 * 1024;

    public readonly byte[] Rdram = new byte[RdramSize];
    public readonly byte[] Dmem = new byte[0x1000];
    public readonly byte[] Imem = new byte[0x1000];
    public readonly byte[] PifRam = new byte[64];

    public readonly Cartridge Cart;
    public readonly Vr4300 Cpu;

    /// <summary>High-level RSP: set by the front end before running (graphics renderer, audio, JPEG).</summary>
    public IRspHle? Rsp { get; set; }

    /// <summary>Called on every VI interrupt (one per field, 60 Hz NTSC) with the current video settings.</summary>
    public event Action<Machine>? VerticalInterrupt;

    /// <summary>Audio buffers the game hands to the AI, as they start playing (RDRAM copy, big-endian int16 stereo).</summary>
    public event Action<ReadOnlyMemory<byte>, int>? AudioBuffer;

    /// <summary>Total CPU cycles run since power-on.</summary>
    public long Cycles;

    /// <summary>Number of VI interrupts (fields) since power-on.</summary>
    public long Fields { get; private set; }

    /// <summary>Instructions skipped by idle-loop detection (for statistics).</summary>
    public long IdleCyclesSkipped;

    public readonly Controller[] Controllers = [new(), new(), new(), new()];

    public Machine(Cartridge cart)
    {
        Cart = cart;
        Cpu = new Vr4300(this);
        InitScheduler();
        ResetRcp();
    }

    /// <summary>Runs until the next VI interrupt (one video field) has been raised and handled.</summary>
    public void RunField()
    {
        long target = Fields + 1;
        while (Fields < target)
            RunUntil(NextEventTime);
    }

    /// <summary>Runs the CPU until <paramref name="time"/>, then services every due event.</summary>
    private void RunUntil(long time)
    {
        if (Cycles < time)
            Cpu.Run(time);
        ServiceEvents();
    }
}
