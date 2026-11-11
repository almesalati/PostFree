using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Display breaks in long response lines: a break after every 1,024 characters of a line, nothing else touched.</summary>
public sealed class ResponseDisplayLinesTests
{
    /// <summary>The plain per-character definition.</summary>
    static string Expected(string text)
    {
        var sb = new StringBuilder();
        var run = 0;
        foreach (var c in text)
        {
            if (c == '\n') run = 0;
            else if (++run > 1024) { sb.Append('\n'); run = 1; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2048)]
    [InlineData(2049)]
    [InlineData(5000)]
    public void Long_lines_break_every_1024_characters(int length)
    {
        foreach (var text in new[] { new string('a', length), "x\n" + new string('b', length) + "\r\n\n" + new string('c', length / 2), new string('d', length) + "\n" })
            Assert.Equal(Expected(text), ResponseViewModel.DisplayLines(text));
    }

    [Fact]
    public void Random_text_matches_the_definition()
    {
        var random = new Random(7);
        for (var round = 0; round < 50; round++)
        {
            var chars = new char[random.Next(0, 20_000)];
            for (var i = 0; i < chars.Length; i++) chars[i] = random.Next(600) == 0 ? '\n' : (char)('a' + random.Next(26));
            var text = new string(chars);
            Assert.Equal(Expected(text), ResponseViewModel.DisplayLines(text));
        }
    }

    // A long token in a response (a JWT) is broken for display; copying it must give the token back without those breaks.
    [Fact]
    public void Copying_a_range_drops_the_display_breaks()
    {
        var token = string.Concat(Enumerable.Range(0, 3000).Select(i => (char)('a' + i % 26)));
        var text = "{\n  \"access_token\": \"" + token + "\",\n  \"exact\": \"" + new string('x', 1024) + "\"\n}";
        var doc = ResponseViewModel.Document(text, null);
        Assert.NotEqual(text, doc.Text);

        var start = doc.Text.IndexOf(token[..100], StringComparison.Ordinal);
        Assert.Equal(token, ResponseViewModel.TextWithoutDisplayBreaks(doc, start, doc.Text.IndexOf('"', start) - start));
        Assert.Equal(text, ResponseViewModel.TextWithoutDisplayBreaks(doc, 0, doc.TextLength));

        // Every range maps back to the matching slice of the original text.
        var random = new Random(3);
        for (var round = 0; round < 500; round++)
        {
            var (a, b) = (random.Next(doc.TextLength + 1), random.Next(doc.TextLength + 1));
            var (from, to) = (Math.Min(a, b), Math.Max(a, b));
            var copied = ResponseViewModel.TextWithoutDisplayBreaks(doc, from, to - from) ?? doc.GetText(from, to - from);
            Assert.Contains(copied, text, StringComparison.Ordinal);
            Assert.Equal(doc.GetText(from, to - from).Replace("\n", "", StringComparison.Ordinal), copied.Replace("\n", "", StringComparison.Ordinal));
        }

        Assert.Null(ResponseViewModel.TextWithoutDisplayBreaks(ResponseViewModel.Document("{\"a\": 1}", null), 0, 8)); // nothing to drop
    }

    // Ctrl+C in the response editor puts the token itself on the clipboard.
    [Fact]
    public Task Ctrl_c_copies_a_long_token_without_display_breaks() => Sta.Run(async () =>
    {
        var token = new string('t', 3000);
        var editor = new CodeEditor { IsReadOnly = true, Document = ResponseViewModel.Document("{\"t\": \"" + token + "\"}", null) };
        var window = new Window { Content = editor };
        window.Show();
        await Sta.Idle();
        editor.TextArea.Focus();
        editor.Select(editor.Document.Text.IndexOf('t', 3), token.Length + 2); // two display breaks inside

        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        await Sta.Idle();

        Assert.Equal(token, await window.Clipboard!.TryGetTextAsync());
        window.Close();
    });
}
