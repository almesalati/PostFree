namespace PostFree.Core.Text;

/// <summary>Case-insensitive subsequence matching for quick-open style search.</summary>
public static class FuzzyMatch
{
    /// <summary>
    /// Score of <paramref name="query"/> as a subsequence of <paramref name="text"/>, or -1 when it doesn't match.
    /// Contiguous runs, word starts and an early first match score higher; a plain substring beats a scattered match.
    /// </summary>
    // NOTE: greedy left-to-right matching, not the optimal alignment; good enough to rank a few thousand requests.
    public static int Score(ReadOnlySpan<char> query, ReadOnlySpan<char> text)
    {
        if (query.IsEmpty) return 0;
        if (query.Length > text.Length) return -1;

        var substring = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (substring >= 0)
            return 100 + query.Length * 4 + (substring == 0 ? 40 : IsWordStart(text, substring) ? 20 : 0) - Math.Min(substring, 20);

        int score = 0, qi = 0, last = -2, first = -1;
        for (var ti = 0; ti < text.Length && qi < query.Length; ti++)
        {
            if (char.ToLowerInvariant(text[ti]) != char.ToLowerInvariant(query[qi])) continue;
            if (first < 0) first = ti;
            score += 1 + (ti == last + 1 ? 5 : 0) + (IsWordStart(text, ti) ? 8 : 0);
            last = ti;
            qi++;
        }
        return qi < query.Length ? -1 : score - Math.Min(first, 20) / 2;
    }

    static bool IsWordStart(ReadOnlySpan<char> text, int i) =>
        i == 0 || !char.IsLetterOrDigit(text[i - 1]) || (char.IsUpper(text[i]) && char.IsLower(text[i - 1]));
}
