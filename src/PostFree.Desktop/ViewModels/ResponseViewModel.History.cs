using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Per-request response history (<see cref="ResponseHistory"/>, local in .postfree/responses): recorded by <see cref="OnSent"/>,
/// listed in the History section and the header dropdown, viewed read-only through <see cref="Shown"/>, and compared side by side.
/// </summary>
public sealed partial class ResponseViewModel
{
    string? _root;
    Guid _requestId;
    bool _historyLoaded;
    ResponseHistoryEntry? _latestEntry;

    /// <summary>
    /// The response the body, headers and status show: a past one picked from the history, else the original one when asked for
    /// (ResponseViewModel.Run.cs), else this (the latest).
    /// </summary>
    public ResponseViewModel Shown => Viewing ?? (ShowOriginal ? Original : null) ?? this;
    /// <summary>When this instance is a history entry being viewed: when it was received (local time).</summary>
    public DateTime? HistoryAt { get; private init; }
    /// <summary>When this instance is a history entry being viewed: that entry.</summary>
    public HistoryEntryViewModel? HistoryEntry { get; private init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shown), nameof(IsViewingHistory), nameof(HistoryLabel), nameof(HistoryBanner), nameof(FilteredHeaders))]
    public partial ResponseViewModel? Viewing { get; private set; }
    public bool IsViewingHistory => Viewing is not null;
    public string HistoryLabel => Viewing?.HistoryAt is { } at ? at.ToString("HH:mm:ss") : "Latest";
    public string HistoryBanner => Viewing?.HistoryAt is { } at ? $"Viewing history from {at:HH:mm}" + (at.Date == DateTime.Today ? "" : $" on {at:d}") : "";

    partial void OnViewingChanged(ResponseViewModel? value) => OnShownChanged();

    public ObservableCollection<HistoryEntryViewModel> History { get; } = [];
    [ObservableProperty] public partial string HistoryStatus { get; private set; } = "";

    /// <summary>
    /// Records this send in the request's response history, off the UI thread. Called once after each send, failures included
    /// (no response: status 0 with the error as the reason).
    /// </summary>
    /// <param name="secrets">Values masked in the recorded request.</param>
    public void OnSent(RequestItem request, string resolvedUrl, RunResult result, IReadOnlyCollection<string> secrets)
    {
        var data = result.Response ?? new ResponseData(0, result.Error ?? Error ?? "Request failed", [], [], TimeSpan.Zero, null);
        var (root, id, path, method) = (_root, request.Id, request.Path, request.Method);
        var limit = AppSettings.Current?.Preferences.ResponseHistoryLimit ?? ResponseHistory.MaxEntries;
        _ = RecordAsync();

        async Task RecordAsync()
        {
            try
            {
                var (found, entries) = await Task.Run<(string?, IReadOnlyList<ResponseHistoryEntry>)>(() =>
                {
                    var r = root ?? FindWorkspaceRoot(path);
                    if (r is null) return (null, []);
                    var history = new ResponseHistory(r, limit);
                    history.Add(id, method, resolvedUrl, data, HistoryRequest.From(request, result.Response, secrets));
                    return (r, history.List(id));
                });
                if (found is null) return;
                Attach(found, id);
                _latestEntry = entries.FirstOrDefault();
                SetHistory(entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                HistoryStatus = "Couldn't save to history: " + ex.Message;
            }
        }
    }

    /// <summary>The workspace root holding <paramref name="itemPath"/> (a .req.json file): the nearest folder with workspace.json.</summary>
    // NOTE: OnSent only gets the request; the view attaches the root directly whenever it is bound to the tab.
    static string? FindWorkspaceRoot(string itemPath)
    {
        if (string.IsNullOrEmpty(itemPath)) return null;
        for (var dir = Path.GetDirectoryName(Path.GetFullPath(itemPath)); dir is not null; dir = Path.GetDirectoryName(dir))
            if (File.Exists(Path.Combine(dir, WorkspaceStore.WorkspaceFile))) return dir;
        return null;
    }

    /// <summary>Which request's history this response belongs to; the view calls it when bound to the tab.</summary>
    public void Attach(string workspaceRoot, Guid requestId)
    {
        if (_root == workspaceRoot && _requestId == requestId) return;
        (_root, _requestId) = (workspaceRoot, requestId);
        _ = LoadRecentQueriesAsync();
    }

    /// <summary>Opens the History section (sidebar "Response history…", shell menus, Ctrl+Shift+H).</summary>
    [RelayCommand]
    async Task ShowHistory()
    {
        Section = HistorySection;
        await LoadHistoryAsync();
    }

    /// <summary>
    /// Opens the history for a tab that may have no response yet: the newest recorded one becomes the tab's response first.
    /// </summary>
    public static async Task ShowHistoryAsync(RequestTabViewModel tab)
    {
        if (tab.Response is { } existing)
        {
            existing.Attach(tab.Owner.Workspace.Root, tab.ItemModel.Id);
            await existing.ShowHistory();
            return;
        }
        var (root, id, ui) = (tab.Owner.Workspace.Root, tab.ItemModel.Id, Thread.CurrentThread);
        var (entries, newest) = await Task.Run(() =>
        {
            var history = new ResponseHistory(root);
            var list = history.List(id);
            return (list, list.Count == 0 ? null : history.Load(id, list[0]));
        });
        if (newest is null) return; // NOTE: nothing recorded yet; the empty response pane says where history appears
        var vm = await Task.Run(() => new ResponseViewModel(newest.ToResponse(), null, [], [], ui));
        vm.Attach(root, id);
        vm._latestEntry = entries.FirstOrDefault();
        vm.SetHistory(entries);
        vm.Section = HistorySection;
        tab.Response = vm;
    }

    /// <summary>Loads the list once per response (on the dropdown or the History section); new sends refresh it themselves.</summary>
    public async Task LoadHistoryAsync()
    {
        if (_historyLoaded || _root is null) return;
        var (root, id) = (_root, _requestId);
        HistoryStatus = "Loading…";
        try { SetHistory(await Task.Run(() => new ResponseHistory(root).List(id))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HistoryStatus = ex.Message; }
    }

    // Entries are metadata only (List skips the bodies); a body is read when an entry is viewed or compared.
    void SetHistory(IReadOnlyList<ResponseHistoryEntry> entries)
    {
        _historyLoaded = true;
        History.Clear();
        foreach (var e in entries) History.Add(new HistoryEntryViewModel(e, e.At == _latestEntry?.At));
        HistoryStatus = entries.Count == 0 ? "No responses recorded for this request yet." : "";
    }

    /// <summary>Shows <paramref name="entry"/> read-only (formatted off the UI thread); the latest one goes back to latest.</summary>
    [RelayCommand]
    async Task ViewEntry(HistoryEntryViewModel? entry)
    {
        if (entry is null || entry.IsLatest || _root is null) { Viewing = null; return; }
        var (ui, root, id) = (Thread.CurrentThread, _root, _requestId);
        var viewing = await Task.Run(() => new ResponseHistory(root).Load(id, entry.Entry) is { } full
            ? new ResponseViewModel(full.ToResponse(), null, [], [], ui) { HistoryAt = entry.Entry.At.LocalDateTime, HistoryEntry = entry }
            : null);
        if (viewing is null) HistoryStatus = "This response is no longer in the history.";
        else Viewing = viewing;
    }

    [RelayCommand] void BackToLatest() => Viewing = null;

    [RelayCommand]
    async Task DeleteEntry(HistoryEntryViewModel? entry)
    {
        if (entry is null || _root is null) return;
        var (root, id) = (_root, _requestId);
        try { await Task.Run(() => new ResponseHistory(root).Delete(id, entry.Entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HistoryStatus = ex.Message; return; }
        History.Remove(entry);
        if (Viewing?.HistoryAt == entry.Entry.At.LocalDateTime) Viewing = null;
    }

    [RelayCommand]
    async Task ClearHistory()
    {
        if (_root is null || History.Count == 0) return;
        if (!await Ui.ConfirmAsync("Clear response history", $"Delete all {History.Count} recorded responses of this request?", "Clear", danger: true)) return;
        var (root, id) = (_root, _requestId);
        try { await Task.Run(() => new ResponseHistory(root).Clear(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HistoryStatus = ex.Message; return; }
        SetHistory([]);
        (Viewing, IsComparing) = (null, false);
    }

    // ---- Compare ----

    [ObservableProperty] public partial bool IsComparing { get; set; }
    [ObservableProperty] public partial IReadOnlyList<DiffRow> CompareRows { get; private set; } = [];
    [ObservableProperty] public partial string CompareTitle { get; private set; } = "";
    [ObservableProperty] public partial string CompareSummary { get; private set; } = "";

    /// <summary>Side-by-side diff of two entries' bodies (pretty JSON when they are JSON), older on the left.</summary>
    public async Task CompareAsync(HistoryEntryViewModel a, HistoryEntryViewModel b)
    {
        if (a.Entry.At > b.Entry.At) (a, b) = (b, a);
        CompareTitle = $"{a.Time} ({a.StatusCodeText})  ↔  {b.Time} ({b.StatusCodeText})";
        CompareSummary = "Comparing…";
        CompareRows = [];
        IsComparing = true;
        var (root, id) = (_root, _requestId);
        var (rows, summary) = await Task.Run(() =>
        {
            var history = root is null ? null : new ResponseHistory(root);
            var diff = LineDiff.Compute(Body(history?.Load(id, a.Entry) ?? a.Entry), Body(history?.Load(id, b.Entry) ?? b.Entry));
            var changed = diff.Count(r => r.Kind == DiffKind.Changed);
            var added = diff.Count(r => r.Kind == DiffKind.Added);
            var removed = diff.Count(r => r.Kind == DiffKind.Removed);
            var text = changed + added + removed == 0 ? "Bodies are identical."
                : $"{changed} changed, {added} added, {removed} removed";
            return (diff, text);
        });
        (CompareRows, CompareSummary) = (rows, summary);
    }

    [RelayCommand] void CloseCompare() => IsComparing = false;

    static string Body(ResponseHistoryEntry e) =>
        e.BodyIsBase64 ? $"(binary body, {FormatSize(e.Size)})" : RequestTabViewModel.PrettyJson(e.Body) ?? e.Body;
}

/// <summary>One recorded response in the history list.</summary>
public sealed class HistoryEntryViewModel(ResponseHistoryEntry entry, bool isLatest)
{
    public ResponseHistoryEntry Entry => entry;
    public bool IsLatest => isLatest;
    public string Time => entry.At.ToLocalTime().ToString("HH:mm:ss");
    public string When => entry.At.ToLocalTime().Date == DateTime.Today ? Time : entry.At.ToLocalTime().ToString("g");
    public string StatusCodeText => entry.Status == 0 ? "Error" : entry.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string StatusText => entry.Status == 0 ? "Error" : $"{entry.Status} {entry.Reason}".Trim();
    public string StatusClass => entry.Status switch
    {
        >= 200 and < 300 => "Success",
        >= 300 and < 400 => "Attention",
        >= 400 and < 500 => "Caution",
        _ => "Critical",
    };
    /// <summary>The error message of a failed send (status 0).</summary>
    public string? Failure => entry.Status == 0 ? entry.Reason : null;
    public string Duration => ResponseViewModel.Ms(TimeSpan.FromMilliseconds(entry.ElapsedMs));
    public string Size => ResponseViewModel.FormatSize(entry.Size) + (entry.BodyTruncated ? " (body kept: 1 MB)" : "");
    public string Method => entry.Method;
    public string Url => entry.Url;
    /// <summary>Header dropdown line.</summary>
    public string Summary => $"{When}   {StatusCodeText}   {Duration}" + (isLatest ? "   (latest)" : "");
}
