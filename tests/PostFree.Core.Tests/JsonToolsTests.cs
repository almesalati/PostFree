using System.Text;
using PostFree.Core.Model;
using PostFree.Core.Http;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

public sealed class JsonToolsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-json-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    const string Json = """{"items":[{"name":"a","price":5},{"name":"b","price":15}],"total":2}""";

    [Fact]
    public void Filter_supports_jsonpath_shorthand_and_reports_errors()
    {
        Assert.Equal("2", JsonFilter.Apply(Json, "$.total"));
        Assert.Equal("2", JsonFilter.Apply(Json, "total")); // "$." is optional
        Assert.Equal("[\n  \"a\",\n  \"b\"\n]".ReplaceLineEndings(), JsonFilter.Apply(Json, "items[*].name").ReplaceLineEndings());
        Assert.Equal("\"a\"", JsonFilter.Apply(Json, "$.items[?@.price < 10].name"));
        Assert.Equal("[]", JsonFilter.Apply(Json, "$.missing"));
        Assert.Contains("\"total\": 2", JsonFilter.Apply(Json, " "));
        Assert.Throws<FormatException>(() => JsonFilter.Apply(Json, "$.items[?"));
        Assert.Throws<FormatException>(() => JsonFilter.Apply("{oops", "$"));
    }

    [Fact]
    public void TryFormat_pretty_prints_or_locates_the_error()
    {
        Assert.Contains("\"a\": 1", JsonFilter.TryFormat("{\"a\":1, /* c */}", out var none));
        Assert.Null(none);
        Assert.Null(JsonFilter.TryFormat("{\n  \"a\": }", out var error));
        Assert.StartsWith("Line 2", error);
    }

    [Fact]
    public void Response_history_keeps_newest_entries_and_round_trips_binary()
    {
        var history = new ResponseHistory(_root);
        var id = Guid.NewGuid();
        for (var i = 0; i < ResponseHistory.MaxEntries + 3; i++)
            history.Add(id, "GET", $"http://x/{i}", Response(Encoding.UTF8.GetBytes($"{{\"i\":{i}}}")));
        var binary = history.Add(id, "POST", "http://x/bin", Response([0xFF, 0x00, 0xFE]) with { ContentType = "application/octet-stream" });

        var list = history.List(id);
        Assert.Equal(ResponseHistory.MaxEntries, list.Count);
        Assert.Equal("http://x/bin", list[0].Url);
        Assert.True(list[0].BodyIsBase64);
        Assert.Equal("", list[1].Body); // metadata only
        Assert.Equal([0xFF, 0x00, 0xFE], history.Load(id, list[0])!.ToResponse().Body);
        Assert.Equal(TimeSpan.FromMilliseconds(5), history.Load(id, list[0])!.ToResponse().TimeToFirstByte);
        Assert.Equal("{\"i\":27}", history.Load(id, list[1])!.ToResponse().BodyText);

        history.Delete(id, binary);
        Assert.Equal("http://x/27", history.List(id)[0].Url);
        history.Clear(id);
        Assert.Empty(history.List(id));
    }

    [Fact]
    public void Response_history_keeps_the_request_without_resolved_credentials()
    {
        var history = new ResponseHistory(_root);
        var id = Guid.NewGuid();
        var request = new RequestItem { Id = id, Method = "POST", Url = "{{base}}/pay", Description = "notes", Headers = [new() { Key = "X-Id", Value = "{{pass}}" }], Examples = [new()] };
        request.Body.Raw = """{"p":"{{pass}}"}""";
        var response = Response("{}"u8.ToArray()) with
        {
            SentMethod = "POST", SentBody = """{"p":"s3cret pass"}""",
            SentHeaders = [new("Authorization", "Bearer abc"), new("X-Id", "s3cret pass"), new("Accept", "*/*")],
        };
        history.Add(id, "POST", "http://x/pay", response, HistoryRequest.From(request, response, ["s3cret pass"]));

        Assert.Null(history.List(id)[0].Request); // metadata only
        var entry = history.Load(id, history.List(id)[0])!;
        var shown = entry.ToResponse();
        Assert.Equal(("POST", "http://x/pay"), (shown.SentMethod, shown.RequestUrl));
        Assert.Equal([Prompts.Mask, Prompts.Mask, "*/*"], shown.SentHeaders!.Select(h => h.Value));
        Assert.DoesNotContain("s3cret", shown.SentBody);
        var back = entry.Request!.ToRequest()!;
        Assert.Equal(("{{base}}/pay", request.Body.Raw, "{{pass}}"), (back.Url, back.Body.Raw, back.Headers[0].Value));
        Assert.Null(back.Description);
        Assert.Empty(back.Examples);

        // Over the limit: the response is still recorded, the editor state isn't.
        request.Body.Raw = new string('x', ResponseHistory.MaxBodyBytes + 1);
        Assert.Null(HistoryRequest.From(request, null, []).ToRequest());
    }

    [Fact]
    public void Response_history_lists_entries_written_before_the_body_went_last()
    {
        var history = new ResponseHistory(_root);
        var id = Guid.NewGuid();
        var dir = Path.Combine(_root, WorkspaceStore.LocalDir, "responses", id.ToString("N"));
        Directory.CreateDirectory(dir);
        // The earlier layout: body ahead of the flags, every quote escaped.
        File.WriteAllText(Path.Combine(dir, $"{new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks:D19}.json"),
            """{"At":"2023-01-01T00:00:00+00:00","Method":"GET","Url":"http://x/old","Status":200,"Reason":"OK","ElapsedMs":3,"TtfbMs":null,"Size":3,"Headers":[],"ContentType":null,"Body":"/w8=","BodyIsBase64":true,"BodyTruncated":false}""");
        var added = history.Add(id, "GET", "http://x/new", Response("{\"a\":\"<b>\"}"u8.ToArray()));
        // Headers past the 16 KB head: read in full.
        var big = Response([0xFF]) with { Headers = [new("X-Big", new string('h', 20_000))] };
        history.Add(id, "GET", "http://x/big", big);

        var list = history.List(id);
        Assert.Equal(["http://x/big", "http://x/new", "http://x/old"], list.Select(e => e.Url));
        Assert.True(list[0].BodyIsBase64);
        Assert.Equal(20_000, list[0].Headers[0].Value.Length);
        Assert.False(list[1].BodyIsBase64);
        Assert.True(list[2].BodyIsBase64);
        Assert.Equal([0xFF, 0x0F], history.Load(id, list[2])!.ToResponse().Body);
        Assert.Equal("{\"a\":\"<b>\"}", history.Load(id, added)!.ToResponse().BodyText);
        Assert.Contains("\"Body\":\"{\\\"a\\\":\\\"<b>\\\"}\"}", File.ReadAllText(Path.Combine(dir, $"{added.At.UtcTicks:D19}.json"))); // last, unescaped
    }

    static ResponseData Response(byte[] body) =>
        new(200, "OK", [new("Content-Type", "application/json")], body, TimeSpan.FromMilliseconds(12), "application/json")
        { TimeToFirstByte = TimeSpan.FromMilliseconds(5) };
}
