using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;
using PostFree.Core.Vnc;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Guest and node actions: power (one guest or the selection's), tasks with their progress on the row and failures as notifications
/// with the task log, consoles (termproxy, SSH through the node's host, the guest itself over SSH or remote desktop, the graphical
/// console), and the clone, create, migrate and delete dialogs.
/// </summary>
public sealed partial class ProxmoxViewModel
{
    // ---- Tasks ----

    /// <summary>
    /// Runs a Proxmox task: <paramref name="start"/> returns its UPID (or null when the call finished at once), then waits for it with
    /// <paramref name="busy"/> on the row. A failure is a notification; clicking it shows the task's log. True when it worked.
    /// </summary>
    public async Task<bool> RunTaskAsync(PveSession s, PveRow? row, string busy, string what, Func<PveClient, CancellationToken, Task<string?>> start)
    {
        if (row is not null) row.Busy = busy;
        PveClient? client = null;
        try
        {
            client = Client(s);
            var upid = await start(client, CancellationToken.None);
            if (upid is { Length: > 0 } && upid.StartsWith("UPID:", StringComparison.Ordinal))
            {
                var status = await client.WaitForTaskAsync(upid, CancellationToken.None);
                if (!status.Succeeded)
                {
                    var log = client;
                    Ui.Notify($"{what} failed", $"{status.ExitStatus}. Click for the task log.", UiNotice.Error, () => _ = ShowTaskLogAsync(log, upid, what));
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            Ui.Notify($"{what} failed", ex.Message, UiNotice.Error);
            return false;
        }
        finally
        {
            if (row is not null) row.Busy = null;
            _ = PollAsync(s);
        }
    }

    /// <summary>The last lines of a task's log in a dialog.</summary>
    static async Task ShowTaskLogAsync(PveClient client, string upid, string what)
    {
        try
        {
            var lines = await client.TaskLogAsync(upid, 0, CancellationToken.None, 1000);
            await Ui.AlertAsync($"{what}: task log", string.Join('\n', lines.TakeLast(60).Select(l => l.Text)));
        }
        catch (Exception ex) when (IsNetworkError(ex)) { await Ui.AlertAsync(what, ex.Message); }
    }

    // ---- Power ----

    static readonly Dictionary<PvePower, (string Busy, string Title)> PowerText = new()
    {
        [PvePower.Start] = ("Starting…", "Start"),
        [PvePower.Shutdown] = ("Shutting down…", "Shut down"),
        [PvePower.Reboot] = ("Rebooting…", "Reboot"),
        [PvePower.Stop] = ("Stopping…", "Stop"),
        [PvePower.Reset] = ("Resetting…", "Reset"),
        [PvePower.Suspend] = ("Suspending…", "Suspend"),
        [PvePower.Resume] = ("Resuming…", "Resume"),
    };

    /// <summary>A power action on <paramref name="row"/>'s guest, or on every guest of the selection it is part of. Stop and reset ask first.</summary>
    public async Task PowerAsync(PveRow? row, PvePower action)
    {
        if (row is null) return;
        var guests = Batch(row).Where(r => r is { IsGuest: true, IsTemplate: false, Session: not null }).ToList();
        if (guests.Count == 0) return;
        var (busy, title) = PowerText[action];
        if (action is PvePower.Stop or PvePower.Reset)
        {
            var who = guests.Count == 1 ? $"\"{guests[0].Name}\" ({guests[0].VmId})" : $"{guests.Count} guests";
            var how = action == PvePower.Stop ? "pulls the plug: unsaved data in the guest is lost" : "restarts it at once, as the reset button does";
            if (!await Ui.ConfirmAsync($"{title} {who}?", $"{title} {how}. Use Shut down for a clean stop.", title, danger: true)) return;
        }
        await Task.WhenAll(guests.Select(g => RunTaskAsync(g.Session!, g, busy, $"{title} {g.Name}", (c, ct) => c.PowerAsync(g.Guest, action, ct)!)));
    }

    [RelayCommand] Task Start(PveRow? row) => PowerAsync(row, PvePower.Start);
    [RelayCommand] Task Shutdown(PveRow? row) => PowerAsync(row, PvePower.Shutdown);
    [RelayCommand] Task Reboot(PveRow? row) => PowerAsync(row, PvePower.Reboot);
    [RelayCommand] Task Stop(PveRow? row) => PowerAsync(row, PvePower.Stop);
    [RelayCommand] Task Reset(PveRow? row) => PowerAsync(row, PvePower.Reset);
    [RelayCommand] Task Suspend(PveRow? row) => PowerAsync(row, PvePower.Suspend);
    [RelayCommand] Task Resume(PveRow? row) => PowerAsync(row, PvePower.Resume);

    /// <summary>A snapshot of the guest, or of each guest of the selection, under one name.</summary>
    [RelayCommand]
    async Task Snapshot(PveRow? row)
    {
        if (row is null) return;
        var guests = Batch(row).Where(r => r is { IsGuest: true, IsTemplate: false, Session: not null }).ToList();
        if (guests.Count == 0) return;
        var form = new BrokerFormViewModel(guests.Count == 1 ? $"Snapshot of {guests[0].Name}" : $"Snapshot of {guests.Count} guests", "Take snapshot")
        {
            BrokerField.Text("Name", $"pf{DateTime.Now:yyyyMMddHHmm}", "before-upgrade", "Letters, digits, - and _; starts with a letter"),
            BrokerField.Text("Description", "", "Before the upgrade"),
            BrokerField.Check("Include RAM", false, "Virtual machines only: saves the running state too (slower, larger)"),
        };
        form.Validate = f => SnapshotName().IsMatch(f.Value("Name").Trim()) ? null : "A name starts with a letter and has only letters, digits, - and _.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, description, ram) = (form.Value("Name").Trim(), form.Value("Description").Trim(), form.Checked("Include RAM"));
        await Task.WhenAll(guests.Select(g => RunTaskAsync(g.Session!, g, "Taking a snapshot…", $"Snapshot of {g.Name}",
            (c, ct) => c.CreateSnapshotAsync(g.Guest, name, description, ram && g.IsVm, ct)!)));
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{1,39}$")]
    internal static partial System.Text.RegularExpressions.Regex SnapshotName();

    // ---- Open: details, best console ----

    /// <summary>Double-click / Enter: a running guest's best console (graphical for a VM, the console for a container), else its details; a node's details.</summary>
    [RelayCommand]
    async Task Activate(PveRow? row)
    {
        switch (row)
        {
            case { IsGuest: true, IsRunning: true, IsContainer: true }: OpenConsole(row); break;
            case { IsGuest: true, IsRunning: true, IsVm: true }: await OpenGraphicalConsoleAsync(row.Guest); break;
            case { IsGuest: true }: OpenDetails(row); break;
            case { IsNode: true }: OpenDetails(row); break;
            case { IsConnection: true, Session.IsPaused: true }: await Connect(row); break;
            case not null: Toggle(row); break;
        }
    }

    /// <summary>A guest's or node's details tab, or a connection's Datacenter tab (one each).</summary>
    // NOTE: details tabs are not in the session, so they don't come back after a restart. The upgrade is a Capture/Restore pair as
    // the broker tabs have (connection id and vmid or node), restored once the connections are read.
    [RelayCommand]
    public void OpenDetails(PveRow? row)
    {
        if (row?.Session is not { } s) return;
        var id = s.Connection.Id;
        TabViewModel? tab = row switch
        {
            { IsGuest: true } => Owner.Tabs.OfType<PveGuestTabViewModel>().FirstOrDefault(t => t.ConnectionId == id && t.VmId == row.VmId)
                ?? Add(new PveGuestTabViewModel(Owner, id, row.VmId)),
            { IsNode: true, Node: { } node } => Owner.Tabs.OfType<PveNodeTabViewModel>().FirstOrDefault(t => t.ConnectionId == id && t.Node == node)
                ?? Add(new PveNodeTabViewModel(Owner, id, node)),
            { IsConnection: true } when s.Connection.IsBackupServer => Owner.Tabs.OfType<PbsTabViewModel>().FirstOrDefault(t => t.ConnectionId == id) ?? Add(new PbsTabViewModel(Owner, id)),
            { IsConnection: true } => Owner.Tabs.OfType<PveClusterTabViewModel>().FirstOrDefault(t => t.ConnectionId == id) ?? Add(new PveClusterTabViewModel(Owner, id)),
            _ => null,
        };
        if (tab is not null) Owner.SelectedTab = tab;
    }

    /// <summary>The connection's network map (one tab per connection); from a node, with that node selected.</summary>
    [RelayCommand]
    void OpenNetworkMap(PveRow? row)
    {
        if (row?.Session is { Connection.IsBackupServer: false } s) OpenNetworkMap(s.Connection.Id, row.IsNode ? row.Node : null);
    }

    public void OpenNetworkMap(Guid connectionId, string? node)
    {
        var tab = Owner.Tabs.OfType<PveTopologyTabViewModel>().FirstOrDefault(t => t.ConnectionId == connectionId);
        if (tab is null) Owner.Tabs.Add(tab = new PveTopologyTabViewModel(Owner, connectionId));
        if (node is not null) tab.SelectedId = $"n:{node}";
        Owner.SelectedTab = tab;
    }

    TabViewModel Add(TabViewModel tab)
    {
        Owner.Tabs.Add(tab);
        return tab;
    }

    // ---- Consoles ----

    /// <summary>The built-in terminal over termproxy: a container's console, a VM's serial console (it needs a serial0 device), a node's shell.</summary>
    [RelayCommand]
    void OpenConsole(PveRow? row)
    {
        if (row?.Session is not { } s || !row.IsGuest && row.Node is null) return;
        PveClient client;
        try { client = Client(s); }
        catch (ArgumentException ex)
        {
            _ = Ui.AlertAsync("Console", ex.Message);
            return;
        }
        var (target, title) = row.IsGuest
            ? (PveTermTarget.Console(row.Guest), $"{row.Name} · console")
            : (PveTermTarget.NodeShell(row.Node!), $"{row.Node} · shell");
        Owner.OpenTerminal(title, size => client.OpenTerminalAsync(target, size, CancellationToken.None).GetAwaiter().GetResult());
    }

    /// <summary>The SSH host mapped to <paramref name="node"/> in the connection, if it is still in the workspace.</summary>
    public HostModel? NodeHost(PveSession s, string node) =>
        s.Connection.NodeHosts.TryGetValue(node, out var id) ? Owner.Hosts.Tree.Find(id) : null;

    /// <summary>
    /// Through the node's SSH host (the existing SSH terminal): a container's root shell (<c>pct enter</c>), a VM's serial console
    /// (<c>qm terminal</c>, leave with Ctrl+O), or the node's own shell.
    /// </summary>
    [RelayCommand]
    async Task OpenSsh(PveRow? row)
    {
        if (row?.Session is not { } s || (row.IsGuest ? row.Resource?.Node : row.Node) is not { } node) return;
        if (NodeHost(s, node) is not { } host)
        {
            if (await Ui.ConfirmAsync("No SSH host for this node", $"Pick the host to reach node {node} over SSH with in the connection's settings (Remote hosts has it, or add it there first).", "Edit connection…"))
                await Edit(_rows.GetValueOrDefault($"c:{s.Connection.Id}"));
            return;
        }
        if (!row.IsGuest) Owner.Hosts.OpenTerminal(host, null, $"{node} · ssh");
        else if (row.IsContainer) Owner.Hosts.OpenTerminal(host, PveSsh.EnterContainer(row.VmId), $"{row.Name} · pct enter");
        else Owner.Hosts.OpenTerminal(host, PveSsh.VmTerminal(row.VmId), $"{row.Name} · qm terminal");
    }

    /// <summary>SSH to the guest itself: its address from the guest agent (VMs) or Proxmox (containers), as a synced host, in the SSH terminal.</summary>
    [RelayCommand]
    async Task SshToGuest(PveRow? row)
    {
        if (await HostForAsync(row) is { } host) Owner.Hosts.OpenTerminal(host);
    }

    /// <summary>Remote desktop to a Windows guest, through its synced host (RDP enabled there).</summary>
    [RelayCommand]
    async Task RemoteDesktop(PveRow? row)
    {
        if (await HostForAsync(row) is not { } host) return;
        try { await Owner.Hosts.OpenRemoteDesktopAsync(host); }
        catch (InvalidOperationException ex) { _ = Ui.AlertAsync("Remote desktop", ex.Message); }
    }

    /// <summary>Syncs the guest into Hosts and returns its host; null (after saying why) when it has no address.</summary>
    async Task<HostModel?> HostForAsync(PveRow? row)
    {
        if (row is not { IsGuest: true, Session: { } s }) return null;
        if (!row.IsRunning)
        {
            _ = Ui.AlertAsync(row.Name, $"{row.Name} isn't running.");
            return null;
        }
        var found = await SyncHostsAsync(s, [row.Resource!]);
        var marker = Marker(s, row.VmId);
        var host = Owner.Hosts.Tree.AllHosts().FirstOrDefault(h => h.Source == marker);
        if (host is not null && (found > 0 || host.Address != row.Name)) return host;
        _ = Ui.AlertAsync(row.Name, $"{row.Name} has no address Proxmox can see. A virtual machine needs the QEMU guest agent running (qemu-guest-agent installed, and Options > QEMU Guest Agent on).");
        return null;
    }

    /// <summary>
    /// The graphical console (VNC) of a guest in a VNC tab (one per guest): every connect and reconnect asks Proxmox for a fresh
    /// console ticket over the connection's API client, then speaks RFB over the API's websocket.
    /// </summary>
    public Task OpenGraphicalConsoleAsync(PveGuest guest)
    {
        if (SessionOf(guest) is not { } s) return Task.CompletedTask;
        var name = s.GuestRows.GetValueOrDefault(guest.VmId)?.Name ?? $"{guest.VmId}";
        Owner.OpenVnc($"{name} · console", async ct =>
        {
            var e = await Client(s).VncAsync(guest, ct); // the client as the connection is reached now (UI thread)
            return VncTarget.WebSocket(e.WebSocketUri, e.Password, e.Headers, e.ValidateCertificate);
        }, key: $"pve:{s.Connection.Id}:{guest.Node}:{guest.VmId}");
        return Task.CompletedTask;
    }

    [RelayCommand] Task GraphicalConsole(PveRow? row) => row is { IsGuest: true } ? OpenGraphicalConsoleAsync(row.Guest) : Task.CompletedTask;

    /// <summary>Proxmox's own noVNC console page for the guest in the default browser (it signs in there).</summary>
    [RelayCommand]
    async Task OpenInBrowser(PveRow? row)
    {
        if (row is not { IsGuest: true, Session: { } s }) return;
        try
        {
            var g = row.Guest;
            await Ui.OpenUrlAsync($"{Client(s).Target.Url}?console={(g.Kind == PveGuestKind.Qemu ? "kvm" : "lxc")}&novnc=1&vmid={g.VmId}&node={Uri.EscapeDataString(g.Node)}");
        }
        catch (ArgumentException ex) { _ = Ui.AlertAsync("Open in browser", ex.Message); }
    }

    [RelayCommand] Task CopyVmId(PveRow? row) => row is { IsGuest: true } ? Ui.CopyTextAsync(row.VmId.ToString(CultureInfo.InvariantCulture)) : Task.CompletedTask;

    // ---- Clone, template, create, migrate, delete ----

    /// <summary>Clone: a new id (the next free one), name, full or linked (templates), target node and storage.</summary>
    [RelayCommand]
    async Task Clone(PveRow? row)
    {
        if (row is not { IsGuest: true, Session: { } s, Resource: { } r }) return;
        int next;
        string[] storages;
        try
        {
            var client = Client(s);
            next = await client.NextIdAsync(CancellationToken.None);
            storages = [.. (await client.StoragesAsync(r.Node!, CancellationToken.None, r.Type == "lxc" ? "rootdir" : "images")).Select(x => x.Storage)];
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Clone", ex.Message);
            return;
        }
        const string Same = "(same as the source)";
        var form = new BrokerFormViewModel($"Clone {row.Name}", "Clone")
        {
            BrokerField.Text("New id", next.ToString(CultureInfo.InvariantCulture), "9901"),
            BrokerField.Text("Name", $"{row.Name}-clone", "web-02"),
            BrokerField.Choice("Mode", row.IsTemplate ? ["Linked clone", "Full clone"] : ["Full clone"], null,
                row.IsTemplate ? "A linked clone shares the template's disks (fast, small); a full clone copies them" : "Linked clones are made from templates"),
            BrokerField.Choice("Target node", [.. s.Nodes], r.Node),
            BrokerField.Choice("Target storage", [Same, .. storages], Same, "Full clones only"),
        };
        form.Validate = f => int.TryParse(f.Value("New id"), out var id) && id >= 100 ? null : "The id is a number from 100.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var newId = int.Parse(form.Value("New id"), CultureInfo.InvariantCulture);
        var full = form.Value("Mode") == "Full clone";
        var storage = form.Value("Target storage") is var st && st != Same ? st : null;
        var target = form.Value("Target node") is var tn && tn != r.Node ? tn : null;
        await RunTaskAsync(s, row, "Cloning…", $"Clone {row.Name}", (c, ct) => c.CloneAsync(row.Guest, newId, form.Value("Name").Trim(), ct, full, target, storage)!);
    }

    [RelayCommand]
    async Task ConvertToTemplate(PveRow? row)
    {
        if (row is not { IsGuest: true, IsTemplate: false, Session: { } s }) return;
        if (row.IsRunning)
        {
            _ = Ui.AlertAsync("Convert to template", $"Shut {row.Name} down first.");
            return;
        }
        if (!await Ui.ConfirmAsync("Convert to template", $"Turn \"{row.Name}\" ({row.VmId}) into a template? A template can't start; you clone it. This can't be undone.", "Convert", danger: true)) return;
        await RunTaskAsync(s, row, "Converting…", $"Convert {row.Name}", (c, ct) => c.ConvertToTemplateAsync(row.Guest, ct));
    }

    /// <summary>Delete: type the name to confirm; purge also drops it from backup jobs, replication and HA and deletes its unreferenced disks.</summary>
    [RelayCommand]
    async Task DeleteGuest(PveRow? row)
    {
        if (row is not { IsGuest: true, Session: { } s }) return;
        if (row.IsRunning)
        {
            _ = Ui.AlertAsync("Delete", $"Stop {row.Name} first.");
            return;
        }
        var form = new BrokerFormViewModel($"Delete {row.Name}", "Delete",
            $"Deletes {(row.IsContainer ? "container" : row.IsTemplate ? "template" : "virtual machine")} {row.VmId} and its disks on {row.Resource?.Node}. Backups stay. This can't be undone.")
        {
            BrokerField.Text("Type the name to confirm", "", row.Name),
            BrokerField.Check("Purge", true, "Also remove it from backup jobs, replication and HA, and delete disks no guest references"),
        };
        form.Validate = f => f.Value("Type the name to confirm").Trim() == row.Name ? null : $"Type {row.Name} to delete it.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var purge = form.Checked("Purge");
        await RunTaskAsync(s, row, "Deleting…", $"Delete {row.Name}", (c, ct) => c.DeleteGuestAsync(row.Guest, ct, purge)!);
    }

    /// <summary>Migrate: a target from the cluster, the precondition check shown; a running VM moves live, a running container restarts there.</summary>
    [RelayCommand]
    async Task Migrate(PveRow? row)
    {
        if (row is not { IsGuest: true, Session: { } s, Resource: { } r }) return;
        var others = s.Nodes.Where(n => n != r.Node).ToList();
        if (others.Count == 0)
        {
            _ = Ui.AlertAsync("Migrate", "This cluster has no other node to move it to.");
            return;
        }
        string intro;
        try
        {
            if (row.IsVm || row.IsTemplate && r.Type == "qemu")
            {
                var check = await Client(s).MigrateCheckAsync(row.Guest, CancellationToken.None);
                if (check.AllowedNodes is { } allowed) others = [.. others.Where(allowed.Contains)];
                List<string> notes = [];
                if (check.LocalDisks is { Length: > 0 } disks) notes.Add($"{disks.Length} local disk(s): they are copied (with local disks on).");
                if (check.LocalResources is { Length: > 0 } res) notes.Add($"Local resources block a live move: {string.Join(", ", res)}.");
                foreach (var (node, why) in check.NotAllowedNodes ?? []) notes.Add($"{node} can't take it: {why}.");
                intro = notes.Count == 0 ? "No local disks or resources: it can move." : string.Join("\n", notes);
            }
            else intro = row.IsRunning ? "A running container stops, moves and starts again on the target." : "The container moves while it is stopped.";
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Migrate", ex.Message);
            return;
        }
        if (others.Count == 0)
        {
            _ = Ui.AlertAsync("Migrate", intro + "\n\nNo node can take it now.");
            return;
        }
        var form = new BrokerFormViewModel($"Migrate {row.Name}", "Migrate", intro)
        {
            BrokerField.Choice("Target node", others),
            BrokerField.Check("With local disks", false, "Virtual machines: copy local disks to the target as it moves"),
            BrokerField.Text("Restart timeout (s)", "180", "Containers: how long the shutdown before the move may take"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var target = form.Value("Target node");
        var local = form.Checked("With local disks");
        int? timeout = int.TryParse(form.Value("Restart timeout (s)"), out var t) ? t : null;
        await RunTaskAsync(s, row, $"Migrating to {target}…", $"Migrate {row.Name}", (c, ct) => c.MigrateAsync(row.Guest, target, ct, local, timeout)!);
    }

    /// <summary>The ISOs, container templates, storages and bridges of a node, for the create dialogs.</summary>
    // NOTE: read for one node (the create dialogs' node; Clone lists the source node's storages even for another target node, and
    // Proxmox refuses a storage the target lacks). The upgrade is a form field that reloads its choices when the node changes.
    sealed record NodeChoices(string[] Images, string[] RootDirs, string[] Isos, string[] Templates, string[] Bridges);

    static async Task<NodeChoices> ChoicesAsync(PveClient client, string node)
    {
        var storages = await client.StoragesAsync(node, CancellationToken.None);
        async Task<string[]> Volumes(string content)
        {
            var lists = await Task.WhenAll(storages.Where(x => x.Holds(content) && x.Active != 0).Select(x => client.ContentAsync(node, x.Storage, content, CancellationToken.None)));
            return [.. lists.SelectMany(l => l).Select(v => v.VolId).Order(StringComparer.Ordinal)];
        }
        var bridges = await client.NetworkAsync(node, CancellationToken.None, "any_bridge");
        return new([.. storages.Where(x => x.Holds("images")).Select(x => x.Storage)], [.. storages.Where(x => x.Holds("rootdir")).Select(x => x.Storage)],
            await Volumes("iso"), await Volumes("vztmpl"), [.. bridges.Select(b => b.Iface).Order(StringComparer.Ordinal)]);
    }

    static readonly string[] OsTypes = ["l26", "win11", "win10", "win2k22", "other"];
    const string NoIso = "(no ISO)", NoBridge = "(no network)";

    /// <summary>New virtual machine on the node of <paramref name="row"/> (a node or anything under it).</summary>
    [RelayCommand]
    async Task CreateVm(PveRow? row)
    {
        if (await CreateContextAsync(row, "New virtual machine") is not ({ } s, _, { } node, var next, { } choices)) return;
        var form = new BrokerFormViewModel($"New virtual machine on {node}", "Create")
        {
            BrokerField.Text("VM id", next.ToString(CultureInfo.InvariantCulture)),
            BrokerField.Text("Name", "", "web-01"),
            BrokerField.Text("Cores", "2"),
            BrokerField.Text("Memory (MiB)", "2048"),
            BrokerField.Choice("Storage", choices.Images, help: "Where its disk goes"),
            BrokerField.Text("Disk size (GiB)", "32"),
            BrokerField.Choice("ISO image", [NoIso, .. choices.Isos], help: "In the CD drive, to install from"),
            BrokerField.Choice("Bridge", [.. choices.Bridges, NoBridge], help: "Its network card's bridge"),
            BrokerField.Choice("OS type", OsTypes, help: "l26: Linux; win11, win10, win2k22: Windows"),
            BrokerField.Check("Start after creating", false),
        };
        form.Validate = f => Number(f, "VM id", 100) ?? (f.Value("Name").Trim().Length == 0 ? "Give it a name." : null) ?? Number(f, "Cores", 1) ?? Number(f, "Memory (MiB)", 16)
            ?? Number(f, "Disk size (GiB)", 1);
        if (await Ui.ShowDialogAsync(form) != true) return;
        int I(string label) => int.Parse(form.Value(label), CultureInfo.InvariantCulture);
        var vm = new PveNewVm(node, I("VM id"), form.Value("Name").Trim())
        {
            Cores = I("Cores"), MemoryMiB = I("Memory (MiB)"), Storage = form.Value("Storage") is { Length: > 0 } st ? st : null, DiskGiB = I("Disk size (GiB)"),
            Iso = form.Value("ISO image") is var iso && iso != NoIso ? iso : null, Bridge = form.Value("Bridge") is var br && br != NoBridge ? br : null,
            OsType = form.Value("OS type"), Start = form.Checked("Start after creating"),
        };
        await RunTaskAsync(s, null, "", $"Create {vm.Name}", (c, ct) => c.CreateVmAsync(vm, ct)!);
    }

    /// <summary>New container: the template, hostname, root password (sent to Proxmox, kept nowhere), size, network.</summary>
    [RelayCommand]
    async Task CreateContainer(PveRow? row)
    {
        if (await CreateContextAsync(row, "New container") is not ({ } s, _, { } node, var next, { } choices)) return;
        if (choices.Templates.Length == 0)
        {
            _ = Ui.AlertAsync("New container", $"No container template on {node}'s storages: download one in the Proxmox UI (local > CT Templates > Templates).");
            return;
        }
        var form = new BrokerFormViewModel($"New container on {node}", "Create")
        {
            BrokerField.Text("CT id", next.ToString(CultureInfo.InvariantCulture)),
            BrokerField.Choice("Template", choices.Templates),
            BrokerField.Text("Hostname", "", "app-01"),
            BrokerField.Password("Root password", "", "Sent to Proxmox once, kept nowhere"),
            BrokerField.Text("Cores", "1"),
            BrokerField.Text("Memory (MiB)", "512"),
            BrokerField.Choice("Storage", choices.RootDirs, help: "Where its root disk goes"),
            BrokerField.Text("Disk size (GiB)", "8"),
            BrokerField.Choice("Bridge", [.. choices.Bridges, NoBridge]),
            BrokerField.Text("IPv4 address", "dhcp", "dhcp, or 192.168.1.50/24"),
            BrokerField.Text("Gateway", "", "192.168.1.1 (static address only)"),
            BrokerField.Check("Start after creating", false),
        };
        form.Validate = f => Number(f, "CT id", 100) ?? (f.Value("Hostname").Trim().Length == 0 ? "Give it a hostname." : null) ?? Number(f, "Cores", 1)
            ?? Number(f, "Memory (MiB)", 16) ?? Number(f, "Disk size (GiB)", 1) ?? (f.Value("Storage").Length == 0 ? "Pick a storage." : null);
        if (await Ui.ShowDialogAsync(form) != true) return;
        int I(string label) => int.Parse(form.Value(label), CultureInfo.InvariantCulture);
        var ip = form.Value("IPv4 address").Trim();
        var lxc = new PveNewLxc(node, I("CT id"), form.Value("Hostname").Trim(), form.Value("Template"), form.Value("Storage"))
        {
            Cores = I("Cores"), MemoryMiB = I("Memory (MiB)"), DiskGiB = I("Disk size (GiB)"), Bridge = form.Value("Bridge") is var br && br != NoBridge ? br : null,
            Ip = ip.Length == 0 || ip.Equals("dhcp", StringComparison.OrdinalIgnoreCase) ? null : ip, Gateway = form.Value("Gateway").Trim() is { Length: > 0 } gw ? gw : null,
            Password = form.Value("Root password") is { Length: > 0 } pw ? pw : null, Start = form.Checked("Start after creating"),
        };
        form["Root password"].Value = "";
        await RunTaskAsync(s, null, "", $"Create {lxc.Hostname}", (c, ct) => c.CreateLxcAsync(lxc, ct)!);
    }

    static string? Number(BrokerFormViewModel f, string label, int min) =>
        int.TryParse(f.Value(label).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min ? null : $"{label}: a number from {min}.";

    async Task<(PveSession, PveClient, string, int, NodeChoices)?> CreateContextAsync(PveRow? row, string what)
    {
        if (row?.Session is not { } s) return null;
        var node = row.Node ?? row.Resource?.Node ?? s.Nodes.FirstOrDefault();
        if (node is null)
        {
            _ = Ui.AlertAsync(what, "Connect first: the node isn't known yet.");
            return null;
        }
        try
        {
            var client = Client(s);
            var next = await client.NextIdAsync(CancellationToken.None);
            return (s, client, node, next, await ChoicesAsync(client, node));
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync(what, ex.Message);
            return null;
        }
    }
}
