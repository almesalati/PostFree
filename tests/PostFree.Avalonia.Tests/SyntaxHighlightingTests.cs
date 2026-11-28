using Avalonia.Styling;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class SyntaxHighlightingTests
{
    // Every Syntax the views ask for must resolve: an unknown or broken definition silently leaves the editor uncolored.
    [Theory]
    [InlineData("JavaScript")]
    [InlineData("Json")]
    [InlineData("XML")]
    [InlineData("HTML")]
    public Task Editor_syntax_resolves(string syntax) => Sta.Run(async () =>
    {
        var editor = new CodeEditor { Syntax = syntax };
        await Sta.Idle();

        Assert.NotNull(editor.SyntaxHighlighting);
    });

    // Tools pick the input and output editor highlighting from the text.
    [Theory]
    [InlineData("  {\"a\": 1}", "Json")]
    [InlineData("\n[1, 2]", "Json")]
    [InlineData("<root />", "XML")]
    [InlineData("SGVsbG8=", "")]
    [InlineData("   ", "")]
    public void Tool_text_syntax_is_sniffed_from_the_first_character(string text, string syntax) =>
        Assert.Equal(syntax, PostFree.Desktop.ViewModels.ToolRunner.SyntaxOf(text));

    // Scripts are mostly pf.* calls: calls, members and object keys are colored, not only keywords, strings and numbers.
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public Task Script_calls_members_and_keys_are_colored(string theme) => Sta.Run(async () =>
    {
        Avalonia.Application.Current!.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        await Sta.Idle();
        var editor = new CodeEditor { Syntax = "JavaScript" };
        await Sta.Idle();
        var document = new TextDocument("if (x) pf.request.headers.upsert({ key: \"a\", value: 1 }); // note");

        var line = new DocumentHighlighter(document, editor.SyntaxHighlighting!).HighlightLine(1);
        string? Color(string text) => line.Sections
            .Where(s => document.GetText(s.Offset, s.Length) == text && s.Color.Foreground is not null)
            .Select(s => s.Color.Name).FirstOrDefault();

        Assert.Equal("JavaScriptKeyWords", Color("if"));
        Assert.Equal("JavaScriptFunctionCall", Color("upsert"));
        Assert.Equal("JavaScriptProperty", Color("request"));
        Assert.Equal("JavaScriptProperty", Color("headers"));
        Assert.Equal("JavaScriptProperty", Color("key"));
        Assert.Equal("JavaScriptProperty", Color("value"));
        Assert.NotNull(Color("\"a\""));
        Assert.NotNull(Color("// note"));
        Assert.Null(Color("x")); // plain identifiers stay plain
    });
}
