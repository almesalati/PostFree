using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum MergeChoice { Unresolved, Mine, Theirs, Both }

/// <summary>One differing block of a manual merge: my lines, their lines, and which the result takes.</summary>
public sealed partial class MergeHunk(MergeViewModel owner, int index, string[] mine, string[] theirs, int mineStart) : ObservableObject
{
    /// <summary>Index of the hunk's first line in my file (where theirs would be inserted when I have none).</summary>
    public int MineStart => mineStart;
    public int Index => index;
    public string Label => $"Change {index + 1}";
    public IReadOnlyList<string> Mine => mine;
    public IReadOnlyList<string> Theirs => theirs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoiceText))]
    public partial MergeChoice Choice { get; set; }

    public string ChoiceText => Choice switch
    {
        MergeChoice.Mine => "Mine",
        MergeChoice.Theirs => "Theirs",
        MergeChoice.Both => "Mine, then theirs",
        _ => "Not resolved (mine for now)",
    };

    /// <summary>Hunk buttons work while the result hasn't been edited by hand.</summary>
    public bool CanChoose => !owner.IsEdited;

    internal void EditedChanged() => OnPropertyChanged(nameof(CanChoose));

    [RelayCommand] void AcceptMine() => owner.Choose(this, MergeChoice.Mine);
    [RelayCommand] void AcceptTheirs() => owner.Choose(this, MergeChoice.Theirs);
    [RelayCommand] void AcceptBoth() => owner.Choose(this, MergeChoice.Both);
}

/// <summary>The action bar row above a hunk in the merge view's diff.</summary>
public sealed record DiffHunkRow(MergeHunk Hunk) : DiffItem;

/// <summary>
/// Manual merge of one conflicted file: mine | theirs as a diff with accept mine / theirs / both per hunk, and the editable result
/// (unresolved hunks keep my lines). Save validates JSON files, then hands the result to the caller's save (sync conflicts:
/// <c>GitSync.ResolveConflict(path, merged)</c>; a pull request's "Update branch" passes its own).
/// </summary>
public sealed partial class MergeViewModel : ObservableObject, ICloseable
{
    readonly Func<string, Task> _save;
    readonly List<MergeHunk> _hunks = [];
    readonly string[] _mine;
    string _composed = "";

    /// <summary>Builds the diff and the first result: call off the UI thread for large files (<see cref="CreateAsync"/>).</summary>
    public MergeViewModel(string path, string? mine, string? theirs, Func<string, Task> save)
    {
        Path = path;
        _save = save;
        var t = Perf.Now;
        _mine = DiffViewModel.SplitLines(mine);
        var hunks = TextDiff.Lines(mine, theirs, context: 0); // one hunk per differing block
        foreach (var h in hunks)
            _hunks.Add(new MergeHunk(this, _hunks.Count, [.. h.Lines.Where(l => l.Kind == DiffLineKind.Removed).Select(l => l.Text)],
                [.. h.Lines.Where(l => l.Kind == DiffLineKind.Added).Select(l => l.Text)], h.OldStart - 1));
        Diff = DiffViewModel.Build(mine, theirs, hunks, null, i => new DiffHunkRow(_hunks[i]));
        Result = _composed = Compose();
        Perf.Log($"merge built ({_mine.Length:N0} lines, {_hunks.Count} hunks)", t);
    }

    public static Task<MergeViewModel> CreateAsync(string path, string? mine, string? theirs, Func<string, Task> save) =>
        Task.Run(() => new MergeViewModel(path, mine, theirs, save));

    /// <summary>A sync conflict: mine = HEAD, theirs = MERGE_HEAD; Save resolves the file in the index.</summary>
    public static async Task<MergeViewModel> ForConflictAsync(WorkspaceViewModel owner, string path)
    {
        var (mine, theirs) = await owner.RunGitAsync(g => (g.FileAt("HEAD", path), g.FileAt("MERGE_HEAD", path)));
        return await CreateAsync(path, mine, theirs, merged => owner.RunGitAsync(g => { g.ResolveConflict(path, merged); return true; }));
    }

    public string Path { get; }
    public string Title => $"Merge {System.IO.Path.GetFileName(Path)}";
    public DiffViewModel Diff { get; }
    public IReadOnlyList<MergeHunk> Hunks => _hunks;

    /// <summary>True once saved (the window's caller marks the file resolved).</summary>
    public bool Saved { get; private set; }

    public event Action? CloseRequested;

    [ObservableProperty] public partial string Result { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Hint))]
    public partial bool IsEdited { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial string Error { get; private set; } = "";

    public string Hint => IsEdited ? "Edited by hand: the hunk buttons are off until you reset the result."
        : _hunks.Count(h => h.Choice == MergeChoice.Unresolved) is var open and > 0 ? $"{open} of {_hunks.Count} changes still use your version."
        : _hunks.Count == 0 ? "Both versions are the same." : "Every change is resolved.";

    partial void OnResultChanged(string value)
    {
        var edited = value != _composed;
        if (edited == IsEdited) return;
        IsEdited = edited;
        foreach (var h in _hunks) h.EditedChanged();
    }

    internal void Choose(MergeHunk hunk, MergeChoice choice)
    {
        if (IsEdited) return;
        hunk.Choice = choice;
        Result = _composed = Compose();
        OnPropertyChanged(nameof(Hint));
    }

    [RelayCommand]
    void Reset()
    {
        _composed = Compose();
        Result = _composed;
        IsEdited = false;
        foreach (var h in _hunks) h.EditedChanged();
    }

    /// <summary>My lines with each hunk's chosen side spliced in (mine while unresolved), LF line endings.</summary>
    string Compose()
    {
        var sb = new StringBuilder();
        var at = 0;
        foreach (var h in _hunks)
        {
            for (; at < h.MineStart; at++) sb.Append(_mine[at]).Append('\n');
            if (h.Choice is MergeChoice.Unresolved or MergeChoice.Mine or MergeChoice.Both) foreach (var l in h.Mine) sb.Append(l).Append('\n');
            if (h.Choice is MergeChoice.Theirs or MergeChoice.Both) foreach (var l in h.Theirs) sb.Append(l).Append('\n');
            at += h.Mine.Count;
        }
        for (; at < _mine.Length; at++) sb.Append(_mine[at]).Append('\n');
        return sb.ToString();
    }

    /// <summary>The validation error of <paramref name="text"/> for a JSON file, or null when it may be saved.</summary>
    public static string? Validate(string path, string text)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? null : "The result must be a JSON object.";
        }
        catch (JsonException ex)
        {
            return $"The result isn't valid JSON: {ex.Message}";
        }
    }

    bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    async Task Save()
    {
        IsBusy = true;
        Error = "";
        try
        {
            var text = Result;
            if (await Task.Run(() => Validate(Path, text)) is { } error) { Error = error; return; }
            await _save(text);
            Saved = true;
            CloseRequested?.Invoke();
        }
        catch (Exception ex) when (ChangesViewModel.IsGitError(ex))
        {
            Error = ex.Message;
        }
        finally { IsBusy = false; }
    }
}
