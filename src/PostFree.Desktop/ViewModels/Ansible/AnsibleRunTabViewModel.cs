using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>A runner in the run tab's picker.</summary>
public sealed record AnsibleRunnerChoice(IAnsibleRunner Runner)
{
    public string Name => Runner.Name;
    public override string ToString() => Name;
}

/// <summary>A host's outcome of one task in the results grid.</summary>
public sealed record AnsibleResultCell(string Host, AnsibleHostStatus Status, string? Message)
{
    public string Text => Status switch
    {
        AnsibleHostStatus.None => "",
        AnsibleHostStatus.Skipped => "skipped",
        AnsibleHostStatus.Ignored => "failed (ignored)",
        _ => Status.ToString().ToLowerInvariant(),
    };
    public string Tip => Message is { } m ? $"{Host}: {Text}\n{m}" : $"{Host}: {Text}";
    public bool IsOk => Status == AnsibleHostStatus.Ok;
    public bool IsChanged => Status is AnsibleHostStatus.Changed or AnsibleHostStatus.Rescued;
    public bool IsFailed => Status is AnsibleHostStatus.Failed or AnsibleHostStatus.Unreachable;
    public bool IsMuted => Status is AnsibleHostStatus.Skipped or AnsibleHostStatus.Ignored or AnsibleHostStatus.None;
}

/// <summary>A task row of the results grid: the task, then one cell per host.</summary>
public sealed record AnsibleResultRow(string Task, string Play, bool IsHandler, IReadOnlyList<AnsibleResultCell> Cells)
{
    public string Title => IsHandler ? $"handler · {Task}" : Task;
}

/// <summary>
/// Runs a playbook: where (this computer, a WSL distro, a control host over SSH once that exists), against which inventory, limit,
/// tags, extra vars, check mode and verbosity, with the become and vault passwords (kept in local state when asked to, passed to
/// the run on stdin, never on its command line). The raw log streams in; the results grid (task × host) and the recap are parsed
/// from it as it goes. Cancel stops the run on the control node and the local process tree.
/// </summary>
public sealed partial class AnsibleRunTabViewModel : TabViewModel
{
    /// <summary>Local state scope of the run settings and the remembered passwords (this workspace, this computer).</summary>
    public static readonly Guid Scope = new("5f0c2a8e-3b6d-4c1e-9a7f-2d8b4e6c1a90");
    const string BecomeKey = "ansible.becomePassword", VaultKey = "ansible.vaultPassword", RunnerKey = "ansible.runner", InventoryKey = "ansible.inventory",
        ControlHostKey = "ansible.controlHost";

    /// <summary>The inventory choice that runs on the Remote hosts pane's saved hosts (generated for the run, no file).</summary>
    public const string SavedHosts = "Saved hosts (Remote hosts)";

    readonly SshAnsibleRunner _ssh = new();
    const int MaxLinesPerFlush = 5000;

    readonly ConcurrentQueue<string> _lines = new();
    CancellationTokenSource? _cts;
    IDisposable? _timer;
    AnsibleRunResult _result = new();
    int _seenVersion = -1, _rows;

    public AnsibleRunTabViewModel(WorkspaceViewModel owner, string? playbook) : base(owner)
    {
        Title = "Run";
        Playbook = playbook;
        var saved = owner.State.CurrentValues(Scope);
        Inventory = saved.GetValueOrDefault(InventoryKey) is { } inv && (inv == SavedHosts || owner.Ansible.Inventories.Contains(inv)) ? inv : owner.Ansible.Inventories.FirstOrDefault();
        BecomePassword = saved.GetValueOrDefault(BecomeKey) ?? "";
        VaultPassword = saved.GetValueOrDefault(VaultKey) ?? "";
        RememberSecrets = saved.ContainsKey(BecomeKey) || saved.ContainsKey(VaultKey);
        ControlHosts = [.. owner.Hosts.Hosts.Where(h => h.Protocols.Ssh)];
        _restoringHost = true;
        SelectedControlHost = ControlHosts.FirstOrDefault(h => h.Id.ToString() == saved.GetValueOrDefault(ControlHostKey));
        _restoringHost = false;
        Runners = [new(new LocalAnsibleRunner()), new(_ssh)];
        _preferred = saved.GetValueOrDefault(RunnerKey);
        _autoSelecting = true;
        SelectedRunner = Runners[0];
        _autoSelecting = false;
        _ = AddWslAsync();
    }

    readonly string? _preferred;
    /// <summary>The runner was picked by the user: the WSL list arriving later doesn't change it.</summary>
    bool _picked, _autoSelecting;

    public string Icon => "Play24";
    public TextDocument Log { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Header), nameof(CanRun))]
    public partial string? Playbook { get; set; }

    partial void OnPlaybookChanged(string? value) => Title = value is null ? "Run" : $"Run {Path.GetFileName(value)}";
    [ObservableProperty] public partial string? Inventory { get; set; }
    [ObservableProperty] public partial string Limit { get; set; } = "";
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial string SkipTags { get; set; } = "";
    [ObservableProperty] public partial string ExtraVars { get; set; } = "";
    [ObservableProperty] public partial bool Check { get; set; }
    [ObservableProperty] public partial int Verbosity { get; set; }
    [ObservableProperty] public partial string BecomePassword { get; set; } = "";
    [ObservableProperty] public partial string VaultPassword { get; set; } = "";
    [ObservableProperty] public partial bool RememberSecrets { get; set; }

    [ObservableProperty] public partial IReadOnlyList<AnsibleRunnerChoice> Runners { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSshRunner))]
    public partial AnsibleRunnerChoice? SelectedRunner { get; set; }

    /// <summary>The saved SSH hosts that can be the control host (the SSH runner's picker).</summary>
    public IReadOnlyList<HostModel> ControlHosts { get; }
    /// <summary>The control host of the SSH runner, remembered per workspace.</summary>
    [ObservableProperty] public partial HostModel? SelectedControlHost { get; set; }
    public bool IsSshRunner => SelectedRunner?.Runner is SshAnsibleRunner;
    bool _restoringHost;

    partial void OnSelectedControlHostChanged(HostModel? value)
    {
        _ssh.Host = ControlHost(value);
        if (!_restoringHost)
        {
            if (value is null) Owner.State.Remove(Scope, ControlHostKey);
            else Owner.State.Set(Scope, ControlHostKey, value.Id.ToString());
            Owner.SaveState();
        }
        if (IsSshRunner) _ = ProbeAsync();
    }

    /// <summary>The host as it connects now (its password from local state, the active environment's variables); null when it can't.</summary>
    IAnsibleControlHost? ControlHost(HostModel? host)
    {
        if (host is null) return null;
        try { return new SshControlHost(Owner.Hosts.Connections, Owner.Hosts.Target(host)); }
        catch (InvalidOperationException) { return null; } // a jump host is gone: the probe says to pick a host
    }
    [ObservableProperty] public partial AnsibleProbe? Probe { get; private set; }
    [ObservableProperty] public partial bool IsProbing { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRun))]
    public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Ready";
    [ObservableProperty] public partial bool Failed { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string> Hosts { get; private set; } = [];
    public ObservableCollection<AnsibleResultRow> Results { get; } = [];
    [ObservableProperty] public partial IReadOnlyList<AnsibleRecap> Recap { get; private set; } = [];
    [ObservableProperty] public partial bool HasResults { get; private set; }

    public string Header => Playbook is { } p ? $"ansible-playbook {p}" : "Pick a playbook";
    public bool CanRun => !IsRunning && Playbook is not null && Probe?.Available == true;
    public IEnumerable<string> Playbooks => Owner.Ansible.Files.Where(f => f.Kind == AnsibleFileKind.Playbook).Select(f => f.Path);
    /// <summary>The inventories, after "" (none: Ansible's default, or ansible.cfg's) and the saved hosts.</summary>
    public IEnumerable<string> InventoryChoices => Owner.Ansible.Inventories.Prepend(SavedHosts).Prepend("");
    public static IReadOnlyList<string> VerbosityNames { get; } = ["Normal", "-v", "-vv", "-vvv", "-vvvv"];

    /// <summary>The run as it would be started (shown under the button; no secrets in it).</summary>
    public string CommandLine => Playbook is null ? "" : "ansible-playbook " + string.Join(' ', AnsibleCommandLine.Arguments(Request(forRun: false)).Select(AnsibleCommandLine.Quote))
        + (Inventory == SavedHosts ? " -i @saved-hosts" : "") + (ExtraVars.Trim().Length > 0 ? " -e @extra-vars" : "") + (BecomePassword.Length > 0 ? " -e @become-password" : "") + (VaultPassword.Length > 0 ? " --vault-password-file …" : "");

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Playbook) or nameof(Inventory) or nameof(Limit) or nameof(Tags) or nameof(SkipTags) or nameof(Check) or nameof(Verbosity)
            or nameof(ExtraVars) or nameof(BecomePassword) or nameof(VaultPassword))
            OnPropertyChanged(nameof(CommandLine));
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => "";
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => "";

    async Task AddWslAsync()
    {
        var distros = await Task.Run(() => WslAnsibleRunner.DistrosAsync(CancellationToken.None));
        var current = SelectedRunner;
        _autoSelecting = true;
        try
        {
            if (distros.Count > 0) Runners = [Runners[0], .. distros.Select(d => new AnsibleRunnerChoice(new WslAnsibleRunner(d))), .. Runners.Skip(1)];
            // A saved choice wins; on Windows the first distro is the default (Ansible doesn't run on Windows itself).
            SelectedRunner = _picked && current is not null ? current : Runners.FirstOrDefault(r => r.Runner.Id == _preferred)
                ?? (OperatingSystem.IsWindows() ? Runners.FirstOrDefault(r => r.Runner is WslAnsibleRunner) : null) ?? Runners[0];
        }
        finally { _autoSelecting = false; }
    }

    partial void OnSelectedRunnerChanged(AnsibleRunnerChoice? value)
    {
        if (!_autoSelecting && value is not null) _picked = true;
        _ = ProbeAsync();
    }

    [RelayCommand]
    async Task ProbeAsync()
    {
        if (SelectedRunner is not { } choice) return;
        IsProbing = true;
        Probe = null;
        OnPropertyChanged(nameof(CanRun));
        var probe = await Task.Run(() => choice.Runner.ProbeAsync(CancellationToken.None));
        if (!ReferenceEquals(choice, SelectedRunner)) return;
        Probe = probe;
        IsProbing = false;
        OnPropertyChanged(nameof(CanRun));
    }

    /// <summary>The run as set up; <paramref name="forRun"/> generates the saved hosts' inventory (UI thread: reads the hosts and the environment).</summary>
    AnsibleRunRequest Request(bool forRun = true) => new()
    {
        ProjectDir = Owner.Store.AnsiblePath, Playbook = Playbook ?? "", Inventory = Inventory == SavedHosts ? null : Inventory, Limit = Limit, Tags = Tags, SkipTags = SkipTags,
        ExtraVars = ExtraVars, Check = Check, Verbosity = Verbosity, BecomePassword = BecomePassword, VaultPassword = VaultPassword,
        InventoryJson = forRun && Inventory == SavedHosts ? Owner.Hosts.InventorySource().ToJson() : null,
    };

    void SaveSettings()
    {
        var state = Owner.State;
        if (SelectedRunner is { } r) state.Set(Scope, RunnerKey, r.Runner.Id);
        if (Inventory is { Length: > 0 } inv) state.Set(Scope, InventoryKey, inv);
        else state.Remove(Scope, InventoryKey);
        foreach (var (key, value) in new[] { (BecomeKey, BecomePassword), (VaultKey, VaultPassword) })
        {
            if (RememberSecrets && value.Length > 0) state.Set(Scope, key, value, secret: true);
            else state.Remove(Scope, key);
        }
        Owner.SaveState();
    }

    [RelayCommand]
    async Task Run()
    {
        if (!CanRun || SelectedRunner is not { } choice) return;
        SaveSettings();
        // The run reads the files: unsaved builder edits go to disk first.
        foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>().Where(t => t.IsDirty).ToList())
            if (!await tab.SaveForCloseAsync()) return;
        if (choice.Runner == _ssh) _ssh.Host = ControlHost(SelectedControlHost); // a password changed meanwhile connects with the new one
        var request = Request();
        Log.Text = "";
        _lines.Clear();
        _result = new AnsibleRunResult();
        (_seenVersion, _rows) = (-1, 0);
        Results.Clear();
        (Hosts, Recap, HasResults, Failed) = ([], [], false, false);
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Status = $"Running on {choice.Name}…";
        _timer = Ui.StartTimer(TimeSpan.FromMilliseconds(100), Flush);
        var t0 = Perf.Now;
        try
        {
            var code = await Task.Run(() => choice.Runner.RunAsync(request, _lines.Enqueue, _cts.Token));
            (Status, Failed) = code switch
            {
                0 => ($"Finished on {choice.Name}", false),
                127 => ($"ansible-playbook isn't installed on {choice.Name}. {Probe?.Help}", true),
                2 => ("Finished with failed tasks (exit 2)", true),
                3 => ("Finished with unreachable hosts (exit 3)", true),
                4 => ("The playbook didn't parse (exit 4): see the log", true),
                _ => ($"ansible-playbook exited with {code}", true),
            };
        }
        catch (OperationCanceledException) { (Status, Failed) = ("Cancelled", true); }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NotSupportedException or IOException or System.ComponentModel.Win32Exception)
        {
            (Status, Failed) = (ex.Message, true);
        }
        finally
        {
            _timer?.Dispose();
            _timer = null;
            while (!_lines.IsEmpty) Flush();
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
            Perf.Log($"ansible run {request.Playbook}", t0);
        }
    }

    [RelayCommand]
    void Cancel()
    {
        if (_cts is { IsCancellationRequested: false } cts)
        {
            Status = "Cancelling…";
            cts.Cancel();
        }
    }

    /// <summary>Appends the lines that arrived (in one document insert) and updates the results grid; a burst is spread over ticks.</summary>
    // NOTE: the whole log stays in the document (AvaloniaEdit handles MBs); cap it with a rolling window if -vvvv runs of large
    // fleets make it too big.
    void Flush()
    {
        if (_lines.IsEmpty) return;
        var sb = new StringBuilder();
        for (var n = 0; n < MaxLinesPerFlush && _lines.TryDequeue(out var line); n++)
        {
            var clean = AnsibleRunResult.StripAnsi(line);
            sb.Append(clean).Append('\n');
            _result.Feed(clean);
        }
        Log.Insert(Log.TextLength, sb.ToString());
        if (_result.Version != _seenVersion) UpdateResults();
    }

    void UpdateResults()
    {
        _seenVersion = _result.Version;
        if (_result.Hosts.Count != Hosts.Count)
        {
            Hosts = [.. _result.Hosts];
            Results.Clear();
            _rows = 0;
        }
        // Rows before the last stay as they are (a task is done once the next one starts); the last may still be filling.
        for (var i = Math.Max(0, _rows - 1); i < _result.Tasks.Count; i++)
        {
            var t = _result.Tasks[i];
            var row = new AnsibleResultRow(t.Task, t.Play, t.IsHandler, [.. Hosts.Select(h => new AnsibleResultCell(h, t.Hosts.GetValueOrDefault(h), t.Messages.GetValueOrDefault(h)))]);
            if (i < Results.Count) Results[i] = row;
            else Results.Add(row);
        }
        _rows = Results.Count;
        Recap = [.. _result.Recap];
        HasResults = Results.Count > 0 || Recap.Count > 0;
    }

    [RelayCommand] Task CopyLog() => Ui.CopyTextAsync(Log.Text);

    [RelayCommand]
    void Clear()
    {
        if (IsRunning) return;
        Log.Text = "";
        Results.Clear();
        (Hosts, Recap, HasResults, Status, Failed) = ([], [], false, "Ready", false);
    }

    /// <summary>The parsed results so far (tests).</summary>
    internal AnsibleRunResult Result => _result;

    /// <summary>Shows output as if a run printed it (tests: captured output without ansible).</summary>
    internal void Show(IEnumerable<string> lines)
    {
        foreach (var l in lines) _lines.Enqueue(l);
        while (!_lines.IsEmpty) Flush();
    }

    public override void OnClosed()
    {
        _cts?.Cancel();
        _timer?.Dispose();
        base.OnClosed();
    }
}
