using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>A workspace opens with every tab that can be restored, whatever is wrong with the others.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SessionRestoreTests
{
    [Fact]
    public Task Damaged_tabs_are_skipped_and_their_session_kept() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-session-" + Guid.NewGuid().ToString("N"));
        try
        {
            AppSettings.Current = new AppSettings();
            var store = new WorkspaceStore(root);
            var workspace = WorkspaceStore.Create(root, "Session");
            var request = store.CreateRequest(store.CreateCollection(workspace, "Shop"), "List");

            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            ws.Open(ws.FindItem(request.Id)!);
            ws.OpenInfrastructure(InfraView.Map);
            ws.Hosts.OpenTableTab();
            var session = ws.CaptureSession();
            Assert.Null(session.Tabs.Single(t => t.Kind == "request").BaseHash); // clean: nothing to compare on restore
            Assert.Equal(["request", "infra", "hosts-table"], session.Tabs.Select(t => t.Kind));
            await ws.CloseAsync();

            // The request's draft is damaged.
            (session with { Tabs = [session.Tabs[0] with { Draft = "{ not json" }, .. session.Tabs.Skip(1)] }).Write(root);
            ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            Assert.Collection(ws.Tabs,
                t => Assert.Equal(InfraView.Map, Assert.IsType<InfraMapViewModel>(t).View),
                t => Assert.IsType<HostsTableTabViewModel>(t));
            Assert.IsType<HostsTableTabViewModel>(ws.SelectedTab);
            Assert.Contains("could not be restored", ws.Notice, StringComparison.Ordinal);
            await ws.CloseAsync(); // saves the session without the damaged tab
            var path = SessionFile.PathFor(root);
            Assert.DoesNotContain("not json", File.ReadAllText(path), StringComparison.Ordinal);
            Assert.Contains("not json", File.ReadAllText(path + ".bak"), StringComparison.Ordinal);

            // A session file without tabs opens too.
            File.WriteAllText(path, "{}");
            ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            Assert.Empty(ws.Tabs);
            await ws.CloseAsync();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    });
}
