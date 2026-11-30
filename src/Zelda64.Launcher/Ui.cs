using SkiaSharp;
using Zelda64.Platform;

namespace Zelda64.Launcher;

/// <summary>Colours, fonts and drawing helpers shared by the launcher pages (1280 x 720 virtual canvas).</summary>
public static class Theme
{
    public const float W = 1280, H = 720;
    public static readonly SKColor Background = new(0x10, 0x14, 0x1C);
    public static readonly SKColor Panel = new(0x1B, 0x22, 0x2E);
    public static readonly SKColor PanelHi = new(0x26, 0x31, 0x44);
    public static readonly SKColor Accent = new(0xE8, 0xC2, 0x5A);
    public static readonly SKColor Fg = new(0xEE, 0xF1, 0xF5);
    public static readonly SKColor Dim = new(0x93, 0x9C, 0xAB);
    public static readonly SKColor Good = new(0x6C, 0xD4, 0x8B);
    public static readonly SKColor Warn = new(0xF0, 0xB4, 0x4C);
    public static readonly SKColor Bad = new(0xEE, 0x6B, 0x6B);

    public static readonly SKTypeface Face = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal) ?? SKTypeface.Default;
    public static readonly SKTypeface Bold = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;

    public static SKFont Font(float size, bool bold = false) => new(bold ? Bold : Face, size) { Subpixel = true, Edging = SKFontEdging.Antialias };

    public static void Text(SKCanvas c, string s, float x, float y, float size, SKColor color, bool bold = false, SKTextAlign align = SKTextAlign.Left)
    {
        using var f = Font(size, bold);
        using var p = new SKPaint { Color = color, IsAntialias = true };
        c.DrawText(s, x, y, align, f, p);
    }

    /// <summary>Draws text wrapped to a width; returns the y after the last line.</summary>
    public static float Wrapped(SKCanvas c, string s, float x, float y, float width, float size, SKColor color, int maxLines = 12)
    {
        using var f = Font(size);
        using var p = new SKPaint { Color = color, IsAntialias = true };
        var words = s.Split(' ');
        string line = "";
        int lines = 0;
        foreach (var w in words)
        {
            string tryLine = line.Length == 0 ? w : line + " " + w;
            if (f.MeasureText(tryLine) > width && line.Length > 0)
            {
                c.DrawText(line, x, y, f, p);
                y += size * 1.35f;
                line = w;
                if (++lines >= maxLines) return y;
            }
            else line = tryLine;
        }
        if (line.Length > 0) { c.DrawText(line, x, y, f, p); y += size * 1.35f; }
        return y;
    }

    public static void Rounded(SKCanvas c, SKRect r, SKColor color, float radius = 14, float stroke = 0, SKColor? strokeColor = null)
    {
        using var p = new SKPaint { Color = color, IsAntialias = true };
        c.DrawRoundRect(r, radius, radius, p);
        if (stroke > 0)
        {
            using var s = new SKPaint { Color = strokeColor ?? Accent, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = stroke };
            c.DrawRoundRect(r, radius, radius, s);
        }
    }

    /// <summary>Button prompts at the bottom right: (button, label) pairs with the current controller's glyphs.</summary>
    public static void Prompts(SKCanvas c, ControllerFamily family, params (GlyphButton Button, string Label)[] items)
    {
        float x = W - 40;
        using var f = Font(22);
        using var p = new SKPaint { Color = Fg, IsAntialias = true };
        for (int i = items.Length - 1; i >= 0; i--)
        {
            var (b, label) = items[i];
            float tw = f.MeasureText(label);
            x -= tw;
            c.DrawText(label, x, H - 30, f, p);
            x -= 44;
            var img = Glyphs.Get(b, family);
            c.DrawImage(img, new SKRect(x, H - 62, x + 38, H - 24), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            x -= 26;
        }
    }
}

/// <summary>One row of a menu page.</summary>
public sealed class MenuItem
{
    public required string Label { get; set; }
    public Func<string>? Value;          // shown on the right (settings)
    public Func<string?>? Detail;        // second line
    public Func<SKColor>? Color;         // label colour
    public Action? Confirm;
    public Action<int>? Adjust;          // left / right
    public Func<bool> Enabled = () => true;
}

/// <summary>A launcher screen.</summary>
public abstract class Page
{
    public LauncherApp App { get; internal set; } = null!;
    public virtual void OnShow() { }
    public abstract void Update(UiInput ui);
    public abstract void Draw(SKCanvas c);
    public virtual (GlyphButton, string)[] Prompts => [(GlyphButton.South, "Select"), (GlyphButton.East, "Back")];
}

/// <summary>A vertical list of items with a title and an optional header text block.</summary>
public class MenuPage : Page
{
    public string Title = "";
    public Func<string?>? Header;
    public List<MenuItem> Items = [];
    public int Selected;
    protected int Scroll;
    public Action? OnBack;
    public Action? OnAlt1;
    public string? Alt1Label;
    public Action? OnAlt2;
    public string? Alt2Label;
    protected virtual float ListTop => Header == null ? 140 : 250;
    protected const float RowH = 66;

    public override void Update(UiInput ui)
    {
        if (Items.Count == 0) { if (ui.Pressed(UiAction.Back)) Back(); return; }
        Selected = Math.Clamp(Selected, 0, Items.Count - 1);
        if (ui.Pressed(UiAction.Up)) Selected = (Selected + Items.Count - 1) % Items.Count;
        if (ui.Pressed(UiAction.Down)) Selected = (Selected + 1) % Items.Count;
        var item = Items[Selected];
        if (ui.Pressed(UiAction.Left)) item.Adjust?.Invoke(-1);
        if (ui.Pressed(UiAction.Right)) item.Adjust?.Invoke(1);
        if (ui.Pressed(UiAction.Confirm) && item.Enabled())
        {
            if (item.Confirm != null) item.Confirm();
            else item.Adjust?.Invoke(1);
        }
        if (ui.Pressed(UiAction.Back)) Back();
        if (ui.Pressed(UiAction.Alt1)) OnAlt1?.Invoke();
        if (ui.Pressed(UiAction.Alt2)) OnAlt2?.Invoke();
    }

    protected void Back()
    {
        if (OnBack != null) OnBack();
        else App.Pop();
    }

    public override (GlyphButton, string)[] Prompts
    {
        get
        {
            var list = new List<(GlyphButton, string)>();
            if (Items.Count > 0 && Items[Math.Clamp(Selected, 0, Items.Count - 1)].Adjust != null) list.Add((GlyphButton.Dpad, "Change"));
            if (Alt2Label != null) list.Add((GlyphButton.North, Alt2Label));
            if (Alt1Label != null) list.Add((GlyphButton.West, Alt1Label));
            list.Add((GlyphButton.South, "Select"));
            list.Add((GlyphButton.East, "Back"));
            return [.. list];
        }
    }

    public override void Draw(SKCanvas c)
    {
        Theme.Text(c, Title, 60, 90, 44, Theme.Fg, bold: true);
        if (Header?.Invoke() is { } h)
        {
            Theme.Rounded(c, new SKRect(60, 120, Theme.W - 60, 230), Theme.Panel);
            Theme.Wrapped(c, h, 84, 158, Theme.W - 170, 22, Theme.Dim, maxLines: 3);
        }
        int visible = (int)((Theme.H - 110 - ListTop) / RowH);
        if (Selected < Scroll) Scroll = Selected;
        if (Selected >= Scroll + visible) Scroll = Selected - visible + 1;
        for (int i = Scroll; i < Math.Min(Items.Count, Scroll + visible); i++)
        {
            var it = Items[i];
            float y = ListTop + (i - Scroll) * RowH;
            var r = new SKRect(60, y, Theme.W - 60, y + RowH - 8);
            bool sel = i == Selected;
            Theme.Rounded(c, r, sel ? Theme.PanelHi : Theme.Panel, 12, sel ? 3 : 0);
            var color = !it.Enabled() ? Theme.Dim : it.Color?.Invoke() ?? Theme.Fg;
            string? detail = it.Detail?.Invoke();
            Theme.Text(c, it.Label, 88, detail == null ? y + 38 : y + 28, 26, color, bold: sel);
            if (detail != null) Theme.Text(c, detail, 88, y + 52, 18, Theme.Dim);
            if (it.Value != null)
            {
                string v = it.Value();
                Theme.Text(c, it.Adjust != null ? $"< {v} >" : v, Theme.W - 88, y + 38, 26, sel ? Theme.Accent : Theme.Fg, align: SKTextAlign.Right);
            }
        }
        if (Items.Count == 0) Theme.Text(c, "Nothing here yet.", 88, ListTop + 40, 24, Theme.Dim);
    }
}

/// <summary>A message with an OK button (errors, results).</summary>
public sealed class MessagePage : Page
{
    private readonly string _title, _text;
    private readonly SKColor _color;
    private readonly Action? _onClose;

    public MessagePage(string title, string text, SKColor? color = null, Action? onClose = null)
    {
        _title = title; _text = text; _color = color ?? Theme.Fg; _onClose = onClose;
    }

    public override void Update(UiInput ui)
    {
        if (ui.Pressed(UiAction.Confirm) || ui.Pressed(UiAction.Back)) { App.Pop(); _onClose?.Invoke(); }
    }

    public override (GlyphButton, string)[] Prompts => [(GlyphButton.South, "OK")];

    public override void Draw(SKCanvas c)
    {
        Theme.Rounded(c, new SKRect(140, 130, Theme.W - 140, Theme.H - 110), Theme.Panel, 18, 2, _color);
        Theme.Text(c, _title, 180, 200, 36, _color, bold: true);
        Theme.Wrapped(c, _text, 180, 260, Theme.W - 380, 24, Theme.Fg, maxLines: 11);
    }
}

/// <summary>Yes / No question.</summary>
public sealed class ConfirmPage : MenuPage
{
    public ConfirmPage(string title, string question, Action onYes)
    {
        Title = title;
        Header = () => question;
        Items =
        [
            new MenuItem { Label = "No", Confirm = () => App.Pop() },
            new MenuItem { Label = "Yes", Color = () => Theme.Bad, Confirm = () => { App.Pop(); onYes(); } },
        ];
    }
}
