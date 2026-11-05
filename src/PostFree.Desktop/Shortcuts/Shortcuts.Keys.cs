namespace PostFree.Desktop.Shortcuts;

/// <summary>
/// User key bindings: <see cref="Preferences.KeyOverrides"/> maps <see cref="Shortcut.Action"/> to keys text ("Ctrl+Shift+K"); an absent
/// action keeps its default. The text is the shared table's: "Ctrl" is Cmd on macOS. Each app parses it into gestures (Avalonia: Views/ShortcutKeys.cs).
/// </summary>
public static partial class AppShortcuts
{
    static readonly Dictionary<string, string> NoOverrides = [];

    /// <summary>Raised (on the UI thread) after the overrides change, so binding sites, menus and the cheat sheet re-read the keys.</summary>
    public static event Action? KeysChanged;

    public static void NotifyKeysChanged() => KeysChanged?.Invoke();

    static IReadOnlyDictionary<string, string> Overrides => AppSettings.Current?.Preferences.KeyOverrides ?? NoOverrides;

    public static string KeysOf(Shortcut shortcut) => KeysOf(shortcut, Overrides);

    public static string KeysOf(Shortcut shortcut, IReadOnlyDictionary<string, string> overrides) =>
        IsOverridden(shortcut, overrides) ? overrides[shortcut.Action] : shortcut.DefaultKeys;

    public static bool IsOverridden(Shortcut shortcut, IReadOnlyDictionary<string, string> overrides) =>
        !shortcut.Fixed && overrides.TryGetValue(shortcut.Action, out var keys) && keys.Length > 0;

    /// <summary>Bound on the main window through the shell commands: these fire wherever focus is, so they clash with every area.</summary>
    public static bool IsWindowLevel(Shortcut shortcut) => Global.Contains(shortcut) || Drafts.Contains(shortcut) || PluginKeys.Contains(shortcut);

    static readonly string[] ModifierOrder = ["Ctrl", "Shift", "Alt"];

    /// <summary>
    /// The chords a keys text stands for, normalized: "F1, Ctrl+/" → two, "Alt+Up / Alt+Down" → two, "Ctrl+Alt+1…3" → three;
    /// modifiers in Ctrl, Shift, Alt order; "Escape" → "Esc", "Delete" → "Del", "Return" → "Enter", letters upper case.
    /// </summary>
    public static IEnumerable<string> Chords(string keys)
    {
        foreach (var part in keys.Split([", ", " / "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var plus = part.Length > 1 ? part.LastIndexOf('+', part.Length - 2) : -1;
            var (mods, key) = plus < 0 ? ("", part) : (part[..plus], part[(plus + 1)..]);
            var ordered = mods.Split('+', StringSplitOptions.RemoveEmptyEntries)
                .OrderBy(m => Array.IndexOf(ModifierOrder, m) is var i and >= 0 ? i : ModifierOrder.Length).ToList();
            IEnumerable<string> keyNames = key switch
            {
                [var a, '…', var b] when char.IsAsciiDigit(a) && char.IsAsciiDigit(b) => Enumerable.Range(a - '0', b - a + 1).Select(d => d.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                "Escape" => ["Esc"],
                "Delete" => ["Del"],
                "Return" => ["Enter"],
                [var c] when char.IsAsciiLetter(c) => [char.ToUpperInvariant(c).ToString()],
                _ => [key],
            };
            foreach (var name in keyNames) yield return string.Join('+', ordered.Append(name));
        }
    }

    /// <summary>
    /// Pairs of different actions that share a chord and can fire together: same area, or either one window-level. Pairs where
    /// neither side is overridden are the app's deliberate defaults (a focused request's Ctrl+S shadows the window's Save) and are skipped.
    /// </summary>
    public static IEnumerable<(Shortcut A, Shortcut B, string Chord)> Conflicts(IReadOnlyList<Shortcut> shortcuts, IReadOnlyDictionary<string, string> overrides)
    {
        var chords = shortcuts.Select(s => Chords(KeysOf(s, overrides)).ToHashSet()).ToList();
        for (var i = 0; i < shortcuts.Count; i++)
            for (var j = i + 1; j < shortcuts.Count; j++)
            {
                var (a, b) = (shortcuts[i], shortcuts[j]);
                if (a.Action == b.Action || !(IsOverridden(a, overrides) || IsOverridden(b, overrides))) continue;
                if (a.Area != b.Area && !IsWindowLevel(a) && !IsWindowLevel(b)) continue;
                if (chords[i].FirstOrDefault(chords[j].Contains) is { } chord) yield return (a, b, chord);
            }
    }
}
