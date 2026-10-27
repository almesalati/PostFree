using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;

namespace PostFree.Core.Git;

/// <summary>
/// Pull requests of a workspace with no server: JSON under <c>.postfree/pulls/</c> (local, never committed), authored by the
/// local git identity. Same DTOs as the server's, so the app shows both through one view-model. Uploaded when the workspace is published.
/// One file per pull request, <c>&lt;number&gt;.json</c>, holding it and its comments.
/// </summary>
public sealed class LocalPullRequests(string workspaceRoot)
{
    public string Folder { get; } = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "pulls");

    sealed record PullFile(PullRequestDto Pull, List<PullRequestCommentDto> Comments);

    // NOTE: one lock for every workspace in the process; per-folder locks if many workspaces ever write pull requests at once.
    static readonly Lock Gate = new();

    public IReadOnlyList<PullRequestDto> List(PullRequestState? state = null)
    {
        lock (Gate)
        {
            if (!Directory.Exists(Folder)) return [];
            return [.. Directory.EnumerateFiles(Folder, "*.json").Select(Read).OfType<PullFile>().Select(f => f.Pull)
                .Where(p => state is null || p.State == state).OrderByDescending(p => p.Number)];
        }
    }

    public PullRequestDto? Get(int number)
    {
        lock (Gate) return Read(PathOf(number))?.Pull;
    }

    public PullRequestDto Create(CreatePullRequestRequest request, GitAuthor author)
    {
        if (string.IsNullOrWhiteSpace(request.Title)) throw new ArgumentException("A pull request needs a title.", nameof(request));
        if (request.SourceBranch == request.TargetBranch) throw new ArgumentException("Source and target branch must differ.", nameof(request));
        lock (Gate)
        {
            Directory.CreateDirectory(Folder);
            var number = 1 + Directory.EnumerateFiles(Folder, "*.json")
                .Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f), out var n) ? n : 0).DefaultIfEmpty().Max();
            var now = DateTimeOffset.UtcNow;
            var pull = new PullRequestDto(WorkspaceId(), number, request.Title.Trim(), request.Description, request.SourceBranch,
                request.TargetBranch, author.Email, author.Name, PullRequestState.Open, now, now);
            Write(new(pull, []));
            return pull;
        }
    }

    public PullRequestDto Update(int number, UpdatePullRequestRequest request)
    {
        if (request.State == PullRequestState.Merged) throw new ArgumentException("Merge with MarkMerged.", nameof(request));
        return Change(number, f =>
        {
            if (f.Pull.State == PullRequestState.Merged && request.State is not null)
                throw new InvalidOperationException("A merged pull request can't be closed or reopened.");
            return f with
            {
                Pull = f.Pull with
                {
                    Title = string.IsNullOrWhiteSpace(request.Title) ? f.Pull.Title : request.Title.Trim(),
                    Description = request.Description ?? f.Pull.Description,
                    State = request.State ?? f.Pull.State,
                },
            };
        }).Pull;
    }

    public IReadOnlyList<PullRequestCommentDto> Comments(int number)
    {
        lock (Gate) return Read(PathOf(number))?.Comments ?? [];
    }

    public PullRequestCommentDto AddComment(int number, string body, GitAuthor author)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new ArgumentException("Empty comment.", nameof(body));
        var comment = new PullRequestCommentDto(Guid.NewGuid(), number, author.Email, author.Name, body, DateTimeOffset.UtcNow);
        Change(number, f => f with
        {
            Pull = f.Pull with { CommentCount = f.Comments.Count + 1 },
            Comments = [.. f.Comments, comment],
        });
        return comment;
    }

    /// <summary>Records a merge done with <see cref="GitSync.MergeBranch"/>.</summary>
    public PullRequestDto MarkMerged(int number, string mergeSha, GitAuthor by) => Change(number, f =>
    {
        if (f.Pull.State != PullRequestState.Open) throw new InvalidOperationException($"Pull request #{number} is not open.");
        return f with
        {
            Pull = f.Pull with
            {
                State = PullRequestState.Merged, MergedById = by.Email, MergedByName = by.Name, MergedAt = DateTimeOffset.UtcNow,
                MergeSha = mergeSha,
            },
        };
    }).Pull;

    PullFile Change(int number, Func<PullFile, PullFile> change)
    {
        lock (Gate)
        {
            var file = Read(PathOf(number)) ?? throw new KeyNotFoundException($"No pull request #{number}.");
            var changed = change(file);
            changed = changed with { Pull = changed.Pull with { UpdatedAt = DateTimeOffset.UtcNow } };
            Write(changed);
            return changed;
        }
    }

    string PathOf(int number) => Path.Combine(Folder, number + ".json");

    static PullFile? Read(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<PullFile>(File.ReadAllBytes(path), WorkspaceStore.Json) : null;

    void Write(PullFile file) =>
        WorkspaceStore.WriteAtomic(PathOf(file.Pull.Number), [.. JsonSerializer.SerializeToUtf8Bytes(file, WorkspaceStore.Json), (byte)'\n']);

    Guid WorkspaceId() =>
        WorkspaceStore.ReadFile<WorkspaceInfo>(Path.Combine(workspaceRoot, WorkspaceStore.WorkspaceFile))?.Id ?? Guid.Empty;
}
