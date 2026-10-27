using Avalonia.Threading;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class NewItemTests
{
    /// <summary>New requests are written off the UI thread, one at a time (distinct files and seqs), and land indexed and in rename mode.</summary>
    [Fact]
    public Task New_requests_write_off_the_ui_thread() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-newitem-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "New items");
            new WorkspaceStore(root).CreateCollection(created, "Shop");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            var window = new MainWindow(vm, settings);
            window.Show();
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            var uiWrites = 0;
            ws.Store.Mutated += (_, _, _) => { if (Dispatcher.UIThread.CheckAccess()) uiWrites++; };
            var folder = ws.Workspace.Collections.Single();

            var results = await Task.WhenAll(ws.NewRequestAsync(folder, RequestKind.Http), ws.NewRequestAsync(folder, RequestKind.Http));

            Assert.Equal(0, uiWrites);
            Assert.All(results, r => Assert.True(File.Exists(r!.Path)));
            Assert.NotEqual(results[0]!.Path, results[1]!.Path);
            Assert.NotEqual(results[0]!.Seq, results[1]!.Seq);
            Assert.All(results, r => Assert.Same(r, ws.FindItem(r!.Id)));
            Assert.Equal(2, folder.Requests.Count);
            Assert.True(ws.FindNode(results[1]!)!.IsEditing);
            await ws.FlushOnExit(); // the auto-commit, before the folder is deleted
            window.Close();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });
}
