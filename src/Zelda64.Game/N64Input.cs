using System.Numerics;
using N64;
using Zelda64.Platform;

namespace Zelda64.Game;

/// <summary>
/// Maps the modern controller (and keyboard) onto an N64 controller. Default layout (positional):
/// South = A, West = B, right stick = C buttons, East = C-down, North = C-left, right shoulder = C-right,
/// left trigger = Z, right trigger = R, left shoulder = L, Start = Start, D-pad = D-pad,
/// Steam Controller back paddles: L4 = C-up, R4 = C-down, L5 = L, R5 = R.
/// Gyro adds to the analog stick while aiming (see <see cref="AimActive"/>).
/// </summary>
public sealed class N64Input
{
    public float StickRange = 80; // N64 sticks reach about +-80 in practice
    public float DeadZone = 0.15f;

    /// <summary>Set by game-specific code while the player is in first-person aiming; enables gyro aim.</summary>
    public bool AimActive;
    public bool GyroEnabled = true;
    public float GyroSensitivity = 1.0f;
    public bool InvertGyroY;

    /// <summary>Scripted presses for testing: N64 button bits and stick, active until a field number.</summary>
    public readonly List<(long From, long Until, ushort Buttons, sbyte X, sbyte Y)> Script = [];

    public void Apply(Input input, Controller pad, long field)
    {
        ushort b = 0;
        float sx = 0, sy = 0;
        var gp = input.Primary;
        if (gp != null)
        {
            var s = gp.State;
            if (s.IsDown(GamepadButton.South)) b |= Controller.A;
            if (s.IsDown(GamepadButton.West)) b |= Controller.B;
            if (s.IsDown(GamepadButton.East)) b |= Controller.CDown;
            if (s.IsDown(GamepadButton.North)) b |= Controller.CLeft;
            if (s.IsDown(GamepadButton.RightShoulder)) b |= Controller.CRight;
            if (s.IsDown(GamepadButton.LeftShoulder)) b |= Controller.L;
            if (s.IsDown(GamepadButton.Start)) b |= Controller.Start;
            if (s.IsDown(GamepadButton.DpadUp)) b |= Controller.DUp;
            if (s.IsDown(GamepadButton.DpadDown)) b |= Controller.DDown;
            if (s.IsDown(GamepadButton.DpadLeft)) b |= Controller.DLeft;
            if (s.IsDown(GamepadButton.DpadRight)) b |= Controller.DRight;
            if (s.IsDown(GamepadButton.LeftPaddle1)) b |= Controller.CUp;
            if (s.IsDown(GamepadButton.RightPaddle1)) b |= Controller.CDown;
            if (s.IsDown(GamepadButton.LeftPaddle2)) b |= Controller.L;
            if (s.IsDown(GamepadButton.RightPaddle2)) b |= Controller.R;
            if (s.LeftTrigger > 0.4f) b |= Controller.Z;
            if (s.RightTrigger > 0.4f) b |= Controller.R;
            float rx = s.Axis(GamepadAxis.RightX), ry = s.Axis(GamepadAxis.RightY);
            if (rx > 0.5f) b |= Controller.CRight;
            if (rx < -0.5f) b |= Controller.CLeft;
            if (ry > 0.5f) b |= Controller.CDown;
            if (ry < -0.5f) b |= Controller.CUp;
            var stick = new Vector2(s.Axis(GamepadAxis.LeftX), -s.Axis(GamepadAxis.LeftY));
            float len = stick.Length();
            if (len > DeadZone)
            {
                stick *= Math.Min(1, (len - DeadZone) / (1 - DeadZone)) / len;
                sx = stick.X; sy = stick.Y;
            }
            if (GyroEnabled && AimActive && s.HasGyro)
            {
                // Gyro (rad/s) becomes extra stick deflection: turning the controller turns the aim.
                sx += -s.Gyro.Y * 0.35f * GyroSensitivity;
                sy += (InvertGyroY ? -1 : 1) * s.Gyro.X * 0.35f * GyroSensitivity;
            }
        }
        var k = input.Keyboard;
        if (k.IsDown(Scancode.X)) b |= Controller.A;
        if (k.IsDown(Scancode.C)) b |= Controller.B;
        if (k.IsDown(Scancode.Z)) b |= Controller.Z;
        if (k.IsDown(Scancode.Return)) b |= Controller.Start;
        if (k.IsDown(Scancode.Q)) b |= Controller.L;
        if (k.IsDown(Scancode.E)) b |= Controller.R;
        if (k.IsDown(Scancode.I)) b |= Controller.CUp;
        if (k.IsDown(Scancode.K)) b |= Controller.CDown;
        if (k.IsDown(Scancode.J)) b |= Controller.CLeft;
        if (k.IsDown(Scancode.L)) b |= Controller.CRight;
        if (k.IsDown(Scancode.Left) || k.IsDown(Scancode.A)) sx = -1;
        if (k.IsDown(Scancode.Right) || k.IsDown(Scancode.D)) sx = 1;
        if (k.IsDown(Scancode.Up) || k.IsDown(Scancode.W)) sy = 1;
        if (k.IsDown(Scancode.Down) || k.IsDown(Scancode.S)) sy = -1;

        sbyte ix = (sbyte)Math.Clamp(MathF.Round(sx * StickRange), -127, 127);
        sbyte iy = (sbyte)Math.Clamp(MathF.Round(sy * StickRange), -127, 127);
        foreach (var (from, until, buttons, x, y) in Script)
            if (field >= from && field < until) { b |= buttons; if (x != 0) ix = x; if (y != 0) iy = y; }
        pad.Buttons = b;
        pad.StickX = ix;
        pad.StickY = iy;
    }

    /// <summary>Parses "--press field:Buttons[:fields][:x,y]" (Buttons like A, Start, A+B, Z+R; x,y stick).</summary>
    public void AddScript(string spec)
    {
        var parts = spec.Split(':');
        long from = long.Parse(parts[0]);
        ushort buttons = 0;
        foreach (var name in parts[1].Split('+', StringSplitOptions.RemoveEmptyEntries))
            buttons |= name.ToLowerInvariant() switch
            {
                "a" => Controller.A, "b" => Controller.B, "z" => Controller.Z, "start" => Controller.Start,
                "l" => Controller.L, "r" => Controller.R, "cu" => Controller.CUp, "cd" => Controller.CDown,
                "cl" => Controller.CLeft, "cr" => Controller.CRight, "du" => Controller.DUp, "dd" => Controller.DDown,
                "dl" => Controller.DLeft, "dr" => Controller.DRight, "none" => (ushort)0,
                _ => throw new ArgumentException($"unknown button {name}"),
            };
        long len = parts.Length > 2 ? long.Parse(parts[2]) : 6;
        sbyte x = 0, y = 0;
        if (parts.Length > 3) { var xy = parts[3].Split(','); x = sbyte.Parse(xy[0]); y = sbyte.Parse(xy[1]); }
        Script.Add((from, from + len, buttons, x, y));
    }
}
