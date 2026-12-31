using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Sidebar side of a workspace: its row list and search, keyboard reorder, copy/paste of items, environment actions.</summary>
public sealed partial class WorkspaceViewModel
{
    public SidebarViewModel Sidebar => field ??= new SidebarViewModel(this);

    /// <summary>The tab is in the tab strip (<see cref="SidebarViewModel.ScopeTabs"/>); the selected one always is.</summary>
    public bool IsTabShown(TabViewModel tab) => tab == SelectedTab || Sidebar.InTabScope(tab);

    /// <summary>The tabs in the tab strip, in tab order: what stepping through and closing all tabs act on.</summary>
    public IReadOnlyList<TabViewModel> ShownTabs => Sidebar.ScopeTabs ? [.. Tabs.Where(IsTabShown)] : Tabs;

    /// <summary>Search text changed (debounced) or the tree was re-synced while searching (immediate).</summary>
    void ScheduleFilter(string text, bool immediate) => _ = Sidebar.RebuildAsync(debounce: !immediate);

    // ---- Tree: Alt+Up/Down and Ctrl+C/Ctrl+V ----

    /// <summary>Moves an item up (-1) or down (+1) among its siblings of the same kind and saves the new order.</summary>
    public void MoveSibling(TreeItem item, int delta) => Try(() =>
    {
        switch (item)
        {
            case Folder { Parent: null } c when Shift(Workspace.Collections, c, delta): Store.Reorder(Workspace.Collections); break;
            case Folder { Parent: { } p } f when Shift(p.Folders, f, delta): Store.Reorder(p.Folders); break;
            case RequestItem { Parent: { } p } r when Shift(p.Requests, r, delta): Store.Reorder(p.Requests); break;
            default: return;
        }
        Committed(item, ChangeKind.Moved, $"Move {item.Name}");
    });

    static bool Shift<T>(List<T> list, T item, int delta)
    {
        var from = list.IndexOf(item);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= list.Count) return false;
        list.RemoveAt(from);
        list.Insert(to, item);
        return true;
    }

    /// <summary>
    /// Pastes a copy of <paramref name="source"/> into <paramref name="target"/> (any collection). Pasting a folder into itself or
    /// below it, or anything into its own parent, makes a "Copy" next to the original, like Duplicate.
    /// </summary>
    public void PasteCopy(TreeItem source, Folder target) => _ = PasteCopyAsync(source, target);

    /// <summary>Same off-thread path as Duplicate: files are written under a stand-in, the copy is attached once on the UI thread.</summary>
    internal async Task PasteCopyAsync(TreeItem source, Folder target)
    {
        if ((source is Folder f && target.Chain().Contains(f)) || target == source.Parent)
        {
            await DuplicateAsync(source);
            return;
        }
        Perf.Command($"paste {source.Name}");
        var shape = Shape(source);
        var edited = EditedRequests();
        var standInTarget = StandIn(target);
        TreeItem? copy = null;
        if (!await OffThread(() => copy = source switch
            {
                Folder folder => CopyFolder(folder, Store.CreateFolder(standInTarget, folder.Name), shape, edited),
                RequestItem r => CopyRequest(edited.GetValueOrDefault(r.Id) ?? r, standInTarget, r.Name),
                _ => throw new InvalidOperationException(),
            }))
            return;
        Attach(copy!, target);
        Committed(copy, ChangeKind.Created, $"Paste {source.Name} into {target.Name}");
        Reveal(copy!);
    }

    // ---- Environments (sidebar list) ----

    public void SetActiveEnvironment(EnvironmentModel? env)
    {
        // One locked to a collection the picker isn't showing: the picker moves to that collection.
        if (env is not null && EnvironmentOptions.All(e => e.Id != env.Id) && Workspace.Collections.FirstOrDefault(c => c.Id == env.CollectionId) is { } collection)
        {
            EnvironmentScope = collection;
            RefreshEnvironments();
        }
        SelectedEnvironment = env is null ? NoEnvironment : EnvironmentOptions.FirstOrDefault(e => e.Id == env.Id) ?? NoEnvironment;
    }

    /// <summary>Opens the environment editor on <paramref name="env"/>.</summary>
    public void EditEnvironment(EnvironmentModel env)
    {
        OpenEnvironments();
        if (SelectedTab is EnvironmentsTabViewModel tab) tab.Edit(tab.Environments.FirstOrDefault(e => e.Model.Id == env.Id));
    }

    /// <summary>
    /// A new environment in <paramref name="folder"/> (a path under environments/, "" for the top), renamed in place. It is locked to
    /// the collection being worked on (the one the sidebar section is scoped to, else <see cref="ScopeCollection"/>), so each
    /// collection gets its own.
    /// </summary>
    public void NewEnvironment(string folder = "") => Try(() =>
    {
        var env = Store.CreateEnvironment(Workspace, "New Environment", folder);
        if ((Sidebar.EnvironmentFilter ?? ScopeCollection) is { } collection)
        {
            env.CollectionId = collection.Id;
            Store.Save(env);
        }
        EnvironmentAdded(env, "Add environment");
        Sidebar.Environments.OfType<SidebarEnvironment>().FirstOrDefault(e => e.Model == env)?.BeginRenameCommand.Execute(null);
    });

    /// <summary>Every environment folder ("staging", "staging/eu"), sorted.</summary>
    public IReadOnlyList<string> EnvironmentFolders() =>
        [.. Workspace.Environments.SelectMany(e => FolderPrefixes(e.Folder)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    static IEnumerable<string> FolderPrefixes(string folder)
    {
        for (var i = folder.IndexOf('/'); i >= 0; i = folder.IndexOf('/', i + 1)) yield return folder[..i];
        if (folder.Length > 0) yield return folder;
    }

    /// <summary>Moves an environment's file into <paramref name="folder"/> ("" for the top of environments/).</summary>
    public Task MoveEnvironment(EnvironmentModel env, string folder) => MoveEnvironmentsAsync([env], folder);

    /// <summary>
    /// Moves environments' files into <paramref name="folder"/> ("" for the top of environments/), one commit. The files move on the
    /// pool (hundreds of them took a third of a second); the list follows here.
    /// </summary>
    public async Task MoveEnvironmentsAsync(IReadOnlyList<EnvironmentModel> envs, string folder)
    {
        var moving = envs.Where(e => !string.Equals(e.Folder, folder, StringComparison.OrdinalIgnoreCase)).ToList();
        if (moving.Count == 0 || !await OffThread(() =>
            {
                foreach (var env in moving) Store.MoveEnvironment(env, folder);
                Core.Storage.WorkspaceStore.ApplyFolderVariables(Workspace); // the new folder's shared variables apply now
            })) return;
        RefreshEnvironments();
        Publish(moving[0], ChangeKind.Renamed, remote: false); // one for the batch: listeners re-read the whole list
        var where = folder.Length == 0 ? "the top level" : folder;
        Changed(moving.Count == 1 ? $"Move environment {moving[0].Name} to {where}" : $"Move {moving.Count} environments to {where}");
    }

    public Task MoveEnvironmentToNewFolderAsync(EnvironmentModel env) => MoveEnvironmentsToNewFolderAsync([env]);

    /// <summary>Asks for a folder path (made if missing) and moves the environments there.</summary>
    public async Task MoveEnvironmentsToNewFolderAsync(IReadOnlyList<EnvironmentModel> envs)
    {
        if (await Ui.InputAsync("Move to a new folder", "A folder for environments, such as staging or regions/eu.", "Folder", "", "Move") is not { } typed) return;
        if (Core.Storage.WorkspaceStore.CleanFolder(typed) is not { Length: > 0 } folder)
        {
            _ = Ui.AlertAsync("Move to a new folder", $"'{typed}' isn't a folder name: use names separated by /, without . or ..");
            return;
        }
        await MoveEnvironmentsAsync(envs, folder);
    }

    /// <summary>Renames a folder: every environment in it (and its subfolders) moves to the new path, its shared variables too.</summary>
    public async Task RenameEnvironmentFolderAsync(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (await Ui.InputAsync("Rename folder", "New name:", "Name", name, "Rename") is not { } typed || typed.Trim() == name) return;
        if (Core.Storage.WorkspaceStore.CleanFolder(typed) is not { Length: > 0 } clean || clean.Contains('/'))
        {
            _ = Ui.AlertAsync("Rename folder", $"'{typed}' isn't a folder name.");
            return;
        }
        var renamed = (path.LastIndexOf('/') is var i and >= 0 ? path[..(i + 1)] : "") + clean;
        List<EnvironmentModel> moved = [];
        if (!await OffThread(() =>
            {
                moved = MoveFolderContents(path, renamed);
                Store.MoveFolderVariables(Workspace, path, renamed);
            })) return;
        RefreshEnvironments();
        if (moved.Count > 0) Publish(moved[0], ChangeKind.Renamed, remote: false);
        Changed($"Rename environment folder {path} to {renamed}");
    }

    /// <summary>
    /// Ungroup: the folder's environments (and subfolders) move up one level; the folder goes. Its shared variables would no longer
    /// apply, so each environment that used one keeps the value as its own variable: nothing resolves differently.
    /// </summary>
    public async Task UngroupEnvironmentFolderAsync(string path)
    {
        var parent = path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";
        var inside = Workspace.Environments.Where(e => InFolder(e.Folder, path)).ToList();
        var before = inside.ToDictionary(e => e, Effective);
        List<EnvironmentModel> kept = [];
        if (!await OffThread(() =>
            {
                Store.SaveFolderVariables(Workspace, path, []);
                MoveFolderContents(path, parent);
                Store.MoveFolderVariables(Workspace, path, parent); // subfolders' shared variables move up with them
                foreach (var env in inside)
                {
                    var after = Effective(env);
                    var values = before[env].Where(kv => !after.TryGetValue(kv.Key, out var v) || v != kv.Value)
                        .Where(kv => env.Variables.All(v => v.Key != kv.Key)).ToList();
                    if (values.Count == 0) continue;
                    env.Variables.AddRange(values.Select(kv => new EnvVariable { Key = kv.Key, Value = kv.Value }));
                    Store.Save(env);
                    kept.Add(env);
                }
            })) return;
        RefreshEnvironments();
        if (inside.Count > 0) Publish(inside[0], ChangeKind.Updated, remote: false);
        Changed($"Ungroup environment folder {path}");
    }

    /// <summary>What an environment inherits from its folders, by name (an inner folder's value wins).</summary>
    static Dictionary<string, string> Effective(EnvironmentModel env)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (var v in env.Inherited.Where(v => v.Enabled)) values[v.Key] = v.Value;
        return values;
    }

    /// <summary>Moves every environment under <paramref name="from"/> to the same place under <paramref name="to"/> (file work: off the UI thread).</summary>
    List<EnvironmentModel> MoveFolderContents(string from, string to)
    {
        var moved = Workspace.Environments.Where(e => InFolder(e.Folder, from)).ToList();
        foreach (var env in moved)
            Store.MoveEnvironment(env, to.Length == 0 ? env.Folder[from.Length..].TrimStart('/') : to + env.Folder[from.Length..]);
        Core.Storage.WorkspaceStore.ApplyFolderVariables(Workspace);
        return moved;
    }

    /// <summary>
    /// Edits a folder's shared variables (every environment in it, and in its subfolders, has them unless it sets its own) as
    /// <c>key: value</c> lines; <c>//</c> in front turns one off.
    /// </summary>
    public async Task EditEnvironmentFolderVariablesAsync(string path)
    {
        var current = Workspace.EnvironmentFolders.FirstOrDefault(f => f.Folder.Equals(path, StringComparison.OrdinalIgnoreCase))?.Variables ?? [];
        var text = Core.Text.KeyValueText.Format(current.Select(v => new KeyValue { Key = v.Key, Value = v.Value, Enabled = v.Enabled }));
        var count = Workspace.Environments.Count(e => InFolder(e.Folder, path));
        if (await Ui.TextAsync($"Shared variables: {path}",
                $"Every environment in {path} ({count}), and in its folders, has these unless it sets its own. One per line as key: value; // in front turns one off. "
                + "They are shared through git: keep secrets in an environment.", text, "baseUrl: https://staging.example.com") is not { } typed) return;
        var rows = Core.Text.KeyValueText.Parse(typed).Where(r => r.Key.Length > 0).Select(r => new EnvVariable { Key = r.Key, Value = r.Value, Enabled = r.Enabled }).ToList();
        Try(() =>
        {
            Store.SaveFolderVariables(Workspace, path, rows);
            RefreshEnvironments();
            Publish(null, ChangeKind.Updated, remote: false);
            Changed($"Edit shared variables of environment folder {path}");
        });
    }

    static bool InFolder(string folder, string path) =>
        folder.Equals(path, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies the shared variables and this machine's current values (secrets stay local).</summary>
    public void DuplicateEnvironment(EnvironmentModel source) => Try(() =>
    {
        var env = Store.CreateEnvironment(Workspace, source.Name + " Copy", source.Folder);
        (env.Variables, env.CollectionId) = (Clone(source.Variables), source.CollectionId);
        Store.Save(env);
        foreach (var (key, value) in State.CurrentValues(source.Id))
            State.Set(env.Id, key, value, source.Variables.Any(v => v.Key == key && v.Secret), fromScript: State.IsScriptSet(source.Id, key));
        SaveState();
        EnvironmentAdded(env, $"Duplicate environment {source.Name}");
    });

    /// <summary>Locks <paramref name="env"/> to a collection (null: every collection).</summary>
    public void LockEnvironment(EnvironmentModel env, Folder? collection) => Try(() =>
    {
        if (env.CollectionId == collection?.Id) return;
        env.CollectionId = collection?.Id;
        Store.Save(env);
        RefreshEnvironments();
        Publish(env, ChangeKind.Updated, remote: false); // the sidebar and an open Variables tab follow
        Changed(collection is null ? $"Unlock environment {env.Name}" : $"Lock environment {env.Name} to {collection.Name}");
    });

    void EnvironmentAdded(EnvironmentModel env, string message)
    {
        RefreshEnvironments();
        Publish(env, ChangeKind.Created, remote: false);
        Changed(message);
    }

    /// <summary>Same as the editor's rename: a file under the new name with the same Id (identity lives inside the file).</summary>
    public void RenameEnvironment(EnvironmentModel env, string name) => Try(() =>
    {
        var renamed = Store.CreateEnvironment(Workspace, name, env.Folder);
        (renamed.Id, renamed.Variables, renamed.CollectionId) = (env.Id, env.Variables, env.CollectionId);
        Store.Save(renamed);
        Store.Delete(Workspace, env);
        RefreshEnvironments();
        Publish(renamed, ChangeKind.Renamed, remote: false);
        Changed($"Rename environment {name}");
    });

    public async Task DeleteEnvironmentAsync(EnvironmentModel env)
    {
        if (!await Ui.ConfirmAsync("Delete environment", $"Delete \"{env.Name}\"?", "Delete", danger: true)) return;
        Try(() => DeleteEnvironmentCore(env));
    }

    void DeleteEnvironmentCore(EnvironmentModel env)
    {
        Store.Delete(Workspace, env);
        foreach (var key in State.CurrentValues(env.Id).Keys.ToList()) State.Remove(env.Id, key);
        SaveState();
        RefreshEnvironments();
        Publish(env, ChangeKind.Deleted, remote: false);
        Changed($"Delete environment {env.Name}");
    }
}
