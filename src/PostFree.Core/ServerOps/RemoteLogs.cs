using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PostFree.Core.ServerOps;

/// <summary>A log line's level, lowest first (journal priorities 7…0 map onto it); Unknown when nothing in the line says.</summary>
public enum RemoteLogLevel { Unknown, Trace, Debug, Info, Notice, Warning, Error, Critical }

/// <summary>
/// A line of a remote log, in the order the log view keeps (<see cref="RemoteLogs.Order"/>): by <see cref="Time"/>, then by arrival
/// (<see cref="Seq"/>). A line with no time of its own has the time it arrived.
/// </summary>
public sealed record RemoteLogEntry(long Seq, DateTimeOffset Time, RemoteLogLevel Level, string Source, string Text)
{
    /// <summary>The unit, identifier or container that wrote it (journal, docker); empty for plain files.</summary>
    public string Origin { get; init; } = "";
}

/// <summary>Where a log stream comes from.</summary>
public enum LogSourceKind { Journal, File, Docker }

/// <summary>A stream's settings; <see cref="RemoteLogs.Command"/> turns them into the command that follows it.</summary>
public sealed record LogQuery
{
    public LogSourceKind Kind { get; init; }
    /// <summary>Lines of history to start with.</summary>
    public int Lines { get; init; } = 500;
    public bool Follow { get; init; } = true;
    /// <summary>Journal: a unit (empty: all).</summary>
    public string Unit { get; init; } = "";
    /// <summary>Journal: the lowest priority shown, 0 (emerg) … 7 (debug); null: all.</summary>
    public int? Priority { get; init; }
    /// <summary>Journal: journalctl's own time syntax ("2024-05-01 10:00", "-1h", "yesterday").</summary>
    public string Since { get; init; } = "";
    public string Until { get; init; } = "";
    /// <summary>Journal: this boot only.</summary>
    public bool ThisBoot { get; init; }
    /// <summary>File: the path; Docker: the container id or name.</summary>
    public string Path { get; init; } = "";
}

/// <summary>Remote log streams: the commands, line parsing and level detection, and the merge order of several streams.</summary>
public static partial class RemoteLogs
{
    /// <summary>The order lines are kept and merged in: time, then arrival.</summary>
    public static readonly IComparer<RemoteLogEntry> Order = Comparer<RemoteLogEntry>.Create((a, b) =>
    {
        var c = a.Time.UtcTicks.CompareTo(b.Time.UtcTicks);
        return c != 0 ? c : a.Seq.CompareTo(b.Seq);
    });

    /// <summary>The command that reads (and with Follow keeps reading) <paramref name="q"/>; every value is shell-quoted.</summary>
    public static string Command(LogQuery q)
    {
        var sb = new StringBuilder();
        var lines = Math.Clamp(q.Lines, 0, 100_000).ToString(CultureInfo.InvariantCulture);
        switch (q.Kind)
        {
            case LogSourceKind.Journal:
                // NOTE: every field of each entry comes over (-o json); --output-fields would cut that, but journalctl before 236 rejects it.
                sb.Append("journalctl -o json --no-pager -n ").Append(lines);
                if (q.Unit.Trim() is { Length: > 0 } unit) sb.Append(" -u ").Append(Sudo.Quote(unit));
                if (q.Priority is { } p) sb.Append(" -p ").Append(Math.Clamp(p, 0, 7).ToString(CultureInfo.InvariantCulture));
                if (q.Since.Trim() is { Length: > 0 } since) sb.Append(" --since ").Append(Sudo.Quote(since));
                if (q.Until.Trim() is { Length: > 0 } until) sb.Append(" --until ").Append(Sudo.Quote(until));
                if (q.ThisBoot) sb.Append(" -b");
                if (q.Follow && q.Until.Trim().Length == 0) sb.Append(" -f");
                break;
            case LogSourceKind.File:
                sb.Append("tail -n ").Append(lines).Append(q.Follow ? " -F " : " ").Append(Sudo.Quote(q.Path.Trim()));
                break;
            default:
                sb.Append("docker logs -t --tail ").Append(lines).Append(q.Follow ? " -f " : " ").Append(Sudo.Quote(q.Path.Trim()));
                break;
        }
        return sb.ToString();
    }

    /// <summary>One line of a stream as an entry: the journal's JSON, docker's timestamp prefix, or a text line read for its time and level.</summary>
    public static RemoteLogEntry Parse(LogSourceKind kind, string line, long seq, string source, DateTimeOffset arrived) => kind switch
    {
        LogSourceKind.Journal when line.StartsWith('{') => Journal(line, seq, source, arrived),
        LogSourceKind.Docker => Docker(line, seq, source, arrived),
        _ => Text(line, seq, source, arrived),
    };

    /// <summary>A <c>journalctl -o json</c> entry: __REALTIME_TIMESTAMP (µs), PRIORITY, MESSAGE (a string, or bytes when it isn't UTF-8 text), the unit.</summary>
    public static RemoteLogEntry Journal(string json, long seq, string source, DateTimeOffset arrived)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            var time = Field(e, "__REALTIME_TIMESTAMP") is { } us && long.TryParse(us, CultureInfo.InvariantCulture, out var micros)
                ? DateTimeOffset.FromUnixTimeMilliseconds(micros / 1000).AddTicks(micros % 1000 * 10) : arrived;
            var level = Field(e, "PRIORITY") is { } p && int.TryParse(p, CultureInfo.InvariantCulture, out var prio) ? FromPriority(prio) : RemoteLogLevel.Unknown;
            var message = e.TryGetProperty("MESSAGE", out var m)
                ? m.ValueKind == JsonValueKind.Array ? Encoding.UTF8.GetString([.. m.EnumerateArray().Select(b => b.TryGetByte(out var x) ? x : (byte)'?')]) : m.ToString()
                : "";
            var origin = Field(e, "_SYSTEMD_UNIT") ?? Field(e, "SYSLOG_IDENTIFIER") ?? Field(e, "_COMM") ?? "";
            if (Field(e, "SYSLOG_IDENTIFIER") is { } ident && Field(e, "_PID") is { } pid) origin = origin.Length > 0 && origin != ident ? $"{origin} ({ident}[{pid}])" : $"{ident}[{pid}]";
            return new RemoteLogEntry(seq, time, level, source, message) { Origin = origin };
        }
        catch (JsonException) { return Text(json, seq, source, arrived); }
    }

    static string? Field(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>syslog priority (0 emerg … 7 debug).</summary>
    public static RemoteLogLevel FromPriority(int priority) => priority switch
    {
        <= 2 => RemoteLogLevel.Critical,
        3 => RemoteLogLevel.Error,
        4 => RemoteLogLevel.Warning,
        5 => RemoteLogLevel.Notice,
        6 => RemoteLogLevel.Info,
        _ => RemoteLogLevel.Debug,
    };

    /// <summary><c>docker logs -t</c>: "2024-05-01T10:00:00.123456789Z message".</summary>
    public static RemoteLogEntry Docker(string line, long seq, string source, DateTimeOffset arrived)
    {
        var space = line.IndexOf(' ');
        if (space > 19 && IsoTime(line.AsSpan(0, space)) is { } time)
        {
            var text = line[(space + 1)..];
            return new RemoteLogEntry(seq, time, Detect(text, out _), source, text);
        }
        return Text(line, seq, source, arrived);
    }

    /// <summary>A text line: its own time when it starts with one of the common formats, else <paramref name="arrived"/>; the detected level.</summary>
    public static RemoteLogEntry Text(string line, long seq, string source, DateTimeOffset arrived)
    {
        var level = Detect(line, out var time);
        return new RemoteLogEntry(seq, time ?? arrived, level, source, line);
    }

    [GeneratedRegex("""^\S+ \S+ \S+ \[(\d{2}/\w{3}/\d{4}:\d{2}:\d{2}:\d{2} [+-]\d{4})\] "[^"]*" (\d{3}) """)]
    private static partial Regex AccessLogRegex();

    [GeneratedRegex(@"^(\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}) \[(\w+)\]")]
    private static partial Regex NginxErrorRegex();

    [GeneratedRegex(@"^(\w{3}) +(\d{1,2}) (\d{2}:\d{2}:\d{2}) ")]
    private static partial Regex SyslogRegex();

    [GeneratedRegex(@"^\[?(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:[.,]\d+)?(?:Z|[+-]\d{2}:?\d{2})?)\]?")]
    private static partial Regex IsoPrefixRegex();

    [GeneratedRegex(@"\b(EMERG(?:ENCY)?|ALERT|CRIT(?:ICAL)?|FATAL|PANIC|SEVERE|ERR(?:OR)?|WARN(?:ING)?|NOTICE|INFO|DEBUG|TRACE)\b|\blevel=(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex LevelWordRegex();

    /// <summary>
    /// The level (and time, when it has one) of a text line: JSON lines (level / lvl / severity / log.level, pino's numbers; time /
    /// timestamp / ts), nginx and Apache access logs (5xx error, 4xx warning), nginx error logs ([error]), ISO and syslog time
    /// prefixes, then a level word or logfmt level= near the start.
    /// </summary>
    public static RemoteLogLevel Detect(string line, out DateTimeOffset? time)
    {
        time = null;
        var t = line.AsSpan().TrimStart();
        if (t.StartsWith("{") && JsonLine(line, out time) is { } jsonLevel) return jsonLevel;
        if (AccessLogRegex().Match(line) is { Success: true } access)
        {
            time = DateTimeOffset.TryParseExact(access.Groups[1].Value, "dd/MMM/yyyy:HH:mm:ss zzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
            var status = access.Groups[2].Value[0];
            return status == '5' ? RemoteLogLevel.Error : status == '4' ? RemoteLogLevel.Warning : RemoteLogLevel.Info;
        }
        if (NginxErrorRegex().Match(line) is { Success: true } ngx)
        {
            // NOTE: nginx error logs, syslog and zone-less ISO times are the server's local time, read here as this computer's local time;
            // hosts in another zone merge offset by the difference. The upgrade path: read the host's zone (date +%z) per source.
            time = DateTime.TryParseExact(ngx.Groups[1].Value, "yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var nt) ? new DateTimeOffset(nt) : null;
            return Word(ngx.Groups[2].Value);
        }
        if (time is not null) { } // a JSON line's own time
        else if (IsoPrefixRegex().Match(line) is { Success: true } iso) time = IsoTime(iso.Groups[1].ValueSpan);
        else if (SyslogRegex().Match(line) is { Success: true } sys
                 && DateTime.TryParseExact($"{sys.Groups[1].Value} {sys.Groups[2].Value.PadLeft(2, '0')} {DateTime.Now.Year} {sys.Groups[3].Value}", "MMM dd yyyy HH:mm:ss",
                     CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var st))
            time = new DateTimeOffset(st > DateTime.Now.AddDays(1) ? st.AddYears(-1) : st); // no year: December's lines read in January
        var head = line.Length > 160 ? line[..160] : line;
        if (LevelWordRegex().Match(head) is { Success: true } w) return Word(w.Groups[1].Success ? w.Groups[1].Value : w.Groups[2].Value);
        return RemoteLogLevel.Unknown;
    }

    static RemoteLogLevel? JsonLine(string line, out DateTimeOffset? time)
    {
        time = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in (string[])["time", "timestamp", "ts", "@timestamp", "@t", "date"])
                if (e.TryGetProperty(name, out var tv))
                {
                    time = tv.ValueKind == JsonValueKind.String ? IsoTime(tv.GetString()) : tv.TryGetDouble(out var n) ? Epoch(n) : null;
                    if (time is not null) break;
                }
            foreach (var name in (string[])["level", "lvl", "severity", "loglevel", "levelname", "@l", "log.level"])
            {
                var found = e.TryGetProperty(name, out var lv);
                if (!found && name == "log.level" && e.TryGetProperty("log", out var log) && log.ValueKind == JsonValueKind.Object) found = log.TryGetProperty("level", out lv);
                if (!found) continue;
                if (lv.ValueKind == JsonValueKind.Number && lv.TryGetInt32(out var num))
                    return num switch { >= 60 => RemoteLogLevel.Critical, >= 50 => RemoteLogLevel.Error, >= 40 => RemoteLogLevel.Warning, >= 30 => RemoteLogLevel.Info, >= 20 => RemoteLogLevel.Debug, >= 10 => RemoteLogLevel.Trace, _ => FromPriority(num) };
                if (lv.ValueKind == JsonValueKind.String) return Word(lv.GetString() ?? "");
            }
            return null; // no level field: the text is searched for a level word
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Seconds, or milliseconds when it is too large to be seconds.</summary>
    static DateTimeOffset? Epoch(double n) => n switch
    {
        > 1e14 => null,
        > 1e11 => DateTimeOffset.FromUnixTimeMilliseconds((long)n),
        > 1e8 => DateTimeOffset.FromUnixTimeMilliseconds((long)(n * 1000)),
        _ => null,
    };

    static DateTimeOffset? IsoTime(ReadOnlySpan<char> s)
    {
        // Seven fraction digits at most: docker and Go print nanoseconds.
        var text = s.ToString().Replace(',', '.');
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end - dot - 1 > 7) text = text[..(dot + 8)] + text[end..];
        }
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t : null;
    }

    static DateTimeOffset? IsoTime(string? s) => s is null ? null : IsoTime(s.AsSpan());

    static RemoteLogLevel Word(string w) => w.ToUpperInvariant() switch
    {
        "EMERG" or "EMERGENCY" or "ALERT" or "CRIT" or "CRITICAL" or "FATAL" or "PANIC" or "DPANIC" => RemoteLogLevel.Critical,
        "ERR" or "ERROR" or "SEVERE" or "E" => RemoteLogLevel.Error,
        "WARN" or "WARNING" or "W" => RemoteLogLevel.Warning,
        "NOTICE" => RemoteLogLevel.Notice,
        "INFO" or "INFORMATION" or "INFORMATIONAL" or "I" => RemoteLogLevel.Info,
        "DEBUG" or "D" or "VERBOSE" => RemoteLogLevel.Debug,
        "TRACE" or "T" => RemoteLogLevel.Trace,
        _ => RemoteLogLevel.Unknown,
    };

    /// <summary>Where <paramref name="item"/> goes in <paramref name="sorted"/>: after every entry that sorts before or with it.</summary>
    public static int InsertAt(IReadOnlyList<RemoteLogEntry> sorted, RemoteLogEntry item) => InsertAt(sorted, item, e => e);

    /// <summary><see cref="InsertAt(IReadOnlyList{RemoteLogEntry}, RemoteLogEntry)"/> over rows that wrap entries.</summary>
    public static int InsertAt<T>(IReadOnlyList<T> sorted, RemoteLogEntry item, Func<T, RemoteLogEntry> entry)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Order.Compare(entry(sorted[mid]), item) <= 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

/// <summary>
/// The lines a log view holds, in <see cref="RemoteLogs.Order"/>, at most <see cref="Capacity"/>: a full buffer drops its oldest lines.
/// Several streams merge into one: a batch is sorted, then each line goes where its time puts it (appended, in the common case).
/// </summary>
// NOTE: capped at Capacity lines (50,000 by default) and the oldest are dropped, so a long follow keeps the recent past only; export
// writes what is held. The upgrade path is spilling older lines to a file under .postfree and paging them back in.
public sealed class RemoteLogBuffer(int capacity = 50_000)
{
    readonly List<RemoteLogEntry> _items = [];

    public int Capacity { get; } = capacity;
    public IReadOnlyList<RemoteLogEntry> Items => _items;
    public int Count => _items.Count;

    /// <summary>Adds a batch (any order); returns how many of the oldest lines fell out to stay within the capacity.</summary>
    public int Add(List<RemoteLogEntry> batch)
    {
        batch.Sort(RemoteLogs.Order);
        foreach (var e in batch)
        {
            if (_items.Count == 0 || RemoteLogs.Order.Compare(_items[^1], e) <= 0) _items.Add(e);
            else _items.Insert(RemoteLogs.InsertAt(_items, e), e);
        }
        var over = _items.Count - Capacity;
        if (over <= 0) return 0;
        _items.RemoveRange(0, over);
        return over;
    }

    /// <summary>Drops the lines of a stream that stopped (its <see cref="RemoteLogEntry.Source"/>).</summary>
    public void RemoveWhere(Predicate<RemoteLogEntry> match) => _items.RemoveAll(match);

    public void Clear() => _items.Clear();
}
