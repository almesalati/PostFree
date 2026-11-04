using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Features.Realtime;

namespace PostFree.Server.Features.Admin;

/// <summary>Masks credentials in log text before it is stored: auth header values, secret-looking key/value pairs, URL passwords.</summary>
public static partial class LogScrubber
{
    const string Mask = "***";

    [GeneratedRegex(@"\b(?<scheme>Bearer|Basic|Digest|Negotiate)\s+[A-Za-z0-9\-._~+/]{16,}=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthValue();

    // query strings, connection strings, headers and JSON: password=x, Pwd=x;, access_token=x, "refreshToken": "x", Authorization: x
    [GeneratedRegex("""(?<key>\b[\w-]*(?:password|passwd|pwd|secret|token|api[_-]?key|authorization|cookie)[\w-]*"?)(?<sep>\s*[=:]\s*)(?<val>"[^"]*"|'[^']*'|[^\s;&,"'}\]]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPair();

    [GeneratedRegex(@"(?<head>\b[a-z][a-z0-9+.-]*://[^\s:/@]+:)[^\s@/]+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword();

    public static string Scrub(string text)
    {
        if (text.Length == 0) return text;
        text = AuthValue().Replace(text, m => $"{m.Groups["scheme"].Value} {Mask}");
        text = SecretPair().Replace(text, m =>
        {
            var val = m.Groups["val"].Value;
            if (val == Mask || val.StartsWith(Mask, StringComparison.Ordinal)) return m.Value;
            var quote = val.Length > 1 && val[0] is '"' or '\'' ? val[0].ToString() : "";
            return $"{m.Groups["key"].Value}{m.Groups["sep"].Value}{quote}{Mask}{quote}";
        });
        return UrlPassword().Replace(text, m => $"{m.Groups["head"].Value}{Mask}@");
    }
}

/// <summary>
/// In-memory ring buffer of the server's recent log entries (an <see cref="ILoggerProvider"/>, so it sees what the configured
/// log levels let through), scrubbed with <see cref="LogScrubber"/> as they arrive. Entries also go to <see cref="Live"/> while an
/// admin watches the log through the hub; <see cref="ServerLogStream"/> sends them on in batches.
/// NOTE: per process and lost on restart; <c>Logs:Capacity</c> entries (default 5,000). It doesn't tail a log file either (the container logs to
/// stdout). Ship logs to a collector (OpenTelemetry, Loki) for history across restarts and instances.
/// </summary>
public sealed class ServerLog : ILoggerProvider, ISupportExternalScope
{
    public const string Group = "admin:logs";
    const int MaxScope = 1024;

    readonly ServerLogEntryDto?[] _ring;
    readonly Lock _lock = new();
    readonly ConcurrentDictionary<string, byte> _watchers = new();
    readonly Channel<ServerLogEntryDto> _live = Channel.CreateBounded<ServerLogEntryDto>(
        new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    long _last; // id of the newest entry; ids start at 1
    IExternalScopeProvider? _scopes;

    public ServerLog(IConfiguration config) => _ring = new ServerLogEntryDto?[Math.Clamp(config.GetValue("Logs:Capacity", 5000), 100, 1_000_000)];

    public ChannelReader<ServerLogEntryDto> Live => _live.Reader;

    public void Watch(string connectionId) => _watchers[connectionId] = 0;

    public void Unwatch(string connectionId) => _watchers.TryRemove(connectionId, out _);

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() => _live.Writer.TryComplete();

    void Append(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        var scope = Scope();
        var trace = Activity.Current is { } a ? a.TraceId.ToHexString() : null;
        var exceptionText = exception is null ? null : LogScrubber.Scrub(exception.ToString());
        message = LogScrubber.Scrub(message);
        ServerLogEntryDto entry;
        lock (_lock)
        {
            var id = ++_last;
            entry = new(id, DateTimeOffset.UtcNow, (ServerLogLevel)level, category, eventId.Id, eventId.Name, message, exceptionText, trace, scope);
            _ring[id % _ring.Length] = entry;
        }
        if (!_watchers.IsEmpty) _live.Writer.TryWrite(entry);
    }

    string? Scope()
    {
        if (_scopes is null) return null;
        var sb = new StringBuilder();
        _scopes.ForEachScope(static (scope, sb) =>
        {
            if (sb.Length >= MaxScope) return;
            if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                    if (key is not ("TraceId" or "SpanId" or "ParentId" or "{OriginalFormat}"))
                        sb.Append(sb.Length > 0 ? ", " : "").Append(key).Append('=').Append(value);
            }
            else sb.Append(sb.Length > 0 ? ", " : "").Append(scope);
        }, sb);
        return sb.Length == 0 ? null : LogScrubber.Scrub(sb.Length > MaxScope ? sb.ToString(0, MaxScope) : sb.ToString());
    }

    /// <summary>The newest <paramref name="take"/> matches (returned oldest first) with ids in (<paramref name="afterId"/>, <paramref name="beforeId"/>).</summary>
    public ServerLogPage Query(ServerLogLevel? level, string? category, string? search, DateTimeOffset? since, long? afterId, long? beforeId, int take)
    {
        ServerLogEntryDto?[] snapshot;
        long last;
        lock (_lock)
        {
            snapshot = (ServerLogEntryDto?[])_ring.Clone();
            last = _last;
        }

        var matches = new List<ServerLogEntryDto>(take);
        var total = 0;
        var first = Math.Max(1, last - snapshot.Length + 1);
        for (var id = Math.Min(last, (beforeId ?? long.MaxValue) - 1); id >= first && id > (afterId ?? 0); id--)
        {
            if (snapshot[id % snapshot.Length] is not { } e) continue;
            if (since is { } s && e.Time < s) break; // ids and times increase together
            if (level is { } l && e.Level < l) continue;
            if (!string.IsNullOrEmpty(category) && !e.Category.Contains(category, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrEmpty(search) &&
                !e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                e.Exception?.Contains(search, StringComparison.OrdinalIgnoreCase) != true &&
                !e.Category.Contains(search, StringComparison.OrdinalIgnoreCase))
                continue;
            if (total++ < take) matches.Add(e);
        }
        matches.Reverse();
        return new(matches, total, total > take);
    }

    sealed class Logger(ServerLog owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Append(logLevel, category, eventId, formatter(state, exception), exception);
        }
    }
}

/// <summary>Sends <see cref="ServerLog.Live"/> to the admins watching through the hub, at most about four batches a second.</summary>
public sealed class ServerLogStream(ServerLog log, IHubContext<WorkspaceHub> hub) : BackgroundService
{
    const int MaxBatch = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<ServerLogEntryDto>(MaxBatch);
        while (await log.Live.WaitToReadAsync(stoppingToken))
        {
            await Task.Delay(250, stoppingToken); // let a burst collect into one message
            while (log.Live.TryRead(out var first))
            {
                batch.Add(first);
                while (batch.Count < MaxBatch && log.Live.TryRead(out var e)) batch.Add(e);
                try
                {
                    await hub.Clients.Group(ServerLog.Group).SendAsync(WorkspaceHubContract.ServerLog, batch.ToArray(), stoppingToken);
                }
                catch (Exception) when (!stoppingToken.IsCancellationRequested)
                {
                    // Not logged: a failure here would feed itself through the stream. Watchers reload missed entries by id.
                }
                batch.Clear();
            }
        }
    }
}

static class ServerLogEndpoints
{
    const int MaxTake = 1000;

    internal static void Map(RouteGroupBuilder g) => g.MapGet("/logs", Query).WithName("AdminLogs");

    static Results<Ok<ServerLogPage>, ValidationProblem> Query(
        ServerLog log, ServerLogLevel? level = null, string? category = null, string? search = null, DateTimeOffset? since = null,
        long? afterId = null, long? beforeId = null, int take = 200)
    {
        if (take is < 1 or > MaxTake) return Problems.Invalid("take", $"take is between 1 and {MaxTake}.");
        if (level is { } l && !Enum.IsDefined(l)) return Problems.Invalid("level", "Unknown level.");
        return TypedResults.Ok(log.Query(level, category?.Trim(), search?.Trim(), since, afterId, beforeId, take));
    }
}
