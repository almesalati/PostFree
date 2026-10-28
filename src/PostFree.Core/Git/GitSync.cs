using LibGit2Sharp;
using PostFree.Core.Storage;

namespace PostFree.Core.Git;

public sealed record GitAuthor(string Name, string Email);

public sealed record GitCommitInfo(string Sha, string Message, string Author, DateTimeOffset When);

/// <summary>Conflicts non-empty: the repo is left mid-merge; call ResolveConflict per path then CompleteMerge (or AbortMerge).</summary>
public sealed record SyncResult(IReadOnlyList<string> Conflicts, bool Pulled, bool Pushed)
{
    public bool HasConflicts => Conflicts.Count > 0;
}

/// <summary>
/// The remote refused the credentials: an expired or revoked sign-in, or a wrong password. Derives from
/// <see cref="LibGit2SharpException"/> so existing handlers still catch it; they now show a readable message instead of
/// libgit2's "too many redirects or authentication replays".
/// </summary>
public sealed class GitAuthenticationException(Exception inner)
    : LibGit2SharpException("The server didn't accept your sign-in (it expired or was revoked). Sign in again to sync.", inner);

/// <summary>The server refused a ref update for a policy reason (another member's branch, main requires pull requests…);
/// <see cref="Exception.Message"/> carries the server's explanation.</summary>
public sealed class GitPushRejectedException(string reason)
    : LibGit2SharpException("The server refused the push: " + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>Returns (user, password) for the remote; the PostFree server takes the access token as the password.</summary>
public delegate (string User, string Password) GitCredentials();

/// <summary>
/// All git access for a workspace. Each call opens the repo briefly (no long-lived handles/locks).
/// Paths are workspace-relative; either slash works.
/// </summary>
public sealed partial class GitSync(string root)
{
    const string Origin = "origin";

    public string Root { get; } = Path.GetFullPath(root);

    public static bool IsRepo(string root) => Repository.IsValid(root);

    /// <summary>user.name and user.email from the user's git config (global, XDG, system; no repo's), "" where unset.</summary>
    public static GitAuthor ConfiguredAuthor()
    {
        try
        {
            using var config = Configuration.BuildFrom(null);
            return new(config.Get<string>("user.name")?.Value ?? "", config.Get<string>("user.email")?.Value ?? "");
        }
        catch (LibGit2SharpException) { return new("", ""); } // unreadable config: same as unset
    }

    /// <summary>Creates the repo and an initial commit of everything present. No-op if already a repo.</summary>
    /// <remarks>
    /// Staged on several handles at once (<see cref="ParallelIndex"/>), with blob ids hashed up front and every object kept in memory,
    /// then written as one pack: as loose objects the first commit is one new file per object, each scanned by real-time antivirus.
    /// 2,000 requests: ~9.5 s → see PerfTests.Git_init_commit_and_clone_2000.
    /// </remarks>
    public static GitSync Init(string root, GitAuthor author)
    {
        var git = new GitSync(root);
        if (IsRepo(git.Root)) return git;
        Repository.Init(git.Root);
        List<string> files;
        using (var repo = new Repository(git.Root))
        {
            repo.Refs.UpdateTarget("HEAD", "refs/heads/main"); // server repos use main
            Configure(repo);
            files = [.. repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true, RecurseUntrackedDirs = true })
                .Where(e => e.State == FileStatus.NewInWorkdir).Select(e => e.FilePath)];
        }
        var objects = new MemoryObjects();
        objects.AddBlobs(files.Select(f => Path.Combine(git.Root, f)));
        ParallelIndex.Run(git.Root, files, objects, (repo, share) => { foreach (var file in share) repo.Index.Add(file); });
        using (var repo = new Repository(git.Root))
        {
            repo.ObjectDatabase.AddBackend(objects, priority: 10);
            Commands.Stage(repo, "*"); // anything the list missed; otherwise a stat check per file
            var sig = Sig(author);
            var commit = repo.Commit("Initial commit", sig, sig, new CommitOptions { AllowEmptyCommit = true });
            repo.ObjectDatabase.Pack(new PackBuilderOptions(Path.Combine(repo.Info.Path, "objects", "pack")), pack => pack.AddRecursively(commit));
            PersistTreeCache(repo);
        }
        return git;
    }

    /// <remarks>
    /// Plain files are written out and indexed on several handles at once (<see cref="ParallelIndex"/>); the final checkout then
    /// only fills in what's left. A tree with .gitattributes, executables or links is checked out by libgit2 alone, as it filters them.
    /// </remarks>
    public static GitSync Clone(string url, string path, GitCredentials? credentials = null)
    {
        // No checkout during the clone: the repo config has to be in place first (see Configure).
        var options = new CloneOptions { Checkout = false };
        options.FetchOptions.CredentialsProvider = Provider(credentials);
        Remote(() => Repository.Clone(url, path, options));
        string tip;
        Dictionary<string, ObjectId>? files;
        using (var repo = new Repository(path))
        {
            Configure(repo);
            if (repo.Head.Tip is null)
            {
                repo.Refs.UpdateTarget("HEAD", "refs/heads/main"); // empty remote: first commit goes to main
                return new GitSync(path);
            }
            tip = repo.Head.Tip.Sha;
            files = [];
            if (!PlainFiles(repo.Head.Tip.Tree, files)) files = null;
        }
        if (files is not null)
            ParallelIndex.Run(path, [.. files.Keys], null, (repo, share) =>
            {
                foreach (var file in share)
                {
                    var full = Path.Combine(path, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    using (var content = repo.Lookup<Blob>(files[file]).GetContentStream())
                    using (var target = File.Create(full)) content.CopyTo(target);
                    repo.Index.Add(file);
                }
            });
        using (var repo = new Repository(path))
            repo.CheckoutPaths(tip, ["*"], new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
        return new GitSync(path);
    }

    /// <summary>Collects the tree's files by path; false if it has anything checkout would not write as the plain blob bytes.</summary>
    static bool PlainFiles(Tree tree, Dictionary<string, ObjectId> into)
    {
        foreach (var entry in tree)
        {
            if (entry.Name == ".gitattributes") return false;
            if (entry.Mode == Mode.Directory) { if (!PlainFiles((Tree)entry.Target, into)) return false; }
            else if (entry.Mode == Mode.NonExecutableFile) into[Rel(entry.Path)] = entry.Target.Id;
            else return false;
        }
        return true;
    }

    /// <summary>Stages everything and commits; null (no commit) when nothing changed or a merge is in progress.</summary>
    public string? CommitAll(string message, GitAuthor author)
    {
        using var repo = Open();
        // Never auto-commit over an unfinished merge: staging would bake conflict markers in.
        if (repo.Info.CurrentOperation != CurrentOperation.None) return null;
        ExcludeLocalState(repo);
        // Stage("*") measured faster than RetrieveStatus + staging only the changed paths.
        Commands.Stage(repo, "*");
        var sig = Sig(author);
        try { return repo.Commit(message, sig, sig).Sha; }
        catch (EmptyCommitException) { return null; } // nothing changed
        finally { PersistTreeCache(repo); }
    }

    /// <summary>How many files differ from the last commit (new, modified, deleted; a new folder counts its files), local state excluded.</summary>
    public int ChangedFileCount()
    {
        using var repo = Open();
        return repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true, RecurseUntrackedDirs = true })
            .Count(e => e.State is not (FileStatus.Unaltered or FileStatus.Ignored));
    }

    /// <summary>
    /// Brings <paramref name="relativePaths"/> back to the last commit: a file there is rewritten from it, a new one is deleted (with
    /// the folders it leaves empty). Not undoable: the discarded content was never committed.
    /// </summary>
    public void Discard(IEnumerable<string> relativePaths)
    {
        using var repo = Open();
        var head = repo.Head.Tip;
        foreach (var path in relativePaths.Select(Rel).Distinct())
        {
            var full = Full(path);
            if (head?[path]?.Target is Blob blob)
            {
                WriteBlob(blob, full);
                repo.Index.Add(path);
                continue;
            }
            if (File.Exists(full)) File.Delete(full);
            if (repo.Index[path] is not null) repo.Index.Remove(path);
            for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > Root.Length && Directory.Exists(dir)
                 && !Directory.EnumerateFileSystemEntries(dir).Any(); dir = Path.GetDirectoryName(dir))
                Directory.Delete(dir);
        }
        repo.Index.Write();
    }

    /// <summary>Commit computes the index's tree cache but libgit2 keeps it in memory only. Writing the index saves it,
    /// so the next commit rebuilds just the changed directories instead of every tree (~300 ms → ~40 ms at 5,000 files).</summary>
    static void PersistTreeCache(Repository repo) => repo.Index.Write();

    /// <summary>
    /// Repo-local settings every PostFree repo needs. core.autocrlf off: workspace files are LF on every OS and the bytes on disk
    /// must be the committed bytes (Git for Windows' system config turns autocrlf on, and libgit2 reads it).
    /// NOTE: only repos created by Init/Clone get it; an older clone already checked out with CRLF keeps its config
    /// (switching it there would commit every file as CRLF). Re-clone such a workspace to fix it.
    /// </summary>
    static void Configure(Repository repo)
    {
        repo.Config.Set("core.autocrlf", false);
        ExcludeLocalState(repo);
    }

    /// <summary>Local state (secrets, drafts, history, cookies) must never be staged, whatever the committed .gitignore says.</summary>
    static void ExcludeLocalState(Repository repo)
    {
        const string rule = WorkspaceStore.LocalDir + "/";
        var exclude = Path.Combine(repo.Info.Path, "info", "exclude");
        if (File.Exists(exclude) && File.ReadLines(exclude).Any(l => l.Trim() == rule)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        var text = File.Exists(exclude) ? File.ReadAllText(exclude) : "";
        File.WriteAllText(exclude, text + (text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + rule + "\n");
    }

    /// <summary>Newest first. With a path, only commits touching it (following renames).</summary>
    public IReadOnlyList<GitCommitInfo> History(string? relativePath = null, int max = 100)
    {
        using var repo = Open();
        if (repo.Head.Tip is null) return [];
        var filter = new CommitFilter { SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time };
        var commits = relativePath is null
            ? repo.Commits.QueryBy(filter)
            : repo.Commits.QueryBy(Rel(relativePath), filter).Select(e => e.Commit);
        return [.. commits.Take(max).Select(c => new GitCommitInfo(c.Sha, c.Message.TrimEnd(), c.Author.Name, c.Author.When))];
    }

    /// <summary>File content at a commit; null if the file did not exist there.</summary>
    public string? FileAt(string sha, string relativePath)
    {
        using var repo = Open();
        return BlobAt(repo, sha, relativePath)?.GetContentText();
    }

    /// <summary>Overwrites the working file with its version at <paramref name="sha"/> (not committed).</summary>
    public void Restore(string sha, string relativePath)
    {
        using var repo = Open();
        var blob = BlobAt(repo, sha, relativePath)
            ?? throw new FileNotFoundException($"{relativePath} does not exist at {sha}.");
        WriteBlob(blob, Full(relativePath));
    }

    public bool HasRemote
    {
        get { using var repo = Open(); return repo.Network.Remotes[Origin] is not null; }
    }

    /// <summary>Sets origin and makes it the upstream of the current branch.</summary>
    public void SetRemote(string url)
    {
        using var repo = Open();
        if (repo.Network.Remotes[Origin] is null) repo.Network.Remotes.Add(Origin, url);
        else repo.Network.Remotes.Update(Origin, r => r.Url = url);
        SetUpstream(repo);
    }

    public Task<SyncResult> SyncAsync(GitAuthor author, GitCredentials? credentials = null, CancellationToken ct = default) =>
        Task.Run(() => Sync(author, credentials), ct);

    /// <summary>Commits pending changes (unless <paramref name="commitPending"/> is false: the caller commits), fetches + merges
    /// origin, pushes. Stops (mid-merge) on conflicts.</summary>
    public SyncResult Sync(GitAuthor author, GitCredentials? credentials = null, bool commitPending = true)
    {
        if (!HasRemote) throw new InvalidOperationException("No remote configured.");
        using (var repo = Open())
            if (repo.Info.CurrentOperation == CurrentOperation.Merge)
                return CompleteMerge(author, credentials);
        if (commitPending) CommitAll("Local changes", author);

        var pulled = false;
        for (var attempt = 0; ; attempt++)
        {
            using var repo = Open();
            var merge = FetchAndMerge(repo, author, credentials);
            if (merge.Conflicts.Count > 0) return merge with { Pulled = pulled };
            pulled |= merge.Pulled;
            var remote = RemoteBranch(repo);
            if (remote?.Tip == repo.Head.Tip) return new([], pulled, false);
            // Non-fast-forward means someone pushed between our fetch and push: merge again, retry once.
            if (TryPush(repo, credentials)) return new([], pulled, true);
            if (attempt == 1) throw new InvalidOperationException("Push rejected twice (non-fast-forward).");
        }
    }

    /// <summary>Paths still in conflict (empty when not merging).</summary>
    public IReadOnlyList<string> Conflicts()
    {
        using var repo = Open();
        return ConflictPaths(repo);
    }

    /// <summary>Takes our (keepMine) or their version of a conflicted file, deleting it if that side deleted it.</summary>
    public void ResolveConflict(string relativePath, bool keepMine)
    {
        using var repo = Open();
        var path = Rel(relativePath);
        var conflict = repo.Index.Conflicts[path] ?? throw new InvalidOperationException($"{path} is not in conflict.");
        var side = keepMine ? conflict.Ours : conflict.Theirs;
        var full = Full(path);
        if (side is null) { File.Delete(full); repo.Index.Remove(path); }
        else { WriteBlob(repo.Lookup<Blob>(side.Id), full); repo.Index.Add(path); }
        repo.Index.Write();
    }

    /// <summary>Manual merge: writes <paramref name="mergedContent"/> (both sides via <see cref="FileAt"/> with HEAD / MERGE_HEAD) and marks the file resolved.</summary>
    public void ResolveConflict(string relativePath, string mergedContent)
    {
        using var repo = Open();
        var path = Rel(relativePath);
        if (repo.Index.Conflicts[path] is null) throw new InvalidOperationException($"{path} is not in conflict.");
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, mergedContent);
        repo.Index.Add(path);
        repo.Index.Write();
    }

    /// <summary>Commits the merge and pushes. Returns the remaining conflicts instead if any are unresolved.</summary>
    public SyncResult CompleteMerge(GitAuthor author, GitCredentials? credentials = null)
    {
        using (var repo = Open())
        {
            if (ConflictPaths(repo) is { Count: > 0 } left) return new(left, false, false);
            if (repo.Info.CurrentOperation == CurrentOperation.Merge)
            {
                Commands.Stage(repo, "*");
                var sig = Sig(author);
                repo.Commit("Merge remote changes", sig, sig, new CommitOptions { AllowEmptyCommit = true });
                PersistTreeCache(repo);
            }
        }
        return Sync(author, credentials) with { Pulled = true };
    }

    /// <summary>Drops the in-progress merge and returns to the last local commit.</summary>
    public void AbortMerge()
    {
        using var repo = Open();
        repo.Reset(ResetMode.Hard, repo.Head.Tip);
    }

    // ---- internals ----

    Repository Open() => new(Root);

    SyncResult FetchAndMerge(Repository repo, GitAuthor author, GitCredentials? credentials)
    {
        var fetch = new FetchOptions { CredentialsProvider = Provider(credentials) };
        Remote(() => Commands.Fetch(repo, Origin, [], fetch, null));
        var remote = RemoteBranch(repo);
        if (remote?.Tip is null) return new([], false, false); // empty remote / branch not published yet
        var result = repo.Merge(remote.Tip, Sig(author), new MergeOptions
        {
            FastForwardStrategy = FastForwardStrategy.Default,
            FileConflictStrategy = CheckoutFileConflictStrategy.Normal,
            CommitOnSuccess = true,
        });
        return result.Status switch
        {
            MergeStatus.Conflicts => new(ConflictPaths(repo), false, false),
            MergeStatus.UpToDate => new([], false, false),
            _ => new([], true, false),
        };
    }

    static bool TryPush(Repository repo, GitCredentials? credentials)
    {
        string? rejected = null;
        var options = new PushOptions
        {
            CredentialsProvider = Provider(credentials),
            OnPushStatusError = e => rejected = e.Message,
        };
        try
        {
            Remote(() => repo.Network.Push(repo.Network.Remotes[Origin], $"{repo.Head.CanonicalName}:{repo.Head.CanonicalName}", options));
        }
        catch (NonFastForwardException) { return false; }
        if (rejected is not null)
        {
            // Someone pushed in between: merge again and retry. Anything else is a rule the server enforces; retrying can't help.
            if (rejected.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase) || rejected.Contains("fetch first", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new GitPushRejectedException(rejected);
        }
        SetUpstream(repo);
        return true;
    }

    static void SetUpstream(Repository repo)
    {
        if (repo.Head.Tip is null) return; // unborn branch: nothing to track yet
        repo.Branches.Update(repo.Head, b => b.Remote = Origin, b => b.UpstreamBranch = repo.Head.CanonicalName);
    }

    static Branch? RemoteBranch(Repository repo) => repo.Branches[$"{Origin}/{repo.Head.FriendlyName}"];

    static IReadOnlyList<string> ConflictPaths(Repository repo) =>
        [.. repo.Index.Conflicts.Select(c => (c.Ours ?? c.Theirs ?? c.Ancestor).Path.Replace('\\', '/')).Distinct()];

    static Blob? BlobAt(Repository repo, string sha, string relativePath) =>
        repo.Lookup<Commit>(sha)?[Rel(relativePath)]?.Target as Blob;

    static void WriteBlob(Blob blob, string fullPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var src = blob.GetContentStream();
        using var dst = File.Create(fullPath);
        src.CopyTo(dst);
    }

    string Full(string relativePath) => Path.Combine(Root, Rel(relativePath));

    static string Rel(string path) => path.Replace('\\', '/').TrimStart('/');

    /// <summary>Runs a network operation (clone, fetch, push), turning a refused sign-in into <see cref="GitAuthenticationException"/>.
    /// libgit2 retries rejected credentials and then reports "too many redirects or authentication replays" (or a bare 401).</summary>
    internal static void Remote(Action op)
    {
        try { op(); }
        catch (LibGit2SharpException ex) when (ex is not GitAuthenticationException && IsAuthFailure(ex.Message))
        {
            throw new GitAuthenticationException(ex);
        }
    }

    static bool IsAuthFailure(string message) =>
        message.Contains("authentication replays", StringComparison.OrdinalIgnoreCase)
        || message.Contains("401", StringComparison.Ordinal)
        || message.Contains("authentication required", StringComparison.OrdinalIgnoreCase)
        || message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);

    static Signature Sig(GitAuthor a) => new(a.Name, a.Email, DateTimeOffset.Now);

    static LibGit2Sharp.Handlers.CredentialsHandler? Provider(GitCredentials? credentials) =>
        credentials is null ? null : (_, _, _) =>
        {
            var (user, password) = credentials();
            return new UsernamePasswordCredentials { Username = user, Password = password };
        };
}
