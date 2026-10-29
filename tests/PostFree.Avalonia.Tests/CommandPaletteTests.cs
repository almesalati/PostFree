using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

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
}
