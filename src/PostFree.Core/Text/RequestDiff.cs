using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Text;

public enum FieldChangeKind { Added, Removed, Modified }

/// <summary>One changed field. <paramref name="Masked"/>: a secret-looking value; Old/New hold <see cref="RequestDiff.Hidden"/>
/// (or null for the side it's missing on) and the view shows just "changed".</summary>
public sealed record FieldChange(string Path, string? Old, string? New, FieldChangeKind Kind, bool Masked = false);

public enum ItemKind { Request, Folder, Environment, Workspace, Monitor }

/// <summary>The field changes of one item file and what the item is: its name and, for a request, its kind, method and URL
/// (the newer side's).</summary>
public sealed record ItemDiff(ItemKind Kind, string Name, RequestKind RequestKind, string? Method, string? Url, IReadOnlyList<FieldChange> Changes);

/// <summary>
/// Semantic diff of two versions of a workspace item file (request, folder/collection, environment, workspace, monitor), for the
/// diff view's Changes mode. Paths read like "Headers › Authorization". Secret-looking values are never returned raw.
/// </summary>
public static class RequestDiff
{
    public const string Separator = " › ", Hidden = "••••••";

    /// <summary>Changes from <paramref name="oldJson"/> to <paramref name="newJson"/> (null: the file didn't exist on that side).
    /// Empty when the kind of file isn't known or a side isn't valid JSON (e.g. conflict markers): show the text diff instead.</summary>
    public static IReadOnlyList<FieldChange> Compare(string relativePath, string? oldJson, string? newJson) =>
        Diff(relativePath, oldJson, newJson)?.Changes ?? [];

    /// <summary>
    /// As <see cref="Compare"/> plus what the item is (for a readable header), from one parse. Null when the kind of file isn't
    /// known or a side isn't valid JSON. A side that doesn't exist (an added or deleted item) lists only what differs from a new
    /// item's defaults: no "Kind Http", "Auth Inherit" or "Body None".
    /// </summary>
    public static ItemDiff? Diff(string relativePath, string? oldJson, string? newJson)
    {
        var name = Path.GetFileName(relativePath.Replace('\\', '/'));
        var d = new Differ { OneSided = oldJson is null || newJson is null };
        try
        {
            if (name.EndsWith(WorkspaceStore.RequestExt, StringComparison.OrdinalIgnoreCase))
            {
                RequestItem? a = Parse<RequestItem>(oldJson), b = Parse<RequestItem>(newJson);
                d.Request(a, b);
                var r = b ?? a;
                return new(ItemKind.Request, r?.Name ?? "", r?.Kind ?? RequestKind.Http, r?.Method, r?.Url, d.Changes);
            }
            if (name.Equals(WorkspaceStore.FolderFile, StringComparison.OrdinalIgnoreCase))
            {
                Folder? a = Parse<Folder>(oldJson), b = Parse<Folder>(newJson);
                d.Folder(a, b);
                return Item(ItemKind.Folder, (b ?? a)?.Name, d);
            }
            if (name.EndsWith(WorkspaceStore.EnvExt, StringComparison.OrdinalIgnoreCase))
            {
                EnvironmentModel? a = Parse<EnvironmentModel>(oldJson), b = Parse<EnvironmentModel>(newJson);
                d.Environment(a, b);
                return Item(ItemKind.Environment, (b ?? a)?.Name, d);
            }
            if (name.Equals(WorkspaceStore.WorkspaceFile, StringComparison.OrdinalIgnoreCase))
            {
                WorkspaceInfo? a = Parse<WorkspaceInfo>(oldJson), b = Parse<WorkspaceInfo>(newJson);
                d.Value("Name", a?.Name, b?.Name);
                d.Pairs("Globals", a?.Globals, b?.Globals, false);
                return Item(ItemKind.Workspace, (b ?? a)?.Name, d);
            }
            if (name.EndsWith(WorkspaceStore.MonitorExt, StringComparison.OrdinalIgnoreCase))
            {
                MonitorModel? a = Parse<MonitorModel>(oldJson), b = Parse<MonitorModel>(newJson);
                d.Node("", ToNode(a), ToNode(b));
                return Item(ItemKind.Monitor, (b ?? a)?.Name, d);
            }
        }
        catch (JsonException) { }
        return null;

        static ItemDiff Item(ItemKind kind, string? name, Differ d) => new(kind, name ?? "", RequestKind.Http, null, null, d.Changes);
    }

    static T? Parse<T>(string? json) where T : class =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, WorkspaceStore.Json);

    static JsonNode? ToNode<T>(T? value) where T : class => value is null ? null : JsonSerializer.SerializeToNode(value, WorkspaceStore.Json);

    /// <summary>Key names whose values are treated as secrets.</summary>
    public static bool LooksSecret(string key) =>
        key.Contains("auth", StringComparison.OrdinalIgnoreCase) || key.Contains("token", StringComparison.OrdinalIgnoreCase)
        || key.Contains("secret", StringComparison.OrdinalIgnoreCase) || key.Contains("pass", StringComparison.OrdinalIgnoreCase)
        || key.Contains("cookie", StringComparison.OrdinalIgnoreCase) || key.Contains("session", StringComparison.OrdinalIgnoreCase)
        || key.Contains("credential", StringComparison.OrdinalIgnoreCase) || key.Contains("apikey", StringComparison.OrdinalIgnoreCase)
        || key.Contains("api-key", StringComparison.OrdinalIgnoreCase) || key.Contains("api_key", StringComparison.OrdinalIgnoreCase);

    sealed class Differ
    {
        public List<FieldChange> Changes { get; } = [];

        /// <summary>One side is missing (an added or deleted item): values equal to a new item's default are left out.</summary>
        public bool OneSided { get; init; }

        /// <param name="none">The field's default on a new item, hidden when <see cref="OneSided"/>.</param>
        public void Value(string path, string? a, string? b, bool secret = false, string? none = null)
        {
            if (string.IsNullOrEmpty(a) || (OneSided && a == none)) a = null;
            if (string.IsNullOrEmpty(b) || (OneSided && b == none)) b = null;
            if (a == b) return;
            var kind = a is null ? FieldChangeKind.Added : b is null ? FieldChangeKind.Removed : FieldChangeKind.Modified;
            Changes.Add(secret ? new(path, a is null ? null : Hidden, b is null ? null : Hidden, kind, true) : new(path, a, b, kind));
        }

        void Common(string prefix, TreeItem? a, TreeItem? b)
        {
            Value(prefix + "Name", a?.Name, b?.Name);
            Value(prefix + "Description", a?.Description, b?.Description);
            Auth(prefix + "Auth", a?.Auth, b?.Auth);
            Script(prefix + "Scripts" + Separator + "Pre-request", a?.Scripts.Steps(ScriptStage.PreRequest), b?.Scripts.Steps(ScriptStage.PreRequest));
            Script(prefix + "Scripts" + Separator + "Post-response", a?.Scripts.Steps(ScriptStage.PostResponse), b?.Scripts.Steps(ScriptStage.PostResponse));
        }

        public void Request(RequestItem? a, RequestItem? b)
        {
            Common("", a, b);
            Value("Kind", a?.Kind.ToString(), b?.Kind.ToString(), none: nameof(RequestKind.Http));
            Value("Method", a?.Method, b?.Method);
            Value("URL", a?.Url, b?.Url);
            Pairs("Params", Params(a), Params(b), false);
            Pairs("Headers", a?.Headers, b?.Headers, true);
            Body(a?.Body, b?.Body);
            Node("WebSocket", ToNode(a?.WebSocket), ToNode(b?.WebSocket));
            Node("gRPC", ToNode(a?.Grpc), ToNode(b?.Grpc));
            Node("SSE", ToNode(a?.Sse), ToNode(b?.Sse));
            Node("Socket.IO", ToNode(a?.SocketIo), ToNode(b?.SocketIo));
            Node("MQTT", ToNode(a?.Mqtt), ToNode(b?.Mqtt));
            Node("Settings", ToNode(a?.Settings), ToNode(b?.Settings));
            Examples(a?.Examples, b?.Examples);
        }

        public void Folder(Folder? a, Folder? b)
        {
            Common("", a, b);
            Pairs("Variables", a?.Variables, b?.Variables, false);
        }

        public void Environment(EnvironmentModel? a, EnvironmentModel? b)
        {
            Value("Name", a?.Name, b?.Name);
            var (oldVars, newVars) = (Keyed(a?.Variables, v => v.Key, false), Keyed(b?.Variables, v => v.Key, false));
            foreach (var key in Keys(oldVars, newVars))
            {
                EnvVariable? x = oldVars.GetValueOrDefault(key), y = newVars.GetValueOrDefault(key);
                var secret = x?.Secret == true || y?.Secret == true;
                var path = "Variables" + Separator + key.Item1;
                if (x is null || y is null) Value(path, x is null ? null : Show(x), y is null ? null : Show(y), secret);
                else
                {
                    Value(path, x.Value, y.Value, secret);
                    Value(path + Separator + "Enabled", x.Enabled.ToString(), y.Enabled.ToString());
                    Value(path + Separator + "Secret", x.Secret.ToString(), y.Secret.ToString());
                }
            }
            static string Show(EnvVariable v) => v.Enabled ? v.Value : v.Value + " (disabled)";
        }

        void Auth(string path, AuthConfig? a, AuthConfig? b)
        {
            Value(path + Separator + "Type", a?.Type.ToString(), b?.Type.ToString(), none: nameof(AuthType.Inherit));
            var (x, y) = (a?.Values ?? [], b?.Values ?? []);
            foreach (var key in x.Keys.Union(y.Keys).Order(StringComparer.Ordinal))
            {
                var secret = key is Model.AuthKeys.Password or Model.AuthKeys.Token or Model.AuthKeys.ClientSecret or Model.AuthKeys.AccessToken
                    || (key == Model.AuthKeys.Value && (a?.Type == AuthType.ApiKey || b?.Type == AuthType.ApiKey)) || LooksSecret(key);
                Value(path + Separator + key, x.GetValueOrDefault(key), y.GetValueOrDefault(key), secret);
            }
        }

        void Script(string path, IReadOnlyList<ScriptStep>? a, IReadOnlyList<ScriptStep>? b) => Value(path, Script(a), Script(b));

        static string? Script(IReadOnlyList<ScriptStep>? steps) => steps switch
        {
            null or [] => null,
            [{ Enabled: true, Name: "" } only] => only.Code,
            _ => string.Join("\n\n", steps.Select((s, i) => $"// {s.Label(i)}{(s.Enabled ? "" : " (disabled)")}\n{s.Code}")),
        };

        void Body(RequestBody? a, RequestBody? b)
        {
            Value("Body" + Separator + "Mode", a?.Mode.ToString(), b?.Mode.ToString(), none: nameof(BodyMode.None));
            Value("Body" + Separator + "Content", a?.Raw, b?.Raw);
            Value("Body" + Separator + "GraphQL variables", a?.GraphQLVariables, b?.GraphQLVariables);
            Value("Body" + Separator + "Content-Type", a?.ContentType, b?.ContentType);
            Value("Body" + Separator + "File", a?.FilePath, b?.FilePath);
            Pairs("Body" + Separator + "Form", a?.Form, b?.Form, false);
        }

        void Examples(List<ResponseExample>? a, List<ResponseExample>? b)
        {
            var (x, y) = (Keyed(a, e => e.Name, false), Keyed(b, e => e.Name, false));
            foreach (var key in Keys(x, y))
            {
                ResponseExample? e1 = x.GetValueOrDefault(key), e2 = y.GetValueOrDefault(key);
                var path = "Examples" + Separator + key.Item1;
                if (e1 is null || e2 is null) { Value(path, e1 is null ? null : $"{e1.Status}", e2 is null ? null : $"{e2.Status}"); continue; }
                Value(path + Separator + "Status", e1.Status.ToString(), e2.Status.ToString());
                Pairs(path + Separator + "Headers", e1.Headers, e2.Headers, true);
                Value(path + Separator + "Body", e1.Body, e2.Body);
            }
        }

        /// <summary>Enabled params from the URL's query plus the disabled ones kept beside it.</summary>
        static List<KeyValue>? Params(RequestItem? r)
        {
            if (r is null) return null;
            List<KeyValue> list = [];
            var q = r.Url.IndexOf('?');
            if (q >= 0)
                foreach (var part in r.Url[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = part.IndexOf('=');
                    list.Add(new KeyValue { Key = eq < 0 ? part : part[..eq], Value = eq < 0 ? "" : part[(eq + 1)..] });
                }
            if (r.DisabledParams is { } disabled) list.AddRange(disabled.Select(p => new KeyValue { Key = p.Key, Value = p.Value, Enabled = false }));
            return list;
        }

        /// <summary>Key/value rows matched by key (repeated keys by occurrence).</summary>
        public void Pairs(string path, List<KeyValue>? a, List<KeyValue>? b, bool headers)
        {
            var (x, y) = (Keyed(a, kv => kv.Key, headers), Keyed(b, kv => kv.Key, headers));
            foreach (var key in Keys(x, y))
            {
                KeyValue? p = x.GetValueOrDefault(key), q = y.GetValueOrDefault(key);
                var label = path + Separator + (key.Item2 == 0 ? key.Item1 : $"{key.Item1} ({key.Item2 + 1})");
                Value(label, Show(p), Show(q), LooksSecret(key.Item1));
                if (p?.Description != q?.Description && p is not null && q is not null)
                    Value(label + Separator + "Description", p.Description, q.Description);
            }
            static string? Show(KeyValue? kv)
            {
                if (kv is null) return null;
                var s = (kv.IsFile ? "file: " : "") + kv.Value + (kv.Enabled ? "" : " (disabled)");
                return s.Length > 0 ? s : "(empty)";
            }
        }

        static Dictionary<(string, int), T> Keyed<T>(List<T>? items, Func<T, string> key, bool ignoreCase)
        {
            var map = new Dictionary<(string, int), T>(ignoreCase ? KeyComparer.IgnoreCase : KeyComparer.Ordinal);
            if (items is null) return map;
            var seen = new Dictionary<string, int>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var item in items)
            {
                var k = key(item);
                var n = seen.GetValueOrDefault(k);
                seen[k] = n + 1;
                map[(k, n)] = item;
            }
            return map;
        }

        static IEnumerable<(string, int)> Keys<T>(Dictionary<(string, int), T> a, Dictionary<(string, int), T> b) =>
            a.Keys.Concat(b.Keys.Where(k => !a.ContainsKey(k))); // old order, then the new keys in their order

        /// <summary>Generic leaf-by-leaf diff for settings objects (WebSocket, gRPC, monitor).</summary>
        public void Node(string path, JsonNode? a, JsonNode? b)
        {
            if (a is JsonObject || b is JsonObject)
            {
                var (x, y) = (a as JsonObject, b as JsonObject);
                var keys = (x?.Select(p => p.Key) ?? []).Union(y?.Select(p => p.Key) ?? []);
                foreach (var key in keys) Node(Join(path, Label(key)), x?[key], y?[key]);
            }
            else if (a is JsonArray || b is JsonArray)
            {
                var (x, y) = (a as JsonArray, b as JsonArray);
                for (var i = 0; i < Math.Max(x?.Count ?? 0, y?.Count ?? 0); i++)
                    Node(Join(path, (i + 1).ToString()), x is not null && i < x.Count ? x[i] : null, y is not null && i < y.Count ? y[i] : null);
            }
            else Value(path, Leaf(a), Leaf(b));

            static string Join(string path, string part) => path.Length == 0 ? part : path + Separator + part;
            static string? Leaf(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString();
        }

        /// <summary>"useReflection" → "Use reflection".</summary>
        static string Label(string camel)
        {
            var sb = new System.Text.StringBuilder(camel.Length + 4);
            for (var i = 0; i < camel.Length; i++)
            {
                var c = camel[i];
                if (i == 0) sb.Append(char.ToUpperInvariant(c));
                else if (char.IsUpper(c) && !char.IsUpper(camel[i - 1])) sb.Append(' ').Append(char.ToLowerInvariant(c));
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }

    sealed class KeyComparer(StringComparer names) : IEqualityComparer<(string, int)>
    {
        public static readonly KeyComparer Ordinal = new(StringComparer.Ordinal), IgnoreCase = new(StringComparer.OrdinalIgnoreCase);
        public bool Equals((string, int) x, (string, int) y) => x.Item2 == y.Item2 && names.Equals(x.Item1, y.Item1);
        public int GetHashCode((string, int) obj) => HashCode.Combine(names.GetHashCode(obj.Item1), obj.Item2);
    }
}
