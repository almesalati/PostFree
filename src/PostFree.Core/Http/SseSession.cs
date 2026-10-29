using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum SseStatus { Open, Reconnecting, Closed }

/// <summary>A connection state change of an <see cref="SseSession"/>, for the event log; <see cref="SseStatus.Closed"/>: the session ended.</summary>
public sealed record SseNotice(DateTimeOffset Timestamp, string Text, SseStatus Status);

/// <summary>
/// One server-sent events connection over <see cref="HttpEngine"/> (cookies, proxy, certificates, auth and variables as an HTTP
/// send). <see cref="Event"/> and <see cref="Notice"/> fire on a background thread. When the stream ends or the network fails,
/// <see cref="AutoReconnect"/> reconnects with Last-Event-ID, backing off after each failed attempt (<see cref="Backoff"/>); a
/// response other than 200 <c>text/event-stream</c> ends the session, as in a browser's EventSource.
/// </summary>
public sealed class SseSession(HttpEngine engine) : IAsyncDisposable
{
    const int MinBackoffMs = 50;
    public const int DefaultRetryMs = 3000;
    /// <summary>The longest wait the backoff grows to (a longer server <c>retry</c> is kept as is).</summary>
    public const int MaxBackoffMs = 60_000;

    readonly CancellationTokenSource _stop = new();
    readonly SseParser _parser = new();
    Task _loop = Task.CompletedTask;

    public event Action<SseEvent>? Event;
    public event Action<SseNotice>? Notice;

    public bool AutoReconnect { get; set; }

    /// <summary>The last event ID seen (empty when none). Read it from the event thread or after the session ended.</summary>
    public string LastEventId => _parser.LastEventId;

    /// <summary>Waits before a reconnect; tests swap it so they need not sleep.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    /// <summary>A factor in [0, 1) applied to each reconnect wait.</summary>
    internal Func<double> Jitter { get; init; } = Random.Shared.NextDouble;

    /// <summary>The wait before reconnect <paramref name="attempt"/> (1: the first since the stream was last open): exponential backoff
    /// with full jitter, a random share of the server's latest <c>retry</c> (default 3 s, at least 50 ms so retry: 0 still grows) doubled per failed attempt, at most 60 s.</summary>
    internal TimeSpan Backoff(int attempt)
    {
        // A floor: a server's retry: 0 would otherwise reconnect in a tight loop while it refuses connections.
        double retry = Math.Max(_parser.Retry ?? DefaultRetryMs, MinBackoffMs);
        var ceiling = retry >= MaxBackoffMs ? retry : Math.Min(MaxBackoffMs, retry * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(ceiling * Jitter());
    }

    /// <summary>Opens the stream and starts reading it. Throws when this first connection fails: <see cref="HttpRequestException"/>
    /// (with a status code when the server answered with something other than an event stream), or <see cref="OperationCanceledException"/>.</summary>
    public async Task ConnectAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var connection = await OpenAsync(request, vars, null, linked.Token).ConfigureAwait(false);
        if (_stop.IsCancellationRequested) // disconnected (or disposed) while connecting
        {
            connection.Dispose();
            throw new OperationCanceledException();
        }
        Raise("Connected", SseStatus.Open); // before the first event
        _loop = Task.Run(() => ReadLoopAsync(request, vars, connection), CancellationToken.None);
    }

    async Task<Connection> OpenAsync(RequestItem request, VariableContext vars, string? lastEventId, CancellationToken ct)
    {
        var (response, owned) = await engine.OpenEventStreamAsync(request, vars, lastEventId, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: not an event stream.", null, response.StatusCode);
            if (response.Content.Headers.ContentType is not { MediaType: "text/event-stream" })
                throw new HttpRequestException($"Content-Type is {Describe(response.Content.Headers.ContentType)}, not text/event-stream.", null, response.StatusCode);
            var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            _parser.Reset();
            return new Connection(response, owned, body);
        }
        catch
        {
            response.Dispose();
            owned?.Dispose();
            throw;
        }
    }

    static string Describe(MediaTypeHeaderValue? type) => type?.MediaType ?? "missing";

    async Task ReadLoopAsync(RequestItem request, VariableContext vars, Connection? connection)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        List<SseEvent> events = [];
        try
        {
            while (true)
            {
                string reason;
                try
                {
                    using (connection)
                    {
                        int read;
                        while ((read = await connection!.Body.ReadAsync(buffer, _stop.Token).ConfigureAwait(false)) > 0)
                        {
                            _parser.Feed(buffer.AsSpan(0, read), events);
                            foreach (var e in events) Event?.Invoke(e);
                            events.Clear();
                        }
                    }
                    reason = "Stream ended";
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException && !_stop.IsCancellationRequested) { reason = ex.Message; }
                connection = null;

                // Counted per drop: once a reconnect opens the stream, the next drop starts at attempt 1 again.
                var attempt = 0;
                while (connection is null)
                {
                    if (_stop.IsCancellationRequested) return;
                    if (!AutoReconnect)
                    {
                        Raise(reason, SseStatus.Closed);
                        return;
                    }
                    var delay = Backoff(++attempt);
                    var seconds = delay.TotalSeconds.ToString(delay.TotalSeconds >= 10 ? "0" : "0.##", CultureInfo.CurrentCulture);
                    Raise($"{reason.TrimEnd('.')}. Reconnecting in {seconds} s (attempt {attempt})…", SseStatus.Reconnecting);
                    await Delay(delay, _stop.Token).ConfigureAwait(false); // Disconnect cancels the wait
                    try
                    {
                        connection = await OpenAsync(request, vars, LastEventId, _stop.Token).ConfigureAwait(false);
                        Raise(LastEventId.Length > 0 ? $"Reconnected (Last-Event-ID: {LastEventId})" : "Reconnected", SseStatus.Open);
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode is not null)
                    {
                        Raise(ex.Message, SseStatus.Closed); // the server answered, but not with a stream: no retry
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException && !_stop.IsCancellationRequested) { reason = ex.Message; }
                }
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { /* disconnected */ }
        catch (Exception ex) { Raise(ex.Message, SseStatus.Closed); } // never leave the session looking connected
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (_stop.IsCancellationRequested) Raise("Disconnected", SseStatus.Closed);
        }
    }

    void Raise(string text, SseStatus status) => Notice?.Invoke(new SseNotice(DateTimeOffset.Now, text, status));

    /// <summary>Stops reading (and any pending reconnect) and waits for the loop to end; raises the closing notice.</summary>
    public async Task DisconnectAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    sealed record Connection(HttpResponseMessage Response, HttpClient? Owned, Stream Body) : IDisposable
    {
        public void Dispose()
        {
            Body.Dispose();
            Response.Dispose();
            Owned?.Dispose();
        }
    }
}
