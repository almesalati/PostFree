using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Infra;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Editor of one inventory item. Edits go to a working copy (<see cref="Draft"/>); Save copies it into the live item and writes the file
/// on the pool (<see cref="InfrastructureViewModel.SaveAsync"/>; a rename moves it). The kind's fields are a list of
/// <see cref="InfraField"/>s over the copy, so one template renders every kind.
/// </summary>
public sealed partial class InfraItemViewModel : InfraTabViewModel
{
    public const string CredentialsHint = "Reference a {{variable}}, never the secret itself.";

    InfraItem _draft = null!;

    public InfraItemViewModel(WorkspaceViewModel owner, InfraItem item) : base(owner, InfraView.Item)
    {
        Live = item;
        LoadFields(item);
        Links.Changed += MarkDirty;
        Nics.Changed += MarkDirty;
    }

    /// <summary>The inventory's item (what the tab saves into).</summary>
    public InfraItem Live { get; private set; }
    public override object? Item => Live;
    /// <summary>The working copy the fields edit.</summary>
    public InfraItem Draft => _draft;

    /// <summary>The last write queued by Save.</summary>
    public Task Saving { get; private set; } = Task.CompletedTask;

    public string CategoryName => InfraNames.Of(Live.Category);
    public bool IsHardware => Live is HardwareItem;
    public bool IsService => Live is ServiceItem;
    public bool HasRunsOn => Live is SystemItem or ServiceItem;

    [ObservableProperty] public partial string Name { get; set; } = "";
    /// <summary>Comma-separated.</summary>
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial string Notes { get; set; } = "";
    [ObservableProperty] public partial InfraChoice? RunsOn { get; set; }
    [ObservableProperty] public partial IReadOnlyList<InfraChoice> RunsOnOptions { get; private set; } = [];
    /// <summary>Every other item, as link targets.</summary>
    [ObservableProperty] public partial IReadOnlyList<InfraChoice> TargetOptions { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<InfraField> Fields { get; private set; } = [];
    public TrackedCollection<InfraLinkRow> Links { get; } = [];
    public TrackedCollection<InfraNicRow> Nics { get; } = [];
    /// <summary>The service's last check ("Up · 200 · 35 ms").</summary>
    [ObservableProperty] public partial string HealthStatus { get; private set; } = "";

    protected override bool IsModelProperty(string? name) => name is nameof(Name) or nameof(Tags) or nameof(Notes) or nameof(RunsOn);

    partial void OnNameChanged(string value) => _draft.Name = value.Trim();
    partial void OnTagsChanged(string value) => _draft.Tags = SplitList(value);
    partial void OnNotesChanged(string value) => _draft.Notes = value.Length == 0 ? null : value;
    partial void OnRunsOnChanged(InfraChoice? value) => _draft.RunsOn = value?.Value as Guid?;

    protected override void Fill(object source)
    {
        var item = (InfraItem)source;
        _draft = ReferenceEquals(item, Live) ? InfraStore.Clone(item) : item;
        _draft.Path = Live.Path;
        Title = _draft.Name;
        Name = _draft.Name;
        Tags = string.Join(", ", _draft.Tags);
        Notes = _draft.Notes ?? "";

        var inventory = Infra.Inventory.Items;
        InfraChoice Choice(InfraItem i) => new(i.Id, $"{i.Name} ({i.KindName})");
        InfraChoice Missing(Guid id) => new(id, $"Missing item {id}");
        IEnumerable<InfraItem> hosts = _draft switch
        {
            SystemItem => inventory.Where(i => i is HardwareItem or SystemItem && i.Id != _draft.Id),
            ServiceItem => inventory.Where(i => i is SystemItem),
            _ => [],
        };
        List<InfraChoice> runsOn = [new(null, "(none)"), .. hosts.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(Choice)];
        if (_draft.RunsOn is { } host && runsOn.All(c => !Equals(c.Value, host))) runsOn.Add(Missing(host)); // kept, not dropped
        RunsOnOptions = runsOn;
        RunsOn = runsOn.First(c => Equals(c.Value, _draft.RunsOn));

        List<InfraChoice> targets = [.. inventory.Where(i => i.Id != _draft.Id).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(Choice)];
        foreach (var link in _draft.Links)
            if (targets.All(c => !Equals(c.Value, link.Target))) targets.Add(Missing(link.Target));
        TargetOptions = targets;
        Links.ReplaceAll(_draft.Links.Select(l => new InfraLinkRow(targets, l)));
        Nics.ReplaceAll(_draft is HardwareItem hw ? hw.Nics.Select(n => new InfraNicRow(n)) : []);
        Fields = BuildFields(_draft);
        ShowHealth();
    }

    /// <summary>Writes the link and NIC rows into the working copy.</summary>
    void Collect()
    {
        _draft.Links = [.. Links.Select(l => l.ToModel()).OfType<InfraLink>()];
        if (_draft is HardwareItem hw) hw.Nics = [.. Nics.Select(n => n.ToModel()).OfType<Nic>()];
    }

    protected override object SnapshotModel()
    {
        Collect();
        return _draft;
    }

    protected override object ParseDraft(string json)
    {
        var draft = (InfraItem)JsonSerializer.Deserialize(json, Live.GetType(), WorkspaceStore.Json)!;
        draft.Path = Live.Path;
        return draft;
    }

    protected override void SaveCore()
    {
        Collect();
        if (_draft.Name.Length == 0) Name = Live.Name.Length > 0 ? Live.Name : "Unnamed";
        Title = _draft.Name;
        Saving = Infra.SaveAsync(Live, InfraStore.Clone(_draft));
    }

    /// <summary>Save as new after a remote delete: a fresh live item (same id, no file yet) that the save adds back.</summary>
    protected override void RecreateItem()
    {
        Collect();
        Live = InfraStore.Clone(_draft);
        Live.Path = _draft.Path = "";
    }

    [RelayCommand] void AddLink() => Links.Add(new InfraLinkRow(TargetOptions, null));
    [RelayCommand] void RemoveLink(InfraLinkRow? row) { if (row is not null) Links.Remove(row); }
    [RelayCommand] void AddNic() => Nics.Add(new InfraNicRow(null));
    [RelayCommand] void RemoveNic(InfraNicRow? row) { if (row is not null) Nics.Remove(row); }

    [RelayCommand] Task Delete() => Infra.DeleteAsync(Live);

    [RelayCommand]
    Task OpenAsRequest()
    {
        Collect();
        return _draft is ServiceItem s ? Infra.OpenAsRequestAsync(s) : Task.CompletedTask;
    }

    [RelayCommand]
    async Task CheckNow()
    {
        if (_draft is not ServiceItem s) return;
        Collect();
        HealthStatus = "Checking…";
        await Infra.CheckAsync(s);
        ShowHealth();
    }

    protected override void OnInventoryChanged() => ShowHealth();

    void ShowHealth()
    {
        if (Live is not ServiceItem) return;
        HealthStatus = Infra.Health.GetValueOrDefault(Live.Id) is not { } r ? "Not checked"
            : string.Join(" · ", new[] { r.Up ? "Up" : "Down", r.Status?.ToString(CultureInfo.InvariantCulture), $"{r.Elapsed.TotalMilliseconds:0} ms", r.Error }
                .Where(p => !string.IsNullOrEmpty(p)));
    }

    // ---- Fields per kind ----

    static List<string> SplitList(string text) =>
        [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    List<InfraField> BuildFields(InfraItem item)
    {
        List<InfraField> f = [];
        void Text(string label, string? value, Action<string?> set, string? hint = null) =>
            f.Add(new InfraTextField(label, value ?? "", s => { set(s.Length == 0 ? null : s); return true; }, () => MarkDirty(), hint));
        void Int(string label, int? value, Action<int?> set) =>
            f.Add(new InfraTextField(label, value?.ToString(CultureInfo.InvariantCulture) ?? "", s => Parse(s, set), () => MarkDirty()));
        void Num(string label, double? value, Action<double?> set) =>
            f.Add(new InfraTextField(label, value?.ToString(CultureInfo.InvariantCulture) ?? "", s => ParseDouble(s, set), () => MarkDirty()));
        void Kind<T>(T value, Func<T, string> name, Action<T> set) where T : struct, Enum =>
            f.Add(new InfraChoiceField("Kind", [.. Enum.GetValues<T>().Select(k => new InfraChoice(k, name(k)))], value, v => set((T)v!), () => MarkDirty()));

        switch (item)
        {
            case HardwareItem h:
                Kind(h.Kind, InfraNames.Of, v => h.Kind = v);
                Text("Manufacturer", h.Manufacturer, v => h.Manufacturer = v);
                Text("Model", h.Model, v => h.Model = v);
                Text("Serial number", h.Serial, v => h.Serial = v);
                Text("Location", h.Location, v => h.Location = v);
                Text("Rack", h.Rack, v => h.Rack = v);
                Int("Rack unit (1 = bottom)", h.RackUnit, v => h.RackUnit = v);
                Int("Height (units)", h.RackHeight, v => h.RackHeight = v);
                Text("CPU", h.Cpu, v => h.Cpu = v);
                Num("RAM (GB)", h.RamGb, v => h.RamGb = v);
                Text("Storage", h.Storage, v => h.Storage = v);
                Int("Ports", h.Ports, v => h.Ports = v);
                Text("Credentials", h.Credentials, v => h.Credentials = v, CredentialsHint);
                break;
            case SystemItem s:
                Kind(s.Kind, InfraNames.Of, v => s.Kind = v);
                Text("Operating system", s.Os, v => s.Os = v);
                Text("IP addresses (comma-separated)", string.Join(", ", s.Ips), v => s.Ips = SplitList(v ?? ""));
                Int("CPUs", s.Cpus, v => s.Cpus = v);
                Num("RAM (GB)", s.RamGb, v => s.RamGb = v);
                Num("Disk (GB)", s.DiskGb, v => s.DiskGb = v);
                Text("Credentials", s.Credentials, v => s.Credentials = v, CredentialsHint);
                break;
            case ServiceItem s:
                Text("Protocol", s.Protocol, v => s.Protocol = v ?? "https", "http and https are checked with a request, others with a TCP connect.");
                Text("URL", s.Url, v => s.Url = v);
                Text("Host", s.Host, v => s.Host = v);
                Int("Port", s.Port, v => s.Port = v);
                Text("Health path", s.Health?.Path, v => SetHealth(s, h => h.Path = v));
                Int("Expected status", s.Health?.ExpectStatus, v => SetHealth(s, h => h.ExpectStatus = v));
                Int("Timeout (seconds)", s.Health?.TimeoutSeconds, v => SetHealth(s, h => h.TimeoutSeconds = v));
                break;
            case NetworkItem n:
                Text("Subnet (CIDR)", n.Subnet, v => n.Subnet = v);
                Int("VLAN", n.Vlan, v => n.Vlan = v);
                Text("Gateway", n.Gateway, v => n.Gateway = v);
                Text("DNS", n.Dns, v => n.Dns = v);
                break;
        }
        return f;
    }

    /// <summary>No health fields set: no health check (null).</summary>
    static void SetHealth(ServiceItem s, Action<HealthCheck> set)
    {
        set(s.Health ??= new());
        if (s.Health is { Path: null, ExpectStatus: null, TimeoutSeconds: null }) s.Health = null;
    }

    internal static bool Parse(string s, Action<int?> set)
    {
        if (s.Length == 0) set(null);
        else if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) set(v);
        else return false;
        return true;
    }

    static bool ParseDouble(string s, Action<double?> set)
    {
        if (s.Length == 0) set(null);
        else if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) set(v);
        else return false;
        return true;
    }
}

/// <summary>A labelled field of the item editor.</summary>
public abstract class InfraField(string label, string? hint) : ObservableObject
{
    public string Label { get; } = label;
    public string Hint { get; } = hint ?? "";
    public bool HasHint => Hint.Length > 0;
}

/// <summary>Text (or a number as text); <see cref="Error"/> when the text can't be stored (the item keeps its last valid value).</summary>
public sealed partial class InfraTextField : InfraField
{
    readonly Func<string, bool> _set;
    readonly Action _changed;
    readonly bool _ready;

    public InfraTextField(string label, string value, Func<string, bool> set, Action changed, string? hint = null) : base(label, hint)
    {
        (_set, _changed) = (set, changed);
        Text = value;
        _ready = true;
    }

    [ObservableProperty] public partial string Text { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string Error { get; private set; } = "";

    public bool HasError => Error.Length > 0;

    partial void OnTextChanged(string value)
    {
        if (!_ready) return;
        Error = _set(value.Trim()) ? "" : "Enter a number";
        _changed();
    }
}

public sealed partial class InfraChoiceField : InfraField
{
    readonly Action<object?> _set;
    readonly Action _changed;
    readonly bool _ready;

    public InfraChoiceField(string label, IReadOnlyList<InfraChoice> options, object? value, Action<object?> set, Action changed) : base(label, null)
    {
        (Options, _set, _changed) = (options, set, changed);
        Selected = options.FirstOrDefault(o => Equals(o.Value, value)) ?? options[0];
        _ready = true;
    }

    public IReadOnlyList<InfraChoice> Options { get; }
    [ObservableProperty] public partial InfraChoice? Selected { get; set; }

    partial void OnSelectedChanged(InfraChoice? value)
    {
        if (!_ready || value is null) return;
        _set(value.Value);
        _changed();
    }
}

/// <summary>A connected-to / depends-on link row.</summary>
public sealed partial class InfraLinkRow : ObservableObject
{
    public static IReadOnlyList<InfraChoice> KindOptions { get; } =
        [new(RelationKind.ConnectedTo, "Connected to"), new(RelationKind.DependsOn, "Depends on")];

    public InfraLinkRow(IReadOnlyList<InfraChoice> targets, InfraLink? link)
    {
        Targets = targets;
        Kind = KindOptions.FirstOrDefault(k => Equals(k.Value, link?.Kind)) ?? KindOptions[0];
        Target = link is null ? null : targets.FirstOrDefault(t => Equals(t.Value, link.Target));
        Port = link?.Port ?? "";
        TargetPort = link?.TargetPort ?? "";
    }

    public IReadOnlyList<InfraChoice> Kinds => KindOptions;
    public IReadOnlyList<InfraChoice> Targets { get; }
    [ObservableProperty] public partial InfraChoice Kind { get; set; }
    [ObservableProperty] public partial InfraChoice? Target { get; set; }
    [ObservableProperty] public partial string Port { get; set; }
    [ObservableProperty] public partial string TargetPort { get; set; }

    /// <summary>Null until a target is chosen.</summary>
    public InfraLink? ToModel() => Target?.Value is Guid id
        ? new() { Kind = (RelationKind)Kind.Value!, Target = id, Port = Blank(Port), TargetPort = Blank(TargetPort) }
        : null;

    internal static string? Blank(string s) => s.Trim() is { Length: > 0 } t ? t : null;
}

/// <summary>A network interface row; VLAN as text (an invalid number is dropped on save).</summary>
public sealed partial class InfraNicRow : ObservableObject
{
    public InfraNicRow(Nic? nic)
    {
        Name = nic?.Name ?? "";
        Mac = nic?.Mac ?? "";
        Ip = nic?.Ip ?? "";
        Speed = nic?.Speed ?? "";
        Vlan = nic?.Vlan?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Mac { get; set; }
    [ObservableProperty] public partial string Ip { get; set; }
    [ObservableProperty] public partial string Speed { get; set; }
    [ObservableProperty] public partial string Vlan { get; set; }

    /// <summary>Null for an empty row.</summary>
    public Nic? ToModel()
    {
        int? vlan = null;
        InfraItemViewModel.Parse(Vlan.Trim(), v => vlan = v);
        var nic = new Nic { Name = Name.Trim(), Mac = InfraLinkRow.Blank(Mac), Ip = InfraLinkRow.Blank(Ip), Speed = InfraLinkRow.Blank(Speed), Vlan = vlan };
        return nic is { Name.Length: 0, Mac: null, Ip: null, Speed: null, Vlan: null } ? null : nic;
    }
}
