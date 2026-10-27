namespace PostFree.Core.Storage;

/// <summary>
/// One open window per workspace across apps and instances: .postfree/open.lock is held open with <see cref="FileShare.None"/>
/// while the workspace is open (no last-writer-wins drafts, no git index.lock races, no double monitors).
/// The OS releases the handle when the process dies, so a crash never leaves a stale lock.
/// </summary>
public static class WorkspaceLock
{
    public const string FileName = "open.lock";

    /// <summary>The held lock (dispose on workspace close), or null when another window or app has the workspace open.</summary>
    public static IDisposable? TryAcquire(string workspaceRoot)
    {
        var dir = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir);
        Directory.CreateDirectory(dir);
        // .postfree/ ignores itself, so git staging never reads the held file even when the root .gitignore lacks the entry.
        var ignore = Path.Combine(dir, ".gitignore");
        if (!File.Exists(ignore)) File.WriteAllText(ignore, "*\n");
        try { return new FileStream(Path.Combine(dir, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
