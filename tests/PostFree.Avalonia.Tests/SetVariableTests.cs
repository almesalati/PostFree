using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Setting a variable from where it's used (a token's menu, the environment peek), search matches, and tab headers that follow their text.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class SetVariableTests
{
    static async Task Settle(int frames = 8)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Tab_header_with_an_icon_follows_its_text() => Sta.Run(async () =>
    {
        var tab = new TabItem { Header = "Tests" };
        TabIcon.SetSymbol(tab, Symbol.Beaker);
        var window = new Window { Content = new TabControl { Items = { tab } }, Width = 400, Height = 200 };
        window.Show();
        try
        {
            foreach (var text in new[] { "Tests (1/2)", "Tests (3/3)", "Tests" })
            {
                tab.Header = text;
                await Settle();
                Assert.Contains(tab.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == text);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Search_matches_are_found_in_any_case() =>
        Assert.Equal([(0, 3), (7, 3)], SearchMatch.In("apiKey/API", " Api "));

    [Fact]
    public Task Values_are_set_from_a_token_and_the_peek() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-setvar-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            shop.Variables = [new() { Key = "page", Value = "1" }];
            store.Save(shop);
            var list = store.CreateRequest(shop, "list users");
            list.Url = "{{baseUrl}}/users?page={{page}}&q={{missing}}&id={{$guid}}";
            store.Save(list);
            var dev = store.CreateEnvironment(created, "Dev");
            dev.Variables = [new() { Key = "baseUrl", Value = "https://api.test" }, new() { Key = "token", Secret = true }];
            store.Save(dev);
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            var env = ws.Workspace.Environments.Single();
            ws.SetActiveEnvironment(env);
            var request = ws.Workspace.Collections.Single().Requests.Single();
            ws.Open(request);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            string? Value(string name) => ws.CreateVariableContext(request).Get(name);

            // The token at the caret decides the menu's entry; a dynamic one has none.
            UrlBox? url = null;
            await PluginShellKit.Until(() => (url = window.GetVisualDescendants().OfType<UrlBox>().FirstOrDefault(u => u.DataContext == tab)) is not null, "the URL box");
            async Task<string?> Entry(string token)
            {
                url!.CaretIndex = url.Text!.IndexOf(token, StringComparison.Ordinal) + 3;
                await PluginShellKit.Until(() => VariableHighlight.TokenOf(url) is not null, "the token");
                return (VariableMenu.SetValue(url, VariableHighlight.TokenOf(url))?.Header as TextBlock)?.Text;
            }
            Assert.Equal("Set baseUrl…", await Entry("{{baseUrl"));
            Assert.Equal("Set page…", await Entry("{{page"));
            Assert.Equal("Add missing…", await Entry("{{missing"));
            Assert.Null(await Entry("{{$guid"));

            async Task Set(string name, string? scope, string value)
            {
                Ui.ContentDialogOverride = d =>
                {
                    ((Panel)d.Content!).Children.OfType<TextBox>().Single().Text = value;
                    return Task.FromResult(FAContentDialogResult.Primary);
                };
                try { await tab.SetVariableValueAsync(name, scope); }
                finally { Ui.ContentDialogOverride = null; }
            }
            await Set("baseUrl", "Environment · Dev", "http://localhost");
            Assert.Equal(("http://localhost", "https://api.test"), (Value("baseUrl"), env.Variables[0].Value)); // the shared value stays
            Assert.False(ws.State.IsScriptSet(env.Id, "baseUrl"));
            await Set("baseUrl", "Environment · Dev", "");
            Assert.Equal("https://api.test", Value("baseUrl"));
            ws.State.Set(request.Collection.Id, "page", "9", fromScript: true); // a script's leftover doesn't hide the new value
            await Set("page", "Collection", "2");
            Assert.Equal("2", Value("page"));
            await Set("missing", null, "x");
            Assert.Equal("x", env.Variables.Single(v => v.Key == "missing").Value);

            // The peek: a value edited in place is a current value; a secret stays out of the shared file and of the search.
            var rows = main.PeekEnvironment();
            var token = rows.Single(r => r.Key == "token");
            (token.Value, rows[0].Value) = ("s3cret", "http://other");
            token.Commit();
            rows[0].Revert();
            rows[0].Commit();
            Assert.Equal(("s3cret", "", "https://api.test"), (Value("token"), env.Variables[1].Value, Value("baseUrl")));
            Assert.False(token.Matches("s3cret"));

            var toolbar = window.GetVisualDescendants().OfType<ShellToolbar>().Single();
            var peek = toolbar.FindControl<Button>("PeekButton")!;
            peek.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            peek.Flyout!.ShowAt(peek);
            await Settle();
            toolbar.FindControl<TextBox>("PeekSearch")!.Text = "URL";
            await Settle();
            var items = toolbar.FindControl<ItemsControl>("PeekRows")!;
            var name = Assert.Single(items.GetVisualDescendants().OfType<HighlightText>());
            Assert.Equal("Url", name.Inlines!.OfType<Run>().Single(r => r.Classes.Contains("match")).Text);
            items.GetVisualDescendants().OfType<TextBox>().Single().Text = "http://typed";
            await Settle(20);
            peek.Flyout.Hide(); // closing keeps the edit
            await Settle();
            Assert.Equal("http://typed", Value("baseUrl"));
            Assert.Empty((System.Collections.IEnumerable)items.ItemsSource!);
            await PluginShellKit.CloseAsync(window);
            var prefs = new PreferencesWindow { DataContext = main.Preferences };
            prefs.Show();
            main.Preferences.Page = "About";
            await Settle(20);
            Assert.Contains(prefs.GetVisualDescendants().OfType<HyperlinkButton>(), l => l.IsEffectivelyVisible && l.NavigateUri?.Host == "almesalati.github.io");
            Assert.Null(main.Preferences.Page);
            prefs.Close();
        }
        finally { Ui.ContentDialogOverride = null; try { Directory.Delete(root, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    });
}
