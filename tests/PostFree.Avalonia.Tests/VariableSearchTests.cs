using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>A key/value grid's search filter, and revealing a row by key (Ctrl+Click on a collection variable).</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class VariableSearchTests
{
    static async Task Settle(int frames = 4)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Search_filters_rows_and_reveal_focuses_the_value() => Sta.Run(async () =>
    {
        var rows = new TrackedCollection<KeyValueViewModel>(
            [new() { Key = "baseUrl", Value = "https://api.example.com" }, new() { Key = "token", Value = "abc" }, new() { Key = "tenant", Value = "acme" }]);
        var grid = new KeyValueGrid { DataContext = rows };
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        window.Show();
        try
        {
            await Settle();
            KeyValueViewModel[] Shown() => [.. grid.GetVisualDescendants().OfType<TextBox>().Where(t => t.Name == "KeyBox").Select(t => t.DataContext).OfType<KeyValueViewModel>()];

            grid.Filter = "T";
            await Settle();
            Assert.Equal(3, Shown().Length); // key or value, any case (baseUrl matches on its value)
            grid.Filter = "acme";
            await Settle();
            Assert.Equal(["tenant"], Shown().Select(r => r.Key));
            rows.Add(new() { Key = "acmeId", Value = "1" }); // the filtered list follows added rows
            await Settle();
            Assert.Equal(["tenant", "acmeId"], Shown().Select(r => r.Key));

            grid.RevealKey = "token"; // filtered out: the filter is cleared
            await Settle(8);
            Assert.Null(grid.RevealKey);
            Assert.Null(grid.Filter);
            var focused = Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement());
            Assert.Equal("ValueBox", focused.Name);
            Assert.Same(rows[1], focused.DataContext);
            Assert.Equal("abc", focused.SelectedText);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Environment_search_matches_current_values_but_never_secrets() => Sta.Run(async () =>
    {
        var rows = new TrackedCollection<EnvVarViewModel>(
        [
            new() { Key = "baseUrl", Value = "https://api.test", Current = "http://localhost:5000" },
            new() { Key = "apiKey", Value = "", Current = "localhost-key", Secret = true },
            new() { Key = "tenant", Value = "acme" },
        ]);
        var grid = new KeyValueGrid { DataContext = rows };
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        window.Show();
        try
        {
            await Settle();
            grid.Filter = "LOCALHOST"; // baseUrl by its current value; apiKey's secret value doesn't match
            await Settle();
            Assert.Equal(["baseUrl"], grid.GetVisualDescendants().OfType<TextBox>().Where(t => t.Name == "KeyBox").Select(t => t.DataContext).OfType<EnvVarViewModel>().Select(r => r.Key));
            grid.Filter = "api"; // a secret still matches by name
            await Settle();
            Assert.Equal(["baseUrl", "apiKey"], grid.GetVisualDescendants().OfType<TextBox>().Where(t => t.Name == "KeyBox").Select(t => t.DataContext).OfType<EnvVarViewModel>().Select(r => r.Key));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Search_bar_replaces_reveal_highlights_and_arrows_move_rows() => Sta.Run(async () =>
    {
        var rows = new TrackedCollection<EnvVarViewModel>(
        [
            new() { Key = "baseUrl", Value = "https://staging.test", Current = "https://staging.local" },
            new() { Key = "apiKey", Value = "", Current = "staging-key", Secret = true },
            new() { Key = "region", Value = "eu" },
        ]);
        var grid = new KeyValueGrid { DataContext = rows };
        var bar = new GridSearchBar { Target = grid };
        var window = new Window { Content = new DockPanel { Children = { bar, grid } }, Width = 900, Height = 600 };
        DockPanel.SetDock(bar, Avalonia.Controls.Dock.Top);
        window.Show();
        try
        {
            await Settle();
            bar.FindBox.Text = "STAGING"; // the bar's search is the grid's filter
            await Settle();
            Assert.Equal(("STAGING", 1), (grid.Filter, grid.MatchCount));
            Assert.Equal("1 match", bar.CountText.Text);
            bar.WithBox.Text = "prod";
            Assert.Equal(2, bar.ReplaceAll()); // initial and current value; the secret is left alone
            Assert.Equal(("https://prod.test", "https://prod.local", "staging-key"), (rows[0].Value, rows[0].Current, rows[1].Current));

            bar.FindBox.Text = "";
            grid.RevealKey = "region";
            await Settle(8);
            Assert.Same(rows[2], grid.Revealed);
            var focused = Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement());
            Assert.Contains("revealed", focused.FindAncestorOfType<ContentPresenter>()!.Classes);

            focused.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up, Source = focused });
            await Settle(8);
            focused = Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement());
            Assert.Equal(("ValueBox", rows[1]), (focused.Name, focused.DataContext)); // same cell, row above
            Assert.Null(grid.Revealed); // focus left the revealed row
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Editing_a_collection_variable_opens_its_row() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-varsearch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            shop.Variables = [new KeyValue { Key = "baseUrl", Value = "https://shop.test" }, new KeyValue { Key = "token", Value = "t-1" }];
            store.Save(shop);
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            ws.Open(ws.Workspace.Collections.Single());
            await PluginShellKit.Until(() => ws.SelectedTab is FolderTabViewModel, "the collection page");

            ws.SelectedTab!.EditVariable("token", "Collection"); // what Ctrl+Click on {{token}} runs
            TextBox? focused = null;
            await PluginShellKit.Until(() => (focused = window.FocusManager?.GetFocusedElement() as TextBox) is { Name: "ValueBox" }, "the variable's value focused");
            Assert.Equal("token", ((KeyValueViewModel)focused!.DataContext!).Key);
            Assert.Equal("t-1", focused.SelectedText);
            Assert.Null(((FolderTabViewModel)ws.SelectedTab).RevealVariable);
            await ws.FlushOnExit();
            await PluginShellKit.CloseAsync(window);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
