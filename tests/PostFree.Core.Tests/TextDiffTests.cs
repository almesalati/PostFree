using PostFree.Core.Text;

namespace PostFree.Core.Tests;

public sealed class TextDiffTests
{
    static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    /// <summary>Applies the hunks to the old text: must give the new text (checks the edit script is correct and aligned).</summary>
    static string Apply(string oldText, IReadOnlyList<DiffHunk> hunks)
    {
        var old = oldText.Split('\n')[..^1];
        var result = new List<string>();
        var next = 0;
        foreach (var h in hunks)
        {
            for (; next < h.OldStart - 1; next++) result.Add(old[next]);
            foreach (var line in h.Lines)
                if (line.Kind == DiffLineKind.Added) result.Add(line.Text);
                else { Assert.Equal(old[next], line.Text); Assert.Equal(next + 1, line.OldLine); next++; if (line.Kind == DiffLineKind.Context) result.Add(line.Text); }
        }
        for (; next < old.Length; next++) result.Add(old[next]);
        return string.Concat(result.Select(l => l + "\n"));
    }

    [Fact]
    public void Single_change_gives_one_hunk_with_context_and_paired_rows()
    {
        var a = Lines("1", "2", "3", "4", "5", "6", "7", "8", "9");
        var b = Lines("1", "2", "3", "4", "five", "6", "7", "8", "9");
        var hunk = Assert.Single(TextDiff.Lines(a, b));
        Assert.Equal((2, 7, 2, 7), (hunk.OldStart, hunk.OldCount, hunk.NewStart, hunk.NewCount));
        Assert.Equal(["2", "3", "4", "5", "five", "6", "7", "8"], hunk.Lines.Select(l => l.Text));
        var rows = hunk.Rows();
        Assert.Equal(7, rows.Count);
        var modified = Assert.Single(rows, r => r.IsModified);
        Assert.Equal((5, 5), (modified.Old!.OldLine, modified.New!.NewLine));
        Assert.Equal(b, Apply(a, TextDiff.Lines(a, b)));
    }

    [Fact]
    public void Identical_empty_crlf_and_far_apart_changes()
    {
        Assert.Empty(TextDiff.Lines("a\nb\n", "a\r\nb\r\n"));
        Assert.Empty(TextDiff.Lines(null, ""));
        var added = Assert.Single(TextDiff.Lines("", "x\ny"));
        Assert.All(added.Lines, l => Assert.Equal(DiffLineKind.Added, l.Kind));

        var a = Lines([.. Enumerable.Range(0, 100).Select(i => i.ToString())]);
        var b = a.Replace("\n10\n", "\nten\n").Replace("\n90\n", "\n").Replace("\n50\n", "\n50\nfifty\n");
        var hunks = TextDiff.Lines(a, b);
        Assert.Equal(3, hunks.Count);
        Assert.Equal(b, Apply(a, hunks));
        Assert.Equal(b, Apply(a, TextDiff.Lines(a, b, context: 0)));
        var whole = Assert.Single(TextDiff.Lines(a, b, int.MaxValue));
        Assert.Equal(100, whole.OldCount);
    }

    [Fact]
    public void Random_edits_round_trip_and_stay_minimal()
    {
        var random = new Random(7);
        for (var round = 0; round < 200; round++)
        {
            var a = Enumerable.Range(0, random.Next(0, 40)).Select(_ => "l" + random.Next(8)).ToList();
            var b = a.ToList();
            for (var e = random.Next(0, 8); e > 0; e--)
            {
                var at = random.Next(b.Count + 1);
                if (random.Next(2) == 0 && at < b.Count) b.RemoveAt(at);
                else b.Insert(at, "n" + random.Next(4));
            }
            string oldText = string.Concat(a.Select(l => l + "\n")), newText = string.Concat(b.Select(l => l + "\n"));
            var hunks = TextDiff.Lines(oldText, newText);
            Assert.Equal(newText, Apply(oldText, hunks));
            var edits = hunks.Sum(h => h.Lines.Count(l => l.Kind != DiffLineKind.Context));
            Assert.Equal(a.Count + b.Count - 2 * Lcs(a, b), edits); // Myers is minimal
        }

        static int Lcs(List<string> x, List<string> y)
        {
            var t = new int[x.Count + 1, y.Count + 1];
            for (var i = 1; i <= x.Count; i++)
                for (var j = 1; j <= y.Count; j++)
                    t[i, j] = x[i - 1] == y[j - 1] ? t[i - 1, j - 1] + 1 : Math.Max(t[i - 1, j], t[i, j - 1]);
            return t[x.Count, y.Count];
        }
    }

    [Fact]
    public void Words_marks_only_the_changed_tokens()
    {
        var (old, @new) = TextDiff.Words("  \"url\": \"http://a/users/1\",", "  \"url\": \"http://a/orders/1\",");
        Assert.Equal([new TextSpan(19, 5)], old);
        Assert.Equal([new TextSpan(19, 6)], @new);
        var (o2, n2) = TextDiff.Words("same", "same");
        Assert.Empty(o2);
        Assert.Empty(n2);
    }
}
