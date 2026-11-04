using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.ServerOps;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>A line of the server health summary (<see cref="LinuxStats.Assess"/>); Show opens its section.</summary>
public sealed record OpsHealthLine(OpsFinding Item)
{
    public bool IsOk => Item.Severity == OpsSeverity.Ok;
    public bool IsWarning => Item.Severity == OpsSeverity.Warning;
    public bool IsCritical => Item.Severity == OpsSeverity.Critical;
    public bool HasLink => Item.Section > 0;
}

/// <summary>A filesystem row of the overview: use as text and as a bar.</summary>
public sealed record DiskRow(DiskUsage Disk)
{
    public string Mount => Disk.Mount;
    public string Detail => $"{Disk.Filesystem} · {Disk.Type} · {LinuxStats.Kb(Disk.UsedKb)} used of {LinuxStats.Kb(Disk.SizeKb)}, {LinuxStats.Kb(Disk.AvailableKb)} free";
    public double Percent => Disk.UsePercent;
    public string PercentText => $"{Disk.UsePercent} %";
    public bool IsFull => Disk.UsePercent >= 90;
}

/// <summary>
/// A host's server tab (host menu > Manage server): Overview (facts, health, live charts), Services (systemd), Processes, Ports and
/// Docker, all over the workspace's SSH connection to it. Linux only; another system gets a note. While the tab shows
/// (<see cref="Start"/> / <see cref="Stop"/>, from the view), the section on screen is read again every few seconds: the overview's
/// counters with one exec (<see cref="LinuxStats.SampleCommand"/>), the process table with another; the other sections on demand.
/// Changes run through sudo (<see cref="Sudo"/>) unless the login is root; on production hosts the destructive ones ask first.
/// </summary>
public sealed partial class ServerTabViewModel : TabViewModel
{
    public const int OverviewTab = 0, ServicesTab = 1, ProcessesTab = 2, PortsTab = 3, DockerTab = 4;
    const int HistoryLength = 60;

    CancellationTokenSource? _live;
    readonly CancellationTokenSource _closed = new();
    DateTime _factsAt;
    ProcSample? _lastSample;
    readonly List<double> _cpu = [], _mem = [], _rx = [], _tx = [], _read = [], _write = [];

    public ServerTabViewModel(WorkspaceViewModel owner, HostModel host, IRemoteExec exec) : base(owner)
    {
        (Host, Exec, Title) = (host, exec, host.Name);
        if (host.Os is HostOs.Windows)
            // NOTE: Linux only. Windows over SSH is the upgrade path: the same sections from PowerShell (Get-CimInstance, Get-Service,
            // Get-Process, Get-NetTCPConnection, Get-WinEvent), run as `powershell -NoProfile -Command` and parsed from ConvertTo-Json.
            Unsupported = "Server management covers Linux hosts. This host is marked as Windows: use the terminal or remote desktop.";
    }

    public HostModel Host { get; }
    internal IRemoteExec Exec { get; }
    public string Icon => "Server24";

    /// <summary>prod / production / live: stop, restart, disable and kill ask first.</summary>
    public bool IsProduction => Host.Environment?.Trim().ToLowerInvariant() is "prod" or "production" or "live";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLinux), nameof(HasDocker))]
    public partial LinuxFacts? Facts { get; private set; }

    /// <summary>Why the sections are off (not Linux), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnsupported), nameof(IsLinux))]
    public partial string? Unsupported { get; private set; }

    public bool IsUnsupported => Unsupported is not null;
    public bool IsLinux => Facts?.IsLinux == true && Unsupported is null;
    public bool HasDocker => Facts?.HasDocker == true;

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; set; }
    /// <summary>The result of the last action ("nginx.service restarted").</summary>
    [ObservableProperty] public partial string Status { get; private set; } = "";

    public string[] Intervals { get; } = ["2 s", "3 s", "5 s", "10 s"];
    /// <summary>How often the section on screen is read again.</summary>
    [ObservableProperty] public partial string Interval { get; set; } = "3 s";
    TimeSpan Every => TimeSpan.FromSeconds(int.Parse(Interval.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture));

    // ---- live while shown ----

    /// <summary>The tab is on screen: facts (once, or when over a minute old), then the section on screen every <see cref="Interval"/>.</summary>
    public void Start()
    {
        if (_live is not null || IsUnsupported) return;
        var cts = _live = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _ = LoopAsync(cts.Token);
    }

    public void Stop()
    {
        _live?.Cancel();
        _live = null;
    }

    async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            if (Facts is null || DateTime.UtcNow - _factsAt > TimeSpan.FromMinutes(1)) await LoadFactsAsync(ct);
            if (!IsLinux) return;
            _ = LoadSectionAsync(SubTab, ct);
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(Every, ct);
                if (SubTab == OverviewTab) await SampleAsync(ct);
                else if (SubTab == ProcessesTab && !IsProcessesPaused) await LoadProcessesAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(SubTab) && _live is { } live && IsLinux) _ = LoadSectionAsync(SubTab, live.Token);
    }

    /// <summary>Reads the section now (the overview's sample, or a section's list when it has none yet or <paramref name="force"/>).</summary>
    Task LoadSectionAsync(int section, CancellationToken ct, bool force = false) => section switch
    {
        OverviewTab => SampleAsync(ct),
        ServicesTab when force || _units.Count == 0 => LoadServicesAsync(ct),
        ProcessesTab => LoadProcessesAsync(ct),
        PortsTab when force || Sockets.Count == 0 => LoadPortsAsync(ct),
        DockerTab when force || Containers.Count == 0 => LoadContainersAsync(ct),
        _ => Task.CompletedTask,
    };

    /// <summary>F5: the facts and the section on screen again.</summary>
    [RelayCommand]
    async Task Refresh()
    {
        if (IsUnsupported) return;
        var ct = _live?.Token ?? _closed.Token;
        try
        {
            await LoadFactsAsync(ct);
            if (IsLinux) await LoadSectionAsync(SubTab, ct, force: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Runs a read on the host: the result, or null with <see cref="Error"/> set (connect and command failures alike).</summary>
    internal async Task<SshExecResult?> ReadAsync(string command, CancellationToken ct, string? input = null)
    {
        try
        {
            var r = await Exec.RunAsync(command, input, ct);
            if (Error is not null && r.Succeeded) Error = null;
            return r;
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex) && !ct.IsCancellationRequested)
        {
            Error = SshConnections.Describe(ex);
            return null;
        }
    }

    async Task LoadFactsAsync(CancellationToken ct)
    {
        IsBusy = true;
        try
        {
            if (await ReadAsync(LinuxStats.FactsCommand, ct) is not { } r) return;
            var facts = await Task.Run(() => LinuxStats.ParseFacts(r.Output), ct);
            _factsAt = DateTime.UtcNow;
            Facts = facts;
            if (!facts.IsLinux)
            {
                Unsupported = facts.Kernel.Length > 0
                    ? $"Server management covers Linux hosts; this one runs {facts.Kernel}. Use the terminal for it."
                    : "Server management covers Linux hosts; this one didn't answer like a POSIX shell (Windows?). Use the terminal or remote desktop.";
                Stop();
                return;
            }
            Error = null;
            Cards =
            [
                new("System", facts.OsName.Length > 0 ? facts.OsName : facts.Kernel),
                new("Kernel", $"{facts.KernelRelease} {facts.Machine}".Trim()),
                new("Host name", facts.HostName),
                new("Up", LinuxStats.Duration(facts.Uptime)),
                new("CPU", facts.CpuCount > 0 ? $"{facts.CpuCount} × {(facts.CpuModel.Length > 0 ? facts.CpuModel : "CPU")}" : facts.CpuModel),
                new("Signed in as", facts.IsRoot ? $"{facts.User} (root)" : facts.User),
            ];
            Disks = [.. facts.Disks.Select(d => new DiskRow(d))];
            Interfaces = [.. facts.Interfaces.Select(i => new NetworkField(i.Name, string.Join("  ", i.Addresses)))];
            AssessHealth();
        }
        finally { IsBusy = false; }
    }

    // ---- overview ----

    [ObservableProperty] public partial IReadOnlyList<NetworkField> Cards { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DiskRow> Disks { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Interfaces { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<OpsHealthLine> Health { get; private set; } = [];
    [ObservableProperty] public partial string HealthSummary { get; private set; } = "";

    [ObservableProperty] public partial double[] CpuHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] MemHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] RxHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] TxHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] ReadHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] WriteHistory { get; private set; } = [];
    [ObservableProperty] public partial string CpuText { get; private set; } = "–";
    [ObservableProperty] public partial string MemText { get; private set; } = "–";
    [ObservableProperty] public partial string NetText { get; private set; } = "–";
    [ObservableProperty] public partial string DiskText { get; private set; } = "–";
    [ObservableProperty] public partial string LoadText { get; private set; } = "–";

    async Task SampleAsync(CancellationToken ct)
    {
        if (await ReadAsync(LinuxStats.SampleCommand, ct) is not { } r) return;
        var sample = await Task.Run(() => LinuxStats.ParseSample(r.Output), ct);
        var before = _lastSample;
        _lastSample = sample;
        Push(_mem, sample.MemUsedPercent);
        MemHistory = [.. _mem];
        MemText = $"{sample.MemUsedPercent:0} % · {LinuxStats.Kb(sample.MemTotalKb - sample.MemAvailableKb)} of {LinuxStats.Kb(sample.MemTotalKb)}"
            + (sample.SwapTotalKb > 0 ? $" · swap {sample.SwapUsedPercent:0} %" : "");
        LoadText = $"{sample.Load1:0.00} / {sample.Load5:0.00} / {sample.Load15:0.00}";
        if (before is not null)
        {
            var rate = LinuxStats.Rates(before, sample);
            Push(_cpu, rate.CpuPercent);
            Push(_rx, rate.NetRxPerSec);
            Push(_tx, rate.NetTxPerSec);
            Push(_read, rate.DiskReadPerSec);
            Push(_write, rate.DiskWritePerSec);
            (CpuHistory, RxHistory, TxHistory, ReadHistory, WriteHistory) = ([.. _cpu], [.. _rx], [.. _tx], [.. _read], [.. _write]);
            CpuText = $"{rate.CpuPercent:0} %";
            NetText = $"↓ {LinuxStats.Bytes(rate.NetRxPerSec)}/s · ↑ {LinuxStats.Bytes(rate.NetTxPerSec)}/s";
            DiskText = $"read {LinuxStats.Bytes(rate.DiskReadPerSec)}/s · write {LinuxStats.Bytes(rate.DiskWritePerSec)}/s";
        }
        AssessHealth();
    }

    static void Push(List<double> history, double value)
    {
        history.Add(value);
        if (history.Count > HistoryLength) history.RemoveAt(0);
    }

    void AssessHealth()
    {
        if (Facts is not { } facts) return;
        var found = LinuxStats.Assess(facts, _lastSample);
        Health = [.. found.Select(f => new OpsHealthLine(f))];
        var problems = found.Count(f => f.Severity != OpsSeverity.Ok);
        HealthSummary = problems == 0 ? "No problems found" : problems == 1 ? "1 problem" : $"{problems} problems";
    }

    [RelayCommand]
    void ShowHealth(OpsHealthLine? line)
    {
        if (line is { HasLink: true }) SubTab = line.Item.Section;
    }

    // ---- actions ----

    /// <summary>
    /// Runs a change as root (sudo unless the login is root, the host's stored password on standard input); on production hosts a
    /// <paramref name="destructive"/> one asks first. True when it worked; else <see cref="Error"/> says why.
    /// </summary>
    internal async Task<bool> RunAsRootAsync(string what, string command, bool destructive)
    {
        if (destructive && IsProduction && !await Ui.ConfirmAsync("Production host", $"{what} on {Host.Name} ({Host.Environment})?", what, danger: true)) return false;
        var (cmd, input) = Sudo.Build(command, Owner.Hosts.Password(Owner.Hosts.Tree.Find(Host.Id) ?? Host), Facts?.IsRoot == true);
        IsBusy = true;
        try
        {
            if (await ReadAsync(cmd, _closed.Token, input) is not { } r) return false;
            if (!r.Succeeded)
            {
                var message = (r.Error.Length > 0 ? r.Error : r.Output).Trim();
                Error = Sudo.Explain(message) ?? $"{what} failed: {FirstLine(message)}";
                return false;
            }
            Error = null;
            Status = $"{what}: done at {DateTime.Now:HH:mm:ss}";
            return true;
        }
        finally { IsBusy = false; }
    }

    internal static string FirstLine(string text) => text.IndexOfAny(['\r', '\n']) is var i and >= 0 ? text[..i] : text;

    [RelayCommand]
    Task Copy(string? text) => string.IsNullOrEmpty(text) ? Task.CompletedTask : Ui.CopyTextAsync(text);

    /// <summary>The host's log view (journal), or a docker container's.</summary>
    [RelayCommand]
    void OpenLogs() => Owner.OpenRemoteLogs(Host);

    public override void OnClosed()
    {
        _closed.Cancel();
        _live = null;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
