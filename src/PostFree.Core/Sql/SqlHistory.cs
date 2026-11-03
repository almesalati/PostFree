using System.Text;
using System.Text.Json;
using PostFree.Core.Storage;

namespace PostFree.Core.Sql;

/// <summary>One query run: what, where, when, how it went.</summary>
public sealed record SqlHistoryEntry(DateTimeOffset At, Guid? ConnectionId, string? Database, string Sql, double Ms, long Rows, string? Error);

/// <summary>
/// The local query history, <c>.postfree/sql-history.jsonl</c> (one JSON entry per line, newest last; never committed or sent).
/// Appends are one write; the file is cut back to the newest <see cref="Max"/> entries when it grows past twice that. Call off the UI thread.
/// </summary>
public sealed class SqlHistory(string workspaceRoot)
{
    public const int Max = 500;
    readonly string _path = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "sql-history.jsonl");
    readonly Lock _gate = new();

    public void Append(SqlHistoryEntry entry)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, JsonSerializer.Serialize(entry, WorkspaceStore.Json).ReplaceLineEndings(" ") + "\n");
            if (new FileInfo(_path).Length > Max * 2 * 512) Trim();
        }
    }

    /// <summary>Newest first; damaged lines are skipped.</summary>
    public List<SqlHistoryEntry> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return [];
            List<SqlHistoryEntry> entries = [];
            foreach (var line in File.ReadLines(_path))
            {
                if (line.Length == 0) continue;
                try { if (JsonSerializer.Deserialize<SqlHistoryEntry>(line, WorkspaceStore.Json) is { } e) entries.Add(e); }
                catch (JsonException) { }
            }
            entries.Reverse();
            return entries.Count > Max ? entries.GetRange(0, Max) : entries;
        }
    }

    public void Clear()
    {
        lock (_gate) File.Delete(_path);
    }

    void Trim()
    {
        var lines = File.ReadAllLines(_path);
        var keep = lines.Length > Max ? lines[^Max..] : lines;
        WorkspaceStore.WriteAtomic(_path, Encoding.UTF8.GetBytes(string.Join("\n", keep) + "\n"));
    }
}
