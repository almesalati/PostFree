using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using PostFree.Core.Model;

namespace PostFree.Core.Storage;

/// <summary>
/// Git-friendly on-disk layout, one file per item:
/// workspace.json, collections/&lt;name&gt;/folder.json, .../&lt;name&gt;.req.json,
/// environments/&lt;name&gt;.env.json, monitors/&lt;name&gt;.monitor.json. .postfree/ is local-only (gitignored).
/// Directory/file names are for humans; identity is the Id inside each file.
/// </summary>
public sealed partial class WorkspaceStore(string root)
{
    /// <summary>After this store changed the disk: (kind, full path, old full path for moves). Unchanged rewrites don't raise it.</summary>
    public event Action<StoreMutation, string, string?>? Mutated;

    public const string WorkspaceFile = "workspace.json", FolderFile = "folder.json", RequestExt = ".req.json",
        EnvExt = ".env.json", MonitorExt = ".monitor.json", LocalDir = ".postfree", EnvFolderFile = "folder.vars.json";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n", // same bytes on Windows and Linux: no line-ending churn in git
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = JsonTypeInfoResolver.Combine(ModelJsonContext.Default, new DefaultJsonTypeInfoResolver()),
    };

    public string Root { get; } = System.IO.Path.GetFullPath(root);
    public string LocalPath => System.IO.Path.Combine(Root, LocalDir);
    string CollectionsDir => System.IO.Path.Combine(Root, "collections");
    public string EnvironmentsDir => System.IO.Path.Combine(Root, "environments");
    string MonitorsDir => System.IO.Path.Combine(Root, "monitors");

    /// <summary>Creates the layout (and .gitignore) if missing, then loads.</summary>
    public static Workspace Create(string root, string name)
    {
        var store = new WorkspaceStore(root);
        Directory.CreateDirectory(store.CollectionsDir);
        Directory.CreateDirectory(store.EnvironmentsDir);
        var gitignore = System.IO.Path.Combine(store.Root, ".gitignore");
        if (!File.Exists(gitignore)) File.WriteAllText(gitignore, LocalDir + "/\n");
        if (!File.Exists(System.IO.Path.Combine(store.Root, WorkspaceFile)))
            store.SaveInfo(new WorkspaceInfo { Name = name });
        return store.Load();
    }

    public Workspace Load() => Load(null);

    /// <summary>
    /// Reads the workspace. <paramref name="reuse"/>: a request already in memory for a request file (full path) known to be unchanged,
    /// used instead of reading and parsing it (null: read it); its Path and Parent are set here like a read one's.
    /// </summary>
    public Workspace Load(Func<string, RequestItem?>? reuse)
    {
        var ws = new Workspace { Root = Root, Info = Read<WorkspaceInfo>(System.IO.Path.Combine(Root, WorkspaceFile)) };
        List<Folder> folders = [];
        List<(Folder Folder, string File)> requestFiles = [];
        if (Directory.Exists(CollectionsDir))
            foreach (var dir in Directory.EnumerateDirectories(CollectionsDir))
                if (File.Exists(System.IO.Path.Combine(dir, FolderFile)))
                    ws.Collections.Add(LoadFolder(dir, null, folders, requestFiles));
        ws.Collections.Sort(BySeq);

        // Requests are ~all of the files: deserialize them in parallel, then attach in enumeration order (deterministic).
        var requests = new RequestItem[requestFiles.Count];
        try { Parallel.For(0, requests.Length, i => requests[i] = reuse?.Invoke(requestFiles[i].File) ?? Read<RequestItem>(requestFiles[i].File)); }
        catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]); } // callers catch JsonException/IOException
        for (var i = 0; i < requests.Length; i++)
        {
            var (folder, file) = requestFiles[i];
            requests[i].Path = file;
            requests[i].Parent = folder;
            folder.Requests.Add(requests[i]);
        }
        foreach (var folder in folders) folder.Requests.Sort(BySeq);

        // Environments may sit in folders (plain subdirectories): by folder (a folder's own before its subfolders'), then name.
        ws.Environments.AddRange(ReadAll<EnvironmentModel>(EnvironmentsDir, EnvExt, (e, p) => (e.Path, e.Folder) = (p, EnvironmentFolderOf(p)), recursive: true)
            .OrderBy(e => e.Folder, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase));
        if (Directory.Exists(EnvironmentsDir))
            foreach (var file in Directory.EnumerateFiles(EnvironmentsDir, EnvFolderFile, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var f = Read<EnvironmentFolderVariables>(file);
                (f.Path, f.Folder) = (file, EnvironmentFolderOf(file));
                if (f.Folder.Length > 0) ws.EnvironmentFolders.Add(f);
            }
        ApplyFolderVariables(ws);
        ws.Monitors.AddRange(ReadAll<MonitorModel>(MonitorsDir, MonitorExt, (m, p) => m.Path = p).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase));
        return ws;
    }

    /// <summary>Reloads a single item file after an external change (git pull, realtime edit). Null if it no longer exists.</summary>
    public static T? ReadFile<T>(string path) => File.Exists(path) ? Read<T>(path) : default;

    /// <summary>Builds the folder tree; request files are only collected (loaded by the caller).</summary>
    static Folder LoadFolder(string dir, Folder? parent, List<Folder> folders, List<(Folder, string)> requestFiles)
    {
        var folder = Read<Folder>(System.IO.Path.Combine(dir, FolderFile));
        folder.Path = dir;
        folder.Parent = parent;
        folders.Add(folder);
        foreach (var sub in Directory.EnumerateDirectories(dir))
            if (File.Exists(System.IO.Path.Combine(sub, FolderFile)))
                folder.Folders.Add(LoadFolder(sub, folder, folders, requestFiles));
        foreach (var file in Directory.EnumerateFiles(dir, "*" + RequestExt))
            requestFiles.Add((folder, file));
        folder.Folders.Sort(BySeq);
        return folder;
    }

    public void SaveInfo(WorkspaceInfo info) => Write(System.IO.Path.Combine(Root, WorkspaceFile), info);

    public Folder CreateCollection(Workspace ws, string name)
    {
        var folder = new Folder { Name = name, Seq = NextSeq(ws.Collections) };
        folder.Path = UniquePath(CollectionsDir, name, "");
        Save(folder);
        ws.Collections.Add(folder);
        return folder;
    }

    public Folder CreateFolder(Folder parent, string name)
    {
        var folder = new Folder { Name = name, Parent = parent, Seq = NextSeq(parent.Folders) };
        folder.Path = UniquePath(parent.Path, name, "");
        Save(folder);
        parent.Folders.Add(folder);
        return folder;
    }

    public RequestItem CreateRequest(Folder parent, string name, RequestKind kind = RequestKind.Http)
    {
        var req = new RequestItem { Name = name, Kind = kind, Parent = parent, Seq = NextSeq(parent.Requests) };
        if (kind == RequestKind.WebSocket) req.WebSocket = new();
        if (kind == RequestKind.Grpc) req.Grpc = new();
        if (kind == RequestKind.Sse) req.Sse = new();
        if (kind == RequestKind.SocketIo) req.SocketIo = new();
        if (kind == RequestKind.Mqtt) req.Mqtt = new();
        if (kind == RequestKind.GraphQL) { req.Method = "POST"; req.Body.Mode = BodyMode.GraphQL; }
        req.Path = UniquePath(parent.Path, name, RequestExt);
        Save(req);
        parent.Requests.Add(req);
        return req;
    }

    public void Save(Folder folder)
    {
        Directory.CreateDirectory(folder.Path);
        Write(System.IO.Path.Combine(folder.Path, FolderFile), folder);
    }

    public void Save(RequestItem request) => Write(request.Path, request);

    /// <summary>A new environment file in <paramref name="folder"/> (a path under environments/, "" for the top; made if missing).</summary>
    /// <exception cref="ArgumentException">The folder isn't a usable path (<see cref="CleanFolder"/>).</exception>
    public EnvironmentModel CreateEnvironment(Workspace ws, string name, string folder = "")
    {
        var clean = CleanFolder(folder) ?? throw new ArgumentException($"'{folder}' isn't a folder name.", nameof(folder));
        var dir = FolderDir(EnvironmentsDir, clean);
        Directory.CreateDirectory(dir);
        var env = new EnvironmentModel { Name = name, Folder = clean, Path = UniquePath(dir, name, EnvExt) };
        Save(env);
        ws.Environments.Add(env);
        ApplyFolderVariables(ws);
        return env;
    }

    public void Save(EnvironmentModel env) => Write(env.Path, env);

    /// <summary>Moves an environment's file into <paramref name="folder"/> (made if missing); a folder it leaves empty goes.</summary>
    /// <exception cref="ArgumentException">The folder isn't a usable path (<see cref="CleanFolder"/>).</exception>
    public void MoveEnvironment(EnvironmentModel env, string folder)
    {
        var clean = CleanFolder(folder) ?? throw new ArgumentException($"'{folder}' isn't a folder name.", nameof(folder));
        var old = env.Path;
        (env.Path, env.Folder) = (Place(old, FolderDir(EnvironmentsDir, clean), env.Name, EnvExt), clean);
        PruneEmptyFolders(System.IO.Path.GetDirectoryName(old)!, EnvironmentsDir);
    }

    public void Delete(Workspace ws, EnvironmentModel env)
    {
        File.Delete(env.Path);
        ws.Environments.Remove(env);
        Mutated?.Invoke(StoreMutation.Deleted, env.Path, null);
        PruneEmptyFolders(System.IO.Path.GetDirectoryName(env.Path)!, EnvironmentsDir);
    }

    /// <summary>Gives every environment its folders' shared variables (outer folder first). Call after a load, a move or a folder edit.</summary>
    public static void ApplyFolderVariables(Workspace ws)
    {
        var byFolder = ws.EnvironmentFolders.ToDictionary(f => f.Folder, f => f.Variables, StringComparer.OrdinalIgnoreCase);
        foreach (var env in ws.Environments)
        {
            if (byFolder.Count == 0 || env.Folder.Length == 0) { env.Inherited = []; continue; }
            List<EnvVariable> inherited = [];
            var parts = env.Folder.Split('/');
            for (var i = 1; i <= parts.Length; i++)
                if (byFolder.TryGetValue(string.Join('/', parts[..i]), out var vars)) inherited.AddRange(vars);
            env.Inherited = inherited;
        }
    }

    /// <summary>
    /// Writes a folder's shared variables (<c>environments/&lt;folder&gt;/folder.vars.json</c>), or deletes the file when there are none
    /// left; the workspace's list and every environment's inherited variables follow.
    /// </summary>
    /// <exception cref="ArgumentException">The folder isn't a usable path (<see cref="CleanFolder"/>), or is the top level.</exception>
    public void SaveFolderVariables(Workspace ws, string folder, List<EnvVariable> variables)
    {
        var clean = CleanFolder(folder) is { Length: > 0 } c ? c : throw new ArgumentException($"'{folder}' isn't a folder of environments.", nameof(folder));
        var path = System.IO.Path.Combine(FolderDir(EnvironmentsDir, clean), EnvFolderFile);
        ws.EnvironmentFolders.RemoveAll(f => string.Equals(f.Folder, clean, StringComparison.OrdinalIgnoreCase));
        if (variables.Count == 0)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Mutated?.Invoke(StoreMutation.Deleted, path, null);
                PruneEmptyFolders(System.IO.Path.GetDirectoryName(path)!, EnvironmentsDir);
            }
        }
        else
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var f = new EnvironmentFolderVariables { Variables = variables, Folder = clean, Path = path };
            Write(path, f);
            ws.EnvironmentFolders.Add(f);
        }
        ApplyFolderVariables(ws);
    }

    /// <summary>
    /// Moves the shared-variable files of folder <paramref name="from"/> and its subfolders to <paramref name="to"/> (a renamed folder);
    /// a target that already has one keeps its own.
    /// </summary>
    public void MoveFolderVariables(Workspace ws, string from, string to)
    {
        foreach (var f in ws.EnvironmentFolders.Where(f => f.Folder.Equals(from, StringComparison.OrdinalIgnoreCase)
                     || f.Folder.StartsWith(from + "/", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var rest = f.Folder[from.Length..];
            var folder = to.Length == 0 ? rest.TrimStart('/') : to + rest;
            if (folder.Length == 0 || ws.EnvironmentFolders.Any(o => o != f && o.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase))) continue;
            var target = System.IO.Path.Combine(FolderDir(EnvironmentsDir, folder), EnvFolderFile);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
            if (File.Exists(f.Path) && !File.Exists(target))
            {
                File.Move(f.Path, target);
                Mutated?.Invoke(StoreMutation.Moved, target, f.Path);
                PruneEmptyFolders(System.IO.Path.GetDirectoryName(f.Path)!, EnvironmentsDir);
            }
            (f.Folder, f.Path) = (folder, target);
        }
        ApplyFolderVariables(ws);
    }

    /// <summary>The folder (under environments/, '/'-separated) an environment file at <paramref name="path"/> is in; "" at the top.</summary>
    public string EnvironmentFolderOf(string path) =>
        System.IO.Path.GetRelativePath(EnvironmentsDir, System.IO.Path.GetDirectoryName(path)!) is var rel && rel != "." && !rel.StartsWith("..", StringComparison.Ordinal)
            ? rel.Replace('\\', '/') : "";

    /// <summary>
    /// A folder path as typed ("staging\eu ", "/ops/"): '/'-separated, trimmed segments; null when a segment can't be a folder name
    /// (".", "..", a leading dot or a character the file system refuses).
    /// </summary>
    public static string? CleanFolder(string? folder)
    {
        var parts = (folder ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var p in parts)
            if (p[0] == '.' || p.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return null;
        return string.Join('/', parts);
    }

    /// <summary>The directory of a clean folder path under <paramref name="root"/>.</summary>
    static string FolderDir(string root, string folder) => folder.Length == 0 ? root : System.IO.Path.Combine([root, .. folder.Split('/')]);

    /// <summary>Removes <paramref name="dir"/> and its parents below <paramref name="root"/> while they are empty (git has no empty folders).</summary>
    static void PruneEmptyFolders(string dir, string root)
    {
        root = System.IO.Path.GetFullPath(root);
        for (var d = System.IO.Path.GetFullPath(dir); d.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal)
                 && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any(); d = System.IO.Path.GetDirectoryName(d)!)
            Directory.Delete(d);
    }

    public MonitorModel CreateMonitor(Workspace ws, string name, Guid collectionId)
    {
        Directory.CreateDirectory(MonitorsDir);
        var monitor = new MonitorModel { Name = name, CollectionId = collectionId, Path = UniquePath(MonitorsDir, name, MonitorExt) };
        Save(monitor);
        ws.Monitors.Add(monitor);
        return monitor;
    }

    public void Save(MonitorModel monitor) => Write(monitor.Path, monitor);

    public void Delete(Workspace ws, MonitorModel monitor)
    {
        File.Delete(monitor.Path);
        ws.Monitors.Remove(monitor);
        Mutated?.Invoke(StoreMutation.Deleted, monitor.Path, null);
    }

    /// <summary>Renames the item and its file/directory.</summary>
    public void Rename(TreeItem item, string newName)
    {
        item.Name = newName;
        MoveOnDisk(item, System.IO.Path.GetDirectoryName(item.Path)!);
    }

    /// <summary>Moves a request or folder under <paramref name="target"/>, appended last.</summary>
    public void Move(TreeItem item, Folder target)
    {
        if (item is Folder f && target.Chain().Contains(f))
            throw new InvalidOperationException("Cannot move a folder into itself.");
        Detach(item);
        item.Parent = target;
        switch (item)
        {
            case Folder folder: folder.Seq = NextSeq(target.Folders); target.Folders.Add(folder); break;
            case RequestItem req: req.Seq = NextSeq(target.Requests); target.Requests.Add(req); break;
        }
        MoveOnDisk(item, target.Path);
    }

    /// <summary>Rewrites Seq of <paramref name="siblings"/> to match their list order.</summary>
    public void Reorder<T>(List<T> siblings) where T : TreeItem
    {
        for (var i = 0; i < siblings.Count; i++)
        {
            if (siblings[i].Seq == i) continue;
            siblings[i].Seq = i;
            SaveItem(siblings[i]);
        }
    }

    public void Delete(Workspace ws, TreeItem item)
    {
        if (item is Folder) Directory.Delete(item.Path, recursive: true);
        else File.Delete(item.Path);
        Mutated?.Invoke(StoreMutation.Deleted, item.Path, null);
        if (item.Parent is null) ws.Collections.Remove((Folder)item);
        else Detach(item);
    }

    void MoveOnDisk(TreeItem item, string targetDir)
    {
        var old = item.Path;
        var isFolder = item is Folder;
        var newPath = UniquePath(targetDir, item.Name, isFolder ? "" : RequestExt, except: old);
        if (!string.Equals(old, newPath, StringComparison.Ordinal))
        {
            if (isFolder) MoveDirectory(old, newPath);
            else File.Move(old, newPath);
            item.Path = newPath;
            Mutated?.Invoke(StoreMutation.Moved, newPath, old);
            if (item is Folder folder) RebasePaths(folder);
        }
        SaveItem(item);
    }

    /// <summary>Directory.Move fails on case-only renames on Windows; hop through a temp name.</summary>
    static void MoveDirectory(string from, string to)
    {
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) { Directory.Move(from, to); return; }
        var tmp = from + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        Directory.Move(from, tmp);
        Directory.Move(tmp, to);
    }

    static void RebasePaths(Folder folder)
    {
        foreach (var r in folder.Requests) r.Path = System.IO.Path.Combine(folder.Path, System.IO.Path.GetFileName(r.Path));
        foreach (var f in folder.Folders)
        {
            f.Path = System.IO.Path.Combine(folder.Path, System.IO.Path.GetFileName(f.Path));
            RebasePaths(f);
        }
    }

    void SaveItem(TreeItem item)
    {
        if (item is Folder f) Save(f);
        else Save((RequestItem)item);
    }

    static void Detach(TreeItem item)
    {
        switch (item)
        {
            case Folder f: f.Parent?.Folders.Remove(f); break;
            case RequestItem r: r.Parent?.Requests.Remove(r); break;
        }
    }

    static int NextSeq<T>(List<T> items) where T : TreeItem => items.Count == 0 ? 0 : items.Max(i => i.Seq) + 1;

    static int BySeq(TreeItem a, TreeItem b) =>
        a.Seq != b.Seq ? a.Seq.CompareTo(b.Seq) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Filesystem-safe name, de-duplicated with " (n)". <paramref name="except"/> is the item's current path (counts as free).</summary>
    internal static string UniquePath(string dir, string name, string ext, string? except = null)
    {
        var safe = SafeName(name);
        var path = System.IO.Path.Combine(dir, safe + ext);
        for (var n = 2; Exists(path) && !SamePath(path, except); n++)
            path = System.IO.Path.Combine(dir, $"{safe} ({n}){ext}");
        return path;

        static bool Exists(string p) => File.Exists(p) || Directory.Exists(p) || Pending.Value?.ContainsKey(p) == true;
        static bool SamePath(string p, string? other) =>
            other is not null && string.Equals(System.IO.Path.GetFullPath(p), System.IO.Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);
    }

    static readonly HashSet<char> Invalid = [.. System.IO.Path.GetInvalidFileNameChars(), .. "<>:\"/\\|?*"];

    internal static string SafeName(string name)
    {
        var safe = new string(name.Select(c => Invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (safe.Length > 80) safe = safe[..80].TrimEnd();
        if (Plugins.PluginPackage.IsReservedDeviceName(safe)) safe = "_" + safe; // NUL or COM1 opens a device on Windows, even with an extension
        return safe.Length == 0 ? "untitled" : safe;
    }

    static IEnumerable<T> ReadAll<T>(string dir, string ext, Action<T, string> setPath, bool recursive = false)
    {
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, "*" + ext, recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
        {
            var item = Read<T>(file);
            setPath(item, file);
            yield return item;
        }
    }

    static T Read<T>(string path)
    {
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) bytes = bytes[3..]; // hand-edited files may carry a UTF-8 BOM
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException($"Empty file: {path}");
    }

    void Write<T>(string path, T value)
    {
        WriteBytes(path, [.. JsonSerializer.SerializeToUtf8Bytes(value, Json), (byte)'\n']);
    }

    /// <summary>A new folder under <c>protos/</c> for imported .proto files.</summary>
    internal string CreateProtoFolder(string name)
    {
        var dir = UniquePath(System.IO.Path.Combine(Root, "protos"), name, "");
        Directory.CreateDirectory(dir);
        return dir;
    }

    internal void SaveProto(string path, string text)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        WriteBytes(path, System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));
    }

    void WriteBytes(string path, byte[] bytes)
    {
        if (Pending.Value is { } batch) batch[path] = bytes; // the last write of a path wins: each file hits the disk once
        else if (WriteAtomic(path, bytes)) Mutated?.Invoke(StoreMutation.Written, path, null);
    }

    /// <summary>File writes held back by <see cref="WriteBatched"/> for this logical call only (other threads write as usual).</summary>
    static readonly AsyncLocal<Dictionary<string, byte[]>?> Pending = new();

    static readonly StringComparer PathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Runs <paramref name="build"/> (creates and saves many items, e.g. an import) with its file writes held back, then writes
    /// each touched file once, in parallel, with the same atomic write and unchanged-bytes skip. If <paramref name="build"/>
    /// throws, no file is written (directories it created stay). Nested calls join the outer batch.
    /// </summary>
    public void WriteBatched(Action build)
    {
        if (Pending.Value is not null) { build(); return; }
        var batch = new Dictionary<string, byte[]>(PathComparer);
        Pending.Value = batch;
        try { build(); }
        finally { Pending.Value = null; }
        var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try { Parallel.ForEach(batch, file => { if (WriteAtomic(file.Key, file.Value)) written.Enqueue(file.Key); }); }
        catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]); }
        finally { foreach (var path in written) Mutated?.Invoke(StoreMutation.Written, path, null); }
    }

    /// <summary>Crash-safe: writes path.tmp then renames over the target. Skipped when the file already has these bytes
    /// (no disk write, no mtime change for watchers or git).</summary>
    public static bool WriteAtomic(string path, byte[] bytes)
    {
        var existing = new FileInfo(path);
        if (existing.Exists && existing.Length == bytes.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false;
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        for (var wait = 10; ; wait *= 2)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            // On Windows a file can't be replaced while something has it open, and a virus scanner, the search indexer or git often
            // does for a moment just after it was written. Retrying rides that out; a file that stays locked fails after about 0.6 s.
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (wait > 320)
                {
                    File.Delete(tmp);
                    throw;
                }
                Thread.Sleep(wait);
            }
        }
    }
}

public enum StoreMutation { Written, Deleted, Moved }
