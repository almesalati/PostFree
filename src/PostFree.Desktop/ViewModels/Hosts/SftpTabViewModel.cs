using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>A folder of the breadcrumb.</summary>
public sealed record Crumb(string Name, string Path);

public enum FileSort { Name, Size, Modified, Permissions, Owner }

/// <summary>A row of the file list: the entry and its display texts (built once, off the UI thread).</summary>
public sealed class FileRow(RemoteEntry entry)
{
    public RemoteEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;
    public string Icon { get; } = entry.Kind switch { RemoteEntryKind.Directory => "Folder", RemoteEntryKind.Link => "Link", _ => "Document" };
    public string SizeText { get; } = entry.IsDirectory ? "" : Core.Sql.SqlTypes.Size(entry.Size);
    public string ModifiedText { get; } = entry.ModifiedUtc == default ? "" : entry.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    public string Permissions { get; } = entry.Permissions;
    public string Owner => Entry.Owner;
}

/// <summary>A folder of the tree: expanded on demand, its subfolders listed then (and cached with the listing).</summary>
public sealed partial class FolderNode(string name, string path, int depth) : ObservableObject
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    public int Depth { get; } = depth;
    public double Indent => Depth * 14;
    public List<FolderNode>? Children { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsCurrent { get; set; }
}

/// <summary>A transfer of the queue panel; <see cref="Refresh"/> (a UI timer while transfers run) copies the job's progress.</summary>
public sealed partial class TransferRow(TransferJob job) : ObservableObject
{
    public TransferJob Job { get; } = job;
    public string Name => Job.Name;
    public string Icon => Job.Direction == TransferDirection.Upload ? "ArrowUpload" : "ArrowDownload";
    public string Where => Job.Direction == TransferDirection.Upload ? $"to {Job.RemotePath}" : $"to {Job.LocalPath}";
    [ObservableProperty] public partial double Percent { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Queued";
    [ObservableProperty] public partial bool CanCancel { get; private set; } = true;
    [ObservableProperty] public partial bool CanRetry { get; private set; }
    [ObservableProperty] public partial bool IsFailed { get; private set; }

    public void Refresh()
    {
        Percent = Job.Fraction * 100;
        Status = Job.State switch
        {
            TransferState.Running => $"{Core.Sql.SqlTypes.Size(Job.Transferred)} of {Core.Sql.SqlTypes.Size(Job.Total)} · {Core.Sql.SqlTypes.Size((long)Job.BytesPerSecond)}/s",
            TransferState.Done => $"Done · {Core.Sql.SqlTypes.Size(Job.Total)}" + (Job.BytesPerSecond > 0 ? $" at {Core.Sql.SqlTypes.Size((long)Job.BytesPerSecond)}/s" : ""),
            TransferState.Failed => $"Failed: {Job.Error}",
            TransferState.Cancelled => "Cancelled",
            TransferState.Skipped => "Skipped (exists)",
            _ => "Queued",
        };
        CanCancel = !Job.IsFinished;
        CanRetry = Job.CanRetry;
        IsFailed = Job.State == TransferState.Failed;
        OnPropertyChanged(nameof(Where));
    }
}

/// <summary>
/// A host's files over SFTP in a document tab: a path bar with a breadcrumb, back / forward history, bookmarks and recent folders,
/// a folder tree, the folder's files (sorted, filtered, hidden files optional), file operations, and a transfer queue (uploads by
/// drop or picker, downloads to a folder or by drag). Listings run off the UI thread and are cached per folder until Refresh or a
/// change made here. One SFTP session per tab.
/// </summary>
public sealed partial class SftpTabViewModel : TabViewModel
{
    const int MaxHistory = 100, MaxRecent = 10;

    readonly Func<CancellationToken, Task<IRemoteFiles>> _connect;
    readonly Dictionary<string, IReadOnlyList<RemoteEntry>> _cache = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _closing = new();
    readonly List<string> _back = [], _forward = [], _recent = [];
    IRemoteFiles? _files;
    IReadOnlyList<RemoteEntry> _listing = [];
    FileRow[]? _listingRows; // the listing's rows, built once (off the UI thread) and reused by every filter and sort
    IReadOnlyList<FileRow> _selection = [];
    FolderNode? _root;
    IDisposable? _ticker;
    int _version;

    enum NavStep { New, Back, Forward }

    /// <param name="connect">Opens the session (called on the UI thread, at open and on Reconnect).</param>
    public SftpTabViewModel(WorkspaceViewModel owner, string hostName, Guid hostId, Func<CancellationToken, Task<IRemoteFiles>> connect) : base(owner)
    {
        (HostName, HostId, _connect) = (hostName, hostId, connect);
        Title = $"{hostName}: files";
        Loading = ConnectAsync();
    }

    public string HostName { get; }
    public Guid HostId { get; }

    /// <summary>The first connect and listing (tests wait on it).</summary>
    public Task Loading { get; private set; }

    public IRemoteFiles? Files => _files;
    public TransferQueue? Queue { get; private set; }

    [ObservableProperty] public partial string CurrentPath { get; private set; } = "";
    [ObservableProperty] public partial string PathText { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<Crumb> Crumbs { get; private set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyFolder), nameof(IsLoading))]
    public partial IReadOnlyList<FileRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<FolderNode> Folders { get; private set; } = [];
    /// <summary>The tree's node of the current folder (selected in the tree).</summary>
    [ObservableProperty] public partial FolderNode? CurrentFolder { get; private set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool ShowHidden { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortGlyph))]
    public partial FileSort SortBy { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortGlyph))]
    public partial bool SortDescending { get; set; }
    /// <summary>The sorted column header's arrow (an icon name).</summary>
    public string SortGlyph => SortDescending ? "ChevronDown" : "ChevronUp";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyFolder), nameof(IsLoading))]
    public partial bool IsBusy { get; private set; }
    /// <summary>"12 items", the last operation's result or error.</summary>
    [ObservableProperty] public partial string Status { get; private set; } = "Connecting…";
    /// <summary>"3 selected · 1.2 MB" (the files' total size); empty with nothing selected.</summary>
    [ObservableProperty] public partial string SelectionText { get; private set; } = "";
    /// <summary>Why the session isn't open (shown with Reconnect); null while it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmptyFolder), nameof(IsLoading))]
    public partial string? Error { get; private set; }
    public bool HasError => Error is not null;
    /// <summary>Why the last folder asked for couldn't be listed (the list stays on the folder before it); null once one opens.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolderError))]
    public partial string? FolderError { get; private set; }
    public bool HasFolderError => FolderError is not null;
    /// <summary>The folder is open and shows nothing (empty, or nothing matches the filter): the list says so.</summary>
    public bool IsEmptyFolder => Rows.Count == 0 && !IsBusy && Error is null && CurrentPath.Length > 0;
    /// <summary>Connecting or listing with nothing to show yet: the list shows a spinner.</summary>
    public bool IsLoading => Rows.Count == 0 && IsBusy && Error is null;

    public ObservableCollection<TransferRow> Transfers { get; } = [];
    [ObservableProperty] public partial bool HasTransfers { get; private set; }

    /// <summary>The list's selected rows (the view keeps it up to date; a new listing keeps the selected names selected).</summary>
    public IReadOnlyList<FileRow> Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            long bytes = 0;
            foreach (var r in value) if (!r.IsDirectory) bytes += r.Entry.Size;
            SelectionText = value.Count == 0 ? "" : $"{value.Count:N0} selected" + (bytes > 0 ? $" · {Core.Sql.SqlTypes.Size(bytes)}" : "");
        }
    }

    /// <summary>A listing is shown (<see cref="Rows"/>): the indexes in it to select (the names selected before, the folder just left).</summary>
    public event Action<IReadOnlyList<FileRow>, int[]>? RowsShown;

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>Folders opened in this tab, most recent first (the current one left out).</summary>
    public IReadOnlyList<string> RecentFolders => [.. _recent.Where(p => p != CurrentPath)];

    /// <summary>This host's bookmarked folders (kept on this computer, in the app settings).</summary>
    public IReadOnlyList<string> Bookmarks => AppSettings.Current?.SftpBookmarks.GetValueOrDefault(HostId.ToString()) ?? [];

    [ObservableProperty] public partial bool IsBookmarked { get; private set; }

    // ---- Session ----

    async Task ConnectAsync()
    {
        IsBusy = true;
        Error = null;
        Status = $"Connecting to {HostName}…";
        try
        {
            _files = await _connect(_closing.Token);
            if (_closing.IsCancellationRequested)
            {
                _ = Task.Run(_files.Dispose);
                return;
            }
            var queue = Queue = new TransferQueue(_files);
            queue.Conflict = AskConflictAsync;
            queue.StateChanged += job => Ui.Post(() => OnJobChanged(job));
            _root = new FolderNode("/", "/", 0) { IsExpanded = true };
            await NavigateAsync(_files.Home.Length > 0 ? _files.Home : "/");
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex) || ex is InvalidOperationException)
        {
            Error = $"Couldn't open the files of {HostName}: {SshConnections.Describe(ex)}";
            Status = "";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    Task Reconnect()
    {
        if (_files is { } old) _ = Task.Run(old.Dispose);
        _files = null;
        _cache.Clear();
        return Loading = ConnectAsync();
    }

    // ---- Listing ----

    async Task<IReadOnlyList<RemoteEntry>> ListAsync(string dir, bool force = false)
    {
        if (!force && _cache.TryGetValue(dir, out var hit)) return hit;
        var files = _files ?? throw new InvalidOperationException("Not connected.");
        var list = await Task.Run(() => files.ListAsync(dir, _closing.Token));
        _cache[dir] = list;
        return list;
    }

    /// <summary>Shows <paramref name="path"/>: its listing (cached unless <paramref name="force"/>), breadcrumb and tree position.</summary>
    public Task NavigateAsync(string path, bool force = false) => NavigateAsync(path, force, NavStep.New);

    async Task NavigateAsync(string path, bool force, NavStep step, IEnumerable<string>? select = null)
    {
        if (_files is null) return;
        path = RemotePath.Normalize(path);
        IsBusy = true;
        try
        {
            var entries = await ListAsync(path, force);
            var from = CurrentPath;
            if (from != path || step != NavStep.New)
            {
                if (from.Length > 0) Record(from, step);
                // Going up (or back up), the folder just left is selected, so the keyboard carries on from it.
                select ??= ChildOnTheWay(from, path) is { } child ? [child] : [];
                _recent.Remove(path);
                _recent.Insert(0, path);
                if (_recent.Count > MaxRecent) _recent.RemoveAt(MaxRecent);
            }
            CurrentPath = PathText = path;
            FolderError = null;
            IsBookmarked = Bookmarks.Contains(path);
            Crumbs = [.. RemotePath.Segments(path).Select(s => new Crumb(s.Name, s.Path))];
            if (!ReferenceEquals(_listing, entries)) (_listing, _listingRows) = (entries, null);
            await ApplyRowsAsync(select);
            await RevealInTreeAsync(path);
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex))
        {
            FolderError = $"{path}: {SshConnections.Describe(ex)}";
            PathText = CurrentPath;
        }
        finally { IsBusy = false; }
    }

    void Record(string from, NavStep step)
    {
        switch (step)
        {
            case NavStep.Back when _back.Count > 0:
                _back.RemoveAt(_back.Count - 1);
                _forward.Add(from);
                break;
            case NavStep.Forward when _forward.Count > 0:
                _forward.RemoveAt(_forward.Count - 1);
                _back.Add(from);
                break;
            case NavStep.New:
                _back.Add(from);
                if (_back.Count > MaxHistory) _back.RemoveAt(0);
                _forward.Clear();
                break;
        }
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        BackCommand.NotifyCanExecuteChanged();
        ForwardCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The name of <paramref name="to"/>'s child that leads to <paramref name="from"/>: "/a/b/c" from "/a" is "b"; null when <paramref name="from"/> isn't under it.</summary>
    public static string? ChildOnTheWay(string from, string to)
    {
        var prefix = to == "/" ? "/" : to + "/";
        if (from.Length <= prefix.Length || !from.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var rest = from[prefix.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? rest : rest[..slash];
    }

    /// <summary>
    /// Filter, hidden files and sort over the current listing, off the UI thread; a newer call wins. The rows named in
    /// <paramref name="select"/> (by default, the selected ones) are selected again in the new rows.
    /// </summary>
    async Task ApplyRowsAsync(IEnumerable<string>? select = null)
    {
        var keep = (select ?? _selection.Select(r => r.Name)).ToHashSet(StringComparer.Ordinal);
        var (listing, built, filter, hidden, sort, descending, version) = (_listing, _listingRows, Filter.Trim(), ShowHidden, SortBy, SortDescending, ++_version);
        var (all, rows, picked, hiddenCount) = await Task.Run(() =>
        {
            var all = built ?? [.. listing.Select(e => new FileRow(e))];
            var rows = BuildRows(all, filter, hidden, sort, descending);
            int[] picked = keep.Count == 0 ? [] : [.. Enumerable.Range(0, rows.Count).Where(i => keep.Contains(rows[i].Name))];
            return (all, rows, picked, hidden ? 0 : listing.Count(e => e.IsHidden));
        });
        if (version != _version) return;
        if (ReferenceEquals(listing, _listing)) _listingRows = all;
        Rows = rows;
        Selection = [.. picked.Select(i => rows[i])];
        RowsShown?.Invoke(rows, picked);
        Status = $"{rows.Count:N0} item{(rows.Count == 1 ? "" : "s")}" + (hiddenCount > 0 ? $" · {hiddenCount:N0} hidden" : "");
    }

    /// <summary>Folders first, then by the sort column (the name, digits by value, as the tie-break).</summary>
    public static IReadOnlyList<FileRow> BuildRows(IReadOnlyList<FileRow> all, string filter, bool showHidden, FileSort sort, bool descending)
    {
        var list = new List<FileRow>(all.Count);
        foreach (var r in all)
            if ((showHidden || !r.Entry.IsHidden) && (filter.Length == 0 || r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))) list.Add(r);
        list.Sort((x, y) =>
        {
            RemoteEntry a = x.Entry, b = y.Entry;
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            var c = sort switch
            {
                FileSort.Size => a.Size.CompareTo(b.Size),
                FileSort.Modified => a.ModifiedUtc.CompareTo(b.ModifiedUtc),
                FileSort.Permissions => a.Mode.CompareTo(b.Mode),
                FileSort.Owner => a.UserId != b.UserId ? a.UserId.CompareTo(b.UserId) : a.GroupId.CompareTo(b.GroupId),
                _ => 0,
            };
            if (c == 0) c = NaturalComparer.Instance.Compare(a.Name, b.Name);
            return descending ? -c : c;
        });
        return list;
    }

    CancellationTokenSource? _filterDelay;

    partial void OnFilterChanged(string value)
    {
        _filterDelay?.Cancel();
        var cts = _filterDelay = new CancellationTokenSource();
        _ = Task.Delay(value.Length == 0 ? 0 : 120, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => _ = ApplyRowsAsync()); }, TaskScheduler.Default);
    }

    partial void OnShowHiddenChanged(bool value) => _ = ApplyRowsAsync();

    /// <summary>A column header: sort by it, or reverse when it already sorts.</summary>
    [RelayCommand]
    void Sort(FileSort column)
    {
        if (SortBy == column) SortDescending = !SortDescending;
        else (SortBy, SortDescending) = (column, false);
        _ = ApplyRowsAsync();
    }

    // ---- Tree ----

    async Task RevealInTreeAsync(string path)
    {
        if (_root is null) return;
        var node = _root;
        foreach (var (_, p) in RemotePath.Segments(path).Skip(1))
        {
            await LoadChildrenAsync(node);
            node.IsExpanded = true;
            if (node.Children!.FirstOrDefault(c => c.Path == p) is not { } next) break;
            node = next;
        }
        if (node.Path == path)
        {
            await LoadChildrenAsync(node); // the current folder shows its subfolders (its listing is cached: no extra round trip)
            node.IsExpanded = true;
        }
        RebuildFolders(path);
    }

    async Task LoadChildrenAsync(FolderNode node, bool force = false)
    {
        if (node.Children is not null && !force) return;
        IReadOnlyList<RemoteEntry> entries;
        try { entries = await ListAsync(node.Path, force); }
        catch (Exception ex) when (RemoteText.IsFileError(ex)) { entries = []; }
        node.Children = [.. entries.Where(e => e.IsDirectory && (ShowHidden || !e.IsHidden)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new FolderNode(e.Name, e.Path, node.Depth + 1))];
    }

    void RebuildFolders(string? current = null)
    {
        current ??= CurrentPath;
        List<FolderNode> rows = [];
        void Add(FolderNode n)
        {
            n.IsCurrent = n.Path == current;
            rows.Add(n);
            if (n.IsExpanded && n.Children is { } children) foreach (var c in children) Add(c);
        }
        if (_root is not null) Add(_root);
        Folders = rows;
        CurrentFolder = rows.FirstOrDefault(r => r.IsCurrent);
    }

    [RelayCommand]
    async Task ToggleFolder(FolderNode? node)
    {
        if (node is null) return;
        if (!node.IsExpanded) await LoadChildrenAsync(node);
        node.IsExpanded = !node.IsExpanded;
        RebuildFolders();
    }

    // ---- Navigation commands ----

    [RelayCommand] Task Open(FileRow? row) => row is null ? Task.CompletedTask
        : row.Entry.Kind is RemoteEntryKind.Directory or RemoteEntryKind.Link ? OpenLinkOrFolderAsync(row.Entry) : EditAsync(row);

    /// <summary>A folder opens; a link opens when it points to a folder, else it is edited as a file.</summary>
    async Task OpenLinkOrFolderAsync(RemoteEntry e)
    {
        if (e.IsDirectory || _files is not { } files)
        {
            await NavigateAsync(e.Path);
            return;
        }
        var target = await Task.Run(() => files.StatAsync(e.Path, _closing.Token));
        if (target?.IsDirectory == true) await NavigateAsync(e.Path);
        else await EditAsync(new FileRow(e));
    }

    /// <summary>A typed path: absolute, <c>~</c> or <c>~/…</c> (the home folder), or relative to the current folder.</summary>
    string Resolve(string typed)
    {
        typed = typed.Trim();
        if (typed == "~" || typed.StartsWith("~/", StringComparison.Ordinal)) typed = (_files?.Home is { Length: > 0 } home ? home : "/") + typed[1..];
        return RemotePath.Combine(CurrentPath.Length > 0 ? CurrentPath : "/", typed);
    }

    /// <summary>Goes to a typed or pasted path; a file's path opens its folder with the file selected, and edits it.</summary>
    [RelayCommand]
    async Task GoTo(string? path)
    {
        var target = Resolve(string.IsNullOrWhiteSpace(path) ? PathText : path);
        if (_files is not { } files) return;
        RemoteEntry? file = null;
        if (!_cache.ContainsKey(target))
        {
            try { file = await Task.Run(() => files.StatAsync(target, _closing.Token)); }
            catch (Exception ex) when (RemoteText.IsFileError(ex)) { } // listing it says why
        }
        if (file is { Kind: RemoteEntryKind.File })
        {
            await NavigateAsync(RemotePath.Parent(target), false, NavStep.New, [file.Name]);
            await EditAsync(new FileRow(file));
        }
        else await NavigateAsync(target);
    }

    [RelayCommand] Task Up() => CurrentPath is "" or "/" ? Task.CompletedTask : NavigateAsync(RemotePath.Parent(CurrentPath));

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    Task Back() => _back.Count == 0 ? Task.CompletedTask : NavigateAsync(_back[^1], false, NavStep.Back);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    Task Forward() => _forward.Count == 0 ? Task.CompletedTask : NavigateAsync(_forward[^1], false, NavStep.Forward);

    [RelayCommand] void DismissFolderError() => FolderError = null;

    // ---- Bookmarks ----

    /// <summary>Bookmarks the current folder, or removes its bookmark.</summary>
    [RelayCommand]
    void ToggleBookmark()
    {
        if (CurrentPath.Length == 0 || AppSettings.Current is not { } settings) return;
        var key = HostId.ToString();
        if (!settings.SftpBookmarks.TryGetValue(key, out var list)) settings.SftpBookmarks[key] = list = [];
        if (!list.Remove(CurrentPath)) list.Add(CurrentPath);
        if (list.Count == 0) settings.SftpBookmarks.Remove(key);
        settings.Save();
        IsBookmarked = list.Contains(CurrentPath);
        OnPropertyChanged(nameof(Bookmarks));
    }

    // ---- Terminal ----

    /// <summary>A terminal tab on the host, in the current folder (a <c>cd</c> is typed once the shell starts).</summary>
    [RelayCommand]
    void OpenTerminalHere()
    {
        if (Owner.Hosts.Tree.Find(HostId) is not { } host)
        {
            _ = Ui.AlertAsync("Open terminal here", $"{HostName} isn't in the Remote hosts pane any more.");
            return;
        }
        var terminal = Owner.Hosts.OpenTerminal(host);
        if (CurrentPath.Length == 0) return; // not listed yet: the shell's own start folder
        var cd = $"cd {RemotePath.Quote(CurrentPath)}\r";
        if (terminal.Session is { } open)
        {
            open.Send(cd);
            return;
        }
        void Started(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(TerminalTabViewModel.Session) || terminal.Session is not { } session) return;
            terminal.PropertyChanged -= Started;
            session.Send(cd);
        }
        terminal.PropertyChanged += Started;
    }

    [RelayCommand] Task Home() => _files is null ? Task.CompletedTask : NavigateAsync(_files.Home);

    [RelayCommand]
    async Task Refresh()
    {
        if (_files is null)
        {
            await Reconnect();
            return;
        }
        _cache.Clear();
        if (_root is not null) _root.Children = null;
        await NavigateAsync(CurrentPath, force: true);
    }

    [RelayCommand] Task OpenFolder(FolderNode? node) => node is null ? Task.CompletedTask : NavigateAsync(node.Path);

    [RelayCommand] Task OpenCrumb(Crumb? crumb) => crumb is null ? Task.CompletedTask : NavigateAsync(crumb.Path);

    // ---- File operations ----

    /// <summary>
    /// Runs <paramref name="work"/> on the session (off the UI thread), then lists the current folder (and <paramref name="otherDir"/>)
    /// again, with <paramref name="select"/> selected (by default, the selection as it was).
    /// </summary>
    async Task<bool> RunAsync(string what, Func<IRemoteFiles, Task> work, string? select = null, string? otherDir = null)
    {
        if (_files is not { } files) return false;
        IsBusy = true;
        try
        {
            await Task.Run(() => work(files));
            return true;
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex))
        {
            Status = $"{what}: {SshConnections.Describe(ex)}";
            _ = Ui.AlertAsync(what, SshConnections.Describe(ex));
            return false;
        }
        finally
        {
            Invalidate(CurrentPath);
            if (otherDir is not null) Invalidate(otherDir);
            IsBusy = false;
            await NavigateAsync(CurrentPath, true, NavStep.New, select is null ? null : [select]);
        }
    }

    void Invalidate(string dir)
    {
        _cache.Remove(dir);
        // The tree's node for it lists its subfolders again when shown.
        if (Folders.FirstOrDefault(f => f.Path == dir) is { } node) node.Children = null;
    }

    /// <summary>Drops the cached listings of a folder that moved or went, and of everything under it.</summary>
    void Forget(string path)
    {
        foreach (var key in _cache.Keys.Where(k => k == path || k.StartsWith(path + "/", StringComparison.Ordinal)).ToList()) _cache.Remove(key);
    }

    static bool ValidName(string name) => name.Length > 0 && !name.Contains('/') && name is not ("." or "..");

    [RelayCommand]
    async Task NewFolder()
    {
        if (await Ui.InputAsync("New folder", $"A folder in {CurrentPath}.", "Folder name", "", "Create") is not { } name || !ValidName(name = name.Trim())) return;
        var path = RemotePath.Combine(CurrentPath, name);
        await RunAsync("New folder", f => f.CreateDirectoryAsync(path, _closing.Token), select: name);
    }

    [RelayCommand]
    async Task NewFile()
    {
        if (await Ui.InputAsync("New file", $"An empty file in {CurrentPath}.", "File name", "", "Create") is not { } name || !ValidName(name = name.Trim())) return;
        var path = RemotePath.Combine(CurrentPath, name);
        if (await RunAsync("New file", f => f.CreateFileAsync(path, _closing.Token), select: name))
            await EditAsync(new FileRow(new RemoteEntry(name, path, RemoteEntryKind.File, 0, default, 0x1A4, 0, 0)));
    }

    [RelayCommand]
    async Task Rename(FileRow? row)
    {
        row ??= Selection.FirstOrDefault();
        if (row is null) return;
        if (await Ui.InputAsync("Rename", "New name:", "Name", row.Name, "Rename") is not { } name || !ValidName(name = name.Trim()) || name == row.Name) return;
        var to = RemotePath.Combine(RemotePath.Parent(row.Entry.Path), name);
        Forget(row.Entry.Path);
        await RunAsync("Rename", f => f.RenameAsync(row.Entry.Path, to, overwrite: false, _closing.Token), select: name);
    }

    /// <summary>Moves the selection to another folder (a typed path: absolute, <c>~/…</c> or relative to this folder).</summary>
    [RelayCommand]
    async Task Move(FileRow? row)
    {
        var rows = Targets(row);
        if (rows.Count == 0) return;
        var what = rows.Count == 1 ? $"\"{rows[0].Name}\"" : $"{rows.Count} items";
        if (await Ui.InputAsync("Move", $"Move {what} to the folder (absolute, ~/…, or relative to this one):", "Folder", CurrentPath, "Move") is not { } typed) return;
        var dest = Resolve(typed);
        if (dest == CurrentPath) return;
        if (rows.FirstOrDefault(r => r.IsDirectory && (dest == r.Entry.Path || dest.StartsWith(r.Entry.Path + "/", StringComparison.Ordinal))) is { } into)
        {
            await Ui.AlertAsync("Move", $"\"{into.Name}\" can't move into itself.");
            return;
        }
        var moves = rows.Select(r => (From: r.Entry.Path, To: RemotePath.Combine(dest, r.Name))).ToList();
        foreach (var m in moves) Forget(m.From);
        if (await RunAsync("Move", async f => { foreach (var (from, to) in moves) await f.RenameAsync(from, to, overwrite: false, _closing.Token); }, otherDir: dest))
            Status = $"Moved {what} to {dest}";
    }

    IReadOnlyList<FileRow> Targets(FileRow? row) => row is not null && !Selection.Contains(row) ? [row] : Selection;

    [RelayCommand]
    async Task Delete(FileRow? row)
    {
        var rows = Targets(row);
        if (rows.Count == 0) return;
        var what = rows.Count == 1 ? (rows[0].IsDirectory ? $"the folder \"{rows[0].Name}\" and everything in it" : $"\"{rows[0].Name}\"") : $"{rows.Count} items";
        if (!await Ui.ConfirmAsync("Delete", $"Delete {what} on {HostName}? This can't be undone.", "Delete", danger: true)) return;
        var entries = rows.Select(r => r.Entry).ToList();
        foreach (var e in entries) Forget(e.Path);
        await RunAsync("Delete", async f => { foreach (var e in entries) await f.DeleteAsync(e, _closing.Token); });
    }

    [RelayCommand]
    async Task Chmod(FileRow? row)
    {
        var rows = Targets(row);
        if (rows.Count == 0) return;
        var vm = new ChmodDialogViewModel(rows.Count == 1 ? rows[0].Name : $"{rows.Count} items", rows[0].Entry.Mode);
        if (await Ui.ShowDialogAsync(vm) != true) return;
        var (mode, paths) = (vm.Mode, rows.Select(r => r.Entry.Path).ToList());
        await RunAsync("Permissions", async f => { foreach (var p in paths) await f.ChmodAsync(p, mode, _closing.Token); });
    }

    [RelayCommand]
    Task CopyPath(FileRow? row)
    {
        var rows = Targets(row);
        return Ui.CopyTextAsync(rows.Count == 0 ? CurrentPath : string.Join('\n', rows.Select(r => r.Entry.Path)));
    }

    // ---- Edit in place ----

    [RelayCommand]
    Task Edit(FileRow? row) => (row ?? Selection.FirstOrDefault()) is { IsDirectory: false } r ? EditAsync(r) : Task.CompletedTask;

    Task EditAsync(FileRow row)
    {
        var path = row.Entry.Path;
        if (Owner.Tabs.OfType<RemoteFileTabViewModel>().FirstOrDefault(t => t.HostId == HostId && t.Path == path) is { } open)
        {
            Owner.SelectedTab = open;
            return open.Loading;
        }
        // NOTE: each editor tab opens its own SFTP session (one more connection per open file), so it outlives this tab. Upgrade
        // path: a reference-counted session shared by the explorer and its editors.
        var tab = new RemoteFileTabViewModel(Owner, HostName, HostId, path, _connect);
        Owner.Tabs.Add(tab);
        Owner.SelectedTab = tab;
        return tab.Loading;
    }

    // ---- Transfers ----

    /// <summary>Uploads local files and folders (a drop, the picker) into <paramref name="remoteDir"/> (the current folder by default).</summary>
    public async Task UploadAsync(IEnumerable<string> localPaths, string? remoteDir = null)
    {
        if (Queue is not { } queue) return;
        var dir = remoteDir ?? CurrentPath;
        foreach (var p in localPaths)
        {
            try
            {
                if (Directory.Exists(p)) await Task.Run(() => queue.UploadFolderAsync(p, dir, _closing.Token));
                else if (File.Exists(p)) queue.Upload(p, RemotePath.Combine(dir, Path.GetFileName(p)));
            }
            catch (Exception ex) when (RemoteText.IsFileError(ex)) { Status = $"Upload {Path.GetFileName(p)}: {SshConnections.Describe(ex)}"; }
        }
    }

    [RelayCommand]
    async Task Upload()
    {
        var files = await Ui.PickOpenFilesAsync($"Upload to {HostName}:{CurrentPath}");
        if (files.Count > 0) await UploadAsync(files);
    }

    /// <summary>Downloads the rows (files and folders) into <paramref name="localDir"/>; returns the local paths they land at.</summary>
    public async Task<IReadOnlyList<string>> DownloadAsync(IReadOnlyList<FileRow> rows, string localDir)
    {
        if (Queue is not { } queue) return [];
        List<string> paths = [];
        foreach (var r in rows)
        {
            try
            {
                if (r.IsDirectory) await Task.Run(() => queue.DownloadFolderAsync(r.Entry, localDir, _closing.Token));
                else queue.Download(r.Entry.Path, Path.Combine(localDir, r.Name), r.Entry.Size);
                paths.Add(Path.Combine(localDir, r.Name));
            }
            catch (Exception ex) when (RemoteText.IsFileError(ex)) { Status = $"Download {r.Name}: {SshConnections.Describe(ex)}"; }
        }
        return paths;
    }

    [RelayCommand]
    async Task Download(FileRow? row)
    {
        var rows = Targets(row);
        if (rows.Count == 0 || await Ui.PickFolderAsync($"Download {(rows.Count == 1 ? rows[0].Name : $"{rows.Count} items")} to") is not { } dir) return;
        await DownloadAsync(rows, dir);
    }

    /// <summary>Most a drag to the desktop or a file manager carries (it is downloaded first, to a temporary folder).</summary>
    public const long DragOutLimit = 16L * 1024 * 1024;

    /// <summary>
    /// Starts fetching dragged files to a temporary folder for a drag to the OS: their local paths, and a task that ends when they're
    /// there. Null when the selection is too big for a drag (folders, or over <see cref="DragOutLimit"/>): use Download then.
    /// </summary>
    public (IReadOnlyList<string> Paths, IReadOnlyList<TransferJob> Jobs)? StageForDrag(IReadOnlyList<FileRow> rows)
    {
        if (Queue is not { } queue || rows.Count == 0 || rows.Any(r => r.IsDirectory) || rows.Sum(r => r.Entry.Size) > DragOutLimit) return null;
        var dir = Directory.CreateTempSubdirectory("PostFree-sftp-").FullName;
        var jobs = rows.Select(r => queue.Download(r.Entry.Path, Path.Combine(dir, r.Name), r.Entry.Size)).ToList();
        return ([.. jobs.Select(j => j.LocalPath)], jobs);
    }

    Task<ConflictAnswer> AskConflictAsync(TransferJob job)
    {
        var done = new TaskCompletionSource<ConflictAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui.Post(async () =>
        {
            var more = (Queue?.Pending ?? 0) > 1;
            var where = job.Direction == TransferDirection.Upload ? $"{HostName}:{job.RemotePath}" : job.LocalPath;
            var choice = await Ui.ChooseAsync("File exists", $"{where} exists already." + (more ? "\n\nThe answer applies to the other files of this transfer that exist too." : ""),
                more ? "Overwrite all" : "Overwrite", more ? "Keep both (all)" : "Keep both", more ? "Skip all" : "Skip");
            done.SetResult(new ConflictAnswer(choice switch { true => ConflictChoice.Overwrite, false => ConflictChoice.Rename, _ => ConflictChoice.Skip }, more));
        });
        return done.Task;
    }

    void OnJobChanged(TransferJob job)
    {
        if (Transfers.FirstOrDefault(t => t.Job == job) is not { } row) Transfers.Insert(0, row = new TransferRow(job));
        row.Refresh();
        HasTransfers = Transfers.Count > 0;
        if (job.State == TransferState.Running) _ticker ??= Ui.StartTimer(TimeSpan.FromMilliseconds(250), Tick);
        if (job.State == TransferState.Done && job.Direction == TransferDirection.Upload)
        {
            var dir = RemotePath.Parent(job.RemotePath);
            Invalidate(dir);
            if (dir == CurrentPath) ScheduleRelist();
        }
    }

    bool _relistQueued;

    /// <summary>Lists the current folder again once a burst of finished uploads has settled (not once per file).</summary>
    void ScheduleRelist()
    {
        if (_relistQueued) return;
        _relistQueued = true;
        _ = Task.Delay(300).ContinueWith(_ => Ui.Post(() =>
        {
            _relistQueued = false;
            _ = NavigateAsync(CurrentPath, force: true);
        }), TaskScheduler.Default);
    }

    void Tick()
    {
        foreach (var t in Transfers) if (!t.Job.IsFinished || t.CanCancel) t.Refresh();
        if (Queue?.Pending is null or 0)
        {
            _ticker?.Dispose();
            _ticker = null;
        }
    }

    [RelayCommand]
    void CancelTransfer(TransferRow? row)
    {
        if (row is not null) Queue?.Cancel(row.Job);
    }

    [RelayCommand]
    void RetryTransfer(TransferRow? row)
    {
        if (row is not null) Queue?.Retry(row.Job);
    }

    [RelayCommand] void CancelAllTransfers() => Queue?.CancelAll();

    [RelayCommand]
    void ClearTransfers()
    {
        Queue?.ClearFinished();
        foreach (var t in Transfers.Where(t => t.Job.IsFinished).ToList()) Transfers.Remove(t);
        HasTransfers = Transfers.Count > 0;
    }

    public override void OnClosed()
    {
        _closing.Cancel();
        Queue?.CancelAll();
        _ticker?.Dispose();
        if (_files is { } files) _ = Task.Run(files.Dispose);
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}

/// <summary>The permissions dialog: read / write / execute for owner, group and others, kept in step with the octal value.</summary>
public sealed partial class ChmodDialogViewModel : ObservableObject
{
    bool _syncing;

    public ChmodDialogViewModel(string what, int mode)
    {
        What = what;
        SetMode(mode);
    }

    public string What { get; }

    [ObservableProperty] public partial bool OwnerRead { get; set; }
    [ObservableProperty] public partial bool OwnerWrite { get; set; }
    [ObservableProperty] public partial bool OwnerExecute { get; set; }
    [ObservableProperty] public partial bool GroupRead { get; set; }
    [ObservableProperty] public partial bool GroupWrite { get; set; }
    [ObservableProperty] public partial bool GroupExecute { get; set; }
    [ObservableProperty] public partial bool OthersRead { get; set; }
    [ObservableProperty] public partial bool OthersWrite { get; set; }
    [ObservableProperty] public partial bool OthersExecute { get; set; }
    [ObservableProperty] public partial string Octal { get; set; } = "";
    [ObservableProperty] public partial bool IsValid { get; private set; } = true;

    /// <summary>The bits chosen (the special bits of the original are kept).</summary>
    public int Mode { get; private set; }

    bool[] Bits => [OwnerRead, OwnerWrite, OwnerExecute, GroupRead, GroupWrite, GroupExecute, OthersRead, OthersWrite, OthersExecute];

    void SetMode(int mode)
    {
        _syncing = true;
        Mode = mode;
        (OwnerRead, OwnerWrite, OwnerExecute) = ((mode & 0x100) != 0, (mode & 0x80) != 0, (mode & 0x40) != 0);
        (GroupRead, GroupWrite, GroupExecute) = ((mode & 0x20) != 0, (mode & 0x10) != 0, (mode & 0x8) != 0);
        (OthersRead, OthersWrite, OthersExecute) = ((mode & 0x4) != 0, (mode & 0x2) != 0, (mode & 0x1) != 0);
        Octal = RemotePermissions.Octal(mode);
        IsValid = true;
        _syncing = false;
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_syncing || e.PropertyName is nameof(IsValid) or nameof(What)) return;
        if (e.PropertyName == nameof(Octal))
        {
            if (RemotePermissions.ParseOctal(Octal) is { } parsed)
            {
                var text = Octal;
                SetMode(parsed);
                _syncing = true;
                Octal = text; // keep what was typed ("755", not "0755")
                _syncing = false;
            }
            else IsValid = false;
            return;
        }
        var bits = Bits;
        var mode = Mode & 0xE00;
        for (var i = 0; i < 9; i++) if (bits[i]) mode |= 1 << (8 - i);
        SetMode(mode);
    }
}
