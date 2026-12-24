using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Main toolbar (one row). Responsive (<see cref="MeasureOverride"/>): the widest layout that fits; each root class adds to the
/// previous ones: "tight" (shorter search, environment and workspace boxes), "noLabels" (icons only), "narrow" (the run / monitors /
/// mocks group moves into the "…" menu). Dropdowns are built from the command registry.
/// </summary>
public partial class ShellToolbar : UserControl
{
    public static readonly IValueConverter NonZero = new FuncValueConverter<int, bool>(n => n != 0);

    public ShellToolbar()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => _main = DataContext as MainViewModel;
    }

    MainViewModel? _main;

    /// <summary>
    /// Picks the layout from the groups' real widths (names, density, zoom and teammate avatars all change them), so the left group
    /// never runs under the right one. Hysteresis: starts from the current level, steps narrower while the groups don't fit, and
    /// steps wider only when the current width plus what the wider level needed over it (recorded when it was left) fits. A wrong
    /// estimate costs one trial and is corrected, so a pass changes the classes at most once per level and never oscillates.
    /// Fits are strict (<c>&lt;</c>): a fitting left group stays narrower than its column, so any growth changes its desired size and
    /// re-measures this control (an exactly full column would clamp the growth away).
    /// </summary>
    static readonly string[] Levels = ["tight", "noLabels", "narrow"];

    int _level;
    readonly double[] _extra = new double[Levels.Length]; // _extra[i]: width level i needs over level i + 1

    protected override Size MeasureOverride(Size availableSize)
    {
        var room = availableSize.Width - Row.Margin.Left - Row.Margin.Right;
        var need = Need();
        while (need >= room && _level < Levels.Length)
        {
            var wider = need;
            SetLevel(_level + 1);
            need = Need();
            _extra[_level - 1] = wider - need;
        }
        while (_level > 0 && need + _extra[_level - 1] < room)
        {
            var narrower = need;
            SetLevel(_level - 1);
            need = Need();
            _extra[_level] = need - narrower;
            if (need < room) continue;
            SetLevel(_level + 1);
            break;
        }
        return base.MeasureOverride(availableSize);
    }

    double Need()
    {
        LeftGroup.Measure(Size.Infinity);
        RightGroup.Measure(Size.Infinity);
        return LeftGroup.DesiredSize.Width + RightGroup.DesiredSize.Width;
    }

    /// <summary>A class change re-measures every descendant: Avalonia keeps a stale size for elements whose style changed while
    /// hidden (the workspace groups before a workspace opens).</summary>
    void SetLevel(int level)
    {
        _level = level;
        for (var i = 0; i < Levels.Length; i++) Classes.Set(Levels[i], i < level);
        foreach (var c in this.GetVisualDescendants().OfType<Layoutable>()) c.InvalidateMeasure();
    }

    void Workspace_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        List<object> items = [ShellMenu.Label(main.Workspace is { } ws ? $"{ws.Name}  ({ws.Workspace.Root})" : "No workspace open")];
        if (main.RecentWorkspaces.Count > 0)
        {
            items.Add(new Separator());
            foreach (var root in main.RecentWorkspaces.Take(10))
            {
                var item = new MenuItem
                {
                    Header = new TextBlock { Text = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) },
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = string.Equals(root, main.Workspace?.Workspace.Root, StringComparison.OrdinalIgnoreCase),
                    Command = main.OpenRecentCommand,
                    CommandParameter = root,
                };
                ToolTip.SetTip(item, root);
                items.Add(item);
            }
        }
        items.Add(new Separator());
        items.Add(main.Find("Workspace/All workspaces"));
        items.Add(main.Find("File/New workspace…"));
        items.Add(main.Find("File/Open workspace folder…"));
        items.Add(main.Find("File/Server workspaces…"));
        ShellMenu.Show((Control)sender!, items);
    }

    void NewMore_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        ShellMenu.Show((Control)sender!,
        [
            .. main.Commands.Where(c => c.Menu == "File/New"),
            new Separator(),
            main.Find("File/Import… (Postman, Insomnia, OpenAPI, cURL)"),
        ]);
    }

    void Overflow_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        ShellMenu.Show((Control)sender!,
            [main.Find("Request/Run collection…"), main.Find("Workspace/Monitors…"), main.Find("Workspace/Mocks…"), main.Find("Workspace/Pull requests…"),
             ShellMenu.Submenu("Tools", main.Commands, "Tools"), main.Find("Workspace/Cookies…")]);
    }

    void Tools_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        List<object> items = [main.Find("Tools/Developer tools"), main.Find("Tools/Assistant"), new Separator()];
        items.AddRange(main.Commands.Where(c => c.Path.StartsWith("Tools/Network/", StringComparison.Ordinal)));
        ShellMenu.Show(ToolsButton, items);
    }

    void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        ShellMenu.Show(SettingsButton,
        [
            main.Find(MainViewModel.PreferencesPath),
            new Separator(),
            ShellMenu.Submenu("Theme", main.Commands, "View/Theme"),
            ShellMenu.Submenu("Density", main.Commands, "View/Density"),
            ShellMenu.Submenu("Panels", main.Commands, "View/Panels"),
            new Separator(),
            main.Find("Help/Keyboard shortcuts"),
            main.Find("View/Reset layout"),
        ]);
    }

    void Account_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        var session = main.Session;
        List<object> items = session.IsSignedIn
            ? [ShellMenu.Label(session.UserLabel), ShellMenu.Label(session.ServerUrl), new Separator(),
               main.Find("Workspace/Server workspaces…"), main.Find("Workspace/Sign out")]
            : [main.Find("Workspace/Sign in…"), main.Find("Workspace/Server workspaces…")];
        ShellMenu.Show((Control)sender!, items);
    }

    IReadOnlyList<EnvPeekRow> _peek = [];

    /// <summary>Fills the peek flyout as it opens.</summary>
    void Peek_Click(object? sender, RoutedEventArgs e)
    {
        _peek = _main?.PeekEnvironment() ?? [];
        PeekSearch.Text = "";
        PeekEmpty.IsVisible = _peek.Count == 0;
        FilterPeek();
        Dispatcher.UIThread.Post(() => PeekSearch.Focus());
    }

    void PeekSearch_TextChanged(object? sender, TextChangedEventArgs e) => FilterPeek();

    void FilterPeek()
    {
        var search = PeekSearch.Text?.Trim() ?? "";
        var pattern = search.Length == 0 ? null : new Regex(Regex.Escape(search), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        foreach (var row in _peek) row.Pattern = pattern;
        PeekRows.ItemsSource = search.Length == 0 ? _peek : [.. _peek.Where(r => r.Matches(search))];
    }

    void PeekValue_LostFocus(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as EnvPeekRow)?.Commit();

    void PeekValue_KeyDown(object? sender, KeyEventArgs e)
    {
        if ((sender as Control)?.DataContext is not EnvPeekRow row || e.Key is not (Key.Enter or Key.Escape)) return;
        if (e.Key == Key.Enter) row.Commit();
        else row.Revert(); // the key still closes the flyout
        e.Handled = e.Key == Key.Enter;
    }

    /// <summary>Closed with a value still being edited: it is kept; secrets don't stay in the closed flyout.</summary>
    void Peek_Closed(object? sender, EventArgs e)
    {
        foreach (var row in _peek) row.Commit();
        PeekRows.ItemsSource = _peek = [];
    }

    void PeekEdit_Click(object? sender, RoutedEventArgs e)
    {
        PeekButton.Flyout?.Hide();
        if (_main?.Workspace is { ActiveEnvironment: { } env } ws) ws.EditEnvironment(env);
        else _main?.OpenEnvironmentsCommand.Execute(null);
    }
}
