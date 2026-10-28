namespace PostFree.Core.Git;

/// <summary>
/// One line piece of a history graph row. Top half: from lane <see cref="From"/> at the row's top to <see cref="To"/> at its middle;
/// bottom half (<see cref="Bottom"/>): from the middle to the row's bottom. Colour it by the lane it comes from (top) or goes to (bottom).
/// </summary>
public readonly record struct GraphEdge(int From, int To, bool Bottom);

/// <summary>A row of the graph: the commit's dot in lane <see cref="Column"/>, the lines through the row and the lanes it spans.</summary>
public sealed record GraphRow(int Column, IReadOnlyList<GraphEdge> Edges, int Lanes);

/// <summary>
/// Lays out a history (newest first, parents after children, as <see cref="GitSync.Graph"/> returns it) into lanes. Each lane waits
/// for one commit; a commit takes the first lane waiting for it (others waiting for it merge in), its first parent continues that lane
/// and other parents get a lane. A lane is reused as soon as it frees up, so the graph stays narrow. O(commits × lanes).
/// </summary>
public static class GraphLayout
{
    public static IReadOnlyList<GraphRow> Layout(IReadOnlyList<GitGraphCommit> commits)
    {
        var rows = new GraphRow[commits.Count];
        List<string?> lanes = [];
        for (var r = 0; r < commits.Count; r++)
        {
            var commit = commits[r];
            var edges = new List<GraphEdge>(lanes.Count + 2);
            var before = lanes.ToArray();
            var column = lanes.IndexOf(commit.Sha);
            for (var j = 0; j < lanes.Count; j++)
            {
                if (lanes[j] is null) continue;
                if (lanes[j] == commit.Sha)
                {
                    edges.Add(new(j, column, false));
                    if (j != column) lanes[j] = null; // merged into the commit's lane
                }
                else edges.Add(new(j, j, false));
            }
            if (column < 0) column = Free(lanes); // a branch tip: no line from above

            lanes[column] = commit.Parents.Count > 0 ? commit.Parents[0] : null;
            for (var p = 1; p < commit.Parents.Count; p++)
            {
                var parent = commit.Parents[p];
                var lane = lanes.IndexOf(parent);
                if (lane < 0) lanes[lane = Free(lanes)] = parent;
                edges.Add(new(column, lane, true));
            }
            for (var j = 0; j < lanes.Count; j++)
                if (lanes[j] is not null && (j == column || j < before.Length && before[j] == lanes[j]))
                    edges.Add(new(j, j, true)); // the commit's lane, or one passing by (a merge into it adds its own line above)
            while (lanes.Count > 0 && lanes[^1] is null) lanes.RemoveAt(lanes.Count - 1);
            var width = column + 1;
            foreach (var e in edges) width = Math.Max(width, Math.Max(e.From, e.To) + 1);
            rows[r] = new(column, edges, width);
        }
        return rows;
    }

    static int Free(List<string?> lanes)
    {
        var free = lanes.IndexOf(null);
        if (free >= 0) return free;
        lanes.Add(null);
        return lanes.Count - 1;
    }
}
