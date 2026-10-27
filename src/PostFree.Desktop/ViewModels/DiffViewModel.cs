using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>A row of the text diff list: a line, a collapsed run of unchanged lines, or a merge hunk's action bar.</summary>
public abstract record DiffItem;

/// <summary>
/// One line row. Side by side: the left (old) and right (new) line, either empty for a pure add / remove. Inline: a removed or an
/// added line (a modified pair becomes both, each knowing its <see cref="Partner"/>), or an unchanged one. The changed words are
/// computed when the row is first shown (only realized rows).
/// </summary>
public sealed record DiffTextRow(DiffKind Kind, int? LeftNo, string Left, int? RightNo, string Right, string? Partner = null) : DiffItem
{
    static readonly IReadOnlyList<TextSpan> None = [];
    (IReadOnlyList<TextSpan> Old, IReadOnlyList<TextSpan> New)? _words;

    (IReadOnlyList<TextSpan> Old, IReadOnlyList<TextSpan> New) Words() => _words ??= Kind switch
    {
        DiffKind.Changed => TextDiff.Words(Left, Right),
        DiffKind.Removed when Partner is not null => TextDiff.Words(Left, Partner),
        DiffKind.Added when Partner is not null => TextDiff.Words(Partner, Right),
        _ => (None, None),
    };

    public bool IsOld => Kind is DiffKind.Removed or DiffKind.Changed;
    public bool IsNew => Kind is DiffKind.Added or DiffKind.Changed;
    public IReadOnlyList<TextSpan> LeftWords => Kind is DiffKind.Changed or DiffKind.Removed ? Words().Old : None;
    public IReadOnlyList<TextSpan> RightWords => Kind is DiffKind.Changed or DiffKind.Added ? Words().New : None;
    // Inline rows carry one side.
    public string Text => Kind == DiffKind.Added ? Right : Left;
    public IReadOnlyList<TextSpan> TextWords => Kind == DiffKind.Added ? RightWords : LeftWords;
    public string Sign => Kind switch { DiffKind.Added => "+", DiffKind.Removed => "−", _ => "" };
}

/// <summary><see cref="Count"/> unchanged lines from old line index <see cref="OldFrom"/> (0-based) collapsed; new line = old + <see cref="Delta"/>.</summary>
public sealed record DiffFold(int OldFrom, int Count, int Delta) : DiffItem
{
    public string Text => Count == 1 ? "1 unchanged line" : $"{Count:N0} unchanged lines";
}

/// <summary>Field-mode group header ("Headers").</summary>
public sealed record FieldGroup(string Name);

/// <summary>Field-mode row: the field within its group, old → new; a masked (secret) value shows only that it changed.</summary>
public sealed record FieldRow(string Field, string? Old, string? New, FieldChangeKind Kind, bool Masked)
{
    public bool HasOld => !Masked && Old is not null;
    public bool HasNew => !Masked && New is not null;
    public string KindText => Masked ? "changed" : Kind switch { FieldChangeKind.Added => "added", FieldChangeKind.Removed => "removed", _ => "" };
}

/// <summary>Observable list whose ranges change in one notification each (expanding a fold of thousands of lines).</summary>
public sealed class RowList<T> : ObservableCollection<T>
{
    public RowList(List<T> items) : base(items) { }

    List<T> List => (List<T>)Items;

    public void ReplaceAt(int index, List<T> items)
    {
        CheckReentrancy();
        var old = List[index];
        List.RemoveAt(index);
        List.InsertRange(index, items);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, old, index));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, (IList)items, index));
    }
}

/// <summary>
/// The diff of two texts, for <c>DiffView</c>: text rows (side by side or inline, unchanged runs collapsed to <see cref="Context"/>
/// lines around each change, next / previous change) and, for workspace item files, the field-level changes (the default mode).
/// Build it off the UI thread with <see cref="Build"/>; toggling modes and expanding folds are cheap.
/// </summary>
public sealed partial class DiffViewModel : ObservableObject
{
    public const int Context = 3;

    readonly string[] _old;
    readonly IReadOnlyList<DiffHunk> _hunks; // context 0: one hunk per change block
    readonly Func<int, DiffItem>? _hunkHeader;

    DiffViewModel(string[] oldLines, IReadOnlyList<DiffHunk> hunks, IReadOnlyList<FieldChange> fields, Func<int, DiffItem>? hunkHeader)
    {
        _old = oldLines;
        _hunks = hunks;
        _hunkHeader = hunkHeader;
        int changed = 0, added = 0, removed = 0;
        foreach (var h in hunks)
        {
            var pairs = Math.Min(h.OldCount, h.NewCount);
            changed += pairs;
            removed += h.OldCount - pairs;
            added += h.NewCount - pairs;
        }
        Summary = hunks.Count == 0 ? "No differences" : $"{changed:N0} changed, {added:N0} added, {removed:N0} removed";
        // An empty field list: not an item file, invalid JSON (conflict markers) or no field change; the text diff shows instead.
        CanShowFields = fields.Count > 0;
        List<object> rows = [];
        foreach (var g in fields.GroupBy(f => f.Path.Split(RequestDiff.Separator, 2)[0]))
        {
            rows.Add(new FieldGroup(g.Key));
            foreach (var f in g)
                rows.Add(new FieldRow(f.Path.IndexOf(RequestDiff.Separator, StringComparison.Ordinal) is var at and >= 0 ? f.Path[(at + RequestDiff.Separator.Length)..] : "",
                    f.Old, f.New, f.Kind, f.Masked));
        }
        Fields = rows;
        ShowFields = CanShowFields;
        Inline = AppSettings.Current?.DiffInline == true;
    }

    /// <summary>
    /// Diffs <paramref name="oldText"/> → <paramref name="newText"/> (null = the file isn't there). <paramref name="path"/>: the
    /// workspace-relative file, for the field mode of item files. <paramref name="hunkHeader"/>: a row above each change block (merge).
    /// </summary>
    public static DiffViewModel Build(string? oldText, string? newText, string? path = null, Func<int, DiffItem>? hunkHeader = null)
    {
        var t = Perf.Now;
        var hunks = TextDiff.Lines(oldText, newText, context: 0);
        Perf.Log($"text diff ({(oldText?.Length ?? 0) + (newText?.Length ?? 0):N0} chars)", t);
        return Build(oldText, newText, hunks, path, hunkHeader);
    }

    /// <summary>As <see cref="Build(string?, string?, string?, Func{int, DiffItem}?)"/> with hunks already computed (context 0).</summary>
    public static DiffViewModel Build(string? oldText, string? newText, IReadOnlyList<DiffHunk> hunks, string? path, Func<int, DiffItem>? hunkHeader)
    {
        var t = Perf.Now;
        var fields = path is null ? [] : RequestDiff.Compare(path, oldText, newText);
        var vm = new DiffViewModel(SplitLines(oldText), hunks, fields, hunkHeader);
        // Both layouts here, off the UI thread: the inline / side-by-side toggle then only swaps lists.
        (vm._side, vm._inline) = (new(vm.BuildRows(inline: false)), new(vm.BuildRows(inline: true)));
        if (oldText is null) vm.Notice = "New file.";
        else if (newText is null) vm.Notice = "Deleted file.";
        else if ((long)oldText.Length + newText.Length > TextDiff.MaxChars) vm.Notice = "Too large to compare line by line: shown as replaced.";
        Perf.Log($"diff view-model ({vm.Rows.Count:N0} rows, fields)", t);
        return vm;
    }

    /// <summary>Lines as <see cref="TextDiff"/> counts them: split on \n, a trailing \r dropped, no empty line after a final newline.</summary>
    public static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var lines = text.Split('\n');
        if (text.Contains('\r'))
            for (var i = 0; i < lines.Length; i++) lines[i] = lines[i].TrimEnd('\r');
        return text.EndsWith('\n') ? lines[..^1] : lines;
    }

    RowList<DiffItem>? _side, _inline;

    /// <summary>The rows of the current layout. Both layouts are kept once built: toggling only swaps them.</summary>
    public RowList<DiffItem> Rows => Inline ? _inline ??= new(BuildRows(inline: true)) : _side ??= new(BuildRows(inline: false));

    /// <summary>The change blocks, first to last (context 0).</summary>
    public IReadOnlyList<DiffHunk> Hunks => _hunks;

    /// <summary><see cref="FieldGroup"/> headers each followed by their <see cref="FieldRow"/>s.</summary>
    public IReadOnlyList<object> Fields { get; }

    public bool CanShowFields { get; }
    public string Summary { get; }

    [ObservableProperty] public partial string Notice { get; set; } = "";

    /// <summary>Field mode (item files) instead of the text diff.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSide), nameof(ShowInline))]
    public partial bool ShowFields { get; set; }

    /// <summary>One column instead of side by side; remembered in <see cref="AppSettings.DiffInline"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSide), nameof(ShowInline))]
    public partial bool Inline { get; set; }

    public bool ShowSide => !ShowFields && !Inline;
    public bool ShowInline => !ShowFields && Inline;

    /// <summary>Row the view scrolls to (next / previous change); -1 = none yet.</summary>
    [ObservableProperty] public partial int CurrentIndex { get; set; } = -1;

    partial void OnInlineChanged(bool value)
    {
        if (AppSettings.Current is { } settings) settings.DiffInline = value;
        var t = Perf.Now;
        OnPropertyChanged(nameof(Rows));
        CurrentIndex = -1;
        _ = Perf.Rendered($"diff layout toggle ({Rows.Count:N0} rows) → rendered", t);
    }

    static bool IsChange(DiffItem item) => item is DiffTextRow { Kind: not DiffKind.Same };

    bool IsBlockStart(int i) => IsChange(Rows[i]) && (i == 0 || !IsChange(Rows[i - 1]));

    [RelayCommand]
    void NextChange()
    {
        ShowFields = false;
        for (var i = CurrentIndex + 1; i < Rows.Count; i++)
            if (IsBlockStart(i)) { CurrentIndex = i; return; }
    }

    [RelayCommand]
    void PreviousChange()
    {
        ShowFields = false;
        for (var i = Math.Min(CurrentIndex, Rows.Count) - 1; i >= 0; i--)
            if (IsBlockStart(i)) { CurrentIndex = i; return; }
    }

    [RelayCommand]
    void Expand(DiffFold fold)
    {
        // Folds are values: the same run in both layouts expands in each that is built.
        foreach (var list in (RowList<DiffItem>?[])[_side, _inline])
        {
            if (list is null || list.IndexOf(fold) is not (var index and >= 0)) continue;
            List<DiffItem> rows = new(fold.Count);
            Same(rows, fold.OldFrom, fold.OldFrom + fold.Count, fold.Delta);
            list.ReplaceAt(index, rows);
        }
    }

    /// <summary>Every row: each change block, and the unchanged lines between them folded down to the context around changes.</summary>
    List<DiffItem> BuildRows(bool inline)
    {
        var rows = new List<DiffItem>(_hunks.Count == 0 ? _old.Length : Math.Min(_old.Length, _hunks.Count * (2 * Context + 4)));
        if (_hunks.Count == 0)
        {
            Same(rows, 0, _old.Length, 0); // identical: the whole file
            return rows;
        }
        var at = 0; // next old line index
        for (var b = 0; b < _hunks.Count; b++)
        {
            var h = _hunks[b];
            var start = h.OldStart - 1; // first changed old line (or the insertion point)
            Gap(rows, at, start, h.NewStart - h.OldStart, first: b == 0, last: false);
            if (_hunkHeader is not null) rows.Add(_hunkHeader(b));
            Change(rows, h, inline);
            at = start + h.OldCount;
        }
        var end = _hunks[^1];
        Gap(rows, at, _old.Length, end.NewStart + end.NewCount - (end.OldStart + end.OldCount), first: false, last: true);
        return rows;
    }

    /// <summary>Unchanged old lines [from, to): Context lines next to each change, the rest folded.</summary>
    void Gap(List<DiffItem> rows, int from, int to, int delta, bool first, bool last)
    {
        int keepHead = first ? 0 : Context, keepTail = last ? 0 : Context;
        var hidden = to - from - keepHead - keepTail;
        if (hidden < 2)
        {
            Same(rows, from, to, delta);
            return;
        }
        Same(rows, from, from + keepHead, delta);
        rows.Add(new DiffFold(from + keepHead, hidden, delta));
        Same(rows, to - keepTail, to, delta);
    }

    void Same(List<DiffItem> rows, int from, int to, int delta)
    {
        for (var o = from; o < to; o++) rows.Add(new DiffTextRow(DiffKind.Same, o + 1, _old[o], o + 1 + delta, _old[o]));
    }

    void Change(List<DiffItem> rows, DiffHunk h, bool inline)
    {
        var pairs = h.Rows();
        if (!inline)
        {
            foreach (var r in pairs)
            {
                if (r.IsModified) rows.Add(new DiffTextRow(DiffKind.Changed, r.Old!.OldLine, r.Old.Text, r.New!.NewLine, r.New.Text));
                else if (r.Old is { } o) rows.Add(new DiffTextRow(DiffKind.Removed, o.OldLine, o.Text, null, ""));
                else if (r.New is { } n) rows.Add(new DiffTextRow(DiffKind.Added, null, "", n.NewLine, n.Text));
            }
            return;
        }
        // Inline: the removed lines, then the added ones; a modified pair's lines know each other for the word changes.
        foreach (var r in pairs)
            if (r.Old is { } o) rows.Add(new DiffTextRow(DiffKind.Removed, o.OldLine, o.Text, null, "", r.IsModified ? r.New!.Text : null));
        foreach (var r in pairs)
            if (r.New is { } n) rows.Add(new DiffTextRow(DiffKind.Added, null, "", n.NewLine, n.Text, r.IsModified ? r.Old!.Text : null));
    }
}
