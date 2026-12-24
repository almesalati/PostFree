using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

/// <summary>Postman-style scopes. Lookup order (narrowest wins): Local, Data, Environment, Collection, Globals.</summary>
public sealed partial class VariableContext
{
    public Dictionary<string, string> Globals { get; } = [];
    public Dictionary<string, string> Collection { get; } = [];
    public Dictionary<string, string> Environment { get; } = [];
    /// <summary>Per-iteration data (collection runner data files).</summary>
    public Dictionary<string, string> Data { get; } = [];
    public Dictionary<string, string> Local { get; } = [];
    /// <summary>The collection run's iteration (0-based) and how many there are; 0 of 1 outside a run (<c>pf.info</c>).</summary>
    public int Iteration { get; set; }
    public int IterationCount { get; set; } = 1;
    /// <summary>The environment's name (<c>pf.environment.name</c>); null without one.</summary>
    public string? EnvironmentName { get; private set; }

    HashSet<string>? _named;

    /// <summary>
    /// Ends the life of the <c>{{$guid as orderId}}</c> values made so far: the next such token generates again. The values stay in
    /// <see cref="Local"/>, so a later request of a run can still read <c>{{orderId}}</c>. Returns what a nested run puts back after.
    /// </summary>
    internal HashSet<string>? TakeNamed(HashSet<string>? restore = null)
    {
        var was = _named;
        _named = restore;
        return was;
    }
    /// <summary>Answers to <c>{{$prompt "Label"}}</c> by label, filled before a send (<see cref="Prompts"/>). An unanswered prompt stays literal.</summary>
    public Dictionary<string, string> Prompts { get; } = [];
    /// <summary>OAuth2 tokens fetched into local state (<see cref="LocalState.GetToken"/>), by the Id of the item that owns the auth.
    /// Called from the sending thread.</summary>
    public Func<Guid, OAuth2Token?>? StoredTokens { get; set; }

    /// <summary>The OAuth2 access token to send for <paramref name="item"/>: the Access token field of its effective auth when set
    /// (typed by the user or a variable), else an unexpired token stored locally for the item owning that auth; "" if neither.</summary>
    public string AccessToken(TreeItem item) =>
        item.AuthOwner() is not { Auth.Type: AuthType.OAuth2 } owner ? ""
        : Resolve(owner.Auth.Get(AuthKeys.AccessToken)) is { Length: > 0 } typed ? typed
        : StoredTokens?.Invoke(owner.Id) is { Expired: false } stored ? stored.Token : "";

    /// <param name="envValues">Local "current values" (incl. secrets) overriding the shared env values.</param>
    public static VariableContext For(Workspace ws, TreeItem item, EnvironmentModel? env, IReadOnlyDictionary<string, string>? envValues = null)
    {
        // An environment locked to another collection doesn't reach this one (nor do its current values).
        if (env is not null && !env.AppliesTo(item.Collection)) (env, envValues) = (null, null);
        var ctx = new VariableContext();
        foreach (var kv in ws.Info.Globals.Where(k => k.Enabled)) ctx.Globals[kv.Key] = kv.Value;
        ctx.AddInfra(ws);
        foreach (var kv in item.Collection.Variables.Where(k => k.Enabled)) ctx.Collection[kv.Key] = kv.Value;
        ctx.AddEnvironment(env, envValues);
        return ctx;
    }

    /// <summary>The inventory's <c>infra.*</c> values, under any global of the same name.</summary>
    // NOTE: carried in the Globals scope (no own scope in the variable tooltip or pf.*); a dedicated scope is the upgrade.
    public void AddInfra(Workspace ws)
    {
        foreach (var (k, v) in ws.Infra) Globals.TryAdd(k, v);
    }

    /// <summary>
    /// The environment's folders' shared variables, then its own enabled variables (which win), then the local current values except
    /// those of disabled variables.
    /// </summary>
    public void AddEnvironment(EnvironmentModel? env, IReadOnlyDictionary<string, string>? envValues)
    {
        if (env is not null)
        {
            EnvironmentName = env.Name;
            foreach (var v in env.Inherited.Where(v => v.Enabled)) Environment[v.Key] = v.Value;
            foreach (var v in env.Variables.Where(v => v.Enabled)) Environment[v.Key] = v.Value;
        }
        if (envValues is null) return;
        var off = env?.Variables.Where(v => !v.Enabled).Select(v => v.Key).Except(Environment.Keys).ToHashSet() ?? [];
        foreach (var (k, v) in envValues)
            if (!off.Contains(k)) Environment[k] = v;
        if (envValues is EnvironmentValues { ScriptSet.Count: > 0 } values)
            ScriptWritten.UnionWith(values.ScriptSet.Where(k => !off.Contains(k))); // written by a script in an earlier run
    }

    /// <summary>Local current values over a scope (<see cref="Globals"/>, <see cref="Collection"/>), keeping their script marks.</summary>
    public void Overlay(Dictionary<string, string> scope, IReadOnlyDictionary<string, string> values)
    {
        foreach (var (k, v) in values) scope[k] = v;
        if (values is EnvironmentValues { ScriptSet.Count: > 0 } marked) ScriptWritten.UnionWith(marked.ScriptSet);
    }

    /// <summary>Names a script set, unset or cleared in this context: a request file path that reads one is checked like a script's
    /// own file (<see cref="Scripting.ScriptFiles"/>).</summary>
    public HashSet<string> ScriptWritten { get; } = new(StringComparer.Ordinal);

    /// <summary>True when resolving <paramref name="text"/> reads a name in <see cref="ScriptWritten"/>, directly or through nested values.</summary>
    public bool UsesScriptWritten(string? text) => ScriptWritten.Count > 0 && UsesScriptWritten(text, 0);

    bool UsesScriptWritten(string? text, int depth)
    {
        if (string.IsNullOrEmpty(text) || depth > 10 || !text.Contains("{{", StringComparison.Ordinal)) return false;
        foreach (Match m in VarPattern().Matches(text))
        {
            var name = m.Groups[1].Value;
            if (name[0] != '$' && (ScriptWritten.Contains(name) || UsesScriptWritten(Get(name), depth + 1))) return true;
        }
        return false;
    }

    public string? Get(string name) =>
        Local.TryGetValue(name, out var v) || Data.TryGetValue(name, out v) || Environment.TryGetValue(name, out v)
        || Collection.TryGetValue(name, out v) || Globals.TryGetValue(name, out v) ? v : null;

    /// <summary>Replaces {{name}} and dynamic {{$guid}} / {{$randomInt 1 10}} variables (a fresh value per occurrence), and
    /// {{$prompt "Label"}} with its answer in <see cref="Prompts"/>. Unknown names and unanswered prompts are left as-is.
    /// Resolves nested references (values holding {{other}}, variables inside dynamic-variable arguments) up to 10 levels; a self-referencing cycle stops at once.</summary>
    public string Resolve(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        for (var depth = 0; depth < 10 && text.Contains("{{", StringComparison.Ordinal); depth++)
        {
            var next = ResolveOnce(text);
            if (next == text) break; // nothing resolved, or a cycle like a = {{a}}
            text = next;
        }
        return text;
    }

    /// <summary>One substitution pass; returns <paramref name="text"/> itself (no allocation) when nothing resolves.</summary>
    string ResolveOnce(string text)
    {
        StringBuilder? sb = null;
        var copied = 0;
        foreach (var m in VarPattern().EnumerateMatches(text))
        {
            var name = text.AsSpan(m.Index + 2, m.Length - 4).Trim().ToString();
            var value = name[0] != '$' ? Get(name)
                : Http.Prompts.Parse(name) is { } prompt ? Prompts.GetValueOrDefault(prompt.Label) // answered, or left literal
                : Generated(name) ?? Get(name);
            if (value is null) continue;
            (sb ??= new StringBuilder(text.Length + 32)).Append(text, copied, m.Index - copied).Append(value);
            copied = m.Index + m.Length;
        }
        return sb is null ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>A dynamic variable's value; <c>$guid as orderId</c> generates once per send and is the local variable orderId from then on.</summary>
    string? Generated(string expression)
    {
        if (FakeData.NameOf(expression) is not { } name) return FakeData.Generate(expression);
        if (_named?.Contains(name) == true && Local.TryGetValue(name, out var known)) return known;
        if (FakeData.Generate(expression) is not { } value) return null;
        (_named ??= new(StringComparer.Ordinal)).Add(name);
        return Local[name] = value;
    }

    /// <summary>The dynamic variables <see cref="Resolve"/> understands (<see cref="FakeData"/>).</summary>
    public static IReadOnlyList<string> DynamicNames => FakeData.Names;

    /// <summary><c>{{name}}</c>, or <c>{{$name args…}}</c> (only dynamic variables take space-separated arguments).</summary>
    [GeneratedRegex(@"\{\{\s*(\$[^{}]*?|[^{}\s]+)\s*\}\}")]
    internal static partial Regex VarPattern();
}
