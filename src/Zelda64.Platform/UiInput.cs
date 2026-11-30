namespace Zelda64.Platform;

public enum UiAction { Up, Down, Left, Right, Confirm, Back, TabPrev, TabNext, Menu, Alt1, Alt2 }

/// <summary>
/// Menu navigation from any pad and the keyboard, with key repeat on the directions and tab switching.
/// Pad: D-pad / left stick (dead zone) = directions, South (A; Steam Controller A, PlayStation Cross) = Confirm,
/// East (B / Circle) = Back, shoulders = TabPrev / TabNext, Start = Menu.
/// Keyboard: arrows, Enter / Space = Confirm, Escape / Backspace = Back, Tab / Shift+Tab (and Q / E) = TabNext /
/// TabPrev, F1 = Menu.
/// Call <see cref="Update"/> once per frame after <see cref="Input.Update"/>.
/// </summary>
public sealed class UiInput
{
    private const int Count = 11;
    private readonly Input _input;
    private readonly bool[] _held = new bool[Count], _wasHeld = new bool[Count], _fired = new bool[Count];
    private readonly double[] _nextRepeat = new double[Count];

    public double InitialDelay { get; set; } = 0.35;
    public double RepeatInterval { get; set; } = 0.08;
    /// <summary>Stick deflection that counts as a direction.</summary>
    public float StickDeadZone { get; set; } = 0.5f;

    public UiInput(Input input) => _input = input;

    /// <summary>The family whose button prompts should be shown (keyboard when it was used last).</summary>
    public ControllerFamily PromptFamily =>
        _input.KeyboardIsLastUsed || _input.Primary is null ? ControllerFamily.Keyboard : _input.Primary.Family;

    public void Update()
    {
        Array.Copy(_held, _wasHeld, Count);
        Array.Clear(_held);
        var k = _input.Keyboard;
        Set(UiAction.Up, k.IsDown(Scancode.Up));
        Set(UiAction.Down, k.IsDown(Scancode.Down));
        Set(UiAction.Left, k.IsDown(Scancode.Left));
        Set(UiAction.Right, k.IsDown(Scancode.Right));
        Set(UiAction.Confirm, k.IsDown(Scancode.Return) || k.IsDown(Scancode.KpEnter) || k.IsDown(Scancode.Space));
        Set(UiAction.Back, k.IsDown(Scancode.Escape) || k.IsDown(Scancode.Backspace));
        Set(UiAction.TabNext, (k.IsDown(Scancode.Tab) && !k.Shift) || k.IsDown(Scancode.E));
        Set(UiAction.TabPrev, (k.IsDown(Scancode.Tab) && k.Shift) || k.IsDown(Scancode.Q));
        Set(UiAction.Menu, k.IsDown(Scancode.F1));
        Set(UiAction.Alt1, k.IsDown(Scancode.Delete) || k.IsDown(Scancode.X));
        Set(UiAction.Alt2, k.IsDown(Scancode.Insert) || k.IsDown(Scancode.Y));
        foreach (var p in _input.Gamepads)
        {
            var s = p.State;
            var stick = s.LeftStick;
            float dz = StickDeadZone;
            Set(UiAction.Up, s.IsDown(GamepadButton.DpadUp) || stick.Y < -dz);
            Set(UiAction.Down, s.IsDown(GamepadButton.DpadDown) || stick.Y > dz);
            Set(UiAction.Left, s.IsDown(GamepadButton.DpadLeft) || stick.X < -dz);
            Set(UiAction.Right, s.IsDown(GamepadButton.DpadRight) || stick.X > dz);
            Set(UiAction.Confirm, s.IsDown(GamepadButton.South));
            Set(UiAction.Back, s.IsDown(GamepadButton.East));
            Set(UiAction.TabPrev, s.IsDown(GamepadButton.LeftShoulder));
            Set(UiAction.TabNext, s.IsDown(GamepadButton.RightShoulder));
            Set(UiAction.Menu, s.IsDown(GamepadButton.Start));
            Set(UiAction.Alt1, s.IsDown(GamepadButton.West));
            Set(UiAction.Alt2, s.IsDown(GamepadButton.North));
        }
        double now = _input.Now;
        for (int i = 0; i < Count; i++)
        {
            _fired[i] = false;
            if (!_held[i]) continue;
            if (!_wasHeld[i]) { _fired[i] = true; _nextRepeat[i] = now + InitialDelay; }
            else if (Repeats((UiAction)i) && now >= _nextRepeat[i]) { _fired[i] = true; _nextRepeat[i] = now + RepeatInterval; }
        }
    }

    private void Set(UiAction a, bool down) { if (down) _held[(int)a] = true; }

    private static bool Repeats(UiAction a) => a is UiAction.Up or UiAction.Down or UiAction.Left or UiAction.Right or UiAction.TabPrev or UiAction.TabNext;

    /// <summary>The action fired this frame (first press, or a repeat while held).</summary>
    public bool Pressed(UiAction a) => _fired[(int)a];

    /// <summary>Fires an action this frame as if pressed (scripted UI tests).</summary>
    public void Inject(UiAction a) => _fired[(int)a] = true;
    public bool Held(UiAction a) => _held[(int)a];

    /// <summary>All actions fired this frame.</summary>
    public IEnumerable<UiAction> Fired()
    {
        for (int i = 0; i < Count; i++) if (_fired[i]) yield return (UiAction)i;
    }
}
