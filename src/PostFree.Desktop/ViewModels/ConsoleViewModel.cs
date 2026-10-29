using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Scripting;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspace console (Console panel): every send of this session in order, as Postman's console shows it. A network entry
/// per request (the request's own and each <c>pm.sendRequest</c>), expandable to the headers and bodies as sent and received,
/// with script logs, failed tests and errors in between, each error with a hint (<see cref="Diagnosis"/>). Entries are built
/// on the pool (<see cref="ConsoleEntry.FromRun"/>); only <see cref="Add"/> runs on the UI thread.
/// </summary>
public sealed partial class ConsoleViewModel : ObservableObject
{
    /// <summary>Oldest entries go first past this, so a long session or a big collection run stays bounded.</summary>
    public const int MaxEntries = 2000;

    readonly List<ConsoleEntry> _all = [];

    /// <summary>The entries the filters and search let through.</summary>
    public ObservableCollection<ConsoleEntry> Visible { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool ShowNetwork { get; set; } = true;
    [ObservableProperty] public partial bool ShowLogs { get; set; } = true;
    [ObservableProperty] public partial bool ShowWarnings { get; set; } = true;
    [ObservableProperty] public partial bool ShowErrors { get; set; } = true;
    [ObservableProperty] public partial bool ShowTimestamps { get; set; } = true;

    public int Count => _all.Count;
    public int ErrorCount { get; private set; }
    public int WarningCount { get; private set; }
    public bool HasErrors => ErrorCount > 0;
    public bool HasWarnings => WarningCount > 0;
    public bool IsEmpty => _all.Count == 0;
    public bool NothingMatches => _all.Count > 0 && Visible.Count == 0;

    partial void OnSearchChanged(string value) => Refilter();
    partial void OnShowNetworkChanged(bool value) => Refilter();
    partial void OnShowLogsChanged(bool value) => Refilter();
    partial void OnShowWarningsChanged(bool value) => Refilter();
    partial void OnShowErrorsChanged(bool value) => Refilter();

    public void Add(IReadOnlyList<ConsoleEntry> entries)
    {
        if (entries.Count == 0) return;
        foreach (var e in entries)
        {
            _all.Add(e);
            Tally(e, 1);
            if (Matches(e)) Visible.Add(e);
        }
        if (_all.Count > MaxEntries)
        {
            var drop = _all.Count - MaxEntries;
            for (var i = 0; i < drop; i++)
            {
                Tally(_all[i], -1);
                if (Visible.Count > 0 && ReferenceEquals(Visible[0], _all[i])) Visible.RemoveAt(0);
            }
            _all.RemoveRange(0, drop);
        }
        Changed();
    }

    void Tally(ConsoleEntry e, int delta)
    {
        if (e.Level == ConsoleLevel.Error) ErrorCount += delta;
        else if (e.Level == ConsoleLevel.Warn) WarningCount += delta;
    }

    bool Matches(ConsoleEntry e) =>
        e.Level switch
        {
            ConsoleLevel.Network => ShowNetwork,
            ConsoleLevel.Warn => ShowWarnings,
            ConsoleLevel.Error => ShowErrors,
            _ => ShowLogs,
        }
        && (Search.Length == 0 || e.Contains(Search));

    void Refilter()
    {
        Visible.Clear();
        foreach (var e in _all) if (Matches(e)) Visible.Add(e);
        OnPropertyChanged(nameof(NothingMatches));
    }

    void Changed()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(NothingMatches));
    }

    [RelayCommand]
    void Clear()
    {
        _all.Clear();
        Visible.Clear();
        ErrorCount = WarningCount = 0;
        Changed();
    }

    [RelayCommand] void CopyAll() => _ = Ui.CopyTextAsync(string.Join("\n", Visible.Select(e => e.ToText(ShowTimestamps))));
    [RelayCommand] static void Copy(ConsoleEntry? e) { if (e is not null) _ = Ui.CopyTextAsync(e.ToText(true)); }
    [RelayCommand] static void CopyUrl(ConsoleEntry? e) { if (e?.Url is { } url) _ = Ui.CopyTextAsync(url); }
    [RelayCommand] static void CopyResponseBody(ConsoleEntry? e) { if (e?.ResponseBody is { } body) _ = Ui.CopyTextAsync(body); }
    [RelayCommand] void ExpandAll() { foreach (var e in Visible) if (e.HasDetails) e.IsExpanded = true; }
    [RelayCommand] void CollapseAll() { foreach (var e in Visible) e.IsExpanded = false; }
}

public enum ConsoleLevel { Log, Info, Debug, Warn, Error, Network }

/// <summary>One console row: a log line, or a network exchange whose details expand under it.</summary>
public sealed partial class ConsoleEntry : ObservableObject
{
    /// <summary>Bodies shown per entry; the whole body stays in the response pane.</summary>
    const int BodyPreview = 16 * 1024, PrettyUpTo = 256 * 1024;

    public ConsoleEntry(ConsoleLevel level, string text, string? source, DateTime time)
    {
        Level = level;
        Text = text;
        Source = source;
        TimeText = time.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }

    public ConsoleLevel Level { get; }
    /// <summary>"log", "info", "warn", "error", "network": the row's style class.</summary>
    public string LevelClass => Level.ToString().ToLowerInvariant();
    /// <summary>The line, or "GET https://…" for a network entry.</summary>
    public string Text { get; }
    /// <summary>The request that logged or sent it.</summary>
    public string? Source { get; }
    public string TimeText { get; }
    public bool IsNetwork => Level == ConsoleLevel.Network;

    // Network
    public string? Method { get; private init; }
    public string? Url { get; private init; }
    public int StatusCode { get; private init; }
    public string Status { get; private init; } = "";
    public string Elapsed { get; private init; } = "";
    public string Size { get; private init; } = "";
    public string? RequestHeaders { get; private init; }
    public string? RequestBody { get; private init; }
    public string? ResponseHeaders { get; private init; }
    public string? ResponseBody { get; private init; }
    /// <summary>What probably went wrong and what to try (<see cref="Diagnosis"/>).</summary>
    public string? Hint { get; private init; }
    /// <summary>Made by <c>pm.sendRequest</c> rather than the request itself.</summary>
    public bool FromScript { get; private init; }

    public bool HasDetails => RequestHeaders is not null || ResponseHeaders is not null || RequestBody is not null || ResponseBody is not null;
    public bool HasHint => Hint is not null;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [RelayCommand] void ToggleExpanded() => IsExpanded = HasDetails && !IsExpanded;

    public bool Contains(string search) =>
        Text.Contains(search, StringComparison.OrdinalIgnoreCase) || Source?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
        || Status.Contains(search, StringComparison.OrdinalIgnoreCase) || Hint?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
        || RequestHeaders?.Contains(search, StringComparison.OrdinalIgnoreCase) == true || ResponseHeaders?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
        || RequestBody?.Contains(search, StringComparison.OrdinalIgnoreCase) == true || ResponseBody?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    public string ToText(bool timestamps)
    {
        var sb = new StringBuilder();
        if (timestamps) sb.Append(TimeText).Append("  ");
        sb.Append(Text);
        if (IsNetwork) sb.Append("  ").Append(Status).Append("  ").Append(Elapsed).Append("  ").Append(Size);
        if (Source is not null) sb.Append("  (").Append(Source).Append(')');
        if (Hint is not null) sb.Append("\n  Hint: ").Append(Hint);
        if (!IsNetwork) return sb.ToString();
        void Section(string title, string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            sb.Append("\n  ").Append(title).Append('\n');
            foreach (var line in text.Split('\n')) sb.Append("    ").Append(line).Append('\n');
        }
        Section("Request headers", RequestHeaders);
        Section("Request body", RequestBody);
        Section("Response headers", ResponseHeaders);
        Section("Response body", ResponseBody);
        return sb.ToString().TrimEnd();
    }

    public static ConsoleEntry Log(string line, string? source, DateTime time)
    {
        var (level, text) = line switch
        {
            _ when line.StartsWith("[error] ", StringComparison.Ordinal) => (ConsoleLevel.Error, line[8..]),
            _ when line.StartsWith("[warn] ", StringComparison.Ordinal) => (ConsoleLevel.Warn, line[7..]),
            _ when line.StartsWith("[info] ", StringComparison.Ordinal) => (ConsoleLevel.Info, line[7..]),
            _ when line.StartsWith("[debug] ", StringComparison.Ordinal) => (ConsoleLevel.Debug, line[8..]),
            _ => (ConsoleLevel.Log, line),
        };
        return new(level, text, source, time);
    }

    /// <summary>A network entry for one exchange; <paramref name="response"/> null when it failed with <paramref name="error"/>.</summary>
    public static ConsoleEntry Network(string method, string url, ResponseData? response, string? error, string? source, DateTime time, bool fromScript = false)
    {
        var failed = response is null;
        return new(ConsoleLevel.Network, $"{method} {url}", source, time)
        {
            Method = method,
            Url = url,
            FromScript = fromScript,
            StatusCode = response?.StatusCode ?? 0,
            Status = response is { } r ? $"{r.StatusCode} {r.ReasonPhrase}".Trim() : "Error",
            Elapsed = response is { } t ? ResponseViewModel.Ms(t.Elapsed) : "",
            Size = response is { } s ? ResponseViewModel.FormatSize(s.Body.Length) : "",
            RequestHeaders = response?.SentHeaders is { Count: > 0 } sent ? Lines(sent) : null,
            RequestBody = response?.SentBody,
            ResponseHeaders = response is { Headers.Count: > 0 } h ? Lines(h.Headers) : null,
            ResponseBody = response is { Body.Length: > 0 } b ? Preview(b.Body) : failed ? error : null,
            Hint = Diagnosis.For(error, response),
        };
    }

    /// <summary>The console rows of one run, in order: pre-request logs, the script's sends as they happened, the request,
    /// post-response logs, failed tests and the error.</summary>
    public static IReadOnlyList<ConsoleEntry> FromRun(RunResult r, string? source = null)
    {
        source ??= r.Request.Name;
        var now = DateTime.Now;
        List<ConsoleEntry> list = [];
        var exchanges = r.Exchanges;
        int next = 0, pre = Math.Clamp(r.PreRequestConsoleCount, 0, r.Console.Count);
        void ExchangesUpTo(int index)
        {
            for (; next < exchanges.Count && exchanges[next].ConsoleIndex <= index; next++)
            {
                var x = exchanges[next];
                // The run's time, as its log lines have (scripts don't time-stamp them): the rows read in order.
                list.Add(Network(x.Method, x.Url, x.Response, x.Error, source, now, fromScript: true));
            }
        }
        for (var i = 0; i < r.Console.Count; i++)
        {
            ExchangesUpTo(i);
            if (i == pre) AddMain();
            list.Add(Log(r.Console[i], source, now));
        }
        ExchangesUpTo(int.MaxValue);
        if (pre == r.Console.Count) AddMain();
        foreach (var t in r.Tests.Where(t => !t.Passed))
            list.Add(new(ConsoleLevel.Error, $"Test failed: {t.Name}{(t.Error is null ? "" : ": " + t.Error)}", source, now));
        return list;

        void AddMain()
        {
            var response = r.OriginalResponse ?? r.Response;
            // A pre-request script error stops the run before the send: no network entry, only the error.
            if (response is null && r.Error is null) return;
            if (response is null)
            {
                list.Add(new(ConsoleLevel.Error, r.Error!, source, now) { Hint = Diagnosis.ForError(r.Error) });
                return;
            }
            list.Add(Network(response.SentMethod ?? r.Request.Method, response.RequestUrl ?? r.Request.Url, response, null, source, now));
            if (r.Error is not null) list.Add(new(ConsoleLevel.Error, r.Error, source, now));
            if (Diagnosis.UnresolvedVariables(response) is [_, ..] names)
                list.Add(new(ConsoleLevel.Warn, "Unresolved variables: " + string.Join(", ", names.Select(n => "{{" + n + "}}")), source, now));
        }
    }

    static string Lines(IReadOnlyList<KeyValuePair<string, string>> headers) => string.Join("\n", headers.Select(h => $"{h.Key}: {h.Value}"));

    static string Preview(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, body.Length <= PrettyUpTo ? body.Length : BodyPreview));
        if (body.Length <= PrettyUpTo && RequestTabViewModel.PrettyJson(text) is { } pretty) text = pretty;
        return text.Length <= BodyPreview ? text : string.Concat(text.AsSpan(0, BodyPreview), $"\n… ({ResponseViewModel.FormatSize(body.Length)} in all, see the response pane)");
    }
}
