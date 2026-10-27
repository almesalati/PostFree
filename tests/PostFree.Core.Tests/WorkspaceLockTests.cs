using PostFree.Core.Git;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class WorkspaceLockTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-lock-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); // git objects
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Second_open_is_refused_until_the_first_is_released()
    {
        var first = WorkspaceLock.TryAcquire(_root);
        Assert.NotNull(first);
        Assert.Null(WorkspaceLock.TryAcquire(_root));
        first.Dispose();
        using var again = WorkspaceLock.TryAcquire(_root);
        Assert.NotNull(again);
    }

    [Fact]
    public void Held_lock_never_reaches_git_even_without_a_root_gitignore()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "workspace.json"), "{}\n");
        using var held = WorkspaceLock.TryAcquire(_root);

        GitSync.Init(_root, new("A", "a@example.com")); // stages everything: would fail reading the held file if it weren't ignored

        using var repo = new LibGit2Sharp.Repository(_root);
        Assert.Equal(["workspace.json"], repo.Head.Tip.Tree.Select(e => e.Path));
    }
}
