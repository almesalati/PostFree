using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The changes window's readable item diff: what an added and a modified request show, plus on-demand screenshots and timings.</summary>
[Collection(nameof(SmokeTests))] // DiffViewModel reads the static AppSettings.Current
public sealed class ReadableDiffTests
{
    const string UsersPath = "collections/DPH Local/List users.req.json";

    static string Json(RequestItem r) => JsonSerializer.Serialize(r, WorkspaceStore.Json) + "\n";

    static RequestItem Bare() => new() { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "New Request" };

    static RequestItem Users(Action<RequestItem>? edit = null)
    {
        var r = new RequestItem
        {
            Id = Guid.Parse("22222222-2222-2222-2222-222222222222"), Name = "List users", Url = "{{baseUrl}}/users?page=1",
            Headers = [new() { Key = "Accept", Value = "application/json" }, new() { Key = "X-Tenant", Value = "acme" }],
            Body = new RequestBody { Mode = BodyMode.Json, Raw = "{\n  \"active\": true,\n  \"limit\": 20\n}" },
        };
        edit?.Invoke(r);
        return r;
    }

    static RequestItem UsersEdited() => Users(r =>
    {
        r.Method = "POST";
        r.Url = "{{baseUrl}}/v2/users?page=1";
        r.Headers[1].Value = "globex";
        r.Headers.Add(new() { Key = "X-Trace", Value = "on" });
        r.Body.Raw = "{\n  \"active\": true,\n  \"limit\": 50,\n  \"sort\": \"name\"\n}";
    });

    [Fact]
    public void An_added_request_reads_as_a_summary_without_its_defaults()
    {
        AppSettings.Current ??= new AppSettings();
        var bare = DiffViewModel.Build(null, Json(Bare()), "collections/DPH Local/New Request.req.json");

        Assert.Equal(("GET", "New Request", "no URL", "New request"), (bare.Badge, bare.Name, bare.Url, bare.Headline));
        Assert.True(bare.ShowFields);
        // Kind Http, Auth Inherit and Body None are a new request's defaults; name, method and URL are in the header.
        Assert.Equal<object>([new FieldNote("Everything else is at its default.")], bare.Fields);

        var users = DiffViewModel.Build(null, Json(Users()), UsersPath);
        var rows = users.Fields.OfType<FieldRow>().ToList();
        Assert.Equal(["page", "Accept", "X-Tenant", "Mode", "Content"], rows.Select(r => r.Field));
        Assert.Equal(["Params", "Headers", "Body"], users.Fields.OfType<FieldGroup>().Select(g => g.Name));
        Assert.All(rows, r => Assert.True(r.Plain && r.KindText == "" && !r.HasArrow)); // values only: no "added" on every row
        Assert.Equal("{{baseUrl}}/users?page=1", users.Url);

        // Defaults still show as changes once both sides exist.
        var auth = DiffViewModel.Build(Json(Users()), Json(Users(r => r.Auth = new AuthConfig { Type = AuthType.None })), UsersPath);
        var type = Assert.Single(auth.Fields.OfType<FieldRow>());
        Assert.Equal(("Type", "Inherit", "None", true), (type.Field, type.Old, type.New, type.Nested));
        Assert.Equal("1 change: Auth", auth.Headline);
        Assert.Equal("New folder", DiffViewModel.Build(null, "{\"name\":\"Admin\"}\n", "collections/API/Admin/folder.json").Headline);
        Assert.Equal("Deleted collection", DiffViewModel.Build("{\"name\":\"API\"}\n", null, "collections/API/folder.json").Headline);
    }

    [Fact]
    public void A_modified_request_lists_old_to_new_by_field_and_diffs_the_body_by_line()
    {
        AppSettings.Current ??= new AppSettings();
        var vm = DiffViewModel.Build(Json(Users()), Json(UsersEdited()), UsersPath);

        Assert.Equal("5 changes: Method, URL, 1 header changed, 1 header added, Body", vm.Headline);
        Assert.Equal(("POST", "List users", "{{baseUrl}}/v2/users?page=1"), (vm.Badge, vm.Name, vm.Url));
        Assert.Equal(["Headers", "Body"], vm.Fields.OfType<FieldGroup>().Select(g => g.Name));
        var rows = vm.Fields.OfType<FieldRow>().ToDictionary(r => r.Field);
        Assert.Equal(("GET", "POST", true, false), (rows["Method"].Old, rows["Method"].New, rows["Method"].HasArrow, rows["Method"].Nested));
        Assert.Equal("{{baseUrl}}/v2/users?page=1", rows["URL"].New);
        Assert.Equal(("acme", "globex", true), (rows["X-Tenant"].Old, rows["X-Tenant"].New, rows["X-Tenant"].Nested));
        Assert.Equal(("added", false, true), (rows["X-Trace"].KindText, rows["X-Trace"].HasOld, rows["X-Trace"].HasNew));

        // The body is a line diff, not two copies of the text.
        var body = Assert.Single(vm.Fields.OfType<FieldLinesRow>());
        Assert.Equal("Content", body.Field);
        var lines = body.Lines.InlineRows.Cast<DiffTextRow>().ToList();
        Assert.Equal(["  \"limit\": 20"], lines.Where(l => l.Kind == DiffKind.Removed).Select(l => l.Text));
        Assert.Equal(["  \"limit\": 50,", "  \"sort\": \"name\""], lines.Where(l => l.Kind == DiffKind.Added).Select(l => l.Text));

        // The Changes / JSON switch.
        Assert.Equal(0, vm.ViewIndex);
        vm.ViewIndex = 1;
        Assert.False(vm.ShowFields);
        Assert.Equal("4 lines changed, 6 added", vm.Summary);
        vm.ViewIndex = 0;
        Assert.True(vm.ShowFields);
    }

    static ChangesViewModel Commit(string title, string path, string? old, string? @new)
    {
        var hunks = TextDiff.Lines(old, @new, context: 0);
        FileChange change = new(path, null, old is null ? FileChangeKind.Added : FileChangeKind.Modified, hunks.Sum(h => h.NewCount), hunks.Sum(h => h.OldCount));
        return new(title, new ChangeSource(() => Task.FromResult<IReadOnlyList<FileChange>>([change]), _ => Task.FromResult((old, @new))), _ => null);
    }

    /// <summary>
    /// Screenshots of the changes window for a commit adding a request and one modifying it (light and dark, plus the JSON view), and
    /// the timings of a large request diff: %TEMP%/postfree-diff-redesign/&lt;PF_SHOT_PREFIX&gt;-*.png. Run on demand:
    /// dotnet test --project tests/PostFree.Avalonia.Tests -c Release --filter-class "*ReadableDiffTests" -- --explicit only
    /// </summary>
    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        AppSettings.Current = new AppSettings();
        var output = Path.Combine(Path.GetTempPath(), "postfree-diff-redesign");
        Directory.CreateDirectory(output);
        var prefix = Environment.GetEnvironmentVariable("PF_SHOT_PREFIX") ?? "after";
        foreach (var theme in (ThemeVariant[])[ThemeVariant.Light, ThemeVariant.Dark])
        {
            Application.Current!.RequestedThemeVariant = theme;
            var suffix = theme == ThemeVariant.Dark ? "dark" : "light";
            foreach (var (name, vm) in ((string, ChangesViewModel)[])
            [
                ("add-bare", Commit("d3176be Add request to DPH Local", "collections/DPH Local/New Request.req.json", null, Json(Bare()))),
                ("add", Commit("5a1e0c2 Add List users", UsersPath, null, Json(Users()))),
                ("modify", Commit("9b3f7d1 Move List users to v2", UsersPath, Json(Users()), Json(UsersEdited()))),
            ])
            {
                var window = new ChangesWindow { DataContext = vm, Width = 1200, Height = 740 };
                window.Show();
                await vm.LoadAsync();
                for (var i = 0; i < 50 && vm.Diff is null; i++) await Sta.Idle(10);
                await Settle(8);
                Save(window, Path.Combine(output, $"{prefix}-{name}-{suffix}.png"));
                if (name == "modify" && theme == ThemeVariant.Light)
                {
                    vm.Diff!.ShowFields = false;
                    await Settle(8);
                    Save(window, Path.Combine(output, $"{prefix}-modify-json-{suffix}.png"));
                }
                window.Close();
            }
        }

        // A large request: a 20,000-line body edited every 40 lines, 200 headers with every 10th changed.
        var body = string.Join("\n", Enumerable.Range(0, 20_000).Select(i => $"  \"user{i}\": {{ \"active\": true }},"));
        RequestItem Big(bool edited) => Users(r =>
        {
            r.Body.Raw = edited ? string.Join("\n", body.Split('\n').Select((l, i) => i % 40 == 10 ? l.Replace("true", "false") : l)) : body;
            r.Headers = [.. Enumerable.Range(0, 200).Select(i => new KeyValue { Key = $"X-H{i}", Value = edited && i % 10 == 0 ? "new" : "old" })];
        });
        var (oldText, newText) = (Json(Big(false)), Json(Big(true)));
        var worst = 0d;
        Perf.StartWatchdog(Dispatcher.UIThread, ms => worst = Math.Max(worst, ms), thresholdMs: 0, intervalMs: 2);
        for (var round = 0; round < 12; round++)
        {
            var t = Stopwatch.GetTimestamp();
            var diff = await Task.Run(() => DiffViewModel.Build(oldText, newText, "collections/c/big.req.json"));
            var build = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            var window = new Window { Width = 1200, Height = 740 };
            window.Show();
            await Settle(2);
            worst = 0;
            t = Stopwatch.GetTimestamp();
            window.Content = new DiffView { DataContext = diff };
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var shown = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            await Settle(2);
            Console.WriteLine($"BIGDIFF {prefix} {(oldText.Length + newText.Length) / 1048576.0:0.0} MB  build {build,7:0.0} ms  shown {shown,7:0.0} ms  worst UI step {worst,5:0} ms");
            window.Close();
        }
    });

    static void Save(Window window, string file)
    {
        using var frame = window.CaptureRenderedFrame()!;
        frame.Save(file, new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    static async Task Settle(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(25);
        }
    }
}
