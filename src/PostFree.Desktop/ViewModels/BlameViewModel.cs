using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Git;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A blame row: the line and the hunk (commit) that last changed it. The gutter text shows on the hunk's first line only;
/// <see cref="Tint"/> 0…3 is the same for every line of one commit.
/// </summary>
public sealed record BlameLine(int No, string Text, BlameHunk Hunk, bool IsFirst, int Tint)
{
    public string ShortSha => IsFirst ? Hunk.Sha[..Math.Min(7, Hunk.Sha.Length)] : "";
    public string Author => IsFirst ? Hunk.Author : "";
    public string When => IsFirst ? MainViewModel.Ago(Hunk.When.LocalDateTime) : "";
    public string Summary => IsFirst ? Hunk.Summary : "";
    public string Details => $"{Hunk.Sha}\n{Hunk.Author} <{Hunk.Email}>\n{Hunk.When.LocalDateTime:f}\n\n{Hunk.Summary}\n\nClick to see what this commit changed.";
}

/// <summary>Who last changed a top-level field of the file, and when.</summary>
public sealed record FieldBlame(string Field, BlameHunk Hunk)
{
    public string Author => Hunk.Author;
    public string When => MainViewModel.Ago(Hunk.When.LocalDateTime);
    public string Summary => Hunk.Summary;
    public string ShortSha => Hunk.Sha[..Math.Min(7, Hunk.Sha.Length)];
    public string Details => $"{ShortSha} · {Hunk.When.LocalDateTime:f}\nClick to see what this commit changed.";
}

/// <summary>Blame of an item file at HEAD: lines with their last commit, plus the per-field summary. Click a hunk: that commit's changes.</summary>
public sealed partial class BlameViewModel(WorkspaceViewModel? owner, string path, string name) : ObservableObject
{
    public string Title => $"Blame: {name}";
    public string Path => path;

    [ObservableProperty] public partial IReadOnlyList<BlameLine> Lines { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<FieldBlame> FieldHistory { get; private set; } = [];
    [ObservableProperty] public partial string Status { get; private set; } = "Loading…";

    public async Task LoadAsync()
    {
        if (owner is null) return;
        try
        {
            var t = Perf.Now;
            var (text, hunks) = await owner.RunGitAsync(g => (g.FileAt("HEAD", path), g.Blame(path)));
            if (text is null) { Status = "This file isn't committed yet."; return; }
            var (lines, fields) = await Task.Run(() => Build(text, hunks));
            (Lines, FieldHistory, Status) = (lines, fields, $"{lines.Count:N0} lines, {hunks.Select(h => h.Sha).Distinct().Count():N0} commits");
            _ = Perf.Rendered($"blame ({lines.Count:N0} lines) → rendered", t);
        }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex))
        {
            Status = ex.Message;
        }
    }

    /// <summary>Blame rows and the field summary from the file text and its hunks.</summary>
    public static (List<BlameLine> Lines, List<FieldBlame> Fields) Build(string text, IReadOnlyList<BlameHunk> hunks)
    {
        var lines = DiffViewModel.SplitLines(text);
        var byLine = new BlameHunk?[lines.Length];
        foreach (var h in hunks)
            for (var i = h.StartLine - 1; i < h.StartLine - 1 + h.LineCount && i < lines.Length; i++)
                if (i >= 0) byLine[i] = h;

        Dictionary<string, int> tints = [];
        var unknown = new BlameHunk(1, 0, "", "", "", default, "Not committed");
        List<BlameLine> rows = new(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            var h = byLine[i] ?? unknown;
            if (!tints.TryGetValue(h.Sha, out var tint)) tints[h.Sha] = tint = tints.Count % 4;
            rows.Add(new(i + 1, lines[i], h, i == 0 || byLine[i - 1] != byLine[i], tint));
        }
        return (rows, FieldsOf(lines, byLine));
    }

    // NOTE: finds top-level fields by the store's two-space indentation ("  \"url\": …"), so it fits files written by WorkspaceStore;
    // hand-formatted JSON gets no field summary. A JSON reader with line positions would cover any layout.
    static List<FieldBlame> FieldsOf(string[] lines, BlameHunk?[] byLine)
    {
        List<(string Name, int Start)> props = [];
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length > 3 && line[0] == ' ' && line[1] == ' ' && line[2] == '"' && line.IndexOf("\":", 3, StringComparison.Ordinal) is var end and > 3)
                props.Add((line[3..end], i));
        }
        List<FieldBlame> fields = [];
        for (var p = 0; p < props.Count; p++)
        {
            var stop = p + 1 < props.Count ? props[p + 1].Start : lines.Length;
            BlameHunk? latest = null;
            for (var i = props[p].Start; i < stop; i++)
            {
                if (p + 1 == props.Count && lines[i] == "}") break; // the object's closing brace
                if (byLine[i] is { } h && (latest is null || h.When > latest.When)) latest = h;
            }
            if (latest is not null) fields.Add(new(Label(props[p].Name), latest));
        }
        return fields;
    }

    /// <summary>"intervalMinutes" → "Interval minutes", with the names the field diff spells differently.</summary>
    static string Label(string name) => name switch
    {
        "url" => "URL",
        "grpc" => "gRPC",
        "webSocket" => "WebSocket",
        "seq" => "Order",
        _ when name.Length > 0 => string.Concat(name.Select((c, i) => i == 0 ? char.ToUpperInvariant(c).ToString()
            : char.IsUpper(c) && !char.IsUpper(name[i - 1]) ? " " + char.ToLowerInvariant(c) : c.ToString())),
        _ => name,
    };

    [RelayCommand]
    void OpenCommit(BlameHunk? hunk)
    {
        if (owner is null || hunk is not { Sha.Length: > 0 }) return;
        owner.ShowCommitChanges(new GitCommitInfo(hunk.Sha, hunk.Summary, hunk.Author, hunk.When), path);
    }
}
