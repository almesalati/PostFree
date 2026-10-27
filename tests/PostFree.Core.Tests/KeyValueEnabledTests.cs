using System.Net;
using System.Text;
using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Disabled rows are never sent; form-data parts and url-encoded bodies go out as expected.</summary>
public sealed class KeyValueEnabledTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-kv-" + Guid.NewGuid().ToString("N"));
    readonly Capture _server = new();

    public KeyValueEnabledTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string Body { get; private set; } = "";
        /// <summary>Multipart parts as sent: (name, media type, streamed from disk). The content is disposed after the send.</summary>
        public List<(string? Name, string? Type, bool Streamed)> Parts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            (Last, Body) = (r, r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct));
            Parts.Clear();
            if (r.Content is MultipartFormDataContent mp)
                Parts.AddRange(mp.Select(p => (p.Headers.ContentDisposition?.Name, p.Headers.ContentType?.MediaType, p is StreamContent)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    async Task<HttpRequestMessage> Send(RequestItem request, VariableContext? vars = null)
    {
        await new HttpEngine(new CookieContainer(), _server).SendAsync(request, vars ?? new VariableContext(), TestContext.Current.CancellationToken);
        return _server.Last!;
    }

    static RequestItem Post(BodyMode mode, params KeyValue[] form) =>
        new() { Method = "POST", Url = "http://api.test/x?on=1", Body = new RequestBody { Mode = mode, Form = [.. form] } };

    [Fact]
    public async Task Disabled_params_headers_and_form_fields_are_not_sent()
    {
        var request = Post(BodyMode.FormUrlEncoded, new() { Key = "a", Value = "1" }, new() { Key = "off", Value = "2", Enabled = false });
        request.DisabledParams = [new() { Key = "skip", Value = "1", Enabled = false }];
        request.Headers = [new() { Key = "X-On", Value = "1" }, new() { Key = "X-Off", Value = "1", Enabled = false }];

        var sent = await Send(request);

        Assert.Equal("http://api.test/x?on=1", sent.RequestUri!.ToString());
        Assert.True(sent.Headers.Contains("X-On"));
        Assert.False(sent.Headers.Contains("X-Off"));
        Assert.Equal("a=1", _server.Body);
    }

    [Fact]
    public async Task Url_encoded_body_escapes_plus_spaces_and_unicode_and_keeps_a_user_content_type()
    {
        var request = Post(BodyMode.FormUrlEncoded, new() { Key = "q", Value = "a+b c" }, new() { Key = "名", Value = "é&=" });
        var sent = await Send(request);
        Assert.Equal("q=a%2Bb+c&%E5%90%8D=%C3%A9%26%3D", _server.Body);
        Assert.Equal("application/x-www-form-urlencoded", sent.Content!.Headers.ContentType!.MediaType);

        request.Headers = [new() { Key = "Content-Type", Value = "application/x-www-form-urlencoded; charset=utf-8" }];
        sent = await Send(request);
        Assert.Equal("utf-8", sent.Content!.Headers.ContentType!.CharSet);
    }

    [Fact]
    public async Task Multipart_streams_file_parts_with_their_content_type_and_repeats_a_key_for_several_files()
    {
        string a = Path.Combine(_root, "a.png"), b = Path.Combine(_root, "b.xyz"), c = Path.Combine(_root, "c.PDF");
        foreach (var path in new[] { a, b, c }) await File.WriteAllTextAsync(path, "PNG", TestContext.Current.CancellationToken);
        var request = Post(BodyMode.FormData,
            new() { Key = "meta", Value = "{\"x\":1}", ContentType = "application/json" },
            new() { Key = "files", Value = a, IsFile = true, ContentType = "{{type}}" },
            new() { Key = "files", Value = b, IsFile = true },
            new() { Key = "doc", Value = c, IsFile = true },
            new() { Key = "off", Value = "x", Enabled = false });

        var sent = await Send(request, new VariableContext { Local = { ["type"] = "image/png" } });

        Assert.Equal([("meta", "application/json", false), ("files", "image/png", true), ("files", "application/octet-stream", true),
            ("doc", "application/pdf", true)],
            _server.Parts);
        Assert.Contains("PNG", _server.Body);
        Assert.DoesNotContain("\"off\"", _server.Body);
        var type = sent.Content!.Headers.ContentType!;
        Assert.Equal("multipart/form-data", type.MediaType);
        Assert.NotNull(type.Parameters.Single(p => p.Name == "boundary").Value);
    }

    [Fact]
    public async Task A_missing_form_file_fails_with_its_path()
    {
        var missing = Path.Combine(_root, "nope.bin");
        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => Send(Post(BodyMode.FormData, new KeyValue { Key = "f", Value = missing, IsFile = true })));
        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public void Disabled_environment_variables_are_undefined_even_with_a_current_value()
    {
        var env = new EnvironmentModel { Variables = [new() { Key = "on", Value = "1" }, new() { Key = "off", Value = "2", Enabled = false }] };
        var ctx = new VariableContext();
        ctx.AddEnvironment(env, new Dictionary<string, string> { ["off"] = "local", ["on"] = "local-on", ["scripted"] = "s" });
        Assert.Equal(("local-on", null, "s"), (ctx.Get("on"), ctx.Get("off"), ctx.Get("scripted")));
        Assert.Equal("{{off}}", ctx.Resolve("{{off}}"));
    }

    [Fact]
    public void Curl_and_code_snippets_skip_disabled_rows_and_carry_part_types()
    {
        var request = Post(BodyMode.FormData,
            new() { Key = "f", Value = "/tmp/a.png", IsFile = true, ContentType = "image/png" },
            new() { Key = "off", Value = "x", Enabled = false },
            new() { Key = "at", Value = "@not-a-file" });
        request.Headers = [new() { Key = "X-Off", Value = "1", Enabled = false }];

        var curl = CurlConverter.ToCurl(request);
        Assert.Contains("-F 'f=@/tmp/a.png;type=image/png'", curl);
        Assert.Contains("--form-string 'at=@not-a-file'", curl);
        Assert.DoesNotContain("off", curl, StringComparison.OrdinalIgnoreCase);
        foreach (var target in Enum.GetValues<CodeTarget>())
            Assert.DoesNotContain("X-Off", CodeGenerator.Generate(request, null, target));
        Assert.Contains("open(\"/tmp/a.png\", \"rb\"), \"image/png\")", CodeGenerator.Generate(request, null, CodeTarget.Python));
        Assert.Contains("File.OpenRead(\"/tmp/a.png\")) { Headers = { ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(\"image/png\") } }",
            CodeGenerator.Generate(request, null, CodeTarget.CSharp));
        Assert.Contains("fs.openAsBlob(\"/tmp/a.png\", { type: \"image/png\" })", CodeGenerator.Generate(request, null, CodeTarget.JavaScript));
        var go = CodeGenerator.Generate(request, null, CodeTarget.Go);
        Assert.Contains("writer.CreatePart(textproto.MIMEHeader{\"Content-Disposition\": {\"form-data; name=\\\"f\\\"; filename=\\\"a.png\\\"\"}, \"Content-Type\": {\"image/png\"}})", go);
        Assert.Contains("\"net/textproto\"", go);

        var parsed = CurlConverter.Parse(curl);
        Assert.Equal(("f", "/tmp/a.png", true, "image/png"), (parsed.Body.Form[0].Key, parsed.Body.Form[0].Value, parsed.Body.Form[0].IsFile, parsed.Body.Form[0].ContentType));
    }

    [Fact]
    public void Postman_round_trips_disabled_params_part_types_and_multi_file_fields()
    {
        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        const string json = """
        { "info": { "name": "C", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [ { "name": "Up", "request": { "method": "POST",
            "url": { "raw": "http://x.test/u?a=1", "query": [ { "key": "a", "value": "1" }, { "key": "b", "value": "2", "disabled": true } ] },
            "body": { "mode": "formdata", "formdata": [
              { "key": "files", "type": "file", "src": [ "C:/a.png", "C:/b.png" ], "contentType": "image/png" },
              { "key": "note", "type": "text", "value": "hi" } ] } } } ] }
        """;

        var col = PostmanConverter.ImportCollection(store, ws, json);
        var up = col.Requests.Single();
        Assert.Equal("http://x.test/u?a=1", up.Url);
        Assert.Equal([("b", "2", false)], up.DisabledParams!.Select(p => (p.Key, p.Value, p.Enabled)));
        Assert.Equal([("files", "C:/a.png", "image/png"), ("files", "C:/b.png", "image/png"), ("note", "hi", null)],
            up.Body.Form.Select(f => (f.Key, f.Value, f.ContentType)));

        Assert.Equal(1, up.DisabledParams![0].Index);
        var again = PostmanConverter.ImportCollection(store, ws, PostmanConverter.ExportCollection(col)).Requests.Single();
        Assert.Equal(("http://x.test/u?a=1", "b", 1), (again.Url, again.DisabledParams!.Single().Key, again.DisabledParams![0].Index));
        Assert.Equal(up.Body.Form.Select(f => (f.Key, f.Value, f.ContentType)), again.Body.Form.Select(f => (f.Key, f.Value, f.ContentType)));
    }

    [Fact]
    public void Disabled_params_go_back_to_their_index()
    {
        Assert.Equal(["a", "b", "c", "d", "e"], KeyValue.Interleave(["a", "c", "e"], [(3, "d"), (1, "b")]));
        Assert.Equal(["off", "x", "end"], KeyValue.Interleave(["x"], [(0, "off"), ((int?)null, "end")]));
        Assert.Equal(["x", "far"], KeyValue.Interleave(["x"], [(9, "far")])); // the URL lost params since: clamped

        var postman = PostmanConverter.ExportCollection(new Folder
        {
            Name = "C",
            Requests = { new RequestItem { Name = "R", Url = "http://x.test/?a=1&c=3", DisabledParams = [new() { Key = "b", Enabled = false, Index = 1 }] } },
        });
        var query = System.Text.Json.Nodes.JsonNode.Parse(postman)!["item"]![0]!["request"]!["url"]!["query"]!.AsArray();
        Assert.Equal(["a", "b", "c"], query.Select(q => (string)q!["key"]!));
    }

    [Fact]
    public void New_fields_are_left_out_of_the_file_when_unset()
    {
        var json = Encoding.UTF8.GetString(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new RequestItem { Body = new RequestBody { Form = [new() { Key = "a" }] } }, WorkspaceStore.Json));
        Assert.DoesNotContain("disabledParams", json);
        Assert.DoesNotContain("contentType", json);
    }
}
