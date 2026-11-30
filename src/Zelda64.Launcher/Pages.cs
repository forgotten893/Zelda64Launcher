using SkiaSharp;
using Zelda64.Game;
using Zelda64.Platform;

namespace Zelda64.Launcher;

/// <summary>Game select: two game cards, then Settings / Exit below.</summary>
public sealed class MainPage : Page
{
    private int _col;      // 0 = OoT, 1 = MM
    private int _row;      // 0 = cards, 1 = bottom buttons
    private int _bottom;   // 0 = Settings, 1 = Exit

    public override void Update(UiInput ui)
    {
        if (ui.Pressed(UiAction.Left)) { if (_row == 0) _col = 0; else _bottom = 0; }
        if (ui.Pressed(UiAction.Right)) { if (_row == 0) _col = 1; else _bottom = 1; }
        if (ui.Pressed(UiAction.Down)) _row = 1;
        if (ui.Pressed(UiAction.Up)) _row = 0;
        if (ui.Pressed(UiAction.Alt2)) App.Push(new SettingsPage());
        if (ui.Pressed(UiAction.Confirm))
        {
            if (_row == 0) App.Push(new GamePage(GameInfo.All[_col]));
            else if (_bottom == 0) App.Push(new SettingsPage());
            else App.Quit();
        }
        if (ui.Pressed(UiAction.Alt1) && _row == 0) App.Push(new RomhacksPage(GameInfo.All[_col]));
    }

    public override (GlyphButton, string)[] Prompts => _row == 0
        ? [(GlyphButton.North, "Settings"), (GlyphButton.West, "Romhacks"), (GlyphButton.South, "Select")]
        : [(GlyphButton.South, "Select")];

    public override void Draw(SKCanvas c)
    {
        Theme.Text(c, "Zelda64 Launcher", 60, 90, 46, Theme.Fg, bold: true);
        Theme.Text(c, "Choose a game", 62, 128, 24, Theme.Dim);
        for (int i = 0; i < 2; i++)
        {
            var g = GameInfo.All[i];
            var r = new SKRect(60 + i * 600, 170, 60 + i * 600 + 560, 530);
            bool sel = _row == 0 && _col == i;
            Theme.Rounded(c, r, sel ? Theme.PanelHi : Theme.Panel, 20, sel ? 4 : 0);
            // Simple emblem (no game art is bundled): a coloured disc with the initials.
            var accent = i == 0 ? new SKColor(0x4F, 0x9D, 0x5D) : new SKColor(0x8E, 0x5B, 0xC8);
            using (var p = new SKPaint { Color = accent, IsAntialias = true }) c.DrawCircle(r.MidX, 300, 80, p);
            Theme.Text(c, i == 0 ? "OoT" : "MM", r.MidX, 318, 52, SKColors.White, bold: true, align: SKTextAlign.Center);
            Theme.Text(c, g.ShortName, r.MidX, 435, 36, Theme.Fg, bold: true, align: SKTextAlign.Center);
            bool ok = App.CleanRoms.ContainsKey(g.Id);
            string status = ok ? "ROM verified" : App.Settings.Roms.ContainsKey(g.Id) ? "ROM problem" : "ROM needed";
            Theme.Text(c, status, r.MidX, 475, 24, ok ? Theme.Good : Theme.Warn, align: SKTextAlign.Center);
            int hacks = Directory.Exists(AppPaths.Mods(g)) ? Directory.EnumerateFiles(AppPaths.Mods(g), "*.bps").Count() : 0;
            Theme.Text(c, hacks == 0 ? "No romhacks installed" : $"{hacks} romhack{(hacks == 1 ? "" : "s")} installed", r.MidX, 508, 20, Theme.Dim, align: SKTextAlign.Center);
        }
        string[] bottom = ["Settings", "Exit"];
        for (int i = 0; i < 2; i++)
        {
            var r = new SKRect(60 + i * 600, 560, 60 + i * 600 + 560, 620);
            bool sel = _row == 1 && _bottom == i;
            Theme.Rounded(c, r, sel ? Theme.PanelHi : Theme.Panel, 14, sel ? 3 : 0);
            Theme.Text(c, bottom[i], r.MidX, r.MidY + 10, 28, Theme.Fg, bold: sel, align: SKTextAlign.Center);
        }
    }
}

/// <summary>One game: play, romhacks, ROM selection.</summary>
public sealed class GamePage : MenuPage
{
    private readonly GameInfo _g;

    public GamePage(GameInfo g)
    {
        _g = g;
        Title = g.Name;
    }

    public override void OnShow()
    {
        bool ok = App.CleanRoms.ContainsKey(_g.Id);
        Header = () => App.Settings.Roms.TryGetValue(_g.Id, out var r)
            ? $"{App.RomStatus.GetValueOrDefault(_g.Id)}  {r.Path}"
            : $"Select your {_g.ShortName} ROM (USA version, .z64 / .n64 / .v64). It is checked by SHA-1 and never copied.";
        Items =
        [
            new MenuItem { Label = $"Play {_g.ShortName}", Enabled = () => App.CleanRoms.ContainsKey(_g.Id),
                Detail = () => App.CleanRoms.ContainsKey(_g.Id) ? "Original game" : "Needs a verified ROM", Confirm = () => App.Launch(_g, null) },
            new MenuItem { Label = "Romhacks", Detail = () => "Install .bps patches, enable, disable or remove them",
                Confirm = () => App.Push(new RomhacksPage(_g)) },
            new MenuItem { Label = ok ? "Change ROM" : "Select ROM", Detail = () => "Browse for the ROM file",
                Confirm = () => App.Push(new FileBrowserPage($"your {_g.ShortName} ROM", [".z64", ".n64", ".v64"], PickRom,
                    App.Settings.Roms.TryGetValue(_g.Id, out var cur) ? Path.GetDirectoryName(cur.Path) : null)) },
        ];
        // Enabled romhacks are playable straight from here, like DLC.
        foreach (var h in HackManager.List(_g, App.Settings, App.CleanRoms.GetValueOrDefault(_g.Id))
                     .Where(h => h.Enabled && h.Support != HackSupport.Unsupported))
        {
            var hack = h;
            Items.Insert(1, new MenuItem { Label = $"Play {hack.Name}", Detail = () => $"Romhack · {hack.Summary}", Color = () => Theme.Accent, Confirm = () => App.Launch(_g, hack) });
        }
    }

    private void PickRom(string path)
    {
        if (App.TrySetRom(_g, path, out var msg)) { OnShow(); App.Message("ROM verified", msg, Theme.Good); }
        else App.Message("Not the right ROM", msg, Theme.Bad);
    }
}

/// <summary>Romhacks for one game: list (with status), add, and per-hack actions.</summary>
public sealed class RomhacksPage : MenuPage
{
    private readonly GameInfo _g;
    private DateTime _lastScan;
    private int _lastCount = -1;

    public RomhacksPage(GameInfo g)
    {
        _g = g;
        Title = $"{g.ShortName} romhacks";
        Alt2Label = "Add .bps";
        OnAlt2 = Add;
    }

    public override void OnShow() => Rescan();

    private void Rescan()
    {
        _lastScan = DateTime.UtcNow;
        var clean = App.CleanRoms.GetValueOrDefault(_g.Id);
        var hacks = HackManager.List(_g, App.Settings, clean);
        _lastCount = hacks.Count;
        Header = () => clean == null
            ? $"Verify your {_g.ShortName} ROM first: every hack is checked against it."
            : $"Hacks live in {AppPaths.Mods(_g)}. A hack can only be played while its .bps is in that folder; files dropped there show up here.";
        int keep = Selected;
        Items = [new MenuItem { Label = "Add a .bps patch…", Color = () => Theme.Accent, Confirm = Add }];
        foreach (var h in hacks)
        {
            var hack = h;
            Items.Add(new MenuItem
            {
                Label = hack.Name,
                Detail = () => $"{(hack.Enabled ? "Enabled" : "Disabled")} · {hack.Summary}{(hack.Reasons.Count > 0 ? " — " + hack.Reasons[0] : "")}",
                Color = () => hack.Support switch { HackSupport.Unsupported => Theme.Bad, HackSupport.SupportedWithWarnings => Theme.Warn, _ => hack.Enabled ? Theme.Good : Theme.Dim },
                Confirm = () => App.Push(new HackDetailPage(_g, hack)),
            });
        }
        Selected = Math.Clamp(keep, 0, Items.Count - 1);
    }

    public override void Update(UiInput ui)
    {
        base.Update(ui);
        // Drop-in detection: rescan when the folder's file count changes.
        if ((DateTime.UtcNow - _lastScan).TotalSeconds > 2)
        {
            _lastScan = DateTime.UtcNow;
            int count = Directory.EnumerateFiles(AppPaths.Mods(_g), "*.bps").Count();
            if (count != _lastCount) Rescan();
        }
    }

    private void Add()
    {
        if (!App.CleanRoms.TryGetValue(_g.Id, out var clean)) { App.Message("ROM needed", $"Verify your {_g.ShortName} ROM before adding hacks.", Theme.Bad); return; }
        App.Push(new FileBrowserPage("a .bps romhack patch", [".bps"], path =>
        {
            var info = HackManager.Install(_g, App.Settings, path, clean);
            Rescan();
            if (info.Support == HackSupport.Unsupported)
                App.Message("Hack not supported", $"{Path.GetFileName(path)} was not installed.\n{string.Join(" ", info.Reasons)}", Theme.Bad);
            else
                App.Message("Hack installed", $"{info.Name}: {info.Summary}. {string.Join(" ", info.Reasons.Concat(info.Notes))}", info.Support == HackSupport.Supported ? Theme.Good : Theme.Warn);
        }, FileBrowserPage.LastDirectory));
    }
}

/// <summary>One hack: details, play, enable/disable, remove.</summary>
public sealed class HackDetailPage : MenuPage
{
    public HackDetailPage(GameInfo g, HackInfo h)
    {
        Title = h.Name;
        Header = () => $"{h.Summary}. " + string.Join(" ", h.Reasons.Concat(h.Notes)) +
                       (h.Microcodes.Count > 0 ? $" Graphics microcode: {string.Join(", ", h.Microcodes)}." : "");
        Items =
        [
            new MenuItem { Label = "Play", Enabled = () => h.Enabled && h.Support != HackSupport.Unsupported,
                Detail = () => h.Support == HackSupport.Unsupported ? "Not supported (see above)" : h.Enabled ? "Own save data, separate from the original game" : "Enable the hack first",
                Confirm = () => App.Launch(g, h) },
            new MenuItem { Label = "Enabled", Value = () => h.Enabled ? "Yes" : "No",
                Adjust = _ => { h.Enabled = !h.Enabled; App.Settings.HackFor(g.Id, h.Id).Enabled = h.Enabled; App.Settings.Save(); } },
            new MenuItem { Label = "Remove", Color = () => Theme.Bad, Detail = () => "Deletes the .bps from the mods folder (saves are kept)",
                Confirm = () => App.Push(new ConfirmPage("Remove hack", $"Remove {h.Name}? Its .bps file is deleted from the mods folder; its saves stay.", () =>
                {
                    HackManager.Remove(g, App.Settings, h);
                    App.Pop();
                })) },
        ];
    }
}

/// <summary>Video, frame rate and controller settings (shared with the game players).</summary>
public sealed class SettingsPage : MenuPage
{
    private static readonly int[] Scales = [0, 1, 2, 3, 4, 5, 6, 8];
    private static readonly float[] Sens = [0.25f, 0.5f, 0.75f, 1f, 1.5f, 2f, 3f];

    public SettingsPage()
    {
        Title = "Settings";
        Header = () => "Changes are saved right away and apply to both games (the next time a game starts).";
    }

    public override void OnShow()
    {
        var s = App.Settings;
        void Save() { s.Save(); App.ApplyVideoSettings(); }
        Items =
        [
            new MenuItem { Label = "V-Sync", Value = () => s.VSync ? "On" : "Off", Detail = () => "On: the game waits for the display (FIFO). Off: immediate; best with G-Sync/FreeSync and driver V-Sync.",
                Adjust = _ => { s.VSync = !s.VSync; Save(); } },
            new MenuItem { Label = "Frame rate", Value = () => s.FrameRate switch
                { FrameRateMode.Fps60 => "60 FPS", FrameRateMode.Fps120 => "120 FPS", FrameRateMode.MatchDisplay => "Match display", _ => "Original (20 FPS)" },
                Detail = () => "Game logic stays at 20 FPS; frames in between are interpolated.",
                Adjust = d => { s.FrameRate = (FrameRateMode)(((int)s.FrameRate + d + 4) % 4); Save(); } },
            new MenuItem { Label = "Widescreen", Value = () => s.Widescreen ? "On" : "Off",
                Detail = () => "Extends the 3D view to fill a wide window; the HUD stays 4:3. Things at the far edges can pop in.",
                Adjust = _ => { s.Widescreen = !s.Widescreen; Save(); } },
            new MenuItem { Label = "HUD (widescreen)", Value = () => s.HudAtEdges ? "Edges" : "Centre",
                Detail = () => "With widescreen on: hearts, buttons and the map at the screen edges, or kept in the centre 4:3 area.",
                Adjust = _ => { s.HudAtEdges = !s.HudAtEdges; Save(); } },
            new MenuItem { Label = "Frame interpolation", Value = () => s.Interpolation ? "On" : "Off",
                Detail = () => "Blends object and camera movement between game frames.", Adjust = _ => { s.Interpolation = !s.Interpolation; Save(); } },
            new MenuItem { Label = "Resolution", Value = () => s.ResolutionScale == 0 ? "Auto (fit window)" : $"{s.ResolutionScale}x ({320 * s.ResolutionScale}x{240 * s.ResolutionScale})",
                Adjust = d => { int i = Array.IndexOf(Scales, s.ResolutionScale); s.ResolutionScale = Scales[(Math.Max(0, i) + d + Scales.Length) % Scales.Length]; Save(); } },
            new MenuItem { Label = "Fullscreen", Value = () => s.Fullscreen ? "On" : "Off", Adjust = _ => { s.Fullscreen = !s.Fullscreen; Save(); } },
            new MenuItem { Label = "Rumble", Value = () => s.Rumble ? "On" : "Off", Adjust = _ => { s.Rumble = !s.Rumble; Save(); } },
            new MenuItem { Label = "Gyro aiming", Value = () => s.GyroAim ? "On" : "Off", Detail = () => "Tilt the controller to aim in first person.",
                Adjust = _ => { s.GyroAim = !s.GyroAim; Save(); } },
            new MenuItem { Label = "Gyro sensitivity", Value = () => $"{s.GyroSensitivity:0.##}x",
                Adjust = d => { int i = Array.IndexOf(Sens, s.GyroSensitivity); s.GyroSensitivity = Sens[Math.Clamp((i < 0 ? 3 : i) + d, 0, Sens.Length - 1)]; Save(); } },
            new MenuItem { Label = "Invert gyro vertical", Value = () => s.InvertGyroY ? "On" : "Off", Adjust = _ => { s.InvertGyroY = !s.InvertGyroY; Save(); } },
        ];
    }
}
