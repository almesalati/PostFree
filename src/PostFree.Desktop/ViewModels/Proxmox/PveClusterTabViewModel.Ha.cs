using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A guest under HA, with the state HA reports for it.</summary>
public sealed record PveHaResourceRow(PveHaResource Resource, string Name, string Live)
{
    public string Sid => Resource.Sid;
    public string Detail => string.Join(" · ", new[]
    {
        $"wanted {Resource.State}", Resource.Get("group") is { } g ? $"group {g}" : null,
        $"restart {Resource.Get("max_restart") ?? "1"}, relocate {Resource.Get("max_relocate") ?? "1"}", Resource.Get("comment"),
    }.Where(x => x is not null));
}

public sealed record PveHaGroupRow(PveHaGroup Group)
{
    public string Name => Group.Group;
    public string Nodes => Group.Nodes.Replace(",", ", ", StringComparison.Ordinal);
    public string Detail => string.Join(" · ", new[] { Group.Restricted ? "only these nodes" : null, Group.NoFailback ? "no failback" : null, Group.Comment }.Where(x => !string.IsNullOrEmpty(x)));
}

/// <summary>An HA rule (Proxmox 9): which guests, and the nodes they keep to or whether they stay together or apart.</summary>
public sealed record PveHaRuleRow(PveHaRule Rule, string Guests)
{
    public string Name => Rule.Rule;
    public string Kind => Rule.Type == "resource-affinity" ? Rule.Get("affinity") == "negative" ? "keep apart" : "keep together" : "node affinity";
    public string Detail => string.Join(" · ", new[]
    {
        Rule.Get("nodes") is { } n ? $"on {n.Replace(",", ", ", StringComparison.Ordinal)}{(Rule.Get("strict") == "1" ? " only" : "")}" : null, Rule.Get("comment"),
    }.Where(x => x is not null));
    public bool IsDisabled => Rule.Disabled;
}

public sealed record PveReplicationRow(PveReplication Job, string GuestName)
{
    public string Id => Job.Id;
    public string Name => $"{GuestName} → {Job.Target}";
    public string Schedule => Job.Schedule + (Job.Rate is { } r ? $" · {r} MB/s" : "");
    public string Last => Job.Error is { } e ? $"failed {Job.FailCount}×: {e}"
        : Job.LastSync is { } t ? $"last {t.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}{(Job.Duration is { } d ? $" ({d:0.#} s)" : "")}" : "not run yet";
    public string Next => Job.Disabled ? "" : Job.NextSync is { } t ? $"next {t.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}" : "";
    public bool IsDisabled => Job.Disabled;
    public bool IsFailing => Job.Error is not null;
}

/// <summary>
/// The Datacenter tab's Firewall (the datacenter level, with aliases, IP sets and security groups), HA (the manager's status,
/// guests under HA: add, edit, migrate or relocate, remove; HA groups) and Replication (storage replication jobs with their last
/// run: add, edit, enable or disable, run now, remove).
/// </summary>
public sealed partial class PveClusterTabViewModel
{
    public const int FirewallTab = 7, HaTab = 8, ReplicationTab = 9;

    public PveFirewallViewModel Firewall => field ??= new(Proxmox, () => Session, PveFirewallScope.Cluster);

    [ObservableProperty] public partial IReadOnlyList<NetworkField> HaFacts { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveHaResourceRow> HaResources { get; private set; } = [];
    [ObservableProperty] public partial PveHaResourceRow? SelectedHaResource { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveHaGroupRow> HaGroups { get; private set; } = [];
    [ObservableProperty] public partial PveHaGroupRow? SelectedHaGroup { get; set; }
    [ObservableProperty] public partial string? HaGroupsNote { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<PveHaRuleRow> HaRules { get; private set; } = [];
    [ObservableProperty] public partial PveHaRuleRow? SelectedHaRule { get; set; }

    /// <summary>Proxmox 9's HA rules (node and resource affinity) in place of HA groups.</summary>
    [ObservableProperty] public partial bool HaUsesRules { get; private set; }

    public bool HaUsesGroups => !HaUsesRules;

    partial void OnHaUsesRulesChanged(bool value) => OnPropertyChanged(nameof(HaUsesGroups));
    [ObservableProperty] public partial IReadOnlyList<PveReplicationRow> Replications { get; private set; } = [];
    [ObservableProperty] public partial PveReplicationRow? SelectedReplication { get; set; }

    async Task RefreshHaAsync(PveClient client, PveSession s, bool all)
    {
        if (SubTab == FirewallTab) await Firewall.RefreshAsync(all);
        if (all) _accessLoaded.Remove(HaTab);
        if (all) _accessLoaded.Remove(ReplicationTab);
        if (SubTab is not (HaTab or ReplicationTab) || !_accessLoaded.Add(SubTab)) return;
        if (SubTab == HaTab)
        {
            var resources = client.HaResourcesAsync(CancellationToken.None);
            var status = client.HaStatusAsync(CancellationToken.None);
            var live = (await status).Where(x => x.Sid is not null).ToDictionary(x => x.Sid!, x => $"{x.CrmState ?? x.Status}{(x.Node is { } n ? $" on {n}" : "")}");
            var keep = SelectedHaResource?.Sid;
            HaResources = [.. (await resources).Select(r => new PveHaResourceRow(r, GuestName(s, r.VmId), live.GetValueOrDefault(r.Sid, "")))];
            SelectedHaResource = HaResources.FirstOrDefault(r => r.Sid == keep);
            HaFacts = [.. (await status).Where(x => x.Type is "quorum" or "master" or "lrm").Select(x => new NetworkField(x.Type switch
            {
                "quorum" => "Quorum",
                "master" => "Manager",
                _ => x.Node ?? x.Id,
            }, x.Status ?? ""))];
            // Proxmox 9 replaced groups with rules; a server whose version couldn't be read gets rules, then groups if it has none.
            var rules = PveFeatures.HaRules(await Proxmox.VersionAsync(s));
            try { await ReadHaPlacementAsync(client, rules); }
            catch (PveApiException ex) when ((int)ex.Status is 400 or 404 or 501) { await ReadHaPlacementAsync(client, !rules); }
        }
        else
        {
            var keep = SelectedReplication?.Id;
            Replications = [.. (await client.ReplicationsAsync(OnlineNodes(s), CancellationToken.None)).Select(j => new PveReplicationRow(j, GuestName(s, j.Guest)))];
            SelectedReplication = Replications.FirstOrDefault(r => r.Id == keep);
        }
    }

    async Task ReadHaPlacementAsync(PveClient client, bool rules)
    {
        if (rules)
        {
            var keep = SelectedHaRule?.Name;
            HaRules = [.. (await client.HaRulesAsync(CancellationToken.None)).Select(r => new PveHaRuleRow(r, string.Join(", ", r.Resources.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(sid => HaResources.FirstOrDefault(x => x.Sid == sid)?.Name ?? sid))))];
            SelectedHaRule = HaRules.FirstOrDefault(r => r.Name == keep);
        }
        else HaGroups = [.. (await client.HaGroupsAsync(CancellationToken.None)).Select(g => new PveHaGroupRow(g))];
        (HaUsesRules, HaGroupsNote) = (rules, null);
    }

    static string GuestName(PveSession s, int vmId) => s.Find(vmId)?.Name is { Length: > 0 } n ? $"{n} ({vmId})" : vmId.ToString(CultureInfo.InvariantCulture);

    static string[] OnlineNodes(PveSession s) => [.. s.Resources.Where(x => x.Type == "node" && x.Status == "online" && x.Node is not null).Select(x => x.Node!).Order(StringComparer.Ordinal)];

    /// <summary>"web (100)" for every guest (templates aside), to pick from.</summary>
    static string[] GuestChoices(PveSession s, IEnumerable<int> leaveOut) =>
        [.. s.Guests.Where(g => g is { VmId: not null, IsTemplate: false } && !leaveOut.Contains(g.VmId.Value)).OrderBy(g => g.VmId).Select(g => $"{g.Name} ({g.VmId})")];

    static int IdOf(string choice) => int.Parse(choice[(choice.LastIndexOf('(') + 1)..^1], CultureInfo.InvariantCulture);

    // ---- HA ----

    const string NoHaGroup = "(none)";

    [RelayCommand]
    Task AddHaResource() => HaResourceFormAsync(null);

    [RelayCommand]
    Task EditHaResource(PveHaResourceRow? row) => (row ?? SelectedHaResource) is { } r ? HaResourceFormAsync(r) : Task.CompletedTask;

    async Task HaResourceFormAsync(PveHaResourceRow? was)
    {
        if (Session is not { } s) return;
        var guests = GuestChoices(s, HaResources.Select(r => r.Resource.VmId));
        if (was is null && guests.Length == 0)
        {
            _ = Ui.AlertAsync("Add to HA", "Every guest is under HA already.");
            return;
        }
        string[] groups = [NoHaGroup, .. HaGroups.Select(g => g.Name)];
        var r = was?.Resource;
        var form = new BrokerFormViewModel(was is null ? "Add a guest to HA" : $"HA of {was.Name}", was is null ? "Add" : "Save",
            "HA restarts the guest on another node when its node fails. It needs a cluster of 3 or more nodes (or a QDevice) and the guest's disks on shared or replicated storage.");
        if (was is null) form.Add(BrokerField.Choice("Guest", guests));
        form.Add(BrokerField.Choice("State", PveHa.States, r?.State ?? "started", "started: kept running; stopped: kept off; disabled: off and not recovered; ignored: HA leaves it alone"));
        if (HaUsesRules) form.Add(BrokerField.Check("Failback", r?.Get("failback") != "0", "Move back to a preferred node (its node affinity rule) when it returns"));
        else form.Add(BrokerField.Choice("Group", groups, r?.Get("group") ?? NoHaGroup, "The nodes it may run on (blank: any)"));
        form.Add(BrokerField.Text("Max restart", r?.Get("max_restart") ?? "1", help: "Restarts on the same node before it moves"));
        form.Add(BrokerField.Text("Max relocate", r?.Get("max_relocate") ?? "1", help: "Moves to another node before HA gives up"));
        form.Add(BrokerField.Text("Comment", r?.Get("comment") ?? ""));
        static string? Count(string v, string label) => int.TryParse(v.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 10 ? null : $"{label}: 0 to 10.";
        form.Validate = f => Count(f.Value("Max restart"), "Max restart") ?? Count(f.Value("Max relocate"), "Max relocate");
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> want = new()
        {
            ["state"] = form.Value("State"), ["max_restart"] = form.Value("Max restart").Trim(), ["max_relocate"] = form.Value("Max relocate").Trim(), ["comment"] = form.Value("Comment").Trim(),
        };
        if (HaUsesRules) want["failback"] = form.Checked("Failback") ? "" : "0"; // on is Proxmox's default
        else want["group"] = form.Value("Group") == NoHaGroup ? "" : form.Value("Group");
        // Keys a resource leaves out have Proxmox's defaults: compare with those, so an edit sends only what changed.
        Dictionary<string, string>? before = r is null ? null : new(r.All) { ["state"] = r.State, ["max_restart"] = r.Get("max_restart") ?? "1", ["max_relocate"] = r.Get("max_relocate") ?? "1" };
        var (set, delete) = PveOptions.Changes(before, want, want.Keys);
        if (was is null)
        {
            var guest = s.Find(IdOf(form.Value("Guest")))!;
            set["sid"] = PveHa.Sid(guest.Guest);
            await HaCallAsync($"Add {form.Value("Guest")} to HA", (client, ct) => client.CreateHaResourceAsync(set, ct));
        }
        else if (set.Count + delete.Count > 0) await HaCallAsync($"HA of {was.Name}", (client, ct) => client.UpdateHaResourceAsync(was.Sid, set, delete, ct));
    }

    Task<bool> HaCallAsync(string what, Func<PveClient, CancellationToken, Task> call)
    {
        _accessLoaded.Remove(SubTab);
        return AccessAsync(what, call);
    }

    [RelayCommand]
    async Task MoveHaResource(PveHaResourceRow? row)
    {
        if ((row ?? SelectedHaResource) is not { } r || Session is not { } s) return;
        var here = s.Find(r.Resource.VmId)?.Node;
        var nodes = OnlineNodes(s).Where(n => n != here).ToArray();
        if (nodes.Length == 0)
        {
            _ = Ui.AlertAsync("Move", "No other node is online.");
            return;
        }
        const string Live = "Migrate (live, for a running VM)", Relocate = "Relocate (stop, move, start)";
        var form = new BrokerFormViewModel($"Move {r.Name}", "Move", "HA moves it: the request shows in its state until it is done.")
        {
            BrokerField.Choice("To node", nodes),
            BrokerField.Choice("How", [Live, Relocate], r.Sid.StartsWith("ct:", StringComparison.Ordinal) ? Relocate : Live),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (node, relocate) = (form.Value("To node"), form.Value("How") == Relocate);
        await HaCallAsync($"Move {r.Name} to {node}", (client, ct) => client.HaMoveAsync(r.Sid, node, relocate, ct));
    }

    [RelayCommand]
    async Task RemoveHaResource(PveHaResourceRow? row)
    {
        if ((row ?? SelectedHaResource) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove from HA", $"Take {r.Name} out of HA? It stays as it is, but isn't restarted elsewhere when its node fails.", "Remove", danger: true)) return;
        await HaCallAsync($"Take {r.Name} out of HA", (client, ct) => client.DeleteHaResourceAsync(r.Sid, ct));
    }

    [RelayCommand]
    Task AddHaGroup() => HaGroupFormAsync(null);

    [RelayCommand]
    Task EditHaGroup(PveHaGroupRow? row) => (row ?? SelectedHaGroup) is { } g ? HaGroupFormAsync(g.Group) : Task.CompletedTask;

    async Task HaGroupFormAsync(PveHaGroup? was)
    {
        if (Session is not { } s) return;
        var nodes = s.Nodes.ToArray();
        var form = new BrokerFormViewModel(was is null ? "Add HA group" : $"HA group {was.Group}", was is null ? "Add" : "Save");
        if (was is null) form.Add(BrokerField.Text("Name", "", "prefer-pve1"));
        form.Add(BrokerField.Text("Nodes", (was?.Nodes ?? "").Replace(',', ' '), "pve1:2 pve2", $"Separated by spaces, a priority after a colon (higher first). Nodes: {string.Join(", ", nodes)}"));
        form.Add(BrokerField.Check("Restricted", was?.Restricted ?? false, "Its guests run only on these nodes (else anywhere when they are all down)"));
        form.Add(BrokerField.Check("No failback", was?.NoFailback ?? false, "Don't move guests back when a higher-priority node returns"));
        form.Add(BrokerField.Text("Comment", was?.Comment ?? ""));
        form.Validate = f => was is null && f.Value("Name").Trim().Length == 0 ? "Give it a name."
            : f.Value("Nodes").Split(' ', StringSplitOptions.RemoveEmptyEntries) is var picked && picked.Length == 0 ? "Name at least one node."
            : picked.FirstOrDefault(p => !nodes.Contains(p.Split(':')[0]) || p.Contains(':', StringComparison.Ordinal) && !int.TryParse(p.Split(':')[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)) is { } bad
                ? $"\"{bad}\": a node of the cluster, with an optional :priority." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var name = was?.Group ?? form.Value("Name").Trim();
        var list = string.Join(',', form.Value("Nodes").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var (restricted, noFailback, comment) = (form.Checked("Restricted"), form.Checked("No failback"), form.Value("Comment").Trim());
        await HaCallAsync($"HA group {name}", (client, ct) => client.SaveHaGroupAsync(name, list, restricted, noFailback, comment, was is null, ct));
    }

    [RelayCommand]
    async Task RemoveHaGroup(PveHaGroupRow? row)
    {
        if ((row ?? SelectedHaGroup) is not { } g) return;
        if (!await Ui.ConfirmAsync("Remove HA group", $"Remove the HA group {g.Name}? Proxmox refuses while a guest uses it.", "Remove", danger: true)) return;
        await HaCallAsync($"Remove HA group {g.Name}", (client, ct) => client.DeleteHaGroupAsync(g.Name, ct));
    }

    // ---- HA rules (Proxmox 9) ----

    const string NodeAffinity = "Node affinity: keep guests on nodes", ResourceAffinity = "Resource affinity: keep guests together or apart", Together = "Together (same node)", Apart = "Apart (different nodes)";

    [RelayCommand]
    Task AddHaRule() => HaRuleFormAsync(null);

    [RelayCommand]
    Task EditHaRule(PveHaRuleRow? row) => (row ?? SelectedHaRule) is { } r ? HaRuleFormAsync(r.Rule) : Task.CompletedTask;

    async Task HaRuleFormAsync(PveHaRule? was)
    {
        if (Session is not { } s) return;
        if (HaResources.Count == 0)
        {
            _ = Ui.AlertAsync("HA rule", "A rule is about guests under HA: add some first (Add…).");
            return;
        }
        var kind = was is null ? null : was.Type == "resource-affinity" ? ResourceAffinity : NodeAffinity;
        if (kind is null)
        {
            var pick = new BrokerFormViewModel("Add HA rule", "Next") { BrokerField.Choice("Kind", [NodeAffinity, ResourceAffinity]) };
            if (await Ui.ShowDialogAsync(pick) != true) return;
            kind = pick.Value("Kind");
        }
        var node = kind == NodeAffinity;
        string Ids(string? sids) => string.Join(' ', (sids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(sid => sid[(sid.IndexOf(':') + 1)..]));
        var nodes = s.Nodes.ToArray();
        var form = new BrokerFormViewModel(was is null ? $"Add HA rule ({(node ? "node affinity" : "resource affinity")})" : $"HA rule {was.Rule}", was is null ? "Add" : "Save",
            node ? "Its guests run on these nodes, highest priority first; a guest is in one node affinity rule at most." : "Its guests (two or more) run on the same node, or each on another.");
        if (was is null) form.Add(BrokerField.Text("Name", "", node ? "prefer-pve1" : "web-apart"));
        form.Add(BrokerField.Text("Guests", Ids(was?.Resources), "100 101", $"Guest ids under HA: {string.Join(", ", HaResources.Select(r => r.Name))}"));
        if (node)
        {
            form.Add(BrokerField.Text("Nodes", (was?.Get("nodes") ?? "").Replace(',', ' '), "pve1:2 pve2", $"Separated by spaces, a priority after a colon. Nodes: {string.Join(", ", nodes)}"));
            form.Add(BrokerField.Check("Strict", was?.Get("strict") == "1", "Only these nodes: the guests stay down rather than run elsewhere"));
        }
        else form.Add(BrokerField.Choice("Keep", [Together, Apart], was?.Get("affinity") == "negative" ? Apart : Together));
        form.Add(BrokerField.Text("Comment", was?.Get("comment") ?? ""));
        form.Add(BrokerField.Check("Enabled", was?.Disabled != true));
        int[] ParseGuests(BrokerFormViewModel f) => [.. PveBackupJobs.ParseIds(f.Value("Guests")) ?? []];
        form.Validate = f => was is null && f.Value("Name").Trim().Length == 0 ? "Give it a name."
            : PveBackupJobs.ParseIds(f.Value("Guests")) is not { Count: > 0 } ids ? "Guests: ids of guests under HA."
            : ids.FirstOrDefault(id => !HaResources.Any(r => r.Resource.VmId == id)) is var missing and > 0 ? $"Guest {missing} isn't under HA."
            : !node && ids.Count < 2 ? "Keeping guests together or apart takes two or more."
            : node && f.Value("Nodes").Split(' ', StringSplitOptions.RemoveEmptyEntries) is var picked
                && (picked.Length == 0 || picked.FirstOrDefault(p => !nodes.Contains(p.Split(':')[0])) is not null) ? "Nodes: nodes of the cluster, with an optional :priority."
            : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var sids = string.Join(',', ParseGuests(form).Select(id => HaResources.First(r => r.Resource.VmId == id).Sid));
        Dictionary<string, string> want = new()
        {
            ["resources"] = sids, ["comment"] = form.Value("Comment").Trim(), ["disable"] = form.Checked("Enabled") ? "" : "1",
        };
        if (node)
        {
            want["nodes"] = string.Join(',', form.Value("Nodes").Split(' ', StringSplitOptions.RemoveEmptyEntries));
            want["strict"] = form.Checked("Strict") ? "1" : "";
        }
        else want["affinity"] = form.Value("Keep") == Apart ? "negative" : "positive";
        var type = node ? "node-affinity" : "resource-affinity";
        var (set, delete) = PveOptions.Changes(was?.All, want, want.Keys);
        set["type"] = type;
        if (was is null)
        {
            var name = form.Value("Name").Trim();
            await HaCallAsync($"Add HA rule {name}", (client, ct) => client.CreateHaRuleAsync(name, set, ct));
        }
        else await HaCallAsync($"HA rule {was.Rule}", (client, ct) => client.UpdateHaRuleAsync(was.Rule, set, delete, ct));
    }

    [RelayCommand]
    async Task RemoveHaRule(PveHaRuleRow? row)
    {
        if ((row ?? SelectedHaRule) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove HA rule", $"Remove the HA rule {r.Name}? Its guests stay under HA, free to run on any node.", "Remove", danger: true)) return;
        await HaCallAsync($"Remove HA rule {r.Name}", (client, ct) => client.DeleteHaRuleAsync(r.Name, ct));
    }

    // ---- Replication ----

    [RelayCommand]
    async Task AddReplication()
    {
        if (Session is not { } s) return;
        var guests = GuestChoices(s, []);
        var nodes = OnlineNodes(s);
        if (guests.Length == 0 || nodes.Length < 2)
        {
            _ = Ui.AlertAsync("Add replication", "Replication copies a guest's disks to another node: it needs a cluster of 2 or more online nodes.");
            return;
        }
        var form = new BrokerFormViewModel("Add replication", "Add", "Copies the guest's disks to the target node on a schedule (ZFS storage on both). With HA, the guest can start there from the last copy.")
        {
            BrokerField.Choice("Guest", guests),
            BrokerField.Choice("Target node", nodes),
            BrokerField.Text("Schedule", "*/15", mono: true, help: "A calendar event: */15 every 15 minutes, */5, hourly, 22:30"),
            BrokerField.Text("Rate limit (MB/s)", "", "No limit"),
            BrokerField.Text("Comment", ""),
        };
        form.Validate = f => s.Find(IdOf(f.Value("Guest")))?.Node == f.Value("Target node") ? "The target is another node than the guest's."
            : f.Value("Schedule").Trim().Length == 0 ? "Give it a schedule." : Rate(f.Value("Rate limit (MB/s)"));
        if (await Ui.ShowDialogAsync(form) != true) return;
        var vmId = IdOf(form.Value("Guest"));
        var n = Enumerable.Range(0, 100).First(i => !Replications.Any(r => r.Id == $"{vmId}-{i}"));
        Dictionary<string, string> values = new() { ["target"] = form.Value("Target node"), ["schedule"] = form.Value("Schedule").Trim() };
        if (form.Value("Rate limit (MB/s)").Trim() is { Length: > 0 } rate) values["rate"] = rate;
        if (form.Value("Comment").Trim() is { Length: > 0 } comment) values["comment"] = comment;
        await HaCallAsync($"Replicate {form.Value("Guest")} to {values["target"]}", (client, ct) => client.CreateReplicationAsync($"{vmId}-{n}", values, ct));
    }

    static string? Rate(string v) => v.Trim().Length == 0 || double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? null : "Rate limit: a number of MB/s.";

    [RelayCommand]
    async Task EditReplication(PveReplicationRow? row)
    {
        if ((row ?? SelectedReplication) is not { } r) return;
        var form = new BrokerFormViewModel($"Replication {r.Id}", "Save", r.Name)
        {
            BrokerField.Text("Schedule", r.Job.Schedule, mono: true),
            BrokerField.Text("Rate limit (MB/s)", r.Job.Rate ?? "", "No limit"),
            BrokerField.Text("Comment", r.Job.Comment ?? ""),
        };
        form.Validate = f => f.Value("Schedule").Trim().Length == 0 ? "Give it a schedule." : Rate(f.Value("Rate limit (MB/s)"));
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (set, delete) = PveOptions.Changes(new Dictionary<string, string> { ["schedule"] = r.Job.Schedule, ["rate"] = r.Job.Rate ?? "", ["comment"] = r.Job.Comment ?? "" },
            new Dictionary<string, string> { ["schedule"] = form.Value("Schedule").Trim(), ["rate"] = form.Value("Rate limit (MB/s)").Trim(), ["comment"] = form.Value("Comment").Trim() },
            ["schedule", "rate", "comment"]);
        if (set.Count + delete.Count > 0) await HaCallAsync($"Replication {r.Id}", (client, ct) => client.UpdateReplicationAsync(r.Id, set, delete, ct));
    }

    [RelayCommand]
    Task ToggleReplication(PveReplicationRow? row) => (row ?? SelectedReplication) is { } r
        ? HaCallAsync($"{(r.IsDisabled ? "Enable" : "Disable")} replication {r.Id}", (client, ct) =>
            client.UpdateReplicationAsync(r.Id, r.IsDisabled ? new Dictionary<string, string>() : new() { ["disable"] = "1" }, r.IsDisabled ? ["disable"] : [], ct))
        : Task.CompletedTask;

    [RelayCommand]
    Task RunReplication(PveReplicationRow? row)
    {
        if ((row ?? SelectedReplication) is not { } r || Session is not { } s || (r.Job.Source ?? s.Find(r.Job.Guest)?.Node) is not { } node) return Task.CompletedTask;
        return HaCallAsync($"Run replication {r.Id}", (client, ct) => client.RunReplicationAsync(node, r.Id, ct));
    }

    [RelayCommand]
    async Task RemoveReplication(PveReplicationRow? row)
    {
        if ((row ?? SelectedReplication) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove replication", $"Remove replication {r.Id} ({r.Name})? Proxmox deletes the copies on {r.Job.Target}.", "Remove", danger: true)) return;
        await HaCallAsync($"Remove replication {r.Id}", (client, ct) => client.DeleteReplicationAsync(r.Id, ct));
    }
}
