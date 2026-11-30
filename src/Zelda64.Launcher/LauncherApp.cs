using System.Diagnostics;
using SkiaSharp;
using Zelda64.Game;
using Zelda64.Platform;

namespace Zelda64.Launcher;

/// <summary>
/// The launcher: game select, ROM verification, romhack management and settings, all drawn with SkiaSharp on the
/// Vulkan swapchain and usable with a controller alone. Games run as separate processes (MajorasMask.exe /
/// OcarinaOfTime.exe next to this program); while one runs the launcher releases the controller and waits.
/// </summary>
public sealed class LauncherApp
{
    public Settings Settings { get; } = Settings.Load();
    private readonly Stack<Page> _pages = new();
    private GameWindow _window = null!;
    private VulkanContext _vk = null!;
    private UiCompositor _compositor = null!;
    private UiLayer _layer = null!;
    private Input? _input;
    private UiInput? _ui;
    private Process? _running;
    private string? _runningName;
    public readonly Dictionary<string, byte[]> CleanRoms = [];
    public readonly Dictionary<string, string> RomStatus = [];
    private string? _capturePath;

    /// <summary>Test hooks: scripted UI actions ("frame:Action") and captures, for verifying the launcher headlessly.</summary>
    public readonly List<(long Frame, UiAction Action)> Script = [];
    public readonly List<(long Frame, string Path)> Captures = [];
    public long ExitAfterFrames;
    private long _frame;

    public void Push(Page p) { p.App = this; _pages.Push(p); p.OnShow(); }
    public void Pop() { if (_pages.Count > 1) { _pages.Pop(); _pages.Peek().OnShow(); } }
    public void Replace(Page p) { _pages.Pop(); Push(p); }
    public void Message(string title, string text, SKColor? color = null) => Push(new MessagePage(title, text, color));

    public int Run()
    {
        Log.FilePath = Path.Combine(AppPaths.Logs, $"launcher-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        Log.Info("Zelda64Launcher starting");
        _window = new GameWindow("Zelda64 Launcher", 1280, 720, Settings.Fullscreen);
        _vk = new VulkanContext(_window, "Zelda64Launcher", Settings.VSync);
        Log.Info($"Launcher video: Vulkan on {_vk.GpuName}, present mode {_vk.PresentMode}");
        _compositor = new UiCompositor(_vk);
        _layer = new UiLayer(1280, 720);
        OpenInput();
        VerifyAllRoms();
        Push(new MainPage());
        using var pacer = new FramePacer(60);

        while (!_window.CloseRequested)
        {
            var events = _window.PumpEvents();
            if (_running != null)
            {
                if (_running.HasExited) OnGameExited();
                else { Thread.Sleep(100); continue; }
            }
            _input!.Update(events);
            foreach (var e in events)
                if (e is KeyEvent { Down: true, Key: Scancode.F11 }) _window.ToggleFullscreen();
            _ui!.Update();
            _frame++;
            foreach (var (f, a) in Script) if (f == _frame) _ui.Inject(a);
            foreach (var a in _ui.Fired())
                Log.Info($"UI {a} ({(_input.KeyboardIsLastUsed ? "keyboard" : _input.Primary?.Name ?? "?")}) on {_pages.Peek().GetType().Name}");
            _pages.Peek().Update(_ui);
            Render();
            foreach (var (f, p) in Captures) if (f == _frame) _capturePath = p;
            if (ExitAfterFrames > 0 && _frame >= ExitAfterFrames) break;
            pacer.Wait();
        }
        _input?.Dispose();
        _compositor.Dispose();
        _layer.Dispose();
        _vk.Dispose();
        _window.Dispose();
        Log.Info("Launcher closed");
        return 0;
    }


    private void OpenInput()
    {
        _input = new Input();
        _ui = new UiInput(_input);
        foreach (var p in _input.Gamepads) Log.Info($"Launcher controller: {p.Info}");
    }

    public void Quit() => _window.CloseRequested = true;

    private void Render()
    {
        var (pw, ph) = _window.PixelSize;
        if (pw <= 0 || ph <= 0) return;
        if (_layer.Width != pw || _layer.Height != ph) _layer.Resize(pw, ph);
        var c = _layer.BeginDraw();
        c.Clear(Theme.Background);
        float s = Math.Min(pw / Theme.W, ph / Theme.H);
        c.Save();
        c.Translate((pw - Theme.W * s) / 2, (ph - Theme.H * s) / 2);
        c.Scale(s);
        var page = _pages.Peek();
        page.Draw(c);
        Theme.Prompts(c, _ui!.PromptFamily, page.Prompts);
        Theme.Text(c, $"V-Sync {(Settings.VSync ? "on" : "off")} · {_vk.PresentMode.ToString().Replace("PresentMode", "").Replace("Khr", "")} · Vulkan", 40, Theme.H - 30, 18, Theme.Dim);
        c.Restore();
        _layer.EndDraw();
        var frame = _vk.BeginFrame();
        if (frame == null) return;
        _compositor.Composite(frame, _layer, UiScaleMode.Stretch, 1f, Theme.Background);
        if (_capturePath != null) { _vk.RequestCapture(_capturePath); _capturePath = null; }
        _vk.EndFrame(frame);
    }

    public void ApplyVideoSettings() => _vk.VSync = Settings.VSync;

    // ------------------------------------------------------------------ ROMs
    public void VerifyAllRoms()
    {
        foreach (var g in GameInfo.All)
        {
            if (!Settings.Roms.TryGetValue(g.Id, out var v)) { RomStatus[g.Id] = "No ROM selected"; CleanRoms.Remove(g.Id); continue; }
            var check = RomLoader.LoadVerified(g, Settings);
            RomStatus[g.Id] = check.Message;
            if (check.Ok) CleanRoms[g.Id] = check.BigEndianRom!; else CleanRoms.Remove(g.Id);
            Log.Info($"ROM check {g.ShortName}: {check.Message}");
        }
        Settings.Save();
    }

    public bool TrySetRom(GameInfo g, string path, out string message)
    {
        var check = RomLoader.Verify(g, path);
        message = check.Message;
        Log.Info($"ROM select {g.ShortName} {path}: {check.Message}");
        if (!check.Ok) return false;
        var fi = new FileInfo(path);
        Settings.Roms[g.Id] = new VerifiedRom { Path = Path.GetFullPath(path), Size = fi.Length, LastWriteUtc = fi.LastWriteTimeUtc, Sha1 = check.Sha1! };
        Settings.Save();
        CleanRoms[g.Id] = check.BigEndianRom!;
        RomStatus[g.Id] = check.Message;
        return true;
    }

    // ------------------------------------------------------------------ launching
    public void Launch(GameInfo g, HackInfo? hack)
    {
        if (!Settings.Roms.TryGetValue(g.Id, out var rom)) { Message("No ROM", $"Select your {g.ShortName} ROM first.", Theme.Bad); return; }
        string exe = Path.Combine(AppContext.BaseDirectory, g.Executable + (OperatingSystem.IsWindows() ? ".exe" : ""));
        if (!File.Exists(exe)) { Message("Game player missing", $"{exe} was not found next to the launcher.", Theme.Bad); return; }
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        psi.ArgumentList.Add("--rom"); psi.ArgumentList.Add(rom.Path);
        if (hack != null)
        {
            if (!File.Exists(hack.BpsPath)) { Message("Romhack missing", $"{Path.GetFileName(hack.BpsPath)} is no longer in the mods folder, so it can't be played.", Theme.Bad); return; }
            psi.ArgumentList.Add("--hack"); psi.ArgumentList.Add(hack.BpsPath);
            psi.ArgumentList.Add("--hack-id"); psi.ArgumentList.Add(hack.Id);
        }
        if (Settings.Fullscreen) psi.ArgumentList.Add("--fullscreen");
        Log.Info($"Launching {exe} {string.Join(' ', psi.ArgumentList)}");
        // Release the controller so the game can open it (SDL's Steam Controller driver turns lizard mode off).
        _input?.Dispose();
        _input = null;
        _running = Process.Start(psi);
        _runningName = hack == null ? g.ShortName : $"{g.ShortName}: {hack.Name}";
        DrawWaiting();
    }

    private void DrawWaiting()
    {
        var c = _layer.BeginDraw();
        c.Clear(Theme.Background);
        float s = Math.Min(_layer.Width / Theme.W, _layer.Height / Theme.H);
        c.Scale(s);
        Theme.Text(c, $"Playing {_runningName}", 60, 330, 40, Theme.Fg, bold: true);
        Theme.Text(c, "Close the game window to return here.", 60, 380, 24, Theme.Dim);
        _layer.EndDraw();
        var frame = _vk.BeginFrame();
        if (frame == null) return;
        _compositor.Composite(frame, _layer, UiScaleMode.Stretch, 1f, Theme.Background);
        _vk.EndFrame(frame);
    }

    private void OnGameExited()
    {
        int code = _running!.ExitCode;
        Log.Info($"Game exited with code {code}");
        _running.Dispose();
        _running = null;
        OpenInput();
        Settings.Reload(this);
        if (code != 0)
        {
            string why = code switch
            {
                3 => "The ROM check failed.",
                4 => "The romhack could not be applied.",
                _ => "The game stopped unexpectedly.",
            };
            Message("Game stopped", $"{why} Details are in the log folder: {AppPaths.Logs}", Theme.Bad);
        }
    }
}


internal static class SettingsReload
{
    /// <summary>The game players may have changed settings.json (in-game menu); pick those changes up.</summary>
    public static void Reload(this Settings s, LauncherApp app)
    {
        var fresh = Settings.Load();
        s.VSync = fresh.VSync; s.FrameRate = fresh.FrameRate; s.Interpolation = fresh.Interpolation; s.Widescreen = fresh.Widescreen; s.HudAtEdges = fresh.HudAtEdges;
        s.ResolutionScale = fresh.ResolutionScale; s.Rumble = fresh.Rumble; s.GyroAim = fresh.GyroAim;
        s.GyroSensitivity = fresh.GyroSensitivity; s.InvertGyroY = fresh.InvertGyroY;
        app.ApplyVideoSettings();
    }
}
