using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A storage of the datacenter's configuration.</summary>
public sealed record PveStorageConfigRow(PveStorageConfig Config)
{
    static readonly string[] Where = ["path", "server", "export", "share", "datastore", "pool", "vgname", "thinpool", "portal", "target"];

    public string Name => Config.Storage;
    public string Kind => PveStorageTypes.Of(Config.Type).Name + (Config.Get("shared") == "1" ? " · shared" : "");
    public string Content => Config.Content.Replace(",", ", ", StringComparison.Ordinal);
    public string Detail => string.Join(" · ", new[] { string.Join(" ", Where.Select(Config.Get).Where(v => v is not null)), Config.Nodes is { } n ? $"nodes {n}" : "all nodes",
        Config.Get("prune-backups") is { } keep ? $"keep {keep}" : null }.Where(x => !string.IsNullOrEmpty(x)));
    public bool IsDisabled => Config.Disabled;
}

/// <summary>
/// A connection's Datacenter tab: the cluster's storage configuration (add any storage type with a scan for its choices, edit its
/// content, nodes, retention and options, enable or disable, remove), its scheduled backup jobs, users and API tokens, groups,
/// roles, permissions, pools, the firewall, HA, replication, realms, ACME, resource mappings, SDN, and the cluster's tasks.
/// </summary>
public sealed partial class PveClusterTabViewModel : PveTabBase
{
    public const int StorageTab = 0, BackupJobsTab = 1, SdnTab = 13, ClusterTasksTab = 14;
    bool _stale = true, _jobsStale = true;

    public PveClusterTabViewModel(WorkspaceViewModel owner, Guid connectionId) : base(owner, connectionId) =>
        Title = $"{Session?.Connection.Name ?? "Proxmox"} (datacenter)";

    protected override int TasksTab => ClusterTasksTab;

    /// <summary>The cluster's network map.</summary>
    [RelayCommand]
    void NetworkMap() => Proxmox.OpenNetworkMap(ConnectionId, null);

    /// <summary>The cluster's SDN: zones, VNets and subnets, controllers; apply or revert.</summary>
    public PveSdnViewModel Sdn => field ??= new(Proxmox, () => Session);
    protected override int ChartsTab => -1;
    protected override bool Mine(PveTask task) => true;

    [ObservableProperty] public partial IReadOnlyList<PveStorageConfigRow> StorageConfigs { get; private set; } = [];
    [ObservableProperty] public partial PveStorageConfigRow? SelectedConfig { get; set; }

    protected override async Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts)
    {
        if (SubTab == StorageTab && (all || _stale))
        {
            _stale = false;
            var keep = SelectedConfig?.Name;
            StorageConfigs = [.. (await client.StorageConfigsAsync(CancellationToken.None)).Select(c => new PveStorageConfigRow(c))];
            SelectedConfig = StorageConfigs.FirstOrDefault(c => c.Name == keep);
        }
        if (SubTab == BackupJobsTab && (all || _jobsStale))
        {
            _jobsStale = false;
            await RefreshJobsAsync(client);
        }
        await RefreshAccessAsync(client, s, all);
        await RefreshHaAsync(client, s, all);
        await RefreshSetupAsync(client, s, all);
        if (SubTab == SdnTab) await Sdn.RefreshAsync(all);
    }

    async Task<bool> SaveAsync(string what, Func<PveClient, CancellationToken, Task> save)
    {
        _stale = true;
        return await RunAsync(null, "", what, async (client, ct) =>
        {
            await save(client, ct);
            return null;
        });
    }

    string? ScanNode => Session?.Nodes.FirstOrDefault();

    const string Id = "ID", Content = "Content", Nodes = "Nodes", Enabled = "Enabled", Keep = "Keep backups";

    static IEnumerable<BrokerField> CommonFields(PveStorageType type, PveStorageConfig? c) =>
    [
        BrokerField.Text(Content, c?.Content ?? DefaultContent(type), help: $"Comma-separated, from: {type.Contents}"),
        BrokerField.Text(Nodes, c?.Nodes ?? "", "pve1,pve2", "Blank: every node"),
        BrokerField.Text(Keep, c?.Get("prune-backups") ?? "", "keep-last=3,keep-daily=7,keep-weekly=4", "For backups: how many to keep when pruning (blank: the job's setting)"),
        BrokerField.Check(Enabled, c?.Disabled != true),
    ];

    static string DefaultContent(PveStorageType type) => type.Type switch
    {
        "pbs" => "backup",
        "lvm" or "lvmthin" or "zfspool" or "iscsi" or "rbd" => type.Contents.Split(',')[0] + (type.Type == "iscsi" ? "" : ",rootdir"),
        _ => "iso,vztmpl,backup,snippets",
    };

    static string? CheckCommon(BrokerFormViewModel f, PveStorageType type)
    {
        var allowed = type.Contents.Split(',');
        return f.Value(Content).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(c => !allowed.Contains(c)) is { } bad
            ? $"{type.Name} can't hold \"{bad}\": {type.Contents}."
            : null;
    }

    /// <summary>The scan behind the form's Test button: the choices the first node sees for the type (exports, shares, groups, pools, targets).</summary>
    Func<BrokerFormViewModel, Task<string>>? Scan(PveStorageType type)
    {
        if (ScanNode is not { } node || Session is not { } s) return null;
        string V(BrokerFormViewModel f, string key) => f.Fields.FirstOrDefault(x => x.Label == Label(type, key))?.Value.Trim() ?? "";
        (string Kind, string Key, Func<BrokerFormViewModel, (string, string?)[]> Args)? scan = type.Type switch
        {
            "nfs" => ("nfs", "path", f => [("server", V(f, "server"))]),
            "cifs" => ("cifs", "share", f => [("server", V(f, "server")), ("username", Blank(V(f, "username"))), ("password", Blank(V(f, "password"))), ("domain", Blank(V(f, "domain")))]),
            "lvm" => ("lvm", "vg", _ => []),
            "lvmthin" => ("lvmthin", "lv", f => [("vg", V(f, "vgname"))]),
            "zfspool" => ("zfs", "pool", _ => []),
            "iscsi" => ("iscsi", "target", f => [("portal", V(f, "portal"))]),
            _ => null,
        };
        if (scan is not { } sc) return null;
        return async f =>
        {
            var found = await Proxmox.Client(s).ScanAsync(node, sc.Kind, sc.Key, CancellationToken.None, sc.Args(f));
            return found.Count == 0 ? $"{node} found nothing." : $"{node} sees: {string.Join(", ", found)}";
        };
    }

    static string? Blank(string v) => v.Length == 0 ? null : v;
    static string Label(PveStorageType type, string key) => type.Fields.First(x => x.Key == key).Label;

    [RelayCommand]
    async Task AddStorage()
    {
        var types = PveStorageTypes.All;
        var pick = new BrokerFormViewModel("Add storage", "Next")
        {
            BrokerField.Choice("Type", [.. types.Select(t => t.Name)], help: "Ceph RBD and CephFS: this cluster's own Ceph, or an external one with its monitors and key"),
        };
        if (await Ui.ShowDialogAsync(pick) != true) return;
        var type = types.First(t => t.Name == pick.Value("Type"));
        var form = new BrokerFormViewModel($"Add {type.Name} storage", "Add", type.Fields.Any(f => f.Help?.StartsWith("Test", StringComparison.Ordinal) == true)
            ? "Test asks the first node what it finds (exports, shares, groups, pools, targets) with what you typed." : null)
        {
            BrokerField.Text(Id, "", type.Type == "pbs" ? "pbs" : "data", "Its name in Proxmox"),
        };
        foreach (var field in type.Fields)
            form.Add(field.Secret ? BrokerField.Password(field.Label, "", field.Help) : BrokerField.Text(field.Label, "", field.Example, field.Help ?? (field.Required ? null : "Optional")));
        foreach (var field in CommonFields(type, null)) form.Add(field);
        form.Test = Scan(type);
        form.Validate = f => !StorageId().IsMatch(f.Value(Id).Trim()) ? "The ID starts with a letter: letters, digits, - and _."
            : type.Fields.FirstOrDefault(x => x.Required && f.Value(x.Label).Trim().Length == 0) is { } missing ? $"{missing.Label} is needed."
            : CheckCommon(f, type);
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> values = new() { ["storage"] = form.Value(Id).Trim(), ["type"] = type.Type };
        foreach (var field in type.Fields)
            if (form.Value(field.Label).Trim() is { Length: > 0 } v) values[field.Key] = v;
        Common(form, values, null);
        CephKeyring(values, null);
        foreach (var field in type.Fields.Where(x => x.Secret)) form[field.Label].Value = "";
        await SaveAsync($"Add storage {values["storage"]}", (client, ct) => client.CreateStorageAsync(values, ct));
    }

    /// <summary>The common fields into <paramref name="values"/>; emptied ones of <paramref name="was"/> into the returned delete list.</summary>
    static List<string> Common(BrokerFormViewModel f, Dictionary<string, string> values, PveStorageConfig? was)
    {
        List<string> delete = [];
        void Put(string key, string label)
        {
            var v = string.Join(',', f.Value(label).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            if (v.Length > 0 && v != was?.Get(key)) values[key] = v;
            else if (v.Length == 0 && was?.Get(key) is not null) delete.Add(key);
        }
        Put("content", Content);
        Put("nodes", Nodes);
        Put("prune-backups", Keep);
        var disable = !f.Checked(Enabled);
        if (disable && was?.Disabled != true) values["disable"] = "1";
        else if (!disable && was?.Disabled == true) delete.Add("disable");
        return delete;
    }

    /// <summary>Where a storage is (server, path, pool…) doesn't change; its content, nodes, retention, options and secrets do.</summary>
    static readonly HashSet<string> Fixed = ["path", "server", "export", "share", "datastore", "pool", "vgname", "thinpool", "portal", "target", "subdir"];

    [RelayCommand]
    async Task EditStorage(PveStorageConfigRow? row)
    {
        if ((row ?? SelectedConfig) is not { } r) return;
        var c = r.Config;
        var type = PveStorageTypes.Of(c.Type);
        var where = string.Join(", ", type.Fields.Where(x => Fixed.Contains(x.Key) && c.Get(x.Key) is not null).Select(x => $"{x.Label} {c.Get(x.Key)}"));
        var form = new BrokerFormViewModel($"Storage {c.Storage}", "Save", $"{type.Name}{(where.Length > 0 ? $": {where}" : "")}. To move it, add a new storage.");
        var editable = type.Fields.Where(x => !Fixed.Contains(x.Key)).ToList();
        foreach (var field in editable)
            form.Add(field.Secret ? BrokerField.Password(field.Label, "", "Blank keeps it") : BrokerField.Text(field.Label, c.Get(field.Key) ?? "", field.Example, field.Required ? null : "Optional"));
        foreach (var field in CommonFields(type, c)) form.Add(field);
        form.Validate = f => CheckCommon(f, type);
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> values = [];
        var delete = Common(form, values, c);
        foreach (var field in editable)
        {
            var v = form.Value(field.Label).Trim();
            if (field.Secret) { if (v.Length > 0) values[field.Key] = v; }
            else if (v.Length > 0 && v != c.Get(field.Key)) values[field.Key] = v;
            else if (v.Length == 0 && c.Get(field.Key) is not null) delete.Add(field.Key);
        }
        CephKeyring(values, c);
        foreach (var field in editable.Where(x => x.Secret)) form[field.Label].Value = "";
        if (values.Count == 0 && delete.Count == 0) return;
        await SaveAsync($"Storage {c.Storage}", (client, ct) => client.UpdateStorageAsync(c.Storage, values, delete, ct, c.Get("digest")));
    }

    [RelayCommand]
    Task ToggleStorage(PveStorageConfigRow? row)
    {
        if ((row ?? SelectedConfig) is not { } r) return Task.CompletedTask;
        var enable = r.IsDisabled;
        return SaveAsync($"{(enable ? "Enable" : "Disable")} {r.Name}", (client, ct) =>
            client.UpdateStorageAsync(r.Name, enable ? new Dictionary<string, string>() : new() { ["disable"] = "1" }, enable ? ["disable"] : [], ct));
    }

    [RelayCommand]
    async Task RemoveStorage(PveStorageConfigRow? row)
    {
        if ((row ?? SelectedConfig) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove storage", $"Remove {r.Name} from the datacenter's storages? What it holds stays where it is (re-add it to see it again), but guests whose disks are on it won't start.", "Remove", danger: true)) return;
        await SaveAsync($"Remove storage {r.Name}", (client, ct) => client.DeleteStorageAsync(r.Name, ct));
    }

    /// <summary>An external Ceph cluster's key typed in the form, as the keyring Proxmox stores (for its user).</summary>
    static void CephKeyring(Dictionary<string, string> values, PveStorageConfig? was)
    {
        if (values.GetValueOrDefault("keyring") is { Length: > 0 } key)
            values["keyring"] = PveStorageTypes.Keyring(values.GetValueOrDefault("username") ?? was?.Get("username"), key);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z][A-Za-z0-9_.-]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex StorageId();
}
