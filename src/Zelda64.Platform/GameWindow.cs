// Adapted from Echoes of Weyard (forgotten893), GPL-3.0
using SkiaSharp;

namespace Zelda64.Platform;

/// <summary>Platform events translated from SDL, in the order they arrived.</summary>
public abstract record PlatformEvent(ulong TimestampNs);
public sealed record QuitEvent(ulong TimestampNs) : PlatformEvent(TimestampNs);
public sealed record WindowCloseRequestedEvent(ulong TimestampNs) : PlatformEvent(TimestampNs);
/// <summary>The drawable size changed (in pixels).</summary>
public sealed record WindowResizedEvent(ulong TimestampNs, int PixelWidth, int PixelHeight) : PlatformEvent(TimestampNs);
public sealed record WindowFocusEvent(ulong TimestampNs, bool Focused) : PlatformEvent(TimestampNs);
public sealed record WindowMinimizedEvent(ulong TimestampNs, bool Minimized) : PlatformEvent(TimestampNs);
public sealed record WindowFullscreenEvent(ulong TimestampNs, bool Fullscreen) : PlatformEvent(TimestampNs);
public sealed record KeyEvent(ulong TimestampNs, Scancode Key, bool Down, bool Repeat, ushort Modifiers) : PlatformEvent(TimestampNs)
{
    public bool Shift => (Modifiers & Sdl3.KmodShift) != 0;
    public bool Ctrl => (Modifiers & Sdl3.KmodCtrl) != 0;
    public bool Alt => (Modifiers & Sdl3.KmodAlt) != 0;
}
public sealed record GamepadAddedEvent(ulong TimestampNs, uint PadId) : PlatformEvent(TimestampNs);
public sealed record GamepadRemovedEvent(ulong TimestampNs, uint PadId) : PlatformEvent(TimestampNs);
public sealed record GamepadRemappedEvent(ulong TimestampNs, uint PadId) : PlatformEvent(TimestampNs);
public sealed record GamepadButtonEvent(ulong TimestampNs, uint PadId, GamepadButton Button, bool Down) : PlatformEvent(TimestampNs);
/// <summary>Axis value normalised: sticks -1..1, triggers 0..1.</summary>
public sealed record GamepadAxisEvent(ulong TimestampNs, uint PadId, GamepadAxis Axis, float Value, short Raw) : PlatformEvent(TimestampNs);
public enum SensorKind { Accel = Sdl3.SensorAccel, Gyro = Sdl3.SensorGyro }
/// <summary>Gyro in rad/s, accelerometer in m/s² (SDL's units).</summary>
public sealed record GamepadSensorEvent(ulong TimestampNs, uint PadId, SensorKind Sensor, float X, float Y, float Z, ulong SensorTimestampNs) : PlatformEvent(TimestampNs);
public enum TouchPhase { Down, Motion, Up }
/// <summary>X / Y 0..1 from the touchpad's top left.</summary>
public sealed record GamepadTouchpadEvent(ulong TimestampNs, uint PadId, int Touchpad, int Finger, TouchPhase Phase, float X, float Y, float Pressure) : PlatformEvent(TimestampNs);

/// <summary>
/// The SDL window the game renders into with Vulkan (SDL_WINDOW_VULKAN | RESIZABLE | HIGH_PIXEL_DENSITY). Call
/// <see cref="PumpEvents"/> once per frame: it drains SDL's queue into a list of <see cref="PlatformEvent"/> records,
/// tracks size / close / fullscreen, and returns the list (also kept in <see cref="Events"/> until the next pump).
/// </summary>
public sealed unsafe class GameWindow : IDisposable
{
    public IntPtr Handle { get; private set; }
    public uint WindowId { get; }
    private readonly List<PlatformEvent> _events = new(64);

    /// <summary>The events of the last <see cref="PumpEvents"/>.</summary>
    public IReadOnlyList<PlatformEvent> Events => _events;

    /// <summary>The user closed the window or the app was asked to quit.</summary>
    public bool CloseRequested { get; set; }
    public bool Focused { get; private set; } = true;
    public bool Minimized { get; private set; }

    /// <summary>Forward the (up to ~1000 Hz) gyro / accelerometer updates as events. Off: read
    /// <see cref="PadState"/> instead.</summary>
    public bool ForwardSensorEvents { get; set; } = true;

    /// <summary>Raised for every event during <see cref="PumpEvents"/>.</summary>
    public event Action<PlatformEvent>? EventReceived;

    public GameWindow(string title, int width, int height, bool fullscreen = false, SKBitmap? icon = null, bool resizable = true)
    {
        SdlRuntime.Init();
        ulong flags = Sdl3.WindowVulkan | Sdl3.WindowHighPixelDensity | (resizable ? Sdl3.WindowResizable : 0) | (fullscreen ? Sdl3.WindowFullscreen : 0);
        Handle = Sdl3.SDL_CreateWindow(title, width, height, flags);
        if (Handle == IntPtr.Zero) throw new InvalidOperationException("SDL_CreateWindow: " + Sdl3.Error);
        WindowId = Sdl3.SDL_GetWindowID(Handle);
        if (icon is not null) SetIcon(icon);
        var (pw, ph) = PixelSize;
        Log.Info($"Window: \"{title}\" {width}x{height} ({pw}x{ph} px, scale {Sdl3.SDL_GetWindowDisplayScale(Handle):0.##}), display {RefreshRate:0.##} Hz");
    }

    public string Title { set => Sdl3.SDL_SetWindowTitle(Handle, value); }

    /// <summary>Window size in pixels (the Vulkan drawable size).</summary>
    public (int Width, int Height) PixelSize
    {
        get { int w, h; Sdl3.SDL_GetWindowSizeInPixels(Handle, &w, &h); return (w, h); }
    }

    /// <summary>Window size in screen coordinates.</summary>
    public (int Width, int Height) Size
    {
        get { int w, h; Sdl3.SDL_GetWindowSize(Handle, &w, &h); return (w, h); }
        set => Sdl3.SDL_SetWindowSize(Handle, value.Width, value.Height);
    }

    public float DisplayScale => Sdl3.SDL_GetWindowDisplayScale(Handle);

    /// <summary>Refresh rate of the display the window is on (0 = unknown).</summary>
    public float RefreshRate
    {
        get
        {
            var mode = Sdl3.SDL_GetCurrentDisplayMode(Sdl3.SDL_GetDisplayForWindow(Handle));
            return mode == null ? 0 : mode->RefreshRate;
        }
    }

    public bool Fullscreen
    {
        get => (Sdl3.SDL_GetWindowFlags(Handle) & Sdl3.WindowFullscreen) != 0;
        set
        {
            if (!Sdl3.SDL_SetWindowFullscreen(Handle, value)) Log.Warn("SDL_SetWindowFullscreen: " + Sdl3.Error);
        }
    }

    public void ToggleFullscreen() => Fullscreen = !Fullscreen;

    public void SetIcon(SKBitmap icon)
    {
        using var straight = new SKBitmap(new SKImageInfo(icon.Width, icon.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!icon.CopyTo(straight, SKColorType.Bgra8888)) icon.ScalePixels(straight, SKSamplingOptions.Default);
        var surface = Sdl3.SDL_CreateSurfaceFrom(straight.Width, straight.Height, Sdl3.PixelFormatArgb8888, (void*)straight.GetPixels(), straight.RowBytes);
        if (surface == IntPtr.Zero) return;
        Sdl3.SDL_SetWindowIcon(Handle, surface);
        Sdl3.SDL_DestroySurface(surface);
    }

    /// <summary>Drains SDL's event queue. Returns this pump's events (valid until the next call).</summary>
    public IReadOnlyList<PlatformEvent> PumpEvents()
    {
        _events.Clear();
        Sdl3.Event e;
        while (Sdl3.SDL_PollEvent(&e))
        {
            var ev = Translate(in e);
            if (ev is null) continue;
            _events.Add(ev);
            EventReceived?.Invoke(ev);
        }
        return _events;
    }

    private PlatformEvent? Translate(in Sdl3.Event e)
    {
        ulong t = e.Timestamp;
        switch (e.Type)
        {
            case Sdl3.EventQuit:
                CloseRequested = true;
                return new QuitEvent(t);
            case Sdl3.EventWindowCloseRequested when e.WindowId == WindowId:
                CloseRequested = true;
                return new WindowCloseRequestedEvent(t);
            case Sdl3.EventWindowPixelSizeChanged when e.WindowId == WindowId:
                return new WindowResizedEvent(t, e.WindowData1, e.WindowData2);
            case Sdl3.EventWindowFocusGained or Sdl3.EventWindowFocusLost when e.WindowId == WindowId:
                Focused = e.Type == Sdl3.EventWindowFocusGained;
                return new WindowFocusEvent(t, Focused);
            case Sdl3.EventWindowMinimized or Sdl3.EventWindowRestored when e.WindowId == WindowId:
                Minimized = e.Type == Sdl3.EventWindowMinimized;
                return new WindowMinimizedEvent(t, Minimized);
            case Sdl3.EventWindowEnterFullscreen or Sdl3.EventWindowLeaveFullscreen when e.WindowId == WindowId:
                return new WindowFullscreenEvent(t, e.Type == Sdl3.EventWindowEnterFullscreen);
            case Sdl3.EventKeyDown or Sdl3.EventKeyUp:
                return new KeyEvent(t, (Scancode)e.KeyScancode, e.KeyDown != 0, e.KeyRepeat != 0, e.KeyMod);
            case Sdl3.EventGamepadAdded: return new GamepadAddedEvent(t, e.GamepadWhich);
            case Sdl3.EventGamepadRemoved: return new GamepadRemovedEvent(t, e.GamepadWhich);
            case Sdl3.EventGamepadRemapped: return new GamepadRemappedEvent(t, e.GamepadWhich);
            case Sdl3.EventGamepadButtonDown or Sdl3.EventGamepadButtonUp:
                return new GamepadButtonEvent(t, e.GamepadWhich, (GamepadButton)e.GamepadButton, e.Type == Sdl3.EventGamepadButtonDown);
            case Sdl3.EventGamepadAxisMotion:
                var axis = (GamepadAxis)e.GamepadAxis;
                return new GamepadAxisEvent(t, e.GamepadWhich, axis, PadState.Normalize(axis, e.GamepadAxisValue), e.GamepadAxisValue);
            case Sdl3.EventGamepadTouchpadDown or Sdl3.EventGamepadTouchpadMotion or Sdl3.EventGamepadTouchpadUp:
                var phase = e.Type == Sdl3.EventGamepadTouchpadDown ? TouchPhase.Down : e.Type == Sdl3.EventGamepadTouchpadUp ? TouchPhase.Up : TouchPhase.Motion;
                return new GamepadTouchpadEvent(t, e.GamepadWhich, e.TouchpadIndex, e.TouchpadFinger, phase, e.TouchpadX, e.TouchpadY, e.TouchpadPressure);
            case Sdl3.EventGamepadSensorUpdate when ForwardSensorEvents && e.SensorType is Sdl3.SensorAccel or Sdl3.SensorGyro:
                return new GamepadSensorEvent(t, e.GamepadWhich, (SensorKind)e.SensorType, e.SensorData0, e.SensorData1, e.SensorData2, e.SensorTimestamp);
            default:
                return null;
        }
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero) return;
        Sdl3.SDL_DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }
}
