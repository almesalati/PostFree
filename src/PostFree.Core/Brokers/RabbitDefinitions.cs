using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Brokers;

public enum DefinitionChangeKind { Added, Changed, Unchanged }

/// <summary>One object of a definitions file against the broker: its category ("queues"), its name, and what an import would do.</summary>
public sealed record DefinitionChange(string Category, string Name, DefinitionChangeKind Kind);

/// <summary>The preview before a definitions import: what is new, what changes and what stays as it is.</summary>
public static class RabbitDefinitions
{
    /// <summary>The categories of a definitions file and the fields that identify an object in each (a binding: all of it).</summary>
    // NOTE: a binding is identified by all of its fields, so it is only ever Added or Unchanged, and objects only on the broker
    // aren't listed (an import never deletes them). A "would remain" list is the upgrade if a full sync preview is wanted.
    static readonly (string Category, string[] Key)[] Categories =
    [
        ("users", ["name"]), ("vhosts", ["name"]), ("permissions", ["user", "vhost"]), ("topic_permissions", ["user", "vhost", "exchange"]),
        ("parameters", ["component", "vhost", "name"]), ("global_parameters", ["name"]), ("policies", ["vhost", "name"]),
        ("queues", ["vhost", "name"]), ("exchanges", ["vhost", "name"]),
        ("bindings", ["vhost", "source", "destination_type", "destination", "routing_key", "arguments"]),
    ];

    /// <summary>
    /// Compares <paramref name="incoming"/> (a file) with <paramref name="current"/> (the broker's export, same scope). An import adds
    /// and updates; it never deletes, so objects only on the broker are not listed.
    /// </summary>
    /// <exception cref="JsonException">Either text isn't a JSON object.</exception>
    public static List<DefinitionChange> Diff(string current, string incoming)
    {
        var now = JsonNode.Parse(current) as JsonObject ?? throw new JsonException("The broker's definitions aren't a JSON object.");
        var file = JsonNode.Parse(incoming) as JsonObject ?? throw new JsonException("The file isn't a definitions file (a JSON object).");
        List<DefinitionChange> changes = [];
        foreach (var (category, key) in Categories)
        {
            if (file[category] is not JsonArray items) continue;
            Dictionary<string, JsonNode> existing = new(StringComparer.Ordinal);
            if (now[category] is JsonArray have)
                foreach (var item in have.OfType<JsonObject>()) existing.TryAdd(Identity(item, key), item);
            foreach (var item in items.OfType<JsonObject>())
            {
                var id = Identity(item, key);
                var kind = !existing.TryGetValue(id, out var was) ? DefinitionChangeKind.Added
                    : JsonNode.DeepEquals(Comparable(was), Comparable(item)) ? DefinitionChangeKind.Unchanged : DefinitionChangeKind.Changed;
                changes.Add(new DefinitionChange(category, Name(item, key), kind));
            }
        }
        return changes;
    }

    static string Identity(JsonObject item, string[] key) => string.Join('\u001f', key.Select(k => item[k]?.ToJsonString() ?? ""));

    static string Name(JsonObject item, string[] key) => string.Join(" · ", key.Where(k => k != "arguments")
        .Select(k => item[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : item[k]?.ToJsonString()).Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>Fields the broker adds on export but a file may leave out (or the reverse) don't count as a change.</summary>
    static JsonNode Comparable(JsonNode node)
    {
        var copy = node.DeepClone().AsObject();
        foreach (var volatileField in new[] { "limits", "metadata", "hashing_algorithm" }) copy.Remove(volatileField);
        return copy;
    }
}
