using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>Where <see cref="WorkspaceViewModel.SetVariable"/> writes.</summary>
public enum VariableScope { Environment, Collection, Globals }

/// <summary>Variables changed from outside their editors: Extract to variable / Set as variable, and Rename everywhere.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>
    /// Sets <paramref name="name"/> = <paramref name="value"/> in a scope for <paramref name="item"/>'s requests (null: the active
    /// environment, globals): the environment it resolves with, its collection, or the globals. In an environment the value is the
    /// shared initial value and its current value on this computer is cleared, so the value applies; a secret keeps it as its current
    /// value only. An open editor of the scope with unsaved edits gets the row too, so saving it keeps the variable.
    /// Returns where it went ("Environment Dev"), or null when there is no such scope. <paramref name="environment"/>: that one
    /// instead (the Variables tab's selection).
    /// </summary>
    public string? SetVariable(VariableScope scope, TreeItem? item, string name, string value, bool secret = false, EnvironmentModel? environment = null)
    {
        string? where = null;
        Try(() =>
        {
            switch (scope)
            {
                case VariableScope.Environment:
                    if ((environment ?? (item is null ? ActiveEnvironment : EnvironmentFor(item))) is not { } env) return;
                    PutVariable(env, name, value, secret);
                    SaveState();
                    Store.Save(env);
                    Publish(env, ChangeKind.Updated, remote: false); // a Variables tab with edits merges it (EnvironmentViewModel.Merge)
                    where = $"Environment {env.Name}";
                    break;
                case VariableScope.Collection:
                    if (item?.Collection is not { } col) return;
                    Upsert(col.Variables, name, value);
                    State.Remove(col.Id, name); // a value a script set would hide the new one
                    SaveState();
                    Store.Save(col);
                    var tab = Tabs.OfType<FolderTabViewModel>().FirstOrDefault(t => t.Item == col);
                    if (tab is { IsDirty: true }) UpsertRow(tab.Variables, name, value);
                    Publish(col, ChangeKind.Updated, remote: false, origin: tab is { IsDirty: true } ? tab : null);
                    where = $"Collection {col.Name}";
                    break;
                case VariableScope.Globals:
                    Upsert(Workspace.Info.Globals, name, value);
                    State.Remove(LocalState.GlobalsScope, name);
                    SaveState();
                    Store.SaveInfo(Workspace.Info);
                    Publish(Workspace.Info, ChangeKind.Updated, remote: false); // the Variables tab merges it
                    where = "Globals";
                    break;
            }
            Changed($"Set {name} in {where}");
        });
        return where;

        static void Upsert(List<KeyValue> list, string key, string value)
        {
            if (list.FirstOrDefault(k => k.Key == key) is { } kv) (kv.Value, kv.Enabled) = (value, true);
            else list.Add(new KeyValue { Key = key, Value = value });
        }

        static void UpsertRow(TrackedCollection<KeyValueViewModel> rows, string key, string value)
        {
            if (rows.FirstOrDefault(r => r.Key == key) is { } row) (row.Value, row.Enabled) = (value, true);
            else rows.Add(new KeyValueViewModel { Key = key, Value = value });
        }
    }

    /// <summary>Sets a variable in the model and the local state; the caller saves both. A secret stays one, and only its local value is set.</summary>
    void PutVariable(EnvironmentModel env, string name, string value, bool secret)
    {
        if (env.Variables.FirstOrDefault(v => v.Key == name) is not { } v) env.Variables.Add(v = new EnvVariable { Key = name });
        (v.Enabled, v.Secret) = (true, v.Secret || secret);
        v.Value = v.Secret ? "" : value;
        if (v.Secret) State.Set(env.Id, name, value, secret: true);
        else State.Remove(env.Id, name);
    }

    /// <summary>The Variables tab (<paramref name="origin"/>) wrote these: the pickers, the sidebar and open pages follow, one commit.</summary>
    internal void VariablesSaved(IReadOnlyList<object> items, ChangeKind kind, string message, EnvironmentsTabViewModel origin)
    {
        RefreshEnvironments();
        // A collection page with edits of its own keeps them (a local update would reload it).
        foreach (var item in items)
            Publish(item, kind, remote: false, item is Folder && Tabs.OfType<FolderTabViewModel>().FirstOrDefault(t => t.Item == item) is { IsDirty: true } page ? page : origin);
        Changed(message);
    }

    /// <summary>
    /// Renames a variable everywhere: its definitions (every environment, environment folder, collection and the globals, and this
    /// computer's current values) and its uses (<see cref="VariableRename"/>) in requests, folders, collections and variable values.
    /// Refused (null) while a tab has unsaved edits, which a rename would overwrite. Returns how many files changed.
    /// </summary>
    public async Task<int?> RenameVariableAsync(string from, string to)
    {
        if (DirtyCount > 0 || from == to || to.Length == 0) return null;
        var rename = new VariableRename(from, to);
        var items = await Task.Run(() => rename.Items(Workspace)); // serializes every item: off the UI thread
        if (DirtyCount > 0) return null;

        List<object> saved = [];
        foreach (var fresh in items)
            if (FindItem(fresh.Id) is { } live)
            {
                CopyInto(live, fresh);
                saved.Add(live);
            }
        foreach (var env in Workspace.Environments)
        {
            if (RenameVars(env.Variables)) saved.Add(env);
            var current = State.CurrentValues(env.Id);
            foreach (var (key, value) in current.ToList())
            {
                var newKey = key == from && !current.ContainsKey(to) ? to : key;
                var next = rename.Apply(value);
                if (newKey == key && next == value) continue;
                if (newKey != key) State.Remove(env.Id, key);
                State.Set(env.Id, newKey, next, env.Variables.Any(v => v.Secret && v.Key == newKey));
            }
        }
        foreach (var folder in Workspace.EnvironmentFolders)
            if (RenameVars(folder.Variables)) Store.SaveFolderVariables(Workspace, folder.Folder, folder.Variables);
        if (RenameKeyValues(Workspace.Info.Globals)) saved.Add(Workspace.Info);
        foreach (var col in Workspace.Collections)
            if (RenameKeyValues(col.Variables) && !saved.Contains(col)) saved.Add(col);
        Core.Storage.WorkspaceStore.ApplyFolderVariables(Workspace);
        SaveState();

        await Task.Run(() =>
        {
            foreach (var o in saved)
                switch (o)
                {
                    case Folder f: Store.Save(f); break;
                    case RequestItem r: Store.Save(r); break;
                    case EnvironmentModel e: Store.Save(e); break;
                    case WorkspaceInfo i: Store.SaveInfo(i); break;
                }
        });
        foreach (var o in saved) Publish(o, ChangeKind.Updated, remote: false);
        RefreshEnvironments();
        Changed($"Rename variable {from} to {to}");
        return saved.Count;

        bool RenameVars(List<EnvVariable> vars)
        {
            var changed = false;
            foreach (var v in vars)
            {
                if (v.Key == from && vars.All(o => o.Key != to)) (v.Key, changed) = (to, true);
                if (rename.Apply(v.Value) is var value && value != v.Value) (v.Value, changed) = (value, true);
            }
            return changed;
        }

        bool RenameKeyValues(List<KeyValue> list)
        {
            var changed = false;
            foreach (var kv in list)
            {
                if (kv.Key == from && list.All(o => o.Key != to)) (kv.Key, changed) = (to, true);
                if (rename.Apply(kv.Value) is var value && value != kv.Value) (kv.Value, changed) = (value, true);
            }
            return changed;
        }
    }
}
