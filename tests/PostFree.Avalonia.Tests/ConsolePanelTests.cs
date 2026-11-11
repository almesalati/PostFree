using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using TestResult = PostFree.Core.Scripting.TestResult;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // swaps the static AppSettings.Current
public sealed class ConsolePanelTests
{
    static async Task Settle()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Settles until <paramref name="done"/> (the flyout's content is built lazily, later under load), at most a few seconds.</summary>
    static async Task SettleUntil(Func<bool> done)
    {
        for (var until = DateTime.UtcNow.AddSeconds(5); !done() && DateTime.UtcNow < until;) await Settle();
    }

    static bool ConsoleShown(Window window) => window.GetVisualDescendants().OfType<PostFree.Desktop.Views.ConsoleView>()
        .Any(v => v.IsEffectivelyVisible && v.Bounds.Height > 0);

    // The console starts auto-hidden: View → Panels → Console used to hide it completely (edge tab included) instead of opening it.
    [Fact]
    public Task Toggling_the_auto_hidden_console_opens_and_closes_its_flyout() => Sta.Run(async () =>
    {
        var previous = AppSettings.Current;
        var settings = new AppSettings { FilePath = Path.Combine(Path.GetTempPath(), "postfree-settings-tests", Guid.NewGuid().ToString("N"), "settings.json") };
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await Settle();
            Assert.False(ConsoleShown(window));

            vm.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);
            await SettleUntil(() => ConsoleShown(window));
            Assert.True(ConsoleShown(window));

            vm.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);
            await SettleUntil(() => !ConsoleShown(window));
            Assert.False(ConsoleShown(window));
            Assert.True(vm.IsPanelVisible?.Invoke(MainViewModel.ConsolePanel)); // still at the edge, ready to open again
        }
        finally
        {
            window.Close();
            AppSettings.Current = previous;
        }
    });

    [Fact]
    public void Response_console_tab_counts_its_lines()
    {
        var response = new ResponseViewModel(null, "x", [], ["one", "[warn] two"]);
        Assert.Equal("Console 2", response.ConsoleHeader);

        response.ClearConsoleCommand.Execute(null);

        Assert.Equal("Console", response.ConsoleHeader);
    }

    static ResponseData Sent(string method, string url, int status = 200) =>
        new(status, "OK", [KeyValuePair.Create("Content-Type", "application/json")], "{\"a\":1}"u8.ToArray(), TimeSpan.FromMilliseconds(12), "application/json")
        { RequestUrl = url, SentMethod = method, SentHeaders = [KeyValuePair.Create("Accept", "*/*")] };

    [Fact]
    public void A_run_lists_pre_request_logs_script_sends_the_request_post_logs_and_failed_tests_in_order()
    {
        var request = new RequestItem { Name = "Get user", Url = "{{base}}/u" };
        var run = new RunResult(request, Sent("GET", "https://api.test/u"), [new TestResult("ok", true, null), new TestResult("has id", false, "expected 1")],
            ["pre one", "[warn] pre two", "post one"], null)
        {
            PreRequestConsoleCount = 2,
            Exchanges = [new ScriptExchange(1, "POST", "https://auth.test/token", Sent("POST", "https://auth.test/token"), null, DateTimeOffset.Now)],
        };

        var entries = ConsoleEntry.FromRun(run);

        Assert.Equal(["pre one", "POST https://auth.test/token", "pre two", "GET https://api.test/u", "post one", "Test failed: has id: expected 1"],
            entries.Select(e => e.Text));
        Assert.True(entries[1].FromScript);
        Assert.Equal(ConsoleLevel.Warn, entries[2].Level);
        Assert.Equal("200 OK", entries[3].Status);
        Assert.Contains("\"a\": 1", entries[3].ResponseBody); // pretty-printed
        Assert.All(entries, e => Assert.Equal("Get user", e.Source));
    }

    [Fact]
    public void A_failed_send_is_an_error_with_a_hint()
    {
        var run = new RunResult(new RequestItem { Name = "R" }, null, [], [], "No such host is known. (nope.test:443)");
        var entry = Assert.Single(ConsoleEntry.FromRun(run));
        Assert.Equal(ConsoleLevel.Error, entry.Level);
        Assert.Contains("doesn't resolve", entry.Hint);
    }

    [Fact]
    public void Filters_search_and_the_cap_apply_to_what_is_shown()
    {
        var console = new ConsoleViewModel();
        var now = DateTime.Now;
        console.Add([ConsoleEntry.Network("GET", "https://a.test/users", Sent("GET", "https://a.test/users"), null, "R", now),
            ConsoleEntry.Log("[error] boom", "R", now), ConsoleEntry.Log("hello", "R", now)]);
        Assert.Equal(3, console.Visible.Count);
        Assert.Equal(1, console.ErrorCount);

        console.ShowNetwork = false;
        Assert.Equal(["boom", "hello"], console.Visible.Select(e => e.Text));
        console.ShowNetwork = true;
        console.Search = "users";
        Assert.Equal("GET https://a.test/users", Assert.Single(console.Visible).Text);
        console.Search = "Accept"; // request headers are searched too
        Assert.Single(console.Visible);
        console.Search = "";

        console.Add([.. Enumerable.Range(0, ConsoleViewModel.MaxEntries).Select(i => ConsoleEntry.Log($"line {i}", null, now))]);
        Assert.Equal(ConsoleViewModel.MaxEntries, console.Count);
        Assert.Equal(ConsoleViewModel.MaxEntries, console.Visible.Count);
        Assert.Equal(0, console.ErrorCount); // the error was among the oldest, dropped
        Assert.Equal("line 0", console.Visible[0].Text);

        console.ClearCommand.Execute(null);
        Assert.True(console.IsEmpty);
    }
}
