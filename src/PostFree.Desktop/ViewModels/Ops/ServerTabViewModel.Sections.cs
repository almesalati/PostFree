using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.ServerOps;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>A unit row: its state as a coloured dot (a theme brush key).</summary>
public sealed record ServiceRow(SystemdUnit Unit)
{
    public string Name => Unit.Name;
    public string Description => Unit.Description;
    public string State => Unit.Sub.Length > 0 && Unit.Sub != Unit.Active ? $"{Unit.Active} ({Unit.Sub})" : Unit.Active;
    public string FileState => Unit.FileState;
    public string Brush => Unit.Active switch
    {
        "failed" => "SystemFillColorCriticalBrush",
        "active" => "SystemFillColorSuccessBrush",
        "activating" or "deactivating" or "reloading" => "SystemFillColorCautionBrush",
        _ => "TextFillColorTertiaryBrush",
    };
}

/// <summary>A process row; <see cref="Indent"/> nests it in the tree view.</summary>
public sealed record ProcessRow(RemoteProcess Process, int Depth)
{
    public int Pid => Process.Pid;
    public string PidText => Process.Pid.ToString(CultureInfo.InvariantCulture);
    public string User => Process.User;
    public string Cpu => Process.Cpu.ToString("0.0", CultureInfo.CurrentCulture);
    public string Mem => Process.Mem.ToString("0.0", CultureInfo.CurrentCulture);
    public string Rss => LinuxStats.Kb(Process.RssKb);
    public string Command => Process.Command;
    public double Indent => Depth * 14;
}

/// <summary>A container row.</summary>
public sealed record ContainerRow(DockerContainer Container)
{
    public string Name => Container.Name;
    public string Image => Container.Image;
    public string Status => Container.Status;
    public string Ports => Container.Ports;
    public bool IsRunning => Container.IsRunning;
    public string Brush => Container.State switch
    {
        "running" => "SystemFillColorSuccessBrush",
        "restarting" or "paused" => "SystemFillColorCautionBrush",
        "dead" => "SystemFillColorCriticalBrush",
        _ => "TextFillColorTertiaryBrush",
    };
}

/// <summary>Services, Processes, Ports and Docker of the server tab.</summary>
public sealed partial class ServerTabViewModel
{
    // ---- services ----

    List<SystemdUnit> _units = [];
    int _detailsSeq;

    public RowList<ServiceRow> Services { get; } = [];
    public string[] UnitTypes { get; } = ["service", "timer", "socket", "mount", "target", "all"];
    [ObservableProperty] public partial string UnitType { get; set; } = "service";
    [ObservableProperty] public partial string ServiceFilter { get; set; } = "";
    [ObservableProperty] public partial string ServicesSummary { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedService))]
    public partial ServiceRow? SelectedService { get; set; }

    public bool HasSelectedService => SelectedService is not null;

    /// <summary>systemctl status and the journal of the selected unit.</summary>
    [ObservableProperty] public partial string ServiceDetails { get; private set; } = "";

    partial void OnUnitTypeChanged(string value) => FilterServices();
    partial void OnServiceFilterChanged(string value) => FilterServices();
    partial void OnSelectedServiceChanged(ServiceRow? value) => _ = LoadServiceDetailsAsync(value);

    async Task LoadServicesAsync(CancellationToken ct)
    {
        if (Facts is { HasSystemd: false })
        {
            ServicesSummary = "This host has no systemd.";
            return;
        }
        if (await ReadAsync(Core.ServerOps.Services.ListCommand, ct) is not { } r) return;
        _units = await Task.Run(() => Core.ServerOps.Services.ParseUnits(r.Output), ct);
        FilterServices();
    }

    /// <summary>Failed units first, then by name; the type and text filters.</summary>
    void FilterServices()
    {
        var f = ServiceFilter.Trim();
        var selected = SelectedService?.Name;
        var rows = _units.Where(u => (UnitType == "all" || u.Type == UnitType)
                                     && (f.Length == 0 || u.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || u.Description.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(u => u.IsFailed ? 0 : 1).ThenBy(u => u.Name, StringComparer.Ordinal).Select(u => new ServiceRow(u)).ToList();
        Services.ReplaceAll(rows);
        var failed = rows.Count(r => r.Unit.IsFailed);
        ServicesSummary = $"{rows.Count} units, {rows.Count(r => r.Unit.IsActive)} active" + (failed > 0 ? $", {failed} failed" : "");
        SelectedService = rows.FirstOrDefault(r => r.Name == selected);
    }

    async Task LoadServiceDetailsAsync(ServiceRow? row)
    {
        var seq = ++_detailsSeq;
        if (row is null)
        {
            ServiceDetails = "";
            return;
        }
        ServiceDetails = "Loading…";
        try
        {
            var r = await ReadAsync(Core.ServerOps.Services.DetailsCommand(row.Name), _closed.Token);
            if (seq == _detailsSeq) ServiceDetails = r is null ? Error ?? "" : r.Output + r.Error;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>start, stop, restart, reload, enable or disable the selected unit, then the list and its details again.</summary>
    [RelayCommand]
    async Task ServiceAction(string? action)
    {
        if (SelectedService is not { } row || action is null) return;
        var what = $"{char.ToUpperInvariant(action[0])}{action[1..]} {row.Name}";
        if (!await RunAsRootAsync(what, Core.ServerOps.Services.ActionCommand(action, row.Name), destructive: action is "stop" or "restart" or "disable")) return;
        try
        {
            await LoadServicesAsync(_closed.Token);
            await LoadServiceDetailsAsync(SelectedService);
        }
        catch (OperationCanceledException) { }
    }

    // ---- processes ----

    Processes.Snapshot? _snapshot;

    public RowList<ProcessRow> ProcessRows { get; } = [];
    public string[] ProcessSorts { get; } = ["CPU", "Memory", "PID", "User", "Command"];
    [ObservableProperty] public partial string ProcessSort { get; set; } = "CPU";
    [ObservableProperty] public partial string ProcessFilter { get; set; } = "";
    /// <summary>Children under their parents.</summary>
    [ObservableProperty] public partial bool ProcessTree { get; set; }
    /// <summary>The table stands still (no refresh every few seconds).</summary>
    [ObservableProperty] public partial bool IsProcessesPaused { get; set; }
    [ObservableProperty] public partial string ProcessesSummary { get; private set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KillCommand))]
    public partial ProcessRow? SelectedProcess { get; set; }

    partial void OnProcessSortChanged(string value) => ShowProcesses();
    partial void OnProcessFilterChanged(string value) => ShowProcesses();
    partial void OnProcessTreeChanged(bool value) => ShowProcesses();

    async Task LoadProcessesAsync(CancellationToken ct)
    {
        if (await ReadAsync(Core.ServerOps.Processes.ListCommand, ct) is not { } r) return;
        var previous = _snapshot;
        _snapshot = await Task.Run(() => Core.ServerOps.Processes.Parse(r.Output, previous), ct);
        ShowProcesses();
    }

    Comparison<RemoteProcess> ProcessOrder() => ProcessSort switch
    {
        "Memory" => (a, b) => b.RssKb.CompareTo(a.RssKb) is var c and not 0 ? c : a.Pid.CompareTo(b.Pid),
        "PID" => (a, b) => a.Pid.CompareTo(b.Pid),
        "User" => (a, b) => string.CompareOrdinal(a.User, b.User) is var c and not 0 ? c : a.Pid.CompareTo(b.Pid),
        "Command" => (a, b) => string.CompareOrdinal(a.Command, b.Command) is var c and not 0 ? c : a.Pid.CompareTo(b.Pid),
        _ => (a, b) => b.Cpu.CompareTo(a.Cpu) is var c and not 0 ? c : a.Pid.CompareTo(b.Pid),
    };

    void ShowProcesses()
    {
        if (_snapshot is not { } snap) return;
        var f = ProcessFilter.Trim();
        Func<RemoteProcess, bool>? keep = f.Length == 0 ? null
            : p => p.Command.Contains(f, StringComparison.OrdinalIgnoreCase) || p.User.Contains(f, StringComparison.OrdinalIgnoreCase) || p.Pid.ToString(CultureInfo.InvariantCulture) == f;
        var order = ProcessOrder();
        List<ProcessRow> rows;
        if (ProcessTree) rows = [.. Core.ServerOps.Processes.Tree(snap.Processes, order, keep).Select(x => new ProcessRow(x.Process, x.Depth))];
        else
        {
            var list = (keep is null ? snap.Processes : snap.Processes.Where(keep)).ToList();
            list.Sort(order);
            rows = [.. list.Select(p => new ProcessRow(p, 0))];
        }
        var selected = SelectedProcess?.Pid;
        ProcessRows.ReplaceAll(rows);
        SelectedProcess = selected is { } pid ? rows.FirstOrDefault(r => r.Pid == pid) : null;
        ProcessesSummary = $"{snap.Processes.Count} processes" + (keep is null ? "" : $", {rows.Count} shown");
    }

    /// <summary>Sends TERM (or KILL, the second choice) to the selected process, asking first.</summary>
    [RelayCommand(CanExecute = nameof(CanKill))]
    async Task Kill()
    {
        if (SelectedProcess is not { } row) return;
        var choice = await Ui.ChooseAsync("End process", $"End {row.Pid} ({FirstLine(row.Command)}) on {Host.Name}?\n\nTerminate asks it to exit (TERM); Kill stops it at once (KILL).",
            "Terminate", "Kill");
        if (choice is not { } terminate) return;
        var signal = terminate ? "TERM" : "KILL";
        var command = Core.ServerOps.Processes.KillCommand(row.Pid, signal);
        bool done;
        if (Facts is { } f && (f.IsRoot || row.User == f.User))
        {
            var r = await ReadAsync(command, _closed.Token);
            done = r?.Succeeded == true;
            if (r is { Succeeded: false }) Error = $"kill failed: {FirstLine((r.Error + r.Output).Trim())}";
            else if (done) Status = $"Sent {signal} to {row.Pid}";
        }
        else done = await RunAsRootAsync($"Send {signal} to {row.Pid}", command, destructive: false); // asked above already
        if (done)
        {
            try { await LoadProcessesAsync(_closed.Token); }
            catch (OperationCanceledException) { }
        }
    }

    bool CanKill() => SelectedProcess is not null;

    // ---- ports ----

    public RowList<ListeningSocket> Sockets { get; } = [];
    [ObservableProperty] public partial string PortsSummary { get; private set; } = "";

    async Task LoadPortsAsync(CancellationToken ct)
    {
        // Other users' processes show only to root: sudo when it needs no prompt (or the stored password answers it).
        var (cmd, input) = Sudo.Build(Core.ServerOps.Processes.SocketsCommand, Owner.Hosts.Password(Owner.Hosts.Tree.Find(Host.Id) ?? Host), Facts?.IsRoot == true);
        var r = await ReadAsync(cmd, ct, input);
        if (r is { Succeeded: false }) r = await ReadAsync(Core.ServerOps.Processes.SocketsCommand, ct);
        if (r is null) return;
        var list = await Task.Run(() => Core.ServerOps.Processes.ParseSockets(r.Output), ct);
        Sockets.ReplaceAll(list);
        PortsSummary = $"{list.Count(s => s.Protocol.StartsWith("tcp", StringComparison.Ordinal))} TCP listeners, {list.Count(s => s.Protocol.StartsWith("udp", StringComparison.Ordinal))} UDP sockets"
            + (list.Any(s => s.Process.Length == 0) ? " · some processes are hidden (not root)" : "");
    }

    /// <summary>A local forward to the port (the same port here when it is free, else any), listed under Tunnels in the Remote hosts pane.</summary>
    [RelayCommand]
    async Task OpenTunnel(ListeningSocket? socket)
    {
        if (socket is not { IsTcp: true }) return;
        var spec = new HostTunnel { Name = $"{socket.Port} ({(socket.Process.Length > 0 ? socket.Process : "port")})", Kind = TunnelKind.Local, BindPort = FreeHere(socket.Port) ? socket.Port : 0, TargetHost = socket.TunnelHost, TargetPort = socket.Port };
        var hosts = Owner.Hosts;
        await hosts.StartTunnelAsync(hosts.Tree.Find(Host.Id) ?? Host, spec);
        var active = hosts.Tunnels.FirstOrDefault(t => t.Spec.Id == spec.Id);
        if (active is { IsFailed: true }) Error = $"Tunnel: {active.Status}";
        else if (active is not null) Status = $"Tunnel open: {active.Status}";
    }

    /// <summary>Can this computer listen on <paramref name="port"/> (loopback)? Ports under 1024 need root outside Windows: any port then.</summary>
    static bool FreeHere(int port)
    {
        if (port < 1024 && !OperatingSystem.IsWindows()) return false;
        try
        {
            var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    // ---- docker ----

    bool _dockerSudo;

    public RowList<ContainerRow> Containers { get; } = [];
    [ObservableProperty] public partial string ContainersSummary { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedContainer))]
    public partial ContainerRow? SelectedContainer { get; set; }

    public bool HasSelectedContainer => SelectedContainer is not null;

    async Task LoadContainersAsync(CancellationToken ct)
    {
        var r = await ReadAsync(Core.ServerOps.Services.DockerListCommand, ct);
        if (r is { Succeeded: false } && Core.ServerOps.Services.IsDockerPermissionError(r.Error))
        {
            // Not in the docker group: the same through sudo from now on.
            _dockerSudo = true;
            var (cmd, input) = Sudo.Build(Core.ServerOps.Services.DockerListCommand, Owner.Hosts.Password(Owner.Hosts.Tree.Find(Host.Id) ?? Host), Facts?.IsRoot == true);
            r = await ReadAsync(cmd, ct, input);
            if (r is { Succeeded: false }) Error = Sudo.Explain(r.Error) ?? FirstLine(r.Error.Trim());
        }
        if (r is not { Succeeded: true }) return;
        var list = await Task.Run(() => Core.ServerOps.Services.ParseContainers(r.Output), ct);
        var selected = SelectedContainer?.Container.Id;
        var rows = list.OrderBy(c => c.IsRunning ? 0 : 1).ThenBy(c => c.Name, StringComparer.Ordinal).Select(c => new ContainerRow(c)).ToList();
        Containers.ReplaceAll(rows);
        SelectedContainer = rows.FirstOrDefault(c => c.Container.Id == selected);
        ContainersSummary = $"{rows.Count} containers, {rows.Count(c => c.IsRunning)} running";
    }

    [RelayCommand]
    async Task ContainerAction(string? action)
    {
        if (SelectedContainer is not { } row || action is null) return;
        var what = $"{char.ToUpperInvariant(action[0])}{action[1..]} {row.Name}";
        var command = Core.ServerOps.Services.DockerActionCommand(action, row.Container.Id);
        bool done;
        if (_dockerSudo) done = await RunAsRootAsync(what, command, destructive: action is "stop" or "restart");
        else
        {
            if (action is "stop" or "restart" && IsProduction && !await Ui.ConfirmAsync("Production host", $"{what} on {Host.Name} ({Host.Environment})?", what, danger: true)) return;
            var r = await ReadAsync(command, _closed.Token);
            done = r?.Succeeded == true;
            if (r is { Succeeded: false }) Error = $"{what} failed: {FirstLine((r.Error + r.Output).Trim())}";
            else if (done) Status = $"{what}: done at {DateTime.Now:HH:mm:ss}";
        }
        if (done)
        {
            try { await LoadContainersAsync(_closed.Token); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>The selected container's log in a log view.</summary>
    [RelayCommand]
    void ContainerLogs()
    {
        if (SelectedContainer is { } row)
            Owner.OpenRemoteLogs(Host, new LogQuery { Kind = LogSourceKind.Docker, Path = row.Name, Lines = 500 }, _dockerSudo);
    }
}
