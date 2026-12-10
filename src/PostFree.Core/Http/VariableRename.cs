using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Http;

/// <summary>
/// Renaming a variable everywhere it is used: <c>{{from}}</c> tokens (spaces inside the braces allowed) and script calls that name it
/// (<c>pf.environment.get("from")</c>, <c>pm.collectionVariables.set('from', …)</c>, any scope and get / set / unset / has).
/// </summary>
// NOTE: a name built at run time in a script isn't found, and only requests, folders, collections and variable values are rewritten:
// the script library and the database, broker, host and Proxmox files keep the old name. Walking those files too is the upgrade.
public sealed class VariableRename
{
    readonly Regex _token, _call;
    readonly string _from, _to;

    public VariableRename(string from, string to)
    {
        var name = Regex.Escape(from);
        _token = new Regex(@"\{\{\s*" + name + @"\s*\}\}", RegexOptions.CultureInvariant);
        _call = new Regex(@"(\.(?:environment|collectionVariables|globals|variables|iterationData)\.(?:get|set|unset|has)\(\s*)([""'`])" + name + @"\2",
            RegexOptions.CultureInvariant);
        (_from, _to) = (from, to);
    }

    public string Apply(string text) => !text.Contains(_from, StringComparison.Ordinal) ? text
        : _call.Replace(_token.Replace(text, "{{" + _to + "}}"), m => m.Groups[1].Value + m.Groups[2].Value + _to + m.Groups[2].Value);

    /// <summary>Every string in <paramref name="node"/> through <see cref="Apply(string)"/>; true when one changed.</summary>
    public bool Apply(JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, child) in o.ToList())
                    if (child is JsonValue v && v.TryGetValue<string>(out var s)) { if (Apply(s) is var r && r != s) { o[key] = r; changed = true; } }
                    else changed |= Apply(child);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) { if (Apply(s) is var r && r != s) { a[i] = r; changed = true; } }
                    else changed |= Apply(a[i]);
                break;
        }
        return changed;
    }

    /// <summary>
    /// The requests, folders and collections that use the name, each as a fresh copy with the new name (same Id, not attached:
    /// copy it into the live item). Reads only: call it off the UI thread.
    /// </summary>
    public List<TreeItem> Items(Workspace ws)
    {
        List<TreeItem> changed = [];
        foreach (var item in ws.AllItems())
        {
            var node = JsonSerializer.SerializeToNode(item, item.GetType(), WorkspaceStore.Json);
            if (!Apply(node)) continue;
            var fresh = (TreeItem)node.Deserialize(item.GetType(), WorkspaceStore.Json)!;
            fresh.Path = item.Path;
            changed.Add(fresh);
        }
        return changed;
    }
}
