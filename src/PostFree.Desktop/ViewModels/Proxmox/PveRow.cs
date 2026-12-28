using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

public enum PveRowKind { Group, Connection, Node, Category, Guest }

/// <summary>
/// A row of the Proxmox pane: a group (folder) of connections, a connection, a node, a node's virtual machines / containers /
/// templates, or a guest. Rows keep their identity across polls (<see cref="Key"/>): a poll only changes what a row shows.
/// </summary>
public sealed partial class PveRow(PveRowKind kind, string key) : ObservableObject
{
    public PveRowKind Kind { get; } = kind;
    /// <summary>Stable across polls and reloads: "g:&lt;id&gt;", "c:&lt;id&gt;", "n:&lt;id&gt;:node", "k:&lt;id&gt;:node:vm", "v:&lt;id&gt;:101".</summary>
    public string Key { get; } = key;
    public PveGroup? Group { get; init; }
    /// <summary>The connection's live state (every kind but a group).</summary>
    public PveSession? Session { get; init; }
    public string? Node { get; init; }
    /// <summary>A category's guests: "vm", "ct" or "tpl".</summary>
    public string? Category { get; init; }

    public PveRow? Parent { get; set; }
    public int Depth { get; set; }
    public double Indent => Depth * 14;

    [ObservableProperty] public partial string Name { get; set; } = "";
    /// <summary>The right-hand text: a guest's CPU and memory, a node's load, a connection's running guests, a category's count.</summary>
    [ObservableProperty] public partial string? Detail { get; set; }
    [ObservableProperty] public partial string? Tip { get; set; }
    [ObservableProperty] public partial string? Tags { get; set; }
    /// <summary>"running", "stopped", "paused"; "online", "offline" for nodes; "online", "error", "connecting", "" for connections.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsPaused), nameof(IsDown), nameof(IsFailed))]
    public partial string Status { get; set; } = "";
    /// <summary>The task running on the guest now ("Starting…"); null when none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial string? Busy { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }

    /// <summary>A guest row's latest <c>/cluster/resources</c> entry.</summary>
    public PveResource? Resource { get; set; }

    public bool IsGroup => Kind == PveRowKind.Group;
    public bool IsConnection => Kind == PveRowKind.Connection;
    public bool IsNode => Kind == PveRowKind.Node;
    public bool IsCategory => Kind == PveRowKind.Category;
    public bool IsGuest => Kind == PveRowKind.Guest;
    public bool CanExpand => Kind != PveRowKind.Guest;
    public bool IsVm => IsGuest && Resource?.Type == "qemu" && Resource?.IsTemplate != true;
    public bool IsContainer => IsGuest && Resource?.Type == "lxc" && Resource?.IsTemplate != true;
    public bool IsTemplate => IsGuest && Resource?.IsTemplate == true;
    public bool IsRunning => Status is "running" or "online";
    public bool IsPaused => Status is "paused" or "connecting";
    public bool IsDown => Status is "stopped" or "offline";
    public bool IsFailed => Status == "error";
    public bool IsBusy => Busy is not null;
    public bool IsFolder => Kind is PveRowKind.Group or PveRowKind.Category;

    /// <summary>The guest a guest row is.</summary>
    public PveGuest Guest => Resource?.Guest ?? default;
    public int VmId => Resource?.VmId ?? 0;

    /// <summary>Takes a poll's values; the bindings hear only what changed.</summary>
    internal void Update(PveGuestValues v)
    {
        var shapeChanged = Resource is { } old && (old.Type != v.Resource.Type || old.IsTemplate != v.Resource.IsTemplate);
        Resource = v.Resource;
        Name = v.Name;
        Status = v.Resource.Status ?? "";
        Detail = v.Detail;
        Tip = v.Tip;
        Tags = v.Tags;
        if (shapeChanged) OnPropertyChanged(string.Empty);
    }
}

/// <summary>A guest's row values, worked out on the pool from its resource entry so a poll costs the UI thread only assignments.</summary>
internal sealed record PveGuestValues(PveResource Resource, string Name, string? Detail, string Tip, string? Tags)
{
    public static PveGuestValues From(PveResource r)
    {
        var name = string.IsNullOrEmpty(r.Name) ? $"{r.VmId}" : r.Name;
        string? detail = r.Status == "running" ? $"{Percent(r.Cpu)} · {Percent(r.MaxMem is > 0 ? (double?)r.Mem / r.MaxMem : null)}" : null; // CPU · memory, as a node's
        var kind = r.IsTemplate ? "Template" : r.Type == "lxc" ? "Container" : "Virtual machine";
        var tip = $"{kind} {r.VmId} on {r.Node} · {r.Status}" + (detail is null ? "" : $" · CPU {Percent(r.Cpu)} · memory {Gib(r.Mem)}/{Gib(r.MaxMem)}")
            + (r.Status == "running" && r.Uptime is > 0 ? $" · up {Uptime(r.Uptime.Value)}" : "")
            + (r.Lock is { Length: > 0 } l ? $" · locked ({l})" : "") + (r.HaState is { Length: > 0 } ha ? $" · HA {ha}" : "");
        return new(r, name, detail, tip, r.TagList.Count == 0 ? null : string.Join(' ', r.TagList));
    }

    public static string Percent(double? fraction) => fraction is { } f ? (f * 100).ToString(f < 0.1 ? "0.#" : "0", CultureInfo.CurrentCulture) + "%" : "–";

    public static string Gib(long? bytes) => bytes is { } b ? (b / 1073741824d).ToString(b < 10L * 1073741824 ? "0.0" : "0", CultureInfo.CurrentCulture) + " GiB" : "–";

    public static string Uptime(long seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";
    }
}

/// <summary>
/// One connection's live state in the pane: its API client (kept, rebuilt when the target changes), the last poll and the rows
/// of its nodes and guests by id, its failures and when it is due next.
/// </summary>
public sealed class PveSession(PveConnection connection)
{
    public PveConnection Connection { get; set; } = connection;
    internal PveClient? Client { get; set; }
    /// <summary>The password or token secret typed for this session only (not remembered).</summary>
    internal string? TypedSecret { get; set; }
    internal bool AskedSecret { get; set; }
    /// <summary>The server's Proxmox VE version, read once per client (null until then, or when it couldn't be read).</summary>
    internal Version? ApiVersion { get; set; }
    internal bool VersionRead { get; set; }

    /// <summary>The last poll's entries (nodes, guests, storages).</summary>
    public PveResource[] Resources { get; internal set; } = [];
    /// <summary>A Backup Server connection's datastores at the last poll (its pane row's summary).</summary>
    public PbsDatastore[] Datastores { get; internal set; } = [];
    public bool IsLoaded { get; internal set; }
    internal Dictionary<int, PveRow> GuestRows { get; } = [];
    /// <summary>The cluster's shape at the last poll (nodes, guests, their kinds and names): a change rebuilds the rows.</summary>
    internal string Shape { get; set; } = "";
    /// <summary>The guests' names and tags at the last poll: with a filter, a change rebuilds the rows.</summary>
    internal string Labels { get; set; } = "";

    public string? Error { get; internal set; }
    /// <summary>A failure a poll can't fix by itself (sign-in, certificate): no polls until Connect.</summary>
    public bool IsPaused { get; internal set; }
    internal bool IsPolling { get; set; }
    internal int Failures { get; set; }
    internal DateTime Due { get; set; }

    public IEnumerable<string> Nodes => Resources.Where(r => r.Type == "node" && r.Node is not null).Select(r => r.Node!).Order(StringComparer.Ordinal);
    public IEnumerable<PveResource> Guests => Resources.Where(r => r.IsGuest);
    public PveResource? Find(int vmId) => GuestRows.TryGetValue(vmId, out var row) ? row.Resource : null;
}
