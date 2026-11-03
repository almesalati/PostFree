using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Infra;

namespace PostFree.Desktop.ViewModels;

/// <summary>The infrastructure tabs (<see cref="WorkspaceViewModel.OpenInfrastructure"/>); <see cref="Item"/> opens an item's editor.</summary>
public enum InfraView { Home, Rack, Map, Issues, Item }

/// <summary>
/// Base of every infrastructure tab: refreshes when the inventory changes (<see cref="InfrastructureViewModel.Changed"/>) and carries
/// the shared toolbar commands. Only the item editor (<see cref="InfraItemViewModel"/>) has anything to save.
/// </summary>
public abstract partial class InfraTabViewModel : TabViewModel
{
    protected InfraTabViewModel(WorkspaceViewModel owner, InfraView view) : base(owner)
    {
        View = view;
        Infra.Changed += OnInventoryChanged;
    }

    public InfraView View { get; }
    public InfrastructureViewModel Infra => Owner.Infra;

    public void OpenItem(InfraItem item) => Owner.OpenInfraItem(item);

    /// <summary>Items, issues or health changed (UI thread).</summary>
    protected virtual void OnInventoryChanged() { }

    [RelayCommand] void OpenView(InfraView view) => Owner.OpenInfrastructure(view);
    [RelayCommand] Task New(InfraCategory category) => Infra.NewAsync(category);
    [RelayCommand] Task CheckAllServices() => Infra.CheckAllServicesAsync();
    [RelayCommand] void CancelCheck() => Infra.CancelCheck();
    [RelayCommand] Task ImportYaml() => Infra.ImportYamlAsync();
    [RelayCommand] Task ImportScan() => Infra.ImportFromScanAsync();
    [RelayCommand] void CancelScan() => Infra.CancelScan();
    [RelayCommand] Task ExportYaml() => Infra.ExportYamlAsync();
    [RelayCommand] Task ExportCsv() => Infra.ExportCsvAsync();

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    public override void OnClosed()
    {
        Infra.Changed -= OnInventoryChanged;
        base.OnClosed();
    }

    internal static string Plural(int n, string noun) => WorkspaceHomeViewModel.Plural(n, noun);
}

/// <summary>A ComboBox entry: the value it stands for and its label.</summary>
public sealed record InfraChoice(object? Value, string Label)
{
    public override string ToString() => Label;
}

public enum HealthState { None, Up, Down }

/// <summary>One item in a list: kind icon (a Fluent icon name), name, kind, key detail (IP, URL, rack), tags and health.</summary>
public sealed record InfraRow(InfraItem Item, string Icon, string Name, string Kind, string Detail, string Tags, HealthState Health, string Search)
{
    public bool IsUp => Health == HealthState.Up;
    public bool IsDown => Health == HealthState.Down;
    public bool HasTags => Tags.Length > 0;
    public string AccessibleName => $"{Name}, {Kind}{(Detail.Length > 0 ? ", " + Detail : "")}{Health switch { HealthState.Up => ", up", HealthState.Down => ", down", _ => "" }}";
    public override string ToString() => AccessibleName;

    public static string IconOf(InfraItem item) => item switch
    {
        HardwareItem { Kind: HardwareKind.Router or HardwareKind.Firewall } => "Router24",
        HardwareItem { Kind: HardwareKind.Switch } => "ServerLink24",
        HardwareItem { Kind: HardwareKind.AccessPoint } => "Wifi124",
        HardwareItem { Kind: HardwareKind.Nas } => "HardDrive24",
        HardwareItem { Kind: HardwareKind.Desktop } => "DesktopTower24",
        HardwareItem { Kind: HardwareKind.Laptop } => "Laptop24",
        HardwareItem => "Server24",
        SystemItem { Kind: SystemKind.Container } => "Cube24",
        SystemItem => "Desktop24",
        ServiceItem => "Globe24",
        _ => "Organization24",
    };

    /// <summary>What the list shows next to the kind: first IP, URL, subnet or rack position.</summary>
    public static string DetailOf(InfraItem item) => item switch
    {
        HardwareItem h when h.Nics.FirstOrDefault(n => !string.IsNullOrEmpty(n.Ip))?.Ip is { } ip => ip,
        HardwareItem { Rack: { Length: > 0 } rack } h => h.RackUnit is { } u ? $"{rack} U{u}" : rack,
        HardwareItem h => h.Location ?? "",
        SystemItem s => string.Join(", ", s.Ips),
        ServiceItem s => InfraServices.UrlOf(s) ?? (s.Host is { } host ? s.Port is { } p ? $"{host}:{p}" : host : ""),
        NetworkItem n => n.Subnet ?? "",
        _ => "",
    };

    /// <summary>Lower-case text the search box matches: name, IPs, MACs, URL, tags, notes.</summary>
    static string SearchOf(InfraItem item)
    {
        List<string?> parts = [item.Name, item.Notes, .. item.Tags];
        switch (item)
        {
            case HardwareItem h:
                parts.AddRange([h.Manufacturer, h.Model, h.Serial, h.Location, h.Rack]);
                foreach (var n in h.Nics) parts.AddRange([n.Ip, n.Mac]);
                break;
            case SystemItem s:
                parts.Add(s.Os);
                parts.AddRange(s.Ips);
                break;
            case ServiceItem s:
                parts.AddRange([s.Url, s.Host]);
                break;
            case NetworkItem n:
                parts.AddRange([n.Subnet, n.Gateway, n.Dns]);
                break;
        }
        return string.Join('\n', parts.Where(p => !string.IsNullOrEmpty(p))).ToLowerInvariant();
    }

    public static InfraRow From(InfraItem item, IReadOnlyDictionary<Guid, HealthResult> health) => new(item, IconOf(item), item.Name,
        item is ServiceItem s ? s.Protocol.ToUpperInvariant() : item.KindName, DetailOf(item), string.Join(", ", item.Tags),
        health.TryGetValue(item.Id, out var r) ? r.Up ? HealthState.Up : HealthState.Down : HealthState.None, SearchOf(item));
}

/// <summary>
/// Inventory home: counts by category and kind, a searchable, filterable list (search debounced; rows rebuilt only when the inventory
/// changes, filtering is a substring scan over them).
/// </summary>
public sealed partial class InfraHomeViewModel : InfraTabViewModel
{
    const int SearchDelayMs = 150;
    static readonly InfraChoice AllCategories = new(null, "All categories"), AllTags = new(null, "All tags");
    List<InfraRow> _all = [];
    CancellationTokenSource? _debounce;

    public InfraHomeViewModel(WorkspaceViewModel owner) : base(owner, InfraView.Home)
    {
        Title = "Infrastructure";
        Categories = [AllCategories, .. Enum.GetValues<InfraCategory>().Select(c => new InfraChoice(c, InfraNames.Of(c)))];
        Category = AllCategories;
        Tag = AllTags;
        Refresh();
    }

    public IReadOnlyList<InfraChoice> Categories { get; }
    [ObservableProperty] public partial IReadOnlyList<InfraChoice> Tags { get; private set; } = [];
    [ObservableProperty] public partial InfraChoice? Category { get; set; }
    [ObservableProperty] public partial InfraChoice? Tag { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";

    /// <summary>The filtered list (virtualized ListBox).</summary>
    [ObservableProperty] public partial IReadOnlyList<InfraRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial InfraRow? Current { get; set; }

    /// <summary>"12 items · 3 hardware · 4 systems · 4 services · 1 network".</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    /// <summary>"Server 2 · Switch 1 · VM 3".</summary>
    [ObservableProperty] public partial string KindCounts { get; private set; } = "";
    [ObservableProperty] public partial string IssuesLabel { get; private set; } = "Issues";
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    public void Open(InfraRow row) => OpenItem(row.Item);

    /// <summary>A card per category: its count, and for services how many answered the last check. A click filters by it.</summary>
    [ObservableProperty] public partial IReadOnlyList<InfraStat> Stats { get; private set; } = [];

    [RelayCommand]
    void FilterBy(InfraStat? stat)
    {
        if (stat is null) return;
        Category = Category?.Value is InfraCategory c && c == stat.Category ? AllCategories : Categories.First(x => x.Value is InfraCategory k && k == stat.Category);
    }

    // ---- Row actions (context menu) ----

    [RelayCommand] void OpenRow(InfraRow? row) { if (row is not null) Open(row); }

    /// <summary>The address the network tools check for an item: its first IP, the service's URL or host:port, the network's gateway.</summary>
    public static string? TargetOf(InfraItem item) => item switch
    {
        HardwareItem h => h.Nics.Select(n => n.Ip).FirstOrDefault(ip => !string.IsNullOrEmpty(ip)),
        SystemItem s => s.Ips.FirstOrDefault(),
        ServiceItem s => InfraServices.UrlOf(s) ?? (s.Host is { } host ? s.Port is { } p ? $"{host}:{p}" : host : null),
        NetworkItem n => n.Gateway,
        _ => null,
    };

    [RelayCommand]
    void Ping(InfraRow? row)
    {
        if (row is not null && TargetOf(row.Item) is { Length: > 0 } target) NetworkHosts.OpenAndRun(Owner, target, t => t.CheckAllCommand.Execute(null));
    }

    [RelayCommand]
    void Monitor(InfraRow? row)
    {
        if (row is null || TargetOf(row.Item) is not { Length: > 0 } target) return;
        var tab = Owner.OpenNetwork(w => new NetworkMonitorTabViewModel(w));
        tab.Add(target);
        tab.CheckNowCommand.Execute(null);
    }

    /// <summary>A copy (new id, name "… copy") saved at once and opened in its editor.</summary>
    [RelayCommand]
    Task Duplicate(InfraRow? row) => row is null ? Task.CompletedTask : Infra.NewAsync(row.Item.Category, copy =>
    {
        var id = copy.Id;
        InfrastructureViewModel.CopyInto(copy, InfraStore.Clone(row.Item)); // lists not shared with the original
        (copy.Id, copy.Name) = (id, row.Item.Name + " copy");
    });

    [RelayCommand] Task Delete(InfraRow? row) => row is null ? Task.CompletedTask : Infra.DeleteAsync(row.Item);

    protected override void OnInventoryChanged() => Refresh();

    partial void OnCategoryChanged(InfraChoice? value) => Filter();
    partial void OnTagChanged(InfraChoice? value) => Filter();

    partial void OnSearchChanged(string value)
    {
        _debounce?.Cancel();
        if (value.Trim().Length == 0)
        {
            Filter(); // clearing shows everything at once
            return;
        }
        _ = FilterLaterAsync((_debounce = new()).Token);
    }

    async Task FilterLaterAsync(CancellationToken ct)
    {
        try { await Task.Delay(SearchDelayMs, ct); }
        catch (OperationCanceledException) { return; }
        Filter();
    }

    void Refresh()
    {
        var t = Perf.Now;
        var items = Infra.Inventory.Items;
        _all = [.. items.OrderBy(i => i.Category).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => InfraRow.From(i, Infra.Health))];
        IsEmpty = items.Count == 0;
        var byCategory = items.CountBy(i => i.Category).ToDictionary();
        Summary = $"{Plural(items.Count, "item")} · {byCategory.GetValueOrDefault(InfraCategory.Hardware)} hardware · "
            + $"{Plural(byCategory.GetValueOrDefault(InfraCategory.System), "system")} · {Plural(byCategory.GetValueOrDefault(InfraCategory.Service), "service")} · "
            + Plural(byCategory.GetValueOrDefault(InfraCategory.Network), "network");
        KindCounts = string.Join(" · ", items.Where(i => i is HardwareItem or SystemItem).CountBy(i => i.KindName).OrderBy(k => k.Key, StringComparer.Ordinal)
            .Select(k => $"{k.Key} {k.Value}"));
        IssuesLabel = Infra.Issues.Count == 0 ? "Issues" : $"Issues ({Infra.Issues.Count})";
        var services = items.OfType<ServiceItem>().ToList();
        var (up, down) = (services.Count(s => Infra.Health.TryGetValue(s.Id, out var h) && h.Up), services.Count(s => Infra.Health.TryGetValue(s.Id, out var h) && !h.Up));
        Stats = [.. Enum.GetValues<InfraCategory>().Select(c => new InfraStat(c, InfraNames.Of(c), byCategory.GetValueOrDefault(c), c switch
        {
            InfraCategory.Hardware => "Server24",
            InfraCategory.System => "Desktop24",
            InfraCategory.Service => "Globe24",
            _ => "Organization24",
        }, c == InfraCategory.Service && up + down > 0 ? $"{up} up · {down} down" : ""))];
        var tag = Tag?.Value as string;
        Tags = [AllTags, .. items.SelectMany(i => i.Tags).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(s => new InfraChoice(s, s))];
        Tag = Tags.FirstOrDefault(c => c.Value is string s && string.Equals(s, tag, StringComparison.OrdinalIgnoreCase)) ?? AllTags;
        Filter();
        Perf.Log($"infra home refresh ({items.Count})", t);
    }

    void Filter()
    {
        var query = Search.Trim().ToLowerInvariant();
        var (category, tag) = (Category?.Value as InfraCategory?, Tag?.Value as string);
        var current = Current?.Item;
        Rows = [.. _all.Where(r => (category is null || r.Item.Category == category)
            && (tag is null || r.Item.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            && (query.Length == 0 || r.Search.Contains(query, StringComparison.Ordinal)))];
        Current = Rows.FirstOrDefault(r => r.Item == current);
    }
}

/// <summary>A category card on the inventory home: name, count, icon, and a status line (services: up / down).</summary>
public sealed record InfraStat(InfraCategory Category, string Name, int Count, string Icon, string Detail)
{
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>A validation issue or a load notice.</summary>
public sealed record InfraIssueRow(bool IsError, string Message, string ItemName, Guid? ItemId)
{
    public bool IsWarning => !IsError;
    public string AccessibleName => $"{(IsError ? "Error" : "Warning")}: {Message}{(ItemName.Length > 0 ? $" ({ItemName})" : "")}";
    public override string ToString() => AccessibleName;
}

/// <summary>Validation issues (re-validated on every inventory change) and the files the last load skipped.</summary>
public sealed partial class InfraIssuesViewModel : InfraTabViewModel
{
    public InfraIssuesViewModel(WorkspaceViewModel owner) : base(owner, InfraView.Issues)
    {
        Title = "Infrastructure issues";
        Refresh();
    }

    [ObservableProperty] public partial IReadOnlyList<InfraIssueRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial InfraIssueRow? Current { get; set; }
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    public void Open(InfraIssueRow row)
    {
        if (row.ItemId is { } id && Infra.Inventory.Find(id) is { } item) OpenItem(item);
    }

    protected override void OnInventoryChanged() => Refresh();

    void Refresh()
    {
        var inv = Infra.Inventory;
        Rows = [.. Infra.Issues.OrderBy(i => i.Severity == InfraSeverity.Error ? 0 : 1)
                .Select(i => new InfraIssueRow(i.Severity == InfraSeverity.Error, i.Message, i.ItemId is { } id ? inv.Find(id)?.Name ?? "" : "", i.ItemId)),
            .. Infra.Notices.Select(n => new InfraIssueRow(false, n, "", null))];
        var errors = Rows.Count(r => r.IsError);
        Summary = Rows.Count == 0 ? "No issues" : $"{Plural(errors, "error")} · {Plural(Rows.Count - errors, "warning")}";
    }
}

/// <summary>Racks drawn from the hardware's location, rack and units (<see cref="RackLayout"/>), unracked hardware below.</summary>
public sealed partial class InfraRackViewModel : InfraTabViewModel
{
    public InfraRackViewModel(WorkspaceViewModel owner) : base(owner, InfraView.Rack)
    {
        Title = "Racks";
        Refresh();
    }

    [ObservableProperty] public partial IReadOnlyList<RackGroup> Racks { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<InfraRow> Unracked { get; private set; } = [];
    [ObservableProperty] public partial InfraRow? Current { get; set; }

    protected override void OnInventoryChanged() => Refresh();

    // NOTE: a rack exists through the hardware in it; one made here and left empty lasts until the tab closes. A rack item in
    // the inventory (units, power, location) is the upgrade.
    readonly List<(string Location, string Rack)> _empty = [];

    void Refresh()
    {
        var (racks, unracked) = RackLayout.Build(Infra.Inventory.Hardware, _empty);
        Racks = racks;
        Unracked = [.. unracked.Select(h => InfraRow.From(h, Infra.Health))];
    }

    /// <summary>Rack builder: a new, empty rack to drag hardware into.</summary>
    [RelayCommand]
    async Task NewRack()
    {
        if (await Ui.InputAsync("New rack", "Rack name, as set on its devices (e.g. R1, Rack A).", "Rack name") is not { } name || name.Trim().Length == 0) return;
        var location = await Ui.InputAsync("New rack", "Location (site or room); leave empty for none.", "Location", Racks.LastOrDefault()?.Location ?? "", "Create") ?? "";
        _empty.Add((location.Trim(), name.Trim()));
        Refresh();
    }

    /// <summary>Drops <paramref name="item"/> with its bottom at <paramref name="unit"/> of <paramref name="rack"/>; false if it doesn't fit there.</summary>
    public bool Place(HardwareItem item, RackGroup rack, int unit)
    {
        if (!rack.Fits(item, unit)) return false;
        if (item.Rack == rack.Rack && (item.Location ?? "") == rack.Location && item.RackUnit == unit) return true;
        _ = Infra.PlaceAsync(item, rack.Location.Length > 0 ? rack.Location : null, rack.Rack, unit);
        return true;
    }

    /// <summary>A new device at <paramref name="unit"/>, opened in its editor.</summary>
    public Task AddAt(RackGroup rack, int unit) => Infra.NewAsync(InfraCategory.Hardware, i =>
    {
        var h = (HardwareItem)i;
        (h.Location, h.Rack, h.RackUnit, h.RackHeight) = (rack.Location.Length > 0 ? rack.Location : null, rack.Rack, unit, 1);
    });

    public Task Unrack(HardwareItem item) => Infra.PlaceAsync(item, null, null, null);
}

/// <summary>The relationship map: a layered graph (<see cref="MapLayout"/>) the view draws, pans and zooms.</summary>
public sealed partial class InfraMapViewModel : InfraTabViewModel
{
    public InfraMapViewModel(WorkspaceViewModel owner) : base(owner, InfraView.Map)
    {
        Title = "Relationship map";
        Refresh();
    }

    [ObservableProperty] public partial MapLayout Layout { get; private set; } = MapLayout.Empty;
    [ObservableProperty] public partial bool ShowNetworks { get; set; }

    partial void OnShowNetworksChanged(bool value) => Refresh();

    protected override void OnInventoryChanged() => Refresh();

    void Refresh() => Layout = MapLayout.Build(Infra.Inventory, ShowNetworks);
}
