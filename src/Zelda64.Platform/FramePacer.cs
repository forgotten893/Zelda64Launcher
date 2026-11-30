// Adapted from Echoes of Weyard (forgotten893), GPL-3.0
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zelda64.Platform;

/// <summary>
/// Paces the main loop to a target rate (60, 120, the display's refresh, ...): call <see cref="Wait"/> once per
/// frame. Sleeps while more than <see cref="SpinMs"/> remains, then spins to the deadline (Windows: 1 ms timer
/// resolution via timeBeginPeriod while the pacer lives). Works with VSync on (FIFO already blocks in present; the
/// pacer then only caps a faster display) or off. A frame that falls far behind resynchronises instead of bursting.
/// Reports the measured rate once per second in <see cref="MeasuredFps"/>.
/// </summary>
public sealed class FramePacer : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _next;            // deadline of the current frame, seconds
    private double _fpsStart;
    private int _fpsFrames;
    private double _lastFrame;
    private bool _periodSet;

    /// <summary>Target rate in Hz; 0 or less = unlimited (no waiting).</summary>
    public double TargetHz { get; set; }
    /// <summary>The last stretch before the deadline that is spun rather than slept.</summary>
    public double SpinMs { get; set; } = 1.0;
    public double MeasuredFps { get; private set; }
    /// <summary>Duration of the last frame (Wait to Wait), milliseconds.</summary>
    public double LastFrameMs { get; private set; }
    public long FrameCount { get; private set; }
    /// <summary>Raised about once a second with the measured rate.</summary>
    public event Action<double>? FpsUpdated;

    public double Seconds => _clock.Elapsed.TotalSeconds;

    public FramePacer(double targetHz = 60)
    {
        TargetHz = targetHz;
        if (OperatingSystem.IsWindows())
            try { _periodSet = TimeBeginPeriod(1) == 0; } catch (DllNotFoundException) { }
        _next = Seconds;
        _fpsStart = _next;
        _lastFrame = _next;
    }

    /// <summary>Waits until the next frame's deadline and updates the statistics.</summary>
    public void Wait()
    {
        double now = Seconds;
        if (TargetHz > 0)
        {
            double period = 1.0 / TargetHz;
            _next += period;
            if (_next < now - 0.1) _next = now;   // fell far behind (load, breakpoint, window drag): resync
            double spin = SpinMs / 1000.0;
            while ((now = Seconds) < _next)
            {
                double remaining = _next - now;
                if (remaining > spin + 0.001) Thread.Sleep(Math.Max(1, (int)((remaining - spin) * 1000) - 1));
                else if (remaining > spin) Thread.Sleep(0);
                else Thread.SpinWait(50);
            }
        }
        else _next = now;

        LastFrameMs = (now - _lastFrame) * 1000;
        _lastFrame = now;
        FrameCount++;
        _fpsFrames++;
        if (now - _fpsStart >= 1)
        {
            MeasuredFps = _fpsFrames / (now - _fpsStart);
            _fpsFrames = 0;
            _fpsStart = now;
            FpsUpdated?.Invoke(MeasuredFps);
        }
    }

    /// <summary>Restarts the schedule from now (after a pause or a rate change).</summary>
    public void Reset() => _next = Seconds;

    public void Dispose()
    {
        if (_periodSet) { TimeEndPeriod(1); _periodSet = false; }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint ms);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint ms);
}
