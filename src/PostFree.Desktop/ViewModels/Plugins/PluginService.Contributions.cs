using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Text;
using PostFree.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>A view whose factory runs once for its owner, so the view survives the shell dropping and rebuilding what hosts it.</summary>
public interface IKeepsPluginView
{
    object? View { get; set; }
}

/// <summary>A declared entry in a request's right-click menu.</summary>
public sealed record PluginRequestMenuItem(string PluginId, string PluginName, string Id, string Title, string? Icon);

/// <summary>A declared MCP tool. <see cref="Name"/> is what clients call: the plugin id's last part, then the tool's id.</summary>
public sealed record PluginMcpTool(string PluginId, string Id, string Name, string Title, string Description, JsonElement? InputSchema);

/// <summary>A status bar item from a manifest. It shows the manifest's title from app start and goes through the plugin only once the plugin runs: showing it activates nothing.</summary>
public sealed partial class PluginStatusItem : ObservableObject
{
    const int MaxText = 200;

    readonly string _title;
    volatile string? _latest;
    int _posted;

    internal PluginStatusItem(PluginService service, PluginEntry plugin, PluginStatusBarContribution item)
    {
        (PluginId, ItemId, _title, Icon, ToolTip) = (plugin.Id, item.Id, item.Title, item.Icon ?? MainViewModel.DefaultPluginIcon, $"{plugin.Manifest!.Name}: {item.Title}");
        Text = item.Title;
        ClickCommand = new AsyncRelayCommand(() => item.Command is { } command ? service.RunCommandAsync(plugin.Id, command) : service.ActivateAndReportAsync(plugin.Id), AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    public string PluginId { get; }
    public string ItemId { get; }
    public string Icon { get; }
    public string ToolTip { get; }
    public IAsyncRelayCommand ClickCommand { get; }

    [ObservableProperty] public partial string Text { get; private set; }

    /// <summary>Any thread. However often a plugin calls this, the UI thread gets one job at a time, with the latest text.</summary>
    internal void SetText(string? text)
    {
        _latest = text is { Length: > MaxText } ? text[..MaxText] : text;
        if (Interlocked.Exchange(ref _posted, 1) == 0) Ui.Post(Apply, UiPriority.Background);
    }

    void Apply()
    {
        Volatile.Write(ref _posted, 0);
        Text = _latest ?? _title;
    }
}

/// <summary>A response viewer on offer for one response. Nothing of the plugin runs until it is picked. The body isn't copied or decoded here, however large.</summary>
public sealed class PluginViewerChoice(PluginEntry plugin, PluginResponseViewerContribution viewer, ResponseData response) : IKeepsPluginView
{
    public string PluginId => plugin.Id;
    public string PluginName => plugin.Manifest!.Name;
    public string ViewerId => viewer.Id;
    public string Title => viewer.Title;
    public string? Icon => viewer.Icon;
    public object? View { get; set; }

    /// <summary>The factory runs on the UI thread, where it may read the whole body: past the size the app itself stops formatting at, the user is asked first.</summary>
    // NOTE: the ask comes on each large response, even for a viewer built for large bodies. A manifest flag saying a viewer reads its body off the UI thread would skip it.
    public bool NeedsConfirmation => response.Body.Length > ResponseViewModel.LargeBody && !Confirmed;
    public bool Confirmed { get; set; }
    public string BodySize => ResponseViewModel.FormatSize(response.Body.Length);

    public Func<object>? FactoryFrom(PluginActivation activation) =>
        activation.ResponseViewers.TryGetValue(ViewerId, out var create) ? () => create(PluginService.ToPluginResponse(response)) : null;
}

public sealed partial class PluginService
{
    IReadOnlyList<PluginStatusItem>? _statusBarItems;
    (PluginEntry Plugin, PluginResponseViewerContribution Viewer)[]? _viewers;

    /// <summary>Id order, then manifest order. Made once, because a plugin's handle reaches the same items from any thread.</summary>
    public IReadOnlyList<PluginStatusItem> StatusBarItems => LazyInitializer.EnsureInitialized(ref _statusBarItems, () =>
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal).SelectMany(e => e.Manifest!.Contributions.StatusBarItems.Select(item => new PluginStatusItem(this, e, item))),
    ]);

    public IReadOnlyList<PluginRequestMenuItem> RequestMenuItems => field ??=
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal).SelectMany(e => e.Manifest!.Contributions.RequestMenuItems.Select(i => new PluginRequestMenuItem(e.Id, e.Manifest.Name, i.Id, i.Title, i.Icon))),
    ];

    public IReadOnlyList<PluginMcpTool> McpTools => field ??=
    [
        .. Active.OrderBy(e => e.Id, StringComparer.Ordinal).SelectMany(e => e.Manifest!.Contributions.McpTools.Select(t =>
            new PluginMcpTool(e.Id, t.Id, McpName(e.Id, t.Id), t.Title, $"{t.Description} (From the plugin {e.Manifest.Name}.)", t.InputSchema))),
    ];

    /// <summary>Many clients take only letters, digits, '_' and '-', at most 64.</summary>
    static string McpName(string pluginId, string toolId)
    {
        var name = $"{pluginId[(pluginId.LastIndexOf('.') + 1)..]}_{toolId}".Replace('.', '_');
        return name.Length <= 60 ? name : name[..60];
    }

    /// <summary>Activates on first use and runs the tool. It shows in the status bar with Cancel, like a command.</summary>
    /// <exception cref="InvalidOperationException">Why there is no result, for the client.</exception>
    public async Task<string> CallMcpToolAsync(PluginMcpTool tool, JsonElement arguments, CancellationToken ct)
    {
        var run = Runs.Begin(NameOf(tool.PluginId), tool.Title);
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Token);
            var activation = await Runtime.ActivateAsync(tool.PluginId, either.Token).ConfigureAwait(false);
            if (!activation.Succeeded) throw new InvalidOperationException(activation.Fault);
            if (!activation.McpTools.TryGetValue(tool.Id, out var handler)) throw new InvalidOperationException($"The plugin did not register the tool '{tool.Id}'.");
            var input = arguments.Clone(); // the plugin may keep it past this call
            var result = await Runtime.InvokeAsync(tool.PluginId, $"MCP tool '{tool.Id}'", HandlerBudget, token => handler(input, token), either.Token).ConfigureAwait(false);
            return result.Succeeded ? result.Value ?? "" : throw new InvalidOperationException(result.Error ?? "Cancelled in PostFree.");
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { throw new InvalidOperationException("Cancelled in PostFree."); }
        finally { Runs.End(run); }
    }

    /// <summary>The viewers on offer for a response, from manifests. With none declared it allocates nothing; a response with no body has nothing to view.</summary>
    public IReadOnlyList<PluginViewerChoice> ViewersFor(ResponseData? response)
    {
        var viewers = _viewers ??=
        [
            .. Active.OrderBy(e => e.Id, StringComparer.Ordinal).SelectMany(e => e.Manifest!.Contributions.ResponseViewers.Select(v => (e, v))),
        ];
        return viewers.Length == 0 || response is not { Body.Length: > 0, ContentType: { } type } ? Array.Empty<PluginViewerChoice>() : Matching(viewers, response, type);

        // Apart, or the lambdas' closure is allocated on every call.
        static PluginViewerChoice[] Matching((PluginEntry Plugin, PluginResponseViewerContribution Viewer)[] viewers, ResponseData response, string type) =>
            [.. viewers.Where(v => v.Viewer.Matches(type)).Select(v => new PluginViewerChoice(v.Plugin, v.Viewer, response))];
    }

    /// <summary>Activates on first use and runs the entry with what it may know of the request: no headers, body, auth or path.</summary>
    public Task RunRequestMenuItemAsync(PluginRequestMenuItem item, RequestItem request)
    {
        var info = PluginAppStateReader.ToInfo(request);
        return UseAsync(item.PluginId, $"Menu entry '{item.Id}'", $"{item.Title} on {request.Name}", a => a.RequestMenuItems.GetValueOrDefault(item.Id), (handler, ct) => handler(info, ct));
    }

    /// <summary>A status bar item with no command: clicking it is the plugin's first use, so a plugin that only keeps its item up to date has a way to start.</summary>
    internal async Task ActivateAndReportAsync(string pluginId)
    {
        if (await Runtime.ActivateAsync(pluginId) is { Succeeded: false, Fault: { } fault }) Report(pluginId, fault);
    }

    /// <summary>The DTO of a response as received. The body is not copied, and the plugin can't write to it through the read-only memory.</summary>
    internal static PluginResponse ToPluginResponse(ResponseData response) => new()
    {
        StatusCode = response.StatusCode,
        ReasonPhrase = response.ReasonPhrase,
        Headers = [.. response.Headers.Select(h => new PluginHeader(h.Key, h.Value))],
        Body = response.Body,
        Elapsed = response.Elapsed,
    };
}

/// <summary>What a plugin may read of the app. UI thread only. This is the one place the state's DTOs are filled, and a test pins what they hold.</summary>
internal static class PluginAppStateReader
{
    public static PluginAppState Read(MainViewModel? main) => main?.Workspace is not { } workspace ? new() : new()
    {
        WorkspaceName = workspace.Name,
        EnvironmentName = workspace.ActiveEnvironment?.Name,
        SelectedRequest = workspace.SelectedTab is RequestTabViewModel tab ? Info(tab.ItemModel, tab.Method, tab.Url) : null,
    };

    public static PluginRequestInfo ToInfo(RequestItem request) => Info(request, request.Method, request.Url);

    static PluginRequestInfo Info(RequestItem request, string method, string url) => new()
    {
        Id = request.Id,
        Name = request.Name,
        Method = request.Kind is RequestKind.Http or RequestKind.GraphQL or RequestKind.Sse ? method : TreeNodeViewModel.BadgeFor(request),
        Url = SafeUrl(url),
    };

    /// <summary>The URL as written, less what is plainly a secret typed into it: a user name and password, and a query value under a name that looks secret. A value that is just a variable stays, since it is unresolved.</summary>
    // NOTE: names are matched by the request diff's rule (RequestDiff.LooksSecret), so a key under an innocent name, such as ?key=abc, stays. Telling it from any other value is guesswork; secrets belong in variables.
    internal static string SafeUrl(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? scheme + 3 : 0;
        var authority = url.AsSpan(start);
        if (authority.IndexOfAny('/', '?', '#') is var end and >= 0) authority = authority[..end];
        var at = authority.LastIndexOf('@');
        if (at >= 0) url = string.Concat(url.AsSpan(0, start), url.AsSpan(start + at + 1));

        var query = url.IndexOf('?');
        if (query < 0) return url;
        var fragment = url.IndexOf('#', query);
        var parts = (fragment < 0 ? url[(query + 1)..] : url[(query + 1)..fragment]).Split('&');
        for (var i = 0; i < parts.Length; i++)
            if (parts[i].IndexOf('=') is var eq and > 0 && RequestDiff.LooksSecret(parts[i][..eq]) && !IsVariable(parts[i].AsSpan(eq + 1)))
                parts[i] = $"{parts[i][..eq]}={Prompts.Mask}";
        return string.Concat(url.AsSpan(0, query + 1), string.Join('&', parts), fragment < 0 ? "" : url.AsSpan(fragment));

        static bool IsVariable(ReadOnlySpan<char> value) => value.StartsWith("{{") && value.EndsWith("}}") && value.IndexOf("}}") == value.Length - 2;
    }
}

/// <summary>Follows the view-models the state comes from while a plugin is subscribed; not installed otherwise, so typing and tab switches cost nothing with no subscriber. UI thread only.</summary>
internal sealed class PluginAppStateWatcher : IDisposable
{
    readonly MainViewModel _main;
    readonly Action _changed;
    WorkspaceViewModel? _workspace;
    RequestTabViewModel? _tab;

    public PluginAppStateWatcher(MainViewModel main, Action changed)
    {
        (_main, _changed) = (main, changed);
        _main.PropertyChanged += OnMain;
        Follow();
    }

    void OnMain(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Workspace)) return;
        Follow();
        _changed();
    }

    void OnWorkspace(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkspaceViewModel.SelectedTab))
        {
            Follow();
            _changed();
        }
        else if (e.PropertyName is nameof(WorkspaceViewModel.SelectedEnvironment) or nameof(WorkspaceViewModel.Name)) _changed();
    }

    void OnTab(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.Title) or nameof(RequestTabViewModel.Method) or nameof(RequestTabViewModel.Url)) _changed();
    }

    void Follow()
    {
        var workspace = _main.Workspace;
        if (_workspace != workspace)
        {
            if (_workspace is not null) _workspace.PropertyChanged -= OnWorkspace;
            _workspace = workspace;
            if (_workspace is not null) _workspace.PropertyChanged += OnWorkspace;
        }
        var tab = workspace?.SelectedTab as RequestTabViewModel;
        if (_tab == tab) return;
        if (_tab is not null) _tab.PropertyChanged -= OnTab;
        _tab = tab;
        if (_tab is not null) _tab.PropertyChanged += OnTab;
    }

    public void Dispose()
    {
        _main.PropertyChanged -= OnMain;
        if (_workspace is not null) _workspace.PropertyChanged -= OnWorkspace;
        if (_tab is not null) _tab.PropertyChanged -= OnTab;
        (_workspace, _tab) = (null, null);
    }
}
