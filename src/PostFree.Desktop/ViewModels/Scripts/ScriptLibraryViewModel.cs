using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>A folder or file row of the Scripts pane.</summary>
public sealed partial class ScriptNode(ScriptEntry entry) : ObservableObject
{
    public ScriptEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string Path => Entry.Path;
    public bool IsFolder => Entry.IsFolder;
    public bool IsSql => Entry.IsSql;
    public bool IsJs => !Entry.IsFolder && !Entry.IsSql;
    /// <summary>"Folder", "JavaScript" or "SQL", for the row's tooltip and screen readers.</summary>
    public string Kind => IsFolder ? "Folder" : IsSql ? "SQL script" : "JavaScript module";
    public string Tip => IsFolder ? $"scripts/{Path}" : IsSql ? $"scripts/{Path}\nDouble-click to open it in a query tab" : $"scripts/{Path}\nrequire('{ScriptLibraryViewModel.RequireName(Path)}')";
    public ObservableCollection<ScriptNode> Children { get; } = [];
    [ObservableProperty] public partial bool IsExpanded { get; set; }
}

/// <summary>
/// The workspace's script library (<see cref="WorkspaceViewModel.Scripts"/>): the scripts/ folder as a tree in the Scripts pane,
/// with JavaScript modules (request scripts load them with <c>require('scripts/…')</c>) and SQL scripts in folders. File work runs
/// on the pool one change at a time; the tree is then read again and swapped in on the UI thread, which is also how git pulls and
/// teammates' changes land (as the databases do). Expanded folders and the selection survive a reload.
/// </summary>
public sealed partial class ScriptLibraryViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;

    public ScriptLibraryViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
    }

    public WorkspaceViewModel Owner { get; }
    public ObservableCollection<ScriptNode> Roots { get; } = [];
    [ObservableProperty] public partial ScriptNode? Selected { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

    /// <summary>What request scripts pass to require for a .js file: <c>scripts/auth/login</c>.</summary>
    public static string RequireName(string path) => WorkspaceStore.ScriptsDir + "/" + (path.EndsWith(WorkspaceStore.JsScriptExt, StringComparison.OrdinalIgnoreCase) ? path[..^3] : path);

    public Task ReloadAsync() => Track(Locked(null));

    [RelayCommand] Task Reload() => ReloadAsync();

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == Owner && m.Kind == ChangeKind.Reloaded) _ = ReloadAsync();
    }

    Task Track(Task task)
    {
        _tail = _tail.IsCompleted ? task : Task.WhenAll(_tail, task);
        return task;
    }

    /// <summary>Runs <paramref name="write"/> on the pool, reads scripts/ again and rebuilds the tree; <paramref name="commit"/> queues
    /// the auto-commit. False when the disk refused (the user was told).</summary>
    async Task<bool> Locked(Action? write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            IReadOnlyList<ScriptEntry> entries;
            try
            {
                entries = await Task.Run(() =>
                {
                    write?.Invoke();
                    return Owner.Store.LoadScripts();
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _ = Ui.AlertAsync("Script library", ex.Message);
                return false;
            }
            Build(entries);
            Owner.Databases.ScriptsChanged(); // the Databases sidebar lists the SQL scripts too
            foreach (var tab in Owner.Tabs.OfType<ScriptFileTabViewModel>()) _ = tab.ReloadIfCleanAsync(); // a pull or a teammate's change
            Perf.Log($"script library load + apply ({entries.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The tree from the depth-first entries (parents come before their children).</summary>
    void Build(IReadOnlyList<ScriptEntry> entries)
    {
        HashSet<string> expanded = new(StringComparer.Ordinal);
        void Collect(IEnumerable<ScriptNode> nodes)
        {
            foreach (var n in nodes.Where(n => n.IsFolder))
            {
                if (n.IsExpanded) expanded.Add(n.Path);
                Collect(n.Children);
            }
        }
        Collect(Roots);
        var selected = Selected?.Path;
        Dictionary<string, ScriptNode> folders = new(StringComparer.Ordinal);
        List<ScriptNode> roots = [];
        ScriptNode? keep = null;
        foreach (var e in entries)
        {
            var node = new ScriptNode(e) { IsExpanded = expanded.Contains(e.Path) };
            if (e.IsFolder) folders[e.Path] = node;
            (e.Parent.Length > 0 && folders.TryGetValue(e.Parent, out var parent) ? parent.Children : (IList<ScriptNode>)roots).Add(node);
            if (e.Path == selected) keep = node;
        }
        Roots.Clear();
        foreach (var r in roots) Roots.Add(r);
        Selected = keep;
        IsEmpty = Roots.Count == 0;
    }

    internal IEnumerable<ScriptNode> All() => Roots.SelectMany(Flatten);
    static IEnumerable<ScriptNode> Flatten(ScriptNode n) => n.Children.SelectMany(Flatten).Prepend(n);

    /// <summary>The folder a new item goes in: the folder itself, a file's folder, or the library's root.</summary>
    static string FolderOf(ScriptNode? node) => node is null ? "" : node.IsFolder ? node.Path : node.Entry.Parent;

    static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>A file or folder name: trimmed, no path separators or characters the file system refuses; null when unusable.</summary>
    static string? CleanName(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name[0] == '.' || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0)
            return null;
        return name;
    }

    void Expand(string folder)
    {
        foreach (var n in All().Where(n => n.IsFolder && (folder == n.Path || folder.StartsWith(n.Path + "/", StringComparison.Ordinal)))) n.IsExpanded = true;
    }

    // ---- Commands ----

    [RelayCommand] Task NewScript(ScriptNode? at) => CreateAsync(FolderOf(at ?? Selected), sql: false);
    [RelayCommand] Task NewSqlScript(ScriptNode? at) => CreateAsync(FolderOf(at ?? Selected), sql: true);

    /// <summary>The script or folder at <paramref name="path"/> (under scripts/), or null.</summary>
    internal ScriptNode? Find(string path) => All().FirstOrDefault(n => n.Path == path);

    /// <summary>Asks for a name and creates a script in <paramref name="folder"/> (a path under scripts/, empty for the top), then opens it.</summary>
    internal async Task CreateAsync(string folder, bool sql)
    {
        var where = folder.Length == 0 ? "scripts/" : $"scripts/{folder}/";
        var hint = sql
            ? $"A SQL script in {where}. It opens in a query tab: pick a connection and run it; Save writes it back here."
            : $"A JavaScript module in {where}. Any request script can load it with require('scripts/…') and use what it exports.";
        if (CleanName(await Ui.InputAsync(sql ? "New SQL script" : "New script", hint, "Name", sql ? "query" : "helpers", "Create")) is not { } name)
            return;
        var ext = sql ? WorkspaceStore.SqlScriptExt : WorkspaceStore.JsScriptExt;
        if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) name = name[..^ext.Length];
        var path = Join(folder, name + ext);
        var code = sql
            ? "-- Pick a connection and run (Ctrl+Enter). {{$prompt \"Label\"}} asks for a value when it runs.\nSELECT 1;\n"
            : $"// Load it in a request script: const {Identifier(name)} = require('{RequireName(path)}');\n\nmodule.exports = {{\n  hello: (name) => `Hello, ${{name}}!`,\n}};\n";
        if (!await Locked(() =>
            {
                if (File.Exists(Owner.Store.ScriptFullPath(path))) throw new IOException($"scripts/{path} already exists");
                Owner.Store.SaveScript(path, code);
            }, $"Add script {path}")) return;
        Expand(folder);
        Selected = All().FirstOrDefault(n => n.Path == path);
        if (Selected is { } created) await OpenAsync(created);
    }

    /// <summary>A JavaScript identifier from a file name (auth-helpers → authHelpers), for the starter line.</summary>
    static string Identifier(string name)
    {
        var parts = name.Split(['-', '_', ' ', '.'], StringSplitOptions.RemoveEmptyEntries);
        var id = string.Concat(parts.Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
        return id.Length > 0 && (char.IsLetter(id[0]) || id[0] is '_' or '$') && id.All(c => char.IsLetterOrDigit(c) || c is '_' or '$') ? id : "lib";
    }

    [RelayCommand] Task NewFolder(ScriptNode? at) => NewFolderAsync(FolderOf(at ?? Selected));

    /// <summary>Asks for a name and creates a folder in <paramref name="parent"/> (a path under scripts/, empty for the top).</summary>
    internal async Task NewFolderAsync(string parent)
    {
        if (CleanName(await Ui.InputAsync("New folder", $"A folder in scripts/{(parent.Length == 0 ? "" : parent + "/")} for modules and SQL scripts.", "Folder name", "New folder", "Create")) is not { } name)
            return;
        var path = Join(parent, name);
        if (!await Locked(() => Owner.Store.CreateScriptFolder(path))) return; // nothing to commit: git keeps folders with their files
        Expand(path);
        Selected = All().FirstOrDefault(n => n.Path == path);
    }

    [RelayCommand]
    async Task Rename(ScriptNode? node)
    {
        if ((node ?? Selected) is not { } n) return;
        var ext = n.IsFolder ? "" : Path.GetExtension(n.Name);
        var current = n.IsFolder ? n.Name : Path.GetFileNameWithoutExtension(n.Name);
        if (CleanName(await Ui.InputAsync("Rename", n.IsFolder ? "New folder name:" : "New name (the extension stays):", "Name", current, "Rename")) is not { } name || name == current)
            return;
        if (ext.Length > 0 && name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) name = name[..^ext.Length];
        var to = Join(n.Entry.Parent, name + ext);
        if (!await Locked(() => Owner.Store.MoveScript(n.Path, to), $"Rename script {n.Path} to {to}")) return;
        Relocate(n.Path, to);
        Selected = All().FirstOrDefault(x => x.Path == to);
    }

    /// <summary>
    /// Drag and drop: moves <paramref name="dragged"/> into <paramref name="target"/>'s folder (a folder itself, a file's folder, or
    /// the top of the library when dropped on no row). Nothing happens when it is already there or a folder would go into itself.
    /// </summary>
    public Task MoveAsync(ScriptNode dragged, ScriptNode? target) => MoveAllAsync([dragged], FolderOf(target));

    /// <summary>Whether <paramref name="dragged"/> may be dropped on <paramref name="target"/> (the pane's drag feedback).</summary>
    public static bool CanMove(ScriptNode dragged, ScriptNode? target) => CanMoveTo(dragged, FolderOf(target));

    /// <summary>The pane's selected rows (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<ScriptNode> Selection { get; set; } = [];

    /// <summary>What a move of <paramref name="node"/> applies to: the selection when the row is part of it, else the row.</summary>
    public IReadOnlyList<ScriptNode> Batch(ScriptNode node) => Selection.Count > 1 && Selection.Contains(node) ? Selection : [node];

    /// <summary>Several rows dropped on <paramref name="target"/>: allowed when none is a folder going into itself and one at least moves.</summary>
    public static bool CanMove(IReadOnlyList<ScriptNode> dragged, ScriptNode? target)
    {
        var folder = FolderOf(target);
        if (dragged.Any(d => d.IsFolder && (folder == d.Path || folder.StartsWith(d.Path + "/", StringComparison.Ordinal)))) return false;
        return Outermost(dragged).Any(d => CanMoveTo(d, folder));
    }

    public Task MoveAsync(IReadOnlyList<ScriptNode> dragged, ScriptNode? target) => CanMove(dragged, target) ? MoveAllAsync(dragged, FolderOf(target)) : Task.CompletedTask;

    /// <summary>The rows not inside another of them (a file in a moved folder goes with it).</summary>
    static List<ScriptNode> Outermost(IReadOnlyList<ScriptNode> nodes) =>
        [.. nodes.Where(n => !nodes.Any(o => o != n && o.IsFolder && n.Path.StartsWith(o.Path + "/", StringComparison.Ordinal)))];

    /// <summary>Moves each row that changes place into <paramref name="folder"/>, one after another (their commits merge into one).</summary>
    async Task MoveAllAsync(IReadOnlyList<ScriptNode> nodes, string folder)
    {
        foreach (var n in Outermost(nodes).Where(n => CanMoveTo(n, folder)).ToList())
            if (Find(n.Path) is { } current) await MoveToFolderAsync(current, folder);
    }

    static bool CanMoveTo(ScriptNode dragged, string folder) =>
        folder != dragged.Entry.Parent && !(dragged.IsFolder && (folder == dragged.Path || folder.StartsWith(dragged.Path + "/", StringComparison.Ordinal)));

    async Task MoveToFolderAsync(ScriptNode dragged, string folder)
    {
        if (!CanMoveTo(dragged, folder)) return;
        var to = Join(folder, dragged.Name);
        var where = folder.Length == 0 ? "scripts/" : $"scripts/{folder}/";
        if (!await Locked(() => Owner.Store.MoveScript(dragged.Path, to), $"Move script {dragged.Path} to {where}")) return;
        Relocate(dragged.Path, to);
        Expand(folder);
        Selected = All().FirstOrDefault(x => x.Path == to);
    }

    /// <summary>The keyboard way to move: asks for the folder (a path under scripts/, made if missing; empty for the top); the selection moves together.</summary>
    [RelayCommand]
    async Task MoveTo(ScriptNode? node)
    {
        if ((node ?? Selected) is not { } n) return;
        var batch = Batch(n);
        var folders = string.Join(", ", All().Where(x => x.IsFolder && x != n).Select(x => x.Path).Take(8));
        if (await Ui.InputAsync("Move to folder", $"Folder under scripts/ to move {n.Name} into, such as auth/tokens (empty: the top of the library)."
                + (folders.Length > 0 ? $"\nFolders: {folders}" : ""), "Folder", n.Entry.Parent, "Move") is not { } typed) return;
        var parts = typed.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Any(p => CleanName(p) is null))
        {
            _ = Ui.AlertAsync("Move to folder", $"'{typed}' isn't a folder name: use names separated by /, without . or ..");
            return;
        }
        var folder = string.Join('/', parts);
        if (batch.Any(d => d.IsFolder && (folder == d.Path || folder.StartsWith(d.Path + "/", StringComparison.Ordinal))))
        {
            _ = Ui.AlertAsync("Move to folder", "A folder can't go into itself.");
            return;
        }
        await MoveAllAsync(batch, folder);
    }

    /// <summary>What request scripts can require: every module's name (<c>scripts/auth/login</c>), for autocomplete.</summary>
    public IReadOnlyList<string> ModuleNames() => [.. All().Where(n => n.IsJs).Select(n => RequireName(n.Path))];

    /// <summary>Open tabs of a renamed file, or of files in a renamed folder, follow it.</summary>
    void Relocate(string from, string to)
    {
        string? Moved(string path) => path == from ? to : path.StartsWith(from + "/", StringComparison.Ordinal) ? to + path[from.Length..] : null;
        foreach (var tab in Owner.Tabs.OfType<ScriptFileTabViewModel>())
            if (Moved(tab.Path) is { } now) tab.Relocate(now);
        foreach (var tab in Owner.Tabs.OfType<SqlQueryTabViewModel>())
            if (tab.Saved is { Path.Length: > 0 } q && Owner.Store.IsScriptsPath(q.Path) && Moved(Owner.Store.ScriptRelativePath(q.Path)) is { } now)
                tab.Relocate(Owner.Store.ScriptFullPath(now));
    }

    [RelayCommand]
    async Task Delete(ScriptNode? node)
    {
        if ((node ?? Selected) is not { } n) return;
        var what = n.IsFolder ? $"the folder scripts/{n.Path} and everything in it" : $"scripts/{n.Path}";
        if (!await Ui.ConfirmAsync("Delete script", $"Delete {what}? Request scripts that require it will fail.", "Delete", danger: true)) return;
        if (!await Locked(() => Owner.Store.DeleteScript(n.Path), $"Delete script {n.Path}")) return;
        // Clean tabs of what was deleted close; one with edits stays open, and saving it writes the file again.
        bool Gone(string path) => path == n.Path || path.StartsWith(n.Path + "/", StringComparison.Ordinal);
        foreach (var tab in Owner.Tabs.OfType<ScriptFileTabViewModel>().Where(t => !t.IsDirty && Gone(t.Path)).ToList()) _ = Owner.CloseTabAsync(tab);
    }

    /// <summary>Double-click / Enter: a folder opens or closes, a module opens in its editor, a SQL script in a query tab.</summary>
    [RelayCommand]
    Task Open(ScriptNode? node)
    {
        if ((node ?? Selected) is not { } n) return Task.CompletedTask;
        if (!n.IsFolder) return OpenAsync(n);
        n.IsExpanded = !n.IsExpanded;
        return Task.CompletedTask;
    }

    Task OpenAsync(ScriptNode n) => n.IsSql ? Owner.OpenSqlScriptAsync(n.Path) : Owner.OpenScriptAsync(n.Path);

    [RelayCommand]
    Task CopyRequire(ScriptNode? node) =>
        (node ?? Selected) is { IsJs: true } n ? Ui.CopyTextAsync($"require('{RequireName(n.Path)}')") : Task.CompletedTask;
}
