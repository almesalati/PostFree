using System.Text.Json;
using System.Text.Json.Serialization;
using PostFree.Core.Text;

namespace PostFree.Core.Ansible;

/// <summary>How a module parameter is edited and checked.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ParamType>))]
public enum ParamType { Str, Bool, Int, Path, List, Dict, Choice, Jinja, Raw }

/// <summary>A parameter of a module: its type, whether it's required, its default, choices and a short help line.</summary>
public sealed class ModuleParam
{
    public string Name { get; init; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter<ParamType>))]
    public ParamType Type { get; init; }
    public bool Required { get; init; }
    public string? Default { get; init; }
    public IReadOnlyList<string> Choices { get; init; } = [];
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public string Help { get; init; } = "";
    /// <summary>What the form calls it, when not its name (raw's free-form <c>_raw_params</c> is "command").</summary>
    public string? Label { get; init; }

    public string Title => Label ?? Name;
}

/// <summary>A module's schema: its parameters, and the parameter a free-form string fills (<c>command: ls</c> is <c>cmd</c>).</summary>
public sealed class ModuleSchema
{
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string Summary { get; init; } = "";
    public string? FreeForm { get; init; }
    /// <summary>Takes any arguments (set_fact): the form edits them as name/value rows.</summary>
    public bool OpenArgs { get; init; }
    /// <summary>Other names it is written as (<c>systemd</c>, <c>authorized_key</c>); the short name of an ansible.builtin module always works.</summary>
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public IReadOnlyList<ModuleParam> Params { get; init; } = [];

    /// <summary><c>copy</c> for <c>ansible.builtin.copy</c>.</summary>
    public string ShortName => Name[(Name.LastIndexOf('.') + 1)..];

    /// <summary>The collection: ansible.builtin, ansible.posix…</summary>
    public string Collection => Name.LastIndexOf('.') is var i and > 0 ? Name[..i] : "";

    public ModuleParam? Param(string name) => Params.FirstOrDefault(p => p.Name == name || p.Aliases.Contains(name));
}

/// <summary>
/// The common modules' schemas (embedded <c>modules.json</c>), loaded once on first use. A task's module is looked up by its full
/// name, its short ansible.builtin name, or an alias; anything else is a custom module with free name/value arguments.
/// </summary>
public static class ModuleCatalog
{
    static readonly Lazy<(IReadOnlyList<ModuleSchema> All, Dictionary<string, ModuleSchema> ByName)> Data = new(Load);

    public static IReadOnlyList<ModuleSchema> All => Data.Value.All;

    static (IReadOnlyList<ModuleSchema>, Dictionary<string, ModuleSchema>) Load()
    {
        using var stream = typeof(ModuleCatalog).Assembly.GetManifestResourceStream("PostFree.Core.Ansible.modules.json")
            ?? throw new InvalidOperationException("modules.json is not embedded");
        var all = JsonSerializer.Deserialize<List<ModuleSchema>>(stream, Options) ?? [];
        Dictionary<string, ModuleSchema> byName = new(StringComparer.Ordinal);
        foreach (var m in all)
        {
            byName[m.Name] = m;
            if (m.Collection == "ansible.builtin") byName.TryAdd(m.ShortName, m);
            foreach (var a in m.Aliases) byName.TryAdd(a, m);
        }
        return (all, byName);
    }

    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    /// <summary>The schema of <paramref name="module"/> (<c>ansible.builtin.copy</c>, <c>copy</c>, <c>ansible.legacy.copy</c>), or null.</summary>
    public static ModuleSchema? Find(string? module)
    {
        if (string.IsNullOrEmpty(module)) return null;
        if (Data.Value.ByName.TryGetValue(module, out var m)) return m;
        return module.StartsWith("ansible.legacy.", StringComparison.Ordinal) && Data.Value.ByName.TryGetValue(module["ansible.legacy.".Length..], out m) ? m : null;
    }

    /// <summary>The add-task picker: modules ranked by fuzzy match over name, summary and category (all, by category, when empty).</summary>
    public static IReadOnlyList<ModuleSchema> Search(string query)
    {
        query = query.Trim();
        if (query.Length == 0) return All;
        return [.. All.Select(m => (m, Score: Math.Max(FuzzyMatch.Score(query, m.ShortName) * 2, Math.Max(FuzzyMatch.Score(query, m.Name),
                Math.Max(FuzzyMatch.Score(query, m.Summary), FuzzyMatch.Score(query, m.Category))))))
            .Where(x => x.Score >= 0).OrderByDescending(x => x.Score).ThenBy(x => x.m.Name, StringComparer.Ordinal).Select(x => x.m)];
    }
}
