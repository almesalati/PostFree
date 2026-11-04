using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>One host of a broadcast: its state, exit code, time, and output (expandable).</summary>
public sealed partial class BroadcastRow(HostModel host) : ObservableObject
{
    /// <summary>Output kept per host for display and copy; the rest is dropped with a note.</summary>
    public const int MaxOutput = 256 * 1024;

    public HostModel Host { get; } = host;
    public string Name => Host.Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(StateBrush), nameof(IsProblem))]
    public partial BroadcastState State { get; private set; }
    [ObservableProperty] public partial int? ExitCode { get; private set; }
    [ObservableProperty] public partial string DurationText { get; private set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutput))]
    public partial string Output { get; private set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutput))]
    public partial string Error { get; private set; } = "";
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public bool HasOutput => Output.Length > 0 || Error.Length > 0;
    public bool IsProblem => State is BroadcastState.Failed or BroadcastState.Error or BroadcastState.Cancelled;

    public string StateText => State switch
    {
        BroadcastState.Running => "Running…",
        BroadcastState.Succeeded => "OK",
        BroadcastState.Failed => $"Exit {ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"}",
        BroadcastState.Error => "Error",
        BroadcastState.Cancelled => "Cancelled",
        _ => "Queued",
    };

    public string StateBrush => State switch
    {
        BroadcastState.Succeeded => "SystemFillColorSuccessBrush",
        BroadcastState.Failed or BroadcastState.Error => "SystemFillColorCriticalBrush",
        BroadcastState.Running => "SystemFillColorCautionBrush",
        _ => "TextFillColorDisabledBrush",
    };

    internal void Queue() => (State, ExitCode, DurationText, Output, Error, IsExpanded) = (BroadcastState.Queued, null, "", "", "", false);

    internal void Start() => State = BroadcastState.Running;

    internal void Finish(BroadcastOutcome o)
    {
        (ExitCode, Output, Error) = (o.ExitCode, Cap(o.Output), Cap(o.Error));
        DurationText = o.Duration == TimeSpan.Zero ? "" : o.Duration.TotalSeconds < 10 ? $"{o.Duration.TotalSeconds:0.00} s" : $"{o.Duration.TotalSeconds:0} s";
        State = o.State;
        OnPropertyChanged(nameof(StateText));
    }

    static string Cap(string s) => s.Length <= MaxOutput ? s : s[..MaxOutput] + $"\n… ({s.Length - MaxOutput:N0} more characters not shown)";
}

/// <summary>
/// Runs a command (typed, or a snippet) on many hosts at once, <see cref="Concurrency"/> at a time, in a document tab with one row
/// per host. Hosts of a production environment are confirmed first; variables resolve once, before the run, like a request's.
/// </summary>
public sealed partial class BroadcastTabViewModel : TabViewModel
{
    readonly HostsViewModel _hosts;
    readonly Func<HostModel, string, CancellationToken, Task<SshExecResult>>? _run;
    CancellationTokenSource? _cts;

    /// <param name="run">Runs the command on a host (tests); null runs it over the host's pooled SSH connection.</param>
    public BroadcastTabViewModel(WorkspaceViewModel owner, HostsViewModel hosts, IReadOnlyList<HostModel> targets, string? command,
        Func<HostModel, string, CancellationToken, Task<SshExecResult>>? run = null) : base(owner)
    {
        (_hosts, _run) = (hosts, run);
        foreach (var h in targets.DistinctBy(h => h.Id)) Rows.Add(new BroadcastRow(h));
        Title = $"Run on {Rows.Count} host{(Rows.Count == 1 ? "" : "s")}";
        LoadFields(command ?? "");
        Visible = Rows;
    }

    public ObservableCollection<BroadcastRow> Rows { get; } = [];

    /// <summary>The rows shown: all, or the problems only.</summary>
    [ObservableProperty] public partial IReadOnlyList<BroadcastRow> Visible { get; private set; }

    [ObservableProperty] public partial string Command { get; set; } = "";
    [ObservableProperty] public partial int Concurrency { get; set; } = 8;
    [ObservableProperty] public partial bool OnlyProblems { get; set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(RerunFailedCommand), nameof(CancelCommand))]
    public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial HostSnippet? Snippet { get; set; }

    public IReadOnlyList<HostSnippet> Snippets => _hosts.Snippets;

    /// <summary>The last run (tests wait on it).</summary>
    public Task Running { get; private set; } = Task.CompletedTask;

    partial void OnSnippetChanged(HostSnippet? value)
    {
        if (value is not null) Command = value.Command;
    }

    partial void OnOnlyProblemsChanged(bool value) => Refilter();

    void Refilter() => Visible = OnlyProblems ? [.. Rows.Where(r => r.IsProblem)] : Rows;

    static bool IsProduction(HostModel h) => h.Environment?.Trim().ToLowerInvariant() is "prod" or "production" or "live";

    [RelayCommand(CanExecute = nameof(CanRun))]
    Task Run() => Running = RunAsync(Rows.ToList());

    [RelayCommand(CanExecute = nameof(CanRun))]
    Task RerunFailed() => Running = RunAsync([.. Rows.Where(r => r.IsProblem)]);

    bool CanRun() => !IsRunning;

    async Task RunAsync(IReadOnlyList<BroadcastRow> rows)
    {
        if (rows.Count == 0 || Command.Trim().Length == 0) return;
        var prod = rows.Count(r => IsProduction(r.Host));
        if (prod > 0 && !await Ui.ConfirmAsync("Production hosts",
                $"{prod} of the {rows.Count} hosts {(prod == 1 ? "is" : "are")} in production ({string.Join(", ", rows.Where(r => IsProduction(r.Host)).Take(5).Select(r => r.Name))}{(prod > 5 ? ", …" : "")}).\n\nRun this on them?\n\n{Command.Trim()}",
                "Run on production", danger: true)) return;
        if (await _hosts.ResolveCommandAsync(Title, Command.Trim()) is not { } command) return;
        var run = _run ?? Runner();
        var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        foreach (var r in rows) r.Queue();
        Refilter();
        Summary = $"Running on {rows.Count} host{(rows.Count == 1 ? "" : "s")}…";
        try
        {
            await Task.Run(() => Broadcast.RunAsync(rows, Math.Clamp(Concurrency, 1, 64), (r, ct) => run(r.Host, command, ct),
                r => Ui.Post(r.Start), (r, o) => Ui.Post(() => r.Finish(o)), cts.Token));
            await Ui.InvokeAsync(() => { }); // the rows' last updates are queued before this
        }
        finally
        {
            IsRunning = false;
            _cts = null;
            foreach (var h in rows.Select(r => r.Host)) _hosts.MarkUsed(h);
            Summarize();
            Refilter();
        }
    }

    /// <summary>The hosts' targets, read now on the UI thread (environment, secrets); a host that can't resolve fails its row.</summary>
    Func<HostModel, string, CancellationToken, Task<SshExecResult>> Runner()
    {
        Dictionary<Guid, (SshTarget? Target, Exception? Error)> targets = [];
        foreach (var r in Rows)
        {
            try { targets[r.Host.Id] = (_hosts.Target(r.Host), null); }
            catch (InvalidOperationException ex) { targets[r.Host.Id] = (null, ex); }
        }
        var connections = _hosts.Connections;
        return (h, command, ct) => targets[h.Id] is { Target: { } t } ? connections.RunAsync(t, command, ct) : Task.FromException<SshExecResult>(targets[h.Id].Error!);
    }

    void Summarize()
    {
        int ok = 0, failed = 0, errors = 0, cancelled = 0;
        foreach (var r in Rows)
            switch (r.State)
            {
                case BroadcastState.Succeeded: ok++; break;
                case BroadcastState.Failed: failed++; break;
                case BroadcastState.Error: errors++; break;
                case BroadcastState.Cancelled: cancelled++; break;
            }
        List<string> parts = [$"{ok} OK"];
        if (failed > 0) parts.Add($"{failed} failed");
        if (errors > 0) parts.Add($"{errors} couldn't run");
        if (cancelled > 0) parts.Add($"{cancelled} cancelled");
        Summary = string.Join(" · ", parts);
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    void Cancel() => _cts?.Cancel();

    [RelayCommand]
    void ToggleRow(BroadcastRow? row)
    {
        if (row is { HasOutput: true }) row.IsExpanded = !row.IsExpanded;
    }

    /// <summary>Every host's result as text: a header line per host, then its output and error output.</summary>
    public string ResultsText()
    {
        var sb = new StringBuilder();
        foreach (var r in Visible)
        {
            sb.Append("== ").Append(r.Name).Append(" · ").Append(r.StateText).Append(r.DurationText.Length > 0 ? " · " + r.DurationText : "").Append('\n');
            if (r.Output.Length > 0) sb.Append(r.Output.TrimEnd('\n')).Append('\n');
            if (r.Error.Length > 0) sb.Append(r.Error.TrimEnd('\n')).Append('\n');
        }
        return sb.ToString();
    }

    [RelayCommand] Task CopyResults() => Ui.CopyTextAsync(ResultsText());

    [RelayCommand]
    async Task Export()
    {
        if (await Ui.PickSaveFileAsync("Export results", "broadcast.csv", "CSV|*.csv|Text|*.txt") is not { } path) return;
        string text;
        if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) text = ResultsText();
        else
        {
            var sb = new StringBuilder("host,state,exit_code,duration,output,error\n");
            static string Q(string s) => "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            foreach (var r in Visible)
                sb.Append(Q(r.Name)).Append(',').Append(r.State).Append(',').Append(r.ExitCode?.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Q(r.DurationText)).Append(',').Append(Q(r.Output)).Append(',').Append(Q(r.Error)).Append('\n');
            text = sb.ToString();
        }
        try { await Task.Run(() => File.WriteAllText(path, text)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ = Ui.AlertAsync("Export results", ex.Message); }
    }

    [RelayCommand] Task SaveAsSnippet() => _hosts.EditSnippetAsync(null, Command);

    public override void OnClosed()
    {
        _cts?.Cancel();
        base.OnClosed();
    }

    // The command is not a saved item: no dirty marker.
    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Command;
    protected override void SaveCore() { }
    protected override void Fill(object source) => Command = (string)source;
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
