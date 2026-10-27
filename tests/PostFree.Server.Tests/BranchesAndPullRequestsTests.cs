using System.Diagnostics;
using System.Net;
using LibGit2Sharp;
using PostFree.Core.Git;
using PostFree.Core.Server;

namespace PostFree.Server.Tests;

public sealed class BranchesAndPullRequestsTests(ServerFixture server)
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly Signature Sig = new("Test", "test@test.local", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Pushes_BranchOwnership_MainProtection_Tags_HubEvents()
    {
        var (owner, editor, ws) = await WorkspaceAsync();
        var editor2 = await server.NewUserAsync();
        await editor2.RedeemInviteAsync((await owner.CreateInviteAsync(ws, WorkspaceRole.Editor, Ct)).Code, Ct);
        var (ownerId, editorId) = ((await owner.MeAsync(Ct)).Id, (await editor.MeAsync(Ct)).Id);
        await using var rt = new RealtimeClient(server.BaseAddress, async () => await owner.GetAccessTokenAsync());
        await rt.StartAsync(Ct);
        await rt.JoinAsync(ws, Ct);

        var ownerDir = Clone(owner, ws);
        Commit(ownerDir, null, null, "a.txt", "1");
        var mainPushed = Next<PushedDto>(h => rt.Pushed += h);
        Assert.Null(Push(owner, ownerDir, "HEAD:refs/heads/main"));
        // Hub events can land after the push returns; this push's BranchesChanged comes before its Pushed, so none is left over.
        await mainPushed;

        // A new branch becomes its pusher's; the workspace hears about it.
        var changed = Next<BranchesChangedDto>(h => rt.BranchesChanged += h);
        var pushed = Next<PushedDto>(h => rt.Pushed += h, p => p.Branch == "feature/a");
        var editorDir = Clone(editor, ws);
        var featureSha = Commit(editorDir, "feature/a", "origin/main", "b.txt", "editor");
        Assert.Null(Push(editor, editorDir, "refs/heads/feature/a:refs/heads/feature/a"));
        Assert.Equal(editorId, (await changed).UserId);
        Assert.Equal((featureSha, editorId), ((await pushed).Sha, (await pushed).UserId));
        var branches = await owner.ListBranchesAsync(ws, Ct);
        Assert.Equal([("main", ownerId, true), ("feature/a", editorId, false)], branches.Select(b => (b.Name, b.OwnerId, b.IsDefault)));

        // Someone else can't move or delete it (the whole push is refused, other refs included); its owner can.
        var otherDir = Clone(editor2, ws);
        Commit(otherDir, "mine", "origin/feature/a", "c.txt", "other");
        Assert.Contains("belongs to someone else", Push(editor2, otherDir, "refs/heads/mine:refs/heads/feature/a"));
        Assert.Contains("belongs to someone else", Push(editor2, otherDir, ":refs/heads/feature/a"));
        Assert.Contains("belongs to someone else", Push(owner, ownerDir, ":refs/heads/feature/a")); // workspace owners too
        Assert.Null(Push(editor2, otherDir, "refs/heads/mine:refs/heads/other")); // own new branch is fine
        Assert.Equal(featureSha, GitSync.BareBranches(RepoPath(ws))["feature/a"]);

        // The owner may rewrite (force-push) and delete their own branch.
        using (var repo = new Repository(editorDir))
        {
            var tip = repo.Head.Tip;
            var rewritten = repo.ObjectDatabase.CreateCommit(Sig, Sig, "rewritten", tip.Tree, [.. tip.Parents], false);
            Assert.Null(Push(editor, editorDir, $"+{rewritten.Sha}:refs/heads/feature/a"));
            Assert.Equal(rewritten.Sha, GitSync.BareBranches(RepoPath(ws))["feature/a"]);
        }
        Assert.Null(Push(editor, editorDir, ":refs/heads/feature/a"));
        Assert.DoesNotContain(await owner.ListBranchesAsync(ws, Ct), b => b.Name == "feature/a");
        await editor2.DeleteBranchAsync(ws, "other", Ct); // and through the API
        Assert.DoesNotContain("other", GitSync.BareBranches(RepoPath(ws)).Keys);

        // Main: Editors push while pull requests aren't required; nobody deletes or rewrites it.
        Commit(editorDir, "main", "origin/main", "d.txt", "editor on main");
        Assert.Null(Push(editor, editorDir, "refs/heads/main:refs/heads/main"));
        Assert.Contains("can't be deleted", Push(owner, ownerDir, ":refs/heads/main"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<HttpRequestException>(() =>
            editor.UpdateWorkspaceSettingsAsync(ws, new(true), Ct))).StatusCode);
        Assert.True((await owner.UpdateWorkspaceSettingsAsync(ws, new(true), Ct)).RequirePullRequests);
        Assert.True((await editor.GetWorkspaceSettingsAsync(ws, Ct)).RequirePullRequests);
        Commit(editorDir, "main", null, "e.txt", "blocked");
        Assert.Contains("protected", Push(editor, editorDir, "refs/heads/main:refs/heads/main"));
        Assert.Contains("protected", GitCli(editor, editorDir, ws, "push", "-q", "{url}", "refs/heads/main:refs/heads/main")); // git shows the reason too
        // The app's sync surfaces the server's reason instead of retrying it as a non-fast-forward.
        var refused = Assert.Throws<GitPushRejectedException>(() => new GitSync(editorDir).Sync(new("E", "e@test.local"), () => ("postfree", editor.AccessToken)));
        Assert.Contains("protected", refused.Reason);
        Fetch(owner, ownerDir);
        Commit(ownerDir, "main2", "origin/main", "f.txt", "owner");
        Assert.Null(Push(owner, ownerDir, "refs/heads/main2:refs/heads/main"));

        // Tags: Owners only.
        using (var repo = new Repository(editorDir)) repo.ApplyTag("v-editor");
        Assert.Contains("tags", Push(editor, editorDir, "refs/tags/v-editor:refs/tags/v-editor"));
        using (var repo = new Repository(ownerDir)) repo.ApplyTag("v1");
        Assert.Null(Push(owner, ownerDir, "refs/tags/v1:refs/tags/v1"));
    }

    [Fact]
    public async Task PullRequests_CreateValidation_EditCloseReopen_Comments_MergePermission()
    {
        var (owner, editor, ws) = await WorkspaceAsync();
        var viewer = await server.NewUserAsync();
        await viewer.RedeemInviteAsync((await owner.CreateInviteAsync(ws, WorkspaceRole.Viewer, Ct)).Code, Ct);
        await editor.UpdateMeAsync("Eddie", Ct);
        await using var rt = new RealtimeClient(server.BaseAddress, async () => await owner.GetAccessTokenAsync());
        await rt.StartAsync(Ct);
        await rt.JoinAsync(ws, Ct);
        Seed(owner, editor, ws, "feature", "b.txt", "feature");

        CreatePullRequestRequest Req(string source, string target = "main") => new("Add b", "Why", source, target);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => viewer.CreatePullRequestAsync(ws, Req("feature"), Ct)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => editor.CreatePullRequestAsync(ws, Req("nope"), Ct)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => editor.CreatePullRequestAsync(ws, Req("main"), Ct)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusOf(() => editor.CreatePullRequestAsync(ws, Req("feature") with { Title = " " }, Ct)));

        var announced = Next<PullRequestDto>(h => rt.PullRequestChanged += h);
        var pr = await editor.CreatePullRequestAsync(ws, Req("feature"), Ct);
        Assert.Equal((1, "Eddie", PullRequestState.Open, "feature", "main"), (pr.Number, pr.AuthorName, pr.State, pr.SourceBranch, pr.TargetBranch));
        Assert.Equal(pr, await announced);
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => editor.CreatePullRequestAsync(ws, Req("feature"), Ct)));

        // Comments: any member.
        await viewer.AddPullRequestCommentAsync(ws, 1, "Looks good", Ct);
        await owner.AddPullRequestCommentAsync(ws, 1, "Agreed", Ct);
        Assert.Equal(["Looks good", "Agreed"], (await editor.ListPullRequestCommentsAsync(ws, 1, Ct)).Select(c => c.Body));
        Assert.Equal(2, (await viewer.GetPullRequestAsync(ws, 1, Ct)).CommentCount);

        // Title/description by the author only; close/reopen by the author or the target's owner.
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => owner.UpdatePullRequestAsync(ws, 1, new(Title: "Mine"), Ct)));
        Assert.Equal("Add b.txt", (await editor.UpdatePullRequestAsync(ws, 1, new(Title: "Add b.txt"), Ct)).Title);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => viewer.UpdatePullRequestAsync(ws, 1, new(State: PullRequestState.Closed), Ct)));
        Assert.Equal(PullRequestState.Closed, (await owner.UpdatePullRequestAsync(ws, 1, new(State: PullRequestState.Closed), Ct)).State);
        Assert.Empty(await owner.ListPullRequestsAsync(ws, PullRequestState.Open, Ct));
        var second = await editor.CreatePullRequestAsync(ws, Req("feature"), Ct); // closed ones don't block a new one
        Assert.Equal(2, second.Number);
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => editor.UpdatePullRequestAsync(ws, 1, new(State: PullRequestState.Open), Ct)));
        await editor.UpdatePullRequestAsync(ws, 2, new(State: PullRequestState.Closed), Ct);
        Assert.Equal(PullRequestState.Open, (await editor.UpdatePullRequestAsync(ws, 1, new(State: PullRequestState.Open), Ct)).State);
        Assert.Equal([2, 1], (await viewer.ListPullRequestsAsync(ws, ct: Ct)).Select(p => p.Number));

        // Only the target branch's owner merges: Owners for main, whoever pushed it for any other branch.
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => editor.MergePullRequestAsync(ws, 1, new(), Ct)));
        var back = await owner.CreatePullRequestAsync(ws, Req("main", "feature"), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, await StatusOf(() => owner.MergePullRequestAsync(ws, back.Number, new(), Ct)));
    }

    [Fact]
    public async Task Merge_ByTargetOwner_MovesTarget_DeletesOwnSource_ConflictsAre409()
    {
        var (owner, editor, ws) = await WorkspaceAsync();
        Seed(owner, editor, ws, "feature", "b.txt", "feature");
        var pr = await editor.CreatePullRequestAsync(ws, new("Add b", null, "feature", "main"), Ct);

        var merged = await owner.MergePullRequestAsync(ws, pr.Number, new(DeleteSourceBranch: true), Ct);
        var tips = GitSync.BareBranches(RepoPath(ws));
        Assert.Equal((PullRequestState.Merged, (await owner.MeAsync(Ct)).Id, tips["main"]), (merged.State, merged.MergedById, merged.MergeSha));
        Assert.Contains("feature", tips.Keys); // not the merger's branch: kept
        Assert.Equal(HttpStatusCode.Conflict, await StatusOf(() => owner.MergePullRequestAsync(ws, pr.Number, new(), Ct)));

        // The editor merges main into their own branch and deletes it; then two edits of one file conflict.
        var editorDir = Clone(editor, ws);
        Commit(editorDir, "mine", "origin/main", "a.txt", "editor's a");
        Assert.Null(Push(editor, editorDir, "refs/heads/mine:refs/heads/mine"));
        var ownerDir = Clone(owner, ws);
        Commit(ownerDir, "main", "origin/main", "a.txt", "owner's a");
        Assert.Null(Push(owner, ownerDir, "refs/heads/main:refs/heads/main"));
        var conflicting = await editor.CreatePullRequestAsync(ws, new("Edit a", null, "mine", "main"), Ct);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => owner.MergePullRequestAsync(ws, conflicting.Number, new(), Ct));
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Contains("a.txt", ex.Message);
        Assert.Equal(PullRequestState.Open, (await owner.GetPullRequestAsync(ws, conflicting.Number, Ct)).State);

        var cleanup = await editor.CreatePullRequestAsync(ws, new("Sync", null, "feature", "mine"), Ct);
        await editor.MergePullRequestAsync(ws, cleanup.Number, new(MergeStrategy.Squash, DeleteSourceBranch: true), Ct);
        Assert.DoesNotContain("feature", GitSync.BareBranches(RepoPath(ws)).Keys); // the editor owns feature: deleted
    }

    // Helpers

    async Task<(PostFreeClient Owner, PostFreeClient Editor, Guid Workspace)> WorkspaceAsync()
    {
        var owner = await server.NewUserAsync();
        var editor = await server.NewUserAsync();
        var ws = await owner.CreateWorkspaceAsync("Branches", Ct);
        await editor.RedeemInviteAsync((await owner.CreateInviteAsync(ws.Id, WorkspaceRole.Editor, Ct)).Code, Ct);
        return (owner, editor, ws.Id);
    }

    /// <summary>Owner pushes main with a.txt; the editor pushes <paramref name="branch"/> adding <paramref name="file"/>.</summary>
    void Seed(PostFreeClient owner, PostFreeClient editor, Guid ws, string branch, string file, string content)
    {
        var ownerDir = Clone(owner, ws);
        Commit(ownerDir, null, null, "a.txt", "a");
        Assert.Null(Push(owner, ownerDir, "HEAD:refs/heads/main"));
        var editorDir = Clone(editor, ws);
        Commit(editorDir, branch, "origin/main", file, content);
        Assert.Null(Push(editor, editorDir, $"refs/heads/{branch}:refs/heads/{branch}"));
    }

    string RepoPath(Guid ws) => Path.Combine(server.ReposPath, $"{ws}.git");

    static UsernamePasswordCredentials Creds(PostFreeClient c) => new() { Username = "postfree", Password = c.AccessToken };

    string Clone(PostFreeClient user, Guid ws)
    {
        var dir = server.NewTempDir();
        Repository.Clone(user.GitUrl(ws).ToString(), dir, new CloneOptions { FetchOptions = { CredentialsProvider = (_, _, _) => Creds(user) } });
        return dir;
    }

    static void Fetch(PostFreeClient user, string dir)
    {
        using var repo = new Repository(dir);
        Commands.Fetch(repo, "origin", [], new FetchOptions { CredentialsProvider = (_, _, _) => Creds(user) }, null);
    }

    /// <summary>Commits <paramref name="file"/> on <paramref name="branch"/> (null: HEAD), first moved to <paramref name="from"/> if given.</summary>
    static string Commit(string dir, string? branch, string? from, string file, string content)
    {
        using var repo = new Repository(dir);
        if (branch is not null)
        {
            if (repo.Branches[branch] is null) repo.CreateBranch(branch, repo.Branches[from].Tip);
            else if (from is not null) repo.Refs.UpdateTarget(repo.Refs[$"refs/heads/{branch}"], repo.Branches[from].Tip.Id);
            Commands.Checkout(repo, repo.Branches[branch], new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
        }
        File.WriteAllText(Path.Combine(dir, file), content);
        Commands.Stage(repo, file);
        return repo.Commit($"Edit {file}", Sig, Sig).Sha;
    }

    /// <summary>Null on success, else the rejection (per-ref report-status message or transport error).</summary>
    static string? Push(PostFreeClient user, string dir, string refspec)
    {
        string? error = null;
        using var repo = new Repository(dir);
        try
        {
            repo.Network.Push(repo.Network.Remotes["origin"], refspec,
                new PushOptions { CredentialsProvider = (_, _, _) => Creds(user), OnPushStatusError = e => error = e.Message });
        }
        catch (LibGit2SharpException ex) { error = ex.Message; }
        return error;
    }

    /// <summary>Runs the git CLI in <paramref name="dir"/> ("{url}" = the authenticated remote URL); returns stderr.</summary>
    string GitCli(PostFreeClient user, string dir, Guid ws, params string[] args)
    {
        var url = new UriBuilder(user.GitUrl(ws)) { UserName = "postfree", Password = user.AccessToken }.Uri.ToString();
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a.Replace("{url}", url));
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return err;
    }

    static async Task<HttpStatusCode?> StatusOf(Func<Task> call) => (await Assert.ThrowsAsync<HttpRequestException>(call)).StatusCode;

    static Task<T> Next<T>(Action<Action<T>> subscribe, Func<T, bool>? match = null)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(v => { if (match?.Invoke(v) ?? true) tcs.TrySetResult(v); });
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
