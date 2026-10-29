using System.Buffers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MQTTnet;
using MQTTnet.Exceptions;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum MqttDirection { Received, Sent }

public enum MqttStatus { Open, Reconnecting, Closed }

/// <summary>A connection or subscription change of an <see cref="MqttSession"/>, for the message log; <see cref="MqttStatus.Closed"/>: the session ended.</summary>
public sealed record MqttNotice(DateTimeOffset Timestamp, string Text, MqttStatus Status);

/// <summary>A published or received message. <see cref="Payload"/> is the raw bytes; the MQTT 5 properties are null or empty under 3.1.1.</summary>
public sealed record MqttMessage(DateTimeOffset Timestamp, MqttDirection Direction, string Topic, byte[] Payload, int Qos, bool Retain,
    string? ContentType, string? ResponseTopic, IReadOnlyList<KeyValuePair<string, string>> UserProperties);

/// <summary>A connect, subscribe or publish the broker refused or that failed on the network; the message is readable as is.</summary>
public sealed class MqttSessionException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The broker refused the connect (credentials, client id, protocol): retrying won't help.</summary>
    public bool IsRefusal { get; init; }
}

/// <summary>
/// One MQTT client connection (MQTTnet, kept out of the public surface). The broker URL is <c>mqtt://</c> (1883), <c>mqtts://</c>
/// (8883), <c>ws://</c> or <c>wss://</c> (MQTT over WebSocket, with its path); credentials come from the request's Basic auth;
/// TLS honours the request's certificate setting, WebSocket the manual proxy. Every field is resolved with the connect's variables.
/// <see cref="Message"/> and <see cref="Notice"/> fire on a background thread. A dropped connection ends the session, or with
/// <see cref="AutoReconnect"/> reconnects with exponential backoff and jitter and subscribes again.
/// </summary>
public sealed class MqttSession(HttpOptions? options = null) : IAsyncDisposable
{
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _gate = new(1, 1); // subscription changes and the reconnect's re-subscribe, one at a time
    readonly Dictionary<string, int> _subscribed = new(StringComparer.Ordinal); // resolved filter -> QoS, under _gate
    MqttClientOptions? _options;
    bool _v5, _opened, _closed;
    Task _reconnect = Task.CompletedTask;

    public event Action<MqttMessage>? Message;
    public event Action<MqttNotice>? Notice;

    public bool AutoReconnect { get; set; }

    /// <summary>First reconnect delay; doubles per failed attempt up to 30 s, each with ±25% jitter.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);

    public bool IsConnected => _client.IsConnected;

    /// <summary>Connects, then subscribes to the request's enabled subscriptions. Throws <see cref="MqttSessionException"/> (refused,
    /// unreachable), <see cref="UriFormatException"/> / <see cref="ArgumentException"/> (bad URL), or <see cref="OperationCanceledException"/>.</summary>
    public async Task ConnectAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        var settings = request.Mqtt ?? new MqttSettings();
        _options = BuildOptions(request, settings, vars, (options ?? HttpOptions.Default).With(request.Settings));
        _v5 = settings.Version == MqttVersion.V5;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        _client.ApplicationMessageReceivedAsync += OnReceived;
        await ConnectCoreAsync(linked.Token).ConfigureAwait(false);
        _client.DisconnectedAsync += OnDisconnected; // after the connect: a failed first connect raises it too
        _opened = true;
        Raise($"Connected to {vars.Resolve(request.Url).Trim()}", MqttStatus.Open);
        await ApplySubscriptionsAsync(settings.Subscriptions, vars, linked.Token).ConfigureAwait(false); // Disconnect stops it too
    }

    async Task ConnectCoreAsync(CancellationToken ct)
    {
        var result = await Wrap(() => _client.ConnectAsync(_options!, ct)).ConfigureAwait(false);
        if (result.ResultCode == MqttClientConnectResultCode.Success) return;
        var text = result.ResultCode switch
        {
            MqttClientConnectResultCode.BadUserNameOrPassword => "bad username or password",
            MqttClientConnectResultCode.NotAuthorized => "not authorized",
            var code => code.ToString(),
        };
        throw new MqttSessionException($"Connection refused: {text}{(result.ReasonString is { Length: > 0 } r ? $" ({r})" : "")}.")
        {
            IsRefusal = result.ResultCode is not (MqttClientConnectResultCode.ServerUnavailable or MqttClientConnectResultCode.ServerBusy
                or MqttClientConnectResultCode.QuotaExceeded or MqttClientConnectResultCode.ConnectionRateExceeded),
        };
    }

    static MqttClientOptions BuildOptions(RequestItem request, MqttSettings s, VariableContext vars, HttpOptions o)
    {
        var url = vars.Resolve(request.Url).Trim();
        var uri = new Uri(url.Contains("://", StringComparison.Ordinal) ? url : "mqtt://" + url);
        var b = new MqttClientOptionsBuilder()
            .WithProtocolVersion(s.Version == MqttVersion.V5 ? MqttProtocolVersion.V500 : MqttProtocolVersion.V311)
            .WithClientId(vars.Resolve(s.ClientId).Trim() is { Length: > 0 } id ? id : "postfree-" + RandomNumberGenerator.GetHexString(12, lowercase: true))
            .WithCleanStart(s.CleanStart)
            .WithTimeout(TimeSpan.FromMilliseconds(o.TimeoutMs > 0 ? o.TimeoutMs : 10_000));
        b = s.KeepAliveSeconds > 0 ? b.WithKeepAlivePeriod(TimeSpan.FromSeconds(s.KeepAliveSeconds)) : b.WithNoKeepAlive();

        var auth = request.EffectiveAuth();
        if (auth.Type == AuthType.Basic && vars.Resolve(auth.Get(AuthKeys.Username)) is { Length: > 0 } user)
            b = b.WithCredentials(user, vars.Resolve(auth.Get(AuthKeys.Password)));

        if (s.Will is { } will && vars.Resolve(will.Topic).Trim() is { Length: > 0 } willTopic)
        {
            b = b.WithWillTopic(willTopic).WithWillPayload(Encoding.UTF8.GetBytes(vars.Resolve(will.Payload)))
                .WithWillQualityOfServiceLevel(Qos(will.Qos)).WithWillRetain(will.Retain);
            if (s.Version == MqttVersion.V5)
            {
                if (vars.Resolve(will.ContentType) is { Length: > 0 } type) b = b.WithWillContentType(type);
                foreach (var (name, value) in Properties(will, vars)) b = b.WithWillUserProperty(name, Utf8(value));
            }
        }

        var tls = false;
        switch (uri.Scheme)
        {
            case "mqtt" or "tcp":
                b = b.WithTcpServer(uri.Host, uri.Port > 0 ? uri.Port : 1883);
                break;
            case "mqtts" or "ssl":
                b = b.WithTcpServer(uri.Host, uri.Port > 0 ? uri.Port : 8883);
                tls = true;
                break;
            case "ws" or "wss":
                tls = uri.Scheme == "wss";
                // NOTE: only a manual proxy applies; "None" still leaves the OS proxy to the WebSocket. Upgrade path: a stream provider.
                var proxy = o.Proxy.WebProxy() is { } p && !p.IsBypassed(uri) ? p.GetProxy(uri) : null;
                b = b.WithWebSocketServer(w =>
                {
                    w.WithUri(uri.AbsoluteUri);
                    if (proxy is not null) w.WithProxyOptions(x => x.WithAddress(proxy.AbsoluteUri));
                });
                break;
            default:
                throw new ArgumentException($"Unsupported broker URL scheme \"{uri.Scheme}\": use mqtt://, mqtts://, ws:// or wss://.");
        }
        if (tls)
            b = b.WithTlsOptions(t =>
            {
                t.UseTls().WithTargetHost(uri.Host);
                if (!o.ValidateCertificates) t.WithCertificateValidationHandler(_ => true);
            });
        return b.Build();
    }

    static ReadOnlyMemory<byte> Utf8(string text) => Encoding.UTF8.GetBytes(text);

    static MqttQualityOfServiceLevel Qos(int qos) => (MqttQualityOfServiceLevel)Math.Clamp(qos, 0, 2);

    static IEnumerable<(string, string)> Properties(MqttMessageSettings m, VariableContext vars) =>
        (m.UserProperties ?? []).Where(p => p.Enabled && p.Key.Length > 0).Select(p => (vars.Resolve(p.Key), vars.Resolve(p.Value)));

    /// <summary>
    /// Makes the broker-side subscriptions match the enabled ones of <paramref name="subscriptions"/> (filters resolved with
    /// <paramref name="vars"/>): unsubscribes what is gone, subscribes what is new or has a changed QoS. Each change is a notice.
    /// </summary>
    public async Task ApplySubscriptionsAsync(IEnumerable<MqttSubscription> subscriptions, VariableContext vars, CancellationToken ct = default)
    {
        Dictionary<string, int> wanted = new(StringComparer.Ordinal);
        foreach (var s in subscriptions)
            if (s.Enabled && vars.Resolve(s.Topic).Trim() is { Length: > 0 } topic) wanted[topic] = Math.Clamp(s.Qos, 0, 2);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<string> gone = [.. _subscribed.Keys.Where(k => !wanted.ContainsKey(k))];
            if (gone.Count > 0)
            {
                var unsubscribe = new MqttClientUnsubscribeOptionsBuilder();
                foreach (var topic in gone) unsubscribe.WithTopicFilter(topic);
                await Wrap(() => _client.UnsubscribeAsync(unsubscribe.Build(), ct)).ConfigureAwait(false);
                foreach (var topic in gone) _subscribed.Remove(topic);
                Raise("Unsubscribed from " + string.Join(", ", gone), MqttStatus.Open);
            }
            await SubscribeAsync([.. wanted.Where(w => !_subscribed.TryGetValue(w.Key, out var q) || q != w.Value)], ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Under <see cref="_gate"/>.</summary>
    async Task SubscribeAsync(List<KeyValuePair<string, int>> topics, CancellationToken ct)
    {
        if (topics.Count == 0) return;
        var subscribe = new MqttClientSubscribeOptionsBuilder();
        foreach (var (topic, qos) in topics) subscribe.WithTopicFilter(topic, Qos(qos));
        var result = await Wrap(() => _client.SubscribeAsync(subscribe.Build(), ct)).ConfigureAwait(false);
        List<string> granted = [], refused = [];
        foreach (var item in result.Items)
        {
            var code = (int)item.ResultCode;
            if (code <= 2)
            {
                _subscribed[item.TopicFilter.Topic] = code; // the granted QoS, which may be lower than asked
                granted.Add($"{item.TopicFilter.Topic} (QoS {code})");
            }
            else refused.Add($"{item.TopicFilter.Topic} ({item.ResultCode})");
        }
        if (granted.Count > 0) Raise("Subscribed to " + string.Join(", ", granted), MqttStatus.Open);
        if (refused.Count > 0) Raise("Subscription refused: " + string.Join(", ", refused), MqttStatus.Open);
    }

    /// <summary>Publishes <paramref name="message"/> (every field resolved with <paramref name="vars"/>) and raises it as sent.
    /// QoS 1 and 2 return once the broker acknowledged; a refusal throws <see cref="MqttSessionException"/>.</summary>
    public async Task PublishAsync(MqttMessageSettings message, VariableContext vars, CancellationToken ct = default)
    {
        var topic = vars.Resolve(message.Topic).Trim();
        if (topic.Length == 0) throw new MqttSessionException("Enter a topic to publish to.");
        var payload = Encoding.UTF8.GetBytes(vars.Resolve(message.Payload));
        var b = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
            .WithQualityOfServiceLevel(Qos(message.Qos)).WithRetainFlag(message.Retain);
        string? contentType = null;
        List<KeyValuePair<string, string>> properties = [];
        if (_v5)
        {
            if (vars.Resolve(message.ContentType) is { Length: > 0 } type) b = b.WithContentType(contentType = type);
            foreach (var (name, value) in Properties(message, vars))
            {
                b = b.WithUserProperty(name, Utf8(value));
                properties.Add(new(name, value));
            }
        }
        var built = b.Build();
        // Raised as it goes out, so it precedes an echo the broker may deliver before the acknowledgement; a refusal then throws.
        Message?.Invoke(new MqttMessage(DateTimeOffset.Now, MqttDirection.Sent, topic, payload, Math.Clamp(message.Qos, 0, 2), message.Retain,
            contentType, null, properties));
        var result = await Wrap(() => _client.PublishAsync(built, ct)).ConfigureAwait(false);
        if (!result.IsSuccess) throw new MqttSessionException($"Publish refused: {result.ReasonCode} {result.ReasonString}".TrimEnd());
    }

    Task OnReceived(MqttApplicationMessageReceivedEventArgs e)
    {
        var m = e.ApplicationMessage;
        IReadOnlyList<KeyValuePair<string, string>> properties = m.UserProperties is { Count: > 0 } up
            ? [.. up.Select(p => new KeyValuePair<string, string>(p.Name, Encoding.UTF8.GetString(p.ValueBuffer.Span)))] : [];
        Message?.Invoke(new MqttMessage(DateTimeOffset.Now, MqttDirection.Received, m.Topic, m.Payload.ToArray(), (int)m.QualityOfServiceLevel,
            m.Retain, m.ContentType, m.ResponseTopic, properties));
        return Task.CompletedTask;
    }

    Task OnDisconnected(MqttClientDisconnectedEventArgs e)
    {
        // Ignored: our own disconnect (it raises "Disconnected"), and a failed attempt of the reconnect loop (it retries).
        if (_stop.IsCancellationRequested || !e.ClientWasConnected) return Task.CompletedTask;
        var reason = e.ReasonString is { Length: > 0 } r ? r : e.Exception?.Message ?? $"Connection closed ({e.Reason})";
        if (!AutoReconnect) Raise(reason, MqttStatus.Closed);
        else _reconnect = Task.Run(() => ReconnectAsync(reason), CancellationToken.None);
        return Task.CompletedTask; // never block MQTTnet's event dispatch
    }

    async Task ReconnectAsync(string reason)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var delay = Backoff(attempt);
                Raise($"{reason.TrimEnd('.')}. Reconnecting in {delay.TotalSeconds:0.#} s…", MqttStatus.Reconnecting);
                await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                if (!AutoReconnect)
                {
                    Raise(reason, MqttStatus.Closed);
                    return;
                }
                try
                {
                    await ConnectCoreAsync(_stop.Token).ConfigureAwait(false);
                    await _gate.WaitAsync(_stop.Token).ConfigureAwait(false);
                    try
                    {
                        List<KeyValuePair<string, int>> again = [.. _subscribed];
                        _subscribed.Clear();
                        await SubscribeAsync(again, _stop.Token).ConfigureAwait(false);
                    }
                    finally { _gate.Release(); }
                    Raise("Reconnected", MqttStatus.Open);
                    return;
                }
                catch (MqttSessionException ex) when (ex.IsRefusal)
                {
                    Raise(ex.Message, MqttStatus.Closed); // the broker said no: retrying won't help
                    return;
                }
                catch (MqttSessionException ex) when (!_stop.IsCancellationRequested) { reason = ex.Message; }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { /* disconnected */ }
        catch (Exception ex) { Raise(ex.Message, MqttStatus.Closed); } // never leave the session looking connected
    }

    TimeSpan Backoff(int attempt)
    {
        var ms = Math.Min(MaxBackoff.TotalMilliseconds, ReconnectDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 16)));
        return TimeSpan.FromMilliseconds(ms * (0.75 + Random.Shared.NextDouble() * 0.5));
    }

    /// <summary>MQTTnet's failures as <see cref="MqttSessionException"/> with a readable message; cancellation passes through.</summary>
    static async Task<T> Wrap<T>(Func<Task<T>> call)
    {
        try { return await call().ConfigureAwait(false); }
        catch (Exception ex) when (ex is MqttCommunicationException or SocketException or IOException or MqttProtocolViolationException)
        {
            throw new MqttSessionException(ex.InnerException is SocketException s ? s.Message : ex.Message, ex);
        }
    }

    static Task Wrap(Func<Task> call) => Wrap(async () => { await call().ConfigureAwait(false); return true; });

    void Raise(string text, MqttStatus status)
    {
        if (status == MqttStatus.Closed) _closed = true;
        Notice?.Invoke(new MqttNotice(DateTimeOffset.Now, text, status));
    }

    /// <summary>Stops any pending reconnect, disconnects cleanly (the broker discards the last will) and raises the closing notice.</summary>
    public async Task DisconnectAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _reconnect.ConfigureAwait(false);
        if (_client.IsConnected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await _client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is MqttCommunicationException or OperationCanceledException or IOException or ObjectDisposedException) { }
        }
        if (_opened && !_closed) Raise("Disconnected", MqttStatus.Closed); // once: not after a failed connect or a dropped session
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _client.Dispose();
        _stop.Dispose();
        _gate.Dispose();
    }
}
