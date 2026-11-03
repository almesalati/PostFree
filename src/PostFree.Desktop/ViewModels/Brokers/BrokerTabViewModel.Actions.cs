using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The actions of each list of a broker tab (toolbar, right-click menu, Delete / F2, bulk actions on what the filter matches), the
/// topology map's menu, the admin forms (users, virtual hosts, permissions, policies with presets, limits, flags, plugins) and the
/// cluster operations.
/// </summary>
public sealed partial class BrokerTabViewModel
{
    static (string Vhost, string Name) VN(RabbitRow r) => (r.KeyParts[0], r.KeyParts[1]);

    static BrokerAction Act(string title, string icon, Func<Task> run, bool danger = false, string? gesture = null) => new(title, icon, new AsyncRelayCommand(run), danger, gesture);

    static bool Deletable((string Vhost, string Name) e) => e.Name.Length > 0 && !e.Name.StartsWith("amq.", StringComparison.Ordinal);

    void AddActions()
    {
        var purge = Act("Purge…", "Broom", () => PurgeQueuesAsync([.. Queues.SelectedRows().Select(VN)]), danger: true);
        var deleteQueues = Act("Delete…", "Delete", () => DeleteQueuesAsync([.. Queues.SelectedRows().Select(VN)]), danger: true, gesture: "Delete");
        var openQueue = Act("Open", "Open", () => Queues.SelectedRow is { } r ? Open(BrokerObjectKind.Queue, r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask);
        Queues.Actions.AddRange([Act("Add queue…", "Add", () => AddQueueAsync(VhostFilter)), openQueue, purge, deleteQueues]);
        Queues.Menu.AddRange(
        [
            openQueue,
            Act("Publish…", "Send", () => Queues.SelectedRow is { } r ? PublishAsync(r.KeyParts[0], "", r.KeyParts[1]) : Task.CompletedTask),
            Act("Bind to an exchange…", "Link", () => Queues.SelectedRow is { } r ? BindAsync(r.KeyParts[0], null, r.KeyParts[1], toQueue: true) : Task.CompletedTask),
            Act("Move messages…", "ArrowRight", () => Queues.SelectedRow is { } r ? HasShovel ? MoveMessagesAsync(r.KeyParts[0], r.KeyParts[1])
                : Ui.AlertAsync("Move messages", "Moving messages needs the broker's shovel plugin (rabbitmq_shovel and rabbitmq_shovel_management).") : Task.CompletedTask),
            purge, deleteQueues,
        ]);
        Queues.FilterActions.AddRange(
        [
            Act("Purge all matching…", "Broom", () => ForMatching(Queues, "Purge", "queue", (api, r, ct) => api.PurgeQueueAsync(r.KeyParts[0], r.KeyParts[1], ct),
                "Every ready message in them is removed; unacknowledged ones stay."), danger: true),
            Act("Delete all matching…", "Delete", () => ForMatching(Queues, "Delete", "queue", (api, r, ct) => api.DeleteQueueAsync(r.KeyParts[0], r.KeyParts[1], ct),
                "The queues and every message in them are gone for good."), danger: true),
        ]);

        var openExchange = Act("Open", "Open", () => Exchanges.SelectedRow is { } r ? Open(BrokerObjectKind.Exchange, r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask);
        var publish = Act("Publish…", "Send", () => Exchanges.SelectedRow is { } r ? PublishAsync(r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask);
        var deleteExchanges = Act("Delete…", "Delete", () => DeleteExchangesAsync([.. Exchanges.SelectedRows().Select(VN).Where(Deletable)]), danger: true, gesture: "Delete");
        Exchanges.Actions.AddRange([Act("Add exchange…", "Add", () => AddExchangeAsync(VhostFilter)), openExchange, publish, deleteExchanges]);
        Exchanges.Menu.AddRange(
        [
            openExchange, publish,
            Act("Bind a queue or exchange to it…", "Link", () => Exchanges.SelectedRow is { } r && r.KeyParts[1].Length > 0 ? BindAsync(r.KeyParts[0], r.KeyParts[1], null, toQueue: true) : Task.CompletedTask),
            deleteExchanges,
        ]);
        Exchanges.FilterActions.Add(Act("Delete all matching…", "Delete", () => ForMatching(Exchanges, "Delete", "exchange", (api, r, ct) => api.DeleteExchangeAsync(r.KeyParts[0], r.KeyParts[1], ct),
            "Their bindings go with them. The default and amq.* exchanges are skipped.", keep: r => Deletable(VN(r))), danger: true));

        var openConnection = Act("Open", "Open", () => Connections.SelectedRow is { } r ? Open(BrokerObjectKind.Connection, null, r.Key) : Task.CompletedTask);
        var close = Act("Close…", "PlugDisconnected", () => CloseConnectionsAsync([.. Connections.SelectedRows().Select(r => r.Key)]), danger: true, gesture: "Delete");
        Connections.Actions.AddRange([openConnection, close]);
        var userColumn = Array.FindIndex(RabbitTables.Connections.Columns, c => c.Path == "user");
        Connections.Menu.AddRange(
        [
            openConnection, close,
            Act("Close every connection of this user…", "PeopleTeam", () => Connections.SelectedRow?.Values[userColumn] is string { Length: > 0 } user ? CloseUserConnectionsAsync([user]) : Task.CompletedTask, danger: true),
        ]);
        Connections.FilterActions.Add(Act("Close all matching…", "PlugDisconnected", async () =>
        {
            if (await AskReasonAsync("Close the matching connections") is { } reason)
                await ForMatching(Connections, "Close", "connection", (api, r, ct) => api.CloseConnectionAsync(r.Key, reason, ct), "Their clients get the reason and may reconnect.");
        }, danger: true));
        Channels.Actions.Add(Act("Open", "Open", () => Channels.SelectedRow is { } r ? Open(BrokerObjectKind.Channel, null, r.Key) : Task.CompletedTask));
        Nodes.Actions.Add(Act("Open", "Open", () => Nodes.SelectedRow is { } r ? Open(BrokerObjectKind.Node, null, r.Key) : Task.CompletedTask));
        Shovels.Actions.AddRange(
        [
            Act("Add shovel…", "Add", AddShovelAsync),
            Act("Restart", "ArrowClockwise", () => ForSelected(Shovels, "Restart shovel", (api, r, ct) => api.RestartShovelAsync(r.KeyParts[0], r.KeyParts[1], ct))),
            Act("Delete…", "Delete", () => ForSelected(Shovels, "Delete shovel", (api, r, ct) => api.DeleteShovelAsync(r.KeyParts[0], r.KeyParts[1], ct), confirm: true), danger: true, gesture: "Delete"),
        ]);
        // NOTE: no Restart on federation links (the API restarts a link per node); deleting and re-adding the upstream does it.
        Upstreams.Actions.AddRange(
        [
            Act("Add upstream…", "Add", AddUpstreamAsync),
            Act("Delete…", "Delete", () => ForSelected(Upstreams, "Delete upstream", (api, r, ct) => api.DeleteUpstreamAsync(r.KeyParts[0], r.KeyParts[1], ct), confirm: true), danger: true, gesture: "Delete"),
        ]);

        var s = AdminSections.ToDictionary(t => t.Spec.Title);
        var users = s[RabbitTables.Users.Title];
        var editUser = Act("Edit…", "Edit", () => users.SelectedRow is { } r ? EditUserAsync(r) : Task.CompletedTask, gesture: "F2");
        var deleteUser = Act("Delete…", "Delete", () => ForSelected(users, "Delete user", (api, r, ct) => api.DeleteAsync($"users/{RabbitApi.E(r.Key)}", ct), confirm: true), danger: true, gesture: "Delete");
        users.Actions.AddRange([Act("Add user…", "PersonAdd", () => EditUserAsync(null)), editUser, deleteUser]);
        users.Menu.AddRange(
        [
            editUser,
            Act("Set permissions…", "LockOpen", () => users.SelectedRow is { } r ? SetPermissionsAsync(null, r.Key) : Task.CompletedTask),
            Act("Close their connections…", "PlugDisconnected", () => CloseUserConnectionsAsync([.. users.SelectedRows().Select(r => r.Key)]), danger: true),
            deleteUser,
        ]);
        var vhosts = s[RabbitTables.Vhosts.Title];
        var editVhost = Act("Edit…", "Edit", () => vhosts.SelectedRow is { } r ? EditVhostAsync(r) : Task.CompletedTask, gesture: "F2");
        var deleteVhost = Act("Delete…", "Delete", () => ForSelected(vhosts, "Delete virtual host", (api, r, ct) => api.DeleteAsync($"vhosts/{RabbitApi.E(r.Key)}", ct),
            confirm: true, warning: "Every queue, exchange, binding and message in it is deleted too."), danger: true, gesture: "Delete");
        var restartVhost = Act("Restart on a node…", "ArrowClockwise", () => vhosts.SelectedRow is { } r ? RestartVhostAsync(r.Key) : Task.CompletedTask);
        vhosts.Actions.AddRange([Act("Add virtual host…", "Add", () => EditVhostAsync(null)), editVhost, restartVhost, deleteVhost]);
        vhosts.Menu.AddRange(
        [
            Act("Show its queues", "Mail", () => ShowVhost(vhosts.SelectedRow?.Key, BrokerPage.Queues)),
            Act("Show its topology", "Flowchart", () => ShowVhost(vhosts.SelectedRow?.Key, BrokerPage.Topology)),
            editVhost, restartVhost,
            Act("Close its connections…", "PlugDisconnected", () => vhosts.SelectedRow is { } r ? CloseVhostConnectionsAsync(r.Key) : Task.CompletedTask, danger: true),
            deleteVhost,
        ]);
        s[RabbitTables.Permissions.Title].Actions.AddRange(
        [
            Act("Set permissions…", "LockOpen", () => SetPermissionsAsync(s[RabbitTables.Permissions.Title].SelectedRow), gesture: "F2"),
            Act("Clear…", "Delete", () => ForSelected(s[RabbitTables.Permissions.Title], "Clear permissions",
                (api, r, ct) => api.DeleteAsync($"permissions/{RabbitApi.E(r.KeyParts[1])}/{RabbitApi.E(r.KeyParts[0])}", ct), confirm: true), danger: true, gesture: "Delete"),
        ]);
        // NOTE: the API clears a user's topic permissions per virtual host, not per exchange, so Clear removes all of them for that
        // user there (as the management UI does).
        s[RabbitTables.TopicPermissions.Title].Actions.AddRange(
        [
            Act("Set topic permission…", "LockOpen", () => SetTopicPermissionAsync(s[RabbitTables.TopicPermissions.Title].SelectedRow)),
            Act("Clear…", "Delete", () => ForSelected(s[RabbitTables.TopicPermissions.Title], "Clear topic permissions",
                (api, r, ct) => api.DeleteAsync($"topic-permissions/{RabbitApi.E(r.KeyParts[1])}/{RabbitApi.E(r.KeyParts[0])}", ct), confirm: true), danger: true),
        ]);
        foreach (var (spec, op) in new[] { (RabbitTables.Policies, false), (RabbitTables.OperatorPolicies, true) })
        {
            var table = s[spec.Title];
            var path = op ? "operator-policies" : "policies";
            table.Actions.AddRange(
            [
                Act(op ? "Add operator policy…" : "Add policy…", "Add", () => EditPolicyAsync(op, null)),
                Act("Edit…", "Edit", () => table.SelectedRow is { } r ? EditPolicyAsync(op, r) : Task.CompletedTask, gesture: "F2"),
                Act("Delete…", "Delete", () => ForSelected(table, "Delete policy", (api, r, ct) => api.DeleteAsync($"{path}/{RabbitApi.E(r.KeyParts[0])}/{RabbitApi.E(r.KeyParts[1])}", ct), confirm: true), danger: true, gesture: "Delete"),
            ]);
        }
        foreach (var (spec, user) in new[] { (RabbitTables.VhostLimits, false), (RabbitTables.UserLimits, true) })
        {
            var table = s[spec.Title];
            table.Actions.AddRange(
            [
                Act("Set limit…", "Gauge", () => SetLimitAsync(user, table.SelectedRow?.Key)),
                Act("Clear…", "Delete", () => ForSelected(table, "Clear limits", async (api, r, ct) =>
                {
                    if (JsonNode.Parse(r.Values[1] as string is { Length: > 0 } json ? json : "{}") is JsonObject limits)
                        foreach (var name in limits.Select(l => l.Key).ToList()) await api.ClearLimitAsync(user, r.Key, name, ct);
                }, confirm: true), danger: true),
            ]);
        }
        s[RabbitTables.FeatureFlags.Title].Actions.Add(Act("Enable…", "ToggleRight", () => ForSelected(s[RabbitTables.FeatureFlags.Title], "Enable feature flag",
            (api, r, ct) => api.EnableFeatureFlagAsync(r.Key, ct), confirm: true, warning: "A feature flag can't be disabled once it is on, and every node must support it.")));
    }

    /// <summary>Runs <paramref name="work"/> for each selected row (after a confirm when <paramref name="confirm"/>).</summary>
    async Task ForSelected(BrokerTableViewModel table, string what, Func<RabbitApi, RabbitRow, CancellationToken, Task> work, bool confirm = false, string? warning = null)
    {
        var rows = table.SelectedRows();
        if (rows.Count == 0)
        {
            Notice = "Select one or more rows first.";
            return;
        }
        var names = string.Join(", ", rows.Select(r => string.Join(" · ", r.KeyParts.Where(p => p.Length > 0))));
        if (confirm && !await Ui.ConfirmAsync(what, $"{what}: {names}?{(warning is null ? "" : "\n\n" + warning)}", what.Split(' ')[0], danger: true)) return;
        if (await ActAsync(what, async (api, ct) => { foreach (var r in rows) await work(api, r, ct); })) Notice = $"{what}: {names}.";
    }

    /// <summary>
    /// Bulk action: every row the table's filter matches (all pages, in the toolbar's virtual host), after a confirm with the count
    /// and a few names; eight calls at a time.
    /// </summary>
    async Task ForMatching(BrokerTableViewModel table, string verb, string noun, Func<RabbitApi, RabbitRow, CancellationToken, Task> work, string warning, Func<RabbitRow, bool>? keep = null)
    {
        var filter = table.Filter.Trim();
        if (filter.Length == 0)
        {
            Notice = "Type a filter first: bulk actions act on every row it matches.";
            return;
        }
        var (vhost, regex) = (VhostFilter, table.UseRegex);
        RabbitRows? found = null;
        if (!await ActAsync($"{verb} matching", async (api, ct) => found = await api.MatchingAsync(table.Spec, vhost, filter, regex, ct))) return;
        var rows = found!.Rows.Where(keep ?? (_ => true)).ToList();
        if (rows.Count == 0)
        {
            Notice = $"No {noun} matches “{filter}”.";
            return;
        }
        var names = string.Join(", ", rows.Take(5).Select(r => r.KeyParts[^1])) + (rows.Count > 5 ? $" and {rows.Count - 5:N0} more" : "");
        if (!await Ui.ConfirmAsync($"{verb} {rows.Count:N0} {noun}{(rows.Count == 1 ? "" : "s")}",
            $"{verb} every {noun} matching “{filter}”{(vhost is null ? " in every virtual host" : $" in {vhost}")}: {names}?\n\n{warning}", verb, danger: true)) return;
        var done = 0;
        if (await ActAsync($"{verb} matching", (api, ct) => Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (r, c) =>
        {
            try { await work(api, r, c).ConfigureAwait(false); }
            catch (RabbitApiException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { } // gone meanwhile: nothing left to do
            if (Interlocked.Increment(ref done) is var n && n % 250 == 0) Ui.Post(() => Notice = $"{verb}: {n:N0} of {rows.Count:N0}…"); // a long run says how far it is
        })))
            Notice = $"{verb}: {done:N0} {noun}{(done == 1 ? "" : "s")} matching “{filter}”.";
        else if (done > 0) Notice = $"{verb}: {done:N0} of {rows.Count:N0} done before it failed.";
    }

    /// <summary>The reason a closed connection's client is told.</summary>
    static async Task<string?> AskReasonAsync(string title)
    {
        var form = new BrokerFormViewModel(title, "Close") { BrokerField.Text("Reason", "Closed via PostFree", help: "Sent to the clients with the close") };
        return await AskAsync(form) ? form.Value("Reason") : null;
    }

    async Task CloseUserConnectionsAsync(IReadOnlyList<string> users)
    {
        if (users.Count == 0 || await AskReasonAsync($"Close every connection of {string.Join(", ", users)}") is not { } reason) return;
        if (await ActAsync("Close connections", async (api, ct) => { foreach (var u in users) await api.CloseUserConnectionsAsync(u, reason, ct); }))
            Notice = $"Closed the connections of {string.Join(", ", users)}.";
    }

    async Task CloseVhostConnectionsAsync(string vhost)
    {
        if (await AskReasonAsync($"Close every connection to {vhost}") is not { } reason) return;
        var closed = 0;
        if (await ActAsync("Close connections", async (api, ct) =>
        {
            var found = await api.MatchingAsync(RabbitTables.Connections, vhost, "", false, ct);
            await Parallel.ForEachAsync(found.Rows, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (r, c) =>
            {
                await api.CloseConnectionAsync(r.Key, reason, c).ConfigureAwait(false);
                Interlocked.Increment(ref closed);
            });
        })) Notice = $"Closed {closed:N0} connection{(closed == 1 ? "" : "s")} to {vhost}.";
    }

    /// <summary>Starts a virtual host again on a node where it stopped (its message store crashed, say).</summary>
    async Task RestartVhostAsync(string vhost)
    {
        IReadOnlyList<string> nodes = [];
        if (!await ActAsync("Restart virtual host", async (api, ct) => nodes = await api.NodeNamesAsync(ct))) return;
        var form = new BrokerFormViewModel($"Restart virtual host {vhost}", "Restart",
            "Starts the virtual host again on a node where it is down. Where it is running, nothing changes.")
        {
            BrokerField.Choice("Node", nodes),
        };
        if (await AskAsync(form) && await ActAsync("Restart virtual host", (api, ct) => api.RestartVhostAsync(vhost, form.Value("Node"), ct)))
            Notice = $"Virtual host {vhost} started on {form.Value("Node")}.";
    }

    /// <summary>"Show its queues / topology": the toolbar's virtual host set to it, and that page.</summary>
    Task ShowVhost(string? vhost, BrokerPage page)
    {
        if (vhost is null) return Task.CompletedTask;
        if (!VhostChoices.Contains(vhost)) VhostChoices = [.. VhostChoices, vhost];
        Vhost = vhost;
        SubTab = (int)page;
        return Task.CompletedTask;
    }

    /// <summary>A node of the topology map, right-clicked: its actions.</summary>
    public IReadOnlyList<BrokerAction> TopologyMenu(TopologyNode node)
    {
        var (v, name) = (TopologyVhost, node.Name);
        List<BrokerAction> menu = [Act("Open", "Open", () => Open(node.IsQueue ? BrokerObjectKind.Queue : BrokerObjectKind.Exchange, v, name))];
        if (node.IsQueue)
            menu.AddRange(
            [
                Act("Publish…", "Send", () => PublishAsync(v, "", name)),
                Act("Bind to an exchange…", "Link", () => BindAsync(v, null, name, toQueue: true)),
                Act("Purge…", "Broom", () => PurgeQueuesAsync([(v, name)]), danger: true),
                Act("Delete…", "Delete", () => DeleteQueuesAsync([(v, name)]), danger: true),
            ]);
        else
        {
            menu.Add(Act("Publish…", "Send", () => PublishAsync(v, name)));
            if (name.Length > 0) menu.Add(Act("Bind a queue or exchange to it…", "Link", () => BindAsync(v, name, null, toQueue: true)));
            if (Deletable((v, name))) menu.Add(Act("Delete…", "Delete", () => DeleteExchangesAsync([(v, name)]), danger: true));
        }
        menu.Add(Act("Copy name", "Copy", () => Ui.CopyTextAsync(name)));
        return menu;
    }

    async Task EditUserAsync(RabbitRow? row)
    {
        var form = new BrokerFormViewModel(row is null ? "Add a user" : $"Edit user {row.Key}", row is null ? "Add user" : "Save")
        {
            BrokerField.Text("Name", row?.Key ?? ""),
            BrokerField.Password("Password", "", row is null ? null : "Leave empty to keep the current password"),
            BrokerField.Text("Tags", row?.Values[1] as string ?? "", "management", "administrator, monitoring, policymaker, management, impersonator (comma separated)"),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Name the user." : row is null && f.Value("Password").Length == 0 ? "Give the new user a password." : null;
        if (!await AskAsync(form)) return;
        var name = row?.Key ?? form.Value("Name").Trim();
        var password = form.Value("Password") is { Length: > 0 } p ? p : null;
        var tags = string.Join(',', form.Value("Tags").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (await ActAsync("Save user", (api, ct) => api.PutUserAsync(name, password, tags, ct))) Notice = $"User {name} saved.";
    }

    async Task EditVhostAsync(RabbitRow? row)
    {
        var form = new BrokerFormViewModel(row is null ? "Add a virtual host" : $"Edit virtual host {row.Key}", row is null ? "Add virtual host" : "Save")
        {
            BrokerField.Text("Name", row?.Key ?? ""),
            BrokerField.Text("Description", row?.Values[1] as string ?? ""),
            BrokerField.Text("Tags", row?.Values[2] as string ?? "", help: "Comma separated"),
            BrokerField.Choice("Default queue type", RabbitArguments.QueueTypes, row?.Values[3] as string is { Length: > 0 } t ? t : "classic"),
            BrokerField.Check("Tracing", row?.Values[4] is true, "The firehose: copies every message to amq.rabbitmq.trace (costs throughput)"),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Name the virtual host." : null;
        if (!await AskAsync(form)) return;
        var name = row?.Key ?? form.Value("Name").Trim();
        if (await ActAsync("Save virtual host", (api, ct) => api.PutVhostAsync(name, ct, form.Value("Description"),
            string.Join(',', form.Value("Tags").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), form.Value("Default queue type"), form.Checked("Tracing"))))
        {
            Notice = $"Virtual host {name} saved.";
            await VhostNamesAsync(reload: true);
        }
    }

    async Task SetPermissionsAsync(RabbitRow? row, string? user = null)
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Set permissions", "Set permissions", "Regular expressions over resource names: .* allows all, an empty one none.")
        {
            BrokerField.Text("User", row?.KeyParts[0] ?? user ?? ""),
            BrokerField.Choice("Virtual host", vhosts, row?.KeyParts[1] ?? VhostFilter),
            BrokerField.Text("Configure", row?.Values[2] as string ?? ".*", mono: true, help: "Declare and delete queues and exchanges"),
            BrokerField.Text("Write", row?.Values[3] as string ?? ".*", mono: true, help: "Publish to exchanges, bind queues"),
            BrokerField.Text("Read", row?.Values[4] as string ?? ".*", mono: true, help: "Consume, get, purge, bind exchanges"),
        };
        form.Validate = f => f.Value("User").Trim().Length == 0 ? "Name the user." : null;
        if (!await AskAsync(form)) return;
        if (await ActAsync("Set permissions", (api, ct) => api.SetPermissionsAsync(form.Value("Virtual host"), form.Value("User").Trim(),
            form.Value("Configure"), form.Value("Write"), form.Value("Read"), ct)))
            Notice = "Permissions set.";
    }

    async Task SetTopicPermissionAsync(RabbitRow? row)
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Set topic permission", "Set", "Which routing keys a user may publish with (write) and bind with (read) on a topic exchange.")
        {
            BrokerField.Text("User", row?.KeyParts[0] ?? ""),
            BrokerField.Choice("Virtual host", vhosts, row?.KeyParts[1] ?? VhostFilter),
            BrokerField.Text("Exchange", row?.KeyParts[2] ?? "amq.topic"),
            BrokerField.Text("Write", row?.Values[3] as string ?? ".*", mono: true),
            BrokerField.Text("Read", row?.Values[4] as string ?? ".*", mono: true),
        };
        form.Validate = f => f.Value("User").Trim().Length == 0 ? "Name the user." : null;
        if (!await AskAsync(form)) return;
        if (await ActAsync("Set topic permission", (api, ct) => api.SetTopicPermissionsAsync(form.Value("Virtual host"), form.Value("User").Trim(),
            form.Value("Exchange"), form.Value("Write"), form.Value("Read"), ct)))
            Notice = "Topic permission set.";
    }

    const string PolicyHelp = "Keys: message-ttl, expires, max-length, max-length-bytes, overflow, dead-letter-exchange, dead-letter-routing-key, delivery-limit, "
        + "max-age, queue-leader-locator, federation-upstream, federation-upstream-set, alternate-exchange, ha-mode (classic mirroring: gone in 4.x).";

    async Task EditPolicyAsync(bool op, RabbitRow? row)
    {
        var vhosts = await VhostNamesAsync();
        string[] applyTo = op ? ["queues", "classic_queues", "quorum_queues", "streams"] : ["all", "queues", "classic_queues", "quorum_queues", "streams", "exchanges"];
        var definition = row?.Values[4] as string is { Length: > 0 } json && JsonNode.Parse(json) is JsonObject d
            ? string.Join('\n', d.Select(kv => $"{kv.Key} = {kv.Value?.ToJsonString().Trim('"')}")) : "";
        var presets = RabbitArguments.PolicyPresets.Where(p => !op || p.Operator).ToList();
        const string Blank = "Nothing: write it below";
        var form = new BrokerFormViewModel(row is null ? op ? "Add an operator policy" : "Add a policy" : $"Edit policy {row.KeyParts[1]}", row is null ? "Add policy" : "Save",
            op ? "Operator policies cap what users' policies set (the lower value wins)." : null)
        {
            BrokerField.Choice("Start from", [Blank, .. presets.Select(p => p.Title)], help: "A common policy: fills in what it applies to and its definition, for you to adjust"),
            BrokerField.Text("Name", row?.KeyParts[1] ?? ""),
            BrokerField.Choice("Virtual host", vhosts, row?.KeyParts[0] ?? VhostFilter),
            BrokerField.Text("Pattern", row?.Values[2] as string ?? "^", mono: true, help: "Regular expression over queue / exchange names"),
            BrokerField.Choice("Apply to", applyTo, row?.Values[3] as string),
            BrokerField.Text("Priority", row?.Values[5]?.ToString() ?? "0"),
            BrokerField.Multiline("Definition", definition, "max-length = 10000", PolicyHelp),
        };
        var preset = Blank;
        form.Changed = f =>
        {
            if (f.Value("Start from") is var chosen && chosen == preset) return; // another field changed (or this one, filling them in)
            preset = chosen;
            if (presets.Find(p => p.Title == chosen) is not { } p) return;
            f["Definition"].Value = p.Definition;
            if (applyTo.Contains(p.ApplyTo)) f["Apply to"].Value = p.ApplyTo;
        };
        form.Validate = f =>
        {
            if (f.Value("Name").Trim().Length == 0) return "Name the policy.";
            if (!int.TryParse(f.Value("Priority"), out _)) return "The priority is a whole number.";
            try { return RabbitArguments.Parse(f.Value("Definition")).Count == 0 ? "A policy needs at least one key." : null; }
            catch (FormatException ex) { return ex.Message; }
        };
        if (!await AskAsync(form)) return;
        var name = form.Value("Name").Trim();
        if (await ActAsync("Save policy", (api, ct) => api.PutPolicyAsync(op, form.Value("Virtual host"), name, form.Value("Pattern"), form.Value("Apply to"),
            int.Parse(form.Value("Priority"), System.Globalization.CultureInfo.InvariantCulture), RabbitArguments.Parse(form.Value("Definition")), ct)))
            Notice = $"Policy {name} saved.";
    }

    async Task SetLimitAsync(bool user, string? owner)
    {
        var form = new BrokerFormViewModel(user ? "Set a user limit" : "Set a virtual host limit", "Set limit")
        {
            user ? BrokerField.Text("User", owner ?? "") : BrokerField.Choice("Virtual host", await VhostNamesAsync(), owner ?? VhostFilter),
            BrokerField.Choice("Limit", user ? ["max-connections", "max-channels"] : ["max-connections", "max-queues"]),
            BrokerField.Text("Value", "", "100", "A whole number; -1 lifts the limit, 0 allows none"),
        };
        var label = user ? "User" : "Virtual host";
        form.Validate = f => f.Value(label).Trim().Length == 0 ? $"Pick the {label.ToLowerInvariant()}." : !long.TryParse(f.Value("Value"), out _) ? "The value is a whole number." : null;
        if (!await AskAsync(form)) return;
        if (await ActAsync("Set limit", (api, ct) => api.SetLimitAsync(user, form.Value(label).Trim(), form.Value("Limit"), long.Parse(form.Value("Value"), System.Globalization.CultureInfo.InvariantCulture), ct)))
            Notice = "Limit set.";
    }

    async Task AddShovelAsync()
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Add a shovel", "Add shovel", "A dynamic shovel moves messages from a source to a destination, on this broker or another (amqp://user:password@host/vhost).")
        {
            BrokerField.Text("Name", ""),
            BrokerField.Choice("Virtual host", vhosts, VhostFilter),
            BrokerField.Text("Source URI", "amqp://", mono: true, help: "amqp:// is this broker"),
            BrokerField.Choice("Source type", ["Queue", "Exchange"]),
            BrokerField.Text("Source", "", "a queue, or an exchange"),
            BrokerField.Text("Source routing key", "", help: "Exchange source only (the shovel binds its own queue with it)"),
            BrokerField.Text("Destination URI", "amqp://", mono: true),
            BrokerField.Choice("Destination type", ["Queue", "Exchange"]),
            BrokerField.Text("Destination", ""),
            BrokerField.Choice("Ack mode", ["on-confirm", "on-publish", "no-ack"], help: "on-confirm: no message is lost; no-ack: fastest, may lose some"),
            BrokerField.Choice("Delete after", ["never", "queue-length"], help: "queue-length: stop after the messages in the queue at the start"),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 || f.Value("Source").Trim().Length == 0 || f.Value("Destination").Trim().Length == 0
            ? "Fill in the name, the source and the destination." : null;
        if (!await AskAsync(form)) return;
        var value = new JsonObject
        {
            ["src-protocol"] = "amqp091", ["src-uri"] = form.Value("Source URI"),
            ["dest-protocol"] = "amqp091", ["dest-uri"] = form.Value("Destination URI"),
            ["ack-mode"] = form.Value("Ack mode"), ["src-delete-after"] = form.Value("Delete after"),
        };
        if (form.Value("Source type") == "Queue") value["src-queue"] = form.Value("Source").Trim();
        else
        {
            value["src-exchange"] = form.Value("Source").Trim();
            value["src-exchange-key"] = form.Value("Source routing key");
        }
        value[form.Value("Destination type") == "Queue" ? "dest-queue" : "dest-exchange"] = form.Value("Destination").Trim();
        var name = form.Value("Name").Trim();
        if (await ActAsync("Add shovel", (api, ct) => api.PutShovelAsync(form.Value("Virtual host"), name, value, ct))) Notice = $"Shovel {name} added.";
    }

    async Task AddUpstreamAsync()
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Add a federation upstream", "Add upstream",
            "Federation links follow a policy (federation-upstream or federation-upstream-set) that names this upstream.")
        {
            BrokerField.Text("Name", ""),
            BrokerField.Choice("Virtual host", vhosts, VhostFilter),
            BrokerField.Text("URI", "", "amqp://user:password@upstream-host/vhost", mono: true),
            BrokerField.Text("Exchange", "", help: "Upstream exchange name (empty: the same as the federated one)"),
            BrokerField.Text("Queue", "", help: "Upstream queue name (empty: the same as the federated one)"),
            BrokerField.Text("Expires (ms)", "", help: "How long the upstream queue lives while the link is down (empty: forever)"),
            BrokerField.Text("Max hops", "1"),
            BrokerField.Choice("Ack mode", ["on-confirm", "on-publish", "no-ack"]),
            BrokerField.Check("Trust user id", false),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 || f.Value("URI").Trim().Length == 0 ? "Fill in the name and the URI." : null;
        if (!await AskAsync(form)) return;
        var value = new JsonObject { ["uri"] = form.Value("URI").Trim(), ["ack-mode"] = form.Value("Ack mode"), ["trust-user-id"] = form.Checked("Trust user id") };
        if (form.Value("Exchange").Trim() is { Length: > 0 } x) value["exchange"] = x;
        if (form.Value("Queue").Trim() is { Length: > 0 } q) value["queue"] = q;
        if (long.TryParse(form.Value("Expires (ms)"), out var expires)) value["expires"] = expires;
        if (int.TryParse(form.Value("Max hops"), out var hops)) value["max-hops"] = hops;
        var name = form.Value("Name").Trim();
        if (await ActAsync("Add upstream", (api, ct) => api.PutUpstreamAsync(form.Value("Virtual host"), name, value, ct))) Notice = $"Upstream {name} added.";
    }
}
