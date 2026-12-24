using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using PostFree.Plugins;

namespace PostFree.Core.Plugins;

/// <summary>What the app supplies to serve plugins. Called from any thread, so implementations marshal to the UI thread themselves.</summary>
public interface IPluginHostBridge
{
    void ShowNotice(PluginIdentity plugin, string message, PluginNoticeKind kind);
    /// <summary>The runtime has checked that the plugin declares <paramref name="documentId"/>.</summary>
    Task OpenDocumentAsync(PluginIdentity plugin, string documentId, string? argument, CancellationToken ct);
    /// <summary>Plugins' own log lines, and the runtime's reports about them.</summary>
    void Log(PluginIdentity plugin, PluginLogLevel level, string message, Exception? exception);
    /// <summary>Reads the app's state where that is safe, without blocking the UI thread. Holds what <see cref="PluginAppState"/> says and nothing more.</summary>
    Task<PluginAppState> GetAppStateAsync(CancellationToken ct);
    /// <summary>Calls <paramref name="changed"/> whenever the state may have changed, until disposed. Asked for only while a plugin is subscribed, so nothing watches otherwise. The callback must stay cheap and may run on any thread.</summary>
    IDisposable WatchAppState(Action changed);
    /// <summary>The runtime has checked that the plugin registered <paramref name="itemId"/>.</summary>
    void SetStatusBarText(PluginIdentity plugin, string itemId, string? text);
    /// <summary>The open workspace, unguarded: the runtime has checked the plugin's permissions before each call.</summary>
    IPluginWorkspace Workspace { get; }
    Task<string?> PromptAsync(PluginIdentity plugin, string title, string message, string? initialValue, CancellationToken ct);
    Task<bool> ConfirmAsync(PluginIdentity plugin, string title, string message, CancellationToken ct);
    Task CopyTextAsync(string text, CancellationToken ct);
}

/// <summary>A plugin after activation: its handlers by contribution id, or why there are none. Handlers are plugin code: call them through
/// <see cref="PluginRuntime.InvokeAsync{T}"/>, and view factories on the UI thread inside your own try/catch, verifying the result is a <c>Control</c>.</summary>
public sealed class PluginActivation
{
    public required string PluginId { get; init; }
    /// <summary>Why activation failed; null when it succeeded.</summary>
    public string? Fault { get; init; }
    public bool Succeeded => Fault is null;
    /// <summary>Contributions the manifest declares but activation did not register. The rest of the plugin still works.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
    public IReadOnlyDictionary<string, Func<CancellationToken, Task>> Commands { get; init; } = new Dictionary<string, Func<CancellationToken, Task>>();
    public IReadOnlyDictionary<string, Func<object>> Panes { get; init; } = new Dictionary<string, Func<object>>();
    public IReadOnlyDictionary<string, Func<PluginDocumentRequest, object>> Documents { get; init; } = new Dictionary<string, Func<PluginDocumentRequest, object>>();
    public IReadOnlyDictionary<string, Func<object>> OptionsPages { get; init; } = new Dictionary<string, Func<object>>();
    public IReadOnlyDictionary<string, Func<PluginHostInfo, CancellationToken, Task>> HostActions { get; init; } = new Dictionary<string, Func<PluginHostInfo, CancellationToken, Task>>();
    public IReadOnlyDictionary<string, IRequestHook> RequestHooks { get; init; } = new Dictionary<string, IRequestHook>();
    public IReadOnlyDictionary<string, IImporter> Importers { get; init; } = new Dictionary<string, IImporter>();
    public IReadOnlyDictionary<string, Func<PluginRequestInfo, CancellationToken, Task>> RequestMenuItems { get; init; } = new Dictionary<string, Func<PluginRequestInfo, CancellationToken, Task>>();
    public IReadOnlyDictionary<string, Func<PluginResponse, object>> ResponseViewers { get; init; } = new Dictionary<string, Func<PluginResponse, object>>();
    public IReadOnlyDictionary<string, Func<JsonElement, CancellationToken, Task<string>>> McpTools { get; init; } = new Dictionary<string, Func<JsonElement, CancellationToken, Task<string>>>();
}

public enum PluginCallStatus { Succeeded, Failed, TimedOut, Canceled }

/// <summary>How a call into a plugin went. <see cref="Error"/> is safe to show.</summary>
public readonly record struct PluginCallResult<T>(PluginCallStatus Status, T? Value, string? Error)
{
    public bool Succeeded => Status == PluginCallStatus.Succeeded;
}

/// <summary>Loads and activates plugins from one <see cref="PluginStartupReport"/>. Constructing it does nothing: each plugin is loaded the first time something asks
/// for it, once, off the caller's thread, inside a time budget. A failure becomes a fault on that plugin and is never thrown into the host.</summary>
public sealed class PluginRuntime(PluginCatalog catalog, PluginStartupReport startup, IPluginHostBridge host, TimeSpan? activationBudget = null)
{
    readonly TimeSpan _budget = activationBudget ?? TimeSpan.FromSeconds(10);
    readonly ConcurrentDictionary<string, PluginEntry> _entries = new(startup.Entries.Select(e => KeyValuePair.Create(e.Id, e)), StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Lazy<Task<PluginActivation>>> _activations = new(StringComparer.Ordinal);
    PluginAppStateFeed? _appState;

    /// <summary>Made by the first plugin to subscribe.</summary>
    internal PluginAppStateFeed AppState => LazyInitializer.EnsureInitialized(ref _appState, () => new(this, host));

    /// <summary>The plugins of this run, with faults and registration errors from activations so far.
    /// Changes the user makes meanwhile show in <see cref="PluginCatalog.ScanAsync"/> and apply at the next start.</summary>
    public IReadOnlyCollection<PluginEntry> Plugins => [.. _entries.Values];

    /// <summary>Activates the plugin if that has not happened yet and returns the outcome. Callers share one activation, which does not stop if one
    /// of them gives up: <paramref name="ct"/> only ends this caller's wait, by throwing <see cref="OperationCanceledException"/>. Nothing else throws.</summary>
    public Task<PluginActivation> ActivateAsync(string pluginId, CancellationToken ct = default) =>
        _activations.GetOrAdd(pluginId, id => new(() => Task.Run(() => RunActivationAsync(id)))).Value.WaitAsync(ct);

    /// <summary>Calls plugin code off the caller's thread, with a token cancelled when <paramref name="budget"/> ends or <paramref name="ct"/> is cancelled.
    /// Past the budget the host stops waiting, even if the code ignores the token. Nothing it does is thrown here: failures are logged and reported in the result.</summary>
    /// <param name="pluginId">The plugin, for the log.</param>
    /// <param name="operation">What is being called, for the log and the error text, such as "command hello.say".</param>
    /// <param name="budget">How long to wait; <see cref="Timeout.InfiniteTimeSpan"/> for something the user started and can cancel.</param>
    /// <param name="call">The plugin code.</param>
    /// <param name="ct">The caller's cancellation.</param>
    public async Task<PluginCallResult<T>> InvokeAsync<T>(string pluginId, string operation, TimeSpan budget, Func<CancellationToken, Task<T>> call, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(budget);
        var work = Task.Run(() => call(linked.Token), CancellationToken.None);
        try
        {
            return new(PluginCallStatus.Succeeded, await work.WaitAsync(budget, ct).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(PluginCallStatus.Canceled, default, null);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && linked.IsCancellationRequested))
        {
            var message = $"{operation} did not finish within {budget.TotalSeconds:0.#} s.";
            Log(pluginId, PluginLogLevel.Warning, message, null);
            return new(PluginCallStatus.TimedOut, default, message);
        }
        catch (Exception ex)
        {
            var message = $"{operation} failed: {Describe(ex)}";
            Log(pluginId, PluginLogLevel.Error, message, ex);
            return new(PluginCallStatus.Failed, default, message);
        }
        finally
        {
            // Code still running past its budget may fail later, with nobody left to look.
            if (!work.IsCompleted) _ = work.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    /// <summary><see cref="InvokeAsync{T}"/> for plugin code with no result.</summary>
    public Task<PluginCallResult<bool>> InvokeAsync(string pluginId, string operation, TimeSpan budget, Func<CancellationToken, Task> call, CancellationToken ct = default) =>
        InvokeAsync(pluginId, operation, budget, async token =>
        {
            await call(token).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>Call on a clean exit. An activation interrupted by closing the app is not a crash, so its marker must not disable the plugin at the next start.</summary>
    public void NotifyShutdown()
    {
        foreach (var (id, activation) in _activations)
            if (activation.IsValueCreated && !activation.Value.IsCompleted)
                TryClearMarker(id);
    }

    async Task<PluginActivation> RunActivationAsync(string id)
    {
        if (startup.SafeMode) return Refused(id, "Plugins are off in this run (safe mode).");
        if (!_entries.TryGetValue(id, out var entry)) return Refused(id, "No such plugin.");
        if (entry is not { State: PluginState.Enabled, Manifest: { } manifest, Directory: { } directory })
            return Refused(id, entry.Fault ?? $"The plugin is {entry.State}.");

        var identity = new PluginIdentity { Id = manifest.Id, Name = manifest.Name, Version = manifest.Version, Publisher = manifest.Publisher };
        var context = new PluginContext(manifest, identity, entry.Development?.DataFolder ?? catalog.DataFolder(id), host, this);
        using var budget = new CancellationTokenSource(_budget);
        // NOTE: plugins activate concurrently, so a crash during one also disables any other mid-activation at that moment. Activating one at a time would pin
        // the blame, but a hanging plugin would then hold up the rest for a whole budget, and the disable is one click to undo.
        var work = Task.CompletedTask;
        try
        {
            // A development plugin is the author's to fix and leaves no trace in the state file: the next run with the flag simply tries again.
            if (entry.Development is null) catalog.MarkActivating(id);
            work = Task.Run(async () =>
            {
                Directory.CreateDirectory(context.DataFolder);
                var loadContext = new PluginLoadContext(id, Path.Combine(directory, manifest.EntryAssembly));
                var assembly = loadContext.LoadFromAssemblyPath(Path.Combine(directory, manifest.EntryAssembly));
                var type = assembly.GetType(manifest.EntryType, throwOnError: true)!;
                if (Activator.CreateInstance(type) is not IPlugin plugin)
                    throw new InvalidOperationException($"{manifest.EntryType} does not implement {nameof(IPlugin)} from the contract this app uses.");
                await plugin.ActivateAsync(context, budget.Token).ConfigureAwait(false);
            }, CancellationToken.None);
            await work.WaitAsync(_budget).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && budget.IsCancellationRequested))
        {
            return Fault(entry, identity, $"Activation did not finish within {_budget.TotalSeconds:0.#} s.", null, work);
        }
        catch (Exception ex)
        {
            return Fault(entry, identity, "Activation failed: " + Describe(ex), ex, work);
        }
        finally
        {
            context.EndActivation();
            TryClearMarker(id);
        }

        var missing = manifest.Contributions.Declared().Where(c => !context.IsRegistered(c.Kind, c.Id))
            .Select(c => $"{KindLabel(c.Kind)} '{c.Id}' is declared in {PluginManifest.FileName} but was not registered.").ToList();
        foreach (var error in missing) host.Log(identity, PluginLogLevel.Error, error, null);
        if (missing.Count > 0) _entries[id] = entry with { Errors = missing };
        return context.ToActivation(id, missing);
    }

    PluginActivation Fault(PluginEntry entry, PluginIdentity identity, string message, Exception? ex, Task work)
    {
        if (!work.IsCompleted) _ = work.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        _entries[entry.Id] = entry with { State = PluginState.Faulted, Fault = message };
        host.Log(identity, PluginLogLevel.Error, message, ex);
        return Refused(entry.Id, message);
    }

    static PluginActivation Refused(string id, string message) => new() { PluginId = id, Fault = message };

    void Log(string pluginId, PluginLogLevel level, string message, Exception? ex)
    {
        var manifest = _entries.TryGetValue(pluginId, out var entry) ? entry.Manifest : null;
        host.Log(new() { Id = pluginId, Name = manifest?.Name ?? pluginId, Version = manifest?.Version ?? "", Publisher = manifest?.Publisher ?? "" }, level, message, ex);
    }

    void TryClearMarker(string id)
    {
        if (_entries.TryGetValue(id, out var entry) && entry.Development is not null) return;
        try { catalog.ClearActivating(id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log(id, PluginLogLevel.Warning, "Could not clear the activation marker, so the plugin may be reported as crashed at the next start.", ex);
        }
    }

    /// <summary>The real error, not the reflection wrapper around it.</summary>
    static string Describe(Exception ex)
    {
        while (ex is TargetInvocationException or TypeInitializationException or AggregateException && ex.InnerException is not null) ex = ex.InnerException!;
        return $"{ex.GetType().Name}: {ex.Message}";
    }

    internal static string KindLabel(PluginContributionKind kind) => kind switch
    {
        PluginContributionKind.Command => "Command",
        PluginContributionKind.Pane => "Pane",
        PluginContributionKind.Document => "Document",
        PluginContributionKind.OptionsPage => "Options page",
        PluginContributionKind.HostAction => "Host action",
        PluginContributionKind.RequestHook => "Request hook",
        PluginContributionKind.StatusBarItem => "Status bar item",
        PluginContributionKind.RequestMenuItem => "Request menu entry",
        PluginContributionKind.ResponseViewer => "Response viewer",
        PluginContributionKind.McpTool => "MCP tool",
        _ => "Importer",
    };
}

/// <summary>A plugin's view of the host: registration during activation, then the narrow host services and the log.</summary>
internal sealed class PluginContext(PluginManifest manifest, PluginIdentity identity, string dataFolder, IPluginHostBridge host, PluginRuntime runtime) : IPluginContext, IPluginHost, IPluginLogger
{
    readonly Lock _gate = new();
    readonly HashSet<(PluginContributionKind, string)> _declared = [.. manifest.Contributions.Declared()];
    readonly HashSet<(PluginContributionKind, string)> _registered = [];
    readonly Dictionary<string, Func<CancellationToken, Task>> _commands = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<object>> _panes = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<PluginDocumentRequest, object>> _documents = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<object>> _optionsPages = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<PluginHostInfo, CancellationToken, Task>> _hostActions = new(StringComparer.Ordinal);
    readonly Dictionary<string, IRequestHook> _hooks = new(StringComparer.Ordinal);
    readonly Dictionary<string, IImporter> _importers = new(StringComparer.Ordinal);
    readonly Dictionary<string, IPluginStatusBarItem> _statusBarItems = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<PluginRequestInfo, CancellationToken, Task>> _requestMenuItems = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<PluginResponse, object>> _responseViewers = new(StringComparer.Ordinal);
    readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<string>>> _mcpTools = new(StringComparer.Ordinal);
    bool _ended;

    public PluginIdentity Plugin => identity;
    public IPluginLogger Logger => this;
    public string DataFolder => dataFolder;
    public IPluginHost Host => this;

    public void RegisterCommand(string id, Func<CancellationToken, Task> handler) => Register(PluginContributionKind.Command, id, handler, _commands);
    public void RegisterPane(string id, Func<object> createView) => Register(PluginContributionKind.Pane, id, createView, _panes);
    public void RegisterDocument(string id, Func<PluginDocumentRequest, object> createView) => Register(PluginContributionKind.Document, id, createView, _documents);
    public void RegisterOptionsPage(string id, Func<object> createView) => Register(PluginContributionKind.OptionsPage, id, createView, _optionsPages);
    public void RegisterHostAction(string id, Func<PluginHostInfo, CancellationToken, Task> handler) => Register(PluginContributionKind.HostAction, id, handler, _hostActions);
    public void RegisterRequestHook(string id, IRequestHook hook) => Register(PluginContributionKind.RequestHook, id, hook, _hooks);
    public void RegisterImporter(string id, IImporter importer) => Register(PluginContributionKind.Importer, id, importer, _importers);
    public void RegisterRequestMenuItem(string id, Func<PluginRequestInfo, CancellationToken, Task> handler) => Register(PluginContributionKind.RequestMenuItem, id, handler, _requestMenuItems);
    public void RegisterResponseViewer(string id, Func<PluginResponse, object> createView) => Register(PluginContributionKind.ResponseViewer, id, createView, _responseViewers);
    public void RegisterMcpTool(string id, Func<JsonElement, CancellationToken, Task<string>> handler) => Register(PluginContributionKind.McpTool, id, handler, _mcpTools);

    public IPluginStatusBarItem RegisterStatusBarItem(string id)
    {
        var item = new StatusBarItem(host, identity, id);
        Register<IPluginStatusBarItem>(PluginContributionKind.StatusBarItem, id, item, _statusBarItems);
        return item;
    }

    sealed class StatusBarItem(IPluginHostBridge host, PluginIdentity plugin, string id) : IPluginStatusBarItem
    {
        public void SetText(string? text) => host.SetStatusBarText(plugin, id, text);
    }

    void Register<T>(PluginContributionKind kind, string id, T handler, Dictionary<string, T> into) where T : class
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(handler);
        lock (_gate)
        {
            if (_ended) throw new InvalidOperationException($"Cannot register '{id}': activation has ended.");
            if (!_declared.Contains((kind, id))) throw new ArgumentException($"{kind} '{id}' is not declared in {PluginManifest.FileName}.", nameof(id));
            if (!_registered.Add((kind, id))) throw new ArgumentException($"{kind} '{id}' is already registered.", nameof(id));
            into[id] = handler;
        }
    }

    public void ShowNotice(string message, PluginNoticeKind kind = PluginNoticeKind.Info) => host.ShowNotice(identity, message, kind);

    public Task OpenDocumentAsync(string documentId, string? argument, CancellationToken cancellationToken)
    {
        if (!_declared.Contains((PluginContributionKind.Document, documentId))) throw new ArgumentException($"Document '{documentId}' is not declared in {PluginManifest.FileName}.", nameof(documentId));
        return host.OpenDocumentAsync(identity, documentId, argument, cancellationToken);
    }

    public Task<PluginAppState> GetAppStateAsync(CancellationToken cancellationToken) => host.GetAppStateAsync(cancellationToken);

    public IDisposable SubscribeAppState(Func<PluginAppState, CancellationToken, Task> onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        return runtime.AppState.Subscribe(identity.Id, onChanged);
    }

    public IPluginWorkspace Workspace { get; } = new GuardedWorkspace(manifest, host);

    public Task<string?> PromptAsync(string title, string message, string? initialValue, CancellationToken cancellationToken) => host.PromptAsync(identity, title, message, initialValue, cancellationToken);
    public Task<bool> ConfirmAsync(string title, string message, CancellationToken cancellationToken) => host.ConfirmAsync(identity, title, message, cancellationToken);
    public Task CopyTextAsync(string text, CancellationToken cancellationToken) => host.CopyTextAsync(text, cancellationToken);

    /// <summary>The one place permissions are enforced.</summary>
    sealed class GuardedWorkspace(PluginManifest manifest, IPluginHostBridge host) : IPluginWorkspace
    {
        IPluginWorkspace With(string permission) => manifest.Permissions.Contains(permission) ? host.Workspace
            : throw new InvalidOperationException($"This needs \"{permission}\" in \"permissions\" in {PluginManifest.FileName}.");

        public Task<IReadOnlyList<PluginSavedRequest>> ListRequestsAsync(CancellationToken cancellationToken) => With(PluginPermissions.Requests).ListRequestsAsync(cancellationToken);
        public Task<PluginRunResult> SendSavedAsync(Guid requestId, CancellationToken cancellationToken) => With(PluginPermissions.Requests).SendSavedAsync(requestId, cancellationToken);
        public Task<PluginRunResult> SendAsync(PluginImportRequest request, CancellationToken cancellationToken) => With(PluginPermissions.Requests).SendAsync(request, cancellationToken);
        public Task AddCollectionsAsync(PluginImportResult collections, CancellationToken cancellationToken) => With(PluginPermissions.Requests).AddCollectionsAsync(collections, cancellationToken);
        public Task<string?> GetVariableAsync(string name, CancellationToken cancellationToken) => With(PluginPermissions.Variables).GetVariableAsync(name, cancellationToken);
        public Task SetVariableAsync(string name, string value, CancellationToken cancellationToken) => With(PluginPermissions.Variables).SetVariableAsync(name, value, cancellationToken);
    }

    public void Log(PluginLogLevel level, string message, Exception? exception = null) => host.Log(identity, level, message, exception);

    internal void EndActivation()
    {
        lock (_gate) _ended = true;
    }

    internal bool IsRegistered(PluginContributionKind kind, string id)
    {
        lock (_gate) return _registered.Contains((kind, id));
    }

    internal PluginActivation ToActivation(string pluginId, IReadOnlyList<string> errors) => new()
    {
        PluginId = pluginId,
        Errors = errors,
        Commands = _commands,
        Panes = _panes,
        Documents = _documents,
        OptionsPages = _optionsPages,
        HostActions = _hostActions,
        RequestHooks = _hooks,
        Importers = _importers,
        RequestMenuItems = _requestMenuItems,
        ResponseViewers = _responseViewers,
        McpTools = _mcpTools,
    };
}
