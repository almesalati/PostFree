using System.ComponentModel;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using PostFree.Desktop.Shortcuts;

namespace PostFree.Desktop.Views;

/// <summary>
/// The one place shortcut keys text ("Ctrl+Shift+K", "F1, Ctrl+/") meets Avalonia gestures, and how every binding site follows
/// <see cref="Shortcut.Keys"/> (the user's override or the default): KeyBinding gestures, menu gesture text and tooltips bind to a
/// per-shortcut source refreshed on <see cref="AppShortcuts.KeysChanged"/> (<see cref="KeysExtension"/> in XAML), key handlers ask
/// <see cref="Matches"/>, window bindings are re-added (<see cref="ShellMenu.Bind"/>). "Ctrl" in the table is Cmd on macOS.
/// </summary>
public static class ShortcutKeys
{
    static readonly Dictionary<Shortcut, Source> Sources = [];

    static ShortcutKeys() => AppShortcuts.KeysChanged += () =>
    {
        foreach (var source in Sources.Values) source.Refresh();
    };

    /// <summary>Ctrl, or Cmd on macOS.</summary>
    public static KeyModifiers CommandModifier => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>The effective gestures; the defaults if a hand-edited override doesn't parse.</summary>
    public static IReadOnlyList<KeyGesture> Gestures(Shortcut shortcut) => Parse(shortcut.Keys) ?? Parse(shortcut.DefaultKeys) ?? [];

    public static KeyGesture? Gesture(Shortcut shortcut) => Gestures(shortcut) is [var first, ..] ? first : null;

    /// <summary>A gesture as menus show it: "Enter", "Ctrl+D" (Cmd on macOS), in the cheat sheet's names.</summary>
    public static IValueConverter GestureText { get; } = new FuncValueConverter<KeyGesture?, string>(g =>
        g is null ? "" : ShortcutText.Display(Format(g.Key, g.KeyModifiers) ?? g.ToString()));

    /// <summary>For key handlers: does this key press trigger <paramref name="shortcut"/>?</summary>
    public static bool Matches(Shortcut shortcut, KeyEventArgs e) => Gestures(shortcut).Any(g => g.Matches(e));

    /// <summary>Binds <paramref name="binding"/>'s gesture to the shortcut's effective keys (first chord).</summary>
    public static void Bind(KeyBinding binding, Shortcut shortcut) => binding.Bind(KeyBinding.GestureProperty, GestureBinding(shortcut));

    public static BindingBase GestureBinding(Shortcut shortcut) =>
        new ReflectionBinding(nameof(Source.Gesture)) { Source = SourceOf(shortcut), Mode = BindingMode.OneWay };

    /// <summary>"<paramref name="label"/> (Ctrl+S)", or just the keys for an empty label; Cmd on macOS.</summary>
    public static BindingBase TextBinding(Shortcut shortcut, string label) =>
        new ReflectionBinding(nameof(Source.Text))
        {
            Source = SourceOf(shortcut),
            Mode = BindingMode.OneWay,
            Converter = new FuncValueConverter<string?, string>(keys => label.Length == 0 ? keys ?? "" : $"{label} ({keys})"),
        };

    static Source SourceOf(Shortcut shortcut)
    {
        if (!Sources.TryGetValue(shortcut, out var source)) Sources[shortcut] = source = new Source(shortcut);
        return source;
    }

    // ---- Keys text ↔ gestures ----

    /// <summary>Keys whose text isn't the enum name. Names first wins on the way back (Key.Enter = Key.Return).</summary>
    static readonly (Key Key, string Name)[] Names =
    [
        (Key.OemPlus, "="), (Key.OemMinus, "-"), (Key.OemComma, ","), (Key.OemPeriod, "."), (Key.OemQuestion, "/"), (Key.OemTilde, "`"),
        (Key.OemSemicolon, ";"), (Key.OemQuotes, "'"), (Key.OemOpenBrackets, "["), (Key.OemCloseBrackets, "]"), (Key.OemPipe, "\\"),
        (Key.Escape, "Esc"), (Key.Escape, "Escape"), (Key.Delete, "Del"), (Key.Delete, "Delete"), (Key.Enter, "Enter"), (Key.Enter, "Return"),
        (Key.Back, "Backspace"), (Key.PageUp, "PageUp"), (Key.PageDown, "PageDown"),
    ];

    /// <summary>
    /// Gestures for a keys text, alternatives separated by ", "; null if any part is not a single chord (Ctrl+1…9,
    /// Alt+Up / Alt+Down, A-Z) or names an unknown key or modifier.
    /// </summary>
    public static List<KeyGesture>? Parse(string keys)
    {
        List<KeyGesture> gestures = [];
        foreach (var part in keys.Split(", "))
        {
            var plus = part.Length > 1 ? part.LastIndexOf('+', part.Length - 2) : -1;
            var (mods, name) = plus < 0 ? ("", part) : (part[..plus], part[(plus + 1)..]);
            if (KeyOf(name) is not { } key) return null;
            var modifiers = KeyModifiers.None;
            foreach (var m in mods.Split('+', StringSplitOptions.RemoveEmptyEntries))
            {
                KeyModifiers? flag = m switch { "Ctrl" => CommandModifier, "Shift" => KeyModifiers.Shift, "Alt" => KeyModifiers.Alt, _ => null };
                if (flag is null) return null;
                modifiers |= flag.Value;
            }
            gestures.Add(new KeyGesture(key, modifiers));
        }
        return gestures.Count > 0 ? gestures : null;
    }

    static Key? KeyOf(string name)
    {
        foreach (var (key, text) in Names)
            if (text == name) return key;
        if (name is [var d] && char.IsAsciiDigit(d)) return Key.D0 + (d - '0');
        if (name is [var c] && char.IsAsciiLetter(c)) name = char.ToUpperInvariant(c).ToString();
        // Letters and digits only: Enum.TryParse would also take "12" and "Up,Down".
        return name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(char.IsAsciiLetterOrDigit)
            && Enum.TryParse<Key>(name, out var parsed) && parsed != Key.None ? parsed : null;
    }

    /// <summary>
    /// The keys text for a pressed chord, modifiers in Ctrl, Shift, Alt order (Cmd is written "Ctrl" on macOS); null while only
    /// modifiers are down, or for a modifier the table can't write (Win/Super elsewhere, physical Ctrl on macOS).
    /// </summary>
    public static string? Format(Key key, KeyModifiers modifiers)
    {
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return null;
        if (modifiers.HasFlag(OperatingSystem.IsMacOS() ? KeyModifiers.Control : KeyModifiers.Meta) || NameOf(key) is not { } name) return null;
        List<string> parts = [];
        if (modifiers.HasFlag(CommandModifier)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        parts.Add(name);
        return string.Join('+', parts);
    }

    static string? NameOf(Key key)
    {
        foreach (var (k, text) in Names)
            if (k == key) return text;
        if (key is >= Key.D0 and <= Key.D9) return ((char)('0' + (key - Key.D0))).ToString();
        var name = key.ToString();
        return name.All(char.IsAsciiLetterOrDigit) && !char.IsAsciiDigit(name[0]) ? name : null;
    }

    /// <summary>Binding source for one shortcut; Avalonia's bindings listen weakly, so views that come and go don't leak through it.</summary>
    internal sealed class Source(Shortcut shortcut) : INotifyPropertyChanged
    {
        public KeyGesture? Gesture { get; private set; } = ShortcutKeys.Gesture(shortcut);
        public string Text { get; private set; } = ShortcutText.Display(shortcut.Keys);

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Refresh()
        {
            (Gesture, Text) = (ShortcutKeys.Gesture(shortcut), ShortcutText.Display(shortcut.Keys));
            PropertyChanged?.Invoke(this, new(nameof(Gesture)));
            PropertyChanged?.Invoke(this, new(nameof(Text)));
        }
    }
}

/// <summary>
/// XAML side of <see cref="ShortcutKeys"/>: <c>Gesture="{views:Keys {x:Static sc:AppShortcuts.SaveRequest}}"</c> on a KeyBinding or
/// MenuItem.InputGesture; <c>ToolTip.Tip="{views:Keys {x:Static sc:AppShortcuts.SaveRequest}, Label=Save}"</c> → "Save (Ctrl+S)";
/// <c>Label=''</c> → the keys alone. Both follow rebinds live.
/// </summary>
public sealed class KeysExtension(Shortcut shortcut) : MarkupExtension
{
    public string? Label { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        Label is null ? ShortcutKeys.GestureBinding(shortcut) : ShortcutKeys.TextBinding(shortcut, Label);
}
