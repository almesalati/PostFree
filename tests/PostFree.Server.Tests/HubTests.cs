using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class HubTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    async Task<RealtimeClient> ConnectAsync(PostFreeClient user)
    {
        var rt = new RealtimeClient(server.BaseAddress, async () => await user.GetAccessTokenAsync());
        await rt.StartAsync(Ct);
        return rt;
    }

    static Task<T> Next<T>(Action<Action<T>> subscribe)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(v => tcs.TrySetResult(v));
        return tcs.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task Negotiate_AcceptsAccessTokenQuery_RejectsAnonymous()
    {
        var user = await server.NewUserAsync();
        using var http = server.CreateHttpClient();

        using var withToken = await http.PostAsync($"hubs/workspace/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(user.AccessToken)}", null, Ct);
        using var anonymous = await http.PostAsync("hubs/workspace/negotiate?negotiateVersion=1", null, Ct);

        Assert.Equal(System.Net.HttpStatusCode.OK, withToken.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Stopping_RefusesNewConnections()
    {
        await using var host = server.StartServer($"stopping_{Guid.NewGuid():N}");
        using var http = new HttpClient { BaseAddress = host.ClientOptions.BaseAddress };
        var user = new PostFreeClient(http);
        var email = $"{Guid.NewGuid():N}@test.local";
        await user.RegisterAsync(email, ServerFixture.Password, Ct);
        await user.LoginAsync(email, ServerFixture.Password, Ct);
        var negotiate = $"hubs/workspace/negotiate?negotiateVersion=1&access_token={Uri.EscapeDataString(user.AccessToken)}";
        using (var before = await http.PostAsync(negotiate, null, Ct)) Assert.Equal(System.Net.HttpStatusCode.OK, before.StatusCode);

        // Stopping has begun (SignalR has closed its connections) but Kestrel still listens until the host stops.
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        using var during = await http.PostAsync(negotiate, null, Ct);

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, during.StatusCode);
    }

    [Fact]
    public async Task Members_RelayEditsAndPresence_ViewerCantEdit_StrangerCantJoin()
    {
        var owner = await server.NewUserAsync();
        var editor = await server.NewUserAsync();
        var viewer = await server.NewUserAsync();
        var stranger = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Live", Ct);
        await editor.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct)).Code, Ct);
        await viewer.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct)).Code, Ct);
        var ownerId = (await owner.MeAsync(Ct)).Id;
        var editorId = (await editor.MeAsync(Ct)).Id;
        await using var a = await ConnectAsync(owner);
        await using var b = await ConnectAsync(editor);
        await using var v = await ConnectAsync(viewer);
        await using var s = await ConnectAsync(stranger);
        var itemId = Guid.NewGuid();

        await a.JoinAsync(ws.Id, Ct);
        var bJoined = Next<PresenceDto>(h => a.PresenceChanged += h);
        var present = await b.JoinAsync(ws.Id, Ct);
        var bPresence = await bJoined;
        var aViewing = Next<PresenceDto>(h => b.PresenceChanged += h);
        await a.SetPresenceAsync(itemId, Ct);
        var changed = Next<ItemChangedDto>(h => b.ItemChanged += h);
        await a.SendItemChangedAsync("collections/Pets/Get pet.req.json", "{\"name\":\"x\"}", Ct);
        var moved = Next<ItemMovedDto>(h => a.ItemMoved += h);
        await b.SendItemMovedAsync("collections/Pets/a.req.json", "collections/Pets/b.req.json", Ct);
        await v.JoinAsync(ws.Id, Ct);

        Assert.Equal(new[] { ownerId, editorId }.Order(), present.Select(p => p.UserId).Order());
        Assert.Equal((editorId, b.ConnectionId), (bPresence.UserId, bPresence.ConnectionId));
        var viewing = await aViewing;
        Assert.Equal((ownerId, itemId, a.ConnectionId), (viewing.UserId, viewing.ItemId, viewing.ConnectionId));
        Assert.Equal(new ItemChangedDto(ws.Id, "collections/Pets/Get pet.req.json", "{\"name\":\"x\"}", ownerId), await changed);
        Assert.Equal(new ItemMovedDto(ws.Id, "collections/Pets/a.req.json", "collections/Pets/b.req.json", editorId), await moved);
        await Assert.ThrowsAsync<HubException>(() => v.SendItemChangedAsync("collections/x/folder.json", "{}", Ct));
        await Assert.ThrowsAsync<HubException>(() => s.JoinAsync(ws.Id, Ct));
        await Assert.ThrowsAsync<HubException>(() => a.SendItemDeletedAsync("collections/../../etc/passwd", Ct));
        await Assert.ThrowsAsync<HubException>(() => a.SendItemDeletedAsync("secrets.json", Ct));
    }
}
