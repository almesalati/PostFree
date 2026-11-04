using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

public enum AnsibleSeverity { Error, Warning }

/// <summary>A problem the validation panel lists: where (play and task), what, and the task to select when it's clicked.</summary>
public sealed record AnsibleIssue(AnsibleSeverity Severity, string Where, string Message, AnsibleTask? Task = null, int Play = -1)
{
    public bool IsError => Severity == AnsibleSeverity.Error;
}

/// <summary>What a playbook is checked against: the inventories' variables and the workspace's roles.</summary>
public sealed class AnsibleContext
{
    public static readonly AnsibleContext Empty = new();

    /// <summary>Every variable an inventory of the workspace sets on a group or host.</summary>
    public IReadOnlySet<string> InventoryVars { get; init; } = new HashSet<string>();
    /// <summary>The workspace's roles by name.</summary>
    public IReadOnlyDictionary<string, AnsibleRole> Roles { get; init; } = new Dictionary<string, AnsibleRole>();
    /// <summary>The keys of a vars file (path as written in vars_files); null when it can't be read.</summary>
    public Func<string, IEnumerable<string>?> VarsFile { get; init; } = _ => null;
}

/// <summary>
/// Checks a playbook or role the way the builder can without running it: modules and their arguments against the catalog (missing
/// required ones, wrong types, unknown modules), notify names without a handler, plays without hosts, and variables nothing defines.
/// </summary>
public static class AnsibleValidator
{
    public static List<AnsibleIssue> Validate(AnsiblePlaybook book, AnsibleContext ctx)
    {
        List<AnsibleIssue> issues = [];
        for (var i = 0; i < book.Plays.Count; i++)
        {
            var play = book.Plays[i];
            var where = $"Play {i + 1}" + (play.Name is { } n ? $" ({n})" : "");
            if (play.IsImport) continue;
            if (string.IsNullOrWhiteSpace(play.Hosts)) issues.Add(new(AnsibleSeverity.Error, where, "The play has no hosts: set a host pattern (all, webservers, web1:web2).", null, i));

            List<AnsibleRole> roles = [];
            foreach (var r in play.RoleNames)
            {
                if (ctx.Roles.TryGetValue(r, out var role)) roles.Add(role);
                else issues.Add(new(AnsibleSeverity.Warning, where, $"Role '{r}' isn't in ansible/roles; Ansible looks for it in its roles path.", null, i));
            }

            var handlers = HandlerNames(play.Handlers.Concat(roles.SelectMany(r => r.Handlers)));
            HashSet<string> defined = [.. ctx.InventoryVars, .. AnsibleVariables.Keys(play.Vars)];
            if (play.Get("vars_prompt") is YamlSequenceNode prompts)
                foreach (var p in prompts.Children.OfType<YamlMappingNode>())
                    if (p.Children.FirstOrDefault(kv => AnsibleYaml.Scalar(kv.Key) == "name").Value is { } pn && AnsibleYaml.Scalar(pn) is { } name) defined.Add(name);
            var checkVars = true;
            foreach (var file in play.VarsFiles)
            {
                if (ctx.VarsFile(file) is { } keys) defined.UnionWith(keys);
                else checkVars = false; // a vars file we can't read could define anything
            }
            foreach (var role in roles)
            {
                defined.UnionWith(AnsibleVariables.Keys(role.Defaults));
                defined.UnionWith(AnsibleVariables.Keys(role.Vars));
                foreach (var t in role.Tasks.Concat(role.Handlers).SelectMany(t => t.Descendants().Prepend(t))) defined.UnionWith(AnsibleVariables.DefinedBy(t));
            }
            var tasks = play.AllTasks().ToList();
            foreach (var t in tasks) defined.UnionWith(AnsibleVariables.DefinedBy(t));

            HashSet<string> reported = [];
            foreach (var t in tasks)
            {
                var at = $"{where} › {Label(t)}";
                foreach (var (severity, message) in CheckTask(t)) issues.Add(new(severity, at, message, t, i));
                foreach (var notify in t.GetList("notify"))
                    if (!handlers.Contains(notify) && !notify.Contains("{{", StringComparison.Ordinal))
                        issues.Add(new(AnsibleSeverity.Warning, at, $"Notifies '{notify}', but no handler has that name (or listens to it).", t, i));
                if (!checkVars) continue;
                foreach (var v in Referenced(t))
                    if (!defined.Contains(v) && !AnsibleVariables.IsKnown(v) && reported.Add(v))
                        issues.Add(new(AnsibleSeverity.Warning, at, $"'{v}' isn't defined in the play, its roles or an inventory (it may come from extra vars or group_vars).", t, i));
            }
            if (checkVars)
                foreach (var v in AnsibleVariables.Strings(play.Get("hosts")).SelectMany(AnsibleVariables.InTemplate))
                    if (!defined.Contains(v) && !AnsibleVariables.IsKnown(v) && reported.Add(v))
                        issues.Add(new(AnsibleSeverity.Warning, where, $"'{v}' isn't defined in the play, its roles or an inventory.", null, i));
        }
        return issues;
    }

    /// <summary>A role's tasks and handlers (variables are only checked against what the role itself defines when it has defaults).</summary>
    public static List<AnsibleIssue> ValidateRole(AnsibleRole role)
    {
        List<AnsibleIssue> issues = [];
        var handlers = HandlerNames(role.Handlers);
        foreach (var (list, part) in new[] { (role.Tasks, "Tasks"), (role.Handlers, "Handlers") })
            foreach (var t in list.SelectMany(t => t.Descendants().Prepend(t)))
            {
                var at = $"{part} › {Label(t)}";
                foreach (var (severity, message) in CheckTask(t)) issues.Add(new(severity, at, message, t));
                foreach (var notify in t.GetList("notify"))
                    if (!handlers.Contains(notify) && !notify.Contains("{{", StringComparison.Ordinal))
                        issues.Add(new(AnsibleSeverity.Warning, at, $"Notifies '{notify}', but the role has no handler of that name (a play's handler may still catch it).", t));
            }
        return issues;
    }

    /// <summary>Handler names and listen topics.</summary>
    public static HashSet<string> HandlerNames(IEnumerable<AnsibleTask> handlers)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var h in handlers.SelectMany(t => t.Descendants().Prepend(t)))
        {
            if (h.Name is { } n) names.Add(n);
            names.UnionWith(h.GetList("listen"));
        }
        return names;
    }

    /// <summary>"copy · Install config" for issue locations.</summary>
    public static string Label(AnsibleTask t) => t.Name ?? (t.IsBlock ? "block" : ModuleCatalog.Find(t.Module)?.ShortName ?? t.Module ?? "task");

    /// <summary>The variables a task's values and conditions use.</summary>
    static IEnumerable<string> Referenced(AnsibleTask t)
    {
        foreach (var e in t.Entries)
        {
            if (e.Value is null) continue;
            if (e.Key is "when" or "changed_when" or "failed_when" or "until")
            {
                foreach (var s in AnsibleVariables.Strings(e.Value))
                    foreach (var v in s.Contains("{{", StringComparison.Ordinal) ? AnsibleVariables.InTemplate(s) : AnsibleVariables.InExpression(s)) yield return v;
                continue;
            }
            if (e.Key is "register" or "listen" or "notify" or "tags" or "vars") continue;
            foreach (var s in AnsibleVariables.Strings(e.Value))
                foreach (var v in AnsibleVariables.InTemplate(s)) yield return v;
        }
        if (ModuleCatalog.Find(t.Module)?.Name == "ansible.builtin.assert")
            foreach (var s in AnsibleVariables.Strings(t.GetArg("that")))
                foreach (var v in AnsibleVariables.InExpression(s)) yield return v;
    }

    /// <summary>A task's own problems: no module, an unknown module, missing or ill-typed arguments.</summary>
    public static IEnumerable<(AnsibleSeverity, string)> CheckTask(AnsibleTask t)
    {
        if (t.IsBlock)
        {
            if (t.Module is { } m) yield return (AnsibleSeverity.Error, $"A block can't also run a module ({m}).");
            yield break;
        }
        if (t.Module is not { } module)
        {
            yield return (AnsibleSeverity.Error, "No module: pick what the task does.");
            yield break;
        }
        if (ModuleCatalog.Find(module) is not { } schema)
        {
            yield return (AnsibleSeverity.Warning, $"Module '{module}' isn't in the catalog, so its arguments aren't checked.");
            yield break;
        }
        foreach (var p in schema.Params.Where(p => p.Required))
        {
            if (p.Name == "cmd" && t.GetArg("argv", schema.FreeForm) is not null) continue;
            if (!IsSet(ArgOf(t, schema, p))) yield return (AnsibleSeverity.Error, $"{schema.ShortName}: '{p.Title}' is required.");
        }
        foreach (var (name, value) in t.Args(schema.FreeForm))
        {
            if (schema.Param(name) is not { } p)
            {
                if (!schema.OpenArgs) yield return (AnsibleSeverity.Warning, $"{schema.ShortName}: '{name}' isn't one of its arguments.");
                continue;
            }
            if (CheckValue(p, value) is { } error) yield return (AnsibleSeverity.Error, $"{schema.ShortName}: {p.Title} {error}.");
        }
    }

    /// <summary>The argument for <paramref name="p"/>, under its name or an alias.</summary>
    public static YamlNode? ArgOf(AnsibleTask t, ModuleSchema schema, ModuleParam p) =>
        t.GetArg(p.Name, schema.FreeForm) ?? p.Aliases.Select(a => t.GetArg(a, schema.FreeForm)).FirstOrDefault(v => v is not null);

    static bool IsSet(YamlNode? value) => value switch
    {
        null => false,
        YamlScalarNode s => !string.IsNullOrEmpty(s.Value),
        _ => true,
    };

    /// <summary>What's wrong with a value for its parameter type ("expects true or false"); null when it's fine or templated.</summary>
    public static string? CheckValue(ModuleParam p, YamlNode? value)
    {
        if (value is not YamlScalarNode { Value: { Length: > 0 } v }) return null;
        if (v.Contains("{{", StringComparison.Ordinal)) return null; // decided at run time
        return p.Type switch
        {
            ParamType.Bool when AnsibleYaml.Bool(v) is null => "expects true or false",
            ParamType.Int when !long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) => "expects a whole number",
            ParamType.Choice when p.Choices.Count > 0 && !p.Choices.Contains(v) && !(AnsibleYaml.Bool(v) is { } b && p.Choices.Contains(b ? "yes" : "no"))
                => $"expects one of {string.Join(", ", p.Choices)}",
            _ => null,
        };
    }
}
