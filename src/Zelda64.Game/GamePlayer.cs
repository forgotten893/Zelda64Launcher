using System.Diagnostics;
using N64;
using N64.Video;
using Zelda64.Platform;

namespace Zelda64.Game;

/// <summary>Command-line options of a game player (the launcher starts the players with these).</summary>
public sealed class PlayerOptions
{
    public string? RomPath;
    public string? HackPath;
    public string? HackId;
    public readonly List<long> CaptureFields = [];
    public string? CaptureDir;
    public long ExitAfterFields;
    public readonly List<string> Presses = [];
    public bool? Fullscreen;
    public bool Benchmark;
    /// <summary>Thumbnail every N fields into contact sheets (0 = off; defaults to 4 when --capture-dir is given).</summary>
    public int SheetEvery = -1;
    public string? LoadState;
    public readonly List<(long Field, string Path)> SaveStates = [];

    public static PlayerOptions Parse(string[] args)
    {
        var o = new PlayerOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--rom": o.RomPath = Next(); break;
                case "--hack": o.HackPath = Next(); break;
                case "--hack-id": o.HackId = Next(); break;
                case "--capture": o.CaptureFields.AddRange(Next().Split(',').Select(long.Parse)); break;
                case "--capture-every":
                {
                    var p = Next().Split(':');
                    long step = long.Parse(p[0]), from = p.Length > 1 ? long.Parse(p[1]) : step, to = p.Length > 2 ? long.Parse(p[2]) : 100000;
                    for (long x = from; x <= to; x += step) o.CaptureFields.Add(x);
                    break;
                }
                case "--capture-dir": o.CaptureDir = Next(); break;
                case "--exit-after": o.ExitAfterFields = long.Parse(Next()); break;
                case "--press": o.Presses.Add(Next()); break;
                case "--fullscreen": o.Fullscreen = true; break;
                case "--windowed": o.Fullscreen = false; break;
                case "--benchmark": o.Benchmark = true; break;
                case "--sheet-every": o.SheetEvery = int.Parse(Next()); break;
                case "--load-state": o.LoadState = Next(); break;
                case "--save-state-at":
                {
                    string v = Next();
                    int colon = v.IndexOf(':');
                    o.SaveStates.Add((long.Parse(v[..colon]), v[(colon + 1)..]));
                    break;
                }
            }
        }
        return o;
    }
}

/// <summary>
/// Runs one game: verifies the ROM (and applies a romhack), boots the N64, and drives emulation, rendering,
/// input, audio and saves. Shared by MajorasMask.exe and OcarinaOfTime.exe.
/// </summary>
public static class GamePlayer
{
    public static int Run(GameInfo game, string[] args)
    {
        var opt = PlayerOptions.Parse(args);
        Log.FilePath = Path.Combine(AppPaths.Logs, $"{game.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        Log.Info($"{game.Name} player starting ({string.Join(' ', args)})");
        try
        {
            return RunGame(game, opt);
        }
        catch (Exception e)
        {
            Log.Error("Player crashed", e);
            return 2;
        }
    }

    private static int RunGame(GameInfo game, PlayerOptions opt)
    {
        var settings = Settings.Load();
        var check = RomLoader.LoadVerified(game, settings, opt.RomPath);
        Log.Info($"ROM: {check.Message}");
        if (!check.Ok) return 3;
        settings.Save();
        byte[] rom = check.BigEndianRom!;
        string? hackId = opt.HackId;
        if (opt.HackPath != null)
        {
            var (patched, msg) = RomLoader.ApplyHack(rom, opt.HackPath);
            if (patched == null) { Log.Error($"Romhack: {msg}"); return 4; }
            rom = patched;
            hackId ??= Path.GetFileNameWithoutExtension(opt.HackPath);
            Log.Info($"Romhack {hackId} applied in memory. {msg}");
        }

        string saveDir = AppPaths.Saves(game, hackId);
        string savePath = Path.Combine(saveDir, game.SaveType == SaveType.Flash128K ? "save.fla" : "save.sra");
        byte[]? save = File.Exists(savePath) ? File.ReadAllBytes(savePath) : null;
        Log.Info($"Save: {savePath}{(save != null ? "" : " (new)")}");

        using var window = new GameWindow($"{game.ShortName}{(hackId != null ? $" - {hackId}" : "")}", 1280, 960,
            opt.Fullscreen ?? settings.Fullscreen);
        using var vk = new VulkanContext(window, game.ShortName, settings.VSync);
        using var renderer = new N64Renderer(vk) { ResolutionScale = settings.ResolutionScale };
        using var input = new Input();
        var mapper = new N64Input { GyroEnabled = settings.GyroAim, GyroSensitivity = settings.GyroSensitivity, InvertGyroY = settings.InvertGyroY };
        foreach (var p in opt.Presses) mapper.AddScript(p);

        var machine = new Machine(new Cartridge(rom, game.SaveType, save));
        var gfx = new GfxHle();
        machine.Rsp = gfx;
        var interp = new FrameInterpolator();
        gfx.FrameRecorded += f => interp.Push(f, machine.Fields);
        machine.Controllers[0].RumbleChanged += on =>
        {
            if (settings.Rumble) input.Primary?.Rumble(on ? 0.6f : 0, on ? 0.6f : 0, on ? 2000u : 0);
        };
        var hooks = new GameHooks(game, machine);
        machine.BootHle();
        string quickState = Path.Combine(saveDir, "quick.state");
        if (opt.LoadState != null)
        {
            using var fs = File.OpenRead(opt.LoadState);
            machine.LoadState(fs);
            hooks.Resync(ReadPlay(opt.LoadState));
            Log.Info($"Loaded state {opt.LoadState} at field {machine.Fields}");
        }
        Log.Info($"Video: Vulkan on {vk.GpuName}, present mode {vk.PresentMode}, interpolation {(settings.Interpolation ? "on" : "off")}, target {settings.FrameRate}");

        double outputHz = settings.FrameRate switch
        {
            FrameRateMode.Fps120 => 120,
            FrameRateMode.MatchDisplay => Math.Max(30, window.RefreshRate),
            _ => 60,
        };
        bool interpolate = settings.Interpolation && settings.FrameRate != FrameRateMode.Original;
        using var pacer = new FramePacer(outputHz);
        var clock = Stopwatch.StartNew();
        double emuStart = 0;
        long fieldsAtStart = 0;
        long lastSaveCheck = 0;
        var captures = new Queue<long>(opt.CaptureFields.OrderBy(f => f));
        string captureDir = opt.CaptureDir ?? AppPaths.Captures;
        long framesRendered = 0;
        int sheetEvery = opt.SheetEvery >= 0 ? opt.SheetEvery : (opt.CaptureDir != null ? 4 : 0);
        using var sheet = sheetEvery > 0 ? new ContactSheet(captureDir, game.Id + (hackId != null ? "-" + hackId : "")) : null;
        var cpuTime = new Stopwatch();

        while (!window.CloseRequested)
        {
            var events = window.PumpEvents();
            input.Update(events);
            foreach (var e in events)
            {
                if (e is KeyEvent { Down: true, Key: Scancode.F11 }) window.ToggleFullscreen();
                if (e is KeyEvent { Down: true, Key: Scancode.Escape } && !window.Fullscreen) window.CloseRequested = true;
                if (e is KeyEvent { Down: true, Key: Scancode.F5 }) { using (var fs = File.Create(quickState)) machine.SaveState(fs); WritePlay(quickState, hooks.Play); Log.Info($"Quick save state at field {machine.Fields}"); }
                if (e is KeyEvent { Down: true, Key: Scancode.F7 } && File.Exists(quickState)) { using (var fs = File.OpenRead(quickState)) machine.LoadState(fs); hooks.Resync(ReadPlay(quickState)); Log.Info($"Quick load state (field {machine.Fields})"); fieldsAtStart = machine.Fields; emuStart = clock.Elapsed.TotalSeconds; }
                if (e is KeyEvent { Down: true, Key: Scancode.F12 }) vk.RequestCapture(Path.Combine(captureDir, $"{game.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
            }

            // Emulation runs at 60 fields per second of wall time (or as fast as possible when benchmarking).
            double now = clock.Elapsed.TotalSeconds;
            long due = opt.Benchmark ? machine.Fields + 1 : fieldsAtStart + (long)((now - emuStart) * 60.0);
            int ran = 0;
            while (machine.Fields < due && ran < 4)
            {
                mapper.Apply(input, machine.Controllers[0], machine.Fields);
                cpuTime.Start();
                machine.RunField();
                cpuTime.Stop();
                ran++;
            }
            if (machine.Fields < due - 8) { fieldsAtStart = machine.Fields; emuStart = now; } // fell far behind: resync

            // Fractional position between fields drives interpolation at output rates above 60 Hz.
            double fieldPhase = opt.Benchmark ? 1 : Math.Clamp((now - emuStart) * 60.0 - (machine.Fields - fieldsAtStart) + 1, 0, 1);

            var vf = vk.BeginFrame();
            if (vf != null)
            {
                var frame = interp.Current;
                if (frame != null)
                {
                    var mats = interpolate ? interp.Matrices(machine.Fields, fieldPhase) : interp.CurrentMatrices;
                    renderer.Render(vf, frame, mats);
                    renderer.Present(vf, machine.ViOrigin, (int)machine.ViWidth, latest: frame);
                    framesRendered++;
                }
                bool fullCapture = captures.Count > 0 && machine.Fields >= captures.Peek();
                if (sheet != null && !fullCapture && ran > 0 && machine.Fields % sheetEvery == 0)
                {
                    long fieldNow = machine.Fields;
                    string? note = hooks.PlayerHasControl ? "ctrl" : hooks.InGameplay ? $"cs{hooks.CutsceneState}" : null;
                    vk.RequestCapture(bmp => sheet.Add(bmp, fieldNow, note));
                }
                if (fullCapture)
                {
                    long f = captures.Dequeue();
                    string capName = Path.Combine(captureDir, $"{game.Id}{(hackId != null ? "-" + hackId : "")}-field{f}");
                    vk.RequestCapture(capName + ".png");
                    if (interp.Current != null) File.WriteAllText(capName + ".txt", $"VI origin {machine.ViOrigin:X6} width {machine.ViWidth} fmt {machine.ViFormat}\n" + interp.Current.Dump());
                }
                vk.EndFrame(vf);
            }

            foreach (var (sf, sp) in opt.SaveStates)
                if (sf == machine.Fields && ran > 0) { using (var fs = File.Create(sp)) machine.SaveState(fs); WritePlay(sp, hooks.Play); Log.Info($"Saved state {sp} at field {sf}"); }
            if (machine.Cart.SaveDirty && machine.Fields - lastSaveCheck > 60)
            {
                lastSaveCheck = machine.Fields;
                machine.Cart.SaveDirty = false;
                WriteSave(savePath, machine.Cart.Save);
            }
            if (hooks.InGameplay && machine.Fields % 120 == 0 && ran > 0)
                Log.Info($"field {machine.Fields}: player {(hooks.PlayerHasControl ? "HAS CONTROL" : "no control")}, cutscene {hooks.CutsceneState}, " +
                         $"Link at {hooks.PlayerPosition?.ToString("F0") ?? "-"}, entrance 0x{hooks.Entrance:X4}");
            if (machine.Fields % 600 == 0 && ran > 0)
                Log.Info($"field {machine.Fields}: {pacer.MeasuredFps:F1} fps out, cpu {cpuTime.Elapsed.TotalMilliseconds / Math.Max(1, machine.Fields):F2} ms/field, " +
                         $"gfx tasks {gfx.TaskNumber}, ucode {string.Join(" | ", gfx.MicrocodeNames.Values.Distinct())}");
            if (opt.ExitAfterFields > 0 && machine.Fields >= opt.ExitAfterFields && captures.Count == 0) break;
            if (!opt.Benchmark) pacer.Wait();
        }
        if (machine.Cart.SaveDirty) WriteSave(savePath, machine.Cart.Save);
        Log.Info($"Gameplay reached: {(hooks.InGameplay ? $"yes, at field {hooks.GameplayStartedField}" : "no")}; gameMode now {hooks.GameMode}");
        Log.Info($"Exit at field {machine.Fields}, {framesRendered} frames rendered, cpu {cpuTime.Elapsed.TotalSeconds:F1} s");
        return 0;
    }

    // The play state pointer lives beside a save state (needed for the gameplay hooks after loading it).
    private static void WritePlay(string statePath, uint play) => File.WriteAllText(statePath + ".play", play.ToString("X8"));
    private static uint ReadPlay(string statePath) =>
        File.Exists(statePath + ".play") ? Convert.ToUInt32(File.ReadAllText(statePath + ".play").Trim(), 16) : 0;

    private static void WriteSave(string path, byte[] data)
    {
        try
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) { Log.Warn($"Save write failed: {e.Message}"); }
    }
}
