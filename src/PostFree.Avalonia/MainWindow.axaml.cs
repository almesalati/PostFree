using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop;

public partial class MainWindow : Window
{
    const string AppTitle = "PostFree";

    readonly MainViewModel _viewModel;
    readonly AppSettings _settings;
    DockShell? _dock;
    WorkspaceViewModel? _titleWorkspace;
    PixelRect _normalBounds;
    bool _closeConfirmed, _shutDown;

    /// <summary>For the XAML previewer only.</summary>
    public MainWindow() : this(new MainViewModel(new AppSettings(), new ServerSession(new AppSettings())), new AppSettings()) { }

    public MainWindow(MainViewModel viewModel, AppSettings settings)
    {
        _viewModel = viewModel;
        _settings = settings;
        DataContext = viewModel;
        InitializeComponent();
        if (OperatingSystem.IsMacOS())
        {
            if (this.TryFindResource("TitleBarMacInset", out var inset) && inset is Thickness t) TitleBarContent.Margin = t; // keeps the traffic lights' inset free
            MenuBar.IsVisible = false;
        }
        ShellMenu.Bind(this, viewModel.ShortcutCommands, viewModel.GoToTabCommand);
        ShortcutText.Adapt(this);
        RestorePlacement(settings.Window);

        viewModel.PropertyChanged += OnViewModelChanged;
        viewModel.ViewAction += (action, arg) =>
        {
            if (action == ShellViewAction.ShowCheatSheet) ShellCheatSheetWindow.ShowSingle();
            else if (action == ShellViewAction.BranchPicker) StatusBar.OpenBranchPicker(arg is true);
        };
        UpdateTitle();

        // Ctrl+Tab / Ctrl+Shift+Tab walk tabs in MRU order; editors and tab controls never see them.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Tab || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            viewModel.CycleTabCommand.Execute(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) =>
        {
            if (e.Key is Key.LeftCtrl or Key.RightCtrl) viewModel.EndTabCycle();
        }, RoutingStrategies.Tunnel);

        // Files dropped anywhere on the window (the sidebar keeps its own item drag) are imported into the open workspace.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = _viewModel.Workspace is not null && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        });
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().Where(File.Exists).ToList();
            if (files is not { Count: > 0 } || _viewModel.Workspace is not { } ws) return;
            e.Handled = true;
            await ws.ImportFilesAsync(files);
        });

        Opened += async (_, _) =>
        {
            _ = viewModel.StartServerAsync();
            await BuildOutAsync();
        };
        PositionChanged += (_, _) => TrackNormalBounds();
        Resized += (_, _) => TrackNormalBounds();
        Closing += OnClosing;
    }

    /// <summary>
    /// The rest of the shell after the first frame, one part per step with a yield in between, so no single UI-thread step is long.
    /// The last workspace loads on the pool meanwhile, behind the "Opening…" overlay; the dock's saved layout is read on the pool too.
    /// </summary>
    async Task BuildOutAsync()
    {
        var t = Perf.Now;
        await Ui.YieldAsync();
        // Started with the app on the pool, so done by now unless the disk is very slow. Before anything that reads the registries.
        await PluginService.Ready;
        ShellMenu.BindShortcuts(this, _viewModel.AddPluginContributions());
        StatusBar.AddPluginItems();
        PluginService.Current?.ReportStartup();
        _viewModel.OpenLastWorkspace();
        // Menu bar and palette view: first-use template and JIT cost (~85 ms) that would otherwise delay the first frame.
        if (OperatingSystem.IsMacOS())
        {
            // Preferences sits in the application menu on macOS (Cmd+,), not in File.
            NativeMenu.SetMenu(this, ShellMenu.BuildNative([.. _viewModel.Commands.Where(c => c.Path != MainViewModel.PreferencesPath)]));
            if (Application.Current is { } app) NativeMenu.SetMenu(app, ShellMenu.BuildAppMenu(_viewModel.Find(MainViewModel.PreferencesPath)));
        }
        else ShellMenu.Populate(MenuBar, _viewModel.Commands);
        await Ui.YieldAsync();
        PaletteHost.Content = new CommandPalette { DataContext = _viewModel.Palette, Anchor = Toolbar.SearchBox };
        await Ui.YieldAsync();
        var dock = new DockShell();
        await dock.RestoreLayoutAsync();
        DockHost.Content = _dock = dock; // only now: closing saves _dock's layout, which must be the restored one
        Perf.Log("shell built after first frame", t);
        await WarmEditorAsync();
        MainViewModel.WarmShells(); // on the pool, at idle: the New terminal with menu lists the installed shells when it first opens
    }

    /// <summary>
    /// The first code editor in the process pays ~100 ms of JIT, styling and text layout (AvaloniaEdit) on the UI thread. A
    /// throwaway editor (invisible, not hit-testable) pays it here, at idle after the shell is built and in separate steps
    /// (create, attach and style, lay out and render), instead of the first request body, response or example the user opens.
    /// </summary>
    async Task WarmEditorAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        if (Content is not Panel root) return;
        var t = Perf.Now;
        var editor = new CodeEditor
        {
            Opacity = 0, IsHitTestVisible = false, Focusable = false, Width = 320, Height = 120,
            Document = new AvaloniaEdit.Document.TextDocument("{\n  \"warm\": [1, true, null, \"{{x}}\"],\n  \"up\": {\"a\": 2}\n}"),
        };
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        editor.Syntax = "Json";
        ResponseFolding.SetSyntax(editor, "Json");
        root.Children.Add(editor);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); // laid out and rendered in between
        await Task.Delay(500); // folding computes on the pool and installs
        root.Children.Remove(editor);
        Perf.Log("code editor warm-up (idle, in steps)", t);
    }

    // ---- Title: workspace name and a dirty marker ----

    void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Workspace)) UpdateTitle();
    }

    void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.DirtyCount)) UpdateTitle();
    }

    void UpdateTitle()
    {
        if (_titleWorkspace != _viewModel.Workspace)
        {
            if (_titleWorkspace is not null) _titleWorkspace.PropertyChanged -= OnWorkspaceChanged;
            _titleWorkspace = _viewModel.Workspace;
            if (_titleWorkspace is not null) _titleWorkspace.PropertyChanged += OnWorkspaceChanged;
        }
        Title = _titleWorkspace is { } ws ? $"{ws.Name}{(ws.DirtyCount > 0 ? " •" : "")} — {AppTitle}" : AppTitle;
    }

    // ---- Closing ----

    /// <summary>
    /// Unsaved drafts: ask first (Save selected / Don't save keeps them as drafts / Cancel). Then the window placement and dock
    /// layout are saved and the workspace closed, and the window closes for real.
    /// </summary>
    async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutDown) return;
        e.Cancel = true;
        if (!_closeConfirmed && _viewModel.Workspace is { DirtyCount: > 0 } ws)
        {
            if (!await ws.ConfirmCloseAsync())
            {
                Program.RestartRequested = false;
                return;
            }
        }
        _closeConfirmed = true;
        SavePlacement();
        if (_dock is not null) await _dock.SaveLayoutAsync();
        _viewModel.Shutdown();
        _shutDown = true;
        Close();
    }

    // ---- Window placement ----

    void TrackNormalBounds()
    {
        if (WindowState == WindowState.Normal) _normalBounds = new PixelRect(Position, PixelSize.FromSize(ClientSize, DesktopScaling));
    }

    /// <summary>Position in screen pixels, size in DIPs; maximized windows keep their last normal bounds.</summary>
    void SavePlacement()
    {
        TrackNormalBounds();
        if (_normalBounds.Width == 0) return;
        _settings.Window = new WindowPlacement(_normalBounds.X, _normalBounds.Y, _normalBounds.Width / DesktopScaling, _normalBounds.Height / DesktopScaling,
            WindowState == WindowState.Maximized);
    }

    void RestorePlacement(WindowPlacement? p)
    {
        if (p is null || p.Width < MinWidth || p.Height < MinHeight) return;
        // Only if the title bar is still on a screen (monitors change between runs).
        var titleBar = new PixelRect((int)p.Left, (int)p.Top, (int)p.Width, 40);
        if (!Screens.All.Any(s => s.WorkingArea.Intersects(titleBar))) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint((int)p.Left, (int)p.Top);
        (Width, Height) = (p.Width, p.Height);
        if (p.Maximized) WindowState = WindowState.Maximized;
    }
}
