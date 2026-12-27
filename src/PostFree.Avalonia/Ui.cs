using Avalonia;
using Avalonia.Automation;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Notifications;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using AvaloniaEdit;
using CommunityToolkit.Mvvm.Input;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;

namespace PostFree.Desktop;

internal enum UiPriority { Normal, Background, Input }

internal enum UiNotice { Info, Success, Warning, Error }

/// <summary>
/// The UI seam the linked view-models call (dispatcher, timers, clipboard, dialogs, file pickers); the WPF app has its own.
/// Everything here is async or posts: nothing blocks the UI thread.
/// </summary>
internal static class Ui
{
    /// <summary>Folder under ApplicationData for settings, dock layout, server session and perf log.</summary>
    public const string AppDataFolder = Program.AppDataFolder;
    public static string AppDataPath => Program.AppDataPath;
    public static string WorkspacesPath => Program.WorkspacesPath;

    static IClassicDesktopStyleApplicationLifetime? Desktop => Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    static Window? MainWindow => Desktop?.MainWindow;

    /// <summary>The window dialogs belong to: the active one (a tool window), else the main window.</summary>
    static Window Owner => Desktop?.Windows.FirstOrDefault(w => w.IsActive && w is not ApprovalNotice) ?? MainWindow
        ?? throw new InvalidOperationException("No window is open.");

    static DispatcherPriority Map(UiPriority priority) => priority switch
    {
        UiPriority.Background => DispatcherPriority.Background,
        UiPriority.Input => DispatcherPriority.Input,
        _ => DispatcherPriority.Normal,
    };

    public static bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public static void Post(Action action, UiPriority priority = UiPriority.Normal) => Dispatcher.UIThread.Post(action, Map(priority));

    public static Task InvokeAsync(Action action, UiPriority priority = UiPriority.Normal) =>
        Dispatcher.UIThread.InvokeAsync(action, Map(priority)).GetTask();

    /// <summary>Lets queued input and rendering run before continuing (on the UI thread).</summary>
    public static async Task YieldAsync() => await Dispatcher.Yield(DispatcherPriority.Background);

    /// <summary>The main window is minimized: live views skip their refreshes until it is back.</summary>
    public static bool IsMinimized => MainWindow?.WindowState == WindowState.Minimized;

    /// <summary>One of the app's windows has the focus: background polls (the Proxmox pane) wait while another app is in front.</summary>
    public static bool IsAppActive => IsAppActiveOverride?.Invoke() ?? Desktop?.Windows.Any(w => w.IsActive) == true;

    /// <summary>Tests: the headless windows are never active.</summary>
    internal static Func<bool>? IsAppActiveOverride { get; set; }

    /// <summary>Runs <paramref name="tick"/> on the UI thread every <paramref name="interval"/> until disposed.</summary>
    public static IDisposable StartTimer(TimeSpan interval, Action tick, UiPriority priority = UiPriority.Normal) =>
        DispatcherTimer.Run(() => { tick(); return true; }, interval, Map(priority));

    public static async Task CopyTextAsync(string text)
    {
        if (CopyOverride is { } record)
        {
            record(text);
            return;
        }
        if (Owner.Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
    }

    /// <summary>Tests: receives what would go on the clipboard.</summary>
    internal static Action<string>? CopyOverride { get; set; }

    /// <summary>The clipboard's text, or null when it holds none.</summary>
    public static async Task<string?> GetClipboardTextAsync() =>
        Owner.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;

    /// <summary>True when the user picked <paramref name="primary"/>. <paramref name="danger"/>: a destructive action.
    /// Cancelling <paramref name="ct"/> closes the dialog, as if the user had.</summary>
    public static Task<bool> ConfirmAsync(string title, string message, string primary = "OK", string close = "Cancel", bool danger = false, CancellationToken ct = default) =>
        ConfirmContentAsync(title, message, primary, close, danger, ct);

    /// <summary><see cref="ConfirmAsync"/> with a checkbox, off to begin with. Null when the user did not pick <paramref name="primary"/>, else whether the box was ticked.</summary>
    public static async Task<bool?> ConfirmWithOptionAsync(string title, string message, string option, string primary, bool danger = false)
    {
        var box = new CheckBox { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetName(box, option);
        var content = new StackPanel { Spacing = 12, MaxWidth = 460, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, box } };
        return await ConfirmContentAsync(title, content, primary, "Cancel", danger) ? box.IsChecked == true : null;
    }

    static async Task<bool> ConfirmContentAsync(string title, object content, string primary, string close, bool danger, CancellationToken ct = default)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = content,
            PrimaryButtonText = primary,
            CloseButtonText = close,
            // Destructive: Enter picks Cancel, and the primary button is red (DangerButtonTheme).
            DefaultButton = danger ? FAContentDialogButton.Close : FAContentDialogButton.Primary,
        };
        if (danger)
        {
            dialog.Styles.Add(ToolWindow.CreateStyles());
            dialog.TemplateApplied += (_, e) => e.NameScope.Find<Button>("PrimaryButton")?.SetValue(StyledElement.ThemeProperty, AppThemes.Get("DangerButtonTheme"));
        }
        using var closing = ct.Register(() => Post(() => dialog.Hide()));
        return await ShowAsync(dialog) == FAContentDialogResult.Primary;
    }

    /// <summary>Three buttons: true = <paramref name="primary"/>, false = <paramref name="secondary"/>, null = <paramref name="close"/>.</summary>
    public static async Task<bool?> ChooseAsync(string title, string message, string primary, string secondary, string close = "Cancel",
        bool closeIsDefault = false, CancellationToken ct = default)
    {
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = primary,
            SecondaryButtonText = secondary,
            CloseButtonText = close,
            DefaultButton = closeIsDefault ? FAContentDialogButton.Close : FAContentDialogButton.Primary,
        };
        using var closing = ct.Register(() => Post(() => dialog.Hide()));
        return await ShowAsync(dialog) switch
        {
            FAContentDialogResult.Primary => true,
            FAContentDialogResult.Secondary => false,
            _ => null,
        };
    }

    /// <summary>Asks in a notification above every app, for a question that comes while the user works elsewhere. The choice they
    /// clicked, <paramref name="refuse"/> included; null when they closed it, or <paramref name="ct"/> was cancelled.</summary>
    public static async Task<string?> AskInNoticeAsync(string title, string message, IReadOnlyList<string> allow, string refuse, CancellationToken ct)
    {
        if (NoticeOverride is { } answer) return await answer(title, message, allow, ct);
        if (ct.IsCancellationRequested) return null;
        var notice = new ApprovalNotice(title, message, allow, refuse);
        var closed = new TaskCompletionSource();
        notice.Closed += (_, _) => closed.TrySetResult();
        // It has no owner (it would be hidden with a minimized one), so it must not outlive the main window and keep the app running.
        void CloseNotice(object? sender, EventArgs e) => notice.Close();
        var main = MainWindow;
        // The user comes to PostFree: the question is on the screen they look at, in front.
        void Follow(object? sender, EventArgs e) => notice.ShowOn(main!);
        if (main is not null)
        {
            main.Closed += CloseNotice;
            main.Activated += Follow;
        }
        try
        {
            notice.Show();
            using var closing = ct.Register(() => Post(notice.Close));
            await closed.Task;
            return notice.Answer;
        }
        finally
        {
            if (main is not null)
            {
                main.Closed -= CloseNotice;
                main.Activated -= Follow;
            }
        }
    }

    /// <summary>Tests: answers <see cref="AskInNoticeAsync"/> (title, message, choices).</summary>
    internal static Func<string, string, IReadOnlyList<string>, CancellationToken, Task<string?>>? NoticeOverride { get; set; }

    /// <summary>The user switches to the main window (from another app, or by restoring it).</summary>
    public static async Task NextActivationAsync(CancellationToken ct)
    {
        if (MainWindow is not { } main) { await Task.Delay(Timeout.Infinite, ct); return; }
        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Done(object? sender, EventArgs e) => activated.TrySetResult();
        main.Activated += Done;
        try { await activated.Task.WaitAsync(ct); }
        finally { main.Activated -= Done; }
    }

    /// <summary>One line of text: what was typed (possibly empty) when the user picked <paramref name="primary"/>, else null.
    /// <paramref name="secret"/> masks it as a password box does.</summary>
    public static async Task<string?> InputAsync(string title, string message, string placeholder, string initial = "", string primary = "OK", bool secret = false, CancellationToken ct = default) =>
        await InputWithOptionAsync(title, message, placeholder, null, primary, secret, initial, ct) is { } r ? r.Text : null;

    /// <summary><see cref="InputAsync"/> with a checkbox under the box (none when <paramref name="option"/> is null), off to begin with.</summary>
    public static async Task<(string Text, bool Option)?> InputWithOptionAsync(string title, string message, string placeholder, string? option, string primary = "OK", bool secret = false, string initial = "", CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return null;
        var box = new TextBox { Text = initial, PlaceholderText = placeholder, AcceptsReturn = false };
        if (secret) box.Classes.AddRange(["password", "revealPasswordButton"]);
        AutomationProperties.SetName(box, placeholder);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360, MaxWidth = 460, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, box } };
        CheckBox? check = null;
        if (option is not null)
        {
            check = new CheckBox { Content = new TextBlock { Text = option, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(check, option);
            panel.Children.Add(check);
        }
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = FAContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => box.Focus();
        using var closing = ct.Register(() => Post(() => dialog.Hide())); // nobody waits for the answer any more
        return await ShowAsync(dialog) == FAContentDialogResult.Primary && !ct.IsCancellationRequested ? (box.Text ?? "", check?.IsChecked == true) : null;
    }

    /// <summary>
    /// Extract to / Set as variable: a name, one of <paramref name="scopes"/> and Secret (shown for the scope at
    /// <paramref name="secretScope"/> only; it follows the name, Authorization or token-like, until clicked). Null when cancelled.
    /// </summary>
    public static async Task<(string Name, int Scope, bool Secret)?> VariableAsync(string title, string value, string name,
        IReadOnlyList<string> scopes, int secretScope, bool secret)
    {
        var box = new TextBox { Text = name, PlaceholderText = "Variable name", AcceptsReturn = false };
        AutomationProperties.SetName(box, "Variable name");
        var scope = new ComboBox { ItemsSource = scopes, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(scope, "Scope");
        var check = new CheckBox { Content = "Secret (kept on this computer, never in the shared file)", IsChecked = secret };
        var touched = false;
        check.Click += (_, _) => touched = true;
        box.TextChanged += (_, _) => { if (!touched) check.IsChecked = secret || Core.Assistant.AssistantPrompts.IsSecretName(box.Text ?? ""); };
        scope.SelectionChanged += (_, _) => check.IsVisible = scope.SelectedIndex == secretScope;
        check.IsVisible = secretScope == 0;
        var shown = value.Length > 120 ? value[..120] + "…" : value;
        var error = new TextBlock { Foreground = Brushes.IndianRed, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new StackPanel
            {
                Spacing = 8, MinWidth = 380, MaxWidth = 480,
                Children =
                {
                    new TextBlock { Text = "Value: " + (secret ? Views.VariableMenu.Mask : shown.ReplaceLineEndings(" ")), TextWrapping = TextWrapping.Wrap, Theme = AppThemes.Get("HintTextTheme") },
                    box, scope, check, error,
                },
            },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = FAContentDialogButton.Primary,
        };
        // Names can't hold spaces or braces ({{name}} wouldn't parse), nor start with $ (dynamic variables).
        dialog.PrimaryButtonClick += (_, e) =>
        {
            var n = box.Text?.Trim() ?? "";
            if (n.Length > 0 && !n.Any(c => char.IsWhiteSpace(c) || c is '{' or '}') && n[0] != '$') return;
            (error.Text, error.IsVisible, e.Cancel) = ("A name without spaces or braces, not starting with $.", true, true);
        };
        dialog.Opened += (_, _) => { box.Focus(); box.SelectAll(); };
        return await ShowAsync(dialog) == FAContentDialogResult.Primary ? ((box.Text ?? "").Trim(), scope.SelectedIndex, check.IsVisible && check.IsChecked == true) : null;
    }

    /// <summary>Several lines of text (monospace): what was typed when the user picked <paramref name="primary"/>, else null.</summary>
    public static async Task<string?> TextAsync(string title, string message, string initial, string placeholder = "", string primary = "Save")
    {
        var box = new TextBox { Text = initial, PlaceholderText = placeholder, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, MinHeight = 180, MaxHeight = 360 };
        if (Application.Current?.TryGetResource("MonoTextBoxTheme", null, out var theme) == true && theme is ControlTheme mono) box.Theme = mono;
        AutomationProperties.SetName(box, title);
        var dialog = new FAContentDialog
        {
            Title = title,
            Content = new StackPanel { Spacing = 8, MinWidth = 460, MaxWidth = 560, Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, box } },
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = FAContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => box.Focus();
        return await ShowAsync(dialog) == FAContentDialogResult.Primary ? box.Text ?? "" : null;
    }

    public static async Task AlertAsync(string title, string message) =>
        await ShowAsync(new FAContentDialog { Title = title, Content = message, CloseButtonText = "OK", DefaultButton = FAContentDialogButton.Close });

    /// <summary>Returns when <paramref name="work"/> is done. If it takes more than a moment, shows a dialog meanwhile whose Cancel button calls <paramref name="cancel"/>, then keeps waiting for it to end.
    /// Never throws for a failure of the work: await the work itself for that.</summary>
    public static async Task OfferCancelAsync(string title, string message, Task work, Action cancel)
    {
        if (await Task.WhenAny(work, Task.Delay(300)) == work) return;
        var dialog = new FAContentDialog { Title = title, Content = message, CloseButtonText = "Cancel", DefaultButton = FAContentDialogButton.Close };
        var shown = ShowAsync(dialog);
        if (await Task.WhenAny(work, shown) == work) dialog.Hide();
        else cancel();
        await Task.WhenAny(work);
    }

    static readonly AsyncLocal<KeptDialogs?> Kept = new();

    /// <summary>Until disposed, dialogs of the code this async flow runs are not shown: they count as cancelled, and their text is kept.
    /// For work nobody at the app started (an MCP client's).</summary>
    internal static KeptDialogs KeepDialogs() => Kept.Value = new();

    internal sealed class KeptDialogs : IDisposable
    {
        /// <summary>Tasks the work started inherit the flow and can outlive it: their dialogs show again.</summary>
        public bool Ended { get; private set; }
        public List<string> Messages { get; } = [];
        public void Dispose() => (Ended, Kept.Value) = (true, null);
    }

    static bool Keep(string message)
    {
        if (Kept.Value is not { Ended: false } kept) return false;
        kept.Messages.Add(message);
        return true;
    }

    static Task<FAContentDialogResult> ShowAsync(FAContentDialog dialog) =>
        Keep(dialog.Content is string text ? $"{dialog.Title}: {text}" : $"{dialog.Title}") ? Task.FromResult(FAContentDialogResult.None)
        : ContentDialogOverride is { } answer ? answer(dialog) : dialog.ShowAsync(Owner);

    /// <summary>Tests: answers confirm / choose / alert dialogs (the headless platform has no window to own them).</summary>
    internal static Func<FAContentDialog, Task<FAContentDialogResult>>? ContentDialogOverride { get; set; }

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

    /// <summary>The save dialog; <paramref name="startFolder"/> (when it still exists) is where it opens.</summary>
    public static async Task<string?> PickSaveFileAsync(string title, string suggestedName, string? filter = null, string? startFolder = null)
    {
        if (SaveFileOverride is { } answer) return answer(title, suggestedName, startFolder);
        var types = ParseFilter(filter);
        var provider = Owner.StorageProvider;
        var start = startFolder is { Length: > 0 } && Directory.Exists(startFolder) ? await provider.TryGetFolderFromPathAsync(startFolder) : null;
        var file = await provider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            SuggestedStartLocation = start,
            FileTypeChoices = types,
            // As the WPF SaveFileDialog: a name typed without an extension gets the first filter's.
            DefaultExtension = types?.FirstOrDefault()?.Patterns?.FirstOrDefault() is { } p && p.StartsWith("*.", StringComparison.Ordinal) && p != "*.*" ? p[2..] : null,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>Tests: answers the save dialog (title, suggested name, start folder) with a path, or null for Cancel.</summary>
    internal static Func<string, string, string?, string?>? SaveFileOverride { get; set; }

    /// <summary>Opens <paramref name="path"/> in the OS file manager; false when nothing could open it.</summary>
    public static async Task<bool> OpenFolderAsync(string path) => await Owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));

    /// <summary>Opens <paramref name="path"/> in its default app (the browser for .html); false when nothing could open it.</summary>
    public static async Task<bool> OpenFileAsync(string path) => await Owner.Launcher.LaunchFileInfoAsync(new FileInfo(path));

    /// <summary>Opens <paramref name="url"/> in the default browser; false when nothing could open it.</summary>
    public static async Task<bool> OpenUrlAsync(string url)
    {
        if (OpenUrlOverride is { } record)
        {
            record(url);
            return true;
        }
        return await Owner.Launcher.LaunchUriAsync(new Uri(url));
    }

    /// <summary>Tests: sees the URLs opened in the browser.</summary>
    internal static Action<string>? OpenUrlOverride { get; set; }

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

    /// <summary>View-model type → its modal window.</summary>
    static readonly Dictionary<Type, Func<object, Window>> Dialogs = new()
    {
        [typeof(CookieManagerViewModel)] = _ => new CookieManagerWindow(),
        [typeof(ServerSignInViewModel)] = _ => new ServerSignInWindow(),
        [typeof(ServerWorkspacesViewModel)] = _ => new ServerWorkspacesWindow(),
        [typeof(SyncConflictViewModel)] = _ => new SyncConflictWindow(),
        [typeof(HistoryViewModel)] = _ => new HistoryWindow(),
        [typeof(MockServerViewModel)] = _ => new MockServerWindow(),
        // Closes itself after Save (MergeViewModel.Saved); Cancel / the close button leave the file in conflict.
        [typeof(MergeViewModel)] = _ => new MergeWindow(),
        // Closes with true = Save, false = Don't save; Esc / Cancel / the close button give null = Cancel.
        [typeof(UnsavedChangesViewModel)] = _ => new UnsavedChangesDialog(),
        // {{$prompt}} values: true = Send; Esc / Cancel give null = the send is aborted.
        [typeof(PromptDialogViewModel)] = _ => new PromptDialog(),
        [typeof(NewPullRequestViewModel)] = _ => new NewPullRequestDialog(),
        // Closes with true = Save (once the fields are valid); Esc / Cancel give null.
        [typeof(ConnectionDialogViewModel)] = _ => new ConnectionDialog(),
        // Message brokers' forms: true = the primary button (once the fields are valid); Esc / Cancel give null.
        [typeof(BrokerFormViewModel)] = _ => new BrokerFormDialog(),
        [typeof(PveVmWizardViewModel)] = _ => new PveVmWizardDialog(),
        [typeof(PveCtWizardViewModel)] = _ => new PveCtWizardDialog(),
        // Closes with true = Save (once the fields are valid); Esc / Cancel give null.
        [typeof(HostDialogViewModel)] = _ => new HostDialog(),
        [typeof(FolderDefaultsViewModel)] = _ => new FolderDefaultsDialog(),
        // Remote hosts: file permissions and command snippets; true = Apply / Save, Esc / Cancel give null.
        [typeof(ChmodDialogViewModel)] = _ => new ChmodDialog(),
        [typeof(SnippetDialogViewModel)] = _ => new SnippetDialog(),
        // Installing a plugin: true = Install; Esc / Cancel give null.
        [typeof(PluginConsentViewModel)] = _ => new PluginConsentDialog(),
    };

    /// <summary>
    /// Shows the window for <paramref name="viewModel"/> modally over the active window; its result is what the window passes to
    /// <c>Close(result)</c> (null when closed otherwise). The unsaved-changes prompt returns true = Save, false = Don't save, null = Cancel.
    /// </summary>
    public static async Task<bool?> ShowDialogAsync(object viewModel)
    {
        if (Keep(viewModel is SyncConflictViewModel ? "The changes conflict. Ask the user to resolve them in PostFree (Source control)." : "This needs the user in PostFree.")) return null;
        if (!Dialogs.TryGetValue(viewModel.GetType(), out var create))
        {
            NotPorted(viewModel);
            return null;
        }
        var window = create(viewModel);
        window.DataContext = viewModel;
        if (viewModel is ICloseable closeable) closeable.CloseRequested += window.Close;
        window.Closed += (_, _) => ForgetFocus(window);
        return ShowDialogOverride is { } show ? await show(window) : await window.ShowDialog<bool?>(Owner);
    }

    /// <summary>Tests: shows a dialog's window without an owner (the headless platform has no desktop lifetime to own it).</summary>
    internal static Func<Window, Task<bool?>>? ShowDialogOverride { get; set; }

    /// <summary>View-model type → its modeless window.</summary>
    static readonly Dictionary<Type, Func<object, Window>> Windows = new()
    {
        [typeof(CollectionRunnerViewModel)] = _ => new CollectionRunnerWindow(),
        [typeof(MonitorsViewModel)] = _ => new MonitorsWindow(),
        [typeof(JsonCompare)] = _ => new JsonCompareWindow(),
        [typeof(ChangesViewModel)] = _ => new ChangesWindow(),
        [typeof(CommitGraphViewModel)] = _ => new CommitGraphWindow(),
        [typeof(BlameViewModel)] = _ => new BlameWindow(),
        [typeof(UnsavedChangesViewModel)] = _ => UnsavedChangesView.CreateWindow(),
        [typeof(ServerAdminViewModel)] = _ => new ServerAdminWindow(),
        [typeof(PreferencesViewModel)] = _ => new PreferencesWindow(),
        [typeof(PullRequestsViewModel)] = _ => new PullRequestsWindow(),
        [typeof(ExportViewModel)] = _ => new ExportWindow(),
        [typeof(EnvironmentCompareViewModel)] = _ => new EnvironmentCompareWindow(),
        [typeof(VariablesCheckViewModel)] = _ => new VariablesCheckWindow(),
        [typeof(CellViewerViewModel)] = _ => new CellViewerWindow(),
        [typeof(ExtensionsViewModel)] = _ => new ExtensionsWindow(),
    };

    static readonly Dictionary<object, Window> Shown = new(ReferenceEqualityComparer.Instance);

    /// <summary>Shows the modeless window for <paramref name="viewModel"/>, or brings it forward; <paramref name="closed"/> runs when it closes.</summary>
    public static void Show(object viewModel, Action? closed = null)
    {
        if (Shown.TryGetValue(viewModel, out var open))
        {
            open.Activate();
            return;
        }
        if (!Windows.TryGetValue(viewModel.GetType(), out var create))
        {
            NotPorted(viewModel);
            return;
        }
        var window = create(viewModel);
        window.DataContext = viewModel;
        if (viewModel is ICloseable closeable) closeable.CloseRequested += window.Close;
        Shown[viewModel] = window;
        window.Closed += (_, _) =>
        {
            Shown.Remove(viewModel);
            ForgetFocus(window);
            closed?.Invoke();
        };
        if (MainWindow is { } owner) window.Show(owner);
        else window.Show();
    }

    /// <summary>
    /// Drops focus memories that point into <paramref name="root"/> (a closed window or tab view), which would otherwise keep it alive:
    /// a Tab-once container's <see cref="Avalonia.Input.KeyboardNavigation.TabOnceActiveElementProperty"/> (Dock's cached document host), the
    /// window focus scope's remembered element (kept while another window is active), and AvaloniaEdit's static last-focused element
    /// (its RoutedCommand target, replaced only by the next focus change anywhere).
    /// </summary>
    internal static void ForgetFocus(Visual root)
    {
        bool Inside(object? o) => o is Visual v && (v == root || root.IsVisualAncestorOf(v));
        foreach (var host in root.GetVisualAncestors().OfType<Avalonia.Input.InputElement>())
            foreach (var memory in FocusMemories(host))
                if (Inside(host.GetValue(memory))) host.ClearValue(memory);
        if (Inside(LastFocused?.GetValue(null))) LastFocused!.SetValue(null, null);
    }

    // NOTE: neither FocusManager's scope property nor AvaloniaEdit's static is public: both are looked up by name and skipped if a later
    // version renames them (the leak test then fails and points here).
    static IEnumerable<AvaloniaProperty> FocusMemories(Avalonia.Input.InputElement host) =>
        AvaloniaPropertyRegistry.Instance.GetRegisteredAttached(host.GetType())
            .Where(p => p == Avalonia.Input.KeyboardNavigation.TabOnceActiveElementProperty
                || p.OwnerType == typeof(Avalonia.Input.FocusManager) && p.Name == "FocusedElement");

    static readonly System.Reflection.FieldInfo? LastFocused = typeof(TextEditor).Assembly.GetType("AvaloniaEdit.RoutedCommand")
        ?.GetField("_inputElement", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

    /// <summary>Closes the modeless window showing <paramref name="viewModel"/>, if any.</summary>
    public static void Close(object viewModel)
    {
        if (Shown.TryGetValue(viewModel, out var window)) window.Close();
    }

    // NOTE: a window not ported yet (the unsaved-changes tool window) says so instead of throwing; drop once every Windows entry exists.
    static void NotPorted(object viewModel) =>
        Post(() => _ = AlertAsync("Not available yet", $"{viewModel.GetType().Name} has no window in this build yet."));

    static WindowNotificationManager? notifications;

    /// <summary>Non-blocking error toast at the bottom of the main window.</summary>
    public static void NotifyError(string title, string message) => Notify(title, message, UiNotice.Error);

    /// <summary>Non-blocking toast at the bottom of the main window; <paramref name="onClick"/> runs when it is clicked.</summary>
    public static void Notify(string title, string message, UiNotice kind, Action? onClick = null)
    {
        if (NotifyOverride is { } record)
        {
            record(title, message, kind);
            return;
        }
        if (MainWindow is not { } window) return;
        notifications ??= CreateNotifications(window);
        notifications.Show(new Notification(title, message, kind switch
        {
            UiNotice.Success => NotificationType.Success,
            UiNotice.Warning => NotificationType.Warning,
            UiNotice.Error => NotificationType.Error,
            _ => NotificationType.Information,
        }, onClick: onClick));
    }

    /// <summary>The manager drops what it is asked to show until its template is applied, which would otherwise be a layout pass later: that is the first toast of every session.</summary>
    internal static WindowNotificationManager CreateNotifications(Window window)
    {
        var manager = new WindowNotificationManager(window) { Position = NotificationPosition.BottomRight, MaxItems = 3 };
        manager.ApplyTemplate();
        return manager;
    }

    /// <summary>Tests: sees toasts (the headless platform has no desktop lifetime to show them in).</summary>
    internal static Action<string, string, UiNotice>? NotifyOverride { get; set; }

    /// <summary>Closes the main window, which asks about unsaved work, then starts the app again unless that was cancelled.</summary>
    public static void Restart()
    {
        if (RestartOverride is { } record)
        {
            record();
            return;
        }
        Program.RestartRequested = true;
        CloseMainWindow();
    }

    /// <summary>Tests: the restart that would end the test process.</summary>
    internal static Action? RestartOverride { get; set; }

    /// <summary>Keys text a window key binding can take (a plugin's manifest may say anything).</summary>
    public static bool IsValidShortcut(string keys) => ShortcutKeys.Parse(keys) is not null;

    static Dispatcher? _guarded;

    /// <summary>
    /// An exception reaching the dispatcher from plugin code (a click handler in a plugin's view, its layout, something it posted) would end the app. With plugins
    /// active, it becomes a message on that plugin instead. Exceptions on the plugin's own threads, stack overflows and native crashes still end the app: see the trust model.
    /// </summary>
    public static void GuardAgainstPluginExceptions()
    {
        if (_guarded == Dispatcher.UIThread) return;
        _guarded = Dispatcher.UIThread;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (PluginOf(e.Exception) is not { } pluginId) return;
            e.Handled = true;
            var name = PluginService.Current?.NameOf(pluginId) ?? pluginId;
            var message = $"{e.Exception.GetType().Name}: {e.Exception.Message}";
            PluginHostBridge.Instance.Log(new() { Id = pluginId, Name = name, Version = "", Publisher = "" }, Plugins.PluginLogLevel.Error, "Unhandled exception on the UI thread: " + message, e.Exception);
            Notify(name, message, UiNotice.Error);
        };
    }

    /// <summary>The plugin whose code is on the exception's stack, innermost first.</summary>
    internal static string? PluginOf(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
            foreach (var frame in new System.Diagnostics.StackTrace(ex, fNeedFileInfo: false).GetFrames())
                if (frame.GetMethod()?.Module.Assembly is { } assembly && System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly) is Core.Plugins.PluginLoadContext { Name: { } name })
                    return name["plugin:".Length..];
        return null;
    }

    /// <summary>Decodes an image (any thread); throws <see cref="NotSupportedException"/>, <see cref="FormatException"/> or <see cref="IOException"/> on bad data.</summary>
    public static (object Image, int Width, int Height) DecodeImage(byte[] data)
    {
        try
        {
            var bitmap = new Bitmap(new MemoryStream(data));
            return (bitmap, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        }
        catch (Exception ex) when (ex is not (NotSupportedException or FormatException or IOException or ArgumentException))
        {
            throw new FormatException(ex.Message, ex);
        }
    }

    /// <summary>Edit menu entries ("Undo", "Redo", "Cut", "Copy", "Paste", "SelectAll") acting on the focused text box or editor.</summary>
    public static ICommand EditCommand(string name) => new RelayCommand(() =>
    {
        var focused = MainWindow?.FocusManager?.GetFocusedElement();
        if (focused is TextBox box)
        {
            switch (name)
            {
                case "Undo": box.Undo(); break;
                case "Redo": box.Redo(); break;
                case "Cut": box.Cut(); break;
                case "Copy": box.Copy(); break;
                case "Paste": box.Paste(); break;
                case "SelectAll": box.SelectAll(); break;
            }
        }
        else if ((focused as Visual)?.FindAncestorOfType<TextEditor>(includeSelf: true) is { } editor)
        {
            switch (name)
            {
                case "Undo": editor.Undo(); break;
                case "Redo": editor.Redo(); break;
                case "Cut": editor.Cut(); break;
                case "Copy": editor.Copy(); break;
                case "Paste": editor.Paste(); break;
                case "SelectAll": editor.SelectAll(); break;
            }
        }
    });

    /// <summary>Swaps the density dictionary (same keys) in the app resources.</summary>
    public static void SetDensity(Density density)
    {
        if (Application.Current?.Resources is not ResourceDictionary resources) return;
        var merged = resources.MergedDictionaries;
        var index = merged.ToList().FindIndex(d => d is ResourceInclude r && r.Source?.OriginalString.Contains("/Density.", StringComparison.Ordinal) == true);
        var include = new ResourceInclude(new Uri("avares://PostFree/App.axaml"))
        {
            Source = new Uri($"avares://PostFree/Themes/Density.{density}.axaml"),
        };
        if (index >= 0) merged[index] = include;
        else merged.Add(include);
        RelayoutAll();
    }

    /// <summary>
    /// After a density swap or an interface-font change every control is measured again. Without it some keep their old layout although their font size
    /// changed: the script step header kept its Compact arrange in Comfortable and clipped the "Enabled" label.
    /// </summary>
    // NOTE: one full re-layout per density / font switch (rare, user-initiated; the swap re-styles every control anyway). The missing
    // invalidation is inside the framework's resource / layout path; drop this once a swap re-lays out on its own.
    static void RelayoutAll()
    {
        foreach (var window in Desktop?.Windows ?? [])
            foreach (var control in window.GetVisualDescendants().OfType<Layoutable>()) control.InvalidateMeasure();
    }

    public static void CloseMainWindow() => MainWindow?.Close();

    public static void OnExit(Action action)
    {
        if (Desktop is { } desktop) desktop.Exit += (_, _) => action();
    }

    static bool _revealPasswords, _revealHooked;

    /// <summary>
    /// The UI side of <see cref="Preferences"/>: interface and code fonts (<see cref="Fonts"/>) as app resources (every window follows), the code
    /// editors' wrap, indentation, line numbers and bracket closing (<see cref="CodeEditor.ApplyPreferences"/>), and the <c>revealPasswords</c> class on every
    /// window, which unmasks password boxes and secret values (Controls.axaml, KeyValueGrid). Only changed values are set:
    /// a resource change re-styles every window.
    /// </summary>
    public static void ApplyPreferences(Preferences p)
    {
        if (Application.Current is not { } app) return;
        var resources = app.Resources;
        var fontChanged = SetResource(resources, "ContentControlThemeFontFamily", Fonts.Interface(p));
        // Unset: the density dictionary's size applies again.
        object? uiSize = p.InterfaceFontSize > 0 ? p.InterfaceFontSize : null;
        fontChanged |= SetResource(resources, "ControlContentThemeFontSize", uiSize);
        fontChanged |= SetResource(resources, "TabItemHeaderFontSize", uiSize);
        fontChanged |= SetResource(resources, "MonoFont", Fonts.Code(p));
        if (fontChanged) RelayoutAll();
        SetResource(resources, "EditorFontSize", p.EditorFontSize > 0 ? p.EditorFontSize : null);
        CodeEditor.ApplyPreferences(p);

        _revealPasswords = p.RevealPasswords;
        if (!_revealHooked)
        {
            _revealHooked = true;
            Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => w.Classes.Set("revealPasswords", _revealPasswords));
        }
        foreach (var window in Desktop?.Windows ?? []) window.Classes.Set("revealPasswords", _revealPasswords);
    }

    /// <summary>Null removes the app-level value, so the theme / token default shows through. True if the dictionary changed.</summary>
    static bool SetResource(IResourceDictionary resources, string key, object? value)
    {
        if (value is null) return resources.Remove(key);
        if (resources.TryGetValue(key, out var old) && Equals(old, value)) return false;
        resources[key] = value;
        return true;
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
