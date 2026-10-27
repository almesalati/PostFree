using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PostFree.Desktop.Views;

/// <summary>Builds menus (menu bar, toolbar dropdowns) from the shell's command registry.</summary>
public static class ShellMenu
{
    /// <summary>One top-level item per first path segment (File, Edit, View, …); each fills on first open, not at startup.</summary>
    public static void Populate(ItemsControl menuBar, IReadOnlyList<ShellCommand> commands)
    {
        foreach (var top in commands.Select(c => c.Path[..c.Path.IndexOf('/')]).Distinct())
        {
            var item = new MenuItem { Header = "_" + top };
            item.Items.Add(new Separator()); // a submenu needs an item to open
            void FillOnce(object sender, RoutedEventArgs e)
            {
                item.SubmenuOpened -= FillOnce;
                item.Items.Clear();
                Fill(item, commands, top);
                Refresh(item); // Fill's own refresh hook starts with the next open
            }
            item.SubmenuOpened += FillOnce;
            menuBar.Items.Add(item);
        }
    }

    /// <summary>Adds the entries directly under <paramref name="prefix"/>; deeper paths become submenus.</summary>
    public static void Fill(ItemsControl parent, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        HashSet<string> submenus = [];
        foreach (var c in commands.Where(c => c.Path.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            var rest = c.Path[(prefix.Length + 1)..];
            var slash = rest.IndexOf('/');
            if (slash < 0) parent.Items.Add(Create(c));
            else if (submenus.Add(rest[..slash]))
            {
                var sub = new MenuItem { Header = rest[..slash] };
                Fill(sub, commands, $"{prefix}/{rest[..slash]}");
                parent.Items.Add(sub);
            }
        }
        RefreshChecksOnOpen(parent);
    }

    public static object Create(ShellCommand c)
    {
        if (c.IsSeparator) return new Separator();
        // A TextBlock header keeps underscores in paths literal (no access keys).
        var item = new MenuItem { Header = new TextBlock { Text = c.Title }, Command = c.Command, CommandParameter = c.Parameter };
        if (c.Gesture.Length > 0) item.InputGestureText = c.Gesture;
        if (c.Icon is { } icon) item.Icon = new SymbolIcon { Symbol = Enum.Parse<SymbolRegular>(icon), FontSize = 16 };
        if (c.IsChecked is { } check) item.Tag = check;
        if (c.Items is { } items)
        {
            item.Command = null;
            item.Items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
            item.SubmenuOpened += (_, e) =>
            {
                if (e.OriginalSource != item) return;
                item.Items.Clear();
                foreach (var child in items()) item.Items.Add(Create(child));
                if (item.Items.Count == 0) item.Items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
            };
        }
        return item;
    }

    static void RefreshChecksOnOpen(ItemsControl parent)
    {
        switch (parent)
        {
            case MenuItem mi: mi.SubmenuOpened += (_, e) => { if (e.OriginalSource == mi) Refresh(mi); }; break;
            case ContextMenu cm: cm.Opened += (_, _) => Refresh(cm); break;
        }
    }

    static void Refresh(ItemsControl parent)
    {
        foreach (var m in parent.Items.OfType<MenuItem>())
            if (m.Tag is Func<bool> check) m.IsChecked = check();
    }

    /// <summary>Opens a dropdown under <paramref name="anchor"/> with the given items (MenuItem, Separator or ShellCommand).</summary>
    public static ContextMenu Show(FrameworkElement anchor, IEnumerable<object> items)
    {
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.Bottom };
        foreach (var i in items) menu.Items.Add(i is ShellCommand c ? Create(c) : i);
        RefreshChecksOnOpen(menu);
        menu.IsOpen = true;
        return menu;
    }

    /// <summary>A submenu holding every registry entry under <paramref name="prefix"/>.</summary>
    public static MenuItem Submenu(string header, IReadOnlyList<ShellCommand> commands, string prefix)
    {
        var item = new MenuItem { Header = header };
        Fill(item, commands, prefix);
        return item;
    }

    public static MenuItem Label(string text) => new() { Header = new TextBlock { Text = text }, IsEnabled = false };
}
