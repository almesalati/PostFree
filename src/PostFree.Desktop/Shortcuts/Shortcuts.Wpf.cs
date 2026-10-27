using System.Windows;
using System.Windows.Input;

namespace PostFree.Desktop.Shortcuts;

/// <summary>WPF only: the shortcut strings as <see cref="KeyGesture"/>s and window KeyBindings.</summary>
public static partial class AppShortcuts
{
    /// <summary>Key gestures for a shortcut's display text ("Ctrl+=", "F1, Ctrl+/"); empty for ones handled elsewhere (Ctrl+Tab, Ctrl+1…9).</summary>
    public static IEnumerable<KeyGesture> Gestures(Shortcut shortcut)
    {
        foreach (var part in shortcut.Keys.Split(", "))
        {
            var plus = part.Length > 1 ? part.LastIndexOf('+', part.Length - 2) : -1;
            var (mods, key) = plus < 0 ? ("", part) : (part[..plus], part[(plus + 1)..]);
            Key? parsed = key switch
            {
                "=" => Key.OemPlus,
                "-" => Key.OemMinus,
                "," => Key.OemComma,
                "/" => Key.OemQuestion,
                [var d] when char.IsAsciiDigit(d) => Key.D0 + (d - '0'),
                "Tab" or "1…9" => null,
                _ => Enum.TryParse<Key>(key, out var k) && !char.IsAsciiDigit(key[0]) ? k : null,
            };
            if (parsed is not { } valid) continue;
            var modifiers = ModifierKeys.None;
            foreach (var m in mods.Split('+', StringSplitOptions.RemoveEmptyEntries))
                modifiers |= m switch { "Ctrl" => ModifierKeys.Control, "Shift" => ModifierKeys.Shift, "Alt" => ModifierKeys.Alt, _ => ModifierKeys.None };
            yield return new KeyGesture(valid, modifiers);
        }
    }

    /// <summary>Registers window-level KeyBindings: every (shortcut, command) pair, plus Ctrl+1…9 → <paramref name="goToTab"/>.</summary>
    public static void Bind(UIElement target, IEnumerable<(Shortcut Shortcut, ICommand Command, object? Parameter)> commands, ICommand goToTab)
    {
        foreach (var (shortcut, command, parameter) in commands)
            foreach (var gesture in Gestures(shortcut))
                target.InputBindings.Add(new KeyBinding(command, gesture) { CommandParameter = parameter });
        for (var i = 1; i <= 9; i++)
            target.InputBindings.Add(new KeyBinding(goToTab, Key.D0 + i, ModifierKeys.Control) { CommandParameter = i });
    }
}
