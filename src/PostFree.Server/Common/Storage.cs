using System.ComponentModel.DataAnnotations;
using LibGit2Sharp;

namespace PostFree.Server.Common;

public sealed class StorageOptions
{
    public const string Section = "Storage";

    /// <summary>Root of the bare repos; each workspace lives at <c>{ReposPath}/{id}.git</c>.</summary>
    [Required] public string ReposPath { get; set; } = "";

    /// <summary>DataProtection key ring; must persist or every issued token dies on restart.</summary>
    [Required] public string KeysPath { get; set; } = "";

    /// <summary>Server-side working clones of the repos (<c>{MirrorsPath}/{id}</c>), read by mocks and monitors.</summary>
    public string MirrorsPath { get; set; } = "/data/mirrors";

    public string ReposRoot => Path.GetFullPath(ReposPath);
    public string RepoPath(Guid workspaceId) => Path.Combine(ReposRoot, $"{workspaceId}.git");
    public string MirrorPath(Guid workspaceId) => Path.Combine(Path.GetFullPath(MirrorsPath), workspaceId.ToString());
}

public static class Repos
{
    public const string DefaultBranch = "main";

    public static void Init(string path)
    {
        Repository.Init(path, isBare: true);
        using (var repo = new Repository(path)) repo.Config.Set("http.receivepack", true);
        // Unborn HEAD -> main so clones after the first push check out main regardless of git's init.defaultBranch.
        File.WriteAllText(Path.Combine(path, "HEAD"), $"ref: refs/heads/{DefaultBranch}\n");
    }

    /// <summary>Sha of <c>main</c> in a bare repo; null before the first push.</summary>
    public static string? Tip(string path)
    {
        if (!Directory.Exists(path)) return null;
        using var repo = new Repository(path);
        return repo.Branches[DefaultBranch]?.Tip?.Sha;
    }

    public static void Delete(string path)
    {
        if (!Directory.Exists(path)) return;
        // git marks object files read-only, which Directory.Delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, recursive: true);
    }
}
