using System.Windows;
using System.Windows.Input;

namespace PostFree.Desktop.Shortcuts;

/// <summary>
/// Window-level shortcuts. The shell's command registry (MainViewModel.Commands.cs) points at these entries, so menus, the
/// command palette, tooltips and the cheat sheet all show the same keys; <see cref="Bind"/> turns them into KeyBindings.
/// </summary>
public static partial class AppShortcuts
{
    // Tabs
    public static readonly Shortcut NewRequest = new("Ctrl+N", "New HTTP request", "Tabs");
    public static readonly Shortcut NewCollection = new("Ctrl+Shift+N", "New collection", "Tabs");
    public static readonly Shortcut Save = new("Ctrl+S", "Save", "Tabs");
    public static readonly Shortcut Send = new("Ctrl+Enter", "Send request / connect / invoke", "Tabs");
    public static readonly Shortcut CloseTab = new("Ctrl+W", "Close tab", "Tabs");
    public static readonly Shortcut ReopenTab = new("Ctrl+Shift+T", "Reopen closed tab", "Tabs");
    public static readonly Shortcut NextTab = new("Ctrl+Tab", "Next tab (most recently used)", "Tabs");
    public static readonly Shortcut PreviousTab = new("Ctrl+Shift+Tab", "Previous tab (most recently used)", "Tabs");
    public static readonly Shortcut GoToTab = new("Ctrl+1…9", "Go to tab 1…9", "Tabs");

    // Navigation
    public static readonly Shortcut QuickOpen = new("Ctrl+P", "Quick open request", "Navigation");
    public static readonly Shortcut CommandPalette = new("Ctrl+Shift+P", "Command palette", "Navigation");
    public static readonly Shortcut SwitchEnvironment = new("Ctrl+E", "Switch environment", "Navigation");
    public static readonly Shortcut ToggleSidebar = new("Ctrl+B", "Show / hide sidebar", "Navigation");
    public static readonly Shortcut FocusSidebarSearch = new("Ctrl+Shift+F", "Search the sidebar", "Navigation");

    // Workspace
    public static readonly Shortcut Sync = new("Ctrl+Shift+S", "Sync workspace", "Workspace");
    public static readonly Shortcut CheatSheet = new("F1, Ctrl+/", "Keyboard shortcuts", "Workspace");
    public static readonly Shortcut Settings = new("Ctrl+,", "Settings", "Workspace");

    // View
    public static readonly Shortcut ZoomIn = new("Ctrl+=", "Zoom in", "View");
    public static readonly Shortcut ZoomOut = new("Ctrl+-", "Zoom out", "View");
    public static readonly Shortcut ZoomReset = new("Ctrl+0", "Reset zoom", "View");

    public static readonly Shortcut[] Global =
    [
        NewRequest, NewCollection, Save, Send, CloseTab, ReopenTab, NextTab, PreviousTab, GoToTab,
        QuickOpen, CommandPalette, SwitchEnvironment, ToggleSidebar, FocusSidebarSearch,
        Sync, CheatSheet, Settings,
        ZoomIn, ZoomOut, ZoomReset,
    ];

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
