using System.Net;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class MonitorTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunNow_RunsMonitorFromGit_PersistsRun()
    {
        var owner = await server.NewUserAsync();
        var viewer = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Monitors", Ct);
        await viewer.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct)).Code, Ct);
        var monitorId = Guid.Empty;
        server.Push(owner, ws.Id, (store, w) =>
        {
            var col = store.CreateCollection(w, "Health");
            var req = store.CreateRequest(col, "Health check");
            req.Url = new Uri(server.BaseAddress, "health").ToString();
            req.Scripts.Test = "pm.test('up', () => pm.response.to.have.status(200));";
            store.Save(req);
            monitorId = store.CreateMonitor(w, "Health", col.Id).Id;
        });

        var run = await owner.RunMonitorAsync(ws.Id, monitorId, Ct);
        var runs = await viewer.ListMonitorRunsAsync(ws.Id, monitorId, ct: Ct);

        Assert.Equal((1, 1, 0, 0), (run.TotalTests, run.PassedTests, run.FailedTests, run.Errors));
        var result = Assert.Single(run.Results);
        Assert.Equal(("Health check", 200), (result.Name, result.Status));
        Assert.Contains(runs, r => r.Id == run.Id && r.PassedTests == 1);
        var forbidden = await Assert.ThrowsAsync<HttpRequestException>(() => viewer.RunMonitorAsync(ws.Id, monitorId, Ct));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}
