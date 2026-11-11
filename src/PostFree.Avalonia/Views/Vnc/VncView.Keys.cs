using Avalonia.Input;

namespace PostFree.Desktop.Views;

// Keyboard: while focused every key goes to the remote machine (Tab, arrows, F-keys, Ctrl+W included), as its physical key's XT
// scancode when the server takes QEMU extended key events (the guest's layout decides the character, whatever the local layout)
// and as an X11 keysym otherwise. Stays with the app: Ctrl+Tab (the window takes it first) and Alt+F4; Ctrl+Alt+End sends
// Ctrl+Alt+Del (the local machine keeps the real chord).
// NOTE: pressing Alt alone still opens the main menu on Windows and Linux (the window's access-key handler sees the key before
// the control); the guest gets the Alt press, focus moves to the menu. Capturing it needs the window to skip access keys while
// a console has focus.
// NOTE: keysym mode sends the character the local layout produces for a key; dead keys and IME composition are not translated.
public sealed partial class VncView
{
    /// <summary>Keys held down, by physical key: what was sent for each, so the release matches the press and focus loss releases them.</summary>
    readonly Dictionary<int, (uint Keysym, int Scancode)> _pressed = [];

    static int KeyId(KeyEventArgs e) => e.PhysicalKey != PhysicalKey.None ? (int)e.PhysicalKey : 100_000 + (int)e.Key;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _client is not { } client) return;
        var m = e.KeyModifiers;
        if (e.Key == Key.F4 && m.HasFlag(KeyModifiers.Alt)) return;
        if (e.Key == Key.End && m.HasFlag(KeyModifiers.Control) && m.HasFlag(KeyModifiers.Alt))
        {
            client.SendCtrlAltDel();
            e.Handled = true;
            return;
        }
        var id = KeyId(e);
        if (!_pressed.TryGetValue(id, out var key)) _pressed[id] = key = (Keysym(e), Scancode(e.PhysicalKey)); // a repeat sends the same
        client.SendKey(key.Keysym, key.Scancode, down: true);
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_client is not { } client || !_pressed.Remove(KeyId(e), out var key)) return;
        client.SendKey(key.Keysym, key.Scancode, down: false);
        e.Handled = true;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (_client is { } client)
            foreach (var key in _pressed.Values) client.SendKey(key.Keysym, key.Scancode, down: false);
        _pressed.Clear();
    }

    /// <summary>The X11 keysym of a key: the named keys, else the character the layout gives it (Latin-1 as is, others as 0x01000000 + code point).</summary>
    internal static uint Keysym(KeyEventArgs e)
    {
        var named = Named(e.Key);
        if (named != 0) return named;
        if (e.KeySymbol is { Length: > 0 } s && char.ConvertToUtf32(s, 0) is var c and >= ' ' and not 0x7F)
            return c < 0x100 ? (uint)c : 0x01000000u | (uint)c;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        return e.Key switch // Ctrl held: the layout gives a control character, send the letter
        {
            >= Key.A and <= Key.Z => (uint)((shift ? 'A' : 'a') + (e.Key - Key.A)),
            >= Key.D0 and <= Key.D9 => (uint)('0' + (e.Key - Key.D0)),
            _ => 0,
        };
    }

    static uint Named(Key key) => key switch
    {
        Key.Back => 0xFF08,
        Key.Tab => 0xFF09,
        Key.Enter => 0xFF0D,
        Key.Escape => 0xFF1B,
        Key.Space => 0x20,
        Key.Insert => 0xFF63,
        Key.Delete => 0xFFFF,
        Key.Home => 0xFF50,
        Key.End => 0xFF57,
        Key.PageUp => 0xFF55,
        Key.PageDown => 0xFF56,
        Key.Left => 0xFF51,
        Key.Up => 0xFF52,
        Key.Right => 0xFF53,
        Key.Down => 0xFF54,
        >= Key.F1 and <= Key.F24 => 0xFFBEu + (uint)(key - Key.F1),
        Key.LeftShift => 0xFFE1,
        Key.RightShift => 0xFFE2,
        Key.LeftCtrl => 0xFFE3,
        Key.RightCtrl => 0xFFE4,
        Key.CapsLock => 0xFFE5,
        Key.LeftAlt => 0xFFE9,
        Key.RightAlt => 0xFFEA,
        Key.LWin => 0xFFEB,
        Key.RWin => 0xFFEC,
        Key.Apps => 0xFF67,
        Key.NumLock => 0xFF7F,
        Key.Scroll => 0xFF14,
        Key.PrintScreen => 0xFF61,
        Key.Pause => 0xFF13,
        >= Key.NumPad0 and <= Key.NumPad9 => 0xFFB0u + (uint)(key - Key.NumPad0),
        Key.Multiply => 0xFFAA,
        Key.Add => 0xFFAB,
        Key.Subtract => 0xFFAD,
        Key.Decimal => 0xFFAE,
        Key.Divide => 0xFFAF,
        _ => 0,
    };

    /// <summary>The XT (set 1) scancode of a physical key, 0xE0xx for the extended ones; 0 when it has none.</summary>
    internal static int Scancode(PhysicalKey key) => key switch
    {
        PhysicalKey.Escape => 0x01,
        >= PhysicalKey.Digit1 and <= PhysicalKey.Digit9 => 0x02 + (key - PhysicalKey.Digit1),
        PhysicalKey.Digit0 => 0x0B,
        PhysicalKey.Minus => 0x0C,
        PhysicalKey.Equal => 0x0D,
        PhysicalKey.Backspace => 0x0E,
        PhysicalKey.Tab => 0x0F,
        PhysicalKey.Q => 0x10, PhysicalKey.W => 0x11, PhysicalKey.E => 0x12, PhysicalKey.R => 0x13, PhysicalKey.T => 0x14,
        PhysicalKey.Y => 0x15, PhysicalKey.U => 0x16, PhysicalKey.I => 0x17, PhysicalKey.O => 0x18, PhysicalKey.P => 0x19,
        PhysicalKey.BracketLeft => 0x1A,
        PhysicalKey.BracketRight => 0x1B,
        PhysicalKey.Enter => 0x1C,
        PhysicalKey.ControlLeft => 0x1D,
        PhysicalKey.A => 0x1E, PhysicalKey.S => 0x1F, PhysicalKey.D => 0x20, PhysicalKey.F => 0x21, PhysicalKey.G => 0x22,
        PhysicalKey.H => 0x23, PhysicalKey.J => 0x24, PhysicalKey.K => 0x25, PhysicalKey.L => 0x26,
        PhysicalKey.Semicolon => 0x27,
        PhysicalKey.Quote => 0x28,
        PhysicalKey.Backquote => 0x29,
        PhysicalKey.ShiftLeft => 0x2A,
        PhysicalKey.Backslash => 0x2B,
        PhysicalKey.Z => 0x2C, PhysicalKey.X => 0x2D, PhysicalKey.C => 0x2E, PhysicalKey.V => 0x2F, PhysicalKey.B => 0x30,
        PhysicalKey.N => 0x31, PhysicalKey.M => 0x32,
        PhysicalKey.Comma => 0x33,
        PhysicalKey.Period => 0x34,
        PhysicalKey.Slash => 0x35,
        PhysicalKey.ShiftRight => 0x36,
        PhysicalKey.NumPadMultiply => 0x37,
        PhysicalKey.AltLeft => 0x38,
        PhysicalKey.Space => 0x39,
        PhysicalKey.CapsLock => 0x3A,
        >= PhysicalKey.F1 and <= PhysicalKey.F10 => 0x3B + (key - PhysicalKey.F1),
        PhysicalKey.NumLock => 0x45,
        PhysicalKey.ScrollLock => 0x46,
        PhysicalKey.NumPad7 => 0x47, PhysicalKey.NumPad8 => 0x48, PhysicalKey.NumPad9 => 0x49,
        PhysicalKey.NumPadSubtract => 0x4A,
        PhysicalKey.NumPad4 => 0x4B, PhysicalKey.NumPad5 => 0x4C, PhysicalKey.NumPad6 => 0x4D,
        PhysicalKey.NumPadAdd => 0x4E,
        PhysicalKey.NumPad1 => 0x4F, PhysicalKey.NumPad2 => 0x50, PhysicalKey.NumPad3 => 0x51, PhysicalKey.NumPad0 => 0x52,
        PhysicalKey.NumPadDecimal => 0x53,
        PhysicalKey.IntlBackslash => 0x56,
        PhysicalKey.F11 => 0x57,
        PhysicalKey.F12 => 0x58,
        PhysicalKey.NumPadEqual => 0x59,
        PhysicalKey.KanaMode => 0x70,
        PhysicalKey.IntlRo => 0x73,
        PhysicalKey.Convert => 0x79,
        PhysicalKey.NonConvert => 0x7B,
        PhysicalKey.IntlYen => 0x7D,
        PhysicalKey.NumPadEnter => 0xE01C,
        PhysicalKey.ControlRight => 0xE01D,
        PhysicalKey.NumPadDivide => 0xE035,
        PhysicalKey.PrintScreen => 0xE037,
        PhysicalKey.AltRight => 0xE038,
        PhysicalKey.Pause => 0xE046,
        PhysicalKey.Home => 0xE047,
        PhysicalKey.ArrowUp => 0xE048,
        PhysicalKey.PageUp => 0xE049,
        PhysicalKey.ArrowLeft => 0xE04B,
        PhysicalKey.ArrowRight => 0xE04D,
        PhysicalKey.End => 0xE04F,
        PhysicalKey.ArrowDown => 0xE050,
        PhysicalKey.PageDown => 0xE051,
        PhysicalKey.Insert => 0xE052,
        PhysicalKey.Delete => 0xE053,
        PhysicalKey.MetaLeft => 0xE05B,
        PhysicalKey.MetaRight => 0xE05C,
        PhysicalKey.ContextMenu => 0xE05D,
        _ => 0,
    };
}
