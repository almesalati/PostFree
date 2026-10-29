using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Server-sent events tab: the request is edited as an HTTP one; Connect opens an <see cref="SseSession"/> and lists its events.
/// Events arrive on a background thread and reach the UI in batches (one post per <see cref="SseFlushInterval"/>, one list
/// change per batch), so a fast stream costs a few UI steps per second, not one per event.
/// </summary>
public sealed partial class RequestTabViewModel
{
    // NOTE: the list keeps the newest 10,000 entries (older ones drop in chunks); export the stream elsewhere for longer captures.
    const int MaxSseEntries = 10_000;
    const int MaxPrettyLength = 1_000_000;
    static readonly TimeSpan SseFlushInterval = TimeSpan.FromMilliseconds(50);

    readonly ConcurrentQueue<(SseEntry Entry, SseSession From)> _ssePending = new();
    readonly List<SseEntry> _sseAll = [];
    SseSession? _sse;
    int _sseFlushQueued;

    public bool IsSse => Kind == RequestKind.Sse;

    /// <summary>Saved with the request (<see cref="SseSettings.AutoReconnect"/>); applies to an open session too.</summary>
    [ObservableProperty] public partial bool SseAutoReconnect { get; set; } = true;

    partial void OnSseAutoReconnectChanged(bool value)
    {
        if (_sse is { } session) session.AutoReconnect = value;
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SseConnectCommand), nameof(SseDisconnectCommand))]
    public partial bool IsSseConnected { get; private set; }

    [ObservableProperty] public partial string SseState { get; private set; } = "Disconnected";

    /// <summary>The shown entries: those matching <see cref="SseFilter"/>, oldest first.</summary>
    public SseRows SseEvents { get; } = [];

    [ObservableProperty] public partial string SseFilter { get; set; } = "";

    partial void OnSseFilterChanged(string value) => ShowSse();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopySseCommand))]
    public partial SseEntry? SelectedSseEntry { get; set; }

    /// <summary>The selected entry's data, pretty-printed when it is JSON.</summary>
    [ObservableProperty] public partial string SseDetail { get; private set; } = "";
    [ObservableProperty] public partial string SseDetailSyntax { get; private set; } = "";

    partial void OnSelectedSseEntryChanged(SseEntry? value)
    {
        var pretty = value is { Data.Length: > 0 and <= MaxPrettyLength } ? JsonFilter.TryFormat(value.Data, out _) : null;
        (SseDetail, SseDetailSyntax) = (pretty ?? value?.Data ?? "", pretty is null ? "" : "Json");
    }

    public bool HasSseEntries => _sseAll.Count > 0;

    /// <summary>"12", or "3 of 12" while filtered.</summary>
    public string SseCountText => SseEvents.Count == _sseAll.Count ? $"{_sseAll.Count}" : $"{SseEvents.Count} of {_sseAll.Count}";

    bool CanSseConnect => IsSse && !IsSseConnected;

    [RelayCommand(CanExecute = nameof(CanSseConnect), IncludeCancelCommand = true)]
    async Task SseConnect(CancellationToken ct)
    {
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request);
        if (!await Owner.FillPromptsAsync(vars, request.Name, Prompts.Find(request), ct))
        {
            AddSse([SseEntry.Note("Connect cancelled.", SseStatus.Closed)]);
            return;
        }
        var session = new SseSession(Owner.Engine) { AutoReconnect = SseAutoReconnect };
        // Raised on a background thread.
        session.Event += e => QueueSse(SseEntry.From(e), session);
        session.Notice += n => QueueSse(SseEntry.Note(n.Text, n.Status, n.Timestamp), session);
        SseState = "Connecting…";
        // Current before the connect: the read loop starts inside it, so an early Closed notice applies, and closing the tab
        // meanwhile (EndSse) disposes it.
        _sse = session;
        try
        {
            // Off the UI thread: resolving the request reads a binary body file, and the first connect may fetch an OAuth2 token.
            await Task.Run(() => session.ConnectAsync(request, vars, ct), ct);
            if (_sse != session) return; // already closed (stream ended, tab closed): EndSse disposed it
            IsSseConnected = true;
            SseState = "Connected";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UriFormatException
            or ArgumentException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            if (_sse == session) _sse = null;
            await session.DisposeAsync();
            SseState = "Disconnected";
            AddSse([SseEntry.Note(Owner.MaskSecrets(ex is OperationCanceledException ? "Connect cancelled." : ex.Message), SseStatus.Closed)]);
        }
    }

    [RelayCommand(CanExecute = nameof(IsSseConnected))]
    async Task SseDisconnect()
    {
        if (_sse is not { } session) return;
        await session.DisconnectAsync(); // queues the "Disconnected" entry
        if (_sse == session) EndSse();
    }

    void EndSse()
    {
        if (_sse is { } session) _ = session.DisposeAsync();
        _sse = null;
        IsSseConnected = false;
        SseState = "Disconnected";
    }

    [RelayCommand]
    void ClearSse()
    {
        _sseAll.Clear();
        SelectedSseEntry = null;
        ShowSse();
    }

    [RelayCommand(CanExecute = nameof(CanCopySse))]
    Task CopySse() => SelectedSseEntry is { } e ? Ui.CopyTextAsync(e.Data) : Task.CompletedTask;

    bool CanCopySse => SelectedSseEntry is not null;

    /// <summary>Any thread: the first entry of a batch schedules one UI flush.</summary>
    void QueueSse(SseEntry entry, SseSession from)
    {
        _ssePending.Enqueue((entry, from));
        if (Interlocked.Exchange(ref _sseFlushQueued, 1) == 0)
            _ = Task.Delay(SseFlushInterval).ContinueWith(_ => Ui.Post(FlushSse), TaskScheduler.Default);
    }

    void FlushSse()
    {
        Volatile.Write(ref _sseFlushQueued, 0); // entries queued from here on schedule the next flush
        List<SseEntry> batch = [];
        while (_ssePending.TryDequeue(out var item))
        {
            var (entry, from) = item;
            batch.Add(Owner.HasSecretAnswers ? entry.Masked(Owner.MaskSecrets) : entry);
            if (entry.Status is not { } status || from != _sse) continue;
            if (status == SseStatus.Closed) EndSse();
            else SseState = status == SseStatus.Open ? "Connected" : "Reconnecting…";
        }
        AddSse(batch);
    }

    void AddSse(List<SseEntry> batch)
    {
        _sseAll.AddRange(batch);
        if (_sseAll.Count > MaxSseEntries + MaxSseEntries / 10)
        {
            _sseAll.RemoveRange(0, _sseAll.Count - MaxSseEntries);
            ShowSse();
            return;
        }
        var q = SseFilter.Trim();
        SseEvents.Append(q.Length == 0 ? batch : batch.FindAll(e => e.Matches(q)));
        SseCountsChanged();
    }

    /// <summary>Rebuilds the shown list (filter changed, cleared, trimmed): one reset.</summary>
    void ShowSse()
    {
        var q = SseFilter.Trim();
        SseEvents.ReplaceAll(q.Length == 0 ? _sseAll : _sseAll.FindAll(e => e.Matches(q)));
        SseCountsChanged();
    }

    void SseCountsChanged()
    {
        OnPropertyChanged(nameof(HasSseEntries));
        OnPropertyChanged(nameof(SseCountText));
    }
}

/// <summary>One row of the event list: an event (type, id, data) or a connection note (<see cref="Status"/> set).</summary>
public sealed record SseEntry(string Time, string Type, string Id, string Data, string Preview, SseStatus? Status)
{
    public bool IsNote => Status is not null;

    public static SseEntry From(SseEvent e) => new(Stamp(e.Timestamp), e.Type, e.Id, e.Data, GrpcLogEntry.OneLine(e.Data), null);

    /// <summary>Socket.IO rows: sent (true) or received (false); null for SSE.</summary>
    public bool? Sent { get; init; }
    public bool IsSent => Sent == true;
    public bool IsReceived => Sent == false;
    /// <summary>What <see cref="Id"/> is.</summary>
    public string IdTip { get; init; } = "Last event ID";

    /// <summary>A Socket.IO event (type: its name) or ack (type: "ack"); the ID is the ack ID, the data the args array.</summary>
    public static SseEntry FromSocketIo(SocketIoMessage m) =>
        new(Stamp(m.Timestamp), m.Kind == SocketIoMessageKind.Ack ? "ack" : m.Event, m.AckId?.ToString(CultureInfo.InvariantCulture) ?? "", m.Args,
            GrpcLogEntry.OneLine(m.Args), null)
        { Sent = m.Direction == SocketIoDirection.Sent, IdTip = "Ack ID" };

    public static SseEntry Note(string text, SseStatus status, DateTimeOffset? time = null) =>
        new(Stamp(time ?? DateTimeOffset.Now), "", "", text, GrpcLogEntry.OneLine(text), status);

    static string Stamp(DateTimeOffset t) => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    internal bool Matches(string query) =>
        Data.Contains(query, StringComparison.OrdinalIgnoreCase) || Type.Contains(query, StringComparison.OrdinalIgnoreCase) || Id.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal SseEntry Masked(Func<string, string> mask) => mask(Data) is var data && data != Data ? this with { Data = data, Preview = GrpcLogEntry.OneLine(data) } : this;
}

/// <summary>Event rows with one change notification per batch (ObservableCollection raises one per row).</summary>
public sealed class SseRows : List<SseEntry>, INotifyCollectionChanged
{
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    internal void Append(List<SseEntry> rows)
    {
        if (rows.Count == 0) return;
        var start = Count;
        AddRange(rows);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows, start));
    }

    internal void ReplaceAll(List<SseEntry> rows)
    {
        Clear();
        AddRange(rows);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
