using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// MQTT tab: connection settings, subscriptions and the publish composer are saved with the request (<see cref="MqttSettings"/>);
/// Connect opens an <see cref="MqttSession"/>. Messages arrive on a background thread and reach the list in batches (one post per
/// <see cref="MqttFlushInterval"/>, one list change per batch), as in the SSE tab.
/// </summary>
public sealed partial class RequestTabViewModel
{
    // NOTE: the log keeps the newest 10,000 entries (older ones drop in chunks); a longer capture needs an export to file.
    const int MaxMqttEntries = 10_000;
    static readonly TimeSpan MqttFlushInterval = TimeSpan.FromMilliseconds(50);

    readonly ConcurrentQueue<(MqttEntry Entry, MqttSession From)> _mqttPending = new();
    readonly List<MqttEntry> _mqttAll = [];
    MqttSession? _mqtt;
    int _mqttFlushQueued;

    public bool IsMqtt => Kind == RequestKind.Mqtt;

    public static string[] MqttProtocols { get; } = ["5.0", "3.1.1"];
    public static int[] QosLevels { get; } = [0, 1, 2];

    // ---- Connection (saved) ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMqtt5))]
    public partial string MqttProtocol { get; set; } = "5.0";

    /// <summary>Content type and user properties exist only in MQTT 5.</summary>
    public bool IsMqtt5 => MqttProtocol != "3.1.1";
    [ObservableProperty] public partial string MqttClientId { get; set; } = "";
    [ObservableProperty] public partial bool MqttCleanStart { get; set; } = true;
    [ObservableProperty] public partial int MqttKeepAlive { get; set; } = 60;
    /// <summary>Applies to an open session too.</summary>
    [ObservableProperty] public partial bool MqttAutoReconnect { get; set; }
    [ObservableProperty] public partial string MqttWillTopic { get; set; } = "";
    [ObservableProperty] public partial string MqttWillPayload { get; set; } = "";
    [ObservableProperty] public partial int MqttWillQos { get; set; }
    [ObservableProperty] public partial bool MqttWillRetain { get; set; }

    partial void OnMqttAutoReconnectChanged(bool value)
    {
        if (_mqtt is { } session) session.AutoReconnect = value;
    }

    public TrackedCollection<MqttSubscriptionViewModel> MqttSubscriptions { get; } = [];

    // ---- Publish composer (saved) ----
    [ObservableProperty] public partial string MqttTopic { get; set; } = "";
    [ObservableProperty] public partial string MqttPayload { get; set; } = "";
    [ObservableProperty] public partial int MqttQos { get; set; }
    [ObservableProperty] public partial bool MqttRetain { get; set; }
    [ObservableProperty] public partial string MqttContentType { get; set; } = "";
    public TrackedCollection<KeyValueViewModel> MqttUserProperties { get; } = [];

    void InitMqtt()
    {
        MqttSubscriptions.Changed += MarkDirty;
        MqttUserProperties.Changed += MarkDirty;
    }

    void FillMqtt(MqttSettings? m)
    {
        m ??= new MqttSettings();
        MqttProtocol = m.Version == MqttVersion.V311 ? "3.1.1" : "5.0";
        (MqttClientId, MqttCleanStart, MqttKeepAlive, MqttAutoReconnect) = (m.ClientId, m.CleanStart, m.KeepAliveSeconds, m.AutoReconnect);
        var will = m.Will ?? new MqttMessageSettings();
        (MqttWillTopic, MqttWillPayload, MqttWillQos, MqttWillRetain) = (will.Topic, will.Payload, will.Qos, will.Retain);
        MqttSubscriptions.ReplaceAll(m.Subscriptions.Select(s => new MqttSubscriptionViewModel { Topic = s.Topic, Qos = s.Qos, Enabled = s.Enabled }));
        var p = m.Publish;
        (MqttTopic, MqttPayload, MqttQos, MqttRetain, MqttContentType) = (p.Topic, p.Payload, p.Qos, p.Retain, p.ContentType ?? "");
        MqttUserProperties.ReplaceAll((p.UserProperties ?? []).Select(KeyValueViewModel.From));
    }

    MqttSettings MqttModel() => new()
    {
        Version = MqttProtocol == "3.1.1" ? MqttVersion.V311 : MqttVersion.V5,
        ClientId = MqttClientId.Trim(), CleanStart = MqttCleanStart, KeepAliveSeconds = Math.Max(0, MqttKeepAlive), AutoReconnect = MqttAutoReconnect,
        Subscriptions = [.. MqttSubscriptions.Where(s => s.Topic.Length > 0).Select(s => new MqttSubscription { Topic = s.Topic.Trim(), Qos = s.Qos, Enabled = s.Enabled })],
        Publish = PublishModel(),
        Will = MqttWillTopic.Trim().Length == 0 ? null
            : new MqttMessageSettings { Topic = MqttWillTopic.Trim(), Payload = MqttWillPayload, Qos = MqttWillQos, Retain = MqttWillRetain },
    };

    MqttMessageSettings PublishModel() => new()
    {
        Topic = MqttTopic.Trim(), Payload = MqttPayload, Qos = MqttQos, Retain = MqttRetain,
        ContentType = MqttContentType.Trim().Length == 0 ? null : MqttContentType.Trim(),
        UserProperties = KeyValues.ToModel(MqttUserProperties) is { Count: > 0 } props ? props : null,
    };

    [RelayCommand] void AddMqttSubscription() => MqttSubscriptions.Add(new MqttSubscriptionViewModel { Topic = MqttTopic.Trim() is { Length: > 0 } t ? t : "#" });
    [RelayCommand] void RemoveMqttSubscription(MqttSubscriptionViewModel? s) { if (s is not null) MqttSubscriptions.Remove(s); }

    // ---- Session ----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MqttConnectCommand), nameof(MqttDisconnectCommand), nameof(MqttPublishCommand), nameof(MqttApplySubscriptionsCommand))]
    public partial bool IsMqttConnected { get; private set; }

    [ObservableProperty] public partial string MqttState { get; private set; } = "Disconnected";

    bool CanMqttConnect => IsMqtt && !IsMqttConnected;

    [RelayCommand(CanExecute = nameof(CanMqttConnect), IncludeCancelCommand = true)]
    async Task MqttConnect(CancellationToken ct)
    {
        var request = BuildRequest();
        var vars = Owner.CreateVariableContext(request);
        if (!await Owner.FillPromptsAsync(vars, request.Name, Prompts.Find(request), ct))
        {
            AddMqtt([MqttEntry.Note("Connect cancelled.", MqttStatus.Closed)]);
            return;
        }
        var session = new MqttSession(Owner.Engine.Options) { AutoReconnect = MqttAutoReconnect };
        // Raised on a background thread.
        session.Message += m => QueueMqtt(MqttEntry.From(m), session);
        session.Notice += n => QueueMqtt(MqttEntry.Note(n.Text, n.Status, n.Timestamp), session);
        MqttState = "Connecting…";
        _mqtt = session; // current before the connect, so closing the tab meanwhile (EndMqtt) disposes it
        try
        {
            await Task.Run(() => session.ConnectAsync(request, vars, ct), ct);
            if (_mqtt != session) return;
            IsMqttConnected = true;
            MqttState = "Connected";
        }
        catch (Exception ex) when (ex is MqttSessionException or OperationCanceledException or UriFormatException or ArgumentException or InvalidOperationException
            or System.Net.Http.HttpRequestException) // HttpRequestException: an invalid manual proxy address
        {
            if (_mqtt == session) _mqtt = null;
            await session.DisposeAsync();
            MqttState = "Disconnected";
            AddMqtt([MqttEntry.Note(Owner.MaskSecrets(ex is OperationCanceledException ? "Connect cancelled." : ex.Message), MqttStatus.Closed)]);
        }
    }

    [RelayCommand(CanExecute = nameof(IsMqttConnected))]
    async Task MqttDisconnect()
    {
        if (_mqtt is not { } session) return;
        await session.DisconnectAsync(); // queues the "Disconnected" entry
        if (_mqtt == session) EndMqtt();
    }

    void EndMqtt()
    {
        if (_mqtt is { } session) _ = session.DisposeAsync();
        _mqtt = null;
        IsMqttConnected = false;
        MqttState = "Disconnected";
    }

    /// <summary>Makes the broker match the subscriptions list (enabled rows) while connected.</summary>
    [RelayCommand(CanExecute = nameof(IsMqttConnected))]
    Task MqttApplySubscriptions()
    {
        var subscriptions = MqttModel().Subscriptions;
        return RunOnSession((s, vars) => s.ApplySubscriptionsAsync(subscriptions, vars), Prompts.Find(string.Join('\n', subscriptions.Where(x => x.Enabled).Select(x => x.Topic))));
    }

    /// <summary>Publishes the composer (prompts and variables resolved now); the sent message joins the log.</summary>
    [RelayCommand(CanExecute = nameof(IsMqttConnected))]
    Task MqttPublish()
    {
        var message = PublishModel();
        return RunOnSession((s, vars) => s.PublishAsync(message, vars), Prompts.Find(message));
    }

    async Task RunOnSession(Func<MqttSession, VariableContext, Task> action, IReadOnlyList<PromptField> prompts)
    {
        if (_mqtt is not { } session) return;
        var vars = Owner.CreateVariableContext(_item);
        if (!await Owner.FillPromptsAsync(vars, _item.Name, prompts)) return;
        try { await Task.Run(() => action(session, vars)); }
        catch (Exception ex) when (ex is MqttSessionException or InvalidOperationException or ObjectDisposedException)
        {
            AddMqtt([MqttEntry.Note(Owner.MaskSecrets(ex.Message), MqttStatus.Open)]);
        }
    }

    // ---- Log ----

    /// <summary>The shown entries: those matching <see cref="MqttFilter"/>, oldest first.</summary>
    public MqttRows MqttMessages { get; } = [];

    [ObservableProperty] public partial string MqttFilter { get; set; } = "";

    partial void OnMqttFilterChanged(string value) => ShowMqtt();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyMqttCommand))]
    public partial MqttEntry? SelectedMqttEntry { get; set; }

    /// <summary>The selected message's payload, pretty-printed when it is JSON.</summary>
    [ObservableProperty] public partial string MqttDetail { get; private set; } = "";
    [ObservableProperty] public partial string MqttDetailSyntax { get; private set; } = "";

    partial void OnSelectedMqttEntryChanged(MqttEntry? value)
    {
        var pretty = value is { IsNote: false, IsBinary: false, Payload.Length: > 0 and <= MaxPrettyLength } ? JsonFilter.TryFormat(value.Payload, out _) : null;
        (MqttDetail, MqttDetailSyntax) = (pretty ?? value?.Payload ?? "", pretty is null ? "" : "Json");
    }

    public bool HasMqttEntries => _mqttAll.Count > 0;

    /// <summary>"12", or "3 of 12" while filtered.</summary>
    public string MqttCountText => MqttMessages.Count == _mqttAll.Count ? $"{_mqttAll.Count}" : $"{MqttMessages.Count} of {_mqttAll.Count}";

    [RelayCommand]
    void ClearMqtt()
    {
        _mqttAll.Clear();
        SelectedMqttEntry = null;
        ShowMqtt();
    }

    [RelayCommand(CanExecute = nameof(CanCopyMqtt))]
    Task CopyMqtt() => SelectedMqttEntry is { } e ? Ui.CopyTextAsync(e.Payload) : Task.CompletedTask;

    bool CanCopyMqtt => SelectedMqttEntry is not null;

    /// <summary>Any thread: the first entry of a batch schedules one UI flush.</summary>
    void QueueMqtt(MqttEntry entry, MqttSession from)
    {
        _mqttPending.Enqueue((entry, from));
        if (Interlocked.Exchange(ref _mqttFlushQueued, 1) == 0)
            _ = Task.Delay(MqttFlushInterval).ContinueWith(_ => Ui.Post(FlushMqtt), TaskScheduler.Default);
    }

    void FlushMqtt()
    {
        Volatile.Write(ref _mqttFlushQueued, 0); // entries queued from here on schedule the next flush
        List<MqttEntry> batch = [];
        while (_mqttPending.TryDequeue(out var item))
        {
            var (entry, from) = item;
            batch.Add(Owner.HasSecretAnswers ? entry.Masked(Owner.MaskSecrets) : entry);
            if (entry.Status is not { } status || from != _mqtt) continue;
            if (status == MqttStatus.Closed) EndMqtt();
            else MqttState = status == MqttStatus.Open ? "Connected" : "Reconnecting…";
        }
        AddMqtt(batch);
    }

    void AddMqtt(List<MqttEntry> batch)
    {
        _mqttAll.AddRange(batch);
        if (_mqttAll.Count > MaxMqttEntries + MaxMqttEntries / 10)
        {
            _mqttAll.RemoveRange(0, _mqttAll.Count - MaxMqttEntries);
            ShowMqtt();
            return;
        }
        var q = MqttFilter.Trim();
        MqttMessages.Append(q.Length == 0 ? batch : batch.FindAll(e => e.Matches(q)));
        MqttCountsChanged();
    }

    /// <summary>Rebuilds the shown list (filter changed, cleared, trimmed): one reset.</summary>
    void ShowMqtt()
    {
        var q = MqttFilter.Trim();
        MqttMessages.ReplaceAll(q.Length == 0 ? _mqttAll : _mqttAll.FindAll(e => e.Matches(q)));
        MqttCountsChanged();
    }

    void MqttCountsChanged()
    {
        OnPropertyChanged(nameof(HasMqttEntries));
        OnPropertyChanged(nameof(MqttCountText));
    }
}

public sealed partial class MqttSubscriptionViewModel : ObservableObject
{
    [ObservableProperty] public partial string Topic { get; set; } = "";
    [ObservableProperty] public partial int Qos { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
}

/// <summary>One row of the message log: a sent or received message, or a connection note (<see cref="Status"/> set).
/// <see cref="Payload"/> is the text, or hex for a binary payload.</summary>
public sealed record MqttEntry(string Time, bool IsSent, string Topic, int Qos, bool Retain, string Payload, bool IsBinary, string Preview,
    string Properties, MqttStatus? Status)
{
    // NOTE: a binary payload shows its first 64 KB as hex; copy a larger one from another client.
    const int MaxHexBytes = 64 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public bool IsNote => Status is not null;
    public string Arrow => IsSent ? "↑" : "↓";
    public string QosText => $"QoS {Qos}";
    public bool HasProperties => Properties.Length > 0;

    /// <summary>Built on the session's thread: decoding and the preview stay off the UI thread.</summary>
    public static MqttEntry From(MqttMessage m)
    {
        var (payload, binary) = Decode(m.Payload);
        var props = new StringBuilder();
        if (m.ContentType is { Length: > 0 } type) props.Append("Content-Type: ").Append(type).Append('\n');
        if (m.ResponseTopic is { Length: > 0 } response) props.Append("Response topic: ").Append(response).Append('\n');
        foreach (var (k, v) in m.UserProperties) props.Append(k).Append(": ").Append(v).Append('\n');
        return new(Stamp(m.Timestamp), m.Direction == MqttDirection.Sent, m.Topic, m.Qos, m.Retain, payload, binary,
            binary ? $"[binary {m.Payload.Length} bytes] {GrpcLogEntry.OneLine(payload)}" : GrpcLogEntry.OneLine(payload), props.ToString().TrimEnd('\n'), null);
    }

    public static MqttEntry Note(string text, MqttStatus status, DateTimeOffset? time = null) =>
        new(Stamp(time ?? DateTimeOffset.Now), false, "", 0, false, text, false, GrpcLogEntry.OneLine(text), "", status);

    /// <summary>UTF-8 text, or hex when the bytes aren't text (invalid UTF-8, or control characters other than tab and line breaks).</summary>
    internal static (string Text, bool Binary) Decode(byte[] bytes)
    {
        try
        {
            var text = StrictUtf8.GetString(bytes);
            if (!text.AsSpan().ContainsAnyInRange('\0', '\x08') && !text.AsSpan().ContainsAnyInRange('\x0E', '\x1F') && !text.Contains('\v') && !text.Contains('\f'))
                return (text, false);
        }
        catch (DecoderFallbackException) { }
        var hex = Convert.ToHexString(bytes, 0, Math.Min(bytes.Length, MaxHexBytes));
        var sb = new StringBuilder(hex.Length * 3 / 2 + 2);
        for (var i = 0; i < hex.Length; i += 2) sb.Append(hex, i, 2).Append(i % 32 == 30 ? '\n' : ' ');
        if (bytes.Length > MaxHexBytes) sb.Append('…');
        return (sb.ToString().TrimEnd(), true);
    }

    static string Stamp(DateTimeOffset t) => t.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    internal bool Matches(string query) =>
        Topic.Contains(query, StringComparison.OrdinalIgnoreCase) || Payload.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal MqttEntry Masked(Func<string, string> mask) =>
        mask(Payload) is var payload && payload != Payload ? this with { Payload = payload, Preview = GrpcLogEntry.OneLine(payload) } : this;
}

/// <summary>Log rows with one change notification per batch (ObservableCollection raises one per row).</summary>
public sealed class MqttRows : List<MqttEntry>, INotifyCollectionChanged
{
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    internal void Append(List<MqttEntry> rows)
    {
        if (rows.Count == 0) return;
        var start = Count;
        AddRange(rows);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows, start));
    }

    internal void ReplaceAll(List<MqttEntry> rows)
    {
        Clear();
        AddRange(rows);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
