using System.Net;
using System.Net.Http.Headers;
using PostFree.Core.Model;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class MockTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HostedMock_ServesExample_PrivateNeedsMember_PublicIsAnonymous()
    {
        var owner = await server.NewUserAsync();
        var viewer = await server.NewUserAsync();
        var stranger = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Mocks", Ct);
        await viewer.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct)).Code, Ct);
        var collectionId = Guid.Empty;
        server.Push(owner, ws.Id, (store, w) =>
        {
            var col = store.CreateCollection(w, "Pets");
            var req = store.CreateRequest(col, "Get pet");
            req.Url = "{{baseUrl}}/pets/:id";
            req.Examples.Add(new ResponseExample
            {
                Name = "ok", Status = 200, Body = """{"name":"Rex"}""",
                Headers = [new KeyValue { Key = "Content-Type", Value = "application/json" }],
            });
            store.Save(req);
            var echo = store.CreateRequest(col, "Rename pet");
            (echo.Method, echo.Url) = ("PUT", "{{baseUrl}}/pets/:id");
            echo.Examples.Add(new ResponseExample
            {
                Name = "echo", Status = 200, Body = """{"id":"{{request.path.id}}","q":"{{request.query.q}}","name":"{{request.body.name}}"}""",
                Headers = [new KeyValue { Key = "Content-Type", Value = "application/json" }],
            });
            store.Save(echo);
            collectionId = col.Id;
        });
        var url = new Uri(owner.MockUrl(ws.Id, collectionId), "pets/7");
        using var http = server.CreateHttpClient();
        Task<HttpResponseMessage> Get(PostFreeClient? as_) => http.SendAsync(new HttpRequestMessage(HttpMethod.Get, url)
        {
            Headers = { Authorization = as_ is null ? null : new AuthenticationHeaderValue("Bearer", as_.AccessToken) },
        }, Ct);

        using var disabled = await Get(owner);
        var settings = await owner.SetMockSettingsAsync(ws.Id, collectionId, isPublic: false, enabled: true, Ct);
        using var anonymousPrivate = await Get(null);
        using var strangerPrivate = await Get(stranger);
        using var viewerPrivate = await Get(viewer);
        await owner.SetMockSettingsAsync(ws.Id, collectionId, isPublic: true, enabled: true, Ct);
        using var anonymousPublic = await Get(null);
        using var echoed = await http.PutAsync(new Uri(url + "?q=a%20b"), new StringContent("""{"name":"Max"}"""), Ct);

        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        Assert.Equal(new MockSettingsDto(ws.Id, collectionId, false, true), settings);
        Assert.Equal(new MockSettingsDto(ws.Id, collectionId, true, true), await owner.GetMockSettingsAsync(ws.Id, collectionId, Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousPrivate.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, strangerPrivate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, viewerPrivate.StatusCode);
        Assert.Equal("""{"name":"Rex"}""", await viewerPrivate.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.OK, anonymousPublic.StatusCode);
        Assert.Equal("application/json", anonymousPublic.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"name":"Rex"}""", await anonymousPublic.Content.ReadAsStringAsync(Ct));
        Assert.Equal("""{"id":"7","q":"a b","name":"Max"}""", await echoed.Content.ReadAsStringAsync(Ct)); // path, query and body reach the template
        var forbidden = await Assert.ThrowsAsync<HttpRequestException>(() => viewer.SetMockSettingsAsync(ws.Id, collectionId, true, true, Ct));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
