using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Proxmox;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The workspace's Proxmox VE connections (<see cref="WorkspaceViewModel.Proxmox"/>): the proxmox/ files (written on the pool one at
/// a time, then read again and swapped in, as the brokers'), secrets in local state, one API client per connection, and the pane.
/// While the pane shows and the app has the focus, every open connection is polled (<c>/cluster/resources</c>, every
/// <see cref="PollSeconds"/>) on the pool; a poll only sets the values of the rows it changed, and rebuilds the row list only when
/// guests or nodes come, go, or are renamed.
/// </summary>
public sealed partial class ProxmoxViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    public const int PollSeconds = 3;
    const int MaxBackoffSeconds = 60;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<Guid, PveSession> _sessions = [];
    /// <summary>Rows by key, so a rebuild keeps each row object (selection, bindings).</summary>
    Dictionary<string, PveRow> _rows = [];
    /// <summary>Keys whose open/closed state differs from the default (everything open but the templates).</summary>
    readonly HashSet<string> _toggled = [];
    Task _tail = Task.CompletedTask;
    IDisposable? _timer;

    public ProxmoxViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }
    public PveList List { get; private set; } = new();
    public bool IsLoaded { get; private set; }

    /// <summary>The connections in tree order.</summary>
    [ObservableProperty] public partial IReadOnlyList<PveConnection> Connections { get; private set; } = [];
    /// <summary>The pane's rows; a rebuild changes only the stretch that differs (a guest that came or went), so the list keeps its containers.</summary>
    public RowList<PveRow> Rows { get; } = [];
    [ObservableProperty] public partial PveRow? SelectedRow { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The pane's selected rows (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<PveRow> Selection { get; set; } = [];

    /// <summary>What an action on <paramref name="row"/> applies to: the selection's guests when the row is part of it, else the row.</summary>
    public IReadOnlyList<PveRow> Batch(PveRow row) => Selection.Count > 1 && Selection.Contains(row) ? [.. Selection.Where(r => r.IsGuest)] : [row];

    /// <summary>Tests: the client for a target (a fake transport).</summary>
    internal Func<PveTarget, PveClient> ClientFactory { get; set; } = t => new PveClient(t);

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    Task Track(Task task)
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    partial void OnFilterChanged(string value) => RebuildRows();

    public PveSession? Session(Guid connectionId) => _sessions.GetValueOrDefault(connectionId);

    /// <summary>Every guest of the connections read so far (quick open).</summary>
    public IEnumerable<PveRow> GuestRows() => _sessions.Values.SelectMany(s => s.GuestRows.Values.OrderBy(r => r.VmId));

    /// <summary>Selects the connection's row (quick open).</summary>
    public void Reveal(PveConnection c) => SelectedRow = Rows.FirstOrDefault(r => r.Key == $"c:{c.Id}");

    /// <summary>The session that holds <paramref name="guest"/> (by node and id).</summary>
    public PveSession? SessionOf(PveGuest guest) =>
        _sessions.Values.FirstOrDefault(s => s.GuestRows.TryGetValue(guest.VmId, out var r) && r.Resource?.Node == guest.Node);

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
            PveList list;
            try
            {
                await write();
                list = await Task.Run(Owner.Store.LoadProxmox);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
                return;
            }
            List = list;
            IsLoaded = true;
            Connections = list.Connections;
            IsEmpty = list.Connections.Count == 0 && list.Root.Groups.Count == 0;
            foreach (var c in list.Connections)
                if (_sessions.TryGetValue(c.Id, out var s)) s.Connection = c;
                else _sessions[c.Id] = new PveSession(c);
            foreach (var gone in _sessions.Keys.Where(id => list.Find(id) is null).ToList())
            {
                _sessions[gone].Client?.Dispose();
                _sessions.Remove(gone);
            }
            RebuildRows();
            if (list.Notices.Count > 0) Owner.Notice = $"Proxmox: {string.Join(" ", list.Notices)}";
            Perf.Log($"proxmox load + apply ({list.Connections.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
        }
        finally { _gate.Release(); }
    }

    /// <summary>A remote change (realtime) to a file under proxmox/: put it on disk as given, then re-read.</summary>
    internal bool ApplyRemote(string path, string? content, string? movedTo = null)
    {
        if (!DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = ReloadAsync();
        return true;
    }

    string DirOf(PveGroup? group) => group is null || group == List.Root ? Owner.Store.ProxmoxPath : group.Path;

    int NextSeq(PveGroup? group)
    {
        var g = group ?? List.Root;
        return g.Groups.Select(x => x.Seq).Concat(g.Connections.Select(c => c.Seq)).DefaultIfEmpty(-1).Max() + 1;
    }

    /// <summary>Saves a connection (a copy the dialog edited); a new one goes into <paramref name="group"/>.</summary>
    public Task SaveAsync(PveConnection connection, PveGroup? group = null)
    {
        string? dir = null;
        if (connection.Path.Length == 0)
        {
            connection.Seq = NextSeq(group);
            dir = DirOf(group);
        }
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(connection, dir)), $"Save Proxmox connection {connection.Name}"));
    }

    public static PveConnection Clone(PveConnection c)
    {
        var copy = JsonSerializer.Deserialize<PveConnection>(JsonSerializer.Serialize(c, WorkspaceStore.Json), WorkspaceStore.Json)!;
        (copy.Path, copy.Group) = (c.Path, c.Group);
        return copy;
    }

    PveGroup? GroupOf(PveRow? row) => row?.Group ?? (row?.Session?.Connection.Group is { } g && g != List.Root ? g : null);

    [RelayCommand]
    async Task NewGroup(PveRow? at)
    {
        var parent = GroupOf(at);
        if (await Ui.InputAsync("New group", "A folder for Proxmox connections, such as Lab or Customer A.", "Group name", "New group", "Create") is not { Length: > 0 } name) return;
        var group = new PveGroup { Name = name.Trim(), Seq = NextSeq(parent) };
        var dir = DirOf(parent);
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(group, dir)), $"Add Proxmox group {group.Name}"));
    }

    [RelayCommand]
    async Task RenameGroup(PveRow? row)
    {
        if (row?.Group is not { } g) return;
        if (await Ui.InputAsync("Rename group", "New name:", "Name", g.Name, "Rename") is not { Length: > 0 } name || name.Trim() == g.Name) return;
        var copy = g.Copy();
        copy.Name = name.Trim();
        var parentDir = Path.GetDirectoryName(g.Path)!;
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, parentDir)), $"Rename Proxmox group {copy.Name}"));
    }

    [RelayCommand]
    async Task DeleteGroup(PveRow? row)
    {
        if (row?.Group is not { } g) return;
        var inside = All(g).ToList();
        var what = inside.Count == 0 ? $"Delete the group \"{g.Name}\"?"
            : $"Delete the group \"{g.Name}\" and the {inside.Count} connection(s) in it from the workspace? The servers themselves are not touched.";
        if (!await Ui.ConfirmAsync("Delete group", what, "Delete", danger: true)) return;
        foreach (var c in inside) ForgetSecrets(c.Id);
        var path = g.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteProxmox(path)), $"Delete Proxmox group {g.Name}"));
    }

    static IEnumerable<PveConnection> All(PveGroup g) => g.Groups.SelectMany(All).Concat(g.Connections);

    /// <summary>A Move to entry: the connection or group and where it goes (null: the top level).</summary>
    public sealed record MoveRequest(PveRow Row, PveGroup? Group);

    /// <summary>Where Move to can send <paramref name="row"/>: "Top level" and every group, minus where it is and (a group) itself and its own groups.</summary>
    public IReadOnlyList<(string Label, MoveRequest Request)> MoveTargets(PveRow row)
    {
        if (row is not { IsGroup: true } and not { IsConnection: true }) return [];
        var current = row.Group?.Parent ?? row.Session?.Connection.Group;
        if (current == List.Root) current = null;
        bool Inside(PveGroup? g) { for (; g is not null; g = g.Parent) if (ReferenceEquals(g, row.Group)) return true; return false; }
        IEnumerable<(PveGroup? Group, string Label)> Walk(PveGroup g, string prefix) =>
            g.Groups.SelectMany(c => Walk(c, prefix + c.Name + " / ").Prepend((c, prefix + c.Name)));
        return [.. Walk(List.Root, "").Prepend((Group: null, Label: "Top level"))
            .Where(t => !ReferenceEquals(t.Group, current) && !Inside(t.Group)).Select(t => (t.Label, new MoveRequest(row, t.Group)))];
    }

    [RelayCommand]
    Task MoveTo(MoveRequest? request)
    {
        if (request is null) return Task.CompletedTask;
        var dir = DirOf(request.Group);
        var seq = NextSeq(request.Group);
        if (request.Row.Group is { } g)
        {
            var copy = g.Copy();
            copy.Seq = seq;
            return Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, dir)), $"Move Proxmox group {g.Name}"));
        }
        if (request.Row.Session?.Connection is not { } c) return Task.CompletedTask;
        var moved = Clone(c);
        moved.Seq = seq;
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(moved, dir)), $"Move Proxmox connection {c.Name}"));
    }

    [RelayCommand]
    async Task DeleteConnection(PveRow? row)
    {
        if (row?.Session?.Connection is not { } c || !row.IsConnection) return;
        if (!await Ui.ConfirmAsync("Delete Proxmox connection", $"Delete \"{c.Name}\" from the workspace? The server itself is not touched.", "Delete", danger: true)) return;
        ForgetSecrets(c.Id);
        var path = c.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteProxmox(path)), $"Delete Proxmox connection {c.Name}"));
    }

    [RelayCommand] Task Reload() => ReloadAsync();

    // ---- Secrets and clients ----

    static string SecretKey(PveConnection c) => c.Auth == PveAuthKind.ApiToken ? PveConnection.TokenSecretKey : PveConnection.PasswordKey;

    /// <summary>The saved password or token secret (local state only).</summary>
    public string? Secret(PveConnection c) => Owner.State.CurrentValue(c.Id, SecretKey(c));

    public void SetSecret(PveConnection c, string? secret)
    {
        Owner.State.Remove(c.Id, PveConnection.PasswordKey);
        Owner.State.Remove(c.Id, PveConnection.TokenSecretKey);
        if (!string.IsNullOrEmpty(secret)) Owner.State.Set(c.Id, SecretKey(c), secret, secret: true);
        Owner.SaveState();
    }

    void ForgetSecrets(Guid id)
    {
        Owner.State.Remove(id, PveConnection.PasswordKey);
        Owner.State.Remove(id, PveConnection.TokenSecretKey);
        Owner.SaveState();
    }

    PveTarget TargetOf(PveConnection c, string? secret) => PveTarget.From(c, secret, Owner.Databases.Variables().Resolve);

    /// <summary>The session's API client as the connection is reached now (UI thread; a new client when the target changed).</summary>
    /// <exception cref="ArgumentException">The URL isn't one, or a token connection has no token id.</exception>
    public PveClient Client(PveSession s)
    {
        var target = TargetOf(s.Connection, s.TypedSecret ?? Secret(s.Connection));
        if (s.Client?.Target != target)
        {
            s.Client?.Dispose();
            s.Client = NewClient(target, s.Connection.Name);
            (s.ApiVersion, s.VersionRead) = (null, false); // another server, or another sign-in: read its version again
        }
        return s.Client;
    }

    PveClient NewClient(PveTarget target, string name)
    {
        var client = ClientFactory(target);
        client.SecondFactor = (factor, _) => SecondFactorAsync(name, factor);
        return client;
    }

    /// <summary>Asks for the second factor on the UI thread (the client calls from the pool); null when cancelled.</summary>
    static Task<string?> SecondFactorAsync(string name, PveSecondFactor factor)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui.Post(async () =>
        {
            try
            {
                var kinds = string.Join(", ", factor.Kinds);
                done.TrySetResult(await Ui.InputAsync($"Sign in · {name}", $"{factor.User} has a second factor ({kinds}). Enter the code from the authenticator app (or recovery:<key>).",
                    "123456", "", "Sign in"));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { done.TrySetResult(null); }
        });
        return done.Task;
    }

    /// <summary>Asks to trust a certificate no system root signs; the connection pins its fingerprint. True when trusted.</summary>
    async Task<bool> TrustAsync(PveConnection c, PveCertificateException ex)
    {
        var message = (ex.Changed ? $"The certificate of {c.Summary} changed since you trusted it. Trust the new one only if you replaced it.\n\n"
            : $"{c.Summary} uses a certificate no trusted authority signed (Proxmox's own self-signed one).\n\n")
            + $"{ex.Subject}\nSHA-256: {ex.Fingerprint}\n\nCompare it with Datacenter > node > System > Certificates (or pvenode cert info) before you trust it.";
        if (!await Ui.ConfirmAsync("Trust certificate", message, "Trust", danger: ex.Changed)) return false;
        var copy = Clone(c);
        copy.Fingerprint = ex.Fingerprint;
        await SaveAsync(copy);
        return true;
    }

    // ---- Rows ----

    PveRow RowFor(string key, PveRowKind kind, Func<PveRow> create, Dictionary<string, PveRow> next)
    {
        if (!_rows.TryGetValue(key, out var row) || row.Kind != kind) row = create();
        next[key] = row;
        return row;
    }

    bool IsOpen(string key, bool byDefault) => byDefault != _toggled.Contains(key);

    /// <summary>Opens or closes a row with children (the chevron, Right / Left); a filter shows everything that matches open.</summary>
    [RelayCommand]
    void Toggle(PveRow? row)
    {
        if (row is null || !row.CanExpand || Filter.Trim().Length > 0) return;
        if (!_toggled.Remove(row.Key)) _toggled.Add(row.Key);
        RebuildRows();
        if (row.IsConnection && row.IsExpanded && row.Session is { IsLoaded: false } s) _ = PollAsync(s);
    }

    /// <summary>
    /// Builds the row list from the groups, connections and each connection's last poll. Rows are reused by key. With a filter:
    /// the guests whose name, id, tags or node match (or the connection's name), under their parents shown open.
    /// </summary>
    void RebuildRows()
    {
        var t0 = Perf.Now;
        var f = Filter.Trim();
        var filtering = f.Length > 0;
        Dictionary<string, PveRow> next = [];
        List<PveRow> rows = [];
        bool Matches(string? text) => text?.Contains(f, StringComparison.OrdinalIgnoreCase) == true;

        bool AddGroup(PveGroup group, PveRow? parent, int depth)
        {
            var any = false;
            foreach (var g in group.Groups)
            {
                var key = $"g:{g.Id}";
                var row = RowFor(key, PveRowKind.Group, () => new PveRow(PveRowKind.Group, key) { Group = g }, next);
                (row.Name, row.Parent, row.Depth, row.Tip) = (g.Name, parent, depth, g.Name);
                row.Detail = All(g).Count() is var n and > 0 ? n.ToString(CultureInfo) : null;
                var at = rows.Count;
                rows.Add(row);
                var open = row.IsExpanded = filtering || IsOpen(key, true);
                var under = AddGroup(g, row, depth + 1);
                if (!open) rows.RemoveRange(at + 1, rows.Count - at - 1);
                if (filtering && !under) rows.RemoveRange(at, rows.Count - at);
                else any = true;
            }
            foreach (var c in group.Connections)
                if (_sessions.TryGetValue(c.Id, out var s) && AddConnection(s, parent, depth)) any = true;
            return any;
        }

        bool AddConnection(PveSession s, PveRow? parent, int depth)
        {
            var c = s.Connection;
            var key = $"c:{c.Id}";
            var row = RowFor(key, PveRowKind.Connection, () => new PveRow(PveRowKind.Connection, key) { Session = s }, next);
            (row.Name, row.Parent, row.Depth) = (c.Name, parent, depth);
            DescribeConnection(row, s);
            var at = rows.Count;
            rows.Add(row);
            var all = filtering && Matches(c.Name);
            var open = row.IsExpanded = filtering || IsOpen(key, true);
            var under = false;
            if (open)
                foreach (var node in s.Nodes)
                    under |= AddNode(s, node, row, depth + 1, all);
            if (filtering && !under && !all) { rows.RemoveRange(at, rows.Count - at); return false; }
            return true;
        }

        bool AddNode(PveSession s, string node, PveRow parent, int depth, bool all)
        {
            var key = $"n:{s.Connection.Id}:{node}";
            var row = RowFor(key, PveRowKind.Node, () => new PveRow(PveRowKind.Node, key) { Session = s, Node = node, Name = node }, next);
            (row.Parent, row.Depth) = (parent, depth);
            DescribeNode(row, s);
            var at = rows.Count;
            rows.Add(row);
            all |= filtering && Matches(node);
            var open = row.IsExpanded = filtering || IsOpen(key, true);
            var guests = s.GuestRows.Values.Where(g => g.Resource?.Node == node).OrderBy(g => g.VmId).ToList();
            var under = false;
            foreach (var (cat, title, pick) in Categories)
            {
                var mine = guests.Where(g => pick(g.Resource!)).Where(g => !filtering || all || Matches(g.Name) || Matches(g.Tags) || Matches(g.VmId.ToString(CultureInfo))).ToList();
                if (mine.Count == 0) continue;
                under = true;
                if (!open) continue;
                var ck = $"k:{s.Connection.Id}:{node}:{cat}";
                var crow = RowFor(ck, PveRowKind.Category, () => new PveRow(PveRowKind.Category, ck) { Session = s, Node = node, Category = cat, Name = title }, next);
                (crow.Parent, crow.Depth, crow.Detail) = (row, depth + 1, mine.Count.ToString(CultureInfo));
                rows.Add(crow);
                var copen = crow.IsExpanded = filtering || IsOpen(ck, cat != "tpl");
                if (!copen) continue;
                foreach (var g in mine)
                {
                    (g.Parent, g.Depth) = (crow, depth + 2);
                    rows.Add(g);
                }
            }
            if (filtering && !under && !all) { rows.RemoveRange(at, rows.Count - at); return false; }
            return true;
        }

        AddGroup(List.Root, null, 0);
        _rows = next;
        var keep = SelectedRow;
        Rows.Update(rows); // rows are reused by key: only the stretch that changed is replaced
        if (keep is not null && !rows.Contains(keep)) SelectedRow = null;
        Perf.Log($"proxmox rows ({rows.Count})", t0);
    }

    static readonly System.Globalization.CultureInfo CultureInfo = System.Globalization.CultureInfo.CurrentCulture;

    static readonly (string Key, string Title, Func<PveResource, bool> Pick)[] Categories =
    [
        ("vm", "Virtual machines", r => r.Type == "qemu" && !r.IsTemplate),
        ("ct", "Containers", r => r.Type == "lxc" && !r.IsTemplate),
        ("tpl", "Templates", r => r.IsTemplate),
    ];

    static void DescribeConnection(PveRow row, PveSession s)
    {
        var c = s.Connection;
        if (s.Error is { } error)
        {
            row.Status = "error";
            row.Detail = s.IsPaused ? "needs you" : "unreachable";
            row.Tip = $"{c.Summary}: {error}";
            return;
        }
        if (!s.IsLoaded)
        {
            row.Status = s.IsPolling ? "connecting" : "";
            row.Detail = null;
            row.Tip = $"{c.User} at {c.Summary}";
            return;
        }
        if (c.IsBackupServer)
        {
            long used = s.Datastores.Sum(x => x.Used ?? 0), total = s.Datastores.Sum(x => x.Total ?? 0);
            row.Status = "online";
            row.Detail = s.Datastores.Length.ToString(CultureInfo);
            row.Tip = $"Proxmox Backup Server · {c.User} at {c.Summary} · {s.Datastores.Length} datastore(s)"
                + (total > 0 ? $" · {PostFree.Core.Brokers.RabbitTables.Size(used)} of {PostFree.Core.Brokers.RabbitTables.Size(total)} used" : "");
            return;
        }
        var guests = s.GuestRows.Values;
        row.Status = "online";
        row.Detail = $"{guests.Count(g => g.IsRunning)}/{guests.Count(g => !g.IsTemplate)}";
        row.Tip = $"{c.User} at {c.Summary} · {guests.Count(g => g.IsRunning)} running of {guests.Count(g => !g.IsTemplate)} guests";
    }

    static void DescribeNode(PveRow row, PveSession s)
    {
        var r = s.Resources.FirstOrDefault(x => x.Type == "node" && x.Node == row.Node);
        row.Status = r?.Status ?? "";
        row.Detail = r?.Status == "online" ? $"{PveGuestValues.Percent(r.Cpu)} · {PveGuestValues.Percent(r.MaxMem is > 0 ? (double?)r.Mem / r.MaxMem : null)}" : r?.Status;
        row.Tip = r is null ? row.Node : $"Node {r.Node} · {r.Status} · CPU {PveGuestValues.Percent(r.Cpu)} of {r.MaxCpu} · memory {PveGuestValues.Gib(r.Mem)}/{PveGuestValues.Gib(r.MaxMem)}"
            + (r.Uptime is > 0 ? $" · up {PveGuestValues.Uptime(r.Uptime.Value)}" : "");
    }

    // ---- Polling ----

    /// <summary>The pane is on screen: polls run (with the app focused); off: they stop.</summary>
    public bool IsPaneShown
    {
        get => _timer is not null;
        set
        {
            if (value == (_timer is not null)) return;
            if (value)
            {
                _timer = Ui.StartTimer(TimeSpan.FromSeconds(1), Tick);
                Tick();
            }
            else
            {
                _timer!.Dispose();
                _timer = null;
            }
        }
    }

    void Tick()
    {
        if (!Ui.IsAppActive || Ui.IsMinimized) return;
        var now = DateTime.UtcNow;
        foreach (var s in _sessions.Values)
            if (!s.IsPolling && !s.IsPaused && now >= s.Due && IsOpen($"c:{s.Connection.Id}", true)) _ = PollAsync(s);
    }

    /// <summary>Connect: clears a failure that stopped the polls (sign-in, certificate) and polls now.</summary>
    [RelayCommand]
    Task Connect(PveRow? row)
    {
        if (row?.Session is not { } s) return Task.CompletedTask;
        (s.IsPaused, s.Error, s.AskedSecret) = (false, null, false);
        return PollAsync(s);
    }

    /// <summary>
    /// Reads <c>/cluster/resources</c> and puts it in the rows. The request and the row values are worked out on the pool; the UI
    /// thread assigns what changed. A sign-in or certificate failure pauses the connection until Connect; a network one backs off.
    /// </summary>
    public async Task PollAsync(PveSession s)
    {
        if (s.IsPolling) return;
        s.IsPolling = true;
        var t0 = Perf.Now;
        try
        {
            if (!s.IsLoaded) Describe(s);
            if (await EnsureSecretAsync(s) is false)
            {
                Fail(s, "No password or token secret: Connect to type it, or Edit the connection.", pause: true);
                return;
            }
            var client = Client(s);
            if (s.Connection.IsBackupServer)
            {
                // A Backup Server has no guests: its datastores make the row's summary; its tab shows the rest.
                s.Datastores = await client.DatastoresAsync(CancellationToken.None);
                Apply(s, Build([]));
                Perf.Log($"proxmox poll {s.Connection.Name} ({s.Datastores.Length} datastores)", t0);
                return;
            }
            var view = await Task.Run(async () => Build(await client.ResourcesAsync(CancellationToken.None).ConfigureAwait(false)));
            Apply(s, view);
            Perf.Log($"proxmox poll {s.Connection.Name} ({view.Guests.Length} guests)", t0);
        }
        catch (PveCertificateException ex)
        {
            Fail(s, ex.Message, pause: true);
            if (await TrustAsync(s.Connection, ex)) (s.IsPaused, s.Error, s.Due) = (false, null, DateTime.UtcNow);
        }
        catch (PveApiException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            Fail(s, $"Sign-in failed: {ex.Message}", pause: true);
        }
        catch (ArgumentException ex) { Fail(s, ex.Message, pause: true); }
        catch (Exception ex) when (IsNetworkError(ex)) { Fail(s, ex.Message, pause: false); }
        finally { s.IsPolling = false; }
    }

    internal static bool IsNetworkError(Exception ex) => ex is HttpRequestException or TaskCanceledException or PveApiException or JsonException or IOException
        or ObjectDisposedException or System.Net.WebSockets.WebSocketException or InvalidOperationException;

    /// <summary>Asks for the password or token secret once when none is saved; false when there is none.</summary>
    async Task<bool> EnsureSecretAsync(PveSession s)
    {
        if (s.TypedSecret is not null || Secret(s.Connection) is { Length: > 0 }) return true;
        if (s.AskedSecret) return false;
        s.AskedSecret = true;
        var c = s.Connection;
        var what = c.Auth == PveAuthKind.ApiToken ? $"the secret of the API token {c.User}!{c.TokenId}" : $"the password of {c.User}";
        if (await Ui.InputWithOptionAsync($"Connect · {c.Name}", $"Enter {what} at {c.Summary}.", "Secret", "Remember it on this computer (never in the workspace files)",
                "Connect", secret: true) is not { Text.Length: > 0 } typed) return false;
        if (typed.Option) SetSecret(c, typed.Text);
        else s.TypedSecret = typed.Text;
        return true;
    }

    void Describe(PveSession s)
    {
        if (_rows.TryGetValue($"c:{s.Connection.Id}", out var row)) DescribeConnection(row, s);
    }

    void Fail(PveSession s, string error, bool pause)
    {
        s.Error = error;
        s.IsPaused = pause;
        s.Failures++;
        s.Due = DateTime.UtcNow.AddSeconds(Math.Min(MaxBackoffSeconds, PollSeconds << Math.Min(s.Failures, 5)));
        Describe(s);
    }

    /// <summary>A poll's result, worked out on the pool.</summary>
    internal sealed record PveView(PveResource[] All, PveGuestValues[] Guests, string Shape, string Labels);

    internal static PveView Build(PveResource[] all)
    {
        var guests = all.Where(r => r.IsGuest && r.VmId is not null).Select(PveGuestValues.From).ToArray();
        var shape = new StringBuilder();
        foreach (var n in all.Where(r => r.Type == "node").Select(r => r.Node).Order(StringComparer.Ordinal)) shape.Append(n).Append('\u001f');
        var labels = new StringBuilder();
        foreach (var g in guests.OrderBy(g => g.Resource.VmId))
        {
            shape.Append(g.Resource.VmId).Append(g.Resource.Node).Append(g.Resource.Type).Append(g.Resource.Template).Append('\u001f');
            labels.Append(g.Name).Append(g.Tags).Append('\u001f');
        }
        return new(all, guests, shape.ToString(), labels.ToString());
    }

    /// <summary>Puts a poll into the session's rows (UI thread): values in place; the list again only when the shape changed.</summary>
    internal void Apply(PveSession s, PveView view)
    {
        var t0 = Perf.Now;
        s.Resources = view.All;
        (s.Error, s.IsPaused, s.Failures, s.Due) = (null, false, 0, DateTime.UtcNow.AddSeconds(PollSeconds));
        var first = !s.IsLoaded;
        s.IsLoaded = true;
        HashSet<int> seen = [];
        foreach (var g in view.Guests)
        {
            var id = g.Resource.VmId!.Value;
            seen.Add(id);
            if (!s.GuestRows.TryGetValue(id, out var row))
                s.GuestRows[id] = row = new PveRow(PveRowKind.Guest, $"v:{s.Connection.Id}:{id}") { Session = s };
            row.Update(g);
        }
        if (s.GuestRows.Count != seen.Count)
            foreach (var gone in s.GuestRows.Keys.Where(k => !seen.Contains(k)).ToList()) s.GuestRows.Remove(gone);
        // Rows sort by id, so a rename or new tags change the list only when a filter may now match differently.
        if (first || view.Shape != s.Shape || Filter.Trim().Length > 0 && view.Labels != s.Labels)
        {
            (s.Shape, s.Labels) = (view.Shape, view.Labels);
            RebuildRows();
        }
        else
        {
            Describe(s);
            foreach (var node in s.Nodes)
                if (_rows.TryGetValue($"n:{s.Connection.Id}:{node}", out var row)) DescribeNode(row, s);
        }
        Polled?.Invoke(s);
        Perf.Log($"proxmox apply ({view.Guests.Length} guests)", t0);
    }

    /// <summary>A session's rows took a poll (UI thread): details tabs refresh their summary from it.</summary>
    public event Action<PveSession>? Polled;

    internal void Close()
    {
        IsPaneShown = false;
        foreach (var s in _sessions.Values) s.Client?.Dispose();
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
