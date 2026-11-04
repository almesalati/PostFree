using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Ansible;
using PostFree.Core.Storage;
using YamlDotNet.Core;

namespace PostFree.Desktop.ViewModels;

public enum AnsibleNodeKind { Section, Playbook, Inventory, Role }

/// <summary>A row of the Ansible pane: a section (Playbooks, Inventories, Roles) or a file in it.</summary>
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
    public string Tip => File is null ? Name : $"ansible/{File.Path}";
    public string KindName => Kind switch { AnsibleNodeKind.Playbook => "Playbook", AnsibleNodeKind.Inventory => "Inventory", AnsibleNodeKind.Role => "Role", _ => "Section" };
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
        Roots = [new(AnsibleNodeKind.Section, "Playbooks", null, AnsibleFileKind.Playbook), new(AnsibleNodeKind.Section, "Inventories", null, AnsibleFileKind.Inventory),
            new(AnsibleNodeKind.Section, "Roles", null, AnsibleFileKind.Role)];
    }

    public WorkspaceViewModel Owner { get; }
    public IReadOnlyList<AnsibleNode> Roots { get; }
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
        Files = files;
        AnsibleNode? keep = null;
        foreach (var section in Roots)
        {
            section.Children.Clear();
            foreach (var f in files.Where(f => f.Kind == section.Section))
            {
                var node = new AnsibleNode(f.Kind switch { AnsibleFileKind.Playbook => AnsibleNodeKind.Playbook, AnsibleFileKind.Inventory => AnsibleNodeKind.Inventory, _ => AnsibleNodeKind.Role },
                    f.Name, f, f.Kind);
                section.Children.Add(node);
                if (f.Path == selected) keep = node;
            }
        }
        Selected = keep;
        IsEmpty = files.Count == 0;
        OnPropertyChanged(nameof(Inventories));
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

    [RelayCommand]
    async Task NewPlaybook()
    {
        if (CleanName(await Ui.InputAsync("New playbook", "A playbook in ansible/: plays of tasks run against hosts. Build it here; it's a plain Ansible YAML file.",
                "Name", "site", "Create")) is not { } name) return;
        var path = WithYml(name);
        var book = new AnsiblePlaybook();
        book.Plays.Add(AnsiblePlay.New(Path.GetFileNameWithoutExtension(path)));
        await CreateAsync(path, book.ToYaml(), $"Add playbook ansible/{path}");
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

    AnsibleNode? Find(string path) => Roots.SelectMany(r => r.Children).FirstOrDefault(n => n.Path == path);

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

    /// <summary>Double-click / Enter: opens the playbook, inventory or role editor (a section opens or closes).</summary>
    [RelayCommand]
    public Task Open(AnsibleNode? node) => OpenAsync(node ?? Selected);

    Task OpenAsync(AnsibleNode? n)
    {
        if (n is null) return Task.CompletedTask;
        Selected = n;
        switch (n.Kind)
        {
            case AnsibleNodeKind.Section: n.IsExpanded = !n.IsExpanded; return Task.CompletedTask;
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
        var dir = file.Path.LastIndexOf('/') is var i and > 0 ? file.Path[..(i + 1)] : "";
        var to = n.IsRole ? dir + name : dir + (WorkspaceStore.IsYamlFile(name) ? name : name + Path.GetExtension(file.Path));
        if (!await Locked(() => Owner.Store.MoveAnsible(file.Path, to), $"Rename ansible/{file.Path} to ansible/{to}")) return;
        foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>().Where(t => t.Path == file.Path).ToList()) tab.Relocate(to);
        foreach (var run in Owner.Tabs.OfType<AnsibleRunTabViewModel>().Where(t => t.Playbook == file.Path).ToList()) run.Playbook = to;
        Selected = Find(to);
    }

    [RelayCommand]
    async Task Delete(AnsibleNode? node)
    {
        if ((node ?? Selected) is not { File: { } file } n) return;
        if (!await Ui.ConfirmAsync($"Delete {n.KindName.ToLowerInvariant()}", $"Delete ansible/{file.Path}{(n.IsRole ? " and everything in it" : "")}?", "Delete", danger: true)) return;
        if (!await Locked(() => Owner.Store.DeleteAnsible(file.Path), $"Delete ansible/{file.Path}")) return;
        foreach (var tab in Owner.Tabs.OfType<AnsibleTabViewModel>().Where(t => !t.IsDirty && t.Path == file.Path).ToList()) _ = Owner.CloseTabAsync(tab);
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

    /// <summary>Drag and drop: a role dropped on a playbook is added to its first play (to the open tab's edits when it is open).</summary>
    public static bool CanMove(AnsibleNode dragged, AnsibleNode? target) => dragged.IsRole && target is { IsPlaybook: true };

    public async Task MoveAsync(AnsibleNode dragged, AnsibleNode? target)
    {
        if (!CanMove(dragged, target)) return;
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
