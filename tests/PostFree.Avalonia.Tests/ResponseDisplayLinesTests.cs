using System.Text;
using PostFree.Desktop.ViewModels;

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
}
