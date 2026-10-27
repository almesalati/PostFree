using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class SessionTests
{
    [Fact]
    public Task Draft_PersistsAndRestores_ThroughSessionJson() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "B"));
        ((RequestTabViewModel)ws.SelectedTab!).Url = "https://draft";
        await ws.SaveSessionAsync();

        var reopened = temp.Open();

        var tab = Assert.IsType<RequestTabViewModel>(Assert.Single(reopened.Tabs));
        Assert.Same(tab, reopened.SelectedTab);
        Assert.Equal("B", tab.ItemModel.Name);
        Assert.Equal("https://draft", tab.Url);
        Assert.True(tab.IsDirty);
        Assert.Equal("", tab.ItemModel.Url); // the draft is not saved into the item
    });

    [Theory]
    [InlineData("session.json")]
    [InlineData("state.json")]
    public void CorruptLocalFile_IsMovedToBak(string name)
    {
        using var temp = new TempWorkspace();
        var path = Path.Combine(temp.Root, WorkspaceStore.LocalDir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");

        var loaded = WorkspaceViewModel.Load(temp.Root);

        Assert.True(File.Exists(path + ".bak"));
        Assert.Contains(loaded.Notices, n => n.Contains(name, StringComparison.Ordinal));
        Assert.Single(loaded.Workspace.Collections);
    }
}
