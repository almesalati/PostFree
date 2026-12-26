using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Startup, sidebar history, commit and sync timing, editor, User-Agent, no-cache and format-limit preferences: defaults,
/// limits, round trip and what each one changes; the Preferences search and reset.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class PreferenceChoicesTests
{
    static async Task With(Func<AppSettings, MainViewModel, PreferencesViewModel, string, Task> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-choices-" + Guid.NewGuid().ToString("N"));
        var current = AppSettings.Current;
        var settings = AppSettings.Current = new AppSettings { FilePath = Path.Combine(root, "settings.json") };
        var main = new MainViewModel(settings, new ServerSession(settings));
        try
        {
            await body(settings, main, new PreferencesViewModel(main, settings, () => Task.CompletedTask), Path.Combine(root, "ws"));
            if (main.Workspace is { } ws) await ws.CloseAsync();
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Ui.ApplyPreferences(new()); // the editors' values are app-wide
            AppSettings.Current = current;
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    }

    static async Task Until(Func<Task<bool>> condition, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condition()) return;
            await Sta.Idle(20);
        }
        Assert.Fail(what);
    }

    [Fact]
    public async Task Older_files_get_the_defaults_limits_hold_and_values_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), "postfree-settings-tests", Guid.NewGuid().ToString("N"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """{"preferences": {"wrapLines": true, "http": {"timeoutMs": 5}}}""", TestContext.Current.CancellationToken);
        var p = AppSettings.Load(path).Preferences;
        Assert.True(p.WrapLines);
        Assert.Equal((true, 50, 2, 60, true, true, 2), (p.ReopenLastWorkspace, p.SidebarHistoryLimit, p.CommitDelaySeconds, p.AutoSyncSeconds, p.ShowLineNumbers, p.AutoCloseBrackets, p.FormatLimitMb));
        Assert.Equal(HttpOptions.Default with { TimeoutMs = 5 }, p.Http);
        Assert.Equal(("", false), (p.Http.UserAgent, p.Http.SendNoCache));

        // A hand-edited file can't get past the limits.
        await File.WriteAllTextAsync(path, """{"preferences": {"sidebarHistoryLimit": -1, "commitDelaySeconds": 0, "autoSyncSeconds": 1, "formatLimitMb": 5000, "http": {"userAgent": " Shop\r\n/2 é"}}}""", TestContext.Current.CancellationToken);
        var settings = AppSettings.Load(path);
        p = settings.Preferences;
        Assert.Equal((10, 1, 15, 10, "Shop/2"), (p.SidebarHistoryLimit, p.CommitDelaySeconds, p.AutoSyncSeconds, p.FormatLimitMb, p.Http.UserAgent));

        (p.ReopenLastWorkspace, p.SidebarHistoryLimit, p.CommitDelaySeconds, p.AutoSyncSeconds, p.ShowLineNumbers, p.AutoCloseBrackets, p.FormatLimitMb) = (false, 20, 30, 0, false, false, 4);
        p.Http = p.Http with { SendNoCache = true };
        await settings.SaveAsync();
        var saved = AppSettings.Load(path).Preferences;
        Assert.Equal((false, 20, 30, 0, false, false, 4), (saved.ReopenLastWorkspace, saved.SidebarHistoryLimit, saved.CommitDelaySeconds, saved.AutoSyncSeconds, saved.ShowLineNumbers, saved.AutoCloseBrackets, saved.FormatLimitMb));
        Assert.Equal(p.Http, saved.Http);
    }

    sealed class Recorder : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    [Fact]
    public async Task User_agent_and_no_cache_apply_unless_the_request_sets_them()
    {
        var engine = new HttpEngine(new CookieContainer(), new Recorder());
        var request = new RequestItem { Name = "r", Url = "http://shop/" };
        async Task<(string? Agent, string? Cache)> Sent()
        {
            var headers = (await engine.SendAsync(request, new VariableContext(), TestContext.Current.CancellationToken)).SentHeaders!;
            string? Value(string key) => headers.Where(h => h.Key == key).Select(h => h.Value).SingleOrDefault();
            return (Value("User-Agent"), Value("Cache-Control"));
        }

        Assert.Equal((HttpEngine.DefaultUserAgent, null), await Sent());
        engine.Options = engine.Options with { UserAgent = "Shop/2 (test)", SendNoCache = true };
        Assert.Equal(("Shop/2 (test)", "no-cache"), await Sent());
        request.Headers = [new() { Key = "User-Agent", Value = "Own/1" }, new() { Key = "Cache-Control", Value = "max-age=5" }];
        Assert.Equal(("Own/1", "max-age=5"), await Sent());
    }

    [Fact]
    public Task Startup_history_and_commit_delay_follow_the_preferences() => Sta.Run(() => With(async (settings, main, vm, root) =>
    {
        var created = WorkspaceStore.Create(root, "choices");
        var store = new WorkspaceStore(root);
        store.CreateRequest(store.CreateCollection(created, "Shop"), "List");
        settings.RecentWorkspaces.Add(root);

        vm.ReopenLastWorkspace = false;
        main.OpenLastWorkspace();
        Assert.Null(main.LoadingText);
        vm.ReopenLastWorkspace = true;
        var attached = false; // git is set up: its last step refreshes the working tree state
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(main.Workspace)) main.Workspace!.WorkingTreeChanged += () => attached = true; };
        main.OpenLastWorkspace();
        await Until(() => Task.FromResult(attached), "the last workspace opens");
        var ws = main.Workspace!;

        var request = ws.Workspace.AllItems().OfType<RequestItem>().Single();
        for (var i = 0; i < 30; i++) ws.Sidebar.History.Add(new(request, request.Id, $"{i}", "GET", DateTimeOffset.Now, 200, null));
        vm.SidebarHistoryLimit = 12;
        Assert.Equal(12, ws.Sidebar.History.Count);
        Assert.Equal("0", ws.Sidebar.History[0].Name); // the oldest went

        Task<int> Commits() => ws.RunGitAsync(g => g.History().Count);
        void Edit(string url)
        {
            request.Url = url;
            ws.Store.Save(request);
            ws.ItemSaved(request, request.Name, ws);
        }
        vm.CommitDelaySeconds = 600;
        var before = await Commits();
        Edit("http://one");
        await Task.Delay(3000);
        Assert.Equal(before, await Commits()); // the default would have committed by now
        vm.CommitDelaySeconds = 1;
        Edit("http://two");
        await Until(async () => await Commits() == before + 1, "both edits are committed together");
    }));

    [Fact]
    public Task Auto_sync_timer_and_format_limit_follow_the_preferences() => Sta.Run(() => With(async (_, main, vm, _) =>
    {
        vm.AutoSyncSeconds = 90;
        Assert.Null(main.AutoSyncEvery); // not before the shell starts it
        await main.StartServerAsync();
        Assert.Equal(TimeSpan.FromSeconds(90), main.AutoSyncEvery);
        vm.AutoSyncSeconds = 5;
        Assert.Equal(TimeSpan.FromSeconds(15), main.AutoSyncEvery);
        vm.AutoSyncSeconds = 0;
        Assert.Null(main.AutoSyncEvery);

        var body = System.Text.Encoding.UTF8.GetBytes($"[\"{new string('x', 3 * 1024 * 1024)}\"]");
        ResponseViewModel Response() => new(new ResponseData(200, "OK", [], body, TimeSpan.Zero, "application/json"), null, [], []);
        Assert.True(Response().IsLarge);
        vm.FormatLimitMb = 4;
        Assert.False(Response().IsLarge);
    }));

    [Fact]
    public Task Open_editors_follow_line_numbers_and_bracket_closing() => Sta.Run(() => With(async (_, _, vm, _) =>
    {
        var editor = new CodeEditor { Syntax = "Json" };
        var bare = new CodeEditor { ShowLineNumbers = false };
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { editor, bare } } };
        window.Show();
        await Sta.Idle();
        Assert.Equal((true, false), (editor.ShowLineNumbers, bare.ShowLineNumbers)); // an editor's own choice wins
        editor.TextArea.Focus();
        window.KeyTextInput("{");
        Assert.Equal("{}", editor.Text);

        vm.ShowLineNumbers = false;
        vm.AutoCloseBrackets = false;
        Assert.False(editor.ShowLineNumbers);
        editor.Text = "";
        window.KeyTextInput("{");
        Assert.Equal("{", editor.Text);
        window.Close();
    }));

    [Fact]
    public Task Search_opens_the_page_of_a_setting_and_reset_restores_the_defaults() => Sta.Run(() => With(async (settings, _, vm, _) =>
    {
        var window = new PreferencesWindow { DataContext = vm };
        window.Show();
        await Sta.Idle(50);
        var search = window.FindControl<AutoCompleteBox>("Search")!;
        search.Focus();
        await Sta.Idle();
        List<SettingHit> Find(string text) => [.. search.ItemsSource!.Cast<SettingHit>().Where(h => search.ItemFilter!(text, h))];
        Assert.Contains(Find("line numb"), h => h.Title == "Line numbers");
        Assert.Contains(Find("jetbrains"), h => h.Title == "Ligatures"); // by description
        Assert.Contains(Find("keyboard"), h => h.Row is null);
        Assert.Empty(Find("no such setting"));

        // Typed, picked with the keyboard: its page shows and its field has the focus.
        window.KeyTextInput("recursion");
        await Sta.Idle(200);
        window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        await Sta.Idle(100);
        Assert.Equal("Scripting", ((FANavigationViewItem)window.FindControl<FANavigationView>("Nav")!.SelectedItem!).Tag);
        var field = Assert.IsType<TextBox>(window.FocusManager!.GetFocusedElement());
        Assert.Equal("Recursion limit", Avalonia.Automation.AutomationProperties.GetName(field));
        Assert.True(field.GetLogicalAncestors().OfType<ScrollViewer>().First().IsVisible);

        // A number typed digit by digit isn't clamped half way, and closing the window keeps it.
        window.FindControl<FANavigationView>("Nav")!.SelectedItem = window.FindControl<FANavigationView>("Nav")!.MenuItems[0];
        await Sta.Idle(50);
        var sync = window.GetLogicalDescendants().OfType<TextBox>().Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Sync interval in seconds");
        sync.Focus();
        sync.SelectAll();
        window.KeyTextInput("1");
        window.KeyTextInput("20");
        Assert.Equal("120", sync.Text);
        window.Close();
        await Sta.Idle();
        Assert.Equal(120, settings.Preferences.AutoSyncSeconds);

        vm.UserAgent = "Shop/2";
        settings.Preferences.KeyOverrides["Send"] = "Ctrl+Alt+Y";
        var answer = FAContentDialogResult.None;
        Ui.ContentDialogOverride = _ => Task.FromResult(answer);
        await vm.ResetAllCommand.ExecuteAsync(null);
        Assert.Equal("Shop/2", vm.UserAgent); // cancelled
        answer = FAContentDialogResult.Primary;
        await vm.ResetAllCommand.ExecuteAsync(null);
        Assert.Equal(PreferencesViewModel.Serialize(new()), PreferencesViewModel.Serialize(settings.Preferences));
        Assert.Equal("", vm.UserAgent);
    }));

    [Fact]
    public Task Sql_options_are_still_saved_after_an_import() => Sta.Run(() => With(async (settings, main, _, _) =>
    {
        var saves = 0;
        var vm = new PreferencesViewModel(main, settings, () => { saves++; return Task.CompletedTask; });
        Assert.True(vm.Import("{}"));
        await Until(() => Task.FromResult(saves == 1), "the import is saved");
        vm.Sql.DataEditorPageSize++;
        await Until(() => Task.FromResult(saves == 2), "the SQL change is saved");
    }));
}
