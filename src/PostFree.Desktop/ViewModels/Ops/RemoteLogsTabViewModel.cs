using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.ServerOps;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>A line of the log view: the entry and what its row shows.</summary>
public sealed class RemoteLogRow(RemoteLogEntry e)
{
    public RemoteLogEntry Entry => e;
    public string TimeText => e.Time.ToLocalTime().ToString(e.Time.LocalDateTime.Date == DateTime.Today ? "HH:mm:ss.fff" : "MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    public string LevelText => RemoteLogsTabViewModel.LevelName(e.Level);
    public string Brush => e.Level switch
    {
        RemoteLogLevel.Critical or RemoteLogLevel.Error => "SystemFillColorCriticalBrush",
        RemoteLogLevel.Warning => "SystemFillColorCautionBrush",
        RemoteLogLevel.Notice => "AccentTextFillColorPrimaryBrush",
        RemoteLogLevel.Info => "TextFillColorSecondaryBrush",
        _ => "TextFillColorTertiaryBrush",
    };
    /// <summary>The message: problems in their colour, the rest as body text.</summary>
    public string TextBrush => e.Level switch
    {
        RemoteLogLevel.Critical or RemoteLogLevel.Error => "SystemFillColorCriticalBrush",
        RemoteLogLevel.Warning => "SystemFillColorCautionBrush",
        _ => "TextFillColorPrimaryBrush",
    };
    public string Source => e.Source;
    public string Origin => e.Origin;
    public string Text => e.Text;

    /// <summary>One line for copy and export.</summary>
    public string Line => $"{e.Time:O} {LevelText,-5} {e.Source}{(e.Origin.Length > 0 ? " " + e.Origin : "")}: {e.Text}";
}

/// <summary>A minimum-level chip of the log view.</summary>
public sealed partial class RemoteLevelChip(RemoteLogLevel level, string label, string tip) : ObservableObject
{
    public RemoteLogLevel Level => level;
    public string Label => label;
    public string Tip => tip;
    [ObservableProperty] public partial bool IsActive { get; set; }
}

/// <summary>One stream of a log view: a host's journal, a file on it, or a container's log, with the settings of its command.</summary>
public sealed partial class LogSourceViewModel(HostModel host) : ObservableObject
{
    internal CancellationTokenSource? Cts { get; set; }
    /// <summary>What its lines are tagged with (unique in the tab), fixed when it starts.</summary>
    internal string Label { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name))]
    public partial HostModel Host { get; set; } = host;

    public static string[] Kinds { get; } = ["Journal", "Log file", "Docker container"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(IsJournal), nameof(IsFile), nameof(IsDocker), nameof(PathHint))]
    public partial int KindIndex { get; set; }

    public LogSourceKind Kind => (LogSourceKind)KindIndex;
    public bool IsJournal => Kind == LogSourceKind.Journal;
    public bool IsFile => Kind == LogSourceKind.File;
    public bool IsDocker => Kind == LogSourceKind.Docker;
    public string PathHint => IsDocker ? "Container name or id" : "/var/log/syslog";

    [ObservableProperty][NotifyPropertyChangedFor(nameof(Name))] public partial string Unit { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Name))] public partial string Path { get; set; } = "";

    public static string[] Priorities { get; } = ["All priorities", "0 emerg", "1 alert", "2 crit", "3 err and above", "4 warning and above", "5 notice and above", "6 info and above", "7 debug"];
    [ObservableProperty] public partial int PriorityIndex { get; set; }
    [ObservableProperty] public partial string Since { get; set; } = "";
    [ObservableProperty] public partial string Until { get; set; } = "";
    [ObservableProperty] public partial bool ThisBoot { get; set; }
    [ObservableProperty] public partial string Lines { get; set; } = "500";
    /// <summary>Keep reading new lines (journalctl -f, tail -F, docker logs -f).</summary>
    [ObservableProperty] public partial bool Follow { get; set; } = true;
    /// <summary>Through sudo (files only root may read, a docker socket for root).</summary>
    [ObservableProperty] public partial bool UseSudo { get; set; }

    [ObservableProperty] public partial bool IsRunning { get; internal set; }
    [ObservableProperty] public partial string State { get; internal set; } = "Not started";

    /// <summary>Directory entries for the file picker (SFTP), folders with a trailing '/'.</summary>
    public ObservableCollection<string> Files { get; } = [];
    [ObservableProperty] public partial string FilesDirectory { get; internal set; } = "/var/log";

    public string Name => Kind switch
    {
        LogSourceKind.Journal => Unit.Trim().Length > 0 ? $"{Host.Name} · {Unit.Trim()}" : $"{Host.Name} · journal",
        LogSourceKind.File => $"{Host.Name} · {(Path.Trim().Length > 0 ? System.IO.Path.GetFileName(Path.Trim()) : "file")}",
        _ => $"{Host.Name} · {(Path.Trim().Length > 0 ? Path.Trim() : "container")}",
    };

    public LogQuery Query() => new()
    {
        Kind = Kind,
        Lines = int.TryParse(Lines, NumberStyles.Integer, CultureInfo.CurrentCulture, out var n) && n >= 0 ? n : 500,
        Follow = Follow,
        Unit = Unit,
        Priority = PriorityIndex == 0 ? null : PriorityIndex - 1,
        Since = Since,
        Until = Until,
        ThisBoot = ThisBoot,
        Path = Path,
    };

    public void Load(LogQuery q, bool sudo)
    {
        (KindIndex, Lines, Follow, Unit, PriorityIndex, Since, Until, ThisBoot, Path, UseSudo) =
            ((int)q.Kind, q.Lines.ToString(CultureInfo.CurrentCulture), q.Follow, q.Unit, q.Priority is { } p ? p + 1 : 0, q.Since, q.Until, q.ThisBoot, q.Path, sudo);
    }

    public LogSourceViewModel Copy()
    {
        var copy = new LogSourceViewModel(Host);
        copy.Load(Query(), UseSudo);
        return copy;
    }
}

/// <summary>
/// A log view (host menu > Logs): one or more streams (journal, files, containers, on any hosts) read by streaming execs, parsed on
/// the pool as they arrive, applied in batches (at most one UI step per 50 ms) into one list ordered by time, so several hosts'
/// streams merge. Level chips, text or regex search (matches highlighted), follow, pause, jump to a time, wrap, copy and export.
/// The list holds at most <see cref="RemoteLogBuffer.Capacity"/> lines.
/// </summary>
public sealed partial class RemoteLogsTabViewModel : TabViewModel
{
    readonly RemoteLogBuffer _buffer = new();
    readonly CancellationTokenSource _closed = new();
    readonly UiBatch<RemoteLogEntry> _incoming;
    readonly List<RemoteLogEntry> _held = [];
    CancellationTokenSource? _searchDelay;
    long _seq;
    int _filterSeq;
    bool _refiltering;

    public RemoteLogsTabViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Logs";
        _incoming = new UiBatch<RemoteLogEntry>(OnBatch, _closed.Token);
    }

    public string Icon => "TextBulletListSquare24";

    public ObservableCollection<LogSourceViewModel> Sources { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSource))]
    public partial LogSourceViewModel? SelectedSource { get; set; }

    public bool HasSelectedSource => SelectedSource is not null;

    /// <summary>Hosts a source can read from.</summary>
    public IReadOnlyList<HostModel> HostChoices => Owner.Hosts.Hosts;

    /// <summary>More than one stream: rows show where each line came from.</summary>
    [ObservableProperty] public partial bool ShowSource { get; private set; }

    public RowList<RemoteLogRow> Rows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRow))]
    [NotifyCanExecuteChangedFor(nameof(CopyRowCommand))]
    public partial RemoteLogRow? SelectedRow { get; set; }

    public bool HasSelectedRow => SelectedRow is not null;

    /// <summary>New rows were appended (the view scrolls to the end while following).</summary>
    public event Action? Appended;

    /// <summary>Jump to time found this row (the view scrolls it into view).</summary>
    public event Action<RemoteLogRow>? ScrollRequested;

    public RemoteLevelChip[] Levels { get; } =
    [
        new(RemoteLogLevel.Unknown, "All", "Every line") { IsActive = true },
        new(RemoteLogLevel.Debug, "Debug", "Debug and above"),
        new(RemoteLogLevel.Info, "Info", "Info and above (lines without a level count as info)"),
        new(RemoteLogLevel.Warning, "Warning", "Warnings and above"),
        new(RemoteLogLevel.Error, "Error", "Errors and critical"),
    ];

    RemoteLogLevel MinLevel => Levels.FirstOrDefault(c => c.IsActive)?.Level ?? RemoteLogLevel.Unknown;

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool IsRegex { get; set; }
    /// <summary>The search as a pattern for highlighting matches (null: no search).</summary>
    [ObservableProperty] public partial Regex? Highlight { get; private set; }
    [ObservableProperty] public partial string? SearchError { get; private set; }

    [ObservableProperty] public partial bool IsFollowing { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseText))]
    public partial bool IsPaused { get; set; }

    public string PauseText => IsPaused ? "Resume" : "Pause";
    [ObservableProperty] public partial string PendingText { get; private set; } = "";
    [ObservableProperty] public partial bool IsWrapped { get; set; }
    [ObservableProperty] public partial string JumpTo { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    partial void OnSearchChanged(string value) => SearchSoon();
    partial void OnIsRegexChanged(bool value) => SearchSoon();

    partial void OnIsPausedChanged(bool value)
    {
        if (!value) ApplyHeld();
    }

    public static string LevelName(RemoteLogLevel level) => level switch
    {
        RemoteLogLevel.Critical => "CRIT",
        RemoteLogLevel.Error => "ERROR",
        RemoteLogLevel.Warning => "WARN",
        RemoteLogLevel.Notice => "NOTE",
        RemoteLogLevel.Info => "INFO",
        RemoteLogLevel.Debug => "DEBUG",
        RemoteLogLevel.Trace => "TRACE",
        _ => "",
    };

    // ---- sources ----

    /// <summary>Adds a stream and starts it.</summary>
    public LogSourceViewModel AddAndStart(HostModel host, LogQuery query, bool sudo = false)
    {
        var source = new LogSourceViewModel(host);
        source.Load(query, sudo);
        Sources.Add(source);
        SelectedSource = source;
        Start(source);
        return source;
    }

    /// <summary>A new stream like the selected one (change its host, kind or target, then Apply).</summary>
    [RelayCommand]
    void AddSource()
    {
        var source = SelectedSource?.Copy() ?? (HostChoices.FirstOrDefault() is { } h ? new LogSourceViewModel(h) : null);
        if (source is null) return;
        Sources.Add(source);
        SelectedSource = source;
    }

    /// <summary>(Re)starts the selected stream with its settings; its earlier lines go.</summary>
    [RelayCommand]
    void Apply()
    {
        if (SelectedSource is { } source) Start(source);
    }

    [RelayCommand]
    void RemoveSource(LogSourceViewModel? source)
    {
        source ??= SelectedSource;
        if (source is null) return;
        StopStream(source, dropLines: true);
        Sources.Remove(source);
        if (SelectedSource == source) SelectedSource = Sources.FirstOrDefault();
        UpdateTitle();
    }

    [RelayCommand]
    void StopSource(LogSourceViewModel? source)
    {
        if ((source ?? SelectedSource) is { } s) StopStream(s, dropLines: false);
    }

    void Start(LogSourceViewModel source)
    {
        StopStream(source, dropLines: true);
        var host = Owner.Hosts.Tree.Find(source.Host.Id) ?? source.Host;
        var query = source.Query();
        if (query.Kind != LogSourceKind.Journal && query.Path.Trim().Length == 0)
        {
            source.State = query.Kind == LogSourceKind.File ? "Choose a file." : "Enter a container.";
            return;
        }
        var label = source.Name;
        for (var n = 2; Sources.Any(s => s != source && s.IsRunning && s.Label == label); n++) label = $"{source.Name} #{n}";
        source.Label = label;
        var command = RemoteLogs.Command(query);
        string? input = null;
        if (source.UseSudo) (command, input) = Sudo.Build(command, Owner.Hosts.Password(host), host.User?.Trim() == "root");
        var cts = source.Cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        (source.IsRunning, source.State) = (true, "Reading…");
        UpdateTitle();
        var kind = query.Kind;
        Task<int?> run;
        try
        {
            run = Owner.RemoteExec(host).StreamAsync(command, input,
                line => _incoming.Report(RemoteLogs.Parse(kind, line, Interlocked.Increment(ref _seq), label, DateTimeOffset.Now)), cts.Token);
        }
        catch (InvalidOperationException ex) // the host's jump hosts are missing or loop
        {
            (source.IsRunning, source.State) = (false, ex.Message);
            return;
        }
        _ = ObserveAsync(source, run, cts);
    }

    async Task ObserveAsync(LogSourceViewModel source, Task<int?> run, CancellationTokenSource cts)
    {
        string state;
        try
        {
            var code = await run;
            state = code is null or 0 ? "Ended" : $"Ended with exit code {code}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { return; }
        catch (Exception ex) when (SshConnections.IsConnectError(ex)) { state = SshConnections.Describe(ex); }
        _incoming.Flush();
        if (source.Cts != cts) return;
        (source.IsRunning, source.State) = (false, state);
    }

    void StopStream(LogSourceViewModel source, bool dropLines)
    {
        source.Cts?.Cancel();
        source.Cts = null;
        if (source.IsRunning) (source.IsRunning, source.State) = (false, "Stopped");
        if (!dropLines) return;
        var label = source.Label;
        _buffer.RemoveWhere(e => e.Source == label);
        _held.RemoveAll(e => e.Source == label);
        Refilter();
    }

    void UpdateTitle()
    {
        ShowSource = Sources.Count > 1;
        Title = Sources.Count switch
        {
            0 => "Logs",
            1 => $"Logs · {Sources[0].Name}",
            _ => $"Logs · {string.Join(", ", Sources.Select(s => s.Host.Name).Distinct())}",
        };
    }

    /// <summary>Lists a folder of the host (SFTP) for the file picker; a folder entry opens it.</summary>
    [RelayCommand]
    async Task Browse(string? entry)
    {
        if (SelectedSource is not { } source) return;
        var dir = source.FilesDirectory;
        if (entry is { Length: > 0 })
        {
            if (!entry.EndsWith('/'))
            {
                source.Path = dir.TrimEnd('/') + "/" + entry;
                return;
            }
            dir = entry == "../" ? (System.IO.Path.GetDirectoryName(dir.TrimEnd('/'))?.Replace('\\', '/') is { Length: > 0 } up ? up : "/") : dir.TrimEnd('/') + "/" + entry.TrimEnd('/');
        }
        try
        {
            var names = await Owner.RemoteExec(Owner.Hosts.Tree.Find(source.Host.Id) ?? source.Host).ListAsync(dir, _closed.Token);
            source.FilesDirectory = dir;
            source.Files.Clear();
            if (dir != "/") source.Files.Add("../");
            foreach (var n in names) source.Files.Add(n);
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex) || ex is Renci.SshNet.Common.SftpPathNotFoundException or Renci.SshNet.Common.SftpPermissionDeniedException)
        {
            source.State = $"Couldn't list {dir}: {SshConnections.Describe(ex)}";
        }
    }

    // ---- lines ----

    void OnBatch(List<RemoteLogEntry> batch)
    {
        if (IsPaused || _refiltering)
        {
            _held.AddRange(batch);
            if (_held.Count > _buffer.Capacity) _held.RemoveRange(0, _held.Count - _buffer.Capacity);
            PendingText = IsPaused ? $"{_held.Count:N0} new" : "";
            return;
        }
        Add(batch);
    }

    void ApplyHeld()
    {
        PendingText = "";
        if (_held.Count == 0) return;
        var held = _held.ToList();
        _held.Clear();
        Add(held);
    }

    /// <summary>Into the buffer, and the lines the filters let through into the list where their time puts them.</summary>
    void Add(List<RemoteLogEntry> batch)
    {
        var dropped = _buffer.Add(batch); // sorts the batch
        var first = _buffer.Count > 0 ? _buffer.Items[0] : null;
        if (dropped > 0 && first is not null)
        {
            var n = 0;
            while (n < Rows.Count && RemoteLogs.Order.Compare(Rows[n].Entry, first) < 0) n++;
            Rows.RemoveFirst(n);
        }
        var (min, regex) = (MinLevel, Highlight);
        List<RemoteLogRow> append = [];
        foreach (var e in batch)
        {
            if (!Shows(e, min, regex) || first is null || RemoteLogs.Order.Compare(e, first) < 0) continue; // filtered out, or already dropped
            if (append.Count == 0 && Rows.Count > 0 && RemoteLogs.Order.Compare(Rows[^1].Entry, e) > 0)
                Rows.Insert(RemoteLogs.InsertAt(Rows, e, r => r.Entry), new RemoteLogRow(e)); // an older line of another stream
            else append.Add(new RemoteLogRow(e));
        }
        Rows.AddRange(append);
        UpdateSummary();
        if (append.Count > 0) Appended?.Invoke();
    }

    static bool Shows(RemoteLogEntry e, RemoteLogLevel min, Regex? regex) =>
        (min == RemoteLogLevel.Unknown || (e.Level == RemoteLogLevel.Unknown ? RemoteLogLevel.Info : e.Level) >= min)
        && (regex is null || Matches(regex, e.Text) || e.Origin.Length > 0 && Matches(regex, e.Origin));

    /// <summary>A pattern that times out on a line doesn't match it.</summary>
    static bool Matches(Regex regex, string text)
    {
        try { return regex.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    void UpdateSummary() =>
        Summary = Rows.Count == _buffer.Count ? $"{Rows.Count:N0} lines" : $"{Rows.Count:N0} of {_buffer.Count:N0} lines";

    /// <summary>The list again from the buffer for the current filters, matched on the pool; lines arriving meanwhile wait, then follow.</summary>
    void Refilter()
    {
        var seq = ++_filterSeq;
        var snapshot = _buffer.Items.ToArray();
        var (min, regex) = (MinLevel, Highlight);
        _refiltering = true;
        _ = Task.Run(() => snapshot.Where(e => Shows(e, min, regex)).Select(e => new RemoteLogRow(e)).ToList()).ContinueWith(t => Ui.Post(() =>
        {
            if (seq != _filterSeq) return;
            _refiltering = false;
            if (t.IsCompletedSuccessfully)
            {
                Rows.ReplaceAll(t.Result);
                SelectedRow = null;
            }
            UpdateSummary();
            if (!IsPaused) ApplyHeld();
            Appended?.Invoke();
        }), TaskScheduler.Default);
    }

    [RelayCommand]
    void SelectLevel(RemoteLevelChip? chip)
    {
        if (chip is null) return;
        foreach (var c in Levels) c.IsActive = false;
        chip.IsActive = true; // also re-checks a chip clicked while active
        Refilter();
    }

    /// <summary>Debounced: the list is matched again 250 ms after the last keystroke.</summary>
    void SearchSoon()
    {
        _searchDelay?.Cancel();
        _searchDelay?.Dispose();
        var cts = _searchDelay = new();
        _ = Task.Delay(250, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(ApplySearch); }, TaskScheduler.Default);
    }

    void ApplySearch()
    {
        var text = Search.Trim();
        Regex? regex = null;
        SearchError = null;
        if (text.Length > 0)
            try
            {
                // A timeout keeps a catastrophic pattern from hanging the matching.
                regex = new Regex(IsRegex ? text : Regex.Escape(text), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            }
            catch (ArgumentException ex)
            {
                SearchError = ex.Message;
                return;
            }
        Highlight = regex;
        Refilter();
    }

    [RelayCommand] void TogglePause() => IsPaused = !IsPaused;

    [RelayCommand]
    void Clear()
    {
        _buffer.Clear();
        _held.Clear();
        Rows.ReplaceAll([]);
        UpdateSummary();
    }

    /// <summary>The first line at or after the time typed ("14:05", "14:05:30", "2024-05-01 14:05"); following stops.</summary>
    [RelayCommand]
    void Jump()
    {
        var text = JumpTo.Trim();
        DateTimeOffset at;
        if (TimeSpan.TryParse(text, CultureInfo.CurrentCulture, out var tod) && tod < TimeSpan.FromDays(1)) at = new DateTimeOffset(DateTime.Today + tod);
        else if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dt)) at = new DateTimeOffset(dt);
        else
        {
            SearchError = $"Not a time: {text}";
            return;
        }
        SearchError = null;
        if (Rows.Count == 0) return;
        var i = RemoteLogs.InsertAt(Rows, new RemoteLogEntry(long.MinValue, at, RemoteLogLevel.Unknown, "", ""), r => r.Entry);
        var row = Rows[Math.Min(i, Rows.Count - 1)];
        IsFollowing = false;
        SelectedRow = row;
        ScrollRequested?.Invoke(row);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRow))]
    Task CopyRow() => SelectedRow is { } row ? Ui.CopyTextAsync(row.Line) : Task.CompletedTask;

    /// <summary>Writes the listed lines to a file, off the UI thread.</summary>
    [RelayCommand]
    async Task Export()
    {
        if (Rows.Count == 0) return;
        var rows = Rows.ToArray();
        if (await Ui.PickSaveFileAsync("Export log", $"postfree-log-{DateTime.Now:yyyyMMdd-HHmmss}.log", "Log files|*.log|Text files|*.txt") is not { } path) return;
        try
        {
            await Task.Run(async () =>
            {
                await using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
                foreach (var row in rows) await writer.WriteLineAsync(row.Line);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SearchError = $"Couldn't export: {ex.Message}"; }
    }

    public override void OnClosed()
    {
        _closed.Cancel();
        _searchDelay?.Cancel();
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
