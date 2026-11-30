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
    /// <summary>Test switch: widescreen on (not saved) in a 16:9 window.</summary>
    public bool Widescreen;
    /// <summary>Test switch: widescreen HUD at the edges (true) or centre (false), not saved.</summary>
    public bool? HudAtEdges;
    /// <summary>Test switch: once the player has control, transition to this entrance (OoT entrance index).</summary>
    public int? Warp;
    /// <summary>Test switch: frame interpolation forced on/off for this run (not saved).</summary>
    public bool? Interpolation;
    public bool Benchmark;
    /// <summary>Thumbnail every N fields into contact sheets (0 = off; defaults to 4 when --capture-dir is given).</summary>
    public int SheetEvery = -1;
    public string? LoadState;
    public long OpenMenuAt = -1;
    public string? StateOnControl;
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
                case "--widescreen": o.Widescreen = true; break;
                case "--hud": o.HudAtEdges = Next() is "edges" or "sides"; break;
                case "--warp": o.Warp = Convert.ToInt32(Next(), 16); break;
                case "--interpolation": o.Interpolation = Next() is "on" or "1" or "true"; break;
                case "--sheet-every": o.SheetEvery = int.Parse(Next()); break;
                case "--load-state": o.LoadState = Next(); break;
                case "--open-menu-at": o.OpenMenuAt = long.Parse(Next()); break;
                case "--state-on-control": o.StateOnControl = Next(); break;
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
        string tag = opt.HackId ?? (opt.HackPath != null ? Path.GetFileNameWithoutExtension(opt.HackPath) : null) ?? "";
        tag = string.Concat(tag.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        Log.FilePath = Path.Combine(AppPaths.Logs, $"{game.Id}{(tag.Length > 0 ? "-" + tag : "")}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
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

        if (opt.Widescreen) settings.Widescreen = true;
        if (opt.HudAtEdges is { } hudEdges) settings.HudAtEdges = hudEdges;
        if (opt.Interpolation is { } forceInterp) settings.Interpolation = forceInterp;
        using var window = new GameWindow($"{game.ShortName}{(hackId != null ? $" - {hackId}" : "")}", opt.Widescreen ? 1706 : 1280, 960,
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
        var audioHle = new AudioHle();
        gfx.AudioTask = audioHle.Run;
        using var audioOut = opt.Benchmark ? null : new AudioOutput(32000);
        short[] audioTmp = new short[8192];
        int audioPeak = 0; long audioSamples = 0;
        int audioRate = 0;
        machine.AudioBuffer += (data, freq) =>
        {
            if (audioOut == null || !audioOut.Available) return;
            if (freq != audioRate) { audioRate = freq; audioOut.SetSampleRate(freq); }
            if (audioOut.QueuedMs > 200) return; // fell behind (e.g. after a pause): drop rather than lag
            var span = data.Span;
            int n = Math.Min(span.Length / 2, audioTmp.Length);
            for (int i = 0; i < n; i++) { audioTmp[i] = (short)(span[i * 2] << 8 | span[i * 2 + 1]); audioPeak = Math.Max(audioPeak, Math.Abs((int)audioTmp[i])); }
            audioSamples += n;
            audioOut.Queue(audioTmp.AsSpan(0, n));
        };
        // Frames replaced by a newer one before they were drawn still get drawn (offscreen), in order.
        var pendingFrames = new List<DrawFrame>();
        long lastDrawnTask = -1;
        int warpPlayInits = -1;
        bool noWideCull = Environment.GetEnvironmentVariable("ZELDA64_NO_WIDE_CULL") == "1"; // compare against the 4:3 actor culling
        uint lastExtentHeight = 0;
        string? dumpTargetAt = null;
        uint[] dumpTargets = Environment.GetEnvironmentVariable("ZELDA64_DUMP_TARGET") is { } dt ? dt.Split(',').Select(x => Convert.ToUInt32(x, 16)).ToArray() : [];
        gfx.FrameRecorded += f =>
        {
            if (interp.Current is { } prev && prev.TaskNumber != lastDrawnTask && pendingFrames.Count < 8)
            {
                var copy = new DrawFrame();
                copy.CopyFrom(prev);
                pendingFrames.Add(copy);
            }
            interp.Push(f, machine.Fields);
            // Pause-screen capture: draw it now and put the pixels into RDRAM before the CPU processes them.
            if (lastExtentHeight > 0 && renderer.FramebufferCaptures(f) is { Count: > 0 } captures)
            {
                foreach (var pf in pendingFrames) renderer.RenderOffscreen(pf, lastExtentHeight);
                pendingFrames.Clear();
                renderer.RenderOffscreen(f, lastExtentHeight);
                lastDrawnTask = f.TaskNumber;
                renderer.WriteBack(f, machine.Rdram, captures);
                Log.Info($"Framebuffer capture into {string.Join(",", captures.Select(a => a.ToString("X6")))} written back (task {f.TaskNumber})");
            }
        };
        // ZELDA64_DUMP_TASKS=first-last: write the draw list of those graphics tasks (debugging).
        if (Environment.GetEnvironmentVariable("ZELDA64_DUMP_TASKS") is { } dumpSpec && dumpSpec.Split('-') is [var d0, var d1])
        {
            long first = long.Parse(d0), last = long.Parse(d1);
            string dumpDir = opt.CaptureDir ?? AppPaths.Captures;
            gfx.FrameRecorded += f =>
            {
                if (f.TaskNumber < first || f.TaskNumber > last) return;
                File.WriteAllText(Path.Combine(dumpDir, $"task{f.TaskNumber}.txt"),
                    $"bg sources [{string.Join(",", gfx.BgSources.Select(a => a.ToString("X6")))}]\n" + f.Dump(2000));
            };
        }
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

        double outputHz;
        outputHz = settings.FrameRate switch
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
        double lastHeartbeat = 0;
        long lastWriteBack = -1;
        // Experimental: copy rendered framebuffers back into RDRAM for game code that reads them on the CPU.
        // Off by default: it stalls the GPU once per game frame and nothing tested needs it (the RDP-side
        // reads are served from GPU snapshots).
        bool writeBack = Environment.GetEnvironmentVariable("ZELDA64_FB_WRITEBACK") == "1";
        ushort lastButtons = 0; bool lastAim = false;
        foreach (var gp in input.Gamepads) Log.Info($"Controller: {gp.Info}");
        input.Connected += gp => Log.Info($"Controller connected: {gp.Info}");
        long fpsFrames = 0; double fpsTime = 0;
        fieldsAtStart = machine.Fields; // a loaded state starts mid-game
        var ui = new UiInput(input);
        using var menu = new InGameMenu(settings);
        using var compositor = new UiCompositor(vk);
        var bootState = new MemoryStream();
        if (opt.LoadState == null) machine.SaveState(bootState);
        menu.ShowToast($"{game.ShortName}: Back / F1 opens the menu", 4);
        void QuickSave()
        {
            using (var fs = File.Create(quickState)) machine.SaveState(fs);
            WritePlay(quickState, hooks.Play);
            Log.Info($"Quick save state at field {machine.Fields}");
            menu.ShowToast("State saved");
        }
        void QuickLoad()
        {
            if (!File.Exists(quickState)) { menu.ShowToast("No saved state yet"); return; }
            using (var fs = File.OpenRead(quickState)) machine.LoadState(fs);
            hooks.Resync(ReadPlay(quickState));
            Log.Info($"Quick load state (field {machine.Fields})");
            fieldsAtStart = machine.Fields; emuStart = clock.Elapsed.TotalSeconds;
            menu.ShowToast("State loaded");
        }
        void ApplyVideo()
        {
            vk.VSync = settings.VSync;
            outputHz = settings.FrameRate switch { FrameRateMode.Fps120 => 120, FrameRateMode.MatchDisplay => Math.Max(30, window.RefreshRate), _ => 60 };
            pacer.TargetHz = outputHz;
            interpolate = settings.Interpolation && settings.FrameRate != FrameRateMode.Original;
            mapper.GyroEnabled = settings.GyroAim;
            Log.Info($"Video settings: V-Sync {(settings.VSync ? "on" : "off")}, {settings.FrameRate}, interpolation {(interpolate ? "on" : "off")}, widescreen {(settings.Widescreen ? "on" : "off")}");
        }

        while (!window.CloseRequested)
        {
            var events = window.PumpEvents();
            input.Update(events);
            ui.Update();
            bool openMenu = false;
            foreach (var p in input.Gamepads) if (p.Pressed(GamepadButton.Back) || p.Pressed(GamepadButton.Guide)) openMenu = true;
            foreach (var e in events)
            {
                if (e is KeyEvent { Down: true, Key: Scancode.F11 }) window.ToggleFullscreen();
                if (e is KeyEvent { Down: true, Repeat: false, Key: Scancode.Escape or Scancode.F1 }) openMenu = true;
                if (e is KeyEvent { Down: true, Key: Scancode.F5 }) QuickSave();
                if (e is KeyEvent { Down: true, Key: Scancode.F7 }) QuickLoad();
                if (e is KeyEvent { Down: true, Key: Scancode.F12 }) vk.RequestCapture(Path.Combine(captureDir, $"{game.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.png"));
            }

            if (machine.Fields == opt.OpenMenuAt && !menu.Open) openMenu = true;
            if (openMenu && !menu.Open) { menu.Open = true; openMenu = false; Log.Info("Menu opened"); }
            if (menu.Open)
            {
                var cmd = openMenu ? InGameMenu.Command.Resume : menu.Update(ui);
                switch (cmd)
                {
                    case InGameMenu.Command.Resume: menu.Open = false; fieldsAtStart = machine.Fields; emuStart = clock.Elapsed.TotalSeconds; break;
                    case InGameMenu.Command.VideoChanged: ApplyVideo(); break;
                    case InGameMenu.Command.SaveState: QuickSave(); menu.Open = false; fieldsAtStart = machine.Fields; emuStart = clock.Elapsed.TotalSeconds; break;
                    case InGameMenu.Command.LoadState: QuickLoad(); menu.Open = false; break;
                    case InGameMenu.Command.Reset:
                        if (bootState.Length > 0) { bootState.Position = 0; machine.LoadState(bootState); hooks.Resync(0); }
                        menu.Open = false; fieldsAtStart = machine.Fields; emuStart = clock.Elapsed.TotalSeconds;
                        Log.Info("Game reset");
                        break;
                    case InGameMenu.Command.Quit: window.CloseRequested = true; break;
                }
            }

            // Emulation runs at 60 fields per second of wall time (or as fast as possible when benchmarking).
            double now = clock.Elapsed.TotalSeconds;
            if (menu.Open) { fieldsAtStart = machine.Fields; emuStart = now; }
            long due = opt.Benchmark ? machine.Fields + 1 : fieldsAtStart + (long)((now - emuStart) * 60.0);
            int ran = 0;
            while (machine.Fields < due && ran < 4)
            {
                mapper.AimActive = hooks.IsFirstPerson;
                mapper.Apply(input, machine.Controllers[0], machine.Fields);
                var pad0 = machine.Controllers[0];
                if (pad0.Buttons != lastButtons && input.Primary != null)
                {
                    Log.Info($"input: N64 buttons {pad0.Buttons:X4} stick ({pad0.StickX},{pad0.StickY}) from {input.Primary.Name}" +
                             (mapper.AimActive ? $", aiming with gyro ({input.Primary.State.Gyro.X:F2},{input.Primary.State.Gyro.Y:F2})" : ""));
                    lastButtons = pad0.Buttons;
                }
                if (mapper.AimActive != lastAim) { Log.Info($"input: first-person aiming {(mapper.AimActive ? "on, gyro active" : "off")}"); lastAim = mapper.AimActive; }
                cpuTime.Start();
                machine.RunField();
                cpuTime.Stop();
                ran++;
            }
            // Fell far behind, or the machine jumped ahead (a loaded save state): restart the wall-clock schedule.
            if (machine.Fields < due - 8 || machine.Fields > due + 8) { fieldsAtStart = machine.Fields; emuStart = now; }

            // Fractional position between fields drives interpolation at output rates above 60 Hz.
            double fieldPhase = opt.Benchmark ? 1 : Math.Clamp((now - emuStart) * 60.0 - (machine.Fields - fieldsAtStart) + 1, 0, 1);

            // Benchmark/test runs render every output frame of a field deterministically (e.g. 2 per field at 120 FPS).
            int subFrames = opt.Benchmark ? Math.Max(1, (int)Math.Round(outputHz / 60)) : 1;
            for (int sub = 0; sub < subFrames; sub++)
            {
            if (opt.Benchmark) fieldPhase = (sub + 1.0) / subFrames;
            var vf = vk.BeginFrame();
            if (vf != null)
            {
                // Widescreen follows the window shape (resizes, fullscreen); a narrow window stays 4:3.
                lastExtentHeight = vf.Extent.Height;
                renderer.WideAspect = settings.Widescreen ? (float)vf.Extent.Width / Math.Max(1, vf.Extent.Height) : 0;
                gfx.WideClipX = renderer.PadFor(320) > 0 ? Math.Min(renderer.WideAspect, 32f / 9f) * 0.75f : 1;
                gfx.CullMargin = interpolate ? 1.5f : 1f;
                // HUD at the edges only in gameplay (incl. the pause screen); menus span the whole screen.
                renderer.HudAtEdges = settings.HudAtEdges && hooks.InGameplay && hooks.GameMode == 0;
                hooks.WideFactor = renderer.PadFor(320) > 0 && !noWideCull ? Math.Min(renderer.WideAspect, 32f / 9f) * 0.75f : 1f;
                foreach (var pf in pendingFrames) renderer.RenderOffscreen(pf, vf.Extent.Height);
                pendingFrames.Clear();
                var frame = interp.Current;
                if (frame != null)
                {
                    var mats = interpolate ? interp.Matrices(machine.Fields, fieldPhase) : interp.CurrentMatrices;
                    // The pause capture is drawn once (already done when it arrived); everything else every output frame.
                    if (frame.TaskNumber != lastDrawnTask || !renderer.IsPauseCapture(frame))
                        renderer.Render(vf, frame, mats, interpolate ? interp.States() : default);
                    lastDrawnTask = frame.TaskNumber;
                    renderer.Present(vf, machine.ViOrigin, (int)machine.ViWidth, latest: frame);
                    framesRendered++;
                }
                if (menu.Draw((int)vf.Extent.Width, (int)vf.Extent.Height, ui.PromptFamily))
                    compositor.Composite(vf, menu.Layer, UiScaleMode.Stretch);
                bool fullCapture = captures.Count > 0 && machine.Fields >= captures.Peek();
                if (sheet != null && !fullCapture && ran > 0 && (machine.Fields * subFrames + sub) % sheetEvery == 0)
                {
                    long fieldNow = machine.Fields;
                    string? note = (hooks.PlayerHasControl ? "ctrl" : hooks.InGameplay ? $"cs{hooks.CutsceneState}" : "") +
                                   (subFrames > 1 ? $" +{fieldPhase:0.##}" : "");
                    vk.RequestCapture(bmp => sheet.Add(bmp, fieldNow, note));
                }
                if (fullCapture)
                {
                    long f = captures.Dequeue();
                    string capName = Path.Combine(captureDir, $"{game.Id}{(hackId != null ? "-" + hackId : "")}-field{f}");
                    vk.RequestCapture(capName + ".png");
                    if (interp.Current != null) File.WriteAllText(capName + ".txt", $"VI origin {machine.ViOrigin:X6} width {machine.ViWidth} fmt {machine.ViFormat}\n" +
                        $"{interp.DescribeMatches()}\n" + $"bg sources [{string.Join(",", gfx.BgSources.Select(a => a.ToString("X6")))}] framebuffers [{string.Join(",", gfx.KnownFramebuffers.Select(kv => $"{kv.Key.Address:X6}:{kv.Key.Width}x{kv.Value.Height}"))}]\n" + interp.Current.Dump());
                    dumpTargetAt = capName;
                }
                vk.EndFrame(vf);
                // ZELDA64_DUMP_TARGET=<hex address>: save that framebuffer's GPU image beside each capture (debugging).
                if (dumpTargetAt != null)
                foreach (uint dumpTarget in dumpTargets)
                if (renderer.ReadTarget(dumpTarget) is var (tw, th, tpx))
                {
                    using var bmp = new SkiaSharp.SKBitmap(tw, th, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Opaque);
                    System.Runtime.InteropServices.Marshal.Copy((int[])(object)tpx, 0, bmp.GetPixels(), tpx.Length);
                    using var png = bmp.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
                    File.WriteAllBytes($"{dumpTargetAt}-target{dumpTarget:X6}.png", png.ToArray());
                }
                dumpTargetAt = null;
                // Once per game frame, after it was drawn exactly (not an in-between frame): framebuffers back to RDRAM.
                if (writeBack && interp.Current is { } done && done.TaskNumber != lastWriteBack && (!interpolate || !interp.LastWasInBetween))
                {
                    renderer.WriteBack(done, machine.Rdram);
                    lastWriteBack = done.TaskNumber;
                }
            }
            }

            if (opt.Warp is { } warpTo && hooks.PlayerHasControl && ran > 0)
            {
                string? before = hooks.Warp(warpTo);
                Log.Info(before == null ? "Warp not supported for this game" : $"Warp to entrance 0x{warpTo:X4} at field {machine.Fields} (was: {before})");
                opt.Warp = null;
                warpPlayInits = hooks.PlayInits;
            }
            if (opt.StateOnControl != null && hooks.PlayerHasControl && ran > 0 && opt.Warp == null && hooks.PlayInits > warpPlayInits)
            {
                using (var fs = File.Create(opt.StateOnControl)) machine.SaveState(fs);
                WritePlay(opt.StateOnControl, hooks.Play);
                Log.Info($"Player has control at field {machine.Fields}: saved state {opt.StateOnControl}");
                opt.StateOnControl = null;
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
            {
                double tNow = clock.Elapsed.TotalSeconds;
                double fpsOut = (framesRendered - fpsFrames) / Math.Max(0.001, tNow - fpsTime);
                fpsFrames = framesRendered; fpsTime = tNow;
                if (audioOut != null) { Log.Info($"audio: {audioSamples / 2} frames at {audioRate} Hz, peak {audioPeak}, queued {audioOut.QueuedMs:F0} ms, underruns {audioOut.Underruns}, alist tasks {audioHle.TasksRun}"); audioPeak = 0; }
                Log.Info($"field {machine.Fields}: {fpsOut:F1} fps out, cpu {cpuTime.Elapsed.TotalMilliseconds / Math.Max(1, machine.Fields):F2} ms/field, " +
                         $"gfx tasks {gfx.TaskNumber}, skipped S2DEX obj [{string.Join(",", gfx.SkippedObjCommands.Skip(1))}], ucode {string.Join(" | ", gfx.MicrocodeNames.Values.Distinct())}; " +
                         $"interpolation {(interpolate ? "on" : "off")}: {interp.PairsMatched}/{interp.PairsSeen} matrices matched, {interp.Cuts}/{interp.FramesPushed} frames cut, game frame every {interp.Interval} fields");
            }
            if (clock.Elapsed.TotalSeconds - lastHeartbeat >= 10)
            {
                lastHeartbeat = clock.Elapsed.TotalSeconds;
                Log.Info($"heartbeat: field {machine.Fields}, actor culling tests {hooks.CullingTests}, {framesRendered} frames rendered, menu {(menu.Open ? "open" : "closed")}, gameMode {hooks.GameMode}, cutscene {hooks.CutsceneState}, pc {machine.Cpu.Pc:X8}");
            }
            if (opt.ExitAfterFields > 0 && machine.Fields >= opt.ExitAfterFields && captures.Count == 0) break;
            // With V-Sync on at the display's own rate, presenting already paces each frame; waiting as well drops frames.
            bool vsyncPaces = settings.VSync && Math.Abs(outputHz - window.RefreshRate) < 1.5;
            if (!opt.Benchmark && !vsyncPaces) pacer.Wait();
        }
        if (machine.Cart.SaveDirty) WriteSave(savePath, machine.Cart.Save);
        Log.Info($"Gameplay reached: {(hooks.InGameplay ? $"yes, at field {hooks.GameplayStartedField}" : "no")}; gameMode now {hooks.GameMode}");
        Log.Info($"actor culling tests: {hooks.CullingTests}, widescreen factor {hooks.WideFactor:F2}");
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
