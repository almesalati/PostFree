using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

public sealed class TextTests
{
    [Fact]
    public void Fuzzy_matches_subsequences_and_ranks_substrings_and_word_starts_higher()
    {
        Assert.Equal(-1, FuzzyMatch.Score("xyz", "Get users"));
        Assert.Equal(-1, FuzzyMatch.Score("users!", "users"));
        Assert.True(FuzzyMatch.Score("gu", "Get users") > 0);
        Assert.True(FuzzyMatch.Score("users", "Get users") > FuzzyMatch.Score("gtusr", "Get users"));
        Assert.True(FuzzyMatch.Score("get", "Get users") > FuzzyMatch.Score("get", "Forget users"));
        Assert.True(FuzzyMatch.Score("cu", "Create User") > FuzzyMatch.Score("cu", "Scrub"));
        Assert.Equal(0, FuzzyMatch.Score("", "anything"));
    }

    [Fact]
    public void Bulk_edit_text_round_trips_and_parses_loose_input()
    {
        KeyValue[] rows =
        [
            new() { Key = "Accept", Value = "application/json" },
            new() { Key = "X-Url", Value = "http://a:1/b", Enabled = false },
            new() { Key = "", Value = "" },
        ];
        var text = KeyValueText.Format(rows);
        Assert.Equal("Accept: application/json\n//X-Url: http://a:1/b\n", text);

        var parsed = KeyValueText.Parse(text + "\n  flag  \n// off:1\r\n");
        Assert.Equal(["Accept", "X-Url", "flag", "off"], parsed.Select(r => r.Key));
        Assert.Equal(["application/json", "http://a:1/b", "", "1"], parsed.Select(r => r.Value));
        Assert.Equal([true, false, true, false], parsed.Select(r => r.Enabled));
    }
}
