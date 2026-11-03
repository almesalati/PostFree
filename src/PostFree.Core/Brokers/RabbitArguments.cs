using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Brokers;

/// <summary>An optional x-argument of a queue or exchange, with the queue types it applies to (empty: exchanges).</summary>
public sealed record RabbitArgument(string Name, string Help, params string[] QueueTypes);

/// <summary>A policy to start from: what it applies to and its definition as <c>key = value</c> lines; <see cref="Operator"/>: an operator policy may set it.</summary>
public sealed record RabbitPolicyPreset(string Title, string ApplyTo, string Definition, bool Operator = false);

/// <summary>The x-arguments the management UI offers when adding a queue or exchange, and the text form the dialogs edit them in.</summary>
public static class RabbitArguments
{
    public static readonly string[] QueueTypes = ["classic", "quorum", "stream"];

    public static readonly RabbitArgument[] Queue =
    [
        new("x-message-ttl", "How long (ms) a message can stay in the queue before it is discarded or dead-lettered.", "classic", "quorum"),
        new("x-expires", "How long (ms) the queue can be unused before it is deleted.", "classic", "quorum"),
        new("x-max-length", "How many ready messages the queue holds before it drops or rejects (x-overflow).", "classic", "quorum"),
        new("x-max-length-bytes", "Total body size of ready messages the queue holds (streams: the size the stream is kept to).", "classic", "quorum", "stream"),
        new("x-overflow", "When full: drop-head, reject-publish or reject-publish-dlx (classic only).", "classic", "quorum"),
        new("x-dead-letter-exchange", "Exchange that rejected or expired messages are republished to.", "classic", "quorum"),
        new("x-dead-letter-routing-key", "Routing key for dead-lettered messages (default: their own).", "classic", "quorum"),
        new("x-dead-letter-strategy", "at-most-once or at-least-once (quorum; at-least-once needs x-overflow=reject-publish).", "quorum"),
        new("x-single-active-consumer", "true: only one consumer receives at a time; the others take over if it goes.", "classic", "quorum"),
        new("x-max-priority", "Highest message priority the queue supports (1-255; 1-10 recommended).", "classic"),
        new("x-delivery-limit", "How many times a message is delivered before it is dropped or dead-lettered.", "quorum"),
        new("x-initial-cluster-size", "How many nodes the queue's replicas start on.", "quorum", "stream"),
        new("x-queue-leader-locator", "Where the leader is placed: client-local or balanced.", "quorum", "stream"),
        new("x-max-age", "How long a stream keeps messages: 7D, 12h, 30m, 10s (Y, M, D, h, m, s).", "stream"),
        new("x-stream-max-segment-size-bytes", "Size of a stream's segment files on disk.", "stream"),
        new("x-stream-filter-size-bytes", "Size of the Bloom filter of stream filtering (16-255).", "stream"),
    ];

    public static readonly RabbitArgument[] Exchange =
    [
        new("alternate-exchange", "Messages this exchange can't route go to that exchange instead."),
    ];

    /// <summary>Common policies, filled into the policy form for the values to be adjusted.</summary>
    public static readonly RabbitPolicyPreset[] PolicyPresets =
    [
        new("Dead-letter rejected and expired messages", "queues", "dead-letter-exchange = dead-letters"),
        new("Message TTL (1 minute)", "queues", "message-ttl = 60000", Operator: true),
        new("Max length, drop the oldest", "queues", "max-length = 10000\noverflow = drop-head", Operator: true),
        new("Max length, reject new messages", "queues", "max-length = 10000\noverflow = reject-publish", Operator: true),
        new("Max size (100 MB)", "queues", "max-length-bytes = 104857600", Operator: true),
        new("Delete unused queues (30 minutes)", "queues", "expires = 1800000", Operator: true),
        new("Quorum delivery limit, then dead-letter", "quorum_queues", "delivery-limit = 20\ndead-letter-exchange = dead-letters"),
        new("Balance queue leaders across nodes", "queues", "queue-leader-locator = balanced"),
        new("Stream retention (7 days)", "streams", "max-age = 7D\nstream-max-segment-size-bytes = 500000000"),
        new("Alternate exchange for unroutable messages", "exchanges", "alternate-exchange = unrouted"),
        new("Federate from every upstream", "exchanges", "federation-upstream-set = all"),
    ];

    /// <summary>One line per argument a queue of <paramref name="type"/> accepts, for the dialog's help.</summary>
    public static string HelpFor(string? type) => string.Join('\n', (type is null ? Exchange : Queue.Where(a => a.QueueTypes.Contains(type)))
        .Select(a => $"{a.Name}: {a.Help}"));

    /// <summary>
    /// Arguments as typed: a JSON object, or <c>name = value</c> lines (whole numbers become numbers, true / false booleans, the rest
    /// text; quotes keep a value text). Blank lines and lines starting with # are skipped.
    /// </summary>
    /// <exception cref="FormatException">A line without "=", or JSON that isn't an object.</exception>
    public static JsonObject Parse(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.StartsWith('{'))
        {
            try { return JsonNode.Parse(text) as JsonObject ?? throw new FormatException("The arguments must be a JSON object."); }
            catch (JsonException ex) { throw new FormatException($"Arguments: {ex.Message}", ex); }
        }
        JsonObject args = [];
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) throw new FormatException($"Arguments: \"{line}\" isn't name = value.");
            var (name, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            args[name] = value switch
            {
                "true" or "false" => JsonValue.Create(value == "true"),
                _ when long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => JsonValue.Create(n),
                _ when value.Length >= 2 && value[0] == '"' && value[^1] == '"' => JsonValue.Create(value[1..^1]),
                _ => JsonValue.Create(value),
            };
        }
        return args;
    }
}
