using LibGit2Sharp;

namespace PostFree.Core.Git;

// Ref reads and deletes on the server's bare repositories.
public sealed partial class GitSync
{
    /// <summary>Branch name to tip sha of a (bare) repository; empty while nothing has been pushed.</summary>
    public static Dictionary<string, string> BareBranches(string repoPath)
    {
        using var repo = new Repository(repoPath);
        return repo.Branches.Where(b => !b.IsRemote && b.Tip is not null).ToDictionary(b => b.FriendlyName, b => b.Tip.Sha, StringComparer.Ordinal);
    }

    /// <summary>Deletes <c>refs/heads/<paramref name="name"/></c> of a (bare) repository; false if it didn't exist (or isn't a valid name).</summary>
    public static bool DeleteBareBranch(string repoPath, string name)
    {
        var canonical = $"refs/heads/{name}";
        if (!Reference.IsValidName(canonical)) return false;
        using var repo = new Repository(repoPath);
        if (repo.Refs[canonical] is not { } r) return false;
        repo.Refs.Remove(r);
        return true;
    }
}
