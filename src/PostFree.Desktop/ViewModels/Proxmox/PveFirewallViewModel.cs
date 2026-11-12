using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A firewall rule in its list: position, direction, action, what it matches.</summary>
public sealed record PveRuleRow(PveFirewallRule Rule)
{
    public string Position => Rule.Pos.ToString(CultureInfo.InvariantCulture);
    public string Direction => Rule.Type.ToUpperInvariant();
    public string Action => Rule.Action;
    public bool IsDisabled => !Rule.Enabled;
    public string Match => string.Join("  ", new[]
    {
        Rule.Get("macro") ?? Rule.Get("proto"), Rule.Get("macro") is not null ? Rule.Get("proto") : null,
        $"{Rule.Get("source") ?? "any"} → {Rule.Get("dest") ?? "any"}", Rule.Get("dport") is { } d ? $"port {d}" : null, Rule.Get("sport") is { } s ? $"from port {s}" : null,
        Rule.Get("iface") is { } i ? $"on {i}" : null, Rule.Get("log") is { } l && l != "nolog" ? $"log {l}" : null,
    }.Where(x => !string.IsNullOrEmpty(x)));
    public string Comment => Rule.Get("comment") ?? "";
}

/// <summary>
/// The rules of one firewall (a level's, or a security group's): add, edit, enable or disable, move up or down, remove. The panel
/// (<see cref="PveFirewallViewModel"/>) reads and runs the calls.
/// </summary>
public sealed partial class PveFirewallRulesViewModel(PveFirewallViewModel panel, PveFirewallScope scope) : ObservableObject
{
    public PveFirewallScope Scope { get; } = scope;

    [ObservableProperty] public partial IReadOnlyList<PveRuleRow> Rules { get; private set; } = [];
    [ObservableProperty] public partial PveRuleRow? SelectedRule { get; set; }

    internal async Task LoadAsync(PveClient client)
    {
        var keep = SelectedRule?.Rule.Pos;
        Rules = [.. (await client.FirewallRulesAsync(Scope, CancellationToken.None)).Select(r => new PveRuleRow(r))];
        SelectedRule = Rules.FirstOrDefault(r => r.Rule.Pos == keep);
    }

    Task Call(string what, Func<PveClient, CancellationToken, Task> call) => panel.CallAsync(what, call, LoadAsync);

    static readonly string[] Protocols = ["(any)", "tcp", "udp", "icmp", "icmpv6", "sctp", "gre", "esp", "ah"];
    static readonly string[] RuleKeys = ["type", "action", "enable", "macro", "proto", "source", "dest", "sport", "dport", "iface", "log", "comment"];
    const string NoMacro = "(none)", NoGroup = "(no security group yet)";

    [RelayCommand]
    Task AddRule() => RuleFormAsync(null);

    [RelayCommand]
    Task EditRule(PveRuleRow? row) => (row ?? SelectedRule) is { } r ? RuleFormAsync(r.Rule) : Task.CompletedTask;

    async Task RuleFormAsync(PveFirewallRule? was)
    {
        if (await panel.ChoicesAsync(Scope) is not { } choices) return;
        var (macros, refs, groups) = choices;
        string? G(string key) => was?.Get(key);
        // forward (routed traffic) from 8.3, with the nftables firewall; a rule already forward stays a choice.
        var directions = PveFirewallOptions.Directions(Scope.Level, await panel.VersionAsync());
        if (was is { Type: var type } && !directions.Contains(type)) directions = [.. directions, type];
        var proto = G("proto") ?? Protocols[0];
        var macro = G("macro") ?? NoMacro;
        var isGroup = was?.Type == "group";
        var where = Scope.Level switch
        {
            PveFirewallLevel.Cluster => "Datacenter rules apply to every node (the hosts, not the guests).",
            PveFirewallLevel.Node => "Node rules apply to this node's own traffic.",
            PveFirewallLevel.Guest => "Guest rules apply to its network devices that have Firewall ticked.",
            _ => "A security group's rules apply where a rule of type group names it.",
        };
        var form = new BrokerFormViewModel(was is null ? "Add firewall rule" : $"Firewall rule {was.Pos}", was is null ? "Add" : "Save", $"{where} Rules are tried from the top; a new one goes first.")
        {
            BrokerField.Choice("Direction", directions, was?.Type ?? "in",
                directions.Contains("forward") ? "forward: traffic routed through the node (nftables firewall); group: apply a security group's rules here" : "group: apply a security group's rules here"),
            BrokerField.Choice("Action", PveFirewallOptions.Policies, isGroup ? "ACCEPT" : G("action") ?? "ACCEPT"),
            BrokerField.Choice("Security group", groups.Count == 0 ? [NoGroup] : groups, isGroup ? G("action") : null, "For direction group"),
            BrokerField.Choice("Macro", [NoMacro, .. macros.Select(m => m.Name)], macros.Any(m => m.Name == macro) ? macro : NoMacro, "A service's ports at once (SSH, HTTPS…), instead of a protocol and port"),
            BrokerField.Choice("Protocol", Protocols.Contains(proto) ? Protocols : [.. Protocols, proto], proto),
            BrokerField.Text("Source", G("source") ?? "", "any", Refs(refs)),
            BrokerField.Text("Destination", G("dest") ?? "", "any", Refs(refs)),
            BrokerField.Text("Destination port", G("dport") ?? "", "22, 80:90"),
            BrokerField.Text("Source port", G("sport") ?? "", "any"),
            BrokerField.Text("Interface", G("iface") ?? "", Scope.Level == PveFirewallLevel.Guest ? "net0" : "vmbr0", "Blank: any"),
            BrokerField.Choice("Log", PveFirewallOptions.LogLevels, G("log") ?? "nolog"),
            BrokerField.Text("Comment", G("comment") ?? ""),
            BrokerField.Check("Enabled", was?.Enabled ?? true),
        };
        form.Validate = f => f.Value("Direction") == "group" && f.Value("Security group") == NoGroup ? "Add a security group first (Security groups)."
            : (f.Value("Destination port").Trim().Length > 0 || f.Value("Source port").Trim().Length > 0) && f.Value("Protocol") == Protocols[0] && f.Value("Macro") == NoMacro
                ? "Ports need a protocol (tcp or udp) or a macro." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var group = form.Value("Direction") == "group";
        Dictionary<string, string> want = new()
        {
            ["type"] = form.Value("Direction"), ["action"] = group ? form.Value("Security group") : form.Value("Action"), ["enable"] = form.Checked("Enabled") ? "1" : "0",
            ["macro"] = group || form.Value("Macro") == NoMacro ? "" : form.Value("Macro"), ["proto"] = group || form.Value("Protocol") == Protocols[0] ? "" : form.Value("Protocol"),
            ["source"] = group ? "" : form.Value("Source").Trim(), ["dest"] = group ? "" : form.Value("Destination").Trim(),
            ["sport"] = group ? "" : form.Value("Source port").Trim(), ["dport"] = group ? "" : form.Value("Destination port").Trim(), ["iface"] = form.Value("Interface").Trim(),
            ["log"] = form.Value("Log") == "nolog" ? "" : form.Value("Log"), ["comment"] = form.Value("Comment").Trim(),
        };
        var (set, delete) = PveOptions.Changes(was?.All, want, RuleKeys);
        set["type"] = want["type"];
        set["action"] = want["action"];
        if (was is null) await Call("Add firewall rule", (client, ct) => client.CreateFirewallRuleAsync(Scope, set, ct));
        else await Call($"Firewall rule {was.Pos}", (client, ct) => client.UpdateFirewallRuleAsync(Scope, was.Pos, set, delete, was.Get("digest"), ct));
    }

    static string Refs(IReadOnlyList<string> refs) =>
        refs.Count == 0 ? "An address, network (10.0.0.0/24), range or list; blank: any" : $"An address, network, range, or an alias or IP set: {string.Join(", ", refs)}";

    [RelayCommand]
    Task ToggleRule(PveRuleRow? row) => (row ?? SelectedRule) is { } r
        ? Call($"{(r.IsDisabled ? "Enable" : "Disable")} firewall rule {r.Rule.Pos}",
            (client, ct) => client.UpdateFirewallRuleAsync(Scope, r.Rule.Pos, new Dictionary<string, string> { ["enable"] = r.IsDisabled ? "1" : "0" }, [], r.Rule.Get("digest"), ct))
        : Task.CompletedTask;

    /// <summary>"up" or "down" by one.</summary>
    [RelayCommand]
    async Task MoveRule(string? direction)
    {
        if (SelectedRule is not { } r || PveFirewallOptions.MoveTo(r.Rule.Pos, Rules.Count, direction == "down") is not { } to) return;
        var pos = r.Rule.Pos;
        await Call($"Move firewall rule {pos}", (client, ct) => client.MoveFirewallRuleAsync(Scope, pos, to, r.Rule.Get("digest"), ct));
        SelectedRule = Rules.FirstOrDefault(x => x.Rule.Pos == (direction == "down" ? pos + 1 : pos - 1));
    }

    [RelayCommand]
    async Task RemoveRule(PveRuleRow? row)
    {
        if ((row ?? SelectedRule) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove firewall rule", $"Remove rule {r.Rule.Pos} ({r.Direction} {r.Action} {r.Match})?", "Remove", danger: true)) return;
        await Call($"Remove firewall rule {r.Rule.Pos}", (client, ct) => client.DeleteFirewallRuleAsync(Scope, r.Rule.Pos, r.Rule.Get("digest"), ct));
    }
}

/// <summary>
/// A firewall panel, for the datacenter, a node or a guest: Rules, Options (on or off, policies, filters, logging), Aliases and IP
/// sets (datacenter and guests), Security groups with their rules (datacenter) and the Log (nodes and guests). Each section is read
/// when shown; a change reads it again.
/// </summary>
public sealed partial class PveFirewallViewModel : ObservableObject
{
    public const int RulesSection = 0, OptionsSection = 1, AliasesSection = 2, IpSetsSection = 3, GroupsSection = 4, LogSection = 5;
    readonly ProxmoxViewModel _proxmox;
    readonly Func<PveSession?> _session;
    readonly HashSet<int> _loaded = [];
    IReadOnlyDictionary<string, string> _options = new Dictionary<string, string>();
    PveNamed[]? _macros;

    public PveFirewallViewModel(ProxmoxViewModel proxmox, Func<PveSession?> session, PveFirewallScope scope)
    {
        (_proxmox, _session, Scope) = (proxmox, session, scope);
        Rules = new(this, scope);
    }

    public PveFirewallScope Scope { get; }
    public PveFirewallRulesViewModel Rules { get; }
    public bool HasSets => Scope.HasSets;
    public bool HasLog => Scope.HasLog;
    public bool IsCluster => Scope.Level == PveFirewallLevel.Cluster;

    [ObservableProperty] public partial int Section { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool IsOn { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> OptionFacts { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveFirewallAlias> Aliases { get; private set; } = [];
    [ObservableProperty] public partial PveFirewallAlias? SelectedAlias { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveNamed> IpSets { get; private set; } = [];
    [ObservableProperty] public partial PveNamed? SelectedIpSet { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveIpSetEntry> IpSetEntries { get; private set; } = [];
    [ObservableProperty] public partial PveIpSetEntry? SelectedEntry { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveNamed> Groups { get; private set; } = [];
    [ObservableProperty] public partial PveNamed? SelectedGroup { get; set; }
    [ObservableProperty] public partial PveFirewallRulesViewModel? GroupRules { get; private set; }
    [ObservableProperty] public partial string LogText { get; private set; } = "";

    partial void OnSectionChanged(int value) => _ = RefreshAsync(false);

    partial void OnSelectedIpSetChanged(PveNamed? value)
    {
        IpSetEntries = [];
        if (value is not null) _ = Read(async c => IpSetEntries = await c.IpSetEntriesAsync(Scope, value.Name, CancellationToken.None));
    }

    partial void OnSelectedGroupChanged(PveNamed? value)
    {
        GroupRules = value is null ? null : new(this, PveFirewallScope.Group(value.Name));
        if (GroupRules is { } rules) _ = Read(rules.LoadAsync);
    }

    PveClient? Client() => _session() is { } s ? _proxmox.Client(s) : null;

    /// <summary>The server's version: what the options and rule directions offer depends on it.</summary>
    internal async Task<Version?> VersionAsync() => _session() is { } s ? await _proxmox.VersionAsync(s) : null;

    /// <summary>Reads the section on screen (with <paramref name="all"/>, again even if it was read).</summary>
    public async Task RefreshAsync(bool all)
    {
        if (all) _loaded.Clear();
        if (!_loaded.Add(Section)) return;
        await Read(async c =>
        {
            switch (Section)
            {
                case RulesSection or OptionsSection:
                    await Rules.LoadAsync(c);
                    await LoadOptionsAsync(c);
                    break;
                case AliasesSection when HasSets: Aliases = await c.FirewallAliasesAsync(Scope, CancellationToken.None); break;
                case IpSetsSection when HasSets:
                    var keep = SelectedIpSet?.Name;
                    IpSets = await c.IpSetsAsync(Scope, CancellationToken.None);
                    SelectedIpSet = IpSets.FirstOrDefault(s => s.Name == keep);
                    break;
                case GroupsSection when IsCluster:
                    var group = SelectedGroup?.Name;
                    Groups = await c.SecurityGroupsAsync(CancellationToken.None);
                    SelectedGroup = Groups.FirstOrDefault(g => g.Name == group);
                    break;
                case LogSection when HasLog: LogText = string.Join('\n', await c.FirewallLogAsync(Scope, 500, CancellationToken.None)); break;
            }
        });
    }

    async Task LoadOptionsAsync(PveClient c)
    {
        _options = await c.FirewallOptionsAsync(Scope, CancellationToken.None);
        var defs = PveFirewallOptions.For(Scope.Level, await VersionAsync());
        string V(PveFirewallOption o) => _options.GetValueOrDefault(o.Key) is { Length: > 0 } v ? v : o.Default;
        OptionFacts = [.. defs.Select(o => new NetworkField(o.Label, o.Kind == PveFirewallOptionKind.Check ? V(o) == "1" ? "yes" : "no" : V(o)))];
        IsOn = V(defs[0]) == "1";
        Status = IsOn ? "on" : "off";
    }

    /// <summary>A read; its failure shows in <see cref="Error"/>.</summary>
    async Task Read(Func<PveClient, Task> read)
    {
        try
        {
            if (Client() is not { } c) return;
            IsBusy = true;
            await read(c);
            Error = null;
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { Error = ex.Message; }
        finally { IsBusy = false; }
    }

    /// <summary>A change: an alert when it fails; then <paramref name="reload"/> (the section) reads again.</summary>
    internal async Task CallAsync(string what, Func<PveClient, CancellationToken, Task> call, Func<PveClient, Task>? reload = null)
    {
        PveClient? client;
        try
        {
            client = Client();
            if (client is null) return;
            IsBusy = true;
            await call(client, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            IsBusy = false;
            _ = Ui.AlertAsync(what, ex.Message);
            return;
        }
        IsBusy = false;
        if (reload is not null) await Read(reload);
        else
        {
            _loaded.Remove(Section);
            await RefreshAsync(false);
        }
    }

    /// <summary>What a rule form offers: the macros (read once), the aliases and IP sets a rule can name, the security groups.</summary>
    internal async Task<(IReadOnlyList<PveNamed> Macros, IReadOnlyList<string> Refs, IReadOnlyList<string> Groups)?> ChoicesAsync(PveFirewallScope scope)
    {
        if (Client() is not { } c) return null;
        try
        {
            _macros ??= await c.FirewallMacrosAsync(CancellationToken.None);
            var refs = await c.FirewallRefsAsync(scope, CancellationToken.None);
            var groups = await c.SecurityGroupsAsync(CancellationToken.None);
            return (_macros, refs, [.. groups.Select(g => g.Name)]);
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Firewall", ex.Message);
            return null;
        }
    }

    // ---- Options ----

    [RelayCommand]
    async Task EditOptions()
    {
        var defs = PveFirewallOptions.For(Scope.Level, await VersionAsync());
        string V(PveFirewallOption o) => _options.GetValueOrDefault(o.Key) is { Length: > 0 } v ? v : o.Default;
        var form = new BrokerFormViewModel("Firewall options", "Save");
        foreach (var o in defs)
            form.Add(o.Kind switch
            {
                PveFirewallOptionKind.Check => BrokerField.Check(o.Label, V(o) == "1", o.Help),
                PveFirewallOptionKind.Policy => BrokerField.Choice(o.Label, PveFirewallOptions.Policies, V(o), o.Help),
                _ => BrokerField.Choice(o.Label, PveFirewallOptions.LogLevels, V(o), o.Help),
            });
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> set = [];
        foreach (var o in defs)
        {
            var value = o.Kind == PveFirewallOptionKind.Check ? form.Checked(o.Label) ? "1" : "0" : form.Value(o.Label);
            if (value != V(o)) set[o.Key] = value;
        }
        if (set.Count == 0) return;
        if (IsCluster && set.GetValueOrDefault("enable") == "1"
            && !await Ui.ConfirmAsync("Turn the firewall on", "Turn the datacenter's firewall on? Every node then drops what no rule lets in: make sure a rule (or Proxmox's own management rules for its cluster network) lets you reach port 8006 and SSH.", "Turn on", danger: true))
            return;
        await CallAsync("Firewall options", (client, ct) => client.SetFirewallOptionsAsync(Scope, set, [], ct), async c =>
        {
            await LoadOptionsAsync(c);
            await Rules.LoadAsync(c);
        });
    }

    // ---- Aliases ----

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{1,63}$")]
    private static partial Regex FirewallName();

    [RelayCommand]
    Task AddAlias() => AliasFormAsync(null);

    [RelayCommand]
    Task EditAlias(PveFirewallAlias? alias) => (alias ?? SelectedAlias) is { } a ? AliasFormAsync(a) : Task.CompletedTask;

    async Task AliasFormAsync(PveFirewallAlias? was)
    {
        var form = new BrokerFormViewModel(was is null ? "Add alias" : $"Alias {was.Name}", was is null ? "Add" : "Save", "A name for an address or network that rules can use.")
        {
            BrokerField.Text("Name", was?.Name ?? "", "office"),
            BrokerField.Text("Address", was?.Cidr ?? "", "192.168.1.0/24"),
            BrokerField.Text("Comment", was?.Comment ?? ""),
        };
        form.Validate = f => !FirewallName().IsMatch(f.Value("Name").Trim()) ? "Name: a letter, then letters, digits, - and _."
            : f.Value("Address").Trim().Length == 0 ? "Give the address or network." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, cidr, comment) = (form.Value("Name").Trim(), form.Value("Address").Trim(), form.Value("Comment").Trim());
        await CallAsync($"Alias {name}", (client, ct) => client.SaveFirewallAliasAsync(Scope, was?.Name, name, cidr, comment, ct));
    }

    [RelayCommand]
    async Task RemoveAlias(PveFirewallAlias? alias)
    {
        if ((alias ?? SelectedAlias) is not { } a || !await Ui.ConfirmAsync("Remove alias", $"Remove the alias {a.Name}? Rules that use it stop working.", "Remove", danger: true)) return;
        await CallAsync($"Remove alias {a.Name}", (client, ct) => client.DeleteFirewallAliasAsync(Scope, a.Name, ct));
    }

    // ---- IP sets ----

    [RelayCommand]
    async Task AddIpSet()
    {
        var form = new BrokerFormViewModel("Add IP set", "Add", "A list of addresses and networks; rules name it as +name.")
        {
            BrokerField.Text("Name", "", "admins"),
            BrokerField.Text("Comment", ""),
        };
        form.Validate = f => FirewallName().IsMatch(f.Value("Name").Trim()) ? null : "Name: a letter, then letters, digits, - and _.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, comment) = (form.Value("Name").Trim(), form.Value("Comment").Trim());
        await CallAsync($"Add IP set {name}", (client, ct) => client.CreateIpSetAsync(Scope, name, comment, ct));
    }

    [RelayCommand]
    async Task RemoveIpSet()
    {
        if (SelectedIpSet is not { } s || !await Ui.ConfirmAsync("Remove IP set", $"Remove the IP set {s.Name} and its entries?", "Remove", danger: true)) return;
        await CallAsync($"Remove IP set {s.Name}", (client, ct) => client.DeleteIpSetAsync(Scope, s.Name, ct));
    }

    [RelayCommand]
    async Task AddIpSetEntry()
    {
        if (SelectedIpSet is not { } s) return;
        var form = new BrokerFormViewModel($"Add to {s.Name}", "Add")
        {
            BrokerField.Text("Address", "", "10.0.0.0/24", "An address, network or alias"),
            BrokerField.Check("Exclude", false, "Leave this one out (nomatch)"),
            BrokerField.Text("Comment", ""),
        };
        form.Validate = f => f.Value("Address").Trim().Length == 0 ? "Give the address." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (cidr, exclude, comment) = (form.Value("Address").Trim(), form.Checked("Exclude"), form.Value("Comment").Trim());
        await CallAsync($"Add {cidr} to {s.Name}", (client, ct) => client.AddIpSetEntryAsync(Scope, s.Name, cidr, exclude, comment, ct),
            async c => IpSetEntries = await c.IpSetEntriesAsync(Scope, s.Name, CancellationToken.None));
    }

    [RelayCommand]
    async Task RemoveIpSetEntry()
    {
        if (SelectedIpSet is not { } s || SelectedEntry is not { } e) return;
        await CallAsync($"Remove {e.Cidr} from {s.Name}", (client, ct) => client.RemoveIpSetEntryAsync(Scope, s.Name, e.Cidr, ct),
            async c => IpSetEntries = await c.IpSetEntriesAsync(Scope, s.Name, CancellationToken.None));
    }

    // ---- Security groups ----

    [RelayCommand]
    async Task AddGroup()
    {
        var form = new BrokerFormViewModel("Add security group", "Add", "A set of rules to apply in many places: a rule of direction group names it.")
        {
            BrokerField.Text("Name", "", "webserver"),
            BrokerField.Text("Comment", ""),
        };
        form.Validate = f => FirewallName().IsMatch(f.Value("Name").Trim()) ? null : "Name: a letter, then letters, digits, - and _.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, comment) = (form.Value("Name").Trim(), form.Value("Comment").Trim());
        await CallAsync($"Add security group {name}", (client, ct) => client.CreateSecurityGroupAsync(name, comment, ct));
    }

    [RelayCommand]
    async Task RemoveGroup()
    {
        if (SelectedGroup is not { } g || !await Ui.ConfirmAsync("Remove security group", $"Remove the security group {g.Name}? Proxmox refuses while a rule uses it; remove its rules first.", "Remove", danger: true)) return;
        await CallAsync($"Remove security group {g.Name}", (client, ct) => client.DeleteSecurityGroupAsync(g.Name, ct));
    }

    [RelayCommand]
    Task RefreshLog()
    {
        _loaded.Remove(LogSection);
        return RefreshAsync(false);
    }
}
