using PostFree.Core.Storage;

namespace PostFree.Core.Scripting;

/// <summary>
/// Which local files a script may upload (pm.sendRequest, pm.request form-data file parts and file bodies), after Postman's working
/// directory. A relative path resolves against the workspace root; an absolute one must be inside it unless
/// <see cref="ScriptOptions.AllowFilesOutsideWorkspace"/> is on. A path through a .postfree or .git folder, or into the app data
/// folder, is never allowed. Links (symlinks, junctions) are followed segment by segment, the rules apply to the real path, and the
/// real path is what gets sent, so a link inside the workspace can't reach past them.
/// </summary>
public static class ScriptFiles
{
    static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    // NOTE: case-insensitive on Windows and macOS (their default file systems), so on a case-sensitive volume there a differently
    // cased absolute path counts as inside the workspace. Ask the volume for its case sensitivity if that matters.
    static readonly StringComparison Cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The real path to send for <paramref name="src"/> (variables already resolved). Throws <see cref="InvalidOperationException"/>,
    /// its message prefixed with <paramref name="api"/>, when a script may not read the file. Does not check that the file exists.</summary>
    public static string Resolve(string src, string? workspaceRoot, bool allowOutside, string api)
    {
        if (string.IsNullOrWhiteSpace(src)) throw new InvalidOperationException($"{api}: a file part needs a src path");
        if (workspaceRoot is null) throw Fail(api, src, "can't be read here: scripts upload files only from a workspace open in the app");
        string root, path;
        try
        {
            var lexicalRoot = Path.GetFullPath(workspaceRoot);
            var lexical = Path.GetFullPath(src, lexicalRoot);
            // Before touching the disk, so a script can't make link resolution reach a network share.
            // NOTE: a link inside the workspace pointing at a network share is still followed while resolving (and then rejected).
            if (!allowOutside && !Under(lexical, lexicalRoot)) throw Outside(api, src);
            // Even when allowed outside: a UNC path would make the app connect to (and authenticate with) that host.
            if (!Under(lexical, lexicalRoot) && Path.GetPathRoot(lexical) is { } volume && (volume.StartsWith(@"\\", StringComparison.Ordinal) || volume.StartsWith("//", StringComparison.Ordinal))
                && !volume.StartsWith(@"\\?\", StringComparison.Ordinal) && !volume.StartsWith(@"\\.\", StringComparison.Ordinal)) // device paths: refused below
                throw Fail(api, src, "is on a network share; scripts upload only local files");
            if (Check(Relative(lexical, lexicalRoot)) is { } lexicalReason) throw Fail(api, src, lexicalReason);
            root = Real(lexicalRoot);
            path = Real(lexical);
            if (Check(Relative(path, root)) is { } reason) throw Fail(api, src, reason);
            foreach (var dir in AppDataFolders())
                if (Under(path, Real(Path.GetFullPath(dir)))) throw Fail(api, src, Protected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Fail(api, src, "can't be read: " + ex.Message);
        }
        if (!allowOutside && !Under(path, root)) throw Outside(api, src);
        // The engine resolves variables in a file path when it sends.
        if (path.Contains("{{", StringComparison.Ordinal)) throw Fail(api, src, "has '{{' in its path");
        return path;
    }

    const string Protected = "is in a protected folder (.postfree, .git or the app data folder)";

    static InvalidOperationException Fail(string api, string src, string reason) => new($"{api}: file '{src}' {reason}");

    static InvalidOperationException Outside(string api, string src) => Fail(api, src, "is outside the workspace; allow it in Preferences → Scripting");

    /// <summary>The folder the running app keeps its settings and session in, when the app tells (a dev build's isn't one of the usual ones).</summary>
    public static string? AppDataFolder { get; set; }

    /// <summary>The app's own folders (settings, session): the retired WPF app's, the current one's, and a POSTFREE_APPDATA override.</summary>
    static IEnumerable<string> AppDataFolders()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
        {
            yield return Path.Combine(appData, "PostFree");
            yield return Path.Combine(appData, "PostFree.Avalonia");
        }
        if (Environment.GetEnvironmentVariable("POSTFREE_APPDATA") is { Length: > 0 } custom) yield return custom;
        if (AppDataFolder is { Length: > 0 } current) yield return current;
    }

    static bool Under(string path, string dir) =>
        path.StartsWith(Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar, Cmp);

    /// <summary>The part of <paramref name="path"/> below <paramref name="root"/>, or all of it when it isn't below (the root itself
    /// is the app's choice, so only the part a script named is checked).</summary>
    static string Relative(string path, string root) =>
        Under(path, root) ? path[(Path.EndsInDirectorySeparator(root) ? root.Length : root.Length + 1)..] : path;

    /// <summary>Why <paramref name="path"/> is refused, or null.</summary>
    static string? Check(string path)
    {
        const string spelling = "must be a plain long path (no 8.3 short names, alternate streams or device paths)";
        var windows = OperatingSystem.IsWindows();
        if (windows && (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))) return spelling;
        foreach (var part in path[Path.GetPathRoot(path)!.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = windows ? part.TrimEnd('.', ' ') : part; // Windows drops trailing dots and spaces
            if (name.Equals(WorkspaceStore.LocalDir, StringComparison.OrdinalIgnoreCase) || name.Equals(".git", StringComparison.OrdinalIgnoreCase)) return Protected;
            // Other spellings of a name: ".postfree::$INDEX_ALLOCATION" (an NTFS stream) and "POSTFR~1" (its 8.3 short name).
            if (windows && (name.Contains(':') || ShortName(name))) return spelling;
        }
        return null;
    }

    static bool ShortName(string name)
    {
        for (var i = name.IndexOf('~'); i >= 0 && i + 1 < name.Length; i = name.IndexOf('~', i + 1))
            if (char.IsAsciiDigit(name[i + 1])) return true;
        return false;
    }

    /// <summary><paramref name="full"/> with every link along it replaced by its target, walking down from the volume root. From the
    /// first missing segment on the path is kept as is (nothing there to follow).</summary>
    static string Real(string full, int hops = 0)
    {
        var root = Path.GetPathRoot(full)!;
        var parts = full[root.Length..].Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Join(current, parts[i]);
            string? target;
            try { target = new FileInfo(next).LinkTarget; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Path.Join([next, .. parts[(i + 1)..]]); }
            if (target is null) { current = next; continue; }
            if (++hops > 40) throw new IOException("Too many levels of links.");
            return Real(Path.GetFullPath(Path.Join([Path.GetFullPath(target, current), .. parts[(i + 1)..]])), hops);
        }
        return current;
    }
}
