using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

/// <summary>Unsaved changes list. Host it docked (DataContext = new UnsavedChangesViewModel(workspace)) or in <see cref="CreateWindow"/>.</summary>
public partial class UnsavedChangesView : UserControl
{
    static readonly TimeSpan TimesInterval = TimeSpan.FromSeconds(30);
    readonly DispatcherTimer _times;

    public UnsavedChangesView()
    {
        InitializeComponent();
        _times = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimesInterval };
        _times.Tick += (_, _) => (DataContext as UnsavedChangesViewModel)?.RefreshTimes();
        Loaded += (_, _) => _times.Start();
        Unloaded += (_, _) => _times.Stop();
    }

    /// <summary>A tool window hosting the panel; <see cref="Ui.Show"/> sets its DataContext and owner.</summary>
    public static FluentWindow CreateWindow()
    {
        var root = new DockPanel();
        var bar = new TitleBar { Title = "Unsaved changes", ShowMinimize = false };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(new UnsavedChangesView());
        return new FluentWindow
        {
            Title = "Unsaved changes", Width = 460, Height = 560, Content = root,
            ExtendsContentIntoTitleBar = true, WindowBackdropType = WindowBackdropType.Mica,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
    }
}
