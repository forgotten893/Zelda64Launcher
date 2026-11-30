using System.Collections.Concurrent;
using SkiaSharp;

namespace Zelda64.Platform;

/// <summary>Which set of button prompts to show.</summary>
public enum ControllerFamily { Keyboard, Xbox, PlayStation, Nintendo, SteamController, Generic }

/// <summary>A button prompt. Face buttons are positional like SDL (South = bottom face button).</summary>
public enum GlyphButton
{
    South, East, West, North,
    DpadUp, DpadDown, DpadLeft, DpadRight, Dpad,
    LeftStick, RightStick, LeftStickPress, RightStickPress,
    LeftShoulder, RightShoulder, LeftTrigger, RightTrigger,
    Start, Back,
    /// <summary>Steam Controller L4 / Xbox Elite P3.</summary>
    LeftPaddle1,
    /// <summary>Steam Controller R4 / Xbox Elite P1.</summary>
    RightPaddle1,
    /// <summary>Steam Controller L5 / Xbox Elite P4.</summary>
    LeftPaddle2,
    /// <summary>Steam Controller R5 / Xbox Elite P2.</summary>
    RightPaddle2,
    LeftTrackpad, RightTrackpad, Touchpad,
}

/// <summary>
/// Button prompt images per controller family: Kenney "Input Prompts" 1.5 (CC0, www.kenney.nl; 64x64 PNGs embedded
/// from Assets/Glyphs/&lt;family&gt;/&lt;GlyphButton&gt;.png). A button without an image in that family is drawn as a
/// clean vector glyph (rounded key with its label). No Valve / Steam logos are used.
/// </summary>
public static class Glyphs
{
    private static readonly ConcurrentDictionary<(GlyphButton, ControllerFamily), SKImage> Cache = new();
    private const string Prefix = "Zelda64.Platform.Assets.Glyphs.";

    /// <summary>The prompt image for <paramref name="button"/> in <paramref name="family"/>'s style (cached; don't dispose).</summary>
    public static SKImage Get(GlyphButton button, ControllerFamily family) =>
        Cache.GetOrAdd((button, family), static k => Load(k.Item1, k.Item2) ?? Draw(k.Item1, k.Item2));

    /// <summary>The family for an SDL gamepad type; Valve's VID 0x28DE means Steam Controller / Steam Deck.</summary>
    public static ControllerFamily FamilyFor(GamepadType type, ushort vendorId) => type switch
    {
        GamepadType.Steam => ControllerFamily.SteamController,
        _ when vendorId == 0x28DE => ControllerFamily.SteamController,
        GamepadType.Xbox360 or GamepadType.XboxOne => ControllerFamily.Xbox,
        GamepadType.PS3 or GamepadType.PS4 or GamepadType.PS5 => ControllerFamily.PlayStation,
        GamepadType.SwitchPro or GamepadType.JoyConLeft or GamepadType.JoyConRight or GamepadType.JoyConPair or GamepadType.GameCube => ControllerFamily.Nintendo,
        _ => ControllerFamily.Generic,
    };

    public static ControllerFamily FamilyFor(Gamepad pad) => FamilyFor(pad.Type, pad.Info.VendorId);

    private static string Folder(ControllerFamily f) => f switch
    {
        ControllerFamily.SteamController => "Steam",
        ControllerFamily.PlayStation => "PlayStation",
        ControllerFamily.Nintendo => "Nintendo",
        ControllerFamily.Keyboard => "Keyboard",
        _ => "Xbox",   // Generic pads use SDL's Xbox-style layout
    };

    private static SKImage? Load(GlyphButton button, ControllerFamily family)
    {
        using var s = typeof(Glyphs).Assembly.GetManifestResourceStream($"{Prefix}{Folder(family)}.{button}.png");
        if (s is null) return null;
        using var data = SKData.Create(s);
        return SKImage.FromEncodedData(data)?.ToRasterImage(true);
    }

    /// <summary>Text shown on a vector glyph.</summary>
    public static string Label(GlyphButton b, ControllerFamily f) => (b, f) switch
    {
        (GlyphButton.South, ControllerFamily.PlayStation) => "×",
        (GlyphButton.East, ControllerFamily.PlayStation) => "○",
        (GlyphButton.West, ControllerFamily.PlayStation) => "□",
        (GlyphButton.North, ControllerFamily.PlayStation) => "△",
        (GlyphButton.South, ControllerFamily.Nintendo) => "B",
        (GlyphButton.East, ControllerFamily.Nintendo) => "A",
        (GlyphButton.West, ControllerFamily.Nintendo) => "Y",
        (GlyphButton.North, ControllerFamily.Nintendo) => "X",
        (GlyphButton.South, ControllerFamily.Keyboard) => "Enter",
        (GlyphButton.East, ControllerFamily.Keyboard) => "Esc",
        (GlyphButton.LeftShoulder, ControllerFamily.Keyboard) => "Q",
        (GlyphButton.RightShoulder, ControllerFamily.Keyboard) => "E",
        (GlyphButton.LeftTrigger, ControllerFamily.Keyboard) => "Shift",
        (GlyphButton.RightTrigger, ControllerFamily.Keyboard) => "Tab",
        (GlyphButton.Start, ControllerFamily.Keyboard) => "F1",
        (GlyphButton.Back, ControllerFamily.Keyboard) => "Bksp",
        (GlyphButton.South, _) => "A",
        (GlyphButton.East, _) => "B",
        (GlyphButton.West, _) => "X",
        (GlyphButton.North, _) => "Y",
        (GlyphButton.DpadUp, _) => "↑",
        (GlyphButton.DpadDown, _) => "↓",
        (GlyphButton.DpadLeft, _) => "←",
        (GlyphButton.DpadRight, _) => "→",
        (GlyphButton.Dpad, _) => "✛",
        (GlyphButton.LeftStick, _) => "LS",
        (GlyphButton.RightStick, _) => "RS",
        (GlyphButton.LeftStickPress, _) => "L3",
        (GlyphButton.RightStickPress, _) => "R3",
        (GlyphButton.LeftShoulder, ControllerFamily.PlayStation) => "L1",
        (GlyphButton.RightShoulder, ControllerFamily.PlayStation) => "R1",
        (GlyphButton.LeftTrigger, ControllerFamily.PlayStation) => "L2",
        (GlyphButton.RightTrigger, ControllerFamily.PlayStation) => "R2",
        (GlyphButton.LeftShoulder, ControllerFamily.Nintendo) => "L",
        (GlyphButton.RightShoulder, ControllerFamily.Nintendo) => "R",
        (GlyphButton.LeftTrigger, ControllerFamily.Nintendo) => "ZL",
        (GlyphButton.RightTrigger, ControllerFamily.Nintendo) => "ZR",
        (GlyphButton.LeftShoulder, _) => "LB",
        (GlyphButton.RightShoulder, _) => "RB",
        (GlyphButton.LeftTrigger, _) => "LT",
        (GlyphButton.RightTrigger, _) => "RT",
        (GlyphButton.Start, ControllerFamily.Nintendo) => "+",
        (GlyphButton.Back, ControllerFamily.Nintendo) => "−",
        (GlyphButton.Start, _) => "≡",
        (GlyphButton.Back, _) => "⧉",
        (GlyphButton.LeftPaddle1, ControllerFamily.SteamController) => "L4",
        (GlyphButton.RightPaddle1, ControllerFamily.SteamController) => "R4",
        (GlyphButton.LeftPaddle2, ControllerFamily.SteamController) => "L5",
        (GlyphButton.RightPaddle2, ControllerFamily.SteamController) => "R5",
        (GlyphButton.LeftPaddle1, _) => "P3",
        (GlyphButton.RightPaddle1, _) => "P1",
        (GlyphButton.LeftPaddle2, _) => "P4",
        (GlyphButton.RightPaddle2, _) => "P2",
        (GlyphButton.LeftTrackpad, _) => "LP",
        (GlyphButton.RightTrackpad, _) => "RP",
        (GlyphButton.Touchpad, _) => "Pad",
        _ => "?",
    };

    /// <summary>Vector fallback: white rounded key (keyboard / shoulders) or circle (face buttons) with a dark label,
    /// 64x64 like the Kenney images.</summary>
    private static SKImage Draw(GlyphButton b, ControllerFamily f)
    {
        const int size = 64;
        var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var c = surface.Canvas;
        c.Clear(SKColors.Transparent);
        using var fill = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var ink = new SKPaint { Color = new SKColor(30, 30, 36), IsAntialias = true };
        string text = Label(b, f);
        bool round = f != ControllerFamily.Keyboard && b is GlyphButton.South or GlyphButton.East or GlyphButton.West or GlyphButton.North
            or GlyphButton.LeftStick or GlyphButton.RightStick or GlyphButton.LeftStickPress or GlyphButton.RightStickPress
            or GlyphButton.LeftTrackpad or GlyphButton.RightTrackpad;
        if (round) c.DrawCircle(size / 2f, size / 2f, 26, fill);
        else c.DrawRoundRect(new SKRect(6, 10, size - 6, size - 10), 9, 9, fill);
        using var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), text.Length > 3 ? 15 : text.Length > 1 ? 20 : 28);
        float w = font.MeasureText(text);
        var m = font.Metrics;
        c.DrawText(text, (size - w) / 2, size / 2f - (m.Ascent + m.Descent) / 2, font, ink);
        return surface.Snapshot();
    }
}
