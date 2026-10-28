using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>Editor for any request kind. Http/GraphQL are sent here; WebSocket/gRPC sessions live in RequestTabViewModel.Sessions.cs.</summary>
public sealed partial class RequestTabViewModel : TabViewModel
{
    static readonly HashSet<string> ModelProperties =
    [
        nameof(Method), nameof(Url), nameof(BodyMode), nameof(BodyRaw), nameof(GraphQLVariables), nameof(ContentType), nameof(FilePath),
        nameof(Description), nameof(Subprotocols),
        nameof(GrpcService), nameof(GrpcMethod), nameof(UseReflection), nameof(Plaintext), nameof(GrpcMessage),
        nameof(SkipTlsVerify), nameof(GrpcTimeoutSeconds),
        nameof(FollowRedirectsChoice), nameof(ValidateCertificatesChoice), nameof(HttpVersionChoice), nameof(TimeoutSetting), nameof(MaxRedirectsSetting),
    ];

    RequestItem _item;
    bool _syncingParams;
    CancellationTokenSource? _cts;

    public RequestTabViewModel(WorkspaceViewModel owner, RequestItem item) : base(owner)
    {
        _item = item;
        Title = item.Name;
        Kind = item.Kind;
        Auth = new AuthViewModel(item, owner);
        Scripts = new ScriptsViewModel(owner);
        LoadFields(item);

        Params.Changed += OnParamsChanged;
        Headers.Changed += MarkDirty;
        Form.Changed += MarkDirty;
        Examples.Changed += MarkDirty;
        WsMessages.Changed += MarkDirty;
        ProtoFiles.Changed += MarkDirty;
        ImportPaths.Changed += MarkDirty;
        Auth.PropertyChanged += MarkDirty;
        Scripts.Changed += MarkDirty;
        InitEditor();
    }

    protected override bool IsModelProperty(string? name) => name is not null && ModelProperties.Contains(name);

    protected override object ParseDraft(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<RequestItem>(json, PostFree.Core.Storage.WorkspaceStore.Json)!;

    protected override void Fill(object source)
    {
        var item = (RequestItem)source;
        Method = item.Method;
        _syncingParams = true;
        Url = item.Url;
        Params.ReplaceAll(KeyValue.Interleave(QueryString.Parse(item.Url).Select(p => new KeyValueViewModel { Key = p.Key, Value = p.Value }),
            (item.DisabledParams ?? []).Select(p =>
            {
                var row = KeyValueViewModel.From(p);
                row.Enabled = false;
                return (p.Index, row);
            })));
        _syncingParams = false;
        Headers.ReplaceAll(item.Headers.Select(KeyValueViewModel.From));
        BodyMode = item.Body.Mode;
        BodyRaw = item.Body.Raw ?? "";
        GraphQLVariables = item.Body.GraphQLVariables ?? "";
        ContentType = item.Body.ContentType ?? "";
        Form.ReplaceAll(item.Body.Form.Select(KeyValueViewModel.From));
        FilePath = item.Body.FilePath ?? "";
        Auth.Load(item.Auth);
        Scripts.Load(_item, item.Scripts);
        Description = item.Description ?? "";
        FillSettings(item.Settings);
        var selected = SelectedExample is null ? 0 : Examples.IndexOf(SelectedExample);
        Examples.ReplaceAll(item.Examples.Select(ExampleViewModel.From));
        SelectedExample = selected >= 0 && selected < Examples.Count ? Examples[selected] : Examples.FirstOrDefault();

        var ws = item.WebSocket ?? new();
        WsMessages.ReplaceAll(ws.Messages.Select(m => new TextItemViewModel { Text = m }));
        Subprotocols = string.Join(", ", ws.Subprotocols);

        var grpc = item.Grpc ?? new();
        GrpcService = grpc.Service;
        GrpcMethod = grpc.Method;
        UseReflection = grpc.UseReflection;
        Plaintext = grpc.Plaintext;
        GrpcMessage = grpc.Message;
        SkipTlsVerify = grpc.SkipTlsVerify;
        GrpcTimeoutSeconds = grpc.TimeoutSeconds ?? DefaultGrpcTimeout;
        ProtoFiles.ReplaceAll(grpc.ProtoFiles.Select(p => new TextItemViewModel { Text = p }));
        ImportPaths.ReplaceAll((grpc.ImportPaths ?? []).Select(p => new TextItemViewModel { Text = p }));
    }

    public override object Item => _item;
    public RequestItem ItemModel => _item;

    protected override void RecreateItem() => _item = Owner.Recreate(_item);

    // NOTE: inherited steps refresh when a folder or collection changes; moving this request itself to another folder
    // shows the new parents' steps after the tab reloads. Refresh on own moves too if that proves confusing.
    protected override void OnOtherChange(WorkspaceChanged m)
    {
        if (m.Item is Folder || m.Kind == ChangeKind.Reloaded) Scripts.RefreshInherited(_item);
    }

    public static string[] Methods { get; } = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "TRACE"];
    public static BodyMode[] BodyModes { get; } = Enum.GetValues<BodyMode>();

    public RequestKind Kind { get; }
    public bool IsHttpLike => Kind is RequestKind.Http or RequestKind.GraphQL;

    [ObservableProperty] public partial string Method { get; set; } = "GET";
    [ObservableProperty] public partial string Url { get; set; } = "";
    public TrackedCollection<KeyValueViewModel> Params { get; } = [];
    public TrackedCollection<KeyValueViewModel> Headers { get; } = [];

    [ObservableProperty] public partial BodyMode BodyMode { get; set; }
    [ObservableProperty] public partial string BodyRaw { get; set; } = "";
    [ObservableProperty] public partial string GraphQLVariables { get; set; } = "";
    [ObservableProperty] public partial string ContentType { get; set; } = "";
    [ObservableProperty] public partial string FilePath { get; set; } = "";
    public TrackedCollection<KeyValueViewModel> Form { get; } = [];

    public AuthViewModel Auth { get; }
    public ScriptsViewModel Scripts { get; }
    [ObservableProperty] public partial string Description { get; set; } = "";

    public TrackedCollection<ExampleViewModel> Examples { get; } = [];
    [ObservableProperty] public partial ExampleViewModel? SelectedExample { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    public partial bool IsSending { get; set; }
    [ObservableProperty] public partial ResponseViewModel? Response { get; set; }

    // WebSocket
    public TrackedCollection<TextItemViewModel> WsMessages { get; } = [];
    [ObservableProperty] public partial string Subprotocols { get; set; } = "";
    [ObservableProperty] public partial string Composer { get; set; } = "";
    /// <summary>Sent/received frames: "time  direction  text".</summary>
    public ObservableCollection<string> WsLog { get; } = [];

    // gRPC
    [ObservableProperty] public partial string GrpcService { get; set; } = "";
    [ObservableProperty] public partial string GrpcMethod { get; set; } = "";
    [ObservableProperty] public partial bool UseReflection { get; set; }
    [ObservableProperty] public partial bool Plaintext { get; set; }
    [ObservableProperty] public partial string GrpcMessage { get; set; } = "{}";
    [ObservableProperty] public partial bool SkipTlsVerify { get; set; }
    public TrackedCollection<TextItemViewModel> ProtoFiles { get; } = [];
    /// <summary>Extra directories .proto imports resolve against.</summary>
    public TrackedCollection<TextItemViewModel> ImportPaths { get; } = [];

    // ---- Params <-> URL ----
    // The URL holds the enabled params; disabled ones live only in the grid and in RequestItem.DisabledParams, each with its
    // position in the grid, so a rebuild or reload puts it back in place.

    partial void OnUrlChanged(string value)
    {
        if (_syncingParams) return;
        _syncingParams = true;
        // Per keystroke: update rows in place when the shape is unchanged (no grid row churn); rebuild only when it isn't.
        var parsed = QueryString.Parse(value);
        var enabled = Params.Where(p => p.Enabled).ToList();
        if (parsed.Count == enabled.Count)
        {
            for (var i = 0; i < parsed.Count; i++) (enabled[i].Key, enabled[i].Value) = parsed[i];
        }
        else
        {
            var disabled = Params.Select((p, i) => ((int?)i, p)).Where(d => !d.p.Enabled).ToList();
            Params.ReplaceAll(KeyValue.Interleave(parsed.Select(p => new KeyValueViewModel { Key = p.Key, Value = p.Value }), disabled));
        }
        _syncingParams = false;
    }

    void OnParamsChanged(object? sender, EventArgs e)
    {
        MarkDirty();
        if (_syncingParams) return;
        _syncingParams = true;
        Url = QueryString.Build(Url, Params.Where(p => p.Enabled).Select(p => (p.Key, p.Value)));
        _syncingParams = false;
    }

    // ---- Model mapping ----

    /// <summary>Disabled params with their index among the params that are kept (empty rows are dropped, keyless ones aren't in the URL).</summary>
    List<KeyValue>? DisabledParamsModel()
    {
        List<KeyValue> off = [];
        var index = 0;
        foreach (var p in Params)
        {
            if (p.Enabled) { if (p.Key.Length > 0) index++; continue; }
            if (p.Key.Length == 0 && p.Value.Length == 0) continue;
            var kv = p.ToModel();
            kv.Index = index++;
            off.Add(kv);
        }
        return off.Count > 0 ? off : null;
    }

    /// <summary>A detached copy of the request as currently edited (same Id/Parent, so variables and auth resolve).</summary>
    public RequestItem BuildRequest()
    {
        var r = new RequestItem
        {
            Id = _item.Id, Name = _item.Name, Seq = _item.Seq, Parent = _item.Parent, Path = _item.Path,
            Kind = Kind, Method = Method.Trim().ToUpperInvariant(), Url = Url.Trim(),
            DisabledParams = DisabledParamsModel(),
            Description = Description.Length == 0 ? null : Description,
            Headers = KeyValues.ToModel(Headers),
            Body = new RequestBody
            {
                Mode = BodyMode,
                Raw = BodyRaw.Length == 0 ? null : BodyRaw,
                GraphQLVariables = GraphQLVariables.Length == 0 ? null : GraphQLVariables,
                ContentType = ContentType.Length == 0 ? null : ContentType,
                Form = KeyValues.ToModel(Form),
                FilePath = FilePath.Length == 0 ? null : FilePath,
            },
            Auth = Auth.ToModel(),
            Scripts = Scripts.ToModel(),
            Examples = [.. Examples.Select(e => e.ToModel())],
            Settings = SettingsModel(),
        };
        if (Kind == RequestKind.WebSocket)
            r.WebSocket = new WebSocketSettings
            {
                Messages = [.. WsMessages.Select(m => m.Text)],
                Subprotocols = [.. Subprotocols.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
            };
        if (Kind == RequestKind.Grpc)
            r.Grpc = new GrpcSettings
            {
                Service = GrpcService.Trim(), Method = GrpcMethod.Trim(), UseReflection = UseReflection,
                Plaintext = Plaintext, Message = GrpcMessage, ProtoFiles = [.. ProtoFiles.Select(p => p.Text)],
                ImportPaths = ImportPaths.Count == 0 ? null : [.. ImportPaths.Select(p => p.Text)],
                TimeoutSeconds = GrpcTimeoutSeconds == DefaultGrpcTimeout ? null : Math.Max(0, GrpcTimeoutSeconds),
                SkipTlsVerify = SkipTlsVerify,
            };
        return r;
    }

    protected override object SnapshotModel() => BuildRequest();

    protected override void SaveCore()
    {
        CopyInto(BuildRequest(), _item);
        Owner.Store.Save(_item);
    }

    // ---- Send ----

    [RelayCommand]
    Task Send() => SendCoreAsync(null);

    /// <summary>Sends with the active environment, or with <paramref name="env"/> when given. Returns the run (secrets masked), or
    /// null when nothing was sent (not HTTP-like, already sending); a send that failed is a result with an Error and no Response.</summary>
    internal async Task<RunResult?> SendCoreAsync(EnvironmentModel? env)
    {
        // WebSocket and gRPC tabs have their own Connect / Invoke paths (RequestTabViewModel.Sessions.cs).
        if (!IsHttpLike || IsSending) return null;
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request, env);
        var before = new Dictionary<string, string>(vars.Environment);
        using var cts = _cts = new CancellationTokenSource();
        IsSending = true;
        try
        {
            // Run and shape the response (pretty-print, editor documents) on the pool; only the swap happens here.
            var ui = Thread.CurrentThread;
            var (response, result, t) = await Task.Run(async () =>
            {
                var result = await Owner.Runner.RunAsync(request, vars, cts.Token);
                var received = Perf.Now;
                // Secret {{$prompt}} answers never reach the console panel, the shown URL or the history.
                if (Owner.HasSecretAnswers) result = result with
                {
                    Console = [.. result.Console.Select(Owner.MaskSecrets)],
                    Error = result.Error is { } e ? Owner.MaskSecrets(e) : null,
                    Response = result.Response is { RequestUrl: { } u } r ? r with { RequestUrl = Owner.MaskSecrets(u) } : result.Response,
                };
                return (new ResponseViewModel(result, ui), result, received);
            }, cts.Token);
            Response = response;
            var resolvedUrl = Owner.MaskSecrets(result.Response?.RequestUrl ?? vars.Resolve(request.Url)); // the URL as sent, not a second resolution
            Response.OnSent(request, resolvedUrl, result);
            _ = Perf.Rendered("response received → rendered", t);
            return result;
        }
        catch (OperationCanceledException)
        {
            Response = ResponseViewModel.FromError("Request cancelled.");
            return new RunResult(request, null, [], [], "Request cancelled.");
        }
        catch (Exception ex)
        {
            Response = ResponseViewModel.FromError(ex.Message);
            return new RunResult(request, null, [], [], ex.Message);
        }
        finally
        {
            IsSending = false;
            _cts = null;
            // NOTE: "Send with environment" uses a non-active environment; script changes to it are not persisted.
            if (env is null) Owner.PersistEnvironmentChanges(vars, before);
            Owner.SaveCookies();
            Owner.SessionChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(IsSending))] void Cancel() => _cts?.Cancel();

    // ---- Body ----

    [RelayCommand]
    void Beautify()
    {
        if (BodyMode == BodyMode.GraphQL) GraphQLVariables = PrettyJson(GraphQLVariables) ?? GraphQLVariables;
        else BodyRaw = PrettyJson(BodyRaw) ?? BodyRaw;
    }

    [RelayCommand]
    void Minify()
    {
        if (BodyMode == BodyMode.GraphQL) GraphQLVariables = MinifyJson(GraphQLVariables) ?? GraphQLVariables;
        else BodyRaw = MinifyJson(BodyRaw) ?? BodyRaw;
    }

    static readonly JsonWriterOptions Indented = new()
    {
        Indented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static readonly JsonWriterOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Indented JSON, or null if <paramref name="text"/> isn't valid JSON (e.g. contains unquoted {{vars}}).</summary>
    public static string? PrettyJson(string text) => Rewrite(text, Indented);

    /// <summary>JSON without whitespace, or null if <paramref name="text"/> isn't valid JSON.</summary>
    public static string? MinifyJson(string text) => Rewrite(text, Compact);

    static string? Rewrite(string text, JsonWriterOptions options)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            // JsonDocument (pooled, no DOM of nodes) is several times cheaper than JsonNode on multi-MB bodies.
            using var doc = JsonDocument.Parse(text);
            var buffer = new System.Buffers.ArrayBufferWriter<byte>(text.Length * 2);
            using (var writer = new Utf8JsonWriter(buffer, options)) doc.WriteTo(writer);
            return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException) { return null; }
    }

    [RelayCommand]
    async Task BrowseBinary()
    {
        if (await Ui.PickOpenFileAsync("Choose body file") is { } file) FilePath = file;
    }

    // ---- Examples ----

    [RelayCommand]
    void AddExample()
    {
        var e = new ExampleViewModel { Name = "New Example" };
        Examples.Add(e);
        SelectedExample = e;
    }

    [RelayCommand]
    void RemoveExample(ExampleViewModel? e)
    {
        if (e is null) return;
        var at = Examples.IndexOf(e);
        Examples.Remove(e);
        SelectedExample = Examples.Count == 0 ? null : Examples[Math.Min(at, Examples.Count - 1)];
    }

    /// <summary>A copy right after the original, selected.</summary>
    [RelayCommand]
    void DuplicateExample(ExampleViewModel? e)
    {
        if (e is null) return;
        var copy = ExampleViewModel.From(e.ToModel());
        copy.Name = e.Name + " copy";
        Examples.Insert(Examples.IndexOf(e) + 1, copy);
        SelectedExample = copy;
    }

    [RelayCommand]
    void SaveResponseAsExample()
    {
        if (Response?.Data is not { } data) return;
        var e = new ExampleViewModel
        {
            Name = $"{data.StatusCode} {data.ReasonPhrase}".Trim(),
            Status = data.StatusCode,
            Body = data.BodyText,
        };
        e.Headers.ReplaceAll(data.Headers.Select(h => new KeyValueViewModel { Key = h.Key, Value = h.Value }));
        Examples.Add(e);
        SelectedExample = e;
    }

    // ---- WebSocket ----

    [RelayCommand]
    void SaveMessage()
    {
        if (Composer.Length > 0) WsMessages.Add(new TextItemViewModel { Text = Composer });
    }

    [RelayCommand] void UseMessage(TextItemViewModel? m) => Composer = m?.Text ?? Composer;
    [RelayCommand] void RemoveMessage(TextItemViewModel? m) { if (m is not null) WsMessages.Remove(m); }

    // ---- gRPC ----

    /// <summary>Picks .proto files, switches the request to them and loads the methods.</summary>
    [RelayCommand]
    async Task AddProtoFile()
    {
        var files = await Ui.PickOpenFilesAsync("Add .proto files", "Protocol Buffers (*.proto)|*.proto|All files|*.*");
        foreach (var f in files)
            if (WorkspacePath(f) is var p && !ProtoFiles.Any(x => x.Text == p)) ProtoFiles.Add(new TextItemViewModel { Text = p });
        if (files.Count == 0) return;
        UseReflection = false;
        await LoadSchemaAsync();
    }

    [RelayCommand] void RemoveProtoFile(TextItemViewModel? p) { if (p is not null) ProtoFiles.Remove(p); }

    [RelayCommand]
    async Task AddImportPath()
    {
        if (await Ui.PickFolderAsync("Add a .proto import path") is { } dir && WorkspacePath(dir) is var p && !ImportPaths.Any(x => x.Text == p))
            ImportPaths.Add(new TextItemViewModel { Text = p });
    }

    [RelayCommand] void RemoveImportPath(TextItemViewModel? p) { if (p is not null) ImportPaths.Remove(p); }

    /// <summary>Paths inside the workspace stay relative so the workspace stays portable.</summary>
    string WorkspacePath(string path)
    {
        var rel = System.IO.Path.GetRelativePath(Owner.Workspace.Root, path);
        return rel.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(rel) ? path : rel;
    }
}

public sealed partial class TextItemViewModel : ObservableObject
{
    [ObservableProperty] public partial string Text { get; set; } = "";
}

public sealed partial class ExampleViewModel : ObservableObject
{
    public ExampleViewModel() => Headers.Changed += (_, _) =>
    {
        OnPropertyChanged(nameof(Headers));
        OnPropertyChanged(nameof(BodySyntax));
    };

    [ObservableProperty] public partial string Name { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial int Status { get; set; } = 200;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BodySize))]
    public partial string Body { get; set; } = "";

    public TrackedCollection<KeyValueViewModel> Headers { get; } = [];

    /// <summary>Pretty-prints the body when it is JSON.</summary>
    [RelayCommand]
    void Beautify()
    {
        if (RequestTabViewModel.PrettyJson(Body) is { } pretty) Body = pretty;
    }

    /// <summary>"404 Not Found" (the code alone when it has no standard reason).</summary>
    public string StatusText => Enum.IsDefined((System.Net.HttpStatusCode)Status)
        ? $"{Status} {Words(((System.Net.HttpStatusCode)Status).ToString())}" : Status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"NotFound" → "Not Found".</summary>
    static string Words(string name) => System.Text.RegularExpressions.Regex.Replace(name, "(?<=[a-z])(?=[A-Z])", " ");

    public string BodySize => Body.Length == 0 ? "Empty" : Body.Length < 1024 ? $"{Body.Length} chars" : $"{Body.Length / 1024.0:0.#} K chars";

    /// <summary>Highlighting from the example's Content-Type header; JSON when there is none.</summary>
    public string BodySyntax
    {
        get
        {
            var type = Headers.FirstOrDefault(h => h.Enabled && h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value ?? "application/json";
            return type.Contains("json", StringComparison.OrdinalIgnoreCase) ? "Json"
                : type.Contains("html", StringComparison.OrdinalIgnoreCase) ? "HTML"
                : type.Contains("xml", StringComparison.OrdinalIgnoreCase) ? "XML"
                : type.Contains("javascript", StringComparison.OrdinalIgnoreCase) ? "JavaScript" : "";
        }
    }

    public static ExampleViewModel From(ResponseExample e)
    {
        var vm = new ExampleViewModel { Name = e.Name, Status = e.Status, Body = e.Body ?? "" };
        vm.Headers.ReplaceAll(e.Headers.Select(KeyValueViewModel.From));
        return vm;
    }

    public ResponseExample ToModel() =>
        new() { Name = Name, Status = Status, Body = Body.Length == 0 ? null : Body, Headers = KeyValues.ToModel(Headers) };
}
