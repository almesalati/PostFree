using System.Net;
using LibGit2Sharp;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class GitTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static UsernamePasswordCredentials Creds(PostFreeClient c) => new() { Username = "postfree", Password = c.AccessToken };

    string Clone(PostFreeClient user, Guid workspaceId)
    {
        var dir = server.NewTempDir();
        Repository.Clone(user.GitUrl(workspaceId).ToString(), dir, new CloneOptions { FetchOptions = { CredentialsProvider = (_, _, _) => Creds(user) } });
        return dir;
    }

    static void CommitAndPush(PostFreeClient user, string workdir, string file, string content)
    {
        using var repo = new Repository(workdir);
        File.WriteAllText(Path.Combine(workdir, file), content);
        Commands.Stage(repo, file);
        var sig = new Signature("Test", "test@test.local", DateTimeOffset.UtcNow);
        repo.Commit($"Add {file}", sig, sig);
        repo.Network.Push(repo.Network.Remotes["origin"], $"{repo.Head.CanonicalName}:refs/heads/main", new PushOptions
        {
            CredentialsProvider = (_, _, _) => Creds(user),
            OnPushStatusError = e => throw new InvalidOperationException($"Push rejected: {e.Message}"),
        });
    }

    [Fact]
    public async Task Members_CloneAndPush_ViewerCannotPush()
    {
        var owner = await server.NewUserAsync();
        var editor = await server.NewUserAsync();
        var viewer = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Git", Ct);
        await editor.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct)).Code, Ct);
        await viewer.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Viewer, Ct)).Code, Ct);

        // Owner clones the empty repo, commits, pushes.
        CommitAndPush(owner, Clone(owner, ws.Id), "workspace.json", "{\"name\":\"Git\"}\n");

        // Editor clones, sees it, and can push too.
        var editorDir = Clone(editor, ws.Id);
        Assert.Equal("{\"name\":\"Git\"}\n", File.ReadAllText(Path.Combine(editorDir, "workspace.json")).ReplaceLineEndings("\n")); // tolerate core.autocrlf
        CommitAndPush(editor, editorDir, "editor.txt", "hi\n");

        // Viewer can fetch but not push.
        var viewerDir = Clone(viewer, ws.Id);
        Assert.True(File.Exists(Path.Combine(viewerDir, "editor.txt")));
        var ex = Assert.ThrowsAny<LibGit2SharpException>(() => CommitAndPush(viewer, viewerDir, "viewer.txt", "nope\n"));
        Assert.Contains("403", ex.Message);

        // Gzipped request bodies (git does this for large negotiations) are inflated before reaching http-backend.
        using var http = server.CreateHttpClient();
        var gz = new MemoryStream();
        await using (var zip = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zip.Write("0014command=ls-refs\n0000"u8);
        var req = Basic($"git/{ws.Id}.git/git-upload-pack", viewer.AccessToken, HttpMethod.Post);
        req.Headers.Add("Git-Protocol", "version=2");
        req.Content = new ByteArrayContent(gz.ToArray()) { Headers = { ContentEncoding = { "gzip" } } };
        req.Content.Headers.ContentType = new("application/x-git-upload-pack-request");
        using var lsRefs = await http.SendAsync(req, Ct);
        Assert.Contains("refs/heads/main", await lsRefs.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task NoOrBadCredentials_Get401WithBasicChallenge_NonMemberGets404()
    {
        var owner = await server.NewUserAsync();
        var stranger = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Locked", Ct);
        using var http = server.CreateHttpClient();
        var url = $"git/{ws.Id}.git/info/refs?service=git-upload-pack";

        using var anonymous = await http.GetAsync(url, Ct);
        using var bad = await http.SendAsync(Basic(url, "not-a-token"), Ct);
        using var tampered = await http.SendAsync(Basic(url, owner.AccessToken + "x"), Ct);
        using var foreign = await http.SendAsync(Basic(url, stranger.AccessToken), Ct);
        using var ok = await http.SendAsync(Basic(url, owner.AccessToken), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("Basic realm=\"PostFree\"", anonymous.Headers.WwwAuthenticate.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("application/x-git-upload-pack-advertisement", ok.Content.Headers.ContentType?.MediaType);
    }

    static HttpRequestMessage Basic(string url, string token, HttpMethod? method = null) => new(method ?? HttpMethod.Get, url)
    {
        Headers = { Authorization = new("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("u:" + token))) },
    };
}
