using System.Collections.Concurrent;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Scripting;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>How plugins reach the app. Called from any thread, so everything that touches the UI is posted; a plugin logging in a loop costs a queue, not a dispatcher job per line.</summary>
public sealed class PluginHostBridge : IPluginHostBridge
{
    const int MaxQueuedLines = 2000, LinesPerFlush = 500;

    readonly ConcurrentQueue<ConsoleEntry> _lines = new();
    int _flushing;

    public static PluginHostBridge Instance { get; } = new();

    /// <summary>The shell, once it exists: documents and log lines go to its open workspace.</summary>
    public MainViewModel? Main { get; set; }

    public void ShowNotice(PluginIdentity plugin, string message, PluginNoticeKind kind) => Ui.Post(() => Ui.Notify(plugin.Name, message, kind switch
    {
        PluginNoticeKind.Success => UiNotice.Success,
        PluginNoticeKind.Warning => UiNotice.Warning,
        PluginNoticeKind.Error => UiNotice.Error,
        _ => UiNotice.Info,
    }));

    /// <summary>Throws to the plugin when no workspace is open: tabs belong to a workspace.</summary>
    public Task OpenDocumentAsync(PluginIdentity plugin, string documentId, string? argument, CancellationToken ct) =>
        Ui.InvokeAsync(() =>
        {
            if (Main?.Workspace is not { } workspace) throw new InvalidOperationException("No workspace is open, so there is nowhere to show a document.");
            var declared = PluginService.Current?.ManifestOf(plugin.Id)?.Contributions.Documents.FirstOrDefault(d => d.Id == documentId);
            workspace.OpenPluginDocument(plugin.Id, documentId, declared?.Title ?? documentId, declared?.Icon, argument);
        }).WaitAsync(ct);

    /// <summary>Reads on the UI thread and waits by awaiting: a caller already there gets its answer at once, so even a view factory that blocks on this can't deadlock.</summary>
    public async Task<PluginAppState> GetAppStateAsync(CancellationToken ct)
    {
        if (Ui.CheckAccess()) return PluginAppStateReader.Read(Main);
        PluginAppState state = new();
        await Ui.InvokeAsync(() => state = PluginAppStateReader.Read(Main)).WaitAsync(ct);
        return state;
    }

    public IDisposable WatchAppState(Action changed)
    {
        var watch = new AppStateWatch(this, changed);
        Ui.Post(watch.Start);
        return watch;
    }

    sealed class AppStateWatch(PluginHostBridge bridge, Action changed) : IDisposable
    {
        PluginAppStateWatcher? _watcher;
        bool _disposed;

        public void Start()
        {
            if (!_disposed && bridge.Main is { } main) _watcher = new(main, changed);
        }

        public void Dispose() => Ui.Post(() =>
        {
            _disposed = true;
            _watcher?.Dispose();
        });
    }

    public void SetStatusBarText(PluginIdentity plugin, string itemId, string? text) =>
        PluginService.Current?.StatusBarItems.FirstOrDefault(i => i.PluginId == plugin.Id && i.ItemId == itemId)?.SetText(text);

    public IPluginWorkspace Workspace => field ??= new PluginWorkspace(this);

    /// <summary>The plugin's name leads the title, so a plugin's question can't pass for the app's.</summary>
    public Task<string?> PromptAsync(PluginIdentity plugin, string title, string message, string? initialValue, CancellationToken ct) =>
        OnUi(() => Ui.InputAsync($"{plugin.Name}: {title}", message, title, initialValue ?? ""), ct);

    public Task<bool> ConfirmAsync(PluginIdentity plugin, string title, string message, CancellationToken ct) => OnUi(() => Ui.ConfirmAsync($"{plugin.Name}: {title}", message), ct);

    public Task CopyTextAsync(string text, CancellationToken ct) => OnUi(async () =>
    {
        await Ui.CopyTextAsync(text);
        return true;
    }, ct);

    /// <summary>Starts <paramref name="work"/> on the UI thread and awaits it off it; its exceptions reach the plugin.</summary>
    static async Task<T> OnUi<T>(Func<Task<T>> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<T>? started = null;
        await Ui.InvokeAsync(() => started = work()).ConfigureAwait(false);
        return await started!.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The runtime has checked permissions before any of these.</summary>
    sealed class PluginWorkspace(PluginHostBridge bridge) : IPluginWorkspace
    {
        WorkspaceViewModel Open => bridge.Main?.Workspace ?? throw new InvalidOperationException("No workspace is open.");

        public Task<IReadOnlyList<PluginSavedRequest>> ListRequestsAsync(CancellationToken cancellationToken) => OnUi(() =>
        {
            List<PluginSavedRequest> all = [];
            void Walk(Folder folder, string[] path)
            {
                foreach (var r in folder.Requests) all.Add(new() { Request = PluginAppStateReader.ToInfo(r), Folders = path });
                foreach (var f in folder.Folders) Walk(f, [.. path, f.Name]);
            }
            foreach (var c in Open.Workspace.Collections) Walk(c, [c.Name]);
            return Task.FromResult<IReadOnlyList<PluginSavedRequest>>(all);
        }, cancellationToken);

        public Task<PluginRunResult> SendSavedAsync(Guid requestId, CancellationToken cancellationToken) => OnUi(async () =>
        {
            var workspace = Open;
            if (workspace.FindItem(requestId) is not RequestItem { Kind: RequestKind.Http or RequestKind.GraphQL } request)
                throw new ArgumentException("There is no HTTP or GraphQL request with that id.", nameof(requestId));
            return ToResult(await workspace.SendDetachedAsync(request, null, cancellationToken));
        }, cancellationToken);

        public Task<PluginRunResult> SendAsync(PluginImportRequest request, CancellationToken cancellationToken)
        {
            var item = PluginImportCheck.ToItem(PluginImportCheck.Snapshot(request));
            return OnUi(async () => ToResult(await Open.SendDetachedAsync(item, null, cancellationToken)), cancellationToken);
        }

        public Task AddCollectionsAsync(PluginImportResult collections, CancellationToken cancellationToken)
        {
            var data = PluginImportCheck.Snapshot(collections);
            return OnUi(() => Open.AddImportedAsync(data.Collections[0].Name, (store, scratch) => PluginImportCheck.Write(store, scratch, data)), cancellationToken);
        }

        public Task<string?> GetVariableAsync(string name, CancellationToken cancellationToken) => OnUi(() =>
        {
            var workspace = Open;
            var vars = workspace.CreateVariableContext(workspace.NoCollection());
            return Task.FromResult(vars.Environment.TryGetValue(name, out var value) || vars.Globals.TryGetValue(name, out value) ? vars.Resolve(value) : null);
        }, cancellationToken);

        public Task SetVariableAsync(string name, string value, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(value);
            return OnUi(() =>
            {
                var workspace = Open;
                if (workspace.ActiveEnvironment is null) throw new InvalidOperationException("No environment is active.");
                workspace.SetEnvironmentValue(name, value);
                return Task.FromResult(true);
            }, cancellationToken);
        }

        static PluginRunResult ToResult(RunResult r) => new()
        {
            Response = r.Response is { } response ? PluginService.ToPluginResponse(response) : null,
            Error = r.Error,
            Tests = [.. r.Tests.Select(t => new PluginTestResult { Name = t.Name, Passed = t.Passed, Error = t.Error })],
        };
    }

    /// <summary>Plugin log lines, labelled with the plugin, go to the open workspace's console and the --perf log.</summary>
    // NOTE: with no workspace open a line reaches only the --perf log; a buffer replayed into the next workspace's console would keep them if plugin authors need it.
    public void Log(PluginIdentity plugin, PluginLogLevel level, string message, Exception? exception)
    {
        var text = exception is null ? message : $"{message} ({exception.GetType().Name}: {exception.Message})";
        Perf.Line($"plugin {plugin.Id} {level}: {text}");
        if (_lines.Count >= MaxQueuedLines) return;
        _lines.Enqueue(new ConsoleEntry(level switch
        {
            PluginLogLevel.Error => ConsoleLevel.Error,
            PluginLogLevel.Warning => ConsoleLevel.Warn,
            _ => ConsoleLevel.Info,
        }, text, plugin.Name, DateTime.Now));
        if (Interlocked.Exchange(ref _flushing, 1) == 0) Ui.Post(Flush, UiPriority.Background);
    }

    void Flush()
    {
        List<ConsoleEntry> batch = [];
        while (batch.Count < LinesPerFlush && _lines.TryDequeue(out var line)) batch.Add(line);
        Main?.Workspace?.Console.Add(batch);
        Volatile.Write(ref _flushing, 0);
        if (!_lines.IsEmpty && Interlocked.Exchange(ref _flushing, 1) == 0) Ui.Post(Flush, UiPriority.Background);
    }
}
