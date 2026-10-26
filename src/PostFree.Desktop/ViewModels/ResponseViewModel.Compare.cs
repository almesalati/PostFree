namespace PostFree.Desktop.ViewModels;

public enum DiffKind { Same, Changed, Removed, Added }

/// <summary>One side-by-side row: left (older) and right (newer) line, either side empty for a pure add / remove.</summary>
public sealed record DiffRow(int? LeftNo, string Left, int? RightNo, string Right, DiffKind Kind);

/// <summary>Line diff by longest common subsequence, after trimming the common head and tail.</summary>
public static class LineDiff
{
    /// <summary>Middle (differing) section limit per side for the LCS table.</summary>
    public const int MaxLines = 2_000;

    // NOTE: classic O(n·m) LCS table (int per cell, ≤ 16 MB at the cap). Past MaxLines per side the middle is paired line by line
    // without alignment; Myers' O(ND) diff would lift the ceiling if long divergent bodies matter.
    public static List<DiffRow> Compute(string[] a, string[] b, out bool capped)
    {
        var rows = new List<DiffRow>(Math.Max(a.Length, b.Length) + 8);
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;

        for (var i = 0; i < head; i++) rows.Add(new(i + 1, a[i], i + 1, b[i], DiffKind.Same));

        int n = a.Length - head - tail, m = b.Length - head - tail;
        capped = n > MaxLines || m > MaxLines;
        if (capped)
        {
            Pair(rows, a, head, n, b, head, m);
        }
        else
        {
            // lcs[i, j] = LCS length of a[head+i..] and b[head+j..].
            var lcs = new int[(n + 1) * (m + 1)];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    lcs[i * (m + 1) + j] = a[head + i] == b[head + j]
                        ? lcs[(i + 1) * (m + 1) + j + 1] + 1
                        : Math.Max(lcs[(i + 1) * (m + 1) + j], lcs[i * (m + 1) + j + 1]);

            int x = 0, y = 0, delStart = 0, insStart = 0, dels = 0, ins = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[head + x] == b[head + y])
                {
                    Pair(rows, a, head + delStart, dels, b, head + insStart, ins);
                    dels = ins = 0;
                    rows.Add(new(head + x + 1, a[head + x], head + y + 1, b[head + y], DiffKind.Same));
                    x++; y++;
                    continue;
                }
                if (dels == 0 && ins == 0) (delStart, insStart) = (x, y);
                if (y >= m || x < n && lcs[(x + 1) * (m + 1) + y] >= lcs[x * (m + 1) + y + 1]) { x++; dels++; }
                else { y++; ins++; }
            }
            Pair(rows, a, head + delStart, dels, b, head + insStart, ins);
        }

        for (int i = a.Length - tail, j = b.Length - tail; i < a.Length; i++, j++) rows.Add(new(i + 1, a[i], j + 1, b[j], DiffKind.Same));
        return rows;
    }

    /// <summary>A run of removed lines next to a run of added ones: changed rows side by side, the longer run's rest as removed / added.</summary>
    static void Pair(List<DiffRow> rows, string[] a, int aStart, int aCount, string[] b, int bStart, int bCount)
    {
        for (var k = 0; k < Math.Max(aCount, bCount); k++)
        {
            if (k < aCount && k < bCount) rows.Add(new(aStart + k + 1, a[aStart + k], bStart + k + 1, b[bStart + k], DiffKind.Changed));
            else if (k < aCount) rows.Add(new(aStart + k + 1, a[aStart + k], null, "", DiffKind.Removed));
            else rows.Add(new(null, "", bStart + k + 1, b[bStart + k], DiffKind.Added));
        }
    }
}
