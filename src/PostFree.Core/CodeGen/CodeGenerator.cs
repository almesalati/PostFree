using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.CodeGen;

public enum CodeTarget { Curl, CSharp, JavaScript, Python, Go, HttPie }

/// <summary>
/// Code snippets that send what <see cref="HttpEngine"/> would send: same method, URL (incl. query API keys), enabled headers,
/// auth header and body with the engine's default Content-Type. Variables resolve through the given context; without one they stay as <c>{{name}}</c>.
/// </summary>
// NOTE: in fetch a typed text part is a Blob, so it goes out with filename="blob"; FormData has no other way to type a part.
public static class CodeGenerator
{
    public static string DisplayName(CodeTarget target) => target switch
    {
        CodeTarget.Curl => "cURL",
        CodeTarget.CSharp => "C# HttpClient",
        CodeTarget.JavaScript => "JavaScript fetch",
        CodeTarget.Python => "Python requests",
        CodeTarget.Go => "Go net/http",
        CodeTarget.HttPie => "HTTPie",
        _ => target.ToString(),
    };

    public static string Generate(RequestItem request, VariableContext? vars, CodeTarget target)
    {
        var s = Snapshot.From(request, vars);
        return target switch
        {
            CodeTarget.Curl => Curl(s),
            CodeTarget.CSharp => CSharp(s),
            CodeTarget.JavaScript => JavaScript(s),
            CodeTarget.Python => Python(s),
            CodeTarget.Go => Go(s),
            CodeTarget.HttPie => HttPie(s),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
    }

    // ---- What gets sent ----

    internal enum Payload { None, Text, UrlEncoded, Multipart, File }

    /// <param name="Headers">Request headers, plus the body's Content-Type for Text/File payloads.</param>
    /// <param name="Basic">Basic/Digest/NTLM credentials (curl and HTTPie pass them as flags).</param>
    internal sealed record Snapshot(
        string Method, string Url, List<(string Name, string Value)> Headers, Payload Payload, string Text, List<KeyValue> Fields,
        (AuthType Type, string User, string Password)? Basic, bool IsJson)
    {
        public static Snapshot From(RequestItem request, VariableContext? vars)
        {
            string R(string? s) => vars?.Resolve(s) ?? s ?? "";
            var ctx = vars ?? new VariableContext();
            var auth = request.EffectiveAuth();
            var graphQL = request.Kind == RequestKind.GraphQL || request.Body.Mode == BodyMode.GraphQL;
            var method = graphQL ? "POST" : request.Method.Trim().ToUpperInvariant();
            var url = HttpEngine.WithQueryAuth(R(request.UrlWithPathVariables()), auth, ctx);

            List<(string, string)> headers =
                [.. request.Headers.Where(h => h.Enabled && !string.IsNullOrWhiteSpace(h.Key)).Select(h => (R(h.Key), R(h.Value)))];
            if (request.Kind == RequestKind.Sse && !headers.Any(h => h.Item1.Equals("Accept", StringComparison.OrdinalIgnoreCase)))
                headers.Add(("Accept", "text/event-stream")); // as the app's SSE connect sends it

            (AuthType, string, string)? basic = null;
            if (auth.Type is AuthType.Basic or AuthType.Digest or AuthType.Ntlm)
                basic = (auth.Type, R(auth.Get(AuthKeys.Username)), R(auth.Get(AuthKeys.Password)));
            else if (HttpEngine.AuthHeader(auth, ctx, auth.Type == AuthType.OAuth2 ? ctx.AccessToken(request) : null) is var (name, value)
                && !headers.Any(h => h.Item1.Equals(name, StringComparison.OrdinalIgnoreCase)))
                headers.Add((name, value));
            // NOTE: OAuth2 without a stored access token is fetched at send time; snippets leave it out. The default User-Agent is left out too.

            var body = request.Body;
            var payload = Payload.None;
            string text = "", contentType = "";
            List<KeyValue> fields = [];
            if (graphQL)
            {
                var variables = R(body.GraphQLVariables);
                JsonNode? parsed;
                try { parsed = string.IsNullOrWhiteSpace(variables) ? null : JsonNode.Parse(variables); }
                catch (JsonException) { parsed = variables; }
                text = new JsonObject { ["query"] = R(body.Raw), ["variables"] = parsed }.ToJsonString(Relaxed);
                (payload, contentType) = (Payload.Text, "application/json");
            }
            else
            {
                switch (body.Mode)
                {
                    case BodyMode.Raw: (payload, text, contentType) = (Payload.Text, R(body.Raw), "text/plain"); break;
                    case BodyMode.Json: (payload, text, contentType) = (Payload.Text, R(body.Raw), "application/json"); break;
                    case BodyMode.Binary: (payload, text, contentType) = (Payload.File, R(body.FilePath), "application/octet-stream"); break;
                    case BodyMode.FormUrlEncoded or BodyMode.FormData:
                        payload = body.Mode == BodyMode.FormData ? Payload.Multipart : Payload.UrlEncoded;
                        fields = [.. body.Form.Where(f => f.Enabled && f.Key.Length > 0)
                            .Select(f => payload == Payload.Multipart
                                ? new KeyValue { Key = R(f.Key), Value = R(f.Value), IsFile = f.IsFile, ContentType = R(f.ContentType) is { Length: > 0 } t ? t : null }
                                : new KeyValue { Key = R(f.Key), Value = R(f.Value) })];
                        break;
                }
                if (payload is Payload.Text or Payload.File && !string.IsNullOrWhiteSpace(body.ContentType)) contentType = R(body.ContentType);
            }
            // The user's Content-Type header wins over the body default (as in the engine).
            if (contentType.Length > 0 && !headers.Any(h => h.Item1.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
                headers.Insert(0, ("Content-Type", contentType));
            var isJson = payload == Payload.Text && (graphQL || body.Mode == BodyMode.Json);
            return new Snapshot(method, url, headers, payload, text, fields, basic, isJson);
        }

        public string? ContentType => Headers.FirstOrDefault(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;

        /// <summary>Basic credentials as a header, for targets without a credentials flag.</summary>
        public IEnumerable<(string Name, string Value)> HeadersWithBasic() => Basic is { Type: AuthType.Basic } b
            ? Headers.Append(("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{b.User}:{b.Password}"))))
            : Headers;
    }

    static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A double-quoted string literal valid in C#, JavaScript, Python and Go.</summary>
    static string Q(string s) => JsonSerializer.Serialize(s, Relaxed);

    /// <summary>POSIX shell single-quoted word.</summary>
    static string Sh(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // ---- Targets ----

    internal static string Curl(Snapshot s)
    {
        List<string> parts = [(s.Method == "GET" && s.Payload == Payload.None ? "curl " : $"curl -X {s.Method} ") + Sh(s.Url)];
        if (s.Basic is { } b)
            parts.Add((b.Type switch { AuthType.Digest => "--digest ", AuthType.Ntlm => "--ntlm ", _ => "" }) + "-u " + Sh($"{b.User}:{b.Password}"));
        parts.AddRange(s.Headers.Select(h => "-H " + Sh($"{h.Name}: {h.Value}")));
        switch (s.Payload)
        {
            case Payload.Text: parts.Add("--data-raw " + Sh(s.Text)); break;
            case Payload.File: parts.Add("--data-binary " + Sh("@" + s.Text)); break;
            case Payload.UrlEncoded: parts.AddRange(s.Fields.Select(f => "--data-urlencode " + Sh($"{f.Key}={f.Value}"))); break;
            case Payload.Multipart: parts.AddRange(s.Fields.Select(CurlFormField)); break;
        }
        return string.Join(" \\\n  ", parts);
    }

    /// <summary>-F name=value / name=@path, with ;type=; a text value curl would read as a file goes through --form-string.</summary>
    static string CurlFormField(KeyValue f)
    {
        if (!f.IsFile && (f.Value.StartsWith('@') || f.Value.StartsWith('<'))) return "--form-string " + Sh($"{f.Key}={f.Value}");
        return "-F " + Sh($"{f.Key}={(f.IsFile ? "@" : "")}{f.Value}{(f.ContentType is { } t ? ";type=" + t : "")}");
    }

    static string HttPie(Snapshot s)
    {
        List<string> parts = ["http"];
        if (s.Payload == Payload.UrlEncoded || (s.Payload == Payload.Multipart && s.Fields.Any(f => f.IsFile))) parts.Add("--form");
        else if (s.Payload == Payload.Multipart) parts.Add("--multipart");
        if (s.Basic is { } b)
            parts.Add((b.Type == AuthType.Digest ? "-A digest " : "") + "-a " + Sh($"{b.User}:{b.Password}"));
        parts.Add(s.Method + " " + Sh(s.Url));
        parts = [string.Join(' ', parts)];
        parts.AddRange(s.Headers.Select(h => Sh($"{h.Name}:{h.Value}")));
        if (s.Payload is Payload.UrlEncoded or Payload.Multipart)
            parts.AddRange(s.Fields.Select(f => Sh($"{f.Key}{(f.IsFile ? "@" : "=")}{f.Value}{(f.IsFile && f.ContentType is { } t ? ";type=" + t : "")}")));
        if (s.Payload == Payload.Text) parts.Add("--raw " + Sh(s.Text));
        var command = string.Join(" \\\n  ", parts);
        return s.Payload == Payload.File ? command + " \\\n  < " + Sh(s.Text) : command;
    }

    static string CSharp(Snapshot s)
    {
        var sb = new StringBuilder();
        sb.Append("using var client = new HttpClient();\n");
        sb.Append($"using var request = new HttpRequestMessage(new HttpMethod({Q(s.Method)}), {Q(s.Url)});\n");
        foreach (var (name, value) in s.HeadersWithBasic().Where(h => !h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
            sb.Append($"request.Headers.TryAddWithoutValidation({Q(name)}, {Q(value)});\n");
        switch (s.Payload)
        {
            case Payload.Text:
                sb.Append($"request.Content = new StringContent({CSharpText(s.Text)});\n");
                break;
            case Payload.File:
                sb.Append($"request.Content = new StreamContent(File.OpenRead({Q(s.Text)}));\n");
                break;
            case Payload.UrlEncoded:
                sb.Append("request.Content = new FormUrlEncodedContent(\n[\n");
                foreach (var f in s.Fields) sb.Append($"    new KeyValuePair<string, string>({Q(f.Key)}, {Q(f.Value)}),\n");
                sb.Append("]);\n");
                break;
            case Payload.Multipart:
                sb.Append("var form = new MultipartFormDataContent();\n");
                foreach (var f in s.Fields)
                    sb.Append(f.IsFile
                        ? $"form.Add(new StreamContent(File.OpenRead({Q(f.Value)})){CSharpType(f)}, {Q(f.Key)}, {Q(Path.GetFileName(f.Value))});\n"
                        : $"form.Add(new StringContent({Q(f.Value)}){CSharpType(f)}, {Q(f.Key)});\n");
                sb.Append("request.Content = form;\n");
                break;
        }
        if (s.Payload is Payload.Text or Payload.File && s.ContentType is { } ct)
            sb.Append($"request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse({Q(ct)});\n");
        sb.Append("using var response = await client.SendAsync(request);\n");
        sb.Append("Console.WriteLine((int)response.StatusCode);\n");
        sb.Append("Console.WriteLine(await response.Content.ReadAsStringAsync());\n");
        return sb.ToString();
    }

    /// <summary>Multi-line text as a raw string literal (readable JSON); single-line or awkward text as a regular literal.</summary>
    static string CSharpText(string text) =>
        text.Contains('\n') && !text.Contains("\"\"\"", StringComparison.Ordinal)
            ? "\"\"\"\n" + string.Join('\n', text.Replace("\r\n", "\n").Split('\n').Select(l => l.Length == 0 ? l : "    " + l)) + "\n    \"\"\""
            : Q(text);

    static string JavaScript(Snapshot s)
    {
        var sb = new StringBuilder();
        var usesFiles = s.Payload == Payload.File || s.Fields.Any(f => f.IsFile);
        if (usesFiles) sb.Append("import fs from \"node:fs\";\n\n");
        if (s.Payload == Payload.Multipart)
        {
            sb.Append("const form = new FormData();\n");
            foreach (var f in s.Fields)
                sb.Append(f.IsFile
                    ? $"form.append({Q(f.Key)}, await fs.openAsBlob({Q(f.Value)}{(f.ContentType is { } t ? $", {{ type: {Q(t)} }}" : "")}), {Q(Path.GetFileName(f.Value))});\n"
                    : f.ContentType is { } type
                        ? $"form.append({Q(f.Key)}, new Blob([{Q(f.Value)}], {{ type: {Q(type)} }}));\n"
                        : $"form.append({Q(f.Key)}, {Q(f.Value)});\n");
            sb.Append('\n');
        }
        sb.Append($"const response = await fetch({Q(s.Url)}, {{\n");
        sb.Append($"  method: {Q(s.Method)},\n");
        var headers = s.HeadersWithBasic().ToList();
        if (headers.Count > 0)
        {
            sb.Append("  headers: {\n");
            foreach (var (name, value) in headers) sb.Append($"    {Q(name)}: {Q(value)},\n");
            sb.Append("  },\n");
        }
        switch (s.Payload)
        {
            case Payload.Text:
                sb.Append("  body: ").Append(s.IsJson && IsJson(s.Text) ? $"JSON.stringify({Indent(s.Text.Trim(), "  ")})" : Q(s.Text)).Append(",\n");
                break;
            case Payload.File: sb.Append($"  body: await fs.openAsBlob({Q(s.Text)}),\n"); break;
            case Payload.UrlEncoded:
                sb.Append("  body: new URLSearchParams([\n");
                foreach (var f in s.Fields) sb.Append($"    [{Q(f.Key)}, {Q(f.Value)}],\n");
                sb.Append("  ]),\n");
                break;
            case Payload.Multipart: sb.Append("  body: form,\n"); break;
        }
        sb.Append("});\n");
        sb.Append("console.log(response.status);\n");
        sb.Append("console.log(await response.text());\n");
        return sb.ToString();
    }

    static string Python(Snapshot s)
    {
        var sb = new StringBuilder("import requests\n\n");
        sb.Append($"url = {Q(s.Url)}\n");
        var headers = s.HeadersWithBasic().ToList();
        if (headers.Count > 0)
        {
            sb.Append("headers = {\n");
            foreach (var (name, value) in headers) sb.Append($"    {Q(name)}: {Q(value)},\n");
            sb.Append("}\n");
        }
        string? data = null, files = null;
        switch (s.Payload)
        {
            case Payload.Text: sb.Append($"data = {PythonText(s.Text)}\n"); data = "data"; break;
            case Payload.File: sb.Append($"data = open({Q(s.Text)}, \"rb\")\n"); data = "data"; break;
            case Payload.UrlEncoded:
                sb.Append("data = [\n");
                foreach (var f in s.Fields) sb.Append($"    ({Q(f.Key)}, {Q(f.Value)}),\n");
                sb.Append("]\n");
                data = "data";
                break;
            case Payload.Multipart:
                sb.Append("files = [\n");
                foreach (var f in s.Fields)
                    sb.Append(f.IsFile
                        ? $"    ({Q(f.Key)}, ({Q(Path.GetFileName(f.Value))}, open({Q(f.Value)}, \"rb\"){PyType(f)})),\n"
                        : $"    ({Q(f.Key)}, (None, {Q(f.Value)}{PyType(f)})),\n");
                sb.Append("]\n");
                files = "files";
                break;
        }
        sb.Append($"\nresponse = requests.request({Q(s.Method)}, url");
        if (headers.Count > 0) sb.Append(", headers=headers");
        if (data is not null) sb.Append(", data=data");
        if (files is not null) sb.Append(", files=files");
        sb.Append(")\n");
        sb.Append("print(response.status_code)\n");
        sb.Append("print(response.text)\n");
        return sb.ToString();
    }

    static string CSharpType(KeyValue f) =>
        f.ContentType is { } t ? $" {{ Headers = {{ ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse({Q(t)}) }} }}" : "";

    /// <summary>Content-Disposition for a Go CreatePart, quoted the way CreateFormFile does it.</summary>
    static string GoDisposition(KeyValue f)
    {
        static string E(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"form-data; name=\"{E(f.Key)}\"" + (f.IsFile ? $"; filename=\"{E(Path.GetFileName(f.Value))}\"" : "");
    }

    static string PyType(KeyValue f) => f.ContentType is { } t ? ", " + Q(t) : "";

    static string PythonText(string text) =>
        text.Contains('\n') && !text.Contains("'''", StringComparison.Ordinal) && !text.Contains('\\') && !text.EndsWith('\'')
            ? "'''" + text + "'''"
            : Q(text);

    static string Go(Snapshot s)
    {
        HashSet<string> imports = ["fmt", "io", "net/http"];
        var setup = new StringBuilder();
        var bodyExpr = "nil";
        switch (s.Payload)
        {
            case Payload.Text:
                imports.Add("strings");
                bodyExpr = "strings.NewReader(" + (s.Text.Contains('`') ? Q(s.Text) : "`" + s.Text + "`") + ")";
                break;
            case Payload.File:
                imports.Add("os");
                setup.Append($"\tfile, err := os.Open({Q(s.Text)})\n\tif err != nil {{\n\t\tpanic(err)\n\t}}\n\tdefer file.Close()\n\n");
                bodyExpr = "file";
                break;
            case Payload.UrlEncoded:
                imports.Add("net/url");
                imports.Add("strings");
                setup.Append("\tform := url.Values{}\n");
                foreach (var f in s.Fields) setup.Append($"\tform.Add({Q(f.Key)}, {Q(f.Value)})\n");
                setup.Append('\n');
                bodyExpr = "strings.NewReader(form.Encode())";
                break;
            case Payload.Multipart:
                imports.Add("bytes");
                imports.Add("mime/multipart");
                setup.Append("\tbody := &bytes.Buffer{}\n\twriter := multipart.NewWriter(body)\n");
                foreach (var f in s.Fields)
                {
                    // A typed part needs CreatePart with its own headers (WriteField / CreateFormFile fix the type).
                    var typed = f.ContentType is { } t
                        ? $"writer.CreatePart(textproto.MIMEHeader{{\"Content-Disposition\": {{{Q(GoDisposition(f))}}}, \"Content-Type\": {{{Q(t)}}}}})"
                        : null;
                    if (typed is not null) imports.Add("net/textproto");
                    if (!f.IsFile)
                    {
                        setup.Append(typed is null
                            ? $"\twriter.WriteField({Q(f.Key)}, {Q(f.Value)})\n"
                            : $"\tif part, err := {typed}; err == nil {{\n\t\tpart.Write([]byte({Q(f.Value)}))\n\t}}\n");
                        continue;
                    }
                    imports.Add("os");
                    setup.Append($"\tif f, err := os.Open({Q(f.Value)}); err == nil {{\n")
                        .Append($"\t\tpart, _ := {typed ?? $"writer.CreateFormFile({Q(f.Key)}, {Q(Path.GetFileName(f.Value))})"}\n")
                        .Append("\t\tio.Copy(part, f)\n\t\tf.Close()\n\t}\n");
                }
                setup.Append("\twriter.Close()\n\n");
                bodyExpr = "body";
                break;
        }

        var sb = new StringBuilder("package main\n\nimport (\n");
        foreach (var i in imports.Order(StringComparer.Ordinal)) sb.Append($"\t\"{i}\"\n");
        sb.Append(")\n\nfunc main() {\n").Append(setup);
        sb.Append($"\treq, err := http.NewRequest({Q(s.Method)}, {Q(s.Url)}, {bodyExpr})\n");
        sb.Append("\tif err != nil {\n\t\tpanic(err)\n\t}\n");
        foreach (var (name, value) in s.HeadersWithBasic()) sb.Append($"\treq.Header.Add({Q(name)}, {Q(value)})\n");
        if (s.Payload == Payload.Multipart) sb.Append("\treq.Header.Set(\"Content-Type\", writer.FormDataContentType())\n");
        if (s.Payload == Payload.UrlEncoded) sb.Append("\treq.Header.Set(\"Content-Type\", \"application/x-www-form-urlencoded\")\n");
        sb.Append("\n\tres, err := http.DefaultClient.Do(req)\n");
        sb.Append("\tif err != nil {\n\t\tpanic(err)\n\t}\n");
        sb.Append("\tdefer res.Body.Close()\n\n");
        sb.Append("\tdata, _ := io.ReadAll(res.Body)\n");
        sb.Append("\tfmt.Println(res.Status)\n");
        sb.Append("\tfmt.Println(string(data))\n}\n");
        return sb.ToString();
    }

    static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException) { return false; }
    }

    static string Indent(string text, string prefix) => text.Replace("\r\n", "\n").Replace("\n", "\n" + prefix, StringComparison.Ordinal);
}
