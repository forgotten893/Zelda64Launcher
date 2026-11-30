using System.Numerics;

namespace Zelda64.Platform;

/// <summary>SDL3 gamepad buttons (same numbers as SDL_GamepadButton). Face buttons are positional: South is the
/// bottom face button (A on Xbox / Steam Controller, Cross on PlayStation, B on Nintendo).</summary>
public enum GamepadButton
{
    South, East, West, North, Back, Guide, Start, LeftStick, RightStick, LeftShoulder, RightShoulder,
    DpadUp, DpadDown, DpadLeft, DpadRight,
    /// <summary>Share / capture / mic button; Steam Controller: the quick access (...) button.</summary>
    Misc1,
    /// <summary>Upper right back paddle (Xbox Elite P1, Steam Controller R4).</summary>
    RightPaddle1,
    /// <summary>Upper left back paddle (Xbox Elite P3, Steam Controller L4).</summary>
    LeftPaddle1,
    /// <summary>Lower right back paddle (Xbox Elite P2, Steam Controller R5).</summary>
    RightPaddle2,
    /// <summary>Lower left back paddle (Xbox Elite P4, Steam Controller L5).</summary>
    LeftPaddle2,
    /// <summary>Touchpad click (PlayStation; Steam Controller trackpad clicks are reported here or as Misc buttons
    /// depending on the driver).</summary>
    Touchpad,
    Misc2, Misc3, Misc4, Misc5, Misc6,
}

public enum GamepadAxis { LeftX, LeftY, RightX, RightY, LeftTrigger, RightTrigger }

/// <summary>SDL_GamepadType.</summary>
public enum GamepadType
{
    Unknown, Standard, Xbox360, XboxOne, PS3, PS4, PS5, SwitchPro, JoyConLeft, JoyConRight, JoyConPair, GameCube,
    /// <summary>Valve Steam Controller (SDL 3.4.18+), incl. the 2026 model.</summary>
    Steam,
}

/// <summary>What is printed on a face button (SDL_GamepadButtonLabel).</summary>
public enum GamepadButtonLabel { Unknown, A, B, X, Y, Cross, Circle, Square, Triangle }

public enum PowerState { Error = -1, Unknown, OnBattery, NoBattery, Charging, Charged }
public enum ConnectionState { Invalid = -1, Unknown, Wired, Wireless }

/// <summary>One finger on a touchpad: X / Y 0..1 from the top left.</summary>
public readonly record struct TouchFinger(bool Down, float X, float Y, float Pressure);

/// <summary>A snapshot of one gamepad: all buttons, normalised axes, motion sensors and touchpads.</summary>
public sealed class PadState
{
    public const int ButtonCount = 26, AxisCount = 6, MaxTouchpads = 2, MaxFingers = 4;

    /// <summary>Bit n = <see cref="GamepadButton"/> n held.</summary>
    public uint Buttons { get; internal set; }
    internal readonly float[] AxisValues = new float[AxisCount];
    /// <summary>Gyro, rad/s (SDL axes: X pitch, Y yaw, Z roll). Zero when the pad has no gyro.</summary>
    public Vector3 Gyro { get; internal set; }
    /// <summary>Accelerometer, m/s² (includes gravity, ~9.81 on Y at rest).</summary>
    public Vector3 Accel { get; internal set; }
    public bool HasGyro { get; internal set; }
    public bool HasAccel { get; internal set; }
    public int TouchpadCount { get; internal set; }
    internal readonly TouchFinger[,] Fingers = new TouchFinger[MaxTouchpads, MaxFingers];
    internal readonly int[] FingerCounts = new int[MaxTouchpads];

    public bool IsDown(GamepadButton b) => (Buttons & (1u << (int)b)) != 0;
    public float Axis(GamepadAxis a) => AxisValues[(int)a];
    public Vector2 LeftStick => new(AxisValues[0], AxisValues[1]);
    public Vector2 RightStick => new(AxisValues[2], AxisValues[3]);
    public float LeftTrigger => AxisValues[4];
    public float RightTrigger => AxisValues[5];
    public int FingerCount(int touchpad) => touchpad < TouchpadCount ? FingerCounts[touchpad] : 0;
    public TouchFinger Finger(int touchpad, int finger) =>
        touchpad < TouchpadCount && finger < FingerCounts[touchpad] ? Fingers[touchpad, finger] : default;

    /// <summary>SDL's raw -32768..32767 to -1..1 (sticks) or 0..1 (triggers).</summary>
    public static float Normalize(GamepadAxis axis, short raw) =>
        axis >= GamepadAxis.LeftTrigger ? Math.Clamp(raw / 32767f, 0f, 1f) : Math.Clamp(raw / 32767f, -1f, 1f);

    public void CopyTo(PadState d)
    {
        d.Buttons = Buttons;
        Array.Copy(AxisValues, d.AxisValues, AxisCount);
        d.Gyro = Gyro; d.Accel = Accel; d.HasGyro = HasGyro; d.HasAccel = HasAccel; d.TouchpadCount = TouchpadCount;
        Array.Copy(Fingers, d.Fingers, Fingers.Length);
        Array.Copy(FingerCounts, d.FingerCounts, MaxTouchpads);
    }

    public PadState Clone() { var c = new PadState(); CopyTo(c); return c; }
}

/// <summary>Descriptive info about a connected pad (read once when it connects).</summary>
public sealed record PadInfo(
    uint Id, string Name, GamepadType Type, GamepadType RealType, ushort VendorId, ushort ProductId, ushort ProductVersion,
    string Path, string Serial, ConnectionState Connection, bool HasGyro, bool HasAccel, float GyroRate, float AccelRate,
    int TouchpadCount, int[] TouchpadFingers, GamepadButton[] Paddles, GamepadButton[] MiscButtons, bool SteamHandle)
{
    public ControllerFamily Family => Glyphs.FamilyFor(Type, VendorId);
    public bool IsValve => VendorId == 0x28DE;
    public override string ToString() =>
        $"\"{Name}\" type={Type}{(RealType != Type ? $" (real {RealType})" : "")} VID={VendorId:X4} PID={ProductId:X4} ver={ProductVersion:X4} " +
        $"conn={Connection} family={Family} path=\"{Path}\" serial=\"{Serial}\" " +
        $"gyro={(HasGyro ? $"yes@{GyroRate:0}Hz" : "no")} accel={(HasAccel ? $"yes@{AccelRate:0}Hz" : "no")} " +
        $"touchpads={TouchpadCount}{(TouchpadCount > 0 ? $" (fingers {string.Join("/", TouchpadFingers)})" : "")} " +
        $"paddles={Paddles.Length}{(Paddles.Length > 0 ? $" [{string.Join(" ", Paddles)}]" : "")} " +
        $"misc=[{string.Join(" ", MiscButtons)}] steamHandle={(SteamHandle ? "yes (Steam Input active!)" : "no")}";
}

/// <summary>One open SDL gamepad.</summary>
public sealed unsafe class Gamepad : IDisposable
{
    public IntPtr Handle { get; private set; }
    public uint Id { get; }
    public PadInfo Info { get; private set; }
    /// <summary>This frame's state (updated by <see cref="Input.Update"/>).</summary>
    public PadState State { get; } = new();
    /// <summary>Last frame's state (for edges).</summary>
    public PadState Previous { get; } = new();
    /// <summary>Stopwatch seconds of the last button press / stick movement (for "last used" pad).</summary>
    public double LastActivity { get; internal set; }

    public string Name => Info.Name;
    public GamepadType Type => Info.Type;
    public ControllerFamily Family => Info.Family;

    internal Gamepad(uint id, IntPtr handle)
    {
        Id = id;
        Handle = handle;
        Info = ReadInfo();
        // Motion sensors are off until enabled.
        if (Info.HasGyro && !Sdl3.SDL_SetGamepadSensorEnabled(Handle, Sdl3.SensorGyro, true)) Log.Warn($"Gamepad {id}: gyro enable failed: {Sdl3.Error}");
        if (Info.HasAccel && !Sdl3.SDL_SetGamepadSensorEnabled(Handle, Sdl3.SensorAccel, true)) Log.Warn($"Gamepad {id}: accel enable failed: {Sdl3.Error}");
        Info = Info with
        {
            GyroRate = Info.HasGyro ? Sdl3.SDL_GetGamepadSensorDataRate(Handle, Sdl3.SensorGyro) : 0,
            AccelRate = Info.HasAccel ? Sdl3.SDL_GetGamepadSensorDataRate(Handle, Sdl3.SensorAccel) : 0,
        };
    }

    internal void Refresh() => Info = ReadInfo() with { GyroRate = Info.GyroRate, AccelRate = Info.AccelRate };

    private PadInfo ReadInfo()
    {
        var h = Handle;
        int touchpads = Math.Max(0, Sdl3.SDL_GetNumGamepadTouchpads(h));
        var fingers = new int[touchpads];
        for (int i = 0; i < touchpads; i++) fingers[i] = Math.Max(0, Sdl3.SDL_GetNumGamepadTouchpadFingers(h, i));
        GamepadButton[] paddleButtons = [GamepadButton.LeftPaddle1, GamepadButton.LeftPaddle2, GamepadButton.RightPaddle1, GamepadButton.RightPaddle2];
        GamepadButton[] miscButtons = [GamepadButton.Misc1, GamepadButton.Touchpad, GamepadButton.Misc2, GamepadButton.Misc3, GamepadButton.Misc4, GamepadButton.Misc5, GamepadButton.Misc6];
        return new PadInfo(
            Id, Sdl3.GamepadName(h), (GamepadType)Sdl3.SDL_GetGamepadType(h), (GamepadType)Sdl3.SDL_GetRealGamepadType(h),
            Sdl3.SDL_GetGamepadVendor(h), Sdl3.SDL_GetGamepadProduct(h), Sdl3.SDL_GetGamepadProductVersion(h),
            Sdl3.GamepadPath(h), Sdl3.GamepadSerial(h), (ConnectionState)Sdl3.SDL_GetGamepadConnectionState(h),
            Sdl3.SDL_GamepadHasSensor(h, Sdl3.SensorGyro), Sdl3.SDL_GamepadHasSensor(h, Sdl3.SensorAccel), 0, 0,
            touchpads, fingers,
            paddleButtons.Where(b => Sdl3.SDL_GamepadHasButton(h, (int)b)).ToArray(),
            miscButtons.Where(b => Sdl3.SDL_GamepadHasButton(h, (int)b)).ToArray(),
            Sdl3.SDL_GetGamepadSteamHandle(h) != 0);
    }

    internal void Poll(double now)
    {
        State.CopyTo(Previous);
        var h = Handle;
        uint buttons = 0;
        for (int b = 0; b < PadState.ButtonCount; b++)
            if (Sdl3.SDL_GetGamepadButton(h, b)) buttons |= 1u << b;
        State.Buttons = buttons;
        bool moved = buttons != 0 && buttons != Previous.Buttons;
        for (int a = 0; a < PadState.AxisCount; a++)
        {
            float v = PadState.Normalize((GamepadAxis)a, Sdl3.SDL_GetGamepadAxis(h, a));
            if (Math.Abs(v) > 0.5f && Math.Abs(State.AxisValues[a]) <= 0.5f) moved = true;
            State.AxisValues[a] = v;
        }
        if (moved) LastActivity = now;
        float* d = stackalloc float[3];
        State.HasGyro = Info.HasGyro;
        State.HasAccel = Info.HasAccel;
        if (Info.HasGyro && Sdl3.SDL_GetGamepadSensorData(h, Sdl3.SensorGyro, d, 3)) State.Gyro = new Vector3(d[0], d[1], d[2]);
        if (Info.HasAccel && Sdl3.SDL_GetGamepadSensorData(h, Sdl3.SensorAccel, d, 3)) State.Accel = new Vector3(d[0], d[1], d[2]);
        int pads = Math.Min(Info.TouchpadCount, PadState.MaxTouchpads);
        State.TouchpadCount = pads;
        for (int t = 0; t < pads; t++)
        {
            int fingers = Math.Min(Info.TouchpadFingers[t], PadState.MaxFingers);
            State.FingerCounts[t] = fingers;
            for (int f = 0; f < fingers; f++)
            {
                byte down; float x, y, p;
                State.Fingers[t, f] = Sdl3.SDL_GetGamepadTouchpadFinger(h, t, f, &down, &x, &y, &p)
                    ? new TouchFinger(down != 0, x, y, p) : default;
            }
        }
    }

    public bool IsDown(GamepadButton b) => State.IsDown(b);
    public bool Pressed(GamepadButton b) => State.IsDown(b) && !Previous.IsDown(b);
    public bool Released(GamepadButton b) => !State.IsDown(b) && Previous.IsDown(b);

    /// <summary>Rumble: low / high frequency motor strength 0..1 for <paramref name="ms"/> milliseconds (0 stops).</summary>
    public bool Rumble(float low, float high, uint ms) =>
        Sdl3.SDL_RumbleGamepad(Handle, (ushort)(Math.Clamp(low, 0, 1) * 65535), (ushort)(Math.Clamp(high, 0, 1) * 65535), ms);

    public bool RumbleTriggers(float left, float right, uint ms) =>
        Sdl3.SDL_RumbleGamepadTriggers(Handle, (ushort)(Math.Clamp(left, 0, 1) * 65535), (ushort)(Math.Clamp(right, 0, 1) * 65535), ms);

    public bool SetLed(byte r, byte g, byte b) => Sdl3.SDL_SetGamepadLED(Handle, r, g, b);

    public (PowerState State, int Percent) Power
    {
        get { int pct; var s = (PowerState)Sdl3.SDL_GetGamepadPowerInfo(Handle, &pct); return (s, pct); }
    }

    /// <summary>What's printed on a face button of this pad.</summary>
    public GamepadButtonLabel Label(GamepadButton b) => (GamepadButtonLabel)Sdl3.SDL_GetGamepadButtonLabel(Handle, (int)b);

    public bool HasButton(GamepadButton b) => Sdl3.SDL_GamepadHasButton(Handle, (int)b);

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        Sdl3.SDL_CloseGamepad(Handle);
        Handle = IntPtr.Zero;
    }
}

/// <summary>Keyboard state (scancodes), with edges.</summary>
public sealed unsafe class KeyboardState
{
    private const int Keys = 512;
    private readonly bool[] _now = new bool[Keys], _before = new bool[Keys];
    public ushort Modifiers { get; private set; }
    public double LastActivity { get; private set; }

    internal void Poll(double now)
    {
        Array.Copy(_now, _before, Keys);
        int n;
        byte* s = Sdl3.SDL_GetKeyboardState(&n);
        n = Math.Min(n, Keys);
        bool any = false;
        for (int i = 0; i < n; i++)
        {
            bool down = s[i] != 0;
            if (down && !_before[i]) any = true;
            _now[i] = down;
        }
        Modifiers = Sdl3.SDL_GetModState();
        if (any) LastActivity = now;
    }

    public bool IsDown(Scancode k) => (uint)k < Keys && _now[(int)k];
    public bool Pressed(Scancode k) => (uint)k < Keys && _now[(int)k] && !_before[(int)k];
    public bool Released(Scancode k) => (uint)k < Keys && !_now[(int)k] && _before[(int)k];
    public bool Shift => (Modifiers & Sdl3.KmodShift) != 0;
    public bool Ctrl => (Modifiers & Sdl3.KmodCtrl) != 0;
    public bool Alt => (Modifiers & Sdl3.KmodAlt) != 0;
}

/// <summary>
/// Gamepads (hotplug) and keyboard. Call <see cref="Update"/> once per frame with the window's events: it opens /
/// closes pads as they connect and snapshots every pad's <see cref="PadState"/>. Each connection is logged with
/// name, SDL gamepad type, VID/PID, path, sensors, touchpads and paddles.
/// </summary>
public sealed unsafe class Input : IDisposable
{
    private readonly List<Gamepad> _pads = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    public IReadOnlyList<Gamepad> Gamepads => _pads;
    public KeyboardState Keyboard { get; } = new();
    public event Action<Gamepad>? Connected;
    public event Action<Gamepad>? Disconnected;

    /// <summary>The pad pressed most recently (or the first connected), null with none.</summary>
    public Gamepad? Primary => _pads.Count == 0 ? null : _pads.MaxBy(p => p.LastActivity);

    /// <summary>True when the keyboard was used more recently than any pad (UI prompts then show keys).</summary>
    public bool KeyboardIsLastUsed => _pads.Count == 0 || Keyboard.LastActivity > _pads.Max(p => p.LastActivity);

    public double Now => _clock.Elapsed.TotalSeconds;

    public Input()
    {
        SdlRuntime.Init();
        int count;
        uint* ids = Sdl3.SDL_GetGamepads(&count);
        if (ids != null)
        {
            for (int i = 0; i < count; i++) Open(ids[i]);
            Sdl3.SDL_free(ids);
        }
        LogValveHidDevices();
        if (_pads.Count == 0) Log.Info("Input: no gamepad connected");
    }

    /// <summary>
    /// Logs the Valve (VID 28DE) HID devices SDL's HIDAPI layer sees - with Steam closed this shows the Steam
    /// Controller / its wireless puck (PID 1304) is reachable by SDL's own driver even before a controller reports.
    /// A puck without a connected (awake) controller produces no gamepad until the controller sends input.
    /// </summary>
    public static void LogValveHidDevices()
    {
        var devs = Sdl3.SDL_hid_enumerate(0x28DE, 0);
        if (devs == null) { Log.Info("HID: no Valve (VID 28DE) devices"); return; }
        var byProduct = new SortedDictionary<ushort, (string Name, SortedSet<int> Interfaces)>();
        for (var d = devs; d != null; d = d->Next)
        {
            if (!byProduct.TryGetValue(d->ProductId, out var entry))
                byProduct[d->ProductId] = entry = (WideString(d->ProductString), []);
            entry.Interfaces.Add(d->InterfaceNumber);
        }
        Sdl3.SDL_hid_free_enumeration(devs);
        foreach (var (pid, (name, ifs)) in byProduct)
            Log.Info($"HID: Valve VID 28DE PID {pid:X4} \"{name}\" interfaces [{string.Join(",", ifs)}]{(pid == 0x1304 ? " (Steam Controller wireless puck)" : "")}");
    }

    private static string WideString(IntPtr p)
    {
        if (p == IntPtr.Zero) return "";
        if (OperatingSystem.IsWindows()) return System.Runtime.InteropServices.Marshal.PtrToStringUni(p) ?? "";
        var sb = new System.Text.StringBuilder();   // wchar_t is UTF-32 on Linux / macOS
        for (int* c = (int*)p; *c != 0 && sb.Length < 256; c++) sb.Append(char.ConvertFromUtf32(*c));
        return sb.ToString();
    }

    public Gamepad? Find(uint id) => _pads.Find(p => p.Id == id);

    private void Open(uint id)
    {
        if (Find(id) is not null) return;
        var h = Sdl3.SDL_OpenGamepad(id);
        if (h == IntPtr.Zero) { Log.Warn($"Gamepad {id}: SDL_OpenGamepad failed: {Sdl3.Error}"); return; }
        var pad = new Gamepad(id, h) { LastActivity = Now };
        _pads.Add(pad);
        var (power, pct) = pad.Power;
        Log.Info($"Gamepad connected: id={id} {pad.Info} power={power}{(pct >= 0 ? $" {pct}%" : "")}");
        Connected?.Invoke(pad);
    }

    private void Close(uint id)
    {
        var pad = Find(id);
        if (pad is null) return;
        _pads.Remove(pad);
        Log.Info($"Gamepad disconnected: id={id} \"{pad.Name}\"");
        Disconnected?.Invoke(pad);
        pad.Dispose();
    }

    /// <summary>Handles hotplug events and polls all pads and the keyboard.</summary>
    public void Update(IReadOnlyList<PlatformEvent> events)
    {
        foreach (var e in events)
            switch (e)
            {
                case GamepadAddedEvent a: Open(a.PadId); break;
                case GamepadRemovedEvent r: Close(r.PadId); break;
                case GamepadRemappedEvent m:
                    if (Find(m.PadId) is { } pad) { pad.Refresh(); Log.Info($"Gamepad remapped: id={m.PadId} {pad.Info}"); }
                    break;
            }
        double now = Now;
        foreach (var p in _pads) p.Poll(now);
        Keyboard.Poll(now);
    }

    public void Dispose()
    {
        foreach (var p in _pads) p.Dispose();
        _pads.Clear();
    }
}

/// <summary>USB HID scancodes (SDL_Scancode) for the keys the games and UI use.</summary>
public enum Scancode
{
    Unknown = 0,
    A = 4, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,
    D1 = 30, D2, D3, D4, D5, D6, D7, D8, D9, D0,
    Return = 40, Escape = 41, Backspace = 42, Tab = 43, Space = 44, Minus = 45, Equals = 46,
    LeftBracket = 47, RightBracket = 48, Backslash = 49, Semicolon = 51, Apostrophe = 52, Grave = 53,
    Comma = 54, Period = 55, Slash = 56, CapsLock = 57,
    F1 = 58, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
    PrintScreen = 70, ScrollLock = 71, Pause = 72, Insert = 73, Home = 74, PageUp = 75, Delete = 76, End = 77, PageDown = 78,
    Right = 79, Left = 80, Down = 81, Up = 82,
    KpEnter = 88,
    LCtrl = 224, LShift = 225, LAlt = 226, LGui = 227, RCtrl = 228, RShift = 229, RAlt = 230, RGui = 231,
}
