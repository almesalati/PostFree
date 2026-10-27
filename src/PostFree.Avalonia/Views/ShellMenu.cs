using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace PostFree.Desktop.Views;

/// <summary>One menu / toolbar entry, addressed by its menu path ("View/Panels/Sidebar"). A null command is a separator.</summary>
// NOTE: stand-in with the shape of the WPF app's ShellCommand (MainViewModel.Commands.cs) until the view-models are linked;
// then ShellMenu takes MainViewModel.Commands, Gesture comes from its Shortcut and Icon from a SymbolRegular→Symbol map.
public sealed record MenuCommand(string Path, ICommand? Command, string Gesture = "", object? Parameter = null, Symbol? Icon = null)
{
    /// <summary>Checkable entries (theme, panels): evaluated when the menu opens.</summary>
    public Func<bool>? IsChecked { get; init; }

    public bool IsSeparator => Command is null;
    public string Title => Path[(Path.LastIndexOf('/') + 1)..];
    /// <summary>"Title (Ctrl+N)" for tooltips.</summary>
    public string Tip => Gesture.Length == 0 ? Title : $"{Title} ({Gesture})";
}

/// <summary>Builds the in-window menu bar, the macOS native menu and the key bindings from one command list.</summary>
public static class ShellMenu
{
    static IEnumerable<string> TopLevel(IReadOnlyList<MenuCommand> commands) => commands.Select(c => c.Path[..c.Path.IndexOf('/')]).Distinct();

    /// <summary>The entries directly under <paramref name="prefix"/>: commands, and the first segment of deeper paths (submenus).</summary>
    static IEnumerable<(MenuCommand? Command, string? Submenu)> Children(IReadOnlyList<MenuCommand> commands, string prefix)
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

    // ---- In-window menu (Windows, Linux) ----

    public static void Populate(Menu menuBar, IReadOnlyList<MenuCommand> commands)
    {
        foreach (var top in TopLevel(commands))
        {
            var item = new MenuItem { Header = "_" + top };
            Fill(item, commands, top);
            menuBar.Items.Add(item);
        }
    }

    static void Fill(MenuItem parent, IReadOnlyList<MenuCommand> commands, string prefix)
    {
        foreach (var (c, submenu) in Children(commands, prefix))
        {
            if (c is null)
            {
                var sub = new MenuItem { Header = submenu };
                Fill(sub, commands, $"{prefix}/{submenu}");
                parent.Items.Add(sub);
            }
            else parent.Items.Add(c.IsSeparator ? new Separator() : Create(c));
        }
        // Check marks are evaluated each time this submenu opens (not for nested ones: they refresh themselves).
        parent.SubmenuOpened += (_, e) =>
        {
            if (e.Source != parent) return;
            foreach (var m in parent.Items.OfType<MenuItem>())
                if (m.Tag is Func<bool> check) m.IsChecked = check();
        };
    }

    static MenuItem Create(MenuCommand c)
    {
        // A TextBlock header keeps underscores in titles literal (no access keys).
        var item = new MenuItem { Header = new TextBlock { Text = c.Title }, Command = c.Command, CommandParameter = c.Parameter };
        if (Gesture(c) is { } gesture) item.InputGesture = gesture;
        if (c.Icon is { } icon) item.Icon = new SymbolIcon { Symbol = icon, FontSize = 16 };
        if (c.IsChecked is { } check)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.Tag = check;
        }
        return item;
    }

    // ---- macOS native menu ----

    public static NativeMenu BuildNative(IReadOnlyList<MenuCommand> commands)
    {
        var menu = new NativeMenu();
        foreach (var top in TopLevel(commands)) menu.Items.Add(new NativeMenuItem(top) { Menu = FillNative(commands, top) });
        return menu;
    }

    static NativeMenu FillNative(IReadOnlyList<MenuCommand> commands, string prefix)
    {
        var menu = new NativeMenu();
        foreach (var (c, submenu) in Children(commands, prefix))
        {
            if (c is null) menu.Items.Add(new NativeMenuItem(submenu!) { Menu = FillNative(commands, $"{prefix}/{submenu}") });
            else if (c.IsSeparator) menu.Items.Add(new NativeMenuItemSeparator());
            else
                menu.Items.Add(new NativeMenuItem(c.Title)
                {
                    Command = c.Command,
                    CommandParameter = c.Parameter,
                    Gesture = Gesture(c),
                    ToggleType = c.IsChecked is null ? MenuItemToggleType.None : MenuItemToggleType.CheckBox,
                });
        }
        menu.Opening += (_, _) =>
        {
            var items = Children(commands, prefix).ToList();
            for (var i = 0; i < items.Count; i++)
                if (items[i].Command?.IsChecked is { } check && menu.Items[i] is NativeMenuItem item) item.IsChecked = check();
        };
        return menu;
    }

    // ---- Key bindings ----

    /// <summary>One window key binding per command with a gesture.</summary>
    public static void Bind(Window window, IReadOnlyList<MenuCommand> commands)
    {
        foreach (var c in commands)
            if (c.Command is not null && Gesture(c) is { } gesture)
                window.KeyBindings.Add(new KeyBinding { Gesture = gesture, Command = c.Command, CommandParameter = c.Parameter! });
    }

    /// <summary>"Ctrl+B" from the shortcut table; Ctrl becomes Cmd on macOS.</summary>
    static KeyGesture? Gesture(MenuCommand c)
    {
        if (c.Gesture.Length == 0) return null;
        var gesture = KeyGesture.Parse(c.Gesture);
        return OperatingSystem.IsMacOS() && gesture.KeyModifiers.HasFlag(KeyModifiers.Control)
            ? new KeyGesture(gesture.Key, (gesture.KeyModifiers & ~KeyModifiers.Control) | KeyModifiers.Meta)
            : gesture;
    }
}
