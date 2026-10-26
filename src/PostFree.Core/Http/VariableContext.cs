using System.Globalization;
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

    /// <param name="envValues">Local "current values" (incl. secrets) overriding the shared env values.</param>
    public static VariableContext For(Workspace ws, TreeItem item, EnvironmentModel? env, IReadOnlyDictionary<string, string>? envValues = null)
    {
        var ctx = new VariableContext();
        foreach (var kv in ws.Info.Globals.Where(k => k.Enabled)) ctx.Globals[kv.Key] = kv.Value;
        foreach (var kv in item.Collection.Variables.Where(k => k.Enabled)) ctx.Collection[kv.Key] = kv.Value;
        if (env is not null)
            foreach (var v in env.Variables.Where(v => v.Enabled)) ctx.Environment[v.Key] = v.Value;
        if (envValues is not null)
            foreach (var (k, v) in envValues) ctx.Environment[k] = v;
        return ctx;
    }

    public string? Get(string name) =>
        Local.TryGetValue(name, out var v) || Data.TryGetValue(name, out v) || Environment.TryGetValue(name, out v)
        || Collection.TryGetValue(name, out v) || Globals.TryGetValue(name, out v) ? v : null;

    /// <summary>Replaces {{name}} and dynamic {{$guid}}-style variables. Unknown names are left as-is. Resolves nested references up to 10 levels.</summary>
    public string Resolve(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        for (var depth = 0; depth < 10 && text.Contains("{{"); depth++)
        {
            var next = VarPattern().Replace(text, m => Dynamic(m.Groups[1].Value) ?? Get(m.Groups[1].Value) ?? m.Value);
            if (next == text) break;
            text = next;
        }
        return text;
    }

    static string? Dynamic(string name) => name switch
    {
        "$guid" or "$randomUUID" => Guid.NewGuid().ToString(),
        "$timestamp" => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        "$isoTimestamp" => DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        "$randomInt" => Random.Shared.Next(0, 1001).ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    [GeneratedRegex(@"\{\{\s*([^{}\s]+)\s*\}\}")]
    private static partial Regex VarPattern();
}
