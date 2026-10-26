using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

/// <summary>Unsaved changes list. Host it docked (DataContext = new UnsavedChangesViewModel(workspace)) or via <see cref="ShowWindow"/>.</summary>
public partial class UnsavedChangesView : UserControl
{
    static readonly TimeSpan TimesInterval = TimeSpan.FromSeconds(30);
    readonly DispatcherTimer _times;
    static FluentWindow? _window;

    public UnsavedChangesView()
    {
        InitializeComponent();
        _times = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimesInterval };
        _times.Tick += (_, _) => (DataContext as UnsavedChangesViewModel)?.RefreshTimes();
        Loaded += (_, _) => _times.Start();
        Unloaded += (_, _) => _times.Stop();
    }

    /// <summary>Opens (or brings forward) a tool window with the panel for <paramref name="workspace"/>.</summary>
    public static void ShowWindow(WorkspaceViewModel workspace)
    {
        if (_window is { DataContext: UnsavedChangesViewModel open } && open.Owner == workspace)
        {
            _window.Activate();
            return;
        }
        _window?.Close();
        var root = new DockPanel();
        var bar = new TitleBar { Title = "Unsaved changes", ShowMinimize = false };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(new UnsavedChangesView());
        var window = _window = new FluentWindow
        {
            Title = "Unsaved changes", Width = 460, Height = 560, Content = root,
            DataContext = new UnsavedChangesViewModel(workspace),
            ExtendsContentIntoTitleBar = true, WindowBackdropType = WindowBackdropType.Mica,
            Owner = Application.Current?.MainWindow, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        window.Closed += (_, _) => { if (_window == window) _window = null; };
        window.Show();
    }
}
