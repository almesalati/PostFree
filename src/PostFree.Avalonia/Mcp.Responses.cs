using System.Text;
using System.Text.Json;
using PostFree.Core.Export;
using PostFree.Core.Http;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>Comparing and checking responses, tests made from one, and exports.</summary>
static partial class Mcp
{
    static readonly (string, string, string, bool) Index = ("index", "integer", "As in get_response; default the newest", false);

    static McpTool[] ResponseTools(MainViewModel main, bool askFirst) =>
    [
        new("compare_responses",
            "Shows what differs between two responses of a request: status, headers and body, JSON line by line. By default the two newest kept ones, without sending. " +
            "With two environments it sends the saved request in each and compares the answers.",
            Schema(("id", "string", "Request id from list_requests", true), ("index", "integer", "The newer one, as in get_response; default 0", false), ("otherIndex", "integer", "The older one; default the one before index", false),
                ("environments", "array", "Two environment names or ids: send in both", false), ("filter", "string", "JSONPath: compare only what matches in the bodies", false)),
            (a, c) => CompareAsync(main, a, askFirst, c)),
        new("check_response",
            "Checks an earlier JSON response of a request against a JSON Schema: the one you give, else the one saved with the request for its status. Without either it returns a schema made from the response.",
            Schema(("id", "string", "Request id from list_requests", true), Index, ("schema", "object", "The JSON Schema", false)),
            (a, _) => CheckResponseAsync(main, a)) { ReadOnly = true },
        new("generate_tests",
            "Writes a test script from an earlier response of a request: status, time, content type and the body's shape. It is only returned: look it over, then put it in scripts.test with update_item.",
            Schema(("id", "string", "Request id from list_requests", true), Index),
            async (a, _) => TestGenerator.FromResponse((await KeptAsync(main, a, Int(a, "index") ?? 0).ConfigureAwait(false)).Response)) { ReadOnly = true },
        new("export_collection",
            "Returns collections, a folder or a request in another tool's format. Passwords and tokens written in them are left out; {{variables}} stay.",
            Schema(("id", "string", "Id from list_requests; default every collection", false), ("format", "string", "One of: " + string.Join(", ", Enum.GetNames<ExportFormat>()), true)),
            (a, _) => ExportAsync(main, a)) { ReadOnly = true },
    ];

    /// <summary>A whole response from the request's history.</summary>
    static async Task<(ResponseHistoryEntry Entry, ResponseData Response)> KeptAsync(MainViewModel main, JsonElement a, int index)
    {
        var (root, id) = await OnUi(() => (Workspace(main).Workspace.Root, FindRequest(Workspace(main), a).Id)).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var history = new ResponseHistory(root);
            var entries = history.List(id);
            if (index < 0 || index >= entries.Count)
                throw new McpToolException(entries.Count == 0 ? "No responses are kept for this request. Send it first." : $"There is no response {index}: {entries.Count} are kept, from 0.");
            var entry = history.Load(id, entries[index]) ?? throw new McpToolException("That response is no longer there.");
            return entry.BodyTruncated ? throw new McpToolException("That response is too large: only the first part of it was kept.") : (entry, entry.ToResponse());
        }).ConfigureAwait(false);
    }

    static async Task<string> CompareAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        var filter = Str(a, "filter");
        if (Strings(a, "environments") is not { Count: > 0 } names)
        {
            var index = Int(a, "index") ?? 0;
            var older = await KeptAsync(main, a, Int(a, "otherIndex") ?? index + 1).ConfigureAwait(false);
            var newer = await KeptAsync(main, a, index).ConfigureAwait(false);
            return await Task.Run(() => ShowDifference($"{older.Entry.At:u}", older.Response, $"{newer.Entry.At:u}", newer.Response, filter)).ConfigureAwait(false);
        }
        if (names.Count != 2) throw new McpToolException("environments must name two.");
        (RequestItem Request, EnvironmentModel[] Environments) Read()
        {
            var ws = Workspace(main);
            var request = FindRequest(ws, a);
            return (request, [.. names.Select(n => FindEnvironment(ws, n, request.Collection) ?? throw new McpToolException("An environment's name is empty."))]);
        }
        if (askFirst)
            await AskToSendAsync(call, "Send this request in two environments?", () =>
            {
                var (request, environments) = Read();
                var looks = environments.Select(e => ShownRequest(Workspace(main), request, request, e)).ToList();
                return new(string.Join("\n\n", looks.Select(l => l.Shown)), string.Concat(looks.Select(l => l.Exact)),
                    looks.Any(l => l.Hosts.Count == 0) ? [] : [.. looks.SelectMany(l => l.Hosts).Distinct(StringComparer.OrdinalIgnoreCase)], string.Concat(looks.Select(l => l.Code)));
            }).ConfigureAwait(false);
        List<(string Name, ResponseData Response)> got = [];
        for (var i = 0; i < 2; i++)
        {
            var name = "";
            var run = await Start(() =>
            {
                var (request, environments) = Read();
                name = environments[i].Display;
                return Workspace(main).SendDetachedAsync(request, environments[i], call.Token);
            }).ConfigureAwait(false);
            got.Add((name, run.Response ?? throw new McpToolException($"{name}: {Failure(run.Error)}")));
        }
        return await Task.Run(() => ShowDifference(got[0].Name, got[0].Response, got[1].Name, got[1].Response, filter)).ConfigureAwait(false);
    }

    static string Failure(string? error) => error is null ? "No response." : Diagnosis.ForError(error) is { } hint ? $"{error}\nHint: {hint}" : error;

    internal static string ShowDifference(string oldName, ResponseData old, string newName, ResponseData @new, string? filter)
    {
        var sb = new StringBuilder();
        foreach (var (sign, name, r) in ((char, string, ResponseData)[])[('-', oldName, old), ('+', newName, @new)])
            sb.Append(sign).Append(' ').Append(name).Append(": ").Append(r.StatusCode).Append(' ').Append(r.ReasonPhrase).Append("  ").Append((int)r.Elapsed.TotalMilliseconds).Append(" ms  ").Append(r.Body.Length).AppendLine(" bytes");
        var (before, after) = (Headers(old), Headers(@new));
        var changed = before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        sb.AppendLine().AppendLine(changed.Count == 0 ? "Headers: the same" : "Headers:");
        foreach (var k in changed)
        {
            if (before.TryGetValue(k, out var was)) sb.Append("- ").Append(k).Append(": ").AppendLine(was);
            if (after.TryGetValue(k, out var now)) sb.Append("+ ").Append(k).Append(": ").AppendLine(now);
        }
        sb.AppendLine();
        if (IsBinary(old.ContentType, old.Body) || IsBinary(@new.ContentType, @new.Body)) return sb.Append(old.Body.AsSpan().SequenceEqual(@new.Body) ? "Body: the same" : "Body: different, and binary").ToString();
        var hunks = TextDiff.Lines(Comparable(old), Comparable(@new), 2);
        sb.AppendLine(hunks.Count == 0 ? "Body: the same" : "Body:");
        foreach (var hunk in hunks)
        {
            sb.Append("@@ -").Append(hunk.OldStart).Append(" +").Append(hunk.NewStart).AppendLine(" @@");
            foreach (var line in hunk.Lines)
                sb.Append(line.Kind switch { DiffLineKind.Removed => "- ", DiffLineKind.Added => "+ ", _ => "  " }).AppendLine(line.Text);
        }
        return Cut(sb.ToString());

        static Dictionary<string, string> Headers(ResponseData r) =>
            r.Headers.GroupBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(h => h.Value)), StringComparer.OrdinalIgnoreCase);

        string Comparable(ResponseData r)
        {
            var text = r.BodyText;
            if (!string.IsNullOrEmpty(filter))
                try { text = JsonFilter.Apply(text, filter); }
                catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { throw new McpToolException($"The filter doesn't apply: {ex.Message}"); }
            return RequestTabViewModel.PrettyJson(text) ?? text;
        }
    }

    static async Task<string> CheckResponseAsync(MainViewModel main, JsonElement a)
    {
        var (_, response) = await KeptAsync(main, a, Int(a, "index") ?? 0).ConfigureAwait(false);
        var saved = await OnUi(() => ResponseSchema.For(FindRequest(Workspace(main), a).ResponseSchemas, response.StatusCode)).ConfigureAwait(false);
        JsonDocument body;
        try { body = JsonDocument.Parse(response.Body); }
        catch (JsonException ex) { throw new McpToolException($"The response ({response.StatusCode}, {response.ContentType ?? "no content type"}) isn't JSON: {ex.Message}"); }
        using (body)
        {
            var given = Prop(a, "schema", JsonValueKind.Object);
            if ((given ?? saved?.Schema) is not { } schema)
                return $"No schema is saved for {response.StatusCode}. One made from this response, to review and save with update_item as \"responseSchemas\":[{{\"status\":\"{response.StatusCode}\",\"schema\":…}}]:\n\n"
                    + Cut(JsonSchemaInference.Infer(body.RootElement));
            if (schema.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False)) throw new McpToolException("The schema saved with the request isn't valid JSON.");
            var errors = await Task.Run(() => JsonSchemaValidator.Validate(schema, body.RootElement)).ConfigureAwait(false);
            var against = given is null ? $"the schema saved for {saved!.Status}" : "the given schema";
            return errors.Count == 0 ? $"The {response.StatusCode} response matches {against}."
                : Cut($"The {response.StatusCode} response doesn't match {against}{(errors.Count == 100 ? " (the first 100 problems)" : "")}:\n{string.Join('\n', errors)}");
        }
    }

    static async Task<string> ExportAsync(MainViewModel main, JsonElement a)
    {
        if (!Enum.TryParse<ExportFormat>(Str(a, "format"), ignoreCase: true, out var format) || !Enum.IsDefined(format)) throw new McpToolException("format must be one of: " + string.Join(", ", Enum.GetNames<ExportFormat>()));
        var (workspace, items) = await OnUi(() =>
        {
            var ws = Workspace(main);
            return (ws.Workspace, Str(a, "id") is { Length: > 0 } ? [FindItem(ws, a, "id").Id] : ws.Workspace.Collections.Select(c => c.Id).ToHashSet());
        }).ConfigureAwait(false);
        var files = await Task.Run(() => Exporter.Export(workspace, new(format, items, []))).ConfigureAwait(false);
        var text = files is [var one] ? one.Content : string.Join("\n\n", files.Select(f => $"==== {f.Name}\n{f.Content}"));
        // Half a document is no use to anyone.
        return text.Length <= MaxBodyChars ? text : throw new McpToolException($"The export has {text.Length:N0} characters, over the {MaxBodyChars:N0} a result can have. Export one folder at a time, or have the user export it in PostFree.");
    }
}
