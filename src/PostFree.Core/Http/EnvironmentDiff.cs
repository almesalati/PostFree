using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum EnvDiffKind { Same, Different, OnlyInA, OnlyInB }

/// <summary>One variable of two environments: what each resolves it to (null: not there), and whether either side keeps it secret.</summary>
public sealed record EnvDiffRow(string Key, string? A, string? B, bool Secret, EnvDiffKind Kind);

/// <summary>Two environments side by side, as requests see them: folder variables, then their own, then local current values.</summary>
public static class EnvironmentDiff
{
    /// <summary>Every variable of either, by name (case-insensitive order).</summary>
    public static IReadOnlyList<EnvDiffRow> Compare(EnvironmentModel a, IReadOnlyDictionary<string, string>? aValues,
        EnvironmentModel b, IReadOnlyDictionary<string, string>? bValues)
    {
        var (va, sa) = Effective(a, aValues);
        var (vb, sb) = Effective(b, bValues);
        return [.. va.Keys.Union(vb.Keys, StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).Select(k =>
        {
            var (x, y) = (va.GetValueOrDefault(k), vb.GetValueOrDefault(k));
            var kind = x is null ? EnvDiffKind.OnlyInB : y is null ? EnvDiffKind.OnlyInA : string.Equals(x, y, StringComparison.Ordinal) ? EnvDiffKind.Same : EnvDiffKind.Different;
            return new EnvDiffRow(k, x, y, sa.Contains(k) || sb.Contains(k), kind);
        })];
    }

    static (Dictionary<string, string> Values, HashSet<string> Secrets) Effective(EnvironmentModel env, IReadOnlyDictionary<string, string>? values)
    {
        var ctx = new VariableContext();
        ctx.AddEnvironment(env, values);
        return (ctx.Environment, env.Variables.Concat(env.Inherited).Where(v => v.Secret).Select(v => v.Key).ToHashSet(StringComparer.Ordinal));
    }
}
