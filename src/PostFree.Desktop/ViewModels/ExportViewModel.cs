using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Export;
using PostFree.Core.Model;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A row of the export tree: a collection, folder or request with a tri-state check. A folder's check is derived from its children
/// (all checked, none, or partial = null); checking a folder checks its whole subtree.
/// </summary>
public sealed partial class ExportNode : ObservableObject
{
    readonly ExportViewModel _owner;

    internal ExportNode(ExportViewModel owner, TreeItem item, ExportNode? parent)
    {
        _owner = owner;
        Item = item;
        Parent = parent;
        Depth = parent is null ? 0 : parent.Depth + 1;
    }

    public TreeItem Item { get; }
    internal ExportNode? Parent { get; }
    internal List<ExportNode> Children { get; } = [];
    public int Depth { get; }
    /// <summary>Left indent in pixels (the row's LeftMargin).</summary>
    public double Indent => Depth * 16;
    public string Name => Item.Name;
    public bool IsFolder => Item is Folder;
    public bool HasChildren => Children.Count > 0;
    public string Badge => Item is RequestItem r ? TreeNodeViewModel.BadgeFor(r) : "";
    public string Url => (Item as RequestItem)?.Url ?? "";

    /// <summary>Shown under the current search (a match, or an ancestor or descendant of one).</summary>
    internal bool Visible { get; set; } = true;
    internal bool Match { get; set; }
    internal bool UnderMatch { get; set; }

    bool? _checked = false;

    /// <summary>true / false, or null when only part of a folder's subtree is checked. Setting it cascades down and up.</summary>
    public bool? IsChecked
    {
        get => _checked;
        set { if (value is { } v) _owner.SetChecked(this, v); }
    }

    internal void SetState(bool? value)
    {
        if (_checked == value) return;
        _checked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value) => _owner.RowsChanged();

    public override string ToString() => Name;
}

/// <summary>An environment to export alongside the requests (formats that carry environments).</summary>
public sealed partial class ExportEnvironment(EnvironmentModel model) : ObservableObject
{
    public EnvironmentModel Model { get; } = model;
    public string Name => Model.Name;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>A flat, virtualizable row list that swaps its contents with one Reset (no per-row change events).</summary>
public sealed class ExportRows : ObservableCollection<ExportNode>
{
    internal void Replace(List<ExportNode> rows)
    {
        Items.Clear();
        foreach (var r in rows) Items.Add(r);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

/// <summary>
/// Export dialog: a checkbox tree of the workspace's collections, folders and requests (flattened into <see cref="Rows"/>, a virtualized
/// list), a debounced fuzzy search, the formats from <see cref="Exporter.Formats"/>, environments, options and a live summary.
/// </summary>
// NOTE: the tree is a snapshot of the workspace when the dialog opens; items added or removed meanwhile show after reopening it.
public sealed partial class ExportViewModel : ObservableObject
{
    readonly WorkspaceViewModel _ws;
    readonly List<ExportNode> _roots = [];
    readonly List<ExportNode> _all = [];
    readonly (string Name, string Url)[] _texts;
    CancellationTokenSource? _searchDelay;

    /// <summary>Search debounce; tests set it to zero.</summary>
    internal static TimeSpan SearchDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>The last scheduled filter pass (tests await it).</summary>
    internal Task Filtering { get; private set; } = Task.CompletedTask;

    public ExportViewModel(WorkspaceViewModel ws, TreeItem? preselect = null)
    {
        _ws = ws;
        foreach (var c in ws.Workspace.Collections) _roots.Add(Build(c, null));
        _texts = [.. _all.Select(n => (n.Name, n.Url))];
        Environments = [.. ws.Workspace.Environments.Select(e => new ExportEnvironment(e))];
        Formats = Exporter.Formats;
        SelectedFormat = Formats.FirstOrDefault();
        if (preselect is not null && _all.FirstOrDefault(n => n.Item.Id == preselect.Id) is { } node)
        {
            for (var p = node.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
            SetChecked(node, true);
        }
        BuildRows();
        UpdateSummary();
    }

    /// <summary>Opens the dialog, <paramref name="preselect"/> checked and revealed.</summary>
    public static void Open(WorkspaceViewModel ws, TreeItem? preselect = null) => Ui.Show(new ExportViewModel(ws, preselect));

    ExportNode Build(TreeItem item, ExportNode? parent)
    {
        var node = new ExportNode(this, item, parent);
        _all.Add(node);
        if (item is Folder f)
        {
            foreach (var sub in f.Folders) node.Children.Add(Build(sub, node));
            foreach (var r in f.Requests) node.Children.Add(Build(r, node));
        }
        return node;
    }

    public string Title => $"Export from {_ws.Name}";
    public ExportRows Rows { get; } = [];
    public IReadOnlyList<ExportFormatInfo> Formats { get; }
    public IReadOnlyList<ExportEnvironment> Environments { get; }
    public bool HasEnvironments => Environments.Count > 0;
    public bool HasActiveEnvironment => _ws.ActiveEnvironment is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnvironmentsEnabled))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    public partial ExportFormatInfo? SelectedFormat { get; set; }

    /// <summary>Environment checkboxes apply only to formats that carry environments.</summary>
    public bool EnvironmentsEnabled => SelectedFormat?.SupportsEnvironments == true;

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool ResolveVariables { get; set; }
    /// <summary>Off by default; the view shows a warning while it is on.</summary>
    [ObservableProperty] public partial bool IncludeSecrets { get; set; }
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    public partial bool HasSelection { get; private set; }

    public bool IsFiltering => Search.Trim().Length > 0;
    public bool IsEmpty => Rows.Count == 0;

    // ---- Checks ----

    internal void SetChecked(ExportNode node, bool value)
    {
        Cascade(node, value);
        for (var p = node.Parent; p is not null; p = p.Parent) p.SetState(Aggregate(p));
        UpdateSummary();
    }

    static void Cascade(ExportNode node, bool value)
    {
        node.SetState(value);
        foreach (var c in node.Children) Cascade(c, value);
    }

    static bool? Aggregate(ExportNode folder)
    {
        bool any = false, all = true;
        foreach (var c in folder.Children)
        {
            any |= c.IsChecked != false;
            all &= c.IsChecked == true;
        }
        return all ? true : any ? null : false;
    }

    /// <summary>Checks or unchecks every visible row (all of them without a search), then fixes up the folders.</summary>
    [RelayCommand] void SelectAll() => SetVisible(true);
    [RelayCommand] void SelectNone() => SetVisible(false);

    void SetVisible(bool value)
    {
        foreach (var n in _all)
            if (n.Visible && !n.HasChildren) n.SetState(value);
        foreach (var r in _roots) Recompute(r);
        UpdateSummary();
    }

    static bool? Recompute(ExportNode node)
    {
        if (!node.HasChildren) return node.IsChecked;
        foreach (var c in node.Children) Recompute(c);
        node.SetState(Aggregate(node));
        return node.IsChecked;
    }

    /// <summary>The smallest id set: a fully checked folder stands for its subtree; a partial one contributes its checked children.</summary>
    public IReadOnlySet<Guid> SelectedIds()
    {
        var ids = new HashSet<Guid>();
        void Walk(ExportNode n)
        {
            if (n.IsChecked == true) ids.Add(n.Item.Id);
            else if (n.IsChecked is null) foreach (var c in n.Children) Walk(c);
        }
        foreach (var r in _roots) Walk(r);
        return ids;
    }

    void UpdateSummary()
    {
        int requests = 0, collections = 0, folders = 0;
        foreach (var n in _all)
        {
            if (n.IsChecked == false) continue;
            if (n.Item is RequestItem) requests++;
            else if (n.Parent is null) collections++;
            else folders++;
        }
        HasSelection = requests + collections + folders > 0;
        Summary = !HasSelection ? "Nothing selected"
            : $"{Plural(requests, "request")} in {Plural(collections, "collection")}" + (folders > 0 ? $" and {Plural(folders, "folder")}" : "");
    }

    static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    // ---- Search and rows ----

    partial void OnSearchChanged(string value)
    {
        _searchDelay?.Cancel();
        _searchDelay?.Dispose();
        _searchDelay = new CancellationTokenSource();
        Filtering = FilterAfterDelayAsync(value.Trim(), _searchDelay.Token);
    }

    async Task FilterAfterDelayAsync(string query, CancellationToken ct)
    {
        try { if (SearchDelay > TimeSpan.Zero) await Task.Delay(SearchDelay, ct); }
        catch (OperationCanceledException) { return; }
        // Scoring thousands of names and URLs runs on the pool; only the flags and the row list are set here.
        var items = _texts;
        var matches = await Task.Run(() =>
        {
            var m = new bool[items.Length];
            for (var i = 0; i < items.Length; i++)
                m[i] = query.Length > 0 && (FuzzyMatch.Score(query, items[i].Name) >= 0 || (items[i].Url.Length > 0 && FuzzyMatch.Score(query, items[i].Url) >= 0));
            return m;
        });
        if (ct.IsCancellationRequested) return;
        ApplyFilter(query.Length > 0, matches);
    }

    void ApplyFilter(bool filtering, bool[] matches)
    {
        // _all is pre-order (a parent before its children): a match shows its subtree; then every match reveals its ancestors.
        for (var i = 0; i < _all.Count; i++)
        {
            var n = _all[i];
            n.Match = matches[i];
            n.UnderMatch = n.Match || n.Parent is { UnderMatch: true };
            n.Visible = !filtering || n.UnderMatch;
        }
        foreach (var n in _all)
            if (n.Match)
                for (var p = n.Parent; p is not null; p = p.Parent) (p.Visible, p.IsExpanded) = (true, true);
        OnPropertyChanged(nameof(IsFiltering));
        RowsChanged();
    }

    bool _rowsPending;

    /// <summary>Rebuilds the flat row list (expanded and visible nodes) once per burst of changes.</summary>
    internal void RowsChanged()
    {
        if (_rowsPending) return;
        _rowsPending = true;
        Ui.Post(() =>
        {
            _rowsPending = false;
            BuildRows();
        });
    }

    void BuildRows()
    {
        var rows = new List<ExportNode>();
        void Add(ExportNode n)
        {
            if (!n.Visible) return;
            rows.Add(n);
            if (n.IsExpanded) foreach (var c in n.Children) Add(c);
        }
        foreach (var r in _roots) Add(r);
        Rows.Replace(rows);
        OnPropertyChanged(nameof(IsEmpty));
    }

    // ---- Export ----

    bool CanExport() => SelectedFormat is not null && HasSelection && !IsBusy;

    /// <summary>Exports on the pool, asks where to save (suggesting the first file's name), and writes the files there.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    async Task Export()
    {
        var format = SelectedFormat!;
        var active = _ws.ActiveEnvironment;
        var options = new ExportOptions(format.Format, SelectedIds(),
            format.SupportsEnvironments ? [.. Environments.Where(e => e.IsChecked).Select(e => e.Model)] : [],
            ResolveVariables && active is not null, IncludeSecrets, active,
            active is null ? null : _ws.State.CurrentValues(active.Id));
        IsBusy = true;
        Status = "";
        try
        {
            var workspace = _ws.Workspace;
            var files = await Task.Run(() => Exporter.Export(workspace, options));
            if (files.Count == 0) { Status = "Nothing to export."; return; }
            var ext = format.Extension.TrimStart('.');
            if (await Ui.PickSaveFileAsync($"Export as {format.Name}", files[0].Name, $"{format.Name} (*.{ext})|*.{ext}") is not { } path) return;
            await Task.Run(() => Write(files, path));
            Status = files.Count == 1 ? $"Saved {Path.GetFileName(path)}." : $"Saved {files.Count} files to {Path.GetDirectoryName(path)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            await Ui.AlertAsync("Export failed", ex.Message);
        }
        finally { IsBusy = false; }
    }

    /// <summary>The first file goes to <paramref name="path"/>; any others keep their names next to it.</summary>
    internal static void Write(IReadOnlyList<ExportFile> files, string path)
    {
        File.WriteAllText(path, files[0].Content);
        var dir = Path.GetDirectoryName(path) ?? "";
        foreach (var f in files.Skip(1)) File.WriteAllText(Path.Combine(dir, Path.GetFileName(f.Name)), f.Content);
    }
}
