using System.Buffers;

namespace PostFree.Core.Text;

public enum DiffLineKind { Context, Removed, Added }

/// <summary>One line of a hunk. <paramref name="OldLine"/> / <paramref name="NewLine"/> are 1-based; 0 = not on that side.</summary>
public sealed record DiffLine(DiffLineKind Kind, int OldLine, int NewLine, string Text);

/// <summary>A side-by-side row: context on both sides, or a removed and/or added line (a pair = a modified line).</summary>
public readonly record struct DiffRow(DiffLine? Old, DiffLine? New)
{
    public bool IsModified => Old is { Kind: DiffLineKind.Removed } && New is { Kind: DiffLineKind.Added };
}

/// <summary>Changed lines with context, in inline order (each change: its removed lines, then its added lines).</summary>
public sealed record DiffHunk(int OldStart, int OldCount, int NewStart, int NewCount, IReadOnlyList<DiffLine> Lines)
{
    /// <summary>The hunk for a side-by-side view: each run of removed lines paired, in order, with the added lines after it.</summary>
    public IReadOnlyList<DiffRow> Rows()
    {
        var rows = new List<DiffRow>(Lines.Count);
        for (var i = 0; i < Lines.Count;)
        {
            if (Lines[i].Kind == DiffLineKind.Context) { rows.Add(new(Lines[i], Lines[i])); i++; continue; }
            int removed = i;
            while (i < Lines.Count && Lines[i].Kind == DiffLineKind.Removed) i++;
            int added = i;
            while (i < Lines.Count && Lines[i].Kind == DiffLineKind.Added) i++;
            for (int r = removed, a = added; r < added || a < i; r++, a++)
                rows.Add(new(r < added ? Lines[r] : null, a < i ? Lines[a] : null));
        }
        return rows;
    }
}

/// <summary>A changed character range inside a line.</summary>
public readonly record struct TextSpan(int Start, int Length);

/// <summary>
/// Line diff (Myers O(ND), linear-space middle-snake bisection, common prefix/suffix trimmed at every level) and word-level
/// changes inside a modified line pair. Lines split on \n (a trailing \r is dropped, so CRLF and LF compare equal).
/// </summary>
public static class TextDiff
{
    /// <summary>Above this many characters (old + new) the files aren't diffed: everything is one removed + added change.</summary>
    // NOTE: hard size cap keeps a pathological pair from stalling the diff view; raise it (or diff in chunks) if real
    // workspace files grow past it.
    public const int MaxChars = 16 * 1024 * 1024;

    /// <summary>Edit-graph work allowed per bisection, in (lines x distance) steps; beyond it that sub-range becomes a plain
    /// replace. Keeps two large, completely different files from taking seconds.</summary>
    // NOTE: like GNU diff's "too expensive" heuristic the result may then be longer than minimal; raise the budget for
    // exact diffs of very different large files.
    const long Budget = 50_000_000;

    /// <summary>Hunks with <paramref name="context"/> unchanged lines around each change (int.MaxValue: the whole file).</summary>
    public static IReadOnlyList<DiffHunk> Lines(string? oldText, string? newText, int context = 3)
    {
        oldText ??= ""; newText ??= "";
        var oldLines = Split(oldText);
        var newLines = Split(newText);
        bool[] removed = new bool[oldLines.Count], added = new bool[newLines.Count];
        if ((long)oldText.Length + newText.Length > MaxChars) { Array.Fill(removed, true); Array.Fill(added, true); }
        else
        {
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var lookup = ids.GetAlternateLookup<ReadOnlySpan<char>>();
            Diff(Ids(oldText, oldLines, lookup), Ids(newText, newLines, lookup), removed, added);
        }
        return Hunks(oldText, oldLines, newText, newLines, removed, added, Math.Max(0, context));
    }

    /// <summary>Changed ranges of a modified line pair, by word (letters/digits/_), whitespace run or single symbol.</summary>
    public static (IReadOnlyList<TextSpan> Old, IReadOnlyList<TextSpan> New) Words(string oldLine, string newLine)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var lookup = ids.GetAlternateLookup<ReadOnlySpan<char>>();
        var oldTokens = Tokens(oldLine);
        var newTokens = Tokens(newLine);
        bool[] removed = new bool[oldTokens.Count], added = new bool[newTokens.Count];
        Diff(Ids(oldLine, oldTokens, lookup), Ids(newLine, newTokens, lookup), removed, added);
        return (Spans(oldTokens, removed), Spans(newTokens, added));
    }

    // ---- splitting ----

    static List<(int Start, int Length)> Split(string text)
    {
        var lines = new List<(int, int)>(text.Length / 32 + 1);
        if (text.Length == 0) return lines;
        var start = 0;
        while (true)
        {
            var nl = text.IndexOf('\n', start);
            var end = nl < 0 ? text.Length : nl;
            var len = end - start;
            if (len > 0 && text[end - 1] == '\r') len--;
            if (nl >= 0 || len > 0) lines.Add((start, len)); // a final newline doesn't make an extra empty line
            if (nl < 0) return lines;
            start = nl + 1;
            if (start == text.Length) return lines;
        }
    }

    static List<(int Start, int Length)> Tokens(string line)
    {
        var tokens = new List<(int, int)>();
        for (var i = 0; i < line.Length;)
        {
            var start = i;
            var c = line[i];
            if (char.IsLetterOrDigit(c) || c == '_') while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
            else if (char.IsWhiteSpace(c)) while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            else i++;
            tokens.Add((start, i - start));
        }
        return tokens;
    }

    static int[] Ids(string text, List<(int Start, int Length)> parts, Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup)
    {
        var ids = new int[parts.Count];
        for (var i = 0; i < ids.Length; i++)
        {
            var span = text.AsSpan(parts[i].Start, parts[i].Length);
            if (!lookup.TryGetValue(span, out var id)) lookup[span] = id = lookup.Dictionary.Count;
            ids[i] = id;
        }
        return ids;
    }

    static List<TextSpan> Spans(List<(int Start, int Length)> tokens, bool[] changed)
    {
        var spans = new List<TextSpan>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!changed[i]) continue;
            var (start, length) = tokens[i];
            if (spans.Count > 0 && spans[^1].Start + spans[^1].Length == start) spans[^1] = new(spans[^1].Start, spans[^1].Length + length);
            else spans.Add(new(start, length));
        }
        return spans;
    }

    // ---- Myers ----

    /// <summary>Marks the lines of a not in b (<paramref name="removed"/>) and of b not in a (<paramref name="added"/>).</summary>
    static void Diff(int[] a, int[] b, bool[] removed, bool[] added) => Diff(a, 0, a.Length, b, 0, b.Length, removed, added);

    static void Diff(int[] a, int aLo, int aHi, int[] b, int bLo, int bHi, bool[] removed, bool[] added)
    {
        while (aLo < aHi && bLo < bHi && a[aLo] == b[bLo]) { aLo++; bLo++; }
        while (aLo < aHi && bLo < bHi && a[aHi - 1] == b[bHi - 1]) { aHi--; bHi--; }
        if (aLo == aHi || bLo == bHi || !Bisect(a, aLo, aHi, b, bLo, bHi, removed, added))
        {
            removed.AsSpan(aLo, aHi - aLo).Fill(true);
            added.AsSpan(bLo, bHi - bLo).Fill(true);
        }
    }

    /// <summary>Finds the middle snake of a[aLo..aHi) vs b[bLo..bHi) and recurses on both halves; false when over budget.</summary>
    static bool Bisect(int[] a, int aLo, int aHi, int[] b, int bLo, int bHi, bool[] removed, bool[] added)
    {
        int n = aHi - aLo, m = bHi - bLo;
        var maxD = (int)Math.Min((n + m + 1) / 2, Math.Max(64, Budget / (n + m)));
        int offset = maxD + 1, length = 2 * maxD + 3;
        var pool = ArrayPool<int>.Shared;
        int[] v1 = pool.Rent(length), v2 = pool.Rent(length);
        try
        {
            v1.AsSpan(0, length).Fill(-1);
            v2.AsSpan(0, length).Fill(-1);
            v1[offset + 1] = 0;
            v2[offset + 1] = 0;
            var delta = n - m;
            var front = (delta & 1) != 0; // odd delta: the paths meet while extending the forward one
            int k1Start = 0, k1End = 0, k2Start = 0, k2End = 0;
            for (var d = 0; d < maxD; d++)
            {
                for (var k1 = -d + k1Start; k1 <= d - k1End; k1 += 2)
                {
                    var i1 = offset + k1;
                    var x1 = k1 == -d || (k1 != d && v1[i1 - 1] < v1[i1 + 1]) ? v1[i1 + 1] : v1[i1 - 1] + 1;
                    var y1 = x1 - k1;
                    while (x1 < n && y1 < m && a[aLo + x1] == b[bLo + y1]) { x1++; y1++; }
                    v1[i1] = x1;
                    if (x1 > n) k1End += 2; // ran off the right of the graph
                    else if (y1 > m) k1Start += 2; // ran off the bottom
                    else if (front)
                    {
                        var i2 = offset + delta - k1;
                        if (i2 >= 0 && i2 < length && v2[i2] != -1 && x1 >= n - v2[i2])
                        {
                            Split(x1, y1);
                            return true;
                        }
                    }
                }
                for (var k2 = -d + k2Start; k2 <= d - k2End; k2 += 2)
                {
                    var i2 = offset + k2;
                    var x2 = k2 == -d || (k2 != d && v2[i2 - 1] < v2[i2 + 1]) ? v2[i2 + 1] : v2[i2 - 1] + 1;
                    var y2 = x2 - k2;
                    while (x2 < n && y2 < m && a[aHi - x2 - 1] == b[bHi - y2 - 1]) { x2++; y2++; }
                    v2[i2] = x2;
                    if (x2 > n) k2End += 2;
                    else if (y2 > m) k2Start += 2;
                    else if (!front)
                    {
                        var i1 = offset + delta - k2;
                        if (i1 >= 0 && i1 < length && v1[i1] != -1)
                        {
                            var x1 = v1[i1];
                            var y1 = x1 - (i1 - offset);
                            if (x1 >= n - x2)
                            {
                                Split(x1, y1);
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }
        finally
        {
            pool.Return(v1);
            pool.Return(v2);
        }

        void Split(int x, int y)
        {
            Diff(a, aLo, aLo + x, b, bLo, bLo + y, removed, added);
            Diff(a, aLo + x, aHi, b, bLo + y, bHi, removed, added);
        }
    }

    // ---- hunks ----

    static List<DiffHunk> Hunks(string oldText, List<(int Start, int Length)> oldLines, string newText,
        List<(int Start, int Length)> newLines, bool[] removed, bool[] added, int context)
    {
        // Changes as (old start, old end, new start, new end), aligned on the unchanged lines between them.
        var changes = new List<(int Os, int Oe, int Ns, int Ne)>();
        int i = 0, j = 0;
        while (i < removed.Length || j < added.Length)
        {
            if (i < removed.Length && j < added.Length && !removed[i] && !added[j]) { i++; j++; continue; }
            int os = i, ns = j;
            while (i < removed.Length && removed[i]) i++;
            while (j < added.Length && added[j]) j++;
            changes.Add((os, i, ns, j));
        }
        var hunks = new List<DiffHunk>();
        for (var c = 0; c < changes.Count;)
        {
            var first = c;
            // Join changes whose gap fits both changes' context.
            while (c + 1 < changes.Count && changes[c + 1].Os - changes[c].Oe <= 2L * context) c++;
            var last = changes[c++];
            var start = changes[first];
            int oldFrom = (int)Math.Max(0, start.Os - (long)context), oldTo = (int)Math.Min(removed.Length, last.Oe + (long)context);
            int newFrom = start.Ns - (start.Os - oldFrom), newTo = last.Ne + (oldTo - last.Oe);
            var lines = new List<DiffLine>(oldTo - oldFrom + newTo - newFrom);
            int o = oldFrom, n = newFrom;
            for (var k = first; k < c; k++)
            {
                var ch = changes[k];
                for (; o < ch.Os; o++, n++) lines.Add(new(DiffLineKind.Context, o + 1, n + 1, Text(oldText, oldLines[o])));
                for (; o < ch.Oe; o++) lines.Add(new(DiffLineKind.Removed, o + 1, 0, Text(oldText, oldLines[o])));
                for (; n < ch.Ne; n++) lines.Add(new(DiffLineKind.Added, 0, n + 1, Text(newText, newLines[n])));
            }
            for (; o < oldTo; o++, n++) lines.Add(new(DiffLineKind.Context, o + 1, n + 1, Text(oldText, oldLines[o])));
            hunks.Add(new(oldFrom + 1, oldTo - oldFrom, newFrom + 1, newTo - newFrom, lines));
        }
        return hunks;

        static string Text(string text, (int Start, int Length) line) => text.Substring(line.Start, line.Length);
    }
}
