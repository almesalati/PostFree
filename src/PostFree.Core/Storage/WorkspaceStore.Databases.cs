using System.Text;
using System.Text.Json;
using PostFree.Core.Sql;

namespace PostFree.Core.Storage;

/// <summary>
/// The database explorer's files under databases/ (layout in Sql/SqlModel.cs): server groups as directories with a
/// group.json, connections as .conn.json, saved queries as .sql with a one-line JSON header. Same rules as the rest of the workspace:
/// one file per item, LF, atomic writes, unchanged bytes skipped, <see cref="Mutated"/> raised for realtime. These methods only touch
/// files and the object passed in (its Path): callers reload the tree afterwards (<see cref="LoadDatabases"/>), so the live tree is
/// never mutated off the UI thread.
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string DatabasesDir = "databases", GroupFile = "group.json", ConnectionExt = ".conn.json", QueryExt = ".sql";

    /// <summary>First line of a saved query file; the JSON after it is the query's metadata.</summary>
    public const string QueryHeader = "-- postfree:query ";

    static readonly JsonSerializerOptions HeaderJson = new(Json) { WriteIndented = false };

    public string DatabasesPath => System.IO.Path.Combine(Root, DatabasesDir);

    /// <summary>Is <paramref name="fullPath"/> (a file or directory) inside databases/?</summary>
    public bool IsDatabasesPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(DatabasesPath, fullPath);
        return rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>Reads databases/. A file that can't be parsed, or repeats an id, becomes a notice and is skipped.</summary>
    public DatabaseTree LoadDatabases()
    {
        var tree = new DatabaseTree();
        tree.Root.Path = DatabasesPath;
        if (Directory.Exists(DatabasesPath)) LoadGroup(tree.Root, tree, []);
        return tree;
    }

    void LoadGroup(DbGroup group, DatabaseTree tree, HashSet<Guid> ids)
    {
        foreach (var dir in Directory.EnumerateDirectories(group.Path).Order(StringComparer.Ordinal))
        {
            var file = System.IO.Path.Combine(dir, GroupFile);
            if (!File.Exists(file)) continue;
            if (TryRead(file, tree.Notices, ids, (DbGroup g) => g.Id) is not { } sub) continue;
            (sub.Path, sub.Parent) = (dir, group);
            group.Groups.Add(sub);
            LoadGroup(sub, tree, ids);
        }
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + ConnectionExt).Order(StringComparer.Ordinal))
        {
            if (TryRead(file, tree.Notices, ids, (DbConnectionModel c) => c.Id) is not { } conn) continue;
            (conn.Path, conn.Group) = (file, group);
            group.Connections.Add(conn);
        }
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + QueryExt).Order(StringComparer.Ordinal))
        {
            try
            {
                var query = ParseQuery(File.ReadAllText(file));
                if (!ids.Add(query.Id)) { tree.Notices.Add($"{Rel(file)}: duplicate id {query.Id}, skipped."); continue; }
                (query.Name, query.Path, query.Group) = (System.IO.Path.GetFileNameWithoutExtension(file), file, group);
                group.Queries.Add(query);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { tree.Notices.Add($"{Rel(file)}: {ex.Message}"); }
        }
        LoadDiagrams(group, tree, ids);
        group.Groups.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        group.Connections.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        group.Queries.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    T? TryRead<T>(string file, List<string> notices, HashSet<Guid> ids, Func<T, Guid> id) where T : class
    {
        try
        {
            var item = Read<T>(file);
            if (ids.Add(id(item))) return item;
            notices.Add($"{Rel(file)}: duplicate id {id(item)}, skipped.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            notices.Add($"{Rel(file)}: {ex.Message}");
        }
        return null;
    }

    string Rel(string path) => System.IO.Path.GetRelativePath(Root, path).Replace('\\', '/');

    static int BySeq(int seqA, string nameA, int seqB, string nameB) =>
        seqA != seqB ? seqA.CompareTo(seqB) : string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);

    /// <summary>A saved query file: the header line (when present), then the SQL. A file without a header (dropped in by hand) gets a new id.</summary>
    public static SavedQuery ParseQuery(string text)
    {
        text = text.ReplaceLineEndings("\n");
        if (text.StartsWith(QueryHeader, StringComparison.Ordinal))
        {
            var end = text.IndexOf('\n');
            var header = end < 0 ? text[QueryHeader.Length..] : text[QueryHeader.Length..end];
            try
            {
                var query = JsonSerializer.Deserialize<SavedQuery>(header, HeaderJson) ?? new();
                query.Sql = end < 0 ? "" : TrimFinalNewline(text[(end + 1)..]);
                return query;
            }
            catch (JsonException) { /* a damaged header: keep the text as SQL */ }
        }
        return new SavedQuery { Sql = TrimFinalNewline(text) };
    }

    static string TrimFinalNewline(string s) => s.EndsWith('\n') ? s[..^1] : s;

    /// <summary>The bytes of a saved query file: header line, SQL with LF line endings, one final newline.</summary>
    public static byte[] QueryBytes(SavedQuery query) =>
        Encoding.UTF8.GetBytes(QueryHeader + JsonSerializer.Serialize(query, HeaderJson) + "\n" + query.Sql.ReplaceLineEndings("\n") + "\n");

    /// <summary>
    /// Writes the group into <paramref name="parentDir"/> (databases/ for a top-level group). A new group (empty Path) gets a fresh
    /// directory; a renamed or moved one moves its directory, with everything in it.
    /// </summary>
    public void Save(DbGroup group, string parentDir)
    {
        Directory.CreateDirectory(parentDir);
        var target = UniquePath(parentDir, group.Name, "", except: group.Path);
        if (group.Path.Length > 0 && !string.Equals(group.Path, target, StringComparison.Ordinal) && Directory.Exists(group.Path))
        {
            MoveDirectory(group.Path, target);
            Mutated?.Invoke(StoreMutation.Moved, target, group.Path);
        }
        group.Path = target;
        Directory.CreateDirectory(target);
        Write(System.IO.Path.Combine(target, GroupFile), group);
    }

    /// <summary>Writes the connection into <paramref name="dir"/> (its group's directory); a rename or move moves the file.</summary>
    public void Save(DbConnectionModel connection, string dir)
    {
        connection.Path = Place(connection.Path, dir, connection.Name, ConnectionExt);
        Write(connection.Path, connection);
    }

    /// <summary>Writes the saved query into <paramref name="dir"/>; a rename or move moves the file.</summary>
    public void Save(SavedQuery query, string dir)
    {
        query.Path = Place(query.Path, dir, query.Name, QueryExt);
        if (WriteAtomic(query.Path, QueryBytes(query))) Mutated?.Invoke(StoreMutation.Written, query.Path, null);
    }

    /// <summary>The file's path in <paramref name="dir"/> after a rename or move (the file moves now); a fresh one for a new item.</summary>
    string Place(string current, string dir, string name, string ext)
    {
        Directory.CreateDirectory(dir);
        var target = UniquePath(dir, name, ext, except: current.Length > 0 ? current : null); // a new item has no path to keep
        if (current.Length > 0 && !string.Equals(current, target, StringComparison.Ordinal) && File.Exists(current))
        {
            File.Move(current, target);
            Mutated?.Invoke(StoreMutation.Moved, target, current);
        }
        return target;
    }

    /// <summary>Deletes a group directory (and everything in it), a connection or a saved query file.</summary>
    public void DeleteDatabaseItem(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
        else return;
        Mutated?.Invoke(StoreMutation.Deleted, path, null);
    }
}
