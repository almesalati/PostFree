using Microsoft.Extensions.DependencyInjection;
using PostFree.Server.Common;

namespace PostFree.Server.Tests;

public sealed class MirrorTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Mirror_EmptyUntilPushed_RefreshesAfterEachPush_DeletedWithWorkspace()
    {
        var owner = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Mirror", Ct);
        var mirrors = server.Services.GetRequiredService<WorkspaceMirrors>();

        var empty = await mirrors.GetWorkspaceAsync(ws.Id, Ct);
        var dir = server.Push(owner, ws.Id, (store, w) => { w.Info.Name = "First"; store.SaveInfo(w.Info); });
        var first = await mirrors.GetWorkspaceAsync(ws.Id, Ct);
        server.Push(owner, ws.Id, (store, w) =>
        {
            w.Info.Name = "Second";
            store.SaveInfo(w.Info);
            store.CreateCollection(w, "Pets");
        }, dir);
        var second = await mirrors.GetWorkspaceAsync(ws.Id, Ct);

        Assert.Null(empty);
        Assert.Equal("First", first?.Info.Name);
        Assert.Equal("Second", second?.Info.Name);
        Assert.Equal("Pets", Assert.Single(second!.Collections).Name);

        await owner.DeleteWorkspaceAsync(ws.Id, Ct);
        Assert.False(Directory.Exists(Path.Combine(server.MirrorsPath, ws.Id.ToString())));
    }
}
