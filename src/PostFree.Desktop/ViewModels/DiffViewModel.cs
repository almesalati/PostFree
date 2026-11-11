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

/// <summary>Changes-mode section header ("Headers") above the rows of a group with several fields.</summary>
public sealed record FieldGroup(string Name);

/// <summary>Changes-mode note in place of rows ("everything else is at its default").</summary>
public sealed record FieldNote(string Text);

/// <summary>
/// Changes-mode row: a field old → new. <see cref="Nested"/>: under a <see cref="FieldGroup"/> (a header, a param), its label indented.
/// <see cref="Plain"/>: the item was added or deleted, so the row is just the value, untinted. A masked (secret) value shows only
/// that it changed.
/// </summary>
public sealed record FieldRow(string Field, string? Old, string? New, FieldChangeKind Kind, bool Masked, bool Nested = false, bool Plain = false)
{
    public bool HasOld => !Masked && Old is not null;
    public bool HasNew => !Masked && New is not null;
    public bool HasArrow => HasOld && HasNew;
    public int LabelColumn => Nested ? 1 : 0;
    public int LabelSpan => Nested ? 1 : 2;
    public string KindText => Masked ? Plain ? "set, hidden" : "changed, hidden" : Plain ? "" : Kind switch
    {
        FieldChangeKind.Added => "added",
        FieldChangeKind.Removed => "removed",
        _ => "",
    };
    public string Tip => Masked ? $"{Field}: {KindText}" : Plain ? $"{Field}: {New ?? Old}" : Kind switch
    {
        FieldChangeKind.Added => $"{Field} added: {New}",
        FieldChangeKind.Removed => $"{Field} removed: {Old}",
        _ => $"{Field}: {Old} → {New}",
    };
}

/// <summary>Changes-mode row of a multi-line value changed on both sides (body, script): its line diff, built off the UI thread.</summary>
public sealed record FieldLinesRow(string Field, bool Nested, DiffViewModel Lines)
{
    public int LabelColumn => Nested ? 1 : 0;
    public int LabelSpan => Nested ? 1 : 2;
    public string Tip => $"{Field} changed: {Lines.Summary}";
}

/// <summary>Observable list whose ranges change in one notification each (expanding a fold of thousands of lines).</summary>
public sealed class RowList<T> : ObservableCollection<T>
{
    public RowList(List<T> items) : base(items) { }

    public RowList() : base(new List<T>()) { }

    List<T> List => (List<T>)Items;

    public void AddRange(List<T> items) => InsertRange(List.Count, items);

    public void InsertRange(int index, List<T> items)
    {
        if (items.Count == 0) return;
        CheckReentrancy();
        List.InsertRange(index, items);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, (IList)items, index));
    }

    public void RemoveFirst(int count)
    {
        count = Math.Min(count, List.Count);
        if (count <= 0) return;
        CheckReentrancy();
        var removed = List.GetRange(0, count);
        List.RemoveRange(0, count);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, (IList)removed, 0));
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0) return;
        CheckReentrancy();
        var removed = List.GetRange(index, count);
        List.RemoveRange(index, count);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, (IList)removed, index));
    }

    /// <summary>
    /// Shows <paramref name="items"/>, changing only the runs that differ: the rows around them keep their containers and selection.
    /// A few scattered changes (a row leaving one section, another arriving in a second) are a few small removes and inserts, not
    /// a replace of everything between them; past <see cref="MaxEdits"/> the rest is replaced in one go.
    /// </summary>
    public void Update(List<T> items)
    {
        var (list, comparer, max) = (List, EqualityComparer<T>.Default, Math.Min(List.Count, items.Count));
        int start = 0, end = 0;
        while (start < max && comparer.Equals(list[start], items[start])) start++;
        while (end < max - start && comparer.Equals(list[^(end + 1)], items[^(end + 1)])) end++;
        int i = start, j = start, oldEnd = list.Count - end, newEnd = items.Count - end;
        if (i == oldEnd && j == newEnd) return;
        HashSet<T> wanted = new(comparer), placed = new(comparer);
        for (var k = j; k < newEnd; k++) wanted.Add(items[k]);
        if (start == 0 && end == 0 && !list.Exists(wanted.Contains))
        {
            ReplaceAll(items); // nothing shared: one reset
            return;
        }
        bool Stale(T row) => !wanted.Contains(row) || placed.Contains(row); // gone, or already inserted further up
        for (var edits = 0; i < oldEnd || j < newEnd; edits++)
        {
            while (i < oldEnd && j < newEnd && comparer.Equals(list[i], items[j])) (i, j) = (i + 1, j + 1);
            if (i == oldEnd && j == newEnd) return;
            if (edits == MaxEdits)
            {
                if (i == 0 && end == 0) ReplaceAll(items);
                else
                {
                    RemoveRange(i, oldEnd - i);
                    InsertRange(i, items.GetRange(j, newEnd - j));
                }
                return;
            }
            if (i < oldEnd && Stale(list[i]))
            {
                var k = i + 1;
                while (k < oldEnd && Stale(list[k])) k++;
                RemoveRange(i, k - i);
                oldEnd -= k - i;
                continue;
            }
            var m = j;
            while (m < newEnd && !(i < oldEnd && comparer.Equals(list[i], items[m]))) placed.Add(items[m++]);
            InsertRange(i, items.GetRange(j, m - j));
            (i, oldEnd, j) = (i + m - j, oldEnd + m - j, m);
        }
    }

    /// <summary>Separate edits <see cref="Update"/> makes before it replaces the rest of the differing stretch at once.</summary>
    const int MaxEdits = 8;

    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        List.Clear();
        List.AddRange(items);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    void Changed(NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(e);
    }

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

    DiffViewModel(string[] oldLines, IReadOnlyList<DiffHunk> hunks, ItemDiff? item, string kindName, bool? isNew, Func<int, DiffItem>? hunkHeader)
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
        Summary = LineSummary(changed, added, removed);
        // Not an item file, invalid JSON (conflict markers) or only formatting changed: the text diff shows instead.
        CanShowFields = item is not null && (item.Changes.Count > 0 || isNew is not null);
        if (item is not null)
        {
            Name = item.Name;
            Url = item.Kind != ItemKind.Request ? null : string.IsNullOrEmpty(item.Url) ? "no URL" : item.Url;
            Badge = item.Kind == ItemKind.Request ? CommandPaletteViewModel.Badge(item.RequestKind, item.Method ?? "GET") : null;
            Headline = Describe(item, kindName, isNew);
        }
        ShowFields = CanShowFields;
        Inline = AppSettings.Current?.DiffInline == true;
    }

    /// <summary>
    /// Diffs <paramref name="oldText"/> → <paramref name="newText"/> (null = the file isn't there). <paramref name="path"/>: the
    /// workspace-relative file, for the Changes mode of item files. <paramref name="hunkHeader"/>: a row above each change block (merge).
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
        var item = path is null ? null : RequestDiff.Diff(path, oldText, newText);
        bool? isNew = oldText is null ? true : newText is null ? false : null;
        var vm = new DiffViewModel(SplitLines(oldText), hunks, item, path is null ? "" : KindName(item, path), isNew, hunkHeader)
        {
            Fields = item is null ? [] : FieldRows(item, isNew is not null),
        };
        // Both layouts here, off the UI thread: the inline / side-by-side toggle then only swaps lists.
        (vm._side, vm._inline) = (new(vm.BuildRows(inline: false)), new(vm.BuildRows(inline: true)));
        if (oldText is null) vm.Notice = "New file.";
        else if (newText is null) vm.Notice = "Deleted file.";
        else if ((long)oldText.Length + newText.Length > TextDiff.MaxChars) vm.Notice = "Too large to compare line by line: shown as replaced.";
        Perf.Log($"diff view-model ({vm.Rows.Count:N0} rows, fields)", t);
        return vm;
    }

    static string LineSummary(int changed, int added, int removed)
    {
        if (changed + added + removed == 0) return "No differences";
        List<string> parts = [];
        foreach (var (n, verb) in (ReadOnlySpan<(int, string)>)[(changed, "changed"), (added, "added"), (removed, "removed")])
            if (n > 0) parts.Add(parts.Count == 0 ? $"{Count(n, "line")} {verb}" : $"{n:N0} {verb}");
        return string.Join(", ", parts);
    }

    static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";

    /// <summary>"request", "collection" (a folder file at the top of collections/), "folder", "environment"…</summary>
    static string KindName(ItemDiff? item, string path) => item?.Kind switch
    {
        ItemKind.Request => "request",
        ItemKind.Folder => path.Replace('\\', '/').Split('/') is ["collections", _, _] ? "collection" : "folder",
        ItemKind.Environment => "environment",
        ItemKind.Workspace => "workspace settings",
        ItemKind.Monitor => "monitor",
        _ => "",
    };

    /// <summary>Nouns of the list groups, counted per entry by <see cref="Describe"/>.</summary>
    static readonly Dictionary<string, string> Nouns = new()
    {
        ["Params"] = "param", ["Headers"] = "header", ["Variables"] = "variable", ["Globals"] = "global", ["Examples"] = "example",
    };

    static string Group(string path) => path.IndexOf(RequestDiff.Separator, StringComparison.Ordinal) is var at and >= 0 ? path[..at] : path;

    /// <summary>"Headers › Accept › Description" → "Headers › Accept": one entry of a list group.</summary>
    static string Entry(string path)
    {
        var first = path.IndexOf(RequestDiff.Separator, StringComparison.Ordinal);
        var second = first < 0 ? -1 : path.IndexOf(RequestDiff.Separator, first + RequestDiff.Separator.Length, StringComparison.Ordinal);
        return second < 0 ? path : path[..second];
    }

    /// <summary>"New request", or for a modified item what changed: "3 changes: URL, 1 header added, Body".</summary>
    static string Describe(ItemDiff item, string kind, bool? isNew)
    {
        if (isNew is { } added) return (added ? "New " : "Deleted ") + kind;
        if (item.Changes.Count == 0) return "Only the file's formatting changed";
        List<string> parts = [];
        foreach (var g in item.Changes.GroupBy(c => Group(c.Path)))
        {
            if (!Nouns.TryGetValue(g.Key, out var noun))
            {
                parts.Add(g.Key);
                continue;
            }
            foreach (var k in g.DistinctBy(c => Entry(c.Path)).GroupBy(c => c.Kind))
                parts.Add($"{Count(k.Count(), noun)} {k.Key switch { FieldChangeKind.Added => "added", FieldChangeKind.Removed => "removed", _ => "changed" }}");
        }
        return $"{Count(item.Changes.Count, "change")}: {string.Join(", ", parts)}";
    }

    /// <summary>A field's line diff: only the inline layout, the one its row shows.</summary>
    static DiffViewModel LineDiff(string oldText, string newText)
    {
        var vm = new DiffViewModel(SplitLines(oldText), TextDiff.Lines(oldText, newText, context: 0), null, "", null, null);
        vm._inline ??= new(vm.BuildRows(inline: true));
        return vm;
    }

    /// <summary>
    /// The Changes-mode rows: a field alone on its row ("URL"), or a group's fields under its <see cref="FieldGroup"/> ("Headers").
    /// <paramref name="plain"/> (added / deleted item): values only, without the name, method and URL the header already shows.
    /// Multi-line values (body, scripts) get their own line diff, built here off the UI thread.
    /// </summary>
    static List<object> FieldRows(ItemDiff item, bool plain)
    {
        List<object> rows = [];
        var changes = plain ? item.Changes.Where(c => c.Path != "Name" && (item.Kind != ItemKind.Request || c.Path is not ("Method" or "URL")))
            : item.Changes;
        foreach (var g in changes.GroupBy(c => Group(c.Path)))
        {
            var nested = g.Count() > 1 || g.First().Path.Length > g.Key.Length;
            if (nested) rows.Add(new FieldGroup(g.Key));
            foreach (var f in g)
            {
                var field = nested ? f.Path[(g.Key.Length + RequestDiff.Separator.Length)..] : f.Path;
                rows.Add(!plain && !f.Masked && f.Old is not null && f.New is not null && (f.Old.Contains('\n') || f.New.Contains('\n'))
                    ? new FieldLinesRow(field, nested, LineDiff(f.Old, f.New))
                    : new FieldRow(field, f.Old, f.New, f.Kind, f.Masked, nested, plain));
            }
        }
        if (plain)
            rows.Add(new FieldNote(rows.Count == 0 ? "Everything else is at its default." : "Settings left at their defaults aren't listed; JSON shows the whole file."));
        return rows;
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
    public RowList<DiffItem> Rows => Inline ? InlineRows : _side ??= new(BuildRows(inline: false));

    /// <summary>The inline layout whatever <see cref="Inline"/> says (a field's line diff in Changes mode).</summary>
    public RowList<DiffItem> InlineRows => _inline ??= new(BuildRows(inline: true));

    /// <summary>The change blocks, first to last (context 0).</summary>
    public IReadOnlyList<DiffHunk> Hunks => _hunks;

    /// <summary>Changes mode: <see cref="FieldRow"/>s, those of a group after its <see cref="FieldGroup"/>, maybe a <see cref="FieldNote"/>.</summary>
    public IReadOnlyList<object> Fields { get; private init; } = [];

    public bool CanShowFields { get; }

    /// <summary>The text diff in lines: "3 lines changed, 1 added".</summary>
    public string Summary { get; }

    /// <summary>Item files: what happened in the user's terms ("New request", "3 changes: URL, 1 header added, Body").</summary>
    public string Headline { get; } = "";

    /// <summary>Item files: the item's name, and for a request its method badge and URL.</summary>
    public string Name { get; } = "";
    public string? Badge { get; }
    public string? Url { get; }

    [ObservableProperty] public partial string Notice { get; set; } = "";

    /// <summary>Changes mode (item files: field by field) instead of the file's JSON text.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSide), nameof(ShowInline), nameof(ViewIndex))]
    public partial bool ShowFields { get; set; }

    /// <summary>The view switch: 0 = Changes, 1 = JSON.</summary>
    public int ViewIndex
    {
        get => ShowFields ? 0 : 1;
        set => ShowFields = value == 0 && CanShowFields;
    }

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
