using System.Diagnostics;
using System.Net;
using LibGit2Sharp;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using PostFree.Core.Git;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Server.Common;
using PostFree.Server.Features.Admin;
using PostFree.Server.Features.Realtime;
using Workspace = PostFree.Core.Model.Workspace;

namespace PostFree.Server.Tests;

/// <summary>
/// End-to-end collaboration: two clients (A and B, different users, each with its own clone written through WorkspaceStore)
/// syncing through GitSync against a real server.
/// </summary>
public sealed class SyncScenarioTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    static void Log(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    /// <summary>One client: a signed-in user and a local workspace clone.</summary>
    sealed class Peer(PostFreeClient api, string root, string name)
    {
        public PostFreeClient Api => api;
        public string Root => root;
        public GitSync Git { get; } = new(root);
        public GitAuthor Author { get; } = new(name, $"{name}@test.local");
        public WorkspaceStore Store => new(root);
        public Func<(string, string)>? OnCredentials;

        public (string User, string Password) Credentials() => OnCredentials?.Invoke() ?? ("postfree", api.AccessToken);
        public SyncResult Sync() => Git.Sync(Author, Credentials);

        public RequestItem Request(string name) => Store.Load().AllItems().OfType<RequestItem>().Single(r => r.Name == name);

        public void Edit(string name, Action<RequestItem> edit)
        {
            var r = Request(name);
            edit(r);
            Store.Save(r);
        }
    }

    async Task<(Peer A, Peer B, Guid Id)> PublishAndCloneAsync(Action<WorkspaceStore, Workspace> seed, Func<Task<PostFreeClient>>? newUser = null)
    {
        newUser ??= server.NewUserAsync;
        var apiA = await newUser();
        var ws = await apiA.CreateWorkspaceAsync("Shared", Ct);
        var rootA = server.NewTempDir();
        var w = WorkspaceStore.Create(rootA, "Shared");
        seed(new WorkspaceStore(rootA), w);
        var a = new Peer(apiA, GitSync.Init(rootA, new("A", "a@test.local")).Root, "A");
        a.Git.SetRemote(apiA.GitUrl(ws.Id).ToString());
        Assert.True(a.Sync().Pushed);

        var apiB = await newUser();
        await apiB.RedeemInviteAsync((await apiA.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct)).Code, Ct);
        var b = new Peer(apiB, GitSync.Clone(apiB.GitUrl(ws.Id).ToString(), server.NewTempDir(), () => ("postfree", apiB.AccessToken)).Root, "B");
        AssertSameFiles(a.Root, b.Root);
        return (a, b, ws.Id);
    }

    static void SeedApi(WorkspaceStore store, Workspace w)
    {
        var col = store.CreateCollection(w, "API");
        store.CreateRequest(col, "One");
        store.CreateRequest(col, "Two");
    }

    static string[] Files(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal) && !f.StartsWith(WorkspaceStore.LocalDir + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)];

    /// <summary>Same tracked files, byte for byte, all LF.</summary>
    static void AssertSameFiles(string expected, string actual)
    {
        Assert.Equal(Files(expected), Files(actual));
        foreach (var f in Files(expected))
        {
            var bytes = File.ReadAllBytes(Path.Combine(actual, f));
            Assert.True(File.ReadAllBytes(Path.Combine(expected, f)).AsSpan().SequenceEqual(bytes), $"{f} differs");
            Assert.DoesNotContain((byte)'\r', bytes);
        }
    }

    Repository Bare(Guid id) => new(Path.Combine(server.ReposPath, $"{id}.git"));

    [Fact]
    public async Task PublishClone_ThenEveryKindOfEdit_RoundTripsByteIdentical()
    {
        var (a, b, _) = await PublishAndCloneAsync((store, w) =>
        {
            var col = store.CreateCollection(w, "API");
            var sub = store.CreateFolder(col, "Users");
            store.CreateRequest(col, "Health");
            var get = store.CreateRequest(sub, "Get user");
            get.Url = "{{baseUrl}}/users/1";
            store.Save(get);
            store.CreateRequest(sub, "Delete user");
            var env = store.CreateEnvironment(w, "Dev");
            env.Variables.Add(new EnvVariable { Key = "baseUrl", Value = "http://localhost" });
            store.Save(env);
            store.CreateMonitor(w, "Nightly", col.Id);
        });

        // A: rename, move, delete requests; rename a folder; add and delete environments; edit the monitor.
        var store = a.Store;
        var w = store.Load();
        var api = w.Collections[0];
        var users = api.Folders[0];
        store.Rename(users.Requests.Single(r => r.Name == "Get user"), "Get user by id");
        store.Move(api.Requests.Single(r => r.Name == "Health"), users);
        store.Delete(w, users.Requests.Single(r => r.Name == "Delete user"));
        store.Rename(users, "People");
        store.CreateEnvironment(w, "Prod");
        store.Delete(w, w.Environments.Single(e => e.Name == "Dev"));
        w.Monitors[0].IntervalMinutes = 5;
        store.Save(w.Monitors[0]);
        Assert.True(a.Sync().Pushed);

        var pulled = b.Sync();
        Assert.Equal((false, true, false), (pulled.HasConflicts, pulled.Pulled, pulled.Pushed));
        AssertSameFiles(a.Root, b.Root);
        var seen = b.Store.Load();
        Assert.Equal(["Get user by id", "Health"], seen.Collections[0].Folders.Single(f => f.Name == "People").Requests.Select(r => r.Name).Order());
        Assert.Equal("Prod", Assert.Single(seen.Environments).Name);

        // B: new folder and request, edit the environment, delete the monitor; A pulls.
        var bs = b.Store;
        var bw = bs.Load();
        bs.CreateRequest(bs.CreateFolder(bw.Collections[0], "Orders"), "List orders");
        bw.Environments[0].Variables.Add(new EnvVariable { Key = "token", Value = "shared" });
        bs.Save(bw.Environments[0]);
        bs.Delete(bw, bw.Monitors[0]);
        Assert.True(b.Sync().Pushed);
        Assert.True(a.Sync().Pulled);
        AssertSameFiles(b.Root, a.Root);
        Assert.Null(a.Git.CommitAll("nothing left", a.Author));
        Assert.Null(b.Git.CommitAll("nothing left", b.Author));
    }

    [Fact]
    public async Task GitAccess_RejectsWrongPasswordBadTokenStrangerRevokedInviteRemovedMemberAndDisabledUser()
    {
        var (a, b, id) = await PublishAndCloneAsync(SeedApi);
        var url = a.Api.GitUrl(id).ToString();
        var stranger = await server.NewUserAsync();
        var me = await a.Api.MeAsync(Ct);

        var login = await Assert.ThrowsAsync<HttpRequestException>(() => server.CreateClient().LoginAsync(me.Email, "Wrong-passw0rd", Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Throws<GitAuthenticationException>(() => GitSync.Clone(url, server.NewTempDir(), () => ("postfree", "not-a-token")));
        Assert.ThrowsAny<LibGit2SharpException>(() => GitSync.Clone(url, server.NewTempDir(), () => ("postfree", stranger.AccessToken)));

        var invite = await a.Api.CreateInviteAsync(id, WorkspaceRole.Editor, Ct);
        await a.Api.RevokeInviteAsync(id, invite.Code, Ct);
        var revoked = await Assert.ThrowsAsync<HttpRequestException>(() => stranger.RedeemInviteAsync(invite.Code, Ct));
        Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
        Assert.ThrowsAny<LibGit2SharpException>(() => GitSync.Clone(url, server.NewTempDir(), () => ("postfree", stranger.AccessToken)));

        // Disabled account: its still-unexpired token stops working for fetch and push.
        var bId = (await b.Api.MeAsync(Ct)).Id;
        await server.WithDbAsync(db => db.Users.Where(u => u.Id == bId).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, Data.User.DisabledFrom), Ct));
        server.Services.GetRequiredService<IMemoryCache>().Remove(AccountStatusHandler.Key(bId));
        b.Edit("One", r => r.Url = "http://disabled");
        Assert.Contains("403", Assert.ThrowsAny<LibGit2SharpException>(() => b.Sync()).Message);
        await server.WithDbAsync(db => db.Users.Where(u => u.Id == bId).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null), Ct));
        server.Services.GetRequiredService<IMemoryCache>().Remove(AccountStatusHandler.Key(bId));
        Assert.True(b.Sync().Pushed); // re-enabled: the queued commit goes out

        // Removed member: fetch is refused (404, the workspace doesn't exist for them).
        await a.Api.RemoveMemberAsync(id, bId, Ct);
        Assert.Contains("404", Assert.ThrowsAny<LibGit2SharpException>(() => b.Sync()).Message);
    }

    [Fact]
    public async Task ExpiredAccessToken_IsRejectedByGit_RefreshedClientSyncsAgain()
    {
        await using var host = server.StartServer($"tokens_{Guid.NewGuid():N}", 0,
            s => s.Configure<BearerTokenOptions>(IdentityConstants.BearerScheme, o => o.BearerTokenExpiration = TimeSpan.FromSeconds(2)));
        var api = new PostFreeClient(new HttpClient { BaseAddress = host.ClientOptions.BaseAddress });
        var email = $"{Guid.NewGuid():N}@test.local";
        await api.RegisterAsync(email, ServerFixture.Password, Ct);
        var tokens = await api.LoginAsync(email, ServerFixture.Password, Ct);
        Assert.Equal(2, tokens.ExpiresIn);
        var ws = await api.CreateWorkspaceAsync("Expiry", Ct);
        var root = server.NewTempDir();
        WorkspaceStore.Create(root, "Expiry");
        var git = GitSync.Init(root, new("A", "a@test.local"));
        git.SetRemote(api.GitUrl(ws.Id).ToString());

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        var stale = api.AccessToken;
        // libgit2 replays the refused token until it gives up; GitSync reports that as a readable sign-in error.
        var expired = Assert.Throws<GitAuthenticationException>(() => git.Sync(new("A", "a@test.local"), () => ("postfree", stale)));
        Assert.Contains("Sign in again", expired.Message);
        Assert.DoesNotContain("replays", expired.Message);
        using (var http = new HttpClient { BaseAddress = host.ClientOptions.BaseAddress })
        using (var probe = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"git/{ws.Id}.git/info/refs?service=git-upload-pack")
               { Headers = { Authorization = new("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("u:" + stale))) } }, Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, probe.StatusCode);
        var fresh = await api.GetAccessTokenAsync(Ct); // within the refresh skew: refreshed
        Assert.NotEqual(stale, fresh);
        Assert.True(git.Sync(new("A", "a@test.local"), () => ("postfree", fresh)).Pushed);

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(email, (await api.MeAsync(Ct)).Email); // API calls refresh on their own
    }

    [Fact]
    public async Task ConcurrentEdits_NonOverlappingMerge_SameRequestConflicts_ManualMergeConverges()
    {
        var (a, b, id) = await PublishAndCloneAsync(SeedApi);

        // Different files (including two new requests in the same collection): auto-merge.
        a.Edit("One", r => r.Url = "http://a/one");
        a.Store.CreateRequest(a.Store.Load().Collections[0], "From A");
        b.Edit("Two", r => r.Url = "http://b/two");
        b.Store.CreateRequest(b.Store.Load().Collections[0], "From B");
        Assert.True(a.Sync().Pushed);
        var merged = b.Sync();
        Assert.Equal((false, true, true), (merged.HasConflicts, merged.Pulled, merged.Pushed));
        Assert.True(a.Sync().Pulled);
        AssertSameFiles(a.Root, b.Root);
        Assert.Equal(["From A", "From B", "One", "Two"], a.Store.Load().Collections[0].Requests.Select(r => r.Name).Order());

        // Same request on both sides: conflict with both versions readable, resolved by hand.
        a.Edit("One", r => r.Url = "http://a/v2");
        Assert.True(a.Sync().Pushed);
        b.Edit("One", r => r.Url = "http://b/v2");
        var sw = Stopwatch.StartNew();
        var conflict = b.Sync();
        Log($"conflict detected in {sw.ElapsedMilliseconds} ms");
        var path = Assert.Single(conflict.Conflicts);
        Assert.Equal("collections/API/One.req.json", path);
        var mine = b.Git.FileAt("HEAD", path)!;
        Assert.Contains("http://b/v2", mine);
        Assert.Contains("http://a/v2", b.Git.FileAt("MERGE_HEAD", path));
        b.Git.ResolveConflict(path, mine.Replace("http://b/v2", "http://merged"));
        var done = b.Git.CompleteMerge(b.Author, b.Credentials);
        Assert.Equal((false, true), (done.HasConflicts, done.Pushed));
        Assert.True(a.Sync().Pulled);
        Assert.Equal("http://merged", a.Request("One").Url);
        AssertSameFiles(a.Root, b.Root);

        // Delete on one side, edit on the other; and rename on one side, edit on the other.
        a.Store.Delete(a.Store.Load(), a.Request("Two"));
        a.Store.Rename(a.Request("From A"), "From A renamed");
        Assert.True(a.Sync().Pushed);
        b.Edit("Two", r => r.Url = "http://b/kept");
        b.Edit("From A", r => r.Url = "http://b/renamed-edit");
        var second = b.Sync();
        Assert.Equal(["collections/API/Two.req.json"], second.Conflicts);
        b.Git.ResolveConflict(second.Conflicts[0], keepMine: false); // take the delete
        Assert.True(b.Git.CompleteMerge(b.Author, b.Credentials).Pushed);
        Assert.True(a.Sync().Pulled);
        Assert.Equal("http://b/renamed-edit", a.Request("From A renamed").Url);
        AssertSameFiles(a.Root, b.Root);

        using var bare = Bare(id);
        Assert.Equal(a.Git.History(max: 1)[0].Sha, bare.Branches["main"].Tip.Sha);
    }

    [Fact]
    public async Task PushRacesAnotherPush_MergesAndRetries_NoCommitLost_ForcePushRefused()
    {
        var (a, b, id) = await PublishAndCloneAsync(SeedApi);
        a.Edit("One", r => r.Url = "http://a");
        a.Git.CommitAll("A's edit", a.Author);
        b.Edit("Two", r => r.Url = "http://b");
        var bCommit = b.Git.CommitAll("B's edit", b.Author)!;

        // A pushes while B is between its fetch and its push.
        var calls = 0;
        var raced = false;
        b.OnCredentials = () =>
        {
            if (++calls == 2 && !raced) { raced = true; Assert.True(a.Sync().Pushed); }
            return ("postfree", b.Api.AccessToken);
        };
        var result = b.Sync();
        b.OnCredentials = null;
        Assert.True(raced);
        Assert.Equal((false, true), (result.HasConflicts, result.Pushed));

        using (var bare = Bare(id))
        {
            var tip = bare.Branches["main"].Tip;
            var reachable = bare.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = tip }).Select(c => c.Message.Trim()).ToList();
            Assert.Contains("A's edit", reachable);
            Assert.Contains(bCommit, bare.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = tip }).Select(c => c.Sha));
        }
        Assert.True(a.Sync().Pulled);
        Assert.Equal(("http://a", "http://b"), (b.Request("One").Url, b.Request("Two").Url));
        AssertSameFiles(a.Root, b.Root);

        // A client forcing history away (or deleting main) is refused by the server.
        using var repo = new Repository(b.Root);
        var tipBefore = repo.Head.Tip.Sha;
        var sig = new Signature("B", "b@test.local", DateTimeOffset.UtcNow);
        var rewritten = repo.ObjectDatabase.CreateCommit(sig, sig, "rewrite", repo.Head.Tip.Tree, [], false);
        string? error = null;
        var options = new PushOptions
        {
            CredentialsProvider = (_, _, _) => new UsernamePasswordCredentials { Username = "postfree", Password = b.Api.AccessToken },
            OnPushStatusError = e => error = e.Message,
        };
        try { repo.Network.Push(repo.Network.Remotes["origin"], $"+{rewritten.Sha}:refs/heads/main", options); }
        catch (LibGit2SharpException ex) { error = ex.Message; }
        Assert.NotNull(error);
        error = null;
        try { repo.Network.Push(repo.Network.Remotes["origin"], ":refs/heads/main", options); }
        catch (LibGit2SharpException ex) { error = ex.Message; }
        Assert.NotNull(error);
        using var after = Bare(id);
        Assert.Equal(tipBefore, after.Branches["main"].Tip.Sha);
    }

    [Fact]
    public async Task LocalState_SecretsDraftsHistoryCookies_NeverReachTheServer()
    {
        const string secret = "s3cr3t-value-never-pushed", marker = "local-only-marker";
        Guid envId = default;
        var (a, b, id) = await PublishAndCloneAsync((store, w) =>
        {
            SeedApi(store, w);
            var env = store.CreateEnvironment(w, "Dev");
            env.Variables.Add(new EnvVariable { Key = "token", Secret = true });
            env.Variables.Add(new EnvVariable { Key = "baseUrl", Value = "http://shared" });
            store.Save(env);
            envId = env.Id;
        });
        var state = LocalState.Load(a.Root);
        state.ActiveEnvironmentId = envId;
        state.Set(envId, "token", secret, secret: true);
        state.Set(envId, "baseUrl", "http://" + marker);
        state.Save();
        var local = Path.Combine(a.Root, WorkspaceStore.LocalDir);
        foreach (var file in new[] { "session.json", "cookies.json", Path.Combine("responses", Guid.NewGuid().ToString(), "1.json") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, file))!);
            File.WriteAllText(Path.Combine(local, file), $"{{\"v\":\"{marker} {secret}\"}}");
        }
        a.Edit("One", r => r.Url = "{{baseUrl}}/one");
        Assert.True(a.Sync().Pushed);
        Assert.True(b.Sync().Pulled);

        using var bare = Bare(id);
        foreach (var commit in bare.Commits.QueryBy(new CommitFilter { IncludeReachableFrom = bare.Branches["main"] }))
            foreach (var (path, blob) in Blobs(commit.Tree))
            {
                Assert.False(path.StartsWith(WorkspaceStore.LocalDir, StringComparison.Ordinal), path);
                var text = blob.GetContentText();
                Assert.DoesNotContain(secret, text);
                Assert.DoesNotContain(marker, text);
            }
        Assert.False(Directory.Exists(Path.Combine(b.Root, WorkspaceStore.LocalDir)));
        Assert.Equal("", b.Store.Load().Environments[0].Variables.Single(v => v.Key == "token").Value);

        static IEnumerable<(string, Blob)> Blobs(Tree tree) => tree.SelectMany(e => e.Target switch
        {
            Tree t => Blobs(t),
            Blob blob => [(e.Path.Replace('\\', '/'), blob)],
            _ => [],
        });
    }

    [Fact]
    public async Task MirrorsMocksAndMonitors_SeeWhatWasPushed()
    {
        Guid collectionId = default, monitorId = default;
        var health = new Uri(server.BaseAddress, "health").ToString();
        var (a, b, id) = await PublishAndCloneAsync((store, w) =>
        {
            var col = store.CreateCollection(w, "Pets");
            var get = store.CreateRequest(col, "Get pet");
            get.Url = "{{baseUrl}}/pets/:id";
            get.Examples.Add(new ResponseExample { Name = "ok", Status = 200, Body = "v1" });
            store.Save(get);
            var check = store.CreateRequest(col, "Health");
            check.Url = health;
            check.Scripts.Test = "pf.test('up', () => pf.response.to.have.status(200));";
            store.Save(check);
            collectionId = col.Id;
            monitorId = store.CreateMonitor(w, "Up", col.Id).Id;
        });
        var mirrors = server.Services.GetRequiredService<WorkspaceMirrors>();
        await a.Api.SetMockSettingsAsync(id, collectionId, isPublic: true, enabled: true, Ct);
        using var http = server.CreateHttpClient();
        var mock = new Uri(a.Api.MockUrl(id, collectionId), "pets/1");

        Assert.Equal("v1", await http.GetStringAsync(mock, Ct));
        Assert.Equal(["Get pet", "Health"], (await mirrors.GetWorkspaceAsync(id, Ct))!.Collections[0].Requests.Select(r => r.Name).Order());

        b.Edit("Get pet", r => r.Examples[0].Body = "v2");
        b.Store.CreateRequest(b.Store.Load().Collections[0], "Added by B");
        Assert.True(b.Sync().Pushed);
        Assert.Equal("v2", await http.GetStringAsync(mock, Ct));
        Assert.Contains("Added by B", (await mirrors.GetWorkspaceAsync(id, Ct))!.Collections[0].Requests.Select(r => r.Name));
        var run = await a.Api.RunMonitorAsync(id, monitorId, Ct);
        Assert.Equal((1, 1), (run.TotalTests, run.PassedTests));
        Assert.Contains(run.Results, r => r.Name == "Added by B");
    }

    [Fact]
    public async Task ServerRestart_RealtimeReconnects_PushNotifies_OfflineCommitsSyncLater()
    {
        var database = $"restart_{Guid.NewGuid():N}";
        var host = server.StartServer(database);
        var baseAddress = host.ClientOptions.BaseAddress;
        try
        {
            async Task<PostFreeClient> NewUser()
            {
                var c = new PostFreeClient(new HttpClient { BaseAddress = baseAddress });
                var email = $"{Guid.NewGuid():N}@test.local";
                await c.RegisterAsync(email, ServerFixture.Password, Ct);
                await c.LoginAsync(email, ServerFixture.Password, Ct);
                return c;
            }
            var (a, b, id) = await PublishAndCloneAsync(SeedApi, NewUser);
            var (aId, bId) = ((await a.Api.MeAsync(Ct)).Id, (await b.Api.MeAsync(Ct)).Id);
            await using var rtA = new RealtimeClient(baseAddress, async () => await a.Api.GetAccessTokenAsync());
            await using var rtB = new RealtimeClient(baseAddress, async () => await b.Api.GetAccessTokenAsync());
            await rtA.StartAsync(Ct);
            await rtB.StartAsync(Ct);
            await rtB.JoinAsync(id, Ct);
            var aJoined = Next<PresenceDto>(h => rtB.PresenceChanged += h);
            await rtA.JoinAsync(id, Ct);
            Assert.Equal(aId, (await aJoined).UserId);

            // A pushes: B hears about it and pulls.
            var pushed = Next<PushedDto>(h => rtB.Pushed += h);
            a.Edit("One", r => r.Url = "http://a/1");
            Assert.True(a.Sync().Pushed);
            var notice = await pushed;
            Assert.Equal((id, aId, a.Git.History(max: 1)[0].Sha), (notice.WorkspaceId, notice.UserId, notice.Sha));
            Assert.True(b.Sync().Pulled);

            // Server down: A keeps committing locally; sync fails without losing anything.
            await host.DisposeAsync();
            a.Edit("One", r => r.Url = "http://a/offline-1");
            Assert.NotNull(a.Git.CommitAll("offline 1", a.Author));
            a.Edit("Two", r => r.Url = "http://a/offline-2");
            Assert.NotNull(a.Git.CommitAll("offline 2", a.Author));
            Assert.ThrowsAny<LibGit2SharpException>(() => a.Sync());
            Assert.Equal(["offline 2", "offline 1"], a.Git.History(max: 2).Select(c => c.Message));

            // Back on the same port: realtime reconnects and re-joins, the queued commits go out, B gets notified.
            // Both clients retry on the same schedule, so they re-join in either order: when A is first, B learns about A from
            // its own join's result (no presence event), hence checking the server's presence instead.
            host = server.StartServer(database, baseAddress.Port, null);
            var presence = host.Services.GetRequiredService<PresenceTracker>();
            await WaitUntil(() => presence.In(id).Select(p => p.UserId).ToHashSet().SetEquals([aId, bId]));
            pushed = Next<PushedDto>(h => rtB.Pushed += h);
            Assert.True(a.Sync().Pushed);
            await pushed;
            Assert.True(b.Sync().Pulled);
            Assert.Equal(("http://a/offline-1", "http://a/offline-2"), (b.Request("One").Url, b.Request("Two").Url));
            AssertSameFiles(a.Root, b.Root);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task LargeWorkspace_2000Requests_PushPullStatusAndConflictStayFast()
    {
        const int folders = 20, perFolder = 100;
        var sw = Stopwatch.StartNew();
        var timings = new List<string>();
        T Time<T>(string what, Func<T> step)
        {
            sw.Restart();
            var result = step();
            timings.Add($"{what}: {sw.ElapsedMilliseconds} ms");
            return result;
        }

        var apiA = await server.NewUserAsync();
        var ws = await apiA.CreateWorkspaceAsync("Large", Ct);
        var rootA = server.NewTempDir();
        var w = WorkspaceStore.Create(rootA, "Large");
        var store = new WorkspaceStore(rootA);
        Time("create 2,000 requests", () =>
        {
            store.WriteBatched(() =>
            {
                var col = store.CreateCollection(w, "Big");
                for (var f = 0; f < folders; f++)
                {
                    var folder = store.CreateFolder(col, $"Folder {f}");
                    for (var r = 0; r < perFolder; r++)
                    {
                        var req = store.CreateRequest(folder, $"Request {r}");
                        req.Url = $"https://api.example.com/{f}/{r}";
                        req.Body.Raw = new string('x', 500);
                        store.Save(req);
                    }
                }
            });
            return 0;
        });
        var gitA = Time("init + initial commit", () => GitSync.Init(rootA, new("A", "a@test.local")));
        gitA.SetRemote(apiA.GitUrl(ws.Id).ToString());
        var a = new Peer(apiA, rootA, "A");
        Assert.True(Time("publish (push)", a.Sync).Pushed);

        var apiB = await server.NewUserAsync();
        await apiB.RedeemInviteAsync((await apiA.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct)).Code, Ct);
        var rootB = Time("clone", () => GitSync.Clone(apiB.GitUrl(ws.Id).ToString(), server.NewTempDir(), () => ("postfree", apiB.AccessToken)).Root);
        var b = new Peer(apiB, rootB, "B");
        Assert.Null(Time("status (no-op commit)", () => b.Git.CommitAll("noop", b.Author)));
        Assert.False(Time("sync, nothing to do", b.Sync).Pulled);

        Edit(a.Root, "Folder 7", "Request 42", "http://a");
        Assert.True(Time("edit 1 + sync (push)", a.Sync).Pushed);
        Assert.True(Time("sync (pull 1 change)", b.Sync).Pulled);

        Edit(a.Root, "Folder 3", "Request 3", "http://a/3");
        Assert.True(a.Sync().Pushed);
        Edit(b.Root, "Folder 3", "Request 3", "http://b/3");
        var conflict = Time("sync with conflict (detect)", b.Sync);
        Assert.Single(conflict.Conflicts);
        b.Git.ResolveConflict(conflict.Conflicts[0], keepMine: true);
        Assert.True(Time("complete merge + push", () => b.Git.CompleteMerge(b.Author, b.Credentials)).Pushed);
        Assert.True(Time("sync (pull merge)", a.Sync).Pulled);
        AssertSameFiles(a.Root, b.Root);

        // A cold mirror (clone + checkout + load) is what a push used to wait for before its response.
        var cold = new WorkspaceMirrors(Microsoft.Extensions.Options.Options.Create(new StorageOptions
        {
            ReposPath = server.ReposPath, KeysPath = "unused", MirrorsPath = server.NewTempDir(),
        }));
        var mirrored = Time("cold mirror build", () => cold.GetWorkspaceAsync(ws.Id, Ct).GetAwaiter().GetResult())!;
        Assert.Equal(folders * perFolder, mirrored.Collections[0].Folders.Sum(f => f.Requests.Count));
        foreach (var t in timings) Log(t);

        static void Edit(string root, string folder, string name, string url)
        {
            var path = Path.Combine(root, "collections", "Big", folder, name + WorkspaceStore.RequestExt);
            var req = WorkspaceStore.ReadFile<RequestItem>(path)!;
            req.Url = url;
            req.Path = path;
            new WorkspaceStore(root).Save(req);
        }
    }

    static Task<T> Next<T>(Action<Action<T>> subscribe, Func<T, bool>? match = null)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(v => { if (match?.Invoke(v) != false) tcs.TrySetResult(v); });
        return tcs.Task.WaitAsync(Wait, Ct);
    }

    static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(100, Ct);
        }
    }
}
