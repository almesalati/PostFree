using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>The hosts table: one tab per workspace, and what the pane's selection commands act on when they come from it.</summary>
public sealed partial class HostsViewModel
{
    /// <summary>A hosts table is open: every <see cref="Flatten"/> hands it the hosts that match, whichever way the pane shows them. Nothing is collected without one.</summary>
    public event Action<List<HostNode>>? Matched;

    /// <summary>Reachability results landed on the nodes (once per batch), for what draws them itself.</summary>
    public event Action? ReachChanged;

    /// <summary>The table's tab, selected again when it is open.</summary>
    public HostsTableTabViewModel OpenTableTab()
    {
        if (Owner.Tabs.OfType<HostsTableTabViewModel>().FirstOrDefault() is not { } tab) Owner.Tabs.Add(tab = new HostsTableTabViewModel(Owner, this));
        Owner.SelectedTab = tab;
        return tab;
    }

    [RelayCommand] void OpenTable() => OpenTableTab();

    /// <summary>Filters again now, which also tells the table (a table that just opened).</summary>
    internal void RefreshMatches() => Flatten();

    /// <summary>
    /// Runs a selection command on <paramref name="nodes"/> instead of the pane's selection. The commands read <see cref="Selection"/>
    /// before their first await, so this covers them; the pane's own selection and card stay as they are.
    /// </summary>
    public void ActOn(IReadOnlyList<HostNode> nodes, Action run)
    {
        _actingOn = nodes;
        try { run(); }
        finally { _actingOn = null; }
    }

    static void AddHostNodes(List<HostNode> nodes, List<HostNode> into)
    {
        foreach (var n in nodes)
        {
            if (n.Kind == HostNodeKind.Host) into.Add(n);
            else AddHostNodes(n.Children, into);
        }
    }

    public DateTime? LastUsed(HostModel h) => _lastUsed.TryGetValue(h.Id, out var at) ? at : null;

    /// <summary>A host's name by id, or the text the pane's card uses for one that is gone. Rows ask for this one at a time, so no walk of the tree.</summary>
    internal string HostName(Guid id) => _nodesByHost.TryGetValue(id, out var nodes) && nodes.Count > 0 ? nodes[0].Name : "a missing host";
}

/// <summary>A row of the hosts table, one per host for as long as the tab is open: selection and scroll survive a reload. Cells read through <see cref="Node"/>; what takes work is made when first shown or sorted on.</summary>
public sealed class HostsTableRow(HostsViewModel owner, HostNode node)
{
    string? _labels, _folder, _jumps;
    DateTime? _used = owner.LastUsed(node.Host!);

    public HostNode Node { get; private set; } = node;
    HostModel Host => Node.Host!;

    public string Name => Node.Name;
    public string Address => Host.Address;
    /// <summary>The port the host is reached on (remote desktop's without SSH).</summary>
    public int PortNumber => Host.Protocols.Ssh ? Host.SshPort : Host.Protocols.Rdp?.Port ?? Core.Rdp.RdpSettings.DefaultPort;
    public string Port => PortNumber.ToString(CultureInfo.InvariantCulture);
    public string User => Host.User ?? "";
    public string SignIn => !Host.Protocols.Ssh ? "" : Host.Auth switch
    {
        SshAuthKind.Password => "Password",
        SshAuthKind.PrivateKey => "Private key",
        SshAuthKind.DefaultKeys => "Default keys",
        _ => "Server asks",
    };
    public string Environment => Host.Environment ?? "";
    /// <summary>The labels as one text, to sort on.</summary>
    public string LabelsText => _labels ??= string.Join(", ", Host.Labels);
    public string Folder => _folder ??= Host.Group is { Parent: not null } g ? g.DisplayPath : "";
    public string Os => Host.Os switch { null => "", HostOs.MacOs => "macOS", var os => os.Value.ToString() };
    public string Protocols => (Host.Protocols.Ssh, Host.Protocols.Rdp is not null) switch
    {
        (true, true) => "SSH, RDP",
        (true, false) => "SSH",
        (false, true) => "RDP",
        _ => "",
    };
    public string JumpHosts => _jumps ??= Host.JumpHosts.Count == 0 ? "" : string.Join(" → ", Host.JumpHosts.Select(owner.HostName));
    public string LastUsed => _used is { } at ? at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";

    /// <summary>The tree was read again, or the host was used; false when neither touched this row.</summary>
    internal bool Refresh(HostNode node)
    {
        var used = owner.LastUsed(node.Host!);
        if (ReferenceEquals(node, Node) && used == _used) return false;
        (Node, _used, _labels, _folder, _jumps) = (node, used, null, null, null);
        return true;
    }

    static Comparison<HostsTableRow> By(Func<HostsTableRow, string> key) => (a, b) => NaturalComparer.Instance.Compare(key(a), key(b));

    /// <summary>Each column's order, by the column's id. Text compares naturally: web2 before web10, 10.0.0.9 before 10.0.0.10.</summary>
    public static IReadOnlyDictionary<string, Comparison<HostsTableRow>> Comparers { get; } = new Dictionary<string, Comparison<HostsTableRow>>
    {
        ["status"] = (a, b) => a.Node.Reach.CompareTo(b.Node.Reach),
        ["name"] = By(r => r.Name),
        ["address"] = By(r => r.Address),
        ["port"] = (a, b) => a.PortNumber.CompareTo(b.PortNumber),
        ["user"] = By(r => r.User),
        ["signin"] = By(r => r.SignIn),
        ["environment"] = By(r => r.Environment),
        ["labels"] = By(r => r.LabelsText),
        ["folder"] = By(r => r.Folder),
        ["os"] = By(r => r.Os),
        ["protocols"] = By(r => r.Protocols),
        ["jumps"] = By(r => r.JumpHosts),
        ["lastused"] = (a, b) => Nullable.Compare(a._used, b._used),
    };
}

/// <summary>
/// A document tab for managing many hosts: a row per host matching the pane's search, chips and Down filter (one set of filters, shared
/// with the pane, so both always show the same hosts), its own multi-selection, and the pane's selection commands acting on that
/// selection. Costs nothing until opened. The rows are updated in one step of their own after each change, not inside the pane's.
/// </summary>
// NOTE: not part of the session file, as the infrastructure tabs aren't: it doesn't come back after a restart. A "hosts table" case
// in CaptureTab / RestoreSession (WorkspaceViewModel.Session.cs) is the upgrade.
public sealed partial class HostsTableTabViewModel : TabViewModel
{
    readonly Dictionary<Guid, HostsTableRow> _byHost = [];
    readonly HashSet<HostsTableRow> _selected = [];
    List<HostNode>? _pending;
    bool _treeChanged;

    public HostsTableTabViewModel(WorkspaceViewModel owner, HostsViewModel hosts) : base(owner)
    {
        Hosts = hosts;
        Title = "Hosts";
        Terminals = Scoped(hosts.OpenTerminalsForSelectionCommand);
        Run = Scoped(hosts.BroadcastToSelectionCommand);
        Playbook = Scoped(hosts.RunPlaybookCommand);
        Delete = Scoped(hosts.DeleteCommand);
        hosts.Matched += OnMatched;
        hosts.TreeChanged += OnTreeChanged;
        hosts.ReachChanged += OnReachChanged;
        hosts.RefreshMatches();
        Show();
    }

    public HostsViewModel Hosts { get; }

    /// <summary>The matching hosts, sorted.</summary>
    public IReadOnlyList<HostsTableRow> Rows { get; private set; } = [];

    /// <summary>The id of the column the rows are sorted by (<see cref="HostsTableRow.Comparers"/>).</summary>
    public string SortColumn { get; private set; } = "name";
    public bool SortDescending { get; private set; }

    public ICommand Terminals { get; }
    public ICommand Run { get; }
    public ICommand Playbook { get; }
    public ICommand Delete { get; }

    [ObservableProperty] public partial bool HasSelection { get; private set; }
    [ObservableProperty] public partial string SelectionText { get; private set; } = "No hosts selected";

    /// <summary>Other rows show, or in another order.</summary>
    public event Action? RowsChanged;
    /// <summary>What the rows show changed (a reload, a use, a reachability result), not which ones.</summary>
    public event Action? CellsChanged;
    public event Action? SelectionChanged;

    /// <summary>The selected rows, in table order.</summary>
    public IReadOnlyList<HostsTableRow> Selected => [.. Rows.Where(_selected.Contains)];

    public int SelectedCount => _selected.Count;

    public bool IsSelected(HostsTableRow row) => _selected.Contains(row);

    /// <summary>Exactly these rows are selected now.</summary>
    public void Select(IEnumerable<HostsTableRow> rows)
    {
        _selected.Clear();
        _selected.UnionWith(rows);
        SelectionUpdated();
    }

    /// <summary>In or out of the selection, the others staying.</summary>
    public void Toggle(HostsTableRow row)
    {
        if (!_selected.Add(row)) _selected.Remove(row);
        SelectionUpdated();
    }

    void SelectionUpdated()
    {
        HasSelection = _selected.Count > 0;
        SelectionText = _selected.Count == 0 ? "No hosts selected" : $"{_selected.Count} selected";
        SelectionChanged?.Invoke();
    }

    public IReadOnlyList<HostNode> SelectedNodes => [.. Selected.Select(r => r.Node)];

    /// <summary>A click on a column's header: ascending, or the other way round when it is already the sort.</summary>
    public void SortBy(string column) => SortBy(column, column == SortColumn && !SortDescending);

    public void SortBy(string column, bool descending)
    {
        (SortColumn, SortDescending) = (column, descending);
        List<HostsTableRow> rows = [.. Rows];
        Sort(rows);
        Rows = rows;
        RowsChanged?.Invoke();
    }

    /// <summary>The name decides between rows the column doesn't, so the order never depends on what came before.</summary>
    void Sort(List<HostsTableRow> rows)
    {
        var (compare, name, sign) = (HostsTableRow.Comparers[SortColumn], HostsTableRow.Comparers["name"], SortDescending ? -1 : 1);
        rows.Sort((a, b) => compare(a, b) * sign is var c and not 0 ? c : name(a, b));
    }

    /// <summary>A command of <see cref="HostsViewModel"/> that reads its selection, acting on the table's selection instead.</summary>
    public ICommand Scoped(ICommand command) => new ScopedCommand(this, command);

    void OnMatched(List<HostNode> nodes)
    {
        var queued = _pending is not null;
        _pending = nodes;
        if (!queued) Ui.Post(Show); // a step of its own, after the pane's; several changes in a row land once
    }

    void OnTreeChanged() => _treeChanged = true;

    void OnReachChanged() => CellsChanged?.Invoke();

    // NOTE: a reachability result or a use doesn't re-sort, so rows don't move under the pointer while a check runs: a sort on Status or
    // Last used is as of when it was clicked. Re-sorting once a check has finished (the end of CheckReachability's batch) is the upgrade.
    void Show()
    {
        if (_pending is not { } nodes) return;
        _pending = null;
        var treeChanged = _treeChanged;
        _treeChanged = false;
        List<HostsTableRow> rows = new(nodes.Count);
        var cells = false;
        foreach (var n in nodes)
        {
            if (_byHost.TryGetValue(n.Host!.Id, out var row)) cells |= row.Refresh(n);
            else _byHost[n.Host.Id] = row = new HostsTableRow(Hosts, n);
            rows.Add(row);
        }
        if (_byHost.Count > Hosts.Hosts.Count) // hosts gone since: their rows go too
            foreach (var id in _byHost.Keys.Except(Hosts.Hosts.Select(h => h.Id)).ToList()) _byHost.Remove(id);
        var shown = rows.ToHashSet();
        if (treeChanged || rows.Count != Rows.Count || !shown.SetEquals(Rows))
        {
            Sort(rows);
            if (!rows.SequenceEqual(Rows))
            {
                Rows = rows;
                if (_selected.RemoveWhere(r => !shown.Contains(r)) > 0) SelectionUpdated(); // an action never reaches what isn't shown
                RowsChanged?.Invoke();
            }
        }
        if (cells) CellsChanged?.Invoke();
    }

    public override void OnClosed()
    {
        Hosts.Matched -= OnMatched;
        Hosts.TreeChanged -= OnTreeChanged;
        Hosts.ReachChanged -= OnReachChanged;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    sealed class ScopedCommand(HostsTableTabViewModel tab, ICommand inner) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => inner.CanExecuteChanged += value;
            remove => inner.CanExecuteChanged -= value;
        }

        public bool CanExecute(object? parameter) => inner.CanExecute(parameter);

        public void Execute(object? parameter) => tab.Hosts.ActOn(tab.SelectedNodes, () => inner.Execute(parameter));
    }
}
