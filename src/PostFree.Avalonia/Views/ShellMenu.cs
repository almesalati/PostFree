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
        foreach (var c in commands.Where(c => c.InMenu && c.Path.StartsWith(prefix + "/", StringComparison.Ordinal)))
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

    public static SymbolIcon? IconControl(string? name) => Icon(name) is { } symbol ? new SymbolIcon { Symbol = symbol, Theme = AppThemes.Get("InlineIconTheme") } : null;

    // ---- In-window menu (Windows, Linux) and dropdowns ----

    /// <summary>The menu bar's top-level menus; each one's entries are built the first time it opens (<see cref="FillOnFirstOpen"/>).</summary>
    public static void Populate(Menu menuBar, IReadOnlyList<ShellCommand> commands)
    {
        foreach (var top in TopLevel(commands))
        {
            var item = new MenuItem { Header = "_" + top };
            FillOnFirstOpen(item, commands, top);
            menuBar.Items.Add(item);
        }
    }

    /// <summary>
    /// Builds the entries under <paramref name="prefix"/> when <paramref name="item"/> first opens: building every menu up front
    /// (~300 items with icons and gesture bindings) cost 70-115 ms of the window's startup step. A placeholder keeps the submenu
    /// openable until then; check marks and visibility are refreshed on every open.
    /// </summary>
    static void FillOnFirstOpen(MenuItem item, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        var filled = false;
        item.Items.Add(new Separator());
        item.SubmenuOpened += (_, e) =>
        {
            if (e.Source != item) return;
            if (!filled)
            {
                filled = true;
                item.Items.Clear();
                Fill(item.Items, commands, prefix);
            }
            Refresh(item.Items);
        };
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
        if (c.Shortcut is { Fixed: false } shortcut) item.Bind(MenuItem.InputGestureProperty, ShortcutKeys.GestureBinding(shortcut));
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

    /// <summary>A submenu holding every registry entry under <paramref name="prefix"/>, built when it first opens.</summary>
    public static MenuItem Submenu(string header, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        var item = new MenuItem { Header = header };
        FillOnFirstOpen(item, commands, prefix);
        return item;
    }

    public static MenuItem Label(string text) => new() { Header = new TextBlock { Text = text }, IsEnabled = false };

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

    /// <summary>macOS application menu entries (Avalonia adds Hide / Quit itself).</summary>
    public static NativeMenu BuildAppMenu(params ShellCommand[] commands)
    {
        var menu = new NativeMenu();
        foreach (var c in commands)
        {
            var item = new NativeMenuItem(c.Title) { Command = c.Command is null ? null : CommandPaletteViewModel.Tracked(c) };
            if (c.Shortcut is { Fixed: false } s) item.Bind(NativeMenuItem.GestureProperty, ShortcutKeys.GestureBinding(s));
            menu.Items.Add(item);
        }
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
                    ToggleType = c.IsChecked is null ? MenuItemToggleType.None : MenuItemToggleType.CheckBox,
                };
                // NOTE: a dynamic submenu (recent workspaces) is filled once, at build time; refresh it on Opening if it goes stale.
                if (c.Items is { } children)
                {
                    item.Command = null;
                    item.Menu = new NativeMenu();
                    foreach (var child in children()) item.Menu.Items.Add(new NativeMenuItem(child.Title) { Command = child.Command is null ? null : CommandPaletteViewModel.Tracked(child), CommandParameter = child.Parameter });
                }
                if (c.Shortcut is { Fixed: false } s) item.Bind(NativeMenuItem.GestureProperty, ShortcutKeys.GestureBinding(s));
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

    /// <summary>
    /// Window key bindings: every (shortcut, command) pair at its effective keys, re-added when a shortcut is rebound, plus
    /// Ctrl+1…9 → <paramref name="goToTab"/>. Ctrl+Tab is the window's own.
    /// </summary>
    public static void Bind(Window window, IEnumerable<(Shortcut Shortcut, ICommand Command, object? Parameter)> commands, ICommand goToTab)
    {
        BindShortcuts(window, commands);
        for (var i = 1; i <= 9; i++)
            window.KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.D0 + i, ShortcutKeys.CommandModifier), Command = goToTab, CommandParameter = i });
    }

    /// <summary>Key bindings for these shortcuts at their effective keys, re-added when a shortcut is rebound.</summary>
    public static void BindShortcuts(Window window, IEnumerable<(Shortcut Shortcut, ICommand Command, object? Parameter)> commands)
    {
        var pairs = commands.Where(c => !c.Shortcut.Fixed).ToList();
        if (pairs.Count == 0) return;
        List<KeyBinding> bound = [];
        void Apply()
        {
            foreach (var b in bound) window.KeyBindings.Remove(b);
            bound.Clear();
            foreach (var (shortcut, command, parameter) in pairs)
                foreach (var gesture in ShortcutKeys.Gestures(shortcut))
                    bound.Add(new KeyBinding { Gesture = gesture, Command = command, CommandParameter = parameter! });
            window.KeyBindings.AddRange(bound);
        }
        Apply();
        AppShortcuts.KeysChanged += Apply;
        window.Closed += (_, _) => AppShortcuts.KeysChanged -= Apply;
    }
}
