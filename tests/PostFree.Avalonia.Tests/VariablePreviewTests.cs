using PostFree.Core.Http;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Variable previews shown on screen (hover tips, Insert variable) never reveal a secret, even through a nested value.</summary>
public sealed class VariablePreviewTests
{
    [Fact]
    public void Masked_hides_secrets_reached_through_a_nested_value()
    {
        var ctx = new VariableContext();
        ctx.Environment["apiToken"] = "sk-live-123";
        ctx.Environment["auth"] = "Bearer {{apiToken}}";
        ctx.Globals["host"] = "example.com";

        var preview = VariableMenu.Masked(ctx, new HashSet<string> { "apiToken" }).Resolve("{{auth}} @ {{host}}");

        Assert.Equal($"Bearer {VariableMenu.Mask} @ example.com", preview);
        Assert.Equal("sk-live-123", ctx.Environment["apiToken"]); // the real context is untouched
    }

    [Fact]
    public void Masked_returns_the_context_itself_when_no_secret_is_in_scope()
    {
        var ctx = new VariableContext();
        ctx.Environment["a"] = "1";

        Assert.Same(ctx, VariableMenu.Masked(ctx, new HashSet<string> { "other" }));
    }
}
