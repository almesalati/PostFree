using System.Text.Json.Serialization;

namespace PostFree.Core.Brokers;

// Message brokers on disk, under <workspace>/brokers/ (WorkspaceStore.Brokers.cs):
//   <group>/group.json               a group (folder) of brokers; groups nest
//   [<group>/]<name>.broker.json     a RabbitMQ broker (never its password: that lives in .postfree/state.json)
// Property order is the on-disk key order and is pinned by a test: append new properties, never reorder.

/// <summary>
/// A RabbitMQ broker: its management HTTP API (everything the management UI shows) and, for the live tail, publishing with
/// confirms and the firehose tracer, its AMQP 0-9-1 listener. Text fields may hold <c>{{variables}}</c> of the active environment.
/// </summary>
public sealed class BrokerModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Management API base, such as <c>http://localhost:15672</c> (the <c>/api</c> suffix is optional).</summary>
    public string ApiUrl { get; set; } = "http://localhost:15672";
    /// <summary>AMQP listener (<c>amqp://host:5672</c>, <c>amqps://…</c>); null: the API host on 5672 (5671 for https).</summary>
    public string? AmqpUrl { get; set; }
    public string? Username { get; set; }
    /// <summary>The virtual host lists start on (null: all of them).</summary>
    public string? Vhost { get; set; }
    /// <summary>Accept any TLS certificate (a self-signed lab broker). Off by default.</summary>
    public bool TlsSkipVerify { get; set; }
    /// <summary>A CA certificate (PEM) to trust in addition to the system's: absolute, or relative to the workspace folder.</summary>
    public string? CaCertificate { get; set; }
    public int Seq { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    /// <summary>The group it is in (<see cref="BrokerList.Root"/> at the top level).</summary>
    [JsonIgnore] public BrokerGroup? Group { get; set; }

    /// <summary>"localhost:15672" for the pane and tab headers.</summary>
    [JsonIgnore] public string Summary => Uri.TryCreate(ApiUrl, UriKind.Absolute, out var u) ? u.Authority : ApiUrl;
}

/// <summary>A broker as it is reached now: variables resolved, the password from local state.</summary>
public sealed record BrokerTarget(Uri ApiUrl, Uri AmqpUrl, string? Username, string? Password, bool TlsSkipVerify, string? CaCertificate)
{
    /// <summary>Resolves <paramref name="broker"/>'s fields with <paramref name="resolve"/>; a relative CA file is taken from <paramref name="workspaceRoot"/>.</summary>
    /// <exception cref="ArgumentException">The API or AMQP URL isn't an absolute http(s) / amqp(s) URL.</exception>
    public static BrokerTarget From(BrokerModel broker, string? password, Func<string, string> resolve, string workspaceRoot)
    {
        string? R(string? s) => string.IsNullOrEmpty(s) ? s : resolve(s);
        var apiText = R(broker.ApiUrl)?.Trim() ?? "";
        if (!Uri.TryCreate(apiText, UriKind.Absolute, out var api) || api.Scheme is not ("http" or "https"))
            throw new ArgumentException($"The management API URL \"{apiText}\" isn't an http(s) URL, such as http://localhost:15672.");
        var path = api.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        api = new UriBuilder(api) { Path = path + "/api/" }.Uri;
        Uri amqp;
        if (R(broker.AmqpUrl)?.Trim() is { Length: > 0 } amqpText)
        {
            if (!Uri.TryCreate(amqpText, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("amqp" or "amqps"))
                throw new ArgumentException($"The AMQP URL \"{amqpText}\" isn't an amqp(s) URL, such as amqp://localhost:5672.");
            amqp = parsed;
        }
        else amqp = new Uri(api.Scheme == "https" ? $"amqps://{api.Host}:5671" : $"amqp://{api.Host}:5672");
        var ca = R(broker.CaCertificate);
        if (!string.IsNullOrEmpty(ca) && !System.IO.Path.IsPathRooted(ca)) ca = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspaceRoot, ca));
        return new(api, amqp, R(broker.Username), R(password), broker.TlsSkipVerify, string.IsNullOrEmpty(ca) ? null : ca);
    }
}

/// <summary>A group of brokers: a folder of brokers and other groups. Identity is <see cref="Id"/>; the directory name follows the name.</summary>
public sealed class BrokerGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Seq { get; set; }
    /// <summary>Defaults for a new broker made in this group (or a group inside it, unless that one sets its own); omitted when unset.</summary>
    public string? DefaultApiUrl { get; set; }
    public string? DefaultUsername { get; set; }
    public string? DefaultVhost { get; set; }

    /// <summary>A copy to edit and save (a rename, a move, new defaults); the tree's object stays as it is until the reload.</summary>
    public BrokerGroup Copy() => new()
    {
        Id = Id, Name = Name, Seq = Seq, DefaultApiUrl = DefaultApiUrl, DefaultUsername = DefaultUsername, DefaultVhost = DefaultVhost, Path = Path,
    };

    /// <summary>The nearest value along this group and the groups it is in.</summary>
    public string? Nearest(Func<BrokerGroup, string?> pick)
    {
        for (var g = this; g is not null; g = g.Parent)
            if (pick(g) is { Length: > 0 } value) return value;
        return null;
    }

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public BrokerGroup? Parent { get; set; }
    [JsonIgnore] public List<BrokerGroup> Groups { get; } = [];
    [JsonIgnore] public List<BrokerModel> Brokers { get; } = [];
}

/// <summary>Everything under brokers/, in order: the top level is an unnamed root group.</summary>
public sealed class BrokerList
{
    public BrokerGroup Root { get; } = new();
    /// <summary>Every broker, depth-first in tree order (groups first, then the group's own brokers).</summary>
    public List<BrokerModel> Brokers { get; } = [];
    /// <summary>Files that could not be read (skipped, not fatal).</summary>
    public List<string> Notices { get; } = [];

    public BrokerModel? Find(Guid id) => Brokers.FirstOrDefault(b => b.Id == id);

    /// <summary>Every group below the root, depth-first.</summary>
    public IEnumerable<BrokerGroup> AllGroups() => Walk(Root).Skip(1);

    static IEnumerable<BrokerGroup> Walk(BrokerGroup g) => g.Groups.SelectMany(Walk).Prepend(g);
}
