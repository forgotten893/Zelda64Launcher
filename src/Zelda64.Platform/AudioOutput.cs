// Adapted from Echoes of Weyard (forgotten893), GPL-3.0
namespace Zelda64.Platform;

/// <summary>
/// Sound out through an SDL3 audio stream on the default playback device. The source is interleaved signed 16-bit
/// samples at the game's rate (N64: ~32 kHz stereo, set by the game's audio interface; changeable at runtime - SDL
/// resamples to the device). Keeps roughly <see cref="TargetLatencyMs"/> queued: when the queue runs (nearly) dry it
/// is refilled with silence at once (an underrun is counted, no crackle loop), and a runaway queue is trimmed.
/// </summary>
public sealed unsafe class AudioOutput : IDisposable
{
    private IntPtr _stream;
    private short[] _silence = [];

    public int SampleRate { get; private set; }
    public int Channels { get; }
    public int TargetLatencyMs { get; set; }
    public int Underruns { get; private set; }
    public bool Available => _stream != IntPtr.Zero;
    public string Device { get; } = "no audio device";

    /// <summary>After a pause an empty queue isn't counted as an underrun.</summary>
    public bool Resumed { get; set; } = true;

    private int BytesPerFrame => Channels * 2;

    public AudioOutput(int sampleRate = 32000, int channels = 2, int targetLatencyMs = 50)
    {
        SdlRuntime.Init();
        SampleRate = sampleRate;
        Channels = channels;
        TargetLatencyMs = targetLatencyMs;
        Sdl3.SDL_SetHint(Sdl3.HintAudioDeviceSampleFrames, "512");
        var want = new Sdl3.AudioSpec { Format = Sdl3.AudioS16Le, Channels = channels, Freq = sampleRate };
        _stream = Sdl3.SDL_OpenAudioDeviceStream(Sdl3.AudioDefaultPlayback, &want, IntPtr.Zero, IntPtr.Zero);
        if (_stream == IntPtr.Zero)
        {
            Log.Warn("Audio: no output device: " + Sdl3.Error);
            return;
        }
        uint dev = Sdl3.SDL_GetAudioStreamDevice(_stream);
        Sdl3.AudioSpec have;
        int frames = 0;
        Device = Sdl3.SDL_GetAudioDeviceFormat(dev, &have, &frames)
            ? $"\"{Sdl3.AudioDeviceName(dev)}\" via {Sdl3.AudioDriver}: {have.Freq} Hz, {have.Channels} ch, {frames}-frame buffer"
            : $"{Sdl3.AudioDriver}";
        Sdl3.SDL_ResumeAudioStreamDevice(_stream);
        Log.Info($"Audio: {Device}; source {sampleRate} Hz x{channels} s16, target latency {targetLatencyMs} ms");
    }

    /// <summary>Changes the source rate (e.g. the game reprogrammed its audio DAC); queued audio keeps playing.</summary>
    public void SetSampleRate(int hz)
    {
        if (hz == SampleRate || hz <= 0) return;
        SampleRate = hz;
        if (_stream == IntPtr.Zero) return;
        var src = new Sdl3.AudioSpec { Format = Sdl3.AudioS16Le, Channels = Channels, Freq = hz };
        if (!Sdl3.SDL_SetAudioStreamFormat(_stream, &src, null)) Log.Warn("SDL_SetAudioStreamFormat: " + Sdl3.Error);
    }

    /// <summary>Playback speed tweak (1 = normal), e.g. for gentle drift correction or fast-forward. 0.01..100.</summary>
    public void SetFrequencyRatio(float ratio)
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_SetAudioStreamFrequencyRatio(_stream, Math.Clamp(ratio, 0.01f, 100f));
    }

    public void SetGain(float gain)
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_SetAudioStreamGain(_stream, Math.Max(0, gain));
    }

    /// <summary>Source frames (sample pairs for stereo) waiting to be played.</summary>
    public int QueuedFrames => _stream == IntPtr.Zero ? 0 : Math.Max(0, Sdl3.SDL_GetAudioStreamQueued(_stream)) / BytesPerFrame;

    /// <summary>Queued audio in milliseconds (at the source rate).</summary>
    public double QueuedMs => QueuedFrames * 1000.0 / SampleRate;

    private int TargetFrames => SampleRate * TargetLatencyMs / 1000;

    /// <summary>Queues interleaved samples (length a multiple of <see cref="Channels"/>).</summary>
    public void Queue(ReadOnlySpan<short> samples)
    {
        if (_stream == IntPtr.Zero || samples.Length == 0) return;
        int queued = QueuedFrames;
        // Far too much queued (the game ran fast, or a stall): drop it, latency matters more than a skip.
        if (queued > TargetFrames * 4) { Sdl3.SDL_ClearAudioStream(_stream); queued = 0; }
        // Nearly dry (start, after a pause, or the producer fell behind): pad to the target with silence at once.
        if (queued < SampleRate / 200)
        {
            if (!Resumed) Underruns++;
            int pad = Math.Max(0, TargetFrames - queued - samples.Length / Channels);
            if (pad > 0)
            {
                if (_silence.Length < pad * Channels) _silence = new short[pad * Channels];
                fixed (short* z = _silence) Sdl3.SDL_PutAudioStreamData(_stream, z, pad * BytesPerFrame);
            }
        }
        Resumed = false;
        fixed (short* p = samples) Sdl3.SDL_PutAudioStreamData(_stream, p, samples.Length * 2);
    }

    public void Clear()
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_ClearAudioStream(_stream);
        Resumed = true;
    }

    public void Pause()
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_PauseAudioStreamDevice(_stream);
        Resumed = true;
    }

    public void Resume()
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_ResumeAudioStreamDevice(_stream);
        Resumed = true;
    }

    public void Dispose()
    {
        if (_stream != IntPtr.Zero) Sdl3.SDL_DestroyAudioStream(_stream);
        _stream = IntPtr.Zero;
    }
}
