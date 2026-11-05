namespace PostFree.Core.Text;

/// <summary>Text with digit runs compared by value: file2 before file10, 10.0.0.9 before 10.0.0.10. Letters compare case-insensitively.</summary>
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        ReadOnlySpan<char> a = x, b = y;
        while (a.Length > 0 && b.Length > 0)
        {
            bool da = char.IsAsciiDigit(a[0]), db = char.IsAsciiDigit(b[0]);
            int la = Run(a, da), lb = Run(b, db);
            int c;
            if (da && db)
            {
                ReadOnlySpan<char> na = a[..la].TrimStart('0'), nb = b[..lb].TrimStart('0');
                c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : na.SequenceCompareTo(nb);
            }
            else c = a[..la].CompareTo(b[..lb], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            a = a[la..];
            b = b[lb..];
        }
        return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(x, y);

        static int Run(ReadOnlySpan<char> s, bool digits)
        {
            var i = 1;
            while (i < s.Length && char.IsAsciiDigit(s[i]) == digits) i++;
            return i;
        }
    }
}
