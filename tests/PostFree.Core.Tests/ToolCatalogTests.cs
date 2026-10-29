using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public sealed class ToolCatalogTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Task<ToolResult> Run(string id, string input, params (string Key, string Value)[] args)
    {
        var tool = ToolCatalog.Find(id) ?? throw new InvalidOperationException(id);
        var values = ToolCatalog.Defaults(tool);
        foreach (var (k, v) in args) values[k] = v;
        return tool.Run(input, new ToolArgs(values), Ct);
    }

    [Fact]
    public void Ids_are_unique_and_every_tool_is_described()
    {
        Assert.Equal(ToolCatalog.All.Count, ToolCatalog.All.Select(t => t.Id).Distinct().Count());
        Assert.All(ToolCatalog.All, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Name), t.Id);
            Assert.False(string.IsNullOrWhiteSpace(t.Description), t.Id);
            Assert.All(t.Options.Where(o => o.Kind == ToolOptionKind.Choice), o => Assert.Contains(o.Default, o.Choices!));
        });
    }

    [Fact]
    public async Task Every_live_tool_fails_bad_input_with_a_message_instead_of_throwing()
    {
        foreach (var tool in ToolCatalog.All.Where(t => t.Live && !t.NoInput))
            foreach (var input in new[] { "%%% not valid ~~~", "{", "\u0000" })
            {
                var result = await tool.Run(input, new ToolArgs(ToolCatalog.Defaults(tool)), Ct);
                Assert.True(result.Error is null || result.Error.Length > 0, tool.Id);
            }
    }

    [Theory]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U", "crypto-jwt")]
    [InlineData("1730203200", "data-timestamp")]
    [InlineData("a%20b%2Fc", "enc-url")]
    [InlineData("-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----", "sec-cert-inspect")]
    [InlineData("otpauth://totp/Acme:ann?secret=JBSWY3DPEHPK3PXP", "sec-totp")]
    public void Pasted_input_is_recognized(string input, string expected) =>
        Assert.Equal(expected, ToolCatalog.Detect(input).FirstOrDefault()?.Id);

    [Fact]
    public async Task Tools_round_trip_and_chain_as_a_recipe()
    {
        Assert.Equal("aGVsbG8gd29ybGQ=", (await Run("enc-base64", "hello world", ("mode", "Encode"))).Output);
        Assert.Equal("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9", (await Run("crypto-hash", "hello world")).Output);

        var encrypted = (await Run("crypto-cipher", "secret text", ("key", "00112233445566778899aabbccddeeff"))).Output;
        Assert.Equal("secret text", (await Run("crypto-cipher", encrypted, ("dir", "Decrypt"), ("key", "00112233445566778899aabbccddeeff"))).Output);

        ToolArgs Args(string id, params (string, string)[] a)
        {
            var d = ToolCatalog.Defaults(ToolCatalog.Find(id)!);
            foreach (var (k, v) in a) d[k] = v;
            return new(d);
        }
        var steps = new[]
        {
            (ToolCatalog.Find("enc-base64")!, Args("enc-base64", ("mode", "Encode"))),
            (ToolCatalog.Find("enc-hex")!, Args("enc-hex", ("mode", "Encode"))),
            (ToolCatalog.Find("enc-hex")!, Args("enc-hex")),
            (ToolCatalog.Find("enc-base64")!, Args("enc-base64")),
        };
        var results = await ToolCatalog.RunRecipeAsync(steps, "round trip", Ct);
        Assert.Equal(4, results.Count);
        Assert.Equal("round trip", results[^1].Result.Output);

        // A failing step stops the recipe there.
        var failed = await ToolCatalog.RunRecipeAsync([steps[3], steps[0]], "not base64 at all!!", Ct);
        Assert.Single(failed);
        Assert.NotNull(failed[0].Result.Error);
    }

    [Fact]
    public async Task Jwt_decode_verifies_with_the_given_secret()
    {
        const string token = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIiwibmFtZSI6IkpvaG4gRG9lIiwiaWF0IjoxNTE2MjM5MDIyfQ.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        var result = await Run("crypto-jwt", "Bearer " + token, ("key", "your-256-bit-secret"));
        Assert.Contains("John Doe", result.Output);
        Assert.Equal("valid", result.Fields!.Single(f => f.Key == "Signature").Value);
    }
}
