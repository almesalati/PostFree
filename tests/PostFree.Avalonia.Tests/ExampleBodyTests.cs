using System.Diagnostics;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Examples tab with complex JSON bodies: validation, the Tree view and the JSONPath filter (with mock placeholders), Beautify and
/// Minify on the edited document; and, explicit, large bodies opening, typing and saving off the UI thread's critical path.
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ExampleBodyTests
{
    static ExampleViewModel Example(string body) =>
        ExampleViewModel.From(new ResponseExample { Name = "E", Body = body, Headers = [new KeyValue { Key = "Content-Type", Value = "application/json" }] });

    /// <summary>Lets the debounced checks (300 ms) and pool work land.</summary>
    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.True(done());
    }

    [Fact]
    public Task Json_errors_point_at_the_line_and_placeholders_count_as_values() => Sta.Run(async () =>
    {
        var e = Example("""{"id": {{request.path.id}}, "tags": {{request.body.tags}}, "name": "{{$randomFirstName}}"}""");
        var doc = e.BodyDocument!; // small: built at once
        await Task.Delay(500);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(e.JsonError); // unquoted placeholders parse as numbers

        doc.Insert(doc.TextLength - 1, ",\n  \"broken\": }");
        await Until(() => e.JsonError is not null);
        Assert.Equal(2, e.JsonErrorLine);

        e.Body = """{"ok": true}""";
        await Until(() => e.JsonError is null);
        Assert.True(e.IsJson);
    });

    [Fact]
    public Task Tree_filter_and_rewrites_work_on_the_edited_document() => Sta.Run(async () =>
    {
        var e = Example("""{"users": [{"id": 1, "name": "Ann"}, {"id": {{request.path.id}}, "name": "Bob"}]}""");
        var doc = e.BodyDocument!;

        e.View = ExampleViewModel.TreeTab;
        await Until(() => e.Tree is not null);
        var users = e.Tree!.Rows[1]; // under the root
        Assert.Equal(("users", "[2 items]"), (users.Key, users.Value));

        e.FilterByCommand.Execute("$.users[*].name"); // the tree's "Filter by this path"
        Assert.Equal(ExampleViewModel.BodyTab, e.View);
        await Until(() => e.IsFiltered);
        Assert.Contains("\"Bob\"", e.FilterDocument!.Text, StringComparison.Ordinal);
        e.FilterText = "$.[";
        await Until(() => e.FilterError is not null && !e.IsFiltered);
        e.FilterText = "";
        await Until(() => !e.IsFiltered && e.FilterError is null);

        doc.Replace(0, doc.TextLength, """{"a":[1,2]}""");
        Assert.Null(e.Tree); // stale: rebuilt when the Tree tab shows again
        await e.BeautifyCommand.ExecuteAsync(null);
        Assert.Equal("{\n  \"a\": [\n    1,\n    2\n  ]\n}", doc.Text.ReplaceLineEndings("\n"));
        Assert.True(doc.UndoStack.CanUndo); // replaced in place: Ctrl+Z undoes it
        await e.MinifyCommand.ExecuteAsync(null);
        Assert.Equal("""{"a":[1,2]}""", e.ToModel().Body);
    });

    [Fact]
    public Task Viewing_an_example_leaves_the_tab_clean_and_editing_its_body_dirties_it() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-examples-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Examples");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "R");
            request.Examples.Add(new ResponseExample { Name = "ok", Body = """{"a": [1, 2], "b": oops}""" });
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            var e = tab.SelectedExample!;

            var doc = e.BodyDocument!; // shown: document, then validation
            await Until(() => e.JsonError is not null);
            e.View = ExampleViewModel.TreeTab;
            await Until(() => e.TreeStatus.StartsWith("Not JSON", StringComparison.Ordinal));
            e.FilterText = "$.a";
            await Until(() => e.FilterError is not null);
            Assert.False(tab.IsDirty);

            doc.Replace(doc.TextLength - 5, 4, "true");
            Assert.True(tab.IsDirty);
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task Schema_generated_from_an_example_checks_the_others_and_saves_as_json() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-examples-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Examples");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "R");
            request.Examples.Add(new ResponseExample { Name = "ok", Status = 200, Body = """{"id": 1, "email": "a@b.co", "tags": {{request.body.tags}}}""" });
            request.Examples.Add(new ResponseExample { Name = "created", Status = 201, Body = """{"id": "x"}""" });
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            var (ok, made) = (tab.Examples[0], tab.Examples[1]);
            _ = ok.BodyDocument;
            _ = made.BodyDocument;
            Assert.Null(ok.Schema);

            await ok.GenerateSchemaCommand.ExecuteAsync(null);
            Assert.Equal((ExampleViewModel.SchemaTab, "200"), (ok.View, ok.Schema!.Status));
            Assert.True(tab.IsDirty);
            await Until(() => ok.SchemaSummary == "Matches the 200 schema"); // the unquoted placeholder allows any value
            Assert.Contains("\"tags\": {}", ok.Schema.Text, StringComparison.Ordinal); // ...the key is there, its value anything

            Assert.Null(made.Schema); // 201 has none: "200" is exact
            ok.Schema.Status = "2XX";
            Assert.Same(ok.Schema, made.Schema);
            await Until(() => made.HasSchemaErrors);
            Assert.Equal(["$.email: is required but missing", "$.id: expected integer, got string", "$.tags: is required but missing"],
                made.SchemaErrors.Select(e => e.ToString()).Order(StringComparer.Ordinal));
            Assert.StartsWith("3 problems against the 2XX schema: ", made.SchemaHeadline, StringComparison.Ordinal);

            tab.Save();
            var saved = File.ReadAllText(request.Path);
            Assert.Contains("\"responseSchemas\": [", saved, StringComparison.Ordinal);
            Assert.Contains("\"status\": \"2XX\"", saved, StringComparison.Ordinal);
            Assert.Contains("\"schema\": {", saved, StringComparison.Ordinal); // a JSON object, not an escaped string
            var reloaded = ResponseSchemaViewModel.From(new WorkspaceStore(root).Load().Collections[0].Requests[0].ResponseSchemas!.Single());
            Assert.Equal(ok.Schema.Text, reloaded.Text);

            made.RemoveSchemaCommand.Execute(null);
            Assert.Empty(tab.ResponseSchemas);
            tab.Save();
            Assert.DoesNotContain("responseSchemas", File.ReadAllText(request.Path), StringComparison.Ordinal);
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public void Schema_text_that_is_not_json_yet_round_trips_as_typed()
    {
        var model = new ResponseSchemaViewModel { Status = "default", Text = "{ \"type\": \"obj" }.ToModel();
        Assert.Equal(System.Text.Json.JsonValueKind.String, model.Schema.ValueKind);
        Assert.Equal("{ \"type\": \"obj", ResponseSchemaViewModel.From(model).Text);
    }

    [Fact]
    public void Beautify_and_minify_keep_placeholders_inside_and_outside_strings()
    {
        const string body = """{"id":{{request.path.id}},"tags":{{request.body.tags}},"name":"{{x}} \"q\" {{$guid}}","n":1.50}""";
        var pretty = RequestTabViewModel.PrettyJson(body)!;
        Assert.Equal("""
            {
              "id": {{request.path.id}},
              "tags": {{request.body.tags}},
              "name": "{{x}} \"q\" {{$guid}}",
              "n": 1.50
            }
            """.ReplaceLineEndings("\n"), pretty.ReplaceLineEndings("\n"));
        Assert.Equal(body, RequestTabViewModel.MinifyJson(pretty));
        Assert.Null(RequestTabViewModel.PrettyJson("""{"a": {{x}}, "b": 1e-90909000000}""")); // a body holding a token: left alone
        Assert.Null(RequestTabViewModel.PrettyJson("""{"a": {{x}} {{y}}}""")); // still not JSON once masked
    }

    [Fact]
    public Task A_large_body_builds_its_document_on_the_pool_and_saves_its_edits() => Sta.Run(async () =>
    {
        var json = NestedJson(600 * 1024);
        var e = Example(json);
        Assert.Null(e.BodyDocument); // started on the pool
        Assert.True(e.IsLoading);
        await Until(() => e.BodyDocument is not null);
        Assert.False(e.IsLoading);
        var edits = 0;
        e.PropertyChanged += (_, a) => edits += a.PropertyName == nameof(ExampleViewModel.Body) ? 1 : 0;
        e.BodyDocument!.Insert(2, "{\"x\":1},");
        Assert.Equal(1, edits); // the tab marks itself dirty from this
        Assert.Equal("[\n{\"x\":1},", e.ToModel().Body![..10]);
        Assert.Equal(json.Length + 8, e.ToModel().Body!.Length);
    });

    /// <summary>About <paramref name="bytes"/> of pretty JSON: an array of objects nested four levels deep.</summary>
    internal static string NestedJson(int bytes)
    {
        var sb = new StringBuilder("[\n");
        for (var i = 0; sb.Length < bytes; i++)
        {
            if (i > 0) sb.Append(",\n");
            sb.Append($$"""
                  {
                    "id": {{i}},
                    "name": "item {{i}}",
                    "owner": { "id": {{i % 97}}, "email": "user{{i % 97}}@example.com", "roles": ["read", "write"],
                      "address": { "city": "City {{i % 13}}", "geo": { "lat": {{i % 90}}.5, "lng": {{i % 180}}.25 } } },
                    "tags": ["a", "b", "c"],
                    "active": {{(i % 2 == 0 ? "true" : "false")}}
                  }
                """);
        }
        return sb.Append("\n]").ToString();
    }

    [Fact(Explicit = true)]
    public Task Large_example_body_open_and_typing() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-examples-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Examples");
        var store = new WorkspaceStore(root);
        store.CreateRequest(store.CreateCollection(created, "C"), "R");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
        await Settle(window, 12);
        var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
        tab.SubTab = RequestTabViewModel.ExamplesTab;
        await Settle(window, 6);
        var worst = 0d;
        Perf.StartWatchdog(Dispatcher.UIThread, ms => worst = Math.Max(worst, ms), thresholdMs: 16, intervalMs: 5);

        foreach (var kb in new[] { 2, 1024, 5120 })
        {
            var json = NestedJson(kb * 1024);
            var mb = kb >= 1024 ? $"{kb / 1024} MB" : $"{kb} KB";
            var example = ExampleViewModel.From(new ResponseExample { Name = mb, Status = 200, Body = json });
            worst = 0;
            var t = Stopwatch.GetTimestamp();
            tab.Examples.Add(example);
            tab.SelectedExample = example;
            TextEditor? editor = null;
            for (var i = 0; i < 400 && (editor = Editor(window, json.Length)) is null; i++) await Settle(window, 1);
            Assert.NotNull(editor);
            await Settle(window, 2);
            Console.WriteLine($"EXAMPLES {mb,-6} shown {Stopwatch.GetElapsedTime(t).TotalMilliseconds,7:0} ms, worst UI stall {worst,4:0} ms");

            editor.TextArea.Focus();
            editor.TextArea.Caret.Offset = 2; // inside the array, past "[\n"
            await Settle(window, 4);
            worst = 0;
            var keys = new List<double>();
            var input = new List<double>();
            foreach (var ch in "{\"x\":1},{\"y\":2},{\"z\":3},")
            {
                var k = Stopwatch.GetTimestamp();
                window.KeyTextInput(ch.ToString());
                input.Add(Stopwatch.GetElapsedTime(k).TotalMilliseconds);
                await Settle(window, 1);
                keys.Add(Stopwatch.GetElapsedTime(k).TotalMilliseconds - 25); // minus Settle's delay
            }
            await Settle(window, 12); // debounced work (validation, folding, draft) lands
            Console.WriteLine($"EXAMPLES {mb,-6} typing {Median(keys),6:0.0} ms/key median (max {keys.Max():0.0}; input median {Median(input):0.0} max {input.Max():0.0}), worst UI stall {worst,4:0} ms");

            t = Stopwatch.GetTimestamp();
            ws.CaptureSession(); // the debounced session save's UI-thread part, with this tab's draft
            Console.WriteLine($"EXAMPLES {mb,-6} session capture {Stopwatch.GetElapsedTime(t).TotalMilliseconds,7:0} ms (UI thread)");

            worst = 0;
            t = Stopwatch.GetTimestamp();
            tab.Save();
            await Settle(window, 4);
            Console.WriteLine($"EXAMPLES {mb,-6} save {Stopwatch.GetElapsedTime(t).TotalMilliseconds,7:0} ms, worst UI stall {worst,4:0} ms");
            Assert.StartsWith("[\n{\"x\":1},", tab.ItemModel.Examples[^1].Body, StringComparison.Ordinal);
        }
        await ws.FlushOnExit();
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    });

    /// <summary>The Examples tab with one small example, shown in three request tabs one after another: the first show in the
    /// process (its editor warmed up at idle by MainWindow), then in other tabs; and the UI stalls of startup itself.</summary>
    [Fact(Explicit = true)]
    public Task Examples_tab_first_show() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-examples-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Examples");
        var store = new WorkspaceStore(root);
        var col = store.CreateCollection(created, "C");
        foreach (var name in new[] { "A", "B", "C" })
        {
            var r = store.CreateRequest(col, name);
            r.Examples.Add(new ResponseExample { Name = "ok", Status = 200, Body = NestedJson(2048) });
            store.Save(r);
        }
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var worst = 0d;
        var startup = new List<double>();
        Perf.StartWatchdog(Dispatcher.UIThread, ms => { worst = Math.Max(worst, ms); startup.Add(ms); }, thresholdMs: 16, intervalMs: 5);
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        await Settle(window, 40); // the shell's build-out and the editor warm-up at idle
        Console.WriteLine($"EXAMPLES startup stalls over 16 ms: {string.Join(", ", startup.Select(x => x.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}");
        foreach (var request in ws.Workspace.AllItems().OfType<RequestItem>().OrderBy(r => r.Name))
        {
            ws.Open(request);
            await Settle(window, 12);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            worst = 0;
            var t = Stopwatch.GetTimestamp();
            tab.SubTab = RequestTabViewModel.ExamplesTab;
            TextEditor? editor = null;
            for (var i = 0; i < 200 && (editor = Editor(window, 2048)) is null; i++) await Settle(window, 1);
            Assert.NotNull(editor);
            Console.WriteLine($"EXAMPLES tab {request.Name}: shown {Stopwatch.GetElapsedTime(t).TotalMilliseconds,6:0} ms, worst UI stall {worst,4:0} ms");
        }
        await ws.FlushOnExit();
        window.Close();
    });

    static double Median(List<double> xs) => xs.Order().ElementAt(xs.Count / 2);

    /// <summary>The visible editor of the selected example's body.</summary>
    static TextEditor? Editor(Window window, int length) =>
        window.GetVisualDescendants().OfType<TextEditor>().FirstOrDefault(e => e.IsEffectivelyVisible && !e.IsReadOnly && e.Document?.TextLength >= length);

    static async Task Settle(Window window, int frames)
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
