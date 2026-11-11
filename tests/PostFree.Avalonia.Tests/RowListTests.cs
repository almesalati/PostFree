using System.Collections.Specialized;
using PostFree.Desktop.ViewModels;
using Xunit;

namespace PostFree.Desktop.Tests;

/// <summary>RowList.Update: always ends at the target list, and a few scattered changes stay a few small notifications.</summary>
public sealed class RowListTests
{
    [Fact]
    public void Two_changes_far_apart_are_two_small_edits()
    {
        var rows = Enumerable.Range(0, 500).Select(i => $"r{i}").ToList();
        var list = new RowList<string>(rows.ToList());
        List<NotifyCollectionChangedEventArgs> events = [];
        list.CollectionChanged += (_, e) => events.Add(e);

        var next = rows.ToList();
        next.RemoveAt(10);         // one row leaves near the top
        next.Insert(400, "added"); // another arrives far below
        list.Update(next);

        Assert.Equal(next, list);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Single((e.NewItems ?? e.OldItems)!));
    }

    [Fact]
    public void Random_edits_always_end_at_the_target()
    {
        var rng = new Random(7);
        for (var round = 0; round < 2000; round++)
        {
            var old = Enumerable.Range(0, rng.Next(0, 40)).Select(i => $"r{i}").ToList();
            var next = old.Where(_ => rng.Next(5) != 0).ToList();
            for (var k = rng.Next(0, 6); k > 0; k--) next.Insert(rng.Next(next.Count + 1), $"n{round}-{k}");
            if (next.Count > 1 && rng.Next(3) == 0) // a move
            {
                var from = rng.Next(next.Count);
                var row = next[from];
                next.RemoveAt(from);
                next.Insert(rng.Next(next.Count + 1), row);
            }
            var list = new RowList<string>(old.ToList());
            list.Update(next);
            Assert.Equal(next, list);
        }
    }
}
