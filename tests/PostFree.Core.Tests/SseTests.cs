using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class SseTests
{
    static List<SseEvent> Parse(string text, int chunk = int.MaxValue, SseParser? parser = null)
    {
        parser ??= new SseParser();
        var bytes = Encoding.UTF8.GetBytes(text);
        List<SseEvent> events = [];
        for (var i = 0; i < bytes.Length; i += chunk) parser.Feed(bytes.AsSpan(i, Math.Min(chunk, bytes.Length - i)), events);
        return events;
    }

    static (string, string, string)[] Shape(List<SseEvent> events) => [.. events.Select(e => (e.Type, e.Id, e.Data))];

    [Fact]
    public void Data_lines_join_with_lf_and_fields_follow_the_spec()
    {
        const string stream = ": keep-alive\n" +
            "data: first\n" +
            "data:second\n" +
            "\n" +
            "event: add\n" +
            "id: 7\n" +
            "data:  two spaces: and a colon\n" +
            "unknown: ignored\n" +
            "\n" +
            "event: no-data\n" +
            "\n" +
            "data: after\n" +
            "\n";
        (string, string, string)[] expected = [("message", "", "first\nsecond"), ("add", "7", " two spaces: and a colon"), ("message", "7", "after")];
        Assert.Equal(expected, Shape(Parse(stream)));
        Assert.Equal(expected, Shape(Parse(stream, chunk: 1))); // every split point
    }

    [Fact]
    public void Fields_without_a_colon_and_an_unterminated_event()
    {
        // The spec's own example: "data" alone is an empty data line; the final event has no blank line, so it is dropped.
        Assert.Equal([("message", "", ""), ("message", "", "\n")], Shape(Parse("data\n\ndata\ndata\n\ndata:")));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    public void Every_line_ending_works_even_split_across_chunks(string eol)
    {
        var stream = $"data: a{eol}data: b{eol}{eol}data: c{eol}{eol}";
        for (var chunk = 1; chunk <= 4; chunk++)
            Assert.Equal([("message", "", "a\nb"), ("message", "", "c")], Shape(Parse(stream, chunk)));
        Assert.Equal(["x", "y"], Parse("data: x\r\n\rdata: y\n\r\n").Select(e => e.Data)); // mixed
    }

    [Fact]
    public void Only_one_leading_bom_is_skipped_and_utf8_survives_any_split()
    {
        Assert.Equal(["é € 😀"], Parse("﻿data: é € 😀\n\n", chunk: 1).Select(e => e.Data));
        Assert.Empty(Parse("﻿﻿data: x\n\n")); // the second BOM is part of the field name, so the field is unknown
    }

    [Fact]
    public void Ids_persist_ignore_nul_and_update_without_data()
    {
        var parser = new SseParser();
        Assert.Equal([("message", "1", "a"), ("message", "1", "b")], Shape(Parse("id: 1\ndata: a\n\ndata: b\n\n", parser: parser)));
        Assert.Empty(Parse("id: 2\n\n", parser: parser)); // no data: nothing dispatched, the ID still moves on
        Assert.Equal("2", parser.LastEventId);
        Assert.Empty(Parse("id: 3\0x\n\n", parser: parser)); // NUL: ignored
        Assert.Equal("2", parser.LastEventId);
        Assert.Equal([("message", "", "c")], Shape(Parse("id\ndata: c\n\n", parser: parser))); // empty id resets it
    }

    [Fact]
    public void Retry_takes_ascii_digits_only()
    {
        var parser = new SseParser();
        Parse("retry: 1500\n\n", parser: parser);
        Assert.Equal(1500, parser.Retry);
        Parse("retry: 2s\nretry:\nretry: -1\nretry: 1 5\n\n", parser: parser);
        Assert.Equal(1500, parser.Retry);
        Parse("retry: 99999999999\n\n", parser: parser);
        Assert.Equal(int.MaxValue, parser.Retry);
    }

    [Fact]
    public void Reset_drops_the_partial_event_and_keeps_the_last_id()
    {
        var parser = new SseParser();
        Assert.Equal(["one"], Parse("id: 9\ndata: one\n\nevent: x\ndata: cut off", parser: parser).Select(e => e.Data));
        parser.Reset();
        Assert.Equal([("message", "9", "two")], Shape(Parse("﻿data: two\n\n", parser: parser)));
    }

    [Fact]
    public void Snippets_send_the_event_stream_accept_header()
    {
        Assert.Contains("Accept: text/event-stream", PostFree.Core.Import.CurlConverter.ToCurl(new RequestItem { Kind = RequestKind.Sse, Url = "http://x/feed" }));
        Assert.DoesNotContain("text/event-stream", PostFree.Core.Import.CurlConverter.ToCurl(
            new RequestItem { Kind = RequestKind.Sse, Url = "http://x/feed", Headers = [new() { Key = "accept", Value = "*/*" }] }));
    }

    // ---- Session against a local server ----

    static (HttpListener Listener, string Url) Listen()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        return (listener, $"http://localhost:{port}/");
    }

    static async Task Write(HttpListenerResponse res, string text, CancellationToken ct)
    {
        await res.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
        await res.OutputStream.FlushAsync(ct);
    }

    static HttpListenerResponse Stream(HttpListenerContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.SendChunked = true;
        return ctx.Response;
    }

    [Fact]
    public async Task Session_streams_reconnects_with_last_event_id_and_disconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        var (listener, url) = Listen();
        using var _ = listener;
        var seen = new List<string>();
        var server = Task.Run(async () =>
        {
            var first = await listener.GetContextAsync();
            seen.Add($"{first.Request.HttpMethod} {first.Request.Headers["Accept"]} {first.Request.Headers["Authorization"]} {new StreamReader(first.Request.InputStream).ReadToEnd()}");
            var res = Stream(first);
            await Write(res, "retry: 50\nid: 1\ndata: one\n\n", ct);
            await Task.Delay(1500, ct); // longer than the request timeout: it covers connecting only
            await Write(res, ": ping\ndata: two\n\n", ct);
            res.Close();

            var second = await listener.GetContextAsync();
            seen.Add($"Last-Event-ID {second.Request.Headers["Last-Event-ID"]}");
            res = Stream(second);
            await Write(res, "id: 2\ndata: three\n\n", ct); // left open: the client disconnects
        }, ct);

        var engine = new HttpEngine(new CookieContainer()) { Options = HttpOptions.Default with { TimeoutMs = 1000 } };
        await using var session = new SseSession(engine) { AutoReconnect = true, Jitter = () => 1 };
        List<SseEvent> events = [];
        List<SseNotice> notices = [];
        session.Event += e => { lock (events) events.Add(e); };
        session.Notice += n => { lock (notices) notices.Add(n); };
        var request = new RequestItem
        {
            Kind = RequestKind.Sse, Method = "POST", Url = url + "{{path}}",
            Body = new RequestBody { Mode = BodyMode.Json, Raw = """{"q":"{{path}}"}""" },
            Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "t" } },
        };
        await session.ConnectAsync(request, new VariableContext { Environment = { ["path"] = "feed" } }, ct);
        while (true)
        {
            lock (events) if (events.Count == 3) break;
            await Task.Delay(10, ct);
        }
        await session.DisconnectAsync();
        await server;

        Assert.Equal([("message", "1", "one"), ("message", "1", "two"), ("message", "2", "three")], Shape(events));
        Assert.Equal(["POST text/event-stream Bearer t {\"q\":\"feed\"}", "Last-Event-ID 1"], seen);
        Assert.Equal(["Connected", "Stream ended. Reconnecting in 0.05 s (attempt 1)…", "Reconnected (Last-Event-ID: 1)", "Disconnected"], notices.Select(n => n.Text));
        Assert.Equal([SseStatus.Open, SseStatus.Reconnecting, SseStatus.Open, SseStatus.Closed], notices.Select(n => n.Status));
        Assert.Equal("2", session.LastEventId);
    }

    /// <summary>Answers the n-th request (1-based) with <paramref name="respond"/>.</summary>
    sealed class Answers(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        int _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(Interlocked.Increment(ref _calls)));
    }

    [Fact]
    public async Task Reconnects_back_off_exponentially_up_to_a_cap_and_reset_once_open()
    {
        var ct = TestContext.Current.CancellationToken;
        static HttpResponseMessage Events(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
        var handler = new Answers(n => n switch
        {
            1 => Events("retry: 1000\ndata: a\n\n"), // ends at once
            9 => Events("retry: 500\ndata: b\n\n"), // opens (resets the backoff) with a new base, then ends
            _ => throw new HttpRequestException("down"), // no status: the network failed, so retried
        });
        List<double> waits = [];
        var waiting = new TaskCompletionSource();
        await using var session = new SseSession(new HttpEngine(new CookieContainer(), handler))
        {
            AutoReconnect = true,
            Jitter = () => 1, // the ceiling itself
            Delay = (delay, token) =>
            {
                lock (waits) waits.Add(delay.TotalMilliseconds);
                if (waits.Count < 11) return Task.CompletedTask;
                waiting.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token); // a long wait, cut short by Disconnect
            },
        };
        List<SseNotice> notices = [];
        session.Notice += n => { lock (notices) notices.Add(n); };

        await session.ConnectAsync(new RequestItem { Kind = RequestKind.Sse, Url = "http://sse.test/feed" }, new VariableContext(), ct);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal([1000, 2000, 4000, 8000, 16000, 32000, 60000, 60000, 500, 1000, 2000], waits);
        string[] texts = [.. notices.Select(n => n.Text)];
        Assert.Equal("Stream ended. Reconnecting in 1 s (attempt 1)…", texts[1]);
        Assert.Contains("down. Reconnecting in 60 s (attempt 8)…", texts);
        Assert.Contains("Reconnected", texts);
        Assert.Equal(("Disconnected", SseStatus.Closed), (notices[^1].Text, notices[^1].Status));

        // Full jitter: a random share of the ceiling, from the 3 s default when the server sent no retry.
        await using var fresh = new SseSession(new HttpEngine(new CookieContainer())) { Jitter = () => 0.25 };
        Assert.Equal([750, 1500, 15000], new[] { 1, 2, 30 }.Select(a => fresh.Backoff(a).TotalMilliseconds));
    }

    [Fact]
    public async Task A_response_that_is_not_an_event_stream_fails_the_connect()
    {
        var ct = TestContext.Current.CancellationToken;
        var (listener, url) = Listen();
        using var _ = listener;
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.ContentType = "application/json";
            await Write(ctx.Response, "{}", ct);
            ctx.Response.Close();
        }, ct);

        await using var session = new SseSession(new HttpEngine(new CookieContainer())) { AutoReconnect = true };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => session.ConnectAsync(new RequestItem { Kind = RequestKind.Sse, Url = url }, new VariableContext(), ct));
        Assert.Equal(HttpStatusCode.OK, ex.StatusCode);
        Assert.Contains("application/json", ex.Message);
        await server;
    }
}
