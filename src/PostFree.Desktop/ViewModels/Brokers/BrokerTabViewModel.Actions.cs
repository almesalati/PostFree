using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>The toolbar actions of each list of a broker tab, and the admin forms (users, virtual hosts, permissions, policies, limits, flags, plugins).</summary>
public sealed partial class BrokerTabViewModel
{
    static (string Vhost, string Name) VN(RabbitRow r) => (r.KeyParts[0], r.KeyParts[1]);

    static BrokerAction Act(string title, string icon, Func<Task> run, bool danger = false) => new(title, icon, new AsyncRelayCommand(run), danger);

    void AddActions()
    {
        Queues.Actions.AddRange(
        [
            Act("Add queue…", "Add", () => AddQueueAsync(VhostFilter)),
            Act("Open", "Open", () => Queues.SelectedRow is { } r ? Open(BrokerObjectKind.Queue, r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask),
            Act("Purge…", "Broom", () => PurgeQueuesAsync([.. Queues.SelectedRows().Select(VN)]), danger: true),
            Act("Delete…", "Delete", () => DeleteQueuesAsync([.. Queues.SelectedRows().Select(VN)]), danger: true),
        ]);
        Exchanges.Actions.AddRange(
        [
            Act("Add exchange…", "Add", () => AddExchangeAsync(VhostFilter)),
            Act("Open", "Open", () => Exchanges.SelectedRow is { } r ? Open(BrokerObjectKind.Exchange, r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask),
            Act("Publish…", "Send", () => Exchanges.SelectedRow is { } r ? PublishAsync(r.KeyParts[0], r.KeyParts[1]) : Task.CompletedTask),
            Act("Delete…", "Delete", () => DeleteExchangesAsync([.. Exchanges.SelectedRows().Select(VN).Where(e => e.Name.Length > 0 && !e.Name.StartsWith("amq.", StringComparison.Ordinal))]), danger: true),
        ]);
        Connections.Actions.AddRange(
        [
            Act("Open", "Open", () => Connections.SelectedRow is { } r ? Open(BrokerObjectKind.Connection, null, r.Key) : Task.CompletedTask),
            Act("Close…", "PlugDisconnected", () => CloseConnectionsAsync([.. Connections.SelectedRows().Select(r => r.Key)]), danger: true),
        ]);
        Channels.Actions.Add(Act("Open", "Open", () => Channels.SelectedRow is { } r ? Open(BrokerObjectKind.Channel, null, r.Key) : Task.CompletedTask));
        Nodes.Actions.Add(Act("Open", "Open", () => Nodes.SelectedRow is { } r ? Open(BrokerObjectKind.Node, null, r.Key) : Task.CompletedTask));
        Shovels.Actions.AddRange(
        [
            Act("Add shovel…", "Add", AddShovelAsync),
            Act("Restart", "ArrowClockwise", () => ForSelected(Shovels, "Restart shovel", (api, r, ct) => api.RestartShovelAsync(r.KeyParts[0], r.KeyParts[1], ct))),
            Act("Delete…", "Delete", () => ForSelected(Shovels, "Delete shovel", (api, r, ct) => api.DeleteShovelAsync(r.KeyParts[0], r.KeyParts[1], ct), confirm: true), danger: true),
        ]);
        // NOTE: no Restart on federation links (the API restarts a link per node); deleting and re-adding the upstream does it.
        Upstreams.Actions.AddRange(
        [
            Act("Add upstream…", "Add", AddUpstreamAsync),
            Act("Delete…", "Delete", () => ForSelected(Upstreams, "Delete upstream", (api, r, ct) => api.DeleteUpstreamAsync(r.KeyParts[0], r.KeyParts[1], ct), confirm: true), danger: true),
        ]);

        var s = AdminSections.ToDictionary(t => t.Spec.Title);
        s[RabbitTables.Users.Title].Actions.AddRange(
        [
            Act("Add user…", "PersonAdd", () => EditUserAsync(null)),
            Act("Edit…", "Edit", () => s[RabbitTables.Users.Title].SelectedRow is { } r ? EditUserAsync(r) : Task.CompletedTask),
            Act("Delete…", "Delete", () => ForSelected(s[RabbitTables.Users.Title], "Delete user", (api, r, ct) => api.DeleteAsync($"users/{RabbitApi.E(r.Key)}", ct), confirm: true), danger: true),
        ]);
        s[RabbitTables.Vhosts.Title].Actions.AddRange(
        [
            Act("Add virtual host…", "Add", () => EditVhostAsync(null)),
            Act("Edit…", "Edit", () => s[RabbitTables.Vhosts.Title].SelectedRow is { } r ? EditVhostAsync(r) : Task.CompletedTask),
            Act("Delete…", "Delete", () => ForSelected(s[RabbitTables.Vhosts.Title], "Delete virtual host", (api, r, ct) => api.DeleteAsync($"vhosts/{RabbitApi.E(r.Key)}", ct),
                confirm: true, warning: "Every queue, exchange, binding and message in it is deleted too."), danger: true),
        ]);
        s[RabbitTables.Permissions.Title].Actions.AddRange(
        [
            Act("Set permissions…", "LockOpen", () => SetPermissionsAsync(s[RabbitTables.Permissions.Title].SelectedRow)),
            Act("Clear…", "Delete", () => ForSelected(s[RabbitTables.Permissions.Title], "Clear permissions",
                (api, r, ct) => api.DeleteAsync($"permissions/{RabbitApi.E(r.KeyParts[1])}/{RabbitApi.E(r.KeyParts[0])}", ct), confirm: true), danger: true),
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
                Act("Edit…", "Edit", () => table.SelectedRow is { } r ? EditPolicyAsync(op, r) : Task.CompletedTask),
                Act("Delete…", "Delete", () => ForSelected(table, "Delete policy", (api, r, ct) => api.DeleteAsync($"{path}/{RabbitApi.E(r.KeyParts[0])}/{RabbitApi.E(r.KeyParts[1])}", ct), confirm: true), danger: true),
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

    async Task SetPermissionsAsync(RabbitRow? row)
    {
        var vhosts = await VhostNamesAsync();
        var form = new BrokerFormViewModel("Set permissions", "Set permissions", "Regular expressions over resource names: .* allows all, an empty one none.")
        {
            BrokerField.Text("User", row?.KeyParts[0] ?? ""),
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
        var form = new BrokerFormViewModel(row is null ? op ? "Add an operator policy" : "Add a policy" : $"Edit policy {row.KeyParts[1]}", row is null ? "Add policy" : "Save",
            op ? "Operator policies cap what users' policies set (the lower value wins)." : null)
        {
            BrokerField.Text("Name", row?.KeyParts[1] ?? ""),
            BrokerField.Choice("Virtual host", vhosts, row?.KeyParts[0] ?? VhostFilter),
            BrokerField.Text("Pattern", row?.Values[2] as string ?? "^", mono: true, help: "Regular expression over queue / exchange names"),
            BrokerField.Choice("Apply to", applyTo, row?.Values[3] as string),
            BrokerField.Text("Priority", row?.Values[5]?.ToString() ?? "0"),
            BrokerField.Multiline("Definition", definition, "max-length = 10000", PolicyHelp),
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
