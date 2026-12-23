using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum PaletteMode { Requests, Commands, Environments, Collections }

/// <param name="Badge">Method badge (requests), else empty.</param>
/// <param name="Detail">Folder path (requests) or menu (commands).</param>
/// <param name="Hint">Right-aligned: URL (requests), shortcut (commands), "active" (environments).</param>
/// <summary>A footer key hint: the keys as a keycap, then what they do.</summary>
public sealed record PaletteKey(string Keys, string Label);

public sealed record PaletteItem(string Title, string Detail, string Badge, string Hint, string? Icon, object Payload);

/// <summary>A palette list slot; <see cref="Item"/> changes as the query changes.</summary>
public sealed partial class PaletteRow : ObservableObject
{
    [ObservableProperty] public partial PaletteItem Item { get; set; } = null!;
}

/// <summary>
/// Quick open (Ctrl+P, fuzzy over request name / method / URL, and the workspace's hosts, database connections and Proxmox guests), the command palette (Ctrl+Shift+P, or "&gt;" in quick open; built
/// from the shell's command registry), the environment switcher (Ctrl+E) and the sidebar's collection switcher.
/// </summary>
public sealed partial class CommandPaletteViewModel(MainViewModel main) : ObservableObject
{
    const int MaxResults = 500, MaxRecentCommands = 8;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial PaletteMode Mode { get; private set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PaletteItem> Items { get; private set; } = [];
    /// <summary>"12 results" under the list (the cap shows as "500+").</summary>
    public string CountText => Items.Count switch { 0 => "", 1 => "1 result", MaxResults => $"{MaxResults}+ results", var n => $"{n} results" };

    partial void OnItemsChanged(IReadOnlyList<PaletteItem> value) => OnPropertyChanged(nameof(CountText));
    /// <summary>
    /// What the list shows: one slot per result, refilled in place on every query, so the list keeps its containers and only the
    /// row texts rebind (replacing the list or moving items would re-create every visible row).
    /// </summary>
    public ObservableCollection<PaletteRow> Rows { get; } = [];
    /// <summary>The list's selection: the row showing <see cref="Selected"/>.</summary>
    [ObservableProperty] public partial PaletteRow? SelectedRow { get; set; }
    [ObservableProperty] public partial PaletteItem? Selected { get; set; }
    /// <summary>A request query is being ranked on the pool; <see cref="Items"/> still shows the previous query's results.</summary>
    public bool IsFiltering => _filter is not null;

    CancellationTokenSource? _filter;
    /// <summary>Every request, host and database connection as a row with its search texts, built once per <see cref="Open"/>.</summary>
    RequestEntry[]? _requests;

    /// <param name="Pinned">Pinned in its pane: listed first with an empty query, and ahead of equal matches.</param>
    readonly record struct RequestEntry(PaletteItem Item, string Name, string Badged, string Url, bool Pinned = false);
    /// <summary>Footer key hints for the effective mode (Ctrl+Enter only where it does something: request quick open).</summary>
    [ObservableProperty] public partial IReadOnlyList<PaletteKey> Footer { get; private set; } = [];

    static readonly PaletteKey Navigate = new("↑↓", "move"), Close = new("Esc", "close");
    static readonly IReadOnlyList<PaletteKey> RequestKeys = [Navigate, new("Enter", "open"), new("Ctrl+Enter", "open and send"), new(">", "commands"), Close],
        CommandKeys = [Navigate, new("Enter", "run"), Close], SwitchKeys = [Navigate, new("Enter", "switch"), Close];

    public string Placeholder => Mode switch
    {
        PaletteMode.Commands => "Run a command…",
        PaletteMode.Environments => "Switch environment…",
        PaletteMode.Collections => "Switch collection…",
        _ => "Search requests, hosts and databases…",
    };

    public void Open(PaletteMode mode)
    {
        Mode = mode;
        _requests = null;
        OnPropertyChanged(nameof(Placeholder));
        Query = "";
        Refresh();
        IsOpen = true;
    }

    partial void OnQueryChanged(string value) => Refresh();

    static readonly PaletteItem ForTheOne = new("For the one", "You found it", "", "", "Heart24", new object());

    void Refresh()
    {
        var t = Perf.Now;
        var query = Query.Trim();
        var mode = Mode;
        if (mode == PaletteMode.Requests && query.StartsWith('>')) (mode, query) = (PaletteMode.Commands, query[1..].TrimStart());
        _filter?.Cancel();
        _filter = null;
        if (mode == PaletteMode.Requests && query.Equals(ForTheOne.Title, StringComparison.OrdinalIgnoreCase)) Show([ForTheOne]);
        else if (mode == PaletteMode.Requests && query.Length > 0 && main.Workspace is { } ws)
            _ = FilterRequestsAsync(RequestIndex(ws), query);
        else
            Show(mode switch
            {
                PaletteMode.Commands => Commands(query),
                PaletteMode.Environments => Environments(query),
                PaletteMode.Collections => Collections(query),
                _ => Requests(),
            });
        // NOTE: Ctrl+Enter (Cmd on macOS) is the palette's own fixed modifier+Enter, not a registry shortcut, so it isn't rebindable here.
        Footer = mode switch
        {
            PaletteMode.Requests => RequestKeys,
            PaletteMode.Commands => CommandKeys,
            _ => SwitchKeys,
        };
        Perf.Log("palette filter", t);
    }

    /// <summary>
    /// Ranks the requests on the pool (2,000 requests: several ms), so typing never waits for it; a newer keystroke cancels it and
    /// a stale result is dropped.
    /// </summary>
    async Task FilterRequestsAsync(RequestEntry[] all, string query)
    {
        var cts = _filter = new CancellationTokenSource();
        OnPropertyChanged(nameof(IsFiltering));
        List<PaletteItem> ranked;
        try { ranked = await Task.Run(() => RankRequests(all, query, cts.Token), cts.Token); }
        catch (OperationCanceledException) { return; }
        finally { cts.Dispose(); }
        if (_filter != cts) return; // a newer query (or mode) took over
        _filter = null;
        var t = Perf.Now;
        Show(ranked);
        OnPropertyChanged(nameof(IsFiltering));
        Perf.Log("palette apply", t);
    }

    static List<PaletteItem> RankRequests(RequestEntry[] all, string query, CancellationToken ct)
    {
        var scored = new List<(PaletteItem Item, int Score)>();
        for (var i = 0; i < all.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            var e = all[i];
            var score = Math.Max(Math.Max(Bonus(Score(query, e.Name)), Score(query, e.Badged)), Score(query, e.Url));
            if (score >= 0) scored.Add((e.Item, e.Pinned ? score + PinnedBonus : score));
        }
        return Rank(scored);
    }

    void Show(List<PaletteItem> items)
    {
        Items = items;
        SelectedRow = null; // re-selecting the first row below scrolls the list back to the top
        if (items.Count == 0) Rows.Clear();
        while (Rows.Count > items.Count) Rows.RemoveAt(Rows.Count - 1);
        for (var i = 0; i < items.Count; i++)
        {
            if (i == Rows.Count) Rows.Add(new PaletteRow { Item = items[i] });
            else Rows[i].Item = items[i];
        }
        Selected = items.Count > 0 ? items[0] : null;
        SelectedRow = Rows.Count > 0 ? Rows[0] : null;
    }

    partial void OnSelectedChanged(PaletteItem? value)
    {
        var index = value is null ? -1 : IndexOf(value);
        SelectedRow = index >= 0 && index < Rows.Count ? Rows[index] : null;
    }

    partial void OnSelectedRowChanged(PaletteRow? value)
    {
        if (value is not null && !ReferenceEquals(value.Item, Selected)) Selected = value.Item;
    }

    RequestEntry[] RequestIndex(WorkspaceViewModel ws) => _requests ??= [.. ws.Workspace.AllItems().OfType<RequestItem>().Select(r =>
    {
        var item = ToItem(r);
        return new RequestEntry(item, r.Name, $"{item.Badge} {r.Name}", r.Url);
    }).Concat(Places(ws))];

    /// <summary>A pinned item's lead over an equally good match.</summary>
    const int PinnedBonus = 5;

    /// <summary>
    /// The hosts, database connections, message brokers and playbooks: after the requests, matched by name, kind and address. Pinned
    /// ones (and favourite hosts) say so and rank ahead.
    /// </summary>
    static IEnumerable<RequestEntry> Places(WorkspaceViewModel ws)
    {
        var pins = ws.Pins;
        static string Where(string pane, bool pinned) => pinned ? $"Pinned · {pane}" : pane;
        foreach (var h in ws.Hosts.Hosts)
        {
            var badge = h.Protocols.Ssh ? "SSH" : "RDP";
            var favorite = ws.Hosts.IsFavorite(h);
            yield return new RequestEntry(new PaletteItem(h.Name, Where(h.Group?.DisplayPath is { Length: > 0 } folder ? $"Hosts › {folder}" : "Hosts", favorite), badge, h.Summary, null, h),
                h.Name, $"{badge} {h.Name}", h.Summary, favorite);
        }
        foreach (var c in ws.Databases.Connections)
        {
            var pinned = pins.IsPinned(Pins.Connection(c.Id));
            yield return new RequestEntry(new PaletteItem(c.Name, Where("Databases", pinned), "SQL", c.Summary, null, c), c.Name, $"SQL {c.Name}", c.Summary, pinned);
        }
        foreach (var b in ws.Brokers.Brokers)
        {
            var pinned = pins.IsPinned(Pins.Broker(b.Id));
            yield return new RequestEntry(new PaletteItem(b.Name, Where("Message brokers", pinned), "MQ", b.Summary, null, b), b.Name, $"MQ {b.Name}", b.ApiUrl, pinned);
        }
        foreach (var c in ws.Proxmox.Connections)
            yield return new RequestEntry(new PaletteItem(c.Name, "Proxmox VE", "PVE", c.Summary, null, c), c.Name, $"PVE {c.Name}", c.Url, false);
        foreach (var g in ws.Proxmox.GuestRows())
        {
            var badge = g.IsTemplate ? "TPL" : g.IsContainer ? "CT" : "VM";
            yield return new RequestEntry(new PaletteItem(g.Name, $"Proxmox › {g.Session!.Connection.Name} › {g.Resource?.Node}", badge, $"{g.VmId} · {g.Status}", null, g),
                g.Name, $"{badge} {g.Name}", $"{g.VmId} {g.Tags}", false);
        }
        foreach (var f in ws.Ansible.Files.Where(f => f.Kind == Core.Storage.AnsibleFileKind.Playbook))
        {
            var pinned = pins.IsPinned(Pins.Playbook(f.Path));
            yield return new RequestEntry(new PaletteItem(f.Name, Where("Ansible", pinned), "YML", "ansible/" + f.Path, null, f), f.Name, $"YML {f.Name}", f.Path, pinned);
        }
    }

    static List<PaletteItem> Rank(IEnumerable<(PaletteItem Item, int Score)> scored) =>
        [.. scored.Where(s => s.Score >= 0).OrderByDescending(s => s.Score).Take(MaxResults).Select(s => s.Item)];

    /// <summary>Empty query: pinned items (and favourite hosts) first, then open tabs (most recent first), then everything in tree order.</summary>
    List<PaletteItem> Requests()
    {
        if (main.Workspace is not { } ws) return [];
        var all = RequestIndex(ws);
        var open = main.RecentTabs.Select(t => t.Item).OfType<RequestItem>().ToHashSet();
        var pinned = all.Where(e => e.Pinned).Select(e => e.Item);
        var first = main.RecentTabs.Select(t => t.Item).OfType<RequestItem>().Distinct()
            .Select(r => Array.FindIndex(all, e => e.Item.Payload == r)).Where(i => i >= 0).Select(i => all[i].Item);
        return [.. pinned.Concat(first).Concat(all.Where(e => !e.Pinned && (e.Item.Payload is not RequestItem r || !open.Contains(r))).Select(e => e.Item)).Take(MaxResults)];
    }

    static PaletteItem ToItem(RequestItem r) => new(r.Name, string.Join(" / ", r.Chain().SkipLast(1).Select(i => i.Name)),
        Badge(r.Kind, r.Method), r.Url, null, r);

    List<PaletteItem> Commands(string query)
    {
        var commands = main.Commands.Where(c => c is { IsSeparator: false, InPalette: true } && c.IsVisible?.Invoke() != false)
            .SelectMany(c => c.Items is { } items ? items() : [c])
            .Where(c => c.Command is not null);
        var recent = AppSettings.Current?.RecentCommands ?? [];
        return Rank(commands.Select(c =>
        {
            // Empty query: recently run commands first (most recent on top), then the registry order.
            // With a query: recency only breaks ties between equally good matches.
            var age = recent.IndexOf(c.Path);
            var recency = age < 0 ? 0 : MaxRecentCommands - age;
            var item = new PaletteItem(c.Title, age < 0 ? c.Menu.Replace("/", " › ") : $"Recent · {c.Menu.Replace("/", " › ")}", "", c.Gesture, c.Icon, c);
            var score = query.Length == 0 ? 0 : Math.Max(Bonus(Score(query, c.Title)), Score(query, $"{c.Menu} {c.Title}"));
            return (item, score < 0 ? score : score * (MaxRecentCommands + 1) + recency);
        }));
    }

    List<PaletteItem> Environments(string query)
    {
        if (main.Workspace is not { } ws) return [];
        return Rank(ws.EnvironmentOptions.Select(e => (
            new PaletteItem(e.Display, ws.CollectionNameOf(e) is { Length: > 0 } c ? $"{e.Variables.Count} variable(s) · only {c}" : $"{e.Variables.Count} variable(s)", "", e == ws.SelectedEnvironment ? "active" : "", "Globe24", e),
            Score(query, e.Name))));
    }

    List<PaletteItem> Collections(string query)
    {
        if (main.Workspace is not { } ws) return [];
        var sidebar = ws.Sidebar;
        var active = sidebar.ActiveFolder;
        return Rank(ws.Workspace.Collections
            .Select(c => (new PaletteItem(c.Name, SidebarViewModel.RequestsText(SidebarViewModel.CountRequests(c)), "", c == active ? "active" : "", "Album24", c),
                Score(query, c.Name)))
            .Append((new PaletteItem("All collections", "Show every collection in the sidebar", "", sidebar.ShowAll ? "active" : "", "Album24",
                SidebarViewModel.AllCollections), Score(query, "All collections"))));
    }

    /// <summary>Method badge text: "WS", "GQL", "gRPC", "SSE", "SIO", else the HTTP method ("DEL" for DELETE).</summary>
    public static string Badge(RequestKind kind, string method) => kind switch
    {
        RequestKind.WebSocket => "WS",
        RequestKind.GraphQL => "GQL",
        RequestKind.Grpc => "gRPC",
        RequestKind.Sse => "SSE",
        RequestKind.SocketIo => "SIO",
        RequestKind.Mqtt => "MQTT",
        _ => method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ? "DEL" : method.ToUpperInvariant(),
    };

    static int Score(string query, string text) => FuzzyMatch.Score(query, text);

    /// <summary>A match on the name alone ranks above one that needed the method or path.</summary>
    static int Bonus(int score) => score < 0 ? score : score + 10;

    /// <summary>Enter: open / run / switch. <paramref name="alternate"/> (Ctrl+Enter) also sends an opened request.</summary>
    public void Accept(bool alternate)
    {
        if (Selected is not { } item) return;
        IsOpen = false;
        // After the overlay closed and focus went back, so dialogs and editors take focus normally.
        Ui.Post(() =>
        {
            switch (item.Payload)
            {
                case RequestItem r when main.Workspace is { } ws:
                    ws.Open(r);
                    if (alternate) (ws.SelectedTab as RequestTabViewModel)?.ExecutePrimary();
                    break;
                case Core.Ssh.HostModel h when main.Workspace is { } ws:
                    _ = ws.Hosts.OpenHostAsync(h);
                    break;
                case Core.Sql.DbConnectionModel c when main.Workspace is { } ws:
                    ws.OpenSqlQuery(c, c.Database, null);
                    break;
                case Core.Brokers.BrokerModel b when main.Workspace is { } ws:
                    ws.OpenBroker(b);
                    break;
                case Core.Proxmox.PveConnection c when main.Workspace is { } ws:
                    if (main.IsPanelVisible?.Invoke(MainViewModel.ProxmoxPanel) != true) main.TogglePanelCommand.Execute(MainViewModel.ProxmoxPanel);
                    ws.Proxmox.Reveal(c);
                    break;
                case PveRow g when main.Workspace is { } ws:
                    _ = ws.Proxmox.ActivateCommand.ExecuteAsync(g);
                    break;
                case Core.Storage.AnsibleFile { Kind: Core.Storage.AnsibleFileKind.Playbook } f when main.Workspace is { } ws:
                    _ = ws.OpenAnsiblePlaybookAsync(f.Path);
                    break;
                case ShellCommand { Command: { } command } c when command.CanExecute(c.Parameter):
                    Remember(c);
                    command.Execute(c.Parameter);
                    break;
                case EnvironmentModel env when main.Workspace is { } ws:
                    ws.SelectedEnvironment = env;
                    break;
                case Folder { Parent: null } collection when main.Workspace is { } ws:
                    ws.Sidebar.SelectCollection(collection);
                    break;
                case var one when one == ForTheOne.Payload:
                    _ = Ui.AlertAsync("For the one ♥", "All of this was made for one person.\nIf you found this, it's you.");
                    break;
                case var all when all == SidebarViewModel.AllCollections && main.Workspace is { } ws:
                    ws.Sidebar.SelectCollection(null);
                    break;
            }
        }, UiPriority.Input);
    }

    /// <summary>
    /// <paramref name="command"/>'s command, recording each run in the recent list: menus and key bindings use this, so commands
    /// run from anywhere show up first in the palette.
    /// </summary>
    public static ICommand Tracked(ShellCommand command) => new TrackedCommand(command);

    sealed class TrackedCommand(ShellCommand c) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => c.Command!.CanExecuteChanged += value;
            remove => c.Command!.CanExecuteChanged -= value;
        }

        public bool CanExecute(object? parameter) => c.Command!.CanExecute(parameter);

        public void Execute(object? parameter)
        {
            Remember(c);
            c.Command!.Execute(parameter);
        }
    }

    static void Remember(ShellCommand command)
    {
        if (AppSettings.Current is not { } settings) return;
        var recent = settings.RecentCommands;
        if (recent.Count > 0 && recent[0] == command.Path) return; // repeated shortcuts (Ctrl+S, Ctrl+Enter): nothing to save
        recent.Remove(command.Path);
        recent.Insert(0, command.Path);
        if (recent.Count > MaxRecentCommands) recent.RemoveRange(MaxRecentCommands, recent.Count - MaxRecentCommands);
        settings.Save();
    }

    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        var index = Selected is null ? -1 : IndexOf(Selected);
        Selected = Items[Math.Clamp(index + delta, 0, Items.Count - 1)];
    }

    int IndexOf(PaletteItem item)
    {
        for (var i = 0; i < Items.Count; i++) if (ReferenceEquals(Items[i], item)) return i;
        return -1;
    }
}
