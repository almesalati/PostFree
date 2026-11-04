using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Features.Admin;

namespace PostFree.Server.Tests;

/// <summary>Server log, data directory explorer, health, connections and repo maintenance; each test on its own server.</summary>
public sealed class AdminOperationsTests(ServerFixture server)
{
    const string AdminPassword = "Adm1n!Passw0rd";
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    static async Task<HttpStatusCode?> StatusOf(Func<Task> call) => (await Assert.ThrowsAsync<HttpRequestException>(call)).StatusCode;

    static string NewEmail() => $"{Guid.NewGuid():N}@test.local";

    async Task<(WebApplicationFactory<Program> Host, PostFreeClient Admin, PostFreeClient User)> StartAsync()
    {
        var email = NewEmail();
        var host = server.StartServer($"adminops_{Guid.NewGuid():N}", ("Admin:Email", email), ("Admin:Password", AdminPassword));
        var admin = new PostFreeClient(new HttpClient { BaseAddress = host.ClientOptions.BaseAddress });
        await admin.LoginAsync(email, AdminPassword, Ct);
        var dto = await admin.AdminCreateUserAsync(new CreateUserRequest(NewEmail(), ServerFixture.Password, null, false), Ct);
        var user = new PostFreeClient(new HttpClient { BaseAddress = host.ClientOptions.BaseAddress });
        await user.LoginAsync(dto.Email, ServerFixture.Password, Ct);
        return (host, admin, user);
    }

    static RealtimeClient Hub(WebApplicationFactory<Program> host, PostFreeClient client) =>
        new(host.ClientOptions.BaseAddress, async () => await client.GetAccessTokenAsync());

    [Fact]
    public async Task NonAdmin_IsForbidden_Everywhere_IncludingTheLogStream()
    {
        var (host, _, user) = await StartAsync();
        await using var lifetime = host;
        var ws = await user.CreateWorkspaceAsync("Mine", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminLogsAsync(ct: Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminListFilesAsync("", Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminFileContentAsync($"repos/{ws.Id}.git/HEAD", Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminDownloadFileAsync($"repos/{ws.Id}.git/HEAD", Stream.Null, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminHealthAsync(Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminConnectionsAsync(Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminRepoInfoAsync(ws.Id, Ct)));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => user.AdminGcAsync(ws.Id, Ct)));
        var anonymous = new PostFreeClient(new HttpClient { BaseAddress = host.ClientOptions.BaseAddress });
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusOf(() => anonymous.AdminLogsAsync(ct: Ct)));

        await using var hub = Hub(host, user);
        await hub.StartAsync(Ct);
        await Assert.ThrowsAsync<HubException>(() => hub.WatchServerLogAsync(Ct));
    }

    [Theory]
    [InlineData("Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("Host=db;Username=postfree;Password=hunter2;Database=postfree", "hunter2")]
    [InlineData("GET /hubs/workspace?id=1&access_token=CfDJ8Abc123xyz HTTP/1.1", "CfDJ8Abc123xyz")]
    [InlineData("""{"email":"a@b","password":"s3cret!","refreshToken":"r3fresh"}""", "s3cret!")]
    [InlineData("""{"email":"a@b","password":"s3cret!","refreshToken":"r3fresh"}""", "r3fresh")]
    [InlineData("cloning https://postfree:CfDJ8Token@host/git/x.git", "CfDJ8Token")]
    [InlineData("api_key=AKIA1234 client_secret: 'shh-it'", "shh-it")]
    public void Scrubber_MasksSecrets(string text, string secret)
    {
        var scrubbed = LogScrubber.Scrub(text);
        Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("***", scrubbed);
    }

    [Fact]
    public void Scrubber_LeavesOrdinaryTextAlone() =>
        Assert.Equal("Reset the password of bob@x.test; token count 3", LogScrubber.Scrub("Reset the password of bob@x.test; token count 3"));

    [Fact]
    public async Task Logs_AreScrubbed_Filtered_Paged_AndStreamed()
    {
        var (host, admin, _) = await StartAsync();
        await using var lifetime = host;
        var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("PostFree.Tests.Probe");
        var marker = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 5; i++) log.LogInformation("info {Marker} {I}", marker, i);
        log.LogWarning("warn {Marker} Password={Password}", marker, "hunter2");
        log.LogError(new InvalidOperationException("boom access_token=abc123secret"), "error {Marker}", marker);

        var all = await admin.AdminLogsAsync(category: "Tests.Probe", ct: Ct);
        Assert.Equal(7, all.Total);
        Assert.All(all.Items, e => Assert.Equal("PostFree.Tests.Probe", e.Category));
        Assert.True(all.Items.Zip(all.Items.Skip(1)).All(p => p.First.Id < p.Second.Id)); // oldest first
        var json = string.Join("\n", all.Items.Select(e => e.Message + e.Exception));
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("abc123secret", json);
        Assert.Contains("boom", Assert.Single(all.Items, e => e.Level == ServerLogLevel.Error).Exception);

        var warnings = await admin.AdminLogsAsync(ServerLogLevel.Warning, "Tests.Probe", ct: Ct);
        Assert.Equal(new[] { ServerLogLevel.Warning, ServerLogLevel.Error }, warnings.Items.Select(e => e.Level));
        Assert.Equal(1, (await admin.AdminLogsAsync(category: "Tests.Probe", search: "BOOM", ct: Ct)).Total);

        var newest = await admin.AdminLogsAsync(category: "Tests.Probe", take: 3, ct: Ct);
        Assert.True(newest.HasMore);
        Assert.Equal(all.Items.TakeLast(3).Select(e => e.Id), newest.Items.Select(e => e.Id));
        var older = await admin.AdminLogsAsync(category: "Tests.Probe", beforeId: newest.Items[0].Id, take: 10, ct: Ct);
        Assert.False(older.HasMore);
        Assert.Equal(all.Items.Take(4).Select(e => e.Id), older.Items.Select(e => e.Id));
        Assert.Empty((await admin.AdminLogsAsync(category: "Tests.Probe", afterId: all.Items[^1].Id, ct: Ct)).Items);
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => admin.AdminLogsAsync(take: 0, ct: Ct)));

        await using var hub = Hub(host, admin);
        await hub.StartAsync(Ct);
        await hub.WatchServerLogAsync(Ct);
        var live = new TaskCompletionSource<ServerLogEntryDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.ServerLog += batch => { if (batch.FirstOrDefault(e => e.Message.Contains("live " + marker)) is { } e) live.TrySetResult(e); };
        log.LogWarning("live {Marker} Bearer abcdefghijklmnop", marker);
        var streamed = await live.Task.WaitAsync(Wait, Ct);
        Assert.DoesNotContain("abcdefghijklmnop", streamed.Message);
    }

    [Fact]
    public async Task Files_BrowseTheDataRoot_ConfinedAndWithoutSecrets()
    {
        var (host, admin, user) = await StartAsync();
        await using var lifetime = host;
        var storage = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
        var ws = await user.CreateWorkspaceAsync("Browse me", Ct);
        server.Push(user, ws.Id, (store, w) => store.CreateCollection(w, "Pets"));
        File.WriteAllText(Path.Combine(storage.ReposRoot, "appsettings.Production.json"), "{\"ConnectionStrings\":{}}");
        File.WriteAllText(Path.Combine(storage.ReposRoot, "notes.txt"), "hello");

        Assert.Equal(new[] { "mirrors", "repos" }, (await admin.AdminListFilesAsync("", Ct)).Entries.Select(e => e.Name).Order());
        var repos = await admin.AdminListFilesAsync("repos", Ct);
        Assert.Equal("Browse me", Assert.Single(repos.Entries, e => e.Name == $"{ws.Id}.git").Workspace);
        Assert.DoesNotContain(repos.Entries, e => e.Name.StartsWith("appsettings", StringComparison.Ordinal));
        Assert.Equal(AdminFileKind.File, Assert.Single(repos.Entries, e => e.Name == "notes.txt").Kind);

        var head = await admin.AdminFileContentAsync($"repos/{ws.Id}.git/HEAD", Ct);
        Assert.Equal(("ref: refs/heads/main\n", false), (head.Text, head.IsBinary));
        using (var download = new MemoryStream())
        {
            await admin.AdminDownloadFileAsync($"repos/{ws.Id}.git/HEAD", download, Ct);
            Assert.Equal("ref: refs/heads/main\n", System.Text.Encoding.UTF8.GetString(download.ToArray()));
        }

        // Git objects are metadata only.
        var objects = await admin.AdminListFilesAsync($"repos/{ws.Id}.git/objects", Ct);
        var fanout = objects.Entries.First(e => e.Kind == AdminFileKind.Directory && e.Name.Length == 2);
        var loose = (await admin.AdminListFilesAsync(fanout.Path, Ct)).Entries[0];
        var obj = await admin.AdminFileContentAsync(loose.Path, Ct);
        Assert.Null(obj.Text);
        Assert.StartsWith("Git ", obj.Note);
        Assert.Contains("metadata only", obj.Note);

        // Traversal, absolute paths and other roots are refused; excluded files are not found.
        foreach (var bad in new[] { "../keys", "repos/../../keys", "repos/./x", "/etc/passwd", "C:/Windows/win.ini", "repos\\..\\keys", "repos//x" })
            Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => admin.AdminFileContentAsync(bad, Ct)));
        foreach (var missing in new[] { "keys", "repos/appsettings.Production.json", "repos/nope.txt", "repos/x/y" })
            Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminFileContentAsync(missing, Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminDownloadFileAsync("repos/appsettings.Production.json", Stream.Null, Ct)));

        // A link out of the data root is listed as a link and never followed.
        var outside = Directory.CreateDirectory(Path.Combine(storage.ReposRoot, "..", "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top secret");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(storage.ReposRoot, "escape"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // creating symlinks needs a privilege on Windows without developer mode
        }
        Assert.Equal(AdminFileKind.Link, Assert.Single((await admin.AdminListFilesAsync("repos", Ct)).Entries, e => e.Name == "escape").Kind);
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminListFilesAsync("repos/escape", Ct)));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminFileContentAsync("repos/escape/secret.txt", Ct)));
    }

    [Fact]
    public async Task Health_Connections_RepoInfo_AndGc()
    {
        var (host, admin, user) = await StartAsync();
        await using var lifetime = host;
        var ws = await user.CreateWorkspaceAsync("Team", Ct);
        server.Push(user, ws.Id, (store, w) => store.CreateCollection(w, "Pets"));
        await using var hub = Hub(host, user);
        await hub.StartAsync(Ct);
        await hub.JoinAsync(ws.Id, Ct);

        var health = await admin.AdminHealthAsync(Ct);
        Assert.True(health.DatabaseOk, health.DatabaseError);
        Assert.True(health.DiskTotalBytes > 0 && health.WorkingSetBytes > 0 && health.TotalRequests > 0 && health.RequestsLastMinute > 0);
        Assert.Equal(1, health.RealtimeConnections);

        var connection = Assert.Single(await admin.AdminConnectionsAsync(Ct));
        Assert.Equal(hub.ConnectionId, connection.ConnectionId);
        Assert.Equal("Team", Assert.Single(connection.Workspaces));
        Assert.Equal((await user.MeAsync(Ct)).Email, connection.Email);

        var before = await admin.AdminRepoInfoAsync(ws.Id, Ct);
        Assert.Equal(1, before.BranchCount);
        Assert.NotNull(before.LastCommitAt);
        Assert.True(before.LooseObjects > 0);
        var after = await admin.AdminGcAsync(ws.Id, Ct);
        Assert.Equal((0, 1, before.LastCommitAt), (after.LooseObjects, after.Packs, after.LastCommitAt));
        Assert.Equal(HttpStatusCode.NotFound, await StatusOf(() => admin.AdminGcAsync(Guid.NewGuid(), Ct)));
    }
}
