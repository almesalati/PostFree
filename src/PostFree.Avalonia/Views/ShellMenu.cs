using Avalonia.Controls;
using Avalonia.Input;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Builds the in-window menu bar, the macOS native menu, toolbar dropdowns and the window key bindings from the shell's command
/// registry (<see cref="MainViewModel.Commands"/>).
/// </summary>
public static class ShellMenu
{
    static IEnumerable<string> TopLevel(IReadOnlyList<ShellCommand> commands) => commands.Select(c => c.Path[..c.Path.IndexOf('/')]).Distinct();

    /// <summary>The entries directly under <paramref name="prefix"/>: commands, and the first segment of deeper paths (submenus).</summary>
    static IEnumerable<(ShellCommand? Command, string? Submenu)> Children(IReadOnlyList<ShellCommand> commands, string prefix)
    {
        HashSet<string> submenus = [];
        foreach (var c in commands.Where(c => c.Path.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            var rest = c.Path[(prefix.Length + 1)..];
            var slash = rest.IndexOf('/');
            if (slash < 0) yield return (c, null);
            else if (submenus.Add(rest[..slash])) yield return (null, rest[..slash]);
        }
    }

    /// <summary>"Globe24" → <see cref="Symbol.Globe"/>: the shared registry names WPF-UI symbols, FluentIcons drops the size suffix.</summary>
    public static Symbol? Icon(string? name) =>
        name is { Length: > 0 } && Enum.TryParse<Symbol>(name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9'), out var symbol) ? symbol : null;

    public static SymbolIcon? IconControl(string? name) => Icon(name) is { } symbol ? new SymbolIcon { Symbol = symbol, Classes = { "inlineIcon" } } : null;

    // ---- In-window menu (Windows, Linux) and dropdowns ----

    public static void Populate(Menu menuBar, IReadOnlyList<ShellCommand> commands)
    {
        foreach (var top in TopLevel(commands))
        {
            var item = new MenuItem { Header = "_" + top };
            Fill(item.Items, commands, top);
            RefreshChecksOnOpen(item);
            menuBar.Items.Add(item);
        }
    }

    /// <summary>Adds the entries directly under <paramref name="prefix"/>; deeper paths become submenus.</summary>
    static void Fill(ItemCollection items, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        foreach (var (c, submenu) in Children(commands, prefix))
            items.Add(c is null ? Submenu(submenu!, commands, $"{prefix}/{submenu}") : Create(c));
    }

    public static Control Create(ShellCommand c)
    {
        if (c.IsSeparator) return new Separator();
        // A TextBlock header keeps underscores in titles literal (no access keys).
        var item = new MenuItem
        {
            Header = new TextBlock { Text = c.Title },
            Command = c.Command is null ? null : CommandPaletteViewModel.Tracked(c),
            CommandParameter = c.Parameter,
            Icon = IconControl(c.Icon),
        };
        if (c.Shortcut is { } shortcut && Gestures(shortcut).FirstOrDefault() is { } gesture) item.InputGesture = gesture;
        if (c.IsChecked is not null) item.ToggleType = MenuItemToggleType.CheckBox;
        if (c.IsChecked is not null || c.IsVisible is not null)
        {
            item.Tag = c;
            Refresh(item, c);
        }
        if (c.Items is { } children)
        {
            // Dynamic submenu (recent workspaces): built each time it opens.
            item.Command = null;
            item.Items.Add(Label("(none)"));
            item.SubmenuOpened += (_, e) =>
            {
                if (e.Source != item) return;
                item.Items.Clear();
                foreach (var child in children()) item.Items.Add(Create(child));
                if (item.Items.Count == 0) item.Items.Add(Label("(none)"));
            };
        }
        return item;
    }

    /// <summary>A submenu holding every registry entry under <paramref name="prefix"/>.</summary>
    public static MenuItem Submenu(string header, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        var item = new MenuItem { Header = header };
        Fill(item.Items, commands, prefix);
        RefreshChecksOnOpen(item);
        return item;
    }

    public static MenuItem Label(string text) => new() { Header = new TextBlock { Text = text }, IsEnabled = false };

    /// <summary>Check marks are evaluated each time the submenu opens.</summary>
    static void RefreshChecksOnOpen(MenuItem parent) => parent.SubmenuOpened += (_, e) =>
    {
        if (e.Source == parent) Refresh(parent.Items);
    };

    static void Refresh(ItemCollection items)
    {
        foreach (var m in items.OfType<MenuItem>())
            if (m.Tag is ShellCommand c) Refresh(m, c);
    }

    /// <summary>Check marks and visibility (e.g. admin-only entries) are re-evaluated each time the menu opens.</summary>
    static void Refresh(MenuItem m, ShellCommand c)
    {
        if (c.IsChecked is { } check) m.IsChecked = check();
        if (c.IsVisible is { } visible) m.IsVisible = visible();
    }

    /// <summary>Opens a dropdown under <paramref name="anchor"/> with the given items (MenuItem, Separator or ShellCommand).</summary>
    public static void Show(Control anchor, IEnumerable<object> items)
    {
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var i in items) menu.Items.Add(i is ShellCommand c ? Create(c) : i);
        Refresh(menu.Items);
        menu.Open(anchor);
    }

    // ---- macOS native menu ----

    public static NativeMenu BuildNative(IReadOnlyList<ShellCommand> commands)
    {
        var menu = new NativeMenu();
        foreach (var top in TopLevel(commands)) menu.Items.Add(new NativeMenuItem(top) { Menu = FillNative(commands, top) });
        return menu;
    }

    static NativeMenu FillNative(IReadOnlyList<ShellCommand> commands, string prefix)
    {
        var menu = new NativeMenu();
        List<(NativeMenuItem Item, ShellCommand Command)> dynamic = [];
        foreach (var (c, submenu) in Children(commands, prefix))
        {
            if (c is null) menu.Items.Add(new NativeMenuItem(submenu!) { Menu = FillNative(commands, $"{prefix}/{submenu}") });
            else if (c.IsSeparator) menu.Items.Add(new NativeMenuItemSeparator());
            else
            {
                var item = new NativeMenuItem(c.Title)
                {
                    Command = c.Command is null ? null : CommandPaletteViewModel.Tracked(c),
                    CommandParameter = c.Parameter,
                    Gesture = c.Shortcut is { } s ? Gestures(s).FirstOrDefault() : null,
                    ToggleType = c.IsChecked is null ? MenuItemToggleType.None : MenuItemToggleType.CheckBox,
                };
                // NOTE: a dynamic submenu (recent workspaces) is filled once, at build time; refresh it on Opening if it goes stale.
                if (c.Items is { } children)
                {
                    item.Command = null;
                    item.Menu = new NativeMenu();
                    foreach (var child in children()) item.Menu.Items.Add(new NativeMenuItem(child.Title) { Command = child.Command is null ? null : CommandPaletteViewModel.Tracked(child), CommandParameter = child.Parameter });
                }
                if (c.IsChecked is not null || c.IsVisible is not null) dynamic.Add((item, c));
                menu.Items.Add(item);
            }
        }
        menu.Opening += (_, _) =>
        {
            foreach (var (item, c) in dynamic)
            {
                if (c.IsChecked is { } check) item.IsChecked = check();
                if (c.IsVisible is { } visible) item.IsVisible = visible();
            }
        };
        return menu;
    }

    // ---- Key bindings ----

    /// <summary>Window key bindings: every (shortcut, command) pair, plus Ctrl+1…9 → <paramref name="goToTab"/>. Ctrl+Tab is the window's own.</summary>
    public static void Bind(Window window, IEnumerable<(Shortcut Shortcut, ICommand Command, object? Parameter)> commands, ICommand goToTab)
    {
        foreach (var (shortcut, command, parameter) in commands)
            foreach (var gesture in Gestures(shortcut))
                window.KeyBindings.Add(new KeyBinding { Gesture = gesture, Command = command, CommandParameter = parameter! });
        for (var i = 1; i <= 9; i++)
            window.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.D0 + i, CommandModifier), Command = goToTab, CommandParameter = i });
    }

    /// <summary>Ctrl, or Cmd on macOS.</summary>
    static KeyModifiers CommandModifier => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    /// <summary>Key gestures for a shortcut's display text ("Ctrl+=", "F1, Ctrl+/"); none for ones handled elsewhere (Ctrl+Tab, Ctrl+1…9).</summary>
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
                "`" => Key.OemTilde,
                [var d] when char.IsAsciiDigit(d) => Key.D0 + (d - '0'),
                "Tab" or "1…9" => null,
                _ => Enum.TryParse<Key>(key, out var k) && !char.IsAsciiDigit(key[0]) ? k : null,
            };
            if (parsed is not { } valid) continue;
            var modifiers = KeyModifiers.None;
            foreach (var m in mods.Split('+', StringSplitOptions.RemoveEmptyEntries))
                modifiers |= m switch { "Ctrl" => CommandModifier, "Shift" => KeyModifiers.Shift, "Alt" => KeyModifiers.Alt, _ => KeyModifiers.None };
            yield return new KeyGesture(valid, modifiers);
        }
    }
}
