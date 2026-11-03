using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Response shaping off the UI thread (what a send or a history entry pays before the swap), skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *ResponsePerfTests
/// Each line: best wall time of a few warm runs and the bytes allocated by one.
/// </summary>
public sealed class ResponsePerfTests
{
    static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    static void Bench(string name, int runs, Action action)
    {
        action(); // JIT and first-use caches
        var best = double.MaxValue;
        long allocated = 0;
        for (var i = 0; i < runs; i++)
        {
            GC.Collect();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            action();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Report($"RESPONSE {name,-44} {best,8:0.0} ms   {allocated / 1048576.0,8:0.0} MB allocated");
    }

    /// <summary>Minified JSON of user objects, about <paramref name="bytes"/> long (as UiPerfTests).</summary>
    static string Json(int bytes)
    {
        var sb = new StringBuilder(bytes + 256).Append('[');
        for (var i = 0; sb.Length < bytes; i++)
            sb.Append(i == 0 ? "" : ",").Append($$$"""{"id":{{{i}}},"name":"user {{{i}}}","email":"user{{{i}}}@example.com","active":{{{(i % 2 == 0 ? "true" : "false")}}},"tags":["a","b","c"],"address":{"street":"{{{i}}} Main St","city":"Springfield","zip":"{{{10000 + i}}}"}}""");
        return sb.Append(']').ToString();
    }

    static ResponseData Data(string body, string type) =>
        new(200, "OK", [new("Content-Type", type)], Encoding.UTF8.GetBytes(body), TimeSpan.FromMilliseconds(5), type);

    [Fact(Explicit = true)]
    public void Response_view_model_shaping()
    {
        foreach (var mb in new[] { 1, 10, 50 })
        {
            var data = Data(Json(mb * 1024 * 1024), "application/json");
            Bench($"{mb} MB JSON view-model", mb >= 50 ? 3 : 5, () => _ = new ResponseViewModel(data, null, [], []));
            var raw = data.BodyText;
            Bench($"  {mb} MB BodyText", 3, () => _ = data.BodyText);
            Bench($"  {mb} MB DisplayLines", 3, () => _ = ResponseViewModel.DisplayLines(raw));
            Bench($"  {mb} MB Document(raw)", 3, () => _ = ResponseViewModel.Document(raw, null));
            Bench($"  {mb} MB PrettyJson", 3, () => _ = RequestTabViewModel.PrettyJson(raw));
            var pretty = RequestTabViewModel.PrettyJson(raw)!;
            Bench($"  {mb} MB Document(pretty)", 3, () => _ = ResponseViewModel.Document(pretty, null));
            Bench($"  {mb} MB Sniff", 3, () => _ = ContentSniffer.Detect(data.ContentType, data.Body));
        }
        var html = Data("<!doctype html><html><body>" + string.Concat(Enumerable.Repeat("<div class=\"row\"><a href=\"/x\">link</a> text text text</div>\n", 20_000)) + "</body></html>", "text/html");
        Bench("1.3 MB HTML view-model", 5, () => _ = new ResponseViewModel(html, null, [], []));

        var tenMb = Data(Json(10 * 1024 * 1024), "application/json");
        Bench("10 MB JSON tree (parse + first level)", 5, () =>
        {
            var doc = JsonDocument.Parse(tenMb.Body, new JsonDocumentOptions { AllowTrailingCommas = true });
            _ = new JsonTree(doc.RootElement);
        });
    }
}
