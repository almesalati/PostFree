using System.Text;

namespace PostFree.Core.Storage;

/// <summary>A file or folder of the script library, by its path under scripts/ ('/' separated, no leading slash).</summary>
public sealed record ScriptEntry(string Path, bool IsFolder)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
    public string Parent => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";
    public bool IsSql => !IsFolder && Path.EndsWith(WorkspaceStore.SqlScriptExt, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The script library under scripts/: JavaScript modules (<c>.js</c>, which request scripts load with <c>require('scripts/…')</c>)
/// and SQL scripts (<c>.sql</c>), in folders of any depth. Plain text files, so they diff and merge in git like code: LF line
/// endings, atomic writes, unchanged bytes skipped, <see cref="Mutated"/> raised for realtime. A path given here is relative to
/// scripts/ and may not leave it.
/// </summary>
// NOTE: git doesn't keep empty folders, so a new folder reaches teammates with its first script.
public sealed partial class WorkspaceStore
{
    public const string ScriptsDir = "scripts", JsScriptExt = ".js", SqlScriptExt = ".sql";

    public string ScriptsPath => System.IO.Path.Combine(Root, ScriptsDir);

    /// <summary>Is <paramref name="fullPath"/> (a file or folder) inside scripts/?</summary>
    public bool IsScriptsPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(ScriptsPath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>A library file's name ends in .js or .sql.</summary>
    public static bool IsScriptFile(string name) =>
        name.EndsWith(JsScriptExt, StringComparison.OrdinalIgnoreCase) || name.EndsWith(SqlScriptExt, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every folder and .js / .sql file under scripts/, depth first: a folder's subfolders, then its files, each by name.
    /// Hidden entries (a leading dot) are skipped.</summary>
    public IReadOnlyList<ScriptEntry> LoadScripts()
    {
        List<ScriptEntry> entries = [];
        if (Directory.Exists(ScriptsPath)) Walk(ScriptsPath, "");
        return entries;

        void Walk(string dir, string prefix)
        {
            foreach (var sub in Directory.EnumerateDirectories(dir).Select(System.IO.Path.GetFileName).Where(n => n is { Length: > 0 } && n[0] != '.')
                         .Order(StringComparer.OrdinalIgnoreCase))
            {
                entries.Add(new(prefix + sub, true));
                Walk(System.IO.Path.Combine(dir, sub!), prefix + sub + "/");
            }
            foreach (var file in Directory.EnumerateFiles(dir).Select(System.IO.Path.GetFileName).Where(n => n is { Length: > 0 } && n[0] != '.' && IsScriptFile(n))
                         .Order(StringComparer.OrdinalIgnoreCase))
                entries.Add(new(prefix + file, false));
        }
    }

    /// <summary>The full path of <paramref name="relativePath"/> under scripts/. Throws <see cref="ArgumentException"/> for an empty
    /// path, a rooted one, or one that leaves scripts/ (<c>..</c>).</summary>
    public string ScriptFullPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || System.IO.Path.IsPathRooted(relativePath))
            throw new ArgumentException($"'{relativePath}' isn't a path in the script library", nameof(relativePath));
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(ScriptsPath, relativePath));
        if (!IsScriptsPath(full)) throw new ArgumentException($"'{relativePath}' is outside the script library", nameof(relativePath));
        return full;
    }

    /// <summary>The path under scripts/ of a full path inside it, '/' separated.</summary>
    public string ScriptRelativePath(string fullPath) => System.IO.Path.GetRelativePath(ScriptsPath, fullPath).Replace('\\', '/');

    public string ReadScript(string relativePath) => File.ReadAllText(ScriptFullPath(relativePath));

    /// <summary>Writes a .js or .sql file (folders made as needed); LF line endings, UTF-8 without a BOM.</summary>
    public void SaveScript(string relativePath, string code)
    {
        var path = ScriptFullPath(relativePath);
        if (!IsScriptFile(path)) throw new ArgumentException("A library script is a .js or .sql file", nameof(relativePath));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var text = code.ReplaceLineEndings("\n");
        if (WriteAtomic(path, new UTF8Encoding(false).GetBytes(text))) Mutated?.Invoke(StoreMutation.Written, path, null);
    }

    public void CreateScriptFolder(string relativePath) => Directory.CreateDirectory(ScriptFullPath(relativePath));

    /// <summary>Renames or moves a file or folder (with everything in it) within scripts/. Refuses to overwrite.</summary>
    public void MoveScript(string from, string to)
    {
        var (source, target) = (ScriptFullPath(from), ScriptFullPath(to));
        if (string.Equals(source, target, StringComparison.Ordinal)) return;
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException($"scripts/{to} already exists");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        if (Directory.Exists(source))
        {
            if (target.StartsWith(source + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("A folder can't move into itself");
            Directory.Move(source, target);
        }
        else
        {
            if (!IsScriptFile(target)) throw new IOException("A library script is a .js or .sql file");
            File.Move(source, target);
        }
        Mutated?.Invoke(StoreMutation.Moved, target, source);
    }

    /// <summary>Deletes a file, or a folder with everything in it.</summary>
    public void DeleteScript(string relativePath)
    {
        var path = ScriptFullPath(relativePath);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
        else return;
        Mutated?.Invoke(StoreMutation.Deleted, path, null);
    }
}
