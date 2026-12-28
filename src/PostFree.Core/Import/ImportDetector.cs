using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using static PostFree.Core.Import.ImportUtil;

namespace PostFree.Core.Import;

public enum ImportFormat { Unknown, PostmanCollection, PostmanEnvironment, InsomniaV4, InsomniaV5, OpenApi, Swagger, Curl }

/// <summary>What an import added to the workspace. <see cref="Secrets"/> (by environment or collection id) belong in local state only.</summary>
public sealed class ImportResult
{
    public ImportFormat Format { get; init; }
    public List<Folder> Collections { get; } = [];
    public List<EnvironmentModel> Environments { get; } = [];
    public Dictionary<Guid, Dictionary<string, string>> Secrets { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Folders made for the file's .proto files (full paths), to remove when the import fails.</summary>
    internal List<string> ProtoFolders { get; } = [];

    public int RequestCount => Collections.Sum(Count);

    static int Count(Folder f) => f.Requests.Count + f.Folders.Sum(Count);

    internal void Secret(Guid owner, string key, string value)
    {
        if (value.Length == 0) return;
        if (!Secrets.TryGetValue(owner, out var values)) Secrets[owner] = values = [];
        values[key] = value;
    }

    internal void Warn(string warning)
    {
        if (!Warnings.Contains(warning)) Warnings.Add(warning);
    }
}

/// <summary>
/// One entry point for every import format: Postman collection/environment, Insomnia v4/v5, OpenAPI 3.x, Swagger 2.0 (JSON or
/// YAML) and cURL. YAML is converted to a <see cref="JsonNode"/> once, so every converter reads JSON only.
/// </summary>
public static class ImportDetector
{
    /// <summary>The format of <paramref name="text"/>; <see cref="ImportFormat.Unknown"/> for anything unreadable. Detection is by content.</summary>
    public static ImportFormat Detect(string text, string? fileName = null)
    {
        text = text.TrimStart('\uFEFF');
        if (CurlConverter.LooksLikeScript(text)) return ImportFormat.Curl;
        try { return Detect(Unwrap(Parse(text))); }
        catch (InvalidDataException) { return ImportFormat.Unknown; }
    }

    internal static ImportFormat Detect(JsonNode? node)
    {
        if (node is not JsonObject o) return ImportFormat.Unknown;
        if (Str(o["_type"]) == "export" && o["resources"] is JsonArray) return ImportFormat.InsomniaV4;
        if (Str(o["type"]) is { } type && type.Contains(".insomnia.rest/5", StringComparison.Ordinal)) return ImportFormat.InsomniaV5;
        if (Str(o["openapi"]) is { } openapi && openapi.StartsWith('3')) return ImportFormat.OpenApi;
        if (Str(o["swagger"]) is { } swagger && swagger.StartsWith('2')) return ImportFormat.Swagger;
        if (o["info"] is JsonObject && o["item"] is JsonArray) return ImportFormat.PostmanCollection;
        if (o["values"] is JsonArray values && values.All(v => v is JsonObject row && row.ContainsKey("key"))) return ImportFormat.PostmanEnvironment;
        return ImportFormat.Unknown;
    }

    /// <summary>Postman's API answers with the file inside <c>{"collection": …}</c> or <c>{"environment": …}</c>.</summary>
    static JsonNode Unwrap(JsonNode root) =>
        root is JsonObject { Count: 1 } o && (o["collection"] ?? o["environment"]) is JsonObject inner ? inner : root;

    /// <summary>
    /// Detects the format of <paramref name="text"/> and imports it into <paramref name="ws"/>, writing through <paramref name="store"/>.
    /// Malformed or unsupported input throws <see cref="InvalidDataException"/> with a readable message, after removing anything
    /// it had written. CPU and disk bound: call it off the UI thread.
    /// </summary>
    /// <param name="path">Where the file is on disk: an OpenAPI file's references to files beside it are read from there. Null: they are reported.</param>
    public static ImportResult Import(WorkspaceStore store, Workspace ws, string text, string? fileName = null, string? path = null)
    {
        var name = Path.GetFileNameWithoutExtension(fileName) is { Length: > 0 } n ? n : "Imported";
        text = text.TrimStart('\uFEFF');
        var curl = CurlConverter.LooksLikeScript(text);
        var root = curl ? null : Unwrap(Parse(text));
        var result = new ImportResult { Format = curl ? ImportFormat.Curl : Detect(root) };
        List<Folder> collectionsBefore = [.. ws.Collections];
        List<EnvironmentModel> environmentsBefore = [.. ws.Environments];
        try
        {
            // Every file is written once, in parallel, after the whole tree is built.
            store.WriteBatched(() =>
            {
                switch (result.Format)
                {
                    case ImportFormat.Curl: ImportCurl(store, ws, text, name, result); break;
                    case ImportFormat.PostmanCollection: ImportPostman(store, ws, (JsonObject)root!, result); break;
                    case ImportFormat.PostmanEnvironment:
                        var (env, secrets) = PostmanConverter.ImportEnvironment(store, ws, (JsonObject)root!);
                        result.Environments.Add(env);
                        if (secrets.Count > 0) result.Secrets[env.Id] = secrets;
                        break;
                    case ImportFormat.InsomniaV4 or ImportFormat.InsomniaV5: InsomniaConverter.Import(store, ws, (JsonObject)root!, result); break;
                    case ImportFormat.OpenApi or ImportFormat.Swagger: OpenApiConverter.Import(store, ws, (JsonObject)root!, result, path); break;
                    default:
                        throw new InvalidDataException(root is JsonObject old && old["requests"] is JsonArray && old["order"] is JsonArray
                            ? "This is a Postman Collection v1 file. Export the collection from Postman as v2.1."
                            : "Not a Postman, Insomnia, OpenAPI/Swagger or cURL file.");
                }
                if (result.Collections.Count == 0 && result.Environments.Count == 0)
                    throw new InvalidDataException(string.Join(" ", ["The file has no requests or environments to import.", .. result.Warnings]));
            });
            return result;
        }
        catch (Exception ex)
        {
            foreach (var c in ws.Collections.Except(collectionsBefore).ToList()) Undo(() => store.Delete(ws, c));
            foreach (var e in ws.Environments.Except(environmentsBefore).ToList()) Undo(() => store.Delete(ws, e));
            foreach (var dir in result.ProtoFolders) Undo(() => Directory.Delete(dir, recursive: true));
            if (ex is InvalidDataException or IOException or UnauthorizedAccessException) throw;
            // A converter tripped over an unexpected shape (wrong node kind, bad cast, …): report it as bad input.
            throw new InvalidDataException($"Malformed {result.Format} file: {ex.Message}", ex);
        }

        // One file that can't be removed must not keep the others, nor hide why the import failed.
        static void Undo(Action delete)
        {
            try { delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    static void ImportPostman(WorkspaceStore store, Workspace ws, JsonObject root, ImportResult result)
    {
        var col = PostmanConverter.ImportCollection(store, ws, root);
        result.Collections.Add(col);
        // Collection variables are committed: a secret's value goes to local state instead.
        foreach (var (row, variable) in Arr(root["variable"]).Zip(col.Variables).Where(v => Str(v.First["type"]) == "secret"))
        {
            result.Secret(col.Id, variable.Key, variable.Value);
            variable.Value = "";
        }
        store.Save(col);
        foreach (var type in PostmanConverter.UnsupportedAuth(root).Distinct())
            result.Warn($"Auth type \"{type}\" is not supported; the requests and folders that use it inherit instead.");
    }

    static void ImportCurl(WorkspaceStore store, Workspace ws, string text, string name, ImportResult result)
    {
        List<(string? Name, RequestItem Request)> requests = [];
        var commands = CurlConverter.ParseScript(text);
        foreach (var (at, (title, args)) in commands.Index())
        {
            try { requests.Add((title, CurlConverter.Parse(args))); }
            catch (FormatException ex) when (commands.Count > 1) { result.Warn($"cURL command {at + 1} was left out: {ex.Message}"); }
            catch (FormatException ex) { throw new InvalidDataException($"Could not read the cURL command: {ex.Message}", ex); }
        }
        if (requests.Count == 0) return; // refused with the warnings
        var col = store.CreateCollection(ws, name);
        result.Collections.Add(col);
        foreach (var (title, parsed) in requests)
        {
            var req = store.CreateRequest(col, title ?? $"{parsed.Method} {parsed.Url}");
            (req.Method, req.Url, req.Headers, req.Body, req.Auth) = (parsed.Method, parsed.Url, parsed.Headers, parsed.Body, parsed.Auth);
            store.Save(req);
        }
    }

    /// <summary>JSON (when it starts with <c>{</c> or <c>[</c>) or YAML text as a node tree.</summary>
    internal static JsonNode Parse(string text)
    {
        var start = text.AsSpan().TrimStart();
        if (start.IsEmpty) throw new InvalidDataException("The file is empty.");
        if (start[0] is '{' or '[')
        {
            try
            {
                return JsonNode.Parse(text, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = Yaml.MaxDepth })
                    ?? throw new InvalidDataException("The file is empty.");
            }
            catch (JsonException ex)
            {
                // YAML can start with a brace too: {_type: export, …}. If it isn't that either, the JSON error is the useful one.
                try { if (Yaml.ToJson(text) is { } yaml) return yaml; }
                catch (YamlException) { }
                throw new InvalidDataException($"Invalid JSON: {ex.Message}", ex);
            }
        }
        try { return Yaml.ToJson(text) ?? throw new InvalidDataException("The YAML document is empty."); }
        catch (YamlException ex) { throw new InvalidDataException($"Invalid YAML (line {ex.Start.Line}): {ex.Message}", ex); }
    }
}

/// <summary>YAML → <see cref="JsonNode"/> with the YAML 1.2 core schema (plain null/bool/int/float scalars; quoted ones are strings).</summary>
static class Yaml
{
    internal const int MaxDepth = 256;
    const long MaxNodes = 10_000_000; // bounds alias expansion ("billion laughs")

    // NOTE: only the first document of a multi-document stream is read.
    internal static JsonNode? ToJson(string text)
    {
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        if (!parser.TryConsume<DocumentStart>(out _)) return null;
        return new Builder(parser).Read(0);
    }

    sealed class Builder(IParser p)
    {
        readonly Dictionary<string, (JsonNode? Node, long Size)> _anchors = [];
        long _count;

        public JsonNode? Read(int depth)
        {
            if (depth > MaxDepth) throw new InvalidDataException($"YAML is nested deeper than {MaxDepth} levels.");
            var start = _count;
            var ev = p.Consume<ParsingEvent>();
            JsonNode? node;
            switch (ev)
            {
                case AnchorAlias alias:
                    if (!_anchors.TryGetValue(alias.Value.Value, out var anchored))
                        throw new YamlException(alias.Start, alias.End, $"Unknown alias *{alias.Value.Value}.");
                    Count(anchored.Size);
                    return anchored.Node?.DeepClone();
                case Scalar s:
                    node = ScalarNode(s);
                    break;
                case SequenceStart:
                    var arr = new JsonArray();
                    while (!p.TryConsume<SequenceEnd>(out _)) arr.Add(Read(depth + 1));
                    node = arr;
                    break;
                case MappingStart:
                    var obj = new JsonObject();
                    while (!p.TryConsume<MappingEnd>(out _))
                    {
                        string key;
                        if (p.Accept<Scalar>(out var k) && k.Anchor.IsEmpty) { p.MoveNext(); key = k.Value; }
                        else key = Str(Read(depth + 1)) ?? "";
                        var value = Read(depth + 1);
                        if (key == "<<" && k is { Style: ScalarStyle.Plain }) Merge(obj, value);
                        else obj[key] = value;
                    }
                    node = obj;
                    break;
                default:
                    throw new YamlException(ev.Start, ev.End, $"Unexpected {ev.GetType().Name}.");
            }
            Count(1);
            if (ev is NodeEvent { Anchor.IsEmpty: false } named) _anchors[named.Anchor.Value] = (node, _count - start);
            return node;
        }

        void Count(long n)
        {
            _count += n;
            if (_count > MaxNodes) throw new InvalidDataException("The YAML document expands to too many nodes.");
        }

        /// <summary>Merge key (<c>&lt;&lt;: *base</c>): copies keys the mapping doesn't set itself.</summary>
        static void Merge(JsonObject into, JsonNode? from)
        {
            IEnumerable<JsonObject> sources = from switch { JsonObject o => [o], JsonArray a => a.OfType<JsonObject>(), _ => [] };
            foreach (var source in sources)
                foreach (var (key, value) in source)
                    if (!into.ContainsKey(key)) into[key] = value?.DeepClone();
        }
    }

    static JsonNode? ScalarNode(Scalar s)
    {
        var v = s.Value;
        if (!s.Tag.IsEmpty)
        {
            var tag = s.Tag.Value;
            if (!tag.EndsWith(":int", StringComparison.Ordinal) && !tag.EndsWith(":float", StringComparison.Ordinal)
                && !tag.EndsWith(":bool", StringComparison.Ordinal) && !tag.EndsWith(":null", StringComparison.Ordinal))
                return JsonValue.Create(v);
        }
        else if (s.Style != ScalarStyle.Plain) return JsonValue.Create(v);
        switch (v)
        {
            case "" or "~" or "null" or "Null" or "NULL": return null;
            case "true" or "True" or "TRUE": return JsonValue.Create(true);
            case "false" or "False" or "FALSE": return JsonValue.Create(false);
        }
        var c = v[0];
        if (char.IsAsciiDigit(c) || c is '-' or '+' or '.')
        {
            if (long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
            if (v.StartsWith("0x", StringComparison.Ordinal) && long.TryParse(v.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
                return JsonValue.Create(hex);
            if (double.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
                return JsonValue.Create(d);
        }
        return JsonValue.Create(v);
    }
}
