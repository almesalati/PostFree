using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class RemoteChangeTests
{
    static RequestItem Request(WorkspaceViewModel ws, string name) => ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == name);

    static string WithUrl(RequestItem item, string url)
    {
        var copy = JsonSerializer.Deserialize<RequestItem>(WorkspaceViewModel.ToJson(item), WorkspaceStore.Json)!;
        copy.Url = url;
        return WorkspaceViewModel.ToJson(copy);
    }

    [Fact]
    public Task ApplyRemoteChange_CleanTab_UpdatesInPlace() => Sta.Run(() =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var a = Request(ws, "A");
        ws.Open(a);
        var tab = (RequestTabViewModel)ws.SelectedTab!;

        Assert.True(ws.ApplyRemoteChange(TempWorkspace.Rel(ws, a.Path), WithUrl(a, "https://remote")));

        Assert.Same(a, ws.FindItem(a.Id));
        Assert.Equal("https://remote", a.Url);
        Assert.Equal("https://remote", tab.Url);
        Assert.False(tab.IsDirty);
        Assert.Equal(RemoteState.None, tab.Remote);
        Assert.Contains("https://remote", File.ReadAllText(a.Path));
        return Task.CompletedTask;
    });

    [Fact]
    public Task ApplyRemoteChange_DirtyTab_KeepsDraftAndFlagsConflict() => Sta.Run(() =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var a = Request(ws, "A");
        ws.Open(a);
        var tab = (RequestTabViewModel)ws.SelectedTab!;
        tab.Url = "https://mine";

        Assert.True(ws.ApplyRemoteChange(TempWorkspace.Rel(ws, a.Path), WithUrl(a, "https://remote")));

        Assert.Equal("https://remote", a.Url);
        Assert.Equal("https://mine", tab.Url);
        Assert.True(tab.IsDirty);
        Assert.Equal(RemoteState.Changed, tab.Remote);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ApplyRemoteDelete_DirtyTab_KeepsTabMarkedDeleted() => Sta.Run(() =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var a = Request(ws, "A");
        ws.Open(a);
        var tab = (RequestTabViewModel)ws.SelectedTab!;
        tab.Url = "https://mine";

        Assert.True(ws.ApplyRemoteDelete(TempWorkspace.Rel(ws, a.Path)));

        Assert.Null(ws.FindItem(a.Id));
        Assert.False(File.Exists(a.Path));
        Assert.Contains(tab, ws.Tabs);
        Assert.Equal(RemoteState.Deleted, tab.Remote);
        Assert.Equal("https://mine", tab.Url);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ApplyRemoteDelete_Folder_RemovesDirectoryAndItems() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var folder = ws.Workspace.AllItems().OfType<Folder>().Single(f => f.Name == "F");
        var a = Request(ws, "A");

        Assert.True(ws.ApplyRemoteDelete(TempWorkspace.Rel(ws, folder.Path)));

        Assert.False(Directory.Exists(folder.Path));
        Assert.Null(ws.FindItem(a.Id));
        Assert.Null(ws.FindNode(folder));
        await Sta.Idle(200); // the trash is emptied on the pool
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(ws.Store.LocalPath, "trash")));
    });

    [Fact]
    public Task ApplyRemoteMove_Folder_KeepsOpenTabsBound() => Sta.Run(() =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var folder = ws.Workspace.AllItems().OfType<Folder>().Single(f => f.Name == "F");
        var a = Request(ws, "A");
        ws.Open(a);
        var tab = (RequestTabViewModel)ws.SelectedTab!;
        var to = Path.Combine(Path.GetDirectoryName(folder.Path)!, "G");

        Assert.True(ws.ApplyRemoteMove(TempWorkspace.Rel(ws, folder.Path), TempWorkspace.Rel(ws, to)));

        Assert.Same(a, tab.ItemModel);
        Assert.Same(a, ws.FindItem(a.Id));
        Assert.Equal(to, Path.GetDirectoryName(a.Path));
        Assert.True(File.Exists(a.Path));
        tab.Url = "https://after-move";
        tab.Save();
        Assert.Contains("https://after-move", File.ReadAllText(a.Path));
        return Task.CompletedTask;
    });
}
