using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A network interface of the node, as configured.</summary>
public sealed record PveNetworkRow(PveInterface Interface)
{
    public string Name => Interface.Iface;
    public string Kind => Interface.Type + (Interface.Get("bridge_vlan_aware") == "1" ? " · VLAN aware" : "");
    public string Address => string.Join("  ", new[] { Interface.Get("cidr"), Interface.Get("cidr6") }.Where(x => x is not null));
    public string Detail => string.Join(" · ", new[]
    {
        Interface.Get("bridge_ports") is { } p ? $"ports {p}" : null, Interface.Get("slaves") is { } s ? $"slaves {s} ({Interface.Get("bond_mode")})" : null,
        Interface.Get("vlan-raw-device") is { } raw ? $"on {raw}" : null, Interface.Get("gateway") is { } g ? $"gateway {g}" : null,
        Interface.Get("active") == "1" ? "active" : "inactive", Interface.Get("autostart") == "1" ? null : "no autostart", Interface.Get("comments")?.Trim(),
    }.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed record PveUpdateRow(PveUpdate Update)
{
    public string Name => Update.Package;
    public string Versions => $"{Update.OldVersion ?? "new"} → {Update.Version}";
    public string? Title => Update.Title;
    public string Origin => Update.Origin ?? "";
}

public sealed record PveRepositoryRow(PveRepository Repository)
{
    public string Line => Repository.Line;
    public string Where => $"{Repository.Path} #{Repository.Index + 1}{(Repository.Comment is { } c ? $" · {c}" : "")}";
    public bool IsDisabled => !Repository.Enabled;
}

public sealed record PveServiceRow(PveService Service)
{
    public string Name => Service.Service;
    public string? Description => Service.Description;
    public string State => Service.ActiveState ?? Service.State ?? "";
    public bool IsRunning => Service.State == "running" || Service.ActiveState == "active";
    public string Detail => Service.UnitState ?? "";
}

public sealed record PveCertificateRow(PveCertificate Certificate)
{
    public string Name => Certificate.FileName;
    public string Subject => Certificate.Subject ?? "";
    public string Detail => string.Join(" · ", new[] { Certificate.Issuer is { } i ? $"issued by {i}" : null, Certificate.Names.Count > 0 ? string.Join(", ", Certificate.Names) : null }.Where(x => x is not null));
    public string Expires => Certificate.NotAfter is { } t ? $"until {t.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)}" : "";
    public bool IsExpiring => Certificate.NotAfter is { } t && t < DateTimeOffset.UtcNow.AddDays(30);
}

/// <summary>
/// A node's administration: Updates (pending packages, refresh, upgrade in a terminal, APT repositories), Services (start, stop,
/// restart, reload), System log (the journal's last lines, filtered as you type), Certificates (custom upload, ACME domains and
/// order), the editable Network (bridges, bonds, VLANs; apply or revert), and DNS, time zone, reboot and shutdown from the Summary.
/// </summary>
public sealed partial class PveNodeTabViewModel
{
    public const int UpdatesTab = 4, ServicesTab = 5, LogTab = 6, CertificatesTab = 7;
    readonly HashSet<int> _loaded = [];

    [ObservableProperty] public partial PveNetworkRow? SelectedNetwork { get; set; }
    [ObservableProperty] public partial string? NetworkChanges { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<PveUpdateRow> Updates { get; private set; } = [];
    [ObservableProperty] public partial string UpdatesSummary { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PveRepositoryRow> Repositories { get; private set; } = [];
    [ObservableProperty] public partial PveRepositoryRow? SelectedRepository { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveServiceRow> Services { get; private set; } = [];
    [ObservableProperty] public partial PveServiceRow? SelectedService { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveCertificateRow> Certificates { get; private set; } = [];
    [ObservableProperty] public partial string LogText { get; private set; } = "";
    [ObservableProperty] public partial string LogFilter { get; set; } = "";
    [ObservableProperty] public partial int LogLines { get; set; } = 500;

    public IReadOnlyList<int> LogSizes { get; } = [200, 500, 2000, 5000];
    public bool HasNetworkChanges => NetworkChanges is not null;

    PveDns? _dns;
    string? _timeZone;
    IReadOnlyList<string> _log = [];
    PveRepositories? _repos;

    partial void OnNetworkChangesChanged(string? value) => OnPropertyChanged(nameof(HasNetworkChanges));
    partial void OnLogFilterChanged(string value) => ShowLog();

    partial void OnLogLinesChanged(int value)
    {
        _loaded.Remove(LogTab);
        Soon();
    }

    /// <summary>The section on screen, once per showing (again after F5 or an action).</summary>
    async Task RefreshAdminAsync(PveClient client, bool all)
    {
        if (all) _loaded.Clear();
        if (!_loaded.Add(SubTab)) return;
        switch (SubTab)
        {
            case SummaryTab:
                var dns = client.DnsAsync(Node, CancellationToken.None);
                var time = client.TimeAsync(Node, CancellationToken.None);
                (_dns, _timeZone) = (await dns, (await time).TimeZone);
                Facts = BuildFacts();
                break;
            case NetworkTab:
                var (ifaces, changes) = await client.InterfacesAsync(Node, CancellationToken.None);
                var keep = SelectedNetwork?.Name;
                Networks = [.. ifaces.Select(i => new PveNetworkRow(i))];
                SelectedNetwork = Networks.FirstOrDefault(n => n.Name == keep);
                NetworkChanges = changes;
                break;
            case UpdatesTab:
                var updates = client.UpdatesAsync(Node, CancellationToken.None);
                var repos = client.RepositoriesAsync(Node, CancellationToken.None);
                Updates = [.. (await updates).Select(u => new PveUpdateRow(u))];
                UpdatesSummary = Updates.Count == 0 ? "Up to date (as of the last package index refresh)." : $"{Updates.Count} update{(Updates.Count == 1 ? "" : "s")} waiting.";
                _repos = await repos;
                Repositories = [.. _repos.Lines.Select(r => new PveRepositoryRow(r))];
                break;
            case ServicesTab:
                var service = SelectedService?.Name;
                Services = [.. (await client.ServicesAsync(Node, CancellationToken.None)).Select(x => new PveServiceRow(x))];
                SelectedService = Services.FirstOrDefault(x => x.Name == service);
                break;
            case LogTab:
                _log = await client.JournalAsync(Node, LogLines, CancellationToken.None);
                ShowLog();
                break;
            case CertificatesTab:
                Certificates = [.. (await client.CertificatesAsync(Node, CancellationToken.None)).Select(c => new PveCertificateRow(c))];
                break;
        }
    }

    void ShowLog()
    {
        var filter = LogFilter.Trim();
        LogText = string.Join('\n', filter.Length == 0 ? _log : _log.Where(l => l.Contains(filter, StringComparison.OrdinalIgnoreCase)));
    }

    IEnumerable<NetworkField> AdminFacts()
    {
        if (_dns is { } d) yield return new("DNS", $"{string.Join(", ", new[] { d.Dns1, d.Dns2, d.Dns3 }.Where(x => !string.IsNullOrEmpty(x)))}{(d.Search is { Length: > 0 } s ? $" · search {s}" : "")}");
        if (_timeZone is { Length: > 0 } tz) yield return new("Time zone", tz);
    }

    Task<bool> NodeCallAsync(string what, Func<PveClient, CancellationToken, Task> call) => RunAsync(null, "", what, async (client, ct) =>
    {
        await call(client, ct);
        return null;
    });

    // ---- Summary: DNS, time zone, power ----

    [RelayCommand]
    async Task EditDns()
    {
        var d = _dns ?? new(null, null, null, null);
        var form = new BrokerFormViewModel($"DNS of {Node}", "Save", "The node's /etc/resolv.conf: guests with DHCP or cloud-init's defaults use their own.")
        {
            BrokerField.Text("Search domain", d.Search ?? "", "lan"),
            BrokerField.Text("DNS server 1", d.Dns1 ?? "", "1.1.1.1"),
            BrokerField.Text("DNS server 2", d.Dns2 ?? ""),
            BrokerField.Text("DNS server 3", d.Dns3 ?? ""),
        };
        form.Validate = f => f.Value("Search domain").Trim().Length == 0 ? "A search domain is needed (Proxmox asks for one)."
            : new[] { "DNS server 1", "DNS server 2", "DNS server 3" }.FirstOrDefault(l => f.Value(l).Trim() is { Length: > 0 } v && !System.Net.IPAddress.TryParse(v, out _)) is { } bad ? $"{bad}: an IP address." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var dns = new PveDns(form.Value("Search domain").Trim(), Blank(form.Value("DNS server 1")), Blank(form.Value("DNS server 2")), Blank(form.Value("DNS server 3")));
        await NodeCallAsync($"DNS of {Node}", (client, ct) => client.SetDnsAsync(Node, dns, ct));
    }

    static string? Blank(string v) => v.Trim() is { Length: > 0 } t ? t : null;

    [RelayCommand]
    async Task EditTimeZone()
    {
        if (await Ui.InputAsync($"Time zone of {Node}", "An Area/City name, such as Europe/Berlin or UTC.", "Europe/Berlin", _timeZone ?? "", "Save") is not { Length: > 0 } tz || tz.Trim() == _timeZone) return;
        await NodeCallAsync($"Time zone of {Node}", (client, ct) => client.SetTimeZoneAsync(Node, tz.Trim(), ct));
    }

    [RelayCommand]
    async Task NodePower(string? command)
    {
        if (command is not ("reboot" or "shutdown")) return;
        var running = Session?.Guests.Count(g => g.Node == Node && g.Status == "running") ?? 0;
        var verb = command == "reboot" ? "Reboot" : "Shut down";
        if (!await Ui.ConfirmAsync($"{verb} {Node}", $"{verb} node {Node}?{(running > 0 ? $" Its {running} running guest(s) are shut down first (or moved, when HA does that)." : "")}{(command == "shutdown" ? " It stays off until someone powers it on." : "")}", verb, danger: true)) return;
        await NodeCallAsync($"{verb} {Node}", (client, ct) => client.NodePowerAsync(Node, command, ct));
    }

    // ---- Network ----

    static readonly string[] BondModes = ["balance-rr", "active-backup", "balance-xor", "broadcast", "802.3ad", "balance-tlb", "balance-alb"], HashPolicies = ["layer2", "layer2+3", "layer3+4"];
    static readonly string[] InterfaceKeys = ["cidr", "gateway", "cidr6", "gateway6", "autostart", "bridge_ports", "bridge_vlan_aware", "slaves", "bond_mode", "bond_xmit_hash_policy", "vlan-raw-device", "vlan-id", "mtu", "comments"];

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.-]{1,20}$")]
    private static partial Regex InterfaceName();

    [RelayCommand]
    Task AddInterface(string? type) => type is "bridge" or "bond" or "vlan" ? InterfaceFormAsync(type, null) : Task.CompletedTask;

    [RelayCommand]
    Task EditInterface(PveNetworkRow? row) => (row ?? SelectedNetwork) is { } r ? InterfaceFormAsync(r.Interface.Type, r.Interface) : Task.CompletedTask;

    async Task InterfaceFormAsync(string type, PveInterface? was)
    {
        string? G(string key) => was?.Get(key);
        var bridge = type is "bridge" or "OVSBridge";
        var form = new BrokerFormViewModel(was is null ? $"Add a {(type == "vlan" ? "VLAN" : type)} to {Node}" : $"{was.Iface} on {Node}", was is null ? "Add" : "Save",
            "Changes wait until you apply them (Apply changes), so a mistake can be reverted first. Leave the address blank for an interface without one.");
        if (was is null)
            form.Add(BrokerField.Text("Name", "", type switch { "bridge" => "vmbr1", "bond" => "bond0", _ => "vmbr0.20" }, type == "vlan" ? "The device and tag (vmbr0.20), or vlanN with the device below" : null, mono: true));
        form.Add(BrokerField.Text("IPv4/CIDR", G("cidr") ?? "", "192.168.1.2/24"));
        form.Add(BrokerField.Text("Gateway", G("gateway") ?? "", help: "One interface of the node has the default gateway"));
        form.Add(BrokerField.Text("IPv6/CIDR", G("cidr6") ?? "", "fd00::2/64"));
        form.Add(BrokerField.Text("IPv6 gateway", G("gateway6") ?? ""));
        if (bridge)
        {
            form.Add(BrokerField.Text("Bridge ports", G("bridge_ports") ?? "", "enp1s0", "The NICs or bonds it bridges, separated by spaces (blank: none)"));
            form.Add(BrokerField.Check("VLAN aware", G("bridge_vlan_aware") == "1", "Guests set their own VLAN tag on it"));
        }
        if (type == "bond")
        {
            form.Add(BrokerField.Text("Slaves", G("slaves") ?? "", "enp1s0 enp2s0"));
            form.Add(BrokerField.Choice("Mode", BondModes, G("bond_mode") ?? "active-backup", "802.3ad needs LACP on the switch"));
            form.Add(BrokerField.Choice("Hash policy", HashPolicies, G("bond_xmit_hash_policy") ?? "layer2", "For balance-xor and 802.3ad"));
        }
        if (type == "vlan")
        {
            form.Add(BrokerField.Text("VLAN device", G("vlan-raw-device") ?? "", "vmbr0", "For a name such as vlan20"));
            form.Add(BrokerField.Text("VLAN tag", G("vlan-id") ?? "", "20", "For a name such as vlan20"));
        }
        form.Add(BrokerField.Text("MTU", G("mtu") ?? "", "1500"));
        form.Add(BrokerField.Check("Autostart", was is null || G("autostart") == "1"));
        form.Add(BrokerField.Text("Comment", G("comments")?.Trim() ?? ""));
        form.Validate = f => was is null && !InterfaceName().IsMatch(f.Value("Name").Trim()) ? "Name: letters, digits, . - and _ (vmbr1, bond0, vmbr0.20)."
            : Cidr(f.Value("IPv4/CIDR"), false) ?? Cidr(f.Value("IPv6/CIDR"), true)
            ?? (!PveIpConfig.IsValidGateway(f.Value("Gateway"), false) || !PveIpConfig.IsValidGateway(f.Value("IPv6 gateway"), true) ? "A gateway is a plain address." : null)
            ?? (f.Value("MTU").Trim() is { Length: > 0 } mtu && !(int.TryParse(mtu, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m is >= 576 and <= 65520) ? "MTU: 576 to 65520." : null);
        if (await Ui.ShowDialogAsync(form) != true) return;
        string V(string label) => form.Fields.Any(x => x.Label == label) ? string.Join(' ', form.Value(label).Split(' ', StringSplitOptions.RemoveEmptyEntries)) : "";
        Dictionary<string, string> want = new()
        {
            ["cidr"] = V("IPv4/CIDR"), ["gateway"] = V("Gateway"), ["cidr6"] = V("IPv6/CIDR"), ["gateway6"] = V("IPv6 gateway"),
            ["autostart"] = form.Checked("Autostart") ? "1" : "", ["bridge_ports"] = V("Bridge ports"),
            ["bridge_vlan_aware"] = bridge && form.Checked("VLAN aware") ? "1" : "", ["slaves"] = V("Slaves"), ["bond_mode"] = V("Mode"),
            ["bond_xmit_hash_policy"] = V("Mode") is "balance-xor" or "802.3ad" ? V("Hash policy") : "", ["vlan-raw-device"] = V("VLAN device"), ["vlan-id"] = V("VLAN tag"),
            ["mtu"] = V("MTU"), ["comments"] = form.Value("Comment").Trim(),
        };
        var (set, delete) = PveOptions.Changes(was?.All, want, InterfaceKeys);
        set["type"] = type;
        if (was is null)
        {
            set["iface"] = form.Value("Name").Trim();
            await NodeCallAsync($"Add {set["iface"]} on {Node}", (client, ct) => client.CreateInterfaceAsync(Node, set, ct));
        }
        else if (set.Count > 1 || delete.Count > 0) await NodeCallAsync($"{was.Iface} on {Node}", (client, ct) => client.UpdateInterfaceAsync(Node, was.Iface, set, delete, ct));
    }

    static string? Cidr(string text, bool v6) => text.Trim() is { Length: > 0 } t && (t is "dhcp" or "auto" || !PveIpConfig.IsValid(t, v6))
        ? $"{(v6 ? "IPv6" : "IPv4")}: an address with its prefix ({(v6 ? "fd00::2/64" : "192.168.1.2/24")})." : null;

    [RelayCommand]
    async Task RemoveInterface(PveNetworkRow? row)
    {
        if ((row ?? SelectedNetwork) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove interface", $"Remove {r.Name} from {Node}'s network? It takes effect when you apply the changes.", "Remove", danger: true)) return;
        await NodeCallAsync($"Remove {r.Name} on {Node}", (client, ct) => client.DeleteInterfaceAsync(Node, r.Name, ct));
    }

    [RelayCommand]
    async Task ApplyNetwork()
    {
        if (!await Ui.ConfirmAsync("Apply network changes", $"Apply the pending network changes on {Node} now (ifreload)? A wrong address or gateway on the interface this app reaches {Node} through cuts the connection: then fix it on the node's console.", "Apply", danger: true)) return;
        await RunAsync(null, "", $"Apply network changes on {Node}", (client, ct) => client.ApplyNetworkAsync(Node, ct)!);
    }

    [RelayCommand]
    async Task RevertNetwork()
    {
        if (!await Ui.ConfirmAsync("Revert network changes", $"Drop the pending network changes on {Node}?", "Revert")) return;
        await NodeCallAsync($"Revert network changes on {Node}", (client, ct) => client.RevertNetworkAsync(Node, ct));
    }

    // ---- Updates and repositories ----

    [RelayCommand]
    Task RefreshIndex() => RunAsync(null, "", $"Refresh the package index of {Node}", (client, ct) => client.RefreshUpdatesAsync(Node, ct)!);

    /// <summary>The upgrade (apt dist-upgrade) in the built-in terminal, as Proxmox's own Upgrade button runs it.</summary>
    [RelayCommand]
    void Upgrade()
    {
        if (Session is not { } s) return;
        PveClient client;
        try { client = Proxmox.Client(s); }
        catch (ArgumentException ex)
        {
            _ = Ui.AlertAsync("Upgrade", ex.Message);
            return;
        }
        var target = PveTermTarget.NodeUpgrade(Node);
        Owner.OpenTerminal($"{Node} · upgrade", size => client.OpenTerminalAsync(target, size, CancellationToken.None).GetAwaiter().GetResult());
    }

    [RelayCommand]
    Task ToggleRepository(PveRepositoryRow? row) => (row ?? SelectedRepository) is { } r
        ? NodeCallAsync($"{(r.IsDisabled ? "Enable" : "Disable")} a repository of {Node}", (client, ct) => client.SetRepositoryAsync(Node, r.Repository, r.IsDisabled, _repos?.Digest, ct))
        : Task.CompletedTask;

    [RelayCommand]
    async Task AddRepository()
    {
        var choices = _repos?.Standard.Where(r => r.Configured is null).ToList() ?? [];
        if (choices.Count == 0)
        {
            _ = Ui.AlertAsync("Add repository", "Every Proxmox repository is in the sources already: enable or disable it in the list.");
            return;
        }
        var form = new BrokerFormViewModel($"Add a repository to {Node}", "Add", "No-Subscription is the free one for a home lab; Enterprise needs a subscription key.")
        {
            BrokerField.Choice("Repository", [.. choices.Select(c => c.Name)], help: string.Join("\n", choices.Where(c => c.Info is not null).Select(c => $"{c.Name}: {c.Info}"))),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var handle = choices.First(c => c.Name == form.Value("Repository")).Handle;
        await NodeCallAsync($"Add the {form.Value("Repository")} repository to {Node}", (client, ct) => client.AddStandardRepositoryAsync(Node, handle, _repos?.Digest, ct));
    }

    // ---- Services ----

    [RelayCommand]
    async Task ServiceAction(string? action)
    {
        if (SelectedService is not { } svc || action is not ("start" or "stop" or "restart" or "reload")) return;
        if (action is "stop" or "restart" && !await Ui.ConfirmAsync($"{char.ToUpperInvariant(action[0])}{action[1..]} {svc.Name}",
                $"{char.ToUpperInvariant(action[0])}{action[1..]} {svc.Name} on {Node}?{(svc.Name is "pveproxy" or "pvedaemon" ? " The API is away meanwhile: this app reconnects." : "")}", action == "stop" ? "Stop" : "Restart", danger: action == "stop"))
            return;
        await RunAsync(null, "", $"{action} {svc.Name} on {Node}", (client, ct) => client.ServiceAsync(Node, svc.Name, action, ct)!);
    }

    // ---- Certificates ----

    [RelayCommand]
    async Task UploadCertificate()
    {
        var form = new BrokerFormViewModel($"Custom certificate for {Node}", "Upload",
            "For the web interface and API (port 8006); the proxy restarts with it. If this connection pins the old certificate's fingerprint, trust the new one when asked.")
        {
            BrokerField.Multiline("Certificate chain (PEM)", "", "-----BEGIN CERTIFICATE-----"),
            BrokerField.Multiline("Private key (PEM)", "", "-----BEGIN PRIVATE KEY-----", "Blank keeps the current key"),
        };
        form.Validate = f => !f.Value("Certificate chain (PEM)").Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal) ? "Paste the certificate (and its chain) in PEM."
            : f.Value("Private key (PEM)").Trim() is { Length: > 0 } k && !k.Contains("PRIVATE KEY-----", StringComparison.Ordinal) ? "The key is a PEM private key." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (cert, key) = (form.Value("Certificate chain (PEM)").Trim() + "\n", Blank(form.Value("Private key (PEM)")) is { } k ? k + "\n" : null);
        form["Private key (PEM)"].Value = "";
        await NodeCallAsync($"Custom certificate for {Node}", (client, ct) => client.UploadCertificateAsync(Node, cert, key, ct));
    }

    [RelayCommand]
    async Task RemoveCustomCertificate()
    {
        if (!await Ui.ConfirmAsync("Remove custom certificate", $"Remove the custom certificate of {Node}? It serves its own self-signed one (or ACME's) again.", "Remove", danger: true)) return;
        await NodeCallAsync($"Remove the custom certificate of {Node}", (client, ct) => client.DeleteCustomCertificateAsync(Node, ct));
    }

    const string NoAccount = "(none yet: register one in the connection's Datacenter tab > ACME)";

    /// <summary>A node's ACME account and domains (each with an optional DNS plugin): accounts and plugins are set up in the Datacenter tab's ACME section.</summary>
    [RelayCommand]
    async Task EditAcmeDomains()
    {
        if (Session is not { } s) return;
        IReadOnlyDictionary<string, string> config;
        IReadOnlyList<string> accounts, plugins;
        try
        {
            var client = Proxmox.Client(s);
            config = await client.NodeConfigAsync(Node, CancellationToken.None);
            (accounts, plugins) = await client.AcmeSetupAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("ACME", ex.Message);
            return;
        }
        var account = PveOptions.Get(config.GetValueOrDefault("acme"), "account") ?? accounts.FirstOrDefault() ?? NoAccount;
        var domains = Enumerable.Range(0, 5).Select(i => config.GetValueOrDefault($"acmedomain{i}")).Where(v => v is not null)
            .Select(v => PveOptions.Get(v, "domain") is { } d ? PveOptions.Get(v, "plugin") is { } p ? $"{d} {p}" : d : v!);
        var form = new BrokerFormViewModel($"ACME domains of {Node}", "Save", "Let's Encrypt (or another ACME CA) certifies these names. Without a DNS plugin the CA checks over HTTP on port 80 of the node.")
        {
            BrokerField.Choice("Account", accounts.Count == 0 ? [NoAccount] : accounts, accounts.Contains(account) ? account : accounts.FirstOrDefault() ?? NoAccount),
            BrokerField.Multiline("Domains", string.Join("\n", domains), "pve.example.com", plugins.Count == 0 ? "One per line, at most 5" : $"One per line, at most 5; add a DNS plugin after a space ({string.Join(", ", plugins)})"),
        };
        form.Validate = f => f.Value("Account") == NoAccount ? "Register an ACME account first (Datacenter tab > ACME)." : Lines(f.Value("Domains")) is var lines && lines.Length > 5 ? "At most 5 domains."
            : lines.FirstOrDefault(l => l.Split(' ') is [_, var p] && !plugins.Contains(p)) is { } bad ? $"No DNS plugin named in \"{bad}\"." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var lines = Lines(form.Value("Domains"));
        Dictionary<string, string> want = new() { ["acme"] = $"account={form.Value("Account")}" };
        for (var i = 0; i < 5; i++)
            want[$"acmedomain{i}"] = i < lines.Length ? lines[i].Split(' ') is [var d, var p] ? $"domain={d},plugin={p}" : $"domain={lines[i]}" : "";
        var (set, delete) = PveOptions.Changes(config, want, want.Keys);
        if (set.Count + delete.Count > 0) await NodeCallAsync($"ACME domains of {Node}", (client, ct) => client.UpdateNodeConfigAsync(Node, set, delete, ct));
    }

    static string[] Lines(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries)))];

    [RelayCommand]
    Task OrderCertificate(string? renew) => RunAsync(null, "", $"{(renew == "renew" ? "Renew" : "Order")} the ACME certificate of {Node}", (client, ct) => client.OrderAcmeCertificateAsync(Node, renew == "renew", ct)!);
}
