using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;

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
/// A host's files over SFTP in a document tab: a path bar with a breadcrumb, a folder tree, the folder's files (sorted, filtered,
/// hidden files optional), file operations, and a transfer queue (uploads by drop or picker, downloads to a folder or by drag).
/// Listings run off the UI thread and are cached per folder until Refresh or a change made here. One SFTP session per tab.
/// </summary>
public sealed partial class SftpTabViewModel : TabViewModel
{
    readonly Func<CancellationToken, Task<IRemoteFiles>> _connect;
    readonly Dictionary<string, IReadOnlyList<RemoteEntry>> _cache = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _closing = new();
    IRemoteFiles? _files;
    IReadOnlyList<RemoteEntry> _listing = [];
    FolderNode? _root;
    IDisposable? _ticker;
    int _version;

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
    [NotifyPropertyChangedFor(nameof(IsEmptyFolder))]
    public partial IReadOnlyList<FileRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<FolderNode> Folders { get; private set; } = [];
    /// <summary>The tree's node of the current folder (selected in the tree).</summary>
    [ObservableProperty] public partial FolderNode? CurrentFolder { get; private set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool ShowHidden { get; set; }
    [ObservableProperty] public partial FileSort SortBy { get; set; }
    [ObservableProperty] public partial bool SortDescending { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyFolder))]
    public partial bool IsBusy { get; private set; }
    /// <summary>"12 items", the last operation's result or error.</summary>
    [ObservableProperty] public partial string Status { get; private set; } = "Connecting…";
    /// <summary>Why the session isn't open (shown with Reconnect); null while it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmptyFolder))]
    public partial string? Error { get; private set; }
    public bool HasError => Error is not null;
    /// <summary>The folder is open and shows nothing (empty, or nothing matches the filter): the list says so.</summary>
    public bool IsEmptyFolder => Rows.Count == 0 && !IsBusy && Error is null && CurrentPath.Length > 0;

    public ObservableCollection<TransferRow> Transfers { get; } = [];
    [ObservableProperty] public partial bool HasTransfers { get; private set; }

    /// <summary>The list's selected rows (the view keeps it up to date).</summary>
    public IReadOnlyList<FileRow> Selection { get; set; } = [];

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
    public async Task NavigateAsync(string path, bool force = false)
    {
        if (_files is null) return;
        path = RemotePath.Normalize(path);
        IsBusy = true;
        try
        {
            var entries = await ListAsync(path, force);
            CurrentPath = PathText = path;
            Crumbs = [.. RemotePath.Segments(path).Select(s => new Crumb(s.Name, s.Path))];
            _listing = entries;
            await ApplyRowsAsync();
            await RevealInTreeAsync(path);
        }
        catch (Exception ex) when (RemoteText.IsFileError(ex))
        {
            Status = $"{path}: {SshConnections.Describe(ex)}";
            PathText = CurrentPath;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Filter, hidden files and sort over the current listing, off the UI thread; a newer call wins.</summary>
    async Task ApplyRowsAsync()
    {
        var (listing, filter, hidden, sort, descending, version) = (_listing, Filter.Trim(), ShowHidden, SortBy, SortDescending, ++_version);
        var rows = await Task.Run(() => BuildRows(listing, filter, hidden, sort, descending));
        if (version != _version) return;
        Rows = rows;
        var hiddenCount = hidden ? 0 : listing.Count(e => e.IsHidden);
        Status = $"{rows.Count:N0} item{(rows.Count == 1 ? "" : "s")}" + (hiddenCount > 0 ? $" · {hiddenCount:N0} hidden" : "");
    }

    /// <summary>Folders first, then by the sort column (name as the tie-break).</summary>
    public static IReadOnlyList<FileRow> BuildRows(IReadOnlyList<RemoteEntry> entries, string filter, bool showHidden, FileSort sort, bool descending)
    {
        IEnumerable<RemoteEntry> q = entries;
        if (!showHidden) q = q.Where(e => !e.IsHidden);
        if (filter.Length > 0) q = q.Where(e => e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
        var list = q.ToList();
        list.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            var c = sort switch
            {
                FileSort.Size => a.Size.CompareTo(b.Size),
                FileSort.Modified => a.ModifiedUtc.CompareTo(b.ModifiedUtc),
                FileSort.Permissions => a.Mode.CompareTo(b.Mode),
                FileSort.Owner => a.UserId != b.UserId ? a.UserId.CompareTo(b.UserId) : a.GroupId.CompareTo(b.GroupId),
                _ => 0,
            };
            if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return descending ? -c : c;
        });
        return [.. list.Select(e => new FileRow(e))];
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

    [RelayCommand] Task GoTo(string? path) => NavigateAsync(string.IsNullOrWhiteSpace(path) ? PathText : path);

    [RelayCommand] Task Up() => NavigateAsync(RemotePath.Parent(CurrentPath));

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

    /// <summary>Runs <paramref name="work"/> on the session (off the UI thread), then lists <paramref name="dirs"/> again.</summary>
    async Task<bool> RunAsync(string what, Func<IRemoteFiles, Task> work, params string[] dirs)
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
            foreach (var d in dirs.Append(CurrentPath).Distinct()) Invalidate(d);
            IsBusy = false;
            await NavigateAsync(CurrentPath, force: true);
        }
    }

    void Invalidate(string dir)
    {
        _cache.Remove(dir);
        // The tree's node for it lists its subfolders again when shown.
        if (Folders.FirstOrDefault(f => f.Path == dir) is { } node) node.Children = null;
    }

    static bool ValidName(string name) => name.Length > 0 && !name.Contains('/') && name is not ("." or "..");

    [RelayCommand]
    async Task NewFolder()
    {
        if (await Ui.InputAsync("New folder", $"A folder in {CurrentPath}.", "Folder name", "", "Create") is not { } name || !ValidName(name = name.Trim())) return;
        var path = RemotePath.Combine(CurrentPath, name);
        await RunAsync("New folder", f => f.CreateDirectoryAsync(path, _closing.Token));
    }

    [RelayCommand]
    async Task NewFile()
    {
        if (await Ui.InputAsync("New file", $"An empty file in {CurrentPath}.", "File name", "", "Create") is not { } name || !ValidName(name = name.Trim())) return;
        var path = RemotePath.Combine(CurrentPath, name);
        if (await RunAsync("New file", f => f.CreateFileAsync(path, _closing.Token)))
            await EditAsync(new FileRow(new RemoteEntry(name, path, RemoteEntryKind.File, 0, default, 0x1A4, 0, 0)));
    }

    [RelayCommand]
    async Task Rename(FileRow? row)
    {
        row ??= Selection.FirstOrDefault();
        if (row is null) return;
        if (await Ui.InputAsync("Rename", "New name:", "Name", row.Name, "Rename") is not { } name || !ValidName(name = name.Trim()) || name == row.Name) return;
        var to = RemotePath.Combine(RemotePath.Parent(row.Entry.Path), name);
        await RunAsync("Rename", f => f.RenameAsync(row.Entry.Path, to, overwrite: false, _closing.Token));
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
