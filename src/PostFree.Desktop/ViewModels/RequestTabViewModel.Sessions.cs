using System.Globalization;
using System.Net.WebSockets;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Grpc;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Live WebSocket and gRPC sessions of a request tab. Both end when the tab closes (<see cref="OnClosed"/>).</summary>
public sealed partial class RequestTabViewModel
{
    readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public override void OnClosed()
    {
        base.OnClosed();
        _cts?.Cancel();
        _grpcCts?.Cancel();
        if (_ws is { } ws) _ = ws.DisposeAsync();
        _ws = null;
        IsConnected = false;
    }

    /// <summary>Ctrl+Enter: send (Http/GraphQL), connect or send the composer (WebSocket), invoke or send on the open stream (gRPC).</summary>
    [RelayCommand]
    public void ExecutePrimary()
    {
        System.Windows.Input.ICommand command = Kind switch
        {
            RequestKind.WebSocket => IsConnected ? SendWsCommand : ConnectCommand,
            RequestKind.Grpc => IsStreamOpen ? SendGrpcCommand : InvokeGrpcCommand,
            _ => SendCommand,
        };
        if (command.CanExecute(null)) command.Execute(null);
    }

    static string Stamp(DateTimeOffset t) => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    // ---- WebSocket ----

    WebSocketSession? _ws;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(SendWsCommand), nameof(SendSavedCommand))]
    public partial bool IsConnected { get; private set; }

    [ObservableProperty] public partial string WsState { get; private set; } = "Disconnected";

    bool CanConnect => !IsConnected;

    [RelayCommand(CanExecute = nameof(CanConnect), IncludeCancelCommand = true)]
    async Task Connect(CancellationToken ct)
    {
        var request = BuildRequest();
        var session = new WebSocketSession();
        // Raised on a background thread.
        session.Message += m => _dispatcher.BeginInvoke(() => OnWsMessage(session, m));
        WsState = "Connecting…";
        try
        {
            await session.ConnectAsync(request, Owner.CreateVariableContext(request), ct);
            _ws = session;
            IsConnected = true;
            WsState = "Connected";
            WsLog.Add($"{Stamp(DateTimeOffset.Now)}  ●  Connected to {request.Url}");
        }
        catch (Exception ex) when (ex is WebSocketException or UriFormatException or ArgumentException or InvalidOperationException or OperationCanceledException)
        {
            await session.DisposeAsync();
            WsState = "Disconnected";
            WsLog.Add($"{Stamp(DateTimeOffset.Now)}  !  {(ex is OperationCanceledException ? "Connect cancelled." : ex.Message)}");
        }
    }

    void OnWsMessage(WebSocketSession session, WsMessage m)
    {
        var arrow = m.Direction switch { WsDirection.Sent => "→", WsDirection.Received => "←", _ => "✕" };
        WsLog.Add($"{Stamp(m.Timestamp)}  {arrow}  {(m.Direction == WsDirection.Closed ? "Closed " + m.Text : m.Text)}");
        if (m.Direction == WsDirection.Closed && _ws == session) EndWs();
    }

    void EndWs()
    {
        if (_ws is { } ws) _ = ws.DisposeAsync();
        _ws = null;
        IsConnected = false;
        WsState = "Disconnected";
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    async Task Disconnect()
    {
        if (_ws is not { } session) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await session.CloseAsync(timeout.Token); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        if (_ws == session) EndWs(); // normally the Closed message already did this
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    Task SendWs()
    {
        Remember(Composer);
        return SendWsTextAsync(Composer);
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    Task SendSaved(TextItemViewModel? message) => message is null ? Task.CompletedTask : SendWsTextAsync(message.Text);

    async Task SendWsTextAsync(string text)
    {
        if (_ws is not { } session) return;
        try { await session.SendAsync(Owner.CreateVariableContext(_item).Resolve(text)); }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException)
        {
            WsLog.Add($"{Stamp(DateTimeOffset.Now)}  !  {ex.Message}");
        }
    }

    // ---- gRPC ----

    GrpcSchema? _schema;
    string _schemaKey = "";
    string? _template;
    GrpcSession? _grpc;
    CancellationTokenSource? _grpcCts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InvokeGrpcCommand), nameof(CancelGrpcCommand))]
    public partial bool IsInvoking { get; private set; }

    /// <summary>Client / bidi stream started and waiting for Send / Complete.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendGrpcCommand), nameof(CompleteGrpcCommand))]
    public partial bool IsStreamOpen { get; private set; }

    [ObservableProperty] public partial string GrpcStatus { get; private set; } = "";

    /// <summary>Deadline for unary and server-streaming calls; 0 = none. Client/bidi streams stay open until completed.</summary>
    [ObservableProperty] public partial int GrpcTimeoutSeconds { get; set; } = 30;
    [ObservableProperty] public partial string GrpcMethodKind { get; private set; } = "";
    [ObservableProperty] public partial GrpcResult? LastGrpcResult { get; private set; }

    /// <summary>What the cached schema depends on.</summary>
    string SchemaKey() => string.Join('|', Url, UseReflection, Plaintext, string.Join(';', ProtoFiles.Select(p => p.Text)));

    async Task<GrpcSchema> EnsureSchemaAsync(RequestItem request, VariableContext vars, CancellationToken ct)
    {
        var key = SchemaKey();
        if (_schema is not null && key == _schemaKey) return _schema;
        var schema = await Task.Run(() => GrpcSchema.LoadAsync(request, vars, Owner.Workspace.Root, ct), ct);
        (_schema, _schemaKey) = (schema, key);

        // Refilling an editable ComboBox's items can clear its text: keep the user's picks.
        var (service, method) = (GrpcService, GrpcMethod);
        GrpcServices.Clear();
        foreach (var s in schema.Services) GrpcServices.Add(s.FullName);
        GrpcService = GrpcServices.Contains(service) ? service : GrpcServices.FirstOrDefault() ?? service;
        FillMethods(method);
        return schema;
    }

    partial void OnGrpcServiceChanged(string value) => FillMethods(GrpcMethod);

    void FillMethods(string keep)
    {
        if (_schema is null) return;
        GrpcMethods.Clear();
        foreach (var m in _schema.Services.FirstOrDefault(s => s.FullName == GrpcService)?.Methods ?? []) GrpcMethods.Add(m.Name);
        GrpcMethod = GrpcMethods.Contains(keep) ? keep : GrpcMethods.FirstOrDefault() ?? keep;
        OnGrpcMethodChanged(GrpcMethod);
    }

    partial void OnGrpcMethodChanged(string value)
    {
        var md = _schema?.Services.FirstOrDefault(s => s.FullName == GrpcService)?.FindMethodByName(value);
        GrpcMethodKind = md is null ? "" : (md.IsClientStreaming, md.IsServerStreaming) switch
        {
            (false, false) => "Unary",
            (false, true) => "Server streaming",
            (true, false) => "Client streaming",
            (true, true) => "Bidirectional streaming",
        };
        if (md is null) return;
        // Pre-fill only an empty editor, or one still showing the previous template.
        var template = _schema!.Template(GrpcService, value);
        if (GrpcMessage.Trim() is "" or "{}" || GrpcMessage == _template) GrpcMessage = template;
        _template = template;
    }

    [RelayCommand]
    async Task LoadSchema()
    {
        if (!UseReflection && ProtoFiles.Count == 0)
        {
            AddProtoFile();
            if (ProtoFiles.Count == 0) return;
        }
        var request = BuildRequest();
        _schemaKey = ""; // explicit reload
        GrpcStatus = "Loading schema…";
        try
        {
            var schema = await EnsureSchemaAsync(request, Owner.CreateVariableContext(request), CancellationToken.None);
            GrpcStatus = $"Schema loaded: {schema.Services.Count} service(s).";
        }
        catch (Exception ex)
        {
            GrpcStatus = "Could not load schema: " + ex.Message;
        }
    }

    bool CanInvoke => !IsInvoking;

    /// <summary>Unary / server streaming run to completion, streaming the log live. Client / bidi streams stay open for Send / Complete.</summary>
    [RelayCommand(CanExecute = nameof(CanInvoke))]
    async Task InvokeGrpc()
    {
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request);
        Remember(GrpcMessage);
        using var cts = _grpcCts = new CancellationTokenSource();
        IsInvoking = true;
        GrpcLog.Clear();
        LastGrpcResult = null;
        GrpcStatus = "Calling…";
        try
        {
            var schema = await EnsureSchemaAsync(request, vars, cts.Token);
            var md = schema.FindMethod(vars.Resolve(request.Grpc!.Service), vars.Resolve(request.Grpc.Method));
            // Streams start empty; the composer's message goes out with Send.
            if (md.IsClientStreaming) request.Grpc.Message = "";
            else GrpcLog.Add($"{Stamp(DateTimeOffset.Now)}  →  {vars.Resolve(request.Grpc.Message)}");

            TimeSpan? deadline = md.IsClientStreaming || GrpcTimeoutSeconds <= 0 ? null : TimeSpan.FromSeconds(GrpcTimeoutSeconds);
            await using var session = _grpc = await Task.Run(() => GrpcSession.StartAsync(schema, request, vars, deadline, cts.Token), cts.Token);
            IsStreamOpen = md.IsClientStreaming;
            if (IsStreamOpen) GrpcStatus = "Stream open: Send messages, then Complete.";
            await foreach (var m in session.ReadAllAsync(cts.Token)) GrpcLog.Add($"{Stamp(m.Time)}  ←  {m.Json}");
            IsStreamOpen = false;
            var result = await session.ResultAsync(cts.Token);
            LastGrpcResult = result;
            GrpcStatus = $"{result.Status}{(result.Detail.Length > 0 ? ": " + result.Detail : "")} · "
                + result.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
        }
        catch (OperationCanceledException)
        {
            GrpcStatus = "Cancelled.";
        }
        catch (Exception ex)
        {
            GrpcStatus = "Error: " + ex.Message;
        }
        finally
        {
            _grpc = null;
            _grpcCts = null;
            IsStreamOpen = false;
            IsInvoking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsStreamOpen))]
    async Task SendGrpc()
    {
        if (_grpc is not { } session) return;
        Remember(GrpcMessage);
        var json = Owner.CreateVariableContext(_item).Resolve(GrpcMessage);
        try
        {
            await session.SendAsync(json, _grpcCts?.Token ?? default);
            GrpcLog.Add($"{Stamp(DateTimeOffset.Now)}  →  {json}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GrpcLog.Add($"{Stamp(DateTimeOffset.Now)}  !  {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(IsStreamOpen))]
    async Task CompleteGrpc()
    {
        if (_grpc is not { } session) return;
        IsStreamOpen = false;
        try { await session.CompleteAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GrpcLog.Add($"{Stamp(DateTimeOffset.Now)}  !  {ex.Message}");
        }
    }

    [RelayCommand(CanExecute = nameof(IsInvoking))]
    void CancelGrpc() => _grpcCts?.Cancel();
}
