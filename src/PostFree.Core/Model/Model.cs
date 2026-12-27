using System.Text.Json;
using System.Text.Json.Serialization;

namespace PostFree.Core.Model;

public enum RequestKind { Http, GraphQL, WebSocket, Grpc, Sse, SocketIo, Mqtt }

public enum BodyMode { None, Raw, Json, FormUrlEncoded, FormData, Binary, GraphQL }

public enum AuthType { Inherit, None, Basic, Bearer, ApiKey, Digest, Ntlm, OAuth2 }

public sealed class KeyValue
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>FormData only: Value is a file path.</summary>
    public bool IsFile { get; set; }
    public string? Description { get; set; }
    /// <summary>FormData only: this part's Content-Type (default: text/plain for text, guessed from the extension for files).</summary>
    public string? ContentType { get; set; }
    /// <summary>DisabledParams only: the row's position among all params, so it comes back in place.</summary>
    public int? Index { get; set; }

    /// <summary>
    /// <paramref name="enabled"/> in order with each disabled item put back at its index (clamped; ascending, so earlier
    /// inserts make room for later ones). Disabled items without an index go to the end.
    /// </summary>
    public static List<T> Interleave<T>(IEnumerable<T> enabled, IEnumerable<(int? Index, T Item)> disabled)
    {
        List<T> all = [.. enabled];
        foreach (var (index, item) in disabled.OrderBy(d => d.Index ?? int.MaxValue))
            all.Insert(Math.Clamp(index ?? all.Count, 0, all.Count), item);
        return all;
    }
}

public sealed class RequestBody
{
    public BodyMode Mode { get; set; }
    /// <summary>Raw/Json text, or the GraphQL query.</summary>
    public string? Raw { get; set; }
    /// <summary>GraphQL variables as JSON text.</summary>
    public string? GraphQLVariables { get; set; }
    /// <summary>Overrides the Content-Type for Raw/Binary.</summary>
    public string? ContentType { get; set; }
    /// <summary>FormUrlEncoded/FormData fields.</summary>
    public List<KeyValue> Form { get; set; } = [];
    /// <summary>Binary: file path.</summary>
    public string? FilePath { get; set; }
}

/// <summary>Keys in <see cref="Values"/> depend on <see cref="Type"/>; see <see cref="AuthKeys"/>.</summary>
public sealed class AuthConfig
{
    public AuthType Type { get; set; } = AuthType.Inherit;
    public Dictionary<string, string> Values { get; set; } = [];

    public string? Get(string key) => Values.GetValueOrDefault(key);
}

public static class AuthKeys
{
    public const string Username = "username", Password = "password";        // Basic, Digest, Ntlm
    public const string Domain = "domain";                                     // Ntlm
    public const string Token = "token";                                       // Bearer
    public const string Key = "key", Value = "value", In = "in";               // ApiKey (In: header|query)
    public const string GrantType = "grantType";                               // OAuth2: client_credentials|authorization_code|password
    public const string AuthUrl = "authUrl", TokenUrl = "tokenUrl", ClientId = "clientId",
        ClientSecret = "clientSecret", Scope = "scope", RedirectUri = "redirectUri", AccessToken = "accessToken";
}

public enum ScriptStage { PreRequest, PostResponse }

/// <summary>One script of a stage. Runs in list order; disabled steps are skipped.</summary>
public sealed class ScriptStep
{
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>The name, or "Step n" (1-based) for an unnamed step.</summary>
    public string Label(int index) => string.IsNullOrEmpty(Name) ? $"Step {index + 1}" : Name;
}

/// <summary>
/// Pre-request and post-response scripts. A stage that is one plain, enabled, unnamed script is stored as the string
/// (<see cref="PreRequest"/> / <see cref="Test"/>, the original format); anything else as a step list. <see cref="Normalize"/>
/// keeps exactly one of the two per stage and runs on every load and save, so untouched files keep their bytes.
/// </summary>
public sealed class ScriptSet : IJsonOnSerializing, IJsonOnDeserialized
{
    public string? PreRequest { get; set; }
    /// <summary>Post-response script ("test", as in Postman).</summary>
    public string? Test { get; set; }
    public List<ScriptStep>? PreRequestSteps { get; set; }
    public List<ScriptStep>? PostResponseSteps { get; set; }

    /// <summary>The stage as steps (a plain script is one unnamed step). Read-only view: change it through <see cref="SetSteps"/>.</summary>
    public IReadOnlyList<ScriptStep> Steps(ScriptStage stage)
    {
        var (code, steps) = stage == ScriptStage.PreRequest ? (PreRequest, PreRequestSteps) : (Test, PostResponseSteps);
        return steps ?? (string.IsNullOrEmpty(code) ? [] : [new ScriptStep { Code = code }]);
    }

    public void SetSteps(ScriptStage stage, IEnumerable<ScriptStep> steps)
    {
        if (stage == ScriptStage.PreRequest) (PreRequest, PreRequestSteps) = Fold(null, [.. steps]);
        else (Test, PostResponseSteps) = Fold(null, [.. steps]);
    }

    public void Normalize()
    {
        (PreRequest, PreRequestSteps) = Fold(PreRequest, PreRequestSteps);
        (Test, PostResponseSteps) = Fold(Test, PostResponseSteps);
    }

    static (string?, List<ScriptStep>?) Fold(string? code, List<ScriptStep>? steps)
    {
        if (steps is null) return (code, null); // the original format: left exactly as read
        if (!string.IsNullOrEmpty(code)) steps = [new ScriptStep { Code = code }, .. steps]; // hand-merged file with both
        return steps switch
        {
            [] => (null, null),
            [{ Enabled: true } only] when string.IsNullOrEmpty(only.Name) => (string.IsNullOrEmpty(only.Code) ? null : only.Code, null),
            _ => (null, steps),
        };
    }

    void IJsonOnSerializing.OnSerializing() => Normalize();
    void IJsonOnDeserialized.OnDeserialized() => Normalize();
}

/// <summary>Saved response; also what mock servers return.</summary>
public sealed class ResponseExample
{
    public string Name { get; set; } = "";
    public int Status { get; set; } = 200;
    public List<KeyValue> Headers { get; set; } = [];
    public string? Body { get; set; }
}

/// <summary>The JSON Schema of a request's responses with one status.</summary>
public sealed class ResponseSchema
{
    /// <summary>"200", "2XX" (any 2xx) or "default" (any status without its own schema), as OpenAPI keys responses.</summary>
    public string Status { get; set; } = "200";

    /// <summary>The schema, stored as JSON (readable diffs). A JSON string holds schema text that isn't valid JSON yet, kept
    /// as typed until it is fixed.</summary>
    public JsonElement Schema { get; set; }

    /// <summary>The schema for <paramref name="status"/>: its own, else its class ("4XX"), else "default".</summary>
    public static ResponseSchema? For(IEnumerable<ResponseSchema>? schemas, int status) => For(schemas, status, s => s.Status);

    /// <inheritdoc cref="For(IEnumerable{ResponseSchema}?, int)"/>
    public static T? For<T>(IEnumerable<T>? schemas, int status, Func<T, string> statusOf) where T : class
    {
        if (schemas is null) return null;
        var exact = status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var range = $"{status / 100}XX";
        T? byRange = null, byDefault = null;
        foreach (var s in schemas)
        {
            var key = statusOf(s).Trim();
            if (key == exact) return s;
            if (string.Equals(key, range, StringComparison.OrdinalIgnoreCase)) byRange ??= s;
            else if (string.Equals(key, "default", StringComparison.OrdinalIgnoreCase)) byDefault ??= s;
        }
        return byRange ?? byDefault;
    }
}

public sealed class WebSocketSettings
{
    /// <summary>Saved messages the user can (re)send.</summary>
    public List<string> Messages { get; set; } = [];
    public List<string> Subprotocols { get; set; } = [];
}

public sealed class SseSettings
{
    /// <summary>Reconnect when the stream ends or the network fails, after the server's retry delay, with Last-Event-ID.</summary>
    public bool AutoReconnect { get; set; } = true;
}

/// <summary>A Socket.IO connection: where to connect and what to show and send. Engine.IO 4 is Socket.IO v3/v4, 3 is v2.</summary>
public sealed class SocketIoSettings
{
    /// <summary>Namespace to join, e.g. "/admin"; empty: the URL's path, else "/".</summary>
    public string Namespace { get; set; } = "";
    /// <summary>The server's handshake path (its <c>path</c> option).</summary>
    public string Path { get; set; } = "/socket.io";
    /// <summary>Engine.IO protocol: 4 (Socket.IO v3/v4 servers) or 3 (v2 servers, where the client sends the pings).</summary>
    public int EngineIo { get; set; } = 4;
    /// <summary>JSON sent with the namespace connect (the server's <c>socket.handshake.auth</c>; v3/v4 only). Null when none.</summary>
    public string? Auth { get; set; }
    /// <summary>Reconnect with exponential backoff when the connection drops (not after the server disconnects the client).</summary>
    public bool Reconnect { get; set; } = true;
    /// <summary>Show every received event; false: only the enabled <see cref="Listeners"/>.</summary>
    public bool AllEvents { get; set; } = true;
    public List<SocketIoListener> Listeners { get; set; } = [];
    /// <summary>The composer's message.</summary>
    public SocketIoEmit Emit { get; set; } = new();
}

public sealed class SocketIoListener
{
    public string Event { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class SocketIoEmit
{
    public string Event { get; set; } = "message";
    public List<SocketIoArg> Args { get; set; } = [];
    /// <summary>Ask the server for an acknowledgement.</summary>
    public bool Ack { get; set; }
}

/// <summary>One argument of an emit: JSON (sent as is) or text (sent as a string).</summary>
public sealed class SocketIoArg
{
    public string Value { get; set; } = "";
    public bool Json { get; set; } = true;
}

public enum MqttVersion { V311, V5 }

/// <summary>An MQTT connection: broker URL in <see cref="RequestItem.Url"/>, username and password from the request's Basic auth
/// (so they inherit, take variables and stay out of the file like any auth secret).</summary>
public sealed class MqttSettings
{
    public MqttVersion Version { get; set; } = MqttVersion.V5;
    /// <summary>Empty: a new random id per connect.</summary>
    public string ClientId { get; set; } = "";
    /// <summary>Clean start (MQTT 5) / clean session (3.1.1).</summary>
    public bool CleanStart { get; set; } = true;
    /// <summary>0 = no keep-alive.</summary>
    public int KeepAliveSeconds { get; set; } = 60;
    /// <summary>Reconnect after a dropped connection, with exponential backoff and jitter, and subscribe again.</summary>
    public bool AutoReconnect { get; set; }
    public List<MqttSubscription> Subscriptions { get; set; } = [];
    /// <summary>The publish composer.</summary>
    public MqttMessageSettings Publish { get; set; } = new();
    /// <summary>Last will, published by the broker when the connection drops. Null when none.</summary>
    public MqttMessageSettings? Will { get; set; }
}

public sealed class MqttSubscription
{
    /// <summary>Topic filter; <c>+</c> and <c>#</c> wildcards.</summary>
    public string Topic { get; set; } = "";
    /// <summary>0, 1 or 2.</summary>
    public int Qos { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>A message to publish (the composer, or the last will).</summary>
public sealed class MqttMessageSettings
{
    public string Topic { get; set; } = "";
    /// <summary>Text, sent as UTF-8.</summary>
    public string Payload { get; set; } = "";
    /// <summary>0, 1 or 2.</summary>
    public int Qos { get; set; }
    public bool Retain { get; set; }
    /// <summary>MQTT 5 content type. Null when unset.</summary>
    public string? ContentType { get; set; }
    /// <summary>MQTT 5 user properties. Null when none.</summary>
    public List<KeyValue>? UserProperties { get; set; }
}

public sealed class GrpcSettings
{
    /// <summary>Fully qualified, e.g. "greet.Greeter".</summary>
    public string Service { get; set; } = "";
    public string Method { get; set; } = "";
    /// <summary>True: discover via server reflection. False: use <see cref="ProtoFiles"/>.</summary>
    public bool UseReflection { get; set; } = true;
    /// <summary>.proto paths, relative to the workspace root or absolute.</summary>
    public List<string> ProtoFiles { get; set; } = [];
    /// <summary>Request message as JSON (streaming: one JSON message per line).</summary>
    public string Message { get; set; } = "{}";
    public bool Plaintext { get; set; }
    /// <summary>Extra directories .proto imports resolve against, relative to the workspace root or absolute. Null when none.</summary>
    public List<string>? ImportPaths { get; set; }
    /// <summary>Deadline in seconds for unary and server-streaming calls: null = 30, 0 = none.</summary>
    public int? TimeoutSeconds { get; set; }
    /// <summary>Accept any server certificate (local development). Written only when set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkipTlsVerify { get; set; }
}

public abstract class TreeItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Seq { get; set; }
    public string? Description { get; set; }
    public AuthConfig Auth { get; set; } = new();
    public ScriptSet Scripts { get; set; } = new();

    [JsonIgnore] public Folder? Parent { get; set; }
    /// <summary>Folder: its directory. Request: its .req.json file.</summary>
    [JsonIgnore] public string Path { get; set; } = "";

    /// <summary>Walks up through Inherit to the effective auth (None if nothing set).</summary>
    public AuthConfig EffectiveAuth() => AuthOwner()?.Auth ?? new AuthConfig { Type = AuthType.None };

    /// <summary>The item whose auth <see cref="EffectiveAuth"/> returns (this or the nearest non-Inherit ancestor); null if none.</summary>
    public TreeItem? AuthOwner()
    {
        for (TreeItem? i = this; i is not null; i = i.Parent)
            if (i.Auth.Type != AuthType.Inherit) return i;
        return null;
    }

    /// <summary>Root collection → ... → this.</summary>
    public IReadOnlyList<TreeItem> Chain()
    {
        var chain = new List<TreeItem>();
        for (TreeItem? i = this; i is not null; i = i.Parent) chain.Add(i);
        chain.Reverse();
        return chain;
    }

    [JsonIgnore] public Folder Collection => Parent is null ? (Folder)this : Parent.Collection;
}

/// <summary>A collection is a root folder (Parent == null). Stored as folder.json in its directory.</summary>
public sealed class Folder : TreeItem
{
    /// <summary>Collection variables (root only).</summary>
    public List<KeyValue> Variables { get; set; } = [];

    [JsonIgnore] public List<Folder> Folders { get; } = [];
    [JsonIgnore] public List<RequestItem> Requests { get; } = [];
}

public sealed class RequestItem : TreeItem
{
    public RequestKind Kind { get; set; } = RequestKind.Http;
    public string Method { get; set; } = "GET";
    /// <summary>Http/GraphQL/Sse: URL. WebSocket: ws(s):// URL. Grpc: host address, e.g. https://localhost:5001.</summary>
    public string Url { get; set; } = "";
    /// <summary>Disabled query params: kept here because the URL holds only the enabled ones. Null when there are none.</summary>
    public List<KeyValue>? DisabledParams { get; set; }
    /// <summary>Values of the URL's <c>:name</c> path segments (<see cref="Http.PathVariables"/>). Null when there are none.</summary>
    public List<KeyValue>? PathVariables { get; set; }

    /// <summary><see cref="Url"/> with its path variables filled in (not yet resolved).</summary>
    public string UrlWithPathVariables() => Http.PathVariables.Apply(Url, PathVariables);
    /// <summary>Http headers, WebSocket handshake headers, or gRPC metadata.</summary>
    public List<KeyValue> Headers { get; set; } = [];
    public RequestBody Body { get; set; } = new();
    public List<ResponseExample> Examples { get; set; } = [];
    /// <summary>JSON Schemas of the responses by status, as in OpenAPI; examples are checked against the one for their status.
    /// Null when there are none.</summary>
    public List<ResponseSchema>? ResponseSchemas { get; set; }
    public WebSocketSettings? WebSocket { get; set; }
    public GrpcSettings? Grpc { get; set; }
    public SseSettings? Sse { get; set; }
    public SocketIoSettings? SocketIo { get; set; }
    public MqttSettings? Mqtt { get; set; }
    /// <summary>Http/GraphQL/Sse overrides of the app-wide defaults. Null when none is set.</summary>
    public RequestSettings? Settings { get; set; }
}

/// <summary>Per-request overrides of Preferences → Requests (Http/GraphQL). A null field uses the app-wide value.</summary>
public sealed class RequestSettings
{
    /// <summary>0 = no timeout.</summary>
    public int? TimeoutMs { get; set; }
    public bool? FollowRedirects { get; set; }
    public int? MaxRedirects { get; set; }
    public bool? ValidateCertificates { get; set; }
    /// <summary>"Default", "1.1", "2" or "3".</summary>
    public string? HttpVersion { get; set; }

    [JsonIgnore]
    public bool IsEmpty => TimeoutMs is null && FollowRedirects is null && MaxRedirects is null && ValidateCertificates is null && HttpVersion is null;
}

public sealed class EnvVariable
{
    public string Key { get; set; } = "";
    /// <summary>Shared (committed) value. Empty for secrets; real value lives in local state.</summary>
    public string Value { get; set; } = "";
    public bool Secret { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class EnvironmentModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>The collection it's locked to: it applies only to that collection's requests. Null: every collection.</summary>
    public Guid? CollectionId { get; set; }
    public List<EnvVariable> Variables { get; set; } = [];

    /// <summary>Whether its values apply to requests of <paramref name="collection"/> (<see cref="CollectionId"/>).</summary>
    public bool AppliesTo(Folder collection) => CollectionId is not { } id || id == collection.Id;

    [JsonIgnore] public string Path { get; set; } = "";
    /// <summary>Its folder under environments/ ("staging/eu"), "" at the top; from the file's place, not stored in it.</summary>
    [JsonIgnore] public string Folder { get; set; } = "";
    /// <summary>"staging / eu / Frankfurt" where a list shows environments of every folder at once.</summary>
    [JsonIgnore] public string Display => Folder.Length == 0 ? Name : Folder.Replace("/", " / ", StringComparison.Ordinal) + " / " + Name;
    /// <summary>
    /// The shared variables of the folders it is in (<see cref="EnvironmentFolderVariables"/>), outer folder first: they apply under
    /// its own variables, which win. Set by the store (<c>WorkspaceStore.ApplyFolderVariables</c>), not stored in the file.
    /// </summary>
    [JsonIgnore] public IReadOnlyList<EnvVariable> Inherited { get; set; } = [];
}

/// <summary>
/// Variables shared by every environment in a folder of environments (<c>environments/&lt;folder&gt;/folder.vars.json</c>), and by
/// those in its subfolders; an environment's own variable of the same name wins. Plain shared values: secrets belong in environments.
/// </summary>
public sealed class EnvironmentFolderVariables
{
    public List<EnvVariable> Variables { get; set; } = [];

    /// <summary>The folder under environments/ ("staging/eu").</summary>
    [JsonIgnore] public string Folder { get; set; } = "";
    [JsonIgnore] public string Path { get; set; } = "";
}

/// <summary>Scheduled collection run. Stored in monitors/&lt;name&gt;.monitor.json; run by the server (and the desktop app while open).</summary>
public sealed class MonitorModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid CollectionId { get; set; }
    /// <summary>Optional: run only this folder.</summary>
    public Guid? FolderId { get; set; }
    public Guid? EnvironmentId { get; set; }
    public int IntervalMinutes { get; set; } = 60;
    public bool Enabled { get; set; } = true;

    [JsonIgnore] public string Path { get; set; } = "";
}

public sealed class WorkspaceInfo
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public List<KeyValue> Globals { get; set; } = [];
}

public sealed class Workspace
{
    public required string Root { get; init; }
    public required WorkspaceInfo Info { get; set; }
    public List<Folder> Collections { get; } = [];
    public List<EnvironmentModel> Environments { get; } = [];
    /// <summary>Shared variables of environment folders (only folders that have some).</summary>
    public List<EnvironmentFolderVariables> EnvironmentFolders { get; } = [];
    public List<MonitorModel> Monitors { get; } = [];
    /// <summary>Infrastructure inventory values ({{infra.&lt;slug&gt;.ip}}...), the lowest-priority variables; replaced as a whole by the app.</summary>
    [JsonIgnore] public IReadOnlyDictionary<string, string> Infra { get; set; } = new Dictionary<string, string>();

    public IEnumerable<TreeItem> AllItems() => Collections.SelectMany(Flatten);

    static IEnumerable<TreeItem> Flatten(Folder f) =>
        new TreeItem[] { f }.Concat(f.Requests).Concat(f.Folders.SelectMany(Flatten));
}
