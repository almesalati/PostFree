using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.Tests;

/// <summary>Rename, move, duplicate and delete do their file work on the pool, then apply to the model and tree in one batch.</summary>
public sealed class TreeOperationTests
{
    [Fact]
    public Task BigFolderOperations_MatchDiskAndModel() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        var ws = temp.Open();
        var c = ws.Workspace.Collections.Single();
        var f = c.Folders.Single();

        await ws.DuplicateAsync(f);
        var copy = c.Folders.Single(x => x.Name == "F Copy");
        Assert.Same(c, copy.Parent);
        Assert.Equal(["A", "B"], copy.Requests.Select(r => r.Name));
        Assert.All(copy.Requests, r => Assert.True(File.Exists(r.Path)));
        Assert.NotNull(ws.FindNode(copy));

        await ws.RenameAsync(copy, "Renamed");
        Assert.Equal("Renamed", Path.GetFileName(copy.Path));
        Assert.All(copy.Requests, r => Assert.Equal(copy.Path, Path.GetDirectoryName(r.Path)));
        Assert.All(copy.Requests, r => Assert.True(File.Exists(r.Path)));

        await ws.DropAsync(copy, f, before: false); // into F
        Assert.Same(f, copy.Parent);
        Assert.Contains(copy, f.Folders);
        Assert.Equal(f.Path, Path.GetDirectoryName(copy.Path));
        Assert.All(copy.Requests, r => Assert.True(File.Exists(r.Path)));

        var b = f.Requests.Single(r => r.Name == "B");
        await ws.DropAsync(b, f.Requests.Single(r => r.Name == "A"), before: true); // reorder: B before A
        Assert.Equal(["B", "A"], f.Requests.Select(r => r.Name));
        Assert.Equal(["B", "A"], new WorkspaceStore(ws.Workspace.Root).Load().AllItems().OfType<Folder>().Single(x => x.Name == "F").Requests.Select(r => r.Name));

        await ws.DeleteCoreAsync(f);
        Assert.Empty(c.Folders);
        Assert.False(Directory.Exists(f.Path));
        Assert.Null(ws.FindItem(copy.Id));
        Assert.Empty(new WorkspaceStore(ws.Workspace.Root).Load().Collections.Single().Folders);
    });
}
