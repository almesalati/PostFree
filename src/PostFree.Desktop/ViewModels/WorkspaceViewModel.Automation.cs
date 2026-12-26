using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>What the MCP server and plugins do with a workspace, through the same funnel as the app's own commands. Call these on the UI thread: each prepares there,
/// works on the pool and applies the result back there. A refusal is an <see cref="InvalidOperationException"/> whose message the caller can show; no dialogs.</summary>
public sealed partial class WorkspaceViewModel
{
    static readonly JsonSerializerOptions PatchJson = new(WorkspaceStore.Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>Sends without a tab. A request with no parent gets no auth, scripts or collection variables but its own.</summary>
    internal Task<RunResult> SendDetachedAsync(RequestItem request, EnvironmentModel? env, CancellationToken ct)
    {
        if (request.Kind is not (RequestKind.Http or RequestKind.GraphQL)) throw new InvalidOperationException("Only HTTP and GraphQL requests can be sent here; other kinds run in their tab.");
        request.Parent ??= NoCollection(env);
        return WithVariablesAsync(request, env, async vars =>
        {
            var result = await Runner.RunAsync(request, vars, ct);
            Ui.Post(() => Console.Add(ConsoleEntry.FromRun(result)));
            return result;
        });
    }

    /// <summary>A stand-in for "in no collection". It has the id the environment is locked to, if any, so that the environment applies.</summary>
    internal Folder NoCollection(EnvironmentModel? env = null) => new() { Id = (env ?? ActiveEnvironment)?.CollectionId ?? Guid.NewGuid() };

    internal Task<CollectionRunSummary> RunFolderAsync(Folder folder, EnvironmentModel? env, CollectionRunOptions options, CancellationToken ct) =>
        WithVariablesAsync(folder, env, async vars =>
        {
            var summary = await new CollectionRunner(Runner).RunAsync(folder, vars, options, ct: ct);
            Ui.Post(() => Console.Add([.. summary.Results.SelectMany(r => ConsoleEntry.FromRun(r))]));
            return summary;
        });

    async Task<T> WithVariablesAsync<T>(TreeItem item, EnvironmentModel? env, Func<VariableContext, Task<T>> work)
    {
        var target = EnvironmentFor(item, env);
        var vars = CreateVariableContext(item, target);
        var before = ScopeSnapshot.Of(vars);
        try { return await Task.Run(() => work(vars)); }
        finally
        {
            PersistScriptChanges(vars, before, item, target);
            SaveCookies();
        }
    }

    /// <summary>Applies a JSON Merge Patch (RFC 7396) to a request or folder in its file format, saves it and refreshes its tab. A new name renames the file.</summary>
    internal async Task PatchAsync(TreeItem item, JsonObject patch)
    {
        if (Tabs.Any(t => t.Item is TreeItem i && i.Id == item.Id && t.IsDirty))
            throw new InvalidOperationException($"\"{item.Name}\" has unsaved edits in PostFree. Save or discard them there first.");
        foreach (var name in (string[])["id", "seq", "kind"])
            if (patch.ContainsKey(name)) throw new InvalidOperationException($"\"{name}\" can't be changed.");
        var patched = Patched(item, patch);
        if (string.IsNullOrWhiteSpace(patched.Name)) throw new InvalidOperationException("The name can't be empty.");

        if (item is RequestItem request) RequestTabViewModel.CopyInto((RequestItem)patched, request);
        else (item.Description, item.Auth, item.Scripts, ((Folder)item).Variables) = (patched.Description, patched.Auth, patched.Scripts, ((Folder)patched).Variables);
        SaveItem(item);
        ItemSaved(item, item.Name, this);
        if (patched.Name != item.Name) await RenameAsync(item, patched.Name);
    }

    /// <summary>A copy of <paramref name="item"/>'s own fields with a JSON Merge Patch applied; the item itself is not touched.</summary>
    internal static T Patched<T>(T item, JsonObject patch) where T : TreeItem
    {
        try
        {
            var json = JsonSerializer.SerializeToNode(item, item.GetType(), WorkspaceStore.Json)!.AsObject();
            Merge(json, patch);
            return (T)json.Deserialize(item.GetType(), PatchJson)!;
        }
        catch (JsonException ex) { throw new InvalidOperationException("The patch doesn't fit the item's format: " + ex.Message, ex); }
    }

    /// <summary>A new environment with its variables. A secret's value goes to this computer's store, never to the file.</summary>
    internal EnvironmentModel AddEnvironment(string name, string folder, Folder? collection, IReadOnlyList<EnvVariable> variables)
    {
        if (WorkspaceStore.CleanFolder(folder) is not { } clean) throw new InvalidOperationException($"'{folder}' isn't a folder name.");
        if (Workspace.Environments.Any(e => SameName(e.Name, name) && SameName(e.Folder, clean))) throw new InvalidOperationException($"There already is an environment \"{name}\" there.");
        var env = Store.CreateEnvironment(Workspace, name, clean);
        env.CollectionId = collection?.Id;
        foreach (var v in variables) PutVariable(env, v.Key, v.Value, v.Secret);
        SaveState();
        Store.Save(env);
        EnvironmentAdded(env, $"Add environment {name}");
        return env;
    }

    /// <summary>Changes an environment in one commit; what is null stays. Refused while the environments tab has unsaved edits.</summary>
    /// <param name="collection">Null: keep the lock. Item null: unlock.</param>
    internal EnvironmentModel UpdateEnvironment(EnvironmentModel env, string? name, string? folder, (Folder? Item, bool Set) collection, IReadOnlyList<EnvVariable> set, IReadOnlyList<string> remove)
    {
        RefuseUnsavedEnvironments();
        var clean = folder is null ? env.Folder : WorkspaceStore.CleanFolder(folder) ?? throw new InvalidOperationException($"'{folder}' isn't a folder name.");
        if (Workspace.Environments.Any(e => e != env && SameName(e.Name, name ?? env.Name) && SameName(e.Folder, clean)))
            throw new InvalidOperationException($"There already is an environment \"{name ?? env.Name}\" there.");
        if (collection.Set) env.CollectionId = collection.Item?.Id;
        foreach (var v in set) PutVariable(env, v.Key, v.Value, v.Secret);
        foreach (var key in remove)
        {
            env.Variables.RemoveAll(v => v.Key == key);
            State.Remove(env.Id, key);
        }
        SaveState();
        Store.Save(env);
        if (!SameName(clean, env.Folder))
        {
            Store.MoveEnvironment(env, clean);
            WorkspaceStore.ApplyFolderVariables(Workspace);
        }
        RefreshEnvironments();
        Publish(env, ChangeKind.Updated, remote: false);
        Changed($"Update environment {env.Name}");
        if (name is null || name == env.Name) return env;
        RenameEnvironment(env, name);
        return Workspace.Environments.First(e => e.Id == env.Id);
    }

    internal void DeleteEnvironment(EnvironmentModel env)
    {
        RefuseUnsavedEnvironments();
        DeleteEnvironmentCore(env);
    }

    /// <summary>Saving that tab would write its older copy back over the change.</summary>
    void RefuseUnsavedEnvironments()
    {
        if (Tabs.Any(t => t is EnvironmentsTabViewModel { IsDirty: true }))
            throw new InvalidOperationException("The environments tab has unsaved edits in PostFree. Save or discard them there first.");
    }

    static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is null) target.Remove(key);
            else if (value is JsonObject inner)
            {
                if (target[key] is not JsonObject existing) target[key] = existing = [];
                Merge(existing, inner);
            }
            else if (HasNull(value)) throw new InvalidOperationException($"\"{key}\" can't hold null inside a list.");
            else target[key] = value.DeepClone();
        }

        // In an object a null means "remove", so only a list can carry one into the model.
        static bool HasNull(JsonNode? node) => node switch
        {
            null => true,
            JsonArray list => list.Any(HasNull),
            JsonObject o => o.Any(p => HasNull(p.Value)),
            _ => false,
        };
    }

    /// <summary>Writes new collections and environments with <paramref name="import"/> (on the pool, into a scratch workspace) and adds them to this one.</summary>
    /// <exception cref="InvalidDataException">The content can't be imported; nothing was added.</exception>
    internal async Task<ImportResult> AddImportedAsync(string name, Func<WorkspaceStore, Workspace, ImportResult> import)
    {
        await _createGate.WaitAsync();
        try
        {
            var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
            scratch.Collections.AddRange(Workspace.Collections);
            scratch.Environments.AddRange(Workspace.Environments);
            var (result, nodes) = await Task.Run(() =>
            {
                var imported = import(Store, scratch);
                return (imported, imported.Collections.Select(BuildNode).ToList());
            });
            Adopt(result, nodes, name);
            return result;
        }
        finally { _createGate.Release(); }
    }
}
