using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

public enum ChangeKind { Created, Updated, Renamed, Moved, Deleted, Reloaded }

/// <summary>
/// Broadcast (WeakReferenceMessenger) after the workspace model changed. <see cref="Item"/> is the live model object
/// (TreeItem, EnvironmentModel, MonitorModel or WorkspaceInfo; null for <see cref="ChangeKind.Reloaded"/>). Model objects keep
/// their identity across reloads and remote changes, so recipients compare by reference.
/// <see cref="Remote"/>: came from git or a teammate rather than this window. <see cref="Origin"/>: the tab that saved, if any.
/// </summary>
public sealed record WorkspaceChanged(WorkspaceViewModel Workspace, object? Item, ChangeKind Kind, bool Remote, object? Origin = null);

/// <summary>
/// Single source of truth for one workspace: the loaded <see cref="Workspace"/> model, an Id index of its items and of their
/// tree view-models, and the one funnel every mutation goes through (local edits, sync reloads and remote changes).
/// </summary>
// NOTE: no model-level undo/redo; AvalonEdit keeps per-editor undo. A command stack recorded in Committed() is where it would go.
public sealed partial class WorkspaceViewModel
{
    readonly Dictionary<Guid, TreeItem> _items = [];
    readonly Dictionary<Guid, TreeNodeViewModel> _nodes = [];
    /// <summary>Bumped by every local mutation, so a reload that raced one can retry.</summary>
    int _mutations;

    public TreeItem? FindItem(Guid id) => _items.GetValueOrDefault(id);
    public TreeNodeViewModel? FindNode(TreeItem item) => _nodes.GetValueOrDefault(item.Id) is { } n && n.Item == item ? n : null;

    void Publish(object? item, ChangeKind kind, bool remote, object? origin = null) =>
        WeakReferenceMessenger.Default.Send(new WorkspaceChanged(this, item, kind, remote, origin));

    /// <summary>After a local change hit disk: re-sync the tree, notify everyone, queue the auto-commit.</summary>
    void Committed(object? item, ChangeKind kind, string? commitMessage, object? origin = null)
    {
        _mutations++;
        if (kind is ChangeKind.Updated or ChangeKind.Renamed && item is TreeItem t) FindNode(t)?.Refresh();
        else SyncTree();
        Publish(item, kind, remote: false, origin);
        if (item is TreeItem deleted && kind == ChangeKind.Deleted)
            foreach (var d in Descendants(deleted)) Publish(d, ChangeKind.Deleted, remote: false);
        if (commitMessage is not null) Changed(commitMessage);
        SessionChanged();
    }

    /// <summary>A tab wrote its item to disk.</summary>
    public void ItemSaved(object item, string title, object origin)
    {
        Committed(item, ChangeKind.Updated, item is EnvironmentModel ? null : $"Update {title}", origin);
    }

    static IEnumerable<TreeItem> Descendants(TreeItem item) =>
        item is Folder f ? f.Folders.SelectMany(s => Descendants(s).Prepend(s)).Concat(f.Requests) : [];

    // ---- Tree view-models ----

    void Reindex()
    {
        _items.Clear();
        foreach (var i in Workspace.AllItems()) _items.TryAdd(i.Id, i);
    }

    /// <summary>Makes the tree mirror the model, reusing node view-models by Id (keeps expansion, selection and containers).</summary>
    void SyncTree()
    {
        var t = Perf.Now;
        Reindex();
        SyncChildren(Roots, Workspace.Collections);
        foreach (var item in _items.Values)
            if (item is Folder f && FindNode(f) is { } node) SyncChildren(node.Children, [.. f.Folders, .. f.Requests]);
        foreach (var id in _nodes.Keys.Where(id => !_items.ContainsKey(id)).ToList()) _nodes.Remove(id);
        if (SearchText.Length > 0) ScheduleFilter(SearchText, immediate: true); // filtered lists are snapshots
        Perf.Log("tree sync (view-models)", t);
    }

    void SyncChildren(System.Collections.ObjectModel.ObservableCollection<TreeNodeViewModel> list, IReadOnlyList<TreeItem> want)
    {
        for (var i = 0; i < want.Count; i++)
        {
            if (i < list.Count && list[i].Item == want[i]) continue;
            var node = FindNode(want[i]) ?? NewNode(want[i]);
            var at = list.IndexOf(node);
            if (at > i) list.Move(at, i);
            else list.Insert(i, node);
        }
        while (list.Count > want.Count) list.RemoveAt(list.Count - 1);
    }

    TreeNodeViewModel NewNode(TreeItem item)
    {
        var node = new TreeNodeViewModel(item, this);
        _nodes[item.Id] = node;
        if (item is Folder f)
            foreach (var c in f.Folders.Concat<TreeItem>(f.Requests)) node.Children.Add(FindNode(c) ?? NewNode(c));
        return node;
    }

    /// <summary>Re-syncs the tree; <paramref name="reveal"/>'s ancestors get expanded.</summary>
    public void RebuildTree(TreeItem? reveal = null)
    {
        SyncTree();
        if (reveal is not null) Reveal(reveal);
    }

    /// <summary>Expands the item's ancestors.</summary>
    void Reveal(TreeItem item)
    {
        if (item.Parent is { } p)
            foreach (var i in p.Chain()) if (FindNode(i) is { } n) n.IsExpanded = true;
    }

    // ---- Remote changes (realtime and git) ----

    /// <summary>
    /// A teammate (or git) changed the file at <paramref name="relativePath"/> (forward slashes, relative to the workspace root):
    /// writes it, then updates the live model in place. Clean tabs refresh; dirty ones get a conflict bar.
    /// Returns false if the change can't be placed (unknown parent folder, bad JSON, path outside the workspace);
    /// a full <see cref="ReloadFromDiskAsync"/> then catches up.
    /// </summary>
    public bool ApplyRemoteChange(string relativePath, string json)
    {
        if (FullPath(relativePath) is not { } path) return false;
        if (ApplyRemoteDatabases(path, json) || ApplyRemoteBrokers(path, json) || ApplyRemoteProxmox(path, json) || ApplyRemoteScripts(path, json) || ApplyRemoteHosts(path, json) || ApplyRemoteAnsible(path, json)) return true;
        try
        {
            if (!ApplyFileContent(path, json, write: true)) return false;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
        SessionChanged();
        return true;
    }

    /// <summary>The item at <paramref name="relativePath"/> (request file, folder directory or its folder.json, environment or monitor) was deleted remotely.</summary>
    public bool ApplyRemoteDelete(string relativePath)
    {
        if (FullPath(relativePath) is not { } path) return false;
        if (ApplyRemoteDatabases(path, null) || ApplyRemoteBrokers(path, null) || ApplyRemoteProxmox(path, null) || ApplyRemoteScripts(path, null) || ApplyRemoteHosts(path, null) || ApplyRemoteAnsible(path, null)) return true;
        try
        {
            if (TreeItemAt(path) is { } item)
            {
                if (item is Folder) { if (Directory.Exists(item.Path)) DeleteDirectory(item.Path); }
                else if (File.Exists(item.Path)) File.Delete(item.Path);
                if (item.Parent is null) Workspace.Collections.Remove((Folder)item);
                else Detach(item);
                SyncTree();
                Publish(item, ChangeKind.Deleted, remote: true);
                foreach (var d in Descendants(item)) Publish(d, ChangeKind.Deleted, remote: true);
                SessionChanged();
                return true;
            }
            switch (Kind(path))
            {
                case FileKind.EnvironmentFolder:
                    if (Workspace.EnvironmentFolders.RemoveAll(f => SamePath(f.Path, path)) == 0) return false;
                    if (File.Exists(path)) File.Delete(path);
                    EnvironmentFoldersChanged();
                    break;
                case FileKind.Environment:
                    if (Workspace.Environments.FirstOrDefault(e => SamePath(e.Path, path)) is not { } env) return false;
                    if (File.Exists(env.Path)) File.Delete(env.Path);
                    Workspace.Environments.Remove(env);
                    RefreshEnvironments();
                    Publish(env, ChangeKind.Deleted, remote: true);
                    break;
                case FileKind.Monitor:
                    if (Workspace.Monitors.FirstOrDefault(m => SamePath(m.Path, path)) is not { } monitor) return false;
                    if (File.Exists(monitor.Path)) File.Delete(monitor.Path);
                    Workspace.Monitors.Remove(monitor);
                    Publish(monitor, ChangeKind.Deleted, remote: true);
                    break;
                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        SessionChanged();
        return true;
    }

    /// <summary>A request file or folder directory moved/renamed remotely from <paramref name="oldPath"/> to <paramref name="newPath"/>.</summary>
    public bool ApplyRemoteMove(string oldPath, string newPath)
    {
        if (FullPath(oldPath) is not { } from || FullPath(newPath) is not { } to) return false;
        if (ApplyRemoteDatabases(from, null, to) || ApplyRemoteBrokers(from, null, to) || ApplyRemoteProxmox(from, null, to) || ApplyRemoteScripts(from, null, to) || ApplyRemoteHosts(from, null, to) || ApplyRemoteAnsible(from, null, to)) return true;
        if (Kind(from) == FileKind.Environment) return ApplyRemoteEnvironmentMove(from, to);
        if (Kind(from) == FileKind.EnvironmentFolder)
        {
            if (Workspace.EnvironmentFolders.FirstOrDefault(f => SamePath(f.Path, from)) is not { } moved || !ApplyRemoteFileMove(from, to)) return false;
            (moved.Path, moved.Folder) = (to, Store.EnvironmentFolderOf(to));
            EnvironmentFoldersChanged();
            return true;
        }
        if (Path.GetFileName(from) == WorkspaceStore.FolderFile) from = Path.GetDirectoryName(from)!;
        if (Path.GetFileName(to) == WorkspaceStore.FolderFile) to = Path.GetDirectoryName(to)!;
        if (TreeItemAt(from) is not { } item) return false;
        var parentDir = Path.GetDirectoryName(to)!;
        Folder? parent = null;
        if (item.Parent is not null && (parent = FolderAt(parentDir)) is null) return false; // collections stay collections
        try
        {
            if (item is Folder)
            {
                if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
            }
            else if (File.Exists(from) && !File.Exists(to))
            {
                Directory.CreateDirectory(parentDir);
                File.Move(from, to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        item.Path = to;
        if (item is Folder folder) RebasePaths(folder);
        if (item.Parent != parent) Reparent(item, parent);
        SyncTree();
        Publish(item, ChangeKind.Moved, remote: true);
        SessionChanged();
        return true;
    }

    static bool ApplyRemoteFileMove(string from, string to)
    {
        try
        {
            if (File.Exists(from) && !File.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Folders' shared variables changed: every environment's inherited ones follow.</summary>
    void EnvironmentFoldersChanged()
    {
        WorkspaceStore.ApplyFolderVariables(Workspace);
        RefreshEnvironments();
        Publish(null, ChangeKind.Updated, remote: true);
    }

    /// <summary>A teammate moved an environment's file (another folder, a new name): follow it on disk and in the list.</summary>
    bool ApplyRemoteEnvironmentMove(string from, string to)
    {
        if (Workspace.Environments.FirstOrDefault(e => SamePath(e.Path, from)) is not { } env) return false;
        try
        {
            if (File.Exists(from) && !File.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        (env.Path, env.Folder) = (to, Store.EnvironmentFolderOf(to));
        WorkspaceStore.ApplyFolderVariables(Workspace);
        RefreshEnvironments();
        Publish(env, ChangeKind.Renamed, remote: true);
        return true;
    }

    enum FileKind { Other, Info, Folder, Request, Environment, Monitor, EnvironmentFolder }

    static FileKind Kind(string path) =>
        Path.GetFileName(path) switch
        {
            WorkspaceStore.WorkspaceFile => FileKind.Info,
            WorkspaceStore.FolderFile => FileKind.Folder,
            WorkspaceStore.EnvFolderFile => FileKind.EnvironmentFolder,
            var n when n.EndsWith(WorkspaceStore.RequestExt, StringComparison.OrdinalIgnoreCase) => FileKind.Request,
            var n when n.EndsWith(WorkspaceStore.EnvExt, StringComparison.OrdinalIgnoreCase) => FileKind.Environment,
            var n when n.EndsWith(WorkspaceStore.MonitorExt, StringComparison.OrdinalIgnoreCase) => FileKind.Monitor,
            _ when Directory.Exists(path) => FileKind.Folder,
            _ => FileKind.Other,
        };

    /// <summary>Full path for a workspace-relative path; null if it escapes the workspace or points into .postfree/.</summary>
    string? FullPath(string relativePath)
    {
        var root = Path.GetFullPath(Workspace.Root);
        var full = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rel = Path.GetRelativePath(root, full);
        return rel == "." || rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)
            || rel.StartsWith(WorkspaceStore.LocalDir, StringComparison.OrdinalIgnoreCase) ? null : full;
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    Folder? FolderAt(string dir) => _items.Values.OfType<Folder>().FirstOrDefault(f => SamePath(f.Path, dir));

    TreeItem? TreeItemAt(string path) =>
        Path.GetFileName(path) == WorkspaceStore.FolderFile ? FolderAt(Path.GetDirectoryName(path)!)
        : _items.Values.FirstOrDefault(i => SamePath(i.Path, path));

    /// <summary>Applies one file's content to the model (write: also put it on disk). Returns false when it can't be placed.</summary>
    bool ApplyFileContent(string path, string json, bool write)
    {
        var kind = Kind(path);
        switch (kind)
        {
            case FileKind.Info:
                var info = Deserialize<WorkspaceInfo>(json);
                if (write) WriteFile(path, json);
                Workspace.Info = info;
                OnPropertyChanged(nameof(Name));
                Publish(info, ChangeKind.Updated, remote: true);
                return true;

            case FileKind.EnvironmentFolder:
                var shared = Deserialize<EnvironmentFolderVariables>(json);
                if (write) WriteFile(path, json);
                (shared.Path, shared.Folder) = (path, Store.EnvironmentFolderOf(path));
                Workspace.EnvironmentFolders.RemoveAll(f => SamePath(f.Path, path));
                if (shared.Folder.Length > 0) Workspace.EnvironmentFolders.Add(shared);
                EnvironmentFoldersChanged();
                return true;

            case FileKind.Environment:
                var env = Deserialize<EnvironmentModel>(json);
                if (write) WriteFile(path, json);
                (env.Path, env.Folder) = (path, Store.EnvironmentFolderOf(path));
                var existingEnv = Workspace.Environments.FirstOrDefault(e => e.Id == env.Id);
                if (existingEnv is null) Workspace.Environments.Add(env);
                else
                {
                    if (!SamePath(existingEnv.Path, path) && File.Exists(existingEnv.Path)) File.Delete(existingEnv.Path); // renamed
                    (existingEnv.Name, existingEnv.Variables, existingEnv.Path, existingEnv.Folder) = (env.Name, env.Variables, env.Path, env.Folder);
                }
                RefreshEnvironments();
                Publish(existingEnv ?? env, existingEnv is null ? ChangeKind.Created : ChangeKind.Updated, remote: true);
                return true;

            case FileKind.Monitor:
                var monitor = Deserialize<MonitorModel>(json);
                if (write) WriteFile(path, json);
                monitor.Path = path;
                var at = Workspace.Monitors.FindIndex(m => m.Id == monitor.Id);
                if (at < 0) Workspace.Monitors.Add(monitor);
                else Workspace.Monitors[at] = monitor;
                Publish(monitor, at < 0 ? ChangeKind.Created : ChangeKind.Updated, remote: true);
                return true;

            case FileKind.Request or FileKind.Folder:
                var isFolder = kind == FileKind.Folder;
                TreeItem fresh = isFolder ? Deserialize<Folder>(json) : Deserialize<RequestItem>(json);
                fresh.Path = isFolder ? Path.GetDirectoryName(path)! : path;
                var parentDir = Path.GetDirectoryName(fresh.Path)!;
                var isCollection = isFolder && SamePath(parentDir, Path.Combine(Workspace.Root, "collections"));
                var parent = isCollection ? null : FolderAt(parentDir);
                if (!isCollection && parent is null) return false;
                if (write)
                {
                    if (isFolder) Directory.CreateDirectory(fresh.Path);
                    WriteFile(path, json);
                }
                ApplyItem(fresh, parent);
                return true;

            default:
                return false;
        }
    }

    /// <summary>Puts <paramref name="fresh"/> (just read) into the model under <paramref name="parent"/>, updating the live object with the same Id in place.</summary>
    void ApplyItem(TreeItem fresh, Folder? parent)
    {
        if (_items.GetValueOrDefault(fresh.Id) is { } current && current.GetType() == fresh.GetType())
        {
            var kind = Classify(current, fresh, parent);
            var oldPath = current.Path;
            CopyInto(current, fresh);
            // Same Id at a new path: the old file is a stale duplicate.
            if (!SamePath(oldPath, current.Path))
            {
                if (current is Folder f) { if (Directory.Exists(oldPath) && !Directory.Exists(f.Path)) Directory.Move(oldPath, f.Path); RebasePaths(f); }
                else if (File.Exists(oldPath)) File.Delete(oldPath);
            }
            if (current.Parent != parent) Reparent(current, parent);
            else SortSiblings(current);
            SyncTree();
            FindNode(current)?.Refresh();
            if (kind is { } k) Publish(current, k, remote: true);
            return;
        }
        fresh.Parent = parent;
        if (parent is null) Workspace.Collections.Add((Folder)fresh);
        else if (fresh is Folder nf) parent.Folders.Add(nf);
        else parent.Requests.Add((RequestItem)fresh);
        SortSiblings(fresh);
        SyncTree();
        Publish(fresh, ChangeKind.Created, remote: true);
    }

    /// <summary>What changed between the live item and its fresh copy; null if nothing did. <paramref name="same"/>: content
    /// already compared (off the UI thread).</summary>
    static ChangeKind? Classify(TreeItem current, TreeItem fresh, Folder? parent, bool? same = null)
    {
        if (!(same ?? SameContent(current, fresh))) return ChangeKind.Updated;
        if (current.Name != fresh.Name) return ChangeKind.Renamed;
        if (current.Parent != parent || current.Seq != fresh.Seq || !SamePath(current.Path, fresh.Path)) return ChangeKind.Moved;
        return null;
    }

    /// <summary>Same saved content, ignoring name and position (those are Renamed / Moved).</summary>
    static bool SameContent(TreeItem a, TreeItem b)
    {
        var (name, seq) = (b.Name, b.Seq);
        (b.Name, b.Seq) = (a.Name, a.Seq);
        try { return ToJson(a) == ToJson(b); }
        finally { (b.Name, b.Seq) = (name, seq); }
    }

    internal static string ToJson(object model) => JsonSerializer.Serialize(model, model.GetType(), WorkspaceStore.Json);

    static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, WorkspaceStore.Json) ?? throw new InvalidDataException("Empty item.");

    static void CopyInto(TreeItem target, TreeItem source)
    {
        (target.Name, target.Seq, target.Description, target.Auth, target.Scripts, target.Path) =
            (source.Name, source.Seq, source.Description, source.Auth, source.Scripts, source.Path);
        switch (target, source)
        {
            case (Folder t, Folder s):
                t.Variables = s.Variables;
                break;
            case (RequestItem t, RequestItem s):
                (t.Kind, t.Method, t.Url, t.Headers, t.Body, t.Examples, t.WebSocket, t.Grpc, t.Sse, t.SocketIo, t.Settings) =
                    (s.Kind, s.Method, s.Url, s.Headers, s.Body, s.Examples, s.WebSocket, s.Grpc, s.Sse, s.SocketIo, s.Settings);
                (t.Mqtt, t.DisabledParams, t.PathVariables, t.ResponseSchemas) = (s.Mqtt, s.DisabledParams, s.PathVariables, s.ResponseSchemas);
                break;
        }
    }

    void Reparent(TreeItem item, Folder? parent)
    {
        if (item.Parent is null) Workspace.Collections.Remove((Folder)item);
        else Detach(item);
        Attach(item, parent);
    }

    void Attach(TreeItem item, Folder? parent)
    {
        item.Parent = parent;
        if (parent is null) Workspace.Collections.Add((Folder)item);
        else if (item is Folder f) parent.Folders.Add(f);
        else parent.Requests.Add((RequestItem)item);
        SortSiblings(item);
    }

    static void Detach(TreeItem item)
    {
        if (item is Folder f) f.Parent?.Folders.Remove(f);
        else if (item is RequestItem r) r.Parent?.Requests.Remove(r);
    }

    void SortSiblings(TreeItem item)
    {
        switch (item)
        {
            case Folder { Parent: null }: Workspace.Collections.Sort(BySeq); break;
            case Folder { Parent: { } p }: p.Folders.Sort(BySeq); break;
            case RequestItem { Parent: { } p }: p.Requests.Sort(BySeq); break;
        }
    }

    static int BySeq(TreeItem a, TreeItem b) =>
        a.Seq != b.Seq ? a.Seq.CompareTo(b.Seq) : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

    static void RebasePaths(Folder folder)
    {
        foreach (var r in folder.Requests) r.Path = Path.Combine(folder.Path, Path.GetFileName(r.Path));
        foreach (var f in folder.Folders)
        {
            f.Path = Path.Combine(folder.Path, Path.GetFileName(f.Path));
            RebasePaths(f);
        }
    }

    /// <summary>
    /// A remotely deleted folder can hold hundreds of files: move it into .postfree/trash (one rename, the path is free at once)
    /// and delete it on the pool. Falls back to a direct delete when the move fails (e.g. a file in it is open).
    /// </summary>
    // NOTE: trash left by a crash mid-delete stays in .postfree/ (gitignored) until removed by hand.
    void DeleteDirectory(string dir)
    {
        var trash = Path.Combine(Store.LocalPath, "trash", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
            Directory.Move(dir, trash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Directory.Delete(dir, recursive: true);
            return;
        }
        _ = Task.Run(() =>
        {
            try { Directory.Delete(trash, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* stays in the trash */ }
        });
    }

    static void WriteFile(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && File.ReadAllText(path) == json) return;
        WriteAtomic(path, json);
    }

    /// <summary>Temp file + rename, so a crash never leaves a torn file.</summary>
    internal static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    // ---- Full reload (after a git pull) ----

    /// <summary>
    /// Reconciles the live model with <paramref name="fresh"/> (a full re-read): items keep their identity by Id and are updated in place,
    /// new ones are added, missing ones deleted, each with a <see cref="WorkspaceChanged"/> (remote, except <paramref name="force"/>,
    /// which is a local "replace my tab" such as a history restore).
    /// </summary>
    /// <param name="unchanged">Ids whose saved content is the same in the live model and in <paramref name="fresh"/>, computed off
    /// the UI thread (<see cref="UnchangedContent"/>); null compares here.</param>
    internal void Reconcile(Workspace fresh, Guid? force = null, IReadOnlySet<Guid>? unchanged = null)
    {
        var before = new Dictionary<Guid, TreeItem>(_items);
        var changes = new List<(TreeItem Item, ChangeKind Kind)>();
        if (ToJson(Workspace.Info) != ToJson(fresh.Info))
        {
            Workspace.Info = fresh.Info;
            OnPropertyChanged(nameof(Name));
            Publish(fresh.Info, ChangeKind.Updated, remote: true);
        }
        var collections = fresh.Collections.Select(c => (Folder)Adopt(c, null, before, changes, unchanged)).ToList();
        Workspace.Collections.Clear();
        Workspace.Collections.AddRange(collections);
        Reindex();
        foreach (var (id, item) in before)
            if (!_items.ContainsKey(id)) changes.Add((item, ChangeKind.Deleted));

        var envChanged = Workspace.Environments.Count != fresh.Environments.Count;
        var envs = fresh.Environments.Select(e =>
        {
            if (Workspace.Environments.FirstOrDefault(x => x.Id == e.Id) is not { } cur) { envChanged = true; return e; }
            if (ToJson(cur) != ToJson(e) || cur.Path != e.Path) { envChanged = true; (cur.Name, cur.Variables, cur.Path) = (e.Name, e.Variables, e.Path); }
            return cur;
        }).ToList();
        Workspace.Environments.Clear();
        Workspace.Environments.AddRange(envs);
        Workspace.Monitors.Clear();
        Workspace.Monitors.AddRange(fresh.Monitors);

        SyncTree();
        foreach (var (item, kind) in changes)
        {
            if (kind is ChangeKind.Updated or ChangeKind.Renamed) FindNode(item)?.Refresh();
            Publish(item, kind, remote: item.Id != force);
        }
        if (envChanged)
        {
            RefreshEnvironments();
            foreach (var e in envs) Publish(e, ChangeKind.Updated, remote: true);
        }
        Publish(null, ChangeKind.Reloaded, remote: true);
    }

    /// <summary>Ids of the items in <paramref name="fresh"/> whose saved content equals the live item's (any thread).</summary>
    /// <param name="changedFiles">Full paths of the only files that changed (null: compare every item): an item at the same path
    /// whose file isn't among them is unchanged without serializing both copies (~20 µs an item).</param>
    internal static HashSet<Guid> UnchangedContent(Dictionary<Guid, TreeItem> live, Workspace fresh, IReadOnlySet<string>? changedFiles = null) =>
        [.. fresh.AllItems().Where(f => live.GetValueOrDefault(f.Id) is { } current && current.GetType() == f.GetType()
                && (changedFiles is not null && SamePath(current.Path, f.Path) && !changedFiles.Contains(Path.GetFullPath(FileOf(f))) || SameContent(current, f)))
            .Select(f => f.Id)];

    /// <summary>The file an item is saved in: a request's own file, a folder's folder.json.</summary>
    static string FileOf(TreeItem item) => item is Folder ? Path.Combine(item.Path, WorkspaceStore.FolderFile) : item.Path;

    TreeItem Adopt(TreeItem fresh, Folder? parent, Dictionary<Guid, TreeItem> before, List<(TreeItem, ChangeKind)> changes,
        IReadOnlySet<Guid>? unchanged)
    {
        var target = fresh;
        if (before.GetValueOrDefault(fresh.Id) is { } current && current.GetType() == fresh.GetType())
        {
            if (Classify(current, fresh, parent, unchanged?.Contains(fresh.Id)) is { } kind) changes.Add((current, kind));
            CopyInto(current, fresh);
            target = current;
        }
        else changes.Add((fresh, ChangeKind.Created));
        target.Parent = parent;
        if (target is Folder folder)
        {
            var source = (Folder)fresh;
            var subs = source.Folders.Select(s => (Folder)Adopt(s, folder, before, changes, unchanged)).ToList();
            var reqs = source.Requests.Select(r => (RequestItem)Adopt(r, folder, before, changes, unchanged)).ToList();
            folder.Folders.Clear();
            folder.Folders.AddRange(subs);
            folder.Requests.Clear();
            folder.Requests.AddRange(reqs);
        }
        return target;
    }
}
