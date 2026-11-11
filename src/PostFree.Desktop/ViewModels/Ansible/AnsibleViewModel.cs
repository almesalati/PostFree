using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Ansible;
using PostFree.Core.Storage;
using YamlDotNet.Core;

namespace PostFree.Desktop.ViewModels;

public enum AnsibleNodeKind { Section, Playbook, Inventory, Role, Folder }

/// <summary>A row of the Ansible pane: a section (Playbooks, Inventories, Roles), a playbook folder, or a file in it.</summary>
public sealed partial class AnsibleNode(AnsibleNodeKind kind, string name, AnsibleFile? file, AnsibleFileKind section) : ObservableObject
{
    public AnsibleNodeKind Kind { get; } = kind;
    public string Name { get; } = name;
    public AnsibleFile? File { get; } = file;
    /// <summary>What the section holds, or what the file is.</summary>
    public AnsibleFileKind Section { get; } = section;
    public string? Path => File?.Path;
    public bool IsSection => Kind == AnsibleNodeKind.Section;
    public bool IsPlaybook => Kind == AnsibleNodeKind.Playbook;
    public bool IsInventory => Kind == AnsibleNodeKind.Inventory;
    public bool IsRole => Kind == AnsibleNodeKind.Role;
    /// <summary>A folder of playbooks under ansible/.</summary>
    public bool IsFolder => Kind == AnsibleNodeKind.Folder;
    /// <summary>A folder icon: a section or a playbook folder.</summary>
    public bool ShowsFolder => Kind is AnsibleNodeKind.Section or AnsibleNodeKind.Folder;
    public string Tip => File is null ? Name : $"ansible/{File.Path}";
    public string KindName => Kind switch
    {
        AnsibleNodeKind.Playbook => "Playbook", AnsibleNodeKind.Inventory => "Inventory", AnsibleNodeKind.Role => "Role", AnsibleNodeKind.Folder => "Folder", _ => "Section",
    };
    public ObservableCollection<AnsibleNode> Children { get; } = [];
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;
}

/// <summary>
/// The workspace's Ansible project (<see cref="WorkspaceViewModel.Ansible"/>): the ansible/ folder as the Ansible pane's tree
/// (playbooks, inventories, roles), the shared validation context (inventory variables, roles), and the commands that create,
/// rename, delete, import, run and export. File work runs on the pool one change at a time; the tree is then read again and swapped in
/// on the UI thread, which is also how git pulls and teammates' changes land (as the script library does).
/// </summary>
public sealed partial class AnsibleViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly SemaphoreSlim _gate = new(1, 1);
    Task _tail = Task.CompletedTask;
    Task<AnsibleContext>? _context;

    public AnsibleViewModel(WorkspaceViewModel owner)
    {
        Owner = owner;
        WeakReferenceMessenger.Default.Register(this);
        PlaybooksSection = new(AnsibleNodeKind.Section, "Playbooks", null, AnsibleFileKind.Playbook);
        Roots = [PlaybooksSection, new(AnsibleNodeKind.Section, "Inventories", null, AnsibleFileKind.Inventory),
            new(AnsibleNodeKind.Section, "Roles", null, AnsibleFileKind.Role)];
        owner.Pins.Changed += key => { if (Files.Count > 0 && key.StartsWith(Pins.PlaybookKind, StringComparison.Ordinal)) Build(Files); };
    }

    public WorkspaceViewModel Owner { get; }
    /// <summary>The sections: Playbooks, Inventories, Roles, and Pinned at the top while this user has pinned playbooks.</summary>
    public ObservableCollection<AnsibleNode> Roots { get; }
    public AnsibleNode PlaybooksSection { get; }
    /// <summary>The pinned playbooks (copies; each stays in its folder too). Its kind is no playbook folder, so nothing drops on it.</summary>
    readonly AnsibleNode _pinned = new(AnsibleNodeKind.Section, "Pinned", null, AnsibleFileKind.PlaybookFolder);

    public bool IsPinned(AnsibleNode node) => node is { IsPlaybook: true, Path: { } p } && Owner.Pins.IsPinned(Pins.Playbook(p));

    [RelayCommand] void TogglePin(AnsibleNode? node) { if (node is { IsPlaybook: true, Path: { } p }) Owner.Pins.Toggle(Pins.Playbook(p)); }
    public IReadOnlyList<AnsibleFile> Files { get; private set; } = [];
    [ObservableProperty] public partial AnsibleNode? Selected { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;

    /// <summary>The inventories (run tab's picker), as paths under ansible/.</summary>
    public IEnumerable<string> Inventories => Files.Where(f => f.Kind == AnsibleFileKind.Inventory).Select(f => f.Path);
    public IEnumerable<string> RoleNames => Files.Where(f => f.Kind == AnsibleFileKind.Role).Select(f => f.Name);

    /// <summary>The tree was read again (UI thread): open tabs re-validate.</summary>
    public event Action? TreeChanged;

    /// <summary>Completes when queued file work has finished.</summary>
    public Task WhenIdle => _tail;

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

    /// <summary>Runs <paramref name="write"/> on the pool, reads ansible/ again and rebuilds the tree; <paramref name="commit"/> queues the
    /// auto-commit. False when the disk refused (the user was told).</summary>
    internal async Task<bool> Locked(Action? write, string? commit = null)
    {
        await _gate.WaitAsync();
        try
        {
            var t0 = Perf.Now;
            IReadOnlyList<AnsibleFile> files;
            try
            {
                files = await Task.Run(() =>
                {
                    write?.Invoke();
                    return Owner.Store.LoadAnsible();
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlException or InvalidDataException)
            {
                _ = Ui.AlertAsync("Ansible", ex.Message);
                return false;
            }
            Build(files);
            _context = null;
            TreeChanged?.Invoke();
            foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>()) _ = tab.ReloadIfCleanAsync();
            Perf.Log($"ansible load + apply ({files.Count})", t0);
            if (commit is not null) Owner.Changed(commit);
            return true;
        }
        finally { _gate.Release(); }
    }

    void Build(IReadOnlyList<AnsibleFile> files)
    {
        var selected = Selected?.Path;
        // Folders keep being open or closed across reloads.
        var closed = All().Where(n => n is { IsFolder: true, IsExpanded: false }).Select(n => n.Path!).ToHashSet(StringComparer.Ordinal);
        Files = files;
        _pinned.Children.Clear();
        foreach (var f in files.Where(f => f.Kind == AnsibleFileKind.Playbook && Owner.Pins.IsPinned(Pins.Playbook(f.Path))))
            _pinned.Children.Add(new AnsibleNode(AnsibleNodeKind.Playbook, f.Name, f, f.Kind));
        if (_pinned.Children.Count > 0 && !Roots.Contains(_pinned)) Roots.Insert(0, _pinned);
        else if (_pinned.Children.Count == 0) Roots.Remove(_pinned);
        foreach (var section in Roots)
        {
            if (section == _pinned) continue;
            section.Children.Clear();
            if (section.Section == AnsibleFileKind.Playbook)
            {
                // Folders first at each level, then the playbooks filed there.
                Dictionary<string, AnsibleNode> folders = new(StringComparer.Ordinal);
                ObservableCollection<AnsibleNode> Into(string folder) => folder.Length == 0 ? section.Children : folders.TryGetValue(folder, out var f) ? f.Children : section.Children;
                foreach (var f in files.Where(f => f.Kind == AnsibleFileKind.PlaybookFolder))
                {
                    var node = new AnsibleNode(AnsibleNodeKind.Folder, f.Name, f, AnsibleFileKind.Playbook) { IsExpanded = !closed.Contains(f.Path) };
                    folders[f.Path] = node;
                    Into(f.Folder).Add(node);
                }
                foreach (var f in files.Where(f => f.Kind == AnsibleFileKind.Playbook))
                    Into(f.Folder).Add(new AnsibleNode(AnsibleNodeKind.Playbook, f.Name, f, f.Kind));
                continue;
            }
            foreach (var f in files.Where(f => f.Kind == section.Section))
                section.Children.Add(new AnsibleNode(f.Kind == AnsibleFileKind.Inventory ? AnsibleNodeKind.Inventory : AnsibleNodeKind.Role, f.Name, f, f.Kind));
        }
        Selected = selected is null ? null : Find(selected);
        IsEmpty = files.Count == 0;
        OnPropertyChanged(nameof(Inventories));
    }

    /// <summary>Every row below the sections, depth-first.</summary>
    IEnumerable<AnsibleNode> All()
    {
        static IEnumerable<AnsibleNode> Walk(AnsibleNode n) => n.Children.SelectMany(Walk).Prepend(n);
        return Roots.Where(r => r != _pinned).Append(_pinned).SelectMany(r => r.Children).SelectMany(Walk); // a pinned copy last: Find returns the row in its folder
    }

    // ---- Validation context (shared by the tabs) ----

    /// <summary>The inventories' variables and the roles, read on the pool once per tree load.</summary>
    public Task<AnsibleContext> ContextAsync() => _context ??= Task.Run(() =>
    {
        HashSet<string> vars = new(StringComparer.Ordinal);
        Dictionary<string, AnsibleRole> roles = new(StringComparer.Ordinal);
        foreach (var f in Files)
        {
            try
            {
                if (f.Kind == AnsibleFileKind.Inventory) vars.UnionWith(AnsibleInventory.Parse(Owner.Store.ReadAnsible(f.Path)).VarNames());
                else if (f.Kind == AnsibleFileKind.Role) roles[f.Name] = Owner.Store.LoadRole(f.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlException or InvalidDataException) { }
        }
        var store = Owner.Store;
        return new AnsibleContext
        {
            InventoryVars = vars, Roles = roles,
            VarsFile = file =>
            {
                try { return file.Contains("{{", StringComparison.Ordinal) ? null : [.. AnsibleVariables.Keys(AnsibleVarsFile.Parse(store.ReadAnsible(file)).Vars)]; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or YamlException or InvalidDataException) { return null; }
            },
        };
    });

    /// <summary>Where hosts can be imported from into an inventory: the infrastructure inventory and the saved SSH hosts.</summary>
    public IReadOnlyList<IAnsibleInventorySource> InventorySources() => [new InfraInventorySource(Owner.Infra.Inventory), Owner.Hosts.InventorySource()];

    // ---- Names ----

    /// <summary>A file or role name: trimmed, without path separators, dots at the start or characters the file system refuses.</summary>
    internal static string? CleanName(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name[0] == '.' || name.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0) return null;
        return name;
    }

    static string WithYml(string name) => WorkspaceStore.IsYamlFile(name) ? name : name + ".yml";

    // ---- Commands ----

    /// <summary>The playbook folder a new playbook or folder goes in: a folder row, a playbook's folder, else the top of ansible/.</summary>
    static string FolderOf(AnsibleNode? node) => node switch
    {
        { IsFolder: true, Path: { } p } => p,
        { IsPlaybook: true, File: { } f } => f.Folder,
        _ => "",
    };

    static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>A new playbook: in the chosen folder; a name with slashes ("web/deploy") files it in folders made as needed.</summary>
    [RelayCommand]
    async Task NewPlaybook(AnsibleNode? at)
    {
        var folder = FolderOf(at ?? Selected);
        var where = folder.Length == 0 ? "ansible/" : $"ansible/{folder}/";
        if (await Ui.InputAsync("New playbook", $"A playbook in {where}: plays of tasks run against hosts. Build it here; it's a plain Ansible YAML file. "
                + "Use slashes to file it in folders (web/deploy).", "Name", "site", "Create") is not { } typed) return;
        var slash = typed.Replace('\\', '/').LastIndexOf('/');
        var sub = slash < 0 ? "" : WorkspaceStore.CleanFolder(typed[..slash]);
        if (sub is null || CleanName(typed[(slash + 1)..]) is not { } name || sub.Split('/').Any(WorkspaceStore.IsReservedAnsibleDir))
        {
            _ = Ui.AlertAsync("New playbook", $"'{typed}' isn't a playbook name: use folder names separated by /, not Ansible's own (roles, group_vars…).");
            return;
        }
        var path = Join(Join(folder, sub), WithYml(name));
        var book = new AnsiblePlaybook();
        book.Plays.Add(AnsiblePlay.New(Path.GetFileNameWithoutExtension(path)));
        await CreateAsync(path, book.ToYaml(), $"Add playbook ansible/{path}");
    }

    /// <summary>A folder for playbooks: in the chosen folder, else at the top of ansible/.</summary>
    [RelayCommand]
    async Task NewFolder(AnsibleNode? at)
    {
        var parent = FolderOf(at ?? Selected);
        if (CleanName(await Ui.InputAsync("New folder", $"A folder for playbooks in ansible/{(parent.Length == 0 ? "" : parent + "/")}. Runs find roles/ from any folder.",
                "Folder name", "web", "Create")) is not { } name) return;
        if (WorkspaceStore.IsReservedAnsibleDir(name))
        {
            _ = Ui.AlertAsync("New folder", $"{name} is one of Ansible's own folders; pick another name.");
            return;
        }
        var path = Join(parent, name);
        if (!await Locked(() =>
            {
                if (Owner.Store.AnsibleExists(path)) throw new IOException($"ansible/{path} already exists");
                Owner.Store.CreateAnsibleFolder(path);
            })) return; // nothing to commit: git keeps folders with their files
        Selected = Find(path);
    }

    [RelayCommand]
    async Task NewInventory()
    {
        if (CleanName(await Ui.InputAsync("New inventory", "A YAML inventory in ansible/inventory/: groups of hosts and their variables.", "Name", "hosts", "Create")) is not { } name) return;
        var path = $"{WorkspaceStore.AnsibleInventoryDir}/{WithYml(name)}";
        await CreateAsync(path, AnsibleInventory.New().ToYaml(), $"Add inventory ansible/{path}");
    }

    [RelayCommand]
    async Task NewRole()
    {
        if (CleanName(await Ui.InputAsync("New role", "A role in ansible/roles/: tasks, handlers, defaults, templates and files a play can reuse.", "Name", "common", "Create")) is not { } name) return;
        var path = $"{WorkspaceStore.AnsibleRolesDir}/{name}";
        if (!await Locked(() =>
            {
                if (Owner.Store.AnsibleExists(path)) throw new IOException($"ansible/{path} already exists");
                Owner.Store.SaveAnsible($"{path}/{AnsibleRole.TasksFile}", AnsibleTaskFile.ToYaml([]));
            }, $"Add role {name}")) return;
        await OpenAsync(Find(path));
    }

    async Task CreateAsync(string path, string text, string commit)
    {
        if (!await Locked(() =>
            {
                if (Owner.Store.AnsibleExists(path)) throw new IOException($"ansible/{path} already exists");
                Owner.Store.SaveAnsible(path, text);
            }, commit)) return;
        await OpenAsync(Find(path));
    }

    /// <summary>
    /// Adds the samples (<see cref="AnsibleSamples"/>) that aren't there yet, in one commit, and opens the first playbook. A file
    /// of the same name already in ansible/ is left as it is.
    /// </summary>
    [RelayCommand]
    async Task AddSamples()
    {
        var files = AnsibleSamples.Files();
        var added = 0;
        if (!await Locked(() =>
            {
                foreach (var (path, text) in files)
                {
                    if (Owner.Store.AnsibleExists(path)) continue;
                    Owner.Store.SaveAnsible(path, text);
                    added++;
                }
            }, "Add Ansible samples")) return;
        Owner.Notice = added == 0 ? "The Ansible samples are already in ansible/." : $"Added {added} Ansible sample file{(added == 1 ? "" : "s")} to ansible/.";
        await OpenAsync(Find(files[0].Path));
    }

    AnsibleNode? Find(string path) => All().FirstOrDefault(n => n.Path == path);

    /// <summary>Imports playbooks (or inventories, by their shape) from YAML files: checked, then copied into ansible/ as they are.</summary>
    [RelayCommand]
    async Task Import()
    {
        var files = await Ui.PickOpenFilesAsync("Import Ansible YAML", "Ansible YAML (*.yml;*.yaml)|*.yml;*.yaml|All files|*.*");
        if (files.Count == 0) return;
        List<string> imported = [];
        await Locked(() =>
        {
            foreach (var file in files)
            {
                var text = File.ReadAllText(file);
                var name = Path.GetFileName(file);
                string target;
                try
                {
                    AnsiblePlaybook.Parse(text);
                    target = name;
                }
                catch (InvalidDataException)
                {
                    AnsibleInventory.Parse(text); // not a playbook: an inventory, or the error says why not
                    target = $"{WorkspaceStore.AnsibleInventoryDir}/{name}";
                }
                for (var n = 2; Owner.Store.AnsibleExists(target); n++)
                    target = Path.ChangeExtension(target, null) + $" ({n})" + Path.GetExtension(name);
                Owner.Store.SaveAnsible(target, text);
                imported.Add(target);
            }
        }, $"Import {string.Join(", ", files.Select(Path.GetFileName))} into ansible/");
        if (imported.Count > 0) await OpenAsync(Find(imported[0]));
    }

    /// <summary>Double-click / Enter: opens the playbook, inventory or role editor (a section or folder opens or closes).</summary>
    [RelayCommand]
    public Task Open(AnsibleNode? node) => OpenAsync(node ?? Selected);

    Task OpenAsync(AnsibleNode? n)
    {
        if (n is null) return Task.CompletedTask;
        Selected = n;
        switch (n.Kind)
        {
            case AnsibleNodeKind.Section or AnsibleNodeKind.Folder: n.IsExpanded = !n.IsExpanded; return Task.CompletedTask;
            case AnsibleNodeKind.Playbook: return Owner.OpenAnsiblePlaybookAsync(n.Path!);
            case AnsibleNodeKind.Inventory: return Owner.OpenAnsibleInventoryAsync(n.Path!);
            default: return Owner.OpenAnsibleRoleAsync(n.Name);
        }
    }

    // NOTE: renaming a role renames its folder only; plays that name it keep the old name (the validation flags them). Rewriting
    // every playbook's roles: entries is the upgrade.
    [RelayCommand]
    async Task Rename(AnsibleNode? node)
    {
        if ((node ?? Selected) is not { File: { } file } n) return;
        if (CleanName(await Ui.InputAsync("Rename", n.IsRole ? "New role name (plays that name the role need the new name):" : "New name:", "Name", n.Name, "Rename")) is not { } name
            || name == n.Name) return;
        if (n.IsFolder && WorkspaceStore.IsReservedAnsibleDir(name))
        {
            _ = Ui.AlertAsync("Rename", $"{name} is one of Ansible's own folders; pick another name.");
            return;
        }
        var dir = file.Path.LastIndexOf('/') is var i and > 0 ? file.Path[..(i + 1)] : "";
        var to = n.IsRole || n.IsFolder ? dir + name : dir + (WorkspaceStore.IsYamlFile(name) ? name : name + Path.GetExtension(file.Path));
        await MoveFileAsync(file.Path, to, $"Rename ansible/{file.Path} to ansible/{to}");
    }

    /// <summary>Moves a playbook, folder or role within ansible/; open editors and run tabs of it (or of files in the folder) follow.</summary>
    async Task MoveFileAsync(string from, string to, string commit)
    {
        if (!await Locked(() => Owner.Store.MoveAnsible(from, to), commit)) return;
        string? Moved(string path) => path == from ? to : path.StartsWith(from + "/", StringComparison.Ordinal) ? to + path[from.Length..] : null;
        foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>().ToList())
            if (tab.Path is { } p && Moved(p) is { } moved) tab.Relocate(moved);
        foreach (var run in Owner.Tabs.OfType<AnsibleRunTabViewModel>().ToList())
            if (run.Playbook is { } p && Moved(p) is { } moved) run.Playbook = moved;
        Selected = Find(to);
    }

    [RelayCommand]
    async Task Delete(AnsibleNode? node)
    {
        if ((node ?? Selected) is not { File: { } file } n) return;
        if (!await Ui.ConfirmAsync($"Delete {n.KindName.ToLowerInvariant()}", $"Delete ansible/{file.Path}{(n.IsRole || n.IsFolder ? " and everything in it" : "")}?", "Delete", danger: true)) return;
        if (!await Locked(() => Owner.Store.DeleteAnsible(file.Path), $"Delete ansible/{file.Path}")) return;
        foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>().Where(t => !t.IsDirty && (t.Path == file.Path || t.Path?.StartsWith(file.Path + "/", StringComparison.Ordinal) == true)).ToList())
            _ = Owner.CloseTabAsync(tab);
    }

    [RelayCommand]
    void Run(AnsibleNode? node)
    {
        if ((node ?? Selected) is { IsPlaybook: true, Path: { } path }) Owner.OpenAnsibleRun(path);
    }

    [RelayCommand]
    Task Export(AnsibleNode? node) => (node ?? Selected) is { IsPlaybook: true, Path: { } path } ? ExportAsync(path) : Task.CompletedTask;

    /// <summary>Writes the playbook and what it needs (roles, inventories, vars and task files, an ansible.cfg) to a zip.</summary>
    public async Task ExportAsync(string playbook)
    {
        if (await Ui.PickSaveFileAsync("Export playbook", Path.GetFileNameWithoutExtension(playbook) + ".zip", "Zip archive (*.zip)|*.zip") is not { } zip) return;
        var dir = Owner.Store.AnsiblePath;
        var inventory = Inventories.FirstOrDefault();
        try
        {
            await Task.Run(() => AnsibleExport.ToZip(dir, playbook, inventory, zip));
            Owner.Notice = $"Exported ansible/{playbook} with its roles and inventories to {zip}. Unzip it and run ansible-playbook {playbook} there.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ = Ui.AlertAsync("Export playbook", ex.Message);
        }
    }

    /// <summary>
    /// Drag and drop: a role dropped on a playbook is added to its first play (to the open tab's edits when it is open); a playbook or
    /// playbook folder dropped on a folder (or a playbook in it) moves there, on the Playbooks section to the top of ansible/.
    /// </summary>
    public static bool CanMove(AnsibleNode dragged, AnsibleNode? target) =>
        dragged.IsRole ? target is { IsPlaybook: true } : FileTarget(dragged, target) is not null;

    /// <summary>The folder a playbook or folder dropped on <paramref name="target"/> goes to; null when it can't go there.</summary>
    static string? FileTarget(AnsibleNode dragged, AnsibleNode? target)
    {
        if (dragged is not { IsPlaybook: true } and not { IsFolder: true } || dragged.File is not { } file) return null;
        string? folder = target switch
        {
            { IsSection: true, Section: AnsibleFileKind.Playbook } => "",
            { IsFolder: true, Path: { } p } => p,
            { IsPlaybook: true, File: { } f } => f.Folder,
            _ => null,
        };
        if (folder is null || folder == file.Folder) return null;
        if (dragged.IsFolder && (folder == file.Path || folder.StartsWith(file.Path + "/", StringComparison.Ordinal))) return null; // not into itself
        return folder;
    }

    /// <summary>Move to ▸ for playbooks and folders: the top of ansible/ and every playbook folder they can go to.</summary>
    public IReadOnlyList<(string Label, string Folder)> MoveTargets(IReadOnlyList<AnsibleNode> nodes) =>
        nodes.Count > 0 && nodes.All(n => n is { IsPlaybook: true } or { IsFolder: true })
            ? [.. Files.Where(f => f.Kind == AnsibleFileKind.PlaybookFolder).Select(f => f.Path).Prepend("")
                .Where(f => CanMove(nodes, f.Length == 0 ? PlaybooksSection : Find(f))).Select(f => (f.Length == 0 ? "Top of ansible/" : f, f))]
            : [];

    public IReadOnlyList<(string Label, string Folder)> MoveTargets(AnsibleNode node) => MoveTargets([node]);

    /// <summary>Move to for several: each that changes place (their commits merge into one).</summary>
    public async Task MoveToFolderAsync(IReadOnlyList<AnsibleNode> nodes, string folder)
    {
        foreach (var n in Outermost(nodes).ToList())
            if (n.File is { } f && (n.IsFolder ? f.Path[..Math.Max(0, f.Path.LastIndexOf('/'))] : f.Folder) != folder) await MoveToFolderAsync(n, folder);
    }

    /// <summary>The pane's selected rows (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<AnsibleNode> Selection { get; set; } = [];

    /// <summary>What a move of <paramref name="node"/> applies to: the selected playbooks and folders when the row is one of them, else the row.</summary>
    public IReadOnlyList<AnsibleNode> Batch(AnsibleNode node) =>
        Selection.Count > 1 && Selection.Contains(node) ? [.. Selection.Where(n => n.IsPlaybook || n.IsFolder)] : [node];

    /// <summary>The rows not inside another of them (a playbook in a moved folder goes with it).</summary>
    static List<AnsibleNode> Outermost(IReadOnlyList<AnsibleNode> nodes) =>
        [.. nodes.Where(n => !nodes.Any(o => o != n && o.IsFolder && n.Path is { } p && p.StartsWith(o.Path + "/", StringComparison.Ordinal)))];

    /// <summary>Several playbooks and folders dropped on <paramref name="target"/>: none into itself, one at least moves.</summary>
    public static bool CanMove(IReadOnlyList<AnsibleNode> dragged, AnsibleNode? target)
    {
        if (dragged is [var one]) return CanMove(one, target);
        if (dragged.Count == 0 || dragged.Any(d => d is not ({ IsPlaybook: true } or { IsFolder: true }))) return false;
        string? folder = target switch
        {
            { IsSection: true, Section: AnsibleFileKind.Playbook } => "",
            { IsFolder: true, Path: { } p } => p,
            { IsPlaybook: true, File: { } f } => f.Folder,
            _ => null,
        };
        if (folder is null || dragged.Any(d => d.IsFolder && (folder == d.Path || folder.StartsWith(d.Path + "/", StringComparison.Ordinal)))) return false;
        return Outermost(dragged).Any(d => FileTarget(d, target) is not null);
    }

    /// <summary>Moves playbooks and folders dropped on <paramref name="target"/> (a role on a playbook joins its first play).</summary>
    public async Task MoveAsync(IReadOnlyList<AnsibleNode> dragged, AnsibleNode? target)
    {
        if (dragged is [var one]) { await MoveAsync(one, target); return; }
        if (!CanMove(dragged, target)) return;
        foreach (var d in Outermost(dragged).ToList())
            if (FileTarget(d, target) is { } folder) await MoveToFolderAsync(d, folder);
    }

    /// <summary>Moves a playbook or folder into <paramref name="folder"/> ("" for the top of ansible/).</summary>
    public Task MoveToFolderAsync(AnsibleNode node, string folder) =>
        node.File is { } file ? MoveFileAsync(file.Path, Join(folder, file.Path[(file.Path.LastIndexOf('/') + 1)..]),
            $"Move ansible/{file.Path} to ansible/{(folder.Length == 0 ? "" : folder + "/")}") : Task.CompletedTask;

    public async Task MoveAsync(AnsibleNode dragged, AnsibleNode? target)
    {
        if (!CanMove(dragged, target)) return;
        if (!dragged.IsRole)
        {
            await MoveToFolderAsync(dragged, FileTarget(dragged, target)!);
            return;
        }
        var path = target!.Path!;
        if (Owner.Tabs.OfType<PlaybookTabViewModel>().FirstOrDefault(t => t.Path == path) is { } open)
        {
            open.AddRole(dragged.Name);
            Owner.SelectedTab = open;
            return;
        }
        var role = dragged.Name;
        await Locked(() =>
        {
            var book = AnsiblePlaybook.Parse(Owner.Store.ReadAnsible(path));
            if (book.Plays.FirstOrDefault(p => !p.IsImport) is { } play && play.AddRole(role)) Owner.Store.SaveAnsible(path, book.ToYaml());
        }, $"Add role {role} to ansible/{path}");
    }

    internal void Close() => WeakReferenceMessenger.Default.UnregisterAll(this);
}
