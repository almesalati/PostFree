using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum DiffKind { Same, Changed, Removed, Added }

/// <summary>One side-by-side row: left (older) and right (newer) line, either side empty for a pure add / remove.</summary>
public sealed record DiffRow(int? LeftNo, string Left, int? RightNo, string Right, DiffKind Kind);

/// <summary>Whole-file side-by-side rows of two texts (response history compare), from Core's <see cref="TextDiff"/>.</summary>
public static class LineDiff
{
    public static List<DiffRow> Compute(string oldText, string newText)
    {
        // Unlimited context: one hunk spanning the file, or none when the texts are equal.
        var hunks = TextDiff.Lines(oldText, newText, int.MaxValue);
        if (hunks.Count == 0) return [.. DiffViewModel.SplitLines(oldText).Select((l, i) => new DiffRow(i + 1, l, i + 1, l, DiffKind.Same))];
        return [.. hunks[0].Rows().Select(r =>
            r.IsModified ? new DiffRow(r.Old!.OldLine, r.Old.Text, r.New!.NewLine, r.New.Text, DiffKind.Changed)
            : r.Old is { Kind: DiffLineKind.Context } same ? new DiffRow(same.OldLine, same.Text, same.NewLine, same.Text, DiffKind.Same)
            : r.Old is { } o ? new DiffRow(o.OldLine, o.Text, null, "", DiffKind.Removed)
            : new DiffRow(null, "", r.New!.NewLine, r.New.Text, DiffKind.Added))];
    }
}
