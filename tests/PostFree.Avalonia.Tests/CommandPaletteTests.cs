using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class CommandPaletteTests
{
    /// <summary>Quick open ranks on the pool, keeps only the newest query's result, and refills the same row slots in place.</summary>
    [Fact]
    public Task Quick_open_ranks_off_the_ui_thread_and_reuses_rows() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-palette-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Palette");
            var store = new WorkspaceStore(root);
            var col = store.CreateCollection(created, "Shop");
            foreach (var name in new[] { "List orders", "Create order", "Get user", "Delete user" }) store.CreateRequest(col, name);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var palette = vm.Palette;

            palette.Open(PaletteMode.Requests);
            Assert.Equal(4, palette.Rows.Count);
            var first = palette.Rows[0];
            palette.Query = "use";
            palette.Query = "order"; // supersedes "use" before it lands
            while (palette.IsFiltering) await Sta.Idle(5);

            Assert.Equal(["Create order", "List orders"], palette.Items.Select(i => i.Title).Order());
            Assert.Equal(palette.Items, palette.Rows.Select(r => r.Item));
            Assert.Same(first, palette.Rows[0]); // same slot, new content
            Assert.Same(palette.Items[0], palette.Selected);
            Assert.Same(palette.Rows[0], palette.SelectedRow);
            palette.Move(1);
            Assert.Same(palette.Rows[1], palette.SelectedRow);

            palette.Query = "zzz";
            while (palette.IsFiltering) await Sta.Idle(5);
            Assert.Empty(palette.Rows);
            Assert.Null(palette.Selected);

            palette.Query = "for the one";
            Assert.False(palette.IsFiltering);
            Assert.Equal("Heart24", Assert.Single(palette.Items).Icon);
            object? shown = null;
            Ui.ContentDialogOverride = dialog =>
            {
                shown = dialog.Title;
                return Task.FromResult(FluentAvalonia.UI.Controls.FAContentDialogResult.None);
            };
            try
            {
                palette.Accept(false);
                for (var i = 0; i < 50 && shown is null; i++) await Sta.Idle(5);
            }
            finally { Ui.ContentDialogOverride = null; }
            Assert.Equal("For the one ♥", shown);
            await vm.Workspace!.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    /// <summary>Every developer tool is a palette command (listed when the palette opens, not at startup); running one opens the
    /// Developer tools tab on it.</summary>
    [Fact]
    public Task Developer_tools_are_palette_commands_that_open_their_tool() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-palette-" + Guid.NewGuid().ToString("N"));
        try
        {
            WorkspaceStore.Create(root, "Palette");
            var settings = new AppSettings { FilePath = Path.Combine(root, ".settings.json") };
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var palette = vm.Palette;

            palette.Open(PaletteMode.Commands);
            palette.Query = "jwt decode";
            while (palette.IsFiltering) await Sta.Idle(5);
            var item = Assert.Single(palette.Items, i => i.Title == "Crypto: JWT decode ∕ verify");
            var command = Assert.IsType<ShellCommand>(item.Payload);
            command.Command!.Execute(command.Parameter);

            var tab = Assert.IsType<ToolsTabViewModel>(vm.Workspace!.SelectedTab);
            Assert.Equal("crypto-jwt", tab.Tools.Selected?.Tool.Id);
            tab.Tools.Session!.Input = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJhIn0.x";
            for (var i = 0; i < 200 && tab.Tools.Session.Output.Length == 0 && tab.Tools.Session.Error is null; i++) await Sta.Idle(5);
            Assert.Contains("\"sub\": \"a\"", tab.Tools.Session.Output);
            // Closing the tab after a finished run cancels nothing that's gone (it used to throw ObjectDisposedException).
            await vm.Workspace!.CloseTabAsync(tab);
            Assert.DoesNotContain(tab, vm.Workspace.Tabs);
            await vm.Workspace.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    /// <summary>
    /// On a wide window the palette opens over the toolbar's search box, its query box where the search box was (not centred far
    /// away), stays inside a narrow window, and shows its keys as keycaps with the result count.
    /// </summary>
    [Fact]
    public Task Palette_opens_over_the_search_box_and_stays_in_the_window() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-palette-" + Guid.NewGuid().ToString("N"));
        var settings = new AppSettings { FilePath = Path.Combine(root, ".settings.json") };
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 2400, Height = 800 };
        try
        {
            var created = WorkspaceStore.Create(root, "Palette");
            var store = new WorkspaceStore(root);
            var col = store.CreateCollection(created, "Shop");
            foreach (var name in new[] { "List orders", "Create order" }) store.CreateRequest(col, name);
            window.Show();
            await main.OpenRecentCommand.ExecuteAsync(root);
            async Task Settle()
            {
                for (var i = 0; i < 8; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Sta.Idle(10);
                }
            }
            await Settle();
            var palette = window.GetVisualDescendants().OfType<CommandPalette>().Single();
            var search = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SearchBox");

            main.Palette.Open(PaletteMode.Requests);
            await Settle();
            var query = palette.GetVisualDescendants().OfType<TextBox>().First();
            var at = search.TranslatePoint(default, window)!.Value;
            var box = query.TranslatePoint(default, window)!.Value;
            Assert.InRange(box.X - at.X, -2, 2); // the query box sits where the search box was
            Assert.InRange(box.Y - at.Y, -1, 6); // the toolbar leaves only a few pixels above the box: the card sits at the top edge
            Assert.Equal("2 results", main.Palette.CountText);
            Assert.Contains(palette.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "open and send");
            if (Environment.GetEnvironmentVariable("PF_SHOTS") is { Length: > 0 } shots)
            {
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(shots, "palette-wide.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
            main.Palette.IsOpen = false;

            window.Width = 760; // narrow: the 640 card is pushed back inside the window
            await Settle();
            main.Palette.Open(PaletteMode.Commands);
            await Settle();
            var card = palette.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Card");
            var left = card.TranslatePoint(default, window)!.Value.X;
            Assert.True(left >= 0 && left + card.Bounds.Width <= window.Bounds.Width, $"card at {left}+{card.Bounds.Width} in {window.Bounds.Width}");
            if (Environment.GetEnvironmentVariable("PF_SHOTS") is { Length: > 0 } shots2)
            {
                using var frame = window.CaptureRenderedFrame()!;
                frame.Save(Path.Combine(shots2, "palette-narrow.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
            main.Palette.IsOpen = false;
            await main.Workspace!.FlushOnExit();
        }
        finally
        {
            window.Close();
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
