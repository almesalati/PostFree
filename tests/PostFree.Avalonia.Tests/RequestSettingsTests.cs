using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Request Settings tab: overrides are saved with the request, and only when set; Reset goes back to the defaults.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class RequestSettingsTests
{
    [Fact]
    public Task Overrides_save_with_the_request_and_reset_removes_them() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Settings");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "R");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);

            Assert.False(tab.HasSettings);
            Assert.Equal("Default (on)", tab.FollowRedirectsChoice!.Label);
            Assert.False(new Views.ViewMap().Match(tab.FollowRedirectsChoice)); // shown by its label, not as "view not ported yet"
            tab.FollowRedirectsChoice = tab.FollowRedirectsChoices[2]; // Off
            tab.TimeoutSetting = "1500";
            tab.HttpVersionChoice = tab.HttpVersionChoices[2]; // HTTP/1.1
            Assert.True(tab.HasSettings);
            Assert.True(tab.IsDirty);
            tab.Save();

            var saved = File.ReadAllText(request.Path);
            Assert.Contains("\"settings\"", saved);
            var item = tab.ItemModel.Settings!;
            Assert.Equal((false, 1500, "1.1", (bool?)null), (item.FollowRedirects, item.TimeoutMs, item.HttpVersion, item.ValidateCertificates));

            tab.ResetSettingsCommand.Execute(null);
            Assert.False(tab.HasSettings);
            tab.Save();
            Assert.DoesNotContain("\"settings\"", File.ReadAllText(request.Path));
            Assert.Null(tab.ItemModel.Settings);
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
