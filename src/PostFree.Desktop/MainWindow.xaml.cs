using System.Windows;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop;

public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel, AppSettings settings)
    {
        DataContext = viewModel;
        InitializeComponent();
        RestorePlacement(settings.Window);
        ContentRendered += (_, _) =>
        {
            Perf.OnWindowShown();
            // The window is up; the workspace loads behind the "Opening…" overlay.
            viewModel.OpenLastWorkspace();
            _ = viewModel.StartServerAsync();
        };
        Loaded += (_, _) => viewModel.ApplyStartupTheme(this);
        Closing += (_, _) =>
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            settings.Window = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
            viewModel.Shutdown();
        };
    }

    void RestorePlacement(WindowPlacement? p)
    {
        if (p is null || p.Width < MinWidth || p.Height < MinHeight) return;
        // Only if still on a screen (monitors change between runs).
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (!screen.IntersectsWith(new Rect(p.Left, p.Top, p.Width, 40))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top, Width, Height) = (p.Left, p.Top, p.Width, p.Height);
        if (p.Maximized) WindowState = WindowState.Maximized;
    }
}
