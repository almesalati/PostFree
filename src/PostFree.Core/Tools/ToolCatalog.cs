namespace PostFree.Core.Tools;

/// <summary>One step of a recipe: a tool and its option values.</summary>
public sealed class ToolStep
{
    public string ToolId { get; set; } = "";
    public Dictionary<string, string> Args { get; set; } = [];
}

/// <summary>A saved chain of tools (Tools window > Recipe), each step's output the next one's input.</summary>
public sealed class ToolRecipe
{
    public string Name { get; set; } = "";
    public List<ToolStep> Steps { get; set; } = [];
}

/// <summary>A step's outcome in a recipe run; a failed step stops the run.</summary>
public sealed record RecipeStepResult(DevTool Tool, ToolResult Result, TimeSpan Elapsed);

/// <summary>
/// Every developer tool, family by family, in the order the Tools window lists them. Ids are unique (checked by a test);
/// <see cref="Detect"/> finds the tools that recognize a pasted input, <see cref="RunRecipeAsync"/> chains tools.
/// </summary>
public static class ToolCatalog
{
    /// <summary>Detection looks at the start of the input only, so a multi-MB paste costs nothing extra.</summary>
    const int DetectChars = 64 * 1024;

    public static IReadOnlyList<DevTool> All { get; } = [.. Families().SelectMany(f => f)];

    static readonly Dictionary<string, DevTool> ById = All.ToDictionary(t => t.Id, StringComparer.Ordinal);

    // Family order is list order: everyday encoders and crypto first.
    static IEnumerable<IReadOnlyList<DevTool>> Families() => [CryptoTools.All, SecurityTools.All, DataTools.All, BinaryTools.All, WebTools.All];

    public static DevTool? Find(string id) => ById.GetValueOrDefault(id);

    /// <summary>The categories in list order, each with its Fluent icon name (Tools tab, command palette).</summary>
    public static IReadOnlyList<(string Name, string Icon)> Categories { get; } =
    [
        ("Encode", "Code"), ("Crypto", "LockClosed"), ("Security", "ShieldKeyhole"), ("Data", "Braces"), ("Text", "TextT"),
        ("Bytes", "NumberSymbol"), ("Web", "Globe"), ("Network", "NetworkCheck"), ("Reference", "BookOpen"), ("Generate", "Sparkle"),
    ];

    public static string CategoryIcon(string category)
    {
        foreach (var (name, icon) in Categories) if (name == category) return icon;
        return "Wrench";
    }

    /// <summary>Tools whose <see cref="DevTool.Detect"/> accepts <paramref name="input"/>, in catalog order, at most <paramref name="max"/>.</summary>
    public static IReadOnlyList<DevTool> Detect(string input, int max = 4) => Detect(All, input, max);

    public static IReadOnlyList<DevTool> Detect(IEnumerable<DevTool> tools, string input, int max = 4)
    {
        var text = input.Trim();
        if (text.Length == 0) return [];
        if (text.Length > DetectChars) text = text[..DetectChars];
        List<DevTool> found = [];
        foreach (var t in tools)
        {
            if (t.Detect is not { } detect) continue;
            bool hit;
            try { hit = detect(text); }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException) { hit = false; }
            if (hit && found.Count < max) found.Add(t);
        }
        return found;
    }

    /// <summary>Runs <paramref name="steps"/> in order on <paramref name="input"/>; stops at the first failure.</summary>
    public static async Task<IReadOnlyList<RecipeStepResult>> RunRecipeAsync(IReadOnlyList<(DevTool Tool, ToolArgs Args)> steps, string input, CancellationToken ct = default)
    {
        List<RecipeStepResult> results = [];
        var current = input;
        foreach (var (tool, args) in steps)
        {
            ct.ThrowIfCancellationRequested();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = await tool.Run(current, args, ct).ConfigureAwait(false);
            results.Add(new(tool, result, System.Diagnostics.Stopwatch.GetElapsedTime(started)));
            if (result.Error is not null) break;
            current = result.Output;
        }
        return results;
    }

    /// <summary>A recipe's steps against the catalog; unknown tool ids (from a newer build) are skipped.</summary>
    public static IReadOnlyList<(DevTool Tool, ToolArgs Args)> Resolve(ToolRecipe recipe) =>
        [.. recipe.Steps.Select(s => (Tool: Find(s.ToolId), s.Args)).Where(s => s.Tool is not null).Select(s => (s.Tool!, new ToolArgs(s.Args)))];

    /// <summary>Option values with every option's default filled in.</summary>
    public static Dictionary<string, string> Defaults(DevTool tool) => tool.Options.ToDictionary(o => o.Key, o => o.Default, StringComparer.Ordinal);
}
