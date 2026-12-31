using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Workspace home (one per workspace, <see cref="WorkspaceViewModel.OpenHome"/>): every collection with its counts. Choosing one
/// scopes the sidebar to it through <see cref="SidebarViewModel.SelectCollection"/>, as the sidebar's picker does. Stays live on
/// what the mutation funnel publishes: changes are coalesced into one refresh per dispatcher batch, and only the collections they
/// touched are recounted (deletes, moves and reloads recount all: the old collection is no longer known).
/// </summary>
public sealed partial class WorkspaceHomeViewModel : TabViewModel
{
    readonly Dictionary<Guid, (int Requests, int Folders)> _counts = [];
    readonly HashSet<Guid> _stale = [];
    bool _all = true, _pending;
    Guid? _activeId;

    public WorkspaceHomeViewModel(WorkspaceViewModel owner) : base(owner)
    {
        Title = "Home";
        Owner.Sidebar.PropertyChanged += OnSidebarChanged;
        Refresh();
    }

    /// <summary>One card per collection, in the workspace's order; cards are updated in place (selection and containers stay).</summary>
    public ObservableCollection<HomeCollection> Collections { get; } = [];

    /// <summary>The keyboard cursor; follows the sidebar's collection when that changes.</summary>
    [ObservableProperty] public partial HomeCollection? Current { get; set; }

    /// <summary>"4 collections · 2000 requests".</summary>
    [ObservableProperty] public partial string Summary { get; private set; } = "";

    /// <summary>Boxes instead of a list; app-wide (also in Preferences).</summary>
    public bool ShowBoxes
    {
        get => AppSettings.Current?.CollectionsAsBoxes ?? false;
        set
        {
            if (AppSettings.Current is not { } settings || settings.CollectionsAsBoxes == value) return;
            settings.CollectionsAsBoxes = value;
            settings.Save();
            LayoutChanged();
        }
    }

    internal void LayoutChanged() => OnPropertyChanged(nameof(ShowBoxes));

    /// <summary>Scopes the sidebar to the collection (the home page stays open).</summary>
    public void Select(HomeCollection card)
    {
        Current = card;
        Owner.Sidebar.SelectCollection(card.Model);
    }

    /// <summary>Double-click / Enter: select it, then open its settings tab, as the sidebar's collection row does.</summary>
    public void OpenSettings(HomeCollection card)
    {
        Select(card);
        Owner.Open(card.Model);
    }

    [RelayCommand] Task AddSamples() => Owner.AddSamplesAsync();

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    protected override void OnOtherChange(WorkspaceChanged m)
    {
        switch (m)
        {
            case { Item: RequestItem, Kind: ChangeKind.Updated or ChangeKind.Renamed }:
                return; // a saved or renamed request: same names, same counts
            case { Item: TreeItem item, Kind: ChangeKind.Created or ChangeKind.Updated or ChangeKind.Renamed }:
                _stale.Add(item.Collection.Id);
                break;
            case { Item: TreeItem or null }:
                _all = true;
                break;
            default:
                return; // environments, monitors, workspace info
        }
        if (_pending) return;
        _pending = true;
        Ui.Post(Refresh);
    }

    void Refresh()
    {
        _pending = false;
        var t = Perf.Now;
        if (_all) _counts.Clear();
        var collections = Owner.Workspace.Collections;
        var requests = 0;
        for (var i = 0; i < collections.Count; i++)
        {
            var c = collections[i];
            if (_stale.Contains(c.Id) || !_counts.TryGetValue(c.Id, out var n)) _counts[c.Id] = n = Count(c);
            requests += n.Requests;
            if (i >= Collections.Count || Collections[i].Model != c)
            {
                var at = IndexOf(c, i + 1);
                if (at > i) Collections.Move(at, i);
                else Collections.Insert(i, new HomeCollection(c));
            }
            Collections[i].Update(n);
        }
        while (Collections.Count > collections.Count) Collections.RemoveAt(Collections.Count - 1);
        _stale.Clear();
        _all = false;
        Summary = $"{Plural(collections.Count, "collection")} · {Plural(requests, "request")}";
        SyncActive();
        Perf.Log("workspace home refresh", t);
    }

    int IndexOf(Folder model, int from)
    {
        for (var j = from; j < Collections.Count; j++)
            if (Collections[j].Model == model) return j;
        return -1;
    }

    /// <summary>Walks folders only (a folder's requests are its list's count): ~100 folders for 2,000 requests.</summary>
    static (int Requests, int Folders) Count(Folder folder)
    {
        var (requests, folders) = (folder.Requests.Count, folder.Folders.Count);
        foreach (var sub in folder.Folders)
        {
            var (r, f) = Count(sub);
            (requests, folders) = (requests + r, folders + f);
        }
        return (requests, folders);
    }

    internal static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    void OnSidebarChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SidebarViewModel.ActiveCollection) or nameof(SidebarViewModel.ShowAll)) SyncActive();
    }

    /// <summary>Marks the sidebar's collection (none in the all-collections view); the cursor moves to it when it changed.</summary>
    void SyncActive()
    {
        var active = Owner.Sidebar.ShowAll ? null : Owner.Sidebar.ActiveCollection?.Item;
        HomeCollection? card = null;
        foreach (var c in Collections)
            if (c.IsActive = c.Model == active) card = c;
        if (active?.Id == _activeId) return;
        _activeId = active?.Id;
        if (card is not null) Current = card;
    }

    public override void OnClosed()
    {
        Owner.Sidebar.PropertyChanged -= OnSidebarChanged;
        base.OnClosed();
    }
}

/// <summary>A collection card on the workspace home.</summary>
public sealed partial class HomeCollection(Folder model) : ObservableObject
{
    public Folder Model { get; } = model;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial string Name { get; private set; } = "";

    [ObservableProperty] public partial string Description { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial string Counts { get; private set; } = "";

    /// <summary>The collection the sidebar shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial bool IsActive { get; set; }

    public string AccessibleName => $"{Name}, {Counts}{(IsActive ? ", shown in the sidebar" : "")}";

    internal void Update((int Requests, int Folders) n)
    {
        Name = Model.Name;
        Description = Model.Description?.Trim() ?? "";
        Counts = $"{WorkspaceHomeViewModel.Plural(n.Requests, "request")} · {WorkspaceHomeViewModel.Plural(n.Folders, "folder")}";
    }

    public override string ToString() => AccessibleName;
}
