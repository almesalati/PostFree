using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Google.Protobuf.Reflection;
using Grpc.Core;
using PostFree.Core.Grpc;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>gRPC tab: method picker over the loaded schema, message template / validation / field docs, the call and its timeline.</summary>
public sealed partial class RequestTabViewModel
{
    const int DefaultGrpcTimeout = 30;

    GrpcSchema? _schema;
    string _schemaKey = "";
    string? _template;
    // The method the editor's message is for, and each method's message from earlier in this tab, so switching methods swaps
    // the message instead of leaving one written for another method's type (which only shows "unknown field" errors).
    string? _messageFor;
    string? _messageType; // its input type's full name
    readonly Dictionary<string, string> _grpcMessages = [];
    GrpcSession? _grpc;
    CancellationTokenSource? _grpcCts;
    CancellationTokenSource? _grpcValidateCts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InvokeGrpcCommand), nameof(CancelGrpcCommand))]
    public partial bool IsInvoking { get; private set; }

    /// <summary>Client / bidi stream started and waiting for Send / End stream.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendGrpcCommand), nameof(CompleteGrpcCommand))]
    public partial bool IsStreamOpen { get; private set; }

    [ObservableProperty] public partial string GrpcStatus { get; private set; } = "";
    /// <summary>"OK 0", "NOT_FOUND 5"… of the last call; empty until one ends.</summary>
    [ObservableProperty] public partial string GrpcStatusCode { get; private set; } = "";
    [ObservableProperty] public partial bool IsGrpcOk { get; private set; }
    [ObservableProperty] public partial bool IsGrpcFailed { get; private set; }

    /// <summary>Deadline for unary and server-streaming calls; 0 = none. Client/bidi streams stay open until ended.</summary>
    [ObservableProperty] public partial int GrpcTimeoutSeconds { get; set; } = DefaultGrpcTimeout;
    /// <summary>"Unary", "Server stream", "Client stream", "Bidi stream"; empty until the schema knows the method.</summary>
    [ObservableProperty] public partial string GrpcMethodKind { get; private set; } = "";
    /// <summary>The method takes a request stream: Invoke opens it and the composer sends.</summary>
    [ObservableProperty] public partial bool IsClientStreamingMethod { get; private set; }
    /// <summary>Request message type of the picked method (completion, validation, field docs); null until the schema is loaded.</summary>
    [ObservableProperty] public partial MessageDescriptor? GrpcInputType { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<GrpcTypeDoc> GrpcFieldDocs { get; private set; } = [];
    [ObservableProperty] public partial GrpcResult? LastGrpcResult { get; private set; }

    /// <summary>Method picker rows: each service's header, then its methods matching <see cref="GrpcFilter"/>.</summary>
    public ObservableCollection<GrpcPickerRow> GrpcPicker { get; } = [];
    [ObservableProperty] public partial string GrpcFilter { get; set; } = "";
    [ObservableProperty] public partial bool IsLoadingSchema { get; private set; }
    /// <summary>Why the last reflection / .proto load failed, shown inline in the picker.</summary>
    [ObservableProperty] public partial string? GrpcSchemaError { get; private set; }

    /// <summary>Problems in the message ("path: problem"), checked as you type and before send.</summary>
    public ObservableCollection<string> GrpcErrors { get; } = [];
    /// <summary>Sent and received messages of the current / last call.</summary>
    public ObservableCollection<GrpcLogEntry> GrpcLog { get; } = [];

    /// <summary>Secret prompt answers never show in the message log in clear.</summary>
    void LogGrpc(GrpcLogEntry e) =>
        GrpcLog.Add(Owner.HasSecretAnswers && Owner.MaskSecrets(e.Text) is var t && t != e.Text ? e with { Text = t, Preview = GrpcLogEntry.OneLine(t) } : e);
    /// <summary>Next message for an open client / bidi stream.</summary>
    [ObservableProperty] public partial string GrpcComposer { get; set; } = "";

    /// <summary>"service / method" for the picker button; empty when nothing is picked.</summary>
    public string GrpcMethodPath => GrpcService.Length == 0 && GrpcMethod.Length == 0 ? "" : $"{GrpcService} / {GrpcMethod}";

    /// <summary>What the cached schema depends on.</summary>
    string SchemaKey() => string.Join('|', Url, UseReflection, Plaintext, SkipTlsVerify,
        string.Join(';', ProtoFiles.Select(p => p.Text)), string.Join(';', ImportPaths.Select(p => p.Text)));

    async Task<GrpcSchema> EnsureSchemaAsync(RequestItem request, VariableContext vars, CancellationToken ct)
    {
        var key = SchemaKey();
        if (_schema is not null && key == _schemaKey) return _schema;
        var schema = await Task.Run(() => GrpcSchema.LoadAsync(request, vars, Owner.Workspace.Root, ct, Owner.Engine.Options), ct);
        (_schema, _schemaKey) = (schema, key);
        GrpcSchemaError = null;
        FillPicker();
        // Keep the saved pick when the schema has it, otherwise take the first method.
        if (FindGrpcMethod() is null && schema.Services.SelectMany(s => s.Methods).FirstOrDefault() is { } first)
        {
            GrpcService = first.Service.FullName;
            GrpcMethod = first.Name;
        }
        else OnGrpcMethodPicked();
        return schema;
    }

    MethodDescriptor? FindGrpcMethod() => _schema?.Services.FirstOrDefault(s => s.FullName == GrpcService)?.FindMethodByName(GrpcMethod);

    static string KindLabel(MethodDescriptor m) => (m.IsClientStreaming, m.IsServerStreaming) switch
    {
        (false, false) => "Unary",
        (false, true) => "Server stream",
        (true, false) => "Client stream",
        (true, true) => "Bidi stream",
    };

    void FillPicker()
    {
        GrpcPicker.Clear();
        if (_schema is null) return;
        var q = GrpcFilter.Trim();
        foreach (var s in _schema.Services)
        {
            var methods = s.Methods.Where(m => q.Length == 0 || FuzzyMatch.Score(q, s.FullName + "/" + m.Name) >= 0).ToList();
            if (methods.Count == 0) continue;
            GrpcPicker.Add(new(s.FullName, null, ""));
            foreach (var m in methods) GrpcPicker.Add(new(s.FullName, m.Name, KindLabel(m)));
        }
    }

    partial void OnGrpcFilterChanged(string value) => FillPicker();
    partial void OnGrpcServiceChanged(string value) => OnGrpcMethodPicked();
    partial void OnGrpcMethodChanged(string value) => OnGrpcMethodPicked();
    partial void OnGrpcMessageChanged(string value) => QueueGrpcValidation();

    [RelayCommand]
    void PickGrpcMethod(GrpcPickerRow? row)
    {
        if (row?.Method is null) return;
        GrpcService = row.Service;
        GrpcMethod = row.Method;
    }

    void OnGrpcMethodPicked()
    {
        OnPropertyChanged(nameof(GrpcMethodPath));
        var md = FindGrpcMethod();
        GrpcMethodKind = md is null ? "" : KindLabel(md);
        IsClientStreamingMethod = md?.IsClientStreaming == true;
        GrpcInputType = md?.InputType;
        GrpcFieldDocs = md is null ? [] : GrpcTemplate.Describe(md.InputType);
        if (md is null)
        {
            GrpcErrors.Clear();
            return;
        }
        var template = GrpcTemplate.Skeleton(md.InputType);
        if (_messageFor is { } previous && previous != md.FullName)
        {
            // Another method: keep this message for when the user comes back, and show the new method's own (or its template;
            // the same input type keeps the message as it is).
            _grpcMessages[previous] = GrpcMessage;
            if (_grpcMessages.TryGetValue(md.FullName, out var kept)) GrpcMessage = kept;
            else if (_messageType != md.InputType.FullName) GrpcMessage = template;
        }
        // Pre-fill only an empty editor, or one still showing the previous template: the user's JSON stays.
        else if (GrpcMessage.Trim() is "" or "{}" || GrpcMessage == _template) GrpcMessage = template;
        (_template, _messageFor, _messageType) = (template, md.FullName, md.InputType.FullName);
        QueueGrpcValidation();
    }

    /// <summary>The message was loaded (open, revert, a teammate's change): it is the current method's, and earlier ones are gone.</summary>
    void ResetGrpcMessages()
    {
        _grpcMessages.Clear();
        var md = FindGrpcMethod();
        (_messageFor, _messageType) = (md?.FullName, md?.InputType.FullName);
    }

    [RelayCommand]
    void ResetGrpcTemplate()
    {
        if (GrpcInputType is { } type) GrpcMessage = _template = GrpcTemplate.Skeleton(type);
    }

    /// <summary>Validates the message (variables resolved) on the pool, 300 ms after the last edit.</summary>
    async void QueueGrpcValidation()
    {
        _grpcValidateCts?.Cancel();
        _grpcValidateCts = null;
        if (GrpcInputType is not { } type)
        {
            GrpcErrors.Clear();
            return;
        }
        using var cts = _grpcValidateCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(300, cts.Token);
            var json = Owner.CreateVariableContext(_item).Resolve(GrpcMessage);
            var errors = await Task.Run(() => GrpcTemplate.Validate(type, json), cts.Token);
            if (!cts.IsCancellationRequested) ShowGrpcErrors(errors);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_grpcValidateCts == cts) _grpcValidateCts = null;
        }
    }

    void ShowGrpcErrors(IReadOnlyList<string> errors)
    {
        GrpcErrors.Clear();
        foreach (var e in errors) GrpcErrors.Add(e);
    }

    /// <summary>Discovers the methods via server reflection.</summary>
    [RelayCommand]
    Task LoadFromReflection()
    {
        UseReflection = true;
        return LoadSchemaAsync();
    }

    /// <summary>Loads the methods from the request's .proto files.</summary>
    [RelayCommand]
    Task LoadFromProtos()
    {
        UseReflection = false;
        return LoadSchemaAsync();
    }

    /// <summary>Reloads from the current source (reflection or .proto files).</summary>
    [RelayCommand]
    Task LoadSchema() => LoadSchemaAsync();

    async Task LoadSchemaAsync()
    {
        if (!UseReflection && ProtoFiles.Count == 0)
        {
            GrpcSchemaError = "No .proto files yet: add one, or load from server reflection.";
            return;
        }
        var request = BuildRequest();
        _schemaKey = ""; // explicit reload
        IsLoadingSchema = true;
        GrpcSchemaError = null;
        try
        {
            var schema = await EnsureSchemaAsync(request, Owner.CreateVariableContext(request), CancellationToken.None);
            GrpcStatus = $"Loaded {schema.Services.Count} service(s) from {(UseReflection ? "server reflection" : "the .proto files")}.";
        }
        catch (Exception ex)
        {
            GrpcSchemaError = (UseReflection ? "Server reflection failed: " : "Could not load the .proto files: ") + GrpcErrorText(ex);
        }
        finally
        {
            IsLoadingSchema = false;
        }
    }

    static string GrpcErrorText(Exception ex) => ex is RpcException r ? $"{GrpcSession.StatusText(r.StatusCode)}: {r.Status.Detail}" : ex.Message;

    bool CanInvoke => !IsInvoking;

    /// <summary>Unary / server streaming run to completion, filling the timeline live. Client / bidi streams stay open for Send / End stream.</summary>
    [RelayCommand(CanExecute = nameof(CanInvoke))]
    async Task InvokeGrpc()
    {
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request);
        Remember(GrpcMessage);
        if (!await Owner.FillPromptsAsync(vars, request.Name, Prompts.Find(request)))
        {
            GrpcStatus = "Cancelled.";
            return;
        }
        using var cts = _grpcCts = new CancellationTokenSource();
        IsInvoking = true;
        GrpcLog.Clear();
        LastGrpcResult = null;
        (GrpcStatusCode, IsGrpcOk, IsGrpcFailed) = ("", false, false);
        GrpcStatus = "Calling…";
        try
        {
            var schema = await EnsureSchemaAsync(request, vars, cts.Token);
            var md = schema.FindMethod(vars.Resolve(request.Grpc!.Service), vars.Resolve(request.Grpc.Method));
            if (md.IsClientStreaming)
            {
                // Streams start empty; the editor's message seeds the composer.
                GrpcComposer = GrpcMessage;
                request.Grpc.Message = "";
            }
            else
            {
                var json = vars.Resolve(request.Grpc.Message);
                var errors = await Task.Run(() => GrpcTemplate.Validate(md.InputType, json), cts.Token);
                ShowGrpcErrors(errors);
                if (errors.Count > 0)
                {
                    GrpcStatus = $"Not sent: the message has {errors.Count} problem(s).";
                    return;
                }
            }

            // The request's own deadline wins (0 = none); unset, Core applies the global request timeout (Preferences).
            TimeSpan? deadline = md.IsClientStreaming || request.Grpc.TimeoutSeconds is not { } seconds || seconds <= 0 ? null : TimeSpan.FromSeconds(seconds);
            var options = Owner.Engine.Options;
            await using var session = _grpc = await Task.Run(() => GrpcSession.StartAsync(schema, request, vars, deadline, cts.Token, options), cts.Token);
            foreach (var m in session.Sent) LogGrpc(GrpcLogEntry.Message(m, sent: true));
            IsStreamOpen = md.IsClientStreaming;
            GrpcStatus = IsStreamOpen ? "Stream open: send messages, then End stream." : "Waiting for the response…";
            await foreach (var m in session.ReadAllAsync(cts.Token)) LogGrpc(GrpcLogEntry.Message(m, sent: false));
            IsStreamOpen = false;
            var result = await session.ResultAsync(cts.Token);
            LastGrpcResult = result;
            ShowGrpcStatus(result.Status, result.Detail);
            GrpcStatus = result.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + $" ms · {result.Messages.Count} received"
                + (result.Detail.Length > 0 ? " · " + result.Detail : "");
        }
        catch (OperationCanceledException)
        {
            ShowGrpcStatus(StatusCode.Cancelled, "");
            GrpcStatus = "Cancelled.";
        }
        catch (Exception ex)
        {
            if (ex is RpcException r) ShowGrpcStatus(r.StatusCode, r.Status.Detail);
            else LogGrpc(GrpcLogEntry.Note(ex.Message, error: true));
            GrpcStatus = "Error: " + (ex is RpcException rpc ? rpc.Status.Detail : ex.Message);
        }
        finally
        {
            _grpc = null;
            _grpcCts = null;
            IsStreamOpen = false;
            IsInvoking = false;
        }
    }

    void ShowGrpcStatus(StatusCode code, string detail)
    {
        GrpcStatusCode = GrpcSession.StatusText(code);
        (IsGrpcOk, IsGrpcFailed) = (code == StatusCode.OK, code != StatusCode.OK);
        LogGrpc(GrpcLogEntry.Note(GrpcStatusCode + (detail.Length > 0 ? ": " + detail : ""), error: code != StatusCode.OK));
    }

    /// <summary>Sends the composer's message on the open stream.</summary>
    [RelayCommand(CanExecute = nameof(IsStreamOpen))]
    async Task SendGrpc()
    {
        if (_grpc is not { } session) return;
        Remember(GrpcComposer);
        var vars = Owner.CreateVariableContext(_item);
        if (!await Owner.FillPromptsAsync(vars, _item.Name, Prompts.Find(GrpcComposer))) return;
        var json = vars.Resolve(GrpcComposer);
        var errors = await Task.Run(() => GrpcTemplate.Validate(session.Method.InputType, json));
        if (errors.Count > 0)
        {
            LogGrpc(GrpcLogEntry.Note("Not sent: " + string.Join("; ", errors), error: true));
            return;
        }
        try
        {
            LogGrpc(GrpcLogEntry.Message(await session.SendAsync(json, _grpcCts?.Token ?? default), sent: true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogGrpc(GrpcLogEntry.Note(GrpcErrorText(ex), error: true));
        }
    }

    /// <summary>Ends the request stream; the server's response and status follow.</summary>
    [RelayCommand(CanExecute = nameof(IsStreamOpen))]
    async Task CompleteGrpc()
    {
        if (_grpc is not { } session) return;
        IsStreamOpen = false;
        GrpcStatus = "Stream ended, waiting for the server…";
        try { await session.CompleteAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogGrpc(GrpcLogEntry.Note(GrpcErrorText(ex), error: true));
        }
    }

    [RelayCommand(CanExecute = nameof(IsInvoking))]
    void CancelGrpc() => _grpcCts?.Cancel();

    /// <summary>The call as a grpcurl command line (variables resolved, auth as metadata).</summary>
    [RelayCommand]
    Task CopyAsGrpcurl()
    {
        var request = BuildRequest();
        return Ui.CopyTextAsync(GrpcSession.Grpcurl(request, Owner.CreateVariableContext(request), Owner.Workspace.Root));
    }
}

/// <summary>A method picker row: a service header (<see cref="Method"/> null) or one of its methods with its streaming kind.</summary>
public sealed record GrpcPickerRow(string Service, string? Method, string Kind)
{
    public bool IsHeader => Method is null;
}

/// <summary>One timeline row: a sent / received message (time, size, JSON) or a status / error note.</summary>
public sealed record GrpcLogEntry(string Arrow, string Time, string Size, string Text, string Preview, bool IsError)
{
    public static GrpcLogEntry Message(GrpcMessage m, bool sent) =>
        new(sent ? "→" : "←", Stamp(m.Time), ResponseViewModel.FormatSize(m.Size), m.Json, OneLine(m.Json), false);

    public static GrpcLogEntry Note(string text, bool error) => new(error ? "✕" : "●", Stamp(DateTimeOffset.Now), "", text, OneLine(text), error);

    static string Stamp(DateTimeOffset t) => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>Whitespace collapsed, at most 160 characters: the collapsed row's preview.</summary>
    internal static string OneLine(string text)
    {
        var head = string.Join(' ', text[..Math.Min(text.Length, 400)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return head.Length > 160 ? head[..160] + "…" : head;
    }
}
