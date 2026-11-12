using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A container template to pick: its file name, storage and size.</summary>
public sealed record PveTemplateChoice(string VolId, string Storage, long? Size)
{
    public string Name => VolId[(VolId.IndexOf('/') + 1)..];
    public string Detail => $"{Storage}{(Size is { } s ? $" · {RabbitTables.Size(s)}" : "")}";
}

/// <summary>A mount point row of the container builder: a new volume on a storage, or a node directory (a bind mount).</summary>
public sealed partial class PveCtMountRow(PveStorageChoice? storage) : ObservableObject
{
    public const string Volume = "New volume", Bind = "Node directory (bind mount)";
    public static IReadOnlyList<string> Kinds { get; } = [Volume, Bind];

    [ObservableProperty] public partial string Kind { get; set; } = Volume;
    [ObservableProperty] public partial PveStorageChoice? Storage { get; set; } = storage;
    [ObservableProperty] public partial string Size { get; set; } = "8";
    [ObservableProperty] public partial string HostPath { get; set; } = "";
    [ObservableProperty] public partial string Path { get; set; } = "/data";
    [ObservableProperty] public partial bool Backup { get; set; } = true;
    [ObservableProperty] public partial bool ReadOnly { get; set; }

    public bool IsVolume => Kind == Volume;
    public bool IsBind => Kind == Bind;

    partial void OnKindChanged(string value)
    {
        OnPropertyChanged(nameof(IsVolume));
        OnPropertyChanged(nameof(IsBind));
    }
}

/// <summary>
/// The New container builder, step by step: General (node, id, hostname, root password and SSH keys, unprivileged, nesting and
/// Docker features, pool, tags, start at boot), Template (picked from the node's template storages with a search, downloaded from
/// Proxmox's catalogue or uploaded on the spot), Disks (the root disk on a storage shown with its free space, any number of mount
/// points: new volumes or bind mounts), CPU, Memory (and swap), Network (a bridge picked from the node's, IPv4 and IPv6 by DHCP,
/// SLAAC or static, VLAN, MAC, firewall), DNS and Confirm (what Proxmox gets, start after creating). The dialog closes with true on
/// Create; <see cref="Spec"/> is the container.
/// </summary>
public sealed partial class PveCtWizardViewModel : PveWizardViewModel
{
    public const int GeneralStep = 0, TemplateStep = 1, DisksStep = 2, CpuStep = 3, MemoryStep = 4, NetworkStep = 5, DnsStep = 6, ConfirmStep = 7;
    const string NoPool = "(none)";
    public const string Dhcp = "DHCP", Static = "Static", None = "None", Slaac = "SLAAC (auto)";

    readonly ProxmoxViewModel _proxmox;
    readonly PveSession _session;

    public PveCtWizardViewModel(ProxmoxViewModel proxmox, PveSession session, string node, int nextId)
        : base(("General", "Info"), ("Template", "Box"), ("Disks", "HardDrive"), ("CPU", "DeveloperBoard"), ("Memory", "Ram"), ("Network", "Router"), ("DNS", "Globe"), ("Confirm", "Checkmark"))
    {
        (_proxmox, _session) = (proxmox, session);
        Nodes = [.. session.Resources.Where(r => r.Type == "node" && r.Status == "online" && r.Node is not null).Select(r => r.Node!).Order(StringComparer.Ordinal)];
        if (!Nodes.Contains(node)) Nodes = [node, .. Nodes];
        CtId = nextId.ToString(CultureInfo.InvariantCulture);
        Node = node;
        Ready = LoadAsync(node);
    }

    public string Title => $"New container on {_session.Connection.Name}";
    public IReadOnlyList<string> Nodes { get; }
    /// <summary>Done when the first node's choices are read (tests wait on it).</summary>
    public Task Ready { get; private set; }
    public IReadOnlyList<string> Ipv4Modes { get; } = [Dhcp, Static, None];
    public IReadOnlyList<string> Ipv6Modes { get; } = [None, Dhcp, Slaac, Static];
    public IReadOnlyList<PveMemoryPreset> MemoryPresets { get; } = [.. ((int[])[256, 512, 1024, 2048, 4096, 8192]).Select(m => new PveMemoryPreset(m, m < 1024 ? $"{m} MiB" : $"{m / 1024} GiB"))];

    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? Progress { get; private set; }

    // General
    [ObservableProperty] public partial string Node { get; set; }
    [ObservableProperty] public partial string CtId { get; set; }
    [ObservableProperty] public partial string Hostname { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string Repeat { get; set; } = "";
    [ObservableProperty] public partial string SshKeys { get; set; } = "";
    [ObservableProperty] public partial bool Unprivileged { get; set; } = true;
    [ObservableProperty] public partial bool Nesting { get; set; } = true;
    [ObservableProperty] public partial bool Keyctl { get; set; }
    [ObservableProperty] public partial bool Fuse { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> Pools { get; private set; } = [NoPool];
    [ObservableProperty] public partial string Pool { get; set; } = NoPool;
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial bool OnBoot { get; set; }

    // Template
    [ObservableProperty] public partial string TemplateFilter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PveTemplateChoice> AllTemplates { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveTemplateChoice> Templates { get; private set; } = [];
    [ObservableProperty] public partial PveTemplateChoice? Template { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveStorageChoice> TemplateStorages { get; private set; } = [];

    // Disks
    [ObservableProperty] public partial IReadOnlyList<PveStorageChoice> RootStorages { get; private set; } = [];
    [ObservableProperty] public partial PveStorageChoice? RootStorage { get; set; }
    [ObservableProperty] public partial string RootSize { get; set; } = "8";
    public ObservableCollection<PveCtMountRow> Mounts { get; } = [];
    public IReadOnlyList<string> MountKinds => PveCtMountRow.Kinds;

    // CPU and memory
    [ObservableProperty] public partial string Cores { get; set; } = "1";
    [ObservableProperty] public partial string CpuLimit { get; set; } = "";
    [ObservableProperty] public partial string Memory { get; set; } = "512";
    [ObservableProperty] public partial string Swap { get; set; } = "512";

    // Network and DNS
    [ObservableProperty] public partial bool UseNetwork { get; set; } = true;
    [ObservableProperty] public partial IReadOnlyList<PveBridgeChoice> Bridges { get; private set; } = [];
    [ObservableProperty] public partial PveBridgeChoice? Bridge { get; set; }
    [ObservableProperty] public partial string NicName { get; set; } = "eth0";
    [ObservableProperty] public partial string Ipv4Mode { get; set; } = Dhcp;
    [ObservableProperty] public partial string Ip { get; set; } = "";
    [ObservableProperty] public partial string Gateway { get; set; } = "";
    [ObservableProperty] public partial string Ipv6Mode { get; set; } = None;
    [ObservableProperty] public partial string Ip6 { get; set; } = "";
    [ObservableProperty] public partial string Gateway6 { get; set; } = "";
    [ObservableProperty] public partial string Vlan { get; set; } = "";
    [ObservableProperty] public partial string Mac { get; set; } = "";
    [ObservableProperty] public partial bool Firewall { get; set; } = true;
    [ObservableProperty] public partial string DnsDomain { get; set; } = "";
    [ObservableProperty] public partial string DnsServers { get; set; } = "";

    // Confirm
    [ObservableProperty] public partial bool Start { get; set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Summary { get; private set; } = [];

    public bool IsStatic4 => Ipv4Mode == Static;
    public bool IsStatic6 => Ipv6Mode == Static;
    public string MemorySummary => int.TryParse(Memory, out var m) && m > 0 ? m < 1024 ? $"{m} MiB" : $"{m / 1024d:0.##} GiB" : "";

    partial void OnNodeChanged(string value)
    {
        if (Ready is not null) Ready = LoadAsync(value);
    }

    partial void OnTemplateFilterChanged(string value) => FilterTemplates();
    partial void OnAllTemplatesChanged(IReadOnlyList<PveTemplateChoice> value) => FilterTemplates();
    partial void OnIpv4ModeChanged(string value) => OnPropertyChanged(nameof(IsStatic4));
    partial void OnIpv6ModeChanged(string value) => OnPropertyChanged(nameof(IsStatic6));
    partial void OnMemoryChanged(string value) => OnPropertyChanged(nameof(MemorySummary));

    partial void OnUnprivilegedChanged(bool value)
    {
        if (!value) Keyctl = false;
    }

    protected override void Entered(int step)
    {
        if (step == ConfirmStep) Summary = BuildSummary();
    }

    void FilterTemplates()
    {
        var q = TemplateFilter.Trim();
        Templates = q.Length == 0 ? AllTemplates : [.. AllTemplates.Where(t => t.Name.Contains(q, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>The node's storages (with free space), templates, bridges, and the cluster's pools.</summary>
    async Task LoadAsync(string node)
    {
        IsLoading = true;
        Error = null;
        try
        {
            var client = _proxmox.Client(_session);
            var storages = (await client.StoragesAsync(node, CancellationToken.None)).Where(x => x.Active != 0).ToList();
            var roots = storages.Where(x => x.Holds("rootdir")).Select(x => new PveStorageChoice(x.Storage, x.Type, x.Avail, x.Total)).ToList();
            var tplStores = storages.Where(x => x.Holds("vztmpl")).ToList();
            var lists = await Task.WhenAll(tplStores.Select(x => client.ContentAsync(node, x.Storage, "vztmpl", CancellationToken.None)));
            var bridges = await client.NetworkAsync(node, CancellationToken.None, "any_bridge");
            IReadOnlyList<PvePool> pools;
            try { pools = await client.PoolsAsync(CancellationToken.None); }
            catch (PveApiException) { pools = []; }

            var keep = Template?.VolId;
            RootStorages = roots;
            TemplateStorages = [.. tplStores.Select(x => new PveStorageChoice(x.Storage, x.Type, x.Avail, x.Total))];
            AllTemplates = [.. tplStores.Zip(lists).SelectMany(p => p.Second.Select(v => new PveTemplateChoice(v.VolId, p.First.Storage, v.Size))).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
            Template = AllTemplates.FirstOrDefault(t => t.VolId == keep);
            Bridges = [.. bridges.OrderBy(b => b.Iface, StringComparer.Ordinal).Select(b => new PveBridgeChoice(b.Iface, b.Cidr ?? b.Comments?.Trim()))];
            Bridge = Bridges.FirstOrDefault(b => b.Name == Bridge?.Name) ?? Bridges.FirstOrDefault();
            Pools = [NoPool, .. pools.Select(p => p.PoolId)];
            var roomiest = roots.OrderByDescending(x => x.Free ?? 0).FirstOrDefault();
            RootStorage = roots.FirstOrDefault(x => x.Name == RootStorage?.Name) ?? roomiest;
            foreach (var m in Mounts) m.Storage = roots.FirstOrDefault(x => x.Name == m.Storage?.Name) ?? roomiest;
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { Error = $"{node}: {ex.Message}"; }
        finally { IsLoading = false; }
    }

    // ---- General ----

    /// <summary>This computer's SSH public keys (~/.ssh/*.pub), added to the list.</summary>
    [RelayCommand]
    async Task AddMyKeys()
    {
        var mine = await Task.Run(LocalSshKeys.Read);
        if (mine.Trim().Length == 0)
        {
            _ = Ui.AlertAsync("SSH keys", "No public key in ~/.ssh (ssh-keygen makes one).");
            return;
        }
        var have = SshKeys.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        SshKeys = string.Join('\n', have.Concat(mine.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(k => !have.Contains(k))));
    }

    // ---- Templates from here ----

    /// <summary>Proxmox's template catalogue: the picked one is downloaded to a template storage, then picked.</summary>
    [RelayCommand]
    async Task DownloadTemplate()
    {
        if (TemplateStorages.Count == 0)
        {
            _ = Ui.AlertAsync("Download template", $"No storage of {Node} holds container templates: add the vztmpl content to one (Datacenter > Storage).");
            return;
        }
        PveAplTemplate[] catalogue;
        try { catalogue = await _proxmox.Client(_session).AplInfoAsync(Node, CancellationToken.None); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Download template", ex.Message);
            return;
        }
        static string Label(PveAplTemplate t) => $"{t.Os} {t.Version} · {t.Headline ?? t.Package} ({t.Template})".Trim();
        var system = catalogue.Where(t => t.Section == "system").OrderBy(t => t.Template, StringComparer.Ordinal).ToList();
        var others = catalogue.Except(system).OrderBy(t => t.Template, StringComparer.Ordinal);
        string[] labels = [.. system.Concat(others).Select(Label)];
        var form = new BrokerFormViewModel("Download a container template", "Download", "From Proxmox's catalogue; the node downloads it itself.")
        {
            BrokerField.Choice("Template", labels, labels.FirstOrDefault(l => l.Contains("debian-12", StringComparison.Ordinal)) ?? labels.FirstOrDefault()),
            BrokerField.Choice("Storage", [.. TemplateStorages.Select(x => x.Name)]),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var picked = catalogue.First(t => Label(t) == form.Value("Template"));
        var storage = form.Value("Storage");
        Progress = $"{Node} is downloading {picked.Template}…";
        await TemplateTaskAsync($"Download {picked.Template}", (c, ct) => c.DownloadTemplateAsync(Node, storage, picked.Template, ct)!, $"{storage}:vztmpl/{picked.Template}");
    }

    /// <summary>Uploads a template (.tar.zst, .tar.xz, .tar.gz) from this computer, then picks it.</summary>
    [RelayCommand]
    async Task UploadTemplate()
    {
        if (TemplateStorages.Count == 0)
        {
            _ = Ui.AlertAsync("Upload template", $"No storage of {Node} holds container templates.");
            return;
        }
        if (await Ui.PickOpenFileAsync("Upload a container template", "Container templates|*.tar.zst;*.tar.xz;*.tar.gz|All files|*.*") is not { } file) return;
        var storage = TemplateStorages[0].Name;
        if (TemplateStorages.Count > 1)
        {
            var form = new BrokerFormViewModel("Upload template", "Upload") { BrokerField.Choice("Storage", [.. TemplateStorages.Select(x => x.Label)]) };
            if (await Ui.ShowDialogAsync(form) != true) return;
            storage = TemplateStorages.First(x => x.Label == form.Value("Storage")).Name;
        }
        var total = new FileInfo(file).Length;
        var progress = new Progress<long>(sent => Progress = $"Uploading {System.IO.Path.GetFileName(file)}: {(total > 0 ? 100 * sent / total : 0)}%");
        await TemplateTaskAsync($"Upload {System.IO.Path.GetFileName(file)}", (c, ct) => c.UploadAsync(Node, storage, "vztmpl", file, progress, ct)!,
            $"{storage}:vztmpl/{System.IO.Path.GetFileName(file)}");
    }

    async Task TemplateTaskAsync(string what, Func<PveClient, CancellationToken, Task<string?>> start, string volId)
    {
        if (await _proxmox.RunTaskAsync(_session, null, "", what, start)) await LoadAsync(Node);
        Progress = null;
        Template = AllTemplates.FirstOrDefault(t => t.VolId == volId) ?? Template;
    }

    // ---- Disks, memory ----

    [RelayCommand]
    void AddMount() => Mounts.Add(new PveCtMountRow(RootStorage) { Path = $"/data{(Mounts.Count == 0 ? "" : Mounts.Count + 1)}" });

    [RelayCommand]
    void RemoveMount(PveCtMountRow? row)
    {
        if (row is not null) Mounts.Remove(row);
    }

    [RelayCommand]
    void SetMemory(int mib) => Memory = mib.ToString(CultureInfo.InvariantCulture);

    // ---- Checks ----

    static bool Int(string text, int min, out int value) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min;

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$")]
    private static partial Regex HostnameRule();

    [GeneratedRegex("^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$")]
    private static partial Regex MacRule();

    public override string? Check(int step) => step switch
    {
        GeneralStep => !Int(CtId, 100, out var id) ? "CT id: a number from 100."
            : _session.Find(id) is { } taken ? $"{CtId} is {taken.Name}'s id: pick another."
            : !HostnameRule().IsMatch(Hostname.Trim()) ? "Hostname: letters, digits, - and . (a DNS name)."
            : Password.Length > 0 && Password.Length < 5 ? "The root password: at least 5 characters."
            : Password != Repeat ? "The two passwords differ."
            : Password.Length == 0 && SshKeys.Trim().Length == 0 ? "Set a root password or an SSH key: else nobody can sign in."
            : null,
        TemplateStep => Template is null ? "Pick a template (or download one from the catalogue)." : null,
        DisksStep => RootStorage is null ? "Pick a storage for the root disk."
            : !Int(RootSize, 1, out _) ? "Root disk: a size in GiB from 1."
            : Mounts.Select((m, i) => !m.Path.Trim().StartsWith('/') || m.Path.Trim() == "/" ? $"Mount point {i + 1}: a path in the container, such as /data."
                : m.IsVolume ? m.Storage is null ? $"Mount point {i + 1}: pick a storage." : !Int(m.Size, 1, out _) ? $"Mount point {i + 1}: a size in GiB from 1." : null
                : !m.HostPath.Trim().StartsWith('/') ? $"Mount point {i + 1}: the node directory's full path." : null).FirstOrDefault(e => e is not null),
        CpuStep => Cores.Trim().Length > 0 && !Int(Cores, 1, out _) ? "Cores: a number from 1 (blank: all of the node's)."
            : CpuLimit.Trim().Length > 0 && !(double.TryParse(CpuLimit.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var l) && l is >= 0 and <= 128) ? "CPU limit: a number such as 1.5." : null,
        MemoryStep => !Int(Memory, 16, out _) ? "Memory: MiB, from 16." : !Int(Swap, 0, out _) ? "Swap: MiB, from 0." : null,
        NetworkStep => !UseNetwork ? null : Bridge is null ? "Pick a bridge, or choose No network."
            : NicName.Trim().Length == 0 ? "Name the network device (eth0)."
            : IsStatic4 && (Ip.Trim().Length == 0 || Ip.Trim() == "dhcp" || !PveIpConfig.IsValid(Ip, false)) ? "IPv4: an address with its prefix, such as 192.168.1.50/24."
            : IsStatic4 && !PveIpConfig.IsValidGateway(Gateway, false) ? "IPv4 gateway: a plain address."
            : IsStatic6 && (Ip6.Trim().Length == 0 || !PveIpConfig.IsValid(Ip6, true)) ? "IPv6: an address with its prefix, such as fd00::50/64."
            : IsStatic6 && !PveIpConfig.IsValidGateway(Gateway6, true) ? "IPv6 gateway: a plain address."
            : Vlan.Trim().Length > 0 && !(Int(Vlan, 1, out var tag) && tag <= 4094) ? "VLAN tag: 1 to 4094."
            : Mac.Trim().Length > 0 && !MacRule().IsMatch(Mac.Trim()) ? "MAC address: six pairs such as BC:24:11:AA:BB:CC." : null,
        DnsStep => DnsServers.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(d => !System.Net.IPAddress.TryParse(d, out _)) is { } bad ? $"DNS server {bad}: an IP address." : null,
        _ => null,
    };

    /// <summary>The container as built when Create was pressed (null until then).</summary>
    public PveCtSpec? Result { get; private set; }

    protected override void Finish() => Result = Spec();

    /// <summary>The container as the steps now describe it (once they check out).</summary>
    public PveCtSpec Spec()
    {
        static int I(string s) => int.Parse(s.Trim(), CultureInfo.InvariantCulture);
        return new PveCtSpec(Node, I(CtId), Hostname.Trim(), Template!.VolId, RootStorage!.Name)
        {
            DiskGiB = I(RootSize), Pool = Pool == NoPool ? null : Pool, Tags = string.Join(';', Tags.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } t ? t : null,
            OnBoot = OnBoot, Password = Password.Length > 0 ? Password : null, SshKeys = SshKeys.Trim().Length > 0 ? SshKeys.Trim() : null,
            Unprivileged = Unprivileged, Nesting = Nesting, Keyctl = Keyctl, Fuse = Fuse,
            Mounts = [.. Mounts.Select(m => m.IsVolume ? new PveCtMount(m.Path.Trim(), m.Storage!.Name, I(m.Size)) { Backup = m.Backup, ReadOnly = m.ReadOnly }
                : new PveCtMount(m.Path.Trim(), null, 0, m.HostPath.Trim()) { ReadOnly = m.ReadOnly })],
            Cores = Cores.Trim().Length > 0 ? I(Cores) : null,
            CpuLimit = CpuLimit.Trim().Length > 0 ? double.Parse(CpuLimit.Trim(), CultureInfo.InvariantCulture) : null,
            MemoryMiB = I(Memory), SwapMiB = I(Swap),
            Bridge = UseNetwork ? Bridge?.Name : null, NicName = NicName.Trim(),
            Ip = Ipv4Mode switch { Dhcp => "dhcp", Static => Ip.Trim(), _ => null }, Gateway = IsStatic4 && Gateway.Trim().Length > 0 ? Gateway.Trim() : null,
            Ip6 = Ipv6Mode switch { Dhcp => "dhcp", Slaac => "auto", Static => Ip6.Trim(), _ => null }, Gateway6 = IsStatic6 && Gateway6.Trim().Length > 0 ? Gateway6.Trim() : null,
            Vlan = Vlan.Trim().Length > 0 ? I(Vlan) : null, Firewall = Firewall, Mac = Mac.Trim().Length > 0 ? Mac.Trim().ToUpperInvariant() : null,
            DnsDomain = DnsDomain.Trim().Length > 0 ? DnsDomain.Trim() : null,
            DnsServers = string.Join(' ', DnsServers.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } d ? d : null,
            Start = Start,
        };
    }

    /// <summary>Forgets the typed password (after the create task has it).</summary>
    public void ClearSecrets() => (Password, Repeat) = ("", "");

    IReadOnlyList<NetworkField> BuildSummary()
    {
        for (var i = 0; i < ConfirmStep; i++)
            if (Check(i) is { } problem) return [new("Not ready", problem)];
        var s = Spec();
        return
        [
            new("Container", $"{s.Hostname} ({s.VmId}) on {s.Node}{(s.Pool is { } p ? $", pool {p}" : "")}{(s.OnBoot ? ", starts at boot" : "")}"),
            new("Template", s.Template),
            new("Access", $"{(s.Unprivileged ? "unprivileged" : "privileged")}, root {(s.Password is not null ? "with a password" : "without a password")}{(s.SshKeys is { } k ? $", {k.Split('\n').Length} SSH key(s)" : "")}"),
            new("Features", string.Join(", ", new[] { s.Nesting ? "nesting" : null, s.Keyctl && s.Unprivileged ? "keyctl" : null, s.Fuse ? "FUSE" : null }.Where(x => x is not null)) is { Length: > 0 } f ? f : "none"),
            new("Disks", string.Join("\n", new[] { $"root: {s.DiskGiB} GiB on {s.Storage}" }.Concat(s.Mounts.Select(m => m.HostPath is { } h ? $"{m.Path}: {h} on the node" : $"{m.Path}: {m.SizeGiB} GiB on {m.Storage}")))),
            new("CPU", $"{(s.Cores is { } c ? $"{c} core{(c == 1 ? "" : "s")}" : "all cores")}{(s.CpuLimit is { } l ? $", limit {l.ToString(CultureInfo.CurrentCulture)}" : "")}"),
            new("Memory", $"{s.MemoryMiB} MiB, swap {s.SwapMiB} MiB"),
            new("Network", s.Bridge is { } b ? $"{s.NicName} on {b}: IPv4 {s.Ip ?? "none"}{(s.Gateway is { } g ? $" via {g}" : "")}, IPv6 {s.Ip6 ?? "none"}{(s.Vlan is { } v ? $", VLAN {v}" : "")}{(s.Firewall ? ", firewall" : "")}" : "none"),
            new("DNS", s.DnsServers is null && s.DnsDomain is null ? "the node's" : $"{s.DnsServers ?? "the node's servers"}{(s.DnsDomain is { } dd ? $", search {dd}" : "")}"),
            new("Config", string.Join("\n", s.Form().Where(kv => kv.Key is not ("vmid" or "hostname" or "start" or "password" or "ssh-public-keys")).Select(kv => $"{kv.Key}: {kv.Value}"))),
        ];
    }
}
