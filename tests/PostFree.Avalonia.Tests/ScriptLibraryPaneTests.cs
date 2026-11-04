using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ScriptLibraryPaneTests
{
    [Fact]
    public Task Scripts_pane_shows_the_library_tree_and_opens_modules_and_sql_scripts_in_tabs() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-scriptpane-" + Guid.NewGuid().ToString("N"));
        try
        {
            WorkspaceStore.Create(root, "Lib");
            var store = new WorkspaceStore(root);
            store.SaveScript("auth/login.js", "module.exports = {};\n");
            store.SaveScript("reports/daily.sql", "SELECT 1;\n");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            await ws.Scripts.WhenIdle;

            Assert.Equal(["auth", "reports"], ws.Scripts.Roots.Select(n => n.Name));
            Assert.Equal("login.js", ws.Scripts.Roots[0].Children.Single().Name);
            Assert.Equal("require('scripts/auth/login')", ws.Scripts.Roots[0].Children[0].Tip.Split('\n')[1]);

            var pane = new ScriptsPaneView { DataContext = ws.Scripts };
            var window = new Window { Content = pane, Width = 320, Height = 400 };
            window.Show();
            ws.Scripts.Roots[0].IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);

            // A module opens in its editor; Save writes it back; a rename moves the open tab with it.
            await ws.OpenScriptAsync("auth/login.js");
            var tab = Assert.IsType<ScriptFileTabViewModel>(ws.SelectedTab);
            tab.Code = "module.exports = { ok: true };\n";
            Assert.True(tab.IsDirty);
            Assert.True(await tab.SaveForCloseAsync());
            Assert.Equal("module.exports = { ok: true };\n", store.ReadScript("auth/login.js"));
            Assert.Contains(ws.CaptureSession().Tabs, t => t is { Kind: "script", Draft: "auth/login.js" });

            // A SQL script opens in a query tab bound to its file.
            await ws.OpenSqlScriptAsync("reports/daily.sql");
            var query = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Equal("SELECT 1;", query.Sql); // the final newline belongs to the file format
            Assert.Equal(store.ScriptFullPath("reports/daily.sql"), query.Saved!.Path);
            await ws.OpenSqlScriptAsync("reports/daily.sql");
            Assert.Single(ws.Tabs.OfType<SqlQueryTabViewModel>()); // the open tab, not a second one

            // A teammate's change lands: the clean tab shows it.
            File.WriteAllText(store.ScriptFullPath("auth/login.js"), "module.exports = 2;\n");
            await ws.Scripts.ReloadAsync();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("module.exports = 2;\n", tab.Code);

            // Drag and drop: a module onto another folder (the open tab follows); a folder can't go into itself; a drop on no row goes to the top.
            var login = ws.Scripts.Roots[0].Children.Single();
            var reports = ws.Scripts.Roots.Single(n => n.Name == "reports");
            Assert.True(ScriptLibraryViewModel.CanMove(login, reports));
            Assert.False(ScriptLibraryViewModel.CanMove(login, ws.Scripts.Roots[0])); // already there
            Assert.False(ScriptLibraryViewModel.CanMove(reports, reports.Children[0])); // into itself
            await ws.Scripts.MoveAsync(login, reports.Children[0]); // onto a file: into its folder
            Assert.Equal("reports/login.js", tab.Path);
            Assert.True(File.Exists(store.ScriptFullPath("reports/login.js")));
            Assert.Equal(["scripts/reports/login"], ws.Scripts.ModuleNames()); // what require( completes
            await ws.Scripts.MoveAsync(ws.Scripts.Roots.Single(n => n.Name == "reports"), null); // already at the top: nothing
            await ws.Scripts.MoveAsync(ws.Scripts.All().Single(n => n.Name == "login.js"), null);
            Assert.Equal("login.js", tab.Path);
            Assert.Equal(["auth", "reports", "login.js"], ws.Scripts.Roots.Select(n => n.Name));

            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    });
}
