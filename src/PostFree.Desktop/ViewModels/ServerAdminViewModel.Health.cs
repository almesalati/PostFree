using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

/// <summary>A health value updated in place on every poll (the row isn't re-created).</summary>
public sealed partial class AdminMetric(string label) : ObservableObject
{
    public string Label => label;

    [ObservableProperty] public partial string Value { get; set; } = "…";

    /// <summary>Shown in the critical colour (database down, disk nearly full, server errors).</summary>
    [ObservableProperty] public partial bool IsBad { get; set; }
}

public sealed class AdminConnectionRow(AdminConnectionDto dto)
{
    public AdminConnectionDto Dto => dto;
    public string User => dto.DisplayName is { Length: > 0 } name ? $"{name} ({dto.Email})" : dto.Email;
    public string WorkspacesText => dto.Workspaces.Count == 0 ? "No workspace joined" : string.Join(", ", dto.Workspaces);
    public string SinceText => dto.ConnectedAt.ToLocalTime().ToString("g");
    public string Address => dto.RemoteAddress ?? "";
}

public sealed class AdminRepoInfo(AdminRepoInfoDto dto)
{
    public AdminRepoInfoDto Dto => dto;
    public string SizeText => ServerAdminViewModel.FormatBytes(dto.SizeBytes);
    public string MirrorText => ServerAdminViewModel.FormatBytes(dto.MirrorSizeBytes);
    public string LastCommitText => dto.LastCommitAt?.ToLocalTime().ToString("g") ?? "No commits yet";
    public string BranchesText => dto.BranchCount.ToString();
    public string ObjectsText => $"{dto.LooseObjects:N0} loose, {dto.Packs} pack{(dto.Packs == 1 ? "" : "s")}";
}

/// <summary>Overview health and connections (polled every <see cref="PollInterval"/> while the Overview shows), workspace repo info and git gc.</summary>
public sealed partial class ServerAdminViewModel
{
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    const int DbMetric = 0, DiskMetric = 1, MemoryMetric = 2, GcMetric = 3, ThreadsMetric = 4, CpuMetric = 5, RequestsMetric = 6,
        ErrorsMetric = 7, RealtimeMetric = 8;

    CancellationTokenSource? _poll;
    bool _closed;
    string _connectionsKey = "";

    public AdminSectionState HealthState { get; } = new();

    public AdminMetric[] HealthMetrics { get; } =
    [
        new("Database"), new("Disk free (data)"), new("Memory"), new("GC heap"), new("Threads"), new("CPU time"),
        new("Requests"), new("Server errors"), new("Realtime connections"),
    ];

    public ObservableCollection<AdminConnectionRow> Connections { get; } = [];

    /// <summary>Polls only while the Overview is the visible section of an open window.</summary>
    // NOTE: a minimized window still polls (one small request pair per 5 s); pause on minimize if that ever matters.
    void UpdatePolling()
    {
        var want = !_closed && Section == AdminSection.Overview && _loaded.Contains(AdminSection.Overview);
        if (want == (_poll is not null)) return;
        _poll?.Cancel();
        _poll?.Dispose();
        _poll = want ? new() : null;
        if (_poll is { } cts) _ = PollAsync(cts.Token);
    }

    async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await LoadHealthAsync();
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Quiet (no busy bar): it also runs on every poll.</summary>
    async Task LoadHealthAsync()
    {
        try
        {
            var health = Client.AdminHealthAsync();
            var connections = Client.AdminConnectionsAsync();
            Apply(await health);
            Apply(await connections);
            HealthState.Error = "";
        }
        catch (Exception ex) when (IsServerError(ex))
        {
            HealthState.Error = ex is TaskCanceledException ? "The server did not answer in time." : ex.Message;
        }
    }

    void Apply(ServerHealthDto h)
    {
        Set(DbMetric, h.DatabaseOk ? $"OK, {h.DatabaseLatencyMs:0} ms" : h.DatabaseError ?? "Unreachable", !h.DatabaseOk);
        Set(DiskMetric, h.DiskTotalBytes > 0 ? $"{FormatBytes(h.DiskFreeBytes)} of {FormatBytes(h.DiskTotalBytes)}" : "Unknown",
            h.DiskTotalBytes > 0 && h.DiskFreeBytes < h.DiskTotalBytes / 10);
        Set(MemoryMetric, $"{FormatBytes(h.WorkingSetBytes)} working set", false);
        Set(GcMetric, $"{FormatBytes(h.GcHeapBytes)}, collections {h.Gen0Collections:N0} / {h.Gen1Collections:N0} / {h.Gen2Collections:N0}", false);
        Set(ThreadsMetric, $"{h.Threads} ({h.ThreadPoolThreads} in the pool)", false);
        Set(CpuMetric, $"{h.CpuSeconds:N1} s in {FormatUptime(h.Uptime)}", false);
        Set(RequestsMetric, $"{h.RequestsLastMinute:N0} in the last minute, {h.TotalRequests:N0} in all", false);
        Set(ErrorsMetric, $"{h.ErrorsLastMinute:N0} in the last minute, {h.TotalErrors:N0} in all", h.ErrorsLastMinute > 0);
        Set(RealtimeMetric, h.RealtimeConnections.ToString(), false);
    }

    void Set(int metric, string value, bool bad) => (HealthMetrics[metric].Value, HealthMetrics[metric].IsBad) = (value, bad);

    void Apply(List<AdminConnectionDto> list)
    {
        var key = string.Join('|', list.Select(c => $"{c.ConnectionId}:{string.Join(',', c.Workspaces)}"));
        if (key == _connectionsKey) return; // unchanged: keep the rows (and the selection)
        _connectionsKey = key;
        Connections.Clear();
        foreach (var c in list) Connections.Add(new(c));
    }

    internal static string FormatUptime(TimeSpan up) =>
        up.TotalDays >= 1 ? $"{(int)up.TotalDays} d {up.Hours} h" : up.TotalHours >= 1 ? $"{(int)up.TotalHours} h {up.Minutes} min" : $"{Math.Max(0, up.Minutes)} min";

    // ---- Workspace repo ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRepo))]
    public partial AdminRepoInfo? Repo { get; private set; }

    public bool HasRepo => Repo is not null;

    public AdminSectionState RepoState { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunGcCommand))]
    public partial bool GcRunning { get; private set; }

    [ObservableProperty] public partial string GcResult { get; private set; } = "";

    Task LoadRepoAsync(AdminWorkspaceRow workspace)
    {
        GcResult = "";
        return RunAsync(RepoState, async () =>
        {
            var info = await Client.AdminRepoInfoAsync(workspace.Id);
            if (SelectedWorkspace?.Id == workspace.Id) Repo = new(info);
        });
    }

    bool CanRunGc() => SelectedWorkspace is not null && !GcRunning;

    /// <summary>Packs loose objects and prunes old unreachable ones on the server; pushes to the workspace wait meanwhile.</summary>
    [RelayCommand(CanExecute = nameof(CanRunGc))]
    async Task RunGc()
    {
        var ws = SelectedWorkspace!;
        var before = Repo?.Dto.SizeBytes;
        GcRunning = true;
        GcResult = "";
        await RunAsync(RepoState, async () =>
        {
            var after = await Client.AdminGcAsync(ws.Id);
            if (SelectedWorkspace?.Id != ws.Id) return;
            Repo = new(after);
            GcResult = before is { } b ? $"git gc done: {FormatBytes(b)} → {FormatBytes(after.SizeBytes)}" : "git gc done.";
        });
        GcRunning = false;
    }
}
