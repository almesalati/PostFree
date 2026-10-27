using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Main toolbar (one row). Responsive: labels collapse below <see cref="LabelsWidth"/>, the run / monitors / mocks group moves into
/// the "…" menu below <see cref="NarrowWidth"/> (root classes "noLabels" / "narrow"). Dropdowns are built from the command registry.
/// </summary>
public partial class ShellToolbar : UserControl
{
    public const double LabelsWidth = 1100, NarrowWidth = 800;

    public static readonly IValueConverter NonZero = new FuncValueConverter<int, bool>(n => n != 0);

    public ShellToolbar()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            Classes.Set("noLabels", e.NewSize.Width < LabelsWidth);
            Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
        };
        DataContextChanged += (_, _) =>
        {
            if (_main is { } old) old.ViewAction -= OnViewAction;
            _main = DataContext as MainViewModel;
            if (_main is { } now) now.ViewAction += OnViewAction;
        };
    }

    MainViewModel? _main;

    void OnViewAction(ShellViewAction action, object? arg)
    {
        if (action == ShellViewAction.OpenSettings) Settings_Click(SettingsButton, new RoutedEventArgs());
    }

    void Workspace_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        List<object> items = [ShellMenu.Label(main.Workspace is { } ws ? $"{ws.Name}  ({ws.Workspace.Root})" : "No workspace open")];
        if (main.RecentWorkspaces.Count > 0)
        {
            items.Add(new Separator());
            foreach (var root in main.RecentWorkspaces)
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
            [main.Find("Request/Run collection…"), main.Find("Workspace/Monitors…"), main.Find("Workspace/Mocks…"), main.Find("Workspace/Cookies…")]);
    }

    void Settings_Click(object? sender, RoutedEventArgs e)
    {
        if (_main is not { } main) return;
        ShellMenu.Show(SettingsButton,
        [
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

    /// <summary>Fills the peek flyout as it opens (secrets masked by the view-model).</summary>
    void Peek_Click(object? sender, RoutedEventArgs e)
    {
        var rows = _main?.PeekEnvironment() ?? [];
        PeekRows.ItemsSource = rows;
        PeekEmpty.IsVisible = rows.Count == 0;
    }

    void PeekEdit_Click(object? sender, RoutedEventArgs e)
    {
        PeekButton.Flyout?.Hide();
        _main?.OpenEnvironmentsCommand.Execute(null);
    }
}
