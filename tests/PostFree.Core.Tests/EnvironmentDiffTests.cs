using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

/// <summary>Comparing two environments as requests resolve them: inherited, own and current values; secrets flagged.</summary>
public sealed class EnvironmentDiffTests
{
    [Fact]
    public void Rows_cover_both_sides_with_what_each_resolves_to()
    {
        var dev = new EnvironmentModel { Name = "Dev", Inherited = [new() { Key = "baseUrl", Value = "https://shared" }] };
        dev.Variables.AddRange([new() { Key = "token", Value = "", Secret = true }, new() { Key = "debug", Value = "1" }, new() { Key = "off", Value = "x", Enabled = false }]);
        var prod = new EnvironmentModel { Name = "Prod" };
        prod.Variables.AddRange([new() { Key = "baseUrl", Value = "https://prod" }, new() { Key = "token", Value = "" }, new() { Key = "region", Value = "eu" }]);

        var rows = EnvironmentDiff.Compare(dev, new Dictionary<string, string> { ["token"] = "dev-secret" }, prod, new Dictionary<string, string> { ["token"] = "prod-secret" });

        Assert.Equal(["baseUrl", "debug", "region", "token"], rows.Select(r => r.Key));
        Assert.Equal(new EnvDiffRow("baseUrl", "https://shared", "https://prod", false, EnvDiffKind.Different), rows[0]);
        Assert.Equal(EnvDiffKind.OnlyInA, rows[1].Kind);
        Assert.Equal(EnvDiffKind.OnlyInB, rows[2].Kind);
        Assert.True(rows[3] is { Secret: true, Kind: EnvDiffKind.Different, A: "dev-secret" }); // current values count; secret on either side flags it
        Assert.Equal(EnvDiffKind.Same, EnvironmentDiff.Compare(prod, null, prod, null)[0].Kind);
    }
}
