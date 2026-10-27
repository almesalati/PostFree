using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Wpf.Ui.Controls;

namespace PostFree.Desktop;

public partial class MainWindow : FluentWindow
{
    readonly MainViewModel _viewModel;
    DockShell? _dock;
    bool _closeConfirmed;

    public MainWindow(MainViewModel viewModel, AppSettings settings)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        ShellMenu.Populate(MenuBar, viewModel.Commands);
        AppShortcuts.Bind(this, viewModel.ShortcutCommands, viewModel.GoToTabCommand);
        viewModel.ViewAction += (action, _) => { if (action == ShellViewAction.ShowCheatSheet) ShellCheatSheetWindow.ShowSingle(); };
        RestorePlacement(settings.Window);
        ContentRendered += async (_, _) =>
        {
            Perf.OnWindowShown();
            _ = viewModel.StartServerAsync();
            await BuildOutAsync();
        };
        Loaded += (_, _) => Ui.WatchSystemTheme(this, settings.Theme);
        Closing += async (_, e) =>
        {
            // Unsaved drafts: ask first (Save selected / Don't save keeps them as drafts / Cancel), then close for real.
            if (!_closeConfirmed && viewModel.Workspace is { DirtyCount: > 0 } ws)
            {
                e.Cancel = true;
                if (!await ws.ConfirmCloseAsync()) return;
                _closeConfirmed = true;
                _ = Dispatcher.InvokeAsync(Close); // WPF refuses Close() from inside Closing
                return;
            }
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            settings.Window = new WindowPlacement(bounds.Left, bounds.Top, bounds.Width, bounds.Height, WindowState == WindowState.Maximized);
            _dock?.SaveLayout();
            viewModel.Shutdown();
        };
    }

    /// <summary>
    /// The rest of the shell after the first frame, one part per step: each part is created, then a yield at Background priority
    /// lets its layout pass and input run before the next, so no single UI-thread step is long. The workspace loads on the pool
    /// meanwhile, behind the "Opening…" overlay; started from a Background step, it also binds in one, after the dock's first layout.
    /// </summary>
    async Task BuildOutAsync()
    {
        var t = Perf.Now;
        await Dispatcher.Yield(DispatcherPriority.Background);
        _viewModel.OpenLastWorkspace();
        var dock = new DockShell();
        await Dispatcher.Yield(DispatcherPriority.Background);
        dock.RestoreLayout();
        DockHost.Content = _dock = dock; // only now: closing saves _dock's layout, which must be the restored one
        await Dispatcher.Yield(DispatcherPriority.Background);
        ToolbarHost.Child = new ShellToolbar();
        await Dispatcher.Yield(DispatcherPriority.Background);
        StatusBarHost.Child = new ShellStatusBar();
        await Dispatcher.Yield(DispatcherPriority.Background);
        WelcomeHost.Child = new WelcomeView();
        await Dispatcher.Yield(DispatcherPriority.Background);
        PaletteHost.Child = new CommandPalette();
        Perf.Log("shell built after first frame", t);
    }

    /// <summary>Ctrl+Tab / Ctrl+Shift+Tab walk tabs in MRU order; editors and tab controls never see them.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Tab && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            _viewModel.CycleTabCommand.Execute(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl) _viewModel.EndTabCycle();
        base.OnPreviewKeyUp(e);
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
