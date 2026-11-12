using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A zone, VNet, subnet or controller in its list, with what waits to be applied.</summary>
public sealed record PveSdnRow(PveSdnItem Item, string Kind, string Detail)
{
    public string Name => Item.Id;
    public bool IsPending => Item.State is not null;
    public string Pending => Item.State switch { "new" => "new", "deleted" => "removed", null => "", _ => "changed" };
}

/// <summary>
/// The Datacenter tab's SDN: Zones (simple, VLAN, QinQ, VXLAN, EVPN), VNets with their subnets (gateway, SNAT, DHCP range), and
/// controllers (EVPN, BGP, IS-IS). Changes are pending until Apply writes them on every node (Revert drops them).
/// </summary>
public sealed partial class PveSdnViewModel(ProxmoxViewModel proxmox, Func<PveSession?> session) : PvePanelViewModel(proxmox, session)
{
    public const int ZonesSection = 0, VnetsSection = 1, ControllersSection = 2;

    [ObservableProperty] public partial IReadOnlyList<PveSdnRow> Zones { get; private set; } = [];
    [ObservableProperty] public partial PveSdnRow? SelectedZone { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveSdnRow> Vnets { get; private set; } = [];
    [ObservableProperty] public partial PveSdnRow? SelectedVnet { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveSdnRow> Subnets { get; private set; } = [];
    [ObservableProperty] public partial PveSdnRow? SelectedSubnet { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveSdnRow> Controllers { get; private set; } = [];
    [ObservableProperty] public partial PveSdnRow? SelectedController { get; set; }
    [ObservableProperty] public partial bool HasPending { get; private set; }

    partial void OnSelectedVnetChanged(PveSdnRow? value)
    {
        Subnets = [];
        if (value is not null) _ = Read(c => LoadSubnetsAsync(c, value.Name));
    }

    static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    protected override async Task LoadAsync(PveClient c, int section)
    {
        // The pending flag covers the three lists: read them all (they are small).
        var zones = c.SdnZonesAsync(CancellationToken.None);
        var vnets = c.SdnVnetsAsync(CancellationToken.None);
        var controllers = c.SdnControllersAsync(CancellationToken.None);
        try { await Task.WhenAll(zones, vnets, controllers); }
        catch (PveApiException ex) when ((int)ex.Status is 404 or 501)
        {
            Error = "SDN comes with Proxmox VE 8.1 (before, install libpve-network-perl on every node).";
            return;
        }
        Zones = [.. (await zones).Select(z => new PveSdnRow(z, PveSdnTypes.Zone(z.Type).Name,
            Join(z.Get("bridge") is { } b ? $"on {b}" : null, z.Get("peers") is { } p ? $"peers {p}" : null, z.Get("controller") is { } ctl ? $"controller {ctl}" : null,
                z.Get("nodes") is { } n ? $"nodes {n}" : null, z.Get("ipam") is { } i ? $"IPAM {i}" : null, z.Get("dhcp") is { } d ? $"DHCP {d}" : null)))];
        var keep = SelectedVnet?.Name;
        Vnets = [.. (await vnets).Select(v => new PveSdnRow(v, $"in {v.Get("zone")}",
            Join(v.Get("tag") is { } t ? $"tag {t}" : null, v.Get("alias"), v.Get("vlanaware") == "1" ? "VLAN aware" : null, v.Get("isolate-ports") == "1" ? "isolated ports" : null)))];
        SelectedVnet = Vnets.FirstOrDefault(v => v.Name == keep);
        Controllers = [.. (await controllers).Select(x => new PveSdnRow(x, PveSdnTypes.Controller(x.Type).Name,
            Join(x.Get("asn") is { } a ? $"ASN {a}" : null, x.Get("peers") is { } p ? $"peers {p}" : null, x.Get("node") is { } n ? $"on {n}" : null)))];
        HasPending = Zones.Concat(Vnets).Concat(Controllers).Any(r => r.IsPending);
    }

    async Task LoadSubnetsAsync(PveClient c, string vnet)
    {
        Subnets = [.. (await c.SdnSubnetsAsync(vnet, CancellationToken.None)).Select(s => new PveSdnRow(s, s.Get("cidr") ?? s.Id,
            Join(s.Get("gateway") is { } g ? $"gateway {g}" : null, s.Get("snat") == "1" ? "SNAT" : null, s.Get("dhcp-range") is { } r ? $"DHCP {r}" : null)))];
        HasPending |= Subnets.Any(s => s.IsPending);
    }

    [RelayCommand]
    async Task Apply()
    {
        if (!await Ui.ConfirmAsync("Apply SDN", "Write the pending SDN configuration on every node and reload their networks? Guests on a changed VNet may lose their network briefly.", "Apply")) return;
        await RunTaskAsync("Apply SDN", (c, ct) => c.ApplySdnAsync(ct)!);
    }

    [RelayCommand]
    async Task Revert()
    {
        if (!await Ui.ConfirmAsync("Revert SDN", "Drop the SDN changes that wait to be applied?", "Revert", danger: true)) return;
        await CallAsync("Revert SDN", (c, ct) => c.RollbackSdnAsync(ct));
    }

    [GeneratedRegex("^[a-z][a-z0-9]{0,7}$")]
    private static partial Regex SdnId();

    const string IdRule = "a lowercase letter, then lowercase letters and digits, 8 at most";

    /// <summary>A typed object's form (zone, controller): its id when new, then its type's fields.</summary>
    async Task TypedFormAsync(string kind, string idKey, IReadOnlyList<PveSdnType> types, PveSdnItem? was)
    {
        var type = was is null ? null : types.FirstOrDefault(t => t.Type == was.Type) ?? new(was.Type, was.Type, []);
        if (type is null)
        {
            var pick = new BrokerFormViewModel($"Add {(kind == "zones" ? "zone" : "controller")}", "Next")
            {
                BrokerField.Choice("Type", [.. types.Select(t => t.Name)], help: string.Join("\n", types.Where(t => t.Help is not null).Select(t => $"{t.Name}: {t.Help}"))),
            };
            if (await Ui.ShowDialogAsync(pick) != true) return;
            type = types.First(t => t.Name == pick.Value("Type"));
        }
        var form = new BrokerFormViewModel(was is null ? $"Add {type.Name} {(kind == "zones" ? "zone" : "controller")}" : $"{type.Name} {was.Id}", was is null ? "Add" : "Save",
            "It waits as a pending change until Apply.");
        if (was is null) form.Add(BrokerField.Text("ID", "", kind == "zones" ? "zone1" : "evpn1", $"ID: {IdRule}"));
        foreach (var f in type.Fields) form.Add(BrokerField.Text(f.Label, was?.Get(f.Key) ?? "", f.Example, f.Help ?? (f.Required ? null : "Optional")));
        form.Validate = f => was is null && !SdnId().IsMatch(f.Value("ID").Trim()) ? $"ID: {IdRule}."
            : type.Fields.FirstOrDefault(x => x.Required && f.Value(x.Label).Trim().Length == 0) is { } missing ? $"{missing.Label} is needed." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> want = type.Fields.ToDictionary(x => x.Key, x => form.Value(x.Label).Trim());
        var (set, delete) = PveOptions.Changes(was?.All, want, want.Keys);
        if (was is null)
        {
            set[idKey] = form.Value("ID").Trim();
            set["type"] = type.Type;
            await CallAsync($"Add {set[idKey]}", (c, ct) => c.CreateSdnAsync(kind, set, ct));
        }
        else if (set.Count + delete.Count > 0) await CallAsync(was.Id, (c, ct) => c.UpdateSdnAsync(kind, was.Id, set, delete, ct));
    }

    async Task RemoveAsync(string kind, PveSdnRow? row, string what)
    {
        if (row is null || !await Ui.ConfirmAsync($"Remove {what}", $"Remove the {what} {row.Name}? It goes when you apply.", "Remove", danger: true)) return;
        await CallAsync($"Remove {what} {row.Name}", (c, ct) => c.DeleteSdnAsync(kind, row.Name, ct));
    }

    // ---- Zones ----

    [RelayCommand]
    Task AddZone() => TypedFormAsync("zones", "zone", PveSdnTypes.Zones, null);

    [RelayCommand]
    Task EditZone(PveSdnRow? row) => (row ?? SelectedZone) is { } z ? TypedFormAsync("zones", "zone", PveSdnTypes.Zones, z.Item) : Task.CompletedTask;

    [RelayCommand]
    Task RemoveZone(PveSdnRow? row) => RemoveAsync("zones", row ?? SelectedZone, "zone");

    // ---- Controllers ----

    [RelayCommand]
    Task AddController() => TypedFormAsync("controllers", "controller", PveSdnTypes.Controllers, null);

    [RelayCommand]
    Task EditController(PveSdnRow? row) => (row ?? SelectedController) is { } x ? TypedFormAsync("controllers", "controller", PveSdnTypes.Controllers, x.Item) : Task.CompletedTask;

    [RelayCommand]
    Task RemoveController(PveSdnRow? row) => RemoveAsync("controllers", row ?? SelectedController, "controller");

    // ---- VNets and subnets ----

    [RelayCommand]
    Task AddVnet() => VnetFormAsync(null);

    [RelayCommand]
    Task EditVnet(PveSdnRow? row) => (row ?? SelectedVnet) is { } v ? VnetFormAsync(v.Item) : Task.CompletedTask;

    async Task VnetFormAsync(PveSdnItem? was)
    {
        if (Zones.Count == 0)
        {
            _ = Ui.AlertAsync("Add VNet", "A VNet lives in a zone: add a zone first (Zones).");
            return;
        }
        var form = new BrokerFormViewModel(was is null ? "Add VNet" : $"VNet {was.Id}", was is null ? "Add" : "Save",
            "Guests attach to a VNet like to a bridge (its name is the bridge in their network device). It waits as a pending change until Apply.");
        if (was is null) form.Add(BrokerField.Text("Name", "", "vnet1", $"Name: {IdRule}"));
        form.Add(BrokerField.Choice("Zone", [.. Zones.Select(z => z.Name)], was?.Get("zone") ?? Zones[0].Name));
        form.Add(BrokerField.Text("Tag", was?.Get("tag") ?? "", "100", "The VLAN or VXLAN id (VLAN, QinQ, VXLAN and EVPN zones)"));
        form.Add(BrokerField.Text("Alias", was?.Get("alias") ?? "", "web network"));
        form.Add(BrokerField.Check("VLAN aware", was?.Get("vlanaware") == "1", "Guests tag their own VLANs on it"));
        form.Add(BrokerField.Check("Isolate ports", was?.Get("isolate-ports") == "1", "Guests on it reach the gateway only, not each other"));
        form.Validate = f => was is null && !SdnId().IsMatch(f.Value("Name").Trim()) ? $"Name: {IdRule}."
            : f.Value("Tag").Trim() is { Length: > 0 } tag && !int.TryParse(tag, out _) ? "Tag: a number." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> want = new()
        {
            ["zone"] = form.Value("Zone"), ["tag"] = form.Value("Tag").Trim(), ["alias"] = form.Value("Alias").Trim(),
            ["vlanaware"] = form.Checked("VLAN aware") ? "1" : "", ["isolate-ports"] = form.Checked("Isolate ports") ? "1" : "",
        };
        var (set, delete) = PveOptions.Changes(was?.All, want, want.Keys);
        if (was is null)
        {
            set["vnet"] = form.Value("Name").Trim();
            await CallAsync($"Add VNet {set["vnet"]}", (c, ct) => c.CreateSdnAsync("vnets", set, ct));
        }
        else if (set.Count + delete.Count > 0) await CallAsync($"VNet {was.Id}", (c, ct) => c.UpdateSdnAsync("vnets", was.Id, set, delete, ct));
    }

    [RelayCommand]
    Task RemoveVnet(PveSdnRow? row) => RemoveAsync("vnets", row ?? SelectedVnet, "VNet");

    [RelayCommand]
    async Task AddSubnet()
    {
        if (SelectedVnet is not { } v) return;
        var form = new BrokerFormViewModel($"Add a subnet to {v.Name}", "Add", "The node routes for it through the gateway; with SNAT its guests reach out through the node's address.")
        {
            BrokerField.Text("Subnet", "", "10.0.10.0/24"),
            BrokerField.Text("Gateway", "", "10.0.10.1"),
            BrokerField.Check("SNAT", false),
            BrokerField.Text("DHCP range", "", "10.0.10.100-10.0.10.200", "Simple zones with DHCP (dnsmasq): the addresses to hand out"),
        };
        form.Validate = f => !(f.Value("Subnet").Trim() is { Length: > 0 } cidr && PveIpConfig.IsValid(cidr, cidr.Contains(':', StringComparison.Ordinal))) ? "The subnet with its prefix (10.0.10.0/24)."
            : !PveIpConfig.IsValidGateway(f.Value("Gateway"), f.Value("Subnet").Contains(':', StringComparison.Ordinal)) ? "The gateway is a plain address in the subnet."
            : f.Value("DHCP range").Trim() is { Length: > 0 } r && r.Split('-') is not [_, _] ? "DHCP range: first-last." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> values = new() { ["subnet"] = form.Value("Subnet").Trim(), ["type"] = "subnet" };
        if (form.Value("Gateway").Trim() is { Length: > 0 } gw) values["gateway"] = gw;
        if (form.Checked("SNAT")) values["snat"] = "1";
        if (form.Value("DHCP range").Trim().Split('-') is [var start, var end]) values["dhcp-range"] = $"start-address={start.Trim()},end-address={end.Trim()}";
        // The reload selects the VNet again, which reads its subnets.
        await CallAsync($"Add subnet {values["subnet"]} to {v.Name}", (c, ct) => c.CreateSdnAsync($"vnets/{PveClient.E(v.Name)}/subnets", values, ct));
    }

    [RelayCommand]
    async Task RemoveSubnet()
    {
        if (SelectedVnet is not { } v || SelectedSubnet is not { } s) return;
        if (!await Ui.ConfirmAsync("Remove subnet", $"Remove the subnet {s.Kind} of {v.Name}? It goes when you apply.", "Remove", danger: true)) return;
        await CallAsync($"Remove subnet {s.Kind}", (c, ct) => c.DeleteSdnAsync($"vnets/{PveClient.E(v.Name)}/subnets", s.Name, ct));
    }
}
