using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Get new access token stores the token in .postfree/ for the item, never in the request file.</summary>
public sealed class OAuth2TokenTests
{
    [Fact]
    public Task Fetched_token_is_stored_locally_not_in_the_request_file_and_clear_forgets_it() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-oauth-" + Guid.NewGuid().ToString("N"));
        var port = FreePort();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var body = Encoding.UTF8.GetBytes("""{"access_token":"device-token","expires_in":3600}""");
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        });
        try
        {
            var created = WorkspaceStore.Create(root, "oauth");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "Api"), "Me");
            request.Auth = new AuthConfig
            {
                Type = AuthType.OAuth2,
                Values = { [AuthKeys.TokenUrl] = $"http://localhost:{port}/token", [AuthKeys.ClientId] = "cid", [AuthKeys.AccessToken] = "older-build-token" },
            };
            store.Save(request);

            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            var item = (RequestItem)ws.FindItem(request.Id)!;
            var tab = new RequestTabViewModel(ws, item);

            await tab.Auth.GetAccessTokenCommand.ExecuteAsync(null);
            await server;

            // The token an older build wrote into the field is replaced by the local one; saving drops it from the file.
            Assert.Equal("", tab.Auth[AuthKeys.AccessToken]);
            Assert.True(tab.Auth.HasStoredToken);
            Assert.StartsWith("Token stored on this device, fetched ", tab.Auth.StoredTokenStatus, StringComparison.Ordinal);
            Assert.Contains("expires in 60 min", tab.Auth.StoredTokenStatus, StringComparison.Ordinal);
            Assert.True(tab.IsDirty);
            tab.Save();
            var file = await File.ReadAllTextAsync(item.Path);
            Assert.DoesNotContain("device-token", file, StringComparison.Ordinal);
            Assert.DoesNotContain("older-build-token", file, StringComparison.Ordinal);
            Assert.DoesNotContain(AuthKeys.AccessToken, file, StringComparison.Ordinal);

            // In .postfree/state.json (protected), keyed by the request's Id, and used for sends.
            ws.State.Flush();
            Assert.Equal("device-token", LocalState.Load(root).GetToken(item.Id)?.Token);
            if (OperatingSystem.IsWindows())
                Assert.DoesNotContain("device-token", await File.ReadAllTextAsync(Path.Combine(root, WorkspaceStore.LocalDir, "state.json")), StringComparison.Ordinal);
            Assert.Equal("device-token", ws.CreateVariableContext(item).AccessToken(item));

            tab.Auth.ClearStoredTokenCommand.Execute(null);
            Assert.False(tab.Auth.HasStoredToken);
            Assert.Equal("", tab.Auth.StoredTokenStatus);
            ws.State.Flush();
            Assert.Null(LocalState.Load(root).GetToken(item.Id));
            Assert.Equal("", ws.CreateVariableContext(item).AccessToken(item));
            await ws.FlushOnExit(); // the auto-commit, before the folder is deleted
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // git object files are read-only
        }
    });

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
