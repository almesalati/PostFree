using System.Globalization;
using System.Net.WebSockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Live WebSocket and gRPC sessions of a request tab (gRPC: RequestTabViewModel.Grpc.cs). Both end when the tab closes (<see cref="OnClosed"/>).</summary>
public sealed partial class RequestTabViewModel
{
    public override void OnClosed()
    {
        base.OnClosed();
        _cts?.Cancel();
        _grpcCts?.Cancel();
        _grpcValidateCts?.Cancel();
        if (_ws is { } ws) _ = ws.DisposeAsync();
        _ws = null;
        IsConnected = false;
        SseConnectCommand.Cancel();
        EndSse();
        SioConnectCommand.Cancel();
        EndSio();
        MqttConnectCommand.Cancel();
        EndMqtt();
    }

    /// <summary>Ctrl+Enter: send (Http/GraphQL), connect or send the composer (WebSocket), invoke or send on the open stream (gRPC),
    /// connect (Sse), connect or emit the composer (Socket.IO).</summary>
    [RelayCommand]
    public void ExecutePrimary()
    {
        ICommand command = Kind switch
        {
            RequestKind.WebSocket => IsConnected ? SendWsCommand : ConnectCommand,
            RequestKind.Grpc => IsStreamOpen ? SendGrpcCommand : InvokeGrpcCommand,
            RequestKind.Sse => SseConnectCommand,
            RequestKind.SocketIo => IsSioConnected ? SioEmitCommand : SioConnectCommand,
            RequestKind.Mqtt => IsMqttConnected ? MqttPublishCommand : MqttConnectCommand,
            _ => SendCommand,
        };
        if (command.CanExecute(null)) command.Execute(null);
    }

    /// <summary>Esc in the request view: cancel the running send (Http/GraphQL) or the SSE / Socket.IO connect. Unhandled otherwise
    /// (key bindings ask CanExecute on each key press).</summary>
    [RelayCommand(CanExecute = nameof(CanCancelPrimary))]
    void CancelPrimary()
    {
        if (IsSending) CancelCommand.Execute(null);
        else
        {
            SseConnectCommand.Cancel();
            SioConnectCommand.Cancel();
        }
    }

    bool CanCancelPrimary => IsSending || SseConnectCommand.IsRunning || SioConnectCommand.IsRunning;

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
        var vars = Owner.CreateVariableContext(request);
        if (!await Owner.FillPromptsAsync(vars, request.Name, Prompts.Find(request), ct))
        {
            WsLog.Add($"{Stamp(DateTimeOffset.Now)}  !  Connect cancelled.");
            return;
        }
        var session = new WebSocketSession(Owner.Engine.Options);
        // Raised on a background thread.
        session.Message += m => Ui.Post(() => OnWsMessage(session, m));
        WsState = "Connecting…";
        try
        {
            await session.ConnectAsync(request, vars, ct);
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
        WsLog.Add($"{Stamp(m.Timestamp)}  {arrow}  {Owner.MaskSecrets(m.Direction == WsDirection.Closed ? "Closed " + m.Text : m.Text)}");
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
        var vars = Owner.CreateVariableContext(_item);
        if (!await Owner.FillPromptsAsync(vars, _item.Name, Prompts.Find(text))) return;
        try { await session.SendAsync(vars.Resolve(text)); }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException)
        {
            WsLog.Add($"{Stamp(DateTimeOffset.Now)}  !  {ex.Message}");
        }
    }
}
