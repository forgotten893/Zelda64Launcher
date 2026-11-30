// Adapted from Echoes of Weyard (forgotten893), GPL-3.0
using System.Reflection;
using System.Runtime.InteropServices;

namespace Zelda64.Platform;

/// <summary>
/// Hand-written SDL3 P/Invoke (no binding package) for the functions the platform layer uses. Targets SDL 3.4.20, the
/// release with the HIDAPI driver for the 2026 Steam Controller (gyro, both trackpads, four back buttons, rumble,
/// SDL_GAMEPAD_TYPE_STEAM). On Windows SDL3.dll ships next to the program (native\win-x64, zlib licence); on Linux
/// the system's libSDL3.so.0 is used; on macOS libSDL3.0.dylib.
/// </summary>
public static unsafe class Sdl3
{
    private const string Lib = "SDL3";

    static Sdl3()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(Sdl3).Assembly, Resolve); }
        catch (InvalidOperationException) { /* a resolver is already set for this assembly */ }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;   // other libraries (winmm, ...) load the default way
        string[] candidates = OperatingSystem.IsWindows() ? ["SDL3", Path.Combine(AppContext.BaseDirectory, "SDL3.dll")]
            : OperatingSystem.IsMacOS() ? ["SDL3", "libSDL3.0.dylib", "libSDL3.dylib"]
            : ["SDL3", "libSDL3.so.0", "libSDL3.so"];
        foreach (var c in candidates)
            if (NativeLibrary.TryLoad(c, assembly, path, out var handle)) return handle;
        return IntPtr.Zero;
    }

    // ---- init, version, hints, errors ----
    public const uint InitAudio = 0x10, InitVideo = 0x20, InitJoystick = 0x200, InitHaptic = 0x1000, InitGamepad = 0x2000,
        InitEvents = 0x4000, InitSensor = 0x8000;
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_Init(uint flags);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_InitSubSystem(uint flags);
    [DllImport(Lib)] public static extern uint SDL_WasInit(uint flags);
    [DllImport(Lib)] public static extern void SDL_Quit();
    [DllImport(Lib)] public static extern int SDL_GetVersion();
    [DllImport(Lib)] private static extern IntPtr SDL_GetRevision();
    public static string Revision => Marshal.PtrToStringUTF8(SDL_GetRevision()) ?? "";
    /// <summary>"3.4.20" - the SDL actually loaded.</summary>
    public static string Version { get { int v = SDL_GetVersion(); return $"{v / 1000000}.{v / 1000 % 1000}.{v % 1000}"; } }

    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Lib)] private static extern IntPtr SDL_GetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    public static string? GetHint(string name) => Marshal.PtrToStringUTF8(SDL_GetHint(name));

    // Hint names (SDL_hints.h). SDL3 has no SDL_HINT_GAMECONTROLLER_USE_BUTTON_LABELS: gamepad buttons are always
    // positional (South/East/West/North) and SDL_GetGamepadButtonLabel says what is printed on them.
    public const string HintJoystickHidapi = "SDL_JOYSTICK_HIDAPI";
    public const string HintJoystickHidapiSteam = "SDL_JOYSTICK_HIDAPI_STEAM";
    public const string HintJoystickHidapiSteamDeck = "SDL_JOYSTICK_HIDAPI_STEAMDECK";
    public const string HintJoystickAllowBackgroundEvents = "SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS";
    public const string HintJoystickEnhancedReports = "SDL_JOYSTICK_ENHANCED_REPORTS";
    public const string HintAudioDeviceSampleFrames = "SDL_AUDIO_DEVICE_SAMPLE_FRAMES";
    public const string HintAppName = "SDL_APP_NAME";

    [DllImport(Lib)] private static extern IntPtr SDL_GetError();
    public static string Error => Marshal.PtrToStringUTF8(SDL_GetError()) ?? "";
    [DllImport(Lib)] public static extern void SDL_free(void* p);

    public const uint MessageBoxError = 0x10, MessageBoxWarning = 0x20, MessageBoxInformation = 0x40;
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_ShowSimpleMessageBox(uint flags, [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message, IntPtr window);

    // ---- windows and displays ----
    public const ulong WindowFullscreen = 0x1, WindowHidden = 0x8, WindowResizable = 0x20, WindowMinimized = 0x40,
        WindowMaximized = 0x80, WindowHighPixelDensity = 0x2000, WindowVulkan = 0x10000000;
    [DllImport(Lib)]
    public static extern IntPtr SDL_CreateWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string title, int w, int h, ulong flags);
    [DllImport(Lib)] public static extern void SDL_DestroyWindow(IntPtr window);
    [DllImport(Lib)] public static extern uint SDL_GetWindowID(IntPtr window);
    [DllImport(Lib)] public static extern ulong SDL_GetWindowFlags(IntPtr window);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GetWindowSize(IntPtr window, int* w, int* h);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetWindowSize(IntPtr window, int w, int h);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GetWindowSizeInPixels(IntPtr window, int* w, int* h);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetWindowTitle(IntPtr window, [MarshalAs(UnmanagedType.LPUTF8Str)] string title);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetWindowIcon(IntPtr window, IntPtr surface);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetWindowFullscreen(IntPtr window, [MarshalAs(UnmanagedType.U1)] bool fullscreen);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_ShowWindow(IntPtr window);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_RaiseWindow(IntPtr window);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SyncWindow(IntPtr window);
    [DllImport(Lib)] public static extern float SDL_GetWindowDisplayScale(IntPtr window);
    [DllImport(Lib)] public static extern uint SDL_GetPrimaryDisplay();
    [DllImport(Lib)] public static extern uint SDL_GetDisplayForWindow(IntPtr window);
    [DllImport(Lib)] public static extern DisplayMode* SDL_GetCurrentDisplayMode(uint display);
    [DllImport(Lib)] public static extern float SDL_GetDisplayContentScale(uint display);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_ShowCursor();
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_HideCursor();

    [StructLayout(LayoutKind.Sequential)]
    public struct DisplayMode
    {
        public uint DisplayId, Format;
        public int W, H;
        public float PixelDensity, RefreshRate;
        public int RefreshRateNumerator, RefreshRateDenominator;
        public IntPtr Internal;
    }

    // ---- surfaces (the window icon) ----
    public const uint PixelFormatArgb8888 = 0x16362004;   // = SDL_PIXELFORMAT_BGRA32 on little-endian
    [DllImport(Lib)] public static extern IntPtr SDL_CreateSurfaceFrom(int w, int h, uint format, void* pixels, int pitch);
    [DllImport(Lib)] public static extern void SDL_DestroySurface(IntPtr surface);

    // ---- Vulkan ----
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_Vulkan_LoadLibrary([MarshalAs(UnmanagedType.LPUTF8Str)] string? path);
    [DllImport(Lib)] public static extern byte** SDL_Vulkan_GetInstanceExtensions(uint* count);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_Vulkan_CreateSurface(IntPtr window, IntPtr instance, void* allocator, ulong* surface);
    [DllImport(Lib)] public static extern void SDL_Vulkan_DestroySurface(IntPtr instance, ulong surface, void* allocator);

    // ---- events ----
    public const uint EventQuit = 0x100,
        EventWindowShown = 0x202, EventWindowHidden = 0x203, EventWindowExposed = 0x204, EventWindowMoved = 0x205,
        EventWindowResized = 0x206, EventWindowPixelSizeChanged = 0x207, EventWindowMinimized = 0x209,
        EventWindowMaximized = 0x20A, EventWindowRestored = 0x20B, EventWindowFocusGained = 0x20E,
        EventWindowFocusLost = 0x20F, EventWindowCloseRequested = 0x210, EventWindowDisplayChanged = 0x213,
        EventWindowEnterFullscreen = 0x217, EventWindowLeaveFullscreen = 0x218,
        EventKeyDown = 0x300, EventKeyUp = 0x301,
        EventGamepadAxisMotion = 0x650, EventGamepadButtonDown = 0x651, EventGamepadButtonUp = 0x652,
        EventGamepadAdded = 0x653, EventGamepadRemoved = 0x654, EventGamepadRemapped = 0x655,
        EventGamepadTouchpadDown = 0x656, EventGamepadTouchpadMotion = 0x657, EventGamepadTouchpadUp = 0x658,
        EventGamepadSensorUpdate = 0x659, EventGamepadUpdateComplete = 0x65A, EventGamepadSteamHandleUpdated = 0x65B;
    public const ushort KmodLShift = 0x0001, KmodRShift = 0x0002, KmodShift = 0x0003, KmodCtrl = 0x00C0, KmodAlt = 0x0300, KmodGui = 0x0C00;

    /// <summary>SDL_Event (128 bytes): the fields the platform reads, at their offsets in each event struct
    /// (SDL_events.h, 3.4: type u32, reserved u32, timestamp u64, then the event's own fields from offset 16).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct Event
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ulong Timestamp;
        // SDL_WindowEvent
        [FieldOffset(16)] public uint WindowId;
        [FieldOffset(20)] public int WindowData1;
        [FieldOffset(24)] public int WindowData2;
        // SDL_KeyboardEvent (windowID @16, which @20)
        [FieldOffset(24)] public int KeyScancode;
        [FieldOffset(28)] public uint KeyKeycode;
        [FieldOffset(32)] public ushort KeyMod;
        [FieldOffset(36)] public byte KeyDown;
        [FieldOffset(37)] public byte KeyRepeat;
        // SDL_Gamepad*Event: which (SDL_JoystickID) @16
        [FieldOffset(16)] public uint GamepadWhich;
        [FieldOffset(20)] public byte GamepadButton;    // SDL_GamepadButtonEvent.button
        [FieldOffset(21)] public byte GamepadButtonDown;
        [FieldOffset(20)] public byte GamepadAxis;      // SDL_GamepadAxisEvent.axis
        [FieldOffset(24)] public short GamepadAxisValue;
        // SDL_GamepadTouchpadEvent
        [FieldOffset(20)] public int TouchpadIndex;
        [FieldOffset(24)] public int TouchpadFinger;
        [FieldOffset(28)] public float TouchpadX;
        [FieldOffset(32)] public float TouchpadY;
        [FieldOffset(36)] public float TouchpadPressure;
        // SDL_GamepadSensorEvent
        [FieldOffset(20)] public int SensorType;
        [FieldOffset(24)] public float SensorData0;
        [FieldOffset(28)] public float SensorData1;
        [FieldOffset(32)] public float SensorData2;
        [FieldOffset(40)] public ulong SensorTimestamp;
    }
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_PollEvent(Event* e);
    [DllImport(Lib)] public static extern void SDL_PumpEvents();
    [DllImport(Lib)] public static extern byte* SDL_GetKeyboardState(int* numkeys);
    [DllImport(Lib)] public static extern ushort SDL_GetModState();

    // ---- gamepads ----
    public const int SensorAccel = 1, SensorGyro = 2;
    public const float StandardGravity = 9.80665f;
    [DllImport(Lib)] public static extern uint* SDL_GetGamepads(int* count);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_IsGamepad(uint id);
    [DllImport(Lib)] public static extern IntPtr SDL_OpenGamepad(uint id);
    [DllImport(Lib)] public static extern IntPtr SDL_GetGamepadFromID(uint id);
    [DllImport(Lib)] public static extern void SDL_CloseGamepad(IntPtr pad);
    [DllImport(Lib)] public static extern uint SDL_GetGamepadID(IntPtr pad);
    [DllImport(Lib)] private static extern IntPtr SDL_GetGamepadName(IntPtr pad);
    [DllImport(Lib)] private static extern IntPtr SDL_GetGamepadPath(IntPtr pad);
    [DllImport(Lib)] private static extern IntPtr SDL_GetGamepadSerial(IntPtr pad);
    public static string GamepadName(IntPtr pad) => Marshal.PtrToStringUTF8(SDL_GetGamepadName(pad)) ?? "";
    public static string GamepadPath(IntPtr pad) => Marshal.PtrToStringUTF8(SDL_GetGamepadPath(pad)) ?? "";
    public static string GamepadSerial(IntPtr pad) => Marshal.PtrToStringUTF8(SDL_GetGamepadSerial(pad)) ?? "";
    [DllImport(Lib)] public static extern int SDL_GetGamepadType(IntPtr pad);
    [DllImport(Lib)] public static extern int SDL_GetRealGamepadType(IntPtr pad);
    [DllImport(Lib)] public static extern ushort SDL_GetGamepadVendor(IntPtr pad);
    [DllImport(Lib)] public static extern ushort SDL_GetGamepadProduct(IntPtr pad);
    [DllImport(Lib)] public static extern ushort SDL_GetGamepadProductVersion(IntPtr pad);
    [DllImport(Lib)] public static extern ulong SDL_GetGamepadSteamHandle(IntPtr pad);
    [DllImport(Lib)] public static extern int SDL_GetGamepadConnectionState(IntPtr pad);
    [DllImport(Lib)] public static extern int SDL_GetGamepadPowerInfo(IntPtr pad, int* percent);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GamepadHasButton(IntPtr pad, int button);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GetGamepadButton(IntPtr pad, int button);
    [DllImport(Lib)] public static extern int SDL_GetGamepadButtonLabel(IntPtr pad, int button);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GamepadHasAxis(IntPtr pad, int axis);
    [DllImport(Lib)] public static extern short SDL_GetGamepadAxis(IntPtr pad, int axis);
    [DllImport(Lib)] public static extern int SDL_GetNumGamepadTouchpads(IntPtr pad);
    [DllImport(Lib)] public static extern int SDL_GetNumGamepadTouchpadFingers(IntPtr pad, int touchpad);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_GetGamepadTouchpadFinger(IntPtr pad, int touchpad, int finger, byte* down, float* x, float* y, float* pressure);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GamepadHasSensor(IntPtr pad, int type);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool SDL_SetGamepadSensorEnabled(IntPtr pad, int type, [MarshalAs(UnmanagedType.U1)] bool enabled);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GamepadSensorEnabled(IntPtr pad, int type);
    [DllImport(Lib)] public static extern float SDL_GetGamepadSensorDataRate(IntPtr pad, int type);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GetGamepadSensorData(IntPtr pad, int type, float* data, int count);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_RumbleGamepad(IntPtr pad, ushort low, ushort high, uint ms);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_RumbleGamepadTriggers(IntPtr pad, ushort left, ushort right, uint ms);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetGamepadLED(IntPtr pad, byte r, byte g, byte b);

    // ---- raw HID enumeration (diagnostics: is the Steam Controller puck there?) ----
    [StructLayout(LayoutKind.Sequential)]
    public struct HidDeviceInfo
    {
        public IntPtr Path;
        public ushort VendorId, ProductId;
        public IntPtr SerialNumber;   // wchar_t*
        public ushort ReleaseNumber;
        public IntPtr ManufacturerString, ProductString;   // wchar_t*
        public ushort UsagePage, Usage;
        public int InterfaceNumber, InterfaceClass, InterfaceSubclass, InterfaceProtocol;
        public int BusType;
        public HidDeviceInfo* Next;
    }
    [DllImport(Lib)] public static extern HidDeviceInfo* SDL_hid_enumerate(ushort vendorId, ushort productId);
    [DllImport(Lib)] public static extern void SDL_hid_free_enumeration(HidDeviceInfo* devs);

    // ---- time ----
    [DllImport(Lib)] public static extern ulong SDL_GetPerformanceCounter();
    [DllImport(Lib)] public static extern ulong SDL_GetPerformanceFrequency();
    [DllImport(Lib)] public static extern ulong SDL_GetTicks();
    [DllImport(Lib)] public static extern void SDL_Delay(uint ms);
    [DllImport(Lib)] public static extern void SDL_DelayNS(ulong ns);
    [DllImport(Lib)] public static extern void SDL_DelayPrecise(ulong ns);

    // ---- audio (streams on the default playback device) ----
    public const uint AudioDefaultPlayback = 0xFFFFFFFF;
    public const uint AudioS16Le = 0x8010, AudioF32Le = 0x8120;
    [StructLayout(LayoutKind.Sequential)] public struct AudioSpec { public uint Format; public int Channels, Freq; }
    [DllImport(Lib)] public static extern IntPtr SDL_OpenAudioDeviceStream(uint device, AudioSpec* spec, IntPtr callback, IntPtr userdata);
    [DllImport(Lib)] public static extern void SDL_DestroyAudioStream(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_ResumeAudioStreamDevice(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_PauseAudioStreamDevice(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_PutAudioStreamData(IntPtr stream, void* buf, int len);
    [DllImport(Lib)] public static extern int SDL_GetAudioStreamQueued(IntPtr stream);
    [DllImport(Lib)] public static extern int SDL_GetAudioStreamAvailable(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_ClearAudioStream(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_FlushAudioStream(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetAudioStreamFormat(IntPtr stream, AudioSpec* src, AudioSpec* dst);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetAudioStreamFrequencyRatio(IntPtr stream, float ratio);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_SetAudioStreamGain(IntPtr stream, float gain);
    [DllImport(Lib)] public static extern uint SDL_GetAudioStreamDevice(IntPtr stream);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool SDL_GetAudioDeviceFormat(uint device, AudioSpec* spec, int* sampleFrames);
    [DllImport(Lib)] private static extern IntPtr SDL_GetAudioDeviceName(uint device);
    public static string AudioDeviceName(uint device) => Marshal.PtrToStringUTF8(SDL_GetAudioDeviceName(device)) ?? "";
    [DllImport(Lib)] private static extern IntPtr SDL_GetCurrentAudioDriver();
    public static string AudioDriver => Marshal.PtrToStringUTF8(SDL_GetCurrentAudioDriver()) ?? "";

    /// <summary>A message box that works before SDL is initialised.</summary>
    public static void Message(uint flags, string title, string message) => SDL_ShowSimpleMessageBox(flags, title, message, IntPtr.Zero);
}

/// <summary>
/// Starts SDL once for the whole process with the hints the platform needs: SDL's own HIDAPI driver for Steam
/// Controllers (so the 2026 Steam Controller works with gyro, trackpads and back buttons while Steam is closed) and
/// gamepad events while the window isn't focused.
/// </summary>
public static class SdlRuntime
{
    private static bool _started;
    private static readonly object Gate = new();

    /// <summary>Initialises SDL video, gamepads (with sensors and haptics), audio and events. Safe to call repeatedly.</summary>
    public static void Init(string appName = "Zelda64")
    {
        lock (Gate)
        {
            if (_started) return;
            Sdl3.SDL_SetHint(Sdl3.HintAppName, appName);
            Sdl3.SDL_SetHint(Sdl3.HintJoystickHidapi, "1");
            Sdl3.SDL_SetHint(Sdl3.HintJoystickHidapiSteam, "1");   // explicit: the Steam Controller HIDAPI driver (default "0")
            Sdl3.SDL_SetHint(Sdl3.HintJoystickHidapiSteamDeck, "1");
            Sdl3.SDL_SetHint(Sdl3.HintJoystickAllowBackgroundEvents, "1");
            Sdl3.SDL_SetHint(Sdl3.HintJoystickEnhancedReports, "1");   // full reports (gyro, touchpads) from PS4/PS5 pads
            if (!Sdl3.SDL_Init(Sdl3.InitVideo | Sdl3.InitEvents | Sdl3.InitGamepad | Sdl3.InitJoystick | Sdl3.InitSensor | Sdl3.InitHaptic))
                throw new InvalidOperationException("SDL_Init: " + Sdl3.Error);
            if (!Sdl3.SDL_InitSubSystem(Sdl3.InitAudio)) Log.Warn("SDL audio unavailable: " + Sdl3.Error);
            _started = true;
            Log.Info($"SDL {Sdl3.Version} ({Sdl3.Revision}), {Sdl3.HintJoystickHidapiSteam}={Sdl3.GetHint(Sdl3.HintJoystickHidapiSteam)}");
        }
    }

    public static bool Started => _started;

    public static void Quit()
    {
        lock (Gate)
        {
            if (!_started) return;
            Sdl3.SDL_Quit();
            _started = false;
        }
    }
}
