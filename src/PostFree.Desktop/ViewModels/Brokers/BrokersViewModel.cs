using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Brokers;
using PostFree.Core.Http;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>A row of the Message brokers pane: a group (folder) or a broker, indented by its depth.</summary>
public sealed partial class BrokerRow(BrokerGroup? group, BrokerModel? broker, int depth, BrokerRow? parent) : ObservableObject
{
    public BrokerGroup? Group { get; } = group;
    public BrokerModel? Broker { get; } = broker;
    public BrokerRow? Parent { get; } = parent;
    public int Depth { get; } = depth;
    public double Indent => Depth * 14;
    public bool IsGroup => Group is not null;
    public string Name => Group?.Name ?? Broker!.Name;
    /// <summary>A broker's host, a group's broker count.</summary>
    public string? Detail { get; init; }
    public string Tip => Broker?.ApiUrl ?? Group!.Name;
    public Guid Id => Group?.Id ?? Broker!.Id;
    /// <summary>The copy at the top of the pane for a pinned broker (it shows in its group too).</summary>
    public bool IsPinnedCopy { get; init; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
}

/// <summary>
/// The workspace's message brokers (<see cref="WorkspaceViewModel.Brokers"/>): the brokers/ files, the Message brokers pane, passwords
/// (local state only) and the broker tabs. File writes run on the pool one at a time; the list is then read again and swapped in on
/// the UI thread, which is also how git pulls and teammates' changes land (as the databases do).
/// </summary>
public sealed partial class BrokersViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    const string PasswordKey = "password";
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;

    public BrokersViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
        owner.Pins.Changed += key => { if (key.StartsWith(Pins.BrokerKind, StringComparison.Ordinal)) ApplyFilter(); };
    }

    public WorkspaceViewModel Owner { get; }
    public BrokerList List { get; private set; } = new();
    public bool IsLoaded { get; private set; }

    /// <summary>The brokers in tree order (every group's, depth-first).</summary>
    [ObservableProperty] public partial IReadOnlyList<BrokerModel> Brokers { get; private set; } = [];
    /// <summary>The pane's rows: groups (open unless collapsed) and brokers, filtered.</summary>
    [ObservableProperty] public partial IReadOnlyList<BrokerRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial BrokerRow? SelectedRow { get; set; }
    /// <summary>The selected broker (null on a group row).</summary>
    [ObservableProperty] public partial BrokerModel? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The list was replaced (UI thread): tabs re-find their broker by id.</summary>
    public event Action? ListChanged;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    Task Track(Task task)
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    /// <summary>Collapsed groups by id (groups start open).</summary>
    readonly HashSet<Guid> _collapsed = [];

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnSelectedRowChanged(BrokerRow? value) => Selected = value?.Broker;

    partial void OnSelectedChanged(BrokerModel? value)
    {
        if (value is not null && SelectedRow?.Broker?.Id != value.Id) SelectedRow = Rows.FirstOrDefault(r => r.Broker?.Id == value.Id);
    }

    /// <summary>
    /// Rebuilds the rows. Without a filter: groups open unless collapsed. With one: the brokers whose name or URL match (or in a
    /// group whose name matches), under their groups shown open.
    /// </summary>
    void ApplyFilter()
    {
        var f = Filter.Trim();
        var keep = SelectedRow?.Id;
        List<BrokerRow> rows = [];
        bool Matches(string? text) => text?.Contains(f, StringComparison.OrdinalIgnoreCase) == true;
        bool Add(BrokerGroup group, BrokerRow? parent, int depth, bool all)
        {
            var any = false;
            foreach (var g in group.Groups)
            {
                var count = Count(g);
                var row = new BrokerRow(g, null, depth, parent) { Detail = count > 0 ? count.ToString(System.Globalization.CultureInfo.CurrentCulture) : null };
                var at = rows.Count;
                rows.Add(row);
                var open = f.Length > 0 || !_collapsed.Contains(g.Id);
                row.IsExpanded = open;
                var under = Add(g, row, depth + 1, all || f.Length > 0 && Matches(g.Name));
                if (!open) rows.RemoveRange(at + 1, rows.Count - at - 1);
                if (f.Length > 0 && !under && !all && !Matches(g.Name)) rows.RemoveRange(at, rows.Count - at);
                else any = true;
            }
            foreach (var b in group.Brokers)
                if (f.Length == 0 || all || Matches(b.Name) || Matches(b.ApiUrl))
                {
                    rows.Add(new BrokerRow(null, b, depth, parent) { Detail = b.Summary });
                    any = true;
                }
            return any;
        }
        if (f.Length == 0) // pinned brokers first, at the top (they stay in their groups too)
            rows.AddRange(Brokers.Where(b => Owner.Pins.IsPinned(Pins.Broker(b.Id))).OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(b => new BrokerRow(null, b, 0, null) { Detail = b.Summary, IsPinnedCopy = true }));
        Add(List.Root, null, 0, false);
        Rows = rows;
        SelectedRow = keep is { } id ? rows.FirstOrDefault(r => r.Id == id) : null;
    }

    static int Count(BrokerGroup g) => g.Brokers.Count + g.Groups.Sum(Count);

    /// <summary>Opens or closes a group row (the chevron, Right / Left); a filter shows every group open.</summary>
    [RelayCommand]
    void Toggle(BrokerRow? row)
    {
        if (row?.Group is not { } g || Filter.Trim().Length > 0) return;
        if (!_collapsed.Remove(g.Id)) _collapsed.Add(g.Id);
        ApplyFilter();
    }

    // ---- Load and write ----

    public Task ReloadAsync() => Track(Locked(() => Task.CompletedTask));

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded) _ = ReloadAsync();
    }

    async Task Locked(Func<Task> write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            BrokerList list;
            try
            {
                await write();
                list = await Task.Run(Owner.Store.LoadBrokers);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
                return;
            }
            List = list;
            IsLoaded = true;
            Brokers = list.Brokers;
            IsEmpty = Brokers.Count == 0 && list.Root.Groups.Count == 0;
            ApplyFilter(); // keeps the selected row by id
            if (list.Notices.Count > 0) Owner.Notice = $"Message brokers: {string.Join(" ", list.Notices)}";
            ListChanged?.Invoke();
            Perf.Log($"brokers load + apply ({list.Brokers.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
        }
        finally { _gate.Release(); }
    }

    /// <summary>A remote change (realtime) to a file under brokers/: put it on disk as given, then re-read.</summary>
    internal bool ApplyRemote(string path, string? content, string? movedTo = null)
    {
        if (!DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = ReloadAsync();
        return true;
    }

    /// <summary>Saves a broker (a copy the dialog edited); a new one goes into <paramref name="group"/>. The password goes to local state only.</summary>
    public Task SaveAsync(BrokerModel broker, string? password, bool passwordChanged, BrokerGroup? group = null)
    {
        if (passwordChanged) SetPassword(broker.Id, password);
        string? dir = null;
        if (broker.Path.Length == 0)
        {
            broker.Seq = NextSeq(group);
            dir = DirOf(group);
        }
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(broker, dir)), $"Save message broker {broker.Name}"));
    }

    /// <summary>The directory a group's brokers live in (brokers/ for null or the root).</summary>
    string DirOf(BrokerGroup? group) => group is null || group == List.Root ? Owner.Store.BrokersPath : group.Path;

    int NextSeq(BrokerGroup? group)
    {
        var g = group ?? List.Root;
        return g.Groups.Select(x => x.Seq).Concat(g.Brokers.Select(b => b.Seq)).DefaultIfEmpty(-1).Max() + 1;
    }

    // ---- Groups: new, rename, delete, move ----

    /// <summary>A group (folder) for brokers: inside the chosen group, else at the top level.</summary>
    [RelayCommand]
    async Task NewGroup(BrokerRow? at)
    {
        var parent = GroupOf(at);
        if (await Ui.InputAsync("New group", "A folder for brokers, such as Production or Staging.", "Group name", "New group", "Create") is not { Length: > 0 } name) return;
        var group = new BrokerGroup { Name = name.Trim(), Seq = NextSeq(parent) };
        var dir = DirOf(parent);
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(group, dir)), $"Add message broker group {group.Name}"));
    }

    /// <summary>A broker in the chosen group (or the group of the chosen broker).</summary>
    [RelayCommand]
    async Task NewIn(BrokerRow? at)
    {
        if (await EditAsync(null, GroupOf(at)) is { } saved) Open(saved);
    }

    /// <summary>The group a row stands for: a group row itself, or a broker's group; null for the top level.</summary>
    BrokerGroup? GroupOf(BrokerRow? row) => row is null ? null : row.Group ?? (row.Broker?.Group is { } g && g != List.Root ? g : null);

    /// <summary>A group's defaults for new brokers made in it: the API URL, the user and the virtual host.</summary>
    [RelayCommand]
    async Task GroupDefaults(BrokerRow? row)
    {
        if (row?.Group is not { } g) return;
        var form = new BrokerFormViewModel($"Defaults for new brokers in {g.Name}", "Save",
            "A broker made in this group (or a group inside it that doesn't set its own) starts with these. Brokers already there don't change.")
        {
            BrokerField.Text("Management API URL", g.DefaultApiUrl ?? "", "http://rabbit.prod:15672 or {{rabbitApi}}", mono: true),
            BrokerField.Text("User", g.DefaultUsername ?? "", "ops"),
            BrokerField.Text("Virtual host", g.DefaultVhost ?? "", "orders"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        static string? N(string s) => s.Trim() is { Length: > 0 } t ? t : null;
        var copy = g.Copy();
        (copy.DefaultApiUrl, copy.DefaultUsername, copy.DefaultVhost) = (N(form.Value("Management API URL")), N(form.Value("User")), N(form.Value("Virtual host")));
        var parentDir = Path.GetDirectoryName(g.Path)!;
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, parentDir)), $"Set defaults of message broker group {g.Name}"));
    }

    [RelayCommand]
    async Task RenameGroup(BrokerRow? row)
    {
        if (row?.Group is not { } g) return;
        if (await Ui.InputAsync("Rename group", "New name:", "Name", g.Name, "Rename") is not { Length: > 0 } name || name.Trim() == g.Name) return;
        var copy = g.Copy();
        copy.Name = name.Trim();
        var parentDir = Path.GetDirectoryName(g.Path)!;
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, parentDir)), $"Rename message broker group {copy.Name}"));
    }

    [RelayCommand]
    async Task DeleteGroup(BrokerRow? row)
    {
        if (row?.Group is not { } g) return;
        var inside = AllBrokers(g).ToList();
        var what = inside.Count switch
        {
            0 => $"Delete the group \"{g.Name}\"?",
            1 => $"Delete the group \"{g.Name}\" and the broker in it from the workspace? The broker itself is not touched.",
            var n => $"Delete the group \"{g.Name}\" and the {n} brokers in it from the workspace? The brokers themselves are not touched.",
        };
        if (!await Ui.ConfirmAsync("Delete group", what, "Delete", danger: true)) return;
        foreach (var b in inside) SetPassword(b.Id, null);
        var path = g.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteBroker(path)), $"Delete message broker group {g.Name}"));
    }

    static IEnumerable<BrokerModel> AllBrokers(BrokerGroup g) => g.Groups.SelectMany(AllBrokers).Concat(g.Brokers);

    /// <summary>Whether <paramref name="row"/> can move into <paramref name="target"/> (null: the top level): not where it is, nor a group into itself.</summary>
    public bool CanMove(BrokerRow row, BrokerGroup? target)
    {
        if (target == List.Root) target = null;
        var current = row.Group is { } own ? own.Parent : row.Broker?.Group;
        if (current == List.Root) current = null;
        if (ReferenceEquals(current, target)) return false;
        if (row.Group is { } self)
            for (var g = target; g is not null; g = g.Parent)
                if (ReferenceEquals(g, self)) return false;
        return true;
    }

    /// <summary>The pane's selected rows (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<BrokerRow> Selection { get; set; } = [];

    /// <summary>What an action on <paramref name="row"/> applies to: the whole selection when the row is part of it, else the row.</summary>
    public IReadOnlyList<BrokerRow> Batch(BrokerRow row) => Selection.Count > 1 && Selection.Contains(row) ? Selection : [row];

    /// <summary>
    /// Drag and drop: brokers and groups onto a group (or a broker in it) move there; onto empty space, to the top level. A row
    /// inside a group that moves too goes with its group.
    /// </summary>
    public Task DropOnto(IReadOnlyList<BrokerRow> dragged, BrokerRow? target) => MoveAsync(dragged, GroupOf(target));

    /// <summary>Whether a drop of <paramref name="dragged"/> on <paramref name="target"/> moves anything (drag feedback).</summary>
    public bool CanDrop(IReadOnlyList<BrokerRow> dragged, BrokerRow? target) => CanMoveAll(dragged, GroupOf(target));

    /// <summary>No group would go into itself, and at least one row changes place.</summary>
    bool CanMoveAll(IReadOnlyList<BrokerRow> rows, BrokerGroup? target)
    {
        if (target == List.Root) target = null;
        foreach (var row in rows)
            if (row.Group is { } self)
                for (var g = target; g is not null; g = g.Parent)
                    if (ReferenceEquals(g, self)) return false;
        return Roots(rows).Any(r => CanMove(r, target));
    }

    /// <summary>The rows not inside another row's group (those go with their group).</summary>
    static IEnumerable<BrokerRow> Roots(IReadOnlyList<BrokerRow> rows)
    {
        var groups = rows.Where(r => r.Group is not null).Select(r => r.Group!).ToHashSet();
        bool Inside(BrokerGroup? g) { for (; g is not null; g = g.Parent) if (groups.Contains(g)) return true; return false; }
        return rows.Where(r => !Inside(r.Group is { } own ? own.Parent : r.Broker?.Group));
    }

    /// <summary>Moves brokers and groups (each with everything in it) into <paramref name="target"/> (null: the top level), one commit.</summary>
    public Task MoveAsync(IReadOnlyList<BrokerRow> rows, BrokerGroup? target) =>
        CanMoveAll(rows, target) ? PlaceAsync(rows, target, null) : Task.CompletedTask;

    /// <summary>
    /// Puts brokers and groups into <paramref name="target"/> (null: the top level), in front of the row <paramref name="before"/>
    /// or after the others (then only those not there already move). Groups stay above brokers; only the files whose place
    /// changed are written.
    /// </summary>
    public Task PlaceAsync(IReadOnlyList<BrokerRow> rows, BrokerGroup? target, Guid? before)
    {
        if (target == List.Root) target = null;
        foreach (var row in rows)
            if (row.Group is { } self)
                for (var g = target; g is not null; g = g.Parent)
                    if (ReferenceEquals(g, self)) return Task.CompletedTask; // never into itself
        var roots = Roots(rows).Where(r => before is not null || CanMove(r, target)).ToList();
        if (roots.Count == 0) return Task.CompletedTask;
        var parent = target ?? List.Root;
        var groups = roots.Where(r => r.Group is not null).Select(r => r.Group!).ToList();
        var brokers = roots.Where(r => r.Broker is not null).Select(r => r.Broker!).DistinctBy(b => b.Id).ToList(); // a pinned copy and its row
        var moved = groups.Select(g => g.Id).Concat(brokers.Select(b => b.Id)).ToHashSet();
        var groupOrder = SeqOrder.Arrange(parent.Groups, groups, g => g.Id, before);
        var brokerOrder = SeqOrder.Arrange(parent.Brokers, brokers, b => b.Id, before);
        var dir = DirOf(target);
        var commit = roots.Count == 1 ? $"Move message broker {roots[0].Name}" : $"Move {roots.Count} message brokers and groups";
        return Track(Locked(() => Task.Run(() =>
        {
            SeqOrder.Renumber(groupOrder, g => g.Id, g => g.Seq, moved, (g, seq) =>
            {
                var copy = g.Copy();
                copy.Seq = seq;
                Owner.Store.Save(copy, dir);
            });
            SeqOrder.Renumber(brokerOrder, b => b.Id, b => b.Seq, moved, (b, seq) =>
            {
                var copy = Clone(b);
                copy.Seq = seq;
                Owner.Store.Save(copy, dir);
            });
        }), commit));
    }

    /// <summary>
    /// A drag ends on <paramref name="target"/>: <paramref name="before"/> places in front of that row (in its group), else into
    /// that group (a broker row: its group); empty space is the top level.
    /// </summary>
    public Task DropOnto(IReadOnlyList<BrokerRow> dragged, BrokerRow? target, bool before) =>
        before && target is not null ? CanPlaceBefore(dragged, target) ? PlaceAsync(dragged, ParentOf(target), target.Id) : Task.CompletedTask
            : DropOnto(dragged, target);

    /// <summary>Whether <paramref name="dragged"/> can go in front of <paramref name="target"/>: not itself, no group into itself.</summary>
    public bool CanPlaceBefore(IReadOnlyList<BrokerRow> dragged, BrokerRow target)
    {
        if (dragged.Any(d => d.Id == target.Id)) return false;
        var into = ParentOf(target);
        foreach (var row in dragged)
            if (row.Group is { } self)
                for (var g = into; g is not null; g = g.Parent)
                    if (ReferenceEquals(g, self)) return false;
        return true;
    }

    /// <summary>The group a row sits in (null: the top level).</summary>
    BrokerGroup? ParentOf(BrokerRow row) => (row.Group is { } g ? g.Parent : row.Broker?.Group) is { } p && p != List.Root ? p : null;

    public Task MoveAsync(BrokerRow row, BrokerGroup? target) => MoveAsync([row], target);
    public Task DropOnto(BrokerRow dragged, BrokerRow? target) => DropOnto([dragged], target);
    public bool CanDrop(BrokerRow dragged, BrokerRow? target) => CanDrop([dragged], target);

    /// <summary>A Move to entry: the rows and where they go (null group: the top level).</summary>
    public sealed record MoveRequest(IReadOnlyList<BrokerRow> Rows, BrokerGroup? Group);

    [RelayCommand] Task MoveTo(MoveRequest? request) => request is null ? Task.CompletedTask : MoveAsync(request.Rows, request.Group);

    /// <summary>Where Move to can send <paramref name="rows"/>: "Top level" and every group ("Production / EU"), minus where they can't go.</summary>
    public IReadOnlyList<(string Label, MoveRequest Request)> MoveTargets(IReadOnlyList<BrokerRow> rows)
    {
        IEnumerable<(BrokerGroup? Group, string Label)> Walk(BrokerGroup g, string prefix) =>
            g.Groups.SelectMany(c => Walk(c, prefix + c.Name + " / ").Prepend((c, prefix + c.Name)));
        return [.. Walk(List.Root, "").Prepend((Group: null, Label: "Top level")).Where(t => CanMoveAll(rows, t.Group)).Select(t => (t.Label, new MoveRequest(rows, t.Group)))];
    }

    public IReadOnlyList<(string Label, MoveRequest Request)> MoveTargets(BrokerRow row) => MoveTargets([row]);

    public static BrokerModel Clone(BrokerModel b)
    {
        var copy = JsonSerializer.Deserialize<BrokerModel>(JsonSerializer.Serialize(b, WorkspaceStore.Json), WorkspaceStore.Json)!;
        (copy.Path, copy.Group) = (b.Path, b.Group);
        return copy;
    }

    // ---- Passwords and targets ----

    public string? Password(BrokerModel b) => Owner.State.CurrentValues(b.Id).GetValueOrDefault(PasswordKey);

    public void SetPassword(Guid id, string? password)
    {
        if (string.IsNullOrEmpty(password)) Owner.State.Remove(id, PasswordKey);
        else Owner.State.Set(id, PasswordKey, password, secret: true);
        Owner.SaveState();
    }

    /// <summary>The broker as it is reached now: the active environment's variables, the password (UI thread).</summary>
    /// <exception cref="ArgumentException">A URL that isn't one.</exception>
    public BrokerTarget Target(BrokerModel b) => BrokerTarget.From(b, Password(b), Owner.Databases.Variables().Resolve, Owner.Workspace.Root);

    // ---- Commands (pane, menus) ----

    [RelayCommand]
    public async Task New()
    {
        if (await EditAsync(null) is { } saved) Open(saved);
    }

    [RelayCommand] Task Edit(BrokerModel? broker) => broker is null ? Task.CompletedTask : EditAsync(broker);

    [RelayCommand]
    public void Open(BrokerModel? broker)
    {
        if (broker is not null) Owner.OpenBroker(broker);
    }

    [RelayCommand]
    async Task Delete(BrokerModel? broker)
    {
        if (broker is null || !await Ui.ConfirmAsync("Delete message broker", $"Delete \"{broker.Name}\" from the workspace? The broker itself is not touched.", "Delete", danger: true)) return;
        SetPassword(broker.Id, null);
        var path = broker.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteBroker(path)), $"Delete message broker {broker.Name}"));
    }

    /// <summary>Export… as a PostFree bundle: the selected brokers and groups (with what is in them); passwords aren't in the files.</summary>
    [RelayCommand]
    Task ExportItems(BrokerRow? row)
    {
        if (row is null) return Task.CompletedTask;
        var batch = Batch(row);
        return Owner.ExportBundleAsync(batch.Count == 1 ? row.Name : "message brokers",
            [.. Roots(batch).Select(r => r.Group?.Path ?? r.Broker!.Path).Distinct(StringComparer.Ordinal)]);
    }

    [RelayCommand] void TogglePin(BrokerModel? broker) { if (broker is not null) Owner.Pins.Toggle(Pins.Broker(broker.Id)); }

    public bool IsPinned(BrokerModel broker) => Owner.Pins.IsPinned(Pins.Broker(broker.Id));

    [RelayCommand] Task CopyApiUrl(BrokerModel? broker) => broker is null ? Task.CompletedTask : Ui.CopyTextAsync(broker.ApiUrl);

    [RelayCommand] Task Refresh() => ReloadAsync();

    /// <summary>New / Edit broker: a form, with Test connection; returns the saved copy, or null when cancelled. A new one goes into <paramref name="group"/>.</summary>
    public async Task<BrokerModel?> EditAsync(BrokerModel? existing, BrokerGroup? group = null)
    {
        // A new broker in a group starts with the group's defaults (the nearest group that sets each).
        var b = existing is null ? new BrokerModel
            {
                Name = "rabbitmq",
                ApiUrl = group?.Nearest(g => g.DefaultApiUrl) ?? "http://localhost:15672",
                Username = group?.Nearest(g => g.DefaultUsername) ?? "guest",
                Vhost = group?.Nearest(g => g.DefaultVhost),
            }
            : Clone(existing);
        var hadPassword = existing is not null && Password(existing) is { Length: > 0 };
        var form = new BrokerFormViewModel(existing is null ? "New message broker" : $"Edit {existing.Name}", "Save",
            "RabbitMQ through its management plugin (HTTP API) and, for the live tail, publisher confirms and the firehose, AMQP. "
            + "The settings are a workspace file shared through git; the password stays on this computer.")
        {
            BrokerField.Text("Name", b.Name, "orders-bus"),
            BrokerField.Text("Management API URL", b.ApiUrl, "http://localhost:15672 or {{rabbitApi}}", mono: true),
            BrokerField.Text("AMQP URL", b.AmqpUrl ?? "", "amqp://localhost:5672 (empty: the API host on 5672, or 5671 for https)", mono: true),
            BrokerField.Text("User", b.Username ?? "", "guest"),
            BrokerField.Password("Password", hadPassword ? Placeholder : "", "Kept on this computer only (protected by the OS keyring), never in the workspace files"),
            BrokerField.Text("Virtual host", b.Vhost ?? "", "Lists start on this virtual host (empty: all)"),
            BrokerField.Text("CA certificate", b.CaCertificate ?? "", "PEM file to trust (absolute, or relative to the workspace)", mono: true),
            BrokerField.Check("Accept any TLS certificate", b.TlsSkipVerify, "For a lab broker with a self-signed certificate only"),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Give the broker a name." : null;
        form.Test = async f =>
        {
            var model = Apply(Clone(b), f);
            var password = f.Value("Password") is var p && p == Placeholder ? existing is null ? null : Password(existing) : p;
            using var api = new RabbitApi(BrokerTarget.From(model, password, Owner.Databases.Variables().Resolve, Owner.Workspace.Root));
            var who = await api.WhoAmIAsync(CancellationToken.None);
            using var overview = await api.OverviewAsync(CancellationToken.None);
            var r = overview.RootElement;
            return $"Connected as {who} to RabbitMQ {RabbitTables.Get(r, "rabbitmq_version")} (Erlang {RabbitTables.Get(r, "erlang_version")}), cluster {RabbitTables.Get(r, "cluster_name")}.";
        };
        if (await Ui.ShowDialogAsync(form) != true) return null;
        Apply(b, form);
        var typed = form.Value("Password");
        await SaveAsync(b, typed, typed != Placeholder, group);
        return List.Find(b.Id);
    }

    /// <summary>Shown in the password box of a broker that has one: left as is, the password doesn't change.</summary>
    const string Placeholder = "••••••••";

    static BrokerModel Apply(BrokerModel b, BrokerFormViewModel f)
    {
        static string? N(string s) => s.Trim() is { Length: > 0 } t ? t : null;
        b.Name = f.Value("Name").Trim();
        b.ApiUrl = f.Value("Management API URL").Trim();
        b.AmqpUrl = N(f.Value("AMQP URL"));
        b.Username = N(f.Value("User"));
        b.Vhost = N(f.Value("Virtual host"));
        b.CaCertificate = N(f.Value("CA certificate"));
        b.TlsSkipVerify = f.Checked("Accept any TLS certificate");
        return b;
    }

    internal void Close() => WeakReferenceMessenger.Default.UnregisterAll(this);
}
