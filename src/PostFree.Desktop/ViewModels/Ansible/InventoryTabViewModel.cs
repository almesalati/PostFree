using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;

namespace PostFree.Desktop.ViewModels;

/// <summary>A group of the inventory tree, at its depth (rename in place).</summary>
public sealed partial class AnsibleGroupRow : ObservableObject
{
    readonly InventoryTabViewModel _tab;
    readonly bool _loading;

    internal AnsibleGroupRow(InventoryTabViewModel tab, AnsibleGroup group, AnsibleGroup? parent, int depth)
    {
        _loading = true;
        (_tab, Group, Parent, Depth) = (tab, group, parent, depth);
        Name = group.Name;
        _loading = false;
    }

    public AnsibleGroup Group { get; }
    internal AnsibleGroup? Parent { get; }
    public int Depth { get; }
    public double Indent => Depth * 16;
    public bool IsAll => Group.Name == "all" && Parent is null;
    public string Detail => WorkspaceHomeViewModel.Plural(Group.Hosts.Count, "host") + (Group.Children.Count > 0 ? " · " + WorkspaceHomeViewModel.Plural(Group.Children.Count, "group") : "");

    [ObservableProperty] public partial string Name { get; set; } = "";

    partial void OnNameChanged(string value)
    {
        if (_loading || IsAll || value.Trim().Length == 0) return;
        Group.Name = value.Trim();
        _tab.Edited();
    }

    internal void RefreshDetail() => OnPropertyChanged(nameof(Detail));
}

/// <summary>A host of the selected group (rename in place); its vars are edited below the list.</summary>
public sealed partial class AnsibleHostRow : ObservableObject
{
    readonly InventoryTabViewModel _tab;
    readonly bool _loading;

    internal AnsibleHostRow(InventoryTabViewModel tab, AnsibleHost host)
    {
        _loading = true;
        (_tab, Host) = (tab, host);
        Name = host.Name;
        _loading = false;
    }

    public AnsibleHost Host { get; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    public string Detail => string.Join("  ", Host.Vars.Children.Take(3).Select(kv => $"{AnsibleMap.KeyOf(kv.Key)}={AnsibleYaml.ToText(kv.Value)}"));

    partial void OnNameChanged(string value)
    {
        if (_loading || value.Trim().Length == 0) return;
        Host.Name = value.Trim();
        _tab.Edited();
    }

    internal void RefreshDetail() => OnPropertyChanged(nameof(Detail));
}

/// <summary>
/// The inventory editor (<c>ansible/inventory/*.yml</c>): the group tree (add child groups, rename, delete), the selected group's
/// hosts and vars, the selected host's vars, and "Import hosts" from the workspace's infrastructure inventory.
/// </summary>
public sealed partial class InventoryTabViewModel : AnsibleTabViewModel
{
    AnsibleInventory _inventory = new();

    public InventoryTabViewModel(WorkspaceViewModel owner, string path) : base(owner, path)
    {
        GroupVars = new AnsibleVarsViewModel(() => SelectedGroup?.Group.Vars, map => { if (SelectedGroup is { } g) g.Group.Vars = map ?? new(); }, Edited);
        HostVars = new AnsibleVarsViewModel(() => SelectedHost?.Host.Vars, map =>
        {
            if (SelectedHost is not { } h) return;
            h.Host.Vars = map ?? new();
            h.RefreshDetail();
        }, Edited);
    }

    public override string Icon => "ServerMultiple24";
    public AnsibleInventory Inventory => _inventory;
    public ObservableCollection<AnsibleGroupRow> Groups { get; } = [];
    public ObservableCollection<AnsibleHostRow> Hosts { get; } = [];
    [ObservableProperty] public partial AnsibleGroupRow? SelectedGroup { get; set; }
    [ObservableProperty] public partial AnsibleHostRow? SelectedHost { get; set; }
    public AnsibleVarsViewModel GroupVars { get; }
    public AnsibleVarsViewModel HostVars { get; }
    public bool HasHost => SelectedHost is not null;

    protected override object Model => _inventory;
    protected override object Read() => AnsibleInventory.Parse(Owner.Store.ReadAnsible(Path));
    protected override string SnapshotOf(object model) => ((AnsibleInventory)model).ToYaml();
    protected override string Render() => _inventory.ToYaml();
    protected override string? RunTarget => Ansible.Files.FirstOrDefault(f => f.Kind == Core.Storage.AnsibleFileKind.Playbook)?.Path;

    protected override void Load(object model)
    {
        _inventory = (AnsibleInventory)model;
        _ = _inventory.All; // the tree always has its root
        RebuildGroups(SelectedGroup?.Group.Name);
    }

    protected override void ApplyYaml(string yaml) => Load(AnsibleInventory.Parse(yaml));

    protected override Action Writer()
    {
        var (path, text, store) = (Path, Render(), Owner.Store);
        return () => store.SaveAnsible(path, text);
    }

    protected override IReadOnlyList<AnsibleIssue> Validate(AnsibleContext context)
    {
        List<AnsibleIssue> issues = [];
        foreach (var g in _inventory.AllGroups())
        {
            if (g.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                issues.Add(new(AnsibleSeverity.Warning, $"Group {g.Name}", "Group names should be letters, digits and _ (Ansible warns about others)."));
            foreach (var h in g.Hosts.GroupBy(h => h.Name).Where(x => x.Count() > 1))
                issues.Add(new(AnsibleSeverity.Error, $"Group {g.Name}", $"Host {h.Key} is listed twice."));
        }
        return issues;
    }

    protected override (IEnumerable<string> Vars, IEnumerable<string> Handlers) CompletionNames(AnsibleContext context) => (_inventory.VarNames(), []);

    void RebuildGroups(string? select)
    {
        Groups.Clear();
        foreach (var top in _inventory.Groups) Add(top, null, 0);
        SelectedGroup = Groups.FirstOrDefault(g => g.Group.Name == select) ?? Groups.FirstOrDefault(g => !g.IsAll && g.Group.Hosts.Count > 0) ?? Groups.FirstOrDefault();

        void Add(AnsibleGroup g, AnsibleGroup? parent, int depth)
        {
            Groups.Add(new AnsibleGroupRow(this, g, parent, depth));
            foreach (var c in g.Children) Add(c, g, depth + 1);
        }
    }

    partial void OnSelectedGroupChanged(AnsibleGroupRow? value)
    {
        Hosts.Clear();
        foreach (var h in value?.Group.Hosts ?? []) Hosts.Add(new AnsibleHostRow(this, h));
        GroupVars.Load();
        SelectedHost = Hosts.FirstOrDefault();
    }

    partial void OnSelectedHostChanged(AnsibleHostRow? value)
    {
        HostVars.Load();
        OnPropertyChanged(nameof(HasHost));
    }

    [RelayCommand]
    async Task AddGroup()
    {
        var parent = SelectedGroup?.Group ?? _inventory.All;
        if (AnsibleViewModel.CleanName(await Ui.InputAsync("New group", $"A child group of {parent.Name}: letters, digits and _.", "Group name", "webservers", "Add")) is not { } name) return;
        var group = new AnsibleGroup(name.Replace('-', '_').Replace(' ', '_'));
        parent.Children.Add(group);
        RebuildGroups(group.Name);
        Edited();
    }

    [RelayCommand]
    async Task DeleteGroup()
    {
        if (SelectedGroup is not { IsAll: false, Group: var g } row) return;
        if (g.Hosts.Count + g.Children.Count > 0 && !await Ui.ConfirmAsync("Delete group", $"Delete the group {g.Name} with its hosts and child groups (from this inventory)?", "Delete", danger: true))
            return;
        if (row.Parent is { } parent) parent.Children.Remove(g);
        else _inventory.Groups.Remove(g);
        RebuildGroups(row.Parent?.Name);
        Edited();
    }

    [RelayCommand]
    async Task AddHost()
    {
        if (SelectedGroup is not { } row) return;
        if (await Ui.InputAsync("Add host", $"A host in {row.Group.Name}: its name in the inventory (set ansible_host below when it differs from the address).", "Host", "web1", "Add")
            is not { Length: > 0 } typed) return;
        var host = new AnsibleHost(typed.Trim());
        row.Group.Hosts.Add(host);
        var hostRow = new AnsibleHostRow(this, host);
        Hosts.Add(hostRow);
        SelectedHost = hostRow;
        row.RefreshDetail();
        Edited();
    }

    [RelayCommand]
    void DeleteHost()
    {
        if (SelectedGroup is not { } row || SelectedHost is not { } h) return;
        row.Group.Hosts.Remove(h.Host);
        Hosts.Remove(h);
        SelectedHost = Hosts.FirstOrDefault();
        row.RefreshDetail();
        Edited();
    }

    /// <summary>Hosts from a source (the infrastructure inventory or the saved SSH hosts): into the selected group, or into their own groups when "all" is selected.</summary>
    [RelayCommand]
    async Task ImportHosts()
    {
        var sources = Ansible.InventorySources();
        if (sources.Count == 0) return;
        var source = sources[0];
        if (sources.Count > 1)
        {
            var pick = await Ui.ChooseAsync("Import hosts", "Import hosts from where?", sources[0].Name, sources[1].Name);
            if (pick is null) return;
            source = pick.Value ? sources[0] : sources[1];
        }
        var hosts = source.Hosts();
        if (hosts.Count == 0)
        {
            await Ui.AlertAsync("Import hosts", source is SavedHostsInventorySource ? "There are no saved SSH hosts yet (Remote hosts pane)."
                : $"The {source.Name.ToLowerInvariant()} has no systems or hardware with an IP address yet.");
            return;
        }
        var into = SelectedGroup is { IsAll: false } g ? g.Group : null;
        var where = into is null ? "into groups by kind and tag" : $"into {into.Name}";
        if (!await Ui.ConfirmAsync("Import hosts", $"Add {hosts.Count} host(s) from the {source.Name.ToLowerInvariant()} {where}? Each gets ansible_host; hosts already there are kept.", "Import"))
            return;
        var added = AnsibleInventoryMerge.Merge(_inventory, hosts, into);
        RebuildGroups(into?.Name ?? SelectedGroup?.Group.Name);
        if (added > 0) Edited();
    }
}
