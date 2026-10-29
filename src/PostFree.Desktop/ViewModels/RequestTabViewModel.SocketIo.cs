using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Socket.IO tab: Connect opens a <see cref="SocketIoSession"/>; the composer emits an event with args (JSON or text), with or
/// without an ack. The log is the event list of the SSE tab (<see cref="SseEvents"/>, filter, detail, copy, clear): messages
/// arrive on a background thread and reach it in batches, one UI post per <see cref="SseFlushInterval"/>. The listeners filter
/// which received events are logged (Socket.IO delivers every event anyway).
/// </summary>
public sealed partial class RequestTabViewModel
{
    readonly ConcurrentQueue<(SocketIoMessage Message, SocketIoSession From)> _sioPending = new();
    SocketIoSession? _sio;
    int _sioFlushQueued;

    public bool IsSocketIo => Kind == RequestKind.SocketIo;

    /// <summary>Index 0: Engine.IO 4, index 1: Engine.IO 3 (<see cref="SocketIoSettings.EngineIo"/>).</summary>
    public static string[] SioVersions { get; } = ["v3 / v4 (Engine.IO 4)", "v2 (Engine.IO 3)"];

    // Saved with the request (SocketIoSettings).
    [ObservableProperty] public partial string SioNamespace { get; set; } = "";
    [ObservableProperty] public partial string SioPath { get; set; } = "/socket.io";
    [ObservableProperty] public partial int SioVersion { get; set; }
    [ObservableProperty] public partial string SioAuth { get; set; } = "";
    /// <summary>Applies to an open session too.</summary>
    [ObservableProperty] public partial bool SioReconnect { get; set; } = true;
    [ObservableProperty] public partial bool SioAllEvents { get; set; } = true;
    public TrackedCollection<SioListenerViewModel> SioListeners { get; } = [];
    [ObservableProperty] public partial string SioEvent { get; set; } = "message";
    public TrackedCollection<SioArgViewModel> SioArgs { get; } = [];
    [ObservableProperty] public partial bool SioAck { get; set; }

    /// <summary>The add-a-listener box (not saved).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddSioListenerCommand))]
    public partial string SioNewListener { get; set; } = "";

    partial void OnSioReconnectChanged(bool value)
    {
        if (_sio is { } session) session.Reconnect = value;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SioConnectCommand), nameof(SioDisconnectCommand), nameof(SioEmitCommand))]
    public partial bool IsSioConnected { get; private set; }

    [ObservableProperty] public partial string SioState { get; private set; } = "Disconnected";

    /// <summary>"Events (2)": the enabled listeners.</summary>
    public string SioEventsHeader => SioListeners.Count(l => l.Enabled && l.Event.Length > 0) is var n and > 0 ? $"Events ({n})" : "Events";

    void FillSocketIo(SocketIoSettings? s)
    {
        s ??= new();
        (SioNamespace, SioPath, SioVersion, SioAuth, SioReconnect, SioAllEvents) = (s.Namespace, s.Path, s.EngineIo == 3 ? 1 : 0, s.Auth ?? "", s.Reconnect, s.AllEvents);
        SioListeners.ReplaceAll(s.Listeners.Select(l => new SioListenerViewModel { Event = l.Event, Enabled = l.Enabled }));
        (SioEvent, SioAck) = (s.Emit.Event, s.Emit.Ack);
        SioArgs.ReplaceAll(s.Emit.Args.Select(a => new SioArgViewModel { Value = a.Value, Json = a.Json }));
    }

    SocketIoSettings SocketIoModel() => new()
    {
        Namespace = SioNamespace.Trim(), Path = SioPath.Trim(), EngineIo = SioVersion == 1 ? 3 : 4,
        Auth = string.IsNullOrWhiteSpace(SioAuth) ? null : SioAuth, Reconnect = SioReconnect, AllEvents = SioAllEvents,
        Listeners = [.. SioListeners.Where(l => l.Event.Length > 0).Select(l => new SocketIoListener { Event = l.Event, Enabled = l.Enabled })],
        Emit = new() { Event = SioEvent, Ack = SioAck, Args = [.. SioArgs.Select(a => new SocketIoArg { Value = a.Value, Json = a.Json })] },
    };

    bool CanSioConnect => IsSocketIo && !IsSioConnected;

    [RelayCommand(CanExecute = nameof(CanSioConnect), IncludeCancelCommand = true)]
    async Task SioConnect(CancellationToken ct)
    {
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request);
        if (!await Owner.FillPromptsAsync(vars, request.Name, Prompts.Find(request), ct))
        {
            AddSse([SseEntry.Note("Connect cancelled.", SseStatus.Closed)]);
            return;
        }
        var session = new SocketIoSession(Owner.Engine) { Reconnect = SioReconnect };
        session.Message += m => QueueSio(m, session); // a background thread
        SioState = "Connecting…";
        _sio = session; // current before the connect, so an early Closed note applies and closing the tab disposes it
        try
        {
            // Off the UI thread: the first connect may fetch an OAuth2 token.
            await Task.Run(() => session.ConnectAsync(request, vars, ct), ct);
            if (_sio != session) return; // already closed (server disconnect, tab closed): EndSio disposed it
            IsSioConnected = true;
            SioState = "Connected";
        }
        catch (Exception ex) when (ex is SocketIoException or WebSocketException or HttpRequestException or OperationCanceledException or IOException
            or UriFormatException or ArgumentException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            if (_sio == session) _sio = null;
            await session.DisposeAsync();
            SioState = "Disconnected";
            AddSse([SseEntry.Note(Owner.MaskSecrets(ex is OperationCanceledException ? "Connect cancelled." : ex.Message), SseStatus.Closed)]);
        }
    }

    [RelayCommand(CanExecute = nameof(IsSioConnected))]
    async Task SioDisconnect()
    {
        if (_sio is not { } session) return;
        await session.DisconnectAsync(); // queues the "Disconnected" note
        if (_sio == session) EndSio();
    }

    void EndSio()
    {
        if (_sio is { } session) _ = session.DisposeAsync();
        _sio = null;
        IsSioConnected = false;
        SioState = "Disconnected";
    }

    /// <summary>Ctrl+Enter while connected: emits the composer's event; {{variables}} and prompts are resolved now.</summary>
    [RelayCommand(CanExecute = nameof(IsSioConnected))]
    async Task SioEmit()
    {
        if (_sio is not { } session) return;
        var name = SioEvent.Trim();
        if (name.Length == 0)
        {
            AddSse([SseEntry.Note("Enter an event name to emit.", SseStatus.Open)]);
            return;
        }
        List<SocketIoArg> args = [.. SioArgs.Select(a => new SocketIoArg { Value = a.Value, Json = a.Json })];
        var vars = Owner.CreateVariableContext(_item);
        if (!await Owner.FillPromptsAsync(vars, _item.Name, Prompts.Find(string.Join('\n', args.Select(a => a.Value).Prepend(name))))) return;
        foreach (var a in args) a.Value = vars.Resolve(a.Value);
        try { await session.EmitAsync(vars.Resolve(name), args, SioAck); }
        catch (Exception ex) when (ex is JsonException or WebSocketException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            AddSse([SseEntry.Note(Owner.MaskSecrets(ex is JsonException ? "An argument marked JSON is not valid JSON: " + ex.Message : ex.Message), SseStatus.Open)]);
        }
    }

    [RelayCommand] void AddSioArg() => SioArgs.Add(new SioArgViewModel());
    [RelayCommand] void RemoveSioArg(SioArgViewModel? arg) { if (arg is not null) SioArgs.Remove(arg); }

    bool CanAddSioListener => SioNewListener.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanAddSioListener))]
    void AddSioListener()
    {
        var name = SioNewListener.Trim();
        if (!SioListeners.Any(l => l.Event == name)) SioListeners.Add(new SioListenerViewModel { Event = name });
        SioNewListener = "";
    }

    [RelayCommand] void RemoveSioListener(SioListenerViewModel? listener) { if (listener is not null) SioListeners.Remove(listener); }

    /// <summary>Any thread: the first message of a batch schedules one UI flush.</summary>
    void QueueSio(SocketIoMessage message, SocketIoSession from)
    {
        _sioPending.Enqueue((message, from));
        if (Interlocked.Exchange(ref _sioFlushQueued, 1) == 0)
            _ = Task.Delay(SseFlushInterval).ContinueWith(_ => Ui.Post(FlushSio), TaskScheduler.Default);
    }

    void FlushSio()
    {
        Volatile.Write(ref _sioFlushQueued, 0); // messages queued from here on schedule the next flush
        HashSet<string>? shown = SioAllEvents ? null : [.. SioListeners.Where(l => l.Enabled).Select(l => l.Event)];
        List<SseEntry> batch = [];
        while (_sioPending.TryDequeue(out var item))
        {
            var (m, from) = item;
            if (m.Status is { } status)
            {
                batch.Add(SseEntry.Note(Owner.MaskSecrets(m.Args), status, m.Timestamp));
                if (from != _sio) continue;
                if (status == SseStatus.Closed) EndSio();
                else SioState = status == SseStatus.Open ? "Connected" : "Reconnecting…";
                continue;
            }
            // A hidden event hides the ack answering it too; received acks always show.
            if (shown is not null && m.Event.Length > 0 && !(m.Kind == SocketIoMessageKind.Event && m.Direction == SocketIoDirection.Sent) && !shown.Contains(m.Event)) continue;
            var entry = SseEntry.FromSocketIo(m);
            batch.Add(Owner.HasSecretAnswers ? entry.Masked(Owner.MaskSecrets) : entry);
        }
        AddSse(batch);
    }
}

public sealed partial class SioListenerViewModel : ObservableObject
{
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string Event { get; set; } = "";
}

public sealed partial class SioArgViewModel : ObservableObject
{
    public static string[] Types { get; } = ["JSON", "Text"];

    [ObservableProperty] public partial string Value { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeIndex))]
    public partial bool Json { get; set; } = true;

    /// <summary>The type box: 0 JSON, 1 text.</summary>
    public int TypeIndex
    {
        get => Json ? 0 : 1;
        set => Json = value != 1;
    }
}
