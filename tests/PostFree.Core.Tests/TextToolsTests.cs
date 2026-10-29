using PostFree.Core.Tools;
using static PostFree.Core.Tests.DataToolsTests;

namespace PostFree.Core.Tests;

public sealed class TextToolsTests
{
    [Fact]
    public async Task Regex_lists_matches_with_numbered_and_named_groups()
    {
        var result = await Run("text-regex", "on 2024-05 and 2025-11", ("pattern", @"(?<year>\d{4})-(\d{2})"));
        Assert.Null(result.Error);
        Assert.StartsWith("2 matches", result.Output);
        Assert.Equal([
            new("#1 at 3", "2024-05"), new("#1 $1", "05"), new("#1 year", "2024"),
            new("#2 at 15", "2025-11"), new("#2 $1", "11"), new("#2 year", "2025"),
        ], result.Fields!);

        Assert.Equal("1 match", (await Run("text-regex", "Hello", ("pattern", "hello"), ("flags", "i"))).Output.Split('\n')[0]);
        Assert.StartsWith("No matches.", (await Run("text-regex", "Hello", ("pattern", "hello"))).Output);
        Assert.Contains("Unknown flag", (await Run("text-regex", "x", ("pattern", "x"), ("flags", "q"))).Error);
        Assert.NotNull((await Run("text-regex", "x", ("pattern", "("))).Error);
    }

    [Fact]
    public async Task Regex_replaces_with_group_references()
    {
        Assert.Equal("05/2024 and 11/2025", await Output("text-regex", "2024-05 and 2025-11",
            ("pattern", @"(?<y>\d{4})-(\d{2})"), ("mode", "Replace"), ("replacement", "$1/${y}")));
        // a backreference needs the backtracking engine
        Assert.Equal("[aa] b", await Output("text-regex", "aa b", ("pattern", @"(\w)\1"), ("mode", "Replace"), ("replacement", "[$0]")));
    }

    [Fact]
    public async Task Regex_catastrophic_pattern_times_out_instead_of_hanging()
    {
        // the backreference forces the backtracking engine; nested quantifiers on a near-match blow up
        var input = new string('a', 5_000) + "!";
        var result = await Run("text-regex", input, ("pattern", @"^(\w)\1?(a+)+$"));
        Assert.Contains("longer than 1 s", result.Error);
        // the same shape without the backreference runs on the linear-time engine and simply doesn't match
        Assert.StartsWith("No matches.", (await Run("text-regex", input, ("pattern", @"^(a+)+$"))).Output);
    }

    [Fact]
    public async Task Diff_writes_a_unified_diff_and_can_ignore_whitespace()
    {
        var result = await Run("text-diff", "a\nb\nc", ("other", "a\nB\nc\nd"));
        Assert.Equal("--- input\n+++ other\n@@ -1,3 +1,4 @@\n a\n-b\n+B\n c\n+d", result.Output);
        Assert.Contains(result.Fields!, f => f is { Key: "Added lines", Value: "2" });

        Assert.Equal("No differences.", await Output("text-diff", "a  b\nc", ("other", "a b \r\nc"), ("ignoreWhitespace", "true")));
        var spaced = await Output("text-diff", "x\n  y", ("other", "x\n y\nz"), ("ignoreWhitespace", "true"));
        Assert.EndsWith("  y\n+z", spaced); // original lines are shown
    }

    [Theory]
    [InlineData("camelCase", "httpServerId")]
    [InlineData("PascalCase", "HttpServerId")]
    [InlineData("snake_case", "http_server_id")]
    [InlineData("SCREAMING_SNAKE", "HTTP_SERVER_ID")]
    [InlineData("kebab-case", "http-server-id")]
    [InlineData("Title Case", "Http Server Id")]
    [InlineData("Sentence case", "Http server id")]
    [InlineData("dot.case", "http.server.id")]
    [InlineData("path/case", "http/server/id")]
    [InlineData("lower case", "httpserverid")]
    [InlineData("UPPER CASE", "HTTPSERVERID")]
    public async Task Case_splits_acronyms(string mode, string expected) =>
        Assert.Equal(expected, await Output("text-case", "HTTPServerID", ("case", mode)));

    [Fact]
    public async Task Case_converts_each_line_and_keeps_digits_with_their_word()
    {
        Assert.Equal("base64_encode\nuser_id\nsome_long_name", await Output("text-case", "base64Encode\nuserID\n  some-long name ", ("case", "snake_case")));
        Assert.Equal(["HTTP", "Server", "ID"], TextTools.Words("HTTPServerID"));
        Assert.Equal(["SHA256", "Hash"], TextTools.Words("SHA256Hash"));
    }

    [Fact]
    public async Task Lines_sort_dedupe_number_join_and_split()
    {
        Assert.Equal("file1\nfile2\nfile10\n", await Output("text-lines", "file10\nfile2\nfile1\n", ("compare", "Natural")));
        Assert.Equal("file1\nfile10\nfile2", await Output("text-lines", "file10\nfile2\nfile1"));
        Assert.Equal("9 a\n10 b\nx", await Output("text-lines", "9 a\nx\n10 b", ("compare", "Numeric")));
        Assert.Equal("x\n10 b\n9 a", await Output("text-lines", "9 a\nx\n10 b", ("compare", "Numeric"), ("order", "Descending")));
        Assert.Equal("a\nB", await Output("text-lines", "a\nB\nA\nb", ("op", "Dedupe"), ("compare", "Ignore case")));
        Assert.Equal("c\nb\na", await Output("text-lines", "a\nb\nc", ("op", "Reverse")));
        Assert.Equal("a\nb", await Output("text-lines", "a\n\n  \nb", ("op", "Remove empty")));
        Assert.Equal("a", await Output("text-lines", "  a  ", ("op", "Trim")));
        Assert.Equal(" 1. a\n 2. b\n 3. c\n 4. d\n 5. e\n 6. f\n 7. g\n 8. h\n 9. i\n10. j",
            await Output("text-lines", string.Join('\n', "abcdefghij".Select(c => c.ToString())), ("op", "Number")));
        Assert.Equal("a, b, c", await Output("text-lines", "a\r\nb\r\nc", ("op", "Join")));
        Assert.Equal("a\tb", await Output("text-lines", "a\nb", ("op", "Join"), ("separator", "\\t")));
        Assert.Equal("a\nb\nc", await Output("text-lines", "a, b, c", ("op", "Split")));
        var shuffled = await Output("text-lines", "1\n2\n3\n4", ("op", "Shuffle"));
        Assert.Equal(["1", "2", "3", "4"], shuffled.Split('\n').Order());
    }

    [Fact]
    public async Task Stats_count_graphemes_words_lines_and_bytes()
    {
        var result = await Run("text-stats", "The cat and the hat\ne\u0301 👍🏽");
        var f = result.Fields!.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("7", f["Words"]);
        Assert.Equal("2", f["Lines"]);
        Assert.Equal("23", f["Graphemes"]); // é (e + combining accent) and the toned thumbs-up are one each
        Assert.Equal("25", f["Characters"]);
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("The cat and the hat\ne\u0301 👍🏽").ToString(System.Globalization.CultureInfo.InvariantCulture), f["UTF-8 bytes"]);
        Assert.StartsWith("the (2)", f["Most common words"]);
        Assert.Equal("< 1 min", f["Reading time"]);
        Assert.Equal("0", (await Run("text-stats", "")).Fields!.First(p => p.Key == "Words").Value);
    }

    public static TheoryData<string> EscapeLanguages => [.. TextTools.EscapeLanguages];

    [Theory]
    [MemberData(nameof(EscapeLanguages))]
    public async Task Escape_round_trips(string lang)
    {
        const string text = "it's \"quoted\", a\\b\ttab\nline\u0001 é [x]*.? <a&b> ‘smart’";
        var escaped = await Output("text-escape", text, ("lang", lang));
        Assert.Equal(text, await Output("text-escape", escaped, ("lang", lang), ("mode", "Unescape")));
    }

    [Fact]
    public async Task Escape_produces_each_languages_form()
    {
        Assert.Equal("a\\\"b\\n\\u0001", await Output("text-escape", "a\"b\n\u0001", ("lang", "C#")));
        Assert.Equal("a\\n\\001", await Output("text-escape", "a\n\u0001", ("lang", "Java")));
        Assert.Equal("A\u00e9\U0001F600", await Output("text-escape", @"\x41\u00e9\u{1F600}", ("lang", "JavaScript"), ("mode", "Unescape")));
        Assert.Equal("O''Brien", await Output("text-escape", "O'Brien", ("lang", "SQL")));
        Assert.Equal("'it'\\''s'", await Output("text-escape", "it's", ("lang", "Shell (POSIX)")));
        Assert.Equal("it's a $x", await Output("text-escape", "'it'\\''s' \"a \\$x\"", ("lang", "Shell (POSIX)"), ("mode", "Unescape")));
        Assert.Equal("'it''s'", await Output("text-escape", "it's", ("lang", "PowerShell")));
        Assert.Equal("\"a,\"\"b\"\"\"", await Output("text-escape", "a,\"b\"", ("lang", "CSV field")));
        Assert.Equal("plain", await Output("text-escape", "plain", ("lang", "CSV field")));
        Assert.Equal(@"a\.b\*", await Output("text-escape", "a.b*", ("lang", "Regex")));
        Assert.Equal("&lt;a href=&quot;x&quot;&gt;&amp;&apos;", await Output("text-escape", "<a href=\"x\">&'", ("lang", "XML/HTML")));
        Assert.Contains("Unknown escape", (await Run("text-escape", @"\q", ("lang", "C#"), ("mode", "Unescape"))).Error);
    }
}
