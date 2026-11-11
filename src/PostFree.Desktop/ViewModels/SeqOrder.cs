namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Manual order by <c>seq</c> (hosts, brokers, database groups and connections): where moved items go among their siblings, and
/// which files to rewrite for it. Only the items whose position changed are saved, so a reorder shows in git as small as it is.
/// </summary>
static class SeqOrder
{
    /// <summary>The siblings in their new order: <paramref name="moved"/> in front of <paramref name="before"/>, or last.</summary>
    public static List<T> Arrange<T>(IEnumerable<T> siblings, List<T> moved, Func<T, Guid> id, Guid? before)
    {
        var ids = moved.Select(id).ToHashSet();
        var order = siblings.Where(s => !ids.Contains(id(s))).ToList();
        var at = before is { } b ? order.FindIndex(s => id(s) == b) : -1;
        order.InsertRange(at < 0 ? order.Count : at, moved);
        return order;
    }

    /// <summary>Saves the items whose position changed, keeping every other Seq: each rewritten file shows up in the workspace's git history.</summary>
    public static void Renumber<T>(List<T> order, Func<T, Guid> id, Func<T, int> seqOf, HashSet<Guid> moved, Action<T, int> save)
    {
        var previous = -1;
        foreach (var item in order)
        {
            var isMoved = moved.Contains(id(item));
            var seq = isMoved || seqOf(item) <= previous ? previous + 1 : seqOf(item);
            if (isMoved || seq != seqOf(item)) save(item, seq);
            previous = seq;
        }
    }
}
