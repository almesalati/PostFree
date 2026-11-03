using System.Text;
using Avalonia.Threading;
using PostFree.Core.Http;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>The response's JSONPath filter: queries typed in a row over one body, a bad one between them, and the bar reopened.</summary>
public sealed class ResponseFilterTests
{
    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [Fact]
    public Task Queries_over_one_body_reuse_its_parse() => Sta.Run(async () =>
    {
        var body = Encoding.UTF8.GetBytes("""{"items":[{"name":"a","price":5},{"name":"b","price":15}],"total":2}""");
        var response = new ResponseViewModel(new ResponseData(200, "OK", [], body, TimeSpan.Zero, "application/json"), null, [], []);
        response.ToggleFilterCommand.Execute(null);

        response.FilterText = "$.total";
        await Until(() => response.FilterDocument?.Text == "2", "the first result");
        response.FilterText = "$.items[?@.price > 10].name";
        await Until(() => response.FilterDocument?.Text == "\"b\"", "the second result");
        response.FilterText = "$.items[?";
        await Until(() => response.FilterError is not null, "the query error");
        response.FilterText = "items[*].name";
        await Until(() => response.FilterError is null && response.FilterDocument?.Text.Contains("\"a\"", StringComparison.Ordinal) == true, "the third result");

        response.ToggleFilterCommand.Execute(null); // closed: the parsed body is let go
        response.ToggleFilterCommand.Execute(null);
        response.FilterText = "$.items[0].price";
        await Until(() => response.FilterDocument?.Text == "5", "the result after reopening");
    });
}
