using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Sidebar side of a workspace: its row list and search, keyboard reorder, copy/paste of items, environment actions.</summary>
public sealed partial class WorkspaceViewModel
{
    public SidebarViewModel Sidebar => field ??= new SidebarViewModel(this);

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
        var standInTarget = StandIn(target);
        TreeItem? copy = null;
        if (!await OffThread(() => copy = source switch
            {
                Folder folder => CopyFolder(folder, Store.CreateFolder(standInTarget, folder.Name), shape),
                RequestItem r => CopyRequest(r, standInTarget, r.Name),
                _ => throw new InvalidOperationException(),
            }))
            return;
        Attach(copy!, target);
        Committed(copy, ChangeKind.Created, $"Paste {source.Name} into {target.Name}");
        Reveal(copy!);
    }

    // ---- Environments (sidebar list) ----

    public void SetActiveEnvironment(EnvironmentModel? env) =>
        SelectedEnvironment = env is null ? NoEnvironment : EnvironmentOptions.FirstOrDefault(e => e.Id == env.Id) ?? NoEnvironment;

    /// <summary>Opens the environment editor on <paramref name="env"/>.</summary>
    public void EditEnvironment(EnvironmentModel env)
    {
        OpenEnvironments();
        if (SelectedTab is EnvironmentsTabViewModel tab && tab.Environments.FirstOrDefault(e => e.Model.Id == env.Id) is { } vm) tab.Selected = vm;
    }

    public void NewEnvironment() => Try(() =>
    {
        var env = Store.CreateEnvironment(Workspace, "New Environment");
        EnvironmentAdded(env, "Add environment");
        Sidebar.Environments.FirstOrDefault(e => e.Model == env)?.BeginRenameCommand.Execute(null);
    });

    /// <summary>Copies the shared variables and this machine's current values (secrets stay local).</summary>
    public void DuplicateEnvironment(EnvironmentModel source) => Try(() =>
    {
        var env = Store.CreateEnvironment(Workspace, source.Name + " Copy");
        env.Variables = Clone(source.Variables);
        Store.Save(env);
        foreach (var (key, value) in State.CurrentValues(source.Id))
            State.Set(env.Id, key, value, source.Variables.Any(v => v.Key == key && v.Secret), fromScript: State.IsScriptSet(source.Id, key));
        SaveState();
        EnvironmentAdded(env, $"Duplicate environment {source.Name}");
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
        var renamed = Store.CreateEnvironment(Workspace, name);
        (renamed.Id, renamed.Variables) = (env.Id, env.Variables);
        Store.Save(renamed);
        Store.Delete(Workspace, env);
        RefreshEnvironments();
        Publish(renamed, ChangeKind.Renamed, remote: false);
        Changed($"Rename environment {name}");
    });

    public async Task DeleteEnvironmentAsync(EnvironmentModel env)
    {
        if (!await Ui.ConfirmAsync("Delete environment", $"Delete \"{env.Name}\"?", "Delete", danger: true)) return;
        Try(() =>
        {
            Store.Delete(Workspace, env);
            foreach (var key in State.CurrentValues(env.Id).Keys.ToList()) State.Remove(env.Id, key);
            SaveState();
            RefreshEnvironments();
            Publish(env, ChangeKind.Deleted, remote: false);
            Changed($"Delete environment {env.Name}");
        });
    }
}
