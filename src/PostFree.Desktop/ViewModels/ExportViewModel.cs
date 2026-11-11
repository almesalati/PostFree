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
    public string Name => Model.Display;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

/// <summary>
/// A collection's last export from the dialog (local state, under the collection's id): the format, the checked items and
/// environments, whether variables were resolved, and the file it went to. Secrets are never part of it.
/// </summary>
public sealed record ExportPreset(ExportFormat Format, IReadOnlyList<Guid> Items, IReadOnlyList<Guid> Environments, bool ResolveVariables, string Path)
{
    const string Key = "exportPreset";

    /// <summary>"Postman|1|env,env|item,item|C:\out\shop.json": the path last, so it may hold any character.</summary>
    string Text => string.Join('|', Format, ResolveVariables ? "1" : "0", string.Join(',', Environments), string.Join(',', Items), Path);

    public static ExportPreset? For(WorkspaceViewModel ws, Guid collectionId)
    {
        if (ws.State.CurrentValue(collectionId, Key) is not { } text || text.Split('|', 5) is not [var f, var r, var e, var i, var p]
            || !Enum.TryParse<ExportFormat>(f, out var format)) return null;
        static List<Guid> Ids(string s) => [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];
        return new(format, Ids(i), Ids(e), r == "1", p);
    }

    public void Save(WorkspaceViewModel ws, Guid collectionId)
    {
        ws.State.Set(collectionId, Key, Text);
        ws.SaveState();
    }

    public string Label => $"Again: {Exporter.Formats.FirstOrDefault(x => x.Format == Format)?.Name ?? Format.ToString()} to {System.IO.Path.GetFileName(Path)}";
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
/// list), a debounced fuzzy search, the formats from <see cref="Exporter.Formats"/> (the last one used preselected), environments,
/// options, a live summary and a preview of the files it will write (built on the pool, debounced; Export reuses it). Saving starts
/// in the folder the last export went to, and offers Show in folder after. <see cref="QuickExportAsync"/> is the one-step export of
/// the sidebar's Export as menu.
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
        SelectedFormat = Formats.FirstOrDefault(f => f.Format.ToString() == AppSettings.Current?.ExportFormat) ?? Formats.FirstOrDefault();
        foreach (var e in Environments) e.PropertyChanged += (_, _) => SchedulePreview();
        if (preselect is not null && _all.FirstOrDefault(n => n.Item.Id == preselect.Id) is { } node)
        {
            for (var p = node.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
            // The collection's last export, when there is one: its format, environments and option; its items too when the dialog
            // opens on the collection itself.
            if (ExportPreset.For(ws, preselect.Collection.Id) is { } preset)
            {
                SelectedFormat = Formats.FirstOrDefault(f => f.Format == preset.Format) ?? SelectedFormat;
                foreach (var e in Environments) e.IsChecked = preset.Environments.Contains(e.Model.Id);
                ResolveVariables = preset.ResolveVariables && ws.ActiveEnvironment is not null;
                var items = preselect == preselect.Collection ? _all.Where(n => preset.Items.Contains(n.Item.Id)).ToList() : [];
                foreach (var n in items)
                {
                    for (var p = n.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
                    SetChecked(n, true);
                }
                if (items.Count == 0) SetChecked(node, true);
            }
            else SetChecked(node, true);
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
    /// <summary>The folder the last export in this dialog went to (Show in folder); null before one.</summary>
    [ObservableProperty] public partial string? SavedFolder { get; private set; }

    partial void OnSelectedFormatChanged(ExportFormatInfo? value) => SchedulePreview();
    partial void OnResolveVariablesChanged(bool value) => SchedulePreview();
    partial void OnIncludeSecretsChanged(bool value) => SchedulePreview();

    // ---- Preview ----

    /// <summary>The files the export will write: "users.postman_collection.json · 12.4 KB".</summary>
    [ObservableProperty] public partial IReadOnlyList<string> PreviewFiles { get; private set; } = [];
    /// <summary>The start of the first file (at most <see cref="PreviewLines"/> lines).</summary>
    [ObservableProperty] public partial string PreviewText { get; private set; } = "";
    [ObservableProperty] public partial bool IsPreviewing { get; private set; }
    public bool HasPreview => PreviewFiles.Count > 0;
    partial void OnPreviewFilesChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasPreview));

    const int PreviewLines = 60, PreviewChars = 8 * 1024;

    /// <summary>Preview debounce; tests set it to zero.</summary>
    internal static TimeSpan PreviewDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>The last scheduled preview (tests await it).</summary>
    internal Task Previewing { get; private set; } = Task.CompletedTask;

    CancellationTokenSource? _previewDelay;
    /// <summary>The files of the last preview and the options they were made with: Export reuses them when nothing changed.</summary>
    (ExportOptions Options, IReadOnlyList<ExportFile> Files)? _built;

    void SchedulePreview()
    {
        _previewDelay?.Cancel();
        _previewDelay?.Dispose();
        _previewDelay = new CancellationTokenSource();
        Previewing = PreviewAfterDelayAsync(_previewDelay.Token);
    }

    async Task PreviewAfterDelayAsync(CancellationToken ct)
    {
        try { if (PreviewDelay > TimeSpan.Zero) await Task.Delay(PreviewDelay, ct); }
        catch (OperationCanceledException) { return; }
        if (Options() is not { } options)
        {
            (PreviewFiles, PreviewText, _built) = ([], "", null);
            return;
        }
        IsPreviewing = true;
        try
        {
            var workspace = _ws.Workspace;
            var files = await Task.Run(() => Exporter.Export(workspace, options), CancellationToken.None);
            if (ct.IsCancellationRequested) return; // a newer preview is on its way
            _built = (options, files);
            PreviewFiles = [.. files.Select(f => $"{Path.GetFileName(f.Name)} · {Size(f.Content.Length)}")];
            PreviewText = files.Count == 0 ? "" : Head(files[0].Content);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            (PreviewFiles, PreviewText, _built) = ([], ex.Message, null);
        }
        finally { if (!ct.IsCancellationRequested) IsPreviewing = false; }
    }

    /// <summary>The first lines of a file, cut at a line end.</summary>
    static string Head(string text)
    {
        var end = 0;
        for (var line = 0; line < PreviewLines && end < text.Length && end < PreviewChars; line++)
            end = text.IndexOf('\n', end) is var nl and >= 0 ? nl + 1 : text.Length;
        return end >= text.Length ? text : text[..end] + "…";
    }

    static string Size(int chars) => chars < 1024 ? $"{chars} B" : chars < 1024 * 1024 ? $"{chars / 1024.0:0.#} KB" : $"{chars / 1048576.0:0.#} MB";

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
        SchedulePreview();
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

    /// <summary>What the dialog would export now; null with nothing selected or no format.</summary>
    ExportOptions? Options()
    {
        if (SelectedFormat is not { } format || !HasSelection) return null;
        var active = _ws.ActiveEnvironment;
        return new ExportOptions(format.Format, SelectedIds(),
            format.SupportsEnvironments ? [.. Environments.Where(e => e.IsChecked).Select(e => e.Model)] : [],
            ResolveVariables && active is not null, IncludeSecrets, active,
            active is null ? null : _ws.State.CurrentValues(active.Id));
    }

    /// <summary>Same selection, format and settings as <paramref name="b"/> (the preview's files can be written as they are).</summary>
    static bool Same(ExportOptions a, ExportOptions b) => a.Format == b.Format && a.Items.SetEquals(b.Items) && a.Environments.SequenceEqual(b.Environments)
        && a.ResolveVariables == b.ResolveVariables && a.IncludeSecrets == b.IncludeSecrets && a.ActiveEnvironment == b.ActiveEnvironment;

    /// <summary>Exports on the pool (or takes the preview's files), asks where to save (the last export's folder, the first file's name), writes them.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    async Task Export()
    {
        var format = SelectedFormat!;
        var options = Options()!;
        IsBusy = true;
        Status = "";
        try
        {
            var workspace = _ws.Workspace;
            var files = _built is { } built && Same(built.Options, options) ? built.Files : await Task.Run(() => Exporter.Export(workspace, options));
            if (files.Count == 0) { Status = "Nothing to export."; return; }
            if (await SaveAsync(format, files) is not { } path) return;
            SavedFolder = Path.GetDirectoryName(path);
            // One collection exported: remember how, for next time and for Export as ▸ Again (never the secrets option).
            var ids = options.Items;
            if (_all.Where(n => ids.Contains(n.Item.Id)).Select(n => n.Item.Collection).Distinct().ToList() is [var collection])
                new ExportPreset(format.Format, [.. ids], [.. options.Environments.Select(e => e.Id)], ResolveVariables, path).Save(_ws, collection.Id);
            Status = files.Count == 1 ? $"Saved {Path.GetFileName(path)}." : $"Saved {files.Count} files to {SavedFolder}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            await Ui.AlertAsync("Export failed", ex.Message);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand] Task ShowInFolder() => SavedFolder is { } dir ? Ui.OpenFolderAsync(dir) : Task.CompletedTask;

    /// <summary>
    /// Asks where to save (starting in the folder the last export went to) and writes the files there; remembers the format and the
    /// folder. The saved path, or null when the user cancelled.
    /// </summary>
    static async Task<string?> SaveAsync(ExportFormatInfo format, IReadOnlyList<ExportFile> files)
    {
        var ext = format.Extension.TrimStart('.');
        var settings = AppSettings.Current;
        if (await Ui.PickSaveFileAsync($"Export as {format.Name}", files[0].Name, $"{format.Name} (*.{ext})|*.{ext}", settings?.ExportFolder) is not { } path) return null;
        await Task.Run(() => Write(files, path));
        if (settings is not null)
        {
            (settings.ExportFormat, settings.ExportFolder) = (format.Format.ToString(), Path.GetDirectoryName(path));
            settings.Save();
        }
        return path;
    }

    /// <summary>
    /// Export as ▸ Again: the collection's last export from the dialog (<see cref="ExportPreset"/>) to the same file, without asking
    /// (secrets left out, variables resolved with the active environment when that was chosen). Items deleted since are left out.
    /// </summary>
    public static async Task ExportAgainAsync(WorkspaceViewModel ws, Folder collection)
    {
        if (ExportPreset.For(ws, collection.Id) is not { } preset) return;
        var known = ws.Workspace.AllItems().Select(i => i.Id).ToHashSet();
        var active = ws.ActiveEnvironment;
        var options = new ExportOptions(preset.Format, preset.Items.Where(known.Contains).ToHashSet(),
            [.. ws.Workspace.Environments.Where(e => preset.Environments.Contains(e.Id))], preset.ResolveVariables && active is not null, false, active,
            active is null ? null : ws.State.CurrentValues(active.Id));
        try
        {
            var workspace = ws.Workspace;
            var files = await Task.Run(() => Exporter.Export(workspace, options));
            if (files.Count == 0)
            {
                Ui.Notify("Nothing to export", $"What {collection.Name} exported last time is gone.", UiNotice.Warning);
                return;
            }
            var path = preset.Path;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Write(files, path);
            });
            var dir = Path.GetDirectoryName(path)!;
            Ui.Notify($"Exported {collection.Name} again", $"Saved {Path.GetFileName(path)} in {dir}. Click to show the folder.", UiNotice.Success,
                () => _ = Ui.OpenFolderAsync(dir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            await Ui.AlertAsync("Export failed", ex.Message);
        }
    }

    /// <summary>
    /// The sidebar's Copy as ▸ format: <paramref name="item"/> exported as for Export as (no environments, placeholders kept, no
    /// secrets) and put on the clipboard (a format that writes several files: the first).
    /// </summary>
    public static async Task CopyAsAsync(WorkspaceViewModel ws, TreeItem item, ExportFormatInfo format)
    {
        var options = new ExportOptions(format.Format, new HashSet<Guid> { item.Id }, []);
        try
        {
            var workspace = ws.Workspace;
            var files = await Task.Run(() => Exporter.Export(workspace, options));
            if (files.Count == 0)
            {
                Ui.Notify("Nothing to copy", $"{item.Name} has nothing {format.Name} can hold.", UiNotice.Warning);
                return;
            }
            await Ui.CopyTextAsync(files[0].Content);
            Ui.Notify($"Copied {item.Name}", $"As {format.Name} ({Size(files[0].Content.Length)}).", UiNotice.Success);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
        {
            await Ui.AlertAsync("Copy failed", ex.Message);
        }
    }

    /// <summary>
    /// The sidebar's Export as ▸ format: <paramref name="item"/> (a collection, folder or request with what is under it) in one step,
    /// without environments, variables kept as placeholders and secrets left out. A toast says where it went (click: show the folder).
    /// </summary>
    public static async Task QuickExportAsync(WorkspaceViewModel ws, TreeItem item, ExportFormatInfo format)
    {
        var options = new ExportOptions(format.Format, new HashSet<Guid> { item.Id }, []);
        try
        {
            var workspace = ws.Workspace;
            var files = await Task.Run(() => Exporter.Export(workspace, options));
            if (files.Count == 0)
            {
                Ui.Notify("Nothing to export", $"{item.Name} has nothing {format.Name} can hold.", UiNotice.Warning);
                return;
            }
            if (await SaveAsync(format, files) is not { } path) return;
            var dir = Path.GetDirectoryName(path)!;
            Ui.Notify($"Exported {item.Name}", (files.Count == 1 ? $"Saved {Path.GetFileName(path)}" : $"Saved {files.Count} files") + $" in {dir}. Click to show the folder.",
                UiNotice.Success, () => _ = Ui.OpenFolderAsync(dir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            await Ui.AlertAsync("Export failed", ex.Message);
        }
    }

    /// <summary>The first file goes to <paramref name="path"/>; any others keep their names next to it.</summary>
    internal static void Write(IReadOnlyList<ExportFile> files, string path)
    {
        File.WriteAllText(path, files[0].Content);
        var dir = Path.GetDirectoryName(path) ?? "";
        foreach (var f in files.Skip(1)) File.WriteAllText(Path.Combine(dir, Path.GetFileName(f.Name)), f.Content);
    }
}
