using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using Payload = PostFree.Core.CodeGen.CodeGenerator.Payload;
using Snapshot = PostFree.Core.CodeGen.CodeGenerator.Snapshot;

namespace PostFree.Core.Export;

public enum ExportFormat { Postman, OpenApi, Insomnia, Har, Http, Curl }

/// <param name="Items">Ids of the selected tree items: a folder or collection id means its whole subtree; a request id alone keeps its ancestor folders as structure.</param>
/// <param name="Environments">Environments to export (formats with <see cref="ExportFormatInfo.SupportsEnvironments"/> only).</param>
/// <param name="ResolveVariables">Replace <c>{{name}}</c> through the collection variables, globals and <paramref name="ActiveEnvironment"/>; otherwise placeholders are kept.</param>
/// <param name="IncludeSecrets">Write secret values: secret environment variables (from <paramref name="EnvironmentValues"/>) and auth passwords, tokens, keys and client secrets.
/// Without it a literal secret is written empty and a <c>{{placeholder}}</c> is kept as it is.</param>
/// <param name="EnvironmentValues">An environment's local current values by its id, secrets included. Called on the exporting thread.</param>
public sealed record ExportOptions(ExportFormat Format, IReadOnlySet<Guid> Items, IReadOnlyList<EnvironmentModel> Environments,
    bool ResolveVariables = false, bool IncludeSecrets = false, EnvironmentModel? ActiveEnvironment = null,
    Func<Guid, IReadOnlyDictionary<string, string>>? EnvironmentValues = null);

/// <param name="Name">Suggested file name, without a directory.</param>
public sealed record ExportFile(string Name, string Content);

public sealed record ExportFormatInfo(ExportFormat Format, string Name, string Description, string Extension, bool SupportsEnvironments);

/// <summary>
/// Exports a selection of a workspace's tree to Postman v2.1, OpenAPI 3.1, Insomnia v4, HAR 1.2, <c>.http</c> or a cURL script.
/// Pure: works on copies of the selected items and returns the file contents; nothing is read or written. CPU bound: call it off the UI thread.
/// </summary>
public static partial class Exporter
{
    public static IReadOnlyList<ExportFormatInfo> Formats { get; } =
    [
        new(ExportFormat.Postman, "Postman v2.1", "Collection with folders, auth, scripts and examples; environments as Postman environment files.", ".json", true),
        new(ExportFormat.OpenApi, "OpenAPI 3.1", "API description: paths, parameters, request bodies, examples and auth schemes. HTTP requests only.", ".json", false),
        new(ExportFormat.Insomnia, "Insomnia v4", "Insomnia export with folders, HTTP, WebSocket and gRPC requests, and environments.", ".json", true),
        new(ExportFormat.Har, "HAR 1.2", "HTTP Archive with one entry per HTTP request, without responses.", ".har", false),
        new(ExportFormat.Http, "HTTP file (.http)", "Requests for the VS Code REST Client and JetBrains HTTP Client; environments as http-client.env.json.", ".http", true),
        new(ExportFormat.Curl, "cURL script", "A bash script with one curl command per HTTP request.", ".sh", false),
    ];

    /// <summary>A copy of <paramref name="env"/> with its folders' shared variables as its own (its own win).</summary>
    static EnvironmentModel Flatten(EnvironmentModel env) => env.Inherited.Count == 0 ? env : new()
    {
        Id = env.Id, Name = env.Name, Path = env.Path, Folder = env.Folder,
        Variables = [.. env.Inherited.Where(i => env.Variables.All(v => v.Key != i.Key)).GroupBy(i => i.Key).Select(g => g.Last()), .. env.Variables],
    };

    /// <summary>The export as files: usually one; Postman adds one file per environment, <c>.http</c> an <c>http-client.env.json</c>.</summary>
    public static IReadOnlyList<ExportFile> Export(Workspace workspace, ExportOptions options)
    {
        // An exported environment carries what it inherits from its folders, so it resolves the same anywhere.
        if (options.Environments.Any(e => e.Inherited.Count > 0)) options = options with { Environments = [.. options.Environments.Select(Flatten)] };
        var job = new Job(workspace, options);
        List<Folder> roots = [.. workspace.Collections.Select(c => job.Filter(c, options.ResolveVariables ? job.Context(c) : null)).OfType<Folder>()];
        foreach (var root in roots) Link(root);
        var title = roots is [var one] ? one.Name : workspace.Info.Name is { Length: > 0 } n ? n : "PostFree";
        return options.Format switch
        {
            ExportFormat.Postman => ToPostman(roots, title, job),
            ExportFormat.OpenApi => [new(FileName(title, ".openapi.json"), ToOpenApi(roots, title, job))],
            ExportFormat.Insomnia => [new(FileName(title, ".insomnia.json"), ToInsomnia(roots, title, job))],
            ExportFormat.Har => [new(FileName(title, ".har"), ToHar(roots))],
            ExportFormat.Http => ToHttp(roots, title, job),
            ExportFormat.Curl => [new(FileName(title, ".sh"), ToCurl(roots, title))],
            _ => throw new ArgumentOutOfRangeException(nameof(options), options.Format, "Unknown export format."),
        };
    }

    // ---------- selection and copies ----------

    /// <summary>Auth values never written without <see cref="ExportOptions.IncludeSecrets"/> (ApiKey's value, Bearer's token, …).</summary>
    static readonly HashSet<string> SecretAuthKeys = [AuthKeys.Password, AuthKeys.Token, AuthKeys.Value, AuthKeys.ClientSecret, AuthKeys.AccessToken];

    /// <summary>Model properties whose text is kept as written when resolving (auth is handled on its own).</summary>
    static readonly HashSet<string> Verbatim = ["name", "description", "scripts", "auth", "examples"];

    sealed class Job(Workspace ws, ExportOptions o)
    {
        readonly Dictionary<Guid, IReadOnlyDictionary<string, string>?> _values = [];

        public ExportOptions Options => o;

        IReadOnlyDictionary<string, string>? Values(Guid env) =>
            _values.TryGetValue(env, out var values) ? values : _values[env] = o.EnvironmentValues?.Invoke(env);

        /// <summary>Variables for a collection; without secrets, the active environment's secret variables stay <c>{{placeholders}}</c>.</summary>
        public VariableContext Context(Folder collection)
        {
            var ctx = VariableContext.For(ws, collection, o.ActiveEnvironment, o.ActiveEnvironment is { } active ? Values(active.Id) : null);
            if (!o.IncludeSecrets && o.ActiveEnvironment is { } env)
                foreach (var v in env.Variables.Where(v => v.Secret)) ctx.Environment.Remove(v.Key);
            return ctx;
        }

        /// <summary>A copy of <paramref name="f"/> holding only the selection (null when nothing under it is selected). Parents are set by <see cref="Link"/>.</summary>
        public Folder? Filter(Folder f, VariableContext? vars, bool all = false)
        {
            all |= o.Items.Contains(f.Id);
            List<RequestItem> requests = [.. f.Requests.Where(r => all || o.Items.Contains(r.Id)).Select(r => Copy(r, vars))];
            List<Folder> folders = [.. f.Folders.Select(s => Filter(s, vars, all)).OfType<Folder>()];
            if (!all && requests.Count == 0 && folders.Count == 0) return null;
            var copy = Copy(f, vars);
            copy.Requests.AddRange(requests);
            copy.Folders.AddRange(folders);
            return copy;
        }

        /// <summary>A deep copy through the model's JSON contract, variables resolved when asked, auth secrets blanked unless included.</summary>
        T Copy<T>(T item, VariableContext? vars) where T : TreeItem
        {
            var node = JsonSerializer.SerializeToNode(item, WorkspaceStore.Json)!;
            if (vars is not null) MapStrings(node, vars.Resolve, Verbatim);
            var copy = node.Deserialize<T>(WorkspaceStore.Json)!;
            foreach (var key in copy.Auth.Values.Keys.ToList())
            {
                var value = copy.Auth.Values[key];
                copy.Auth.Values[key] = !o.IncludeSecrets && SecretAuthKeys.Contains(key)
                    ? Placeholder().IsMatch(value) ? value : ""
                    : vars?.Resolve(value) ?? value;
            }
            return copy;
        }

        /// <summary>An exported environment value: the shared value, or for a secret its local value (with secrets) or "".</summary>
        public string EnvValue(EnvironmentModel env, EnvVariable v) =>
            !v.Secret ? v.Value
            : o.IncludeSecrets && Values(env.Id)?.GetValueOrDefault(v.Key) is { } s ? s : "";
    }

    static void Link(Folder f)
    {
        foreach (var r in f.Requests) r.Parent = f;
        foreach (var s in f.Folders)
        {
            s.Parent = f;
            Link(s);
        }
    }

    /// <summary>Replaces every string under <paramref name="node"/> (except under <paramref name="skip"/> property names) with <paramref name="map"/>'s result.</summary>
    static void MapStrings(JsonNode? node, Func<string, string> map, IReadOnlySet<string> skip)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                    if (skip.Contains(key)) continue;
                    else if (AsString(value) is { } s) o[key] = map(s);
                    else MapStrings(value, map, skip);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (AsString(a[i]) is { } s) a[i] = map(s);
                    else MapStrings(a[i], map, skip);
                break;
        }
    }

    static string? AsString(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>Every HTTP, GraphQL and SSE request under <paramref name="roots"/>, with its folder path ("Collection / Folder").</summary>
    static IEnumerable<(RequestItem Request, string Path)> HttpRequests(IEnumerable<Folder> roots) => roots.SelectMany(r => Walk(r, r.Name));

    static IEnumerable<(RequestItem, string)> Walk(Folder f, string path) =>
        f.Requests.Where(r => r.Kind is RequestKind.Http or RequestKind.GraphQL or RequestKind.Sse).Select(r => (r, path))
            .Concat(f.Folders.SelectMany(s => Walk(s, path + " / " + s.Name)));

    /// <summary>What the engine would send (effective auth, enabled headers, body defaults), with unresolved <c>{{placeholders}}</c> kept readable.</summary>
    static Snapshot Send(RequestItem r)
    {
        var s = Snapshot.From(r, null);
        return s with { Url = EscapedPlaceholder().Replace(s.Url, m => "{{" + Uri.UnescapeDataString(m.Groups[1].Value) + "}}") };
    }

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string FileName(string name, string extension)
    {
        var safe = string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        return (safe.Length > 0 ? safe : "export") + extension;
    }

    /// <summary>Name/value pairs as <c>[{name, value}]</c>.</summary>
    static JsonArray Pairs(IEnumerable<(string Name, string Value)> pairs) =>
        [.. pairs.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["value"] = p.Value })];

    /// <summary>A JSON object of the pairs; a repeated name keeps its last value.</summary>
    static JsonObject Map(IEnumerable<(string Name, string Value)> pairs)
    {
        var o = new JsonObject();
        foreach (var (name, value) in pairs) o[name] = value;
        return o;
    }

    /// <summary>The query string's pairs (undecoded: a URL here may hold <c>{{placeholders}}</c>).</summary>
    static IEnumerable<(string Name, string Value)> Query(string url)
    {
        var q = url.IndexOf('?');
        if (q < 0) return [];
        return url[(q + 1)..].Split('#')[0].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Select(p => (p[0], p.Length > 1 ? p[1] : ""));
    }

    static JsonNode? JsonOrText(string? text)
    {
        if (text is null) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return text; }
    }

    // ---------- Postman ----------

    static List<ExportFile> ToPostman(List<Folder> roots, string title, Job job)
    {
        var envs = job.Options.Environments;
        List<ExportFile> files = [];
        if (roots.Count > 0 || envs.Count == 0)
            files.Add(new(FileName(title, ".postman_collection.json"),
                roots is [var one] ? PostmanConverter.ExportCollection(one) : PostmanConverter.ExportCollections(title, roots)));
        files.AddRange(envs.Select(e => new ExportFile(FileName(e.Name, ".postman_environment.json"), PostmanConverter.ExportEnvironment(e, v => job.EnvValue(e, v)))));
        return files;
    }

    // ---------- HAR ----------

    // NOTE: entries carry requests only (a status-0 response, as the spec allows for requests that got none); Basic auth with
    // unresolved variables is base64 of the placeholders. Upgrade path: add the last response from the response history.
    static string ToHar(List<Folder> roots)
    {
        var started = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        JsonArray entries = [];
        foreach (var (r, path) in HttpRequests(roots))
        {
            var s = Send(r);
            var request = new JsonObject
            {
                ["method"] = s.Method,
                ["url"] = s.Url,
                ["httpVersion"] = "HTTP/1.1",
                ["cookies"] = new JsonArray(),
                ["headers"] = Pairs(s.HeadersWithBasic()),
                ["queryString"] = Pairs(Query(s.Url)),
                ["headersSize"] = -1,
                ["bodySize"] = -1,
            };
            if (HarPostData(s) is { } post) request["postData"] = post;
            entries.Add(new JsonObject
            {
                ["startedDateTime"] = started,
                ["time"] = 0,
                ["request"] = request,
                ["response"] = new JsonObject
                {
                    ["status"] = 0, ["statusText"] = "", ["httpVersion"] = "", ["cookies"] = new JsonArray(), ["headers"] = new JsonArray(),
                    ["content"] = new JsonObject { ["size"] = 0, ["mimeType"] = "" }, ["redirectURL"] = "", ["headersSize"] = -1, ["bodySize"] = -1,
                },
                ["cache"] = new JsonObject(),
                ["timings"] = new JsonObject { ["send"] = 0, ["wait"] = 0, ["receive"] = 0 },
                ["comment"] = path + " / " + r.Name,
            });
        }
        var version = typeof(Exporter).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        return new JsonObject
        {
            ["log"] = new JsonObject { ["version"] = "1.2", ["creator"] = new JsonObject { ["name"] = "PostFree", ["version"] = version }, ["entries"] = entries },
        }.ToJsonString(Pretty);
    }

    static JsonObject? HarPostData(Snapshot s) => s.Payload switch
    {
        Payload.Text => new JsonObject { ["mimeType"] = s.ContentType ?? "text/plain", ["text"] = s.Text },
        Payload.File => new JsonObject { ["mimeType"] = s.ContentType ?? "application/octet-stream", ["text"] = "", ["comment"] = "File: " + s.Text },
        Payload.UrlEncoded => new JsonObject { ["mimeType"] = "application/x-www-form-urlencoded", ["params"] = Pairs(s.Fields.Select(f => (f.Key, f.Value))) },
        Payload.Multipart => new JsonObject
        {
            ["mimeType"] = "multipart/form-data",
            ["params"] = new JsonArray([.. s.Fields.Select(f =>
            {
                var p = new JsonObject { ["name"] = f.Key };
                if (f.IsFile) p["fileName"] = f.Value;
                else p["value"] = f.Value;
                if (f.ContentType is { } type) p["contentType"] = type;
                return (JsonNode)p;
            })]),
        },
        _ => null,
    };

    // ---------- .http ----------

    const string Boundary = "PostFreeBoundary";

    static List<ExportFile> ToHttp(List<Folder> roots, string title, Job job)
    {
        var sb = new StringBuilder();
        foreach (var col in roots)
        {
            sb.Append("# ").Append(col.Name).Append('\n');
            if (!job.Options.ResolveVariables)
                foreach (var v in col.Variables.Where(v => v.Enabled && v.Key.Length > 0)) sb.Append('@').Append(v.Key).Append(" = ").Append(v.Value).Append('\n');
            sb.Append('\n');
            foreach (var (r, path) in HttpRequests([col])) HttpRequest(sb, r, path);
        }
        List<ExportFile> files = [new(FileName(title, ".http"), sb.ToString())];
        var envs = job.Options.Environments;
        if (envs.Count > 0)
        {
            var o = new JsonObject();
            foreach (var e in envs) o[e.Name] = Map(e.Variables.Where(v => v.Enabled).Select(v => (v.Key, job.EnvValue(e, v))));
            files.Add(new("http-client.env.json", o.ToJsonString(Pretty)));
        }
        return files;
    }

    static void HttpRequest(StringBuilder sb, RequestItem r, string path)
    {
        var s = Send(r);
        sb.Append("### ").Append(r.Name).Append('\n');
        sb.Append("# ").Append(path).Append('\n');
        sb.Append("# @name ").Append(NonWord().Replace(r.Name, "_")).Append('\n');
        sb.Append(s.Method).Append(' ').Append(s.Url).Append('\n');
        // Both clients encode "Basic user password" themselves; NTLM has no header form.
        if (s.Basic is { Type: AuthType.Basic or AuthType.Digest } b)
            sb.Append("Authorization: ").Append(b.Type == AuthType.Digest ? "Digest " : "Basic ").Append(b.User).Append(' ').Append(b.Password).Append('\n');
        foreach (var (name, value) in s.Headers) sb.Append(name).Append(": ").Append(value).Append('\n');
        if (s.ContentType is null && s.Payload is Payload.UrlEncoded or Payload.Multipart)
            sb.Append("Content-Type: ").Append(s.Payload == Payload.UrlEncoded ? "application/x-www-form-urlencoded" : "multipart/form-data; boundary=" + Boundary).Append('\n');
        switch (s.Payload)
        {
            case Payload.Text: sb.Append('\n').Append(s.Text).Append('\n'); break;
            case Payload.File: sb.Append("\n< ").Append(s.Text).Append('\n'); break;
            case Payload.UrlEncoded: sb.Append('\n').AppendJoin('&', s.Fields.Select(f => f.Key + "=" + f.Value)).Append('\n'); break;
            case Payload.Multipart:
                sb.Append('\n');
                foreach (var f in s.Fields)
                {
                    sb.Append("--").Append(Boundary).Append("\nContent-Disposition: form-data; name=\"").Append(f.Key).Append('"');
                    if (f.IsFile) sb.Append("; filename=\"").Append(Path.GetFileName(f.Value)).Append('"');
                    sb.Append('\n');
                    if (f.ContentType is { } type) sb.Append("Content-Type: ").Append(type).Append('\n');
                    sb.Append('\n').Append(f.IsFile ? "< " : "").Append(f.Value).Append('\n');
                }
                sb.Append("--").Append(Boundary).Append("--\n");
                break;
        }
        sb.Append('\n');
    }

    // ---------- cURL ----------

    static string ToCurl(List<Folder> roots, string title)
    {
        var sb = new StringBuilder("#!/usr/bin/env bash\n# ").Append(title).Append(", exported from PostFree\n");
        string? folder = null;
        foreach (var (r, path) in HttpRequests(roots))
        {
            if (path != folder) sb.Append("\n# ==== ").Append(path).Append(" ====\n");
            folder = path;
            sb.Append("\n# ").Append(r.Name).Append('\n').Append(CodeGenerator.Curl(Send(r))).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>A value that is exactly one <c>{{name}}</c>.</summary>
    [GeneratedRegex(@"^\{\{[^{}]+\}\}$")]
    private static partial Regex Placeholder();

    /// <summary><c>{{name}}</c> after <see cref="Uri.EscapeDataString"/> (a query API key added by the engine).</summary>
    [GeneratedRegex("%7B%7B(.*?)%7D%7D", RegexOptions.IgnoreCase)]
    private static partial Regex EscapedPlaceholder();

    [GeneratedRegex(@"\W+")]
    private static partial Regex NonWord();
}
