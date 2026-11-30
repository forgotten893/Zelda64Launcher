using SkiaSharp;
using Zelda64.Platform;

namespace Zelda64.Game;

/// <summary>
/// Pause menu drawn over the game (Back / View button, or F1): V-Sync, frame rate, interpolation, save states,
/// reset and quit. Fully usable with the controller. Settings changes are saved to settings.json.
/// </summary>
public sealed class InGameMenu : IDisposable
{
    public enum Command { None, Resume, SaveState, LoadState, Reset, Quit, VideoChanged }

    private sealed record Item(string Label, Func<string?> Value, Func<int, Command> Act);

    private readonly Settings _settings;
    private readonly List<Item> _items;
    private int _sel;
    public bool Open { get; set; }
    public string? Toast;
    private DateTime _toastUntil;
    public UiLayer Layer { get; } = new(1280, 960);

    public InGameMenu(Settings settings)
    {
        _settings = settings;
        _items =
        [
            new("Resume", () => null, _ => Command.Resume),
            new("V-Sync", () => _settings.VSync ? "On" : "Off", _ => { _settings.VSync = !_settings.VSync; return Command.VideoChanged; }),
            new("Frame rate", () => _settings.FrameRate switch
                { FrameRateMode.Fps60 => "60 FPS", FrameRateMode.Fps120 => "120 FPS", FrameRateMode.MatchDisplay => "Match display", _ => "Original (20)" },
                d => { _settings.FrameRate = (FrameRateMode)(((int)_settings.FrameRate + (d == 0 ? 1 : d) + 4) % 4); return Command.VideoChanged; }),
            new("Frame interpolation", () => _settings.Interpolation ? "On" : "Off", _ => { _settings.Interpolation = !_settings.Interpolation; return Command.VideoChanged; }),
            new("Widescreen", () => _settings.Widescreen ? "On" : "Off", _ => { _settings.Widescreen = !_settings.Widescreen; return Command.VideoChanged; }),
            new("HUD (widescreen)", () => _settings.HudAtEdges ? "Edges" : "Centre", _ => { _settings.HudAtEdges = !_settings.HudAtEdges; return Command.VideoChanged; }),
            new("Gyro aiming", () => _settings.GyroAim ? "On" : "Off", _ => { _settings.GyroAim = !_settings.GyroAim; return Command.VideoChanged; }),
            new("Save state", () => null, _ => Command.SaveState),
            new("Load state", () => null, _ => Command.LoadState),
            new("Reset game", () => null, _ => Command.Reset),
            new("Quit to launcher", () => null, _ => Command.Quit),
        ];
    }

    public void ShowToast(string text, double seconds = 2.5)
    {
        Toast = text;
        _toastUntil = DateTime.UtcNow.AddSeconds(seconds);
    }

    public bool ToastVisible => Toast != null && DateTime.UtcNow < _toastUntil;

    public Command Update(UiInput ui)
    {
        if (!Open) return Command.None;
        if (ui.Pressed(UiAction.Up)) _sel = (_sel + _items.Count - 1) % _items.Count;
        if (ui.Pressed(UiAction.Down)) _sel = (_sel + 1) % _items.Count;
        if (ui.Pressed(UiAction.Back) || ui.Pressed(UiAction.Menu)) return Command.Resume;
        var it = _items[_sel];
        Command c = Command.None;
        if (ui.Pressed(UiAction.Confirm)) c = it.Act(0);
        else if (it.Value() != null && ui.Pressed(UiAction.Left)) c = it.Act(-1);
        else if (it.Value() != null && ui.Pressed(UiAction.Right)) c = it.Act(1);
        if (c == Command.VideoChanged) _settings.Save();
        return c;
    }

    /// <summary>Draws the menu (when open) and any toast into the layer. Returns false when nothing is visible.</summary>
    public bool Draw(int width, int height, ControllerFamily family)
    {
        if (!Open && !ToastVisible) return false;
        if (Layer.Width != width || Layer.Height != height) Layer.Resize(width, height);
        var c = Layer.BeginDraw();
        c.Clear(SKColors.Transparent);
        float s = height / 960f;
        c.Scale(s);
        float w = width / s;
        using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default, 34);
        using var small = new SKFont(SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default, 26);
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var gold = new SKPaint { Color = new SKColor(0xE8, 0xC2, 0x5A), IsAntialias = true };
        using var dim = new SKPaint { Color = new SKColor(0xB0, 0xB8, 0xC4), IsAntialias = true };
        if (Open)
        {
            using var shade = new SKPaint { Color = new SKColor(0, 0, 0, 170) };
            c.DrawRect(0, 0, w, 960, shade);
            float x = w / 2 - 330, y = 140;
            using var panel = new SKPaint { Color = new SKColor(0x1B, 0x22, 0x2E, 240), IsAntialias = true };
            c.DrawRoundRect(new SKRect(x, y, x + 660, y + 120 + _items.Count * 64), 18, 18, panel);
            c.DrawText("Paused", x + 40, y + 70, font, white);
            for (int i = 0; i < _items.Count; i++)
            {
                float iy = y + 130 + i * 64;
                if (i == _sel)
                {
                    using var hi = new SKPaint { Color = new SKColor(0x26, 0x31, 0x44), IsAntialias = true };
                    c.DrawRoundRect(new SKRect(x + 20, iy - 44, x + 640, iy + 14), 12, 12, hi);
                }
                c.DrawText(_items[i].Label, x + 44, iy, small, i == _sel ? gold : white);
                if (_items[i].Value() is { } v) c.DrawText($"< {v} >", x + 620, iy, SKTextAlign.Right, small, i == _sel ? gold : dim);
            }
            float py = 920;
            DrawPrompt(c, Glyphs.Get(GlyphButton.South, family), "Select", ref py, w, small, white);
        }
        if (ToastVisible)
        {
            using var bg = new SKPaint { Color = new SKColor(0, 0, 0, 190), IsAntialias = true };
            // Bottom centre: the games' HUD lives along the top edge.
            float tw = small.MeasureText(Toast!);
            float tx = (w - tw) / 2;
            c.DrawRoundRect(new SKRect(tx - 20, 870, tx + tw + 20, 930), 12, 12, bg);
            c.DrawText(Toast!, tx, 910, small, white);
        }
        Layer.EndDraw();
        return true;
    }

    private static void DrawPrompt(SKCanvas c, SKImage glyph, string label, ref float y, float w, SKFont font, SKPaint paint)
    {
        float tw = font.MeasureText(label);
        float x = w - 40 - tw;
        c.DrawText(label, x, y, font, paint);
        c.DrawImage(glyph, new SKRect(x - 52, y - 34, x - 8, y + 10), new SKSamplingOptions(SKFilterMode.Linear));
    }

    public void Dispose() => Layer.Dispose();
}
