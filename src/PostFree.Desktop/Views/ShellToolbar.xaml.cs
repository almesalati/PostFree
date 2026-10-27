using System.IO;
using System.Windows;
using System.Windows.Controls;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PostFree.Desktop.Views;

/// <summary>
/// Main toolbar (one 40px row). Responsive: labels collapse below <see cref="LabelsWidth"/>, the run / monitors / mocks group
/// moves into the "…" menu below <see cref="NarrowWidth"/>. Dropdowns are built from the shell's command registry.
/// </summary>
public partial class ShellToolbar : UserControl
{
    public const double LabelsWidth = 1100, NarrowWidth = 800;

    public static RequestKind Http => RequestKind.Http;

    public static readonly DependencyProperty ShowLabelsProperty = DependencyProperty.Register(nameof(ShowLabels), typeof(bool), typeof(ShellToolbar), new(true));
    public static readonly DependencyProperty IsNarrowProperty = DependencyProperty.Register(nameof(IsNarrow), typeof(bool), typeof(ShellToolbar), new(false));
    public static readonly DependencyProperty SearchWidthProperty = DependencyProperty.Register(nameof(SearchWidth), typeof(double), typeof(ShellToolbar), new(280.0));
    public static readonly DependencyProperty EnvWidthProperty = DependencyProperty.Register(nameof(EnvWidth), typeof(double), typeof(ShellToolbar), new(200.0));
    public static readonly DependencyProperty WorkspaceNameWidthProperty = DependencyProperty.Register(nameof(WorkspaceNameWidth), typeof(double), typeof(ShellToolbar), new(180.0));

    public ShellToolbar()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Fit(e.NewSize.Width);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.ViewAction -= OnViewAction;
            if (e.NewValue is MainViewModel now) now.ViewAction += OnViewAction;
        };
    }

    public bool ShowLabels { get => (bool)GetValue(ShowLabelsProperty); set => SetValue(ShowLabelsProperty, value); }
    public bool IsNarrow { get => (bool)GetValue(IsNarrowProperty); set => SetValue(IsNarrowProperty, value); }
    public double SearchWidth { get => (double)GetValue(SearchWidthProperty); set => SetValue(SearchWidthProperty, value); }
    public double EnvWidth { get => (double)GetValue(EnvWidthProperty); set => SetValue(EnvWidthProperty, value); }
    public double WorkspaceNameWidth { get => (double)GetValue(WorkspaceNameWidthProperty); set => SetValue(WorkspaceNameWidthProperty, value); }

    MainViewModel? Main => DataContext as MainViewModel;

    /// <summary>Widths are in toolbar units, so zooming the UI also folds the toolbar.</summary>
    void Fit(double width)
    {
        ShowLabels = width >= LabelsWidth;
        IsNarrow = width < NarrowWidth;
        SearchWidth = width >= LabelsWidth ? 280 : width >= NarrowWidth ? 200 : 150;
        EnvWidth = width >= LabelsWidth ? 200 : 150;
        WorkspaceNameWidth = width >= LabelsWidth ? 180 : 110;
    }

    void OnViewAction(ShellViewAction action, object? arg)
    {
        if (action == ShellViewAction.OpenSettings) Settings_Click(SettingsButton, new RoutedEventArgs());
    }

    void Workspace_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        List<object> items = [ShellMenu.Label(main.Workspace is { } ws ? $"{ws.Name}  ({ws.Workspace.Root})" : "No workspace open")];
        if (main.RecentWorkspaces.Count > 0)
        {
            items.Add(new Separator());
            foreach (var root in main.RecentWorkspaces)
                items.Add(new MenuItem
                {
                    Header = new TextBlock { Text = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)) },
                    ToolTip = root,
                    IsChecked = string.Equals(root, main.Workspace?.Workspace.Root, StringComparison.OrdinalIgnoreCase),
                    Command = main.OpenRecentCommand,
                    CommandParameter = root,
                });
        }
        items.Add(new Separator());
        items.Add(main.Find("File/New workspace…"));
        items.Add(main.Find("File/Open workspace folder…"));
        items.Add(main.Find("File/Server workspaces…"));
        ShellMenu.Show((FrameworkElement)sender, items);
    }

    void NewMore_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        var menu = new ContextMenu();
        ShellMenu.Fill(menu, main.Commands, "File/New");
        List<object> items = [.. menu.Items.Cast<object>()];
        menu.Items.Clear();
        items.Add(new Separator());
        items.Add(main.Find("File/Import Postman collection or environment…"));
        ShellMenu.Show((FrameworkElement)sender, items);
    }

    void Overflow_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        ShellMenu.Show((FrameworkElement)sender,
            [main.Find("Request/Run collection…"), main.Find("Workspace/Monitors…"), main.Find("Workspace/Mocks…"), main.Find("Workspace/Cookies…")]);
    }

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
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

    void Account_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        var session = main.Session;
        List<object> items = session.IsSignedIn
            ? [ShellMenu.Label(session.UserLabel), ShellMenu.Label(session.ServerUrl), new Separator(),
               main.Find("Workspace/Server workspaces…"), main.Find("Workspace/Sign out")]
            : [main.Find("Workspace/Sign in…"), main.Find("Workspace/Server workspaces…")];
        ShellMenu.Show((FrameworkElement)sender, items);
    }

    void Peek_Click(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main) return;
        var rows = main.PeekEnvironment();
        PeekRows.ItemsSource = rows;
        PeekEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Peek.IsOpen = true;
    }

    void PeekEdit_Click(object sender, RoutedEventArgs e)
    {
        Peek.IsOpen = false;
        Main?.OpenEnvironmentsCommand.Execute(null);
    }
}
