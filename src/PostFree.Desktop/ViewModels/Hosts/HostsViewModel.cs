using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Something a feature does with a host, offered in the Hosts pane's menu (and on double-click, the first that applies). The shell,
/// file browser and remote desktop register theirs with <see cref="HostActions.Register"/>; until one does, its entry isn't shown.
/// </summary>
/// <param name="Run">Called on the UI thread with the workspace and the host; use <see cref="HostsViewModel.Target"/> and
/// <see cref="HostsViewModel.Connections"/> to connect.</param>
public sealed record HostAction(string Id, string Title, string Icon, Func<HostModel, bool> AppliesTo, Func<WorkspaceViewModel, HostModel, Task> Run, int Order = 0);

/// <summary>The registry of <see cref="HostAction"/>s (app-wide; register once at startup).</summary>
public static class HostActions
{
    /// <summary>Well-known ids, in menu order: an SSH shell, an SFTP file browser, a remote desktop session.</summary>
    public const string Terminal = "terminal", Files = "files", RemoteDesktop = "rdp";

    static readonly List<HostAction> Registered = [];

    public static IReadOnlyList<HostAction> All => Registered;

    /// <summary>Adds (or replaces, by id) an action.</summary>
    public static void Register(HostAction action)
    {
        Registered.RemoveAll(a => a.Id == action.Id);
        Registered.Add(action);
        Registered.Sort((a, b) => a.Order.CompareTo(b.Order));
    }

    public static void Unregister(string id) => Registered.RemoveAll(a => a.Id == id);

    public static IEnumerable<HostAction> For(HostModel host) => Registered.Where(a => a.AppliesTo(host));
}

/// <summary>
/// The workspace's remote hosts (<see cref="WorkspaceViewModel.Hosts"/>): the folders and hosts under hosts/, their passwords and
/// passphrases (local state only), favourites and recents (local state), the shared SSH connections (<see cref="Connections"/>) and
/// the running tunnels. File writes run on the pool one at a time; after each the tree is read again and swapped in on the UI
/// thread, which is also how git pulls and teammates' changes land.
/// </summary>
public sealed partial class HostsViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;
    SshConnections? _connections;

    public HostsViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
        RegisterSshActions();
    }

    public WorkspaceViewModel Owner { get; }
    public string Root => Owner.Workspace.Root;
    public HostTree Tree { get; private set; } = new();
    public bool IsLoaded { get; private set; }

    /// <summary>Every host, in tree order (pickers).</summary>
    [ObservableProperty] public partial IReadOnlyList<HostModel> Hosts { get; private set; } = [];
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The tree was replaced (UI thread).</summary>
    public event Action? TreeChanged;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    T Track<T>(T task) where T : Task
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    /// <summary>
    /// The workspace's SSH connections, shared by every feature: one pooled connection per host, jump hosts, keepalive. Unknown and
    /// changed host keys are asked about here (trust on first use, stored in .postfree/known_hosts).
    /// </summary>
    public SshConnections Connections => _connections ??= new SshConnections(KnownHosts.ForWorkspace(Root))
    {
        ConfirmHostKey = q => OnUi(() => ConfirmHostKeyAsync(q)),
        Prompt = p => OnUi(() => Ui.InputAsync(p.HostName, string.IsNullOrWhiteSpace(p.Instruction) ? p.Request : $"{p.Instruction}\n\n{p.Request}", p.Request.TrimEnd(':', ' '), "", "Send", secret: !p.Echo)),
        AskPassphrase = q => OnUi(() => AskPassphraseAsync(q)),
    };

    /// <summary>An encrypted key with no (or a wrong) passphrase: asks, as ssh does. Ticked, it is stored for the host once it opens the key.</summary>
    async Task<SshPassphraseAnswer?> AskPassphraseAsync(SshPassphraseQuestion q)
    {
        var message = q.Retry
            ? $"That passphrase doesn't open {q.KeyPath}. Try again."
            : $"{q.HostName} signs in with {q.KeyPath}, which is encrypted. Enter its passphrase.";
        if (await Ui.InputWithOptionAsync($"Unlock {Path.GetFileName(q.KeyPath)}", message, "Key passphrase", "Remember it on this computer (for this host)", "Unlock", secret: true)
            is not ({ } passphrase, var remember)) return null;
        return new SshPassphraseAnswer(passphrase, remember && Tree.Find(q.HostId) is not null ? () => Ui.Post(() => SetSecret(q.HostId, PassphraseKey, passphrase)) : null);
    }

    static Task<T> OnUi<T>(Func<Task<T>> ask)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui.Post(async () =>
        {
            try { done.SetResult(await ask()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task;
    }

    static Task<bool> ConfirmHostKeyAsync(HostKeyQuestion q) => q.Status == HostKeyStatus.Changed
        ? Ui.ConfirmAsync("Host key changed",
            $"WARNING: the host key of {q.HostName} ({q.Key.Host}:{q.Key.Port}) is not the one trusted before. Someone may be intercepting the connection, " +
            $"or the server was reinstalled.\n\nNew {q.Key.KeyType} key:\n{q.Key.Fingerprint}\n\nConnect only if you know why it changed.",
            "Trust the new key", "Cancel", danger: true)
        : Ui.ConfirmAsync("Unknown host",
            $"The authenticity of {q.HostName} ({q.Key.Host}:{q.Key.Port}) can't be established.\n\n{q.Key.KeyType} key fingerprint:\n{q.Key.Fingerprint}\n\n" +
            "Trust it and connect? It is remembered on this computer.", "Trust and connect");

    // ---- Load ----

    /// <summary>Reads hosts/ on the pool and swaps the tree in.</summary>
    public Task ReloadAsync() => Track(Locked(() => Task.CompletedTask));

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded) _ = ReloadAsync();
    }

    /// <summary>Runs <paramref name="write"/> on the pool under the gate, then re-reads the tree; file errors become an alert.</summary>
    async Task Locked(Func<Task> write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            HostTree tree;
            try
            {
                await write();
                tree = await Task.Run(Owner.Store.LoadHosts);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                _ = Ui.AlertAsync("PostFree", ex.Message);
                return;
            }
            Apply(tree);
            Perf.Log($"hosts load + apply ({Hosts.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
        }
        finally { _gate.Release(); }
    }

    void Apply(HostTree tree)
    {
        Tree = tree;
        IsLoaded = true;
        Hosts = [.. tree.AllHosts()];
        IsEmpty = Hosts.Count == 0 && !tree.AllGroups().Any();
        if (tree.Notices.Count > 0) Owner.Notice = $"Hosts: {string.Join(" ", tree.Notices)}";
        LoadLocalMarks();
        _pills.Clear(); // a label's colour may have changed
        RebuildChips();
        RebuildRows();
        TreeChanged?.Invoke();
        // New hosts and changed addresses; the others keep their recent result. A step of its own: it reads every address.
        Ui.Post(() => { if (IsPaneShown || IsTableShown) CheckReachability(); });
    }

    /// <summary>A remote change (realtime) to a file under hosts/: put it on disk as given, then re-read.</summary>
    internal bool ApplyRemote(string path, string? content, string? movedTo = null)
    {
        if (!DatabasesViewModel.ApplyRemoteFile(path, content, movedTo)) return false;
        _ = ReloadAsync();
        return true;
    }

    // ---- Writes ----

    /// <summary>The directory a folder's hosts live in (the top level for null).</summary>
    public string DirOf(HostGroup? group) => group is null || group.Path.Length == 0 ? Owner.Store.HostsPath : group.Path;

    /// <summary>Null for the top level (the root is the only folder without a parent), so a stale node from an older tree still compares.</summary>
    static HostGroup? Real(HostGroup? group) => group?.Parent is null ? null : group;

    int NextSeq(HostGroup? parent)
    {
        var g = parent ?? Tree.Root;
        return g.Groups.Select(x => x.Seq).Concat(g.Hosts.Select(h => h.Seq)).DefaultIfEmpty(-1).Max() + 1;
    }

    /// <summary>Asks for a name and adds a folder; its id, or null when cancelled.</summary>
    public async Task<Guid?> NewGroupAsync(HostGroup? parent)
    {
        if (await Ui.InputAsync("New folder", "A folder for hosts, such as Production or Customer A.", "Folder name", "New folder", "Create") is not { Length: > 0 } name) return null;
        var dir = DirOf(parent);
        var group = new HostGroup { Name = name.Trim(), Seq = NextSeq(parent) };
        await Track(Locked(() => Task.Run(() => Owner.Store.Save(group, dir)), $"Add host folder {name}"));
        return group.Id;
    }

    /// <summary>Saves a host (a copy the dialog edited) into <paramref name="group"/>; secrets go to local state only.</summary>
    public Task SaveHostAsync(HostModel host, HostGroup? group, string? password, bool passwordChanged, string? passphrase, bool passphraseChanged)
    {
        if (passwordChanged) SetSecret(host.Id, PasswordKey, password);
        if (passphraseChanged) SetSecret(host.Id, PassphraseKey, passphrase);
        if (host.Path.Length == 0 || Path.GetDirectoryName(host.Path) != DirOf(group)) host.Seq = NextSeq(group);
        var dir = DirOf(group);
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(host, dir)), $"Save host {host.Name}"));
    }

    /// <summary>Runs <paramref name="write"/> (file writes through the store) on the pool with the other host writes, then reads the tree again and commits.</summary>
    public Task WriteAsync(Action write, string commit) => Track(Locked(() => Task.Run(write), commit));

    /// <summary>Changes several hosts at once (bulk labels, environment, sign-in) in one write and one commit.</summary>
    public Task UpdateHostsAsync(IReadOnlyList<HostModel> hosts, Action<HostModel> change, string commit)
    {
        if (hosts.Count == 0) return Task.CompletedTask;
        return Track(Locked(() => Task.Run(() => // on the pool too: a copy per host adds up with thousands selected
        {
            var copies = hosts.Select(Clone).ToList();
            foreach (var c in copies) change(c);
            Owner.Store.WriteBatched(() =>
            {
                foreach (var c in copies) Owner.Store.Save(c, Path.GetDirectoryName(c.Path)!);
            });
        }), commit));
    }

    public async Task RenameAsync(HostNode node)
    {
        var current = node.Group?.Name ?? node.Host?.Name;
        if (current is null || node.Kind == HostNodeKind.Section) return;
        if (await Ui.InputAsync("Rename", "New name:", "Name", current, "Rename") is not { Length: > 0 } name || name.Trim() == current) return;
        name = name.Trim();
        if (node.Group is { } g)
        {
            var copy = g.Copy();
            copy.Name = name;
            var parent = Path.GetDirectoryName(g.Path)!;
            await Track(Locked(() => Task.Run(() => Owner.Store.Save(copy, parent)), $"Rename host folder {name}"));
        }
        else if (node.Host is { } h)
        {
            if (Hosts.Any(o => o.Id != h.Id && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                _ = Ui.AlertAsync("Rename", $"Another host is called {name}.");
                return;
            }
            await UpdateHostsAsync([h], c => c.Name = name, $"Rename host {name}");
        }
    }

    /// <summary>Deletes hosts and folders (asks first, naming the hosts that jump through them); a deleted host's secrets and local marks go too.</summary>
    public async Task DeleteAsync(IReadOnlyList<HostNode> nodes)
    {
        var (hosts, groups) = Outermost(nodes);
        if (hosts.Count + groups.Count == 0) return;
        var what = (hosts.Count, groups.Count) switch
        {
            (0, 1) => $"the folder \"{groups[0].Name}\" and every host in it",
            (1, 0) => $"\"{hosts[0].Name}\"",
            _ => $"{hosts.Count + groups.Count} items",
        };
        List<HostModel> gone = [.. hosts.Concat(groups.SelectMany(AllIn))];
        var ids = gone.Select(h => h.Id).ToHashSet();
        var jumpers = Hosts.Where(h => !ids.Contains(h.Id) && h.JumpHosts.Any(ids.Contains)).Select(h => h.Name).ToList();
        var warning = jumpers.Count == 0 ? "" : $"\n\n{string.Join(", ", jumpers.Take(5))}{(jumpers.Count > 5 ? ", …" : "")} {(jumpers.Count == 1 ? "jumps" : "jump")} through this and won't connect until that is changed.";
        warning += FoldersJumpingThrough(ids, groups);
        if (!await Ui.ConfirmAsync("Delete", $"Delete {what} from the workspace? The machines themselves are not touched.{warning}", "Delete", danger: true)) return;
        List<string> paths = [.. hosts.Select(h => h.Path).Concat(groups.Select(g => g.Path))];
        foreach (var h in gone)
        {
            foreach (var key in (string[])[PasswordKey, PassphraseKey, RdpPasswordKey, FavoriteKey, LastUsedKey]) Owner.State.Remove(h.Id, key);
            foreach (var t in Tunnels.Where(t => t.Host.Id == h.Id).ToList()) StopTunnel(t);
        }
        Owner.SaveState();
        await Track(Locked(() => Task.Run(() => { foreach (var p in paths) Owner.Store.DeleteHostItem(p); }),
            paths.Count == 1 ? $"Delete {hosts.FirstOrDefault()?.Name ?? groups[0].Name}" : $"Delete {paths.Count} hosts and folders"));
    }

    /// <summary>The hosts and folders of a selection, once each, without what is inside a selected folder (it goes along with the folder).</summary>
    static (List<HostModel> Hosts, List<HostGroup> Groups) Outermost(IReadOnlyList<HostNode> nodes)
    {
        var groups = nodes.Select(n => n.Group).OfType<HostGroup>().DistinctBy(g => g.Id).ToList();
        var ids = groups.Select(g => g.Id).ToHashSet();
        bool Inside(HostGroup? g)
        {
            for (; g is not null; g = g.Parent)
                if (ids.Contains(g.Id)) return true;
            return false;
        }
        return ([.. nodes.Select(n => n.Host).OfType<HostModel>().DistinctBy(h => h.Id).Where(h => !Inside(h.Group))], [.. groups.Where(g => !Inside(g.Parent))]);
    }

    static IEnumerable<HostModel> AllIn(HostGroup g) => g.Hosts.Concat(g.Groups.SelectMany(AllIn));

    /// <summary>A copy of the host next to it ("web1 copy"), opened in the editor.</summary>
    public Task DuplicateAsync(HostModel host) => EditHostAsync(host, Real(host.Group), duplicate: true);

    /// <summary>The New / Edit host dialog; saves when it closes with Save.</summary>
    public async Task EditHostAsync(HostModel? existing, HostGroup? group, bool duplicate = false, bool enableRdp = false)
    {
        var vm = new HostDialogViewModel(this, existing, group, duplicate);
        if (enableRdp) vm.Rdp = true;
        if (await Ui.ShowDialogAsync(vm) != true) return;
        var r = vm.Result();
        if (vm.RdpPasswordChanged) SetSecret(r.Host.Id, RdpPasswordKey, vm.RdpPassword);
        await SaveHostAsync(r.Host, vm.Group, r.Password, r.PasswordChanged, r.Passphrase, r.PassphraseChanged);
    }

    public static HostModel Clone(HostModel h)
    {
        var copy = JsonSerializer.Deserialize<HostModel>(JsonSerializer.Serialize(h, Core.Storage.WorkspaceStore.Json), Core.Storage.WorkspaceStore.Json)!;
        (copy.Path, copy.Group) = (h.Path, h.Group);
        return copy;
    }

    /// <summary>Sets a label's colour slot (1-8) in hosts/labels.json.</summary>
    public Task SetLabelColorAsync(string label, int slot)
    {
        var labels = new HostLabels { Colors = new(Tree.Labels.Colors) { [label] = slot } };
        return Track(Locked(() => Task.Run(() => Owner.Store.Save(labels)), $"Label {label} colour"));
    }

    // ---- Import ----

    /// <summary>Adds the hosts of ~/.ssh/config (or a picked file) that aren't here yet, into a new "Imported" folder.</summary>
    public async Task ImportSshConfigAsync()
    {
        var path = HostImport.SshConfigPath;
        if (!File.Exists(path))
        {
            if (await Ui.PickOpenFileAsync("OpenSSH client config (no ~/.ssh/config here)", "All files|*.*") is not { } picked) return;
            path = picked;
        }
        string text;
        try { text = await Task.Run(() => File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = Ui.AlertAsync("Import hosts", ex.Message);
            return;
        }
        var hosts = HostImport.FromSshConfig(HostImport.ParseSshConfig(text), Hosts);
        await ImportAsync(hosts, "ssh config", path);
    }

    /// <summary>Adds a host for each inventory system or server with an address and no host yet, linked to its item.</summary>
    public async Task ImportInfraAsync()
    {
        if (!Owner.Infra.IsLoaded) await Owner.Infra.LoadAsync();
        var hosts = HostImport.FromInfra(Owner.Infra.Inventory, Hosts);
        await ImportAsync(hosts, "inventory", null);
    }

    async Task ImportAsync(List<HostModel> hosts, string from, string? path)
    {
        if (hosts.Count == 0)
        {
            _ = Ui.AlertAsync("Import hosts", $"Nothing new to import from the {from}{(path is null ? "" : $" ({path})")}.");
            return;
        }
        var folder = new HostGroup { Name = from == "inventory" ? "Inventory" : "SSH config", Seq = NextSeq(null) };
        var existing = Tree.Root.Groups.FirstOrDefault(g => string.Equals(g.Name, folder.Name, StringComparison.OrdinalIgnoreCase));
        await Track(Locked(() => Task.Run(() => Owner.Store.WriteBatched(() =>
        {
            if (existing is null) Owner.Store.Save(folder, Owner.Store.HostsPath);
            var dir = existing?.Path ?? folder.Path;
            var seq = existing is null ? 0 : NextSeq(existing);
            foreach (var h in hosts)
            {
                h.Seq = seq++;
                Owner.Store.Save(h, dir);
            }
        })), $"Import {hosts.Count} hosts from the {from}"));
        Owner.Notice = $"Imported {hosts.Count} host{(hosts.Count == 1 ? "" : "s")} into the {existing?.Name ?? folder.Name} folder.";
    }

    // ---- Secrets, favourites and recents (local state) ----

    internal const string PasswordKey = "password", PassphraseKey = "passphrase", FavoriteKey = "favorite", LastUsedKey = "lastUsed", CollapsedKey = "collapsed";

    /// <summary>Local state of the pane itself (not of one host): which folders are collapsed.</summary>
    static readonly Guid PaneScope = new("6f0e3a52-8a41-4f6e-9d27-2b7c1e5d9a10");

    public string? Password(HostModel h) => Owner.State.CurrentValue(h.Id, PasswordKey);
    public string? Passphrase(HostModel h) => Owner.State.CurrentValue(h.Id, PassphraseKey);

    /// <summary>A host secret in local state (never in the workspace files): <c>password</c>, <c>passphrase</c>, or a feature's own key (RDP).</summary>
    public string? Secret(HostModel h, string key) => Owner.State.CurrentValue(h.Id, key);

    public void SetSecret(Guid id, string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) Owner.State.Remove(id, key);
        else Owner.State.Set(id, key, value, secret: true);
        Owner.SaveState();
    }

    readonly HashSet<Guid> _favorites = [];
    readonly Dictionary<Guid, DateTime> _lastUsed = [];

    void LoadLocalMarks()
    {
        _favorites.Clear();
        _lastUsed.Clear();
        foreach (var h in Hosts)
        {
            if (Owner.State.CurrentValue(h.Id, FavoriteKey) is not null) _favorites.Add(h.Id);
            if (Owner.State.CurrentValue(h.Id, LastUsedKey) is { } at && DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)) _lastUsed[h.Id] = t;
        }
        _collapsed.Clear();
        if (Owner.State.CurrentValue(PaneScope, CollapsedKey) is { } collapsed) _collapsed.UnionWith(collapsed.Split('|'));
    }

    public bool IsFavorite(HostModel h) => _favorites.Contains(h.Id);

    public void SetFavorite(HostModel h, bool favorite)
    {
        if (favorite ? !_favorites.Add(h.Id) : !_favorites.Remove(h.Id)) return;
        if (favorite) Owner.State.Set(h.Id, FavoriteKey, "1");
        else Owner.State.Remove(h.Id, FavoriteKey);
        Owner.SaveState();
        foreach (var n in _nodesByHost.GetValueOrDefault(h.Id) ?? []) n.IsFavorite = favorite;
        RebuildSections();
    }

    /// <summary>The host was just used (connected, a tunnel, an action): it goes to the top of Recent.</summary>
    public void MarkUsed(HostModel h)
    {
        var now = DateTime.UtcNow;
        _lastUsed[h.Id] = now;
        Owner.State.Set(h.Id, LastUsedKey, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        Owner.SaveState();
        RebuildSections();
    }

    /// <summary>How many hosts Recent shows.</summary>
    public const int RecentCount = 5;

    IEnumerable<HostModel> Recent() => Hosts.Where(h => _lastUsed.ContainsKey(h.Id)).OrderByDescending(h => _lastUsed[h.Id]).Take(RecentCount);

    // ---- Connecting ----

    /// <summary>The active environment's variables, as the databases resolve them.</summary>
    Core.Http.VariableContext Variables() => Owner.Databases.Variables();

    /// <summary>The host as it connects now (UI thread: reads the active environment and local state).</summary>
    /// <exception cref="InvalidOperationException">A jump host is missing or the chain loops.</exception>
    public SshTarget Target(HostModel h)
    {
        var vars = Variables();
        return SshTarget.From(h, Tree.Find, x => (Password(x), Passphrase(x)), vars.Resolve, Root);
    }

    /// <summary>Runs a registered action on a host (and marks it used).</summary>
    public async Task RunActionAsync(HostAction action, HostModel host)
    {
        MarkUsed(host);
        try { await action.Run(Owner, host); }
        catch (Exception ex) when (SshConnections.IsConnectError(ex)) { _ = Ui.AlertAsync(action.Title, SshConnections.Describe(ex)); }
    }

    /// <summary>Connects once (not pooled) and says how it went.</summary>
    public async Task TestAsync(HostModel host)
    {
        if (!host.Protocols.Ssh && host.Protocols.Rdp is not null)
        {
            await TestRdpPortAsync(host);
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var version = await Connections.TestAsync(Target(host), cts.Token);
            MarkUsed(host);
            _ = Ui.AlertAsync(host.Name, $"Connected to {host.Summary}\n{version}");
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex)) { _ = Ui.AlertAsync(host.Name, SshConnections.Describe(ex)); }
    }

    // ---- Tunnels ----

    /// <summary>Running (or failed) port forwards, in start order.</summary>
    public ObservableCollection<ActiveTunnel> Tunnels { get; } = [];
    [ObservableProperty] public partial bool HasTunnels { get; private set; }

    public ActiveTunnel? Running(HostModel h, HostTunnel t) => Tunnels.FirstOrDefault(a => a.Host.Id == h.Id && a.Spec.Id == t.Id);

    public async Task StartTunnelAsync(HostModel host, HostTunnel spec)
    {
        if (Running(host, spec) is not null) return;
        var active = new ActiveTunnel(host, spec);
        Tunnels.Add(active);
        HasTunnels = true;
        try
        {
            await RunTunnelAsync(active, Target(host));
            MarkUsed(host);
        }
        catch (Exception ex) when (SshConnections.IsConnectError(ex))
        {
            if (!active.Cancel.IsCancellationRequested) active.Fail(SshConnections.Describe(ex));
        }
    }

    /// <summary>Starts a forward: its handle (disposing it stops it) and the port it listens on. "lost" is called (any thread) when it
    /// ends by itself, "note" when one connection through it fails. Tests replace it.</summary>
    internal Func<SshTarget, HostTunnel, Action<Exception>, Action<Exception>, CancellationToken, Task<(IDisposable Tunnel, int Port)>> OpenTunnel
    {
        get => field ??= async (target, spec, lost, note, ct) =>
        {
            var tunnel = await Connections.StartTunnelAsync(target, spec, ct);
            tunnel.Failed += lost;
            tunnel.ForwardFailed += note;
            if (!tunnel.IsRunning) lost(new IOException("The connection dropped.")); // before the events were heard
            return (tunnel, tunnel.BoundPort);
        };
        set;
    }

    /// <summary>The wait before the first try to reconnect a tunnel; it doubles up to <see cref="MaxReconnectDelay"/>.</summary>
    internal TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
    static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);

    async Task RunTunnelAsync(ActiveTunnel active, SshTarget target)
    {
        IDisposable? tunnel = null;
        Exception? early = null;
        void Lost(Exception ex)
        {
            if (tunnel is null) early = ex; // reported before the start returned
            else _ = ReconnectAsync(active, tunnel, target, ex);
        }
        var (opened, port) = await OpenTunnel(target, active.Spec, ex => Ui.Post(() => Lost(ex)),
            ex => Ui.Post(() => { if (active.Tunnel == tunnel) active.Note(SshConnections.Describe(ex)); }), active.Cancel.Token);
        if (active.Cancel.IsCancellationRequested)
        {
            _ = Task.Run(opened.Dispose);
            return;
        }
        tunnel = opened;
        active.Started(tunnel, port);
        if (early is not null) Lost(early);
    }

    /// <summary>The connection of a running tunnel dropped: tries again until it is back or stopped. A refused sign-in, a dismissed passphrase or a host key ends
    /// it, as trying again would only ask (or lock the account).</summary>
    async Task ReconnectAsync(ActiveTunnel active, IDisposable lost, SshTarget target, Exception why)
    {
        if (active.Tunnel != lost) return; // stopped, or this loss is already handled
        active.Lost();
        await Task.Run(lost.Dispose); // frees the local port
        for (var wait = ReconnectDelay; ; wait = wait * 2 < MaxReconnectDelay ? wait * 2 : MaxReconnectDelay)
        {
            if (active.Cancel.IsCancellationRequested) return;
            active.Reconnecting(SshConnections.Describe(why), wait);
            try
            {
                await Task.Delay(wait, active.Cancel.Token);
                await RunTunnelAsync(active, target);
                return;
            }
            catch (Exception ex) when (SshConnections.IsConnectError(ex))
            {
                if (active.Cancel.IsCancellationRequested) return;
                if (ex is Renci.SshNet.Common.SshAuthenticationException or Renci.SshNet.Common.SshPassPhraseNullOrEmptyException or SshHostKeyException)
                {
                    active.Fail(SshConnections.Describe(ex));
                    return;
                }
                why = ex;
            }
        }
    }

    public void StopTunnel(ActiveTunnel active)
    {
        Tunnels.Remove(active);
        HasTunnels = Tunnels.Count > 0;
        active.Stop();
    }

    /// <summary>The workspace closes: every tunnel and connection, off the UI thread.</summary>
    internal Task CloseAsync()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _probe?.Cancel();
        if (_collapsedChanged) Owner.SaveState();
        var tunnels = Tunnels.ToList();
        Tunnels.Clear();
        foreach (var t in tunnels) t.Cancel.Cancel();
        var connections = _connections;
        // NOTE: at app exit the process may end before this finishes; the OS then closes the sockets (servers see a dropped connection).
        return Task.Run(() =>
        {
            foreach (var t in tunnels) t.Tunnel?.Dispose();
            connections?.Dispose();
        });
    }
}

/// <summary>A tunnel of the Tunnels section: starting, listening, or failed (with why).</summary>
public sealed partial class ActiveTunnel(HostModel host, HostTunnel spec) : ObservableObject
{
    public HostModel Host { get; } = host;
    public HostTunnel Spec { get; } = spec;
    public string Title => $"{Host.Name} · {Spec.Name ?? Spec.Kind.ToString()}";
    internal CancellationTokenSource Cancel { get; } = new();
    /// <summary>The running forward (an <see cref="SshTunnel"/>; disposing it stops it).</summary>
    internal IDisposable? Tunnel { get; private set; }

    [ObservableProperty] public partial string Status { get; private set; } = $"{spec.Summary} · connecting…";
    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial bool IsFailed { get; private set; }

    internal void Started(IDisposable tunnel, int boundPort)
    {
        Tunnel = tunnel;
        (IsRunning, IsFailed) = (true, false);
        var bind = Spec.BindAddress ?? "127.0.0.1";
        Status = Spec.Kind switch
        {
            TunnelKind.Dynamic => $"SOCKS on {bind}:{boundPort}",
            TunnelKind.Local => $"{bind}:{boundPort} → {Spec.TargetHost ?? "127.0.0.1"}:{Spec.TargetPort}",
            _ => $"server {bind}:{boundPort} → {Spec.TargetHost ?? "127.0.0.1"}:{Spec.TargetPort}",
        };
    }

    /// <summary>One connection through it failed; it still listens.</summary>
    internal void Note(string why)
    {
        if (IsRunning) Status = $"{Status.Split(NoteMark)[0]}{NoteMark}last connection failed: {why}";
    }

    const string NoteMark = " · ";

    /// <summary>Its connection dropped: the handle is the caller's to dispose.</summary>
    internal void Lost() => (Tunnel, IsRunning) = (null, false);

    internal void Reconnecting(string why, TimeSpan wait) => Status = $"Connection lost ({why.TrimEnd('.')}). Reconnecting in {Math.Max(1, wait.TotalSeconds):0} s…";

    internal void Fail(string why)
    {
        (IsRunning, IsFailed, Status) = (false, true, why);
        if (Tunnel is { } t) _ = Task.Run(t.Dispose);
        Tunnel = null;
    }

    internal void Stop()
    {
        Cancel.Cancel();
        if (Tunnel is { } t) _ = Task.Run(t.Dispose);
        Tunnel = null;
        IsRunning = false;
    }
}
