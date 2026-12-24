using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>A <c>{{name}}</c> nothing defines for <see cref="UsedIn"/>; <see cref="MaybeSetByScript"/>: a script mentions the name (it may set it when it runs).</summary>
public sealed record MissingVariable(string Name, IReadOnlyList<TreeItem> UsedIn, bool MaybeSetByScript);

/// <summary>A variable nothing refers to; <see cref="Scope"/>: "Environment Dev", "Globals" or "Collection Shop".</summary>
public sealed record UnusedVariable(string Name, string Scope);

public sealed record VariableReport(IReadOnlyList<MissingVariable> Missing, IReadOnlyList<UnusedVariable> Unused);

/// <summary>
/// Which <c>{{variables}}</c> the requests (and their folders and collections) use that nothing defines with a given environment, and
/// which defined variables nothing uses. Reads files: call it off the UI thread.
/// </summary>
// NOTE: a script's use is found by the name in quotes ("token", 'token', `token`), so a name built at run time isn't seen, and any
// quoted word that happens to be a variable's name counts as a use. Parsing the scripts' pf.* calls is the upgrade.
public static class VariableUsage
{
    public static VariableReport Analyze(Workspace ws, EnvironmentModel? env, IReadOnlyDictionary<string, string>? envValues)
    {
        // Each item's own JSON (a folder's file holds no children) for its {{references}}; script code as written for quoted names.
        List<(TreeItem Item, string Text)> items = [.. ws.AllItems().Select(i => (i, JsonSerializer.Serialize(i, i.GetType(), WorkspaceStore.Json)))];
        var store = new WorkspaceStore(ws.Root);
        var library = Directory.Exists(store.ScriptsPath)
            ? string.Join('\n', Directory.EnumerateFiles(store.ScriptsPath, "*", SearchOption.AllDirectories).Select(File.ReadAllText)) : "";
        var scripts = string.Join('\n', ws.AllItems()
            .SelectMany(i => i.Scripts.Steps(ScriptStage.PreRequest).Concat(i.Scripts.Steps(ScriptStage.PostResponse)))
            .Select(step => step.Code).Append(library));
        // Database connections, brokers, Proxmox connections, hosts and snippets use variables as {{name}} too.
        var files = string.Join('\n', new[] { store.DatabasesPath, store.BrokersPath, store.ProxmoxPath, store.HostsPath }.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)).Select(File.ReadAllText));

        // Missing: per item, with what resolves for it (its collection's variables, the environment, globals and the inventory).
        Dictionary<Guid, VariableContext> contexts = [];
        // {{$guid as orderId}} defines orderId for the send, and for later requests of a run.
        var made = items.SelectMany(i => VariableContext.VarPattern().Matches(i.Text)).Select(m => FakeData.NameOf(m.Groups[1].Value)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        Dictionary<string, List<TreeItem>> missing = new(StringComparer.Ordinal);
        foreach (var (item, text) in items)
            foreach (var name in Names(text))
            {
                if (made.Contains(name)) continue;
                if (!contexts.TryGetValue(item.Collection.Id, out var ctx)) contexts[item.Collection.Id] = ctx = VariableContext.For(ws, item, env, envValues);
                if (ctx.Get(name) is null) (missing.TryGetValue(name, out var list) ? list : missing[name] = []).Add(item);
            }
        var report = missing.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new MissingVariable(kv.Key, kv.Value, InScript(scripts, kv.Key))).ToList();

        // Unused: an environment's, the globals' and each collection's variables nothing refers to (a value referring to another,
        // a script, the script library and the other panes' files count).
        var referenced = Names(string.Join('\n', (env?.Variables.Select(v => v.Value) ?? []).Concat(env?.Inherited.Select(v => v.Value) ?? [])
            .Concat(ws.Info.Globals.Select(g => g.Value)).Concat(ws.Collections.SelectMany(c => c.Variables.Select(v => v.Value)))
            .Append(files).Append(library)));
        var everywhere = Names(string.Join('\n', items.Select(i => i.Text)));
        bool Used(string name, HashSet<string> names) => names.Contains(name) || referenced.Contains(name) || InScript(scripts, name);
        List<UnusedVariable> unused = [];
        if (env is not null)
            unused.AddRange(env.Variables.Where(v => v.Key.Length > 0 && !Used(v.Key, everywhere)).Select(v => new UnusedVariable(v.Key, $"Environment {env.Name}")));
        unused.AddRange(ws.Info.Globals.Where(g => g.Key.Length > 0 && !Used(g.Key, everywhere)).Select(g => new UnusedVariable(g.Key, "Globals")));
        foreach (var c in ws.Collections)
        {
            var names = Names(string.Join('\n', items.Where(i => i.Item.Collection == c).Select(i => i.Text)));
            unused.AddRange(c.Variables.Where(v => v.Key.Length > 0 && !Used(v.Key, names)).Select(v => new UnusedVariable(v.Key, $"Collection {c.Name}")));
        }
        return new(report, unused);
    }

    /// <summary>The variable names a text refers to (not dynamic ones such as <c>{{$guid}}</c>).</summary>
    static HashSet<string> Names(string text)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match m in VariableContext.VarPattern().Matches(text))
            if (m.Groups[1].Value is { Length: > 0 } name && name[0] != '$') names.Add(name);
        return names;
    }

    /// <summary>The name in quotes in script code ("token", 'token', `token`).</summary>
    static bool InScript(string code, string name) =>
        code.Contains($"\"{name}\"", StringComparison.Ordinal) || code.Contains($"'{name}'", StringComparison.Ordinal)
        || code.Contains($"`{name}`", StringComparison.Ordinal);
}
