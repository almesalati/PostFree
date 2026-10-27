using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;

namespace PostFree.Desktop;

internal enum UiPriority { Normal, Background }

/// <summary>
/// The UI seam the linked view-models call (dispatcher, timers, clipboard, dialogs, file pickers); the WPF app has its own.
/// Everything here is async or posts: nothing blocks the UI thread.
/// </summary>
internal static class Ui
{
    static IClassicDesktopStyleApplicationLifetime? Desktop => Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    static Window? MainWindow => Desktop?.MainWindow;

    /// <summary>The window dialogs belong to: the active one (a tool window), else the main window.</summary>
    static Window Owner => Desktop?.Windows.FirstOrDefault(w => w.IsActive) ?? MainWindow
        ?? throw new InvalidOperationException("No window is open.");

    static DispatcherPriority Map(UiPriority priority) => priority == UiPriority.Background ? DispatcherPriority.Background : DispatcherPriority.Normal;

    public static bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public static void Post(Action action, UiPriority priority = UiPriority.Normal) => Dispatcher.UIThread.Post(action, Map(priority));

    public static Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority)).GetTask();

    /// <summary>Lets queued input and rendering run before continuing (on the UI thread).</summary>
    public static async Task YieldAsync() => await Dispatcher.Yield(DispatcherPriority.Background);

    /// <summary>Runs <paramref name="tick"/> on the UI thread every <paramref name="interval"/> until disposed.</summary>
    public static IDisposable StartTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Normal) =>
        DispatcherTimer.Run(() => { tick(); return true; }, interval, Map(priority));

    public static async Task CopyTextAsync(string text)
    {
        if (Owner.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    public static async Task<bool> ConfirmAsync(string title, string message, string primary = "OK", string close = "Cancel") =>
        await new FAContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primary,
            CloseButtonText = close,
            DefaultButton = FAContentDialogButton.Primary,
        }.ShowAsync(Owner) == FAContentDialogResult.Primary;

    public static async Task AlertAsync(string title, string message) =>
        await new FAContentDialog { Title = title, Content = message, CloseButtonText = "OK", DefaultButton = FAContentDialogButton.Close }.ShowAsync(Owner);

    public static async Task<string?> PickOpenFileAsync(string title, string? filter = null) =>
        (await PickOpenAsync(title, filter, allowMultiple: false)).FirstOrDefault();

    public static Task<IReadOnlyList<string>> PickOpenFilesAsync(string title, string? filter = null) => PickOpenAsync(title, filter, allowMultiple: true);

    static async Task<IReadOnlyList<string>> PickOpenAsync(string title, string? filter, bool allowMultiple)
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            FileTypeFilter = ParseFilter(filter),
        });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    public static async Task<string?> PickSaveFileAsync(string title, string suggestedName, string? filter = null)
    {
        var types = ParseFilter(filter);
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            FileTypeChoices = types,
            // As the WPF SaveFileDialog: a name typed without an extension gets the first filter's.
            DefaultExtension = types?.FirstOrDefault()?.Patterns?.FirstOrDefault() is { } p && p.StartsWith("*.", StringComparison.Ordinal) && p != "*.*" ? p[2..] : null,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public static async Task<string?> PickFolderAsync(string title)
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    /// <summary>
    /// Parses a WPF file-dialog filter (<c>"JSON|*.json|All files|*.*"</c>, patterns separated by <c>;</c>) into picker file types.
    /// Null or empty: no filter.
    /// </summary>
    internal static IReadOnlyList<FilePickerFileType>? ParseFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;
        var parts = filter.Split('|');
        List<FilePickerFileType> types = [];
        for (var i = 0; i + 1 < parts.Length; i += 2)
            types.Add(new(parts[i].Trim()) { Patterns = [.. parts[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)] });
        return types;
    }

    /// <summary>View-model type → its modal window. Filled as the secondary windows are ported (Phase 5).</summary>
    static readonly Dictionary<Type, Func<object, Window>> Dialogs = [];

    /// <summary>Shows the window for <paramref name="viewModel"/> modally over the active window; its result as in WPF's ShowDialog.</summary>
    public static async Task<bool?> ShowDialogAsync(object viewModel)
    {
        if (!Dialogs.TryGetValue(viewModel.GetType(), out var create))
            throw new NotSupportedException($"No window for {viewModel.GetType().Name}.");
        var window = create(viewModel);
        window.DataContext = viewModel;
        return await window.ShowDialog<bool?>(Owner);
    }

    public static void CloseMainWindow() => MainWindow?.Close();

    public static void OnExit(Action action)
    {
        if (Desktop is { } desktop) desktop.Exit += (_, _) => action();
    }

    /// <summary>"Light", "Dark" or "System" (anything else follows the system too).</summary>
    public static void ApplyTheme(string theme)
    {
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }
}
