using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MessageBox = Wpf.Ui.Controls.MessageBox;
using MessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;

namespace PostFree.Desktop;

/// <summary>Dispatcher priorities the view-models ask for.</summary>
internal enum UiPriority { Normal, Background, Input }

/// <summary>
/// Everything the view-models need from the UI framework: dispatcher, timers, clipboard, message boxes, file pickers, windows,
/// theme. The view-models (ViewModels/, Shortcuts/, AppSettings.cs) are shared as linked source with the Avalonia app, which
/// supplies its own Ui.cs with the same members.
/// </summary>
internal static class Ui
{
    /// <summary>Folder under %AppData% for settings, dock layout, server session and perf log.</summary>
    public const string AppDataFolder = "PostFree";

    // Tests run view-models on their own STA thread with no Application: that thread's dispatcher.
    static Dispatcher Current => Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    static System.Windows.Window? MainWindow => Application.Current?.MainWindow is { IsVisible: true } w ? w : null;

    static DispatcherPriority Map(UiPriority priority) => priority switch
    {
        UiPriority.Background => DispatcherPriority.Background,
        UiPriority.Input => DispatcherPriority.Input,
        _ => DispatcherPriority.Normal,
    };

    // ---- Dispatcher ----

    public static bool CheckAccess() => Current.CheckAccess();

    public static void Post(Action action, UiPriority priority = UiPriority.Normal) => Current.BeginInvoke(Map(priority), action);

    public static Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) => Current.InvokeAsync(action, Map(priority)).Task;

    /// <summary>Lets input and rendering run before the caller continues (Background priority).</summary>
    public static async Task YieldAsync() => await Dispatcher.Yield(DispatcherPriority.Background);

    /// <summary>Calls <paramref name="tick"/> every <paramref name="interval"/> on the UI thread until disposed.</summary>
    public static IDisposable StartTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Normal) =>
        new Timer(new DispatcherTimer(interval, Map(priority), (_, _) => tick(), Current));

    sealed class Timer(DispatcherTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }

    // ---- Clipboard ----

    /// <summary>The clipboard can be held by another process for a moment; retrying is the user's call.</summary>
    public static Task CopyTextAsync(string text)
    {
        try { Clipboard.SetText(text); }
        catch (COMException) { }
        return Task.CompletedTask;
    }

    // ---- Message boxes ----

    static MessageBox Box(string title, string message, string close) => new()
    {
        Title = title,
        Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
        CloseButtonText = close,
        Owner = MainWindow,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
    };

    /// <summary>True when the user picked <paramref name="primary"/>. <paramref name="danger"/>: a destructive action (red button).</summary>
    public static async Task<bool> ConfirmAsync(string title, string message, string primary = "OK", string close = "Cancel", bool danger = false)
    {
        var box = Box(title, message, close);
        box.PrimaryButtonText = primary;
        box.PrimaryButtonAppearance = danger ? ControlAppearance.Danger : ControlAppearance.Primary;
        return await box.ShowDialogAsync() == MessageBoxResult.Primary;
    }

    /// <summary>Three buttons: true = <paramref name="primary"/>, false = <paramref name="secondary"/>, null = <paramref name="close"/>.</summary>
    public static async Task<bool?> ChooseAsync(string title, string message, string primary, string secondary, string close = "Cancel")
    {
        var box = Box(title, message, close);
        box.PrimaryButtonText = primary;
        box.SecondaryButtonText = secondary;
        box.IsSecondaryButtonEnabled = true;
        return await box.ShowDialogAsync() switch
        {
            MessageBoxResult.Primary => true,
            MessageBoxResult.Secondary => false,
            _ => null,
        };
    }

    public static async Task AlertAsync(string title, string message) => await Box(title, message, "OK").ShowDialogAsync();

    /// <summary>Non-blocking error toast at the bottom of the main window.</summary>
    public static void NotifyError(string title, string message) => MonitorsWindow.NotifyFailure(title, message);

    // ---- File pickers (filters in WPF syntax: "Name|*.a;*.b|All files|*.*") ----

    public static Task<string?> PickOpenFileAsync(string title, string? filter = null)
    {
        var dlg = new OpenFileDialog { Title = title };
        if (filter is not null) dlg.Filter = filter;
        return Task.FromResult(dlg.ShowDialog() == true ? dlg.FileName : null);
    }

    public static Task<IReadOnlyList<string>> PickOpenFilesAsync(string title, string? filter = null)
    {
        var dlg = new OpenFileDialog { Title = title, Multiselect = true };
        if (filter is not null) dlg.Filter = filter;
        return Task.FromResult<IReadOnlyList<string>>(dlg.ShowDialog() == true ? dlg.FileNames : []);
    }

    public static Task<string?> PickSaveFileAsync(string title, string suggestedName, string? filter = null)
    {
        var dlg = new SaveFileDialog { Title = title, FileName = suggestedName };
        if (filter is not null) dlg.Filter = filter;
        return Task.FromResult(dlg.ShowDialog() == true ? dlg.FileName : null);
    }

    public static Task<string?> PickFolderAsync(string title)
    {
        var dlg = new OpenFolderDialog { Title = title };
        return Task.FromResult(dlg.ShowDialog() == true ? dlg.FolderName : null);
    }

    // ---- Windows ----

    /// <summary>
    /// Shows the window for <paramref name="viewModel"/> modally over the main window and returns its result. A view-model with
    /// <see cref="ICloseable.CloseRequested"/> closes it. The unsaved-changes prompt returns true = Save, false = Don't save, null = Cancel.
    /// </summary>
    public static Task<bool?> ShowDialogAsync(object viewModel)
    {
        System.Windows.Window window = viewModel switch
        {
            CookieManagerViewModel => new CookieManagerWindow(),
            ServerSignInViewModel => new ServerSignInWindow(),
            ServerWorkspacesViewModel => new ServerWorkspacesWindow(),
            SyncConflictViewModel => new SyncConflictWindow(),
            HistoryViewModel => new HistoryWindow(),
            MockServerViewModel => new MockServerWindow(),
            UnsavedChangesViewModel => new UnsavedChangesDialog(),
            _ => throw new ArgumentException($"No dialog for {viewModel.GetType().Name}.", nameof(viewModel)),
        };
        window.DataContext = viewModel;
        window.Owner = MainWindow;
        if (viewModel is ICloseable closeable) closeable.CloseRequested += window.Close;
        var result = window.ShowDialog();
        if (window is UnsavedChangesDialog prompt)
            result = prompt.Choice switch { CloseChoice.Save => true, CloseChoice.DontSave => false, _ => null };
        return Task.FromResult(result);
    }

    static readonly Dictionary<object, System.Windows.Window> Shown = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Shows the modeless window for <paramref name="viewModel"/> over the main window, or brings it forward if it is already
    /// showing. <paramref name="closed"/> runs when the window closes.
    /// </summary>
    public static void Show(object viewModel, Action? closed = null)
    {
        if (Shown.TryGetValue(viewModel, out var open))
        {
            open.Activate();
            return;
        }
        System.Windows.Window window = viewModel switch
        {
            CollectionRunnerViewModel => new CollectionRunnerWindow(),
            MonitorsViewModel => new MonitorsWindow(),
            UnsavedChangesViewModel => UnsavedChangesView.CreateWindow(),
            JsonCompare compare => CompareWindow(compare),
            _ => throw new ArgumentException($"No window for {viewModel.GetType().Name}.", nameof(viewModel)),
        };
        window.DataContext = viewModel;
        window.Owner = MainWindow;
        Shown[viewModel] = window;
        window.Closed += (_, _) =>
        {
            Shown.Remove(viewModel);
            closed?.Invoke();
        };
        window.Show();
    }

    /// <summary>Closes the modeless window showing <paramref name="viewModel"/>, if any.</summary>
    public static void Close(object viewModel)
    {
        if (Shown.TryGetValue(viewModel, out var window)) window.Close();
    }

    public static void CloseMainWindow() => Application.Current?.MainWindow?.Close();

    public static void OnExit(Action action)
    {
        if (Application.Current is { } app) app.Exit += (_, _) => action();
    }

    /// <summary>Side-by-side read-only JSON: the tab's unsaved edits vs. the saved (remote) version.</summary>
    static FluentWindow CompareWindow(JsonCompare compare)
    {
        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(12, 0, 12, 12) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new());
        void Side(int column, string header, string json)
        {
            var label = new TextBlock { Text = header, Margin = new Thickness(4, 0, 0, 6), FontWeight = FontWeights.SemiBold };
            var editor = new CodeEditor { IsReadOnly = true, Syntax = "Json", Text = json };
            System.Windows.Controls.Grid.SetColumn(label, column);
            System.Windows.Controls.Grid.SetColumn(editor, column);
            System.Windows.Controls.Grid.SetRow(editor, 1);
            grid.Children.Add(label);
            grid.Children.Add(editor);
        }
        Side(0, "Mine (unsaved)", compare.Mine);
        Side(2, "Theirs (saved)", compare.Theirs);
        var root = new System.Windows.Controls.DockPanel();
        var bar = new TitleBar { Title = compare.Title };
        System.Windows.Controls.DockPanel.SetDock(bar, System.Windows.Controls.Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(grid);
        return new FluentWindow
        {
            Title = compare.Title, Width = 1100, Height = 700, Content = root,
            ExtendsContentIntoTitleBar = true, WindowBackdropType = WindowBackdropType.Mica,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
    }

    // ---- Images ----

    /// <summary>Decodes an image (any thread); throws <see cref="NotSupportedException"/>, <see cref="FormatException"/>, <see cref="IOException"/> or <see cref="ArgumentException"/> on bad data.</summary>
    public static (object Image, int Width, int Height) DecodeImage(byte[] data)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(data);
        image.EndInit();
        image.Freeze();
        return (image, image.PixelWidth, image.PixelHeight);
    }

    // ---- Commands ----

    /// <summary>Edit menu entries ("Undo", "Redo", "Cut", "Copy", "Paste", "SelectAll") acting on the focused control.</summary>
    public static ICommand EditCommand(string name) => name switch
    {
        "Undo" => ApplicationCommands.Undo,
        "Redo" => ApplicationCommands.Redo,
        "Cut" => ApplicationCommands.Cut,
        "Copy" => ApplicationCommands.Copy,
        "Paste" => ApplicationCommands.Paste,
        "SelectAll" => ApplicationCommands.SelectAll,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    // ---- Theme and density ----

    public static void SetDensity(Density density) => Themes.ThemeResources.SetDensity(density);

    /// <summary>
    /// Before the first window exists, so nothing has to re-style: switches WPF-UI's theme dictionary only if App.xaml merged
    /// another one (applying always replaces it), and takes the system accent color.
    /// </summary>
    public static void ApplyStartupTheme(string theme)
    {
        var target = Explicit(theme) ?? ApplicationThemeManager.GetSystemTheme() switch
        {
            SystemTheme.Dark or SystemTheme.CapturedMotion or SystemTheme.Glow => ApplicationTheme.Dark,
            SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.HCWhite => ApplicationTheme.HighContrast,
            _ => ApplicationTheme.Light,
        };
        if (ApplicationThemeManager.GetAppTheme() == target)
            ApplicationAccentColorManager.Apply(ApplicationAccentColorManager.GetColorizationColor(), target);
        else ApplicationThemeManager.Apply(target, WindowBackdropType.Mica);
    }

    /// <summary>Once the window is loaded: follow system theme changes (the theme itself is already applied).</summary>
    public static void WatchSystemTheme(System.Windows.Window window, string theme)
    {
        if (Explicit(theme) is null) SystemThemeWatcher.Watch(window, WindowBackdropType.Mica);
    }

    /// <summary>"System", "Light" or "Dark", applied live.</summary>
    public static void ApplyTheme(string theme)
    {
        if (Application.Current?.MainWindow is not { } window) return;
        if (Explicit(theme) is { } t)
        {
            SystemThemeWatcher.UnWatch(window);
            ApplicationThemeManager.Apply(t, WindowBackdropType.Mica);
        }
        else
        {
            ApplicationThemeManager.ApplySystemTheme();
            SystemThemeWatcher.Watch(window, WindowBackdropType.Mica);
        }
    }

    static ApplicationTheme? Explicit(string theme) =>
        Enum.TryParse<ApplicationTheme>(theme, out var t) && t is ApplicationTheme.Light or ApplicationTheme.Dark ? t : null;
}
